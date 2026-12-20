using FluentAssertions;
using HyperV.Mcp.Server.Infrastructure;
using HyperV.Mcp.Server.Models;
using HyperV.Mcp.Server.Tests.TestSupport;
using Moq;
using Xunit;
using Xunit.Sdk;

namespace HyperV.Mcp.Server.Tests.Runtime;

[Trait("Category", "Runtime")]
public class Issue436LiveVmStateScopeTests
{
    private const string HostId = "local";
    private const string VmId = "66666666-6666-6666-6666-666666666666";

    [Theory]
    [InlineData("Running", "Running")]
    [InlineData("Running", "Paused")]
    [InlineData("Paused", "Running")]
    [InlineData("Paused", "Paused")]
    public async Task RoundTrip_PreparesRequiredState_AndRestoresOriginalState(
        string originalState, string requiredState)
    {
        var fixture = new StateFixture(originalState);
        var bodyRan = false;

        await LiveVmStateScope.RunAsync(fixture.Manager.Object, HostId, VmId, requiredState, () =>
        {
            fixture.State.Should().Be(requiredState);
            fixture.State = requiredState == "Running" ? "Paused" : "Running";
            bodyRan = true;
            return Task.CompletedTask;
        });

        bodyRan.Should().BeTrue();
        fixture.State.Should().Be(originalState);
        fixture.Manager.Verify(manager => manager.GetVmStatusAsync(HostId, VmId, default), Times.Exactly(5));
    }

    [Theory]
    [InlineData("Running")]
    [InlineData("Paused")]
    public async Task BodyFailure_RestoresOriginalState_AndPropagatesFailure(string originalState)
    {
        var fixture = new StateFixture(originalState);
        var requiredState = originalState == "Running" ? "Paused" : "Running";
        var bodyFailure = new InvalidOperationException("body failed");

        var exception = await Record.ExceptionAsync(() => LiveVmStateScope.RunAsync(
            fixture.Manager.Object, HostId, VmId, requiredState, () => Task.FromException(bodyFailure)));

        exception.Should().BeSameAs(bodyFailure);
        fixture.State.Should().Be(originalState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationFailure_DoesNotRunBody_AndRestoresOriginalState(bool throwAfterMutation)
    {
        var fixture = new StateFixture("Running");
        fixture.Manager.Setup(manager => manager.PauseVmAsync(HostId, VmId, default))
            .Returns(() =>
            {
                if (throwAfterMutation)
                {
                    fixture.State = "Paused";
                    return Task.FromException<VmInfo>(new InvalidOperationException("preparation failed"));
                }

                return Task.FromResult(new VmInfo { State = "Paused" });
            });
        var bodyRan = false;

        var exception = await Record.ExceptionAsync(() => LiveVmStateScope.RunAsync(
            fixture.Manager.Object, HostId, VmId, "Paused", () =>
            {
                bodyRan = true;
                return Task.CompletedTask;
            }));

        exception.Should().NotBeNull();
        bodyRan.Should().BeFalse();
        fixture.State.Should().Be("Running");
        if (throwAfterMutation)
        {
            fixture.Manager.Verify(manager => manager.ResumeVmAsync(HostId, VmId, default), Times.Once);
        }
        else
        {
            exception.Should().BeOfType<XunitException>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoreFailure_FailsTheTest_WithOriginalStateAndVmId(bool throwOnRestore)
    {
        var fixture = new StateFixture("Running");
        fixture.Manager.Setup(manager => manager.ResumeVmAsync(HostId, VmId, default))
            .Returns(() => throwOnRestore
                ? Task.FromException<VmInfo>(new InvalidOperationException("restore rejected"))
                : Task.FromResult(new VmInfo { State = "Running" }));

        var exception = await Record.ExceptionAsync(() => LiveVmStateScope.RunAsync(
            fixture.Manager.Object, HostId, VmId, "Running", () =>
            {
                fixture.State = "Paused";
                return Task.CompletedTask;
            }));

        var failure = exception.Should().BeOfType<InvalidOperationException>().Subject;
        failure.Message.Should().Contain(VmId).And.Contain("original state 'Running'");
        failure.InnerException.Should().NotBeNull();
        fixture.State.Should().Be("Paused");
        if (!throwOnRestore)
        {
            failure.InnerException.Should().BeOfType<XunitException>();
        }
    }

    [Theory]
    [InlineData("Off")]
    [InlineData("Saved")]
    [InlineData("Starting")]
    public async Task UnsupportedOriginalState_FailsBeforeMutation(string originalState)
    {
        var fixture = new StateFixture(originalState);
        var bodyRan = false;

        var exception = await Record.ExceptionAsync(() => LiveVmStateScope.RunAsync(
            fixture.Manager.Object, HostId, VmId, "Running", () =>
            {
                bodyRan = true;
                return Task.CompletedTask;
            }));

        exception.Should().BeOfType<XunitException>();
        bodyRan.Should().BeFalse();
        fixture.State.Should().Be(originalState);
        fixture.Manager.Verify(manager => manager.GetVmStatusAsync(HostId, VmId, default), Times.Once);
        fixture.Manager.VerifyNoOtherCalls();
    }

    [Fact]
    public void LiveRoundTrips_ShareCollection_ToAvoidConcurrentVmMutation()
    {
        var pauseCollection = Assert.Single(typeof(Issue144VmPauseSettlePollTests).GetCustomAttributesData(),
            attribute => attribute.AttributeType == typeof(CollectionAttribute));
        var resumeCollection = Assert.Single(typeof(Issue249VmResumeSettlePollTests).GetCustomAttributesData(),
            attribute => attribute.AttributeType == typeof(CollectionAttribute));

        pauseCollection.ConstructorArguments[0].Value.Should().Be(LiveVmStateScope.CollectionName);
        resumeCollection.ConstructorArguments[0].Value.Should().Be(LiveVmStateScope.CollectionName);
    }

    private sealed class StateFixture
    {
        public string State { get; set; }
        public Mock<IHyperVManager> Manager { get; } = new(MockBehavior.Strict);

        public StateFixture(string originalState)
        {
            State = originalState;
            Manager.Setup(manager => manager.GetVmStatusAsync(HostId, VmId, default))
                .Returns(() => Task.FromResult(new VmInfo { State = State }));
            Manager.Setup(manager => manager.PauseVmAsync(HostId, VmId, default))
                .Returns(() =>
                {
                    State.Should().Be("Running");
                    State = "Paused";
                    return Task.FromResult(new VmInfo { State = State });
                });
            Manager.Setup(manager => manager.ResumeVmAsync(HostId, VmId, default))
                .Returns(() =>
                {
                    State.Should().Be("Paused");
                    State = "Running";
                    return Task.FromResult(new VmInfo { State = State });
                });
        }
    }
}
