using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DesktopAICompanion
{
    internal static partial class CatalogTickVariantSelfTest
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFilePointerEx(SafeFileHandle file, long offset, out long position, uint origin);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeNameForVolumeMountPoint(string mount, StringBuilder volume, int capacity);

        private const string GalleryLinkNotRun =
            "NOT RUN: GALLERY_LINKED_XML (Windows file symlink privilege unavailable, error 1314)";

        internal static bool RunGallery()
        {
            var report = new StringBuilder();
            bool ok = true, complete = false;
            void Check(string name, bool passed)
            {
                report.AppendLine((passed ? "PASS: " : "FAIL: ") + name);
                ok &= passed;
            }
            try
            {
                using (var assembly = File.OpenRead(typeof(CatalogTickVariantSelfTest).Assembly.Location))
                    report.AppendLine("GALLERY_HOST_SHA256=" + Convert.ToHexString(SHA256.HashData(assembly)));
                complete = GalleryFileAccess(Check, true, note => report.AppendLine(note));
            }
            catch (Exception ex) { Check("Gallery fixture threw " + ex.GetType().Name + ": " + ex.Message, false); }
            report.AppendLine(!ok ? "RESULT=FAIL" : complete ? "RESULT=PASS" : "RESULT=NOT_RUN");
            Console.Out.Write(report.ToString());
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "dp-catalog-gallery-selftest.txt"), report.ToString()); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            return ok && complete;
        }

        // All files and alias targets are newly created under this invocation's private temporary directory.
        private static bool GalleryFileAccess(Action<string, bool> check, bool requireFileLink, Action<string> note)
        {
            bool complete = true;
            string scratch = Path.Combine(Path.GetTempPath(), "gallery-files-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            try
            {
                const string id = "gallery-test-pet";
                const int smallLimit = 4096;
                string pets = Path.Combine(scratch, "profile", "pets");
                string entry = Path.Combine(pets, id);
                Directory.CreateDirectory(entry);
                string leaf = Path.Combine(entry, "animations.xml");
                CheckGalleryDigestWork(check, pets, id, leaf);
                byte[] content = Encoding.UTF8.GetBytes("<animations><!-- gallery fixture --></animations>");
                File.WriteAllBytes(leaf, content);

                // A leaf alias stays inside its own entry; the folder alias is another name for that entry.
                string leafEntry = Path.Combine(pets, "gallery-leaf");
                Directory.CreateDirectory(leafEntry);
                string leafAlias = Path.Combine(leafEntry, "animations.xml");
                string sameEntry = Path.Combine(leafEntry, "fixture.xml");
                File.WriteAllBytes(sameEntry, content);
                string folderTarget = Directory.CreateDirectory(Path.Combine(leafEntry, "folder-target")).FullName;
                bool junctionRefused = false;
                WithGalleryJunction(leafAlias, folderTarget, () => junctionRefused = GalleryLeafRefused(pets));
                string prepared = requireFileLink ? Environment.GetEnvironmentVariable("DESKTOP_AI_COMPANION_GALLERY_LINK_FIXTURE") : null;
                bool? fileRefused = prepared == null
                    ? ProbeNewGalleryLink(pets, leafAlias, sameEntry)
                    : ProbePreparedGalleryLink(prepared, note);
                if (fileRefused.HasValue) check("GALLERY_LINKED_XML", junctionRefused && fileRefused.Value);
                else
                {
                    complete = false;
                    note(GalleryLinkNotRun);
                    if (!requireFileLink || !junctionRefused) check("GALLERY_XML_LEAF_JUNCTION", junctionRefused);
                }

                string entryAlias = Path.Combine(pets, "gallery-alias");
                WithGalleryJunction(entryAlias, entry, delegate
                {
                    CatalogActResult result = CatalogFiles.ReadGalleryPetXml(pets, "gallery-alias", smallLimit,
                        out byte[] bytes, out string error);
                    check("GALLERY_LINKED_ENTRY", result == CatalogActResult.NotAFile && bytes == null &&
                        error == CatalogFiles.LinkReason);
                });

                bool direct = false, ancestor = false;
                string rootAlias = Path.Combine(scratch, "redirected-pets");
                WithGalleryJunction(rootAlias, pets, delegate
                {
                    direct = CatalogFiles.ReadGalleryPetXml(rootAlias, id, smallLimit, out byte[] bytes, out _) ==
                        CatalogActResult.Done && bytes != null && bytes.SequenceEqual(content);
                });
                string profileAlias = Path.Combine(scratch, "redirected-profile");
                WithGalleryJunction(profileAlias, Path.Combine(scratch, "profile"), delegate
                {
                    ancestor = CatalogFiles.ReadGalleryPetXml(Path.Combine(profileAlias, "pets"), id, smallLimit,
                        out byte[] bytes, out _) == CatalogActResult.Done && bytes != null && bytes.SequenceEqual(content);
                });
                string mount = Path.GetPathRoot(pets);
                var volume = new StringBuilder(128);
                bool volumeRoot = GetVolumeNameForVolumeMountPoint(mount, volume, volume.Capacity) &&
                    CatalogFiles.ReadGalleryPetXml(Path.Combine(volume.ToString(), Path.GetRelativePath(mount, pets)),
                        id, smallLimit, out byte[] volumeBytes, out _) == CatalogActResult.Done &&
                    volumeBytes != null && volumeBytes.SequenceEqual(content);
                check("GALLERY_REDIRECTED_ROOT", direct && ancestor && volumeRoot);
                check("GALLERY_DANGLING_ROOT", GalleryDanglingRoot(scratch, id));
                check("GALLERY_KNOWN_FILE_READ_RIGHTS", GalleryKnownFileReadRights(scratch, id, content));

                const int prefixLength = 5;
                int observations = 0;
                bool positioned = false;
                CatalogActResult held = CatalogFiles.ReadGalleryPetXml(pets, id, smallLimit,
                    out byte[] retainedBytes, out _, handle =>
                    {
                        observations++;
                        if (handle == null || handle.IsClosed || handle.IsInvalid) return;
                        // A second ordinary open starts at zero. Only a read from this handle starts after the prefix.
                        positioned = SetFilePointerEx(handle, prefixLength, out _, 0);
                    });
                CatalogActResult unobserved = CatalogFiles.ReadGalleryPetXml(pets, id, smallLimit,
                    out byte[] allBytes, out _);
                check("PET_XML_RETAINED_BYTES", held == CatalogActResult.Done && observations == 1 && positioned &&
                    retainedBytes != null && retainedBytes.SequenceEqual(content.Skip(prefixLength)) &&
                    unobserved == CatalogActResult.Done && allBytes != null && allBytes.SequenceEqual(content));

                int limit = CompanionXmlValidator.MaximumXmlBytes;
                byte[] atLimit = new byte[limit];
                Array.Fill(atLimit, (byte)' ');
                content.CopyTo(atLimit, 0);
                File.WriteAllBytes(leaf, atLimit);
                bool fits = CatalogFiles.ReadGalleryPetXml(pets, id, limit, out byte[] fullBytes, out _) ==
                    CatalogActResult.Done && fullBytes != null && fullBytes.SequenceEqual(atLimit);
                using (var stream = new FileStream(leaf, FileMode.Append, FileAccess.Write, FileShare.None))
                    stream.WriteByte((byte)' ');
                int oversizeAdmissions = 0;
                CatalogActResult over = CatalogFiles.ReadGalleryPetXml(pets, id, limit, out byte[] overBytes,
                    out string why, handle => oversizeAdmissions++);
                check("PET_XML_BOUNDARY", fits && over == CatalogActResult.Unreadable && overBytes == null &&
                    oversizeAdmissions == 0 && why == "Pet file too large.");
            }
            finally { Directory.Delete(scratch, true); }

            GalleryUse(check);
            return complete;
        }

        private static void CheckGalleryDigestWork(Action<string, bool> check, string pets, string id, string leaf)
        {
            // A complete one-frame pet with a one-pixel sheet and icon. Its exact UTF-8 bytes have a fixed digest.
            const string definition =
                "<animations xmlns=\"https://esheep.petrucci.ch/\"><header><author>Fixture</author>" +
                "<title>Gallery</title><petname>Pixel</petname><version>1</version><info>Test pet</info>" +
                "<application>1</application><icon>AAABAAEAAQEAAAEAIAAwAAAAFgAAACgAAAABAAAAAgAAAAEAIAAAAAAAAAAA" +
                "AAAAAAAAAAAAAAAAAAAAAAD/////AAAAAA==</icon></header>" +
                "<image><tilesx>1</tilesx><tilesy>1</tilesy><transparency>magenta</transparency>" +
                "<png>iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJc" +
                "EhZcwAADsMAAA7DAcdvqGQAAAANSURBVBhXY/j///9/AAn7A/0FQ0XKAAAAAElFTkSuQmCC</png></image>" +
                "<spawns><spawn id=\"1\" probability=\"1\"><x>0</x><y>0</y><next>1</next></spawn></spawns>" +
                "<animations><animation id=\"1\"><name>idle</name>" +
                "<start><x>0</x><y>0</y><interval>100</interval></start>" +
                "<end><x>0</x><y>0</y><interval>100</interval></end>" +
                "<sequence repeat=\"1\" repeatfrom=\"0\"><frame>0</frame><next probability=\"1\">1</next></sequence>" +
                "</animation></animations><childs/></animations>";
            const string knownDigest = "5bac2e2501af4e246d5caa594ad03fe63ad7644f0b2f05760d1499fc115afdb9";
            byte[] content = Encoding.UTF8.GetBytes(definition);
            File.WriteAllBytes(leaf, content);
            int digests = 0;
            long hashedBytes = 0;
            var previous = CatalogFiles.DigestComputedForSelfTest;
            try
            {
                CatalogFiles.DigestComputedForSelfTest = (handle, count) => { digests++; hashedBytes += count; };
                CatalogActResult read = CatalogFiles.ReadGalleryPetXml(pets, id, CompanionXmlValidator.MaximumXmlBytes,
                    out byte[] bytes, out _);
                check("GALLERY_DEFINITION_READ_WITHOUT_DIGEST", read == CatalogActResult.Done && bytes != null &&
                    bytes.SequenceEqual(content) && digests == 0);

                digests = 0;
                hashedBytes = 0;
                CatalogFileObservation observed = CatalogFiles.Observe(leaf);
                check("GALLERY_OBSERVE_KNOWN_DIGEST", observed.State == CatalogFileState.Hashed &&
                    observed.Hash == knownDigest && digests == 1 && hashedBytes == content.Length);
            }
            finally { CatalogFiles.DigestComputedForSelfTest = previous; }
        }

        private static bool GalleryDanglingRoot(string scratch, string id)
        {
            string removed = Directory.CreateDirectory(Path.Combine(scratch, "detached-library")).FullName;
            string configured = Path.Combine(scratch, "configured-library");
            bool matched = false;
            WithGalleryJunction(configured, removed, delegate
            {
                // Model a disconnected private library. Only the explicit, newly created empty target is removed.
                Directory.Delete(removed, false);
                bool stillConfigured = (File.GetAttributes(configured) & FileAttributes.ReparsePoint) != 0;
                CatalogActResult dangling = CatalogFiles.ReadGalleryPetXml(configured, id, 4096,
                    out byte[] danglingBytes, out string reason);
                CatalogActResult absent = CatalogFiles.ReadGalleryPetXml(removed, id, 4096,
                    out byte[] absentBytes, out _);
                matched = stillConfigured && !Directory.Exists(removed) && dangling == CatalogActResult.Unsafe &&
                    danglingBytes == null && !string.IsNullOrWhiteSpace(reason) &&
                    absent == CatalogActResult.AlreadyAbsent && absentBytes == null;
            });
            return matched;
        }

        private static bool GalleryKnownFileReadRights(string scratch, string id, byte[] content)
        {
            string library = Directory.CreateDirectory(Path.Combine(scratch, "known-file-library")).FullName;
            string entry = Directory.CreateDirectory(Path.Combine(library, id)).FullName;
            string leaf = Path.Combine(entry, "animations.xml");
            try
            {
                File.WriteAllBytes(leaf, content);
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    foreach (string path in new[] { entry, library })
                    {
                        var dir = new DirectoryInfo(path);
                        var acl = dir.GetAccessControl(AccessControlSections.Access);
                        // This deny applies only to listing this fresh directory. Its known child keeps its own permissions.
                        acl.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.ListDirectory,
                            InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
                        dir.SetAccessControl(acl);
                    }
                }
                bool ListingDenied(string directory)
                {
                    try { Directory.GetFileSystemEntries(directory); return false; }
                    catch (UnauthorizedAccessException) { return true; }
                }
                bool rootListingDenied = ListingDenied(library);
                bool entryListingDenied = ListingDenied(entry);
                CatalogActResult read = CatalogFiles.ReadGalleryPetXml(library, id, 4096,
                    out byte[] bytes, out string error);
                return rootListingDenied && entryListingDenied && read == CatalogActResult.Done &&
                    error == null && bytes != null && bytes.SequenceEqual(content);
            }
            finally
            {
                // No enumeration or permission reset is needed to retire these three known, owned paths.
                File.Delete(leaf);
                Directory.Delete(entry, false);
                Directory.Delete(library, false);
            }
        }

        private static bool GalleryLeafRefused(string pets)
        {
            return CatalogFiles.ReadGalleryPetXml(pets, "gallery-leaf", 4096, out byte[] bytes, out string error) ==
                CatalogActResult.NotAFile && bytes == null && error == CatalogFiles.LinkReason;
        }

        private static bool? ProbeNewGalleryLink(string pets, string link, string target)
        {
            try { File.CreateSymbolicLink(link, target); }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 1314)
            {
                return null;
            }
            try { return GalleryLeafRefused(pets); }
            finally { File.Delete(link); }
        }

        // A focused verifier can prepare the one file symlink while the application remains unelevated.
        // Inspect only the agreed sibling of its private marker directory, without writing into it.
        private static bool ProbePreparedGalleryLink(string supplied, Action<string> note)
        {
            try { return PreparedGalleryLinkRefused(supplied, note); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            note("INFO: GALLERY_LINKED_XML prepared file symlink could not be inspected.");
            return false;
        }

        private static bool PreparedGalleryLinkRefused(string supplied, Action<string> note)
        {
            string parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
            if (parent != null)
            {
                string expected = Path.Combine(parent, "gallery-link-fixture");
                string entry = Path.Combine(expected, "gallery-leaf");
                string target = Path.Combine(entry, "fixture.xml");
                if (string.Equals(supplied, expected, StringComparison.OrdinalIgnoreCase) &&
                    (File.GetAttributes(expected) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory &&
                    (File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory &&
                    (File.GetAttributes(target) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                {
                    var link = new FileInfo(Path.Combine(entry, "animations.xml"));
                    string destination = link.LinkTarget;
                    if (destination != null && (link.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) ==
                            FileAttributes.ReparsePoint &&
                        string.Equals(Path.GetFullPath(destination, entry), target, StringComparison.OrdinalIgnoreCase))
                        return GalleryLeafRefused(expected);
                }
            }
            note("INFO: GALLERY_LINKED_XML prepared file symlink did not match the private fixture.");
            return false;
        }

        private static void WithGalleryJunction(string alias, string target, Action verify)
        {
            if (!MakeJunction(alias, target)) throw new IOException("Could not create private gallery directory alias.");
            try { verify(); }
            finally { Directory.Delete(alias, false); }
        }
    }
}
