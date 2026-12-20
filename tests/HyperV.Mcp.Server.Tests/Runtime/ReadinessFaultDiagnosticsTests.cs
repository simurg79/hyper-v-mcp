using System.Reflection;
using System.Text;
using FluentAssertions;
using HyperV.Mcp.Server.Configuration;
using HyperV.Mcp.Server.Infrastructure;
using HyperV.Mcp.Server.Models;
using HyperV.Mcp.Server.Tests.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace HyperV.Mcp.Server.Tests.Runtime;

/// <summary>WR-D33 … WR-D35: unexpected host-side exceptions reach the reply and log as bounded, redacted text.</summary>
[Trait("Category", "Runtime")]
public class ReadinessFaultDiagnosticsTests
{
    private const string HostId = "local";
    private const string VmId = "12345678-1234-1234-1234-123456789abc";
    private const string Username = "readiness-user";
    private const string Password = "Pa55-w0rd-xyz";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private sealed class EndpointOnlyProbe : IGuestOsProbe
    {
        public Task<GuestRoutingHint?> ProbeAsync(string hostId, string vmId, CancellationToken ct) =>
            Task.FromResult<GuestRoutingHint?>(null);

        public Task<(string SshHost, int SshPort)?> ResolveVmScopedSshEndpointAsync(
            string hostId, string vmId, CancellationToken ct) =>
            Task.FromResult<(string, int)?>(("10.0.0.5", 22));
    }

    private sealed class FixedProbe(GuestRoutingHint hint) : IGuestOsProbe
    {
        public Task<GuestRoutingHint?> ProbeAsync(string hostId, string vmId, CancellationToken ct) =>
            Task.FromResult<GuestRoutingHint?>(hint);

        public Task<(string SshHost, int SshPort)?> ResolveVmScopedSshEndpointAsync(
            string hostId, string vmId, CancellationToken ct) =>
            Task.FromResult<(string, int)?>(null);
    }

    private static HyperVManager BuildManager(
        IGuestOsProbe probe, ISshExecClientFactory sshFactory, TimeProvider clock, ILogger<HyperVManager> logger,
        Func<string, int, CancellationToken, Task<bool>>? bannerProbe = null,
        IPowerShellHost? powerShellHost = null)
    {
        var options = new ServerOptions
        {
            DefaultHostId = HostId,
            Hosts = new Dictionary<string, HostProfile>
            {
                [HostId] = new HostProfile
                {
                    HostId = HostId,
                    ComputerName = "localhost",
                    TrustPolicy = "local",
                    BaseVhdxPath = @"C:\Base\base.vhdx",
                    StorageRoot = @"C:\HyperVMCP\VMs",
                },
            },
        };
        var executor = new Mock<IPowerShellExecutor>();
        executor
            .Setup(x => x.ExecuteAsync(It.Is<string>(script => script.Contains("Heartbeat")),
                It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(new PowerShellResult { ExitCode = 0, Stdout = "HVMCP_HEARTBEAT_OK", Stderr = string.Empty });
        executor
            .Setup(x => x.ExecuteAsync(It.Is<string>(script => !script.Contains("Heartbeat")),
                It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(new PowerShellResult
            {
                ExitCode = 0,
                Stdout = $$"""
                {"Id":"{{VmId}}","Name":"readiness-vm","State":"Running",
                 "ProcessorCount":2,"MemoryMB":4096,"UptimeSeconds":9000}
                """,
                Stderr = string.Empty,
            });
        return new HyperVManager(
            executor.Object, new HostResolver(options), options, logger, new TestIsoInspector(),
            guestRoutingHintStore: new GuestRoutingHintStore(), guestOsProbe: probe, psHost: powerShellHost,
            sshExecClientFactory: sshFactory, readinessClock: clock, readinessBannerProbe: bannerProbe);
    }

    private static ISshExecClientFactory ThrowingSshFactory(Exception fault)
    {
        var factory = new Mock<ISshExecClientFactory>();
        factory.Setup(value => value.ConnectAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(fault);
        return factory.Object;
    }

    private static readonly GuestRoutingHint LinuxHint = new(GuestOsKind.Linux, "10.0.0.5", 22);

    [Fact]
    public async Task AC27_TerminalFaultDuringConfirmation_ReportsTypeAndMessage_AndLogsOnce()
    {
        var clock = new FakeTimeProvider();
        var logger = new CapturingLogger<HyperVManager>();
        var manager = BuildManager(new FixedProbe(LinuxHint),
            ThrowingSshFactory(new InvalidOperationException("host key store is corrupt")), clock, logger);

        var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(() =>
            manager.WaitForReadyAsync(HostId, VmId, new ReadinessBudget(300, clock), Username, Password)
                .WaitAsync(HangGuard));

        failure.Message.Should().Contain(VmId).And.Contain("observation failed")
            .And.NotContain("wait budget exhausted")
            .And.Contain("Observation failed: InvalidOperationException: host key store is corrupt")
            .And.NotContain("the cause is unknown");
        new ErrorMapper().MapException(failure).ErrorCode.Should().Be(ErrorCodes.ReadinessNotReached);
        var entry = logger.Entries.Should().ContainSingle(log => log.Level == LogLevel.Warning).Which;
        entry.FormattedMessage.Should().Be(
            $"vm_wait_ready observation failed for VM {VmId}: InvalidOperationException: host key store is corrupt");
        entry.Exception.Should().BeNull();
    }

    [Fact]
    public async Task AC28_FaultEscapingRouteResolution_ReportsTypeAndMessage_WithoutClaimingAConfigurationCause()
    {
        var clock = new FakeTimeProvider();
        var logger = new CapturingLogger<HyperVManager>();
        var manager = BuildManager(new EndpointOnlyProbe(), new ReadinessSshExecClientFactory(), clock, logger,
            bannerProbe: (_, _, _) => throw new ArgumentException("banner parser rejected input"));

        var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(() =>
            manager.WaitForReadyAsync(HostId, VmId, new ReadinessBudget(300, clock), Username, Password)
                .WaitAsync(HangGuard));

        failure.Message.Should().Contain(VmId).And.Contain("observation failed")
            .And.Contain("Observation failed: ArgumentException: banner parser rejected input")
            .And.Contain("the cause is not established")
            .And.NotContain("the cause is unknown");
        logger.Entries.Should().ContainSingle(log => log.Level == LogLevel.Warning)
            .Which.FormattedMessage.Should().Contain(VmId).And.Contain("ArgumentException: banner parser rejected input");
    }

    [Fact]
    public async Task AC29_PasswordInExceptionMessage_IsAbsentFromReplyAndLog_ButTypeAndContextRemain()
    {
        var clock = new FakeTimeProvider();
        var logger = new CapturingLogger<HyperVManager>();
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Password));
        var inner = new InvalidOperationException($"login with {Password} failed ({base64})");
        var manager = BuildManager(new FixedProbe(LinuxHint),
            ThrowingSshFactory(new TargetInvocationException(inner)), clock, logger);

        var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(() =>
            manager.WaitForReadyAsync(HostId, VmId, new ReadinessBudget(300, clock), Username, Password)
                .WaitAsync(HangGuard));

        var logText = string.Join("\n", logger.Entries.Select(log => log.FormattedMessage));
        foreach (var text in new[] { failure.Message, logText })
        {
            text.Should().NotContain(Password).And.NotContain(base64)
                .And.Contain("TargetInvocationException").And.Contain("inner InvalidOperationException: login with");
        }
        logger.Entries.Should().OnlyContain(log => log.Exception == null);
    }

    [Fact]
    public async Task TemporaryFault_KeepsItsRetryOutcome_AndIsNotLoggedAsObservationFailure()
    {
        var clock = new FakeTimeProvider();
        using var pump = new VirtualClockPump(clock, TimeSpan.FromSeconds(5));
        var logger = new CapturingLogger<HyperVManager>();
        var manager = BuildManager(new FixedProbe(LinuxHint),
            ThrowingSshFactory(new IOException("connection reset")), clock, logger);

        var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(() =>
            manager.WaitForReadyAsync(HostId, VmId, new ReadinessBudget(10, clock), Username, Password)
                .WaitAsync(HangGuard));

        failure.Message.Should().Contain("wait budget exhausted").And.NotContain("Observation failed:");
        logger.Entries.Should().NotContain(log => log.FormattedMessage.Contains("observation failed for VM"));
    }

    [Fact]
    public void Describe_BlankInnerMessage_AppendsTypeOnly_AndTrimsTrailingPeriod()
    {
        var fault = new InvalidOperationException("outer failed.", new BlankMessageException());

        ReadinessFaultText.Describe(fault, string.Empty)
            .Should().Be("InvalidOperationException: outer failed.; inner BlankMessageException");
        ReadinessFaultText.Describe(new InvalidOperationException("ends here."), string.Empty)
            .Should().Be("InvalidOperationException: ends here");
    }

    [Fact]
    public void Describe_CollapsesWhitespace_DropsControlCharacters_AndBoundsLength()
    {
        var outer = new InvalidOperationException("line1\r\n\tline2\u0007 " + new string('a', 400));
        var fault = new Exception("wrap", new FormatException("inner-reason"));
        var nested = new AggregateException(outer.Message, fault);

        var text = ReadinessFaultText.Describe(nested, string.Empty);

        text.Should().StartWith("AggregateException: line1 line2 aaa").And.Contain("; inner FormatException: inner-reason");
        text.Length.Should().BeLessThanOrEqualTo(300);
        text.Should().NotContainAny("\r", "\n", "\t", "\u0007");
    }

    [Fact]
    public void Describe_ControlCharacterSplitPassword_IsRedactedAfterNormalization()
    {
        var fault = new InvalidOperationException("login with Pa55-\u0007w0rd-xyz failed");

        var text = ReadinessFaultText.Describe(fault, Password);

        text.Should().NotContain(Password).And.Contain("InvalidOperationException: login with")
            .And.Contain("failed");
    }

    [Fact]
    public void Describe_WhitespaceSplitPassword_IsRedactedAfterNormalization()
    {
        const string passwordWithSpaces = "Pa55 w0rd xyz";
        var fault = new InvalidOperationException("login with Pa55  \r\n\tw0rd \t\n  xyz failed");

        var text = ReadinessFaultText.Describe(fault, passwordWithSpaces);

        text.Should().NotContain(passwordWithSpaces).And.Contain("InvalidOperationException: login with")
            .And.Contain("failed");
    }

    [Fact]
    public void Describe_InnermostControlCharacterSplitPassword_IsRedactedAfterNormalization()
    {
        var innermost = new FormatException("login with Pa55-\u0007w0rd-xyz failed");
        var fault = new InvalidOperationException("outer failed", new Exception("middle failed", innermost));

        var text = ReadinessFaultText.Describe(fault, Password);

        text.Should().NotContain(Password).And.Contain("InvalidOperationException: outer failed")
            .And.Contain("; inner FormatException: login with").And.Contain("failed")
            .And.NotContain("middle failed");
    }

    [Fact]
    public void Describe_ControlCharacterSplitPasswordStraddlingTheOuterCut_DoesNotSurvive()
    {
        var prefix = nameof(InvalidOperationException) + ": ";
        var splitPassword = Password[..3] + "\u0007" + Password[3..];
        var message = new string('x', 144 - prefix.Length) + splitPassword;
        (prefix + message).IndexOf(splitPassword, StringComparison.Ordinal).Should().Be(144);

        var text = ReadinessFaultText.Describe(new InvalidOperationException(message), Password);

        text.Should().StartWith(prefix).And.NotContain(Password).And.NotContain(Password[..4])
            .And.NotContain("\u0007");
        text.Length.Should().BeLessThanOrEqualTo(150);
    }

    [Fact]
    public void Describe_PasswordStraddlingTheOuterCut_DoesNotSurvive()
    {
        var prefix = nameof(InvalidOperationException) + ": ";
        var message = new string('x', 149 - prefix.Length - 5) + Password;
        (prefix + message).IndexOf(Password, StringComparison.Ordinal).Should().Be(144);
        var text = ReadinessFaultText.Describe(new InvalidOperationException(message), Password);

        text.Should().NotContain(Password).And.NotContain(Password[..5]);
    }

    [Fact]
    public async Task AC27_WindowsConfirmationFault_ReportsRedactedEvidence_AndClosesSession()
    {
        var clock = new FakeTimeProvider();
        var logger = new CapturingLogger<HyperVManager>();
        var powerShellHost = new Mock<IPowerShellHost>(MockBehavior.Strict);
        powerShellHost.Setup(host => host.InvokeAsync(It.Is<string>(script => script.Contains("New-PSSession")),
                It.IsAny<IDictionary<string, object?>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PowerShellHostResult(true, new object?[] { "HVMCP_AUTHENTICATED" }, string.Empty, 0));
        powerShellHost.Setup(host => host.InvokeAsync(It.Is<string>(script => script.Contains("Invoke-Command")),
                It.IsAny<IDictionary<string, object?>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException($"Windows confirmation failed for {Password}"));
        powerShellHost.Setup(host => host.InvokeAsync(It.Is<string>(script => script.Contains("Remove-PSSession")),
                It.IsAny<IDictionary<string, object?>?>(), CancellationToken.None))
            .ReturnsAsync(new PowerShellHostResult(true, Array.Empty<object?>(), string.Empty, 0));
        var manager = BuildManager(new FixedProbe(new GuestRoutingHint(GuestOsKind.Windows, null, 0)),
            new Mock<ISshExecClientFactory>(MockBehavior.Strict).Object, clock, logger,
            powerShellHost: powerShellHost.Object);

        var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(() =>
            manager.WaitForReadyAsync(HostId, VmId, new ReadinessBudget(300, clock), Username, Password)
                .WaitAsync(HangGuard));

        failure.Message.Should().Contain(VmId).And.Contain("observation failed")
            .And.NotContain("wait budget exhausted").And.NotContain("the cause is unknown")
            .And.Contain("Observation failed: InvalidOperationException: Windows confirmation failed for")
            .And.NotContain(Password);
        new ErrorMapper().MapException(failure).ErrorCode.Should().Be(ErrorCodes.ReadinessNotReached);
        var entry = logger.Entries.Should().ContainSingle(log => log.Level == LogLevel.Warning).Which;
        entry.FormattedMessage.Should().Contain(VmId)
            .And.Contain("InvalidOperationException: Windows confirmation failed for").And.NotContain(Password);
        entry.Exception.Should().BeNull();
        powerShellHost.VerifyAll();
        powerShellHost.Verify(host => host.InvokeAsync(It.Is<string>(script => script.Contains("Remove-PSSession")),
            It.IsAny<IDictionary<string, object?>?>(), CancellationToken.None), Times.Once);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task TerminalConfirmationFault_AtOrAfterExpiry_KeepsFaultEvidenceAndLogsOnce(int elapsedSeconds)
    {
        var clock = new FakeTimeProvider();
        var logger = new CapturingLogger<HyperVManager>();
        var client = new Mock<ISshExecClient>(MockBehavior.Strict);
        client.Setup(value => value.ExecuteReadinessCommandAsync("echo HVMCP_READY", It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                clock.Advance(TimeSpan.FromSeconds(elapsedSeconds));
                throw new InvalidOperationException($"late confirmation failed for {Password}");
            });
        client.Setup(value => value.Dispose());
        var factory = new Mock<ISshExecClientFactory>(MockBehavior.Strict);
        factory.Setup(value => value.ConnectAsync(LinuxHint.SshHost!, LinuxHint.SshPort, Username, Password,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var budget = new ReadinessBudget(10, clock);
        var manager = BuildManager(new FixedProbe(LinuxHint), factory.Object, clock, logger);

        var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(() =>
            manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password).WaitAsync(HangGuard));

        failure.Message.Should().Contain("wait budget exhausted")
            .And.Contain("Observation failed: InvalidOperationException: late confirmation failed for")
            .And.NotContain(Password).And.NotContain("the cause is unknown");
        new ErrorMapper().MapException(failure).ErrorCode.Should().Be(ErrorCodes.ReadinessNotReached);
        budget.Remaining.Should().BeLessThanOrEqualTo(TimeSpan.Zero);
        var entry = logger.Entries.Should().ContainSingle(log => log.Level == LogLevel.Warning).Which;
        entry.FormattedMessage.Should().Contain(VmId)
            .And.Contain("InvalidOperationException: late confirmation failed for").And.NotContain(Password);
        entry.Exception.Should().BeNull();
        factory.VerifyAll();
        client.Verify(value => value.ExecuteReadinessCommandAsync("echo HVMCP_READY", It.IsAny<CancellationToken>()),
            Times.Once);
        client.Verify(value => value.Dispose(), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC29_RouteResolutionFault_RedactsReplyAndLog_WithOrWithoutRemainingBudget(bool expireBudget)
    {
        var clock = new FakeTimeProvider();
        var logger = new CapturingLogger<HyperVManager>();
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Password));
        var manager = BuildManager(new EndpointOnlyProbe(), new Mock<ISshExecClientFactory>(MockBehavior.Strict).Object,
            clock, logger, bannerProbe: (_, _, _) =>
            {
                if (expireBudget)
                    clock.Advance(TimeSpan.FromSeconds(10));
                throw new ArgumentException($"banner failed for {Password} ({base64})");
            });

        var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(() =>
            manager.WaitForReadyAsync(HostId, VmId, new ReadinessBudget(10, clock), Username, Password)
                .WaitAsync(HangGuard));

        failure.Message.Should().Contain(expireBudget ? "wait budget exhausted" : "observation failed")
            .And.Contain("Observation failed: ArgumentException: banner failed for")
            .And.Contain("the cause is not established").And.NotContain("the cause is unknown");
        new ErrorMapper().MapException(failure).ErrorCode.Should().Be(ErrorCodes.ReadinessNotReached);
        var entry = logger.Entries.Should().ContainSingle(log => log.Level == LogLevel.Warning).Which;
        entry.FormattedMessage.Should().Contain(VmId).And.Contain("ArgumentException: banner failed for");
        foreach (var text in new[] { failure.Message, entry.FormattedMessage })
            text.Should().NotContain(Password).And.NotContain(base64);
        entry.Exception.Should().BeNull();
    }

    private sealed class BlankMessageException : Exception
    {
        public override string Message => " ";
    }
}
