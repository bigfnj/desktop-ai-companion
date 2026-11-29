using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Adapters;
using AgentBroker.Worker.Security;
using Microsoft.AspNetCore.Builder;

internal static class CodexStdioTransportChecks
{
    private const string Request = "{\"jsonrpc\":\"2.0\",\"id\":731,\"method\":\"tools/list\",\"params\":{}}";

    internal static async Task RunAsync(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("codex-stdio");
        string root = scratch.Root;
        Guid id;
        using (var store = new BrokerStore(Path.Combine(root, "store"))) id = store.BrokerId;
        string keyName = BrokerIdentity.KeyNameFor(root, id);
        var headers = new ConcurrentQueue<string>();
        try
        {
            var options = new WorkerOptions(root, "Fixture", LoopbackPort: 0, EnableLan: false,
                AllowUnauthenticatedLoopback: false) { EnableBrokerDiscovery = false };
            await using var worker = await WorkerApplication.CreateAsync(options, []);
            worker.Application.Use(async (context, next) =>
            {
                headers.Enqueue(context.Request.Headers[CodexStdinOrigin.HeaderName].ToString());
                await next(context);
            });
            await worker.StartAsync();
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "AgentBroker.Worker.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
            };
            start.ArgumentList.Add("--mcp-stdio");
            start.ArgumentList.Add("--data");
            start.ArgumentList.Add(root);
            using var bridge = Process.Start(start) ?? throw new InvalidOperationException("Cannot start isolated bridge witness");
            try
            {
                await bridge.StandardInput.WriteLineAsync(Request);
                await bridge.StandardInput.FlushAsync();
                string? line = await bridge.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                using var running = CodexImageFile.OpenProcess((uint)bridge.Id);
                using var installed = CodexImageFile.OpenImage(start.FileName, FileShare.Read | FileShare.Delete);
                string copiedPath = Path.Combine(root, "reference-copy.exe");
                File.Copy(start.FileName, copiedPath);
                using var copied = CodexImageFile.OpenImage(copiedPath, FileShare.Read);
                check(WindowsCodexEnrollmentEvidence.CompareBridgeImage(running, installed) == "ok" &&
                    WindowsCodexEnrollmentEvidence.CompareBridgeImage(running, copied) == "bridge_outdated",
                    "CODEX_WAKE_BRIDGE_SELF_IMAGE: the running stdio worker matches its installed image and refuses a byte-identical reference copy");
                bridge.StandardInput.Close();
                await bridge.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                using var reply = JsonDocument.Parse(line ?? "{}");
                var expected = new CodexStdinOrigin(Environment.ProcessId, WindowsCallerProcessResolver.StartTime(Environment.ProcessId));
                check(bridge.ExitCode == 0 && reply.RootElement.TryGetProperty("result", out var result) &&
                    result.TryGetProperty("tools", out var tools) && tools.GetArrayLength() > 0 &&
                    headers.TryDequeue(out string? header) && header == expected.HeaderValue,
                    "CODEX_WAKE_BRIDGE_POST: the isolated authenticated worker receives the actual standard input origin on its tool request");
            }
            finally { if (!bridge.HasExited) { bridge.Kill(); bridge.WaitForExit(2000); } }
        }
        finally
        {
            if (CngKey.Exists(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent))
            { using var key = CngKey.Open(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent); key.Delete(); }
        }
    }
}
