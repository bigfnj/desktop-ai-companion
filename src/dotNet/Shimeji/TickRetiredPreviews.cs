using System;
using System.Collections.Generic;

namespace DesktopAICompanion.Shimeji
{
    /// <summary>
    /// The previews whose births may no longer get a window (TickPreviewPacks.MayOpenWindow): a whole-pack preview that
    /// was closed, or a single one retired, by its preview id ("preview:" plus a guid; a pack member's registry id is that
    /// id, a slash and its position).
    ///
    /// F-A30 (phase F audit, 2026-12-01): the record only ever grew, one id per preview for the life of the process (Codex A
    /// measured 142,672 managed bytes at 1,000 retirements and 1,390,432 at 10,000), and nothing bounds how many previews a
    /// process retires: PreviewCapRefusal limits only the previews on screen at once. A cap that evicts the oldest record
    /// is not a bound this may take: it re-admits a retired preview's birth once enough later ones are retired (Codex A's
    /// after-churn case, a FIFO of 128 against 10,000). So a record goes only when nothing of its preview can still be born:
    /// when no registry entry carrying its id is left. An entry is disposed (its Animations set to null, which
    /// StartUp.OpenBornTickPet refuses before it asks here) before it leaves the registry's last hold, and a closed preview
    /// stages no new entry, so once none is left no birth of it can reach a window, with or without this record.
    /// </summary>
    internal sealed class TickRetiredPreviews
    {
        private readonly HashSet<string> _retired = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>How many previews are on record.</summary>
        public int Count { get { return _retired.Count; } }

        /// <summary>Put a preview on record: its births get no window from now on.</summary>
        public void Add(string previewId)
        {
            if (!string.IsNullOrEmpty(previewId)) _retired.Add(previewId);
        }

        public bool Contains(string previewId)
        {
            return !string.IsNullOrEmpty(previewId) && _retired.Contains(previewId);
        }

        /// <summary>Take a retired preview off the record when <paramref name="liveEntryIds"/> (every id the registry still
        /// holds) names no entry of it. True when it was taken off.</summary>
        public bool Release(string previewId, IEnumerable<string> liveEntryIds)
        {
            if (string.IsNullOrEmpty(previewId) || liveEntryIds == null || !_retired.Contains(previewId)) return false;
            foreach (string id in liveEntryIds)
                if (string.Equals(PreviewOf(id), previewId, StringComparison.OrdinalIgnoreCase)) return false;
            return _retired.Remove(previewId);
        }

        /// <summary>The preview id a registry entry id belongs to: the id itself, or the part before a pack member's slash.</summary>
        public static string PreviewOf(string entryId)
        {
            if (entryId == null) return null;
            int slash = entryId.IndexOf('/');
            return slash < 0 ? entryId : entryId.Substring(0, slash);
        }
    }
}
