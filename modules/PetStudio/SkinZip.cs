using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace DesktopAICompanion.PetStudioModule
{
    /// <summary>
    /// Unpacks a skin .zip for "Import Shimeji .zip". It does not call ZipFile.ExtractToDirectory, because that
    /// call refuses the WHOLE archive when one entry is named "/". Dropbox writes exactly that entry at the top of
    /// every shared-folder download, so each one failed with "Extracting Zip entry would have resulted in a file
    /// outside the specified destination directory". All 381 downloaded packs tested on 2026-11-04 did. Such an
    /// entry names the archive's own root, which is the destination itself, so skipping it creates nothing.
    ///
    /// Every other rule ExtractToDirectory applies still holds:
    /// <list type="bullet">
    /// <item>An entry that would land outside the destination (../x, /x) refuses the archive. Every entry is
    /// checked BEFORE anything is written, so a path refusal leaves the destination untouched. ExtractToDirectory
    /// writes the entries ahead of the bad one first.</item>
    /// <item>Names are sanitised as .NET sanitises them on Windows: control characters and " * : &lt; &gt; ? |
    /// become '_'.</item>
    /// <item>An entry never overwrites a file already extracted, so a duplicate name refuses the archive.</item>
    /// </list>
    /// </summary>
    internal static class SkinZip
    {
        internal const int MaximumEntries = 4096;
        internal const long MaximumExpandedBytes = 128L * 1024 * 1024;
        // Largest directory among 2,979 source ZIPs was 269,642 bytes. This allows about 31 times that.
        internal const int MaximumDirectoryBytes = 8 * 1024 * 1024;

        /// <summary>Extract <paramref name="zipPath"/> into <paramref name="destination"/>. Returns how many
        /// archive-root entries were skipped. A path or budget violation throws IOException before any file
        /// is created. Invalid ZIP metadata or inconsistent expanded lengths throw InvalidDataException.
        /// A streaming or file-system failure can leave earlier files and part of the current file in
        /// the destination. Studio owns this extraction directory and cleans it up with the import.</summary>
        internal static int ExtractToDirectory(string zipPath, string destination)
        {
            return ExtractToDirectory(zipPath, destination, MaximumEntries, MaximumExpandedBytes);
        }

        internal static int ExtractToDirectory(string zipPath, string destination, int maximumEntries, long maximumBytes,
            int maximumDirectoryBytes = MaximumDirectoryBytes)
        {
            string root = Path.GetFullPath(destination);
            if (!root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                root += Path.DirectorySeparatorChar;

            using (var file = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                SkinZipDirectory.Check(file, maximumEntries, maximumDirectoryBytes);
                using var archive = new ZipArchive(file, ZipArchiveMode.Read);
                long available = maximumBytes;
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (entry.Length > available)
                        throw new IOException("This skin archive expands beyond the limit of " + maximumBytes + " bytes.");
                    available -= entry.Length;
                }

                var plan = new List<KeyValuePair<ZipArchiveEntry, string>>();
                int skipped = 0;
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (IsArchiveRootEntry(entry.FullName)) { skipped++; continue; }
                    string target = Path.GetFullPath(Path.Combine(root, Sanitize(entry.FullName)));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("The .zip entry '" + entry.FullName
                            + "' would be extracted outside the destination folder, so nothing was extracted.");
                    plan.Add(new KeyValuePair<ZipArchiveEntry, string>(entry, target));
                }

                Directory.CreateDirectory(root);
                var buffer = new byte[81920];
                foreach (KeyValuePair<ZipArchiveEntry, string> item in plan)
                {
                    // A directory entry ("img/") has an empty Name and creates the folder only.
                    if (item.Key.Name.Length == 0) { Directory.CreateDirectory(item.Value); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Value));
                    using (Stream input = item.Key.Open())
                    using (var output = new FileStream(item.Value, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        CopyEntry(input, output, item.Key.Length, buffer);
                    // The extracted content is usable even if the destination cannot apply the ZIP timestamp.
                    try { File.SetLastWriteTime(item.Value, item.Key.LastWriteTime.LocalDateTime); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentOutOfRangeException) { }
                }
                return skipped;
            }
        }

        // The directory's lengths set the budget before extraction. Check the bytes actually returned by the
        // decompressor as well, before passing them to the destination.
        internal static void CopyEntry(Stream input, Stream output, long remaining, byte[] buffer)
        {
            int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                if (count > remaining)
                    throw new InvalidDataException("A skin archive entry expands beyond its declared length.");
                output.Write(buffer, 0, count);
                remaining -= count;
            }
            if (remaining != 0)
                throw new InvalidDataException("A skin archive entry ended before its declared length.");
        }

        /// <summary>True for an entry whose name is nothing but separators ("/", "\", "//"): it names the
        /// archive's root. An EMPTY name is not one of these: no archiver writes it, and it stays as
        /// ExtractToDirectory treats it.</summary>
        internal static bool IsArchiveRootEntry(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return false;
            foreach (char c in fullName)
                if (c != '/' && c != '\\') return false;
            return true;
        }

        private static string Sanitize(string fullName)
        {
            char[] chars = fullName.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                if (c < ' ' || c == '"' || c == '*' || c == ':' || c == '<' || c == '>' || c == '?' || c == '|')
                    chars[i] = '_';
            }
            return new string(chars);
        }
    }
}
