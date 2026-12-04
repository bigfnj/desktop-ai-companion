using System.Security.Cryptography;
using AgentBroker.Core;
using AgentBroker.Protocol;
using AgentBroker.Worker;
using AgentBroker.Worker.Security;
using Previous = AgentBroker.Worker.Tests.PreDiscoveryStatus;

internal static class LocalSnapshotMappingChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        Console.WriteLine("WITNESS: LOCAL_SNAPSHOT_MAPPING_EXECUTED");
        string root = OwnedScratch.AllocatePath("snapshot-mapping");
        string? keyName = null;
        try
        {
            var adapter = new MappingAdapter();
            await using var worker = await WorkerApplication.CreateAsync(new WorkerOptions(root, "Synthetic mapping", LoopbackPort: 0,
                LanPort: 0, EnableLan: true) { LanListenAddress = System.Net.IPAddress.Loopback,
                EnableCodexNativeDiscovery = false, EnableClaudeNativeDiscovery = false }, [adapter]);
            keyName = BrokerIdentity.KeyNameFor(root, worker.Runtime.Store.BrokerId);
            var federation = (AgentBroker.Worker.Federation.PeerFederation)worker.Runtime.Federation;
            int interfaceFailure = 1;
            federation.ReadPrivateAddresses = () => Volatile.Read(ref interfaceFailure) == 1
                ? throw new System.Net.NetworkInformation.NetworkInformationException() : [];
            await worker.StartAsync();
            for (int i = 0; i < 100 && (worker.Runtime.Store.Directory().Count == 0 ||
                !worker.Runtime.AdapterNotes.ContainsKey("codex-native")); i++) await Task.Delay(25);
            worker.Runtime.SetSessionPreference(adapter.SessionId, true, true);
            await using var control = new LocalControlServer(worker);
            ControlResponse response = await control.HandleAsync(new("status"), default);
            var snapshot = response.Snapshot;
            check(response.Success && snapshot?.AdapterNotes?.TryGetValue("peer-discovery", out string? discoveryNote) == true &&
                discoveryNote.StartsWith("discovery_unavailable_manual_pairing_available: ", StringComparison.Ordinal),
                "LOCAL_CONTROL_DISCOVERY_STATUS: the status request survives an interface failure and reports discovery as unavailable");
            bool readUnavailableStatus = await PreviousClientReads(root, worker.Runtime.Store.BrokerId,
                "discovery_unavailable_manual_pairing_available");
            var mapped = snapshot?.Sessions.SingleOrDefault(session => session.SessionId == adapter.SessionId);
            check(response.Success && snapshot?.BrokerId == worker.Runtime.Store.BrokerId &&
                mapped is { Label: "Synthetic mapped row", Adapter: "codex-native", Activity: "Interrupted",
                    CanReceive: true, CanWake: true, IsPrivate: true, IsMuted: true,
                    Engine: { Bound: true, Reason: "code_engine" } } &&
                mapped.Incarnation == adapter.Incarnation,
                "LOCAL_CONTROL_SESSION_MAPPING: actual status handler maps identity, activity, capabilities, preferences and engine report");
            check(snapshot?.AdapterNotes?.TryGetValue("codex-native", out string? note) == true &&
                note.Contains("Synthetic publisher note", StringComparison.Ordinal) && snapshot.AdapterErrors.Count == 0,
                "LOCAL_CONTROL_NOTE_MAPPING: actual status handler preserves adapter notes separately from errors");
            check(snapshot?.PeerClocks is null,
                "LOCAL_CONTROL_CLOCK_ABSENT: actual status omits peer-clock data while no peer is paired");
            Volatile.Write(ref interfaceFailure, 0);
            await WorkerTestWait.UntilAsync(() => federation.DiscoveryStatus == "discovery_waiting_for_private_lan",
                "LOCAL_CONTROL_WAIT_DISCOVERY_OFFLINE: peer discovery did not report waiting for a private LAN", seconds: 20, pollMilliseconds: 25);
            var offline = await control.HandleAsync(new("status"), default);
            check(offline.Snapshot?.AdapterNotes?.TryGetValue("peer-discovery", out string? waitingNote) == true &&
                waitingNote.StartsWith("discovery_waiting_for_private_lan: ", StringComparison.Ordinal),
                "LOCAL_CONTROL_DISCOVERY_OFFLINE: a successful empty interface read replaces the failure note in live status");
            bool readWaitingStatus = await PreviousClientReads(root, worker.Runtime.Store.BrokerId,
                "discovery_waiting_for_private_lan");
            check(readUnavailableStatus && readWaitingStatus,
                "LOCAL_CONTROL_PREVIOUS_CLIENT: the pre-change client reads both discovery states over the private control pipe");
            Guid peer = Guid.NewGuid();
            worker.Runtime.Store.AuthorizePeer(new(peer, "Synthetic uncontacted peer", "https://192.0.2.15/",
                new string('A', 64), DateTimeOffset.UtcNow));
            var withPeer = await control.HandleAsync(new("status"), default);
            check(withPeer.Snapshot?.PeerClocks is { Length: 1 } clocks && clocks[0] is
                { State: "not_checked", OffsetSeconds: null, CheckedUtc: null, Warning: false } && clocks[0].BrokerId == peer,
                "LOCAL_CONTROL_CLOCK_MAPPING: actual status maps an uncontacted paired clock as unknown rather than zero");
        }
        finally
        {
            if (keyName is not null)
            {
                using var key = CngKey.Open(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent);
                key.Delete();
            }
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task<bool> PreviousClientReads(string root, Guid broker, string expected)
    {
        try
        {
            var response = await new Previous.BrokerControlClient().SendAsync(root, new("status"), default, Environment.ProcessId);
            return response.Success && response.Snapshot?.BrokerId == broker &&
                response.Snapshot.AdapterNotes?.TryGetValue("peer-discovery", out string? note) == true &&
                note.StartsWith(expected + ": ", StringComparison.Ordinal) && response.Snapshot.AdapterNotes.ContainsKey("codex-native");
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    private sealed class MappingAdapter : ILocalAgentAdapter
    {
        internal Guid Incarnation { get; } = Guid.NewGuid();
        internal string SessionId { get; } = "codex:" + Guid.NewGuid().ToString("D");
        public string Id => "codex-native";
        public IReadOnlyList<AdapterDiscoveryDiagnostic> DiscoveryDiagnostics =>
            [new("codex_update_tolerant_delivery", "Synthetic publisher note") { Note = true }];
        public Task<IReadOnlyList<BrokerSession>> DiscoverAsync(Guid brokerId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<BrokerSession>>([new(new(brokerId, SessionId, Incarnation),
                "Synthetic mapped row", Id, SessionCapabilities.Receive | SessionCapabilities.WakeIdle | SessionCapabilities.Reply,
                SessionActivity.ApprovalRequired, DateTimeOffset.UtcNow.AddMinutes(1))]);
        public EngineBinding? EngineBindingOf(SessionAddress address) => new(true, "code_engine", DateTimeOffset.UtcNow);
        public Task<AdapterResult> SubmitAsync(BrokerMessage message, CancellationToken token) =>
            throw new InvalidOperationException("Snapshot mapping must not submit a turn.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
