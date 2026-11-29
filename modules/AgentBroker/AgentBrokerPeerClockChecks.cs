using AgentBroker.Protocol;

namespace DesktopAICompanion.AgentBroker;

public sealed partial class AgentBrokerModule
{
    private static void RunPeerClockChecks(Action<bool, string> check)
    {
        var clock = new PeerClockView(Guid.NewGuid(), "observed", 20, 1.1, .2, DateTimeOffset.UtcNow, 2, true);
        string text = PeerClockText(clock, out bool warned);
        // Lane 1108-f (N-broker-clock-skew-01, review): the per-peer line keeps the offset, uncertainty, age and warning; the
        // remedy is given once on the Pairing line (PEER_CLOCK_PANE_FIX in AgentBrokerPairingChecks), so never here.
        check(text.Contains("+20.0 s", StringComparison.Ordinal) && text.Contains("uncertainty 1.1 s", StringComparison.Ordinal) &&
            text.Contains("Observed 2 s ago", StringComparison.Ordinal) &&
            text.Contains("The difference exceeds 5 seconds after uncertainty.", StringComparison.Ordinal) && warned &&
            !text.Contains("w32tm", StringComparison.Ordinal) && !text.Contains("Windows Time", StringComparison.Ordinal),
            "PEER_CLOCK_PANE_OBSERVED: a warned peer's line shows its signed offset, uncertainty, age and the warning, and not the remedy");
        string calm = PeerClockText(clock with { OffsetSeconds = 0.4, Warning = false }, out bool calmWarned);
        check(calm.Contains("+0.4 s", StringComparison.Ordinal) && !calm.Contains("difference exceeds", StringComparison.Ordinal) && !calmWarned,
            "PEER_CLOCK_PANE_IN_RANGE: an in-range observed offset shows its offset with no warning and owes no remedy");
        check(!PeerClockText(clock with { State = "stale", Warning = false }).Contains("+20.0", StringComparison.Ordinal) &&
            PeerClockText(clock with { State = "stale" }).Contains("stale", StringComparison.Ordinal) &&
            PeerClockText(null).Contains("not checked", StringComparison.Ordinal),
            "PEER_CLOCK_PANE_UNAVAILABLE: stale and absent comparisons are never shown as healthy zero offsets");
        foreach (string state in new[] { "missing_date", "invalid_date", "local_clock_changed", "high_latency", "transport_unavailable" })
            check(PeerClockText(clock with { State = state }).Contains("unavailable", StringComparison.Ordinal) &&
                !PeerClockText(clock with { State = state }).Contains("difference exceeds", StringComparison.Ordinal),
                "PEER_CLOCK_PANE_FAILURE_STATE: " + state + " remains explicit without a skew warning");
        check(PeerClockText(clock with { OffsetSeconds = double.NaN }).Contains("unavailable", StringComparison.Ordinal),
            "PEER_CLOCK_PANE_FINITE: invalid numeric observations cannot appear as measured offsets");
    }
}
