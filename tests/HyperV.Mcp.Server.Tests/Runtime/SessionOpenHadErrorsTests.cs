using System.Management.Automation.Runspaces;
using FluentAssertions;
using HyperV.Mcp.Server.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace HyperV.Mcp.Server.Tests.Runtime;

[Trait("Category", "Runtime")]
[Trait("Category", "RealPowerShell")]
public class SessionOpenHadErrorsTests(ITestOutputHelper output)
{
    private const string VmId = "12345678-1234-1234-1234-123456789abc";
    private const string GuestStubs = """
        function global:Import-Module { param($Name, [switch]$Force, $ErrorAction) }
        function global:Get-VM { param($Id, $ComputerName, $ErrorAction) @{ Name = 'test-vm' } }
        function global:New-PSSession {
            param($VMName, $Credential, $Name, $ComputerName, $ErrorAction)
            $Name
        }
        """;

    [Fact]
    public async Task ColdStart_ProductionSessionScript_SucceedsWithOutput()
    {
        var script = await CaptureSessionScriptAsync();
        using var host = new BareRunspaceHost();
        await PrepareGuestStubsAsync(host);
        var absent = await host.InvokeAsync("$null -eq $global:__HvMcpSessions");
        absent.Success.Should().BeTrue();
        absent.Output.Should().ContainSingle().Which.Should().Be(true);

        var result = await host.InvokeAsync(script, SessionArguments("first-session"));

        output.WriteLine($"Cold start: Success={result.Success}, Output={string.Join(",", result.Output)}, Stderr={result.Stderr}");
        result.Output.Should().Contain("first-session");
        result.Success.Should().BeTrue();
        result.Stderr.Should().BeEmpty();
    }

    [Fact]
    public async Task SecondInitialization_PreservesExistingCacheEntries()
    {
        var script = await CaptureSessionScriptAsync();
        using var host = new BareRunspaceHost();
        await PrepareGuestStubsAsync(host);
        var first = await host.InvokeAsync(script, SessionArguments("first-session"));
        first.Success.Should().BeTrue();

        var second = await host.InvokeAsync(script, SessionArguments("second-session"));
        second.Success.Should().BeTrue();
        var cached = await host.InvokeAsync("""
            $global:__HvMcpSessions.Count
            $global:__HvMcpSessions['first-session']
            $global:__HvMcpSessions['second-session']
            """);

        cached.Success.Should().BeTrue();
        cached.Output.Should().Equal(2, "first-session", "second-session");
        output.WriteLine($"Cache after second initialization: {string.Join(",", cached.Output)}");
    }

    [Fact]
    public async Task UnsuppressedNonTerminatingError_StillFailsWithStderr()
    {
        using var host = new BareRunspaceHost();
        var result = await host.InvokeAsync("Write-Error 'genuine guest error' -ErrorAction Continue; 'continued'");

        result.Success.Should().BeFalse();
        result.Stderr.Should().Contain("genuine guest error");
        result.Output.Should().Contain("continued");
        output.WriteLine($"Non-terminating error: Success={result.Success}, Stderr contains genuine guest error");
    }

    [Fact]
    public async Task NewPSSessionThrow_ReportsSessionFailedWithRealCause()
    {
        using var host = new BareRunspaceHost();
        await PrepareGuestStubsAsync(host);
        var setup = await host.InvokeAsync("""
            function global:New-PSSession {
                param($VMName, $Credential, $Name, $ComputerName, $ErrorAction)
                throw 'Guest session transport refused the connection.'
            }
            """);
        setup.Success.Should().BeTrue();
        using var store = new SessionStore(host, NullLogger<SessionStore>.Instance);
        Func<Task> open = () => store.GetOrCreateAsync("local", VmId, "test-user", "test-password");

        var failure = await open.Should().ThrowAsync<SessionOpenFailedException>();
        var envelope = new ErrorMapper().MapException(failure.Which);

        envelope.Success.Should().BeFalse();
        envelope.ErrorCode.Should().Be("SESSION_FAILED");
        envelope.Error.Should().Contain("Guest session transport refused the connection.");
        envelope.Error.Should().NotContain("no safe diagnostic text");
        output.WriteLine($"Session failure: {envelope.ErrorCode}; {envelope.Error}");
    }

    [Fact]
    public async Task SessionScript_DoesNotSuppressCacheVariableLookup()
    {
        var script = await CaptureSessionScriptAsync();
        script.Should().NotMatchRegex(@"(?im)Get-Variable[^\r\n]*__HvMcpSessions[^\r\n]*-ErrorAction\s+SilentlyContinue");
    }

    [Theory]
    [InlineData("@(Get-Module -ListAvailable -Name 'Hyper-V' -ErrorAction SilentlyContinue).Count")]
    [InlineData("@(Get-Module -ListAvailable -Name '__HvMcpMissingModule' -ErrorAction SilentlyContinue).Count")]
    [InlineData("(Get-Command -Name 'New-PSSession' -ErrorAction SilentlyContinue).Name")]
    public async Task StartupDiscovery_WithRealCommands_DoesNotReportErrors(string script)
    {
        using var host = new BareRunspaceHost();
        var result = await host.InvokeAsync("$ErrorActionPreference = 'Stop'; " + script);

        output.WriteLine($"{script}: Success={result.Success}, Output={string.Join(",", result.Output)}, Stderr={result.Stderr}");
        result.Success.Should().BeTrue();
        result.Stderr.Should().BeEmpty();
        result.Output.Should().ContainSingle();
    }

    private static Dictionary<string, object?> SessionArguments(string sessionName) => new()
    {
        ["vmId"] = VmId,
        ["sessionName"] = sessionName,
        ["cred"] = null,
    };

    private static async Task PrepareGuestStubsAsync(PowerShellHost host)
    {
        var setup = await host.InvokeAsync(GuestStubs);
        setup.Success.Should().BeTrue(setup.Stderr);
    }

    private static async Task<string> CaptureSessionScriptAsync()
    {
        string? capturedScript = null;
        var host = new Mock<IPowerShellHost>();
        host.Setup(instance => instance.InvokeAsync(
                It.IsAny<string>(), It.IsAny<IDictionary<string, object?>?>(), It.IsAny<CancellationToken>()))
            .Callback<string, IDictionary<string, object?>?, CancellationToken>(
                (script, _, _) => capturedScript = script)
            .ReturnsAsync(new PowerShellHostResult(true, Array.Empty<object?>(), string.Empty, 0));
        using var store = new SessionStore(host.Object, NullLogger<SessionStore>.Instance);
        await store.GetOrCreateAsync("local", VmId, "test-user", "test-password");
        capturedScript.Should().NotBeNull();
        return capturedScript!;
    }

    private sealed class BareRunspaceHost() : PowerShellHost(NullLogger<PowerShellHost>.Instance)
    {
        protected override Task<(Runspace Runspace, PowerShellEdition Edition)>
            ProbeAndOpenRunspaceAsync(CancellationToken ct)
        {
            // Bypass only Hyper-V probing; invocation and HadErrors handling remain production code.
            var state = InitialSessionState.CreateDefault2();
            state.ThreadOptions = PSThreadOptions.UseCurrentThread;
            var runspace = RunspaceFactory.CreateRunspace(state);
            runspace.Open();
            return Task.FromResult((runspace, PowerShellEdition.PowerShell7));
        }
    }
}
