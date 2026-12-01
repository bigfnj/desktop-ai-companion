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
    private static readonly CodexEnrollmentPublisherCache SenderPublishers = CodexEnrollmentPublisherCache.ForSenders(TimeProvider.System);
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
            using var peer = new KernelProcessImage(peerPid);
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

    internal static SenderPrincipal IdentifyLocalSender(HttpContext request) => IdentifyLocalSender(request, IsVerifiedClient);

    internal static SenderPrincipal IdentifyLocalSender(HttpContext request, Func<KernelProcessImage, bool> verify)
    {
        if (!OperatingSystem.IsWindows() || request.Request.IsHttps ||
            request.Connection.RemoteIpAddress is not { } remote || request.Connection.LocalIpAddress is not { } local)
            return SenderPrincipal.Unverified;
        try
        {
            var client = new IPEndPoint(remote, request.Connection.RemotePort);
            var server = new IPEndPoint(local, request.Connection.LocalPort);
            if (LoopbackConnectionOwner.Resolve(client, server) is not int pid) return SenderPrincipal.Unverified;
            using var peer = new KernelProcessImage(pid);
            if (peer.HasExited) return SenderPrincipal.Unverified;
            bool bridge = string.Equals(Path.GetFileName(peer.ImagePath), "AgentBroker.Worker.exe", StringComparison.OrdinalIgnoreCase);
            bool hasOrigin = request.Request.Headers.TryGetValue(CodexStdinOrigin.HeaderName, out var header);
            bool StableSocket() => !peer.HasExited && LoopbackConnectionOwner.Resolve(client, server) == pid;
            if (!bridge)
            {
                if (!AdmitDirectClient(peer, hasOrigin, verify)) return SenderPrincipal.Unverified;
                return LocalAccountPrincipal(peer, StableSocket(), false);
            }

            if (WorkerImage.Value is not { } image || CheckBridge(peer, image) != "ok") return SenderPrincipal.Unverified;
            int parent = WindowsCallerProcessResolver.ParentOf(pid);
            if (parent <= 4) return SenderPrincipal.Unverified;
            var observed = hasOrigin ? CodexStdinOrigin.Parse(header) : null;
            using var origin = new KernelProcessImage(parent);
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

    internal static SenderPrincipal LocalAccountPrincipal(KernelProcessImage peer, bool stableEvidence, bool observedStdin) =>
        !stableEvidence || !peer.IsCurrentUser ? SenderPrincipal.Unverified :
        observedStdin ? SenderPrincipal.StdioOrigin : SenderPrincipal.SameWindowsUser;

    internal static bool AdmitDirectClient(KernelProcessImage peer, bool hasOrigin, Func<KernelProcessImage, bool> verify) =>
        !hasOrigin && peer.IsCurrentUser && verify(peer);

    internal static bool IsVerifiedClient(KernelProcessImage peer) => IsVerifiedClient(peer, SenderVerifier, SenderPublishers);

    internal static bool IsVerifiedClient(KernelProcessImage peer, Func<string, Func<string, SafeFileHandle, bool>?> selectVerifier,
        CodexEnrollmentPublisherCache publishers)
    {
        var verify = selectVerifier(Path.GetFileName(peer.ImagePath));
        return verify is not null && VerifyRunningSenderImage(peer, verify, publishers);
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
        CodexEnrollmentPublisherCache publishers)
    {
        string path = peer.ImagePath;
        using var process = CodexImageFile.OpenProcess((uint)peer.ProcessId);
        ulong created = peer.StartFileTime;
        if (created == 0 || CodexImageFile.Created(process) != created) return false;
        using var image = CodexEngineImage.OpenCandidate(path, process, (candidate, file) =>
        {
            if (!CodexImageFile.TryReadId(file, out var id)) return verifyPublisher(candidate, file);
            var key = new CodexEnrollmentPublisherCache.Key((uint)peer.ProcessId, created, candidate, id.Volume, id.IdLow, id.IdHigh);
            return publishers.Verify(key, () => verifyPublisher(candidate, file));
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

    private static string CheckBridge(KernelProcessImage peer, SafeFileHandle workerImage)
    {
        if (!string.Equals(Path.GetFileName(peer.ImagePath), "AgentBroker.Worker.exe", StringComparison.OrdinalIgnoreCase))
            return "bridge_unverified";
        using var process = CodexImageFile.OpenProcess((uint)peer.ProcessId);
        if (CodexImageFile.Created(process) != peer.StartFileTime) return "bridge_unverified";
        return CompareBridgeImage(process, workerImage);
    }

    internal static string CompareBridgeImage(SafeProcessHandle process, SafeFileHandle workerImage) =>
        CodexImageFile.Compare(process, workerImage) switch
        {
            "ok" => "ok",
            "image_mismatch_or_gone" => "bridge_outdated",
            _ => "bridge_unverified"
        };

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
