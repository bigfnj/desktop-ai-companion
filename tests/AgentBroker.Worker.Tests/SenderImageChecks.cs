using AgentBroker.CodexDesktopAdapter;
using AgentBroker.Core;
using AgentBroker.Worker.Adapters;
using Microsoft.AspNetCore.Http;
using Microsoft.Win32.SafeHandles;

internal static class SenderImageChecks
{
    internal static void Run(Action<bool, string> check)
    {
        Func<string, SafeFileHandle, bool> claude = WindowsClaudePublicImageTrust.VerifyHeldCodeImage;
        Func<string, SafeFileHandle, bool> codex = DesktopCompatibilityProfile.VerifyHeldCodexSender;
        check(WindowsCodexEnrollmentEvidence.SenderVerifier("CLAUDE.EXE") == claude &&
            WindowsCodexEnrollmentEvidence.SenderVerifier("codex.exe") == codex &&
            WindowsCodexEnrollmentEvidence.SenderVerifier("node.exe") is null,
            "ADMISSION_SENDER_FAMILY: each engine name selects its own verifier and other direct clients get no verifier");

        CheckRunningProcess(check);

        var expected = ClaudePublicImageTrust.ExpectedPublisher;
        bool Allowed(ClaudePublicImageTrust publisher, string? product) =>
            WindowsClaudePublicImageTrust.IsCodeProduct(publisher, () => product);
        check(!Allowed(ClaudePublicImageTrust.UnexpectedPublisher, "Claude Code") &&
            !Allowed(ClaudePublicImageTrust.UntrustedSignature, "Claude Code") &&
            !Allowed(ClaudePublicImageTrust.Unavailable, "Claude Code"),
            "ADMISSION_CLAUDE_PUBLISHER: the expected product still requires a verified Anthropic publisher");
        check(Allowed(expected, "Claude Code") && !Allowed(expected, "Claude") && !Allowed(expected, null),
            "ADMISSION_CLAUDE_PRODUCT: a verified Anthropic signature qualifies only the Claude Code product");

        string package = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps",
            "OpenAI.Codex_26.1016.9999.0_x64__2p2nqsd0c76g0", "app");
        string desktop = Path.Combine(package, "resources", "codex.exe");
        bool Qualifies(string path, bool extension, bool protectedFile, bool publisher) =>
            DesktopCompatibilityProfile.VerifyCodexSenderPolicy(path, extension, () => protectedFile, () => publisher);
        check(Qualifies(desktop, false, true, true) &&
            !Qualifies(Path.Combine(Path.GetTempPath(), "sample", "resources", "codex.exe"), false, true, true) &&
            !Qualifies(Path.Combine(package, "other", "codex.exe"), false, true, true) &&
            !Qualifies(Path.Combine(package, "resources", "other.exe"), false, true, true),
            "ADMISSION_CODEX_LOCATION: a package sender requires its installed package, resources directory and engine name");
        check(!Qualifies(desktop, false, true, false) &&
            !Qualifies("extension-engine", true, false, false) && Qualifies("extension-engine", true, false, true),
            "ADMISSION_CODEX_PUBLISHER: both supported locations require the engine publisher");
        check(!Qualifies(desktop, false, false, true),
            "ADMISSION_CODEX_PROTECTED: a signed package engine requires a protected file");

        // Bind the following checks to actual file metadata and Authenticode. Only the preceding
        // publisher or location observation is supplied. The .NET runtime DLL stays in its installed location.
        string runtimeFile = typeof(object).Assembly.Location;
        using (var file = File.OpenHandle(runtimeFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            string? product = System.Diagnostics.FileVersionInfo.GetVersionInfo(runtimeFile).ProductName;
            bool accepted = WindowsClaudePublicImageTrust.VerifyHeldCodeImage(runtimeFile, file, out var actualSigner);
            bool classified = WindowsClaudePublicImageTrust.VerifyHeldCodeImage(runtimeFile, file,
                (held, path) => held == file && path == runtimeFile ? expected : ClaudePublicImageTrust.Unavailable,
                out var supplied, out string? observedProduct);
            check(!string.IsNullOrEmpty(product) && product != "Claude Code" && !accepted && !classified &&
                supplied == expected && observedProduct == product,
                "ADMISSION_CLAUDE_FILE_PRODUCT: the real product metadata on a held Microsoft runtime file refuses Claude Code classification");
            check(actualSigner == ClaudePublicImageTrust.UnexpectedPublisher &&
                !DesktopCompatibilityProfile.VerifyHeldCodexSender(runtimeFile, file, verifiedExtensionLocation: true),
                "ADMISSION_CODEX_FILE_PUBLISHER: a positive extension-location observation still requires the held file to have the OpenAI signer");
        }

        var clock = new PeerObservationChecks.Clock();
        var cache = CodexEnrollmentPublisherCache.ForSenders(clock);
        var key = new CodexEnrollmentPublisherCache.Key(47, 22, "fixture-image", 1, 2, 3);
        int calls = 0;
        bool Refuse() { calls++; return false; }
        bool Allow() { calls++; return true; }
        bool first = cache.Verify(key, Refuse);
        clock.Advance(TimeSpan.FromSeconds(9));
        bool cached = cache.Verify(key, Allow);
        bool otherFile = cache.Verify(key with { FileLow = 4 }, Allow);
        clock.Advance(TimeSpan.FromSeconds(1));
        check(!first && !cached && otherFile && cache.Verify(key, Allow) && calls == 3,
            "ADMISSION_SENDER_REFUSAL_CACHE: only the same identity reuses the refusal and verification resumes at ten seconds");

        var bounded = CodexEnrollmentPublisherCache.ForSenders(clock);
        for (uint i = 0; i <= 64; i++)
        {
            bounded.Verify(key with { Pid = 100 + i }, Refuse);
            clock.Advance(TimeSpan.FromMilliseconds(1));
        }
        check(!bounded.Verify(key with { Pid = 164 }, Allow) && bounded.Verify(key with { Pid = 100 }, Allow),
            "ADMISSION_SENDER_REFUSAL_BOUND: the cache retains a recent refusal and evicts its oldest after 64 identities");
    }

    private static void CheckRunningProcess(Action<bool, string> check)
    {
        if (AgentBroker.ClaudeAdapter.KernelProcessImage.IsCurrentProcessElevated())
        {
            bool refused = false;
            try { using var process = new AgentBroker.ClaudeAdapter.KernelProcessImage(Environment.ProcessId); }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 5) { refused = true; }
            check(refused,
                "ADMISSION_SENDER_PROCESS_CHAIN_ELEVATED: the real elevated test process is refused before image classification");

            // The kernel refusal ends the process chain. The file itself can still be checked with
            // the real publisher verifier, without giving a refused process any sender identity.
            string path = Environment.ProcessPath ?? throw new InvalidOperationException("Missing current executable path.");
            using var held = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            bool hasFileId = CodexImageFile.TryReadId(held, out var fileId);
            var key = new CodexEnrollmentPublisherCache.Key((uint)self.Id, (ulong)self.StartTime.ToFileTimeUtc(),
                path, fileId.Volume, fileId.IdLow, fileId.IdHigh);
            var fileCache = CodexEnrollmentPublisherCache.ForSenders(new PeerObservationChecks.Clock());
            var signer = ClaudePublicImageTrust.Unavailable;
            int signatureChecks = 0;
            bool CheckFileSigner()
            {
                signatureChecks++;
                return WindowsClaudePublicImageTrust.VerifyHeldCodeImage(path, held, out signer);
            }
            bool fileAccepted = fileCache.Verify(key, CheckFileSigner, out var firstLookup);
            check(!fileAccepted && (signer is ClaudePublicImageTrust.UnexpectedPublisher or ClaudePublicImageTrust.UntrustedSignature),
                "ADMISSION_SENDER_FILE_SIGNER_ELEVATED: the held test host file fails the Claude publisher check");
            bool cachedAccepted = fileCache.Verify(key, CheckFileSigner, out var secondLookup);
            check(hasFileId && !fileAccepted && !cachedAccepted && signatureChecks == 1 &&
                firstLookup == SenderPublisherCache.Miss && secondLookup == SenderPublisherCache.Hit,
                "SENDER_REFUSAL_HELD_IMAGE_ELEVATED: the held test host file reports a fresh and a cached publisher refusal");
            return;
        }

        using var current = new AgentBroker.ClaudeAdapter.KernelProcessImage(Environment.ProcessId);
        var cache = CodexEnrollmentPublisherCache.ForSenders(TimeProvider.System);
        ClaudePublicImageTrust? observed = null;
        bool VerifyAsClaude(string path, SafeFileHandle file)
        {
            bool accepted = WindowsClaudePublicImageTrust.VerifyHeldCodeImage(path, file, out var signer);
            observed = signer;
            return accepted;
        }

        bool accepted = WindowsCodexEnrollmentEvidence.IsVerifiedClient(current,
            name => name == Path.GetFileName(current.ImagePath) ? VerifyAsClaude : null, cache);
        check(!accepted && (observed is ClaudePublicImageTrust.UnexpectedPublisher or ClaudePublicImageTrust.UntrustedSignature),
            "ADMISSION_SENDER_SELECTED_SIGNER: the current process reaches the selected Authenticode check and is refused");

        // Prove the exact path can reach the publisher with its real lifetime. This observer always
        // refuses and uses a distinct cache so a previous signature decision cannot hide the call.
        int calls = 0;
        bool ObserveOnly(string path, SafeFileHandle file)
        {
            if (path == current.ImagePath && !file.IsInvalid && !file.IsClosed) calls++;
            return false;
        }
        var controlCache = new List<SenderPublisherCache>();
        bool control = WindowsCodexEnrollmentEvidence.IsVerifiedClient(current, _ => ObserveOnly,
            CodexEnrollmentPublisherCache.ForSenders(TimeProvider.System), controlCache.Add);
        int controlCalls = calls;
        using var stale = new AgentBroker.ClaudeAdapter.KernelProcessImage(Environment.ProcessId,
            new ClaudeUpdateTolerantChecks.DiscoveryKernelOperations(current.ImagePath, 1));
        var staleCache = SenderPublisherCache.NotConsulted;
        bool staleAccepted = WindowsCodexEnrollmentEvidence.IsVerifiedClient(stale, _ => ObserveOnly,
            CodexEnrollmentPublisherCache.ForSenders(TimeProvider.System), state => staleCache = state);
        check(current.StartFileTime > 1 && !control && controlCalls == 1 &&
            controlCache.SequenceEqual(new[] { SenderPublisherCache.Miss }) &&
            !staleAccepted && calls == controlCalls && staleCache == SenderPublisherCache.NotConsulted,
            "ADMISSION_SENDER_PROCESS_BINDING: an openable current image with a stale process lifetime never reaches the publisher");

        var outcomes = new List<SenderPublisherCache>();
        var originalCache = CodexEnrollmentPublisherCache.ForSenders(TimeProvider.System);
        bool AssessImage() => WindowsCodexEnrollmentEvidence.IsVerifiedClient(current, _ => ObserveOnly, originalCache, outcomes.Add);
        bool first = AssessImage();
        bool second = AssessImage();
        check(!first && !second && calls == controlCalls + 1 &&
            outcomes.SequenceEqual(new[] { SenderPublisherCache.Miss, SenderPublisherCache.Hit }),
            "SENDER_REFUSAL_HELD_IMAGE: the real held image reports a fresh publisher refusal and then its cached refusal");
    }

    internal static void CheckSocket(HttpContext request, bool elevated, Action<bool, string> check)
    {
        // The socket owner keeps its real image and filename. Select the Claude publisher check as test input
        // so this ordinary .NET client reaches Authenticode rather than ending at the earlier filename test.
        ClaudePublicImageTrust? observed = null;
        var cache = CodexEnrollmentPublisherCache.ForSenders(TimeProvider.System);
        bool Verify(string path, SafeFileHandle file)
        {
            bool accepted = WindowsClaudePublicImageTrust.VerifyHeldCodeImage(path, file, out var signer);
            observed = signer;
            return accepted;
        }
        var principal = WindowsCodexEnrollmentEvidence.IdentifyLocalSender(request,
            peer => WindowsCodexEnrollmentEvidence.VerifyRunningSenderImage(peer, Verify, cache));
        if (elevated)
        {
            check(principal == SenderPrincipal.Unverified && observed is null,
                "ADMISSION_SENDER_SOCKET_ELEVATED: Windows refused the elevated socket owner before publisher inspection");
            return;
        }
        bool dotnetHost = string.Equals(Path.GetFileName(Environment.ProcessPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase);
        Console.WriteLine("ADMISSION_SENDER_SOCKET_SIGNER: " + observed);
        check(principal == SenderPrincipal.Unverified && (observed == ClaudePublicImageTrust.UnexpectedPublisher ||
                !dotnetHost && observed == ClaudePublicImageTrust.UntrustedSignature),
            "ADMISSION_SENDER_SOCKET_PUBLISHER: the held image of the real socket owner fails the Claude publisher check");
    }
}
