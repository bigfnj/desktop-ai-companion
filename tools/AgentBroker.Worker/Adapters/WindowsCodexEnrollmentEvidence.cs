using System.Net;
using AgentBroker.Core;
using AgentBroker.ClaudeAdapter;
using AgentBroker.CodexDesktopAdapter;
using Microsoft.Extensions.Primitives;
using Microsoft.Win32.SafeHandles;

namespace AgentBroker.Worker.Adapters;

internal sealed class WindowsCodexEnrollmentEvidence : ICodexEnrollmentEvidence
{
    // The broker's reference survives an installation replacement. FileShare.Delete lets the
    // updater retire this version. A new worker gets a new reference at process startup.
    private static readonly Lazy<SafeFileHandle?> WorkerImage = new(OpenWorkerImage);
    private readonly SafeFileHandle? workerImage = WorkerImage.Value;
    private readonly SemaphoreSlim signatureChecks = new(2);
    private readonly CodexEnrollmentPublisherCache publishers = new(TimeProvider.System);

    public CodexEnrollmentCheck Check(HttpContext request, Guid localBrokerId, Guid metadataThreadId,
        CodexQueueTarget target, CancellationToken stop)
    {
        if (!OperatingSystem.IsWindows() || stop.IsCancellationRequested || localBrokerId == Guid.Empty ||
            request.Items["agentbroker.identity"] is not Guid caller || caller != localBrokerId || request.Request.IsHttps ||
            request.Connection.RemoteIpAddress is not { } remote || request.Connection.LocalIpAddress is not { } local ||
            metadataThreadId == Guid.Empty || metadataThreadId != target.ThreadId) return Refuse("caller_unresolved");
        try
        {
            var client = new IPEndPoint(remote, request.Connection.RemotePort);
            var server = new IPEndPoint(local, request.Connection.LocalPort);
            if (LoopbackConnectionOwner.Resolve(client, server) is not int peerPid) return Refuse("caller_unresolved");
            // Lane elevwake (R5 c, owner 2026-12-01): the caller may be elevated, because an elevated VS Code engine's bridge
            // is. That alone admits nothing: CheckRoute binds it to the holder engine (itself, or our bridge whose parent and
            // observed stdin are that engine) and VerifyEngine checks the engine as wake discovery does.
            using var peer = KernelProcessImage.OpenAllowingElevated(peerPid);
            if (!peer.IsCurrentUser || peer.HasExited) return Refuse("caller_unresolved");
            request.Request.Headers.TryGetValue(CodexStdinOrigin.HeaderName, out var header);
            var route = CheckRoute(target.Engine, peerPid, peer.StartFileTime, header, workerImage,
                reference => CheckBridge(peer, reference),
                () => WindowsCallerProcessResolver.ParentOf(peerPid));
            if (route.Route == CodexEnrollmentRoute.None) return route;
            string reason = VerifyEngine(target, stop, signatureChecks, publishers);
            if (reason != "ok") return Refuse(reason);
            if (stop.IsCancellationRequested || peer.HasExited || LoopbackConnectionOwner.Resolve(client, server) != peerPid)
                return Refuse("caller_unresolved");
            return route;
        }
        catch (Exception error) when (CodexImageFile.ObservationError(error)) { return Refuse("image_identity_unavailable"); }
    }

    private static CodexEnrollmentCheck Refuse(string reason) => new(CodexEnrollmentRoute.None, reason);

    internal static SenderPrincipal IdentifyLocalSender(HttpContext request)
    {
        if (!OperatingSystem.IsWindows() || request.Request.IsHttps ||
            request.Connection.RemoteIpAddress is not { } remote || request.Connection.LocalIpAddress is not { } local)
            return SenderPrincipal.Unverified;
        try
        {
            var client = new IPEndPoint(remote, request.Connection.RemotePort);
            var server = new IPEndPoint(local, request.Connection.LocalPort);
            if (LoopbackConnectionOwner.Resolve(client, server) is not int pid) return SenderPrincipal.Unverified;
            using var peer = KernelProcessImage.OpenAllowingElevated(pid);
            if (peer.HasExited) return SenderPrincipal.Unverified;
            bool bridge = string.Equals(Path.GetFileName(peer.ImagePath), "AgentBroker.Worker.exe", StringComparison.OrdinalIgnoreCase);
            bool hasOrigin = request.Request.Headers.TryGetValue(CodexStdinOrigin.HeaderName, out var header);
            bool StableSocket() => !peer.HasExited && LoopbackConnectionOwner.Resolve(client, server) == pid;
            if (!bridge)
                return ElevatedSenderAllowed(false, peer.Elevated, false, null)
                    ? LocalAccountPrincipal(peer, !hasOrigin && StableSocket(), false) : SenderPrincipal.Unverified;

            if (WorkerImage.Value is not { } image || CheckBridge(peer, image) != "ok") return SenderPrincipal.Unverified;
            int parent = WindowsCallerProcessResolver.ParentOf(pid);
            if (parent <= 4) return SenderPrincipal.Unverified;
            var observed = hasOrigin ? CodexStdinOrigin.Parse(header) : null;
            using var origin = KernelProcessImage.OpenAllowingElevated(parent);
            if (!ElevatedSenderAllowed(true, peer.Elevated, origin.Elevated, origin.ImagePath)) return SenderPrincipal.Unverified;
            if (!origin.IsCurrentUser || !MatchesBridgeParent(hasOrigin, observed, parent, origin.StartFileTime, peer.StartFileTime))
                return SenderPrincipal.Unverified;
            // Older bridges may have no observation of stdin. The running file, creator and socket
            // still have independent OS evidence. Only an observed stdin identity earns StdioOrigin.
            bool stable = !origin.HasExited && WindowsCallerProcessResolver.ParentOf(pid) == parent && StableSocket();
            return LocalAccountPrincipal(peer, stable, observed is not null);
        }
        catch (Exception error) when (CodexImageFile.ObservationError(error)) { return SenderPrincipal.Unverified; }
    }

    internal static bool MatchesBridgeParent(bool hasOrigin, CodexStdinOrigin? observation, int parent,
        ulong parentCreated, ulong bridgeCreated) =>
        parent > 4 && parentCreated != 0 && parentCreated <= bridgeCreated &&
        (hasOrigin ? observation is not null && observation.Pid == parent && observation.CreationFileTime == parentCreated : observation is null);

    // Lane elevwake (R5 c, owner 2026-12-01). Elevated sender evidence is accepted only from AgentBroker's own stdio bridge
    // whose parent, the observed stdin origin, is a codex.exe: an elevated VS Code Codex chat. Every other elevated caller (a
    // direct HTTP client, a Claude channel bridge) stays unverified, so its mail stays mailbox-only as before. This direction
    // (an elevated process's mail reaching Medium peers) grants an elevated process nothing it lacks.
    internal static bool ElevatedSenderAllowed(bool bridge, bool peerElevated, bool originElevated, string? originImage) =>
        !(peerElevated || originElevated) ||
        bridge && string.Equals(Path.GetFileName(originImage), "codex.exe", StringComparison.OrdinalIgnoreCase);

    internal static SenderPrincipal LocalAccountPrincipal(KernelProcessImage peer, bool stableEvidence, bool observedStdin) =>
        !stableEvidence || !peer.IsCurrentUser ? SenderPrincipal.Unverified :
        observedStdin ? SenderPrincipal.StdioOrigin : SenderPrincipal.SameWindowsUser;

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

    private static string CheckBridge(KernelProcessImage peer, SafeFileHandle workerImage) =>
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
