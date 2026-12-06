using System.Text;
using System.Text.Json;
using AgentBroker.Protocol;
using AgentBroker.Worker;
using AgentBroker.Worker.Attachments;
using Previous = AgentBroker.Worker.Tests.PreDiscoveryStatus;

// Lane attach-pairing (the owner's decision of 2026-12-04: "anything registering on agentbroker should have permission to send
// files"): pairing itself grants file permission, and the per-pairing allow list of 1.10.5 to 1.10.17 is gone. These are the
// worker-side checks: the retired control operation an older pane still sends, the status shape that both an older pane and an
// older worker must still read, and the retired sidecar left alone. The pairing gate itself is checked between real paired
// nodes (AttachmentFederationChecks ATTACHMENT_PAIRING_ADMITS, ATTACHMENT_OFF_REFUSED, ATTACHMENT_REVOKED_BEFORE_ADMISSION).
// Each label has a killing mutation in tests/run_agentbroker_hygiene_mutations.py (attachment-pairing-*).
internal static partial class AttachmentChecks
{
    // The view's shape first: the other two also read AllowedBrokers, so a mutant of the view fails here and not there.
    private static async Task PairingAsync(Action<bool, string> check)
    {
        await ViewShapeBothWaysAsync(check);
        await PeerChoiceRetiredAsync(check);
        await RetiredSidecarIgnoredAsync(check);
    }

    // An older pane's "Allow or stop attachments" sends peer-attachments. Allow or stop, attachments on or off, for a paired
    // broker or an unknown one, the answer is the fixed non-success attachments_follow_pairing: never "ok" (which that pane
    // would show as a saved change), never an exception, and the pairing is untouched.
    private static async Task PeerChoiceRetiredAsync(Action<bool, string> check)
    {
        var answers = new List<ControlResponse>();
        bool unchanged = true;
        foreach (bool enabled in new[] { true, false })
        {
            await using var fixture = new ToolFixture("attachments-peer-choice-" + (enabled ? "on" : "off"), attachments: enabled);
            Guid peerId = Guid.NewGuid();
            fixture.Store.AuthorizePeer(new(peerId, "Synthetic paired broker", "https://192.0.2.18/", new string('E', 64), fixture.Clock.GetUtcNow()));
            await using var worker = new AttachmentControlWorker(fixture);
            await using var control = new LocalControlServer(worker);
            foreach (var request in new ControlRequest[] { new("peer-attachments", peerId, Value: true), new("peer-attachments", peerId, Value: false),
                new("peer-attachments", Guid.NewGuid(), Value: true) })
            {
                try { answers.Add(await control.HandleAsync(request, default)); }
                catch (Exception error) { answers.Add(new(false, "threw " + error.GetType().Name)); }
            }
            unchanged &= fixture.Store.Peers().Count(peer => peer.BrokerId == peerId) == 1 &&
                (enabled ? control.Snapshot().Attachments?.AllowedBrokers.SequenceEqual([peerId]) == true : control.Snapshot().Attachments is null);
        }
        check(answers.Count == 6 && answers.All(answer => answer is { Success: false, Code: LocalControlServer.PeerAttachmentsRetired, Snapshot: null }) &&
            LocalControlServer.PeerAttachmentsRetired == "attachments_follow_pairing" && unchanged,
            "ATTACHMENT_PEER_CHOICE_RETIRED: an older pane's peer-attachments request, allow or stop, attachments on or off, paired or not, is answered attachments_follow_pairing, never ok, and changes nothing");
    }

    // Both readers disallow unmapped members, and a module and a running worker of different versions can meet across a restart
    // or standby. An older pane (the frozen PreDiscoveryStatus client, whose AttachmentsView has the 1.10.5 members) reads this
    // worker's whole status and sees every paired broker as allowed while attachments are on; this protocol reads an older
    // worker's view that names an allow list, an unreadable list and an unsaved change.
    private static async Task ViewShapeBothWaysAsync(Action<bool, string> check)
    {
        await using var fixture = new ToolFixture("attachments-view-shape", attachments: true);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        fixture.Store.AuthorizePeer(new(first, "Synthetic first broker", "https://192.0.2.19/", new string('A', 64), fixture.Clock.GetUtcNow()));
        fixture.Store.AuthorizePeer(new(second, "Synthetic second broker", "https://192.0.2.20/", new string('B', 64), fixture.Clock.GetUtcNow()));
        await using var worker = new AttachmentControlWorker(fixture);
        await using var control = new LocalControlServer(worker);
        ControlResponse status = await control.HandleAsync(new("status"), default);
        Previous.ControlResponse? older = null;
        try { older = JsonSerializer.Deserialize<Previous.ControlResponse>(JsonSerializer.SerializeToUtf8Bytes(status, ControlProtocol.Json), Previous.ControlProtocol.Json); }
        catch (JsonException) { }
        bool olderPaneReads = older?.Snapshot?.Attachments is { Enabled: true, PolicyUnreadable: false, PolicyUnsaved: null } olderView &&
            olderView.AllowedBrokers.Order().SequenceEqual(new[] { first, second }.Order());
        AttachmentsView? fromOlderWorker = null;
        try
        {
            byte[] olderWorker = JsonSerializer.SerializeToUtf8Bytes(new Previous.AttachmentsView(true, [first], 1, 10, null, true, null, true), Previous.ControlProtocol.Json);
            fromOlderWorker = JsonSerializer.Deserialize<AttachmentsView>(olderWorker, ControlProtocol.Json);
        }
        catch (JsonException) { }
        // While off the view names nobody, so an older pane marks no Paired row allowed when only received files keep the view
        // visible (LocalControlServer.AttachmentsSnapshot).
        bool offNamesNone = new AttachmentStore(fixture.Attachments!.DataDirectory, fixture.Store, false).View() is { Enabled: false } offView &&
            offView.AllowedBrokers.Length == 0;
        check(olderPaneReads && offNamesNone && fromOlderWorker is { Enabled: true, PolicyUnreadable: true, PolicyUnsaved: true, InboxFiles: 1 },
            "ATTACHMENT_VIEW_SHAPE_BOTH_WAYS: an older pane reads this worker's status and sees every paired broker allowed while attachments are on and none while off, and this protocol still reads an older worker's allow list, unreadable list and unsaved change");
    }

    // (e) A sidecar that 1.10.5 to 1.10.17 kept, naming another broker and held open with no sharing, is neither read nor changed:
    // a store opens over it and lists the paired broker, a sweep and the retired control operation run, and afterwards the file's
    // bytes and write time are exactly as before.
    private static async Task RetiredSidecarIgnoredAsync(Action<bool, string> check)
    {
        await using var fixture = new ToolFixture("attachments-retired-sidecar", attachments: true);
        Guid peerId = Guid.NewGuid();
        fixture.Store.AuthorizePeer(new(peerId, "Synthetic paired broker", "https://192.0.2.21/", new string('C', 64), fixture.Clock.GetUtcNow()));
        string data = fixture.Attachments!.DataDirectory;
        string sidecar = Path.Combine(data, "attachment-peers.json");
        byte[] bytes = Encoding.UTF8.GetBytes("{\"version\":1,\"peers\":[{\"brokerId\":\"" + Guid.NewGuid().ToString("D") + "\",\"certificateSha256\":\"" +
            new string('F', 64) + "\",\"pairedAt\":\"2026-01-01T00:00:00+00:00\"}]}");
        File.WriteAllBytes(sidecar, bytes);
        var written = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(sidecar, written);
        AttachmentStore? restarted = null;
        bool listed = false, retired = false;
        await using (var worker = new AttachmentControlWorker(fixture))
        await using (var control = new LocalControlServer(worker))
        using (new FileStream(sidecar, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try
            {
                restarted = new AttachmentStore(data, fixture.Store, true);
                listed = restarted.View() is { PolicyUnreadable: false, PolicyUnsaved: null } view && view.AllowedBrokers.SequenceEqual([peerId]);
                restarted.Sweep();
                fixture.Attachments.Sweep();
                retired = (await control.HandleAsync(new("peer-attachments", peerId, Value: false), default)).Code == LocalControlServer.PeerAttachmentsRetired;
            }
            catch (IOException) { }
        }
        check(restarted is not null && listed && retired && File.ReadAllBytes(sidecar).AsSpan().SequenceEqual(bytes) && File.GetLastWriteTimeUtc(sidecar) == written,
            "ATTACHMENT_RETIRED_SIDECAR_IGNORED: an attachment-peers.json left by an older broker, naming another broker and held with no sharing, is neither read nor changed, and the paired broker is still listed");
    }
}
