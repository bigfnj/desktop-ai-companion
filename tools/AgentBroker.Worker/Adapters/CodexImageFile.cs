using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using AgentBroker.CodexDesktopAdapter;
using AgentBroker.Pins;
using Microsoft.Win32.SafeHandles;

namespace AgentBroker.Worker.Adapters;

// The diagnostic is a fixed code. Native exception messages can contain a path.
internal sealed class CodexImageObservationException(string reason) : IOException(reason)
{
    internal string Reason { get; } = reason;
}

internal static class CodexImageFile
{
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ReadExecute = 0x80000000 | 0x20 | 0x100000;
    private static readonly Lazy<QueryImage?> Query = new(Bind);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate int QueryImage(SafeProcessHandle process, int informationClass, ref IntPtr file,
        int bytes, IntPtr returned);

    private static QueryImage? Bind()
    {
        IntPtr module = GetModuleHandleW("ntdll.dll");
        return module != IntPtr.Zero && NativeLibrary.TryGetExport(module, "NtQueryInformationProcess", out var symbol)
            ? Marshal.GetDelegateForFunctionPointer<QueryImage>(symbol) : null;
    }

    internal static SafeProcessHandle OpenProcess(uint pid)
    {
        var handle = OpenProcess(ProcessQueryInformation, false, pid);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        throw new CodexImageObservationException("image_process_open_failed");
    }

    internal const uint ProcessQueryLimited = 0x1000;
    internal const int ErrorAccessDenied = 5;

    /// <summary>An open that reports its Win32 error instead of throwing, so the caller can tell "denied" (5) from the rest.</summary>
    internal static (SafeProcessHandle? Process, int Error) TryOpenProcess(uint access, uint pid)
    {
        var handle = OpenProcess(access, false, pid);
        int error = Marshal.GetLastPInvokeError();
        if (!handle.IsInvalid) return (handle, 0);
        handle.Dispose();
        return (null, error);
    }

    // Lane elevwake (R2). An elevated engine denies a Medium worker PROCESS_QUERY_INFORMATION (measured 2026-12-01: 0x0400
    // error 5, 0x1000 opens), and class 44 needs 0x0400 even for an unelevated target (0xC0000022 on a 0x1000 handle).
    // What class 44 guaranteed: the kernel's image section of THAT process is backed by exactly the file object we hold, so
    // the signature we verify is the code that runs, whatever happened to the path. What this replacement still guarantees,
    // with only the limited handle: the kernel's creation-time image path equals the held file's final path (CodexEngineImage
    // and VerifyHeldPath); the held file cannot be written, renamed or deleted while held (no write or delete sharing); its
    // Authenticode signature is verified on that held handle; the process creation time matches; the running image's
    // SECTION_IMAGE_INFORMATION (class 37, readable with limited access) agrees with the held file on its full size, PE
    // checksum and machine; and the held file was last written no later than the process started. That is attribute
    // agreement, weaker than class 44's file-object binding. What it gives up: a different file put at the same path after
    // the engine started, with the same size, checksum and machine and an older write time, would pass. Nothing here assumes
    // the program directory is protected: the engine's token says nothing about who may change that directory, and a
    // same-user unelevated process may be able to (Codex A's review, 2026-12-01). It fails closed wherever the running
    // image's attributes or the held file's cannot be read: class 37 unavailable or short, a held file that is no PE image,
    // a write time that cannot be read, or any exception, each refuses. ChangeTime would catch a rename but is deliberately
    // NOT compared: an inherited-ACL propagation (the Codex sandbox setup writes ACEs) also moves it, which would refuse a
    // genuine engine.
    internal delegate int QuerySection(SafeProcessHandle process, int informationClass, IntPtr buffer, int bytes, out int returned);
    private static readonly Lazy<QuerySection?> Section = new(BindSection);

    private static QuerySection? BindSection()
    {
        IntPtr module = GetModuleHandleW("ntdll.dll");
        return module != IntPtr.Zero && NativeLibrary.TryGetExport(module, "NtQueryInformationProcess", out var symbol)
            ? Marshal.GetDelegateForFunctionPointer<QuerySection>(symbol) : null;
    }

    internal readonly record struct ImageFacts(ulong FileSize, uint CheckSum, ushort Machine);

    internal static string CompareLimited(SafeProcessHandle process, SafeFileHandle file, ulong created) =>
        CompareLimited(process, file, created, Section.Value, ReadFileFacts, LastWriteTime);

    internal static string CompareLimited(SafeProcessHandle process, SafeFileHandle file, ulong created, QuerySection? query,
        Func<SafeFileHandle, ImageFacts?> readFile, Func<SafeFileHandle, ulong> lastWrite)
    {
        if (query is null) return "image_section_unavailable";
        // SECTION_IMAGE_INFORMATION is 64 bytes on x64: Machine at 0x30, ImageFileSize at 0x38, CheckSum at 0x3C.
        IntPtr buffer = Marshal.AllocHGlobal(64);
        ImageFacts running;
        try
        {
            if (query(process, 37, buffer, 64, out int returned) != 0 || returned != 64) return "image_section_unavailable";
            running = new((uint)Marshal.ReadInt32(buffer, 0x38), (uint)Marshal.ReadInt32(buffer, 0x3C), (ushort)Marshal.ReadInt16(buffer, 0x30));
        }
        finally { Marshal.FreeHGlobal(buffer); }
        if (readFile(file) is not { } held || held != running) return "image_section_mismatch";
        ulong written = lastWrite(file);
        return written == 0 || written > created ? "image_changed_after_start" : "ok";
    }

    // Size, PE checksum and machine of the held file, read through the held handle only. Null when it is no PE image.
    internal static ImageFacts? ReadFileFacts(SafeFileHandle file)
    {
        long length = RandomAccess.GetLength(file);
        var header = new byte[4096];
        int read = RandomAccess.Read(file, header, 0);
        if (read < 0x40 || header[0] != (byte)'M' || header[1] != (byte)'Z') return null;
        int pe = BitConverter.ToInt32(header, 0x3C);
        if (pe < 0x40 || pe > read - 24 - 68 || BitConverter.ToUInt32(header, pe) != 0x00004550) return null;
        return new((ulong)length, BitConverter.ToUInt32(header, pe + 24 + 64), BitConverter.ToUInt16(header, pe + 4));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { internal long Creation, LastAccess, LastWrite, Change; internal uint Attributes; }

    internal static ulong LastWriteTime(SafeFileHandle file) =>
        GetFileInformationByHandleEx(file, 0, out BasicInfo info, (uint)Marshal.SizeOf<BasicInfo>()) && info.LastWrite > 0
            ? (ulong)info.LastWrite : 0;

    internal static SafeFileHandle OpenImage(string path, FileShare share)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw new CodexImageObservationException("image_file_open_failed");
        var file = CreateFileW(path, ReadExecute, share, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (file.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            file.Dispose();
            throw new CodexImageObservationException(FileOpenReason(error));
        }
        try { WindowsAuthenticode.VerifyHeldPath(file, path); return file; }
        catch (Exception error) when (ObservationError(error))
        {
            file.Dispose();
            throw new CodexImageObservationException("image_held_path_failed");
        }
        catch { file.Dispose(); throw; }
    }

    internal static string FileOpenReason(int error) => error switch
    {
        2 or 3 => "image_file_not_found",
        5 => "image_file_access_denied",
        32 or 33 => "image_file_in_use",
        _ => "image_file_open_failed"
    };

    internal static string FinalPath(SafeFileHandle file)
    {
        var path = new StringBuilder(32768);
        uint size = GetFinalPathNameByHandleW(file, path, (uint)path.Capacity, 0);
        if (size == 0 || size >= path.Capacity) throw new IOException("image_path_unavailable");
        string value = path.ToString();
        if (!value.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) throw new IOException("image_path_unavailable");
        return value[4..];
    }

    internal static SafeFileHandle HoldDirectory(string directory, out string canonical)
    {
        if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("directory_unverified");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        for (string? part = full; part is not null; part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("directory_unverified");
        // FILE_TRAVERSE participates in file sharing. Keep the directory open without delete sharing.
        var handle = CreateFileW(full, 0x20 | 0x80, FileShare.ReadWrite, IntPtr.Zero, 3,
            0x02000000 | 0x00200000, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            canonical = Path.TrimEndingDirectorySeparator(FinalPath(handle));
            if (!string.Equals(full, canonical, StringComparison.OrdinalIgnoreCase)) throw new IOException("directory_unverified");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct FileId(ulong Volume, ulong IdLow, ulong IdHigh);

    internal static bool TryReadId(SafeFileHandle file, out FileId id) =>
        GetFileInformationByHandleEx(file, 18, out id, (uint)Marshal.SizeOf<FileId>());

    internal static SafeFileHandle CreateAttemptDirectory(string root, out string path)
    {
        var parent = Path.GetDirectoryName(root) ?? throw new IOException("directory_unverified");
        using var heldParent = HoldDirectory(parent, out _);
        Directory.CreateDirectory(root);
        using var heldRoot = HoldDirectory(root, out var canonicalRoot);
        path = Path.Combine(canonicalRoot, Guid.NewGuid().ToString("N"));
        if (!CreateDirectoryW(path, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        return HoldDirectory(path, out _);
    }

    internal static void ReleaseAttemptDirectory(SafeFileHandle directory, string path)
    {
        // The launch handle denies deletion. Reopen for DELETE, then compare the file ID so
        // a replacement at the same path cannot be removed. Windows preserves nonempty directories.
        bool identified;
        FileId original;
        try { identified = TryReadId(directory, out original); }
        finally { directory.Dispose(); }
        if (identified) DeleteEmptyAttempt(path, original);
    }

    internal static void DeleteEmptyAttempt(string path, FileId original)
    {
        using var cleanup = CreateFileW(path, 0x10000 | 0x80, FileShare.None, IntPtr.Zero, 3,
            0x02000000 | 0x00200000, IntPtr.Zero);
        if (cleanup.IsInvalid || !TryReadId(cleanup, out var current) || current != original) return;
        byte delete = 1;
        SetFileInformationByHandle(cleanup, 4, ref delete, 1);
    }

    internal static string Compare(SafeProcessHandle process, SafeFileHandle file) => Compare(process, file, Query.Value);

    internal static string Compare(SafeProcessHandle process, SafeFileHandle file, QueryImage? query)
    {
        if (query is null) return "image_comparison_unavailable";
        bool borrowed = false;
        try
        {
            file.DangerousAddRef(ref borrowed);
            IntPtr value = file.DangerousGetHandle();
            return Reason(query(process, 44, ref value, IntPtr.Size, IntPtr.Zero));
        }
        finally { if (borrowed) file.DangerousRelease(); }
    }

    internal static string Reason(int status) => status switch
    {
        0 => "ok",
        unchecked((int)0xC0000001) => "image_mismatch_or_gone",
        unchecked((int)0xC0000022) => "image_comparison_denied",
        unchecked((int)0xC0000002) or unchecked((int)0xC0000003) or unchecked((int)0xC00000BB) => "image_comparison_unsupported",
        _ => "image_comparison_failed"
    };

    internal static ulong Created(SafeProcessHandle process) =>
        GetProcessTimes(process, out var created, out _, out _, out _) ? created : 0;

    internal static bool ObservationError(Exception error) => error is IOException or UnauthorizedAccessException or
        Win32Exception or ArgumentException or InvalidOperationException or NotSupportedException or
        DllNotFoundException or EntryPointNotFoundException or System.Security.Cryptography.CryptographicException or
        System.Formats.Asn1.AsnContentException or DesktopAdapterException;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string module);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeProcessHandle process,
        out ulong created, out ulong exited, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file, StringBuilder path, uint capacity, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
    [DllImport("kernel32.dll")] private static extern bool GetFileInformationByHandleEx(SafeFileHandle file,
        int infoClass, out FileId data, uint size);
    [DllImport("kernel32.dll")] private static extern bool GetFileInformationByHandleEx(SafeFileHandle file,
        int infoClass, out BasicInfo data, uint size);
    [DllImport("kernel32.dll")] private static extern bool SetFileInformationByHandle(SafeFileHandle file,
        int infoClass, ref byte data, uint size);
}
