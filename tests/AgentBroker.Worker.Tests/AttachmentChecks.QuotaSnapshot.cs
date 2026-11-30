using AgentBroker.Core;
using AgentBroker.Worker.Attachments;

internal static partial class AttachmentChecks
{
    // Exercise a passive usage snapshot alongside two ordinary one-file operations in a private store.
    internal static async Task QuotaSnapshotAsync(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("attachment-quota-snapshot");
        using var broker = new BrokerStore(Path.Combine(scratch.Root, "store"));
        var files = new AttachmentStore(Path.Combine(scratch.Root, "data"), broker, true,
            limits: new AttachmentLimits(PerPeerInFlightBytes: 8));
        byte[] outgoing = [10, 20, 30], incoming = [40, 50];
        string source = Source(scratch.Root, "outgoing.txt", outgoing);
        var entry = new AttachmentEntry(0, "incoming.txt", incoming.Length, Hash(incoming));
        string envelope = AttachmentEnvelope.Compose("Ordinary receipt", [entry]);
        Guid peer = Guid.NewGuid(), reservationPeer = Guid.NewGuid(), reservation = Guid.NewGuid();
        check(files.Reserve(reservationPeer, reservation, 8) == ReserveResult.Reserved,
            "ATTACHMENT_SNAPSHOT_FIXTURE: the private store has one active reservation");

        using var scanned = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        files.BeforeInstallQuotaSnapshot = () =>
        {
            scanned.Set();
            if (!resume.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Snapshot fixture did not release its scan.");
        };
        var scan = Task.Run(files.Sweep);
        Task send = Task.CompletedTask, receive = Task.CompletedTask;
        bool reached = false, writesSucceeded = true;
        try
        {
            if (!scanned.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Snapshot fixture did not reach installation.");
            send = Task.Run(() => files.Stage(Guid.NewGuid(), "Ordinary send", [source], out _));
            receive = Task.Run(() => files.PublishVerified(peer, Guid.NewGuid(), entry, incoming, envelope));
            reached = SpinWait.SpinUntil(() => files.WaitingForQuota + (send.IsCompleted ? 1 : 0) +
                (receive.IsCompleted ? 1 : 0) == 2, TimeSpan.FromSeconds(10));
        }
        finally
        {
            resume.Set();
            try { await Task.WhenAll(scan, send, receive).WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (IOException) { writesSucceeded = false; }
            files.BeforeInstallQuotaSnapshot = null;
        }
        var view = files.View();
        check(reached && writesSucceeded && files.OutboxBytes == outgoing.Length && view.InboxBytes == incoming.Length && view.InboxFiles == 1,
            "ATTACHMENT_SNAPSHOT_SETTLED: the completed usage snapshot and both ordinary writes agree on file and byte totals");
        files.Sweep();
        check(files.OutboxBytes == outgoing.Length && files.InboxBytes == incoming.Length && files.InboxFiles == 1,
            "ATTACHMENT_SNAPSHOT_STABLE: another complete scan reports the same settled totals");
        check(files.Reserve(reservationPeer, Guid.NewGuid(), 1) == ReserveResult.Defer,
            "ATTACHMENT_SNAPSHOT_RESERVATION: a disk snapshot preserves an active reservation");
        files.Release(reservationPeer, reservation);
        Guid fresh = Guid.NewGuid();
        check(files.Reserve(reservationPeer, fresh, 8) == ReserveResult.Reserved,
            "ATTACHMENT_SNAPSHOT_RELEASE: the ordinary reservation can be reused after its owner releases it");
        files.Release(reservationPeer, fresh);

        int foldersRead = 0;
        files.BeforeQuotaFiles = _ =>
        {
            if (++foldersRead >= 2) throw new IOException("Synthetic interruption of the usage scan.");
        };
        bool incomplete = false;
        try { files.Sweep(); }
        catch (IOException) { incomplete = true; }
        view = files.View();
        check(incomplete && foldersRead == 2 && view.QuarantineUnavailable == true &&
            files.OutboxBytes == outgoing.Length && view.InboxFiles == 1 &&
            view.InboxBytes == incoming.Length, "ATTACHMENT_SNAPSHOT_PARTIAL: an interrupted scan retains the previous complete totals");
        Guid afterRead = Guid.NewGuid();
        check(files.Reserve(reservationPeer, afterRead, 1) == ReserveResult.Defer,
            "ATTACHMENT_SNAPSHOT_READ_WAITS: a new reservation waits for a complete replacement scan");
        files.BeforeQuotaFiles = null;
        bool admitted = files.Reserve(reservationPeer, afterRead, 1) == ReserveResult.Reserved;
        view = files.View();
        check(admitted && files.OutboxBytes == outgoing.Length && view.InboxBytes == incoming.Length && view.QuarantineUnavailable != true,
            "ATTACHMENT_SNAPSHOT_READ_RECOVERS: a complete scan restores admission with the correct totals");
        files.Release(reservationPeer, afterRead);

        using var publishing = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        files.BeforePublishFile = () =>
        {
            publishing.Set();
            if (!finish.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Publication fixture did not resume.");
        };
        var publication = Task.Run(() => files.PublishVerified(peer, Guid.NewGuid(), entry, incoming, envelope));
        Task laterScan = Task.CompletedTask;
        bool overlapped = false;
        try
        {
            if (!publishing.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Publication fixture did not reach the file.");
            laterScan = Task.Run(files.Sweep);
            overlapped = SpinWait.SpinUntil(() => files.WaitingForQuota > 0 || laterScan.IsCompleted, TimeSpan.FromSeconds(10));
        }
        finally
        {
            finish.Set();
            await Task.WhenAll(publication, laterScan).WaitAsync(TimeSpan.FromSeconds(15));
            files.BeforePublishFile = null;
        }
        view = files.View();
        check(overlapped && view.InboxFiles == 2 && view.InboxBytes == 2 * incoming.Length && files.OutboxBytes == outgoing.Length,
            "ATTACHMENT_SNAPSHOT_DURING_PUBLICATION: a usage scan started during publication counts each completed file once");

        Guid removed = Guid.NewGuid();
        files.PublishVerified(peer, removed, entry, incoming, envelope);
        string removedFolder = files.InboxFolder(peer, removed);
        bool moved = false, complete = true;
        files.BeforeQuotaFiles = folder =>
        {
            if (folder != removedFolder) return;
            Directory.Move(removedFolder, Path.Combine(scratch.Root, "removed-from-inbox"));
            moved = true;
        };
        try { files.Sweep(); }
        catch (IOException) { complete = false; }
        finally { files.BeforeQuotaFiles = null; }
        view = files.View();
        Guid probe = Guid.NewGuid();
        bool reserved = files.Reserve(reservationPeer, probe, 8) == ReserveResult.Reserved;
        files.Release(reservationPeer, probe);
        check(moved && complete && view.QuarantineUnavailable != true && view.InboxFiles == 2 &&
            view.InboxBytes == 2 * incoming.Length && files.OutboxBytes == outgoing.Length && reserved,
            "ATTACHMENT_SNAPSHOT_FOLDER_REMOVED: a listed folder removed during the scan holds zero bytes and leaves admission open");

        Guid lastPeer = Guid.NewGuid(), lastMessage = Guid.NewGuid();
        files.PublishVerified(lastPeer, lastMessage, entry, incoming, envelope);
        string brokerFolder = Path.GetDirectoryName(files.InboxFolder(lastPeer, lastMessage))!;
        bool brokerRemoved = false;
        int installations = 0;
        files.BeforeQuotaBrokerRead = folder =>
        {
            if (folder != brokerFolder) return;
            Directory.Delete(brokerFolder, recursive: false);
            brokerRemoved = true;
        };
        files.BeforeInstallQuotaSnapshot = () => installations++;
        try { files.DeleteInbox(lastPeer, lastMessage); }
        finally
        {
            files.BeforeQuotaBrokerRead = null;
            files.BeforeInstallQuotaSnapshot = null;
        }
        view = files.View();
        bool canReceive = files.Reserve(reservationPeer, probe, 8) == ReserveResult.Reserved;
        files.Release(reservationPeer, probe);
        check(brokerRemoved && !Directory.Exists(brokerFolder) && installations == 1 && view.QuarantineUnavailable != true &&
            view.InboxFiles == 2 && view.InboxBytes == 2 * incoming.Length && files.OutboxBytes == outgoing.Length && canReceive,
            "ATTACHMENT_SNAPSHOT_BROKER_REMOVED: removing the empty broker directory after listing preserves a complete usage scan");
    }
}
