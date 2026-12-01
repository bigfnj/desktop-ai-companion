using AgentBroker.CodexDesktopAdapter;
using Microsoft.Win32.SafeHandles;

namespace AgentBroker.Worker.Adapters;

// Enrollment and sender admission keep separate caches. Each caller has just compared the running
// executable with its open file. Launch verification uses its own fresh file handle.
internal sealed class CodexEnrollmentPublisherCache(TimeProvider clock)
{
    internal readonly record struct Key(uint Pid, ulong Created, string Path, ulong Volume, ulong FileLow, ulong FileHigh);
    private readonly Dictionary<Key, long> verified = new();

    internal bool Verify(CodexEngine engine, string path, SafeFileHandle file)
    {
        if (!VsCodeCompatibilityProfile.IsQueueEngineLocation(path)) return false;
        if (!CodexImageFile.TryReadId(file, out var id))
            return VsCodeCompatibilityProfile.VerifyHeldQueueImage(path, file);
        var key = new Key(engine.Pid, engine.CreationFileTime, path, id.Volume, id.IdLow, id.IdHigh);
        return Verify(key, () => VsCodeCompatibilityProfile.VerifyHeldQueueImage(path, file));
    }

    internal bool Verify(Key key, Func<bool> verify)
    {
        long now = clock.GetTimestamp();
        lock (verified)
        {
            if (verified.TryGetValue(key, out long stamp) && clock.GetElapsedTime(stamp, now) < TimeSpan.FromHours(1)) return true;
            verified.Remove(key);
        }
        if (!verify()) return false;
        lock (verified)
        {
            if (verified.Count >= 64) verified.Remove(verified.MinBy(pair => pair.Value).Key);
            verified[key] = now;
        }
        return true;
    }
}
