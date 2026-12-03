using AgentBroker.ClaudeAdapter;
using AgentBroker.CodexDesktopAdapter;
using Microsoft.Win32.SafeHandles;

namespace AgentBroker.Worker.Adapters;

// The operating-system boundaries of one engine check. Production uses Windows; synthetic checks replace single members, so
// an elevated engine, an elevated parent and a denied full query are tested without an elevated process.
internal sealed record CodexEngineProcesses(
    Func<int, string, KernelProcessImage> Open,
    Func<int, int> ParentOf,
    Func<uint, uint, (SafeProcessHandle? Process, int Error)> TryOpen,
    Func<SafeProcessHandle, ulong> Created,
    Func<string, SafeFileHandle> OpenImage,
    Func<SafeProcessHandle, SafeFileHandle, string> Compare,
    Func<SafeProcessHandle, SafeFileHandle, ulong, string> CompareLimited)
{
    internal static readonly CodexEngineProcesses Windows = new(CodexEngineImage.OpenProcess, WindowsCallerProcessResolver.ParentOf,
        CodexImageFile.TryOpenProcess, CodexImageFile.Created, path => CodexImageFile.OpenImage(path, FileShare.Read),
        CodexImageFile.Compare, CodexImageFile.CompareLimited);
}

internal static class CodexEngineImage
{
    internal const string EngineElevationUnknown = "engine_elevation_unknown";
    internal const string ParentElevationUnknown = "parent_elevation_unknown";

    // The caller owns the file only on success. Discovery supplies the holder. Verify that exact
    // live process, its GUI parent and the signature of the very file class 44 (or, for an elevated engine, the limited
    // comparison) compared.
    internal static SafeFileHandle? Open(CodexQueueTarget target, out string reason) =>
        Open(target, VsCodeCompatibilityProfile.VerifyHeldQueueImage, out reason);

    internal static SafeFileHandle? Open(CodexQueueTarget target, Func<string, SafeFileHandle, bool> verify,
        out string reason) => Open(target, verify, CodexEngineProcesses.Windows, out reason);

    internal static SafeFileHandle? Open(CodexQueueTarget target, Func<string, SafeFileHandle, bool> verify,
        CodexEngineProcesses processes, out string reason)
    {
        try { return OpenEngine(target, verify, processes, out reason); }
        catch (CodexImageObservationException error) { reason = error.Reason; return null; }
        catch (Exception error) when (CodexImageFile.ObservationError(error)) { reason = "image_process_query_failed"; return null; }
    }

    // Owner decision 2026-12-01 (lane elevwake, R1/R3): the engine and its VS Code parent are the only opens that admit an
    // ELEVATED same-user process. Every other KernelProcessImage caller keeps the refusal. Elevation that cannot be read is
    // named for the pane (R4), never "process open failed"; that code stays for a real open failure.
    internal static KernelProcessImage OpenProcess(int pid, string unknownElevation)
    {
        try { return KernelProcessImage.OpenAllowingElevated(pid); }
        catch (ProcessElevationException error) when (error.Unknown) { throw new CodexImageObservationException(unknownElevation); }
        catch (Exception error) when (CodexImageFile.ObservationError(error))
        { throw new CodexImageObservationException("image_process_open_failed"); }
    }

    private static SafeFileHandle? OpenEngine(CodexQueueTarget target, Func<string, SafeFileHandle, bool> verify,
        CodexEngineProcesses processes, out string reason)
    {
        reason = "holder_mismatch";
        if (target.ThreadId == Guid.Empty || target.Engine.Host != CodexEngineHost.Code ||
            target.Engine.Pid is <= 4 or > int.MaxValue || target.Engine.CreationFileTime == 0) return null;
        using var engine = processes.Open((int)target.Engine.Pid, EngineElevationUnknown);
        if (!engine.IsCurrentUser || engine.HasExited || engine.StartFileTime != target.Engine.CreationFileTime ||
            !string.Equals(engine.ImagePath, target.ImagePath, StringComparison.OrdinalIgnoreCase)) return null;
        int parent = processes.ParentOf(engine.ProcessId);
        if (parent <= 4) return null;
        using var gui = processes.Open(parent, ParentElevationUnknown);
        if (!gui.IsCurrentUser || gui.HasExited || gui.StartFileTime > engine.StartFileTime ||
            !string.Equals(Path.GetFileName(gui.ImagePath), "Code.exe", StringComparison.OrdinalIgnoreCase)) return null;
        // Class 44 needs PROCESS_QUERY_INFORMATION. Only an engine that is positively elevated AND denies it (error 5) takes
        // the limited comparison (R2); any other failure of the full open is a real open failure.
        var (full, error) = processes.TryOpen(0x0400, target.Engine.Pid);
        bool limited = full is null;
        if (limited && (error != CodexImageFile.ErrorAccessDenied || !engine.Elevated))
            throw new CodexImageObservationException("image_process_open_failed");
        var process = limited ? processes.TryOpen(CodexImageFile.ProcessQueryLimited, target.Engine.Pid).Process : full;
        if (process is null) throw new CodexImageObservationException("image_process_open_failed");
        using (process)
        {
            if (processes.Created(process) != target.Engine.CreationFileTime) return null;
            Func<SafeProcessHandle, SafeFileHandle, string> compare = limited
                ? (handle, file) => processes.CompareLimited(handle, file, target.Engine.CreationFileTime)
                : processes.Compare;
            var image = OpenCandidate(engine.ImagePath, process, verify, compare, processes.OpenImage, out reason);
            if (image is null) return null;
            try { if (!engine.HasExited && !gui.HasExited) return image; }
            catch { image.Dispose(); throw; }
            image.Dispose();
            reason = "holder_mismatch";
            return null;
        }
    }

    internal static SafeFileHandle? OpenCandidate(string path, SafeProcessHandle process,
        Func<string, SafeFileHandle, bool> verify, out string reason) =>
        OpenCandidate(path, process, verify, CodexImageFile.Compare, file => CodexImageFile.OpenImage(file, FileShare.Read), out reason);

    internal static SafeFileHandle? OpenCandidate(string path, SafeProcessHandle process,
        Func<string, SafeFileHandle, bool> verify, Func<SafeProcessHandle, SafeFileHandle, string> compare,
        Func<string, SafeFileHandle> openImage, out string reason)
    {
        SafeFileHandle image;
        try { image = openImage(path); }
        catch (CodexImageObservationException error) { reason = error.Reason; return null; }
        catch (Exception error) when (CodexImageFile.ObservationError(error)) { reason = "image_file_open_failed"; return null; }
        bool transfer = false;
        string failure = "image_comparison_failed";
        try
        {
            reason = compare(process, image);
            if (reason != "ok") return null;
            failure = "image_signature_check_failed";
            if (!verify(path, image))
            { reason = "image_unverified"; return null; }
            transfer = true;
            return image;
        }
        catch (Exception error) when (CodexImageFile.ObservationError(error)) { reason = failure; return null; }
        finally { if (!transfer) image.Dispose(); }
    }
}
