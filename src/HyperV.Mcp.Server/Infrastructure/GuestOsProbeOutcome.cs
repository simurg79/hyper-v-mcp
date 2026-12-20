namespace HyperV.Mcp.Server.Infrastructure;

public enum GuestOsProbeOutcomeKind
{
    Determined,
    Pending,
    Inconclusive,
    Failed,
}

public sealed record GuestOsProbeOutcome(
    GuestOsProbeOutcomeKind Kind,
    GuestRoutingHint? Hint = null,
    bool TimedOut = false,
    int? ExitCode = null,
    string? Reason = null);
