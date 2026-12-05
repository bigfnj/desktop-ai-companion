using System;
using System.IO;
using System.IO.Compression;
using DesktopAICompanion.ModuleKit;

namespace DesktopAICompanion.PetStudioModule
{
    internal static class SkinZipBudgetSelfCheck
    {
        internal static void Run(SelfTestProbe probe)
        {
            string root = Path.Combine(Path.GetTempPath(), "petstudio-archive-budget-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string archivePath = Path.Combine(root, "tiny.zip");
                byte[] one = { 1, 2 }, two = { 3, 4 };
                using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
                {
                    zip.CreateEntry("/");
                    using (Stream data = zip.CreateEntry("one").Open()) data.Write(one);
                    using (Stream data = zip.CreateEntry("two").Open()) data.Write(two);
                }

                string countDir = Path.Combine(root, "too-many");
                string bytesDir = Path.Combine(root, "too-large");
                probe.Check("Studio refuses an over-count skin archive before extracting any entry",
                    Refuses(archivePath, countDir, 2, 4, "more than 2 entries") && !Directory.Exists(countDir));
                probe.Check("Studio refuses the total expanded size before extracting any entry",
                    Refuses(archivePath, bytesDir, 3, 3, "limit of 3 bytes") && !Directory.Exists(bytesDir));
                string exact = Path.Combine(root, "at-limit");
                int skipped = SkinZip.ExtractToDirectory(archivePath, exact, 3, 4);
                probe.Check("a skin archive exactly at both limits extracts the two original files",
                    skipped == 1 && File.ReadAllBytes(Path.Combine(exact, "one")).AsSpan().SequenceEqual(one) &&
                    File.ReadAllBytes(Path.Combine(exact, "two")).AsSpan().SequenceEqual(two));

                using (var data = new MemoryStream(new byte[] { 1, 2 }))
                using (var copy = new MemoryStream())
                {
                    bool over = false;
                    try { SkinZip.CopyEntry(data, copy, 1, new byte[2]); }
                    catch (InvalidDataException ex) { over = ex.Message.Contains("beyond its declared length"); }
                    probe.Check("Studio stops a skin entry before writing bytes beyond the surveyed size",
                        over && copy.Length == 0);
                }
                using (var data = new MemoryStream(new byte[] { 1 }))
                using (var copy = new MemoryStream())
                {
                    bool shortEntry = false;
                    try { SkinZip.CopyEntry(data, copy, 2, new byte[2]); }
                    catch (InvalidDataException ex) { shortEntry = ex.Message.Contains("ended before its declared length"); }
                    probe.Check("Studio reports a skin entry that ended before the surveyed size", shortEntry);
                }
            }
            finally { Directory.Delete(root, true); }
        }

        private static bool Refuses(string archive, string destination, int entries, long bytes, string expected)
        {
            try { SkinZip.ExtractToDirectory(archive, destination, entries, bytes); }
            catch (IOException ex) { return ex.Message.Contains(expected); }
            return false;
        }
    }
}
