using AgentBroker.ClaudeAdapter;
using AgentBroker.CodexDesktopAdapter;
using Microsoft.Win32.SafeHandles;

namespace AgentBroker.Worker.Adapters;

internal static class CodexEngineImage
{
    // The caller owns the file only on success. Discovery supplies the holder. Verify that exact
    // live process, its GUI parent and the signature of the very file class 44 compared.
    internal static SafeFileHandle? Open(CodexQueueTarget target, out string reason) =>
        Open(target, VsCodeCompatibilityProfile.VerifyHeldQueueImage, out reason);

    internal static SafeFileHandle? Open(CodexQueueTarget target, Func<string, SafeFileHandle, bool> verify,
        out string reason)
    {
        try { return OpenEngine(target, verify, out reason); }
        catch (CodexImageObservationException error) { reason = error.Reason; return null; }
        catch (Exception error) when (CodexImageFile.ObservationError(error)) { reason = "image_process_query_failed"; return null; }
    }

    private static KernelProcessImage OpenProcess(int pid)
    {
        try { return new KernelProcessImage(pid); }
        catch (Exception error) when (CodexImageFile.ObservationError(error))
        { throw new CodexImageObservationException("image_process_open_failed"); }
    }

    private static SafeFileHandle? OpenEngine(CodexQueueTarget target, Func<string, SafeFileHandle, bool> verify,
        out string reason)
    {
        reason = "holder_mismatch";
        if (target.ThreadId == Guid.Empty || target.Engine.Host != CodexEngineHost.Code ||
            target.Engine.Pid is <= 4 or > int.MaxValue || target.Engine.CreationFileTime == 0) return null;
        using var engine = OpenProcess((int)target.Engine.Pid);
        if (!engine.IsCurrentUser || engine.HasExited || engine.StartFileTime != target.Engine.CreationFileTime ||
            !string.Equals(engine.ImagePath, target.ImagePath, StringComparison.OrdinalIgnoreCase)) return null;
        int parent = WindowsCallerProcessResolver.ParentOf(engine.ProcessId);
        if (parent <= 4) return null;
        using var gui = OpenProcess(parent);
        if (!gui.IsCurrentUser || gui.HasExited || gui.StartFileTime > engine.StartFileTime ||
            !string.Equals(Path.GetFileName(gui.ImagePath), "Code.exe", StringComparison.OrdinalIgnoreCase)) return null;
        using var process = CodexImageFile.OpenProcess(target.Engine.Pid);
        if (CodexImageFile.Created(process) != target.Engine.CreationFileTime) return null;
        var image = OpenCandidate(engine.ImagePath, process, verify, out reason);
        if (image is null) return null;
        try { if (!engine.HasExited && !gui.HasExited) return image; }
        catch { image.Dispose(); throw; }
        image.Dispose();
        reason = "holder_mismatch";
        return null;
    }

    internal static SafeFileHandle? OpenCandidate(string path, SafeProcessHandle process,
        Func<string, SafeFileHandle, bool> verify, out string reason)
    {
        SafeFileHandle image;
        try { image = CodexImageFile.OpenImage(path, FileShare.Read); }
        catch (CodexImageObservationException error) { reason = error.Reason; return null; }
        catch (Exception error) when (CodexImageFile.ObservationError(error)) { reason = "image_file_open_failed"; return null; }
        bool transfer = false;
        string failure = "image_comparison_failed";
        try
        {
            reason = CodexImageFile.Compare(process, image);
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
