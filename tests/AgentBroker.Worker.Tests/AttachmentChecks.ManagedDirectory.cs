using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Attachments;

internal static partial class AttachmentChecks
{
    internal static void ManagedDirectoryChecks(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("attachment-managed-directory");
        using var broker = new BrokerStore(Path.Combine(scratch.Root, "store"));
        string data = Directory.CreateDirectory(Path.Combine(scratch.Root, "data")).FullName;
        string root = Directory.CreateDirectory(Path.Combine(data, "attachments")).FullName;
        bool restricted = true;
        // Every fixture directory is ordinary. Only the validation observation can acquire an extra restriction.
        var observations = new LocalOutputFile.Seams
        {
            ChainAttributes = (path, value) => restricted && string.Equals(path, root, StringComparison.OrdinalIgnoreCase)
                ? value | FileAttributes.ReparsePoint : value
        };
        var denied = new AttachmentStore(data, broker, true, null, null, observations);
        check(!File.Exists(denied.ReadmePath), "ATTACHMENTS_ROOT_README: startup leaves an unapproved managed directory untouched");
        check(denied.View().QuarantineUnavailable == true,
            "ATTACHMENTS_ROOT_STATUS: the startup snapshot reports a refused managed directory before any transfer");

        restricted = false;
        var files = new AttachmentStore(data, broker, true, null, null, observations);
        byte[] body = "Fixture attachment"u8.ToArray();
        string source = Source(scratch.Root, "sample.txt", body);
        var entry = new AttachmentEntry(0, "sample.txt", body.Length, Hash(body));
        string envelope = AttachmentEnvelope.Compose("Fixture", [entry]);
        Guid peer = Guid.NewGuid(), outgoing = Guid.NewGuid(), incoming = Guid.NewGuid();
        Action discard = static () => { };
        bool staged = true;
        try { files.Stage(outgoing, "Fixture", [source], out discard); }
        catch (BrokerException e) when (e.Code == AttachmentCodes.StorageUnavailable) { staged = false; }
        check(staged && File.Exists(files.ReadmePath) && files.OutboxBytes == body.Length,
            "ATTACHMENTS_ROOT_CREATE: normal first use creates and validates each missing staging directory");
        files.PublishVerified(peer, incoming, entry, body, envelope);
        string received = Path.Combine(files.InboxFolder(peer, incoming), AttachmentEnvelope.StoredFileName(entry));
        string sent = Path.Combine(files.OutboxFolder(outgoing), AttachmentEnvelope.StoredFileName(entry));
        byte[] changed = "Independent fixture contents"u8.ToArray();
        File.WriteAllBytes(received, changed);

        restricted = true;
        Guid another = Guid.NewGuid();
        bool stageRefused = false, publishRefused = false;
        try { files.Stage(another, "Fixture", [source], out _); }
        catch (BrokerException e) when (e.Code == AttachmentCodes.StorageUnavailable) { stageRefused = true; }
        try { files.PublishVerified(peer, another, entry, body, envelope); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { publishRefused = true; }
        check(stageRefused && !Directory.Exists(files.OutboxFolder(another)),
            "ATTACHMENTS_ROOT_STAGE: a refused directory observation leaves no new outbox folder");
        check(publishRefused && !Directory.Exists(files.InboxFolder(peer, another)),
            "ATTACHMENTS_ROOT_PUBLISH: a refused directory observation leaves no new inbox folder");
        check(!files.HasVerified(peer, incoming, entry) && File.Exists(received) && File.ReadAllBytes(received).SequenceEqual(changed),
            "ATTACHMENTS_ROOT_VERIFY: verification cleanup preserves bytes when their directory cannot be trusted");
        files.MarkFetchPending(outgoing);
        check(!File.Exists(Path.Combine(files.OutboxFolder(outgoing), AttachmentStore.FetchPendingName)),
            "ATTACHMENTS_ROOT_STAMP: a deferred transfer writes no timestamp through a refused directory");
        discard();
        check(File.Exists(sent) && files.OutboxBytes == body.Length,
            "ATTACHMENTS_ROOT_DISCARD: deferred cleanup leaves staging and its charge intact when directory validation fails");
        files.DeleteInbox(peer, incoming);
        check(File.Exists(received), "ATTACHMENTS_ROOT_REMOVE: cleanup leaves a received file in a refused directory");
        restricted = false;
        check(!files.HasVerified(peer, incoming, entry) && !File.Exists(received),
            "ATTACHMENTS_ROOT_RECOVERY: ordinary cleanup works again after directory validation succeeds");
        check(files.View().QuarantineUnavailable != true,
            "ATTACHMENTS_ROOT_STATUS_RECOVERS: ordinary storage reports healthy after the refused directory is usable again");
        ConfiguredDirectoryChecks(check);
    }

    private static void ConfiguredDirectoryChecks(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("attachment-configured-directory");
        using var broker = new BrokerStore(Path.Combine(scratch.Root, "store"));
        string target = Directory.CreateDirectory(Path.Combine(scratch.Root, "redirected-profile")).FullName;
        string alias = Path.Combine(scratch.Root, "configured-profile");
        HandoffClientChecks.CreateJunction(alias, target);
        try
        {
            // The owner selected a folder inside this redirected profile. The data folder does not yet exist.
            var files = new AttachmentStore(Path.Combine(alias, "data"), broker, true);
            string physicalData = Path.Combine(target, "data");
            check(File.Exists(Path.Combine(physicalData, "attachments", "README.txt")),
                "ATTACHMENTS_CONFIGURED_ROOT: first use creates the attachment README in the configured profile");
            byte[] body = "ordinary profile attachment"u8.ToArray();
            string source = Source(scratch.Root, "ordinary.txt", body);
            Guid peer = Guid.NewGuid(), outgoing = Guid.NewGuid(), incoming = Guid.NewGuid();
            string envelope = files.Stage(outgoing, "Fixture", [source], out var discard);
            var entry = new AttachmentEntry(0, "ordinary.txt", body.Length, Hash(body));
            files.PublishVerified(peer, incoming, entry, body, envelope);
            check(files.HasVerified(peer, incoming, entry) && files.OutboxBytes == body.Length &&
                Path.GetFullPath(files.Root).Equals(Path.Combine(physicalData, "attachments"), StringComparison.OrdinalIgnoreCase),
                "ATTACHMENTS_CONFIGURED_TRANSFER: ordinary staging and verified publication use the resolved data directory");
            discard();
            files.DeleteInbox(peer, incoming);
            check(!Directory.Exists(files.OutboxFolder(outgoing)) && !Directory.Exists(files.InboxFolder(peer, incoming)) &&
                files.View().QuarantineUnavailable != true,
                "ATTACHMENTS_CONFIGURED_CLEANUP: the configured profile supports ordinary cleanup and reports healthy storage");
        }
        finally { Directory.Delete(alias); }

        // A transiently unusable configuration must keep the broker available and recover on its sweep.
        string unavailable = Source(scratch.Root, "not-a-directory", [42]);
        var recovering = new AttachmentStore(unavailable, broker, true);
        check(recovering.View().QuarantineUnavailable == true && recovering.View().ReadmePath is null,
            "ATTACHMENTS_BASE_UNAVAILABLE: status remains readable when the selected data directory is unavailable");
        File.Delete(unavailable);
        Directory.CreateDirectory(unavailable);
        recovering.Sweep();
        check(recovering.View().QuarantineUnavailable != true && File.Exists(recovering.ReadmePath),
            "ATTACHMENTS_BASE_RESTORED: the next sweep restores attachment storage after the data directory becomes usable");
    }
}
