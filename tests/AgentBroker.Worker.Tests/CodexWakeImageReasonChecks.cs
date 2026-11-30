using AgentBroker.CodexDesktopAdapter;
using AgentBroker.Worker.Adapters;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

internal static class CodexWakeImageReasonChecks
{
    internal static async Task RunAsync(Action<bool, string> check, string home, SafeProcessHandle process, SafeFileHandle image)
    {
        foreach (var (status, expected) in new (uint, string)[]
        {
            (0xC0000022, "image_comparison_denied"),
            (0xC0000003, "image_comparison_unsupported"),
            (0xC0000002, "image_comparison_unsupported"),
            (0xC00000BB, "image_comparison_unsupported"),
            (0xC0000004, "image_comparison_failed")
        })
        {
            int Query(SafeProcessHandle _, int info, ref IntPtr file, int size, IntPtr returned)
                => unchecked((int)status);
            check(CodexImageFile.Compare(process, image, Query) == expected,
                $"CODEX_WAKE_IMAGE_QUERY_{status:X8}: Windows comparison failure keeps its own refusal category");
        }

        foreach (var (error, expected) in new (int, string)[]
        {
            (2, "image_file_not_found"), (3, "image_file_not_found"), (5, "image_file_access_denied"),
            (32, "image_file_in_use"), (33, "image_file_in_use"), (87, "image_file_open_failed")
        })
            check(CodexImageFile.FileOpenReason(error) == expected,
                $"CODEX_WAKE_IMAGE_OPEN_{error}: the native file-open error has a fixed diagnostic");

        string candidate = Path.Combine(home, "unavailable.exe");
        var target = new CodexQueueTarget(Guid.NewGuid(), home, new CodexEngine(42, 43, CodexEngineHost.Code), candidate);
        bool signatureCalled = false;
        SafeFileHandle? OpenCandidate(CodexQueueTarget t, out string reason) =>
            CodexEngineImage.OpenCandidate(t.ImagePath, process, (_, _) => { signatureCalled = true; return false; }, out reason);
        var gate = new WindowsCodexQueueImageGate(home, OpenCandidate, () => false);
        var absent = await gate.AcquireAsync(target, default);
        check(absent is { Image: null, Reason: "image_file_not_found" } && !signatureCalled,
            "CODEX_WAKE_MISSING_PROGRAM_FILE: a missing fixture is refused at file open");
        using (File.Open(candidate, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            var locked = await gate.AcquireAsync(target, default);
            check(locked is { Image: null, Reason: "image_file_in_use" } && !signatureCalled,
                "CODEX_WAKE_PROGRAM_FILE_IN_USE: an exclusively held fixture is refused at file open");
        }
        var badPath = await gate.AcquireAsync(target with { ImagePath = "relative.exe" }, default);
        check(badPath is { Image: null, Reason: "image_file_open_failed" } && !signatureCalled,
            "CODEX_WAKE_PROGRAM_FILE_OPEN: an invalid program path is refused before signature verification");
        // Two names for our empty data file exercise the held-path refusal; nothing is executed.
        string alias = Path.Combine(home, "second-name.exe");
        if (!CreateHardLinkW(alias, candidate, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            var linked = await gate.AcquireAsync(target, default);
            check(linked is { Image: null, Reason: "image_held_path_failed" } && !signatureCalled,
                "CODEX_WAKE_HELD_PATH_REASON: a file that opened but failed the held-path check has its own refusal");
        }
        finally { File.Delete(alias); }
        using (var refused = CodexEngineImage.OpenCandidate(Environment.ProcessPath!, process,
            (_, _) => throw new IOException("private fixture text"), out string reason))
            check(refused is null && reason == "image_signature_check_failed",
                "CODEX_WAKE_SIGNATURE_ERROR: a verifier exception returns a fixed refusal");

        // A nonexistent process exercises the native open failure without reading a user's chat or process.
        var missingProcess = target with { Engine = new CodexEngine(int.MaxValue, 43, CodexEngineHost.Code) };
        var processGate = new WindowsCodexQueueImageGate(home, CodexEngineImage.Open, () => false);
        var notRunning = await processGate.AcquireAsync(missingProcess, default);
        check(notRunning is { Image: null, Reason: "image_process_open_failed" },
            "CODEX_WAKE_PROCESS_OPEN: a process that cannot be opened produces no lease");

        SafeFileHandle? FailedOpen(CodexQueueTarget _, out string reason) =>
            throw new IOException("private fixture text");
        var failedGate = new WindowsCodexQueueImageGate(home, FailedOpen, () => false);
        var failure = await failedGate.AcquireAsync(target, default);
        check(failure is { Image: null, Reason: "image_check_failed" },
            "CODEX_WAKE_UNEXPECTED_IMAGE_ERROR: an unclassified gate exception discloses no private text");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr security);
}
