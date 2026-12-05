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

    // R3 (cross-family review finding 1): the request authenticated under one pairing, and the broker was paired again under a
    // new certificate before the attachment gate looked the pairing up (the BeforeAttachmentGate seam). The gate uses the
    // pairing that authenticated the request, which has ended, so it refuses before any file request and keeps nothing.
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
            b.Federation.BeforeAttachmentGate = () =>
            {
                b.Federation.RevokePeer(a.Store.BrokerId);
                b.Store.AuthorizePeer(replacement);
            };
            string answer = await Submit(a, b, message);
            b.Federation.BeforeAttachmentGate = null;
            bool refused = answer == AttachmentCodes.RefusedByPolicy && a.Pairing.AttachmentRequests == served &&
                b.Store.FindReceipt(message.Id) is null && !Directory.Exists(Folder(b, a, message.Id)) &&
                b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId) == replacement;
            if (!refused)
                Console.WriteLine("OBSERVED: ATTACHMENT_REPAIRED_AFTER_AUTHENTICATION_REFUSED answer " + answer + "; file requests " + (a.Pairing.AttachmentRequests - served));
            check(refused,
                "ATTACHMENT_REPAIRED_AFTER_AUTHENTICATION_REFUSED: a new pairing under another certificate after the request authenticated and before the attachment gate is refused attachments_refused_by_policy, with no file request and nothing kept");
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
