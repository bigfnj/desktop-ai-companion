using AgentBroker.Core;

// Lane attach-pairing R5 (Codex D's cold review of R4, HIGH): BrokerStore.AcceptIfCompleted answers a peer's forward from the
// record its ONE lookup found, and never admits. A stepping clock moves the store's Now 2 s forward right after the call's first
// clock read, across a compacted record's retention boundary, so a second lookup in the same call would miss the record and
// admit the forward fresh. Each label names the rule a hygiene recipe (attachment-r5-store-*) breaks. Stores of their own under
// root.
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
