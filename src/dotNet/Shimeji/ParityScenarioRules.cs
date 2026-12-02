using System;

namespace DesktopAICompanion.Shimeji
{
    /// <summary>
    /// Two scenario admission rules of the host's parity run (ParityRun.ScenarioInvalid) that the comparer's
    /// validate_scenario does not state, kept pure so CoreTests grades them. Each refusal is scenario-invalid, exit 2, no
    /// trace, before the run starts.
    /// </summary>
    internal static class ParityScenarioRules
    {
        /// <summary>
        /// F-A29 (phase F audit): why a scenario's dpiScale cannot be run, or null. JSON has no infinite number, but a
        /// literal past double's range (1e400) reads as positive infinity, and the trace header then carried the bare token
        /// Infinity, which no strict JSON reader accepts. A finite scale passes; whether it is one the oracle runs is the
        /// oracle's own check.
        /// </summary>
        public static string DpiScaleRefusal(double dpiScale)
        {
            if (double.IsNaN(dpiScale) || double.IsInfinity(dpiScale))
                return "dpiScale is not a finite number (a literal past the double range reads as infinity, which a trace header cannot carry)";
            return null;
        }
    }
}
