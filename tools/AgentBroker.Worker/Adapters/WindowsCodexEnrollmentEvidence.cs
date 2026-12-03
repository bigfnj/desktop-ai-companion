using System.Net;
using AgentBroker.Core;
using AgentBroker.ClaudeAdapter;
using AgentBroker.CodexDesktopAdapter;
using Microsoft.Extensions.Primitives;
using Microsoft.Win32.SafeHandles;

namespace AgentBroker.Worker.Adapters;

// The operating-system boundary of enrollment and sender identification. Production is Windows; synthetic checks pass
// inert evidence through the same decisions (lane elevwake, Codex A's review: cover the production wiring).
internal sealed record EnrollmentProcesses(
    Func<IPEndPoint, IPEndPoint, int?> Owner,
    Func<int, KernelProcessImage> Open,
    Func<int, int> ParentOf,
    Func<KernelProcessImage, SafeFileHandle, string> CheckBridge,
    Func<SafeFileHandle?> WorkerImage)
{
    // The permitting open (R5 c). It admits nothing by itself: enrollment confines an elevated caller to the thread's
    // writer-lock holder (CheckRoute, then VerifyEngine), and sender identification admits an elevated caller only on a
    // request whose own Codex call identity was verified that way AND only through our bridge (ElevatedSenderAllowed).
    internal static readonly EnrollmentProcesses Windows = new(LoopbackConnectionOwner.Resolve,
        KernelProcessImage.OpenAllowingElevated, WindowsCallerProcessResolver.ParentOf,
        WindowsCodexEnrollmentEvidence.CheckBridge, () => WindowsCodexEnrollmentEvidence.WorkerImageReference);
}

internal sealed class WindowsCodexEnrollmentEvidence : ICodexEnrollmentEvidence
{
    // The broker's reference survives an installation replacement. FileShare.Delete lets the
    // updater retire this version. A new worker gets a new reference at process startup.
    private static readonly Lazy<SafeFileHandle?> WorkerImage = new(OpenWorkerImage);
    private static readonly CodexEnrollmentPublisherCache SenderPublishers = CodexEnrollmentPublisherCache.ForSenders(TimeProvider.System);
    internal static SafeFileHandle? WorkerImageReference => WorkerImage.Value;
    internal static bool WorkerImageAcquired => WorkerImage.IsValueCreated;
    private readonly SemaphoreSlim signatureChecks = new(2);
    private readonly CodexEnrollmentPublisherCache publishers = new(TimeProvider.System);

    // Integration 1201-ab1114 (Codex B's review of d0fbb78d): the reference is taken when the production adapter constructs
    // its evidence (CodexQueueWiring.EnrollmentEvidence at worker startup), as 1.10.13 did through an instance field. Taken
    // later, after an update retired or replaced the installed file, it could cache null and leave bridge identification
    // unavailable until the worker restarts. EnrollmentProcesses.Windows reads the same cached handle.
    public WindowsCodexEnrollmentEvidence() => _ = WorkerImage.Value;

    public CodexEnrollmentCheck Check(HttpContext request, Guid localBrokerId, Guid metadataThreadId,
        CodexQueueTarget target, CancellationToken stop) =>
        Check(request, localBrokerId, metadataThreadId, target, stop, EnrollmentProcesses.Windows,
            engine => VerifyEngine(engine, stop, signatureChecks, publishers));

    internal static CodexEnrollmentCheck Check(HttpContext request, Guid localBrokerId, Guid metadataThreadId,
        CodexQueueTarget target, CancellationToken stop, EnrollmentProcesses os, Func<CodexQueueTarget, string> verifyEngine)
    {
        if (!OperatingSystem.IsWindows() || stop.IsCancellationRequested || localBrokerId == Guid.Empty ||
            request.Items["agentbroker.identity"] is not Guid caller || caller != localBrokerId || request.Request.IsHttps ||
            request.Connection.RemoteIpAddress is not { } remote || request.Connection.LocalIpAddress is not { } local ||
            metadataThreadId == Guid.Empty || metadataThreadId != target.ThreadId) return Refuse("caller_unresolved");
        try
        {
            var client = new IPEndPoint(remote, request.Connection.RemotePort);
            var server = new IPEndPoint(local, request.Connection.LocalPort);
            if (os.Owner(client, server) is not int peerPid) return Refuse("caller_unresolved");
            // Lane elevwake (R5 c, owner 2026-12-01): the caller may be elevated, because an elevated VS Code engine's bridge
            // is. That alone admits nothing: CheckRoute binds it to the holder engine (itself, or our bridge whose parent and
            // observed stdin are that engine) and VerifyEngine checks the engine as wake discovery does.
            using var peer = os.Open(peerPid);
            if (!peer.IsCurrentUser || peer.HasExited) return Refuse("caller_unresolved");
            request.Request.Headers.TryGetValue(CodexStdinOrigin.HeaderName, out var header);
            var route = CheckRoute(target.Engine, peerPid, peer.StartFileTime, header, os.WorkerImage(),
                reference => os.CheckBridge(peer, reference), () => os.ParentOf(peerPid));
            if (route.Route == CodexEnrollmentRoute.None) return route;
            string reason = verifyEngine(target);
            if (reason != "ok") return Refuse(reason);
            if (stop.IsCancellationRequested || peer.HasExited || os.Owner(client, server) != peerPid)
                return Refuse("caller_unresolved");
            return route;
        }
        catch (Exception error) when (CodexImageFile.ObservationError(error)) { return Refuse("image_identity_unavailable"); }
    }

    private static CodexEnrollmentCheck Refuse(string reason) => new(CodexEnrollmentRoute.None, reason);

    internal static SenderPrincipal IdentifyLocalSender(HttpContext request) =>
        IdentifyLocalSender(request, EnrollmentProcesses.Windows, IsVerifiedClient);

    internal static LocalSenderAssessment AssessLocalSender(HttpContext request) =>
        AssessLocalSender(request, EnrollmentProcesses.Windows,
            (peer, observed) => IsVerifiedClient(peer, SenderVerifier, SenderPublishers, observed));

    internal static LocalSenderAssessment AssessLocalSender(HttpContext request, EnrollmentProcesses os,
        Func<KernelProcessImage, Action<SenderPublisherCache>, bool> verify)
    {
        var refusal = LocalSenderRefusal.CallerUnresolved;
        var cache = SenderPublisherCache.NotConsulted;
        bool Verify(KernelProcessImage peer)
        {
            var route = refusal;
            bool trusted = verify(peer, observed =>
            {
                cache = observed;
                refusal = LocalSenderRefusal.PublisherUnverified;
            });
            if (trusted) refusal = route;
            return trusted;
        }
        var principal = IdentifyLocalSender(request, os, Verify, observed => refusal = observed);
        return new(principal, principal == SenderPrincipal.Unverified ? refusal : LocalSenderRefusal.Unobserved, cache);
    }

    // Integration 1201-ab1114: the verified direct-client image (56f647cf) and the elevwake OS boundary (55dbe51f) are two
    // independent inputs; each overload fixes the other at its production value.
    internal static SenderPrincipal IdentifyLocalSender(HttpContext request, Func<KernelProcessImage, bool> verify) =>
        IdentifyLocalSender(request, EnrollmentProcesses.Windows, verify);

    internal static SenderPrincipal IdentifyLocalSender(HttpContext request, EnrollmentProcesses os) =>
        IdentifyLocalSender(request, os, IsVerifiedClient);

    internal static SenderPrincipal IdentifyLocalSender(HttpContext request, EnrollmentProcesses os, Func<KernelProcessImage, bool> verify,
        Action<LocalSenderRefusal>? observeRoute = null)
    {
        if (!OperatingSystem.IsWindows() || request.Request.IsHttps ||
            request.Connection.RemoteIpAddress is not { } remote || request.Connection.LocalIpAddress is not { } local)
            return SenderPrincipal.Unverified;
        try
        {
            var client = new IPEndPoint(remote, request.Connection.RemotePort);
            var server = new IPEndPoint(local, request.Connection.LocalPort);
            if (os.Owner(client, server) is not int pid) return SenderPrincipal.Unverified;
            using var peer = os.Open(pid);
            if (peer.HasExited) return SenderPrincipal.Unverified;
            bool bridge = string.Equals(Path.GetFileName(peer.ImagePath), "AgentBroker.Worker.exe", StringComparison.OrdinalIgnoreCase);
            observeRoute?.Invoke(bridge ? LocalSenderRefusal.BridgeUnverified : LocalSenderRefusal.DirectUnverified);
            bool hasOrigin = request.Request.Headers.TryGetValue(CodexStdinOrigin.HeaderName, out var header);
            // Lane elevwake (R5 c, Codex A's review): holder-bound evidence is this request's own Codex call identity, verified
            // before the tool ran (McpActivityFilters.CallTool -> Check) against the thread's writer-lock holder, its route
            // and its signed engine image. A basename is not evidence. Only the bridge branch below consults it, where the
            // verified route is necessarily the bridge route (the bridge is never the holder engine itself).
            bool holderBound = request.Items[CodexQueueAdapter.CallIdentityKey] is CodexCallIdentity { Verified: true };
            bool StableSocket() => !peer.HasExited && os.Owner(client, server) == pid;
            // Lead decision on the R5 c boundary (2026-12-01): an ELEVATED direct caller is never wake-capable, not even the
            // engine on its own verified direct route. Elevated sender evidence comes only through our bridge, below.
            // An unelevated direct caller also needs a verified client image (56f647cf); without one its mail is mailbox-only.
            if (!bridge)
                return peer.Elevated ? SenderPrincipal.Unverified : LocalAccountPrincipal(peer, AdmitDirectClient(peer, hasOrigin, verify) && StableSocket(), false);

            if (os.WorkerImage() is not { } image || os.CheckBridge(peer, image) != "ok") return SenderPrincipal.Unverified;
            int parent = os.ParentOf(pid);
            if (parent <= 4) return SenderPrincipal.Unverified;
            var observed = hasOrigin ? CodexStdinOrigin.Parse(header) : null;
            using var origin = os.Open(parent);
            if (!ElevatedSenderAllowed(peer.Elevated, origin.Elevated, holderBound)) return SenderPrincipal.Unverified;
            if (!origin.IsCurrentUser || !MatchesBridgeParent(hasOrigin, observed, parent, origin.StartFileTime, peer.StartFileTime))
                return SenderPrincipal.Unverified;
            // Older bridges may have no observation of stdin. The running file, creator and socket
            // still have independent OS evidence. Only an observed stdin identity earns StdioOrigin.
            bool stable = !origin.HasExited && os.ParentOf(pid) == parent && StableSocket();
            return LocalAccountPrincipal(peer, stable, observed is not null);
        }
        catch (Exception error) when (CodexImageFile.ObservationError(error)) { return SenderPrincipal.Unverified; }
    }

    internal static bool MatchesBridgeParent(bool hasOrigin, CodexStdinOrigin? observation, int parent,
        ulong parentCreated, ulong bridgeCreated) =>
        parent > 4 && parentCreated != 0 && parentCreated <= bridgeCreated &&
        (hasOrigin ? observation is not null && observation.Pid == parent && observation.CreationFileTime == parentCreated : observation is null);

    // Lane elevwake (R5 c, owner 2026-12-01; reworked after Codex A's review and the lead's boundary ruling). For the bridge
    // branch only: an elevated bridge or stdin origin is a wake-capable sender only on a request whose own Codex call
    // identity was verified against the thread's writer-lock holder. Without that evidence its mail stays mailbox-only and
    // wakes nothing. An elevated direct caller never reaches this (IdentifyLocalSender refuses it). Unelevated callers are
    // unchanged.
    internal static bool ElevatedSenderAllowed(bool peerElevated, bool originElevated, bool holderBound) =>
        !(peerElevated || originElevated) || holderBound;

    internal static SenderPrincipal LocalAccountPrincipal(KernelProcessImage peer, bool stableEvidence, bool observedStdin) =>
        !stableEvidence || !peer.IsCurrentUser ? SenderPrincipal.Unverified :
        observedStdin ? SenderPrincipal.StdioOrigin : SenderPrincipal.SameWindowsUser;

    internal static bool AdmitDirectClient(KernelProcessImage peer, bool hasOrigin, Func<KernelProcessImage, bool> verify) =>
        !hasOrigin && peer.IsCurrentUser && verify(peer);

    internal static bool IsVerifiedClient(KernelProcessImage peer) => IsVerifiedClient(peer, SenderVerifier, SenderPublishers);

    internal static bool IsVerifiedClient(KernelProcessImage peer, Func<string, Func<string, SafeFileHandle, bool>?> selectVerifier,
        CodexEnrollmentPublisherCache publishers, Action<SenderPublisherCache>? observeCache = null)
    {
        var verify = selectVerifier(Path.GetFileName(peer.ImagePath));
        return verify is not null && VerifyRunningSenderImage(peer, verify, publishers, observeCache);
    }

    internal static Func<string, SafeFileHandle, bool>? SenderVerifier(string name)
    {
        if (name.Equals("claude.exe", StringComparison.OrdinalIgnoreCase))
            return WindowsClaudePublicImageTrust.VerifyHeldCodeImage;
        if (name.Equals("codex.exe", StringComparison.OrdinalIgnoreCase))
            return DesktopCompatibilityProfile.VerifyHeldCodexSender;
        return null;
    }

    internal static bool VerifyRunningSenderImage(KernelProcessImage peer, Func<string, SafeFileHandle, bool> verifyPublisher,
        CodexEnrollmentPublisherCache publishers, Action<SenderPublisherCache>? observeCache = null)
    {
        string path = peer.ImagePath;
        using var process = CodexImageFile.OpenProcess((uint)peer.ProcessId);
        ulong created = peer.StartFileTime;
        if (created == 0 || CodexImageFile.Created(process) != created) return false;
        using var image = CodexEngineImage.OpenCandidate(path, process, (candidate, file) =>
        {
            if (!CodexImageFile.TryReadId(file, out var id))
            {
                observeCache?.Invoke(SenderPublisherCache.NotConsulted);
                return verifyPublisher(candidate, file);
            }
            var key = new CodexEnrollmentPublisherCache.Key((uint)peer.ProcessId, created, candidate, id.Volume, id.IdLow, id.IdHigh);
            var cache = SenderPublisherCache.NotConsulted;
            try { return publishers.Verify(key, () => verifyPublisher(candidate, file), out cache); }
            finally { observeCache?.Invoke(cache); }
        }, out _);
        return image is not null;
    }

    internal static string VerifyEngine(CodexQueueTarget target, CancellationToken stop, SemaphoreSlim signatureChecks,
        CodexEnrollmentPublisherCache publishers)
    {
        if (!signatureChecks.Wait(0)) return "image_check_busy";
        var verification = Task.Run(() =>
        {
            try
            {
                using var image = CodexEngineImage.Open(target, (path, file) => publishers.Verify(target.Engine, path, file), out string reason);
                return reason;
            }
            catch (Exception ex) when (CodexImageFile.ObservationError(ex)) { return "image_check_failed"; }
            finally { signatureChecks.Release(); }
        });
        try { return verification.WaitAsync(TimeSpan.FromSeconds(6), stop).GetAwaiter().GetResult(); }
        catch (TimeoutException) { return "image_check_timeout"; }
        catch (OperationCanceledException) { return "image_check_cancelled"; }
    }

    internal static CodexEnrollmentCheck CheckRoute(CodexEngine holder, int peerPid, ulong peerCreated, StringValues header,
        SafeFileHandle? workerImage, Func<SafeFileHandle, string> verifyBridge, Func<int> directParent)
    {
        if (peerPid == holder.Pid && peerCreated == holder.CreationFileTime)
            return header.Count == 0 ? new(CodexEnrollmentRoute.DirectHttp, "ok") : Refuse("stdin_origin_unverified");
        if (workerImage is null) return Refuse("worker_image_unverified");
        string bridge = verifyBridge(workerImage);
        if (bridge != "ok") return Refuse(bridge);
        var origin = CodexStdinOrigin.Parse(header);
        if (origin is null || origin.Pid != holder.Pid || origin.CreationFileTime != holder.CreationFileTime)
            return Refuse("stdin_origin_unverified");
        if (directParent() != origin.Pid || origin.CreationFileTime > peerCreated) return Refuse("parent_mismatch");
        return new(CodexEnrollmentRoute.StdioBridge, "ok");
    }

    internal static string CheckBridge(KernelProcessImage peer, SafeFileHandle workerImage) =>
        CheckBridge(peer.ProcessId, peer.ImagePath, peer.StartFileTime, peer.Elevated, workerImage,
            CodexImageFile.TryOpenProcess, CodexImageFile.Created, CompareBridgeImage, CompareBridgeLimited);

    // The bridge is our own image. Class 44 compares it with the worker's held file; an ELEVATED bridge (the child of an
    // elevated engine) denies the full query, and only then the limited comparison runs (lane elevwake R2, R5 c).
    internal static string CheckBridge(int pid, string imagePath, ulong started, bool elevated, SafeFileHandle workerImage,
        Func<uint, uint, (SafeProcessHandle? Process, int Error)> open, Func<SafeProcessHandle, ulong> created,
        Func<SafeProcessHandle, SafeFileHandle, string> compare, Func<SafeProcessHandle, SafeFileHandle, string, ulong, string> compareLimited)
    {
        if (!string.Equals(Path.GetFileName(imagePath), "AgentBroker.Worker.exe", StringComparison.OrdinalIgnoreCase))
            return "bridge_unverified";
        var (full, error) = open(0x0400, (uint)pid);
        bool limited = full is null;
        if (limited && (error != CodexImageFile.ErrorAccessDenied || !elevated)) return "bridge_unverified";
        using var process = limited ? open(CodexImageFile.ProcessQueryLimited, (uint)pid).Process : full;
        if (process is null || created(process) != started) return "bridge_unverified";
        return limited ? compareLimited(process, workerImage, imagePath, started) : compare(process, workerImage);
    }

    internal static string CompareBridgeImage(SafeProcessHandle process, SafeFileHandle workerImage) =>
        CodexImageFile.Compare(process, workerImage) switch
        {
            "ok" => "ok",
            "image_mismatch_or_gone" => "bridge_outdated",
            _ => "bridge_unverified"
        };

    // Without class 44 the bridge's kernel image path must name the worker's held file (an updater that retired it renames
    // it, so a bridge of the new version reads as outdated), and the running section must match that file.
    internal static string CompareBridgeLimited(SafeProcessHandle process, SafeFileHandle workerImage, string imagePath, ulong started)
    {
        if (!string.Equals(CodexImageFile.FinalPath(workerImage), imagePath, StringComparison.OrdinalIgnoreCase)) return "bridge_outdated";
        return CodexImageFile.CompareLimited(process, workerImage, started) switch
        {
            "ok" => "ok",
            "image_section_mismatch" or "image_changed_after_start" => "bridge_outdated",
            _ => "bridge_unverified"
        };
    }

    private static SafeFileHandle? OpenWorkerImage()
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { } path ||
            !string.Equals(Path.GetFileName(path), "AgentBroker.Worker.exe", StringComparison.OrdinalIgnoreCase)) return null;
        SafeFileHandle? file = null;
        try
        {
            using var process = CodexImageFile.OpenProcess((uint)Environment.ProcessId);
            file = CodexImageFile.OpenImage(path, FileShare.Read | FileShare.Delete);
            if (CodexImageFile.Compare(process, file) != "ok") return null;
            var reference = file;
            file = null;
            return reference;
        }
        catch (Exception error) when (CodexImageFile.ObservationError(error)) { return null; }
        finally { file?.Dispose(); }
    }
}
