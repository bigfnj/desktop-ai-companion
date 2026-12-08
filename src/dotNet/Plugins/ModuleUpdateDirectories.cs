using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DesktopAICompanion.Plugins
{
    // Hold the existing parents of an update for the duration of its file operations.
    // The leaves themselves have to move; check them before each move or cleanup.
    internal sealed class ModuleUpdateDirectories : IDisposable
    {
        internal const int MaximumNameLength = 255;
        private readonly Dictionary<string, SafeFileHandle> parents = new Dictionary<string, SafeFileHandle>(StringComparer.Ordinal);

        internal static void RequireName(string id)
        {
            if (!IsValidName(id))
                throw new InvalidDataException("The update record must name one module folder. Check the saved module name before retrying.");
        }

        internal static bool IsValidName(string id) => !string.IsNullOrWhiteSpace(id) && id == id.Trim() &&
            !id.EndsWith(".", StringComparison.Ordinal) && id.Length <= MaximumNameLength &&
            id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && id == Path.GetFileName(id) &&
            !SecureDownload.IsReservedDeviceName(id);

        internal static string Child(string root, string id, string suffix)
        {
            RequireName(id);
            string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            string name = id + suffix;
            if (name.Length > MaximumNameLength) throw new InvalidDataException("The module folder name is too long to stage an update.");
            string path = Path.GetFullPath(Path.Combine(parent, name));
            RequireDirectChild(parent, path, name);
            return path;
        }

        internal static void RequireDirectChild(string parent, string path, string name)
        {
            if (!string.Equals(Path.GetDirectoryName(path), parent, StringComparison.Ordinal) ||
                !string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The update folder is not the named immediate child of its expected parent.");
        }

        private const uint TraverseAndReadAttributes = 0xa0, OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
            uint creation, uint flags, IntPtr template);

        [StructLayout(LayoutKind.Sequential)]
        private struct AttributeTag { internal FileAttributes Attributes; internal uint ReparseTag; }

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
            out AttributeTag attributes, uint size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

        private static string FinalPath(SafeFileHandle handle)
        {
            var path = new StringBuilder(512);
            uint count = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 0);
            if (count >= path.Capacity)
            {
                path.EnsureCapacity(checked((int)count + 1));
                count = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 0);
            }
            if (count == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (count >= path.Capacity) throw new IOException("The module update path could not be resolved.");
            return Path.TrimEndingDirectorySeparator(path.ToString());
        }

        // The long form (N-host-module-staging-long-path-01): the apphost declares no longPathAware, so a plain path of 260
        // characters or more answered ERROR_PATH_NOT_FOUND and read as absent, and a folder Directory.CreateDirectory had
        // just made "could not be verified". Callers pass full paths (Child, HoldRoot, GetFullPath), and HoldParent's
        // GetDirectoryName walk keeps them full. FinalPath answers the \\?\ spelling however the handle was opened, so the
        // comparisons over it are unchanged.
        private static SafeFileHandle OpenPlainDirectory(string path)
        {
            var handle = CreateFileW(DesktopAICompanion.Shimeji.ParityTracePaths.LongPathForm(path), TraverseAndReadAttributes,
                FileShare.ReadWrite, IntPtr.Zero, 3, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
            try
            {
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 2 || error == 3) { handle.Dispose(); return null; }
                    throw new Win32Exception(error);
                }
                if (!GetFileInformationByHandleEx(handle, 9, out AttributeTag info, 8))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new InvalidDataException("The update path contains a linked folder or a file where a regular folder is required.");
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        private bool HoldParent(string path, bool create)
        {
            var chain = new Stack<string>();
            for (string part = path; part != null && !parents.ContainsKey(part); part = Path.GetDirectoryName(part))
                chain.Push(part);
            while (chain.Count != 0)
            {
                string part = chain.Pop();
                var handle = OpenPlainDirectory(part);
                if (handle == null && create)
                {
                    Directory.CreateDirectory(part);
                    handle = OpenPlainDirectory(part);
                    if (handle == null) throw new DirectoryNotFoundException("The update folder disappeared while it was being created.");
                }
                if (handle == null) return false;
                parents.Add(part, handle);
            }
            return true;
        }

        internal bool Present(string path, bool createParents = false)
        {
            string parent = Path.GetDirectoryName(path);
            if (!HoldParent(parent, createParents)) return false;
            using (var leaf = OpenPlainDirectory(path))
            {
                if (leaf == null) return false;
                if (parent != null) RequireDirectChild(FinalPath(parents[parent]), FinalPath(leaf), Path.GetFileName(path));
                return true;
            }
        }

        internal bool HoldRoot(string root) => HoldParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), false);

        internal void Move(string source, string destination)
        {
            if (!Present(source)) throw new DirectoryNotFoundException("The source of the module update is missing.");
            if (Present(destination)) throw new IOException("The destination of the module update is occupied.");
            Directory.Move(source, destination);
        }

        internal void DeleteIfPresent(string path)
        {
            if (Present(path)) Directory.Delete(path, true);
        }

        public void Dispose()
        {
            foreach (var handle in parents.Values) handle.Dispose();
            parents.Clear();
        }
    }
}
