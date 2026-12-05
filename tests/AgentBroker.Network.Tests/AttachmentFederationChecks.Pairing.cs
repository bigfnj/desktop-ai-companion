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
    // gate admits; the same broker is paired again (a later PairedAt) before the second reaches the pairing check. The second is
    // answered by the store's idempotent path with the admitted receipt, and the admitted folder stays.
    private static async Task PairingRaceKeepsAdmittedAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        var (a, b) = await PairedAsync(scratch, "r6-pairrace", clock, identity);
        await using (a)
        await using (b)
        {
            var sender = a.Register("att-r6-pairrace-sender");
            var recipient = b.Register("att-r6-pairrace-recipient");
            var message = SendAttached(a, sender, recipient, Source(scratch, "r6-pairrace", "data.txt", "Synthetic shared content."u8.ToArray()));
            string file = Path.Combine(Folder(b, a, message.Id), "0-data.txt");
            var trust = b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int fetches = 0, posts = 0, admissions = 0;
            b.Federation.AttachmentHandler = inner => new HeldHandler(inner, release.Task, () => Interlocked.Increment(ref fetches));
            b.Pairing.BeforeMessages = _ => { Interlocked.Increment(ref posts); return Task.FromResult(false); };
            b.Federation.BeforeAdmission = () =>
            {
                if (Interlocked.Increment(ref admissions) == 2) b.Store.AuthorizePeer(trust with { PairedAt = trust.PairedAt.AddSeconds(1) });
            };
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
            int started = Volatile.Read(ref b.Federation.AttachmentPullsStarted) - pulls;
            bool held = firstAnswer == Admitted && secondAnswer == Admitted && admissions == 2 && started == 1 && File.Exists(file) &&
                b.Store.FindReceipt(message.Id) is not null && b.Store.Peers().Single(peer => peer.BrokerId == a.Store.BrokerId).PairedAt != trust.PairedAt;
            if (!held)
                Console.WriteLine("OBSERVED: ATTACHMENT_PAIRING_RACE_KEEPS_ADMITTED first " + firstAnswer + "; second " + secondAnswer + "; admissions " + admissions +
                    "; pulls started " + started + "; file " + File.Exists(file));
            check(held,
                "ATTACHMENT_PAIRING_RACE_KEEPS_ADMITTED: the same broker paired again after one forward admitted a message and before another forward of it reaches the pairing check: the other forward answers the admitted receipt and the files stay");
        }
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
