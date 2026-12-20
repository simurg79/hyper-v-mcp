using System.Threading.Channels;
using FluentAssertions;
using HyperV.Mcp.Server.Configuration;
using HyperV.Mcp.Server.Infrastructure;
using HyperV.Mcp.Server.Models;
using HyperV.Mcp.Server.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace HyperV.Mcp.Server.Tests.Runtime;

[Trait("Category", "Runtime")]
public sealed class Issue417KvpProbeDiagnosticsRealSeamTests
{
    private const string VmId = "12345678-1234-1234-1234-123456789abc";
    private const string ErrorMarker = "<#KVPERR#>Microsoft.Management.Infrastructure.CimException|InvalidNamespace|Invalid namespace";
    private const string StderrReplay = "Get-CimInstance: C:\\Temp\\hvmcp-secret-path.ps1:3\n"
        + "Line |\n   3 | Get-CimInstance -Namespace missing\n     | Invalid namespace";

    [Theory]
    [InlineData("timeout", "OS detection failed: timed out after 10s", "reason unavailable")]
    [InlineData("marker", "OS detection failed: query failed", "InvalidNamespace: Invalid namespace")]
    [InlineData("stderr", "OS detection failed: query failed", "reason unavailable")]
    [InlineData("exception", "OS detection failed: query failed", "reason unavailable")]
    [InlineData("empty", "Guest OS identity pending", "query succeeded but returned no OS identity fields")]
    [InlineData("blank", "Guest OS identity inconclusive", "did not establish the OS")]
    [InlineData("malformed", "OS detection failed: query failed", "reason unavailable")]
    public async Task UndeterminedOutcomes_SurviveRetryDelay_AndFailClosed(
        string fixture, string expectedObservation, string expectedReason)
    {
        var harness = new ReadinessHarness();
        harness.Executor.Kvp = (_, _) => fixture == "exception"
            ? throw new InvalidOperationException("private-exception-message")
            : Fixture(fixture);

        var failure = await harness.FinishFailureAsync();

        failure.Message.Should().Contain(VmId).And.Contain("guest OS determination")
            .And.Contain("Last OS detection observation: " + expectedObservation).And.Contain(expectedReason)
            .And.NotContain(" null").And.NotContain("private-exception-message")
            .And.NotContain("InvalidOperationException").And.NotContain("hvmcp-secret-path")
            .And.NotContain("Get-CimInstance:").And.NotContain("Line |");
        harness.Budget.LastObservation.Should().NotEndWith(" ").And.NotContain(" null");
        if (fixture == "exception")
            failure.Message.Should().NotContain("exit code");
        if (fixture is "marker" or "stderr")
            failure.Message.Should().Contain("exit code 1");
        if (fixture is not "empty")
            failure.Message.Should().NotContain("identity pending");
        else
            failure.Message.Should().Contain("retry after further boot progress");
        harness.Budget.Elapsed.Should().Be(TimeSpan.FromSeconds(5));
        harness.Budget.Boundaries.Last().Should().Be(new ReadinessBoundary("retry", TimeSpan.FromSeconds(5), false));
        harness.Executor.Queries.Where(query => query.Step is "kvp" or "kvp-retry")
            .Select(query => query.Timeout).Should().OnlyContain(timeout => timeout == 10);
        harness.AssertNoTransport();
        new ErrorMapper().MapException(failure).ErrorCode.Should().Be(ErrorCodes.ReadinessNotReached);
    }

    [Fact]
    public async Task RealExecutor_NonexistentCimNamespace_UsesProductionCatchMarker()
    {
        var realExecutor = new PowerShellExecutor(NullLogger<PowerShellExecutor>.Instance);
        var executor = new NamespaceExecutor(realExecutor);
        var probe = BuildProbe(executor);

        var outcome = await probe.ProbeOutcomeAsync("local", VmId, 10, CancellationToken.None);

        outcome.Kind.Should().Be(GuestOsProbeOutcomeKind.Failed);
        outcome.ExitCode.Should().Be(1);
        outcome.Reason.Should().Contain("InvalidNamespace").And.NotContain(".ps1").And.NotContain("hvmcp-");
        outcome.Reason!.Length.Should().BeLessThanOrEqualTo(200);
        executor.Result!.Stdout.Should().Contain("<#KVPERR#>");
    }

    [Theory]
    [InlineData("stderr")]
    [InlineData("exception")]
    [InlineData("malformed")]
    public async Task MarkerlessFailures_NeverInferAReason(string fixture)
    {
        var executor = new ProbeExecutor
        {
            Kvp = (_, _) => fixture == "exception"
                ? throw new InvalidOperationException("private-exception-message") : Fixture(fixture),
        };
        var outcome = await BuildProbe(executor).ProbeOutcomeAsync("local", VmId, 10, CancellationToken.None);
        outcome.Kind.Should().Be(GuestOsProbeOutcomeKind.Failed);
        outcome.Reason.Should().BeNull();
        if (fixture == "exception")
            outcome.ExitCode.Should().BeNull();
    }

    [Fact]
    public async Task MarkerReason_IsSingleLineControlFreeAndBounded()
    {
        var executor = new ProbeExecutor
        {
            Kvp = (_, _) => new PowerShellResult
            {
                ExitCode = 1,
                Stdout = ErrorMarker + "\t  private\u0001" + new string('x', 250),
            },
        };
        var outcome = await BuildProbe(executor).ProbeOutcomeAsync("local", VmId, 10, CancellationToken.None);
        outcome.Reason.Should().StartWith("InvalidNamespace: Invalid namespace private")
            .And.EndWith("…").And.NotContain("\t").And.NotContain("\u0001").And.NotContain("  ");
        outcome.Reason!.Length.Should().Be(200);
    }

    [Theory]
    [InlineData("kvp")]
    [InlineData("kvp-retry")]
    public async Task NearlyExpiredBudget_StillPassesTenSeconds_AndLetsQueryFinish(string targetStep)
    {
        var harness = new ReadinessHarness();
        if (targetStep == "kvp")
            harness.Clock.Advance(TimeSpan.FromSeconds(4.9));
        harness.Executor.Kvp = (step, token) =>
        {
            if (step == "endpoint" && targetStep == "kvp-retry")
                harness.Clock.Advance(TimeSpan.FromSeconds(4.65));
            if (step == targetStep)
            {
                harness.Budget.Remaining.TotalSeconds.Should().BeApproximately(0.1, 0.001);
                harness.Clock.Advance(TimeSpan.FromSeconds(1));
                token.IsCancellationRequested.Should().BeFalse("budget expiry must not cancel a started query");
            }
            return Fixture("timeout");
        };

        var failure = await harness.FinishFailureAsync();

        harness.Executor.Queries.Single(query => query.Step == targetStep).Timeout.Should().Be(10);
        harness.Budget.Elapsed.TotalSeconds.Should().BeApproximately(5.9, 0.001);
        harness.Budget.Boundaries.Last().Step.Should().Be(targetStep == "kvp" ? "endpoint" : "routing");
        harness.Budget.Boundaries.Last().Allowed.Should().BeFalse();
        failure.Message.Should().Contain("timed out after 10s").And.Contain("reason unavailable").And.NotContain(" null");
        harness.Budget.LastObservation.Should().NotEndWith(" ").And.NotContain(" null");
        harness.AssertNoTransport();
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("blank")]
    [InlineData("marker")]
    public async Task NonDeterminedKvp_StillAllowsVmScopedSshBannerDetermination(string fixture)
    {
        var harness = new ReadinessHarness(bannerResponds: true);
        harness.Executor.Kvp = (step, _) => step == "endpoint"
            ? new PowerShellResult { Stdout = Item("NetworkAddressIPv4", "10.0.0.5") } : Fixture(fixture);
        var result = await harness.Manager.WaitForReadyAsync("local", VmId, harness.Budget, "user", "pass");
        result.State.Should().Be("Running");
        harness.Budget.LastOsDetectionObservation.Should().BeNull();
        harness.Budget.UnmetStep.Should().BeNull();
        harness.Ssh.Connections.Should().ContainSingle();
        harness.Ssh.LastClient!.Commands.Should().ContainSingle().Which.Should().Be("echo HVMCP_READY");
        harness.Ssh.LastClient.DisposeCount.Should().Be(1);
        harness.Host.Invocations.Should().BeEmpty();
        harness.Hints.TryGet("local", VmId, out var hint).Should().BeTrue();
        hint!.GuestOs.Should().Be(GuestOsKind.Linux);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterQuery_ReplacesFailureWithPending_ThenMayDetermine(bool eventuallyDetermined)
    {
        var harness = new ReadinessHarness();
        harness.Executor.Kvp = (step, _) =>
        {
            if (harness.Budget.Elapsed == TimeSpan.Zero && step == "kvp")
                return Fixture("timeout");
            if (eventuallyDetermined && harness.Budget.Elapsed >= TimeSpan.FromSeconds(3.25))
                return new PowerShellResult { Stdout = Item("OSName", "Linux") + Item("NetworkAddressIPv4", "10.0.0.5") };
            return Fixture("empty");
        };
        var waiting = harness.Manager.WaitForReadyAsync("local", VmId, harness.Budget, "user", "pass");
        await harness.Clock.AdvanceNextDelayAsync();
        await harness.Clock.NextDelayAsync();
        harness.Budget.LastOsDetectionObservation.Should().StartWith("Guest OS identity pending");
        harness.Clock.Advance(TimeSpan.FromSeconds(3));
        if (eventuallyDetermined)
        {
            await waiting.WaitAsync(TimeSpan.FromSeconds(60));
            harness.Budget.Elapsed.Should().Be(TimeSpan.FromSeconds(3.25));
            harness.Budget.LastOsDetectionObservation.Should().BeNull();
            harness.Ssh.Connections.Should().ContainSingle();
        }
        else
        {
            await harness.DriveAsync(waiting);
            var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(() => waiting);
            failure.Message.Should().Contain("Guest OS identity pending").And.NotContain("OS detection failed");
            harness.AssertNoTransport();
        }
    }

    [Fact]
    public async Task LegacyProbe_MixedValidAndMalformedItems_StillDeterminesWithTwoSecondTimeout()
    {
        var executor = new ProbeExecutor
        {
            Kvp = (_, _) => new PowerShellResult { Stdout = "<#KVPITEM#>not-xml" + Item("OSName", "Windows 10 Pro") },
        };
        var hint = await BuildProbe(executor).ProbeAsync("local", VmId, CancellationToken.None);
        hint!.GuestOs.Should().Be(GuestOsKind.Windows);
        executor.Queries.Should().ContainSingle().Which.Timeout.Should().Be(2);
    }

    [Theory]
    [InlineData("empty", GuestOsProbeOutcomeKind.Pending)]
    [InlineData("blank", GuestOsProbeOutcomeKind.Inconclusive)]
    public async Task MixedMalformedAndValidItems_KeepNonDeterminedClassification(string fixture, GuestOsProbeOutcomeKind kind)
    {
        var executor = new ProbeExecutor
        {
            Kvp = (_, _) => new PowerShellResult
            {
                Stdout = "<#KVPITEM#>broken" + (fixture == "empty" ? Item("Other", "value") : Fixture(fixture).Stdout),
            },
        };
        var outcome = await BuildProbe(executor).ProbeOutcomeAsync("local", VmId, 10, CancellationToken.None);
        outcome.Kind.Should().Be(kind);
    }

    [Fact]
    public async Task FailedDetection_ThenHeartbeatLost_DoesNotMislabelExpiry()
    {
        var harness = new ReadinessHarness();
        harness.Executor.Kvp = (_, _) => Fixture("marker");
        var waiting = harness.Manager.WaitForReadyAsync("local", VmId, harness.Budget, "user", "pass");
        await harness.Clock.AdvanceNextDelayAsync();
        await harness.Clock.NextDelayAsync();
        harness.Executor.HeartbeatOk = false;
        harness.Clock.Advance(TimeSpan.FromSeconds(3));
        await harness.DriveAsync(waiting);
        var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(() => waiting);
        harness.Budget.LastOsDetectionObservation.Should().Contain("InvalidNamespace");
        failure.Message.Should().Contain("heartbeat is not OK").And.NotContain("guest OS determination")
            .And.NotContain("Last OS detection observation").And.NotContain("InvalidNamespace").And.NotContain(" null");
        harness.Budget.LastObservation.Should().NotEndWith(" ");
        harness.AssertNoTransport();
    }

    [Fact]
    public async Task NonLocalHost_FailsWithoutQueryOrReason()
    {
        var options = Options();
        options.Hosts["local"].ComputerName = "remote-host";
        var executor = new ProbeExecutor();
        var probe = new KvpGuestOsProbe(executor, new HostResolver(options), NullLogger<KvpGuestOsProbe>.Instance);
        var outcome = await probe.ProbeOutcomeAsync("local", VmId, 10, CancellationToken.None);
        outcome.Should().Be(new GuestOsProbeOutcome(GuestOsProbeOutcomeKind.Failed));
        executor.Queries.Should().BeEmpty();
    }

    [Fact]
    public async Task CallerCancellation_IsRethrownEvenWhenExecutorReturnsCancelledResult()
    {
        using var cancellation = new CancellationTokenSource();
        var executor = new ProbeExecutor
        {
            Kvp = (_, _) =>
            {
                cancellation.Cancel();
                return new PowerShellResult { Cancelled = true };
            },
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BuildProbe(executor).ProbeOutcomeAsync("local", VmId, 10, cancellation.Token));
    }

    [Theory]
    [InlineData("marker", "InvalidNamespace: Invalid namespace")]
    [InlineData("empty", "Guest OS identity pending")]
    public async Task FinalFailure_StatesOsDetectionObservationExactlyOnce(string fixture, string observationText)
    {
        var harness = new ReadinessHarness();
        harness.Executor.Kvp = (_, _) => Fixture(fixture);

        var failure = await harness.FinishFailureAsync();

        var occurrences = failure.Message.Split(observationText).Length - 1;
        occurrences.Should().Be(1, "message was: {0}", failure.Message);
    }

    [Fact]
    public async Task LegacyProbe_ExecutorCancellationWithoutCallerCancellation_ReturnsNull()
    {
        var executor = new ProbeExecutor { Kvp = (_, _) => throw new OperationCanceledException() };

        var hint = await BuildProbe(executor).ProbeAsync("local", VmId, CancellationToken.None);

        hint.Should().BeNull();
    }

    [Fact]
    public void Failure_OnlyIncludesOsObservationWhenItIsTheUnmetStep_AndOmitsEmptyParts()
    {
        var budget = new ReadinessBudget { LastOsDetectionObservation = "OS detection failed: reason unavailable.", LastObservation = "" };
        budget.Failure(VmId, "wait budget exhausted").Message.Should().NotContain("Last OS detection observation")
            .And.NotContain("Last observation:").And.NotContain(" null").And.NotContain("  ");
        budget.UnmetStep = ReadinessBudget.GuestOsDeterminationStep;
        budget.Failure(VmId, "wait budget exhausted").Message.Should().Contain("Last OS detection observation: OS detection failed");
    }

    private static string Item(string name, string value) =>
        $"<#KVPITEM#><INSTANCE><PROPERTY NAME=\"Name\"><VALUE>{name}</VALUE></PROPERTY>"
        + $"<PROPERTY NAME=\"Data\"><VALUE>{value}</VALUE></PROPERTY></INSTANCE>";

    private static PowerShellResult Fixture(string name) => name switch
    {
        "timeout" => new() { TimedOut = true, ExitCode = -1 },
        "marker" => new() { ExitCode = 1, Stdout = ErrorMarker },
        "stderr" => new() { ExitCode = 1, Stderr = StderrReplay },
        "blank" => new() { Stdout = Item("OSName", " ") },
        "malformed" => new() { Stdout = "<#KVPITEM#>not-xml" },
        _ => new(),
    };

    private static ServerOptions Options() => new()
    {
        DefaultHostId = "local",
        Hosts = new() { ["local"] = new() { HostId = "local", ComputerName = "localhost", TrustPolicy = "local" } },
    };

    private static KvpGuestOsProbe BuildProbe(IPowerShellExecutor executor) =>
        new(executor, new HostResolver(Options()), NullLogger<KvpGuestOsProbe>.Instance);

    private sealed class ProbeExecutor : IPowerShellExecutor
    {
        internal Func<string, CancellationToken, PowerShellResult> Kvp { get; set; } = (_, _) => new();
        internal ReadinessBudget? Budget { get; set; }
        internal bool HeartbeatOk { get; set; } = true;
        internal List<(string Step, int Timeout)> Queries { get; } = new();

        public Task<PowerShellResult> ExecuteAsync(string script, int timeoutSeconds = 300,
            CancellationToken ct = default, bool allowDump = true)
        {
            if (script.Contains("Get-CimInstance"))
            {
                var step = Budget?.Boundaries.Last().Step ?? "probe";
                Queries.Add((step, timeoutSeconds));
                allowDump.Should().BeFalse();
                return Task.FromResult(Kvp(step, ct));
            }
            return Task.FromResult(new PowerShellResult
            {
                Stdout = script.Contains("Heartbeat") ? (HeartbeatOk ? "HVMCP_HEARTBEAT_OK" : string.Empty)
                    : $$"""{"Id":"{{VmId}}","Name":"readiness-vm","State":"Running","ProcessorCount":2,"MemoryMB":4096}""",
            });
        }
    }

    private sealed class NamespaceExecutor(IPowerShellExecutor executor) : IPowerShellExecutor
    {
        internal PowerShellResult? Result { get; private set; }
        public async Task<PowerShellResult> ExecuteAsync(string script, int timeoutSeconds = 300,
            CancellationToken ct = default, bool allowDump = true)
        {
            Result = await executor.ExecuteAsync(script.Replace(@"root\virtualization\v2", @"root\hvmcp_issue417_missing_namespace"),
                timeoutSeconds, ct, allowDump);
            return Result;
        }
    }

    private sealed class ReadinessHarness
    {
        internal DelayClock Clock { get; } = new();
        internal ReadinessBudget Budget { get; }
        internal ProbeExecutor Executor { get; } = new();
        internal GuestRoutingHintStore Hints { get; } = new();
        internal Mock<IPowerShellHost> Host { get; } = new(MockBehavior.Strict);
        internal ReadinessSshExecClientFactory Ssh { get; } = new();
        internal HyperVManager Manager { get; }

        internal ReadinessHarness(bool bannerResponds = false)
        {
            Budget = new ReadinessBudget(5, Clock);
            Executor.Budget = Budget;
            var options = Options();
            Manager = new HyperVManager(Executor, new HostResolver(options), options, NullLogger<HyperVManager>.Instance,
                new TestIsoInspector(), guestRoutingHintStore: Hints, guestOsProbe: BuildProbe(Executor),
                psHost: Host.Object, sshExecClientFactory: Ssh, readinessClock: Clock,
                readinessBannerProbe: (_, _, _) => Task.FromResult(bannerResponds));
        }

        internal async Task<ReadinessNotReachedException> FinishFailureAsync()
        {
            var waiting = Manager.WaitForReadyAsync("local", VmId, Budget, "user", "pass");
            await DriveAsync(waiting);
            return await Assert.ThrowsAsync<ReadinessNotReachedException>(() => waiting);
        }

        internal async Task DriveAsync(Task waiting)
        {
            while (!waiting.IsCompleted)
            {
                var delay = Clock.NextDelayAsync();
                if (await Task.WhenAny(waiting, delay) == waiting)
                    break;
                Clock.Advance(await delay);
            }
        }

        internal void AssertNoTransport()
        {
            Hints.TryGet("local", VmId, out _).Should().BeFalse();
            Host.Invocations.Should().BeEmpty();
            Ssh.Connections.Should().BeEmpty();
        }

    }

    private sealed class DelayClock : TimeProvider
    {
        private readonly FakeTimeProvider _clock = new();
        private readonly Channel<TimeSpan> _delays = Channel.CreateUnbounded<TimeSpan>();
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        internal void Advance(TimeSpan duration) => _clock.Advance(duration);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _clock.CreateTimer(callback, state, dueTime, period);
            _delays.Writer.TryWrite(dueTime);
            return timer;
        }
        // Real-time hang guard only; full-suite parallel load can delay the producer past a few seconds.
        internal async Task<TimeSpan> NextDelayAsync() =>
            await _delays.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));
        internal async Task AdvanceNextDelayAsync() => Advance(await NextDelayAsync());
    }
}
