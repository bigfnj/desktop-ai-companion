using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Primitives;

namespace AgentBroker.Worker.Adapters;

// Windows identifies the processes which established the two endpoints. That is evidence about
// the inherited input channel. The worker verifies the HTTP peer before using this observation.
internal sealed record CodexStdinOrigin(int Pid, ulong CreationFileTime)
{
    internal const string HeaderName = "X-AgentBroker-Codex-Stdin";
    internal string HeaderValue => FormattableString.Invariant($"1/{Pid}/{CreationFileTime}");

    internal static CodexStdinOrigin? Observe()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return Observe(GetStdHandle(-10)); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    internal static CodexStdinOrigin? Observe(IntPtr input)
    {
        if (input == IntPtr.Zero || input == new IntPtr(-1) || GetFileType(input) != 3 ||
            !GetNamedPipeServerProcessId(input, out uint server) || !GetNamedPipeClientProcessId(input, out uint client) ||
            server != client || server is <= 4 or > int.MaxValue) return null;
        ulong created = WindowsCallerProcessResolver.StartTime((int)server);
        return created == 0 ? null : new((int)server, created);
    }

    internal static CodexStdinOrigin? Parse(StringValues headers)
    {
        if (headers.Count != 1 || headers[0] is not { Length: >= 5 and <= 33 } value) return null;
        var parts = value.Split('/');
        if (parts.Length != 3 || parts[0] != "1" ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 4 ||
            !ulong.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out ulong created) || created == 0) return null;
        var origin = new CodexStdinOrigin(pid, created);
        return origin.HeaderValue == value ? origin : null;
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int standardHandle);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint pid);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint pid);
}
