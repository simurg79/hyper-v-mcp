using System.IO.Pipelines;
using System.Text.Json;
using FluentAssertions;
using HyperV.Mcp.Server.Configuration;
using HyperV.Mcp.Server.Infrastructure;
using HyperV.Mcp.Server.Models;
using HyperV.Mcp.Server.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Moq;
using Xunit;

namespace HyperV.Mcp.Server.Tests.Runtime;

// VST-8: real SDK tools/call binding for VmTools.VmStop over in-process pipes, not process stdio.
[Trait("Category", "Runtime")]
public class VmStopTimeoutWireTests
{
    private const string TestVmId = "12345678-1234-1234-1234-123456789abc";

    private readonly Mock<IHyperVManager> _manager = new(MockBehavior.Strict);
    private readonly Mock<IConcurrencyGate> _gate = new();

    private async Task<(CallToolResult Result, string Text)> CallStopAsync(
        string? rawTimeoutJson, bool omit = false, bool force = false)
    {
        var options = new ServerOptions
        {
            DefaultHostId = "local",
            Hosts = new Dictionary<string, HostProfile>
            {
                ["local"] = new() { HostId = "local", ComputerName = "localhost", TrustPolicy = "local" },
            },
        };
        var dispatcher = new ToolDispatcher(_manager.Object, Mock.Of<ICommandExecutor>(),
            Mock.Of<IFileTransferService>(), Mock.Of<ICheckpointManager>(), new HostResolver(options),
            new ErrorMapper(), _gate.Object, Mock.Of<IPowerShellExecutor>(), Mock.Of<IPowerShellDirectChannel>(),
            options);

        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IToolDispatcher>(dispatcher);
        builder.Services.AddMcpServer()
            .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream())
            .WithToolsFromAssembly(typeof(VmTools).Assembly);
        using var host = builder.Build();
        await host.StartAsync();
        try
        {
            await using var client = await McpClient.CreateAsync(new StreamClientTransport(
                clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()));
            var tools = await client.ListToolsAsync();
            var stopTool = tools.Single(tool => tool.Name == "vm_stop");
            stopTool.Description.Should().Be(ToolCatalog.AllTools.Single(tool => tool.Name == "vm_stop").Description);
            stopTool.JsonSchema.GetProperty("properties").TryGetProperty("timeoutSeconds", out _).Should().BeTrue();
            stopTool.JsonSchema.GetProperty("required").EnumerateArray()
                .Select(parameter => parameter.GetString()).Should().NotContain("timeoutSeconds");
            foreach (var toolName in new[] { "vm_start", "vm_restart" })
            {
                tools.Single(tool => tool.Name == toolName).JsonSchema.GetProperty("properties")
                    .TryGetProperty("timeoutSeconds", out _).Should().BeFalse();
            }

            var arguments = new Dictionary<string, object?> { ["vmId"] = TestVmId, ["force"] = force };
            if (!omit) arguments["timeoutSeconds"] = JsonSerializer.Deserialize<JsonElement>(rawTimeoutJson!);

            var result = await client.CallToolAsync("vm_stop", arguments);
            var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
            return (result, text);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Theory]
    [InlineData("600.0")]
    [InlineData("6e2")]
    [InlineData("6E2")]
    [InlineData("\"600\"")]
    [InlineData("1.5")]
    [InlineData("true")]
    [InlineData("2147483648")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("3601")]
    [InlineData("-2147483649")]
    [InlineData("99999999999999999999")]
    [InlineData("[600]")]
    [InlineData("{\"value\":600}")]
    public async Task Vst8_InvalidWireForm_ReturnsInvalidParameterEnvelope(string rawTimeoutJson)
    {
        var (_, text) = await CallStopAsync(rawTimeoutJson);

        var envelope = JsonSerializer.Deserialize<McpToolResponse>(text);
        envelope.Should().NotBeNull($"the SDK returned '{text}' instead of a server envelope");
        envelope!.Success.Should().BeFalse();
        envelope.ErrorCode.Should().Be(ErrorCodes.InvalidParameter, $"response text was '{text}'");
        _manager.Invocations.Should().BeEmpty();
        _gate.Invocations.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, true, 120, false)]
    [InlineData("null", false, 120, false)]
    [InlineData("120", false, 120, false)]
    [InlineData("1", false, 1, false)]
    [InlineData("600", false, 600, false)]
    [InlineData("3600", false, 3600, false)]
    [InlineData(null, true, 120, true)]
    [InlineData("null", false, 120, true)]
    [InlineData("120", false, 120, true)]
    [InlineData("1", false, 1, true)]
    [InlineData("600", false, 600, true)]
    [InlineData("3600", false, 3600, true)]
    public async Task Vst8_AcceptedWireForm_ReachesManager(
        string? rawTimeoutJson, bool omit, int expected, bool force)
    {
        _gate.Setup(gate => gate.AcquireGlobalSlotAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());
        _gate.Setup(gate => gate.AcquireHostLockAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());
        _gate.Setup(gate => gate.AcquireVmLockAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());
        _manager.Setup(manager => manager.StopVmAsync("local", TestVmId, force, expected, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VmInfo { VmId = TestVmId, Name = "test-vm", State = "Off", HostId = "local" });

        var (_, text) = await CallStopAsync(rawTimeoutJson, omit, force);

        JsonSerializer.Deserialize<McpToolResponse>(text)!.Success.Should().BeTrue($"response text was '{text}'");
        _manager.VerifyAll();
    }
}
