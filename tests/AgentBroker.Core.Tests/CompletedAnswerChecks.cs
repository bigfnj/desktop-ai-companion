using AgentBroker.Core;

// Lane attach-pairing R5 (Codex D's cold review of R4, HIGH): BrokerStore.AcceptIfCompleted answers a peer's forward from the
// record its ONE lookup found, and never admits. A stepping clock moves the store's Now 2 s forward right after the call's first
// clock read, across a compacted record's retention boundary, so a second lookup in the same call would miss the record and
// admit the forward fresh. Separate stores exercise a submitted record's deadline and retention without the first read
// aging the other store. Each label names the rule a hygiene recipe breaks. All stores are private to this run.
internal static class CompletedAnswerChecks
{
    public static int Run(string root)
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        BrokerSession Session(BrokerStore store, string id) => new(new(store.BrokerId, id, Guid.NewGuid()), id, "synthetic",
            SessionCapabilities.Receive | SessionCapabilities.WakeIdle | SessionCapabilities.Reply, SessionActivity.Idle,
            clock.GetUtcNow().AddMinutes(1), false);
        string Answer(BrokerStore store, BrokerMessage forward, Guid peer)
        {
            try { return store.AcceptIfCompleted(forward, peer, SenderPrincipal.PairedBroker) is { } receipt ? "receipt " + receipt.Status : "null"; }
            catch (BrokerException error) { return error.Code; }
        }

        using (var store = new BrokerStore(Path.Combine(root, "completed-answer-boundary"), clock: clock))
        {
            var author = Session(store, "completed-answer-author");
            var reader = Session(store, "completed-answer-reader");
            store.Register(author); store.Register(reader);
            // This broker's own message, Delivered, so the store keeps it only as a tombstone (text hash, no text) until its
            // retention ends one day after its expiry.
            var own = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, author.Address, reader.Address,
                "Synthetic message this broker sent.", clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(30));
            store.Accept(own, store.BrokerId, SenderPrincipal.SameWindowsUser);
            store.RecordRecipientReceipt(own.Id, reader.Address, store.BrokerId, MessageStatus.Delivered, SenderPrincipal.SameWindowsUser);
            Guid peer = Guid.NewGuid();
            store.AuthorizePeer(new(peer, "Synthetic paired broker", "https://192.0.2.10/", new string('c', 64), clock.GetUtcNow()));
            // One second before that retention ends. The reader registers again, so a fresh admission to it would succeed.
            clock.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromDays(1) - TimeSpan.FromSeconds(1));
            store.Register(reader with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
            bool compacted = store.FindReceiptWithText(own.Id) is null && store.FindReceipt(own.Id) is { Status: MessageStatus.Delivered };
            // A paired broker's forward under the same ID: another sender and another text, valid for a fresh admission.
            BrokerMessage Forward(Guid id) => new(id, Guid.NewGuid(), null, new SessionAddress(peer, "remote", Guid.NewGuid()), reader.Address,
                "Synthetic forward from the paired broker.", clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(30));
            var reused = Forward(own.Id);
            clock.StepAfterNextRead(TimeSpan.FromSeconds(2));
            string boundary = Answer(store, reused, peer);
            bool stepped = clock.Stepped;
            bool nothingAdmitted = store.FindReceiptWithText(own.Id) is null && store.FindReceipt(own.Id) is null;
            if (!(compacted && stepped && boundary == "message_id_collision" && nothingAdmitted))
                Console.WriteLine("OBSERVED: STORE_COMPLETED_ANSWER_ONE_LOOKUP compacted before " + compacted + "; clock stepped inside the call " + stepped +
                    "; answer " + boundary + "; nothing under the ID after " + nothingAdmitted);
            Check(compacted && stepped && boundary == "message_id_collision" && nothingAdmitted,
                "STORE_COMPLETED_ANSWER_ONE_LOOKUP: a completed-only answer looks the message ID up once, so a compacted record whose retention ends during the call is answered as found (message_id_collision), and nothing is admitted under the ID");

            // The same ID after its retention ended, and an ID never used: no record, so null and nothing created.
            string pruned = Answer(store, reused, peer);
            var unused = Forward(Guid.NewGuid());
            string absent = Answer(store, unused, peer);
            bool noneCreated = store.FindReceipt(own.Id) is null && store.FindReceipt(unused.Id) is null;

            // A paired broker's forward whose publication is incomplete (the admission journal held read-only at its admission,
            // then released): null, and it stays incomplete.
            string journal = Path.Combine(root, "completed-answer-boundary", "broker-admission.jsonl");
            var incompleteForward = Forward(Guid.NewGuid());
            MessageReceipt? incomplete = null;
            if (File.Exists(journal))
                using (File.Open(journal, FileMode.Open, FileAccess.Read, FileShare.Read))
                    incomplete = store.Accept(incompleteForward, peer, SenderPrincipal.PairedBroker);
            string held = Answer(store, incompleteForward, peer);
            bool stillIncomplete = incomplete is { IncompletePublication: true } &&
                store.FindReceipt(incompleteForward.Id) is { IncompletePublication: true } && !store.HasCompletedAdmission(incompleteForward.Id);
            bool never = pruned == "null" && absent == "null" && noneCreated && held == "null" && stillIncomplete;
            if (!never)
                Console.WriteLine("OBSERVED: STORE_COMPLETED_ANSWER_NEVER_ADMITS pruned " + pruned + "; unused " + absent + "; none created " + noneCreated +
                    "; journal " + File.Exists(journal) + "; incomplete " + held + ", still incomplete " + stillIncomplete);
            Check(never,
                "STORE_COMPLETED_ANSWER_NEVER_ADMITS: with no record under the ID, or only an incomplete one, a completed-only answer is null and changes nothing: no record is created and an incomplete publication is not promoted");
        }

        using var duplicateFirst = new BrokerStore(Path.Combine(root, "completed-duplicate-first"), clock: clock);
        using var receiptFirst = new BrokerStore(Path.Combine(root, "completed-receipt-first"), clock: clock);
        using var localRetry = new BrokerStore(Path.Combine(root, "completed-local-retry"), clock: clock);
        var remote = new SessionAddress(Guid.NewGuid(), "synthetic-remote", Guid.NewGuid());
        BrokerMessage Submitted(BrokerStore store, bool local, string readerId = "synthetic-reader")
        {
            var reader = Session(store, readerId);
            store.Register(reader);
            SessionAddress sender;
            if (local)
            {
                var author = Session(store, "synthetic-author");
                store.Register(author);
                sender = author.Address;
            }
            else
            {
                store.AuthorizePeer(new(remote.BrokerId, "Synthetic peer", "https://192.0.2.10/", new string('c', 64), clock.GetUtcNow()));
                sender = remote;
            }
            var start = clock.GetUtcNow();
            var message = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, sender, reader.Address, "Synthetic submission.", start, start.AddMinutes(1));
            store.Accept(message, sender.BrokerId, local ? SenderPrincipal.SameWindowsUser : SenderPrincipal.PairedBroker);
            if (store.BeginDelivery() is not { } claim || claim.Message != message ||
                store.CompleteDelivery(claim, MessageStatus.Submitted, "synthetic_submission").Status != MessageStatus.Submitted)
                throw new InvalidOperationException("Synthetic completed-answer fixture did not reach Submitted.");
            return message;
        }
        var duplicate = Submitted(duplicateFirst, local: false);
        var unrelated = Submitted(duplicateFirst, local: false, readerId: "synthetic-unrelated");
        var observed = Submitted(receiptFirst, local: false);
        var ownRetry = Submitted(localRetry, local: true);
        clock.Advance(TimeSpan.FromMinutes(1));

        MessageReceipt? Duplicate() => duplicateFirst.AcceptIfCompleted(duplicate, remote.BrokerId, SenderPrincipal.PairedBroker);
        bool Unconfirmed(MessageReceipt? receipt, BrokerMessage original) =>
            receipt is { Status: MessageStatus.Uncertain, Reason: "receipt_unconfirmed", Attempts: 1 } && receipt.Message == original;
        // Each query goes first at the same instant in its own store; a receipt read cannot age the duplicate's input.
        var firstDuplicate = Duplicate();
        var firstReceipt = receiptFirst.PeerReceiptWithText(observed.Id, remote.BrokerId);
        var firstLocal = localRetry.Accept(ownRetry, localRetry.BrokerId, SenderPrincipal.SameWindowsUser);
        bool coherent = Unconfirmed(firstDuplicate, duplicate) && Unconfirmed(firstReceipt, observed) && Unconfirmed(firstLocal, ownRetry) &&
            duplicateFirst.FindReceiptWithText(duplicate.Id) == firstDuplicate && localRetry.FindReceiptWithText(ownRetry.Id) == firstLocal;
        if (!coherent)
            Console.WriteLine($"OBSERVED: duplicate={firstDuplicate?.Status}/{firstDuplicate?.Reason} receipt={firstReceipt?.Status}/{firstReceipt?.Reason} local={firstLocal.Status}/{firstLocal.Reason}");
        Check(coherent, "STORE_DUPLICATE_SUBMITTED_DEADLINE: the first duplicate, first peer receipt read and first local retry return Uncertain/receipt_unconfirmed at the deadline");

        var untouched = duplicateFirst.ChangeSignal();
        var absentForward = duplicate with { Id = Guid.NewGuid() };
        var miss = duplicateFirst.AcceptIfCompleted(absentForward, remote.BrokerId, SenderPrincipal.PairedBroker);
        Check(miss is null && !untouched.IsCompleted && duplicateFirst.FindReceiptWithText(absentForward.Id) is null &&
            duplicateFirst.FindReceiptWithText(unrelated.Id) is { Status: MessageStatus.Submitted, Reason: "synthetic_submission" },
            "STORE_DUPLICATE_UNKNOWN_ISOLATED: looking up an unknown ID neither commits nor changes an unrelated past-deadline record");

        clock.Advance(TimeSpan.FromDays(1) - TimeSpan.FromTicks(1));
        bool retained = Unconfirmed(Duplicate(), duplicate) && Unconfirmed(receiptFirst.PeerReceiptWithText(observed.Id, remote.BrokerId), observed);
        clock.Advance(TimeSpan.FromTicks(1));
        Check(retained && Duplicate() is null && receiptFirst.PeerReceiptWithText(observed.Id, remote.BrokerId) is null,
            "STORE_DUPLICATE_RETENTION: a full duplicate and a public receipt remain visible one tick before retention ends and both disappear at the cutoff");
        // Send reconstructs its original envelope from this unswept full record before re-entering admission.
        MessageReceipt? unswept = null;
        try
        {
            unswept = localRetry.Send(ownRetry.Sender, ownRetry.Recipient, ownRetry.Id, ownRetry.Text, ownRetry.ConversationId, 1,
                localRetry.BrokerId, SenderPrincipal.SameWindowsUser);
        }
        catch (BrokerException error) { Console.WriteLine("OBSERVED: local Send retry at retention returned " + error.Code); }
        Check(unswept == firstLocal,
            "STORE_LOCAL_RETRY_UNSWEPT: Send returns the same full local receipt until the store sweeps it");
        return passed;
    }

    // Wall time that moves only when told: Advance moves it now; StepAfterNextRead moves it right after the next read, so one
    // store call that reads the clock twice sees two instants.
    private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        private TimeSpan? pending;
        public bool Stepped { get; private set; }
        public override DateTimeOffset GetUtcNow()
        {
            var current = now;
            if (pending is { } step) { now += step; pending = null; Stepped = true; }
            return current;
        }
        public void Advance(TimeSpan by) => now += by;
        public void StepAfterNextRead(TimeSpan by) { pending = by; Stepped = false; }
    }
}
