using AgentBroker.Core;
using AgentBroker.CodexDesktopAdapter;
using Microsoft.Win32.SafeHandles;

namespace AgentBroker.Worker.Adapters;

// Enrollment and sender admission keep separate caches. Each caller has just compared the running
// executable with its open file. Launch verification uses its own fresh file handle.
internal sealed class CodexEnrollmentPublisherCache(TimeProvider clock, bool cacheRefusals = false)
{
    internal readonly record struct Key(uint Pid, ulong Created, string Path, ulong Volume, ulong FileLow, ulong FileHigh);
    private static readonly TimeSpan VerifiedLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan RefusedLifetime = TimeSpan.FromSeconds(10);
    private readonly Dictionary<Key, (long CheckedAt, bool Trusted)> decisions = new();

    internal static CodexEnrollmentPublisherCache ForSenders(TimeProvider clock) => new(clock, cacheRefusals: true);

    internal bool Verify(CodexEngine engine, string path, SafeFileHandle file)
    {
        if (!VsCodeCompatibilityProfile.IsQueueEngineLocation(path)) return false;
        if (!CodexImageFile.TryReadId(file, out var id))
            return VsCodeCompatibilityProfile.VerifyHeldQueueImage(path, file);
        var key = new Key(engine.Pid, engine.CreationFileTime, path, id.Volume, id.IdLow, id.IdHigh);
        return Verify(key, () => VsCodeCompatibilityProfile.VerifyHeldQueueImage(path, file));
    }

    internal bool Verify(Key key, Func<bool> verify) => Verify(key, verify, out _);

    internal bool Verify(Key key, Func<bool> verify, out SenderPublisherCache cache)
    {
        long now = clock.GetTimestamp();
        lock (decisions)
        {
            if (decisions.TryGetValue(key, out var entry) &&
                clock.GetElapsedTime(entry.CheckedAt, now) < (entry.Trusted ? VerifiedLifetime : RefusedLifetime))
            {
                cache = SenderPublisherCache.Hit;
                return entry.Trusted;
            }
            decisions.Remove(key);
        }

        cache = SenderPublisherCache.Miss;
        bool trusted = verify();
        if (trusted || cacheRefusals)
        {
            lock (decisions)
            {
                if (decisions.Count >= 64 && !decisions.ContainsKey(key))
                    decisions.Remove(decisions.MinBy(pair => pair.Value.CheckedAt).Key);
                // A slow signature check consumes part of the existing positive lease. A refusal
                // starts its short retry delay once the verification has returned.
                decisions[key] = (trusted ? now : clock.GetTimestamp(), trusted);
            }
        }
        return trusted;
    }
}
