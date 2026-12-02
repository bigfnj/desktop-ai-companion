using System;
using System.Collections.Generic;

namespace DesktopAICompanion.Shimeji
{
    /// <summary>
    /// The trace writer's motion memory (CONTRACT section 3's <c>velocity</c>, the committed anchor change since the
    /// companion's previous state line): each companion's last anchor and, in a trace-off run, the velocity its final state
    /// line will carry.
    ///
    /// F-A31 (phase F audit, 2026-12-01): ParityTraceWriter kept both as dictionaries keyed by sid and never removed an
    /// entry, so a run retained every companion it ever traced until it ended, and a pending companion removed without a
    /// Disposed notice was kept as well. Child sids grow with their lineage (<c>parent.b1.b1...</c>), so a breeding chain made
    /// the retained keys grow with the square of the births (Codex A's count: 2,000 successive descendants, 12,010,000 bytes
    /// of key payload). Now a checkpoint forgets every companion it did not step: a velocity needs only the companion's own
    /// previous line, and a companion's lines have no gap (section 6's malformed rule), so what a present companion is owed
    /// is never forgotten and every velocity, traced or not, is the one it was.
    /// </summary>
    internal sealed class ParityMotion
    {
        private readonly Dictionary<string, TickPoint> _lastAnchor = new Dictionary<string, TickPoint>(StringComparer.Ordinal);
        private readonly Dictionary<string, TickPoint> _velocity = new Dictionary<string, TickPoint>(StringComparer.Ordinal);
        private readonly HashSet<string> _stepped = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>The companion's velocity since its previous step, (0, 0) at its first, and its anchor remembered for its
        /// next. <paramref name="keep"/> also keeps the velocity for <see cref="Final"/> (a trace-off run).</summary>
        public TickPoint Step(string sid, TickPoint anchor, bool keep)
        {
            TickPoint previous;
            TickPoint velocity = _lastAnchor.TryGetValue(sid, out previous)
                ? new TickPoint(anchor.X - previous.X, anchor.Y - previous.Y) : new TickPoint(0, 0);
            _lastAnchor[sid] = anchor;
            if (keep) _velocity[sid] = velocity;
            _stepped.Add(sid);
            return velocity;
        }

        /// <summary>The velocity the companion's last step kept.</summary>
        public TickPoint Final(string sid)
        {
            return _velocity[sid];
        }

        /// <summary>The end of a checkpoint's steps: every companion not stepped in it has left the run (disposed, or a
        /// pending one removed), and its entries go.</summary>
        public void EndCheckpoint()
        {
            Forget(_lastAnchor);
            Forget(_velocity);
            _stepped.Clear();
        }

        /// <summary>What is retained, per map: entries, and the sid characters their keys hold (the CoreTests churn groups).</summary>
        public int RetainedAnchors { get { return _lastAnchor.Count; } }
        public int RetainedVelocities { get { return _velocity.Count; } }
        public long RetainedAnchorChars { get { return KeyChars(_lastAnchor); } }
        public long RetainedVelocityChars { get { return KeyChars(_velocity); } }

        private static long KeyChars(Dictionary<string, TickPoint> map)
        {
            long chars = 0;
            foreach (string sid in map.Keys) chars += sid.Length;
            return chars;
        }

        private void Forget(Dictionary<string, TickPoint> map)
        {
            var gone = new List<string>();
            foreach (string sid in map.Keys)
                if (!_stepped.Contains(sid)) gone.Add(sid);
            foreach (string sid in gone) map.Remove(sid);
        }
    }
}
