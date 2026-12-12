using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Discovery;
using AgentBroker.Worker.Federation;
using AgentBroker.Worker.Security;
using Microsoft.AspNetCore.Server.Kestrel.Https;

if (args is ["--fixture-key-run", .. var suiteArgs]) return await FixtureKeyAudit.RunSuiteAsync(suiteArgs);
if (args is ["--fixture-key-supervisor", var mode]) return FixtureKeyAudit.Supervisor(mode);
if (args is ["--fixture-key-proof-reserve"]) return FixtureKeyChecks.ReserveHolder();
if (args is ["--fixture-key-proof-hold"]) return await FixtureKeyChecks.HoldAsync();
int assertions = 0;
var failures = new List<Exception>();
var ownedKeys = new HashSet<string>(StringComparer.Ordinal);
ScratchAudit? scratchAudit = null;
OwnedScratch? scratchOwner = null;
try
{
    scratchAudit = new ScratchAudit(auditKeys: true);
    scratchOwner = OwnedScratch.Create("network");
    await RunChecksAsync(scratchOwner.Root);
}
catch (Exception error) { failures.Add(error); }

// Normal teardown deletes the exact identities reserved by this invocation.
var keyFailures = new List<Exception>();
foreach (string name in ownedKeys)
{
    try
    {
        if (!CngKey.Exists(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent)) continue;
        using var key = CngKey.Open(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent);
        key.Delete();
    }
    catch (Exception error) { keyFailures.Add(error); }
}
if (keyFailures.Count != 0) failures.Add(new AggregateException("Owned test key cleanup failed.", keyFailures));
try { scratchOwner?.Dispose(); } catch (Exception error) { failures.Add(error); }
try { scratchAudit?.Dispose(); } catch (Exception error) { failures.Add(error); }

foreach (Exception error in failures) ScratchAudit.WriteFailure(error);
Console.WriteLine(failures.Count == 0 ? $"RESULT=PASS assertions={assertions}" : "RESULT=FAIL");
return failures.Count == 0 ? 0 : 1;

BrokerIdentity Identity(string directory, Guid id)
{
    ownedKeys.Add(FixtureKeyAudit.Reserve(directory, id));
    return BrokerIdentity.LoadOrCreate(directory, id);
}
void Check(bool value, string name) {
    if (!value) throw new InvalidOperationException(name);
    assertions++;
    Console.WriteLine("PASS: " + name);
}
async Task Refuses(Func<Task> action, string name)
{
    try { await action(); throw new InvalidOperationException("Expected refusal: " + name); }
    catch (Exception ex) when (ex is HttpRequestException or UnauthorizedAccessException or InvalidDataException) { Check(true, name); }
}

async Task RunChecksAsync(string scratch)
{
    Console.WriteLine("WITNESS: POSTPUSH_NETWORK_EXECUTED");
    Console.WriteLine("NETWORK_WORKER_SHA256=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(PeerFederation).Assembly.Location))));
    Console.WriteLine("NETWORK_CORE_SHA256=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(BrokerStore).Assembly.Location))));
    Console.WriteLine("NETWORK_HARNESS_SHA256=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(System.Reflection.Assembly.GetExecutingAssembly().Location))));

    if (args is ["--fixture-key-cleanup-only"])
    {
        FixtureKeyChecks.Run(Check);
        return;
    }
    if (args.SequenceEqual(["--certificate-renewal-only"]))
    {
        await CertificateRenewalNetworkChecks.RunAsync(scratch, ownedKeys, Check);
        return;
    }
    if (args.Contains("--fixture-ownership-only"))
    {
        await NodeOwnershipContractChecks.RunAsync(Check);
        return;
    }
    if (args.Contains("--dns-contract-only"))
    {
        CheckDnsBound(IPAddress.Parse("10.23.4.5"), DateTimeOffset.UtcNow);
        return;
    }
    if (args.SequenceEqual(["--attachment-finish-only"]))
    {
        await AttachmentFederationChecks.FinishOwnershipAsync(scratch, Identity, Check);
        return;
    }
    if (args.SequenceEqual(["--attachment-lifecycle-only"]))
    {
        await AttachmentFederationChecks.RunLifecycleAsync(scratch, Identity, Check);
        return;
    }
    if (args.Contains("--attachments-only"))
    {
        await AttachmentFederationChecks.RunAsync(scratch, Identity, Check);
        return;
    }
    if (args.Contains("--federation-boundaries-only"))
    {
        await FederationBoundaryChecks.RunAsync(scratch, Identity, Check);
        return;
    }
    if (args.SequenceEqual(["--storage-diagnostics-only"]))
    {
        MailboxForwardChecks.CheckStageDiagnostics(scratch, Check);
        return;
    }
    if (args.SequenceEqual(["--peer-revocation-only"]))
    {
        await PeerRevocationChecks.RunAsync(scratch, Identity, Check);
        return;
    }
    if (args.SequenceEqual(["--mailbox-forward-only"]))
    {
        await MailboxForwardChecks.RunAsync(scratch, Identity, Check);
        return;
    }
    if (args.SequenceEqual(["--amendment-forward-only"]))
    {
        await AmendmentForwardChecks.RunAsync(scratch, Identity, Check);
        return;
    }
    if (args.SequenceEqual(["--amendment-rollback-only"]))
    {
        await AmendmentRollbackChecks.RunAsync(scratch, Identity, Check);
        return;
    }
    if (args.Contains("--paired-admission-only"))
    {
        Console.WriteLine("WITNESS: AUTHENTICATED_PAIRED_ADMISSION_EXECUTED");
        await PairedAdmissionChecks.RunAsync(scratch, Identity, Check);
        return;
    }
    if (args.Contains("--paired-reconnect-only"))
    {
        Console.WriteLine("RECONNECT_WORKER_SHA256=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(PeerFederation).Assembly.Location))));
        Console.WriteLine("RECONNECT_CORE_SHA256=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(BrokerStore).Assembly.Location))));
        await PairedReconnectChecks.RunAsync(scratch, Identity, Check);
        return;
    }
    await NodeOwnershipContractChecks.RunAsync(Check);
    await DiscoveryLifetimeChecks.RunAsync(Check);
    if (args.Contains("--discovery-only")) return;
    await CertificateRenewalNetworkChecks.RunAsync(scratch, ownedKeys, Check);
    var clock = new TestClock();
    await using var a = await Node.Create(Path.Combine(scratch, "a"), clock, Identity);
    await using var b = await Node.Create(Path.Combine(scratch, "b"), clock, Identity);
    await using var c = await Node.Create(Path.Combine(scratch, "c"), new SkewClock(clock, TimeSpan.FromMinutes(15)), Identity);
    await ConcurrentPairingChecks.RunAsync(a, b, Check);
    if (args.Contains("--pairing-collision-only")) return;
    using (var plain = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = new Uri(a.HttpEndpoint), Timeout = TimeSpan.FromSeconds(5) })
    {
        var info = (await plain.GetFromJsonAsync<BrokerAdvertisement>("broker/info"))!;
        Check(info.Endpoint == a.Endpoint && info.BrokerId == a.Store.BrokerId && info.CertificateSha256 == a.Identity.Fingerprint,
            "HTTP broker info advertises the actual HTTPS LAN port and socket-local address");
    }
    using (var secured = a.Client())
        Check((await secured.GetFromJsonAsync<BrokerAdvertisement>("broker/info"))!.Endpoint == a.Endpoint,
            "HTTPS broker info preserves its actual listener port and socket-local address");
    using (var loaded = BrokerIdentity.LoadOrCreate(a.Directory, a.Store.BrokerId))
        Check(loaded.Fingerprint == a.Identity.Fingerprint, "DPAPI identity reload retains certificate and broker pin");
    using (var loaded = BrokerIdentity.LoadOrCreate(a.Directory + Path.DirectorySeparatorChar, a.Store.BrokerId))
        Check(loaded.KeyName == a.Identity.KeyName, "equivalent directory spelling retains the same runtime key");
    Check(File.Exists(Path.Combine(a.Directory, "tls-identity.dat")), "identity persistence uses the encrypted data blob");
    using (var key = CngKey.Open(a.Identity.KeyName)) Check(key.ExportPolicy == CngExportPolicies.None && !key.IsMachineKey, "TLS runtime key is current-user and nonexportable");
    try { using var wrong = BrokerIdentity.LoadOrCreate(a.Directory, Guid.NewGuid()); throw new Exception("Wrong broker identity loaded."); }
    catch (InvalidDataException) { Check(true, "identity cannot be reassigned to another broker ID"); }
    using (var anon = b.Client()) Check((await anon.GetAsync("federation/directory")).StatusCode == HttpStatusCode.Forbidden, "anonymous HTTPS cannot read a directory");
    using (var stranger = b.Client(c.Identity))
    {
        Check((await stranger.GetAsync("federation/directory")).StatusCode == HttpStatusCode.Forbidden, "an unpaired certificate cannot read a directory");
        var invalid = c.Advertisement with { Endpoint = $"https://127.0.0.2:{new Uri(c.Endpoint).Port}/" };
        var response = await stranger.PostAsJsonAsync("pair/request", new { requestId = Guid.NewGuid(), nonce = new string('A', 64), peer = invalid, expiresAt = clock.GetUtcNow().AddMinutes(1) });
        Check(!response.IsSuccessStatusCode, "pairing callback address must equal the actual TLS caller IP");
        response = await stranger.PostAsJsonAsync("pair/request", new { requestId = Guid.NewGuid(), nonce = new string('A', 64), peer = c.Advertisement with { BrokerId = a.Store.BrokerId }, expiresAt = clock.GetUtcNow().AddMinutes(1) });
        Check(response.StatusCode == HttpStatusCode.Forbidden, "payload broker ID cannot impersonate the client certificate");
        response = await stranger.PostAsJsonAsync("pair/approve", new { requestId = Guid.NewGuid(), nonce = new string('B', 64), peer = c.Advertisement, verificationCode = "NO" });
        Check(response.StatusCode == HttpStatusCode.Forbidden, "an unsolicited approval cannot create trust");
        byte[] validPairing = JsonSerializer.SerializeToUtf8Bytes(new { requestId = Guid.NewGuid(), nonce = new string('A', 64), peer = c.Advertisement, expiresAt = clock.GetUtcNow().AddMinutes(1) });
        byte[] oversizedPairing = Encoding.UTF8.GetBytes(new string(' ', 40000) + Encoding.UTF8.GetString(validPairing));
        using (var parsed = JsonDocument.Parse(oversizedPairing)) Check(parsed.RootElement.GetProperty("nonce").GetString()!.Length == 64,
            "PAIRING_BODY_WITNESS: oversized bytes are otherwise valid authenticated pairing JSON");
        using var oversized = new ByteArrayContent(oversizedPairing); oversized.Headers.ContentType = new("application/json");
        response = await stranger.PostAsync("pair/request", oversized);
        Check(!response.IsSuccessStatusCode, "PAIRING_BODY_LENGTH: otherwise valid oversized pairing body is refused");
        using var chunked = new HttpRequestMessage(HttpMethod.Post, "pair/request") { Content = new ByteArrayContent(oversizedPairing) };
        chunked.Content.Headers.ContentType = new("application/json"); chunked.Headers.TransferEncodingChunked = true;
        using var chunkedResponse = await stranger.SendAsync(chunked);
        Check(!chunkedResponse.IsSuccessStatusCode, "PAIRING_BODY_STREAM: otherwise valid chunked pairing body enforces the streaming size limit");
    }
    if (args.Contains("--body-contract-only")) return;
    await a.Federation.RequestPairAsync(b.Advertisement, default);
    var outbound = a.Federation.PairingOffers.Single(); var incoming = b.Federation.PairingOffers.Single();
    Check(outbound.VerificationCode == incoming.VerificationCode && outbound.RequestId == incoming.RequestId, "both local users see the same identity-bound verification code");
    Check(outbound.VerificationCode.Length == 35 && outbound.VerificationCode.Split(' ').All(g => g.Length == 8 && g.All(char.IsAsciiHexDigit)),
        "comparison includes the complete 128-bit code in four readable groups");
    Check(a.Store.Peers().Count == 0 && b.Store.Peers().Count == 0, "request alone creates no trust on either broker");
    await b.Federation.ApprovePairAsync(incoming.RequestId, default);
    Check(a.Store.Peers().Count == 0 && b.Store.Peers().Count == 0 && b.Federation.PairingOffers.Single().LocalApproved &&
        !a.Federation.PairingOffers.Single().LocalApproved && a.Federation.PairingOffers.Single().RemoteApproved,
        "one final approval grants no access and cannot replace the initiating user's final confirmation");
    using (var notYet = b.Client(a.Identity))
        Check((await notYet.GetAsync("federation/directory")).StatusCode == HttpStatusCode.Forbidden,
            "first approval alone cannot read the remote directory");
    await a.Federation.ApprovePairAsync(outbound.RequestId, default);
    Check(a.Store.Peers().Single().BrokerId == b.Store.BrokerId && b.Store.Peers().Single().BrokerId == a.Store.BrokerId,
        "separate final approval on both workstations completes direct two-party trust");
    var sa = a.Register("a"); var sb = b.Register("b"); b.Register("private", true);
    var peerB = a.Store.Peers().Single(); var peerA = b.Store.Peers().Single();
    var directory = await a.Federation.GetDirectoryAsync(peerB, default);
    Check(directory.Sessions.Count == 1 && directory.Sessions[0].Address == sb.Address, "mutual TLS directory exports exact public sessions only");
    // Mailbox activity reaches paired brokers (Codex 01a1855c's review of 6c84056): through the real /federation/directory and
    // the receiving broker's own list, a mailbox nobody waits on reads Unknown, and Idle only while its owner is inside a wait.
    var remoteMailbox = new BrokerSession(new(b.Store.BrokerId, "mcp:" + Guid.NewGuid().ToString("D"), Guid.NewGuid()), "Synthetic remote mailbox",
        "mcp", SessionCapabilities.Receive | SessionCapabilities.Reply, SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(1));
    b.Store.Register(remoteMailbox);
    await using (var runtimeA = new BrokerRuntime(a.Store, a.Federation, []))
    await using (var runtimeB = new BrokerRuntime(b.Store, b.Federation, []))
    {
        async Task<(SessionActivity? Served, SessionActivity? Listed)> Seen() => (
            (await a.Federation.GetDirectoryAsync(peerB, default)).Sessions.SingleOrDefault(s => s.Address == remoteMailbox.Address)?.Activity,
            (await runtimeA.DirectoryAsync(false, default)).SingleOrDefault(s => s.Address == remoteMailbox.Address)?.Activity);
        Check(await Seen() == (SessionActivity.Unknown, SessionActivity.Unknown),
            "MAILBOX_PEER_UNKNOWN: a paired broker sees a mailbox nobody waits on as Unknown, in the served directory and its own list");
        using (runtimeB.BeginWait(remoteMailbox.Address, WaitClass.Incoming))
            Check(await Seen() == (SessionActivity.Idle, SessionActivity.Idle),
                "MAILBOX_PEER_IDLE_WHILE_WAITING: a paired broker sees the mailbox as Idle while its owner is inside a wait");
        Check(await Seen() == (SessionActivity.Unknown, SessionActivity.Unknown),
            "MAILBOX_PEER_UNKNOWN_AFTER_WAIT: once the wait ends a paired broker sees Unknown again");
    }
    var message = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, sa.Address, sb.Address, "Synthetic federation message.", clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(1));
    a.Store.Accept(message, a.Store.BrokerId);
    var receipt = await a.Federation.SubmitAsync(peerB, message, default);
    Check(receipt.Status == MessageStatus.Accepted && b.Store.Messages(sb.Address).Count == 1, "paired HTTPS submission records the bounded message once");
    await a.Federation.SubmitAsync(peerB, message, default);
    Check(b.Store.Messages(sb.Address).Count == 1, "same message retry does not enqueue a second copy");
    Check((await a.Federation.GetReceiptAsync(peerB, message.Id, default))?.Message.Id == message.Id, "only the authenticated participant can query a receipt");
    using (var transit = b.Client(a.Identity))
    {
        var response = await transit.PostAsJsonAsync("federation/messages", message with { Id = Guid.NewGuid(), Recipient = new(c.Store.BrokerId, "third", Guid.NewGuid()) });
        Check(!response.IsSuccessStatusCode, "paired credentials do not grant transitive forwarding");
        response = await transit.PostAsJsonAsync("pair/request", new { requestId = incoming.RequestId, nonce = new string('A', 64), peer = a.Advertisement, expiresAt = clock.GetUtcNow().AddMinutes(1) });
        Check(!response.IsSuccessStatusCode, "a consumed pairing request cannot be replayed");
    }
    using (var replacement = Identity(Path.Combine(scratch, "changed"), a.Store.BrokerId))
    using (var changed = b.Client(replacement))
        Check((await changed.GetAsync("federation/directory")).StatusCode == HttpStatusCode.Forbidden, "same broker name with a changed key never inherits paired trust");
    b.Federation.RevokePeer(a.Store.BrokerId);
    Check(b.Store.Messages(sb.Address).Single().Status == MessageStatus.Refused, "revocation immediately refuses queued inbound messages");
    await Refuses(() => a.Federation.GetDirectoryAsync(peerB, default), "revoked client loses directory access on its next request");
    await Refuses(() => b.Federation.GetDirectoryAsync(peerA, default), "revocation invalidates an already-held outgoing peer handle");
    using (var revoked = b.Client(a.Identity))
    using (var replay = new StringContent(b.Pairing.LastApproval!, Encoding.UTF8, "application/json"))
        Check((await revoked.PostAsync("pair/approve", replay)).StatusCode == HttpStatusCode.Forbidden && b.Store.Peers().Count == 0,
            "a consumed authenticated approval cannot restore revoked trust");
    a.Federation.RevokePeer(b.Store.BrokerId);
    await MutualPairingChecks.RunAsync(a, b, Check, Refuses);
    await c.Federation.RequestPairAsync(b.Advertisement, default);
    Check(b.Federation.PairingOffers.Single().ExpiresAt <= clock.GetUtcNow().AddMinutes(5), "clock-skewed initiators cannot extend the receiver's local offer deadline");
    Guid rejectedId = b.Federation.PairingOffers.Single().RequestId;
    b.Federation.RejectPair(rejectedId); c.Federation.RejectPair(rejectedId);
    await Refuses(() => b.Federation.ApprovePairAsync(rejectedId, default), "explicitly rejected pairing cannot become trust");
    await c.Federation.RequestPairAsync(b.Advertisement, default);
    var expiredId = b.Federation.PairingOffers.Single().RequestId;
    // Design H5 (r5b): five minutes on the receiver's own clock (the boundary itself is PAIRING_OFFER_WINDOW's).
    clock.Advance(TimeSpan.FromMinutes(6));
    Check(b.Federation.PairingOffers.Count == 0, "pairing offers expire after five minutes");
    await Refuses(() => b.Federation.ApprovePairAsync(expiredId, default), "expired pairing cannot become trust");
    Check(!b.Store.Peers().Any(p => p.BrokerId == c.Store.BrokerId), "expired or rejected offers create no transitive trust");
    using (var offers = b.Client(c.Identity))
    {
        for (int i = 0; i < 32; i++)
        {
            using var answer = await offers.PostAsJsonAsync("pair/request", new { requestId = Guid.NewGuid(), nonce = new string('C', 64), peer = c.Advertisement, expiresAt = clock.GetUtcNow().AddMinutes(1) });
            if (!answer.IsSuccessStatusCode) throw new InvalidOperationException("Bounded incoming offer was unexpectedly refused.");
        }
        using var overflow = await offers.PostAsJsonAsync("pair/request", new { requestId = Guid.NewGuid(), nonce = new string('D', 64), peer = c.Advertisement, expiresAt = clock.GetUtcNow().AddMinutes(1) });
        Check(!overflow.IsSuccessStatusCode && b.Federation.PairingOffers.Count == 32, "untrusted incoming pairing offers are bounded at 32");
        foreach (var offer in b.Federation.PairingOffers) b.Federation.RejectPair(offer.RequestId);
    }
    var ip = IPAddress.Parse("10.23.4.5"); var cache = new DiscoveryCache(clock);
    for (int i = 0; i < 40; i++)
    {
        var metadata = new BrokerAdvertisement(Guid.NewGuid(), "Never included in DNS", "https://10.23.4.5:7433/", new string('A', 64), clock.GetUtcNow());
        byte[] packet = DnsSdCodec.Announce(metadata);
        Check(DnsSdCodec.Parse(packet, IPAddress.Parse("10.23.4.6"), clock.GetUtcNow()).Count == 0, "DNS advertised address is bound to its actual packet source");
        cache.Observe(packet, ip, a.Store.BrokerId);
        Check(!Encoding.ASCII.GetString(packet).Contains(metadata.Name), "DNS contains identity and endpoint metadata without user-chosen names or messages");
    }
    Check(cache.Entries.Count == 32, "discovery cache is bounded at 32 brokers");
    clock.Advance(TimeSpan.FromSeconds(121)); Check(cache.Entries.Count == 0, "discovery metadata expires at its bounded TTL");
    for (int i = 0; i < 200; i++) { byte[] invalid = RandomNumberGenerator.GetBytes(i % 1400); DnsSdCodec.Parse(invalid, ip, clock.GetUtcNow()); }
    CheckDnsBound(ip, clock.GetUtcNow());
    byte[] wrongClass = DnsSdCodec.Query(); wrongClass[^1] = 3;
    Check(!DnsSdCodec.IsQuery(wrongClass) && !DnsSdCodec.IsQuery(DnsSdCodec.Query()[..^1]), "non-IN and truncated DNS questions cannot trigger announcements");
    var goodbye = new BrokerAdvertisement(Guid.NewGuid(), "Synthetic", "https://10.23.4.5:7433/", new string('A', 64), clock.GetUtcNow());
    cache.Observe(DnsSdCodec.Announce(goodbye), ip, a.Store.BrokerId);
    cache.Observe(DnsSdCodec.Announce(goodbye, 0), ip, a.Store.BrokerId);
    Check(cache.Entries.Count == 0, "zero-TTL discovery records immediately remove metadata");
    cache.Observe(DnsSdCodec.Announce(goodbye), ip, goodbye.BrokerId);
    Check(cache.Entries.Count == 0, "discovery never lists its own broker identity");
    string restartPath = Path.Combine(scratch, "restart"); Guid brokerId; string fingerprint;
    using (var persisted = new BrokerStore(restartPath))
    using (var identity = Identity(restartPath, persisted.BrokerId))
    { brokerId = persisted.BrokerId; fingerprint = identity.Fingerprint; persisted.AuthorizePeer(peerB); }
    using (var persisted = new BrokerStore(restartPath))
    using (var identity = BrokerIdentity.LoadOrCreate(restartPath, persisted.BrokerId))
        Check(persisted.BrokerId == brokerId && identity.Fingerprint == fingerprint && persisted.Peers().Single() == peerB, "restart preserves broker identity and explicit certificate-pinned trust");
    await PairedReconnectChecks.RunAsync(scratch, Identity, Check);
    await PairedAdmissionChecks.RunAsync(scratch, Identity, Check);
    await MailboxForwardChecks.RunAsync(scratch, Identity, Check);
    await AmendmentForwardChecks.RunAsync(scratch, Identity, Check);
    MailboxForwardChecks.CheckStageDiagnostics(scratch, Check);
    await FederationBoundaryChecks.RunAsync(scratch, Identity, Check);
    await AttachmentFederationChecks.RunAsync(scratch, Identity, Check);
    await PeerRevocationChecks.RunAsync(scratch, Identity, Check);
}

void CheckDnsBound(IPAddress source, DateTimeOffset now)
{
    var advert = new BrokerAdvertisement(Guid.NewGuid(), "Synthetic", "https://10.23.4.5:7433/", new string('A', 64), now);
    byte[] valid = DnsSdCodec.Announce(advert);
    byte[] oversized = new byte[1401]; valid.CopyTo(oversized, 0);
    Check(DnsSdCodec.Parse(valid, source, now).Count == 1 && DnsSdCodec.Parse(oversized, source, now).Count == 0,
        "DNS_RESPONSE_SIZE: an otherwise valid advertisement is refused when padded past the datagram bound");
    Check(DnsSdCodec.IsQuery(DnsSdCodec.Query()), "the service question parses");
    var clock = new DiscoveryTestClock();
    var cache = new DiscoveryCache(clock);
    var other = Guid.NewGuid();
    cache.Observe(valid, source, other);
    clock.AdjustWall(TimeSpan.FromMinutes(10));
    clock.Advance(TimeSpan.FromSeconds(1));
    Check(cache.Entries.Any(peer => peer.BrokerId == advert.BrokerId),
        "DISCOVERY_TTL_FORWARD: advancing wall time leaves a one-second-old advertisement available");
    clock.AdjustWall(TimeSpan.FromMinutes(-20));
    clock.Advance(TimeSpan.FromSeconds(118));
    Check(cache.Entries.Count == 1, "DISCOVERY_TTL_BEFORE: the advertisement remains available at 119 elapsed seconds");
    clock.Advance(TimeSpan.FromSeconds(1));
    Check(cache.Entries.Count == 0,
        "DISCOVERY_TTL_BACKWARD: the advertisement expires at 120 elapsed seconds despite the backward wall step");

    cache.Observe(valid, source, other);
    clock.Advance(TimeSpan.FromSeconds(90));
    clock.AdjustWall(TimeSpan.FromMinutes(5));
    var renewedAt = clock.GetUtcNow();
    cache.Observe(valid, source, other);
    clock.Advance(TimeSpan.FromSeconds(119));
    bool renewed = cache.Entries.SingleOrDefault()?.SeenAt == renewedAt;
    clock.Advance(TimeSpan.FromSeconds(1));
    Check(renewed && cache.Entries.Count == 0,
        "DISCOVERY_TTL_RENEW: a fresh advertisement starts a new elapsed lifetime and records its displayed wall time");

    cache.Observe(valid, source, other);
    clock.Advance(TimeSpan.FromSeconds(119));
    clock.AdjustWall(TimeSpan.FromMinutes(-10));
    var shortLived = advert with { BrokerId = Guid.NewGuid() };
    cache.Observe(DnsSdCodec.Announce(shortLived, 5), source, other);
    for (int i = 0; i < 31; i++)
        cache.Observe(DnsSdCodec.Announce(advert with { BrokerId = Guid.NewGuid() }), source, other);
    Check(cache.Entries.Count == 32 && cache.Entries.All(peer => peer.BrokerId != advert.BrokerId) &&
        cache.Entries.Any(peer => peer.BrokerId == shortLived.BrokerId),
        "DISCOVERY_TTL_CAPACITY: a full cache evicts the advertisement with the shortest remaining lifetime");
}

sealed class DiscoveryTestClock : TimeProvider
{
    private long utcTicks = DateTimeOffset.UnixEpoch.UtcTicks;
    private long ticks;
    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref utcTicks), TimeSpan.Zero);
    public override long GetTimestamp() => Interlocked.Read(ref ticks);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    internal void AdjustWall(TimeSpan by) => Interlocked.Add(ref utcTicks, by.Ticks);
    internal void Advance(TimeSpan by) { AdjustWall(by); Interlocked.Add(ref ticks, by.Ticks); }
}

sealed class TestClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UtcNow;
    private long elapsedTimestamp;
    public override DateTimeOffset GetUtcNow() => now;
    // Lane F round 2: the attachment deferral bound is monotonic (GetTimestamp), so Advance moves both clocks together.
    public override long GetTimestamp() => global::System.Diagnostics.Stopwatch.GetTimestamp() + Interlocked.Read(ref elapsedTimestamp);
    public void Advance(TimeSpan time)
    {
        now += time;
        Interlocked.Add(ref elapsedTimestamp, (long)(time.TotalSeconds * global::System.Diagnostics.Stopwatch.Frequency));
    }
}
sealed class SkewClock(TimeProvider parent, TimeSpan skew) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => parent.GetUtcNow() + skew;
}
sealed class Node : IAsyncDisposable
{
    private readonly object disposalGate = new();
    private Task? disposal;
    public required string Directory { get; init; }
    public required BrokerStore Store { get; init; }
    public required BrokerIdentity Identity { get; init; }
    public required PeerFederation Federation { get; init; }
    public required WebApplication App { get; init; }
    public required string Endpoint { get; init; }
    public required string HttpEndpoint { get; init; }
    public required PairingProbe Pairing { get; init; }
    public BrokerAdvertisement Advertisement => new(Store.BrokerId, "Synthetic broker", Endpoint, Identity.Fingerprint, DateTimeOffset.UtcNow);
    public AgentBroker.Worker.Attachments.AttachmentStore? Attachments => Federation.Attachments;
    public static async Task<Node> Create(string directory, TimeProvider clock, Func<string, Guid, BrokerIdentity> loadIdentity,
        Func<IReadOnlyList<BrokerAdvertisement>>? discovered = null, TimeSpan? reconnectInterval = null, bool enableLan = true,
        bool? attachments = null, AgentBroker.Worker.Attachments.AttachmentLimits? attachmentLimits = null, bool workerDataLayout = false,
        TimeSpan? pairingCheckPass = null, TimeSpan? pairingCheckInterval = null)
    {
        var store = new BrokerStore(workerDataLayout ? Path.Combine(directory, "store") : directory, clock: clock);
        BrokerIdentity? identity = null;
        WebApplication? app = null;
        PeerFederation? federation = null;
        try
        {
        identity = loadIdentity(directory, store.BrokerId);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => {
            k.Listen(IPAddress.Loopback, 0);
            k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(new HttpsConnectionAdapterOptions {
                ServerCertificate = identity.Certificate, ClientCertificateMode = ClientCertificateMode.AllowCertificate,
                ClientCertificateValidation = (_, _, _) => true }));
        });
        app = builder.Build(); var probe = new PairingProbe();
        app.Use(async (context, next) => {
            if (context.Request.Path.StartsWithSegments("/federation") && probe.BeforeResponse is { } beforeResponse)
                context.Response.OnStarting(() => beforeResponse(context));
            if (context.Request.Path.StartsWithSegments("/federation/mailbox-only") && probe.BeforeMailbox is { } beforeMailbox &&
                await beforeMailbox(context)) return;
            if (context.Request.Path.StartsWithSegments("/federation/amendments") && probe.BeforeAmendment is { } beforeAmendment &&
                await beforeAmendment(context)) return;
            if (context.Request.Path == "/federation/messages" && probe.BeforeMessages is { } beforeMessages &&
                await beforeMessages(context)) return;
            if (context.Request.Path.StartsWithSegments("/federation/receipts") && probe.BeforeReceipt is { } beforeReceipt &&
                await beforeReceipt(context)) return;
            if (context.Request.Path.StartsWithSegments("/federation/attachments"))
            {
                Interlocked.Increment(ref probe.AttachmentRequests);
                if (probe.BeforeAttachment is { } beforeAttachment && await beforeAttachment(context)) return;
            }
            if (context.Request.Path == "/broker/info")
            {
                Interlocked.Increment(ref probe.InfoRequests);
                if (probe.BeforeInfo is { } beforeInfo && await beforeInfo(context)) return;
            }
            if (context.Request.Path == "/federation/directory")
            {
                Interlocked.Increment(ref probe.DirectoryRequests);
                if (probe.BeforeDirectory is { } beforeDirectory) await beforeDirectory();
                if (probe.InterceptDirectory is { } interceptDirectory && await interceptDirectory(context)) return;
            }
            if (context.Request.Path == "/federation/revoke/v1")
            {
                Interlocked.Increment(ref probe.RevokeRequests);
                if (probe.BeforeRevoke is { } beforeRevoke && await beforeRevoke(context)) return;
            }
            if (context.Request.Path == "/pair/request" && probe.BeforeRequest is { } beforeRequest)
            {
                context.Request.EnableBuffering();
                using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true))
                    probe.LastRequest = await reader.ReadToEndAsync();
                context.Request.Body.Position = 0;
                await beforeRequest();
            }
            if (context.Request.Path != "/pair/approve") { await next(context); return; }
            context.Request.EnableBuffering();
            using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true))
                probe.LastApproval = await reader.ReadToEndAsync();
            context.Request.Body.Position = 0;
            // Lane 1211-revoke r5b: holds an inbound approval before the handler sees it, so a check can let the other
            // direction complete first (simultaneous approval).
            if (probe.BeforeApprove is { } beforeApprove) await beforeApprove();
            // r5d: holds the next answer after the handler computed it and before it is sent, so an answer prepared before a
            // later change can arrive after it.
            if (Interlocked.Exchange(ref probe.HoldNextApprovalResponse, null) is { } hold)
            {
                Stream sending = context.Response.Body;
                await using var computed = new MemoryStream();
                context.Response.Body = computed;
                try { await next(context); }
                finally { context.Response.Body = sending; }
                await hold();
                computed.Position = 0;
                await computed.CopyToAsync(sending);
                return;
            }
            if (!probe.DropNextApprovalResponse) { await next(context); return; }
            probe.DropNextApprovalResponse = false;
            Stream original = context.Response.Body;
            await using var capture = new MemoryStream();
            context.Response.Body = capture;
            try { await next(context); context.Abort(); }
            finally { context.Response.Body = original; }
        });
        federation = new PeerFederation(store, identity, new(directory, "Synthetic broker", LanPort: 0, EnableLan: enableLan), enableDiscovery: false, clock: clock)
        { DiscoverySource = discovered, ReconnectInterval = reconnectInterval ?? TimeSpan.FromSeconds(5),
          // Lane 1211-revoke: the pairing check loop runs in every LAN node; an hour unless a check asks, so no other check
          // sees a background directory read.
          PairingCheckPass = pairingCheckPass ?? TimeSpan.FromHours(1), PairingCheckInterval = pairingCheckInterval ?? TimeSpan.FromSeconds(60),
          Attachments = attachments is { } enabled ? new AgentBroker.Worker.Attachments.AttachmentStore(directory, store, enabled, clock, attachmentLimits) : null };
        federation.MapEndpoints(app); await app.StartAsync(); await federation.StartAsync(default);
        return new Node { Directory = directory, Store = store, Identity = identity, Federation = federation, App = app,
            Endpoint = app.Urls.Single(u => u.StartsWith("https://", StringComparison.Ordinal)) + "/",
            HttpEndpoint = app.Urls.Single(u => u.StartsWith("http://", StringComparison.Ordinal)) + "/", Pairing = probe };
        }
        catch (Exception failure)
        {
            try
            {
                await DisposeAllAsync(() => federation?.DisposeAsync() ?? ValueTask.CompletedTask,
                    async () => { if (app is not null) await app.StopAsync(); },
                    () => app?.DisposeAsync() ?? ValueTask.CompletedTask,
                    () => { identity?.Dispose(); return ValueTask.CompletedTask; },
                    () => { store.Dispose(); return ValueTask.CompletedTask; });
            }
            catch (Exception cleanup) { throw new AggregateException("Synthetic node setup and cleanup failed.", failure, cleanup); }
            throw;
        }
    }
    public BrokerSession Register(string name, bool privateSession = false)
    {
        var session = new BrokerSession(new(Store.BrokerId, name, Guid.NewGuid()), name, "synthetic",
            SessionCapabilities.Receive | SessionCapabilities.WakeIdle | SessionCapabilities.Reply, SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(1), privateSession);
        Store.Register(session); return session;
    }
    public HttpClient Client(BrokerIdentity? client = null)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert?.GetCertHashString(HashAlgorithmName.SHA256) == Identity.Fingerprint };
        if (client is not null) handler.ClientCertificates.Add(client.Certificate);
        return new(handler) { BaseAddress = new Uri(Endpoint), Timeout = TimeSpan.FromSeconds(10) };
    }
    public ValueTask DisposeAsync()
    {
        lock (disposalGate) return new(disposal ??= DisposeAllAsync(() => Federation.DisposeAsync(),
            async () => await App.StopAsync(), () => App.DisposeAsync(),
            () => { Identity.Dispose(); return ValueTask.CompletedTask; },
            () => { Store.Dispose(); return ValueTask.CompletedTask; }).AsTask());
    }
    internal static async ValueTask DisposeAllAsync(params Func<ValueTask>[] dispose)
    {
        List<Exception>? failures = null;
        foreach (var action in dispose)
            try { await action(); } catch (Exception error) { (failures ??= []).Add(error); }
        if (failures is not null) throw new AggregateException("Synthetic node cleanup failed.", failures);
    }
}

sealed class PairingProbe
{
    public Func<HttpContext, Task<bool>>? BeforeMessages;
    public Func<HttpContext, Task<bool>>? BeforeMailbox;
    public Func<HttpContext, Task<bool>>? BeforeAmendment;
    public Func<HttpContext, Task<bool>>? BeforeReceipt;
    public Func<HttpContext, Task>? BeforeResponse;
    public Func<HttpContext, Task<bool>>? BeforeInfo;
    public int InfoRequests;
    public Func<Task>? BeforeDirectory;
    // Lane 1211-revoke: every /federation/directory and /federation/revoke/v1 request, and an optional revoke interception.
    public int DirectoryRequests, RevokeRequests;
    public Func<HttpContext, Task<bool>>? BeforeRevoke;
    // Answers a directory request itself when it returns true (design r3: a 500, an invalid body, a silent broker).
    public Func<HttpContext, Task<bool>>? InterceptDirectory;
    public Func<Task>? BeforeRequest;
    public string? LastRequest;
    public bool DropNextApprovalResponse;
    public string? LastApproval;
    public Func<Task>? BeforeApprove;
    public Func<Task>? HoldNextApprovalResponse;
    // Lane F: every /federation/attachments request this node served or intercepted, and an optional interception.
    public int AttachmentRequests;
    public Func<HttpContext, Task<bool>>? BeforeAttachment;
}
