using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using DesktopAICompanion.ModuleKit;

namespace DesktopAICompanion.PetStudioModule
{
    internal static class SkinZipBudgetSelfCheck
    {
        internal static void Run(SelfTestProbe probe)
        {
            CheckEndRecordFields(probe);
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
                byte[] original = File.ReadAllBytes(archivePath);
                // Our tiny ZipArchive writer emitted an ordinary 22-byte footer with no comment.
                int footer = original.Length - 22;
                int directoryBytes = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(footer + 12)));
                probe.Check("Studio checks the comment length while reading a complete classic ZIP",
                    () => CheckedField(archivePath, directoryBytes, SkinZipDirectory.CheckedFields.CommentLength));
                string metadataDir = Path.Combine(root, "too-much-metadata");
                probe.Check("Studio refuses oversized ZIP directory metadata before extraction",
                    Refuses(archivePath, metadataDir, 3, 4, "central-directory metadata limit", directoryBytes - 1)
                    && !Directory.Exists(metadataDir));
                // Feed the physical records of this unmodified ZIP to the scanner with an intentionally
                // smaller expected count. Only the metadata scanner operates on the three tiny records.
                using (var records = new MemoryStream(original))
                {
                    records.Position = footer - directoryBytes;
                    bool extraRecord = false;
                    try { SkinZipDirectory.CheckRecords(records, footer, 2); }
                    catch (InvalidDataException ex) { extraRecord = ex.Message.Contains("inconsistent central-directory metadata"); }
                    probe.Check("Studio verifies the ZIP record count against the actual directory", extraRecord);
                }
                // A nonzero disk number denotes a split archive. Check that header in memory only.
                byte[] split = (byte[])original.Clone();
                BinaryPrimitives.WriteUInt16LittleEndian(split.AsSpan(footer + 4), 1);
                using (var splitStream = new MemoryStream(split))
                {
                    bool refusedSplit = false;
                    try { SkinZipDirectory.Check(splitStream, 3, directoryBytes); }
                    catch (InvalidDataException ex) { refusedSplit = ex.Message.Contains("split ZIP archive"); }
                    probe.Check("Studio identifies an unsupported split ZIP before extraction", refusedSplit);
                }
                probe.Check("Studio refuses an over-count skin archive before extracting any entry",
                    Refuses(archivePath, countDir, 2, 4, "more than 2 entries") && !Directory.Exists(countDir));
                probe.Check("Studio refuses the total expanded size before extracting any entry",
                    Refuses(archivePath, bytesDir, 3, 3, "limit of 3 bytes") && !Directory.Exists(bytesDir));
                string exact = Path.Combine(root, "at-limit");
                int skipped = SkinZip.ExtractToDirectory(archivePath, exact, 3, 4, directoryBytes);
                probe.Check("a skin archive exactly at both limits extracts the two original files",
                    skipped == 1 && File.ReadAllBytes(Path.Combine(exact, "one")).AsSpan().SequenceEqual(one) &&
                    File.ReadAllBytes(Path.Combine(exact, "two")).AsSpan().SequenceEqual(two));

                string zip64 = Path.Combine(root, "tiny-zip64.zip");
                WriteSmallZip64(original, footer, directoryBytes, zip64);
                probe.Check("Studio checks the classic fields against the ZIP64 end record in a complete ZIP64 file",
                    () => CheckedField(zip64, directoryBytes, SkinZipDirectory.CheckedFields.Zip64Fields));
                string zip64Dir = Path.Combine(root, "zip64-out");
                probe.Check("Studio accepts a single-disk ZIP64 skin with a comment", () =>
                    SkinZip.ExtractToDirectory(zip64, zip64Dir, 3, 4, directoryBytes) == 1 &&
                    File.ReadAllBytes(Path.Combine(zip64Dir, "two")).AsSpan().SequenceEqual(two));

                // The optional digital-signature record follows the last central header. Its data
                // is opaque to an extractor; this fixture checks the record boundary, not a signer.
                byte[] signature = { 0x50, 0x4b, 0x05, 0x05, 1, 0, 42 };
                byte[] signedDirectory = new byte[original.Length + signature.Length];
                Array.Copy(original, signedDirectory, footer);
                signature.CopyTo(signedDirectory, footer);
                int signedEnd = footer + signature.Length;
                Array.Copy(original, footer, signedDirectory, signedEnd, original.Length - footer);
                BinaryPrimitives.WriteUInt32LittleEndian(signedDirectory.AsSpan(signedEnd + 12),
                    (uint)(directoryBytes + signature.Length));
                string signedPath = Path.Combine(root, "signed-directory.zip"), signedDir = Path.Combine(root, "signed-out");
                File.WriteAllBytes(signedPath, signedDirectory);
                probe.Check("Studio checks the actual directory span in a complete ZIP with a directory signature",
                    () => CheckedField(signedPath, directoryBytes + signature.Length, SkinZipDirectory.CheckedFields.DirectoryLayout));
                probe.Check("Studio accepts the optional ZIP directory digital-signature record", () =>
                    SkinZip.ExtractToDirectory(signedPath, signedDir, 3, 4, directoryBytes + signature.Length) == 1 &&
                    File.ReadAllBytes(Path.Combine(signedDir, "one")).AsSpan().SequenceEqual(one));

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
            finally
            {
                try { Directory.Delete(root, true); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    probe.Note("The archive fixture could not be removed: " + root + " (" + ex.Message + ")");
                }
            }
        }

        private static bool CheckedField(string path, int directoryBytes, SkinZipDirectory.CheckedFields field)
        {
            using var file = File.OpenRead(path);
            var checkedFields = SkinZipDirectory.Check(file, 3, directoryBytes);
            return (checkedFields & field) == field && file.Position == 0;
        }

        private static void CheckEndRecordFields(SelfTestProbe probe)
        {
            // Exercise the numeric checks before any directory bytes are scanned or extracted.
            probe.Check("Studio checks the ZIP directory size against the span ending at the applicable end record", () =>
            {
                const string mismatch = "The ZIP directory offsets do not match this file. Save the skin as a standalone ZIP.";
                SkinZipDirectory.CheckDirectoryLayout(false, 1, 8, 12, 20);
                SkinZipDirectory.CheckDirectoryLayout(false, 0, 20, 0, 20);
                return RefusesFields(() => SkinZipDirectory.CheckDirectoryLayout(false, 1, 8, 11, 20), mismatch)
                    && RefusesFields(() => SkinZipDirectory.CheckDirectoryLayout(false, 1, 8, 13, 20), mismatch);
            });
            probe.Check("Studio matches the ZIP end-record comment length to the remaining bytes", () =>
            {
                const string mismatch = "Studio cannot import a ZIP with trailing data or an ambiguous end marker in its comment.";
                SkinZipDirectory.CheckCommentLength(0, 0);
                SkinZipDirectory.CheckCommentLength(2, 2);
                return RefusesFields(() => SkinZipDirectory.CheckCommentLength(1, 2), mismatch)
                    && RefusesFields(() => SkinZipDirectory.CheckCommentLength(3, 2), mismatch);
            });
            probe.Check("Studio verifies non-sentinel classic fields against the ZIP64 directory", () =>
            {
                const string mismatch = "The skin ZIP has inconsistent central-directory metadata.";
                var zip64 = (Entries: 2L, Bytes: 12L, Start: 8L);
                SkinZipDirectory.CheckZip64Fields((2, 2, 12, 8), zip64);
                SkinZipDirectory.CheckZip64Fields((ushort.MaxValue, ushort.MaxValue, uint.MaxValue, uint.MaxValue), zip64);
                return RefusesFields(() => SkinZipDirectory.CheckZip64Fields((1, 2, 12, 8), zip64), mismatch)
                    && RefusesFields(() => SkinZipDirectory.CheckZip64Fields((2, 1, 12, 8), zip64), mismatch)
                    && RefusesFields(() => SkinZipDirectory.CheckZip64Fields((2, 2, 11, 8), zip64), mismatch)
                    && RefusesFields(() => SkinZipDirectory.CheckZip64Fields((2, 2, 12, 9), zip64), mismatch);
            });
            probe.Check("Studio requires a ZIP64 locator for sentinel directory offsets or sizes", () =>
            {
                const string missing = "The skin ZIP uses ZIP64 directory offsets without a ZIP64 locator.";
                const long sentinel = uint.MaxValue;
                SkinZipDirectory.CheckDirectoryLayout(true, 1, sentinel, 1, sentinel + 1);
                SkinZipDirectory.CheckDirectoryLayout(true, 1, 0, sentinel, sentinel);
                return RefusesFields(() => SkinZipDirectory.CheckDirectoryLayout(false, 1, sentinel, 1, sentinel + 1), missing)
                    && RefusesFields(() => SkinZipDirectory.CheckDirectoryLayout(false, 1, 0, sentinel, sentinel), missing);
            });
        }

        private static bool RefusesFields(Action check, string expected)
        {
            try { check(); }
            catch (InvalidDataException ex) { return string.Equals(expected, ex.Message, StringComparison.Ordinal); }
            return false;
        }

        // The same three tiny files, with a valid ZIP64 end record and an ordinary archive comment.
        private static void WriteSmallZip64(byte[] original, int footer, int directoryBytes, string path)
        {
            long entries = BinaryPrimitives.ReadUInt16LittleEndian(original.AsSpan(footer + 10));
            long directoryStart = BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(footer + 16));
            using var writer = new BinaryWriter(File.Create(path));
            writer.Write(original, 0, footer);
            writer.Write(0x06064b50u);
            writer.Write(44L);
            writer.Write((ushort)45); writer.Write((ushort)45);
            writer.Write(0u); writer.Write(0u);
            writer.Write(entries); writer.Write(entries);
            writer.Write((long)directoryBytes); writer.Write(directoryStart);
            writer.Write(0x07064b50u);
            writer.Write(0u); writer.Write((long)footer); writer.Write(1u);
            writer.Write(0x06054b50u);
            writer.Write((ushort)0); writer.Write((ushort)0);
            writer.Write(ushort.MaxValue); writer.Write(ushort.MaxValue);
            writer.Write(uint.MaxValue); writer.Write(uint.MaxValue);
            byte[] comment = System.Text.Encoding.ASCII.GetBytes("skin fixture");
            writer.Write((ushort)comment.Length); writer.Write(comment);
        }

        private static bool Refuses(string archive, string destination, int entries, long bytes, string expected,
            int directoryBytes = SkinZip.MaximumDirectoryBytes)
        {
            try { SkinZip.ExtractToDirectory(archive, destination, entries, bytes, directoryBytes); }
            catch (IOException ex) { return ex.Message.Contains(expected); }
            return false;
        }
    }
}
