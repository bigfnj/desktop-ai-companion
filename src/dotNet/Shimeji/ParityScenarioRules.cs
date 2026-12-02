using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace DesktopAICompanion.Shimeji
{
    /// <summary>
    /// Two scenario admission rules of the host's parity run (ParityRun.ScenarioInvalid) that the comparer's
    /// validate_scenario does not state, kept pure so CoreTests grades them. Each refusal is scenario-invalid, exit 2, no
    /// trace, before the run starts.
    /// </summary>
    internal static class ParityScenarioRules
    {
        // One or more generated child segments: ".b" and a successful-birth ordinal, which the runtime writes as a decimal
        // integer from 1 with no leading zero (TickRuntime: parent.Sid + ".b" + (Births + 1); CONTRACT section 4's
        // <parentSid>.b<ordinal>, a provisional sid included). Anchored with \A and \z, never ^ and $: '$' also matches
        // before a final newline, which refused the valid starter 'left.b1' plus a newline (Codex B's review of 14a6782a).
        private static readonly Regex Generated = new Regex(@"\A(\.b[1-9][0-9]*)+\z", RegexOptions.CultureInvariant);

        /// <summary>
        /// F-A28 (phase F audit): a start companion whose sid lies in another start companion's birth namespace, or null.
        /// The sids were unique at admission, but a birth of 'a' is named 'a.b1', so starters 'a' and 'a.b1' gave two
        /// companions one sid once 'a' bred: the run then ended in error (exit 1) and the trace held the duplicate. A sid
        /// is in the namespace when it is the other sid followed by one or more generated segments, so 'a.b1.b2' (a
        /// grandchild's) is refused too, and 'a.b0', 'a.b01' and 'ab1' are not.
        /// </summary>
        public static string StarterNamespaceRefusal(IList<string> sids)
        {
            if (sids == null) return null;
            foreach (string parent in sids)
                foreach (string sid in sids)
                    if (parent != null && sid != null && !ReferenceEquals(parent, sid) && InBirthNamespace(sid, parent))
                        return "start companion '" + sid + "' is in start companion '" + parent + "''s birth namespace ("
                            + parent + ".b<ordinal>, CONTRACT section 4): a birth of '" + parent + "' could take its sid";
            return null;
        }

        /// <summary>Whether <paramref name="sid"/> is a sid the runtime can generate for a descendant of
        /// <paramref name="parent"/>.</summary>
        public static bool InBirthNamespace(string sid, string parent)
        {
            if (string.IsNullOrEmpty(sid) || string.IsNullOrEmpty(parent) || sid.Length <= parent.Length
                || !sid.StartsWith(parent, StringComparison.Ordinal))
                return false;
            return Generated.IsMatch(sid.Substring(parent.Length));
        }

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
