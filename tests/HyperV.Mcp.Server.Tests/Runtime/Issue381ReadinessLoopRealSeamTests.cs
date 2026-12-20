using System.Text.Json;
using System.Threading.Channels;
using FluentAssertions;
using HyperV.Mcp.Server.Configuration;
using HyperV.Mcp.Server.Infrastructure;
using HyperV.Mcp.Server.Tests.TestSupport;
using HyperV.Mcp.Server.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace HyperV.Mcp.Server.Tests.Runtime;

/// <summary>Readiness must require fresh login and confirmation within the shared budget. Only transport and OS-observation seams are faked
/// so production loop failures remain visible.</summary>
[Trait("Category", "Runtime")]
public class Issue381ReadinessLoopRealSeamTests
{
    private const string HostId = "local";
    private const string VmId = "12345678-1234-1234-1234-123456789abc";
    private const string Username = "readiness-user";
    private const string Password = "readiness-pass";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    /// <summary>Counts probe calls so suppression after expiry is observable.</summary>
    private sealed class CountingGuestOsProbe : IGuestOsProbe
    {
        private readonly GuestRoutingHint? _hint;

        internal CountingGuestOsProbe(GuestRoutingHint? hint) => _hint = hint;

        internal int ProbeCount { get; private set; }
        internal int EndpointCount { get; private set; }

        public Task<GuestRoutingHint?> ProbeAsync(string hostId, string vmId, CancellationToken ct)
        {
            ProbeCount++;
            return Task.FromResult(_hint);
        }

        public Task<(string SshHost, int SshPort)?> ResolveVmScopedSshEndpointAsync(
            string hostId, string vmId, CancellationToken ct)
        {
            EndpointCount++;
            return Task.FromResult<(string, int)?>(null);
        }
    }

    private static ServerOptions BuildOptions() => new()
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

    private static Mock<IPowerShellExecutor> RunningVmWithHeartbeat()
    {
        var executor = new Mock<IPowerShellExecutor>();
        executor
            .Setup(x => x.ExecuteAsync(It.Is<string>(script => script.Contains("Heartbeat")),
                It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(new PowerShellResult
            {
                ExitCode = 0,
                Stdout = "HVMCP_HEARTBEAT_OK",
                Stderr = string.Empty,
            });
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
        return executor;
    }

    private static HyperVManager BuildManager(
        Mock<IPowerShellExecutor> executor,
        IGuestOsProbe probe,
        IPowerShellHost? psHost,
        ISshExecClientFactory sshFactory,
        TimeProvider clock,
        IGuestRoutingHintStore? hintStore = null,
        Func<string, int, CancellationToken, Task<bool>>? bannerProbe = null,
        ServerOptions? options = null)
    {
        options ??= BuildOptions();
        return new HyperVManager(
            executor.Object,
            new HostResolver(options),
            options,
            NullLogger<HyperVManager>.Instance,
            new TestIsoInspector(),
            guestRoutingHintStore: hintStore ?? new GuestRoutingHintStore(),
            guestOsProbe: probe,
            psHost: psHost,
            sshExecClientFactory: sshFactory,
            readinessClock: clock,
            readinessBannerProbe: bannerProbe);
    }

    [Fact]
    public async Task HeartbeatOk_WithGuestLoginNeverConfirmed_NeverSucceeds_RegardlessOfUptime()
    {
        var clock = new FakeTimeProvider();
        using var pump = new VirtualClockPump(clock, TimeSpan.FromSeconds(5));
        using var host = new ScriptExecutingPowerShellHost();
        host.SetAuthMode("reject");
        var manager = BuildManager(RunningVmWithHeartbeat(),
            new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Windows, null, 0)),
            host, new ReadinessSshExecClientFactory(), clock);

        var act = async () => await manager.WaitForReadyAsync(
            HostId, VmId, new ReadinessBudget(30, clock), Username, Password);

        var thrown = await act.Should().ThrowAsync<ReadinessNotReachedException>();
        thrown.Which.Message.Should().Contain("guest-login readiness was not confirmed");
        host.AuthenticationCount.Should().BeGreaterThan(0,
            "heartbeat alone must never short-circuit the guest-login attempt");
    }

    [Fact]
    public async Task CredentialRejectionUntilExpiry_ReportsBothRecoveryActions_WithoutPickingACause()
    {
        var clock = new FakeTimeProvider();
        using var pump = new VirtualClockPump(clock, TimeSpan.FromSeconds(5));
        using var host = new ScriptExecutingPowerShellHost();
        host.SetAuthMode("reject");
        var manager = BuildManager(RunningVmWithHeartbeat(),
            new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Windows, null, 0)),
            host, new ReadinessSshExecClientFactory(), clock);

        var act = async () => await manager.WaitForReadyAsync(
            HostId, VmId, new ReadinessBudget(30, clock), Username, Password);

        var thrown = await act.Should().ThrowAsync<ReadinessNotReachedException>();
        thrown.Which.Message.Should().Contain(Username)
            .And.Contain("Verify credentials for the image")
            .And.Contain("wait and retry after a recent start")
            .And.Contain("neither cause has been established");
    }

    [Fact]
    public async Task ConfirmedGuestLogin_ReturnsTheVmInfoSuccess()
    {
        var clock = new FakeTimeProvider();
        using var host = new ScriptExecutingPowerShellHost();
        var manager = BuildManager(RunningVmWithHeartbeat(),
            new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Windows, null, 0)),
            host, new ReadinessSshExecClientFactory(), clock);

        var vmInfo = await manager.WaitForReadyAsync(
            HostId, VmId, new ReadinessBudget(300, clock), Username, Password);

        vmInfo.State.Should().Be("Running");
        host.AuthenticationCount.Should().Be(1, "success requires exactly this call's authentication");
        host.ConfirmationCount.Should().Be(1);
        host.CloseCount.Should().Be(1, "the readiness connection must not outlive the call");
    }

    [Fact]
    public async Task LinuxGuest_ConfirmsThroughSsh_WithoutEnteringTheSshSessionStore()
    {
        var clock = new FakeTimeProvider();
        var sshFactory = new ReadinessSshExecClientFactory();
        var manager = BuildManager(RunningVmWithHeartbeat(),
            new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Linux, "10.0.0.5", 22)),
            psHost: null, sshFactory, clock);

        var vmInfo = await manager.WaitForReadyAsync(
            HostId, VmId, new ReadinessBudget(300, clock), Username, Password);

        vmInfo.State.Should().Be("Running");
        sshFactory.Connections.Should().ContainSingle()
            .Which.Should().Contain($"user={Username}");
        sshFactory.LastClient!.Commands.Should().ContainSingle()
            .Which.Should().Be("echo " + ReadinessVerdict.Sentinel);
        sshFactory.LastClient.DisposeCount.Should().Be(1);
    }

    [Fact]
    public async Task Linux_MissingExitStatus_RetriesUntilPositiveConfirmation()
    {
        var clock = new DelayDrivenTimeProvider();
        var budget = new ReadinessBudget(10, clock);
        var factory = new ReadinessSshExecClientFactory { ConfirmMode = "missing-status" };
        var manager = BuildManager(RunningVmWithHeartbeat(),
            new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Linux, "10.0.0.5", 22)),
            psHost: null, factory, clock);

        var waiting = manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password);
        var delay = await clock.NextDelayAsync();
        waiting.IsCompleted.Should().BeFalse();
        var firstClient = factory.LastClient!;
        firstClient.DisposeCount.Should().Be(1);
        factory.ConfirmMode = "ok";
        clock.Advance(delay);

        var result = await waiting.WaitAsync(HangGuard);
        result.State.Should().Be("Running");
        factory.Connections.Should().HaveCount(2);
        factory.LastClient!.Should().NotBeSameAs(firstClient);
        factory.LastClient.DisposeCount.Should().Be(1);
        budget.Elapsed.Should().Be(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData(null, 11)]
    [InlineData(1, 10)]
    [InlineData(1, 11)]
    [InlineData(0, 10)]
    [InlineData(0, 11)]
    public async Task Linux_ConfirmationCompletingAtOrAfterExpiry_RequiresExplicitSuccess(
        int? exitStatus, int elapsedSeconds)
    {
        var clock = new FakeTimeProvider();
        var budget = new ReadinessBudget(10, clock);
        var completion = new TaskCompletionSource<ReadinessCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new Mock<ISshExecClient>(MockBehavior.Strict);
        client.Setup(connection => connection.ExecuteReadinessCommandAsync("echo HVMCP_READY", CancellationToken.None))
            .Returns(completion.Task);
        client.Setup(connection => connection.Dispose());
        var factory = new Mock<ISshExecClientFactory>(MockBehavior.Strict);
        factory.Setup(connection => connection.ConnectAsync("10.0.0.5", 22, Username, Password, CancellationToken.None))
            .ReturnsAsync(client.Object);
        var manager = BuildManager(RunningVmWithHeartbeat(),
            new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Linux, "10.0.0.5", 22)),
            psHost: null, factory.Object, clock);

        var waiting = manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password);
        client.Verify(connection => connection.ExecuteReadinessCommandAsync("echo HVMCP_READY", CancellationToken.None), Times.Once);
        clock.Advance(TimeSpan.FromSeconds(elapsedSeconds));
        waiting.IsCompleted.Should().BeFalse("expiry must not interrupt an in-flight confirmation");
        completion.SetResult(new ReadinessCommandResult(ReadinessVerdict.Sentinel, string.Empty, exitStatus));

        if (exitStatus == 0)
        {
            (await waiting.WaitAsync(HangGuard)).State.Should().Be("Running");
        }
        else
        {
            var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(() => waiting.WaitAsync(HangGuard));
            failure.Message.Should().Contain("wait budget exhausted");
            budget.Boundaries.Last().Should().Be(new ReadinessBoundary("retry-delay", budget.Elapsed, false));
        }
        budget.Boundaries.Should().NotContain(boundary => boundary.Step == "retry-delay-completed");
        factory.Verify(connection => connection.ConnectAsync("10.0.0.5", 22, Username, Password, CancellationToken.None), Times.Once);
        client.Verify(connection => connection.Dispose(), Times.Once);
        client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExhaustedBudgetAtEntry_StartsNoDiscovery_NoAuthentication_AndNoConfirmation()
    {
        var clock = new FakeTimeProvider();
        var budget = new ReadinessBudget(10, clock);
        clock.Advance(TimeSpan.FromSeconds(10));

        using var host = new ScriptExecutingPowerShellHost();
        var probe = new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Windows, null, 0));
        var manager = BuildManager(RunningVmWithHeartbeat(), probe, host,
            new ReadinessSshExecClientFactory(), clock);

        var act = async () => await manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password);

        await act.Should().ThrowAsync<ReadinessNotReachedException>();
        probe.ProbeCount.Should().Be(0, "no discovery may start after expiry");
        probe.EndpointCount.Should().Be(0);
        host.AuthenticationCount.Should().Be(0, "no authentication may start after expiry");
        host.ConfirmationCount.Should().Be(0);
    }

    [Fact]
    public async Task PopulatedRoutingHint_SkipsTheGuestOsProbeEntirely()
    {
        var clock = new FakeTimeProvider();
        var hintStore = new GuestRoutingHintStore();
        hintStore.Record(HostId, VmId, new GuestRoutingHint(GuestOsKind.Windows, null, 0));

        using var host = new ScriptExecutingPowerShellHost();
        var probe = new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Windows, null, 0));
        var manager = BuildManager(RunningVmWithHeartbeat(), probe, host,
            new ReadinessSshExecClientFactory(), clock, hintStore);

        var budget = new ReadinessBudget(300, clock) { UnmetStep = ReadinessBudget.GuestOsDeterminationStep };
        await manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password);

        budget.UnmetStep.Should().BeNull("a known hint must clear any pending determination diagnostic");
        probe.ProbeCount.Should().Be(0, "a populated hint must short-circuit discovery");
        probe.EndpointCount.Should().Be(0);
    }

    [Fact]
    public async Task DeterminedRoute_IsRecordedIntoTheSharedHintStore_AndTheProbeIsBudgetGuarded()
    {
        var clock = new FakeTimeProvider();
        var hintStore = new GuestRoutingHintStore();
        using var host = new ScriptExecutingPowerShellHost();
        var budget = new ReadinessBudget(300, clock);
        var manager = BuildManager(RunningVmWithHeartbeat(),
            new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Windows, null, 0)),
            host, new ReadinessSshExecClientFactory(), clock, hintStore);

        await manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password);

        hintStore.TryGet(HostId, VmId, out var recorded).Should().BeTrue(
            "the route readiness determined must reach the shared store, not an isolated one");
        recorded!.GuestOs.Should().Be(GuestOsKind.Windows);
        budget.Boundaries.Select(boundary => boundary.Step).Should().ContainInOrder("classification", "kvp");
    }

    [Fact]
    public async Task UndeterminableGuest_OmittedBudget_RemainsPendingUntilDefaultExpiry()
    {
        var clock = new DelayDrivenTimeProvider();
        using var host = new ScriptExecutingPowerShellHost();
        var hints = new GuestRoutingHintStore();
        var sshFactory = new ReadinessSshExecClientFactory();
        var executor = RunningVmWithHeartbeat();
        var manager = BuildManager(executor, new CountingGuestOsProbe(hint: null), host, sshFactory, clock, hints);
        var options = BuildOptions();
        using var concurrencyGate = new ConcurrencyGate(options);
        var dispatcher = new ToolDispatcher(manager, Mock.Of<ICommandExecutor>(), Mock.Of<IFileTransferService>(),
            Mock.Of<ICheckpointManager>(), new HostResolver(options), new ErrorMapper(), concurrencyGate,
            executor.Object, Mock.Of<IPowerShellDirectChannel>(), options, readinessClock: clock);

        var started = clock.GetTimestamp();
        var waiting = dispatcher.DispatchAsync("vm_wait_ready", new Dictionary<string, object?>
        {
            ["vmId"] = VmId,
            ["username"] = Username,
            ["password"] = Password,
        });
        while (clock.GetElapsedTime(started) < TimeSpan.FromSeconds(300))
        {
            var nextDelay = clock.NextDelayAsync();
            if (await Task.WhenAny(waiting, nextDelay) == waiting)
                break;
            clock.Advance(await nextDelay);
            hints.TryGet(HostId, VmId, out _).Should().BeFalse();
            host.InvokedScripts.Should().BeEmpty();
            sshFactory.Connections.Should().BeEmpty();
        }

        var response = JsonSerializer.Deserialize<McpToolResponse>(await waiting.WaitAsync(HangGuard))!;
        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be(ErrorCodes.ReadinessNotReached);
        response.Error.Should().Contain(VmId).And.Contain(ReadinessBudget.GuestOsDeterminationStep)
            .And.Contain("Elapsed: 300.000s").And.Contain("Requested wait budget: 300s")
            .And.Contain("effective wait budget: 300s").And.Contain("retry after further boot progress");
    }

    [Fact]
    public async Task PendingIdentity_AfterRestore_RetriesThenAuthenticatesAndConfirms()
    {
        var clock = new DelayDrivenTimeProvider();
        var budget = new ReadinessBudget(20, clock);
        var hints = new GuestRoutingHintStore();
        using var host = new ScriptExecutingPowerShellHost();
        var sshFactory = new ReadinessSshExecClientFactory();
        var probe = new Mock<IGuestOsProbe> { CallBase = true };
        probe.Setup(value => value.ProbeAsync(HostId, VmId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => budget.Elapsed >= TimeSpan.FromSeconds(6.5)
                ? new GuestRoutingHint(GuestOsKind.Windows, null, 0) : null);
        probe.Setup(value => value.ResolveVmScopedSshEndpointAsync(HostId, VmId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string, int)?)null);
        var manager = BuildManager(RunningVmWithHeartbeat(), probe.Object, host, sshFactory, clock, hints);

        var waiting = manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password);
        foreach (var expectedDelay in new[] { 0.25, 3, 0.25, 3 })
        {
            host.InvokedScripts.Should().BeEmpty();
            sshFactory.Connections.Should().BeEmpty();
            hints.TryGet(HostId, VmId, out _).Should().BeFalse();
            var nextDelay = clock.NextDelayAsync();
            if (await Task.WhenAny(waiting, nextDelay) == waiting)
                break;
            var delay = await nextDelay;
            delay.Should().Be(TimeSpan.FromSeconds(expectedDelay));
            clock.Advance(delay);
        }
        var result = await waiting.WaitAsync(HangGuard);

        result.State.Should().Be("Running");
        budget.Elapsed.Should().Be(TimeSpan.FromSeconds(6.5));
        budget.Boundaries.Where(boundary => boundary.Step == "classification")
            .Select(boundary => boundary.Elapsed.TotalSeconds).Should().Equal(0, 3.25, 6.5);
        budget.Boundaries.Should().Contain(boundary => boundary.Step == "authentication" &&
            boundary.Elapsed == TimeSpan.FromSeconds(6.5));
        host.AuthenticationCount.Should().Be(1);
        host.ConfirmationCount.Should().Be(1);
        host.CloseCount.Should().Be(1);
        hints.TryGet(HostId, VmId, out var hint).Should().BeTrue();
        hint!.GuestOs.Should().Be(GuestOsKind.Windows);
        budget.UnmetStep.Should().BeNull();
        sshFactory.Connections.Should().BeEmpty();
    }

    [Theory]
    [InlineData("kvp", "endpoint")]
    [InlineData("endpoint", "classification-settle")]
    [InlineData("banner", "classification-settle")]
    [InlineData("classification-settle", "kvp-retry")]
    [InlineData("kvp-retry", "routing")]
    public async Task FirstDeterminationAttempt_ExpiryNamesUnmetStep_AndStartsNoNextWork(
        string expiringStep, string refusedStep)
    {
        var clock = new DelayDrivenTimeProvider();
        var budget = new ReadinessBudget(1, clock);
        var hints = new GuestRoutingHintStore();
        using var host = new ScriptExecutingPowerShellHost();
        var sshFactory = new ReadinessSshExecClientFactory();
        var calls = new List<string>();
        var probe = new Mock<IGuestOsProbe> { CallBase = true };
        probe.Setup(value => value.ProbeAsync(HostId, VmId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var step = budget.Boundaries.Last().Step;
                calls.Add(step);
                if (step == expiringStep)
                    clock.Advance(budget.Remaining);
                return (GuestRoutingHint?)null;
            });
        probe.Setup(value => value.ResolveVmScopedSshEndpointAsync(HostId, VmId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                calls.Add("endpoint");
                if (expiringStep == "endpoint")
                    clock.Advance(budget.Remaining);
                if (expiringStep == "classification-settle")
                    clock.Advance(TimeSpan.FromMilliseconds(900));
                return expiringStep == "banner" ? ("10.0.0.5", 22) : ((string, int)?)null;
            });
        Task<bool> BannerProbe(string hostname, int port, CancellationToken cancellationToken)
        {
            calls.Add("banner");
            clock.Advance(budget.Remaining);
            return Task.FromResult(false);
        }
        var manager = BuildManager(RunningVmWithHeartbeat(), probe.Object, host, sshFactory, clock, hints, BannerProbe);

        var waiting = manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password);
        if (expiringStep is "classification-settle" or "kvp-retry")
            await clock.AdvanceNextDelayAsync();
        var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(
            () => waiting.WaitAsync(HangGuard));

        failure.Message.Should().Contain(VmId).And.Contain(ReadinessBudget.GuestOsDeterminationStep)
            .And.Contain("Elapsed: 1.000s").And.Contain("effective wait budget: 1s")
            .And.Contain("retry after further boot progress");
        new ErrorMapper().MapException(failure).ErrorCode.Should().Be(ErrorCodes.ReadinessNotReached);
        budget.Boundaries.Last().Should().Be(new ReadinessBoundary(refusedStep, TimeSpan.FromSeconds(1), false));
        budget.Boundaries.Should().NotContain(boundary => boundary.Step == "retry-delay");
        calls.Should().Equal(expiringStep switch
        {
            "kvp" => new[] { "kvp" },
            "banner" => new[] { "kvp", "endpoint", "banner" },
            "kvp-retry" => new[] { "kvp", "endpoint", "kvp-retry" },
            _ => new[] { "kvp", "endpoint" },
        });
        hints.TryGet(HostId, VmId, out _).Should().BeFalse();
        host.InvokedScripts.Should().BeEmpty();
        sshFactory.Connections.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task PendingIdentity_LateDetermination_DoesNotRestartBudgetOrAuthenticate(int overrunSeconds)
    {
        var clock = new DelayDrivenTimeProvider();
        var budget = new ReadinessBudget(10, clock);
        using var host = new ScriptExecutingPowerShellHost();
        var sshFactory = new ReadinessSshExecClientFactory();
        var hints = new GuestRoutingHintStore();
        var probe = new Mock<IGuestOsProbe> { CallBase = true };
        probe.Setup(value => value.ProbeAsync(HostId, VmId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (budget.Elapsed < TimeSpan.FromSeconds(6.5))
                    return null;
                clock.Advance(budget.Remaining + TimeSpan.FromSeconds(overrunSeconds));
                return new GuestRoutingHint(GuestOsKind.Windows, null, 0);
            });
        probe.Setup(value => value.ResolveVmScopedSshEndpointAsync(HostId, VmId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string, int)?)null);
        var manager = BuildManager(RunningVmWithHeartbeat(), probe.Object, host, sshFactory, clock, hints);

        var waiting = manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password);
        foreach (var expectedDelay in new[] { 0.25, 3, 0.25, 3 })
            (await clock.AdvanceNextDelayAsync()).Should().Be(TimeSpan.FromSeconds(expectedDelay));
        var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(
            () => waiting.WaitAsync(HangGuard));

        failure.Message.Should().NotContain(ReadinessBudget.GuestOsDeterminationStep).And.Contain("effective wait budget: 10s");
        new ErrorMapper().MapException(failure).ErrorCode.Should().Be(ErrorCodes.ReadinessNotReached);
        budget.Elapsed.Should().Be(TimeSpan.FromSeconds(10 + overrunSeconds));
        budget.UnmetStep.Should().BeNull();
        budget.Boundaries.Last().Should().Be(new ReadinessBoundary("routing", budget.Elapsed, false));
        hints.TryGet(HostId, VmId, out _).Should().BeTrue();
        host.InvokedScripts.Should().BeEmpty();
        sshFactory.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task PendingIdentity_CancellationRetainsItsOutcome_WithoutTransport()
    {
        var clock = new DelayDrivenTimeProvider();
        var budget = new ReadinessBudget(10, clock);
        using var host = new ScriptExecutingPowerShellHost();
        using var cancellation = new CancellationTokenSource();
        var sshFactory = new ReadinessSshExecClientFactory();
        var manager = BuildManager(RunningVmWithHeartbeat(), new CountingGuestOsProbe(null), host, sshFactory, clock);

        var waiting = manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password, cancellation.Token);
        await clock.AdvanceNextDelayAsync();
        (await clock.NextDelayAsync()).Should().Be(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        var failure = await Assert.ThrowsAsync<OperationCanceledException>(
            () => waiting.WaitAsync(HangGuard));

        failure.CancellationToken.Should().Be(cancellation.Token);
        budget.UnmetStep.Should().Be(ReadinessBudget.GuestOsDeterminationStep);
        host.InvokedScripts.Should().BeEmpty();
        sshFactory.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task PendingIdentity_ThenHeartbeatLost_ExpiryDoesNotNameGuestOsDetermination()
    {
        var clock = new DelayDrivenTimeProvider();
        var budget = new ReadinessBudget(5, clock);
        using var host = new ScriptExecutingPowerShellHost();
        var sshFactory = new ReadinessSshExecClientFactory();
        var executor = RunningVmWithHeartbeat();
        var heartbeatCalls = 0;
        executor
            .Setup(x => x.ExecuteAsync(It.Is<string>(script => script.Contains("Heartbeat")),
                It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(() => new PowerShellResult
            {
                ExitCode = 0,
                Stdout = ++heartbeatCalls == 1 ? "HVMCP_HEARTBEAT_OK" : string.Empty,
                Stderr = string.Empty,
            });
        var manager = BuildManager(executor, new CountingGuestOsProbe(null), host, sshFactory, clock);

        var waiting = manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password);
        while (!waiting.IsCompleted)
        {
            var nextDelay = clock.NextDelayAsync();
            if (await Task.WhenAny(waiting, nextDelay) == waiting)
                break;
            clock.Advance(await nextDelay);
        }
        var failure = await Assert.ThrowsAsync<ReadinessNotReachedException>(
            () => waiting.WaitAsync(HangGuard));

        heartbeatCalls.Should().BeGreaterThan(1, "the expiry must follow a heartbeat-not-OK iteration");
        failure.Message.Should().NotContain(ReadinessBudget.GuestOsDeterminationStep,
            "the unmet step at expiry is heartbeat, not guest OS determination")
            .And.Contain("heartbeat is not OK");
        host.InvokedScripts.Should().BeEmpty();
        sshFactory.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task DeterminedWindows_OnLinuxProfileWithoutEndpoint_PreservesSpecificRefusal()
    {
        var clock = new FakeTimeProvider();
        var budget = new ReadinessBudget(10, clock);
        var options = BuildOptions();
        options.Hosts[HostId].GuestOs = "linux";
        options.Hosts[HostId].SshPort = 0;
        using var host = new ScriptExecutingPowerShellHost();
        var sshFactory = new ReadinessSshExecClientFactory();
        var manager = BuildManager(RunningVmWithHeartbeat(),
            new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Windows, null, 0)),
            host, sshFactory, clock, options: options);

        var failure = await Assert.ThrowsAsync<SshSessionOpenException>(() =>
            manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password));

        failure.Message.Should().Be(
            $"Failed to open an SSH session to the Linux guest '{VmId}': no reachable SSH endpoint is configured.");
        new ErrorMapper().MapException(failure).ErrorCode.Should().Be(ErrorCodes.SessionFailed);
        budget.UnmetStep.Should().BeNull();
        host.InvokedScripts.Should().BeEmpty();
        sshFactory.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task KnownLinuxWithoutEndpoint_StillReturnsSessionFailed()
    {
        var clock = new FakeTimeProvider();
        using var host = new ScriptExecutingPowerShellHost();
        var sshFactory = new ReadinessSshExecClientFactory();
        var manager = BuildManager(RunningVmWithHeartbeat(),
            new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Linux, null, 0)), host, sshFactory, clock);

        var failure = await Assert.ThrowsAsync<GuestRoutingUnavailableException>(() =>
            manager.WaitForReadyAsync(HostId, VmId, new ReadinessBudget(10, clock), Username, Password));

        failure.Message.Should().Contain("Linux guest").And.Contain("no reachable SSH endpoint");
        new ErrorMapper().MapException(failure).ErrorCode.Should().Be(ErrorCodes.SessionFailed);
        host.InvokedScripts.Should().BeEmpty();
        sshFactory.Connections.Should().BeEmpty();
    }

    private sealed class DelayDrivenTimeProvider : TimeProvider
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

        internal async Task<TimeSpan> NextDelayAsync() =>
            await _delays.Reader.ReadAsync().AsTask().WaitAsync(HangGuard);

        internal async Task<TimeSpan> AdvanceNextDelayAsync()
        {
            var delay = await NextDelayAsync();
            Advance(delay);
            return delay;
        }
    }

    [Fact]
    public async Task CallerCancellation_ProducesCancellation_NotReadinessSuccess()
    {
        var clock = new FakeTimeProvider();
        using var host = new ScriptExecutingPowerShellHost();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var manager = BuildManager(RunningVmWithHeartbeat(),
            new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Windows, null, 0)),
            host, new ReadinessSshExecClientFactory(), clock);

        var act = async () => await manager.WaitForReadyAsync(
            HostId, VmId, new ReadinessBudget(300, clock), Username, Password, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task MissingCredentials_RefusesBeforeAnyGuestAccessIsAttempted()
    {
        var clock = new FakeTimeProvider();
        using var host = new ScriptExecutingPowerShellHost();
        var probe = new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Windows, null, 0));
        var manager = BuildManager(RunningVmWithHeartbeat(), probe, host,
            new ReadinessSshExecClientFactory(), clock);

        using var _ = new ClearedGuestCredentialEnvironment();

        var act = async () => await manager.WaitForReadyAsync(
            HostId, VmId, new ReadinessBudget(300, clock), username: null, password: null);

        await act.Should().ThrowAsync<MissingCredentialsException>();
        host.AuthenticationCount.Should().Be(0);
        probe.ProbeCount.Should().Be(0);
    }

    /// <summary>Budget-only delay tests miss a manager loop that omits the wait. Check elapsed virtual time and the real loop's boundary
    /// timeline.</summary>
    [Fact]
    public async Task RetryLoop_WaitsBetweenAttempts_RatherThanSpinningWithoutElapsingBudget()
    {
        var clock = new FakeTimeProvider();
        using var pump = new VirtualClockPump(clock, TimeSpan.FromSeconds(1));
        using var host = new ScriptExecutingPowerShellHost();
        host.SetAuthMode("reject");
        var budget = new ReadinessBudget(30, clock);
        var manager = BuildManager(RunningVmWithHeartbeat(),
            new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Windows, null, 0)),
            host, new ReadinessSshExecClientFactory(), clock);

        var act = async () => await manager.WaitForReadyAsync(HostId, VmId, budget, Username, Password);
        await act.Should().ThrowAsync<ReadinessNotReachedException>();

        budget.Boundaries.Should().Contain(boundary => boundary.Step == "retry-delay-completed",
            "the loop must actually await the inter-attempt delay, not merely check the budget");
        budget.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(3),
            "a loop that never waits would exhaust its attempts with no virtual time consumed");
    }

    [Fact]
    public async Task ReadinessFailureMessage_CarriesNoSecret()
    {
        var clock = new FakeTimeProvider();
        using var pump = new VirtualClockPump(clock, TimeSpan.FromSeconds(5));
        using var host = new ScriptExecutingPowerShellHost();
        host.SetAuthMode("reject");
        var manager = BuildManager(RunningVmWithHeartbeat(),
            new CountingGuestOsProbe(new GuestRoutingHint(GuestOsKind.Windows, null, 0)),
            host, new ReadinessSshExecClientFactory(), clock);

        var act = async () => await manager.WaitForReadyAsync(
            HostId, VmId, new ReadinessBudget(30, clock), Username, "sup3r-s3cret-pw");

        var thrown = await act.Should().ThrowAsync<ReadinessNotReachedException>();
        thrown.Which.Message.Should().NotContain("sup3r-s3cret-pw");
    }
}
