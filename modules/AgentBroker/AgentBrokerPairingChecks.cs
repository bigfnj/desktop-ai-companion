using AgentBroker.Protocol;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;

namespace DesktopAICompanion.AgentBroker;

public sealed partial class AgentBrokerModule
{
    private static void RunPairingChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        // Group isolation one level down (lane G round 2, case 1664): a throw in one pairing sub-group is that sub-group's own
        // labelled failure (SELFTEST_GROUP_ABORTED) and the other sub-groups still run.
        RunGroup(check, nameof(CheckPairingControlDeadlinesAsync), () => CheckPairingControlDeadlinesAsync(check).GetAwaiter().GetResult());
        RunGroup(check, nameof(RunPaneBrokerChecks), () => RunPaneBrokerChecks(check, dispatcher));
        RunGroup(check, nameof(RunRevokeNoticeChecks), () => RunRevokeNoticeChecks(check, dispatcher));
        RunGroup(check, nameof(RunPaneLayoutChecks), () => RunPaneLayoutChecks(check, dispatcher));
        RunGroup(check, nameof(RunBrokerIdentityChecks), () => RunBrokerIdentityChecks(check, dispatcher));
        RunGroup(check, nameof(CheckConfirmedPairingStatus), () => CheckConfirmedPairingStatus(check, dispatcher));
        RunGroup(check, nameof(RunHandshakeChecks), () => RunHandshakeChecks(check, dispatcher));
        RunGroup(check, nameof(RunPressClockChecks), () => RunPressClockChecks(check, dispatcher));
        RunGroup(check, nameof(CheckPairingObservationsAndList), () => CheckPairingObservationsAndList(check, dispatcher));
        RunGroup(check, nameof(CheckIssuedObservationOrdering), () => CheckIssuedObservationOrdering(check, dispatcher));
        const string privateDiagnostic = "SYNTHETIC_PRIVATE_PAIRING_DIAGNOSTIC";
        foreach (var item in new (Exception Error, string Code)[] {
            (new TaskCanceledException(privateDiagnostic), "pairing_network_timeout"),
            (new HttpRequestException(HttpRequestError.SecureConnectionError, privateDiagnostic), "pairing_tls_failed"),
            (new HttpRequestException(privateDiagnostic, null, HttpStatusCode.Forbidden), "pairing_peer_refused"),
            (new HttpRequestException(privateDiagnostic, null, HttpStatusCode.BadRequest), "pairing_offer_invalid"),
            (new HttpRequestException(privateDiagnostic, new SocketException((int)SocketError.ConnectionRefused)), "pairing_connection_refused"),
            (new HttpRequestException(privateDiagnostic), "pairing_connection_failed"),
            (new UnauthorizedAccessException(privateDiagnostic), "pairing_identity_refused") })
            check(ControlProtocol.FailureCode("pair-request", item.Error) == item.Code &&
                !RequestReceiptBody(new(false, item.Code)).Contains(privateDiagnostic, StringComparison.Ordinal),
                "pairing: worker failure classification has fixed receipt text without private diagnostics");

        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-pairing-ui-synthetic")));
        host.SettingsFor(Id).Set("enabled", "true");
        var peer = new PeerView(Guid.NewGuid(), "Synthetic peer", "https://192.168.1.2:7433/", new string('B', 64));
        var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", "https://192.168.1.1:7433/",
            [], [], [], [], new Dictionary<string, string>(), new string('A', 64));
        var control = new StatusControl { Response = new(false, "pairing_network_timeout") };
        var module = new AgentBrokerModule(control, new StatusSupervisor(view)) { ClientSetup = new(new TestClientCommand()) };
        try
        {
            module.Init(host);
            var pane = host.OptionsPanes.Single();
            Pump(() => pane.Load()["status"].StartsWith("Running", StringComparison.Ordinal), dispatcher);
            int notifications = 0;
            pane.InfoChanged += () => notifications++;
            var invitation = new Dictionary<string, string> { ["manualPeer"] = JsonSerializer.Serialize(peer, ControlProtocol.Json) };
            string result = module.PairInvitationAsync(invitation).GetAwaiter().GetResult();
            string feedback = pane.Load()["pairingStatus"];
            // r5h (S2): the answer is one receipt, the result and a line under Pairing's status line, never in Status.
            static string FirstReceipt(string pairing) => pairing.Split('\n').ElementAtOrDefault(1) ?? "";
            check(result.EndsWith(": the pairing request timed out.", StringComparison.Ordinal) && FirstReceipt(feedback) == result &&
                notifications > 0 && !pane.Load()["status"].Contains(result, StringComparison.Ordinal),
                "pairing: manual timeout is visible in its action and as a receipt in Pairing, never in Status");
            int requests = control.Requests.Count;
            module.ApplyStatus(new(true, true, "running", view));
            module.ApplyStatus(new(true, true, "running", view));
            check(pane.Load()["status"].StartsWith("Running", StringComparison.Ordinal) && pane.Load()["pairingStatus"] == feedback &&
                control.Requests.Count == requests && !feedback.Contains("sharing was enabled", StringComparison.Ordinal),
                "pairing: healthy status polls preserve the failure without retrying or making a trust claim");

            // Re-pointed from the removed discovery card's Allow (PANE-POPUP) to the pane's Request pairing button.
            // The invitation above already left the same failure text, so the request count proves this press sent its own
            // request and got its own failure back (review P-CHK-9).
            module.ApplyStatus(new(true, true, "running", view with { Discovered = [peer] }));
            int beforePress = control.Requests.Count;
            string pressed = PressBrokerAction(pane, RequestPairingLabel, row => row.Group == DiscoveredGroup);
            check(control.Requests.Count == beforePress + 1 &&
                control.Requests.Last() == "pair-request" && FirstReceipt(pane.Load()["pairingStatus"]) == pressed &&
                pressed.EndsWith(": the pairing request timed out.", StringComparison.Ordinal) &&
                host.TrayItems.Single().BuildChildren().Any(item => item.Label == pressed),
                "pairing: a pane Request pairing failure remains visible in its result, Info and the tray");

            control.Response = new(false, "pairing_tls_failed");
            result = module.PairInvitationAsync(invitation).GetAwaiter().GetResult();
            check(result.EndsWith(": the other broker's TLS identity was refused.", StringComparison.Ordinal),
                "pairing: a certificate failure is reported as the refused TLS identity");
            control.Response = new(false, "pairing_in_progress");
            result = module.PairInvitationAsync(invitation).GetAwaiter().GetResult();
            const string Simultaneous = ": both brokers requested pairing at the same time.";
            check(result.EndsWith(Simultaneous, StringComparison.Ordinal) &&
                !result.Contains("could not", StringComparison.Ordinal) && module.snapshot!.Paired.Length == 0,
                "pairing: a simultaneous manual request is reported as such without claiming failure or trust");
            module.ApplyStatus(new(true, true, "running", view with { Discovered = [peer] }));
            beforePress = control.Requests.Count;
            pressed = PressBrokerAction(pane, RequestPairingLabel, row => row.Group == DiscoveredGroup);
            check(control.Requests.Count == beforePress + 1 &&
                FirstReceipt(pane.Load()["pairingStatus"]) == pressed && pressed.EndsWith(Simultaneous, StringComparison.Ordinal),
                "pairing: a simultaneous pane Request pairing reports the same answer as the invitation path");
            control.Response = new(false, privateDiagnostic);
            result = module.PairInvitationAsync(invitation).GetAwaiter().GetResult();
            check(!result.Contains(privateDiagnostic, StringComparison.Ordinal) && !pane.Load()["pairingStatus"].Contains(privateDiagnostic, StringComparison.Ordinal),
                "pairing: unknown worker codes never appear as raw diagnostics");
            control.Response = new(true, "ok", view);
            result = module.PairInvitationAsync(invitation).GetAwaiter().GetResult();
            string[] afterSuccess = pane.Load()["pairingStatus"].Split('\n');
            check(result.EndsWith(": this PC's broker accepted the request; it may have reused an offer already open.", StringComparison.Ordinal) &&
                !pane.Load()["status"].Contains("could not", StringComparison.Ordinal) && afterSuccess.ElementAtOrDefault(1) == result &&
                afterSuccess.Length == 1 + PairingReceiptLimit && module.snapshot!.Paired.Length == 0,
                "pairing: a successful request is its own receipt, newest above the older ones, and claims no trust");

            // A confirmation whose answer never came from this PC's own broker: a receipt that says so, and no automatic retry.
            var lostOffer = new PairingView(Guid.NewGuid(), peer, "01234567 89ABCDEF FEDCBA98 76543210", DateTimeOffset.UtcNow.AddMinutes(5), false);
            module.ApplyStatus(new(true, true, "running", view with { PairingOffers = [lostOffer] }));
            int approvesBefore = control.Requests.Count(operation => operation == "pair-approve");
            control.Failure = new OperationCanceledException(privateDiagnostic);
            string? lost = module.ApproveOfferAsync(lostOffer).GetAwaiter().GetResult();
            control.Failure = null;
            check(lost is not null && lost.StartsWith("Approval for " + BrokerRowName(peer) + ", code " + lostOffer.VerificationCode + ", pressed ", StringComparison.Ordinal) &&
                lost.Contains(", no answer from this PC's broker by ", StringComparison.Ordinal) && !lost.Contains("answered", StringComparison.Ordinal) &&
                FirstReceipt(pane.Load()["pairingStatus"]) == lost && !pane.Load()["pairingStatus"].Contains(privateDiagnostic, StringComparison.Ordinal) &&
                control.Requests.Count(operation => operation == "pair-approve") == approvesBefore + 1,
                "pairing: a lost confirmation outcome is a no-answer receipt and is never retried automatically");
        }
        finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
    }

    private static void CheckIssuedObservationOrdering(Action<bool, string> check, TestDispatcher dispatcher)
    {
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-issued-observations-synthetic")));
        host.SettingsFor(Id).Set("enabled", "true");
        var peer = new PeerView(Guid.NewGuid(), "Old paired peer", "https://192.0.2.20:7433/", new string('B', 64));
        var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", "https://192.0.2.10:7433/",
            [], [], [], [], new Dictionary<string, string>(), new string('A', 64));
        AgentBrokerModule? module = null;
        var supervisor = new ObservationSupervisor(() => Volatile.Read(ref module!.nextObservation));
        var control = new ObservationControl(() => Volatile.Read(ref module!.nextObservation), view);
        module = new AgentBrokerModule(control, supervisor) { ClientSetup = new(new TestClientCommand()) };
        try
        {
            module.Init(host); Pump(() => supervisor.Sequence > 0, dispatcher);
            module.SendAsync(new("status")).GetAwaiter().GetResult();
            check(supervisor.Sequence > 0 && control.Sequence > supervisor.Sequence && module.snapshot!.Paired.Length == 0,
                "pairing observation: real supervisor refresh and control paths allocate distinct ordered requests before either injected call");
            int executed = dispatcher.Executed;
            supervisor.Pending.SetResult(new(true, false, "standby", view with { Paired = [peer] }));
            Pump(() => dispatcher.Executed > executed, dispatcher);
            check(module.snapshot!.Paired.Length == 0 && module.lastAppliedObservation == control.Sequence,
                "pairing observation: an actual delayed supervisor result cannot replace the newer control snapshot on the dispatcher");
        }
        finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
    }

    private sealed class ObservationSupervisor(Func<long> sequence) : IWorkerSupervisor
    {
        internal long Sequence;
        internal TaskCompletionSource<WorkerStatus> Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<WorkerStatus> RefreshAsync(WorkerLaunch launch, CancellationToken token)
        {
            Interlocked.Exchange(ref Sequence, sequence());
            return Pending.Task.WaitAsync(token);
        }
        public Task StopOwnedAsync(string directory, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class ObservationControl(Func<long> sequence, BrokerSnapshot view) : IBrokerControlClient
    {
        internal long Sequence;
        public Task<ControlResponse> SendAsync(string directory, ControlRequest request, CancellationToken token, int? requiredServerPid = null)
        {
            Sequence = sequence();
            return Task.FromResult(new ControlResponse(true, "ok", view));
        }
    }

    private static void CheckPairingObservationsAndList(Action<bool, string> check, TestDispatcher dispatcher)
    {
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-paired-list-synthetic")));
        host.SettingsFor(Id).Set("enabled", "true");
        var peer = new PeerView(Guid.NewGuid(), "Same name", "https://192.0.2.20:7433/", new string('B', 64));
        var other = peer with { BrokerId = Guid.NewGuid(), Endpoint = "https://192.0.2.21:7433/" };
        var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", "https://192.0.2.10:7433/",
            [], [], [], [], new Dictionary<string, string>(), new string('A', 64));
        var supervisor = new TestSupervisor { View = view };
        var control = new StatusControl();
        var module = new AgentBrokerModule(control, supervisor) { ClientSetup = new(new TestClientCommand()) };
        void Apply(BrokerSnapshot updated)
        { supervisor.View = updated; module.ApplyStatus(new(true, false, "standby", updated)); }
        try
        {
            module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
            var pane = host.OptionsPanes.Single();
            var card = pane.Lists!.Single();
            var emptyValues = pane.Load();
            check(emptyValues.TryGetValue("pairingStatus", out string? emptyPairing) &&
                emptyPairing.StartsWith("No paired brokers.", StringComparison.Ordinal),
                "PAIRING_EMPTY_STATE: no saved trust or pairing activity has a clear empty Pairing value");
            var paired = view with { Paired = [peer, other] };
            Apply(paired);
            string shown = pane.Load()["pairingStatus"];
            var brokerRows = card.LoadItems().Where(row => row.Group == PairedGroup).ToArray();
            check(brokerRows.Length == 2 && brokerRows.Any(row => row.Detail == new Uri(peer.Endpoint).Authority) &&
                brokerRows.Any(row => row.Detail == new Uri(other.Endpoint).Authority) &&
                brokerRows.Select(row => row.Label).Distinct(StringComparer.Ordinal).Count() == 2 &&
                shown.Contains("Same name", StringComparison.Ordinal) && shown.Contains("Trust is saved", StringComparison.Ordinal) &&
                shown.Contains("current reachability is not verified", StringComparison.Ordinal),
                "pairing list: identical broker names retain distinct list identities and endpoints while Pairing distinguishes saved trust from reachability");
            Apply(paired with { PeerClocks = [new(Guid.NewGuid(), "observed", 999, 1.1, .2, DateTimeOffset.UtcNow, 1, true),
                new(peer.BrokerId, "observed", 20, 1.1, .2, DateTimeOffset.UtcNow, 1, true)] });
            string withClock = pane.Load()["pairingStatus"];
            check(withClock.Contains("+20.0 s", StringComparison.Ordinal) && !withClock.Contains("+999.0 s", StringComparison.Ordinal) &&
                withClock.Contains("The difference exceeds 5 seconds after uncertainty.", StringComparison.Ordinal),
                "PEER_CLOCK_MATCHED_PANE: the pinned Pairing line shows only the matching paired identity's clock warning");
            Apply(paired with { PeerClocks = [new(peer.BrokerId, "unavailable", null, null, null, null, null, false)] });
            string unavailableClock = pane.Load()["pairingStatus"];
            check(unavailableClock.Contains(BrokerRowName(peer), StringComparison.Ordinal) &&
                unavailableClock.Contains("unavailable", StringComparison.OrdinalIgnoreCase),
                "PEER_CLOCK_MATCHED_PANE: a matching unavailable clock observation remains visible in the pinned Pairing line");
            // Lane 1108-f (N-broker-clock-skew-01, review): two warned peers keep their own offsets and ages, the remedy
            // follows them once with its service advice conditional, and a line with no warning (unavailable above) has none.
            Apply(paired with { PeerClocks = [new(peer.BrokerId, "observed", 20, 1.1, .2, DateTimeOffset.UtcNow, 3, true),
                new(other.BrokerId, "observed", -12, 1.1, .2, DateTimeOffset.UtcNow, 4, true)] });
            string bothWarned = pane.Load()["pairingStatus"];
            static int Occurrences(string text, string part)
            { int count = 0; for (int at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + 1, StringComparison.Ordinal)) count++; return count; }
            int remedyAt = bothWarned.IndexOf("Check both clocks.", StringComparison.Ordinal);
            check(bothWarned.Contains("+20.0 s", StringComparison.Ordinal) && bothWarned.Contains("Observed 3 s ago", StringComparison.Ordinal) &&
                bothWarned.Contains("-12.0 s", StringComparison.Ordinal) && bothWarned.Contains("Observed 4 s ago", StringComparison.Ordinal) &&
                Occurrences(bothWarned, "The difference exceeds 5 seconds after uncertainty.") == 2 &&
                Occurrences(bothWarned, "Check both clocks.") == 1 && Occurrences(bothWarned, "w32tm") == 1 &&
                remedyAt > bothWarned.LastIndexOf("The difference exceeds 5 seconds after uncertainty.", StringComparison.Ordinal) &&
                bothWarned.Contains("On the PC with the wrong time, run w32tm /resync as administrator.", StringComparison.Ordinal) &&
                bothWarned.Contains("If Windows Time is stopped, start it first.", StringComparison.Ordinal) &&
                !bothWarned.Contains("Automatic", StringComparison.Ordinal) && !unavailableClock.Contains("w32tm", StringComparison.Ordinal) &&
                !unavailableClock.Contains("Check both clocks.", StringComparison.Ordinal),
                "PEER_CLOCK_PANE_FIX: the Pairing line gives the clock remedy once, after every warned peer's offset and age, and none without a warning");
            Apply(paired);
            int notifications = 0; pane.InfoChanged += () => notifications++;
            var moved = other with { Endpoint = "https://192.0.2.22:7433/" };
            Apply(view with { Paired = [peer, moved] });
            shown = pane.Load()["pairingStatus"];
            brokerRows = card.LoadItems().Where(row => row.Group == PairedGroup).ToArray();
            check(brokerRows.Any(row => row.Detail == new Uri(moved.Endpoint).Authority) &&
                !brokerRows.Any(row => row.Detail == new Uri(other.Endpoint).Authority),
                "pairing list: a fresh Brokers render shows endpoint-only changes even when trust counts and names are unchanged");
            int before = notifications;
            Apply(view with { Paired = [moved, peer] });
            check(pane.Load()["pairingStatus"] == shown && notifications == before,
                "pairing list: stable ordering avoids list churn for reordered equivalent snapshots");
            var alpha = peer with { Name = "Alpha" };
            var zulu = moved with { Name = "Zulu" };
            Apply(view with { Paired = [zulu, alpha] });
            shown = pane.Load()["pairingStatus"]; before = notifications;
            Apply(view with { Paired = [alpha, zulu] });
            check(pane.Load()["pairingStatus"] == shown && notifications == before &&
                shown.IndexOf("Alpha", StringComparison.Ordinal) < shown.IndexOf("Zulu", StringComparison.Ordinal),
                "pairing list: distinct broker names and the trust summary use the same stable order across equivalent snapshots");
            Apply(view with { Paired = [peer with { Name = "Line\n&Break" }] });
            check(pane.Load()["pairingStatus"].Contains("LineBreak", StringComparison.Ordinal) &&
                !pane.Load()["pairingStatus"].Contains("Line\n&Break", StringComparison.Ordinal),
                "pairing list: broker names are sanitized before display");
            Apply(view with { Paired = Enumerable.Range(0, 35).Select(index => peer with {
                BrokerId = new Guid(index + 1, 0, 0, new byte[8]), Name = "Peer" + index.ToString("D2"),
                Endpoint = "https://192.0.2." + (index + 1) + ":7433/" }).ToArray() });
            shown = pane.Load()["pairingStatus"];
            brokerRows = card.LoadItems().Where(row => row.Group == PairedGroup).ToArray();
            check(brokerRows.Length == 32 && brokerRows.Any(row => row.Label.Contains("Peer31", StringComparison.Ordinal)) &&
                !brokerRows.Any(row => row.Label.Contains("Peer32", StringComparison.Ordinal)) && shown.Contains("Showing 32 of 35", StringComparison.Ordinal),
                "pairing list: the list shows thirty-two actual peers and Pairing states the bounded display when more exist");
            module.ApplyStatus(new(false, false, "worker_unresponsive"));
            check(pane.Load()["pairingStatus"].Contains("unavailable", StringComparison.Ordinal) &&
                !pane.Load()["pairingStatus"].Contains("Peer31", StringComparison.Ordinal),
                "pairing list: Pairing reports unavailable worker state without retaining a misleading live peer list");

            Apply(paired);
            long oldPoll = module.NextObservation();
            control.Response = new(true, "ok", view);
            module.SendAsync(new("peer-revoke", peer.BrokerId)).GetAwaiter().GetResult();
            bool staleRevokePoll = module.ApplyStatus(new(true, false, "standby", paired), oldPoll);
            check(!staleRevokePoll && module.snapshot!.Paired.Length == 0 &&
                card.LoadItems().All(row => row.Group != PairedGroup) && !pane.Load()["pairingStatus"].Contains("Paired with", StringComparison.Ordinal),
                "pairing observation: an older supervisor poll cannot resurrect trust after a newer revoke command snapshot");

            Apply(view);
            long oldEmptyPoll = module.NextObservation();
            control.Response = new(true, "ok", paired);
            module.SendAsync(new("pair-request", Peer: peer)).GetAwaiter().GetResult();
            bool staleEmptyPoll = module.ApplyStatus(new(true, false, "standby", view), oldEmptyPoll);
            check(!staleEmptyPoll && module.snapshot!.Paired.Length == 2 &&
                card.LoadItems().Any(row => row.Group == PairedGroup && row.Detail == new Uri(peer.Endpoint).Authority),
                "pairing observation: an older supervisor poll cannot erase trust confirmed by a newer command snapshot");

            control.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ControlResponse?> lateStatus = module.SendAsync(new("status"));
            Apply(paired);
            control.Pending.SetException(new IOException("SYNTHETIC_PRIVATE_OLD_STATUS_ERROR"));
            Pump(() => lateStatus.IsCompleted, dispatcher); lateStatus.GetAwaiter().GetResult(); control.Pending = null;
            check(module.snapshot?.Paired.Length == 2 && card.LoadItems().Any(row => row.Group == PairedGroup && row.Detail == new Uri(peer.Endpoint).Authority),
                "pairing observation: an older failed status request cannot clear a newer successful peer snapshot");
        }
        finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
    }

    private static void CheckConfirmedPairingStatus(Action<bool, string> check, TestDispatcher dispatcher)
    {
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-confirmed-pairing-synthetic")));
        host.SettingsFor(Id).Set("enabled", "true");
        var peer = new PeerView(Guid.NewGuid(), "Approved peer", "https://192.0.2.20:7433/", new string('B', 64));
        var other = peer with { BrokerId = Guid.NewGuid(), Name = "Unrelated peer", CertificateSha256 = new string('C', 64) };
        var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", "https://192.0.2.10:7433/",
            [], [peer], [], [], new Dictionary<string, string>(), new string('A', 64));
        var control = new StatusControl { Response = new(false, "pairing_network_timeout") };
        var supervisor = new TestSupervisor { View = view };
        var module = new AgentBrokerModule(control, supervisor) { ClientSetup = new(new TestClientCommand()) };
        void Apply(BrokerSnapshot updated)
        {
            supervisor.View = updated;
            module.ApplyStatus(new(true, false, "standby", updated));
        }
        try
        {
            module.Init(host);
            Pump(() => module.snapshot is not null, dispatcher);
            var pane = host.OptionsPanes.Single();
            string shown = pane.Load()["pairingStatus"];
            check(shown.Contains("Paired with Approved peer", StringComparison.Ordinal) &&
                shown.Contains("current reachability is not verified", StringComparison.Ordinal) &&
                !shown.Contains("No pairing attempt", StringComparison.Ordinal) &&
                host.TrayItems.Single().BuildChildren().Any(item => item.Label.StartsWith("Paired with Approved peer", StringComparison.Ordinal)) &&
                host.Asks.Count == 0 && control.Requests.Count == 0,
                "pairing: initial saved trust has durable pane/tray confirmation without a popup or online claim");
            int notifications = 0; pane.InfoChanged += () => notifications++;
            Apply(view); Apply(view);
            check(notifications == 0 && host.Asks.Count == 0 && control.Requests.Count == 0,
                "pairing: identical trusted snapshots do not repeat notifications, questions or commands");
            module.Restart();
            Pump(() => module.snapshot is not null && module.pending.Status != TaskStatus.Created, dispatcher);
            check(pane.Load()["pairingStatus"].Contains("Paired with Approved peer", StringComparison.Ordinal) &&
                host.Asks.Count == 0 && control.Requests.Count == 0,
                "pairing: restart restores saved trust summary without manufacturing a new approval or popup");

            // r5b (design H2): a saved trust never suppresses a result. A request failure stays when a poll lists that broker as
            // paired, a late failure is still that request's answer, and the invitation path reports its own answer.
            var invitation = new Dictionary<string, string> { ["manualPeer"] = JsonSerializer.Serialize(peer, ControlProtocol.Json) };
            Apply(view with { Paired = [] });
            control.Response = new(false, "pairing_tls_failed");
            string? tlsReceipt = module.RequestPairingAsync(peer).GetAwaiter().GetResult();
            bool failedShown = tlsReceipt is not null && tlsReceipt.EndsWith("TLS identity was refused.", StringComparison.Ordinal) &&
                pane.Load()["pairingStatus"].Contains(tlsReceipt, StringComparison.Ordinal);
            Apply(view);
            bool keptAfterPoll = tlsReceipt is not null && pane.Load()["pairingStatus"].Contains(tlsReceipt, StringComparison.Ordinal) &&
                pane.Load()["pairingStatus"].StartsWith("Paired with Approved peer", StringComparison.Ordinal);
            control.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string?> late = module.RequestPairingAsync(other);
            Apply(view with { Paired = [peer, other] });
            control.Pending.SetResult(new(false, "pairing_connection_refused"));
            Pump(() => late.IsCompleted, dispatcher);
            string? lateReceipt = late.GetAwaiter().GetResult(); control.Pending = null;
            bool lateKept = lateReceipt is not null && lateReceipt.StartsWith("Pairing request for " + BrokerRowName(other) + ", pressed ", StringComparison.Ordinal) &&
                lateReceipt.EndsWith("could not reach the other broker's LAN HTTPS port.", StringComparison.Ordinal) &&
                pane.Load()["pairingStatus"].Contains(lateReceipt, StringComparison.Ordinal);
            control.Response = new(false, "pairing_connection_refused");
            string manual = module.PairInvitationAsync(invitation).GetAwaiter().GetResult();
            check(failedShown && keptAfterPoll && lateKept && manual.StartsWith("Pairing request for " + BrokerRowName(peer) + ", pressed ", StringComparison.Ordinal) &&
                manual.EndsWith("could not reach the other broker's LAN HTTPS port.", StringComparison.Ordinal),
                "PAIRING_ERRORS_NOT_SUPPRESSED: a request failure stays when a poll lists that broker as paired, a late failure is still reported, and the invitation path reports its own answer, never the saved trust");
            // The checks below keep a failure of a broker that is never paired, so they hold whatever a saved trust does.
            control.Response = new(false, "pairing_connection_refused");
            string kept = module.RequestPairingAsync(other with { BrokerId = Guid.NewGuid(), CertificateSha256 = new string('F', 64) }).GetAwaiter().GetResult() ?? "(none)";

            var offer = new PairingView(Guid.NewGuid(), peer, "01234567 89ABCDEF FEDCBA98 76543210",
                DateTimeOffset.UtcNow.AddMinutes(5), true, true);
            Apply(view with { Paired = [] });
            control.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ControlResponse?> lateSend = module.SendAsync(new("pair-request", Peer: peer));
            Apply(view);
            control.Pending.SetResult(new(true, "ok", view with { Paired = [], PairingOffers = [offer] }));
            Pump(() => lateSend.IsCompleted, dispatcher);
            lateSend.GetAwaiter().GetResult(); control.Pending = null;
            check(module.PairingDisplayText().Contains("Paired with Approved peer", StringComparison.Ordinal) &&
                module.snapshot!.Paired.Any(paired => paired.BrokerId == peer.BrokerId),
                "pairing: a late successful pre-completion reply cannot replace a newer status with its older pending snapshot");

            Apply(view with { Paired = [], PairingOffers = [offer] });
            Apply(view with { Paired = [] });
            check(!module.PairingDisplayText().Contains("Paired with", StringComparison.Ordinal) && module.PairingDisplayText().Contains(kept, StringComparison.Ordinal),
                "pairing: superseded or disappearing offers alone cannot imply completed trust");
            module.ApplyStatus(new(false, false, "worker_unresponsive"));
            check(!pane.Load()["pairingStatus"].Contains("Paired with", StringComparison.Ordinal) &&
                pane.Load()["pairingStatus"].Contains(kept, StringComparison.Ordinal) && kept.Contains("could not reach", StringComparison.Ordinal),
                "pairing: a missing snapshot does not clear failures or assert stale live trust");
            // r5h: each answer is its own receipt, so one approval's answer leaves every other receipt as it was.
            Apply(view with { PairingOffers = [offer] });
            control.Failure = new OperationCanceledException("SYNTHETIC_PRIVATE_PAIRING_DIAGNOSTIC");
            string lostApproval = module.ApproveOfferAsync(offer).GetAwaiter().GetResult() ?? "(none)";
            control.Failure = null; control.Response = new(true, "ok", view with { PairingOffers = [offer] });
            string otherApproval = module.ApproveOfferAsync(offer with { RequestId = Guid.NewGuid() }).GetAwaiter().GetResult() ?? "(none)";
            check(pane.Load()["pairingStatus"].Contains(lostApproval, StringComparison.Ordinal) && lostApproval.Contains("no answer from this PC's broker", StringComparison.Ordinal) &&
                pane.Load()["pairingStatus"].Contains(otherApproval, StringComparison.Ordinal) && pane.Load()["pairingStatus"].Contains(kept, StringComparison.Ordinal) &&
                !pane.Load()["pairingStatus"].Contains("SYNTHETIC_PRIVATE_PAIRING_DIAGNOSTIC", StringComparison.Ordinal),
                "pairing: an approval's answer about one offer cannot clear another approval's or another identity's failure");

            module.pairingReceipts.Clear();
            Apply(view with { Paired = [], PairingOffers = [offer] });
            control.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lateSend = module.SendAsync(new("pair-approve", offer.RequestId));
            Apply(view);
            Apply(view with { Paired = [] });
            control.Pending.SetResult(new(true, "ok", view));
            Pump(() => lateSend.IsCompleted, dispatcher);
            lateSend.GetAwaiter().GetResult(); control.Pending = null;
            check(module.snapshot!.Paired.Length == 0 && !module.PairingDisplayText().Contains("Paired with", StringComparison.Ordinal),
                "pairing: a delayed successful approval snapshot cannot resurrect trust after a newer revocation poll");

            Apply(view with { Paired = [] });
            control.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lateSend = module.SendAsync(new("pair-request", Peer: peer));
            Apply(view with { Paired = [peer, other] });
            control.Pending.SetResult(new(true, "ok", view));
            Pump(() => lateSend.IsCompleted, dispatcher);
            lateSend.GetAwaiter().GetResult(); control.Pending = null;
            shown = pane.Load()["pairingStatus"];
            check(module.snapshot!.Paired.Length == 2 && shown.Contains("Approved peer", StringComparison.Ordinal) &&
                shown.Contains("Unrelated peer", StringComparison.Ordinal),
                "pairing: an older command snapshot cannot discard another peer confirmed by a newer poll");
        }
        finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
    }

    private static async Task CheckPairingControlDeadlinesAsync(Action<bool, string> check)
    {
        async Task<ControlResponse> Delayed(string operation, TimeSpan delay, CancellationToken caller = default)
        {
            string directory = Path.Combine(Path.GetTempPath(), "agentbroker-pairing-pipe-" + Guid.NewGuid().ToString("N"));
            await using var pipe = ControlPipeSecurity.CreateServer(ControlProtocol.PipeName(directory), 1);
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var serving = Task.Run(async () =>
            {
                await pipe.WaitForConnectionAsync(lifetime.Token).ConfigureAwait(false);
                var one = new byte[1];
                while (await pipe.ReadAsync(one, lifetime.Token).ConfigureAwait(false) == 1 && one[0] != (byte)'\n') { }
                await Task.Delay(delay, lifetime.Token).ConfigureAwait(false);
                byte[] response = JsonSerializer.SerializeToUtf8Bytes(new ControlResponse(false, "pairing_connection_refused"), ControlProtocol.Json);
                await pipe.WriteAsync(response, lifetime.Token).ConfigureAwait(false);
                await pipe.WriteAsync(new byte[] { (byte)'\n' }, lifetime.Token).ConfigureAwait(false);
            });
            try
            {
                return await new BrokerControlClient().SendAsync(directory, new(operation), caller, Environment.ProcessId).ConfigureAwait(false);
            }
            finally
            {
                lifetime.Cancel();
                try { await serving.ConfigureAwait(false); } catch (Exception error) when (error is OperationCanceledException or IOException) { }
            }
        }
        var elapsed = Stopwatch.StartNew();
        var response = await Delayed("pair-request", TimeSpan.FromMilliseconds(3500)).ConfigureAwait(false);
        check(!response.Success && response.Code == "pairing_connection_refused" && elapsed.Elapsed >= TimeSpan.FromSeconds(3),
            "pairing: the real secured pipe client waits beyond the status deadline for a classified pairing result");
        elapsed.Restart();
        bool timedOut = false;
        try { await Delayed("status", TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (OperationCanceledException) { timedOut = true; }
        check(timedOut && elapsed.Elapsed < TimeSpan.FromSeconds(5),
            "pairing: ordinary status retains its short deadline against an unresponsive secured pipe");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        elapsed.Restart();
        bool cancelled = false;
        try { await Delayed("pair-approve", TimeSpan.FromSeconds(5), cancellation.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled && elapsed.Elapsed < TimeSpan.FromSeconds(2),
            "pairing: the longer confirmation deadline still obeys caller cancellation promptly");
        check(ControlProtocol.ServerTimeout("pair-request") > TimeSpan.FromSeconds(20) &&
            ControlProtocol.ClientTimeout("pair-request") > ControlProtocol.ServerTimeout("pair-request"),
            "pairing: two HTTPS budgets fit inside the worker deadline and the outer client deadline");
    }
}
