using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBroker.Core;
using AgentBroker.Protocol;
using AgentBroker.Worker;
using AgentBroker.Worker.Adapters;

internal static class SenderAdmissionChecks
{
    internal static async Task RunAsync(Action<bool, string> check, bool includeRestart = true)
    {
        Identity(check);
        Evidence(check);
        await RefusalDetailsAsync(check);
        SenderImageChecks.Run(check);
        await LocalWindowsCallerAsync(check);
        await MailboxAsync(check);
        await ChannelResponseAsync(check);
        await SubmissionAfterClaimAsync(check);
        foreach (string adapter in new[] { "claude-native", "codex-native" }) await NativeAsync(adapter, check);
        if (includeRestart)
        {
            Reopen(check);
            Interrupted(check);
            StagedLastSlot(check);
            UnavailableEvidence(check);
            LiveEvidenceFailure(check);
            EvidenceLostDuringClaim(check);
            PublicationCleanup(check);
            CleanupBeforeRestart(check);
            InterruptedPeerRevocation(check);
            PeerAdmissionAcrossUpgrade(check);
            HeldPeerMailLifetime(check);
            LegacyNoticeDurability(check);
            RefusalNoticeAfterRestart(check);
            SeparateJournalCompaction(check);
            SenderRollbackChecks.Run(check);
        }
    }

    private static void Identity(Action<bool, string> check)
    {
        var broker = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var source = new SessionAddress(broker, "sender", Guid.NewGuid());
        var destination = new SessionAddress(broker, "recipient", Guid.NewGuid());
        var message = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, source, destination, "Synthetic payload", now, now.AddMinutes(1), 8);
        string expected = SenderAdmission.Fingerprint(broker, message);
        BrokerMessage[] different =
        [
            message with { Id = Guid.NewGuid() }, message with { ConversationId = Guid.NewGuid() }, message with { ReplyTo = Guid.NewGuid() },
            message with { Sender = source with { BrokerId = Guid.NewGuid() } }, message with { Sender = source with { SessionId = "other-sender" } },
            message with { Sender = source with { Incarnation = Guid.NewGuid() } }, message with { Recipient = destination with { BrokerId = Guid.NewGuid() } },
            message with { Recipient = destination with { SessionId = "other-recipient" } }, message with { Recipient = destination with { Incarnation = Guid.NewGuid() } },
            message with { Text = "Different payload" }, message with { CreatedAt = now.AddTicks(1) },
            message with { ExpiresAt = message.ExpiresAt.AddTicks(1) }, message with { RemainingReplies = 7 }
        ];
        string textHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(message.Text)));
        check(different.All(candidate => SenderAdmission.Fingerprint(broker, candidate) != expected) &&
            SenderAdmission.Fingerprint(Guid.NewGuid(), message) != expected &&
            SenderAdmission.Fingerprint(broker, message with { Text = "" }, textHash) == expected &&
            SenderAdmission.Fingerprint(broker, message with { CreatedAt = now.ToOffset(TimeSpan.FromHours(2)) }) == expected,
            "ADMISSION_IDENTITY: a proof binds the broker and all immutable fields, survives text compaction and preserves timestamp equivalence");
    }

    private static async Task LocalWindowsCallerAsync(Action<bool, string> check)
    {
        var classify = AgentBroker.Worker.Adapters.WindowsCodexEnrollmentEvidence.LocalAccountPrincipal;
        using var same = new AgentBroker.ClaudeAdapter.KernelProcessImage(42,
            new ClaudeUpdateTolerantChecks.DiscoveryKernelOperations("synthetic.exe", 100));
        using var different = new AgentBroker.ClaudeAdapter.KernelProcessImage(43,
            new ClaudeUpdateTolerantChecks.DiscoveryKernelOperations("synthetic.exe", 101) { SameAccount = false });
        check(classify(same, true, false) == SenderPrincipal.SameWindowsUser && classify(same, true, true) == SenderPrincipal.StdioOrigin &&
            classify(different, true, false) == SenderPrincipal.Unverified && classify(different, true, true) == SenderPrincipal.Unverified &&
            classify(same, false, false) == SenderPrincipal.Unverified && classify(same, false, true) == SenderPrincipal.Unverified,
            "ADMISSION_LOCAL_ACCOUNT: account ownership and stable OS evidence are required with or without a stdin observation");
        var matches = AgentBroker.Worker.Adapters.WindowsCodexEnrollmentEvidence.MatchesBridgeParent;
        var observed = new AgentBroker.Worker.Adapters.CodexStdinOrigin(42, 100);
        check(matches(true, observed, 42, 100, 101) && matches(true, observed, 42, 100, 100) &&
            matches(false, null, 42, 100, 101) &&
            !matches(true, observed, 43, 100, 101) && !matches(true, observed, 42, 99, 101) &&
            !matches(true, observed, 42, 100, 99) && !matches(true, null, 42, 100, 101) &&
            !matches(false, null, 42, 0, 101) && !matches(false, null, 4, 100, 101) && matches(false, null, 5, 100, 101),
            "ADMISSION_BRIDGE_PARENT: synthetic process observations must agree with the live parent's identity and creation order");
        if (!OperatingSystem.IsWindows()) return;
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (System.Net.IPEndPoint)listener.LocalEndpoint;
        using var caller = new System.Net.Sockets.TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await caller.ConnectAsync(endpoint.Address, endpoint.Port, timeout.Token);
        using var accepted = await listener.AcceptTcpClientAsync(timeout.Token);
        var clientEndpoint = (System.Net.IPEndPoint)accepted.Client.RemoteEndPoint!;
        var request = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        request.Connection.LocalIpAddress = endpoint.Address;
        request.Connection.LocalPort = endpoint.Port;
        request.Connection.RemoteIpAddress = clientEndpoint.Address;
        request.Connection.RemotePort = clientEndpoint.Port;
        // GitHub-hosted Windows runners run as administrators with UAC disabled, so this process can hold an elevated token,
        // and KernelProcessImage refuses an elevated process even for the same account (KernelProcessImage.cs:52). Each token
        // class has its own label, and every run prints which one it had (CodexProvenanceChecks reads the same bit).
        bool elevated = AgentBroker.ClaudeAdapter.KernelProcessImage.IsCurrentProcessElevated();
        Console.WriteLine("ADMISSION_OS_TOKEN: elevated=" + (elevated ? "true" : "false"));
        var verifiedImage = AgentBroker.Worker.Adapters.WindowsCodexEnrollmentEvidence.IdentifyLocalSender(request, _ => true);
        bool socketOwned = AgentBroker.Worker.Adapters.LoopbackConnectionOwner.Resolve(clientEndpoint, endpoint) == Environment.ProcessId;
        if (elevated)
            check(socketOwned && verifiedImage == SenderPrincipal.Unverified,
                "ADMISSION_OS_LOOPBACK_ELEVATED: the owned socket stays unverified for an elevated caller");
        else
            check(socketOwned && verifiedImage == SenderPrincipal.SameWindowsUser,
                "ADMISSION_OS_LOOPBACK: a verified image on this real same-account socket qualifies for automatic delivery");
        var loopback = AgentBroker.Worker.Adapters.WindowsCodexEnrollmentEvidence.IdentifyLocalSender(request);
        var admit = AgentBroker.Worker.Adapters.WindowsCodexEnrollmentEvidence.AdmitDirectClient;
        // The real socket belongs to this test program. The paired observations exercise the publisher
        // decision even on elevated runners, where the OS refuses the test process before image inspection.
        check(socketOwned && loopback == SenderPrincipal.Unverified && admit(same, false, _ => true) && !admit(same, false, _ => false) &&
            !admit(same, true, _ => true) && !admit(different, false, _ => true),
            "ADMISSION_DIRECT_CLIENT: only a verified direct client qualifies and the real test socket stays mailbox-only");
        SenderImageChecks.CheckSocket(request, elevated, check);
        request.Connection.RemotePort = 0;
        check(AgentBroker.Worker.Adapters.WindowsCodexEnrollmentEvidence.IdentifyLocalSender(request) == SenderPrincipal.Unverified,
            "ADMISSION_OS_UNAVAILABLE: missing caller evidence leaves the synthetic request unverified");
    }

    private static async Task RefusalDetailsAsync(Action<bool, string> check)
    {
        await using var fixture = new ToolFixture("local-refusal-details");
        var sender = fixture.Register("Synthetic source").Address;
        var destination = fixture.Native("codex:" + Guid.NewGuid().ToString("D"));
        fixture.Store.Register(destination);
        var cache = CodexEnrollmentPublisherCache.ForSenders(fixture.Clock);
        var key = new CodexEnrollmentPublisherCache.Key(42, 100, "synthetic.exe", 1, 2, 3);
        int calls = 0;
        var request = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        request.Connection.RemoteIpAddress = request.Connection.LocalIpAddress = System.Net.IPAddress.Loopback;
        request.Connection.RemotePort = 50001;
        request.Connection.LocalPort = 50002;
        LocalSenderAssessment Assess(string filename, Func<Action<SenderPublisherCache>, bool> verify)
        {
            var os = new EnrollmentProcesses((_, _) => 42, pid => new(pid,
                new ClaudeUpdateTolerantChecks.DiscoveryKernelOperations(Path.Combine(fixture.Root, filename), 100)), _ => 0, (_, _) => "unverified", () => null);
            return WindowsCodexEnrollmentEvidence.AssessLocalSender(request, os, (_, observe) => verify(observe));
        }
        bool CachedRefusal(Action<SenderPublisherCache> observe)
        {
            bool trusted = cache.Verify(key, () => { calls++; return false; }, out var state);
            observe(state);
            return trusted;
        }

        var cold = Assess("synthetic.exe", CachedRefusal);
        var warm = Assess("synthetic.exe", CachedRefusal);
        var direct = Assess("synthetic.exe", _ => false);
        var bridge = Assess("AgentBroker.Worker.exe", _ => false);
        var uncachedPublisher = Assess("synthetic.exe", observe => { observe(SenderPublisherCache.NotConsulted); return false; });
        var interrupted = Assess("synthetic.exe", observe =>
        {
            observe(SenderPublisherCache.Miss);
            throw new IOException("Synthetic observation unavailable");
        });
        var id = Guid.NewGuid();
        MessageReceipt Send(Guid messageId, LocalSenderAssessment assessment) =>
            fixture.Store.Send(sender, destination.Address, messageId, "Synthetic private body", null, 0, fixture.Store.BrokerId, assessment);
        var first = Send(id, cold);
        var retry = Send(id, warm);
        var cached = Send(Guid.NewGuid(), warm);
        var early = Send(Guid.NewGuid(), direct);
        var bridged = Send(Guid.NewGuid(), bridge);
        var noKey = Send(Guid.NewGuid(), uncachedPublisher);
        var unavailable = Send(Guid.NewGuid(), interrupted);
        var unknown = fixture.NewRequest();
        unknown.Context.Items.Remove(WorkerApplication.AdmissionKey);
        var unresolved = unknown.Tools.Send(sender, destination.Address, Guid.NewGuid(), "Synthetic unresolved body");

        var events = File.ReadLines(Path.Combine(fixture.Root, "store", "broker-events.jsonl"))
            .Select(line => JsonNode.Parse(line)!).Where(line => (string?)line["event"] == "sender_mailbox_only").ToArray();
        bool Has(Guid messageId, string refusal, string state) => events.Count(line =>
            (string?)line["messageId"] == messageId.ToString("D") && (string?)line["reason"] == SenderAdmission.UnverifiedReason &&
            (string?)line["refusalCategory"] == refusal && (string?)line["publisherCache"] == state) == 1;
        if (OperatingSystem.IsWindows())
            check(calls == 1 && events.Length == 7 && Has(id, "publisher_unverified", "miss") &&
                Has(cached.Message.Id, "publisher_unverified", "hit") && Has(early.Message.Id, "direct_unverified", "not_consulted") &&
                Has(bridged.Message.Id, "bridge_unverified", "not_consulted") &&
                Has(noKey.Message.Id, "publisher_unverified", "not_consulted") &&
                Has(unavailable.Message.Id, "publisher_unverified", "miss") &&
                Has(unresolved.Message.Id, "caller_unresolved", "not_consulted"),
                "SENDER_REFUSAL_CACHE_STATE: each original refusal records its coarse route and cache outcome once, including a cache hit");
        check(new[] { first, retry, cached, early, bridged, noKey, unavailable }.All(receipt =>
                !receipt.CanActuate && receipt.Reason == SenderAdmission.UnverifiedReason) &&
            fixture.Store.BeginDelivery() is null && events.All(line => !line.ToJsonString().Contains("Synthetic", StringComparison.OrdinalIgnoreCase)) &&
            !JsonSerializer.Serialize(unresolved).Contains("refusalCategory", StringComparison.OrdinalIgnoreCase) &&
            !JsonSerializer.Serialize(unresolved).Contains("publisherCache", StringComparison.OrdinalIgnoreCase),
            "SENDER_REFUSAL_LOCAL_ONLY: the native destination receives mailbox-only mail and detail stays out of public receipts");
    }

    private static void Evidence(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("admission-proof");
        Guid broker = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var message = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, new(broker, "source", Guid.NewGuid()),
            new(broker, "destination", Guid.NewGuid()), "Synthetic evidence", now, now.AddMinutes(3));
        BrokerStore.AdmissionEvidence Open() => new(scratch.Root, broker, 4, () => now);
        string path = Path.Combine(scratch.Root, BrokerStore.AdmissionEvidence.FileName);
        var first = Open();
        check(first.Failure is null && first.Lookup(message) == SenderPrincipal.Legacy && !File.Exists(path),
            "ADMISSION_PROOF_ABSENT: a missing journal yields no positive evidence and a lookup writes nothing");
        File.WriteAllBytes(path, []);
        var interruptedCreate = Open();
        check(interruptedCreate.Failure is null && interruptedCreate.Lookup(message) == SenderPrincipal.Legacy &&
            interruptedCreate.Confirm(message, SenderPrincipal.SameWindowsUser) && Open().Lookup(message) == SenderPrincipal.SameWindowsUser,
            "ADMISSION_EMPTY_FIRST_WRITE: an empty first journal grants nothing and accepts the first durable proof after restart");
        first = Open();
        check(!first.Confirm(message, SenderPrincipal.Unverified) && first.Confirm(message, SenderPrincipal.SameWindowsUser) &&
            Open().Lookup(message) == SenderPrincipal.SameWindowsUser && Open().Lookup(message with { Text = "other" }) == SenderPrincipal.Legacy &&
            !Open().Confirm(message, SenderPrincipal.BrokerToken), "ADMISSION_PROOF_BOUND: a retained proof recovers only the original immutable record and principal");
        byte[] good = File.ReadAllBytes(path);
        File.WriteAllBytes(path, good[..^1]);
        var torn = Open();
        check(torn.Failure == "sender_evidence_unreadable" && torn.Lookup(message) == SenderPrincipal.Legacy &&
            !torn.Confirm(message, SenderPrincipal.SameWindowsUser) && File.ReadAllBytes(path).SequenceEqual(good[..^1]),
            "ADMISSION_PROOF_TORN: an incomplete journal preserves its bytes and supplies no evidence");
        File.WriteAllBytes(path, good);
        var conflicting = JsonNode.Parse(File.ReadLines(path).Last())!;
        conflicting["Principal"] = (int)SenderPrincipal.BrokerToken;
        File.AppendAllText(path, conflicting.ToJsonString() + "\n");
        var ambiguous = Open();
        check(ambiguous.Failure == "sender_evidence_unreadable" && ambiguous.Lookup(message) == SenderPrincipal.Legacy,
            "ADMISSION_PROOF_CONFLICT: contradictory live records supply no positive evidence");
        File.WriteAllBytes(path, good);
        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var unreadable = Open();
        check(unreadable.Failure == "sender_evidence_unreadable" && unreadable.Lookup(message) == SenderPrincipal.Legacy,
            "ADMISSION_PROOF_UNREADABLE: an unavailable journal cannot grant any sender permission");
    }

    private static async Task MailboxAsync(Action<bool, string> check)
    {
        await using var fixture = new ToolFixture("admission-mailbox");
        var sender = fixture.Register("Synthetic sender").Address;
        var channel = fixture.Register("Synthetic inbox").Address;
        var unknown = fixture.NewRequest();
        unknown.Context.Items.Remove(WorkerApplication.AdmissionKey);
        var ids = Enumerable.Range(0, 17).Select(i => unknown.Tools.Send(sender, channel, Guid.NewGuid(), $"Synthetic mailbox {i}").Message.Id).ToArray();
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        var trusted = fixture.Tools.Send(sender, channel, Guid.NewGuid(), "Synthetic verified mail");
        var pulled = fixture.Store.ReadPendingInbox(channel);
        var secondPage = fixture.Store.ReadPendingInbox(channel, pulled.NextCursor);
        var wait = await fixture.Tools.WaitForMessages(channel, default, 0, 1);
        check(wait.Count == 1 && wait[0].Message.Id == trusted.Message.Id && pulled.Entries.All(r => ids.Contains(r.Receipt.Message.Id)) &&
            pulled.Entries.Count == 16 && secondPage.Entries.Count == 2 &&
            fixture.Store.ReadWaitingMail().Sessions.Single(s => s.Session == channel).PendingCount == 18,
            "ADMISSION_CHANNEL_PAGE: seventeen restricted records remain in the explicit inbox and pane count without filling the channel wait page");
        var retry = fixture.Tools.Send(sender, channel, ids[0], "Synthetic mailbox 0");
        check(retry.Principal == SenderPrincipal.Unverified && retry.Reason == SenderAdmission.UnverifiedReason &&
            !JsonSerializer.Serialize(retry).Contains("Principal", StringComparison.Ordinal),
            "ADMISSION_STABLE_RETRY: a later verified send cannot upgrade the first admission or expose its evidence on the wire");
        var lines = File.ReadLines(Path.Combine(fixture.Root, "store", "broker-events.jsonl")).Select(line => JsonNode.Parse(line)!).ToArray();
        check(lines.Count(line => (string?)line["event"] == "sender_mailbox_only" &&
            (string?)line["reason"] == SenderAdmission.UnverifiedReason) == 17 && lines.All(line => !line.ToJsonString().Contains("Synthetic mailbox")),
            "ADMISSION_EVENT: each restricted admission writes one payload-free reason and retry writes none");
        var legacy = new BrokerSnapshot(fixture.Store.BrokerId, "Fixture", "", null, [], [], [],
            [new(channel.SessionId, channel.Incarnation, "Inbox", "mcp", "Idle", true, true, false, false),
             new(sender.SessionId, sender.Incarnation, "Sender", "mcp", "Idle", true, true, false, false)], new Dictionary<string, string>());
        check(ChannelGate.Decide(retry, channel, legacy).Decision == ChannelDecision.Defer &&
            ChannelGate.Decide(trusted, channel, legacy).Decision == ChannelDecision.Emit,
            "ADMISSION_CHANNEL_GATE: restricted mail stays pending while verified mail can reach the synthetic channel");
        foreach (string reason in new[] { SenderAdmission.PairedMailboxReason, SenderAdmission.PeerSupportRequired })
            check(ChannelGate.Decide(trusted with { Reason = reason }, channel, legacy) == (ChannelDecision.Defer, reason),
                "ADMISSION_CHANNEL_PAIRED_HOLD: the bridge defers a paired mailbox receipt with its original reason");
        var restrictedReply = unknown.Tools.ReplyToMessage(trusted.Message.Id, Guid.NewGuid(), "Synthetic restricted reply");
        check(!restrictedReply.CanActuate && fixture.Store.FindReceipt(trusted.Message.Id)?.Status == MessageStatus.Accepted &&
            File.ReadLines(Path.Combine(fixture.Root, "store", "broker-events.jsonl")).Select(line => JsonNode.Parse(line)!).Any(line =>
                (string?)line["event"] == "reply_settle_skipped_restricted" && (string?)line["messageId"] == restrictedReply.Message.Id.ToString("D")),
            "ADMISSION_RESTRICTED_REPLY: a restricted reply leaves the verified parent pending and records the skipped settlement");
        var protectedReply = fixture.Tools.ReplyToMessage(ids[0], Guid.NewGuid(), "Synthetic verified reply to protected mail");
        var ordinaryToSender = fixture.Tools.Send(channel, sender, Guid.NewGuid(), "Synthetic eligible control");
        check(ChannelGate.Decide(ordinaryToSender, sender, legacy).Decision == ChannelDecision.Emit &&
            protectedReply.Principal == SenderPrincipal.SameWindowsUser && !protectedReply.CanActuate &&
            protectedReply.Reason == SenderAdmission.ConversationReason && fixture.Store.FindReceipt(ids[0]) is { Status: MessageStatus.Delivered } &&
            ChannelGate.Decide(protectedReply, sender, legacy).Decision == ChannelDecision.Defer,
            "ADMISSION_PROTECTED_PARENT: a verified reply stays mailbox-only and settles its protected local parent");
        unknown.Tools.AcknowledgeMessage(ordinaryToSender.Message.Id, sender, MessageStatus.Refused);
        var refusalNotice = fixture.Store.FindReceipt(BrokerStore.NoticeId(ordinaryToSender.Message.Id));
        check(refusalNotice is { Principal: SenderPrincipal.Unverified, InPrivateMailbox: false, CanActuate: false } &&
            ChannelGate.Decide(refusalNotice, channel, legacy).Decision == ChannelDecision.Defer,
            "ADMISSION_WEAK_REFUSAL: an unverified recipient acknowledgement yields an ordinary notice eligible only for a manual read");
    }

    private static async Task ChannelResponseAsync(Action<bool, string> check)
    {
        static HttpResponseMessage Response() => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"result":{"content":[{"type":"text","text":"[]"}]}}""")
        };
        using var response = Response();
        bool refused = false;
        try { await ChannelBrokerClient.ReadResponseAsync<MessageReceipt[]>("wait_for_messages", response, default); }
        catch (ChannelBrokerException e) when (e.Code == "verified_channel_wait_unavailable") { refused = true; }
        using var supported = Response();
        supported.Headers.Add(WorkerApplication.ChannelAdmissionHeader, "1");
        var verified = await ChannelBrokerClient.ReadResponseAsync<MessageReceipt[]>("wait_for_messages", supported, default);
        check(refused && verified is { Length: 0 },
            "ADMISSION_CHANNEL_RESPONSE: the same valid synthetic wait response is accepted only with the worker's verified-wait header");
    }

    private static async Task SubmissionAfterClaimAsync(Action<bool, string> check)
    {
        var adapter = new Sink("synthetic-local");
        await using var fixture = new ToolFixture("sender-presubmit", clock: TimeProvider.System, adapters: [adapter]);
        var sender = fixture.Register("Synthetic sender");
        var target = (await adapter.DiscoverAsync(fixture.Store.BrokerId, default)).Single();
        fixture.Store.Register(target);
        var sent = fixture.Tools.Send(sender.Address, target.Address, Guid.NewGuid(), "Synthetic presubmit");
        var claim = fixture.Store.BeginDeliveryClaim() ?? throw new InvalidOperationException("Expected a fresh claim for the synthetic adapter.");
        string journal = Path.Combine(fixture.Root, "store", BrokerStore.AdmissionEvidence.FileName);
        using (var held = new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.None))
            await fixture.Runtime.DeliverAsync(claim, default);
        check(adapter.Received.IsEmpty && fixture.Store.FindReceipt(sent.Message.Id) is { Status: MessageStatus.Accepted, Attempts: 0 },
            "ADMISSION_RUNTIME_PRESUBMIT: a real claimed delivery whose evidence became unavailable never reached its synthetic adapter");
    }

    private static async Task NativeAsync(string adapterId, Action<bool, string> check)
    {
        var target = new Sink(adapterId);
        await using var fixture = new ToolFixture("admission-dispatch", clock: TimeProvider.System, adapters: [target]);
        var store = fixture.Store;
        var sender = fixture.Register("Synthetic sender").Address;
        var recipient = (await target.DiscoverAsync(store.BrokerId, default)).Single();
        store.Register(recipient);
        var peer = Guid.NewGuid();
        store.AuthorizePeer(new(peer, "Synthetic paired broker", "https://192.0.2.3/", new string('A', 64), DateTimeOffset.UtcNow));
        var restricted = store.Send(sender, recipient.Address, Guid.NewGuid(), "Synthetic restricted mail", null, 0,
            store.BrokerId, SenderPrincipal.Unverified);
        var trusted = store.Send(sender, recipient.Address, Guid.NewGuid(), "Synthetic trusted mail", null, 0,
            store.BrokerId, SenderPrincipal.SameWindowsUser);
        var paired = store.Accept(trusted.Message with { Id = Guid.NewGuid(), Sender = new(peer, "peer", Guid.NewGuid()) },
            peer, SenderPrincipal.PairedBroker);
        using var stop = new CancellationTokenSource();
        fixture.Runtime.Start(stop.Token);
        try
        {
            await target.TwoArrivals.Task.WaitAsync(TimeSpan.FromSeconds(10));
            check(target.Received.Keys.ToHashSet().SetEquals([trusted.Message.Id, paired.Message.Id]) &&
                store.FindReceipt(restricted.Message.Id) is { Status: MessageStatus.Accepted, Attempts: 0, Reason: SenderAdmission.UnverifiedReason } &&
                store.ReadPendingInbox(recipient.Address).Entries.Any(item => item.Receipt.Message.Id == restricted.Message.Id),
                "ADMISSION_NATIVE_" + adapterId + ": the real dispatch loop delivers only verified and paired admissions to the synthetic adapter");
        }
        finally { stop.Cancel(); }
    }

    private static void Interrupted(Action<bool, string> check)
    {
        foreach (string cut in new[] { "admission-staged", "admission-confirmed", "admission-published" })
        {
            using var scratch = OwnedScratch.Create("sender-crash");
            string directory = Path.Combine(scratch.Root, "store");
            Guid id = Guid.NewGuid();
            BrokerSession sender, target;
            using (var store = new BrokerStore(directory))
            {
                (sender, target) = RegisterPair(store);
                store.CommitStageProbe = stage => { if (stage == cut) throw new IOException("Synthetic write interruption"); };
                bool interrupted = false;
                try { store.Send(sender.Address, target.Address, id, "Interrupted admission", null, 0, store.BrokerId, SenderPrincipal.SameWindowsUser); }
                catch (IOException error) when (error.Message == "Synthetic write interruption") { interrupted = true; }
                var publicState = JsonNode.Parse(File.ReadAllBytes(Path.Combine(directory, "broker-state.json")))!;
                bool publicRecord = publicState["Messages"]!.AsArray().Any(r => (Guid?)r!["Message"]!["Id"] == id);
                check(interrupted && publicRecord == (cut == "admission-published") &&
                    File.Exists(Path.Combine(directory, BrokerStore.AdmissionEvidence.FileName)) == (cut != "admission-staged"),
                    "ADMISSION_CUT_" + cut + ": the legacy snapshot never precedes durable verification");
            }
            using (var recovered = new BrokerStore(directory))
            {
                recovered.Register(sender); recovered.Register(target);
                var original = recovered.FindReceipt(id);
                var wrongPrincipal = recovered.Send(sender.Address, target.Address, id, "Interrupted admission", null, 0,
                    recovered.BrokerId, SenderPrincipal.BrokerToken);
                bool collision = false;
                try { recovered.Send(sender.Address, target.Address, id, "Different admission", null, 0, recovered.BrokerId, SenderPrincipal.SameWindowsUser); }
                catch (BrokerException failure) when (failure.Code == "message_id_collision") { collision = true; }
                bool publicDuplicate = cut == "admission-published";
                string expectedReason = publicDuplicate ? SenderAdmission.LegacyReason : SenderAdmission.IncompleteReason;
                check(original is { CanActuate: false } && original.Reason == expectedReason && !wrongPrincipal.CanActuate && collision &&
                    recovered.BeginDelivery() is null && recovered.AcceptedForDelivery(target.Address, 1).Count == 0 &&
                    recovered.ReadPendingInbox(target.Address).Entries.Single().Receipt.Message.Id == id,
                    "ADMISSION_RECOVER_" + cut + ": interrupted mail is readable and remains ineligible across mismatched retries");
                var completed = recovered.Send(sender.Address, target.Address, id, "Interrupted admission", null, 0,
                    recovered.BrokerId, SenderPrincipal.SameWindowsUser);
                var claimed = recovered.BeginDelivery();
                bool expected = publicDuplicate ? !completed.CanActuate && claimed is null : completed.CanActuate && claimed?.Message.Id == id;
                check(expected && !File.Exists(Path.Combine(directory, "broker-publishing.json")),
                    "ADMISSION_RETRY_" + cut + ": only exclusively private staging can finish publication on an exact retry");
            }
        }
    }

    private static (BrokerSession Sender, BrokerSession Target) RegisterPair(BrokerStore store)
    {
        BrokerSession Register(string id)
        {
            var session = new BrokerSession(new(store.BrokerId, id, Guid.NewGuid()), id, "synthetic",
                SessionCapabilities.Receive | SessionCapabilities.WakeIdle | SessionCapabilities.Reply, SessionActivity.Idle,
                DateTimeOffset.UtcNow.AddMinutes(1));
            store.Register(session);
            return session;
        }
        return (Register("fixture-sender"), Register("fixture-target"));
    }

    private static void StagedLastSlot(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-last-slot");
        string folder = Path.Combine(scratch.Root, "store");
        var limits = new BrokerLimits(MaximumMessages: 1);
        Guid parent = Guid.NewGuid(), reply = Guid.NewGuid();
        BrokerSession sender, target;
        using (var first = new BrokerStore(folder, limits))
        {
            (sender, target) = RegisterPair(first);
            first.Send(sender.Address, target.Address, parent, "One text slot", null, 0, first.BrokerId, SenderPrincipal.SameWindowsUser);
            first.CommitStageProbe = name => { if (name == "admission-staged") throw new IOException("Synthetic last-slot interruption"); };
            try { first.AcceptReply(parent, reply, "Reply funding a slot", first.BrokerId, SenderPrincipal.SameWindowsUser); }
            catch (IOException error) when (error.Message == "Synthetic last-slot interruption") { }
        }
        using var recovered = new BrokerStore(folder, limits);
        recovered.Register(sender); recovered.Register(target);
        bool atLimit = false;
        try { recovered.Send(sender.Address, target.Address, Guid.NewGuid(), "Over combined bound", null, 0, recovered.BrokerId, SenderPrincipal.BrokerToken); }
        catch (BrokerException error) when (error.Code == "message_limit") { atLimit = true; }
        check(atLimit && recovered.FindReceipt(parent)?.Status == MessageStatus.Accepted &&
            recovered.FindReceipt(reply) is { CanActuate: false, Reason: SenderAdmission.IncompleteReason } &&
            recovered.SenderVerificationDiagnostic?.Contains("message_limit", StringComparison.Ordinal) == true,
            "ADMISSION_STAGED_LAST_SLOT: interrupted reply and its still-pending parent stay readable and consume combined capacity");
        var completed = recovered.AcceptReply(parent, reply, "Reply funding a slot", recovered.BrokerId, SenderPrincipal.SameWindowsUser);
        check(completed.CanActuate && recovered.FindReceipt(parent) is { Status: MessageStatus.Delivered, Reason: "reply_receipt" } &&
            recovered.SenderVerificationDiagnostic is null, "ADMISSION_STAGED_SLOT_RETRY: matching retry settles the parent atomically and restores capacity");
    }

    private static void UnavailableEvidence(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-unavailable-journal");
        string folder = Path.Combine(scratch.Root, "store");
        Guid original = Guid.NewGuid(), incoming = Guid.NewGuid();
        BrokerSession sender, target;
        using (var first = new BrokerStore(folder))
        {
            (sender, target) = RegisterPair(first);
            first.Send(sender.Address, target.Address, original, "Known original", null, 0, first.BrokerId, SenderPrincipal.BrokerToken);
        }
        string evidence = Path.Combine(folder, BrokerStore.AdmissionEvidence.FileName);
        using (var held = new FileStream(evidence, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var blocked = new BrokerStore(folder))
        {
            blocked.Register(sender); blocked.Register(target);
            var local = blocked.Send(sender.Address, target.Address, incoming, "Read during outage", null, 0, blocked.BrokerId, SenderPrincipal.SameWindowsUser);
            check(blocked.SenderVerificationDiagnostic?.Contains("sender_evidence_unreadable", StringComparison.Ordinal) == true &&
                blocked.FindReceipt(original)?.Reason == SenderAdmission.EvidenceReason && local.Reason == SenderAdmission.EvidenceReason &&
                !local.CanActuate && blocked.BeginDelivery() is null && blocked.AcceptedForDelivery(target.Address, 16).Count == 0 &&
                blocked.ReadPendingInbox(target.Address).Entries.Count == 2 && !File.ReadAllText(Path.Combine(folder, "broker-state.json")).Contains("Read during outage"),
                "ADMISSION_EVIDENCE_OUTAGE: ordinary and newly received mail remain readable with named reasons, status and all automatic selections disabled");
            blocked.RecordRecipientReceipt(incoming, target.Address, blocked.BrokerId, MessageStatus.Refused);
            var notice = blocked.FindReceipt(BrokerStore.NoticeId(incoming));
            check(notice is { CanActuate: false, InPrivateMailbox: true } && !File.Exists(Path.Combine(folder, "broker-tombstones.jsonl")),
                "ADMISSION_OUTAGE_NOTICE: manual refusal privately compacts the incomplete record and privately admits its notice");
        }
        using var restored = new BrokerStore(folder);
        restored.Register(sender); restored.Register(target);
        check(restored.FindReceipt(incoming) is { Status: MessageStatus.Refused, CanActuate: false, Message.Text.Length: 0 } &&
            restored.FindReceipt(BrokerStore.NoticeId(incoming)) is { CanActuate: false } &&
            restored.BeginDelivery()?.Message.Id == original, "ADMISSION_OUTAGE_REOPEN: recovered evidence restores only the original eligible mail");
    }

    private static void LiveEvidenceFailure(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-evidence-live");
        string directory = Path.Combine(scratch.Root, "store");
        using var store = new BrokerStore(directory);
        var (sender, target) = RegisterPair(store);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        foreach (var id in new[] { first, second })
            store.Send(sender.Address, target.Address, id, "Live verified fixture", null, 0, store.BrokerId, SenderPrincipal.SameWindowsUser);
        var claim = store.BeginDeliveryClaim() ?? throw new InvalidOperationException("Expected an eligible synthetic claim.");
        using var block = new FileStream(Path.Combine(directory, BrokerStore.AdmissionEvidence.FileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        bool acted = false;
        check(!store.CanStartSubmission(claim) && !store.RunIfClaimCurrent(claim, () => acted = true) && !acted &&
            store.AcceptedForDelivery(target.Address, 16).Count == 0 && store.BeginDelivery() is null &&
            store.FindReceipt(second)?.Reason == SenderAdmission.EvidenceReason &&
            store.ReadPendingInbox(target.Address).Entries.Count == 2, "ADMISSION_LIVE_EVIDENCE: a live file outage stops pending claims and channel selection while both messages remain readable");
        block.Dispose();
        check(store.AcceptedForDelivery(target.Address, 16).SingleOrDefault()?.Message.Id == second &&
            store.SenderVerificationDiagnostic is null,
            "ADMISSION_LIVE_EVIDENCE_RECOVER: ending the sharing denial restores the same verified receipts without a worker restart");
        string journal = Path.Combine(directory, BrokerStore.AdmissionEvidence.FileName);
        Guid staged = Guid.NewGuid();
        using (var unavailable = new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var interrupted = store.Send(sender.Address, target.Address, staged, "Retry after sharing", null, 0, store.BrokerId, SenderPrincipal.BrokerToken);
            if (!interrupted.IncompletePublication) throw new InvalidOperationException("Expected an incomplete synthetic publication.");
        }
        check(store.Send(sender.Address, target.Address, staged, "Retry after sharing", null, 0, store.BrokerId, SenderPrincipal.BrokerToken).CanActuate,
            "ADMISSION_RETRY_AFTER_SHARING: a matching retry rechecks recovered evidence without an intervening status or inbox read");
        var stamp = File.GetLastWriteTimeUtc(journal);
        long originalLength = new FileInfo(journal).Length;
        using (var unavailable = new FileStream(journal, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (store.AcceptedForDelivery(target.Address, 16).Count != 0) throw new InvalidOperationException("Expected the synthetic read denial.");
            unavailable.Position = unavailable.Length - 1;
            unavailable.WriteByte((byte)' ');
        }
        File.SetLastWriteTimeUtc(journal, stamp);
        check(store.AcceptedForDelivery(target.Address, 16).Count == 0 && store.FindReceipt(second)?.Reason == SenderAdmission.EvidenceReason &&
            store.SenderVerificationDiagnostic?.Contains("sender_evidence_changed", StringComparison.Ordinal) == true &&
            new FileInfo(journal).Length == originalLength,
            "ADMISSION_LIVE_DAMAGED_JOURNAL: a missing record terminator keeps delivery paused even with the old size and timestamp");
    }

    private static void EvidenceLostDuringClaim(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-evidence-during-claim");
        string directory = Path.Combine(scratch.Root, "store");
        using var store = new BrokerStore(directory);
        var (sender, target) = RegisterPair(store);
        Guid id = Guid.NewGuid();
        store.Send(sender.Address, target.Address, id, "Synthetic queued mail", null, 0, store.BrokerId, SenderPrincipal.SameWindowsUser);
        FileStream? held = null;
        try
        {
            store.CommitStageProbe = stage =>
            {
                if (stage == "snapshot-write")
                    held ??= new FileStream(Path.Combine(directory, BrokerStore.AdmissionEvidence.FileName), FileMode.Open, FileAccess.Read, FileShare.None);
            };
            check(store.BeginDeliveryClaim() is null && held is not null &&
                store.FindReceipt(id) is { Status: MessageStatus.Accepted, Attempts: 0 },
                "ADMISSION_CLAIM_NOT_SUBMITTED: loss of evidence during publication releases the unreturned claim to its inbox");
        }
        finally { store.CommitStageProbe = null; held?.Dispose(); }
        check(store.BeginDeliveryClaim()?.Message.Id == id,
            "ADMISSION_CLAIM_AVAILABLE_AGAIN: the same eligible message can be claimed once evidence returns");
    }

    private static void PublicationCleanup(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-publication-cleanup");
        string directory = Path.Combine(scratch.Root, "store");
        string staged = Path.Combine(directory, "broker-publishing.json");
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        using (var store = new BrokerStore(directory))
        {
            var (sender, target) = RegisterPair(store);
            FileStream? held = null;
            try
            {
                store.CommitStageProbe = stage =>
                {
                    if (stage == "admission-confirmed") held ??= new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read);
                };
                var saved = store.Send(sender.Address, target.Address, first, "Synthetic first", null, 0, store.BrokerId, SenderPrincipal.BrokerToken);
                bool refused = false;
                try { store.Send(sender.Address, target.Address, second, "Synthetic second", null, 0, store.BrokerId, SenderPrincipal.BrokerToken); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { refused = true; }
                check(saved.CanActuate && refused && store.FindReceipt(first) is { CanActuate: true } && store.FindReceipt(second) is null &&
                    store.SenderVerificationDiagnostic?.Contains("broker-publishing.json", StringComparison.Ordinal) == true,
                    "ADMISSION_CLEANUP_BUSY: a locked staging file keeps a completed publication readable and delays the next verified admission");
            }
            finally { store.CommitStageProbe = null; held?.Dispose(); }
            store.Send(sender.Address, target.Address, second, "Synthetic second", null, 0, store.BrokerId, SenderPrincipal.BrokerToken);
        }
        using var reopened = new BrokerStore(directory);
        check(!File.Exists(staged) && reopened.FindReceipt(first) is { CanActuate: true } && reopened.FindReceipt(second) is { CanActuate: true },
            "ADMISSION_CLEANUP_RETIRED: the next admission retires the staging file and both verified messages survive a restart");
    }

    private static void CleanupBeforeRestart(Action<bool, string> check)
    {
        foreach (bool commitFirst in new[] { true, false })
        {
            using var scratch = OwnedScratch.Create("sender-cleanup-reopen");
            string folder = Path.Combine(scratch.Root, "store");
            string staged = Path.Combine(folder, "broker-publishing.json");
            Guid id = Guid.NewGuid();
            using (var store = new BrokerStore(folder))
            {
                var (sender, target) = RegisterPair(store);
                FileStream? lockFile = null;
                try
                {
                    store.CommitStageProbe = stage =>
                    {
                        if (stage == "admission-confirmed") lockFile ??= File.Open(staged, FileMode.Open, FileAccess.Read, FileShare.Read);
                    };
                    store.Send(sender.Address, target.Address, id, "Already published", null, 0, store.BrokerId, SenderPrincipal.BrokerToken);
                    if (!File.Exists(staged) || lockFile is null) throw new InvalidOperationException("Fixture did not retain staging.");
                }
                finally { store.CommitStageProbe = null; lockFile?.Dispose(); }
                if (commitFirst)
                {
                    store.Send(sender.Address, target.Address, Guid.NewGuid(), "Manual mail", null, 0, store.BrokerId, SenderPrincipal.Unverified);
                    check(!File.Exists(staged), "ADMISSION_CLEANUP_COMMIT: an unrelated commit retires leftover completed staging");
                }
            }
            using var reopened = new BrokerStore(folder);
            check(!File.Exists(staged) && reopened.FindReceipt(id) is { CanActuate: true } &&
                reopened.SenderVerificationDiagnostic is null,
                "ADMISSION_CLEANUP_REOPEN: a clean stop keeps published mail verified even without another verified admission");
        }
    }

    private static void SeparateJournalCompaction(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-journal-compaction");
        string directory = Path.Combine(scratch.Root, "store");
        string journal = Path.Combine(directory, "broker-tombstones.jsonl");
        Guid future = Guid.NewGuid();
        BrokerSession sender, target;
        using (var first = new BrokerStore(directory))
        {
            (sender, target) = RegisterPair(first);
            foreach (var principal in new[] { SenderPrincipal.SameWindowsUser, SenderPrincipal.Unverified, SenderPrincipal.Unverified })
            {
                var id = Guid.NewGuid();
                first.Send(sender.Address, target.Address, id, "Synthetic acknowledged mail", null, 0, first.BrokerId, principal);
                first.RecordRecipientReceipt(id, target.Address, first.BrokerId, MessageStatus.Delivered);
            }
            first.Send(sender.Address, target.Address, future, "Synthetic pending mail", null, 0, first.BrokerId, SenderPrincipal.SameWindowsUser);
        }
        // One public history row plus 4,099 duplicate lines, as can survive repeated interrupted settlements.
        // After the next public settlement the journal has 4,101 rows for two live public records.
        var original = File.ReadAllLines(journal);
        if (original.Length != 2) throw new InvalidOperationException("Expected one ordinary acknowledgement after the header.");
        File.AppendAllLines(journal, Enumerable.Repeat(original[1], 4099));
        using (var reopened = new BrokerStore(directory))
        {
            reopened.Register(sender); reopened.Register(target);
            reopened.RecordRecipientReceipt(future, target.Address, reopened.BrokerId, MessageStatus.Delivered);
            check(File.ReadAllLines(journal).Length == 3 && reopened.Messages(sender.Address).Count(r => r.Status == MessageStatus.Delivered) == 4,
                "ADMISSION_JOURNAL_COMPACTION: two private acknowledgements stay readable and do not delay compacting two ordinary history records");
        }
    }

    private static void InterruptedPeerRevocation(Action<bool, string> check)
    {
        CheckInterruptedRevocation(check, denyReplacement: true);
        CheckInterruptedRevocation(check, denyReplacement: false);
    }

    private static void CheckInterruptedRevocation(Action<bool, string> check, bool denyReplacement)
    {
        using var scratch = OwnedScratch.Create("sender-revoke-paired");
        string directory = Path.Combine(scratch.Root, "store");
        Guid peer = Guid.NewGuid(), id = Guid.NewGuid(), unaffected = Guid.NewGuid();
        BrokerSession sender, target;
        using (var store = new BrokerStore(directory))
        {
            (sender, target) = RegisterPair(store);
            store.AuthorizePeer(new(peer, "Fixture peer", "https://192.0.2.3/", new string('B', 64), DateTimeOffset.UtcNow));
            var eligible = store.Send(sender.Address, target.Address, unaffected, "Independent fixture", null, 0, store.BrokerId, SenderPrincipal.BrokerToken);
            store.CommitStageProbe = stage => { if (stage == "admission-staged") throw new IOException("Synthetic peer publication cut"); };
            try { store.Accept(eligible.Message with { Id = id, Sender = new(peer, "peer", Guid.NewGuid()) }, peer, SenderPrincipal.PairedBroker); }
            catch (IOException error) when (error.Message == "Synthetic peer publication cut") { }
        }
        using (var store = new BrokerStore(directory))
        {
            bool cut = false, reopen = false;
            if (store.FindReceipt(id) is not { InPrivateMailbox: true, Status: MessageStatus.Accepted }) throw new InvalidOperationException("Missing private peer fixture.");
            string mailbox = Path.Combine(directory, "broker-private-mail.json");
            var before = File.ReadAllBytes(mailbox);
            using (var held = denyReplacement ? File.Open(mailbox, FileMode.Open, FileAccess.Read, FileShare.Read) :
                new FileStream(Path.Combine(directory, "broker-private-mail.json.next"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                try { store.RevokePeer(peer); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { cut = true; }
            }
            try { store.FindReceipt(unaffected); }
            catch (IOException error) when (error.Message.Contains("Reopen", StringComparison.Ordinal)) { reopen = true; }
            check(cut && reopen && File.ReadAllBytes(mailbox).SequenceEqual(before), denyReplacement
                ? "PRIVATE_FILE_MIXED_REOPEN: publishing a peer removal requires recovery even when its private file is proven intact"
                : "ADMISSION_REOPEN_REQUIRED: an interrupted private write after publishing the peer removal forces a reopen before further reads");
        }
        using var recovered = new BrokerStore(directory);
        check(recovered.Peers().Count == 0 && recovered.FindReceipt(id) is { Status: MessageStatus.Refused, Reason: "peer_revoked" } &&
            recovered.FindReceipt(unaffected) is { Status: MessageStatus.Accepted, CanActuate: true },
            denyReplacement ? "PRIVATE_FILE_MIXED_RECOVERY: reopening finishes a published peer removal after a denied private replacement"
                : "ADMISSION_REVOKE_RECOVERY: reopening completes a private peer refusal and preserves an unrelated local message");
    }

    private static void PeerAdmissionAcrossUpgrade(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-peer-upgrade");
        string seed = Path.Combine(scratch.Root, "seed");
        string directory = Directory.CreateDirectory(Path.Combine(scratch.Root, "upgraded")).FullName;
        Guid peer = Guid.NewGuid(), incoming = Guid.NewGuid();
        BrokerSession sender, target;
        var remote = new SessionAddress(peer, "fixture-peer", Guid.NewGuid());
        using (var store = new BrokerStore(seed))
        {
            (sender, target) = RegisterPair(store);
            store.AuthorizePeer(new(peer, "Fixture peer", "https://192.0.2.3/", new string('C', 64), DateTimeOffset.UtcNow));
            var now = DateTimeOffset.UtcNow;
            store.Accept(new(incoming, incoming, null, remote, target.Address, "Synthetic ordinary peer message", now, now.AddHours(1)), peer,
                SenderPrincipal.PairedBroker);
        }
        File.Copy(Path.Combine(seed, "broker-state.json"), Path.Combine(directory, "broker-state.json"));
        using var upgraded = new BrokerStore(directory);
        upgraded.Register(sender); upgraded.Register(target);
        Guid held = Guid.NewGuid();
        MessageReceipt? outbound = null;
        try { outbound = upgraded.Send(sender.Address, remote, held, "Synthetic held mail", null, 0, upgraded.BrokerId, SenderPrincipal.Unverified); }
        catch (BrokerException error) when (error.Code == "sender_unverified_remote") { }
        check(outbound is { InPrivateMailbox: true, Status: MessageStatus.Accepted, Reason: "peer_mailbox_only_required", Attempts: 0 } &&
            upgraded.FindReceipt(held)?.Reason == "peer_mailbox_only_required" && upgraded.BeginDelivery() is null &&
            !File.ReadAllText(Path.Combine(directory, "broker-state.json")).Contains(held.ToString("D"), StringComparison.OrdinalIgnoreCase),
            "ADMISSION_REMOTE_HOLD: a paired destination without confirmed mailbox-only support leaves mail readable on the sender, private and unattempted");
        var reply = upgraded.AcceptReply(incoming, Guid.NewGuid(), "Synthetic verified reply", upgraded.BrokerId, SenderPrincipal.BrokerToken);
        check(upgraded.FindReceipt(incoming) is { Principal: SenderPrincipal.Legacy, InPrivateMailbox: false } &&
            reply is { InPrivateMailbox: false, CanActuate: true } && upgraded.BeginDelivery()?.Message.Id == reply.Message.Id,
            "ADMISSION_LEGACY_PAIRED_REPLY: a verified reply to ordinary peer mail from before upgrade is available for forwarding");
    }

    private static void HeldPeerMailLifetime(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-peer-hold-restart");
        string folder = Path.Combine(scratch.Root, "store");
        var clock = new ToolFixture.ManualClock();
        clock.Advance(DateTimeOffset.UtcNow - clock.GetUtcNow());
        var trust = new PeerTrust(Guid.NewGuid(), "Fixture peer", "https://192.0.2.3/", new string('D', 64), clock.GetUtcNow());
        var remote = new SessionAddress(trust.BrokerId, "fixture-remote", Guid.NewGuid());
        MessageReceipt sent;
        using (var first = new BrokerStore(folder, clock: clock))
        {
            var (sender, _) = RegisterPair(first);
            first.AuthorizePeer(trust);
            sent = first.Send(sender.Address, remote, Guid.NewGuid(), "Protected outbound body", null, 1, first.BrokerId, SenderPrincipal.Unverified);
            first.ObserveMailboxPeer(first.CapturePeerAuthorization(trust)!, true);
        }
        using var reopened = new BrokerStore(folder, clock: clock);
        var held = reopened.FindReceipt(sent.Message.Id);
        check(held?.Message == sent.Message && held is { InPrivateMailbox: true, Status: MessageStatus.Accepted, Reason: SenderAdmission.PeerSupportRequired } &&
            reopened.PeersWithWaitingMailboxMail().Single() == trust && reopened.BeginDeliveryClaim() is null &&
            !File.ReadAllText(Path.Combine(folder, "broker-state.json")).Contains(sent.Message.Id.ToString("D"), StringComparison.OrdinalIgnoreCase),
            "MAILBOX_HOLD_RESTART: the complete private hold survives reopening while prior capability evidence does not");
        clock.Advance(TimeSpan.FromMinutes(2));
        reopened.Register(new(sent.Message.Sender, "Sender", "synthetic", SessionCapabilities.Receive | SessionCapabilities.Reply,
            SessionActivity.Idle, clock.GetUtcNow().AddMinutes(1)));
        check(reopened.FindReceipt(sent.Message.Id) is { Status: MessageStatus.Expired, Reason: "expired", Attempts: 0 } &&
            reopened.PeersWithWaitingMailboxMail().Count == 0 && reopened.BeginDeliveryClaim() is null &&
            reopened.FindReceipt(BrokerStore.NoticeId(sent.Message.Id))?.Message.Text.Contains(
                "before the paired broker admitted it for delivery", StringComparison.Ordinal) == true,
            "MAILBOX_HOLD_EXPIRES: the original deadline ends an unsupported hold without forwarding or restarting its lifetime");
    }

    private static void LegacyNoticeDurability(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-notice-durability");
        string seed = Path.Combine(scratch.Root, "seed");
        string folder = Directory.CreateDirectory(Path.Combine(scratch.Root, "old-worker")).FullName;
        BrokerSession sender, target;
        Guid id = Guid.NewGuid();
        using (var first = new BrokerStore(seed))
        {
            (sender, target) = RegisterPair(first);
            first.Send(sender.Address, target.Address, id, "Legacy source", null, 0, first.BrokerId, SenderPrincipal.SameWindowsUser);
        }
        string ordinary = Path.Combine(folder, "broker-state.json");
        File.Copy(Path.Combine(seed, "broker-state.json"), ordinary);
        using (var current = new BrokerStore(folder))
        {
            current.Register(sender); current.Register(target);
            bool failed = false;
            using (var held = new FileStream(ordinary, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { current.RecordRecipientReceipt(id, target.Address, current.BrokerId, MessageStatus.Refused); }
                catch (IOException) { failed = true; }
            }
            if (!failed) throw new InvalidOperationException("The synthetic public replacement was expected to fail.");
        }
        using (var current = new BrokerStore(folder))
        {
            current.Register(sender); current.Register(target);
            check(current.FindReceipt(id)?.Status == MessageStatus.Accepted && current.FindReceipt(BrokerStore.NoticeId(id)) is null,
                "ADMISSION_LEGACY_NOTICE_ATOMIC: a failed replacement leaves the ordinary source pending without a terminal notice");
            current.RecordRecipientReceipt(id, target.Address, current.BrokerId, MessageStatus.Refused);
        }
        using (var recovered = new BrokerStore(folder))
        {
            recovered.Register(sender); recovered.Register(target);
            recovered.BeginDelivery();
            check(recovered.FindReceipt(id)?.Status == MessageStatus.Refused &&
                recovered.FindReceipt(BrokerStore.NoticeId(id)) is { InPrivateMailbox: false, CanActuate: false } &&
                recovered.Messages(sender.Address).Count(r => r.Message.Id == BrokerStore.NoticeId(id)) == 1,
                "ADMISSION_LEGACY_NOTICE_RECOVER: the ordinary source and its single ordinary, manual-only notice survive restart");
        }
    }

    private static void RefusalNoticeAfterRestart(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-refused-while-away");
        string folder = Path.Combine(scratch.Root, "store");
        Guid id = Guid.NewGuid();
        BrokerSession sender, target;
        using (var store = new BrokerStore(folder))
        {
            (sender, target) = RegisterPair(store);
            store.Send(sender.Address, target.Address, id, "Synthetic deferred refusal", null, 0, store.BrokerId, SenderPrincipal.BrokerToken);
            store.Disconnect(sender.Address);
            var refused = store.RecordRecipientReceipt(id, target.Address, store.BrokerId, MessageStatus.Refused, SenderPrincipal.Unverified);
            check(refused.Reason == SenderAdmission.UnverifiedRefusal && store.FindReceipt(BrokerStore.NoticeId(id)) is null,
                "ADMISSION_DEFERRED_REFUSAL: an unverified refusal persists with its cause while the original sender is away");
        }
        using (var store = new BrokerStore(folder))
        {
            store.Register(sender);
            store.BeginDelivery();
        }
        using var reopened = new BrokerStore(folder);
        reopened.Register(sender);
        check(reopened.FindReceipt(BrokerStore.NoticeId(id)) is { InPrivateMailbox: false, Principal: SenderPrincipal.Unverified, CanActuate: false } &&
            reopened.AcceptedForDelivery(sender.Address, 16).Count == 0 && reopened.ReadPendingInbox(sender.Address).Entries.Count == 1,
            "ADMISSION_DEFERRED_NOTICE_AUTHORITY: a delayed notice retains the weaker actor after both reconstruction and a second restart");
    }

    private static void Reopen(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("admission-reopen");
        string directory = Path.Combine(scratch.Root, "store");
        string state = Path.Combine(directory, "broker-state.json");
        BrokerSession sender, target;
        Guid restricted, verified;
        using (var store = new BrokerStore(directory))
        {
            BrokerSession Native(string id) => new(new(store.BrokerId, id, Guid.NewGuid()), id, "synthetic",
                SessionCapabilities.Receive | SessionCapabilities.WakeIdle | SessionCapabilities.Reply, SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(2));
            sender = Native("sender"); target = Native("recipient");
            store.Register(sender); store.Register(target);
            restricted = store.Send(sender.Address, target.Address, Guid.NewGuid(), "Synthetic unverified", null, 0, store.BrokerId, SenderPrincipal.Unverified).Message.Id;
            verified = store.Send(sender.Address, target.Address, Guid.NewGuid(), "Synthetic verified", null, 0, store.BrokerId, SenderPrincipal.BrokerToken).Message.Id;
        }
        using (var store = new BrokerStore(directory))
        {
            store.Register(sender); store.Register(target);
            check(store.FindReceipt(verified)?.Principal == SenderPrincipal.BrokerToken &&
                store.FindReceipt(restricted)?.Principal == SenderPrincipal.Unverified &&
                store.BeginDelivery()?.Message.Id == verified, "ADMISSION_REOPEN: both principals survive a restart and only the verified record is claimed");
        }
        var snapshot = JsonNode.Parse(File.ReadAllBytes(state))!;
        // Construct a distinct pre-upgrade store. Rewriting a current snapshot in place would leave
        // its positive journal and protected mailbox beside it and would not represent an old installation.
        string oldDirectory = Directory.CreateDirectory(Path.Combine(scratch.Root, "legacy")).FullName;
        var oldReceipts = snapshot["Messages"]!.AsArray();
        var first = oldReceipts.Single()!.AsObject();
        first["Status"] = (int)MessageStatus.Accepted;
        first["Attempts"] = 0;
        first["Reason"] = null;
        var second = first.DeepClone();
        second["Message"]!["Id"] = restricted;
        second["Message"]!["ConversationId"] = restricted;
        oldReceipts.Add(second);
        File.WriteAllText(Path.Combine(oldDirectory, "broker-state.json"), snapshot.ToJsonString());
        using (var store = new BrokerStore(oldDirectory))
        {
            store.Register(sender); store.Register(target);
            check(store.BeginDelivery() is null && store.AcceptedForDelivery(target.Address, 16).Count == 0 &&
                store.ReadPendingInbox(target.Address).Entries.All(entry => entry.Receipt.Reason == SenderAdmission.LegacyReason) &&
                store.ReadPendingInbox(target.Address).Entries.Count == 2,
                "ADMISSION_LEGACY: both pending messages from a schema-1 store remain readable with a named reason and neither can actuate");
            store.RecordRecipientReceipt(restricted, target.Address, store.BrokerId, MessageStatus.Refused);
            var notice = store.FindReceipt(BrokerStore.NoticeId(restricted));
            check(notice is { Principal: SenderPrincipal.Legacy, Reason: SenderAdmission.LegacyReason } &&
                store.BeginDelivery() is null, "ADMISSION_NOTICE: a broker notice derived from legacy mail inherits its admission");
        }
    }

    private sealed class Sink(string id) : ILocalAgentAdapter
    {
        private readonly Guid incarnation = Guid.NewGuid();
        public string Id => id;
        internal ConcurrentDictionary<Guid, bool> Received { get; } = new();
        internal TaskCompletionSource TwoArrivals { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<BrokerSession>> DiscoverAsync(Guid brokerId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<BrokerSession>>([new(new(brokerId, "fixture-" + id, incarnation), "Synthetic adapter", id,
                SessionCapabilities.Receive | SessionCapabilities.WakeIdle | SessionCapabilities.Reply, SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(1))]);
        public Task<AdapterResult> SubmitAsync(BrokerMessage message, CancellationToken token)
        {
            Received.TryAdd(message.Id, true);
            if (Received.Count >= 2) TwoArrivals.TrySetResult();
            return Task.FromResult(new AdapterResult(AdapterAdmission.Submitted, "synthetic_admission"));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
