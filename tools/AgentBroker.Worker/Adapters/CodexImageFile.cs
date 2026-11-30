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
    [DllImport("kernel32.dll")] private static extern bool SetFileInformationByHandle(SafeFileHandle file,
        int infoClass, ref byte data, uint size);
}
