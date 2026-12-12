using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentBroker.Core;

// Lane 1211-revoke (design r2, J's finding 1): what a paired broker's revoke notice decided here. Only Revoked changed anything.
public enum PeerRevokeDecision { Revoked, Changed, Mismatch }

// The exact trust a local revoke removed, read and removed under one store lock, and the pair id both brokers agreed when that
// pairing completed (its RequestId). PairingId is null when this broker cannot prove one (made before 2.1.0, or by an older
// worker, or the pairing file was unreadable): the revoke is then local only and says so.
public sealed record RevokedPairing(PeerTrust Peer, Guid? PairingId);

public sealed partial class BrokerStore
{
    // Lane 1211-revoke, design r3 (J's findings 1 and 2 on r2). The witness of a pairing is its PairedAt exactly as committed
    // in broker-state.json, instant AND offset; broker-state.json keeps its shape, only the value this writer puts there
    // changes. Every pairing saved with a pair id gets a PairedAt this writer issues: offset WitnessOffset, and an instant
    // above every saved trust's and above LastIssued, the highest instant the pairing file records, so no two rows the file
    // can hold share a witness, even with a fixed clock. That is a high-water mark only while the file survives (design r4,
    // J's finding 2 on r3): once it is lost or ignored, nothing remembers an instant issued to a pairing since revoked, and a
    // later pairing may be issued it again. Its rows went with the file, so no row names the wrong pairing, but the witness
    // identifies nothing else; the local control token is the pairing's generation instead (PairingToken). Older workers
    // write GetUtcNow (offset zero), so no pairing an older worker made, re-made or replaced can match a row: it reads as
    // unconfirmed, the manual fallback. An endpoint refresh (record `with`) keeps it.
    internal static readonly TimeSpan WitnessOffset = TimeSpan.FromMinutes(1);
    private const string PairingFile = "broker-pairings-v1.json";
    private const int MaximumPairingFileBytes = 64 * 1024;
    // r5c (Codex L, gh372): the highest witness instant this writer issues and this reader accepts, one set for both. At the
    // marker offset its local time is exactly DateTimeOffset.MaxValue (3155378975999999999 - 600000000 = 3155378975399999999 UTC
    // ticks), the last instant a witness can be written and read back. LastIssued and every row are at most this; a pairing whose
    // next witness would pass it is refused before anything is written (pairing_witness_exhausted), so nothing this writer
    // commits is ever rejected when the file is read again.
    internal static readonly long HighestWitnessUtcTicks = DateTimeOffset.MaxValue.UtcTicks - WitnessOffset.Ticks;
    private sealed record PairingRow(Guid BrokerId, string CertificateSha256, DateTimeOffset PairedAt, Guid PairingId);
    private sealed record PairingRows(int Version, Guid BrokerId, long LastIssuedUtcTicks, List<PairingRow> Entries);
    // The rows as last read (those naming a saved trust) or written. A replaced or revoked pairing's row names nothing and
    // stays until the next pairing's write drops it, so a broker has at most two: its saved pairing's and one naming nothing.
    private List<PairingRow> pairingRows = [];
    private long lastIssuedUtcTicks;
    private string PairingPath => Path.Combine(Path.GetDirectoryName(path)!, PairingFile);

    private static bool SameWitness(DateTimeOffset a, DateTimeOffset b) => a.UtcTicks == b.UtcTicks && a.Offset == b.Offset;

    // Every row carries the marker offset (issued here, or checked at open), so comparing the offset in SameWitness is what keeps
    // a pairing an older writer saved (offset zero) from matching a row, at the same instant too.
    private static bool Names(PairingRow row, PeerTrust peer) => row.BrokerId == peer.BrokerId &&
        SameWitness(row.PairedAt, peer.PairedAt) &&
        string.Equals(row.CertificateSha256, peer.CertificateSha256, StringComparison.OrdinalIgnoreCase);

    // The single row naming this exact trust, or null (none, or, defensively, more than one).
    private Guid? PairingIdOf(PeerTrust peer)
    {
        PairingRow? found = null;
        foreach (var row in pairingRows)
        {
            if (!Names(row, peer)) continue;
            if (found is not null) return null;
            found = row;
        }
        return found?.PairingId;
    }

    // The agreed pair id of the saved trust for brokerId, or null (not paired, or no provable id).
    public Guid? PairingId(Guid brokerId)
    {
        lock (gate)
        {
            EnsureOpen();
            return state.Peers.Find(p => p.BrokerId == brokerId) is { } peer ? PairingIdOf(peer) : null;
        }
    }

    // Design r4 (J's finding 2 on r3): names one pairing generation for the local control pipe, so a revoke the owner armed
    // is refused when the pairing changed after it was shown. It is derived from the generation stamp this store issues at
    // every pairing and at every open (peerAuthorizations), never from PairedAt, so no later pairing reproduces it, not even
    // one issued the same witness after the pairing file was lost. Every token changes when the worker restarts, so a revoke
    // armed before a restart is refused as stale, on purpose. Not a secret and never sent to a peer.
    public static Guid PairingToken(PeerAuthorization authorization)
    {
        string text = "agentbroker-pairing-token/v2|" + authorization.BrokerId.ToString("N") + "|" + authorization.Stamp.ToString("N");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));
    }

    // The token of exactly this saved trust (the record as saved now), or null when it is not the saved one.
    public Guid? PairingToken(PeerTrust peer)
    {
        lock (gate) return CapturePeerAuthorization(peer) is { } authorization ? PairingToken(authorization) : null;
    }

    // Every saved trust with its token, read under one store lock, for the local control pipe's pairings read. r5e (Codex L's
    // review of 449c64c2): with its agreed pair id too (null when none is provable), read under the same lock, so the pane can
    // tell which request a saved pairing completed; the token is a generation stamp and names no request.
    public IReadOnlyList<(PeerTrust Peer, Guid Token, Guid? PairingId)> PairingTokens()
    {
        lock (gate)
        {
            EnsureOpen();
            return state.Peers.Select(peer => (Peer: peer, Token: PairingToken(peer)))
                .Where(row => row.Token is not null).Select(row => (row.Peer, row.Token!.Value, PairingIdOf(row.Peer))).ToArray();
        }
    }

    // At open. Anything invalid makes the whole file ignored: every pairing then reads as unconfirmed (its revoke tells nobody
    // and says so), the event log records it, and the next pairing rewrites the file. A local revoke never depends on it.
    private void LoadPairingRows()
    {
        PairingRows? saved;
        try
        {
            var info = new FileInfo(PairingPath);
            if (!info.Exists) return;
            if (info.Length > MaximumPairingFileBytes) { PairingRowsUnreadable("oversized"); return; }
            saved = JsonSerializer.Deserialize<PairingRows>(File.ReadAllBytes(PairingPath), JournalJson);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { PairingRowsUnreadable(error is JsonException ? "malformed" : "unreadable"); return; }
        // A null Entries never gets here: the journal options respect nullable annotations, so it is a JsonException above.
        // r5c (Codex L, gh372): LastIssued is at most the highest witness instant, inclusive, and (below) at least every row's
        // instant, so rows are in range too. No separate lower bound: with rows the row rule rejects a negative value, and with
        // none it is harmless (the next witness is above the clock).
        if (saved is not { Version: 1 } || saved.BrokerId != state.BrokerId ||
            saved.Entries.Count > 2 * limits.MaximumPeers || saved.LastIssuedUtcTicks > HighestWitnessUtcTicks)
        { PairingRowsUnreadable("invalid"); return; }
        var witnesses = new HashSet<(Guid, long)>();
        var ids = new HashSet<Guid>();
        foreach (var row in saved.Entries)
        {
            if (row is null || row.BrokerId == Guid.Empty || row.PairingId == Guid.Empty || row.CertificateSha256 is not { Length: 64 } ||
                !row.CertificateSha256.All(Uri.IsHexDigit) || row.PairedAt.Offset != WitnessOffset ||
                row.PairedAt.UtcTicks > saved.LastIssuedUtcTicks ||
                !witnesses.Add((row.BrokerId, row.PairedAt.UtcTicks)) || !ids.Add(row.PairingId))
            { PairingRowsUnreadable("invalid"); return; }
        }
        lastIssuedUtcTicks = saved.LastIssuedUtcTicks;
        pairingRows = saved.Entries.Where(NamesSavedTrust).ToList();
    }

    private bool NamesSavedTrust(PairingRow row) => state.Peers.Find(p => p.BrokerId == row.BrokerId) is { } peer && Names(row, peer);

    private void PairingRowsUnreadable(string reason) =>
        AppendEvent(new JsonObject { ["event"] = "pairing_ids_unreadable", ["reason"] = reason, ["file"] = PairingFile });

    // Under the store lock. Throws on failure; callers decide whether that matters.
    private void SavePairingRows(List<PairingRow> rows, long lastIssued)
    {
        string temporary = PairingPath + ".next";
        try
        {
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(output, new PairingRows(1, state.BrokerId, lastIssued, rows), JournalJson);
                output.Flush(true);
            }
            CommitStageProbe?.Invoke("pairing-file-ready");
            ReplaceFile(temporary, PairingPath);
            CommitStageProbe?.Invoke("pairing-file-replaced");
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Under the store lock, before anything is written. Past the highest witness instant (from LastIssued or from a saved trust)
    // the pairing is refused, and the saved trust, the rows and the file stay exactly as they were.
    private DateTimeOffset IssueWitness()
    {
        long ticks = Math.Max(Now.UtcTicks, lastIssuedUtcTicks + 1);
        foreach (var saved in state.Peers) ticks = Math.Max(ticks, saved.PairedAt.UtcTicks + 1);
        if (ticks > HighestWitnessUtcTicks) Fail("pairing_witness_exhausted");
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(WitnessOffset);
    }

    // The caller is the local control boundary after both owners approved the pairing whose RequestId is pairingId. Returns the
    // trust as committed, whose PairedAt is the issued witness. Publication: (1) the pairing file gains this pairing's row,
    // every row naming a saved trust kept, so a stop here leaves the saved pairing with its own row; (2) the trust is
    // committed. Nothing is written after (2) (design r4, J's finding 3 on r3), so nothing can fail a committed pairing or
    // revoke, or fence the store: the row of a pairing this one replaced names nothing (its witness is at most LastIssued,
    // below every later one) and stays until the next pairing's step (1). A failure in (1) fails the pairing with nothing
    // committed and leaves the store usable.
    public PeerTrust AuthorizePeer(PeerTrust peer, Guid pairingId)
    {
        lock (gate)
        {
            EnsureOpen();
            if (pairingId == Guid.Empty) Fail("invalid_peer");
            CheckAuthorizable(peer);
            var committed = peer with { PairedAt = IssueWitness() };
            var rows = pairingRows.Where(NamesSavedTrust).Append(new PairingRow(committed.BrokerId, committed.CertificateSha256,
                committed.PairedAt, pairingId)).ToList();
            long issued = committed.PairedAt.UtcTicks;
            SavePairingRows(rows, issued);
            pairingRows = rows;
            lastIssuedUtcTicks = issued;
            AuthorizePeerCore(committed);
            return committed;
        }
    }

    // Lane 1211-revoke: the local revoke whose result is sent to the other broker. The trust removed and its pair id are read
    // and removed under one store lock, so the notice names exactly the pairing this revoke ended. With selected (design r3,
    // J's finding 2), only a saved trust it accepts is revoked; otherwise nothing changes and the answer is null, as it is
    // when nothing is saved for brokerId.
    public RevokedPairing? RevokePeerForNotice(Guid brokerId, Func<PeerTrust, bool>? selected = null)
    {
        lock (gate)
        {
            EnsureOpen();
            var peer = state.Peers.Find(p => p.BrokerId == brokerId);
            if (selected is not null && (peer is null || !selected(peer))) return null;
            Guid? pairingId = peer is null ? null : PairingIdOf(peer);
            RevokePeer(brokerId);
            return peer is null ? null : new RevokedPairing(peer, pairingId);
        }
    }

    // A paired broker's authenticated revoke notice. It ends the pairing only when the generation TLS authenticated is still
    // the current one here AND the notice names that pairing's agreed id; otherwise nothing changes (trust, receipts, rows).
    // A pairing with no provable id here (made before 2.1.0, or by an older worker) cannot be ended by any notice.
    public PeerRevokeDecision RevokePeerIfPairing(PeerAuthorization authorization, Guid pairingId)
    {
        lock (gate)
        {
            EnsureOpen();
            if (!IsPeerAuthorized(authorization) || state.Peers.Find(p => p.BrokerId == authorization.BrokerId) is not { } peer)
                return PeerRevokeDecision.Changed;
            if (pairingId == Guid.Empty || PairingIdOf(peer) != pairingId) return PeerRevokeDecision.Mismatch;
            RevokePeer(peer.BrokerId);
            return PeerRevokeDecision.Revoked;
        }
    }
}
