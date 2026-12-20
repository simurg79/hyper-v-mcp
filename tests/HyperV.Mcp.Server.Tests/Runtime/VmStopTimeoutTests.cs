using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using HyperV.Mcp.Server.Configuration;
using HyperV.Mcp.Server.Infrastructure;
using HyperV.Mcp.Server.Models;
using HyperV.Mcp.Server.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace HyperV.Mcp.Server.Tests.Runtime;

[Trait("Category", "Runtime")]
public class VmStopTimeoutTests
{
    private const string TestVmId = "12345678-1234-1234-1234-123456789abc";
    private const string StopDescription =
        "Stop a VM (graceful or force). Optional timeoutSeconds (1–3600, default 120) bounds the stop; " +
        "invalid values return INVALID_PARAMETER.";

    private readonly Mock<IHyperVManager> _manager = new(MockBehavior.Strict);
    private readonly Mock<IPowerShellExecutor> _executor = new(MockBehavior.Strict);
    private readonly Mock<IConcurrencyGate> _gate = new(MockBehavior.Strict);
    private readonly ServerOptions _options = new()
    {
        DefaultHostId = "local",
        Hosts = new Dictionary<string, HostProfile>
        {
            ["local"] = new() { HostId = "local", ComputerName = "localhost", TrustPolicy = "local" },
        },
    };

    public VmStopTimeoutTests()
    {
        _gate.Setup(gate => gate.AcquireGlobalSlotAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());
        _gate.Setup(gate => gate.AcquireHostLockAsync("local", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());
        _gate.Setup(gate => gate.AcquireVmLockAsync("local", TestVmId, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());
    }

    private ToolDispatcher CreateDispatcher(bool realManager)
    {
        var resolver = new HostResolver(_options);
        IHyperVManager manager = realManager
            ? new HyperVManager(_executor.Object, resolver, _options, NullLogger<HyperVManager>.Instance, new TestIsoInspector())
            : _manager.Object;
        return new ToolDispatcher(manager, Mock.Of<ICommandExecutor>(), Mock.Of<IFileTransferService>(),
            Mock.Of<ICheckpointManager>(), resolver, new ErrorMapper(), _gate.Object, _executor.Object,
            Mock.Of<IPowerShellDirectChannel>(), _options);
    }

    private void ExpectStop(int timeoutSeconds, bool force, bool realManager, PowerShellResult? result = null)
    {
        if (realManager)
        {
            ExpectVmAction(timeoutSeconds, result);
        }
        else
        {
            _manager.Setup(manager => manager.StopVmAsync("local", TestVmId, force, timeoutSeconds,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VmInfo { VmId = TestVmId, Name = "test-vm", State = "Off", HostId = "local" });
        }
    }

    private void ExpectVmAction(int timeoutSeconds, PowerShellResult? result = null) =>
        _executor.Setup(executor => executor.ExecuteAsync(It.IsAny<string>(), timeoutSeconds,
                It.IsAny<CancellationToken>(), true))
            .ReturnsAsync(result ?? new PowerShellResult
            {
                ExitCode = 0,
                Stdout = JsonSerializer.Serialize(new { Id = TestVmId, Name = "test-vm", State = "Off" }),
            });

    private static Dictionary<string, object?> StopArguments() => new() { ["vmId"] = TestVmId };

    private static McpToolResponse ReadResponse(string json) => JsonSerializer.Deserialize<McpToolResponse>(json)!;

    private static JsonElement JsonValue(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    public static IEnumerable<object[]> DefaultForms()
    {
        foreach (var form in new[] { "omitted", "null", "json-null", "120", "json-120" })
        foreach (var realManager in new[] { false, true })
        foreach (var force in new[] { false, true })
            yield return new object[] { form, realManager, force };
    }

    [Theory]
    [MemberData(nameof(DefaultForms))]
    public async Task Vst1_DefaultForms_Forward120(string form, bool realManager, bool force)
    {
        ExpectStop(120, force, realManager);
        var arguments = StopArguments();
        arguments["force"] = force;
        if (form != "omitted")
        {
            arguments["timeoutSeconds"] = form switch
            {
                "null" => null,
                "json-null" => JsonValue("null"),
                "json-120" => JsonValue("120"),
                _ => 120,
            };
        }

        var response = ReadResponse(await CreateDispatcher(realManager).DispatchAsync("vm_stop", arguments));

        response.Success.Should().BeTrue();
        if (realManager)
        {
            _executor.Verify(executor => executor.ExecuteAsync(
                It.Is<string>(script => script.Contains("Stop-VM -TurnOff") == force),
                120, It.IsAny<CancellationToken>(), true), Times.Once);
        }
        else _manager.VerifyAll();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Vst2_LongerLimit_ReachesExecutorWithoutClamp(bool force, bool jsonForm)
    {
        ExpectStop(600, force, realManager: true);
        var arguments = StopArguments();
        arguments["force"] = force;
        arguments["timeoutSeconds"] = jsonForm ? JsonValue("600") : 600;

        var response = ReadResponse(await CreateDispatcher(true).DispatchAsync("vm_stop", arguments));

        response.Success.Should().BeTrue();
        _executor.Verify(executor => executor.ExecuteAsync(
            It.Is<string>(script => script.Contains("Stop-VM -TurnOff") == force),
            600, It.IsAny<CancellationToken>(), true), Times.Once);
    }

    public static IEnumerable<object[]> InvalidLimits()
    {
        object[] invalidValues = { 0, -1, 3601, 1.5, "abc", true, new Dictionary<string, object?>() };
        foreach (var value in invalidValues)
        {
            yield return new[] { value };
            yield return new object[] { JsonSerializer.SerializeToElement(value) };
        }
        foreach (var rawJson in new[] { "\"600\"", "600.0", "6e2", "6E2", "[600]" })
        {
            yield return new object[] { JsonValue(rawJson) };
        }
    }

    [Theory]
    [MemberData(nameof(InvalidLimits))]
    public Task Vst3_InvalidLimit_IsRejectedBeforeAnyLockOrAction(object value) =>
        AssertRejectedBeforeAnyLockOrAction(value);

    private async Task AssertRejectedBeforeAnyLockOrAction(object value)
    {
        var arguments = StopArguments();
        arguments["timeoutSeconds"] = value;

        var response = ReadResponse(await CreateDispatcher(false).DispatchAsync("vm_stop", arguments));

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be(ErrorCodes.InvalidParameter);
        response.Error.Should().Contain("timeoutSeconds");
        _gate.Invocations.Should().BeEmpty();
        _manager.Invocations.Should().BeEmpty();
        _executor.Invocations.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3600, false)]
    [InlineData(1, true)]
    [InlineData(3600, true)]
    public async Task Vst4_InclusiveBounds_AreAccepted(int timeoutSeconds, bool jsonForm)
    {
        ExpectStop(timeoutSeconds, false, realManager: true);
        var arguments = StopArguments();
        arguments["timeoutSeconds"] = jsonForm ? JsonSerializer.SerializeToElement(timeoutSeconds) : timeoutSeconds;

        var response = ReadResponse(await CreateDispatcher(true).DispatchAsync("vm_stop", arguments));

        response.Success.Should().BeTrue();
        _executor.VerifyAll();
    }

    [Theory]
    [InlineData(2147483648L, false)]
    [InlineData(-2147483649L, false)]
    [InlineData(2147483648L, true)]
    [InlineData(-2147483649L, true)]
    public Task Vst5_OutsideInt32_IsRejectedWithoutTruncation(long timeoutSeconds, bool jsonForm) =>
        AssertRejectedBeforeAnyLockOrAction(
            jsonForm ? JsonSerializer.SerializeToElement(timeoutSeconds) : timeoutSeconds);

    [Fact]
    public Task Vst5_BeyondInt64_IsRejectedWithoutTruncation() =>
        AssertRejectedBeforeAnyLockOrAction(JsonValue("99999999999999999999"));

    [Theory]
    [InlineData("omitted", false)]
    [InlineData("null", false)]
    [InlineData("120", false)]
    [InlineData("600", false)]
    [InlineData("1", false)]
    [InlineData("3600", false)]
    [InlineData("omitted", true)]
    [InlineData("null", true)]
    [InlineData("120", true)]
    [InlineData("1", true)]
    [InlineData("600", true)]
    [InlineData("3600", true)]
    public async Task Vst6_Timeout_MapsToCommandFailedWithExactLimit(string form, bool force)
    {
        var effectiveTimeout = form is "omitted" or "null" ? 120 : int.Parse(form);
        ExpectStop(effectiveTimeout, force, realManager: true, result: new PowerShellResult
        {
            ExitCode = -1,
            TimedOut = true,
            Stderr = "VM not found; access is denied; cannot find path",
        });
        var arguments = StopArguments();
        arguments["force"] = force;
        if (form != "omitted") arguments["timeoutSeconds"] = JsonValue(form);

        var response = ReadResponse(await CreateDispatcher(true).DispatchAsync("vm_stop", arguments));

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be(ErrorCodes.CommandFailed);
        response.Error.Should().Be(
            $"vm_stop did not complete within {effectiveTimeout} s; the VM may still be shutting down");
        _executor.VerifyAll();
    }

    [Fact]
    public void Vst7_DescriptionsAndOptionalParameter_MatchContract()
    {
        var method = typeof(VmTools).GetMethod(nameof(VmTools.VmStop))!;
        method.GetCustomAttribute<DescriptionAttribute>()!.Description.Should().Be(StopDescription);
        ToolCatalog.AllTools.Single(tool => tool.Name == "vm_stop").Description.Should().Be(StopDescription);
        var parameter = method.GetParameters().Single(parameter => parameter.Name == "timeoutSeconds");
        parameter.ParameterType.Should().Be(typeof(JsonElement?));
        parameter.HasDefaultValue.Should().BeTrue();
        parameter.DefaultValue.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(600)]
    public async Task Wrapper_ForwardsOptionalLimit(int? timeoutSeconds)
    {
        ExpectStop(timeoutSeconds ?? 120, false, realManager: true);
        JsonElement? rawLimit = timeoutSeconds.HasValue ? JsonSerializer.SerializeToElement(timeoutSeconds.Value) : null;

        var response = ReadResponse(await VmTools.VmStop(CreateDispatcher(true), TestVmId, timeoutSeconds: rawLimit));

        response.Success.Should().BeTrue();
        _executor.VerifyAll();
    }

    [Fact]
    public async Task RawNumericString_PreservesExistingIntegerParsing()
    {
        ExpectStop(600, false, realManager: true);
        var arguments = StopArguments();
        arguments["timeoutSeconds"] = "600";

        ReadResponse(await CreateDispatcher(true).DispatchAsync("vm_stop", arguments)).Success.Should().BeTrue();
        _executor.VerifyAll();
    }

    [Theory]
    [InlineData("vm_start")]
    [InlineData("vm_restart")]
    public async Task Vst9_StartAndRestart_Keep120sLimit_UnchangedByThisChange(string toolName)
    {
        ExpectVmAction(120);

        var response = ReadResponse(await CreateDispatcher(true).DispatchAsync(toolName, StopArguments()));

        response.Success.Should().BeTrue();
        _executor.Verify(executor => executor.ExecuteAsync(It.IsAny<string>(), 120,
            It.IsAny<CancellationToken>(), true), Times.Once);
        var method = typeof(VmTools).GetMethod(toolName == "vm_start" ? nameof(VmTools.VmStart) : nameof(VmTools.VmRestart))!;
        method.GetParameters().Should().NotContain(parameter => parameter.Name == "timeoutSeconds");
    }
}
