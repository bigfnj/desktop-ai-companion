using System.Runtime.InteropServices;
using AgentBroker.CodexDesktopAdapter;
using Microsoft.Win32.SafeHandles;

namespace AgentBroker.Worker.Adapters;

// Only enrollment uses this cache. The caller has just compared the running executable with
// this open file. Launch verification always runs Authenticode on its own fresh file handle.
internal sealed class CodexEnrollmentPublisherCache(TimeProvider clock)
{
    internal readonly record struct Key(uint Pid, ulong Created, string Path, ulong Volume, ulong FileLow, ulong FileHigh);
    private readonly Dictionary<Key, long> verified = new();

    internal bool Verify(CodexEngine engine, string path, SafeFileHandle file)
    {
        if (!VsCodeCompatibilityProfile.IsQueueEngineLocation(path)) return false;
        if (!GetFileInformationByHandleEx(file, 18, out var id, (uint)Marshal.SizeOf<FileIdInfo>()))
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

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo { internal ulong Volume, IdLow, IdHigh; }
    [DllImport("kernel32.dll")] private static extern bool GetFileInformationByHandleEx(SafeFileHandle file,
        int infoClass, out FileIdInfo data, uint size);
}
