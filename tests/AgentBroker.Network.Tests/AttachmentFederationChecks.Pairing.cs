using System.Text;
using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Attachments;
using AgentBroker.Worker.Federation;
using AgentBroker.Worker.Security;

// Lane attach-pairing, after its review: pairing is the attachment permission, so the pairing a forward started under must be
// the pairing it is admitted under. These checks change the pairing between real paired nodes at the seams that reach each
// window. Each label has a killing mutation in tests/run_agentbroker_hygiene_mutations.py.
internal static partial class AttachmentFederationChecks
{
    // Review finding 1: the admission check compares the pairing the forward started under with the store's, so a new pairing
    // of the same broker since the pull is refused like a revoke. (a) The same certificate paired again one second later, which
    // the store takes without a revoke; (b) a revoke and a pairing under another certificate at the same PairedAt. The nodes'
    // clock is frozen, so only (b) can show the certificate comparison on its own.
    private static async Task RepairedBeforeAdmissionAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        foreach (bool newCertificate in new[] { false, true })
        {
            string name = newCertificate ? "recertadmit" : "repairadmit";
            string label = newCertificate
                ? "ATTACHMENT_RECERTIFIED_BEFORE_ADMISSION: a revoke and a pairing under another certificate after the files arrived but before admission refuse the message attachments_refused_by_policy and keep nothing"
                : "ATTACHMENT_REPAIRED_BEFORE_ADMISSION: the same broker and certificate paired again after the files arrived but before admission refuse the message attachments_refused_by_policy and keep nothing";
            var clock = new TestClock();
            var (a, b) = await PairedAsync(scratch, name, clock, identity);
            await using (a)
            await using (b)
            {
                var sender = a.Register("att-r2b-" + name + "-sender");
                var recipient = b.Register("att-r2b-" + name + "-recipient");
                var message = SendAttached(a, sender, recipient, Source(scratch, "r2b-" + name, "data.txt", "Synthetic re-paired content."u8.ToArray()));
                var trust = b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId);
                string otherCertificate = trust.CertificateSha256.StartsWith('C') ? new string('D', 64) : new string('C', 64);
                var replacement = newCertificate ? trust with { CertificateSha256 = otherCertificate } : trust with { PairedAt = trust.PairedAt.AddSeconds(1) };
                b.Federation.BeforeAdmission = () =>
                {
                    if (newCertificate) b.Federation.RevokePeer(a.Store.BrokerId);
                    b.Store.AuthorizePeer(replacement);
                };
                string answer = await Submit(a, b, message);
                b.Federation.BeforeAdmission = null;
                var now = b.Store.Peers().SingleOrDefault(peer => peer.BrokerId == a.Store.BrokerId);
                bool refused = answer == AttachmentCodes.RefusedByPolicy && b.Store.FindReceipt(message.Id) is null &&
                    !Directory.Exists(Folder(b, a, message.Id)) && now == replacement && replacement != trust;
                if (!refused)
                    Console.WriteLine("OBSERVED: " + label.Split(':')[0] + " answer " + answer + "; receipt " + (b.Store.FindReceipt(message.Id) is not null) +
                        "; folder " + Directory.Exists(Folder(b, a, message.Id)) + "; pairing replaced " + (now == replacement));
                check(refused, label);
            }
        }
    }

    // Review finding 8: a revoke after the route authenticated the forward (and rechecked it after the body) but before the
    // attachment gate looks the pairing up (the BeforeAttachmentGate seam) is refused by the gate's own unpaired test.
    private static async Task UnpairedAtGateAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        var (a, b) = await PairedAsync(scratch, "gateunpaired", clock, identity);
        await using (a)
        await using (b)
        {
            var sender = a.Register("att-r2b-gateunpaired-sender");
            var recipient = b.Register("att-r2b-gateunpaired-recipient");
            var message = SendAttached(a, sender, recipient, Source(scratch, "r2b-gateunpaired", "data.txt", "Synthetic gate content."u8.ToArray()));
            int served = a.Pairing.AttachmentRequests;
            b.Federation.BeforeAttachmentGate = () => b.Federation.RevokePeer(a.Store.BrokerId);
            string answer = await Submit(a, b, message);
            b.Federation.BeforeAttachmentGate = null;
            bool refused = answer == AttachmentCodes.RefusedByPolicy && a.Pairing.AttachmentRequests == served &&
                b.Store.FindReceipt(message.Id) is null && !Directory.Exists(Folder(b, a, message.Id));
            if (!refused)
                Console.WriteLine("OBSERVED: ATTACHMENT_UNPAIRED_AT_GATE_REFUSED answer " + answer + "; file requests " + (a.Pairing.AttachmentRequests - served));
            check(refused,
                "ATTACHMENT_UNPAIRED_AT_GATE_REFUSED: a pairing revoked after the route authenticated the forward and before the attachment gate looks it up is refused attachments_refused_by_policy, with no file request and nothing kept");
        }
    }

    // Review finding 2 (S-018, item 10, as it stands with pairing as the permission): two forwards of one envelope share one
    // pull, whose file request the recipient's own client holds (the AttachmentHandler seam). The first to reach the admission
    // gate admits. (a) The same broker is paired again (a later PairedAt) before the second reaches the pairing check; (b) the file
    // is removed after the first forward's presence check. Either way the second is answered by the store's idempotent path with the
    // admitted receipt (R3: the admission condition's known clause), and the files that remain stay.
    private static async Task PairingRaceKeepsAdmittedAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        var (a, b) = await PairedAsync(scratch, "r6-pairrace", clock, identity);
        await using (a)
        await using (b)
        {
            var sender = a.Register("att-r6-pairrace-sender");
            var recipient = b.Register("att-r6-pairrace-recipient");
            var trust = b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId);
            // One race: two forwards of one envelope share one held pull; `atAdmission` runs at the given admission.
            async Task<(string First, string Second, int Admissions, int Started, string File, BrokerMessage Message)> Race(string name, int at, Action<string> atAdmission)
            {
                var message = SendAttached(a, sender, recipient, Source(scratch, "r6-" + name, "data.txt", Encoding.UTF8.GetBytes("Synthetic " + name + " content.")));
                string file = Path.Combine(Folder(b, a, message.Id), "0-data.txt");
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int fetches = 0, posts = 0, admissions = 0;
                b.Federation.AttachmentHandler = inner => new HeldHandler(inner, release.Task, () => Interlocked.Increment(ref fetches));
                b.Pairing.BeforeMessages = _ => { Interlocked.Increment(ref posts); return Task.FromResult(false); };
                b.Federation.BeforeAdmission = () => { if (Interlocked.Increment(ref admissions) == at) atAdmission(file); };
                int pulls = Volatile.Read(ref b.Federation.AttachmentPullsStarted);
                var first = Submit(a, b, message);
                Task<string> second;
                try
                {
                    await Until(() => Volatile.Read(ref fetches) >= 1, "ATTACHMENT_PAIRING_RACE_KEEPS_ADMITTED: the shared pull's file request is held",
                        () => "fetches " + Volatile.Read(ref fetches));
                    second = Submit(a, b, message);
                    await Until(() => Volatile.Read(ref posts) >= 2, "ATTACHMENT_PAIRING_RACE_KEEPS_ADMITTED: the second forward reaches the recipient",
                        () => "posts " + Volatile.Read(ref posts));
                    await Task.Delay(500); // the second forward joins the running pull a few milliseconds after it arrives
                }
                finally { release.TrySetResult(); }
                string firstAnswer = await first, secondAnswer = await second;
                b.Federation.BeforeAdmission = null;
                b.Federation.AttachmentHandler = null;
                b.Pairing.BeforeMessages = null;
                return (firstAnswer, secondAnswer, admissions, Volatile.Read(ref b.Federation.AttachmentPullsStarted) - pulls, file, message);
            }
            // (a) The same broker is paired again before the second forward reaches the pairing check.
            var repaired = await Race("pairrace", 2, _ => b.Store.AuthorizePeer(trust with { PairedAt = trust.PairedAt.AddSeconds(1) }));
            bool keptRepaired = repaired.First == Admitted && repaired.Second == Admitted && repaired.Admissions == 2 && repaired.Started == 1 &&
                File.Exists(repaired.File) && b.Store.FindReceipt(repaired.Message.Id) is not null &&
                b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId).PairedAt != trust.PairedAt;
            // (b) The file is removed after the first forward's presence check; that forward admits, and the second finds the message
            // known with its file gone: the store answers it (the admission condition's `known ||`), it is not deferred.
            var removed = await Race("pairrace-removed", 1, File.Delete);
            bool keptRemoved = removed.First == Admitted && removed.Second == Admitted && removed.Admissions == 2 && removed.Started == 1 &&
                !File.Exists(removed.File) && b.Store.FindReceipt(removed.Message.Id) is not null;
            bool held = keptRepaired && keptRemoved;
            if (!held)
                Console.WriteLine("OBSERVED: ATTACHMENT_PAIRING_RACE_KEEPS_ADMITTED re-paired " + repaired.First + "/" + repaired.Second + " admissions " +
                    repaired.Admissions + " pulls " + repaired.Started + " file " + File.Exists(repaired.File) + "; file removed " + removed.First + "/" +
                    removed.Second + " admissions " + removed.Admissions + " pulls " + removed.Started);
            check(held,
                "ATTACHMENT_PAIRING_RACE_KEEPS_ADMITTED: once one forward admitted a message, another forward of it is answered with the admitted receipt by the store, after the same broker was paired again and after its file was removed, and the files that remain stay");
        }
    }

    // R5 (Codex D's review of R4, MEDIUM): a forward whose message was admitted while it waited for the admission gate is answered
    // by the in-gate completed decision alone. One forward; at the BeforeAdmission seam the store admits the message directly,
    // as another forward of it would have, so the in-gate AcceptIfCompleted finds a completed admission, Accepted. Right after
    // that decision (the AfterCompletedDecision seam) the recipient acknowledges the message Delivered. The forward answers the
    // decision's receipt, Accepted; a second store call after the decision (the admission condition without `!known`) would
    // answer the newer Delivered disposition instead.
    private static async Task KnownAnswerOneDecisionAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        var (a, b) = await PairedAsync(scratch, "r5-known", clock, identity);
        await using (a)
        await using (b)
        {
            var sender = a.Register("att-r5-known-sender");
            var recipient = b.Register("att-r5-known-recipient");
            var message = SendAttached(a, sender, recipient, Source(scratch, "r5-known", "data.txt", "Synthetic content answered by one decision."u8.ToArray()));
            MessageReceipt? admittedAtGate = null, decided = null, answer = null;
            int admissions = 0, decisions = 0;
            string? failure = null;
            b.Federation.BeforeAdmission = () =>
            {
                if (Interlocked.Increment(ref admissions) == 1)
                    admittedAtGate = b.Store.Accept(message, a.Store.BrokerId, SenderPrincipal.PairedBroker);
            };
            b.Federation.AfterCompletedDecision = receipt =>
            {
                if (receipt is null || Interlocked.Increment(ref decisions) != 1) return;
                decided = receipt;
                b.Store.RecordRecipientReceipt(message.Id, recipient.Address, b.Store.BrokerId, MessageStatus.Delivered);
            };
            try { answer = await a.Federation.SubmitAsync(TrustOf(a, b), message, default); }
            catch (PeerAdmissionRefusedException refused) { failure = refused.Code; }
            catch (Exception error) { failure = error.GetType().Name; }
            finally
            {
                b.Federation.BeforeAdmission = null;
                b.Federation.AfterCompletedDecision = null;
            }
            var stored = b.Store.FindReceipt(message.Id);
            bool once = admissions == 1 && decisions == 1 && admittedAtGate is { Status: MessageStatus.Accepted } &&
                decided is { Status: MessageStatus.Accepted } && answer is { Status: MessageStatus.Accepted } && answer.Message.Id == message.Id &&
                stored is { Status: MessageStatus.Delivered } && File.Exists(Path.Combine(Folder(b, a, message.Id), "0-data.txt"));
            if (!once)
                Console.WriteLine("OBSERVED: ATTACHMENT_KNOWN_ANSWER_ONE_DECISION admissions at the gate " + admissions + " (" + admittedAtGate?.Status +
                    "); completed decisions " + decisions + " (" + decided?.Status + "); answer " + (answer?.Status.ToString() ?? failure) +
                    "; recipient now " + stored?.Status + "; file " + File.Exists(Path.Combine(Folder(b, a, message.Id), "0-data.txt")));
            check(once,
                "ATTACHMENT_KNOWN_ANSWER_ONE_DECISION: a forward whose message another admission completed while it waited for the admission gate is answered with that one store decision, so a disposition recorded right after the decision (Delivered) is not answered instead, and its file stays");
        }
    }

    // R3 (cross-family review finding 1): the request authenticated under one pairing, and the broker was paired again under a
    // new certificate before the attachment gate looked the pairing up (the BeforeAttachmentGate seam). The gate uses the
    // pairing that authenticated the request, which has ended, so it refuses before any pull starts and keeps nothing. R4: the
    // pull itself is held to that generation too (finding 4), so a gate that let the forward through would still fetch nothing;
    // only "no pull started" tells the gate's own refusal apart.
    private static async Task RepairedAfterAuthenticationAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        var (a, b) = await PairedAsync(scratch, "authrepair", clock, identity);
        await using (a)
        await using (b)
        {
            var sender = a.Register("att-r3-authrepair-sender");
            var recipient = b.Register("att-r3-authrepair-recipient");
            var message = SendAttached(a, sender, recipient, Source(scratch, "r3-authrepair", "data.txt", "Synthetic authenticated content."u8.ToArray()));
            var trust = b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId);
            var replacement = trust with { CertificateSha256 = trust.CertificateSha256.StartsWith('C') ? new string('D', 64) : new string('C', 64) };
            int served = a.Pairing.AttachmentRequests;
            int pulls = Volatile.Read(ref b.Federation.AttachmentPullsStarted);
            b.Federation.BeforeAttachmentGate = () =>
            {
                b.Federation.RevokePeer(a.Store.BrokerId);
                b.Store.AuthorizePeer(replacement);
            };
            string answer = await Submit(a, b, message);
            b.Federation.BeforeAttachmentGate = null;
            int started = Volatile.Read(ref b.Federation.AttachmentPullsStarted) - pulls;
            bool refused = answer == AttachmentCodes.RefusedByPolicy && a.Pairing.AttachmentRequests == served && started == 0 &&
                b.Store.FindReceipt(message.Id) is null && !Directory.Exists(Folder(b, a, message.Id)) &&
                b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId) == replacement;
            if (!refused)
                Console.WriteLine("OBSERVED: ATTACHMENT_REPAIRED_AFTER_AUTHENTICATION_REFUSED answer " + answer + "; file requests " + (a.Pairing.AttachmentRequests - served) +
                    "; pulls started " + started);
            check(refused,
                "ATTACHMENT_REPAIRED_AFTER_AUTHENTICATION_REFUSED: a new pairing under another certificate after the request authenticated and before the attachment gate is refused attachments_refused_by_policy before any pull starts, with no file request and nothing kept");
        }
    }

    // R3 (finding 1): a location-only refresh of the pairing between authentication and admission keeps the pairing generation,
    // so the message is admitted with its file; it is not treated as a revoke.
    private static async Task RefreshKeepsPairingAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        var (a, b) = await PairedAsync(scratch, "refresh", clock, identity);
        await using (a)
        await using (b)
        {
            var sender = a.Register("att-r3-refresh-sender");
            var recipient = b.Register("att-r3-refresh-recipient");
            var message = SendAttached(a, sender, recipient, Source(scratch, "r3-refresh", "data.txt", "Synthetic refreshed content."u8.ToArray()));
            var trust = b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId);
            var endpoint = new UriBuilder(trust.Endpoint) { Port = new Uri(trust.Endpoint).Port + 1 }.Uri.ToString();
            bool refreshed = false;
            b.Federation.BeforeAdmission = () =>
                refreshed = b.Store.CapturePeerAuthorization(trust) is { } authorization && b.Store.TryRefreshPeerEndpoint(trust, authorization, endpoint);
            string answer = await Submit(a, b, message);
            b.Federation.BeforeAdmission = null;
            var now = b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId);
            bool admitted = refreshed && answer == Admitted && b.Store.FindReceipt(message.Id) is not null &&
                File.Exists(Path.Combine(Folder(b, a, message.Id), "0-data.txt")) &&
                now.Endpoint == endpoint && now.PairedAt == trust.PairedAt && now.CertificateSha256 == trust.CertificateSha256;
            if (!admitted)
                Console.WriteLine("OBSERVED: ATTACHMENT_REFRESH_KEEPS_PAIRING refreshed " + refreshed + "; answer " + answer + "; endpoint " + now.Endpoint);
            check(admitted,
                "ATTACHMENT_REFRESH_KEEPS_PAIRING: a location-only refresh of the pairing between authentication and admission keeps it, so the message is admitted with its file");
        }
    }

    // R3 (cross-family review finding 2): a record whose publication is incomplete (its admission evidence could not be confirmed
    // because the store's evidence file was held) is not a completed admission. (A) Its retry, with the received file removed,
    // pulls the file again before the store promotes it; (B) another such record is not promoted when the pairing changes
    // before its retry reaches admission.
    private static async Task IncompletePublicationRecheckedAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        var (a, b) = await PairedAsync(scratch, "incomplete", clock, identity);
        await using (a)
        await using (b)
        {
            var sender = a.Register("att-r3-incomplete-sender");
            var recipient = b.Register("att-r3-incomplete-recipient");
            string evidence = Path.Combine(b.Directory, "broker-admission.jsonl");
            async Task<(BrokerMessage Message, string First)> Incomplete(string name)
            {
                var message = SendAttached(a, sender, recipient, Source(scratch, "r3-" + name, "data.txt", Encoding.UTF8.GetBytes("Synthetic " + name + " content.")));
                FileStream? held = null;
                b.Federation.BeforeAdmission = () => held ??= new FileStream(evidence, FileMode.Open, FileAccess.Read, FileShare.None);
                try { return (message, await Submit(a, b, message)); }
                finally { b.Federation.BeforeAdmission = null; held?.Dispose(); }
            }
            // One ordinary admission first, so the evidence journal exists to be held.
            var warm = SendAttached(a, sender, recipient, Source(scratch, "r3-incomplete-warm", "data.txt", "Synthetic warm-up content."u8.ToArray()));
            bool warmed = await Submit(a, b, warm) == Admitted && File.Exists(evidence);
            var (first, firstAnswer) = await Incomplete("incomplete-files");
            string file = Path.Combine(Folder(b, a, first.Id), "0-data.txt");
            bool incomplete = firstAnswer == Admitted && b.Store.FindReceipt(first.Id) is not null && !b.Store.HasCompletedAdmission(first.Id) && File.Exists(file);
            File.Delete(file);
            int served = a.Pairing.AttachmentRequests;
            string retried = await Submit(a, b, first);
            bool repulled = retried == Admitted && b.Store.HasCompletedAdmission(first.Id) && File.Exists(file) && a.Pairing.AttachmentRequests == served + 1;

            var (second, secondAnswer) = await Incomplete("incomplete-pairing");
            bool secondIncomplete = secondAnswer == Admitted && !b.Store.HasCompletedAdmission(second.Id);
            var trust = b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId);
            b.Federation.BeforeAdmission = () => b.Store.AuthorizePeer(trust with { PairedAt = trust.PairedAt.AddSeconds(1) });
            string stale = await Submit(a, b, second);
            b.Federation.BeforeAdmission = null;
            bool held = stale == AttachmentCodes.RefusedByPolicy && !b.Store.HasCompletedAdmission(second.Id);
            if (!(warmed && incomplete && repulled && secondIncomplete && held))
                Console.WriteLine("OBSERVED: ATTACHMENT_INCOMPLETE_PUBLICATION_RECHECKED warmed " + warmed + "; first " + firstAnswer + " incomplete " + incomplete + "; retry " + retried +
                    " repulled " + repulled + "; second " + secondAnswer + " incomplete " + secondIncomplete + "; after a new pairing " + stale);
            check(warmed && incomplete && repulled && secondIncomplete && held,
                "ATTACHMENT_INCOMPLETE_PUBLICATION_RECHECKED: a received envelope whose publication is incomplete is promoted only after its files are pulled again and only under the pairing that authenticated the retry");
        }
    }

    // R3 (cross-family review finding 3): the serving broker checks, at serve start, the pairing generation that authenticated
    // the file request and its outbound receipt's current eligibility. (A) The sender pairs the recipient's broker again (same
    // certificate, a later PairedAt) after opening the file (the BeforeServe seam): nothing is served. (B) The recipient's
    // refusal is recorded in that window: nothing is served and the recipient learns the file is unavailable.
    private static async Task ServeStartRecheckedAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var results = new List<string>();
        foreach (bool receiptChanges in new[] { false, true })
        {
            string name = receiptChanges ? "servereceipt" : "servepairing";
            var clock = new TestClock();
            var (a, b) = await PairedAsync(scratch, name, clock, identity);
            await using (a)
            await using (b)
            {
                var sender = a.Register("att-r3-" + name + "-sender");
                var recipient = b.Register("att-r3-" + name + "-recipient");
                var message = SendAttached(a, sender, recipient, Source(scratch, "r3-" + name, "data.txt", "Synthetic served content."u8.ToArray()));
                var trust = a.Store.Peers().Single(peer => peer.BrokerId == b.Store.BrokerId);
                int changes = 0;
                a.Federation.BeforeServe = () =>
                {
                    if (Interlocked.Increment(ref changes) != 1) return;
                    if (receiptChanges)
                        a.Store.RecordRecipientReceipt(message.Id, message.Recipient, b.Store.BrokerId, MessageStatus.Refused, SenderPrincipal.PairedBroker);
                    else
                        a.Store.AuthorizePeer(trust with { PairedAt = trust.PairedAt.AddSeconds(1) });
                };
                long bytes = Volatile.Read(ref b.Federation.AttachmentBodyBytesRead);
                string answer = await Submit(a, b, message);
                a.Federation.BeforeServe = null;
                bool withheld = changes >= 1 && Volatile.Read(ref b.Federation.AttachmentBodyBytesRead) == bytes && answer != Admitted &&
                    b.Store.FindReceipt(message.Id) is null && (!receiptChanges || answer == AttachmentCodes.Unavailable);
                results.Add(name + " " + answer + " " + withheld);
                if (!withheld) Console.WriteLine("OBSERVED: ATTACHMENT_SERVE_START_RECHECKED " + name + " answer " + answer + "; serve-start passes " + changes);
            }
        }
        check(results.All(result => result.EndsWith(" True", StringComparison.Ordinal)),
            "ATTACHMENT_SERVE_START_RECHECKED: a file request is served only if, at serve start, the pairing that authenticated it is still current and its outbound message is still eligible");
    }

    // R3 (finding 1, the body recheck): the same broker is paired again (same certificate, a later PairedAt) while the request
    // body is being read, after the route authenticated it. The test middleware wraps the body so its first read makes the new
    // pairing. The post-body recheck carries the authenticated generation, so the request is refused (403) and nothing is
    // admitted, although the certificate still matches.
    private static async Task RepairedDuringUploadAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        var (a, b) = await PairedAsync(scratch, "uploadrepair", clock, identity);
        await using (a)
        await using (b)
        {
            var sender = a.Register("att-r3-uploadrepair-sender");
            var recipient = b.Register("att-r3-uploadrepair-recipient");
            var message = a.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Synthetic plain text during a new pairing.", null, 0, a.Store.BrokerId).Message;
            var trust = b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId);
            int repaired = 0;
            b.Pairing.BeforeMessages = context =>
            {
                context.Request.Body = new FirstReadStream(context.Request.Body, () =>
                {
                    if (Interlocked.Increment(ref repaired) == 1) b.Store.AuthorizePeer(trust with { PairedAt = trust.PairedAt.AddSeconds(1) });
                });
                return Task.FromResult(false);
            };
            string answer = await Submit(a, b, message);
            b.Pairing.BeforeMessages = null;
            bool refused = repaired == 1 && answer != Admitted && answer != AttachmentCodes.RefusedByPolicy && b.Store.FindReceipt(message.Id) is null;
            if (!refused) Console.WriteLine("OBSERVED: ATTACHMENT_REPAIRED_DURING_UPLOAD_REFUSED repaired " + repaired + "; answer " + answer);
            check(refused,
                "ATTACHMENT_REPAIRED_DURING_UPLOAD_REFUSED: a new pairing of the same broker while the request body is read ends the pairing that authenticated it, so the post-body recheck refuses the request and nothing is admitted");
        }
    }

    // R4 (Codex D's review of R3, finding 1): a record whose publication is incomplete is not an admission, also at the deferral
    // bound. Its received file is removed, so its retry pulls again; the sender answers that file request 503 after moving the
    // nodes' clock past the bound, so the forward meets the terminal deferral. There Abandon keeps the folder (the store holds a
    // record of the message from that broker), and only a COMPLETED admission may answer, so the forward is refused
    // attachment_fetch_failed and the record stays incomplete and private, with its folder. (A) In the broker that recorded it;
    // (B) in the same broker reopened from disk, where the record is recovered as incomplete.
    private static async Task IncompleteKeptPrivateAtBoundAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        const string Label = "ATTACHMENT_INCOMPLETE_KEPT_PRIVATE_AT_BOUND";
        var clock = new TestClock();
        var (a, b) = await PairedAsync(scratch, "r4-bound", clock, identity);
        Node? reopened = null;
        try
        {
            var sender = a.Register("att-r4-bound-sender");
            var recipient = b.Register("att-r4-bound-recipient");
            string evidence = Path.Combine(b.Directory, "broker-admission.jsonl");
            async Task<(BrokerMessage Message, bool Incomplete)> Incomplete(string name)
            {
                var message = SendAttached(a, sender, recipient, Source(scratch, "r4-" + name, "data.txt", Encoding.UTF8.GetBytes("Synthetic " + name + " content.")));
                FileStream? held = null;
                b.Federation.BeforeAdmission = () => held ??= new FileStream(evidence, FileMode.Open, FileAccess.Read, FileShare.None);
                string answer;
                try { answer = await Submit(a, b, message); }
                finally { b.Federation.BeforeAdmission = null; held?.Dispose(); }
                return (message, answer == Admitted && b.Store.FindReceipt(message.Id) is not null && !b.Store.HasCompletedAdmission(message.Id) &&
                    File.Exists(Path.Combine(Folder(b, a, message.Id), "0-data.txt")));
            }
            // One ordinary admission first, so the evidence journal exists to be held.
            var warm = SendAttached(a, sender, recipient, Source(scratch, "r4-bound-warm", "data.txt", "Synthetic warm-up content."u8.ToArray()));
            bool warmed = await Submit(a, b, warm) == Admitted && File.Exists(evidence);
            var (live, liveIncomplete) = await Incomplete("bound-live");
            var (recovered, recoveredIncomplete) = await Incomplete("bound-recovered");
            // The sender's answer to the retry's file request: the clock passes the deferral bound, then 503 (a transient failure).
            var requests = new Requests(a);
            Guid target = Guid.Empty;
            int answered = 0;
            requests.Behaviour = (id, context) =>
            {
                if (id != target) return Task.FromResult(false);
                if (Interlocked.Increment(ref answered) == 1) clock.Advance(PeerFederation.AttachmentDeferralBound + TimeSpan.FromMinutes(1));
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return Task.FromResult(true);
            };
            async Task<string> AtBound(Node to, BrokerMessage message)
            {
                string folder = Folder(to, a, message.Id);
                File.Delete(Path.Combine(folder, "0-data.txt"));
                target = message.Id;
                answered = 0;
                string answer = await Submit(a, to, message);
                target = Guid.Empty;
                bool kept = answer == AttachmentCodes.FetchFailed && answered >= 1 && to.Store.FindReceipt(message.Id) is not null &&
                    !to.Store.HasCompletedAdmission(message.Id) && Directory.Exists(folder);
                return answer + " file requests " + answered + " receipt " + (to.Store.FindReceipt(message.Id) is not null) + " completed " +
                    to.Store.HasCompletedAdmission(message.Id) + " folder " + Directory.Exists(folder) + (kept ? " KEPT" : "");
            }
            // (A) The broker that recorded the incomplete publication.
            string liveResult = await AtBound(b, live);
            // (B) The same broker reopened from disk: the sender is pointed at its new endpoint and the recipient renewed.
            Guid recipientBroker = b.Store.BrokerId;
            await b.DisposeAsync();
            reopened = await Node.Create(b.Directory, clock, identity, attachments: true);
            var trust = a.Store.Peers().Single(peer => peer.BrokerId == recipientBroker);
            bool moved = a.Store.CapturePeerAuthorization(trust) is { } authorization && a.Store.TryRefreshPeerEndpoint(trust, authorization, reopened.Endpoint);
            Renew(reopened, recipient, clock);
            bool recoveredStillIncomplete = reopened.Store.FindReceipt(recovered.Id) is not null && !reopened.Store.HasCompletedAdmission(recovered.Id);
            string recoveredResult = await AtBound(reopened, recovered);
            bool held = warmed && liveIncomplete && recoveredIncomplete && moved && recoveredStillIncomplete &&
                liveResult.EndsWith(" KEPT", StringComparison.Ordinal) && recoveredResult.EndsWith(" KEPT", StringComparison.Ordinal);
            if (!held)
                Console.WriteLine("OBSERVED: " + Label + " warmed " + warmed + "; incomplete " + liveIncomplete + "/" + recoveredIncomplete + "; live retry " + liveResult +
                    "; reopened (endpoint moved " + moved + ", still incomplete " + recoveredStillIncomplete + ") retry " + recoveredResult);
            check(held,
                Label + ": a record whose publication is incomplete is refused attachment_fetch_failed at the deferral bound and stays incomplete and private with its folder, in the broker that recorded it and after that broker reopened from disk");
        }
        finally
        {
            await Node.DisposeAllAsync(() => reopened?.DisposeAsync() ?? ValueTask.CompletedTask, () => b.DisposeAsync(), () => a.DisposeAsync());
        }
    }

    // R4 (Codex D's review of R3, finding 2): fresh plain text is committed under the pairing generation that authenticated the
    // request. The same broker is paired again (same certificate, a later PairedAt) after the route's post-body recheck and
    // right before the store's commit (the BeforeOrdinaryAdmission seam): the store refuses it, the route answers 403 and nothing
    // is admitted. The replay of an identical admitted message is answered from its completed receipt before that point, so a
    // new pairing there cannot touch it: the seam never runs for it.
    private static async Task PlainUnderAuthenticatedPairingAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        var (a, b) = await PairedAsync(scratch, "r4-plain", clock, identity);
        await using (a)
        await using (b)
        {
            var sender = a.Register("att-r4-plain-sender");
            var recipient = b.Register("att-r4-plain-recipient");
            int repairs = 0;
            void Repair()
            {
                Interlocked.Increment(ref repairs);
                var now = b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId);
                b.Store.AuthorizePeer(now with { PairedAt = now.PairedAt.AddSeconds(1) });
            }
            var fresh = a.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Synthetic plain text during a new pairing at admission.", null, 0, a.Store.BrokerId).Message;
            b.Federation.BeforeOrdinaryAdmission = Repair;
            string freshAnswer = await Submit(a, b, fresh);
            b.Federation.BeforeOrdinaryAdmission = null;
            bool refused = repairs == 1 && freshAnswer != Admitted && freshAnswer != AttachmentCodes.RefusedByPolicy && b.Store.FindReceipt(fresh.Id) is null;
            var replayed = a.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Synthetic plain text admitted, then replayed.", null, 0, a.Store.BrokerId).Message;
            string firstAnswer = await Submit(a, b, replayed);
            b.Federation.BeforeOrdinaryAdmission = Repair;
            string replayAnswer = await Submit(a, b, replayed);
            b.Federation.BeforeOrdinaryAdmission = null;
            bool replay = firstAnswer == Admitted && replayAnswer == Admitted && repairs == 1 && b.Store.HasCompletedAdmission(replayed.Id);
            if (!(refused && replay))
                Console.WriteLine("OBSERVED: ATTACHMENT_PLAIN_ADMITTED_UNDER_AUTHENTICATED_PAIRING fresh " + freshAnswer + " receipt " + (b.Store.FindReceipt(fresh.Id) is not null) +
                    "; replay " + firstAnswer + "/" + replayAnswer + "; new pairings at the seam " + repairs);
            check(refused && replay,
                "ATTACHMENT_PLAIN_ADMITTED_UNDER_AUTHENTICATED_PAIRING: fresh plain text is committed only under the pairing that authenticated it, so a new pairing of the same broker after the post-body recheck refuses it and admits nothing, while the replay of an admitted message is answered from its completed receipt");
        }
    }

    // R4 (Codex D's review of R3, finding 3): the serving broker decides serve start in one store operation, the pairing
    // generation that authenticated the file request and its outbound receipt's eligibility read under the same store lock. While
    // that decision is being made (the AtServeDecision seam, inside the lock) the check pairs the recipient's broker again from
    // another thread: the new pairing cannot land inside the decision, the file the decision authorized is served in full and
    // the recipient admits the message; the new pairing lands after the lock is released. R5 (Codex D's review of R4): the
    // competitor sets a signal immediately before its AuthorizePeer call, whose first statement takes the store lock; the seam
    // waits for that signal. R6 (Codex D's review of R5): that still read contention from a 2 s window, so a competitor
    // descheduled for longer passed with no lock held. The seam now observes the real store monitor synchronously: the decision's
    // own thread must hold it (Monitor.IsEntered on BrokerStore's lock object, the private field `gate`, read by reflection as
    // WaitToolChecks.cs does), and the competitor's Monitor.TryEnter on it, made before its signal, must fail. A decision made
    // outside the store lock fails the first however the threads are scheduled. The re-pair stays end to end: it has not
    // completed when the seam returns, it lands after the decision, and the file the decision authorized is served in full.
    private static async Task ServeDecisionOneOperationAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        var (a, b) = await PairedAsync(scratch, "r4-servedecision", clock, identity);
        await using (a)
        await using (b)
        {
            var sender = a.Register("att-r4-servedecision-sender");
            var recipient = b.Register("att-r4-servedecision-recipient");
            byte[] content = "Synthetic content served under one decision."u8.ToArray();
            var message = SendAttached(a, sender, recipient, Source(scratch, "r4-servedecision", "data.txt", content));
            var trust = a.Store.Peers().Single(peer => peer.BrokerId == b.Store.BrokerId);
            object storeLock = typeof(BrokerStore).GetField("gate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(a.Store)!;
            Task? repair = null;
            bool heldByDecision = false, refusedToCompetitor = false, reachedLock = false, landedInside = true;
            using var atLock = new ManualResetEventSlim(false);
            a.Federation.AtServeDecision = () =>
            {
                if (repair is not null) return;
                heldByDecision = Monitor.IsEntered(storeLock);
                repair = Task.Run(() =>
                {
                    refusedToCompetitor = !Monitor.TryEnter(storeLock);
                    if (!refusedToCompetitor) Monitor.Exit(storeLock);
                    atLock.Set();
                    a.Store.AuthorizePeer(trust with { PairedAt = trust.PairedAt.AddSeconds(1) });
                });
                reachedLock = atLock.Wait(TimeSpan.FromSeconds(30));
                landedInside = repair.IsCompleted;
            };
            long bytes = Volatile.Read(ref b.Federation.AttachmentBodyBytesRead);
            string answer = await Submit(a, b, message);
            a.Federation.AtServeDecision = null;
            bool repairedAfter = false;
            if (repair is not null)
            {
                try { await repair.WaitAsync(TimeSpan.FromSeconds(30)); repairedAfter = true; }
                catch (Exception) { }
            }
            string file = Path.Combine(Folder(b, a, message.Id), "0-data.txt");
            bool decided = repair is not null && heldByDecision && refusedToCompetitor && reachedLock && !landedInside && repairedAfter &&
                a.Store.Peers().Single(peer => peer.BrokerId == b.Store.BrokerId).PairedAt != trust.PairedAt &&
                Volatile.Read(ref b.Federation.AttachmentBodyBytesRead) - bytes == content.Length && b.Store.FindReceipt(message.Id) is not null &&
                File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(content);
            if (!decided)
                Console.WriteLine("OBSERVED: ATTACHMENT_SERVE_DECISION_ONE_STORE_OPERATION decision reached " + (repair is not null) +
                    "; store lock held by the decision thread " + heldByDecision + "; store lock refused to the competitor " + refusedToCompetitor +
                    "; competitor at its lock attempt " + reachedLock + "; new pairing landed inside it " +
                    landedInside + "; landed after " + repairedAfter + "; answer " + answer + "; body bytes " + (Volatile.Read(ref b.Federation.AttachmentBodyBytesRead) - bytes) +
                    "; recipient " + (b.Store.FindReceipt(message.Id) is not null));
            check(decided,
                "ATTACHMENT_SERVE_DECISION_ONE_STORE_OPERATION: serve start reads the authenticating pairing and the outbound receipt in one store operation, so a new pairing cannot land inside that decision, and the file it authorized is served in full");
        }
    }

    // R4 (Codex D's review of R3, finding 4): a location-only refresh keeps the pairing, so it keeps the pull too. The
    // recipient's record of the sender points at a wrong port when the forward is authenticated and when the attachment gate
    // reads it, and is refreshed back to the sender's real endpoint after the gate (the BeforePullLookup seam). The pull resolves
    // the current endpoint of the generation that authenticated the forward, so it fetches from the real endpoint and the message
    // is admitted with its file.
    private static async Task PullFollowsRefreshedEndpointAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        var (a, b) = await PairedAsync(scratch, "r4-endpoint", clock, identity);
        await using (a)
        await using (b)
        {
            var sender = a.Register("att-r4-endpoint-sender");
            var recipient = b.Register("att-r4-endpoint-recipient");
            var message = SendAttached(a, sender, recipient, Source(scratch, "r4-endpoint", "data.txt", "Synthetic content after a refresh."u8.ToArray()));
            var trust = b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId);
            string wrong = new UriBuilder(trust.Endpoint) { Port = new Uri(trust.Endpoint).Port + 1 }.Uri.ToString();
            bool moved = b.Store.CapturePeerAuthorization(trust) is { } first && b.Store.TryRefreshPeerEndpoint(trust, first, wrong);
            bool restored = false;
            b.Federation.BeforePullLookup = () =>
            {
                var current = b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId);
                restored = current.Endpoint == wrong && b.Store.CapturePeerAuthorization(current) is { } authorization &&
                    b.Store.TryRefreshPeerEndpoint(current, authorization, trust.Endpoint);
            };
            int served = a.Pairing.AttachmentRequests;
            string answer = await Submit(a, b, message);
            b.Federation.BeforePullLookup = null;
            var now = b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId);
            bool followed = moved && restored && answer == Admitted && b.Store.FindReceipt(message.Id) is not null &&
                File.Exists(Path.Combine(Folder(b, a, message.Id), "0-data.txt")) && a.Pairing.AttachmentRequests == served + 1 &&
                now.Endpoint == trust.Endpoint && now.PairedAt == trust.PairedAt;
            if (!followed)
                Console.WriteLine("OBSERVED: ATTACHMENT_PULL_FOLLOWS_REFRESHED_ENDPOINT moved " + moved + "; restored " + restored + "; answer " + answer +
                    "; file requests " + (a.Pairing.AttachmentRequests - served) + "; endpoint " + now.Endpoint);
            check(followed,
                "ATTACHMENT_PULL_FOLLOWS_REFRESHED_ENDPOINT: a location-only refresh after the attachment gate keeps the pull, which fetches from the refreshed endpoint of the pairing that authenticated the forward, so the message is admitted with its file");
        }
    }

    // Runs an action once, right before the first read of the wrapped request body.
    private sealed class FirstReadStream(Stream inner, Action first) : Stream
    {
        private int started;
        private void Start() { if (Interlocked.Exchange(ref started, 1) == 0) first(); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { Start(); return inner.Read(buffer, offset, count); }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) { Start(); return inner.ReadAsync(buffer, offset, count, token); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) { Start(); return inner.ReadAsync(buffer, token); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Holds each file request the recipient's own client sends until the gate opens (the AttachmentHandler seam).
    private sealed class HeldHandler(HttpMessageHandler inner, Task gate, Action sent) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            sent();
            await gate.WaitAsync(token);
            return await base.SendAsync(request, token);
        }
    }
}
