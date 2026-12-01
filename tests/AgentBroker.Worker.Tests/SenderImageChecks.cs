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

        // A synthetic lifetime cannot match this process. The name takes the normal production
        // dispatch branch, and no file or second process is created.
        using var stale = new AgentBroker.ClaudeAdapter.KernelProcessImage(Environment.ProcessId,
            new ClaudeUpdateTolerantChecks.DiscoveryKernelOperations(Path.Combine(AppContext.BaseDirectory, "claude.exe"), 1));
        check(!WindowsCodexEnrollmentEvidence.IsVerifiedClient(stale),
            "ADMISSION_SENDER_PROCESS_BINDING: a recognized client name cannot qualify a mismatched Windows process lifetime");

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
            check(!string.IsNullOrEmpty(product) && product != "Claude Code" && !accepted &&
                !WindowsClaudePublicImageTrust.VerifyHeldCodeProduct(runtimeFile, file, expected),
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
