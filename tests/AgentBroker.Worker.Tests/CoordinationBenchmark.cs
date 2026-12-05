using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Security;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

// O-agentbroker-02: one measurement per fresh process, driven by tests/Measure-AgentBrokerCoordination.ps1, which
// interleaves configurations across processes. Not a check: it asserts only that each measured operation did what it
// was timed doing, prints one BENCHMARK line of JSON and deletes everything it created (directories and CNG keys).
// It measures the current store, runtime and MCP endpoint unmodified; no limit or code path is changed for it.
internal static partial class CoordinationBenchmark
{
    internal static Action<string>? AfterTombstoneSeed;
    internal static Action<IReadOnlyList<WorkerApplication>>? AfterDirectoryRegistration;
    internal static Action<IReadOnlyList<WorkerApplication>>? AfterDirectoryMeasurement;
    private const int CommitSamples = 6;

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            string json = args.Length > 0 ? args[0] switch
            {
                "commit" when args.Length == 5 => Commit(int.Parse(args[1]), int.Parse(args[2]), args[3], args[4]),
                "tombstone" when args.Length == 7 => Tombstone(int.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3]),
                    int.Parse(args[4]), int.Parse(args[5]), args[6]),
                "wake" when args.Length == 3 => await WakeAsync(args[1], int.Parse(args[2])),
                "directory" when args.Length == 5 => await DirectoryAsync(int.Parse(args[1]), int.Parse(args[2]), args[3], int.Parse(args[4])),
                "busy-idle" when args.Length == 4 => await BusyIdleAsync(int.Parse(args[1]), int.Parse(args[2]), args[3]),
                "waiting-mail" when args.Length == 4 => WaitingMail(
                    int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture), args[2], args[3]),
                _ => throw new ArgumentException("Unknown benchmark arguments.")
            } : throw new ArgumentException("A benchmark scenario is required.");
            Console.WriteLine("BENCHMARK " + json);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Console.WriteLine("BENCHMARK-FAILED " + error.GetType().Name);
            return 1;
        }
    }

    // busy-idle (AgentBroker 1.10.5 marathon, lane T, A9): what the broker costs while N messages wait on one native row that
    // stays Busy, the state whose recipient_busy directory observations A8 rate-limits. A real runtime with its loops and a
    // fake native adapter that lists the one Busy row; nothing leaves the process. Reported, not asserted: the process CPU
    // share over an idle window of `seconds`, and the directory observations per second summed over the N messages.
    //
    // Lane T round 2. T2-17: the seeded messages live SeededLifetimeMinutes (store.Send takes MINUTES, TimeSpan.FromMinutes in
    // BrokerStore.Send), and the window is capped far inside that, so the "still Accepted" postcondition can fail only for a
    // real delivery or refusal, never for expiry: the 120 s maximum is inside the 60-minute lifetime (round 5, D4/D10: the
    // clause that restated this against `seconds` could never decide, so it was dropped). T2-12: a window of at least 3 s spans
    // D2's A8 directory observation interval, 2 s, which sizes this floor (A8 lives in BrokerStore.WaitingMail.cs once the D2
    // lane is merged; round 6, D11), so with messages waiting, fewer observations than messages means the window measured
    // nothing for some of them: that is an error, not a rate of 0/s.
    private const int SeededLifetimeMinutes = 60, MinimumIdleSeconds = 3, MaximumIdleSeconds = 120;

    private static async Task<string> BusyIdleAsync(int pending, int seconds, string root)
    {
        if (pending is < 0 or > 4096) throw new ArgumentOutOfRangeException(nameof(pending));
        if (seconds < MinimumIdleSeconds || seconds > MaximumIdleSeconds)
            throw new ArgumentOutOfRangeException(nameof(seconds), "busy-idle windows are " + MinimumIdleSeconds + ".." + MaximumIdleSeconds +
                " s, inside the seeded messages' " + SeededLifetimeMinutes + "-minute lifetime.");
        string directory = NewDirectory(root, "");
        try
        {
            var adapter = new BusyNativeAdapter();
            using var store = new BrokerStore(Path.Combine(directory, "store"));
            await using var federation = new IdlePeers();
            await using var runtime = new BrokerRuntime(store, federation, [adapter]);
            runtime.Start(default);
            var listing = Stopwatch.StartNew();
            BrokerSession? busy;
            while ((busy = store.Directory().FirstOrDefault(session => session.Adapter == adapter.Id)) is null)
            {
                if (listing.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("The Busy native row was never listed.");
                await Task.Delay(20);
            }
            var sender = runtime.RegisterPollingAgent(Guid.NewGuid(), Guid.NewGuid(), "Benchmark sender", false);
            var receipts = new List<MessageReceipt>(pending);
            for (int index = 0; index < pending; index++)
                receipts.Add(store.Send(sender.Address, busy.Address, Guid.NewGuid(), "busy-idle " + index, null, SeededLifetimeMinutes, store.BrokerId));
            if (receipts.Any(receipt => receipt.Status != MessageStatus.Accepted)) throw new InvalidOperationException("A seeded message was not Accepted.");
            long before = BusyObservations(store, receipts);
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            TimeSpan cpuBefore = process.TotalProcessorTime;
            var wall = Stopwatch.StartNew();
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            wall.Stop();
            process.Refresh();
            double cpuMs = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds, wallMs = wall.Elapsed.TotalMilliseconds;
            long observations = BusyObservations(store, receipts) - before;
            // What was timed was a wait: every message must still be waiting, none delivered or refused.
            if (store.Messages(busy.Address).Count(receipt => receipt.Status == MessageStatus.Accepted) != pending)
                throw new InvalidOperationException("A message stopped waiting during the measured window.");
            if (pending > 0 && observations < pending)
                throw new InvalidOperationException("Only " + observations + " recipient_busy directory observation(s) for " + pending +
                    " waiting message(s): the window measured nothing for some of them.");
            return JsonSerializer.Serialize(new { scenario = "busy-idle", pending, seconds, wallMs, cpuMs, cpuShare = cpuMs / wallMs,
                directoryObservations = observations, observationsPerSecond = observations / (wallMs / 1000), adapterSubmits = adapter.Submits });
        }
        finally { DeleteTree(root); }
    }

    private static long BusyObservations(BrokerStore store, IEnumerable<MessageReceipt> receipts) =>
        receipts.Sum(receipt => store.ReadMessageWait(receipt)?.Waits
            .Where(wait => wait.Reason == "recipient_busy" && wait.Source == "directory").Sum(wait => wait.Count) ?? 0);

    // Named claude-native on purpose: the store observes waits only for a recipient whose adapter is claude-native or
    // codex-native (BrokerStore.WaitingMail.cs Native), so any other id measures a broker that never observes anything.
    private sealed class BusyNativeAdapter : ILocalAgentAdapter
    {
        private readonly Guid incarnation = Guid.NewGuid();
        private readonly string sessionId = "claude:" + Guid.NewGuid();
        private int submits;
        internal int Submits => Volatile.Read(ref submits);
        public string Id => "claude-native";
        public IReadOnlyList<AdapterDiscoveryDiagnostic> DiscoveryDiagnostics => [];
        public Task<IReadOnlyList<BrokerSession>> DiscoverAsync(Guid brokerId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<BrokerSession>>([new(new(brokerId, sessionId, incarnation),
                "Benchmark Busy native row", Id, SessionCapabilities.Receive | SessionCapabilities.WakeIdle, SessionActivity.Busy,
                DateTimeOffset.UtcNow.AddSeconds(30))]);
        public Task<AdapterResult> SubmitAsync(BrokerMessage message, CancellationToken token)
        {
            Interlocked.Increment(ref submits);
            return Task.FromResult(new AdapterResult(AdapterAdmission.DeferredNotSubmitted, "recipient_busy"));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class IdlePeers : IPeerFederation
    {
        public IReadOnlyList<BrokerAdvertisement> Discovered => [];
        public IReadOnlyList<PairingOffer> PairingOffers => [];
        public BrokerAdvertisement LocalAdvertisement => new(Guid.NewGuid(), "Benchmark", "https://127.0.0.1:1", new string('A', 64), DateTimeOffset.UtcNow);
        public Guid? AuthenticatePeer(Microsoft.AspNetCore.Http.HttpContext context) => null;
        public void MapEndpoints(Microsoft.AspNetCore.Builder.WebApplication application) { }
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task RequestPairAsync(BrokerAdvertisement peer, CancellationToken token) => throw new NotSupportedException();
        public Task ApprovePairAsync(Guid requestId, CancellationToken token) => throw new NotSupportedException();
        public void RejectPair(Guid requestId) { }
        public void RevokePeer(Guid brokerId) { }
        public Task<PeerDirectory> GetDirectoryAsync(PeerTrust peer, CancellationToken token) => throw new NotSupportedException();
        public Task<MessageReceipt> SubmitAsync(PeerTrust peer, BrokerMessage message, CancellationToken token) => throw new NotSupportedException();
        public Task<MessageReceipt?> GetReceiptAsync(PeerTrust peer, Guid messageId, CancellationToken token) => Task.FromResult<MessageReceipt?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Accept + Commit (one store.Send, the path the send tool takes) at a retained-message count. The state is seeded
    // directly, as PaginationChecks does, because filling 4,096 messages through Accept would rewrite a growing
    // snapshot 4,096 times. The first Send in the process is cold (JIT, serializer metadata, first replacement);
    // the next five are warm. Each one rewrites and flushes the whole snapshot.
    private static string Commit(int retained, int textBytes, string kind, string root)
    {
        if (retained is < CommitSamples + 1 or > 4096 || textBytes is < 1 or > 16 * 1024 || kind is not ("ascii" or "escaped"))
            throw new ArgumentOutOfRangeException(nameof(retained));
        string storeDirectory = NewDirectory(root, "store");
        try
        {
            var brokerId = Guid.NewGuid();
            SessionAddress Address() => new(brokerId, "mcp:" + Guid.NewGuid().ToString("D"), Guid.NewGuid());
            SessionAddress sender = Address(), recipient = Address();
            var others = Enumerable.Range(0, 64).Select(_ => Address()).ToArray();
            // "escaped" is the serializer's worst case: every character becomes a six-byte JSON escape.
            string text = new(kind == "escaped" ? (char)1 : 'x', textBytes);
            var now = DateTimeOffset.UtcNow;
            var seeds = Enumerable.Range(0, retained - CommitSamples).Select(index => new MessageReceipt(
                new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, sender, others[index % others.Length], text, now, now.AddHours(20)),
                MessageStatus.Accepted, now)).ToList();
            using (var seed = File.Create(Path.Combine(storeDirectory, "broker-state.json")))
                JsonSerializer.Serialize(seed, new { Version = 1, BrokerId = brokerId, Peers = Array.Empty<PeerTrust>(), Messages = seeds });
            seeds.Clear();
            var load = Stopwatch.StartNew();
            using var store = new BrokerStore(storeDirectory);
            double loadMs = load.Elapsed.TotalMilliseconds;
            foreach (var address in new[] { sender, recipient })
                store.Register(new BrokerSession(address, "Benchmark session", "mcp", SessionCapabilities.Receive | SessionCapabilities.Reply,
                    SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(1)));
            var sends = new List<double>();
            for (int index = 0; index < CommitSamples; index++)
            {
                var watch = Stopwatch.StartNew();
                var receipt = store.Send(sender, recipient, Guid.NewGuid(), text, null, 0, brokerId);
                sends.Add(watch.Elapsed.TotalMilliseconds);
                if (receipt.Status != MessageStatus.Accepted) throw new InvalidDataException("A benchmark send was not accepted.");
            }
            int count = store.Messages(sender).Count;
            if (count != retained) throw new InvalidDataException("The store did not retain the expected message count.");
            long stateBytes = new FileInfo(Path.Combine(storeDirectory, "broker-state.json")).Length;
            return JsonSerializer.Serialize(new { scenario = "commit", retained, textBytes, kind, stateBytes, loadMs, sendMs = sends });
        }
        finally { DeleteTree(root); }
    }

    // Lane broker-e (N-broker-a-02, tombstone on acknowledgement). Run by BOTH builds from the same arguments: this
    // file compiles against the current store too, which is the control. The snapshot is seeded with `acknowledged`
    // Delivered records, the shape the current store keeps; this lane's store moves them to tombstones as it opens, so
    // its loadMs includes that move. The journal is seeded with `tombstones` live and `dead` expired lines in this
    // lane's private format, which the current store never reads (it cannot hold a tombstone at all). `cap` above zero
    // sets BrokerLimits.MaximumTombstones by reflection where that property exists. Each of six rounds times one
    // store.Send (sendMs) and then the recipient's acknowledgement (ackMs); messagesMs times store.Messages for the
    // session every seeded record involves, which is what each read_inbox page and wait pass builds. With dead lines,
    // the first acknowledgement compacts the journal, so a scratch store warms the code paths first (warmed = true).
    private static string Tombstone(int acknowledged, int tombstones, int dead, int textBytes, int cap, string root)
    {
        if (acknowledged is < 0 or > 4096 - CommitSamples || tombstones is < 0 or > 1_000_000 || dead is < 0 or > 1_000_000 ||
            textBytes is < 1 or > 16 * 1024 || cap < 0)
            throw new ArgumentOutOfRangeException(nameof(acknowledged));
        string storeDirectory = NewDirectory(root, "store");
        try
        {
            bool warmed = dead > 0;
            if (warmed) WarmUp(Path.Combine(root, "warm-up"));
            var brokerId = Guid.NewGuid();
            SessionAddress Address() => new(brokerId, "mcp:" + Guid.NewGuid().ToString("D"), Guid.NewGuid());
            SessionAddress sender = Address(), recipient = Address();
            var others = Enumerable.Range(0, 64).Select(_ => Address()).ToArray();
            string text = new('x', textBytes);
            string hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
            var now = DateTimeOffset.UtcNow;
            var seeds = Enumerable.Range(0, acknowledged).Select(index => new MessageReceipt(
                new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, sender, others[index % others.Length], text, now, now.AddHours(20)),
                MessageStatus.Delivered, now, "recipient_receipt", 1)).ToList();
            using (var seed = File.Create(Path.Combine(storeDirectory, "broker-state.json")))
                JsonSerializer.Serialize(seed, new { Version = 1, BrokerId = brokerId, Peers = Array.Empty<PeerTrust>(), Messages = seeds });
            seeds.Clear();
            if (tombstones + dead > 0)
                using (var journal = new BufferedStream(File.Create(Path.Combine(storeDirectory, "broker-tombstones.jsonl")), 1 << 20))
                {
                    void Line(object value) { JsonSerializer.Serialize(journal, value); journal.WriteByte((byte)'\n'); }
                    Line(new { Version = 1, BrokerId = brokerId });
                    for (int index = 0; index < tombstones + dead; index++)
                    {
                        var created = index < tombstones ? now : now.AddDays(-3);
                        Line(new { Id = Guid.NewGuid(), ConversationId = Guid.NewGuid(), ReplyTo = (Guid?)null, Sender = sender,
                            Recipient = others[index % others.Length], TextSha256 = hash, CreatedAt = created, ExpiresAt = created.AddHours(20),
                            RemainingReplies = 8, Status = (int)MessageStatus.Delivered, UpdatedAt = created, Reason = "recipient_receipt", Attempts = 1 });
                    }
                }
            AfterTombstoneSeed?.Invoke(storeDirectory);
            var limits = new BrokerLimits();
            var capProperty = typeof(BrokerLimits).GetProperty("MaximumTombstones");
            if (cap > 0 && capProperty is not null) capProperty.SetValue(limits, cap);
            long heapBefore = GC.GetTotalMemory(forceFullCollection: true);
            var load = Stopwatch.StartNew();
            using var store = new BrokerStore(storeDirectory, limits);
            double loadMs = load.Elapsed.TotalMilliseconds;
            // What the open store keeps in memory, after a full collection and outside every timed section.
            long storeHeapBytes = GC.GetTotalMemory(forceFullCollection: true) - heapBefore;
            foreach (var address in new[] { sender, recipient })
                store.Register(new BrokerSession(address, "Benchmark session", "mcp", SessionCapabilities.Receive | SessionCapabilities.Reply,
                    SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(1)));
            List<double> sends = [], acks = [];
            for (int index = 0; index < CommitSamples; index++)
            {
                var watch = Stopwatch.StartNew();
                var receipt = store.Send(sender, recipient, Guid.NewGuid(), text, null, 0, brokerId);
                sends.Add(watch.Elapsed.TotalMilliseconds);
                if (receipt.Status != MessageStatus.Accepted) throw new InvalidDataException("A benchmark send was not accepted.");
                watch.Restart();
                var acknowledgement = store.RecordRecipientReceipt(receipt.Message.Id, recipient, brokerId, MessageStatus.Delivered);
                acks.Add(watch.Elapsed.TotalMilliseconds);
                if (acknowledgement.Status != MessageStatus.Delivered) throw new InvalidDataException("A benchmark acknowledgement was not recorded.");
            }
            var scan = Stopwatch.StartNew();
            int listed = store.Messages(sender).Count;
            double messagesMs = scan.Elapsed.TotalMilliseconds;
            // The control keeps every seeded record; the tombstone build keeps the journal's live lines as well.
            int expectedHistory = acknowledged + CommitSamples + (capProperty is null ? 0 : tombstones);
            if (listed != expectedHistory)
                throw new InvalidDataException("The store did not list the expected history.");
            // Lane broker-next (N-broker-e-02): one wait_for_messages pass for the sender, whose history every seeded record
            // shares, timed six times (the first in the process is the cold one). It runs the store's AcceptedIncoming query
            // where that method exists (this lane's build), else the filter over Messages that BrokerTools ran before (the
            // control), so one source measures both builds. One message to the sender is Accepted first, so every pass has
            // exactly that record to return, and it is checked.
            var incoming = store.Send(recipient, sender, Guid.NewGuid(), text, null, 0, brokerId);
            var query = typeof(BrokerStore).GetMethod("AcceptedIncoming");
            Func<MessageReceipt[]> waitPass = query is not null
                ? () => ((IReadOnlyList<MessageReceipt>)query.Invoke(store, [sender, 16])!).ToArray()
                : () => store.Messages(sender).Where(receipt => receipt.Message.Recipient == sender && receipt.Status == MessageStatus.Accepted)
                    .OrderBy(receipt => receipt.Message.CreatedAt).ThenBy(receipt => receipt.Message.Id).Take(16).ToArray();
            List<double> waitPasses = [];
            for (int index = 0; index < CommitSamples; index++)
            {
                var watch = Stopwatch.StartNew();
                var found = waitPass();
                waitPasses.Add(watch.Elapsed.TotalMilliseconds);
                if (found.Length != 1 || found[0].Message.Id != incoming.Message.Id)
                    throw new InvalidDataException("A benchmark wait pass did not return the one accepted message.");
            }
            long Bytes(string name) => File.Exists(Path.Combine(storeDirectory, name)) ? new FileInfo(Path.Combine(storeDirectory, name)).Length : 0;
            return JsonSerializer.Serialize(new { scenario = "tombstone", acknowledged, tombstones, dead, textBytes, cap, warmed,
                tombstoneStore = capProperty is not null, listed, stateBytes = Bytes("broker-state.json"),
                journalBytes = Bytes("broker-tombstones.jsonl"), storeHeapBytes, loadMs, sendMs = sends, ackMs = acks, messagesMs,
                waitPassQuery = query is not null ? "accepted-incoming" : "messages-filter", waitPassMs = waitPasses });
        }
        finally { DeleteTree(root); }
    }

    // One send and acknowledgement on a throwaway store, so a later first operation measures the store, not the JIT.
    private static void WarmUp(string directory)
    {
        using var store = new BrokerStore(directory);
        SessionAddress from = new(store.BrokerId, "mcp:warm-from", Guid.NewGuid()), to = new(store.BrokerId, "mcp:warm-to", Guid.NewGuid());
        foreach (var address in new[] { from, to })
            store.Register(new BrokerSession(address, "Benchmark warm-up", "mcp", SessionCapabilities.Receive | SessionCapabilities.Reply,
                SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(1)));
        var receipt = store.Send(from, to, Guid.NewGuid(), "Benchmark warm-up message.", null, 0, store.BrokerId);
        store.RecordRecipientReceipt(receipt.Message.Id, to, store.BrokerId, MessageStatus.Delivered);
        store.Messages(from);
    }

    // wait_for_messages wake latency over the real HTTP MCP endpoint: a recipient's wait is in flight, then a second
    // agent sends to it. sendMs is the sender's own round trip; wakeMs runs from the same start to the waiter's reply.
    private static async Task<string> WakeAsync(string root, int samples)
    {
        if (samples is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(samples));
        NewDirectory(root, "");
        var keys = new List<string>();
        WorkerApplication? worker = null;
        try
        {
            worker = await Start(root, lan: false, keys);
            using var http = Client(worker.Application.Urls.First(url => url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)) + "/mcp");
            var sender = await RegisterAsync(http, "Benchmark sender");
            List<double> send = [], wake = [];
            for (int index = 0; index < samples; index++)
            {
                var recipient = await RegisterAsync(http, "Benchmark recipient");
                var waiting = CallAsync(http, "wait_for_messages", new { session = recipient, timeoutSeconds = 20, limit = 16 });
                await Task.Delay(250); // The wait has captured the store's change signal long before this.
                if (waiting.IsCompleted) throw new InvalidDataException("A benchmark wait returned before any send.");
                Guid messageId = Guid.NewGuid();
                var watch = Stopwatch.StartNew();
                await CallAsync(http, "send", new { sender, recipient, messageId, text = "Benchmark wake message." });
                send.Add(watch.Elapsed.TotalMilliseconds);
                var woke = await waiting;
                wake.Add(watch.Elapsed.TotalMilliseconds);
                if (!woke.GetRawText().Contains(messageId.ToString("D"), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A benchmark wait did not return the message that woke it.");
            }
            return JsonSerializer.Serialize(new { scenario = "wake", samples, sendMs = send, wakeMs = wake });
        }
        finally
        {
            try { if (worker is not null) await worker.DisposeAsync(); }
            finally { try { DeleteKeys(keys); } finally { DeleteTree(root); } }
        }
    }

    // A federated directory page: list_sessions on a broker paired with every peer, each a real worker with mutual TLS
    // on loopback. Every page refreshes every peer's directory (one HTTPS exchange each, at most four in parallel,
    // inside a five-second budget). runtimeMs times BrokerRuntime.DirectoryAsync itself and checks completeness;
    // pageMs times the MCP tool page by page with the cursor, the first page cold.
    private static async Task<string> DirectoryAsync(int peers, int sessionsPerPeer, string root, int pages)
    {
        if (peers is < 1 or > 32 || sessionsPerPeer is < 1 or > 256 || pages is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(peers));
        NewDirectory(root, "");
        var keys = new List<string>();
        var workers = new List<WorkerApplication>();
        try
        {
            var local = await Start(Path.Combine(root, "local"), lan: true, keys);
            workers.Add(local);
            for (int index = 0; index < peers; index++) workers.Add(await Start(Path.Combine(root, "peer-" + index), lan: true, keys));
            var now = DateTimeOffset.UtcNow;
            foreach (var peer in workers.Skip(1))
            {
                local.Runtime.Store.AuthorizePeer(new(peer.Runtime.Store.BrokerId, "Benchmark peer", LanEndpoint(peer), peer.Runtime.Federation.LocalAdvertisement.CertificateSha256, now));
                peer.Runtime.Store.AuthorizePeer(new(local.Runtime.Store.BrokerId, "Benchmark local", LanEndpoint(local), local.Runtime.Federation.LocalAdvertisement.CertificateSha256, now));
            }
            // Registered last: presence lasts one minute, and the measurement must see every session present.
            foreach (var peer in workers.Skip(1))
                for (int index = 0; index < sessionsPerPeer; index++)
                    peer.Runtime.RegisterPollingAgent(Guid.NewGuid(), Guid.NewGuid(), "Benchmark peer session", false);
            int expected = peers * sessionsPerPeer;
            AfterDirectoryRegistration?.Invoke(workers);
            List<double> runtime = [];
            int federated = 0;
            for (int index = 0; index < 3; index++)
            {
                var watch = Stopwatch.StartNew();
                var all = await local.Runtime.DirectoryAsync(false, CancellationToken.None);
                runtime.Add(watch.Elapsed.TotalMilliseconds);
                federated = all.Count;
                if (federated != expected) throw new InvalidDataException("The directory measurement did not return every expected session.");
            }
            AfterDirectoryMeasurement?.Invoke(workers);
            using var http = Client(local.Application.Urls.First(url => url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)) + "/mcp");
            List<double> page = [];
            JsonElement? cursor = null;
            int returned = 0;
            var seen = new HashSet<SessionAddress>();
            for (int index = 0; index < pages; index++)
            {
                var watch = Stopwatch.StartNew();
                var result = await CallAsync(http, "list_sessions", cursor is null ? new { limit = 16 } : new { limit = 16, afterAddress = cursor.Value });
                page.Add(watch.Elapsed.TotalMilliseconds);
                var sessions = Sessions(result);
                if (sessions.Any(session => !seen.Add(session.GetProperty("address").Deserialize<SessionAddress>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!)))
                    throw new InvalidDataException("The directory page measurement repeated an address.");
                returned += sessions.Length;
                if (sessions.Length < 16) break;
                cursor = sessions[^1].GetProperty("address").Clone();
            }
            if (returned != Math.Min(expected, pages * 16)) throw new InvalidDataException("The directory page measurement did not return its expected prefix.");
            return JsonSerializer.Serialize(new { scenario = "directory", peers, sessionsPerPeer, expected, federated, returned, runtimeMs = runtime, pageMs = page });
        }
        finally
        {
            try { await Task.WhenAll(workers.Select(worker => worker.DisposeAsync().AsTask())); }
            finally { try { DeleteKeys(keys); } finally { DeleteTree(root); } }
        }
    }

    private static async Task<WorkerApplication> Start(string directory, bool lan, List<string> keys)
    {
        var options = new WorkerOptions(directory, "Benchmark broker", LoopbackPort: 0, LanPort: 0, EnableLan: lan,
            AllowUnauthenticatedLoopback: true) { LanListenAddress = IPAddress.Loopback, EnableBrokerDiscovery = false };
        // A validation fixture lives below OwnedScratch. Standalone measurements instead
        // use the benchmark's own freshly allocated root on the caller-selected volume.
        using (var seed = new BrokerStore(Path.Combine(directory, "store")))
        {
            string name = BrokerIdentity.KeyNameFor(directory, seed.BrokerId);
            if (OwnedScratch.Owns(directory)) name = FixtureKeyAudit.Reserve(directory, seed.BrokerId);
            else
            {
                if (CngKey.Exists(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent))
                    throw new IOException("Benchmark identity existed before fixture startup.");
                WriteLauncherIntent(directory, seed.BrokerId, name);
            }
            keys.Add(name);
        }
        var worker = await WorkerApplication.CreateAsync(options, []);
        try { await worker.StartAsync(); return worker; }
        catch
        {
            await worker.DisposeAsync();
            throw;
        }
    }

    private static void WriteLauncherIntent(string directory, Guid brokerId, string name)
    {
        string? registry = Environment.GetEnvironmentVariable("AGENTBROKER_TEST_COORDINATION_REGISTRY");
        if (registry is null)
        {
            Console.Error.WriteLine("FIXTURE_KEY_REGISTRATION_GAP: standalone benchmark has no surviving external key supervisor.");
            return;
        }
        string data = Path.GetFullPath(directory);
        string leaf = Path.GetFileName(data);
        string run = leaf == "local" || leaf.StartsWith("peer-", StringComparison.Ordinal) ? Path.GetDirectoryName(data)! : data;
        if (!string.Equals(registry, run + ".fixture-keys.jsonl.process", StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(registry) || (File.GetAttributes(registry) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Invalid coordination fixture registry.");
        string receipt = Path.Combine(registry, name.Split('.')[3] + ".intent.json");
        using (var file = new FileStream(receipt + ".tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(JsonSerializer.SerializeToUtf8Bytes(new { directory = data, brokerId, name }));
            file.Flush(flushToDisk: true);
        }
        File.Move(receipt + ".tmp", receipt);
    }

    private static string LanEndpoint(WorkerApplication worker) =>
        worker.Application.Urls.Single(url => url.StartsWith("https://", StringComparison.Ordinal)) + "/";

    private static HttpClient Client(string endpoint)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = new(endpoint), Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        return client;
    }

    private static async Task<JsonElement> RegisterAsync(HttpClient http, string label)
    {
        var result = await CallAsync(http, "register_agent", new { clientId = Guid.NewGuid(), incarnation = Guid.NewGuid(), label });
        return Structured(result).GetProperty("address").Clone();
    }

    private static async Task<JsonElement> CallAsync(HttpClient http, string tool, object arguments)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "") { Content = JsonContent.Create(new
        { jsonrpc = "2.0", id = Guid.NewGuid().ToString("N"), method = "tools/call", @params = new { name = tool, arguments } }) };
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        string text = await response.Content.ReadAsStringAsync();
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            text = string.Concat(text.Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal)).Select(line => line[6..]));
        using var document = JsonDocument.Parse(text);
        var result = document.RootElement.GetProperty("result");
        if (result.TryGetProperty("isError", out var error) && error.GetBoolean())
            throw new InvalidDataException("Benchmark tool call " + tool + " failed.");
        return result.Clone();
    }

    // Tool results carry their JSON value as structured content and, for older clients, as one text block.
    private static JsonElement Structured(JsonElement result)
    {
        if (result.TryGetProperty("structuredContent", out var structured))
            return structured.ValueKind == JsonValueKind.Object && structured.TryGetProperty("result", out var wrapped) ? wrapped : structured;
        using var document = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        return document.RootElement.Clone();
    }

    private static JsonElement[] Sessions(JsonElement result)
    {
        var value = Structured(result);
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : throw new InvalidDataException("list_sessions returned no array.");
    }

    private static string NewDirectory(string root, string child)
    {
        if (!Path.IsPathFullyQualified(root) || Directory.Exists(root) || File.Exists(root))
            throw new IOException("The benchmark root must be a new absolute directory.");
        Directory.CreateDirectory(root);
        string directory = child.Length == 0 ? root : Path.Combine(root, child);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteTree(string root)
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { Console.Error.WriteLine("benchmark: could not delete its scratch directory"); }
        catch (UnauthorizedAccessException) { Console.Error.WriteLine("benchmark: could not delete its scratch directory"); }
    }

    private static void DeleteKeys(IEnumerable<string> names)
    {
        foreach (string name in names)
            if (CngKey.Exists(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent))
            {
                using var key = CngKey.Open(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent);
                key.Delete();
            }
    }
}
