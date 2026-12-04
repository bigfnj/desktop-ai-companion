using AgentBroker.Core;
using Older = AgentBrokerRollback104;

internal static class SenderRollbackChecks
{
    internal static void Run(Action<bool, string> check)
    {
        OlderReader(check);
        CombinedCapacity(check);
        PublicationAtCapacity(check);
        PrivateReadLimit(check);
        ConflictRetention(check);
        RecoverInterruptedStatus(check);
        AmbiguousReplacement(check);
        StagedReplaceRecovery(check);
        UnknownPrivateReplacement(check);
        MissingPrivateReplacement(check);
        AmendmentReplaceRecovery(check);
        AmendmentPruneRecovery(check);
    }

    private static BrokerSession Register(BrokerStore store, string label, TimeProvider clock)
    {
        var row = new BrokerSession(new(store.BrokerId, label, Guid.NewGuid()), label, "synthetic",
            SessionCapabilities.Receive | SessionCapabilities.Reply | SessionCapabilities.WakeIdle, SessionActivity.Idle, clock.GetUtcNow().AddMinutes(1));
        store.Register(row);
        return row;
    }

    private static Older.SessionAddress OlderAddress(SessionAddress value) => new(value.BrokerId, value.SessionId, value.Incarnation);

    private static void Register(Older.BrokerStore store, SessionAddress address, TimeProvider clock) =>
        store.Register(new(OlderAddress(address), "Synthetic", "synthetic", Older.SessionCapabilities.Receive | Older.SessionCapabilities.Reply,
            Older.SessionActivity.Idle, clock.GetUtcNow().AddMinutes(1)));

    private static void OlderReader(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-schema-older-reader");
        string directory = Path.Combine(scratch.Root, "store");
        var clock = new ToolFixture.ManualClock();
        Guid eligible = Guid.NewGuid(), restricted = Guid.NewGuid(), reply = Guid.NewGuid(), incomplete = Guid.NewGuid();
        using (var current = new BrokerStore(directory, clock: clock))
        {
            var sender = Register(current, "sender", clock).Address;
            var target = Register(current, "target", clock).Address;
            current.Send(sender, target, eligible, "Visible in old version", null, 0, current.BrokerId, SenderPrincipal.BrokerToken);
            var parent = current.Send(sender, target, restricted, "Local reading only", null, 0, current.BrokerId, SenderPrincipal.Unverified);
            var now = clock.GetUtcNow();
            current.Accept(new(reply, parent.Message.ConversationId, restricted, target, sender, "Private reply", now,
                now.AddMinutes(5), parent.Message.RemainingReplies - 1), current.BrokerId, SenderPrincipal.BrokerToken);
            current.CommitStageProbe = stage => { if (stage == "admission-confirmed") throw new IOException("Synthetic cut before ordinary publication"); };
            try { current.Send(sender, target, incomplete, "Incomplete", null, 0, current.BrokerId, SenderPrincipal.BrokerToken); }
            catch (IOException error) when (error.Message == "Synthetic cut before ordinary publication") { }
        }
        using (var old = new Older.BrokerStore(directory, clock: clock))
        {
            check(old.FindReceipt(eligible) is { Status: Older.MessageStatus.Accepted } &&
                new[] { restricted, reply, incomplete }.All(id => old.FindReceipt(id) is null),
                "ADMISSION_SCHEMA_PROJECTION: the shipped older schema reader sees the eligible ordinary message and none of the three private messages");
        }
        using var reopened = new BrokerStore(directory, clock: clock);
        check(reopened.FindReceipt(eligible) is { CanActuate: true } &&
            reopened.FindReceipt(restricted) is { InPrivateMailbox: true, Status: MessageStatus.Accepted } &&
            reopened.FindReceipt(reply) is { InPrivateMailbox: true, ProtectedConversation: true } &&
            reopened.FindReceipt(incomplete) is { InPrivateMailbox: true, IncompletePublication: true },
            "ADMISSION_SCHEMA_REUPGRADE: all four original messages keep their availability on re-upgrade");
    }

    private static void CombinedCapacity(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-restored-capacity");
        string directory = Path.Combine(scratch.Root, "store");
        var clock = new ToolFixture.ManualClock();
        var limits = new BrokerLimits(MaximumMessages: 2);
        Guid privateId = Guid.NewGuid(), first = Guid.NewGuid(), last = Guid.NewGuid();
        BrokerSession sender, target;
        using (var current = new BrokerStore(directory, limits, clock))
        {
            sender = Register(current, "sender", clock);
            target = Register(current, "recipient", clock);
            current.Send(sender.Address, target.Address, privateId, "Private", null, 0, current.BrokerId, SenderPrincipal.Unverified);
            current.Send(sender.Address, target.Address, first, "Ordinary", null, 0, current.BrokerId, SenderPrincipal.BrokerToken);
        }
        using (var old = new Older.BrokerStore(directory, new Older.BrokerLimits(MaximumMessages: 2), clock))
        {
            Register(old, sender.Address, clock); Register(old, target.Address, clock);
            var now = clock.GetUtcNow();
            old.Accept(new(last, last, null, OlderAddress(sender.Address), OlderAddress(target.Address), "Older admission",
                now, now.AddMinutes(30)), old.BrokerId);
        }
        using var reopened = new BrokerStore(directory, limits, clock);
        reopened.Register(sender); reopened.Register(target);
        bool full = false;
        try { reopened.Send(sender.Address, target.Address, Guid.NewGuid(), "New admission", null, 0, reopened.BrokerId, SenderPrincipal.BrokerToken); }
        catch (BrokerException error) when (error.Code == "message_limit") { full = true; }
        check(full && reopened.Messages(sender.Address).Select(r => r.Message.Id).ToHashSet().SetEquals([privateId, first, last]) &&
            reopened.SenderVerificationDiagnostic?.Contains("message_limit", StringComparison.Ordinal) == true,
            "ADMISSION_RESTORED_CAPACITY: an older worker fills the ordinary file and all three receipts stay readable under the combined two-message limit");
        reopened.RecordRecipientReceipt(privateId, target.Address, reopened.BrokerId, MessageStatus.Delivered);
        reopened.RecordRecipientReceipt(first, target.Address, reopened.BrokerId, MessageStatus.Delivered);
        check(reopened.Send(sender.Address, target.Address, Guid.NewGuid(), "Room restored", null, 0, reopened.BrokerId, SenderPrincipal.BrokerToken).CanActuate,
            "ADMISSION_RESTORED_CAPACITY_FREED: explicit receipts make room for a new verified admission");
    }

    private static void PublicationAtCapacity(Action<bool, string> check)
    {
        var limits = new BrokerLimits(MaximumMessages: 1, MaximumTombstones: 5);
        check(BrokerStore.FitsPrivateFile(limits, 1, 4, 2) && !BrokerStore.FitsPrivateFile(limits, 2, 0, 2) &&
            !BrokerStore.FitsPrivateFile(limits, 1, 5, 2) && !BrokerStore.FitsPrivateFile(limits, 1, 4, 3),
            "ADMISSION_PRIVATE_BOUNDS: independent limits cover private messages, history and combined inbox ordering");

        using var scratch = OwnedScratch.Create("sender-retry-full-ordinary");
        string folder = Path.Combine(scratch.Root, "store");
        var clock = new ToolFixture.ManualClock();
        Guid staged = Guid.NewGuid(), older = Guid.NewGuid();
        BrokerSession sender, recipient;
        using (var first = new BrokerStore(folder, limits, clock))
        {
            sender = Register(first, "sender", clock); recipient = Register(first, "recipient", clock);
            first.CommitStageProbe = stage => { if (stage == "admission-staged") throw new IOException("Synthetic staged admission"); };
            try { first.Send(sender.Address, recipient.Address, staged, "Staged", null, 0, first.BrokerId, SenderPrincipal.BrokerToken); }
            catch (IOException error) when (error.Message == "Synthetic staged admission") { }
        }
        using (var old = new Older.BrokerStore(folder, new Older.BrokerLimits(MaximumMessages: 1), clock))
        {
            Register(old, sender.Address, clock); Register(old, recipient.Address, clock);
            var now = clock.GetUtcNow();
            old.Accept(new(older, older, null, OlderAddress(sender.Address), OlderAddress(recipient.Address),
                "Ordinary slot", now, now.AddMinutes(30)), old.BrokerId);
        }
        using var store = new BrokerStore(folder, limits, clock);
        store.Register(sender); store.Register(recipient);
        MessageReceipt Retry() => store.Send(sender.Address, recipient.Address, staged, "Staged", null, 0, store.BrokerId, SenderPrincipal.BrokerToken);
        var full = Retry();
        store.RecordRecipientReceipt(older, recipient.Address, store.BrokerId, MessageStatus.Delivered);
        check(full is { InPrivateMailbox: true, IncompletePublication: true } &&
            Retry() is { InPrivateMailbox: false, CanActuate: true },
            "ADMISSION_RETRY_FILE_BOUND: an exact retry stays private while the ordinary file is full and publishes after a slot is freed");
    }

    private static void PrivateReadLimit(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-private-file-limit");
        string folder = Path.Combine(scratch.Root, "store");
        var clock = new ToolFixture.ManualClock();
        var limits = new BrokerLimits(MaximumMessages: 2);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        using (var writer = new BrokerStore(folder, limits, clock))
        {
            var sender = Register(writer, "sender", clock).Address;
            var target = Register(writer, "recipient", clock).Address;
            foreach (Guid id in new[] { first, second })
                writer.Send(sender, target, id, "Synthetic boundary record", null, 0, writer.BrokerId, SenderPrincipal.Unverified);
        }
        string file = Path.Combine(folder, "broker-private-mail.json");
        byte[] original = File.ReadAllBytes(file);
        bool refused = false;
        try { using var tooSmall = new BrokerStore(folder, new BrokerLimits(MaximumMessages: 1), clock); }
        catch (InvalidDataException error) when (error.Message.StartsWith("Protected mailbox state", StringComparison.Ordinal)) { refused = true; }
        using var restored = new BrokerStore(folder, limits, clock);
        check(refused && original.SequenceEqual(File.ReadAllBytes(file)) &&
            restored.FindReceipt(first)?.InPrivateMailbox == true && restored.FindReceipt(second)?.InPrivateMailbox == true,
            "ADMISSION_PRIVATE_OPEN_BOUND: a file one message above the read limit is preserved and reopens intact at its original limit");
    }

    private static void AmbiguousReplacement(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-ambiguous-replace");
        string directory = Path.Combine(scratch.Root, "store");
        string ordinary = Path.Combine(directory, "broker-state.json");
        Guid peer = Guid.NewGuid(), privateId = Guid.NewGuid();
        var clock = new ToolFixture.ManualClock();
        using (var current = new BrokerStore(directory, clock: clock))
        {
            current.CommitStageProbe = stage =>
            {
                // Publish the actual preflight bytes and consume the scratch file. The normal replacement
                // then reports failure although the new ordinary snapshot reached disk.
                if (stage == "snapshot-replace") File.Move(ordinary + ".next", ordinary, overwrite: true);
            };
            bool error = false;
            try { current.AuthorizePeer(new(peer, "Synthetic peer", "https://192.0.2.7/", new string('E', 64), clock.GetUtcNow())); }
            catch (IOException) { error = true; }
            check(error && MustReopen(current),
                "ADMISSION_AMBIGUOUS_PUBLIC: an unstaged ordinary replacement with a changed destination requires reopen");
        }
        using (var current = new BrokerStore(directory, clock: clock))
        {
            if (current.Peers().Single().BrokerId != peer) throw new InvalidOperationException("The published synthetic peer was lost.");
            var sender = Register(current, "sender", clock).Address;
            var target = Register(current, "target", clock).Address;
            current.Send(sender, target, privateId, "Private receipt", null, 0, current.BrokerId, SenderPrincipal.Unverified);
            bool error = false;
            string mailbox = Path.Combine(directory, "broker-private-mail.json");
            var before = File.ReadAllBytes(mailbox);
            using (var held = new FileStream(mailbox, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { current.RecordRecipientReceipt(privateId, target, current.BrokerId, MessageStatus.Delivered, SenderPrincipal.BrokerToken); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error = true; }
            }
            check(error && !MustReopen(current) && File.ReadAllBytes(mailbox).SequenceEqual(before) &&
                current.FindReceipt(privateId) is { InPrivateMailbox: true, Status: MessageStatus.Accepted },
                "PRIVATE_FILE_INTACT: a denied private-only replacement leaves the original receipt readable without reopening");
            check(current.RecordRecipientReceipt(privateId, target, current.BrokerId, MessageStatus.Delivered, SenderPrincipal.BrokerToken)
                .Status == MessageStatus.Delivered, "PRIVATE_FILE_RETRY: the same store can commit the recipient receipt after the lock is released");
        }
        using var reopened = new BrokerStore(directory, clock: clock);
        check(reopened.Peers().Single().BrokerId == peer && reopened.FindReceipt(privateId) is { InPrivateMailbox: true, Status: MessageStatus.Delivered },
            "ADMISSION_AMBIGUOUS_RELOAD: reopening reads the published public change and the retried private settlement");
    }

    private static bool MustReopen(BrokerStore store)
    {
        try { _ = store.BrokerId; }
        catch (IOException error) when (error.Message == "Reopen the broker store to recover an interrupted publication.") { return true; }
        return false;
    }

    private static bool WriteDenied(Action write)
    {
        try { write(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
        return false;
    }

    private static void StagedReplaceRecovery(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-private-stage-replace");
        string folder = Path.Combine(scratch.Root, "store");
        string staged = Path.Combine(folder, "broker-publishing.json");
        var clock = new ToolFixture.ManualClock();
        Guid retry = Guid.NewGuid(), interrupted = Guid.NewGuid();
        using (var store = new BrokerStore(folder, clock: clock))
        {
            var from = Register(store, "sender", clock).Address;
            var to = Register(store, "reader", clock).Address;
            MessageReceipt Send(Guid id) => store.Send(from, to, id, "Staged private write", null, 0, store.BrokerId, SenderPrincipal.BrokerToken);
            FileStream? held = null;
            store.CommitStageProbe = stage => {
                if (stage == "private-file-ready" && File.Exists(staged + ".next"))
                    held = File.Open(staged + ".next", FileMode.Open, FileAccess.Read, FileShare.Read);
            };
            bool denied;
            try { denied = WriteDenied(() => Send(retry)); }
            finally { store.CommitStageProbe = null; held?.Dispose(); }
            check(held is not null && denied && !File.Exists(staged) && !MustReopen(store) && store.FindReceipt(retry) is null &&
                Send(retry).Status == MessageStatus.Accepted && !File.Exists(staged),
                "PRIVATE_FILE_STAGING_ABSENT: a failed first publication leaves no batch and the same verified send can retry");
            store.CommitStageProbe = stage => {
                if (stage == "private-file-ready" && File.Exists(staged + ".next")) File.Move(staged + ".next", staged);
            };
            check(WriteDenied(() => Send(interrupted)) && File.Exists(staged) && MustReopen(store),
                "PRIVATE_FILE_STAGING_PUBLISHED: a consumed replacement and newly present batch require reopen");
        }
        using var rebuilt = new BrokerStore(folder, clock: clock);
        check(rebuilt.FindReceipt(retry)?.Status == MessageStatus.Accepted &&
            rebuilt.FindReceipt(interrupted) is { InPrivateMailbox: true, IncompletePublication: true } && !File.Exists(staged),
            "PRIVATE_FILE_STAGING_RECOVERED: reopening recovers the interrupted verified batch and retires its file");
    }

    private static void UnknownPrivateReplacement(Action<bool, string> check)
    {
        foreach (bool readable in new[] { true, false })
        {
            using var scratch = OwnedScratch.Create(readable ? "sender-private-changed" : "sender-private-unreadable");
            string folder = Path.Combine(scratch.Root, "store");
            string file = Path.Combine(folder, "broker-private-mail.json");
            var clock = new ToolFixture.ManualClock();
            Guid id = Guid.NewGuid();
            BrokerSession reader;
            using (var seed = new BrokerStore(folder, clock: clock))
            {
                var from = Register(seed, "sender", clock);
                reader = Register(seed, "reader", clock);
                seed.Send(from.Address, reader.Address, id, "Private bytes", null, 0, seed.BrokerId, SenderPrincipal.Unverified);
            }
            using var store = new BrokerStore(folder, clock: clock);
            store.Register(reader);
            var before = File.ReadAllBytes(file);
            if (readable)
            {
                bool intact;
                using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    intact = WriteDenied(() => store.RecordRecipientReceipt(id, reader.Address, store.BrokerId, MessageStatus.Delivered, SenderPrincipal.BrokerToken));
                check(intact && !MustReopen(store) && store.FindReceipt(id)?.Status == MessageStatus.Accepted,
                    "PRIVATE_FILE_LOADED_INTACT: the validated snapshot read during startup proves an intact failed replacement");
                string original = File.ReadAllText(file);
                string changed = original.Replace("Private bytes", "Private BYTES", StringComparison.Ordinal);
                if (changed == original) throw new InvalidOperationException("Missing private payload in the fixture.");
                File.WriteAllText(file, changed);
                if (new FileInfo(file).Length != before.Length) throw new InvalidOperationException("Expected an equal-length replacement.");
            }
            bool denied;
            using (var held = File.Open(file, FileMode.Open, FileAccess.Read, readable ? FileShare.Read : FileShare.None))
                denied = WriteDenied(() => store.RecordRecipientReceipt(id, reader.Address, store.BrokerId, MessageStatus.Delivered, SenderPrincipal.BrokerToken));
            check(denied && MustReopen(store), readable
                ? "PRIVATE_FILE_CHANGED: equal-length bytes different from the loaded generation require reopen"
                : "PRIVATE_FILE_UNREADABLE: a destination the broker cannot read after a failed replacement requires reopen");
        }
    }

    private static void MissingPrivateReplacement(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-private-missing");
        string folder = Path.Combine(scratch.Root, "store");
        string file = Path.Combine(folder, "broker-private-mail.json");
        string saved = Path.Combine(scratch.Root, "previous-mail.json");
        var clock = new ToolFixture.ManualClock();
        Guid id = Guid.NewGuid();
        BrokerMessage original;
        bool requiresReopen;
        using (var store = new BrokerStore(folder, clock: clock))
        {
            var sender = Register(store, "sender", clock).Address;
            var reader = Register(store, "reader", clock).Address;
            original = store.Send(sender, reader, id, "Committed private mail", null, 0, store.BrokerId, SenderPrincipal.Unverified).Message;
            FileStream? held = null;
            store.CommitStageProbe = stage => {
                if (stage != "private-file-ready" || !File.Exists(file + ".next")) return;
                File.Move(file, saved);
                held = File.Open(file + ".next", FileMode.Open, FileAccess.Read, FileShare.Read);
            };
            bool denied;
            try { denied = WriteDenied(() => store.RecordRecipientReceipt(id, reader, store.BrokerId, MessageStatus.Delivered, SenderPrincipal.BrokerToken)); }
            finally { store.CommitStageProbe = null; held?.Dispose(); }
            requiresReopen = held is not null && denied && !File.Exists(file) && File.Exists(file + ".next") && MustReopen(store);
        }
        File.Move(saved, file);
        using var reopened = new BrokerStore(folder, clock: clock);
        check(requiresReopen && reopened.FindReceipt(id) is { InPrivateMailbox: true, Status: MessageStatus.Accepted } prior && prior.Message == original,
            "PRIVATE_FILE_PREVIOUS_NOW_MISSING: losing a committed private file requires reopen and restoring it recovers the original receipt");
    }

    private static void AmendmentReplaceRecovery(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-private-amendment-replace");
        string folder = Path.Combine(scratch.Root, "store");
        string file = Path.Combine(folder, "broker-amendments-v1.json");
        var clock = new ToolFixture.ManualClock();
        using var store = new BrokerStore(folder, clock: clock);
        var from = Register(store, "sender", clock).Address;
        var to = Register(store, "reader", clock).Address;
        var original = store.Send(from, to, Guid.NewGuid(), "Original", null, 0, store.BrokerId, SenderPrincipal.BrokerToken);
        MessageReceipt Correct(Guid id) => store.Send(from, to, id, "Correction", null, 0, store.BrokerId,
            new LocalSenderAssessment(SenderPrincipal.BrokerToken), original.Message.Id);
        var prior = Correct(Guid.NewGuid());
        var before = File.ReadAllBytes(file);
        Guid id = Guid.NewGuid();
        bool denied;
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read)) denied = WriteDenied(() => Correct(id));
        check(denied && !MustReopen(store) && File.ReadAllBytes(file).SequenceEqual(before) && store.FindReceipt(id) is null &&
            store.FindReceipt(prior.Message.Id)?.Message == prior.Message && Correct(id).Message.AmendsMessageId == original.Message.Id,
            "PRIVATE_FILE_AMENDMENT_INTACT: an uncommitted correction can retry against the original versioned store");
    }

    private static void AmendmentPruneRecovery(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-amendment-prune-recovery");
        string folder = Path.Combine(scratch.Root, "current");
        string older = Directory.CreateDirectory(Path.Combine(scratch.Root, "ordinary")).FullName;
        string ledger = Path.Combine(folder, "broker-amendments-v1.json");
        var clock = new ToolFixture.ManualClock();
        Guid originalId = Guid.NewGuid(), collision = Guid.NewGuid(), child = Guid.NewGuid();
        BrokerSession sender, reader;
        using (var seed = new BrokerStore(folder, clock: clock))
        {
            sender = Register(seed, "sender", clock); reader = Register(seed, "reader", clock);
            seed.Send(sender.Address, reader.Address, originalId, "Paired histories", null, 0, seed.BrokerId, SenderPrincipal.BrokerToken);
            File.Copy(Path.Combine(folder, "broker-state.json"), Path.Combine(older, "broker-state.json"));
            seed.Send(sender.Address, reader.Address, collision, "Short correction", null, 1, seed.BrokerId,
                new LocalSenderAssessment(SenderPrincipal.BrokerToken), originalId);
        }
        using (var ordinary = new BrokerStore(older, clock: clock))
        {
            ordinary.Register(sender); ordinary.Register(reader);
            ordinary.Send(sender.Address, reader.Address, collision, "Longer ordinary record", null, 90, ordinary.BrokerId, SenderPrincipal.BrokerToken);
        }
        File.Copy(Path.Combine(older, "broker-state.json"), Path.Combine(folder, "broker-state.json"), overwrite: true);
        using var store = new BrokerStore(folder, clock: clock);
        store.Register(sender); store.Register(reader);
        MessageReceipt Correct() => store.Send(sender.Address, reader.Address, child, "Another correction", null, 0, store.BrokerId,
            new LocalSenderAssessment(SenderPrincipal.BrokerToken), originalId);
        var before = File.ReadAllBytes(ledger);
        var elapsed = TimeSpan.FromDays(1) + TimeSpan.FromMinutes(2);
        // Move past retention for the write and return to the previous time before inspecting the live store.
        bool advanced = false, denied;
        store.CommitStageProbe = stage =>
        {
            if (stage == "snapshot-write" && !advanced) { clock.Advance(elapsed); advanced = true; }
        };
        try
        {
            using var held = File.Open(ledger, FileMode.Open, FileAccess.Read, FileShare.Read);
            denied = WriteDenied(() => Correct());
        }
        finally
        {
            store.CommitStageProbe = null;
            if (advanced) clock.Advance(-elapsed);
        }
        check(advanced && denied && !MustReopen(store) && before.SequenceEqual(File.ReadAllBytes(ledger)) &&
            store.SenderVerificationDiagnostic?.Contains("broker-amendments-v1.json", StringComparison.Ordinal) == true &&
            Correct().Message.Id == child && File.ReadAllText(ledger).Contains("Short correction", StringComparison.Ordinal),
            "PRIVATE_FILE_PRUNE_INTACT: after a failed amendment prune the retained conflict can still be read and republished before its deadline");
    }

    private static void RecoverInterruptedStatus(Action<bool, string> check)
    {
        var clock = new ToolFixture.ManualClock();
        var now = clock.GetUtcNow();
        Guid broker = Guid.NewGuid();
        var message = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, new(broker, "sender", Guid.NewGuid()),
            new(broker, "recipient", Guid.NewGuid()), "Synthetic historical receipt", now, now.AddHours(1));
        bool recovered = new[] { MessageStatus.Submitting, MessageStatus.Submitted }.All(status =>
        {
            var original = new MessageReceipt(message, status, now, Attempts: 1);
            var result = BrokerStore.RecoverReceiptOnOpen(original, conflicted: true, peerRemoved: false, now.AddMinutes(1));
            return result.Message == original.Message && result.Attempts == 1 &&
                result is { Status: MessageStatus.Uncertain, Reason: "restart_during_submission" };
        });
        var pending = new MessageReceipt(message, MessageStatus.Accepted, now);
        check(recovered && BrokerStore.RecoverReceiptOnOpen(pending, conflicted: true, peerRemoved: false, now) == pending,
            "ADMISSION_CONFLICT_RESTART: interrupted read-only receipts release their recipient without another submission");
    }

    private static void ConflictRetention(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("sender-conflict-retention");
        string directory = Path.Combine(scratch.Root, "store");
        var clock = new ToolFixture.ManualClock();
        Guid peer = Guid.NewGuid(), id = Guid.NewGuid(), interrupted = Guid.NewGuid();
        var seedTime = clock.GetUtcNow();
        BrokerSession sender, target;
        using (var current = new BrokerStore(directory, clock: clock))
        {
            sender = Register(current, "sender", clock); target = Register(current, "target", clock);
            current.AuthorizePeer(new(peer, "Fixture", "https://192.0.2.7/", new string('D', 64), clock.GetUtcNow()));
            current.Send(sender.Address, target.Address, id, "Private variant", null, 1, current.BrokerId, SenderPrincipal.Unverified);
            current.Send(sender.Address, target.Address, interrupted, "Private interrupted variant", null, 3, current.BrokerId, SenderPrincipal.Unverified);
        }
        using (var old = new Older.BrokerStore(directory, clock: clock))
        {
            var now = clock.GetUtcNow();
            old.Register(new(OlderAddress(target.Address), "Fixture", "synthetic",
                Older.SessionCapabilities.Receive | Older.SessionCapabilities.WakeIdle | Older.SessionCapabilities.Reply,
                Older.SessionActivity.Idle, now.AddMinutes(1)));
            old.Accept(new(interrupted, interrupted, null, new(peer, "earlier-peer-sender", Guid.NewGuid()), OlderAddress(target.Address),
                "Ordinary interrupted variant", now, now.AddHours(23)), peer);
            if (old.BeginDelivery()?.Message.Id != interrupted) throw new InvalidOperationException("Expected an interrupted old claim.");
            old.Accept(new(id, id, null, new(peer, "peer-sender", Guid.NewGuid()), OlderAddress(target.Address),
                "Ordinary variant", now, now.AddHours(23)), peer);
        }
        clock.Advance(TimeSpan.FromMinutes(4));
        using (var current = new BrokerStore(directory, clock: clock))
        {
            current.RevokePeer(peer);
            var recovered = current.FindReceiptWithText(interrupted);
            current.Register(sender with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
            current.Register(target with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
            var next = current.Send(sender.Address, target.Address, Guid.NewGuid(), "Independent delivery", null, 0, current.BrokerId, SenderPrincipal.BrokerToken);
            check(recovered is { Status: MessageStatus.Uncertain, Attempts: 1, Reason: "restart_during_submission" } &&
                current.FindReceipt(interrupted)?.Reason == "sender_identity_conflict" && current.BeginDeliveryClaim()?.Message.Id == next.Message.Id,
                "ADMISSION_CONFLICT_OPEN: reopening an interrupted conflicting receipt releases its recipient while preserving the read-only conflict");
            // Complete the independent claim so its restart recovery cannot commit and prune the conflict file.
            current.RecordRecipientReceipt(next.Message.Id, target.Address, current.BrokerId, MessageStatus.Delivered);
            var ordinary = current.Messages(target.Address).Single(r => r.Message.Id == id);
            string variants = Path.Combine(directory, "broker-mail-conflicts.json");
            check(ordinary is { Status: MessageStatus.Accepted, Reason: "sender_identity_conflict", Message.Text: "Ordinary variant" } &&
                File.ReadAllText(variants).Contains("Private variant", StringComparison.Ordinal) &&
                current.SenderVerificationDiagnostic?.Contains("broker-mail-conflicts.json", StringComparison.Ordinal) == true,
                "ADMISSION_CONFLICT_GRACE: an already-expired private variant is recoverable while its ordinary counterpart stays read-only through peer revocation");
            var before = File.ReadAllBytes(variants);
            // Only the one-minute variant has crossed its 24-hour retention deadline.
            clock.Advance(seedTime.AddDays(1).AddMinutes(2) - clock.GetUtcNow());
            var another = new PeerTrust(Guid.NewGuid(), "Synthetic probe", "https://192.0.2.8/", new string('E', 64), clock.GetUtcNow());
            bool denied;
            using (File.Open(variants, FileMode.Open, FileAccess.Read, FileShare.Read))
                denied = WriteDenied(() => current.AuthorizePeer(another));
            check(denied && !MustReopen(current) && File.ReadAllBytes(variants).SequenceEqual(before) &&
                current.Peers().All(row => row.BrokerId != another.BrokerId),
                "PRIVATE_FILE_CONFLICT_INTACT: a refused conflict-file prune keeps the published rows and the same store available");
            current.AuthorizePeer(another);
            string livePruned = File.ReadAllText(variants);
            check(current.Peers().Any(row => row.BrokerId == another.BrokerId) &&
                !livePruned.Contains("Private variant", StringComparison.Ordinal) && livePruned.Contains("Private interrupted variant", StringComparison.Ordinal),
                "PRIVATE_FILE_CONFLICT_RETRY: releasing the file permits both pruning and the original commit");
        }
        // The three-minute variant expires while the store is closed. Read the file before calling any other store operation.
        clock.Advance(TimeSpan.FromMinutes(2));
        using var reopened = new BrokerStore(directory, clock: clock);
        string afterOpen = File.ReadAllText(Path.Combine(directory, "broker-mail-conflicts.json"));
        string? diagnostic = reopened.SenderVerificationDiagnostic;
        check(diagnostic?.Contains("retention period has ended", StringComparison.Ordinal) == true &&
            !diagnostic.Contains("broker-mail-conflicts.json", StringComparison.Ordinal) &&
            !afterOpen.Contains("Private variant", StringComparison.Ordinal) && !afterOpen.Contains("Private interrupted variant", StringComparison.Ordinal),
            "ADMISSION_CONFLICT_PURGED: after the private grace period Status identifies the still-conflicted ID without claiming that its private payload is recoverable");
    }
}
