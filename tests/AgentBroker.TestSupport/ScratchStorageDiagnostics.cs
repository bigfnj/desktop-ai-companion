using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentBroker.TestSupport;

// Failure context for the two synthetic storage fixtures. Report path forms and comparisons, never absolute paths or GUIDs.
internal static class ScratchStorageDiagnostics
{
    internal static string Site(Exception error)
    {
        var frame = new StackTrace(error, true).GetFrames().FirstOrDefault(f =>
            f.GetMethod()?.DeclaringType?.Namespace?.StartsWith("AgentBroker.Worker", StringComparison.Ordinal) == true);
        var method = frame?.GetMethod();
        if (method is null || frame is null) return error.GetType().Name;
        var line = frame.GetFileLineNumber();
        string position = line > 0 ? "line-" + line : "IL-" + frame.GetILOffset();
        return $"{error.GetType().Name}@{method.DeclaringType!.Name}.{method.Name}/{position}";
    }

    internal static void Report(Action<string> write, string probe, string fixtureDirectory, string requested, Func<string> predicate)
    {
        string details;
        try { details = $"predicate={predicate()} {Inspect(fixtureDirectory, requested)}"; }
        catch (Exception error) { details = "observation=" + error.GetType().Name; }
        try { write($"{probe} {details}"); }
        catch (Exception) { } // The test's original failure still owns its exit and exception.
    }

    internal static bool IsFixtureReport(string text, string probe, string root) =>
        text.StartsWith(probe + " predicate=", StringComparison.Ordinal) &&
        text.Contains('@') && (text.Contains("/line-", StringComparison.Ordinal) || text.Contains("/IL-", StringComparison.Ordinal)) &&
        text.Contains(" sample=", StringComparison.Ordinal) &&
        text.Contains(" filesystem=NTFS dos=", StringComparison.Ordinal) && text.Contains(" guid=", StringComparison.Ordinal) &&
        !text.Contains(root, StringComparison.OrdinalIgnoreCase) && !text.Contains(@"\\?\", StringComparison.Ordinal);

    private static string Inspect(string fixtureDirectory, string requested)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fixtureDirectory));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(requested));
        int? requestedOpenError = null;
        for (string? path = target; path is not null; path = Path.GetDirectoryName(path))
        {
            if (!string.Equals(path, root, StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) break;

            // Open an attribute-only diagnostic handle. Stage may have cleaned up its owned leaf before rethrowing.
            using var handle = CreateFileW(@"\\?\" + path, 0x80, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
                FileMode.Open, 0x02000000 | 0x00200000, IntPtr.Zero);
            string sample = path == target ? "requested" : "ancestor";
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastPInvokeError();
                requestedOpenError ??= error;
                if (!string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) continue;
                return $"sample={sample} requested-open-error={requestedOpenError} open-error={error} filesystem=unavailable dos=unavailable guid=unavailable";
            }
            var fs = new StringBuilder(261);
            string fileSystem = GetVolumeInformationByHandleW(handle, null, 0, out _, out _, out _, fs, (uint)fs.Capacity)
                ? fs.ToString() : "win32-" + Marshal.GetLastPInvokeError();
            string prior = requestedOpenError.HasValue ? $" requested-open-error={requestedOpenError}" : "";
            return $"sample={sample}{prior} filesystem={fileSystem} dos={PathForm(handle, path, 0)} guid={PathForm(handle, path, 1)}";
        }
        return "sample=outside-fixture";
    }

    private static string PathForm(SafeFileHandle handle, string path, uint flags)
    {
        var value = new StringBuilder(32768);
        uint count = GetFinalPathNameByHandleW(handle, value, (uint)value.Capacity, flags);
        if (count == 0) return "win32-" + Marshal.GetLastPInvokeError();
        if (count >= value.Capacity) return "buffer-too-small";
        string final = value.ToString();
        if (flags == 0)
        {
            if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return "unc";
            if (!final.StartsWith(@"\\?\", StringComparison.Ordinal)) return "other-form";
            if (string.Equals(final[4..], path, StringComparison.Ordinal)) return "exact";
            return string.Equals(final[4..], path, StringComparison.OrdinalIgnoreCase) ? "case-only" : "different";
        }
        int ending = final.IndexOf(@"}\", StringComparison.Ordinal);
        if (!final.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || ending < 0) return "other-form";
        string suffix = path[(Path.GetPathRoot(path)?.Length ?? 0)..];
        return string.Equals(final[(ending + 2)..], suffix, StringComparison.OrdinalIgnoreCase)
            ? "volume-matching-suffix" : "volume-different-suffix";
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
        FileMode disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, StringBuilder? volumeName, uint nameSize,
        out uint serial, out uint maxComponent, out uint flags, StringBuilder fs, uint fsSize);
}
