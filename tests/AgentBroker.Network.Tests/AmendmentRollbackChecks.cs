using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Security;

internal static class AmendmentRollbackChecks
{
    private const string ReleasedArchive = "820cd30d8449b97cf36a28fce9a553af30263de1";
    private const string ArchiveHash = "07dc66c415b709074243a84964bc2a25151b1a0018957c4f87315a214ab96a9e";
    private const string WorkerHash = "94bb1f65d3eb75c21888035b96c53f3e7aa4928294f26865a7548a324804e399";

    internal static async Task RunAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        string executable = await ExtractReleasedWorker(scratch);
        string data = Path.Combine(scratch, "rollback-source");
        await using var destination = await Node.Create(Path.Combine(scratch, "rollback-destination"), TimeProvider.System, identity);
        var recipient = destination.Register("rollback-reader");
        var assessment = new LocalSenderAssessment(SenderPrincipal.StdioOrigin);
        BrokerMessage correction, ordinary;
        int ordinaryPosts = 0, linkedPosts = 0;
        destination.Pairing.BeforeMessages = _ => { Interlocked.Increment(ref ordinaryPosts); return Task.FromResult(false); };
        destination.Pairing.BeforeAmendment = c =>
        {
            if (HttpMethods.IsPost(c.Request.Method)) Interlocked.Increment(ref linkedPosts);
            return Task.FromResult(false);
        };
        await using (var source = await Node.Create(data, TimeProvider.System, identity, workerDataLayout: true))
        {
            await AmendmentForwardChecks.PairAsync(source, destination);
            var sender = source.Register("rollback-author");
            await using var runtime = new BrokerRuntime(source.Store, source.Federation, []);
            var first = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Original private fixture message",
                null, 0, source.Store.BrokerId, assessment);
            await runtime.DeliverAsync(source.Store.BeginDeliveryClaim()!, default);
            check(ordinaryPosts == 1 && destination.Store.FindReceipt(first.Message.Id)?.Message == first.Message,
                "AMENDMENT_ROLLBACK_PREDECESSOR_RECEIVED");
            correction = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Corrected private fixture message",
                null, 0, source.Store.BrokerId, assessment, first.Message.Id).Message;
            ordinary = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Ordinary rollback control",
                null, 0, source.Store.BrokerId, assessment).Message;
        }
        var archiveBefore = File.ReadAllBytes(Path.Combine(data, "store", "broker-amendments-v1.json"));
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = scratch };
        foreach (string arg in new[] { "--data", data, "--name", "Private rollback check", "--loopback-port", "0",
            "--lan", "false", "--codex-discovery", "false", "--claude-discovery", "false" }) start.ArgumentList.Add(arg);
        start.Environment["DESKTOP_AI_COMPANION_DATA_ROOT"] = data;
        start.Environment["DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT"] = "1";
        start.Environment["TEMP"] = scratch;
        start.Environment["TMP"] = scratch;
        using (var released = Process.Start(start) ?? throw new IOException("Could not start the released Worker."))
        {
            var errors = released.StandardError.ReadToEndAsync();
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                bool ready = false;
                while (await released.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
                {
                    if (!line.StartsWith('{')) continue;
                    using var info = JsonDocument.Parse(line);
                    if (info.RootElement.TryGetProperty("ready", out var value) && value.GetBoolean() &&
                        info.RootElement.GetProperty("brokerId").GetGuid() == ordinary.Sender.BrokerId)
                    { ready = true; break; }
                }
                if (!ready) throw new IOException("Released Worker startup failed: " + await errors);
                _ = released.StandardOutput.ReadToEndAsync();
                while (destination.Store.FindReceipt(ordinary.Id) is null && !released.HasExited)
                    await Task.Delay(100, deadline.Token);
                check(!released.HasExited && destination.Store.FindReceipt(ordinary.Id)?.Message == ordinary && ordinaryPosts == 2 &&
                    linkedPosts == 0 && destination.Store.FindReceipt(correction.Id) is null,
                    "AMENDMENT_RELEASED_11014_FORWARDS_ORDINARY_ONLY");
            }
            finally
            {
                if (!released.HasExited) released.Kill(entireProcessTree: true);
                await released.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        check(archiveBefore.SequenceEqual(File.ReadAllBytes(Path.Combine(data, "store", "broker-amendments-v1.json"))),
            "AMENDMENT_RELEASED_11014_PRESERVES_LEDGER");
        await using (var upgraded = await Node.Create(data, TimeProvider.System, identity, workerDataLayout: true))
        {
            await using var runtime = new BrokerRuntime(upgraded.Store, upgraded.Federation, []);
            var claim = upgraded.Store.BeginDeliveryClaim();
            check(claim?.Message == correction, "AMENDMENT_REUPGRADE_SAME_PENDING_LINK");
            await runtime.DeliverAsync(claim!, default);
            check(ordinaryPosts == 2 && linkedPosts == 1 && destination.Store.FindReceipt(correction.Id)?.Message == correction &&
                upgraded.Store.FindReceipt(correction.Id)?.Status == MessageStatus.Submitted &&
                upgraded.Store.BeginDeliveryClaim() is null, "AMENDMENT_ROLLBACK_RESUMES_ONCE_WITH_LINK");
        }
    }

    // Read the published 1.10.14 package from Git history. The digest covers every byte we extract and execute.
    private static async Task<string> ExtractReleasedWorker(string scratch)
    {
        string archive = Path.Combine(scratch, "released-1.10.14.zip");
        var start = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8 };
        foreach (string arg in new[] { "-C", AppContext.BaseDirectory, "cat-file", "blob", ReleasedArchive }) start.ArgumentList.Add(arg);
        using (var reader = Process.Start(start) ?? throw new IOException("Could not read the 1.10.14 release from Git history."))
        {
            var errors = reader.StandardError.ReadToEndAsync();
            using (var file = new FileStream(archive, FileMode.CreateNew, FileAccess.Write))
                await reader.StandardOutput.BaseStream.CopyToAsync(file);
            await reader.WaitForExitAsync();
            if (reader.ExitCode != 0) throw new IOException("A complete release history is required: " + await errors);
        }
        static string Digest(string file) { using var stream = File.OpenRead(file); return Convert.ToHexStringLower(SHA256.HashData(stream)); }
        if (Digest(archive) != ArchiveHash) throw new InvalidDataException("Released 1.10.14 archive hash differs.");
        string payload = Path.Combine(scratch, "released-worker");
        ZipFile.ExtractToDirectory(archive, payload);
        string worker = Path.Combine(payload, "worker", "AgentBroker.Worker.exe");
        if (Digest(Path.ChangeExtension(worker, ".dll")) != WorkerHash) throw new InvalidDataException("Released 1.10.14 Worker hash differs.");
        Console.WriteLine($"AMENDMENT_ROLLBACK_PACKAGE version=1.10.14 zip={ArchiveHash} worker={WorkerHash}");
        return worker;
    }
}
