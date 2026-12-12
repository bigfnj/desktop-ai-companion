using System.Text.Json.Nodes;
using AgentBroker.Core;

// Lane 1211-revoke (AgentBroker 2.1.0, design r3, with r4's repairs of J's findings 2 and 3 on it): the pairing witness, its
// publication in the store, and the local control token. A pair id belongs to a saved trust only through a row naming its
// broker, certificate and exact witness (PairedAt, instant AND offset); this writer never issues the same witness twice while
// the pairing file survives, a stop at any point leaves every saved pairing with its own row, nothing is written after a
// commit, a pairing an older writer saved never matches a row, and an invalid pairing file is ignored whole. The token is
// the pairing's generation, so no later pairing repeats it, even one issued a lost pairing's witness.
// Each label has a killing mutation recorded in the lane's evidence (lanes/revoke-1211).
internal static class PairingStoreChecks
{
    private const string PairingFile = "broker-pairings-v1.json";

    public static int Run(string root)
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }
        var clock = new TestClock(); // never advanced here: every pairing below happens at one instant
        string cert(char ch) => new(ch, 64);
        PeerTrust Peer(Guid id, char ch) => new(id, "Synthetic paired broker", "https://192.0.2.60:7433/", cert(ch), clock.GetUtcNow());
        Guid idB = Guid.NewGuid(), idC = Guid.NewGuid();
        string Dir(string name) => Path.Combine(root, "pairings-" + name);
        string FileText(string directory) => File.ReadAllText(Path.Combine(directory, PairingFile));

        // A fixed clock: a re-pair after a revoke, and a replacement while saved, each get a new witness and a new token, and
        // the last issued instant survives a reopen.
        PeerTrust p3;
        using (var store = new BrokerStore(Dir("witness"), clock: clock))
        {
            Guid id1 = Guid.NewGuid(), id2 = Guid.NewGuid(), id3 = Guid.NewGuid();
            PeerTrust p1 = store.AuthorizePeer(Peer(idB, 'B'), id1);
            bool first = store.PairingId(idB) == id1 && p1.PairedAt.Offset == BrokerStore.WitnessOffset;
            store.RevokePeer(idB);
            PeerTrust p2 = store.AuthorizePeer(Peer(idB, 'B'), id2);
            bool afterRevoke = p2.PairedAt.UtcTicks > p1.PairedAt.UtcTicks && store.PairingId(idB) == id2;
            p3 = store.AuthorizePeer(Peer(idB, 'B'), id3);
            Check(first && afterRevoke && p3.PairedAt.UtcTicks > p2.PairedAt.UtcTicks && store.PairingId(idB) == id3,
                "PAIRINGS_WITNESS_NEVER_REUSED: with a fixed clock, a re-pair after a revoke and a replacement while saved each get a new witness and pair id");
            store.RevokePeer(idB);
        }
        using (var store = new BrokerStore(Dir("witness"), clock: clock))
        {
            Guid id4 = Guid.NewGuid();
            PeerTrust p4 = store.AuthorizePeer(Peer(idB, 'B'), id4);
            Check(p4.PairedAt.UtcTicks > p3.PairedAt.UtcTicks && store.PairingId(idB) == id4,
                "PAIRINGS_LAST_ISSUED_DURABLE: after a reopen with nothing saved, the next witness is still above every one issued before");
        }

        // r5c (Codex L, gh372): the writer and the reader accept the same witness range. The highest instant's local time is
        // exactly DateTimeOffset.MaxValue (checked by arithmetic). A file at the accepted boundary below it is read, an ordinary
        // pairing then gets the highest instant, a reopen reads its pair id, and the next pairing, whether its bound comes from
        // LastIssued or (with the pairing file lost) from a saved trust, is refused before anything is written.
        long highest = BrokerStore.HighestWitnessUtcTicks;
        bool arithmetic = highest == 3155378975399999999L && DateTimeOffset.MaxValue.UtcTicks == 3155378975999999999L &&
            BrokerStore.WitnessOffset.Ticks == 600000000L && highest + BrokerStore.WitnessOffset.Ticks == DateTime.MaxValue.Ticks;
        string edge = Dir("witness-edge"), edgeLost = Dir("witness-edge-lost");
        Guid r1 = Guid.NewGuid(), r2 = Guid.NewGuid(), r3 = Guid.NewGuid();
        using (var store = new BrokerStore(edge, clock: clock)) store.AuthorizePeer(Peer(idB, 'B'), r1);
        var edgeFile = (JsonObject)JsonNode.Parse(FileText(edge))!;
        edgeFile["LastIssuedUtcTicks"] = highest - 1;
        File.WriteAllText(Path.Combine(edge, PairingFile), edgeFile.ToJsonString());
        string Refusal(BrokerStore store, PeerTrust peer, Guid pairingId)
        {
            try { store.AuthorizePeer(peer, pairingId); return "paired"; }
            catch (BrokerException error) { return error.Code; }
            catch (Exception error) when (error is not OutOfMemoryException) { return error.GetType().Name; }
        }
        bool boundaryRead = false, atHighest = false, reopenRead = false, refused = false, edgeKept = false, savedTrustRefused = false;
        string refusedCode = "", savedTrustCode = "";
        using (var store = new BrokerStore(edge, clock: clock))
        {
            boundaryRead = store.PairingId(idB) == r1;
            PeerTrust last = store.AuthorizePeer(Peer(idC, 'C'), r2);
            atHighest = last.PairedAt.UtcTicks == highest && last.PairedAt.Offset == BrokerStore.WitnessOffset &&
                last.PairedAt.DateTime.Ticks == DateTime.MaxValue.Ticks && store.PairingId(idC) == r2;
        }
        byte[] edgeBytes = File.ReadAllBytes(Path.Combine(edge, PairingFile));
        using (var store = new BrokerStore(edge, clock: clock))
        {
            reopenRead = store.PairingId(idB) == r1 && store.PairingId(idC) == r2 && Unreadable(edge) == 0;
            PeerTrust[] peersBefore = store.Peers().ToArray();
            refusedCode = Refusal(store, Peer(idB, 'B'), r3);
            refused = refusedCode == "pairing_witness_exhausted";
            edgeKept = store.Peers().SequenceEqual(peersBefore) && store.PairingId(idB) == r1 && store.PairingId(idC) == r2 &&
                File.ReadAllBytes(Path.Combine(edge, PairingFile)).AsSpan().SequenceEqual(edgeBytes);
        }
        Directory.CreateDirectory(edgeLost);
        foreach (string file in Directory.GetFiles(edge).Where(file => Path.GetFileName(file) != PairingFile))
            File.Copy(file, Path.Combine(edgeLost, Path.GetFileName(file)));
        using (var store = new BrokerStore(edgeLost, clock: clock))
        {
            PeerTrust[] peersBefore = store.Peers().ToArray();
            savedTrustCode = Refusal(store, Peer(Guid.NewGuid(), 'D'), Guid.NewGuid());
            savedTrustRefused = savedTrustCode == "pairing_witness_exhausted" && store.Peers().SequenceEqual(peersBefore) &&
                !File.Exists(Path.Combine(edgeLost, PairingFile));
        }
        Check(arithmetic && boundaryRead && atHighest && reopenRead && refused && edgeKept && savedTrustRefused,
            "PAIRINGS_WITNESS_RANGE_ROUND_TRIP: a file at the accepted boundary is read, the next pairing gets the highest witness (local time DateTimeOffset.MaxValue), a reopen reads its pair id, and the next pairing is refused as pairing_witness_exhausted with the trust, rows and file unchanged, also when a saved trust sets the bound (" +
            arithmetic + " " + boundaryRead + " " + atHighest + " " + reopenRead + " " + refused + " " + edgeKept + " " + savedTrustRefused + ", " + refusedCode + ", " + savedTrustCode + ")");

        // Design r4 (J's finding 2 on r3): the local control token is the pairing's generation, never its witness. A re-pair
        // and a replacement each get a new one, an endpoint refresh keeps it, a record no longer saved has none, and the
        // pairings read reports exactly these.
        using (var store = new BrokerStore(Dir("token"), clock: clock))
        {
            PeerTrust t1 = store.AuthorizePeer(Peer(idB, 'B'), Guid.NewGuid());
            Guid? first = store.PairingToken(t1);
            store.RevokePeer(idB);
            PeerTrust t2 = store.AuthorizePeer(Peer(idB, 'B'), Guid.NewGuid());
            Guid? second = store.PairingToken(t2);
            PeerTrust t3 = store.AuthorizePeer(Peer(idB, 'B'), Guid.NewGuid());
            Guid? third = store.PairingToken(t3);
            PeerTrust c1 = store.AuthorizePeer(Peer(idC, 'C'), Guid.NewGuid());
            Guid? beforeRefresh = store.PairingToken(c1);
            bool refreshed = store.TryRefreshPeerEndpoint(c1, store.CapturePeerAuthorization(c1)!, "https://192.0.2.62:7433/");
            PeerTrust c2 = store.Peers().Single(peer => peer.BrokerId == idC);
            var listed = store.PairingTokens();
            Check(first is not null && second is not null && third is not null && first != second && second != third && first != third &&
                store.PairingToken(t1) is null && store.PairingToken(t2) is null && refreshed && beforeRefresh is not null &&
                store.PairingToken(c2) == beforeRefresh && store.PairingToken(c1) is null && listed.Count == 2 &&
                listed.Single(row => row.Peer == t3).Token == third && listed.Single(row => row.Peer == c2).Token == beforeRefresh,
                "PAIRINGS_TOKEN_PER_GENERATION: a re-pair and a replacement each get a new pairing token, an endpoint refresh keeps it, a record no longer saved has none, and the pairings read reports exactly these");
        }

        // After a revoke, a lost pairing file and a reopen, a re-pair with the clock unchanged is issued exactly the old
        // pairing's witness (nothing saved remembers it) but never its token, so a revoke armed for the old pairing removes
        // nothing.
        PeerTrust lostPairing;
        Guid lostToken;
        using (var store = new BrokerStore(Dir("token-loss"), clock: clock))
        {
            lostPairing = store.AuthorizePeer(Peer(idB, 'B'), Guid.NewGuid());
            lostToken = store.PairingToken(lostPairing)!.Value;
            store.RevokePeer(idB);
        }
        File.Delete(Path.Combine(Dir("token-loss"), PairingFile));
        using (var store = new BrokerStore(Dir("token-loss"), clock: clock))
        {
            PeerTrust again = store.AuthorizePeer(Peer(idB, 'B'), Guid.NewGuid());
            bool sameWitness = again.PairedAt == lostPairing.PairedAt && again.PairedAt.Offset == lostPairing.PairedAt.Offset;
            RevokedPairing? stale = store.RevokePeerForNotice(idB, trust => store.PairingToken(trust) == lostToken);
            bool keptAfterStale = store.Peers().SingleOrDefault() == again;
            // The new pairing's own token exists and selects it (r5, Codex L).
            Guid? freshToken = store.PairingToken(again);
            RevokedPairing? current = freshToken is { } token ? store.RevokePeerForNotice(idB, trust => store.PairingToken(trust) == token) : null;
            Check(sameWitness && freshToken is not null && freshToken != lostToken && stale is null && keptAfterStale && current?.Peer == again &&
                store.Peers().Count == 0,
                "PAIRINGS_TOKEN_NOT_REUSED_AFTER_LOSS: a re-pair issued a lost pairing's witness never gets its token, so a revoke armed for the lost pairing removes nothing, and its own token revokes it");
        }

        // An unchanged pairing reopened gets a new token (the generation is per run), so a revoke armed before a restart is stale.
        PeerTrust savedBeforeReopen;
        Guid beforeReopen;
        using (var store = new BrokerStore(Dir("token-reopen"), clock: clock))
        {
            savedBeforeReopen = store.AuthorizePeer(Peer(idB, 'B'), Guid.NewGuid());
            beforeReopen = store.PairingToken(savedBeforeReopen)!.Value;
        }
        Guid? reopenOneToken;
        using (var store = new BrokerStore(Dir("token-reopen"), clock: clock))
            reopenOneToken = store.PairingToken(store.Peers().Single());
        using (var store = new BrokerStore(Dir("token-reopen"), clock: clock))
        {
            PeerTrust savedAfterReopen = store.Peers().Single();
            // Two reopens, so a stamp fixed at open (the same on every run) is caught as well as one kept from before.
            Guid? reopenTwoToken = store.PairingToken(savedAfterReopen);
            Check(savedAfterReopen == savedBeforeReopen && reopenOneToken is not null && reopenTwoToken is not null &&
                reopenOneToken != beforeReopen && reopenTwoToken != reopenOneToken && reopenTwoToken != beforeReopen &&
                store.RevokePeerForNotice(idB, trust => store.PairingToken(trust) == beforeReopen || store.PairingToken(trust) == reopenOneToken) is null &&
                store.Peers().Count == 1,
                "PAIRINGS_TOKEN_RESETS_ON_REOPEN: the same saved pairing gets a new token after a reopen, and the old one selects nothing");
        }

        // A stop after step 1 (pairing file written, state not committed): the saved pairing keeps its own row.
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid();
        PeerTrust stopSaved;
        bool stoppedAtState = false;
        using (var store = new BrokerStore(Dir("stop-file"), clock: clock))
        {
            stopSaved = store.AuthorizePeer(Peer(idB, 'B'), s1);
            store.CommitStageProbe = stage => { if (stage == "notices") throw new IOException("synthetic stop after the pairing file"); };
            try { store.AuthorizePeer(Peer(idB, 'B'), s2); } catch (IOException) { stoppedAtState = true; }
            store.CommitStageProbe = null;
        }
        using (var store = new BrokerStore(Dir("stop-file"), clock: clock))
        {
            Check(stoppedAtState && store.Peers().Single() is { } kept && kept.PairedAt == stopSaved.PairedAt &&
                kept.PairedAt.Offset == stopSaved.PairedAt.Offset && store.PairingId(idB) == s1,
                "PAIRINGS_STOP_AFTER_FILE: a stop after the pairing file is written and before the state commit leaves the saved pairing with its own pair id");
        }

        // Design r4 (J's finding 3 on r3): nothing is written after a commit. A replacement writes the pairing file once, before
        // its commit, and leaves the replaced pairing's row there naming nothing (a stop right after the commit is this same
        // state), and a reopen names the new pairing. A revoke and a pairing without a pair id write nothing, so a pairing file
        // that cannot be written then changes neither the committed answer nor the store's next answers.
        Guid u1 = Guid.NewGuid(), u2 = Guid.NewGuid();
        int pairingWrites = 0, laterWrites = 0;
        bool reopened = false, revokeAnswered = false, legacyKept = false;
        using (var store = new BrokerStore(Dir("no-post-commit"), clock: clock))
        {
            store.AuthorizePeer(Peer(idB, 'B'), u1);
            store.CommitStageProbe = stage => { if (stage == "pairing-file-ready") pairingWrites++; };
            store.AuthorizePeer(Peer(idB, 'B'), u2);
            store.CommitStageProbe = null;
        }
        string afterReplace = FileText(Dir("no-post-commit"));
        byte[] FileBytes(string directory) => File.ReadAllBytes(Path.Combine(directory, PairingFile));
        byte[] bytesBefore = FileBytes(Dir("no-post-commit"));
        bool bytesKept = false;
        using (var store = new BrokerStore(Dir("no-post-commit"), clock: clock))
        {
            reopened = store.PairingId(idB) == u2;
            PeerTrust saved = store.Peers().Single();
            store.CommitStageProbe = stage => { if (stage == "pairing-file-ready") { laterWrites++; throw new IOException("synthetic pairing file failure"); } };
            RevokedPairing? revoked = null;
            try { revoked = store.RevokePeerForNotice(idB); } catch (IOException) { }
            try { revokeAnswered = revoked is { } r && r.PairingId == u2 && r.Peer == saved && store.Peers().Count == 0 && store.PairingId(idB) is null; }
            catch (IOException) { }
            try { store.AuthorizePeer(Peer(idC, 'C')); legacyKept = store.Peers().SingleOrDefault()?.BrokerId == idC && store.PairingId(idC) is null; }
            catch (IOException) { }
            store.CommitStageProbe = null;
            // The file itself is unchanged across the revoke and the legacy pairing, whatever writer a cleanup might use (r5).
            bytesKept = FileBytes(Dir("no-post-commit")).AsSpan().SequenceEqual(bytesBefore);
        }
        Check(pairingWrites == 1 && laterWrites == 0 && afterReplace.Contains(u1.ToString(), StringComparison.OrdinalIgnoreCase) &&
            afterReplace.Contains(u2.ToString(), StringComparison.OrdinalIgnoreCase) && reopened && revokeAnswered && legacyKept && bytesKept,
            "PAIRINGS_NO_POST_COMMIT_WRITE: a pairing writes the pairing file once, before its commit, leaving the replaced row; a revoke and a pairing without a pair id write nothing, so a failing file never touches their answers");

        // A pairing whose pairing file cannot be written commits nothing and leaves the store usable: the saved pairing keeps
        // its pair id at once, and the next pairing completes.
        using (var store = new BrokerStore(Dir("step-one"), clock: clock))
        {
            Guid f1 = Guid.NewGuid(), f2 = Guid.NewGuid(), f3 = Guid.NewGuid();
            PeerTrust kept = store.AuthorizePeer(Peer(idB, 'B'), f1);
            store.CommitStageProbe = stage => { if (stage == "pairing-file-ready") throw new IOException("synthetic pairing file failure"); };
            bool failed = false, unchanged = false, next = false;
            try { store.AuthorizePeer(Peer(idB, 'B'), f2); } catch (IOException) { failed = true; }
            store.CommitStageProbe = null;
            try { unchanged = store.Peers().Single() == kept && store.PairingId(idB) == f1; } catch (IOException) { }
            try { store.AuthorizePeer(Peer(idB, 'B'), f3); next = store.PairingId(idB) == f3; } catch (IOException) { }
            // The same at the replace boundary (r5, Codex L): the file was replaced, then the write reported an error.
            Guid f4 = Guid.NewGuid(), f5 = Guid.NewGuid();
            PeerTrust? beforeReplaceError = null;
            try { beforeReplaceError = store.Peers().Single(); } catch (IOException) { }
            store.CommitStageProbe = stage => { if (stage == "pairing-file-replaced") throw new IOException("synthetic error after the replace"); };
            bool failedAfterReplace = false, unchangedAfterReplace = false, nextAfterReplace = false;
            try { store.AuthorizePeer(Peer(idB, 'B'), f4); } catch (IOException) { failedAfterReplace = true; }
            store.CommitStageProbe = null;
            try { unchangedAfterReplace = store.Peers().Single() == beforeReplaceError && store.PairingId(idB) == f3; } catch (IOException) { }
            try { store.AuthorizePeer(Peer(idB, 'B'), f5); nextAfterReplace = store.PairingId(idB) == f5; } catch (IOException) { }
            Check(failed && unchanged && next && failedAfterReplace && unchangedAfterReplace && nextAfterReplace,
                "PAIRINGS_STEP1_FAILURE_USABLE: a pairing whose pairing file cannot be written, before or after the replace, fails with nothing committed, and the store answers at once and pairs next time");
        }

        // An older writer saves PairedAt from its clock (offset zero), here at the very instant of a witness: never a match.
        // An endpoint refresh keeps the record's PairedAt, so the same pairing keeps its pair id.
        using (var store = new BrokerStore(Dir("older-writer"), clock: clock))
        {
            Guid w1 = Guid.NewGuid(), w2 = Guid.NewGuid();
            PeerTrust ours = store.AuthorizePeer(Peer(idB, 'B'), w1);
            store.AuthorizePeer(Peer(idB, 'B') with { PairedAt = new DateTimeOffset(ours.PairedAt.UtcTicks, TimeSpan.Zero) });
            Check(store.PairingId(idB) is null && store.RevokePeerForNotice(idB) is { PairingId: null },
                "PAIRINGS_OLDER_WRITER_UNCONFIRMED: a pairing an older writer saved at a witness's instant matches no row, so its revoke tells nobody");
            store.AuthorizePeer(Peer(idC, 'C'), w2);
            PeerTrust saved = store.Peers().Single(peer => peer.BrokerId == idC);
            bool refreshed = store.TryRefreshPeerEndpoint(saved, store.CapturePeerAuthorization(saved)!, "https://192.0.2.61:7433/");
            Check(refreshed && store.Peers().Single(peer => peer.BrokerId == idC).Endpoint == "https://192.0.2.61:7433/" && store.PairingId(idC) == w2,
                "PAIRINGS_ENDPOINT_REFRESH_KEPT: an endpoint refresh keeps the pairing's witness and pair id");
        }

        // A notice about either epoch of a replaced pairing: only the current generation with the current pair id ends it.
        using (var store = new BrokerStore(Dir("epochs"), clock: clock))
        {
            Guid e1 = Guid.NewGuid(), e2 = Guid.NewGuid();
            PeerTrust first = store.AuthorizePeer(Peer(idB, 'B'), e1);
            var a1 = store.CapturePeerAuthorization(first)!;
            PeerTrust second = store.AuthorizePeer(Peer(idB, 'B'), e2);
            var a2 = store.CapturePeerAuthorization(second)!;
            bool unchanged = store.RevokePeerIfPairing(a1, e1) == PeerRevokeDecision.Changed &&
                store.RevokePeerIfPairing(a1, e2) == PeerRevokeDecision.Changed &&
                store.RevokePeerIfPairing(a2, e1) == PeerRevokeDecision.Mismatch && store.PairingId(idB) == e2;
            Check(unchanged && store.RevokePeerIfPairing(a2, e2) == PeerRevokeDecision.Revoked && store.Peers().Count == 0,
                "PAIRINGS_NOTICE_EPOCHS: a notice about the replaced pairing, or naming its id, changes nothing; the current one ends it");
        }

        // Every invalid-file rule: the whole file is ignored, one event says so, the trust and its local revoke still work.
        Guid v1 = Guid.NewGuid();
        string baseDir = Dir("invalid-base");
        using (var store = new BrokerStore(baseDir, clock: clock)) store.AuthorizePeer(Peer(idB, 'B'), v1);
        JsonObject Parse() => (JsonObject)JsonNode.Parse(FileText(baseDir))!;
        JsonObject sample = Parse();
        Check(sample["Version"] is not null && sample["BrokerId"] is not null && sample["LastIssuedUtcTicks"] is not null &&
            sample["Entries"] is JsonArray { Count: 1 } entries && entries[0]!["PairedAt"] is not null && entries[0]!["PairingId"] is not null &&
            entries[0]!["CertificateSha256"] is not null && entries[0]!["BrokerId"] is not null,
            "PAIRINGS_INVALID_FIXTURE: the pairing file has the members the invalid cases edit");
        JsonObject Row(JsonObject file) => (JsonObject)file["Entries"]!.AsArray()[0]!;
        JsonObject Edited(Action<JsonObject> edit) { var file = Parse(); edit(file); return file; }
        string AtOffsetZero(JsonObject row) => DateTimeOffset.Parse(row["PairedAt"]!.GetValue<string>()).ToOffset(TimeSpan.Zero).ToString("O");
        var cases = new (string Name, string Text)[]
        {
            ("OVERSIZED", Parse().ToJsonString() + new string(' ', 70 * 1024)),
            ("MALFORMED", "{"),
            ("VERSION", Edited(file => file["Version"] = 2).ToJsonString()),
            ("OTHER_BROKER", Edited(file => file["BrokerId"] = Guid.NewGuid().ToString()).ToJsonString()),
            ("ENTRIES_NULL", Edited(file => file["Entries"] = null).ToJsonString()),
            ("NULL_ROW", Edited(file => file["Entries"]!.AsArray().Add(null)).ToJsonString()),
            ("TOO_MANY", Edited(file =>
            {
                var rows = file["Entries"]!.AsArray();
                for (int i = 0; i < 64; i++)
                {
                    var extra = (JsonObject)Row(file).DeepClone();
                    extra["BrokerId"] = Guid.NewGuid().ToString(); extra["PairingId"] = Guid.NewGuid().ToString();
                    rows.Add(extra);
                }
            }).ToJsonString()),
            // r5c: the inclusive endpoint. The highest witness instant itself is read (PAIRINGS_WITNESS_RANGE_ROUND_TRIP); one tick above it is not.
            ("LAST_ISSUED_RANGE", Edited(file => file["LastIssuedUtcTicks"] = BrokerStore.HighestWitnessUtcTicks + 1).ToJsonString()),
            ("ROW_ABOVE_LAST_ISSUED", Edited(file =>
                file["LastIssuedUtcTicks"] = DateTimeOffset.Parse(Row(file)["PairedAt"]!.GetValue<string>()).UtcTicks - 1).ToJsonString()),
            ("EMPTY_BROKER", Edited(file => Row(file)["BrokerId"] = Guid.Empty.ToString()).ToJsonString()),
            ("EMPTY_PAIR_ID", Edited(file => Row(file)["PairingId"] = Guid.Empty.ToString()).ToJsonString()),
            ("CERT_LENGTH", Edited(file => Row(file)["CertificateSha256"] = cert('B')[..63]).ToJsonString()),
            ("CERT_HEX", Edited(file => Row(file)["CertificateSha256"] = cert('G')).ToJsonString()),
            ("OFFSET", Edited(file => Row(file)["PairedAt"] = AtOffsetZero(Row(file))).ToJsonString()),
            ("DUPLICATE_WITNESS", Edited(file =>
            {
                var extra = (JsonObject)Row(file).DeepClone();
                extra["PairingId"] = Guid.NewGuid().ToString();
                file["Entries"]!.AsArray().Add(extra);
            }).ToJsonString()),
            ("DUPLICATE_PAIR_ID", Edited(file =>
            {
                var extra = (JsonObject)Row(file).DeepClone();
                extra["BrokerId"] = Guid.NewGuid().ToString();
                file["Entries"]!.AsArray().Add(extra);
            }).ToJsonString()),
        };
        int Unreadable(string directory) => Path.Combine(directory, "broker-events.jsonl") is var events && File.Exists(events)
            ? File.ReadAllLines(events).Count(line => line.Contains("\"pairing_ids_unreadable\"", StringComparison.Ordinal)) : 0;
        string Copy(string name, string? text)
        {
            string target = Dir("invalid-" + name.ToLowerInvariant());
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(baseDir)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            if (text is not null) File.WriteAllText(Path.Combine(target, PairingFile), text);
            return target;
        }
        string control = Copy("CONTROL", null);
        int baseEvents = Unreadable(baseDir);
        using (var store = new BrokerStore(control, clock: clock))
            Check(baseEvents == 0 && store.PairingId(idB) == v1 && Unreadable(control) == 0,
                "PAIRINGS_INVALID_CONTROL: the unedited pairing file is read and names the saved pairing");
        foreach (var (name, text) in cases)
        {
            string directory = Copy(name, text);
            bool ignored = false, localRevoke = false;
            // A store that cannot open over the file fails this case by its label, never the whole run.
            try
            {
                using var store = new BrokerStore(directory, clock: clock);
                ignored = store.Peers().Single().BrokerId == idB && store.PairingId(idB) is null && Unreadable(directory) == 1;
                localRevoke = store.RevokePeerForNotice(idB) is { PairingId: null } && store.Peers().Count == 0;
            }
            catch (Exception error) when (error is not OutOfMemoryException) { }
            Check(ignored && localRevoke, "PAIRINGS_INVALID_FILE_" + name + ": the whole file is ignored, the event says so once, and the local revoke still works");
        }

        // The next pairing rewrites an ignored file, which then reads cleanly.
        string rewritten = Copy("REWRITTEN", "{");
        Guid fresh = Guid.NewGuid();
        using (var store = new BrokerStore(rewritten, clock: clock)) store.AuthorizePeer(Peer(idB, 'B'), fresh);
        using (var store = new BrokerStore(rewritten, clock: clock))
            Check(store.PairingId(idB) == fresh && Unreadable(rewritten) == 1,
                "PAIRINGS_INVALID_FILE_REWRITTEN: the next pairing rewrites an ignored file, and the reopened store reads it without a new event");
        return passed;
    }
}
