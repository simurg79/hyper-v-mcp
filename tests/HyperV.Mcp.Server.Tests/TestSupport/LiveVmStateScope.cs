using FluentAssertions;
using HyperV.Mcp.Server.Infrastructure;

namespace HyperV.Mcp.Server.Tests.TestSupport;

// The round trips share the operator-supplied VM, so they must not overlap.
// Accepting Running or Paused avoids a test-order-dependent starting state.
internal static class LiveVmStateScope
{
    public const string CollectionName = "LiveVmState";

    public static async Task RunAsync(
        IHyperVManager manager, string hostId, string vmId, string requiredState, Func<Task> testBody)
    {
        var originalState = (await manager.GetVmStatusAsync(hostId, vmId)).State;
        originalState.Should().BeOneOf(new[] { "Running", "Paused" },
            "only Running or Paused disposable VMs can be restored by this pause/resume test");

        try
        {
            await EnsureStateAsync(manager, hostId, vmId, requiredState);
            await testBody();
        }
        finally
        {
            try
            {
                await EnsureStateAsync(manager, hostId, vmId, originalState);
            }
            catch (Exception restoreException)
            {
                throw new InvalidOperationException(
                    $"Failed to restore VM {vmId} to original state '{originalState}'.", restoreException);
            }
        }
    }

    private static async Task EnsureStateAsync(
        IHyperVManager manager, string hostId, string vmId, string expectedState)
    {
        var currentState = (await manager.GetVmStatusAsync(hostId, vmId)).State;
        if (currentState != expectedState)
        {
            switch (expectedState)
            {
                case "Running":
                    await manager.ResumeVmAsync(hostId, vmId);
                    break;
                case "Paused":
                    await manager.PauseVmAsync(hostId, vmId);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(expectedState), expectedState,
                        "Only Running and Paused are supported.");
            }
        }

        var observedState = (await manager.GetVmStatusAsync(hostId, vmId)).State;
        observedState.Should().Be(expectedState,
            "VM {0} must reach the requested state, verified with a fresh status read", vmId);
    }
}
