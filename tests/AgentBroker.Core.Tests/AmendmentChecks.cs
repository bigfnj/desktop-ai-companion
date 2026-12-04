using AgentBroker.Core;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class AmendmentChecks
{
    public static int Run(string root)
    {
        int passed = 0;
        void Check(bool ok, string witness)
        {
            if (!ok) throw new InvalidOperationException(witness);
            Console.WriteLine("WITNESS: " + witness);
            passed++;
        }
        void Refused(string code, Action action, string witness)
        {
            try { action(); }
            catch (BrokerException e) { Check(e.Code == code, witness); return; }
            throw new InvalidOperationException(witness);
        }
        var clock = new TestClock();
        var path = Path.Combine(root, "amendment-round-trip");
        var principal = new LocalSenderAssessment(SenderPrincipal.StdioOrigin);
        var limits = new BrokerLimits(MaximumMessages: 3, MaximumTombstones: 4);
        BrokerSession Participant(BrokerStore store, string id) => new(new(store.BrokerId, id, Guid.NewGuid()),
            id, "synthetic", SessionCapabilities.Receive | SessionCapabilities.Reply, SessionActivity.Idle, clock.GetUtcNow().AddMinutes(1));
        BrokerSession sender, receiver, other;
        BrokerMessage original, child, ordinary;
        MessageReceipt Send(BrokerStore store, SessionAddress from, SessionAddress to, Guid id, string text, Guid? predecessor = null,
            Guid? conversation = null, int ttl = 60) => store.Send(from, to, id, text, conversation, ttl, store.BrokerId, principal, predecessor);

        using (var store = new BrokerStore(path, limits, clock))
        {
            sender = Participant(store, "synthetic-sender"); receiver = Participant(store, "synthetic-recipient");
            other = Participant(store, "synthetic-other");
            store.Register(sender); store.Register(receiver); store.Register(other);
            original = Send(store, sender.Address, receiver.Address, Guid.NewGuid(), "First draft").Message;
            child = Send(store, sender.Address, receiver.Address, Guid.NewGuid(), "The meeting is on Thursday", original.Id, ttl: 120).Message;
            Check(child.AmendsMessageId == original.Id && child.ConversationId == original.ConversationId &&
                child.ReplyTo is null && child.RemainingReplies == original.RemainingReplies &&
                store.FindReceipt(original.Id) is { Status: MessageStatus.Accepted } originalReceipt && originalReceipt.Message == original,
                "AMENDMENT_INDEPENDENT_RECEIPT_AND_BUDGET");
            Refused("amendment_predecessor_mismatch", () => Send(store, other.Address, receiver.Address, Guid.NewGuid(), "Another author", original.Id),
                "AMENDMENT_SENDER_MISMATCH");
            Refused("amendment_predecessor_mismatch", () => Send(store, sender.Address, other.Address, Guid.NewGuid(), "Another recipient", original.Id),
                "AMENDMENT_RECIPIENT_MISMATCH");
            Refused("amendment_predecessor_mismatch", () => Send(store, sender.Address, receiver.Address, Guid.NewGuid(), "Another topic", original.Id, Guid.NewGuid()),
                "AMENDMENT_CONVERSATION_MISMATCH");
            Refused("amendment_predecessor_unavailable", () => Send(store, sender.Address, receiver.Address, Guid.NewGuid(), "Missing predecessor", Guid.NewGuid()),
                "AMENDMENT_PREDECESSOR_REQUIRED");
            Refused("message_id_collision", () => Send(store, sender.Address, receiver.Address, child.Id, child.Text), "AMENDMENT_LINK_REQUIRED_ON_RETRY");
            ordinary = Send(store, sender.Address, receiver.Address, Guid.NewGuid(), "A later ordinary message",
                conversation: original.ConversationId).Message;
            Refused("message_limit", () => Send(store, sender.Address, receiver.Address, Guid.NewGuid(), "Over capacity", original.Id),
                "AMENDMENT_COMBINED_FULL_LIMIT");
            Check(ordinary.ConversationId == child.ConversationId && !JsonSerializer.Serialize(ordinary).Contains("AmendsMessageId", StringComparison.OrdinalIgnoreCase),
                "AMENDMENT_ORDINARY_WIRE_SHAPE");
            var readableFiles = Directory.GetFiles(path).Where(file => Path.GetExtension(file) is ".json" or ".jsonl").ToArray();
            Check(readableFiles.Any(file => Path.GetFileName(file) == "broker-amendments-v1.json" && File.ReadAllText(file).Contains(child.Text)) &&
                readableFiles.Where(file => Path.GetFileName(file) != "broker-amendments-v1.json").All(file =>
                    !File.ReadAllText(file).Contains(child.Text) && !File.ReadAllText(file).Contains("AmendsMessageId", StringComparison.OrdinalIgnoreCase)),
                "AMENDMENT_PAYLOAD_ONLY_IN_VERSIONED_STORE");
        }
        BrokerStore ReopenLinkedSnapshot()
        {
            try { return new BrokerStore(path, limits, clock); }
            catch (InvalidDataException error) { throw new InvalidOperationException("AMENDMENT_REFERENCE_ROUND_TRIP", error); }
        }
        using (var store = ReopenLinkedSnapshot())
        {
            var restored = store.FindReceipt(child.Id);
            Check(restored?.Message == child && restored.Message.AmendsMessageId == original.Id &&
                store.FindReceipt(original.Id)?.Message == original &&
                store.Messages(receiver.Address).Select(r => r.Message.Id).SequenceEqual(new[] { original.Id, child.Id, ordinary.Id }),
                "AMENDMENT_REFERENCE_ROUND_TRIP");
            Check(Send(store, sender.Address, receiver.Address, child.Id, child.Text, original.Id).Message == child,
                "AMENDMENT_IDEMPOTENT_RESTART");
            store.Register(sender); store.Register(receiver);
            store.RecordRecipientReceipt(child.Id, receiver.Address, store.BrokerId, MessageStatus.Delivered, SenderPrincipal.StdioOrigin);
            Check(store.FindReceipt(child.Id) is { Message.Text.Length: 0, Message.AmendsMessageId: { } link } && link == original.Id &&
                !File.ReadAllText(Path.Combine(path, "broker-amendments-v1.json")).Contains(child.Text), "AMENDMENT_TOMBSTONE_DROPS_TEXT");
            store.RecordRecipientReceipt(original.Id, receiver.Address, store.BrokerId, MessageStatus.Delivered, SenderPrincipal.StdioOrigin);
            var second = Send(store, sender.Address, receiver.Address, Guid.NewGuid(), "Earlier record is compacted", original.Id);
            Check(second.Message.AmendsMessageId == original.Id, "AMENDMENT_ACCEPTS_RETAINED_TOMBSTONE");
            Refused("message_limit", () => Send(store, sender.Address, receiver.Address, Guid.NewGuid(), "Another ordinary message"),
                "AMENDMENT_COMBINED_HISTORY_LIMIT");
        }
        clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(61));
        using (var store = new BrokerStore(path, limits, clock))
        {
            store.Register(sender with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
            store.Register(receiver with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
            Check(Send(store, sender.Address, receiver.Address, child.Id, child.Text, original.Id).Message == child,
                "AMENDMENT_CHILD_RETRY_AFTER_PREDECESSOR_RETENTION");
            Refused("message_id_collision", () => Send(store, sender.Address, receiver.Address, child.Id, child.Text, Guid.NewGuid()),
                "AMENDMENT_TOMBSTONE_CHANGED_LINK_REFUSED");
            Refused("amendment_predecessor_unavailable", () => Send(store, sender.Address, receiver.Address, Guid.NewGuid(), "After expiry", original.Id),
                "AMENDMENT_FRESH_SEND_AFTER_PREDECESSOR_RETENTION");
        }
        CheckFailedWrite();
        CheckRestrictedStorage();
        CheckPartialPrivateWrite();
        CheckPartialStagedWrite();
        CheckLocalEvidenceOutage();
        CheckPairedRefusalNotices();
        CheckLocalMismatchNotice();
        CheckMissingPeerReplies();
        CheckPeerRetention();
        CheckReleaseAtDeadline();
        CheckEvidenceRecovery();
        CheckProofWriteFailure();
        CheckNoticeRecovery();
        CheckRollbackCollision();
        return passed;

        void CheckFailedWrite()
        {
            string directory = Path.Combine(root, "amendment-write-retry");
            string scratchFile = Path.Combine(directory, "broker-amendments-v1.json.next");
            Guid pendingId = Guid.NewGuid();
            BrokerSession author, reader;
            BrokerMessage first;
            using (var store = new BrokerStore(directory, clock: clock))
            {
                author = Participant(store, "author"); reader = Participant(store, "reader");
                store.Register(author); store.Register(reader);
                first = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Written original").Message;
                Directory.CreateDirectory(scratchFile);
                bool writeFailed = false;
                try { Send(store, author.Address, reader.Address, pendingId, "Retry after write", first.Id); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { writeFailed = true; }
                Check(writeFailed && !File.Exists(Path.Combine(directory, "broker-amendments-v1.json")) &&
                    !File.ReadAllText(Path.Combine(directory, "broker-state.json")).Contains("Retry after write"),
                    "AMENDMENT_WRITE_FAILURE_NOT_PUBLISHED");
                Directory.Delete(scratchFile);
                try
                {
                    Check(store.FindReceipt(first.Id)?.Message == first && store.FindReceipt(pendingId) is null,
                        "AMENDMENT_FAILED_WRITE_KEEPS_STORE_OPEN");
                }
                catch (IOException error)
                { throw new InvalidOperationException("AMENDMENT_FAILED_WRITE_KEEPS_STORE_OPEN", error); }
            }
            clock.Advance(TimeSpan.FromSeconds(15));
            using var reopened = new BrokerStore(directory, clock: clock);
            reopened.Register(author); reopened.Register(reader);
            MessageReceipt retry;
            try { retry = Send(reopened, author.Address, reader.Address, pendingId, "Retry after write", first.Id); }
            catch (IOException error) { throw new InvalidOperationException("AMENDMENT_WRITE_FAILURE_EXACT_RETRY", error); }
            Check(retry.Message.AmendsMessageId == first.Id && retry.CanActuate && retry.Principal == SenderPrincipal.StdioOrigin &&
                reopened.Messages(reader.Address).Count == 2,
                "AMENDMENT_WRITE_FAILURE_EXACT_RETRY");
        }

        void CheckRestrictedStorage()
        {
            string directory = Path.Combine(root, "amendment-private-storage");
            BrokerMessage manual, protectedChild;
            using (var store = new BrokerStore(directory, clock: clock))
            {
                var author = Participant(store, "manual-author"); var reader = Participant(store, "manual-reader");
                store.Register(author); store.Register(reader);
                var unverified = new LocalSenderAssessment(SenderPrincipal.Unverified);
                var ordinary = store.Send(author.Address, reader.Address, Guid.NewGuid(), "Private ordinary fixture", null, 5,
                    store.BrokerId, unverified);
                manual = store.Send(author.Address, reader.Address, Guid.NewGuid(), "Private amendment fixture", null, 5,
                    store.BrokerId, unverified, ordinary.Message.Id).Message;
                protectedChild = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Protected amendment fixture", ordinary.Message.Id).Message;
                string privatePath = Path.Combine(directory, "broker-private-mail.json");
                var privateFile = File.Exists(privatePath) ? File.ReadAllText(privatePath) : "";
                Check(privateFile.Contains(ordinary.Message.Text) && !privateFile.Contains(manual.Text) && !privateFile.Contains(protectedChild.Text),
                    "AMENDMENT_RESTRICTED_FILE_OWNERSHIP");
            }
            using var reopened = new BrokerStore(directory, clock: clock);
            Check(reopened.FindReceipt(manual.Id) is { InPrivateMailbox: true, CanActuate: false } m && m.Message == manual &&
                reopened.FindReceipt(protectedChild.Id) is { ProtectedConversation: true, CanActuate: false } p && p.Message == protectedChild,
                "AMENDMENT_RESTRICTED_REOPEN");
        }

        void CheckPartialPrivateWrite()
        {
            string directory = Path.Combine(root, "amendment-partial-private-write");
            BrokerMessage ordinary, correction;
            using (var store = new BrokerStore(directory, clock: clock))
            {
                var author = Participant(store, "private-write-author"); var reader = Participant(store, "private-write-reader");
                store.Register(author); store.Register(reader);
                var manual = new LocalSenderAssessment(SenderPrincipal.Unverified);
                ordinary = store.Send(author.Address, reader.Address, Guid.NewGuid(), "Temporary ordinary fixture", null, 1,
                    store.BrokerId, manual).Message;
                correction = store.Send(author.Address, reader.Address, Guid.NewGuid(), "Temporary linked fixture", null, 1,
                    store.BrokerId, manual, ordinary.Id).Message;
                var publicPath = Path.Combine(directory, "broker-state.json");
                var publicBefore = File.ReadAllBytes(publicPath);
                var privatePath = Path.Combine(directory, "broker-private-mail.json");
                bool hadPrivate = File.ReadAllText(privatePath).Contains(ordinary.Text);
                clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(2));
                bool failed = BlockCorrectionWrite(directory, () => store.Messages(reader.Address));
                Check(failed && NeedsReopen(store) && hadPrivate && !File.ReadAllText(privatePath).Contains(ordinary.Text) &&
                    File.ReadAllText(Path.Combine(directory, "broker-amendments-v1.json")).Contains(correction.Text) &&
                    File.ReadAllBytes(publicPath).SequenceEqual(publicBefore), "AMENDMENT_PARTIAL_PRIVATE_WRITE_REQUIRES_REOPEN");
            }
            using var reopened = new BrokerStore(directory, clock: clock);
            using var saved = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "broker-amendments-v1.json")));
            bool prunedOnDisk = !saved.RootElement.GetProperty("Rows").EnumerateArray().Any(row =>
                row.GetProperty("Id").GetGuid() == correction.Id);
            Check(prunedOnDisk && !File.ReadAllText(Path.Combine(directory, "broker-private-mail.json")).Contains(ordinary.Text) &&
                reopened.FindReceipt(ordinary.Id) is null && reopened.FindReceipt(correction.Id) is null,
                "AMENDMENT_PARTIAL_PRIVATE_WRITE_RECOVERS");
        }

        void CheckPartialStagedWrite()
        {
            string directory = Path.Combine(root, "amendment-partial-staged-write");
            string journal = Path.Combine(directory, "broker-admission.jsonl");
            string publication = Path.Combine(directory, "broker-publishing.json");
            string privatePath = Path.Combine(directory, "broker-private-mail.json");
            string publicPath = Path.Combine(directory, "broker-state.json");
            BrokerMessage correction, ordinary;
            using (var store = new BrokerStore(directory, clock: clock))
            {
                var author = Participant(store, "staged-author"); var reader = Participant(store, "staged-reader");
                store.Register(author); store.Register(reader);
                var first = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Long-lived original");
                correction = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Brief correction", first.Message.Id, ttl: 1).Message;
                using var readOnly = File.Open(journal, FileMode.Open, FileAccess.Read, FileShare.Read);
                var incomplete = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Ordinary retry fixture");
                if (!incomplete.IncompletePublication || !incomplete.InPrivateMailbox)
                    throw new InvalidOperationException("Expected an incomplete ordinary admission for the retry.");
                ordinary = incomplete.Message;
            }
            using (var store = new BrokerStore(directory, clock: clock))
            {
                var publicBefore = File.ReadAllBytes(publicPath);
                var privateBefore = File.ReadAllBytes(privatePath);
                bool freshStage = !File.Exists(publication);
                clock.Advance(TimeSpan.FromMinutes(2));
                // The ordinary retry stages again. Its journal is still read-only, so its persisted
                // private row stays identical. Expiry of the correction needs a separate file write.
                using var readOnly = File.Open(journal, FileMode.Open, FileAccess.Read, FileShare.Read);
                bool failed = BlockCorrectionWrite(directory, () => Send(store, ordinary.Sender, ordinary.Recipient, ordinary.Id, ordinary.Text));
                Check(failed && NeedsReopen(store) && freshStage && File.Exists(publication) &&
                    File.ReadAllText(publication).Contains(ordinary.Text) && File.ReadAllBytes(publicPath).SequenceEqual(publicBefore) &&
                    File.ReadAllBytes(privatePath).SequenceEqual(privateBefore), "AMENDMENT_PARTIAL_STAGED_WRITE_REQUIRES_REOPEN");
            }
            using var reopened = new BrokerStore(directory, clock: clock);
            Check(!File.Exists(publication) && reopened.FindReceipt(correction.Id)?.Status == MessageStatus.Expired &&
                reopened.FindReceipt(ordinary.Id) is { InPrivateMailbox: true, IncompletePublication: true, CanActuate: false,
                    Reason: SenderAdmission.IncompleteReason } recovered && recovered.Message == ordinary,
                "AMENDMENT_PARTIAL_STAGED_WRITE_RECOVERS");
        }

        static bool BlockCorrectionWrite(string directory, Action commit)
        {
            string scratch = Path.Combine(directory, "broker-amendments-v1.json.next");
            Directory.CreateDirectory(scratch);
            try { commit(); return false; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
            finally { Directory.Delete(scratch); }
        }

        static bool NeedsReopen(BrokerStore store)
        {
            try { _ = store.BrokerId; return false; }
            catch (IOException error) { return error.Message == "Reopen the broker store to recover an interrupted publication."; }
        }

        void CheckLocalEvidenceOutage()
        {
            string directory = Path.Combine(root, "amendment-local-evidence-outage");
            using var store = new BrokerStore(directory, clock: clock);
            var author = Participant(store, "local-author"); var reader = Participant(store, "local-reader");
            store.Register(author); store.Register(reader);
            var original = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Local original").Message;
            var id = Guid.NewGuid();
            using (File.Open(Path.Combine(directory, "broker-admission.jsonl"), FileMode.Open, FileAccess.Read, FileShare.None))
                Refused("amendment_evidence_unavailable", () => Send(store, author.Address, reader.Address, id, "Local correction", original.Id),
                    "AMENDMENT_LOCAL_EVIDENCE_OUTAGE_REFUSED");
            Check(store.FindReceipt(id) is null && !File.Exists(Path.Combine(directory, "broker-amendments-v1.json")) &&
                Send(store, author.Address, reader.Address, id, "Local correction", original.Id) is { CanActuate: true } retry &&
                retry.Message.Id == id && retry.Message.AmendsMessageId == original.Id,
                "AMENDMENT_LOCAL_EVIDENCE_RECOVERY_ADMITS_SAME_ID");
        }

        void CheckMissingPeerReplies()
        {
            string directory = Path.Combine(root, "amendment-missing-replies");
            var peer = new PeerTrust(Guid.NewGuid(), "Synthetic peer", "https://192.0.2.3/", new string('B', 64), clock.GetUtcNow());
            var remote = new SessionAddress(peer.BrokerId, "remote-reader", Guid.NewGuid());
            BrokerMessage parent, pending;
            BrokerSession author;
            MessageReceipt PeerAnswer(BrokerStore store, BrokerMessage correction, string reason)
            {
                store.ObserveMailboxPeer(store.CapturePeerAuthorization(peer)!, true);
                var claim = store.BeginDeliveryClaim();
                if (claim?.Message != correction || !store.TryReleaseUnsubmittedClaim(claim, reason, out var released))
                    throw new InvalidOperationException("Expected an outbound correction claim for the peer reply.");
                clock.Advance(TimeSpan.FromMinutes(1));
                return released!;
            }
            using (var store = new BrokerStore(directory, clock: clock))
            {
                store.AuthorizePeer(peer);
                author = Participant(store, "pending-author");
                store.Register(author);
                parent = Send(store, author.Address, remote, Guid.NewGuid(), "Pending original").Message;
                pending = store.Send(author.Address, remote, Guid.NewGuid(), "Mailbox correction", null, 60, store.BrokerId,
                    new LocalSenderAssessment(SenderPrincipal.Unverified), parent.Id).Message;
                using (File.Open(Path.Combine(directory, "broker-admission.jsonl"), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    store.FindReceipt(parent.Id);
                    for (int i = 0; i < 3; i++)
                    {
                        var answer = PeerAnswer(store, pending, "amendment_predecessor_unavailable");
                        if (answer.Status != MessageStatus.Accepted) break;
                    }
                    Check(store.FindReceipt(parent.Id)?.Status == MessageStatus.Accepted &&
                        store.FindReceipt(pending.Id) is { Status: MessageStatus.Accepted, MissingPredecessorReplies: 0 },
                        "AMENDMENT_PENDING_PARENT_PRESERVES_RETRY_BUDGET");
                }
                store.FindReceipt(parent.Id);
                var claim = store.BeginDeliveryClaim();
                if (claim?.Message != parent || !store.TryCompleteDelivery(claim, MessageStatus.Submitted, null, out _))
                    throw new InvalidOperationException("Expected the original to resume after evidence recovery.");
                PeerAnswer(store, pending, "amendment_predecessor_unavailable");
                PeerAnswer(store, pending, "amendment_evidence_unavailable");
            }
            // Each copy starts at the same durable, still-queued correction with one counted reply.
            var checkpoint = Directory.GetFiles(directory).ToDictionary(file => Path.GetFileName(file), File.ReadAllBytes);
            bool CheckSavedCount(int count)
            {
                string copy = Directory.CreateDirectory(Path.Combine(root, "saved-amendment-count-" + count)).FullName;
                foreach (var (name, contents) in checkpoint)
                    File.WriteAllBytes(Path.Combine(copy, name), contents);
                string ledger = Path.Combine(copy, "broker-amendments-v1.json");
                var snapshot = JsonNode.Parse(File.ReadAllText(ledger))!;
                var row = snapshot["Rows"]!.AsArray().Single(item => item!["Id"]!.GetValue<Guid>() == pending.Id)!;
                if (row["MissingPredecessorReplies"]!.GetValue<int>() != 1)
                    throw new InvalidOperationException("Expected a persisted, counted missing-predecessor reply.");
                row["MissingPredecessorReplies"] = count;
                File.WriteAllText(ledger, snapshot.ToJsonString());
                try
                {
                    using (var restored = new BrokerStore(copy, clock: clock))
                    {
                        if (count < 0 || restored.BeginDeliveryClaim()?.Message.Id == pending.Id ||
                            restored.FindReceipt(pending.Id) is not { Status: MessageStatus.Refused, Attempts: 0,
                                Reason: "amendment_predecessor_missing_at_peer" }) return false;
                    }
                    using var again = new BrokerStore(copy, clock: clock);
                    return again.FindReceipt(pending.Id)?.Status == MessageStatus.Refused;
                }
                catch (InvalidDataException error)
                {
                    return count < 0 && error.Message.StartsWith("Amendment storage is incompatible", StringComparison.Ordinal);
                }
            }
            using (var reopened = new BrokerStore(directory, clock: clock))
            {
                var second = PeerAnswer(reopened, pending, "amendment_predecessor_unavailable");
                Check(second is { Status: MessageStatus.Accepted, MissingPredecessorReplies: 2 } &&
                    PeerAnswer(reopened, pending, "amendment_predecessor_unavailable") is
                        { Status: MessageStatus.Refused, Reason: "amendment_predecessor_missing_at_peer" },
                    "AMENDMENT_MISSING_BUDGET_SURVIVES_REOPEN_AND_EVIDENCE_WAIT");
                reopened.Register(author with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
                _ = reopened.BeginDeliveryClaim();
                Check(LocalRefusalNotice(reopened, pending.Id, "amendment_predecessor_missing_at_peer",
                    "Check that the recipient has the earlier message"), "AMENDMENT_MISSING_AT_PEER_NOTICE");
            }
            Check(CheckSavedCount(3) && CheckSavedCount(int.MaxValue), "AMENDMENT_SAVED_MISSING_BUDGET_EXHAUSTED");
            Check(CheckSavedCount(-1), "AMENDMENT_SAVED_NEGATIVE_COUNT_REFUSED");
        }

        void CheckPairedRefusalNotices()
        {
            bool NoticeNamesDecidingBroker(bool local)
            {
                using var store = new BrokerStore(Path.Combine(root, local ? "local-correction-refusal" : "remote-correction-refusal"), clock: clock);
                var peer = new PeerTrust(Guid.NewGuid(), "Synthetic peer", "https://192.0.2.3/", new string('B', 64), clock.GetUtcNow());
                store.AuthorizePeer(peer);
                var author = Participant(store, "notice-author");
                store.Register(author);
                var reader = new SessionAddress(peer.BrokerId, "reader", Guid.NewGuid());
                var original = Send(store, author.Address, reader, Guid.NewGuid(), "Short-lived original", ttl: 1).Message;
                if (!local && (store.BeginDeliveryClaim() is not { } first || first.Message != original ||
                    !store.TryCompleteDelivery(first, MessageStatus.Submitted, null, out _))) return false;
                var child = Send(store, author.Address, reader, Guid.NewGuid(), "Correction", original.Id).Message;
                if (local)
                {
                    clock.Advance(TimeSpan.FromMinutes(2));
                    store.Register(author with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
                }
                else if (store.BeginDeliveryClaim() is not { } submitted || submitted.Message != child ||
                    !store.TryCompleteDelivery(submitted, MessageStatus.Refused, "amendment_predecessor_mismatch", out _)) return false;
                _ = store.BeginDeliveryClaim();
                _ = store.BeginDeliveryClaim();
                if (local)
                    return LocalRefusalNotice(store, child.Id, "amendment_predecessor_not_delivered", "Send a new ordinary message") &&
                        FreshCorrectionFailure(store, author.Address, reader, original.Id) == "amendment_predecessor_not_delivered";
                var notice = store.FindReceipt(BrokerStore.NoticeId(child.Id))?.Message.Text;
                return notice?.Contains($"was refused by the recipient's paired broker {peer.BrokerId} before delivery " +
                    "(amendment_predecessor_mismatch)", StringComparison.Ordinal) == true;
            }
            Check(NoticeNamesDecidingBroker(true) && NoticeNamesDecidingBroker(false), "AMENDMENT_REFUSAL_NOTICE_NAMES_DECIDING_BROKER");
        }

        void CheckLocalMismatchNotice()
        {
            string directory = Path.Combine(root, "amendment-local-mismatch");
            string fork = Directory.CreateDirectory(Path.Combine(root, "amendment-other-conversation")).FullName;
            string state = Path.Combine(directory, "broker-state.json");
            string forkState = Path.Combine(fork, "broker-state.json");
            var peer = new PeerTrust(Guid.NewGuid(), "Synthetic peer", "https://192.0.2.3/", new string('B', 64), clock.GetUtcNow());
            var reader = new SessionAddress(peer.BrokerId, "reader", Guid.NewGuid());
            Guid originalId = Guid.NewGuid();
            BrokerSession author;
            BrokerMessage child;
            using (var store = new BrokerStore(directory, clock: clock))
            {
                store.AuthorizePeer(peer);
                author = Participant(store, "mismatch-author");
                store.Register(author);
                File.Copy(state, forkState);
                Send(store, author.Address, reader, originalId, "First conversation");
                child = Send(store, author.Address, reader, Guid.NewGuid(), "Queued correction", originalId).Message;
            }
            // The ordinary history is rolled back independently of the queued correction's versioned file.
            using (var ordinary = new BrokerStore(fork, clock: clock))
            {
                ordinary.Register(author);
                Send(ordinary, author.Address, reader, originalId, "Other conversation", conversation: Guid.NewGuid());
            }
            File.Copy(forkState, state, overwrite: true);
            using var reopened = new BrokerStore(directory, clock: clock);
            reopened.Register(author);
            _ = reopened.BeginDeliveryClaim();
            _ = reopened.BeginDeliveryClaim();
            Check(reopened.FindReceipt(child.Id) is { Status: MessageStatus.Refused, Attempts: 0, Reason: "amendment_predecessor_mismatch" } &&
                LocalRefusalNotice(reopened, child.Id, "amendment_predecessor_mismatch", "Check the earlier message ID, sender, recipient and conversation"),
                "AMENDMENT_LOCAL_MISMATCH_NOTICE");
        }

        static bool LocalRefusalNotice(BrokerStore store, Guid id, string reason, string advice)
        {
            var text = store.FindReceipt(BrokerStore.NoticeId(id))?.Message.Text;
            return text is not null && text.Contains($"was refused by this broker before delivery ({reason}).", StringComparison.Ordinal) &&
                text.Contains(advice, StringComparison.Ordinal);
        }

        string? FreshCorrectionFailure(BrokerStore store, SessionAddress author, SessionAddress reader, Guid parent)
        {
            try { Send(store, author, reader, Guid.NewGuid(), "A fresh correction", parent); return null; }
            catch (BrokerException error) { return error.Code; }
        }

        void CheckPeerRetention()
        {
            using var store = new BrokerStore(Path.Combine(root, "amendment-peer-retention"), clock: clock);
            var peer = new PeerTrust(Guid.NewGuid(), "Synthetic peer", "https://192.0.2.3/", new string('B', 64), clock.GetUtcNow());
            store.AuthorizePeer(peer);
            var author = Participant(store, "retention-author");
            var reader = new SessionAddress(peer.BrokerId, "reader", Guid.NewGuid());
            store.Register(author);
            var parent = Send(store, author.Address, reader, Guid.NewGuid(), "Short admitted original", ttl: 1).Message;
            var claim = store.BeginDeliveryClaim()!;
            if (claim.Message != parent || !store.TryCompleteDelivery(claim, MessageStatus.Held, null, out _))
                throw new InvalidOperationException("Expected the remote original to be held after submission.");
            clock.Advance(TimeSpan.FromDays(1));
            store.Register(author with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
            var expired = store.FindReceipt(parent.Id);
            MessageReceipt late;
            try { late = Send(store, author.Address, reader, Guid.NewGuid(), "Correction before retention ends", parent.Id); }
            catch (BrokerException error) { throw new InvalidOperationException("AMENDMENT_ATTEMPTED_EXPIRY_REMAINS_ELIGIBLE", error); }
            Check(expired is { Status: MessageStatus.Expired, Attempts: 1 } && late.Status == MessageStatus.Accepted,
                "AMENDMENT_ATTEMPTED_EXPIRY_REMAINS_ELIGIBLE");
            clock.Advance(TimeSpan.FromMinutes(2));
            store.BeginDeliveryClaim();
            Check(store.FindReceipt(parent.Id) is null && store.FindReceipt(late.Message.Id) is
                { Status: MessageStatus.Refused, Reason: "amendment_predecessor_unavailable", Attempts: 0 },
                "AMENDMENT_QUEUED_AFTER_RETENTION_REFUSED");
            store.Register(author with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
            _ = store.BeginDeliveryClaim();
            Check(LocalRefusalNotice(store, late.Message.Id, "amendment_predecessor_unavailable", "Send a new ordinary message") &&
                FreshCorrectionFailure(store, author.Address, reader, parent.Id) == "amendment_predecessor_unavailable",
                "AMENDMENT_UNAVAILABLE_NOTICE");
        }

        void CheckReleaseAtDeadline()
        {
            const string label = "AMENDMENT_RELEASE_AT_DEADLINE_RETAINS_ATTEMPT";
            using var store = new BrokerStore(Path.Combine(root, "amendment-release-at-deadline"), clock: clock);
            var peer = new PeerTrust(Guid.NewGuid(), "Synthetic peer", "https://192.0.2.3/", new string('B', 64), clock.GetUtcNow());
            store.AuthorizePeer(peer);
            var author = Participant(store, "deadline-author");
            var reader = new SessionAddress(peer.BrokerId, "reader", Guid.NewGuid());
            store.Register(author);
            var parent = Send(store, author.Address, reader, Guid.NewGuid(), "Expiring original", ttl: 1).Message;
            var claim = store.BeginDeliveryClaim();
            if (claim?.Message != parent) throw new InvalidOperationException(label);
            clock.Advance(parent.ExpiresAt - clock.GetUtcNow());
            bool released = store.TryReleaseUnsubmittedClaim(claim, "deferred_not_submitted", out var ended);
            store.Register(author with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
            Check(released && ended is { Status: MessageStatus.Expired, Attempts: 1 } &&
                FreshCorrectionFailure(store, author.Address, reader, parent.Id) is null, label);
        }

        void CheckEvidenceRecovery()
        {
            string directory = Path.Combine(root, "amendment-evidence-recovery");
            BrokerMessage pending, second;
            BrokerSession reader;
            using (var store = new BrokerStore(directory, clock: clock))
            {
                var author = Participant(store, "archive-author"); reader = Participant(store, "archive-reader");
                store.Register(author); store.Register(reader);
                var first = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Original before maintenance");
                pending = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Pending through maintenance", first.Message.Id).Message;
                second = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Manually acknowledged", first.Message.Id).Message;
            }
            using (File.Open(Path.Combine(directory, "broker-admission.jsonl"), FileMode.Open, FileAccess.Read, FileShare.None))
            using (var locked = new BrokerStore(directory, clock: clock))
            {
                locked.Register(reader);
                Check(locked.FindReceipt(pending.Id) is { CanActuate: false }, "AMENDMENT_UNAVAILABLE_PROOF_RESTRICTS");
                locked.RecordRecipientReceipt(second.Id, second.Recipient, locked.BrokerId, MessageStatus.Delivered, SenderPrincipal.Unverified);
            }
            using var recovered = new BrokerStore(directory, clock: clock);
            Check(recovered.FindReceipt(pending.Id) is { Principal: SenderPrincipal.StdioOrigin } receipt && receipt.Message == pending,
                "AMENDMENT_VERIFIED_CLASS_SURVIVES_MAINTENANCE");
        }

        void CheckProofWriteFailure()
        {
            string directory = Path.Combine(root, "amendment-proof-write-failure");
            MessageReceipt admitted;
            BrokerSession reader;
            using (var store = new BrokerStore(directory, clock: clock))
            {
                var author = Participant(store, "writer");
                reader = Participant(store, "reader");
                store.Register(author); store.Register(reader);
                var first = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Original for journal check");
                // Existing proof can be read, but the new proof cannot be appended.
                using var journal = File.Open(Path.Combine(directory, "broker-admission.jsonl"), FileMode.Open, FileAccess.Read, FileShare.Read);
                admitted = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Manual inbox fixture", first.Message.Id);
            }
            using var reopened = new BrokerStore(directory, clock: clock);
            reopened.Register(reader);
            Check(admitted is { Status: MessageStatus.Accepted, CanActuate: false, Reason: SenderAdmission.EvidenceReason } &&
                reopened.Messages(reader.Address).Single(r => r.Message.Id == admitted.Message.Id) is { CanActuate: false } recovered &&
                recovered.Message == admitted.Message, "AMENDMENT_SAVED_BEFORE_PROOF_REMAINS_READABLE");
        }

        void CheckNoticeRecovery()
        {
            string directory = Path.Combine(root, "amendment-notice-order");
            BrokerMessage correction;
            BrokerSession author;
            using (var store = new BrokerStore(directory, clock: clock))
            {
                author = Participant(store, "notice-author"); var reader = Participant(store, "notice-reader");
                store.Register(author); store.Register(reader);
                var first = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Original notice fixture");
                correction = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Correction notice fixture", first.Message.Id).Message;
                store.RecordRecipientReceipt(correction.Id, reader.Address, store.BrokerId, MessageStatus.Refused, SenderPrincipal.StdioOrigin);
                Check(!File.ReadAllText(Path.Combine(directory, "broker-state.json")).Contains(BrokerStore.NoticeSessionId) &&
                    store.FindReceipt(correction.Id)?.Status == MessageStatus.Refused, "AMENDMENT_NOTICE_WAITS_FOR_DURABLE_SOURCE");
            }
            using var reopened = new BrokerStore(directory, clock: clock);
            reopened.Register(author);
            _ = reopened.BeginDeliveryClaim();
            Check(reopened.Messages(author.Address).Count(r => r.Message.Sender.SessionId == BrokerStore.NoticeSessionId &&
                r.Message.Text.Contains(correction.Id.ToString("D"))) == 1, "AMENDMENT_NOTICE_RECOVERS_ONCE");
        }

        void CheckRollbackCollision()
        {
            string directory = Path.Combine(root, "amendment-collision");
            string legacy = Path.Combine(root, "amendment-collision-ordinary");
            Directory.CreateDirectory(legacy);
            Guid sharedId = Guid.NewGuid();
            BrokerSession author, reader;
            BrokerMessage original;
            using (var store = new BrokerStore(directory, clock: clock))
            {
                author = Participant(store, "fork-author"); reader = Participant(store, "fork-reader");
                store.Register(author); store.Register(reader);
                original = Send(store, author.Address, reader.Address, Guid.NewGuid(), "Shared original").Message;
                // Both legitimate offline histories begin with the same source record and broker ID.
                File.Copy(Path.Combine(directory, "broker-state.json"), Path.Combine(legacy, "broker-state.json"));
                Send(store, author.Address, reader.Address, sharedId, "Short correction", original.Id, ttl: 1);
            }
            using (var ordinaryStore = new BrokerStore(legacy, clock: clock))
            {
                ordinaryStore.Register(author); ordinaryStore.Register(reader);
                Send(ordinaryStore, author.Address, reader.Address, sharedId, "Different ordinary record", ttl: 90);
            }
            File.Copy(Path.Combine(legacy, "broker-state.json"), Path.Combine(directory, "broker-state.json"), overwrite: true);
            using (var reopened = new BrokerStore(directory, clock: clock))
            {
                reopened.Register(author); reopened.Register(reader);
                Check(reopened.FindReceipt(sharedId) is { Reason: "sender_identity_conflict", Message.Text: "Different ordinary record" } &&
                    reopened.SenderVerificationDiagnostic?.Contains("broker-amendments-v1.json") == true &&
                    File.ReadAllText(Path.Combine(directory, "broker-amendments-v1.json")).Contains("Short correction") &&
                    !reopened.AcceptedForDelivery(reader.Address, 16).Any(row => row.Message.Id == sharedId),
                    "AMENDMENT_ROLLBACK_COLLISION_RETAINED_READ_ONLY");
            }
            clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(2));
            using var aged = new BrokerStore(directory, clock: clock);
            Check(aged.SenderVerificationDiagnostic?.Contains("amendment record's retention period has ended") == true &&
                !File.ReadAllText(Path.Combine(directory, "broker-amendments-v1.json")).Contains("Short correction"),
                "AMENDMENT_CONFLICT_PRUNES_TEXT_BEFORE_LONGER_RECORD");
        }
    }
}
