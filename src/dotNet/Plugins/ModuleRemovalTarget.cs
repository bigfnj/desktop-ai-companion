using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace DesktopAICompanion.Plugins
{
    // A removal is authorized against the directory the handle actually opened. Keep the
    // ancestors and the install directory in place while removing its contents.
    internal static class ModuleRemovalTarget
    {
        // Reserved DOS device stems (CON, NUL, COM1 and the like) are not refused here, by decision (marathon 1201, the long-path
        // lane's review): a removal acts on the literal folder name that enumeration or the marker gave it, and since the opens
        // below take the long form (N-host-module-staging-long-path-01) they open exactly that literal folder. A plain open of
        // such a name could resolve to the device instead. The update side's ModuleUpdateDirectories.IsValidName does refuse them.
        internal static void RequireFolderName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name == "." || name == ".." ||
                name != name.Trim() || name.EndsWith(".", StringComparison.Ordinal) ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name != Path.GetFileName(name))
                throw new InvalidDataException("the uninstall record does not name a single module folder. Reinstall the intended module before requesting its removal again.");
        }

        internal static void RequireInstalledChild(string root, string target, string folder)
        {
            if (!string.Equals(Path.GetDirectoryName(target), root, StringComparison.Ordinal) ||
                !string.Equals(Path.GetFileName(target), folder, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("the folder does not match the installed module. Restore the original module folder and restart to retry.");
        }

        internal static void RequirePlainDirectory(FileAttributes attributes)
        {
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InvalidDataException("the install path contains a linked folder or a file where a regular folder is required. Restore the original folder path and restart to retry.");
        }

        internal static void RequireModuleFile(string moduleFile)
        {
            if (moduleFile == null || (File.GetAttributes(moduleFile) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("the folder has no recognizable module DLL. Restore the original module files and restart to retry.");
        }

        private const uint ReadAttributes = 0x80, Traverse = 0x20, DeleteAccess = 0x10000;
        private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
        private const int AttributeTagInfo = 9, DispositionInfo = 4, FileIdInfo = 18;
        private const int HexDigestLength = 64, ReceiptBytes = HexDigestLength * 2 + 1;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
            uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
            out AttributeTag attributes, uint size);
        [StructLayout(LayoutKind.Sequential)]
        private struct AttributeTag { internal FileAttributes Attributes; internal uint ReparseTag; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref byte value, uint size);

        internal static SafeFileHandle OpenDirectory(string path, bool forRemoval)
        {
            // Traverse participates in share checks so an open ancestor denies rename until disposal.
            // The receipt can live under one of these ancestors. Its writer also needs write sharing there.
            uint access = ReadAttributes | (forRemoval ? DeleteAccess : Traverse);
            // The long form (N-host-module-staging-long-path-01): with no longPathAware manifest a plain path of 260 characters
            // or more answered ERROR_PATH_NOT_FOUND. Callers pass full paths (GetFullPath, DirectoryInfo.FullName, a
            // validated folder name under one). FinalPath answers the \\?\ spelling either way, so the receipt is unchanged.
            SafeFileHandle handle = CreateFileW(DesktopAICompanion.Shimeji.ParityTracePaths.LongPathForm(path), access,
                forRemoval ? FileShare.Read : FileShare.ReadWrite, IntPtr.Zero, 3, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
            try
            {
                if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, AttributeTagInfo, out AttributeTag info, 8))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                RequirePlainDirectory(info.Attributes);
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        /// <summary>
        /// Whether a module folder is there, from an actual open (marathon 1201 round 8, the review's point): true when a folder
        /// (linked or not) opens at the name; false ONLY when the open answers "not found" under a modules folder that itself
        /// opened, the rule PendingModuleRemovals.ReadIds keeps for the marker; and a throw for anything else (access denied,
        /// an I/O error, a network data root that dropped for a moment, something other than a folder at the name), so the
        /// caller decides nothing. Directory.Exists answered false for all of those, and a start that took a placed module for
        /// one never moved in put back an uninstall the user had replaced, which a later start then ran on the new module.
        /// </summary>
        internal static bool FolderThere(string modulesRoot, string folder)
        {
            RequireFolderName(folder);
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modulesRoot));
            // Held while the child is opened, so a "not found" is about this modules folder.
            using (OpenDirectory(root, false))
            // The long form, as OpenDirectory's: a plain path past the limit answered 3, not 2, and threw for a folder there.
            using (SafeFileHandle child = CreateFileW(DesktopAICompanion.Shimeji.ParityTracePaths.LongPathForm(Path.Combine(root, folder)),
                ReadAttributes, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, 3, OpenReparsePoint | BackupSemantics, IntPtr.Zero))
            {
                if (child.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 2) return false;
                    throw new Win32Exception(error);
                }
                if (!GetFileInformationByHandleEx(child, AttributeTagInfo, out AttributeTag info, 8))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if ((info.Attributes & FileAttributes.Directory) == 0)
                    throw new InvalidDataException("something other than a folder has the module folder's name");
                return true;
            }
        }

        private static string FinalPath(SafeFileHandle handle)
        {
            var buffer = new StringBuilder(512);
            uint count = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (count >= buffer.Capacity)
            {
                buffer.EnsureCapacity(checked((int)count + 1));
                count = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            }
            if (count == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (count >= buffer.Capacity) throw new IOException("The uninstall directory path could not be resolved.");
            return Path.TrimEndingDirectorySeparator(buffer.ToString());
        }

        // The receipt is separate from the editable queue. It binds restarts to the exact directory
        // the host recognized. A still-present install must also pass fresh DLL recognition.
        internal static string ReceiptPath(string marker, string folder) =>
            marker + "." + FolderDigest(folder) + ".removing";

        // A placement's durable intent (marathon 1201 round 6, PendingModuleRemovals.PlaceUnlessRemovedSince): the uninstall
        // lines it cancels, kept beside the marker until the module is in place or the lines are back, so a start after a
        // process that stopped in between can tell which happened.
        internal static string PlacementPath(string marker, string folder) =>
            marker + "." + FolderDigest(folder) + ".placing";

        internal static string FolderDigest(string folder) => Digest(folder.ToUpperInvariant());

        private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        [StructLayout(LayoutKind.Sequential)]
        private struct ObjectId { internal ulong Volume, Low, High; }
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out ObjectId id, uint size);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetFileTime(SafeFileHandle handle, out long creation, IntPtr access, IntPtr write);

        private static string Identity(SafeFileHandle handle)
        {
            if (!GetFileInformationByHandleEx(handle, FileIdInfo, out ObjectId id, (uint)Marshal.SizeOf<ObjectId>()) ||
                !GetFileTime(handle, out long created, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return $"{id.Volume:X16}{id.Low:X16}{id.High:X16}{created:X16}";
        }

        private static string ReadReceipt(string path, string binding)
        {
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (file.Length == ReceiptBytes)
                    {
                        byte[] bytes = new byte[ReceiptBytes];
                        file.ReadExactly(bytes);
                        string text = Encoding.ASCII.GetString(bytes);
                        if (text.StartsWith(binding + ":", StringComparison.Ordinal) &&
                            text.AsSpan(HexDigestLength + 1).IndexOfAnyExcept("0123456789ABCDEF") < 0)
                            return text.Substring(HexDigestLength + 1);
                    }
                    throw new InvalidDataException("The earlier uninstall receipt did not match this module and modules folder.");
                }
            }
            catch (FileNotFoundException) { return null; }
        }

        internal static void Remove(string modulesRoot, string folder, string markerPath, string line)
        {
            RequireFolderName(folder);
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modulesRoot));
            var ancestors = new Stack<string>();
            for (var directory = new DirectoryInfo(root); directory != null; directory = directory.Parent)
                ancestors.Push(directory.FullName);
            var held = new List<SafeFileHandle>();
            try
            {
                while (ancestors.Count != 0) held.Add(OpenDirectory(ancestors.Pop(), false));
                SafeFileHandle modules = held[held.Count - 1];
                string finalRoot = FinalPath(modules);
                string proof = ReceiptPath(markerPath, folder);
                string binding = Digest(Identity(modules) + "\n" + finalRoot + "\n" + Path.GetFullPath(markerPath) + "\n" + line);
                string recorded = ReadReceipt(proof, binding);
                SafeFileHandle targetHandle;
                try { targetHandle = OpenDirectory(Path.Combine(root, folder), true); }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 2 && recorded != null)
                {
                    // The parent is pinned. Only a proved, previously recognized removal may finish
                    // its remaining data, staging and grant cleanup without an install directory.
                    return;
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 2 && recorded == null)
                {
                    throw new IOException("the installed folder is missing and there is no receipt of an earlier uninstall. Restore the original module folder and restart to retry.", ex);
                }
                using (var install = targetHandle)
                {
                    string target = FinalPath(install);
                    RequireInstalledChild(finalRoot, target, folder);
                    string moduleFile = ModuleHost.FindModuleDll(target);
                    RequireModuleFile(moduleFile);
                    string installIdentity = Identity(install);
                    if (recorded == null)
                    {
                        if (!DesktopAICompanion.ModuleKit.AtomicFile.TryWriteAllText(proof, binding + ":" + installIdentity, null))
                            throw new IOException("The host could not save the verified uninstall receipt.");
                    }
                    else if (recorded != installIdentity)
                        throw new InvalidDataException("A different installation now occupies the marked module folder.");
                    // Keep the identifying DLL until other entries have gone. A sharing violation on
                    // another file then leaves the module recognizable for the next launch.
                    string[] entries = Directory.GetFileSystemEntries(target);
                    string primary = Array.Find(entries, e => string.Equals(e, moduleFile, StringComparison.Ordinal))
                        ?? Array.Find(entries, e => string.Equals(e, moduleFile, StringComparison.OrdinalIgnoreCase));
                    foreach (string entry in entries)
                    {
                        if (entry == primary) continue;
                        if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0) Directory.Delete(entry, true);
                        else File.Delete(entry);
                    }
                    if (primary != null) File.Delete(primary);
                    byte delete = 1;
                    if (!SetFileInformationByHandle(install, DispositionInfo, ref delete, 1))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
            }
            finally { for (int i = held.Count - 1; i >= 0; i--) held[i].Dispose(); }
        }
    }
}
