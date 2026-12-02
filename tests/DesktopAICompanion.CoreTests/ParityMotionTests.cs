using System;
using System.Collections.Generic;
using DesktopAICompanion.Shimeji;

namespace DesktopAICompanion
{
    /// <summary>
    /// F-A31 (phase F audit): the parity trace writer's motion memory (ParityMotion) forgets every companion a checkpoint did
    /// not step. The churn is the synthetic case Codex A measured: successive descendants, each child's sid its parent's plus
    /// ".b1", each alive for one checkpoint, so the sids grow with the chain and an add-only memory grows with its square.
    /// The traced group counts retained anchors and the trace-off group retained velocities, so a mutant that stops
    /// forgetting one map fails one group. The third group holds the velocities themselves to an independent reference
    /// (forgetting must never cost a present companion its previous anchor) and counts nothing.
    /// </summary>
    internal static partial class Program
    {
        private const int MotionChain = 2000;

        private static void RunParityMotionGroups()
        {
            Run("Parity motion: traced churn of 2,000 successive descendants retains only the live companion's anchor", () =>
            {
                var motion = new ParityMotion();
                string live = Chain(motion, false);
                AssertTrue(motion.RetainedAnchors == 1 && motion.RetainedAnchorChars == live.Length,
                    "retained " + motion.RetainedAnchors + " anchors holding " + motion.RetainedAnchorChars
                    + " sid chars after the chain; the live companion's sid is " + live.Length + " chars");
            });
            Run("Parity motion: trace-off churn of 2,000 successive descendants retains only the live companion's velocity", () =>
            {
                var motion = new ParityMotion();
                string live = Chain(motion, true);
                AssertTrue(motion.RetainedVelocities == 1 && motion.RetainedVelocityChars == live.Length,
                    "retained " + motion.RetainedVelocities + " velocities holding " + motion.RetainedVelocityChars
                    + " sid chars after the chain; the live companion's sid is " + live.Length + " chars");
                AssertEqual(new TickPoint(3, -1), motion.Final(live), "The live companion's kept velocity changed.");
            });
            Run("Parity motion: every present companion's velocity is its own anchor change, traced and trace-off alike", () =>
            {
                // Two long-lived companions beside the churn: m1 moves every checkpoint, m2 stands still and then moves.
                var traced = new ParityMotion();
                var off = new ParityMotion();
                var last = new Dictionary<string, TickPoint>(StringComparer.Ordinal);
                for (int t = 0; t < 50; t++)
                {
                    var present = new List<KeyValuePair<string, TickPoint>>
                    {
                        new KeyValuePair<string, TickPoint>("m1", new TickPoint(10 * t, 5)),
                        new KeyValuePair<string, TickPoint>("m2", new TickPoint(t < 25 ? 0 : t, 0)),
                        new KeyValuePair<string, TickPoint>("m1.b" + (t + 1), new TickPoint(t, t)),
                    };
                    foreach (KeyValuePair<string, TickPoint> p in present)
                    {
                        TickPoint previous;
                        TickPoint expected = last.TryGetValue(p.Key, out previous)
                            ? new TickPoint(p.Value.X - previous.X, p.Value.Y - previous.Y) : new TickPoint(0, 0);
                        last[p.Key] = p.Value;
                        AssertEqual(expected, traced.Step(p.Key, p.Value, false), "Traced velocity of " + p.Key + " at " + t + ".");
                        AssertEqual(expected, off.Step(p.Key, p.Value, true), "Trace-off velocity of " + p.Key + " at " + t + ".");
                        AssertEqual(expected, off.Final(p.Key), "Kept velocity of " + p.Key + " at " + t + ".");
                    }
                    traced.EndCheckpoint();
                    off.EndCheckpoint();
                }
            });
        }

        /// <summary>The chain: checkpoint k steps only descendant k (sid m1, m1.b1, m1.b1.b1, ...), which moved (3, -1) from
        /// where it was born; the parent has gone. Returns the last, still live, sid.</summary>
        private static string Chain(ParityMotion motion, bool keep)
        {
            string sid = "m1";
            for (int k = 0; k < MotionChain; k++)
            {
                if (k > 0) sid += ".b1";
                motion.Step(sid, new TickPoint(k, 100), keep);
                motion.EndCheckpoint();
                motion.Step(sid, new TickPoint(k + 3, 99), keep);
                motion.EndCheckpoint();
            }
            return sid;
        }
    }
}
