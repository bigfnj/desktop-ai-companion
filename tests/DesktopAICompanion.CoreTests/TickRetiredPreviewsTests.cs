using System.Collections.Generic;
using System.Globalization;
using DesktopAICompanion.Shimeji;

namespace DesktopAICompanion
{
    /// <summary>
    /// F-A30 (phase F audit): the record of closed and retired previews (TickRetiredPreviews) never re-admits a preview that
    /// still has an entry, however many previews are retired after it (Codex A's after-churn case, which a FIFO cap of 128
    /// failed), and lets a preview's record go once no entry of it is left, so 10,000 previews opened and removed in turn
    /// leave nothing behind.
    /// </summary>
    internal static partial class Program
    {
        private static void RunTickRetiredPreviewGroups()
        {
            Run("Tick retired previews: a retired single preview and a closed pack stay refused through 10,000 later retirements", () =>
            {
                var retired = new TickRetiredPreviews();
                // Their entries are still held (a birth of each is queued), so neither may go.
                var live = new List<string> { "preview:single", "preview:pack/0", "preview:pack/1" };
                retired.Add("preview:single");
                retired.Add("preview:pack");
                for (int i = 0; i < 10000; i++)
                {
                    string id = "preview:churn" + i.ToString(CultureInfo.InvariantCulture);
                    retired.Add(id);
                    retired.Release("preview:single", live);
                    retired.Release("preview:pack", live);
                }
                AssertTrue(retired.Contains("preview:single") && retired.Contains(TickRetiredPreviews.PreviewOf("preview:pack/1")),
                    "A retired preview with an entry left was re-admitted after 10,000 later retirements (single "
                    + retired.Contains("preview:single") + ", pack " + retired.Contains("preview:pack") + ", " + retired.Count + " on record).");
            });
            Run("Tick retired previews: a preview's record goes once no entry of it is left, and only then", () =>
            {
                var retired = new TickRetiredPreviews();
                retired.Add("preview:pack");
                AssertFalse(retired.Release("preview:pack", new[] { "sp-alpha", "PREVIEW:PACK/2" }),
                    "A closed pack's record went while one of its members (any case) was still held.");
                AssertTrue(retired.Contains("preview:pack"), "A held pack preview was re-admitted.");
                AssertFalse(retired.Release("preview:other", new string[0]), "A preview never retired was released.");
                AssertTrue(retired.Release("preview:pack", new[] { "sp-alpha", "preview:packed/0" }) && !retired.Contains("preview:pack"),
                    "A closed pack with no entry left (a longer preview id is another preview) kept its record.");
                for (int i = 0; i < 10000; i++)
                {
                    string id = "preview:" + i.ToString(CultureInfo.InvariantCulture);
                    retired.Add(id);
                    retired.Release(id, new[] { "sp-alpha" });
                }
                AssertEqual(0, retired.Count, "Previews retired with nothing left of them stayed on record.");
            });
        }
    }
}
