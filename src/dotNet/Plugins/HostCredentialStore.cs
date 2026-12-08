using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using DesktopAICompanion.ModuleKit;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.Plugins
{
    /// <summary>
    /// The one Claude Code sign-in token the host keeps for the modules the user allows (IHostCredentials, host 1.8.0;
    /// BACKLOG N-cli-token-02, the owner's decision of 2026-10-29). CompanionHost answers the interface through this; the
    /// design and the review it answered are under "#### feature/host-abi-180" in docs/DESIGN-REGISTER.md.
    ///
    /// THE GATE, on every read and every change: the caller must be a loaded module declaring
    /// ModulePermissions.ClaudeCodeSignIn (the declaration predicate CompanionHost hands in, its ModuleDeclares) AND hold
    /// the user's grant, recorded here in grants.json by the Modules pane (an Allow on the module's row, or a yes to an
    /// update that adds the flag). Refused is refused: nothing is read, written, imported or moved, and the refusal is
    /// logged by module id and reason only.
    ///
    /// THE FILE is one envelope, replaced whole by AtomicFile: a schema number, the revision, the state ("saved" with the
    /// DPAPI-sealed value, or "removed") and nothing else. No file is the store never used, revision 0. One file rather than
    /// a sealed blob beside a marker, so the state, the revision and the value can never disagree after a crash; it is
    /// named .json rather than the .dpapi the first design named because the DPAPI blob is now one member of it.
    ///
    /// ONE TRANSACTION PER CHANGE. Save, import and remove each take the store's CrossSessionLock (a Global mutex and a
    /// file lease, so a second instance of the app on the same data folder waits too), re-read the envelope under it,
    /// decide, commit, and release, on one thread with no await inside. An import commits only if the envelope it read
    /// UNDER THE LOCK still allows one, which is the compare-and-set the review asked for: a reader that saw an empty store,
    /// then lost the race to another module's save, finds the save there and imports nothing. Reads take no lock (the
    /// replace is atomic, so a reader sees the old envelope or the new one).
    ///
    /// The change callback runs after the lock is released; CompanionHost posts it to the UI thread and raises each
    /// handler on its own. Values never reach the log, the callback or an outcome.
    /// </summary>
    internal sealed class HostCredentialStore
    {
        internal const string DirectoryName = "credentials";
        internal const string ClaudeCodeSignInFileName = "claude-code-signin.json";
        internal const string GrantsFileName = "grants.json";
        internal const int MaximumValueCharacters = 4096;
        internal const int LockTimeoutMilliseconds = 5000;
        private const int Schema = 1;
        private const string SavedState = "saved";
        private const string RemovedState = "removed";
        private const string GrantsMember = "claudeCodeSignIn";

        /// <summary>Separates this store's DPAPI data from the same user's other DPAPI data; not a secret, and no boundary
        /// between modules (DPAPI CurrentUser opens for any process of the user, which is why the gate above exists).</summary>
        internal static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DesktopAICompanion.Host.Credentials.ClaudeCodeSignIn");

        private readonly string _directory;
        private readonly Func<string, bool> _declares;
        private readonly Action<string, string> _log;

        /// <summary>Called once per committed change (Saved, Imported, Removed; a NothingToRemove commits nothing), after the
        /// lock is released, with the credential and the revision now current. Never with a value. CompanionHost hands it
        /// on only to the modules allowed the credential (<see cref="Allows"/>).</summary>
        internal Action<HostCredentialId, long> Committed;

        /// <summary>How long a change waits for the store's lock before answering Unavailable; the self-test shortens it.</summary>
        internal int LockTimeout = LockTimeoutMilliseconds;

        /// <param name="directory">Where the envelope and the grants live: <see cref="DefaultDirectory"/> in the app.</param>
        /// <param name="declares">Whether a module id is a loaded module declaring ModulePermissions.ClaudeCodeSignIn.</param>
        /// <param name="log">The host's log, as (module id, line). Never handed a value.</param>
        internal HostCredentialStore(string directory, Func<string, bool> declares, Action<string, string> log)
        {
            _directory = directory;
            _declares = declares;
            _log = log;
            lock (LiveStores)
            {
                LiveStores.RemoveAll(w => { HostCredentialStore s; return !w.TryGetTarget(out s); });
                LiveStores.Add(new WeakReference<HostCredentialStore>(this));
            }
        }

        // A RECORDED ALLOW REACHES THE STORES ON ITS FOLDER (N-final-host-02). SetGrant is static, called by the Modules pane and
        // the start question, neither of which holds a host; since CredentialChanged reaches only allowed modules (N-audit-
        // runner-02), a module allowed just now heard nothing and kept its refused readings until it next read the store. Weak,
        // so the list pins no store and no host (a host has no teardown, and the self-tests make many).
        private static readonly List<WeakReference<HostCredentialStore>> LiveStores = new List<WeakReference<HostCredentialStore>>();

        /// <summary>Called with a module's id after an Allow for it was recorded in this store's folder (CompanionHost raises
        /// CredentialChanged to that module alone at the current revision). Never with a value.</summary>
        internal Action<string> Granted;

        /// <summary>The revision the envelope holds now, -1 when it cannot be read: what a newly allowed module is told, so its
        /// runner reads the store it was refused until now. No gate: a number, never a value.</summary>
        internal long CurrentRevision()
        {
            try
            {
                Envelope envelope = ReadEnvelope();
                if (envelope.Unavailable || envelope.Damaged) return -1;
                return envelope.Exists ? envelope.Revision : 0;
            }
            catch { return -1; }
        }

        private static void AnnounceGrant(string directory, string moduleId)
        {
            var targets = new List<HostCredentialStore>();
            lock (LiveStores)
                foreach (WeakReference<HostCredentialStore> w in LiveStores)
                {
                    HostCredentialStore s;
                    if (w.TryGetTarget(out s) && SameDirectory(s._directory, directory)) targets.Add(s);
                }
            foreach (HostCredentialStore s in targets)
            {
                Action<string> granted = s.Granted;
                if (granted == null) continue;
                try { granted(moduleId); } catch { }
            }
        }

        private static bool SameDirectory(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        /// <summary>&lt;data folder&gt;\credentials: outside every module's folder (an uninstall deletes those,
        /// PendingModuleRemovals), so one module's uninstall leaves the sign-in for the others, and inside the data folder,
        /// so a factory reset (FactoryReset.Wipe) deletes it.</summary>
        internal static string DefaultDirectory { get { return Path.Combine(AppPaths.DataRoot, DirectoryName); } }

        internal string StoreDirectory { get { return _directory; } }

        private string EnvelopePath { get { return Path.Combine(_directory ?? "", ClaudeCodeSignInFileName); } }

        // ---- the gate ----

        /// <summary>Null when <paramref name="moduleId"/> may use <paramref name="credential"/>; otherwise the refusal, as a
        /// state, with its log word.</summary>
        private HostCredentialState? Refusal(string moduleId, HostCredentialId credential, out string reason)
        {
            reason = null;
            if (credential != HostCredentialId.ClaudeCodeSignIn) { reason = "unknown-credential"; return HostCredentialState.Denied; }
            if (string.IsNullOrWhiteSpace(_directory)) { reason = "no-data-folder"; return HostCredentialState.Unavailable; }
            bool declared;
            try { declared = _declares != null && _declares((moduleId ?? "").Trim()); }
            catch { declared = false; }
            if (!declared) { reason = "not-declared"; return HostCredentialState.Denied; }
            // A grants record that cannot be read, or is damaged, is Unavailable and never "not allowed" (the independent
            // review's P2-1): read as not allowed, a module with no old token would run its calls on Claude Code's own
            // sign-in, another account than the one the user saved a token for. So is a revocations file that cannot be read,
            // and an Allow an uninstall has revoked and not yet forgotten is not allowed (N-audit-1201-F-C07; IsGranted).
            bool readable;
            bool granted = IsGranted(_directory, moduleId, out readable);
            if (!readable) { reason = "grants-unreadable"; return HostCredentialState.Unavailable; }
            if (!granted) { reason = "not-allowed"; return HostCredentialState.ConsentRequired; }
            return null;
        }

        /// <summary>Whether <paramref name="moduleId"/> passes the gate for <paramref name="credential"/> now: a loaded module
        /// declaring the flag, with the user's grant, read from a grants record that can be read. CompanionHost asks it before
        /// it hands a module CredentialChanged (BACKLOG N-audit-runner-02), so a module the store would refuse never hears a
        /// revision. Logs nothing, and false on any failure.</summary>
        internal bool Allows(string moduleId, HostCredentialId credential)
        {
            try
            {
                string reason;
                return !Refusal(moduleId, credential, out reason).HasValue;
            }
            catch { return false; }
        }

        /// <summary>Each (module, verb, reason) refusal is logged once per store, not on every read: a module the user has
        /// not allowed reads the store on every pane open and every call (the independent review's P3-8).</summary>
        private readonly HashSet<string> _loggedRefusals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private void LogRefusal(string moduleId, string verb, string reason)
        {
            lock (_loggedRefusals)
                if (!_loggedRefusals.Add((moduleId ?? "") + "|" + verb + "|" + reason)) return;
            Log(moduleId, verb + " refused: " + reason);
        }

        private static HostCredentialOutcome OutcomeFor(HostCredentialState refusal)
        {
            if (refusal == HostCredentialState.ConsentRequired) return HostCredentialOutcome.ConsentRequired;
            if (refusal == HostCredentialState.Unavailable) return HostCredentialOutcome.Unavailable;
            return HostCredentialOutcome.Denied;
        }

        private void Log(string moduleId, string line)
        {
            Action<string, string> sink = _log;
            if (sink == null) return;
            try { sink(string.IsNullOrWhiteSpace(moduleId) ? null : moduleId.Trim(), "credentials: " + line); } catch { }
        }

        // ---- the envelope ----

        private sealed class Envelope
        {
            internal bool Exists;
            /// <summary>The file is there and could not be read now (held by another process, access refused): neither
            /// never used nor damaged, so nothing may be decided over it.</summary>
            internal bool Unavailable;
            internal bool Damaged;
            internal long Revision;
            internal string State = "";
            internal string Sealed = "";
            /// <summary>How many times the unseal cache had been let go when this envelope's read began (ForgetUnsealed's
            /// count): a read that unsealed it caches the plaintext only if no commit let go since (N-audit-1106-236).</summary>
            internal long ForgetsAtRead;
        }

        internal enum FileRead { Missing, Read, Unavailable }

        /// <summary>
        /// A file's text, told apart three ways (the independent review's P2-1): Missing only for a file or folder that is not
        /// there; Unavailable for every other failure (a sharing violation, access refused, a bad path), which before read as
        /// "damaged" or "never used" and let an import commit over a removed store. Opened sharing read, write AND delete, so
        /// a reader never makes a commit's atomic replace fail (P3-7).
        /// </summary>
        internal static FileRead TryReadShared(string path, out string text)
        {
            text = null;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    text = reader.ReadToEnd();
                return FileRead.Read;
            }
            catch (FileNotFoundException) { return FileRead.Missing; }
            catch (DirectoryNotFoundException) { return FileRead.Missing; }
            catch (Exception) { return FileRead.Unavailable; }
        }

        private Envelope ReadEnvelope()
        {
            // Stamped BEFORE the file is read: a commit that lands between this read and the unseal below lets go of the
            // cache after the stamp, so the stale envelope's plaintext is not put back (N-audit-1106-236).
            var envelope = new Envelope { ForgetsAtRead = ForgetsNow() };
            string path = EnvelopePath;
            string text;
            FileRead read = TryReadShared(path, out text);
            if (read == FileRead.Missing) return envelope;   // never used: revision 0
            envelope.Exists = true;
            if (read == FileRead.Unavailable)
            {
                envelope.Unavailable = true;
                envelope.Revision = -1;
                return envelope;
            }
            try
            {
                var o = JsonNode.Parse(text) as JsonObject;
                long revision;
                if (o == null || o["schema"] == null || o["schema"].GetValue<int>() != Schema ||
                    o["revision"] == null || !long.TryParse(o["revision"].ToString(), out revision))
                {
                    envelope.Damaged = true;
                    envelope.Revision = -1;
                    return envelope;
                }
                envelope.Revision = revision;
                envelope.State = o["state"] == null ? "" : o["state"].GetValue<string>() ?? "";
                envelope.Sealed = o["sealed"] == null ? "" : o["sealed"].GetValue<string>() ?? "";
                if (envelope.State != SavedState && envelope.State != RemovedState) envelope.Damaged = true;
            }
            catch
            {
                envelope.Damaged = true;
                envelope.Revision = -1;
            }
            return envelope;
        }

        // The last sealed value unsealed, and what it held (the independent review's P3-8): every revision check a runner makes
        // reads the store, and unsealing the same blob again each time was wasted work, and a fresh plaintext copy each time.
        // Keyed on the sealed text itself, so a new commit, whatever its revision, is unsealed afresh.
        private readonly object _unsealSync = new object();
        private string _unsealedFrom;
        private HostCredentialState _unsealedState;
        private string _unsealedValue;
        private long _forgets;   // how many times ForgetUnsealed ran; read under _unsealSync

        private long ForgetsNow() { lock (_unsealSync) return _forgets; }

        /// <summary>Self-test: runs inside a read after its unseal and before it caches, where a commit racing that read
        /// lands. Null in production.</summary>
        internal Action BeforeCacheForDiagnostics;

        /// <summary>How many times a sealed value was handed to DPAPI: the self-test's view of the cache above.</summary>
        internal int UnsealsForDiagnostics;

        /// <summary>Whether the cache above holds anything (a sealed text or its plaintext): the self-test's proof that a
        /// commit let go of the token it replaced or removed (the 2026-10-29 audit, A-host-05).</summary>
        internal bool HoldsUnsealedForDiagnostics
        {
            get { lock (_unsealSync) return _unsealedFrom != null || _unsealedValue != null; }
        }

        /// <summary>
        /// Let go of the cached plaintext (the 2026-10-29 audit, A-host-05, BACKLOG N-audit-20261029-12). Called by every
        /// commit, a save or an import before the new value is ever read, so the old token is not held beside the new one,
        /// and a removal, after which every read answered None before reaching the cache, so nothing would ever have
        /// replaced the removed token: it stayed referenced by this store, which CompanionHost keeps for the life of the
        /// process, and a process or crash dump taken any time later held it. Called too by a read that finds the store
        /// holding no saved value, which is how another window's Remove reaches this process. A revoked grant is not a
        /// commit here and leaves the cache: a revoke keeps the token saved for the other modules (the Modules pane says
        /// so), and clearing on every refused read would unseal again after each one, the churn P3-8 removed.
        /// </summary>
        private void ForgetUnsealed()
        {
            lock (_unsealSync)
            {
                _unsealedFrom = null;
                _unsealedState = HostCredentialState.None;
                _unsealedValue = null;
                _forgets++;
            }
        }

        /// <summary>What an envelope holds, and the value when Saved.</summary>
        private HostCredentialState Contents(Envelope envelope, out string value)
        {
            value = null;
            if (envelope.Unavailable) return HostCredentialState.Unavailable;
            if (!envelope.Exists || envelope.Damaged || envelope.State == RemovedState)
            {
                // Nothing saved is held now (never, damaged, or removed, perhaps by another window of the app): the cached
                // plaintext, if any, is of a token the store no longer holds.
                ForgetUnsealed();
                return envelope.Damaged ? HostCredentialState.Unreadable : HostCredentialState.None;
            }
            lock (_unsealSync)
            {
                if (_unsealedFrom != null && string.Equals(_unsealedFrom, envelope.Sealed, StringComparison.Ordinal))
                {
                    value = _unsealedValue;
                    return _unsealedState;
                }
            }
            HostCredentialState state;
            string unsealedValue = null;
            try
            {
                Interlocked.Increment(ref UnsealsForDiagnostics);
                byte[] clear = ProtectedData.Unprotect(Convert.FromBase64String(envelope.Sealed), Entropy, DataProtectionScope.CurrentUser);
                string unsealed = Encoding.UTF8.GetString(clear);
                if (ValueProblem(unsealed) != null) state = HostCredentialState.NotAToken;
                else
                {
                    unsealedValue = unsealed;
                    state = HostCredentialState.Saved;
                }
            }
            catch
            {
                state = HostCredentialState.Unreadable;
            }
            Action beforeCache = BeforeCacheForDiagnostics;
            if (beforeCache != null) beforeCache();
            lock (_unsealSync)
            {
                // Only if nothing let go of the cache since this envelope was read (N-audit-1106-236). Reads take no lock,
                // so a read can see the old envelope, lose the race to a save or a Remove whose ForgetUnsealed then runs,
                // and finish its unseal after it: caching here unconditionally put the replaced or removed token's
                // plaintext back, held until some later read replaced it. Keyed on the count rather than compared with
                // the file, because the file may already hold the new envelope and a second read would race again.
                if (_forgets == envelope.ForgetsAtRead)
                {
                    _unsealedFrom = envelope.Sealed;
                    _unsealedState = state;
                    _unsealedValue = unsealedValue;
                }
            }
            value = unsealedValue;
            return state;
        }

        /// <summary>Whether an import may commit over <paramref name="envelope"/>: the store was never used, or holds nothing
        /// usable (a damaged file, a value this account cannot unseal, or one that is no token). Never after a removal, and
        /// never over a file that could not be read now (Change refuses that before it gets here).</summary>
        private bool AllowsImport(Envelope envelope)
        {
            if (envelope.Unavailable) return false;
            if (!envelope.Exists || envelope.Damaged) return true;
            if (envelope.State == RemovedState) return false;
            string ignored;
            HostCredentialState held = Contents(envelope, out ignored);
            return held == HostCredentialState.Unreadable || held == HostCredentialState.NotAToken;
        }

        /// <summary>The revision after <paramref name="current"/>: the next number, or, when the file was damaged and its
        /// revision unknown, one no reader can already hold (the clock's ticks).</summary>
        private static long NextRevision(Envelope envelope)
        {
            return envelope.Revision >= 0 ? envelope.Revision + 1 : DateTime.UtcNow.Ticks;
        }

        /// <summary>Null when <paramref name="value"/> could be a sign-in token: present, at most
        /// <see cref="MaximumValueCharacters"/>, printable ASCII with no space, not an Anthropic API key, not a web address,
        /// and only RFC 6750's bearer-token characters (letters, digits and - . _ ~ + /, with = at the end). The shared
        /// runner's CodingAgentCli.CheckClaudeToken rule, refusal for refusal (the independent review's P3-9): with a looser
        /// host rule, a value the runner will never send counted as "the store holds one", and a module's migration then
        /// deleted its own valid old token in its favour. The words are the host's; the module's own check comes first.</summary>
        internal static string ValueProblem(string value)
        {
            if (string.IsNullOrEmpty(value)) return "The value is empty.";
            if (value.Length > MaximumValueCharacters) return "The value is longer than a sign-in token can be.";
            foreach (char c in value)
                if (c < '!' || c > '~') return "The value has a space or a character no sign-in token holds.";
            if (value.StartsWith("sk-ant-api", StringComparison.Ordinal)) return "The value is an Anthropic API key, not a sign-in token.";
            if (value.IndexOf("://", StringComparison.Ordinal) >= 0 || value.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                return "The value is a web address, not a sign-in token.";
            int equals = value.Length;
            while (equals > 0 && value[equals - 1] == '=') equals--;
            for (int i = 0; i < equals; i++)
            {
                char c = value[i];
                bool tokenCharacter = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                                      c == '-' || c == '.' || c == '_' || c == '~' || c == '+' || c == '/';
                if (!tokenCharacter) return "The value has a character no sign-in token holds.";
            }
            return null;
        }

        private bool WriteEnvelope(long revision, string state, string sealedValue)
        {
            var o = new JsonObject
            {
                ["schema"] = Schema,
                ["revision"] = revision,
                ["state"] = state,
            };
            if (sealedValue != null) o["sealed"] = sealedValue;
            System.IO.Directory.CreateDirectory(_directory);
            return AtomicFile.TryWriteAllText(EnvelopePath, o.ToJsonString(), null);
        }

        private IDisposable TryLock()
        {
            try
            {
                System.IO.Directory.CreateDirectory(_directory);
                string path = EnvelopePath;
                return CrossSessionLock.TryAcquire(CrossSessionLock.BuildGlobalMutexName("credentials", path), path, LockTimeout);
            }
            catch { return null; }
        }

        private const string Busy = "The sign-in store is busy in another window of the app; try again in a moment.";
        private const string Unreadable = "The sign-in store's file could not be read just now (another program may hold it); try again in a moment.";

        private void Announce(HostCredentialId credential, long revision)
        {
            Action<HostCredentialId, long> committed = Committed;
            if (committed == null) return;
            try { committed(credential, revision); } catch { }
        }

        // ---- the four verbs ----

        internal HostCredentialReading Read(string moduleId, HostCredentialId credential)
        {
            string reason;
            HostCredentialState? refused = Refusal(moduleId, credential, out reason);
            if (refused.HasValue)
            {
                LogRefusal(moduleId, "read", reason);
                return new HostCredentialReading { State = refused.Value, Revision = -1 };
            }
            try
            {
                Envelope envelope = ReadEnvelope();
                string value;
                HostCredentialState state = Contents(envelope, out value);
                if (state == HostCredentialState.Unavailable) LogRefusal(moduleId, "read", "file-unreadable-now");
                return new HostCredentialReading { State = state, Value = value, Revision = envelope.Unavailable ? -1 : envelope.Revision };
            }
            catch (Exception ex)
            {
                Log(moduleId, "read failed: " + ex.GetType().Name);
                return new HostCredentialReading { State = HostCredentialState.Unavailable, Revision = -1 };
            }
        }

        internal HostCredentialCommit TrySave(string moduleId, HostCredentialId credential, string value)
        {
            return Change(moduleId, credential, "save", value, false);
        }

        internal HostCredentialCommit ImportIfUnset(string moduleId, HostCredentialId credential, string value)
        {
            return Change(moduleId, credential, "import", value, true);
        }

        /// <summary>Save or import: one transaction under the lock. An import re-reads the envelope there and commits only if
        /// it still allows one (AllowsImport), the compare-and-set that keeps a slower reader's old token from landing over
        /// another module's newer save or a removal.</summary>
        private HostCredentialCommit Change(string moduleId, HostCredentialId credential, string verb, string value, bool import)
        {
            string reason;
            HostCredentialState? refused = Refusal(moduleId, credential, out reason);
            if (refused.HasValue)
            {
                Log(moduleId, verb + " refused: " + reason);
                return new HostCredentialCommit { Outcome = OutcomeFor(refused.Value), Revision = -1, Problem = "" };
            }
            string problem = ValueProblem(value);
            if (problem != null)
            {
                Log(moduleId, verb + " refused: not-a-token");
                return new HostCredentialCommit { Outcome = HostCredentialOutcome.Refused, Revision = -1, Problem = problem };
            }
            string sealedValue;
            try
            {
                sealedValue = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser));
            }
            catch (Exception ex)
            {
                Log(moduleId, verb + " failed: dpapi " + ex.GetType().Name);
                return new HostCredentialCommit { Outcome = HostCredentialOutcome.Unavailable, Revision = -1, Problem = "Windows would not encrypt the token (" + ex.GetType().Name + ")." };
            }

            long committed;
            HostCredentialOutcome outcome;
            IDisposable lease = TryLock();
            if (lease == null)
            {
                Log(moduleId, verb + " failed: lock-timeout");
                return new HostCredentialCommit { Outcome = HostCredentialOutcome.Unavailable, Revision = -1, Problem = Busy };
            }
            try
            {
                // The gate again, now the lock is held (the independent review's P3-13): a Revoke made while this waited up to
                // LockTimeout for another window's commit refuses this one too.
                HostCredentialState? late = Refusal(moduleId, credential, out reason);
                if (late.HasValue)
                {
                    Log(moduleId, verb + " refused under the lock: " + reason);
                    return new HostCredentialCommit { Outcome = OutcomeFor(late.Value), Revision = -1, Problem = "" };
                }
                Envelope envelope = ReadEnvelope();
                // A file that could not be read now decides nothing (P2-1): it may hold a removal an import must not undo.
                if (envelope.Unavailable)
                {
                    Log(moduleId, verb + " failed: the store's file could not be read");
                    return new HostCredentialCommit { Outcome = HostCredentialOutcome.Unavailable, Revision = -1, Problem = Unreadable };
                }
                if (import && !AllowsImport(envelope))
                {
                    Log(moduleId, "import not taken: the store is already " + (envelope.State == RemovedState ? "removed" : "set") +
                                  " revision=" + envelope.Revision);
                    return new HostCredentialCommit { Outcome = HostCredentialOutcome.NotImported, Revision = envelope.Revision, Problem = "" };
                }
                committed = NextRevision(envelope);
                if (!WriteEnvelope(committed, SavedState, sealedValue))
                {
                    Log(moduleId, verb + " failed: write");
                    return new HostCredentialCommit { Outcome = HostCredentialOutcome.Unavailable, Revision = envelope.Revision, Problem = "The sign-in token could not be written to the app's data folder." };
                }
                // The token this replaced goes from memory with the commit, before the new one is ever read (A-host-05).
                ForgetUnsealed();
                outcome = import ? HostCredentialOutcome.Imported : HostCredentialOutcome.Saved;
            }
            catch (Exception ex)
            {
                Log(moduleId, verb + " failed: " + ex.GetType().Name);
                return new HostCredentialCommit { Outcome = HostCredentialOutcome.Unavailable, Revision = -1, Problem = "The sign-in token could not be written to the app's data folder." };
            }
            finally { lease.Dispose(); }

            Log(moduleId, (import ? "imported" : "saved") + " claude-code-signin revision=" + committed);
            Announce(credential, committed);
            return new HostCredentialCommit { Outcome = outcome, Revision = committed, Problem = "" };
        }

        /// <summary>Remove: one transaction under the lock. A store holding anything, usable or not, is replaced by a "removed"
        /// envelope (Removed, announced), which closes it to imports; a store already removed, or never used, is left alone
        /// (NothingToRemove, nothing written, nothing announced).</summary>
        internal HostCredentialCommit Remove(string moduleId, HostCredentialId credential)
        {
            string reason;
            HostCredentialState? refused = Refusal(moduleId, credential, out reason);
            if (refused.HasValue)
            {
                Log(moduleId, "remove refused: " + reason);
                return new HostCredentialCommit { Outcome = OutcomeFor(refused.Value), Revision = -1, Problem = "" };
            }
            IDisposable lease = TryLock();
            if (lease == null)
            {
                Log(moduleId, "remove failed: lock-timeout");
                return new HostCredentialCommit { Outcome = HostCredentialOutcome.Unavailable, Revision = -1, Problem = Busy };
            }
            long committed;
            HostCredentialOutcome outcome;
            try
            {
                HostCredentialState? late = Refusal(moduleId, credential, out reason);
                if (late.HasValue)
                {
                    Log(moduleId, "remove refused under the lock: " + reason);
                    return new HostCredentialCommit { Outcome = OutcomeFor(late.Value), Revision = -1, Problem = "" };
                }
                Envelope envelope = ReadEnvelope();
                if (envelope.Unavailable)
                {
                    Log(moduleId, "remove failed: the store's file could not be read");
                    return new HostCredentialCommit { Outcome = HostCredentialOutcome.Unavailable, Revision = -1, Problem = Unreadable };
                }
                if (envelope.Exists && !envelope.Damaged && envelope.State == RemovedState)
                {
                    // Removed already, perhaps by another window of the app: whatever this process still held of it goes.
                    ForgetUnsealed();
                    Log(moduleId, "remove: nothing to remove revision=" + envelope.Revision);
                    return new HostCredentialCommit { Outcome = HostCredentialOutcome.NothingToRemove, Revision = envelope.Revision, Problem = "" };
                }
                // A STORE NEVER USED is left as it is (BACKLOG N-audit-runner-02, moving the shared runner's rule,
                // N-audit-20261029-01, into the host so every caller of the ABI gets it). This wrote "removed" over it, which
                // closed the store to imports, so another module's valid old token, still waiting to move in, was refused at
                // that module's next use and deleted, though this Remove removed nothing. The first design decided the
                // opposite ("so no module's old copy can be imported after the user removed the sign-in through another"),
                // but with no file there is no shared sign-in to remove: the old copies are each module's own, removed by
                // that module's Remove token, and closing the store is for a sign-in the user removed. The runner keeps its
                // own guard as a belt for a host before this one. Revision 0, as a reading of the store says.
                if (!envelope.Exists)
                {
                    Log(moduleId, "remove: nothing to remove, the store was never used and is left open");
                    return new HostCredentialCommit { Outcome = HostCredentialOutcome.NothingToRemove, Revision = 0, Problem = "" };
                }
                // Past the two tests above the file holds something, usable or not (a saved value, one this account cannot
                // unseal, one that is no token, or a damaged file), so the answer is Removed (P3-14); it used to unseal the
                // value only to learn that, and to call a never-used store NothingToRemove.
                committed = NextRevision(envelope);
                if (!WriteEnvelope(committed, RemovedState, null))
                {
                    Log(moduleId, "remove failed: write");
                    return new HostCredentialCommit { Outcome = HostCredentialOutcome.Unavailable, Revision = envelope.Revision, Problem = "The sign-in store in the app's data folder could not be written." };
                }
                // The removed token's plaintext goes with the commit (A-host-05): no later read reaches the cache to replace
                // it, so without this it stayed in this process for good.
                ForgetUnsealed();
                outcome = HostCredentialOutcome.Removed;
            }
            catch (Exception ex)
            {
                Log(moduleId, "remove failed: " + ex.GetType().Name);
                return new HostCredentialCommit { Outcome = HostCredentialOutcome.Unavailable, Revision = -1, Problem = "The sign-in store in the app's data folder could not be written." };
            }
            finally { lease.Dispose(); }

            Log(moduleId, "removed claude-code-signin revision=" + committed);
            Announce(credential, committed);
            return new HostCredentialCommit { Outcome = outcome, Revision = committed, Problem = "" };
        }

        // ---- the grants ----
        //
        // grants.json: {"schema":1,"claudeCodeSignIn":["aibrain","remembrance"]}, module ids compared ignoring case as the
        // loader compares them. Written only by the host (the Modules pane, and an uninstall's removal); a module has no verb
        // that reaches it. Read on every gate, never cached, so an Allow or a Revoke counts from the next call.

        private static string GrantsPath(string directory) { return Path.Combine(directory ?? "", GrantsFileName); }

        // Beside the grants, since the start question (SignInGrantQuestion), the modules the user ANSWERED no for: "Don't
        // ask again" on that question, or Revoke sign-in on the Modules row. A refusal recorded, never a grant: the store
        // reads only the grants, and this list only decides whether the start question is asked.
        private const string NotAskedMember = "claudeCodeSignInNotAsked";

        // ---- the revocations (N-audit-1201-F-C07, the review's first point) ----
        //
        // An uninstall forgets the removed module's answer, and that forget can fail: grants.json held by another program, a
        // write refused, a process ended between the removal and the forget. Until it lands, the answer is still in the record,
        // and a module installed later under the same id would read it as its own. So BEFORE an uninstall removes anything
        // (PendingModuleRemovals, under the removal marker's lease), its revocation is recorded HERE, in a file of its own
        // beside grants.json, one entry per module id carrying the uninstall's OPERATION (round 3: minted when the uninstall
        // is confirmed and kept on its marker line, so every attempt at it records the same entry): {"schema":1,
        // "claudeCodeSignIn":{"aibrain":"<32 hex>"},"retired":{...}}. While an entry stands, that id's answer counts for
        // nothing (IsGranted, IsNotAsked and the store's gate read it as unanswered: fail closed), unless the user answered
        // AFTER the revocation was recorded: Record writes, beside such an answer, the generation it was given over
        // ("claudeCodeSignInAnsweredOver" in grants.json). Every start finishes the outstanding entries (CompleteRevocations):
        // an answer given over the entry's generation is the user's later decision and stays, with that provenance, until the
        // entry is retired; any other answer for the id is forgotten; then the entry moves to "retired", where a replay of
        // the same operation finds it and records nothing. A file of its own so an uninstall is not held up by a grants.json
        // another program holds, and so the entry survives a grants.json that cannot be rewritten. Written AND READ under the
        // grants' own lock, so a Record, a completion and a reader never interleave.
        internal const string RevocationsFileName = "sign-in-revocations.json";
        private const string AnsweredOverMember = "claudeCodeSignInAnsweredOver";

        private static string RevocationsPath(string directory) { return Path.Combine(directory ?? "", RevocationsFileName); }

        /// <summary>
        /// Both lists of grants.json, told apart three ways (the independent review's P2-1 and P3-15): no file is an empty
        /// record; a file that could not be read now, or that is damaged, is NO answer at all (false), never an empty list.
        /// An empty list read the gate as "not allowed", so a module with no old token ran on Claude Code's own sign-in, and
        /// the next Record wrote the file back from empty, dropping every other module's grant and recorded no.
        /// </summary>
        private static bool TryReadAnswers(string directory, out List<string> grants, out List<string> notAsked)
        {
            Dictionary<string, string> answeredOver;
            return TryReadAnswers(directory, out grants, out notAsked, out answeredOver);
        }

        /// <summary>As above, with the generation of the revocation each answer was given over (N-audit-1201-F-C07), by id.</summary>
        private static bool TryReadAnswers(string directory, out List<string> grants, out List<string> notAsked,
            out Dictionary<string, string> answeredOver)
        {
            grants = new List<string>();
            notAsked = new List<string>();
            answeredOver = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string text;
            FileRead read = TryReadShared(GrantsPath(directory), out text);
            if (read == FileRead.Missing) return true;
            if (read == FileRead.Unavailable) return false;
            try
            {
                var o = JsonNode.Parse(text) as JsonObject;
                if (o == null || o["schema"] == null || o["schema"].GetValue<int>() != Schema) return false;
                return ReadIds(o[GrantsMember], grants) && ReadIds(o[NotAskedMember], notAsked) &&
                       ReadGenerations(o[AnsweredOverMember], answeredOver);
            }
            catch { return false; }
        }

        /// <summary>An object of id to generation, as the revocations and the answered-over map hold it; true for none.</summary>
        private static bool ReadGenerations(JsonNode node, Dictionary<string, string> generations)
        {
            if (node == null) return true;
            var map = node as JsonObject;
            if (map == null) return false;
            foreach (KeyValuePair<string, JsonNode> entry in map)
            {
                string id = (entry.Key ?? "").Trim();
                string generation = entry.Value == null ? "" : (entry.Value.GetValue<string>() ?? "").Trim();
                if (id.Length == 0 || generation.Length == 0) return false;
                generations[id] = generation;
            }
            return true;
        }

        private static JsonObject WriteGenerations(Dictionary<string, string> generations)
        {
            var map = new JsonObject();
            foreach (KeyValuePair<string, string> entry in generations) map[entry.Key.ToLowerInvariant()] = entry.Value;
            return map;
        }

        /// <summary>The outstanding revocations, by id: no file is none; a file that could not be read now, or that is damaged,
        /// is false, and every caller then fails closed (the gate answers Unavailable, a Record and an uninstall refuse).</summary>
        private static bool TryReadRevocations(string directory, out Dictionary<string, string> revocations)
        {
            Dictionary<string, string> retired;
            return TryReadRevocations(directory, out revocations, out retired);
        }

        /// <summary>
        /// The ledger's two maps: the outstanding revocations and, by id, the operation each id's last finished revocation
        /// carried (<see cref="RetiredMember"/>, N-audit-1201-F-C07 round 3). THE MAP IS REQUIRED (round 3, the review's fourth
        /// point): a present, versioned ledger whose outstanding map is missing, null or not an object is DAMAGED, never an
        /// empty one, so the protection its presence stands for is never read as "nothing outstanding", and nothing deletes or
        /// rewrites it (CompleteRevocations and RecordRevocations both refuse an unreadable ledger). The retired map is the one
        /// optional member: a ledger with no finished revocation yet need not carry it, and a null or non-object one is damaged
        /// too. The grants record keeps its own optional members (ReadIds, ReadGenerations), as every older app wrote it.
        /// </summary>
        private static bool TryReadRevocations(string directory, out Dictionary<string, string> revocations,
            out Dictionary<string, string> retired)
        {
            revocations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            retired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string text;
            FileRead read = TryReadShared(RevocationsPath(directory), out text);
            if (read == FileRead.Missing) return true;
            if (read != FileRead.Read) return false;   // held by another program, or access refused: no answer
            try
            {
                var o = JsonNode.Parse(text) as JsonObject;
                if (o == null || o["schema"] == null || o["schema"].GetValue<int>() != Schema) return false;
                if (!(o[GrantsMember] is JsonObject)) return false;   // required: missing, null or not an object is damaged
                if (o.ContainsKey(RetiredMember) && !(o[RetiredMember] is JsonObject)) return false;
                return ReadGenerations(o[GrantsMember], revocations) && ReadGenerations(o[RetiredMember], retired);
            }
            catch { return false; }
        }

        /// <summary>The ledger's member naming, by id, the operation of the last revocation finished for it (round 3).</summary>
        private const string RetiredMember = "retired";

        private static string LedgerJson(Dictionary<string, string> revocations, Dictionary<string, string> retired)
        {
            var o = new JsonObject { ["schema"] = Schema, [GrantsMember] = WriteGenerations(revocations) };
            if (retired.Count > 0) o[RetiredMember] = WriteGenerations(retired);
            return o.ToJsonString();
        }

        /// <summary>A new operation identity for one confirmed uninstall (N-audit-1201-F-C07 round 3): what its revocation is
        /// recorded under, minted once when the uninstall is confirmed and reused by every attempt to process it.</summary>
        internal static string NewOperation() { return Guid.NewGuid().ToString("N"); }

        /// <summary>Whether an answer for <paramref name="id"/> counts: no revocation of it stands, or the answer was given over
        /// the one that does (N-audit-1201-F-C07).</summary>
        private static bool AnswerCounts(string id, Dictionary<string, string> revocations, Dictionary<string, string> answeredOver)
        {
            string revoked, over;
            if (!revocations.TryGetValue(id, out revoked)) return true;
            return answeredOver.TryGetValue(id, out over) && string.Equals(over, revoked, StringComparison.Ordinal);
        }

        /// <summary>The record's answers for one id as they COUNT: both files read, and an answer under an outstanding
        /// revocation it was not given over read as no answer (N-audit-1201-F-C07). False when either file cannot be read.
        ///
        /// ONE SNAPSHOT (N-audit-1201-F-C07 round 3, the review's first point): both files are read under the grants' lock,
        /// the lock every writer of either takes (Record, RecordRevocations, CompleteRevocations). Read one after the other
        /// with no lock, an old grants.json could meet a ledger a completion had cleared in between, and an Allow neither
        /// committed state would count was counted. When the lock cannot be had the answer is unavailable, never one built
        /// from two moments. A credentials folder that does not exist is one observation of an empty record, so it needs no
        /// lock (and the lock would create the folder on a read). A folder whose presence could not be told is not one
        /// (round 4): the answer is unavailable.</summary>
        private static bool TryReadCountedAnswer(string directory, string id, out bool granted, out bool notAsked)
        {
            granted = false;
            notAsked = false;
            List<string> grants, declined;
            Dictionary<string, string> answeredOver, revocations;
            if (!TryReadSnapshot(directory, out grants, out declined, out answeredOver, out revocations)) return false;
            if (!AnswerCounts(id, revocations, answeredOver)) return true;
            granted = Contains(grants, id);
            notAsked = Contains(declined, id);
            return true;
        }

        /// <summary>--module-host-selftest's seam: runs between the snapshot's two reads, where the self-test interleaves a
        /// completion from another thread. Null in the app.</summary>
        internal static Action BetweenAnswerReadsForSelfTest;

        /// <summary>--module-host-selftest's seam: runs in CompleteRevocations between the grants write and the ledger's, where
        /// the self-test ends the "process" with a throw (the last boundary, round 3). Null in the app.</summary>
        internal static Action BetweenFinishWritesForSelfTest;

        /// <summary>grants.json and the ledger as ONE committed state (see TryReadCountedAnswer): both read under the grants'
        /// lock, or false. A credentials folder the file system says is not there reads as an empty record, lock-free; one
        /// whose presence could not be told (round 4) is false, as an unreadable record is.</summary>
        private static bool TryReadSnapshot(string directory, out List<string> grants, out List<string> declined,
            out Dictionary<string, string> answeredOver, out Dictionary<string, string> revocations)
        {
            grants = new List<string>();
            declined = new List<string>();
            answeredOver = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            revocations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                FolderPresence folder = InspectFolder(directory);
                if (folder == FolderPresence.Absent) return true;
                if (folder == FolderPresence.Unknown) return false;
                using (IDisposable snapshot = GrantsLock(directory))
                {
                    if (snapshot == null) return false;
                    if (!TryReadAnswers(directory, out grants, out declined, out answeredOver)) return false;
                    Action between = BetweenAnswerReadsForSelfTest;
                    if (between != null) between();
                    return TryReadRevocations(directory, out revocations);
                }
            }
            catch { return false; }
        }

        private enum FolderPresence { Absent, Present, Unknown }

        /// <summary>
        /// Whether the credentials folder is there, told apart three ways (marathon 1201 round 4, the review's fourth point):
        /// ABSENT ONLY WHEN THE FILE SYSTEM SAYS SO. Directory.Exists answers false for a folder it could not inspect as well
        /// as for one that is not there (access refused, a bad path, a network error), so a folder this account cannot read
        /// was taken for "no record", the snapshot answered with no answers at all, the gate said ConsentRequired where its
        /// contract is Unavailable, and the Modules row and the start question offered Allow over a record nobody could
        /// read. Now only FileNotFound and DirectoryNotFound mean absent, as the record's own files are read
        /// (<see cref="TryReadShared"/>, FileRead.Missing); any other failure, or a file where the folder should be, is
        /// Unknown, which the snapshot answers as unavailable.
        /// </summary>
        private static FolderPresence InspectFolder(string directory)
        {
            try
            {
                System.IO.FileAttributes attributes = System.IO.File.GetAttributes(directory);
                return (attributes & System.IO.FileAttributes.Directory) == System.IO.FileAttributes.Directory
                    ? FolderPresence.Present : FolderPresence.Unknown;
            }
            catch (FileNotFoundException) { return FolderPresence.Absent; }
            catch (DirectoryNotFoundException) { return FolderPresence.Absent; }
            catch (Exception) { return FolderPresence.Unknown; }
        }

        /// <summary>The grants' lock, which every write of grants.json and of the revocations takes (N-audit-1201-F-C07).</summary>
        private static IDisposable GrantsLock(string directory)
        {
            string path = GrantsPath(directory);
            return CrossSessionLock.TryAcquire(CrossSessionLock.BuildGlobalMutexName("credential-grants", path), path, LockTimeoutMilliseconds);
        }

        private static bool WriteWithRetries(string path, string json)
        {
            bool written = false;
            for (int attempt = 1; attempt <= RecordAttempts && !written; attempt++)
            {
                written = AtomicFile.TryWriteAllText(path, json, null);
                if (!written && attempt < RecordAttempts) Thread.Sleep(RecordRetryDelay);
            }
            return written;
        }

        private static string GrantsJson(List<string> grants, List<string> declined, Dictionary<string, string> answeredOver)
        {
            var grantList = new JsonArray();
            foreach (string g in grants) grantList.Add(JsonValue.Create(g));
            var declinedList = new JsonArray();
            foreach (string g in declined) declinedList.Add(JsonValue.Create(g));
            var o = new JsonObject { ["schema"] = Schema, [GrantsMember] = grantList, [NotAskedMember] = declinedList };
            if (answeredOver.Count > 0) o[AnsweredOverMember] = WriteGenerations(answeredOver);
            return o.ToJsonString();
        }

        /// <summary>
        /// Record a revocation of each of <paramref name="moduleIds"/>' answers, each with a new generation, before an uninstall
        /// removes anything (N-audit-1201-F-C07). One write of the revocations file, under the grants' lock, with the record's
        /// three tries. False, with nothing written, when the lock cannot be had, the file cannot be read (rewriting it would
        /// drop what it holds) or the write fails: the uninstall then does not run this start and stays marked.
        /// </summary>
        internal static bool RecordRevocations(string directory, IEnumerable<string> moduleIds, Action<string> log)
        {
            var operations = new List<KeyValuePair<string, string>>();
            foreach (string moduleId in moduleIds ?? new string[0])
                operations.Add(new KeyValuePair<string, string>(moduleId, NewOperation()));
            return RecordRevocations(directory, operations, log);
        }

        /// <summary>
        /// The revocation of one confirmed uninstall under ITS OPERATION (N-audit-1201-F-C07 round 3, the review's third point):
        /// the identity minted when the uninstall was confirmed and carried on its marker line, so every attempt at processing
        /// it records the SAME revocation. A fresh generation per attempt let a replay of an uninstall whose marker line
        /// outlived its finish (the rewrite failed, the start ended) revoke again, and forget an answer the user gave after the
        /// first finish. So: an operation already finished for the id (the ledger's retired map) records nothing; one already
        /// outstanding records nothing new; any other is a newer confirmation and stands in its place.
        /// </summary>
        internal static bool RecordRevocation(string directory, string moduleId, string operation, Action<string> log)
        {
            string op = (operation ?? "").Trim();
            if (op.Length == 0) op = NewOperation();
            return RecordRevocations(directory, new[] { new KeyValuePair<string, string>(moduleId, op) }, log);
        }

        private static bool RecordRevocations(string directory, IEnumerable<KeyValuePair<string, string>> operations, Action<string> log)
        {
            if (string.IsNullOrWhiteSpace(directory)) return false;
            var wanted = new List<KeyValuePair<string, string>>();
            foreach (KeyValuePair<string, string> operation in operations)
            {
                string id = (operation.Key ?? "").Trim();
                if (id.Length == 0 || wanted.Exists(w => string.Equals(w.Key, id, StringComparison.OrdinalIgnoreCase))) continue;
                wanted.Add(new KeyValuePair<string, string>(id, operation.Value));
            }
            if (wanted.Count == 0) return true;
            try
            {
                System.IO.Directory.CreateDirectory(directory);
                using (IDisposable lease = GrantsLock(directory))
                {
                    if (lease == null) { log?.Invoke("the record of sign-in answers to forget could not be locked"); return false; }
                    Dictionary<string, string> revocations, retired;
                    if (!TryReadRevocations(directory, out revocations, out retired))
                    {
                        log?.Invoke("the record of sign-in answers to forget could not be read, so it was left as it was");
                        return false;
                    }
                    bool changed = false;
                    foreach (KeyValuePair<string, string> operation in wanted)
                    {
                        string done, standing;
                        if (retired.TryGetValue(operation.Key, out done) && string.Equals(done, operation.Value, StringComparison.Ordinal))
                        {
                            log?.Invoke("credentials: the uninstall of '" + operation.Key + "' already forgot its sign-in answer; an answer given since stands");
                            continue;
                        }
                        if (revocations.TryGetValue(operation.Key, out standing) && string.Equals(standing, operation.Value, StringComparison.Ordinal))
                            continue;
                        revocations[operation.Key] = operation.Value;
                        changed = true;
                    }
                    if (changed && !WriteWithRetries(RevocationsPath(directory), LedgerJson(revocations, retired)))
                    {
                        log?.Invoke("the record of sign-in answers to forget could not be written");
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke("the record of sign-in answers to forget could not be updated (" + ex.GetType().Name + ")");
                return false;
            }
        }

        /// <summary>
        /// Finish every outstanding revocation (N-audit-1201-F-C07), at every start before any module loads: under the grants'
        /// lock, an answer the user gave over the revocation's generation stays (their later decision); every other answer for
        /// the id goes from grants.json; then the entries are retired in the revocations file. Nothing is done while either file
        /// cannot be read, and an entry stays until grants.json holds no answer of the id's that it was not given over, so a
        /// write that fails anywhere is finished at a later start. Can only take an answer away, never give one. Returns how
        /// many revocations still stand (0 when none were outstanding), or -1 when that could not be read.
        /// </summary>
        internal static int CompleteRevocations(string directory, Action<string> log)
        {
            // No removal pass ran with this call, so nothing is known of the uninstalls: the forget claims none.
            return CompleteRevocations(directory, log, null);
        }

        /// <summary>
        /// What one start's removal pass saw of its uninstalls (N-modules-revocation-log-early-01, rounds 1 and 2), so the log
        /// line of a forget says only what the start observed. PendingModuleRemovals fills it once it has read the marker
        /// under the marker's lease: <see cref="Pending"/>, the identity of every line it kept for the next start, and
        /// <see cref="RemovedNow"/>, every identity whose folder it removed. A start that never read the marker so has none.
        /// </summary>
        internal sealed class UninstallsSeen
        {
            internal readonly HashSet<string> Pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal readonly HashSet<string> RemovedNow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>The log line for an answer forgotten (N-modules-revocation-log-early-01). The forget itself is true once
        /// grants.json is written; what it says of the uninstall needs evidence of its own: "was uninstalled" only for an
        /// identity this start removed, "still pending" for one whose line it kept, and nothing either way when it never read
        /// the marker (null: unreadable, its lease another copy's or not to be had, or unreadable under the lease). Otherwise
        /// only what this start saw (round 3, Codex G): a folder-only line names no identity, and the marker's lease is let go
        /// before the grants sweep, so another copy may mark or remove the id in between; neither is "no uninstall waits".</summary>
        private static string ForgottenLine(string id, UninstallsSeen seen)
        {
            if (seen == null)
                return "credentials: claude-code-signin answer forgotten for '" + id + "'; this start could not read the list of uninstalls, so it does not say whether that uninstall finished";
            if (seen.Pending.Contains(id))
                return "credentials: claude-code-signin answer forgotten for '" + id + "'; its uninstall is still pending, and the next start tries it again";
            if (seen.RemovedNow.Contains(id))
                return "credentials: claude-code-signin answer forgotten ('" + id + "' was uninstalled)";
            return "credentials: claude-code-signin answer forgotten for '" + id + "'; this start saw no pending uninstall naming this id";
        }

        /// <summary>As above, with <paramref name="seen"/>, what this start's removal pass saw of its uninstalls, or null when
        /// it never read the marker (<see cref="UninstallsSeen"/>, N-modules-revocation-log-early-01).</summary>
        internal static int CompleteRevocations(string directory, Action<string> log, UninstallsSeen seen)
        {
            if (string.IsNullOrWhiteSpace(directory)) return 0;
            // No file, no lock: a start on a box where no uninstall ever forgot an answer has nothing outstanding and takes nothing.
            string probe;
            if (TryReadShared(RevocationsPath(directory), out probe) == FileRead.Missing) return 0;
            try
            {
                using (IDisposable lease = GrantsLock(directory))
                {
                    if (lease == null) { log?.Invoke("the sign-in answers of uninstalled modules were not forgotten this start: the record could not be locked"); return -1; }
                    // An unreadable ledger, a damaged one included (round 3, the review's fourth point), is left byte for byte:
                    // never counted as empty, never deleted.
                    Dictionary<string, string> revocations, retired;
                    if (!TryReadRevocations(directory, out revocations, out retired))
                    {
                        log?.Invoke("the record of sign-in answers to forget could not be read; it is tried again at the next start");
                        return -1;
                    }
                    if (revocations.Count == 0) return 0;   // the retired operations stay: a replay of one must find it
                    List<string> grants, declined;
                    Dictionary<string, string> answeredOver;
                    if (!TryReadAnswers(directory, out grants, out declined, out answeredOver))
                    {
                        log?.Invoke("the sign-in answers of " + string.Join(", ", revocations.Keys) + " could not be forgotten now (the " +
                            "grants record could not be read); they count for nothing until they are, at a later start");
                        return revocations.Count;
                    }
                    bool changed = false;
                    var finished = new List<string>();
                    var forgotten = new List<string>();   // logged once grants.json is written without them, never before
                    foreach (KeyValuePair<string, string> revocation in revocations)
                    {
                        string id = revocation.Key;
                        Predicate<string> same = delegate (string g) { return string.Equals(g, id, StringComparison.OrdinalIgnoreCase); };
                        string over;
                        bool decidedSince = answeredOver.TryGetValue(id, out over) && string.Equals(over, revocation.Value, StringComparison.Ordinal);
                        if (!decidedSince)
                        {
                            int dropped = grants.RemoveAll(same);
                            dropped += declined.RemoveAll(same);
                            if (dropped > 0)
                            {
                                changed = true;
                                forgotten.Add(ForgottenLine(id, seen));
                            }
                        }
                        else log?.Invoke("credentials: the answer given for '" + id + "' after its uninstall is kept");
                        // THE PROVENANCE STAYS (round 3, the review's third point): an answer kept here keeps the generation it was
                        // given over until the revocation is durably retired below, so a start that ends between this write and the
                        // ledger's finds the answer still given over the entry, and keeps it again. It was removed here, and an
                        // interruption at the last boundary left the later answer looking like one the revocation must forget.
                        finished.Add(id);
                    }
                    // Provenance of a revocation already retired (no longer outstanding) is spent: it goes with any write made here.
                    foreach (string spent in new List<string>(answeredOver.Keys))
                        if (!revocations.ContainsKey(spent) && answeredOver.Remove(spent)) changed = true;
                    if (changed && !WriteWithRetries(GrantsPath(directory), GrantsJson(grants, declined, answeredOver)))
                    {
                        log?.Invoke("the sign-in answers of " + string.Join(", ", finished) + " could not be forgotten now (the grants " +
                            "record could not be written); they count for nothing until they are, at a later start");
                        return revocations.Count;
                    }
                    // SAID ONCE IT IS TRUE (N-modules-revocation-log-early-01): each forget is logged after grants.json was written
                    // without the answer. It was logged in the loop above, before the write that can still fail, and a start whose
                    // write failed then logged both the forget and "could not be forgotten now".
                    foreach (string line in forgotten) log?.Invoke(line);
                    Action between = BetweenFinishWritesForSelfTest;
                    if (between != null) between();
                    // RETIRED, NOT DELETED (round 3): each finished entry moves to the retired map under its operation, so a
                    // replay of the same uninstall (RecordRevocation) records nothing, and an answer given after this finish
                    // stands.
                    foreach (string id in finished)
                    {
                        retired[id] = revocations[id];
                        revocations.Remove(id);
                    }
                    bool cleared = WriteWithRetries(RevocationsPath(directory), LedgerJson(revocations, retired));
                    if (!cleared)
                        log?.Invoke("the record of sign-in answers to forget could not be cleared; the forgets are done, and are " +
                            "finished again at the next start");
                    return cleared ? revocations.Count : finished.Count + revocations.Count;
                }
            }
            catch (Exception ex)
            {
                log?.Invoke("the sign-in answers of uninstalled modules were not forgotten this start (" + ex.GetType().Name + ")");
                return -1;
            }
        }

        /// <summary>--module-host-selftest: whether grants.json itself lists an Allow for <paramref name="moduleId"/>, revocations
        /// aside (what a forget removes), null when it cannot be read.</summary>
        internal static bool? IsGrantRecordedForSelfTest(string directory, string moduleId)
        {
            List<string> grants, declined;
            if (!TryReadAnswers(directory, out grants, out declined)) return null;
            return Contains(grants, (moduleId ?? "").Trim());
        }

        /// <summary>--module-host-selftest: the revocations standing, by id, or null when the file cannot be read.</summary>
        internal static Dictionary<string, string> RevocationsForSelfTest(string directory)
        {
            Dictionary<string, string> revocations;
            return TryReadRevocations(directory, out revocations) ? revocations : null;
        }

        /// <summary>--module-host-selftest: the operation each id's last finished revocation carried, or null when the ledger
        /// cannot be read (round 3).</summary>
        internal static Dictionary<string, string> RetiredForSelfTest(string directory)
        {
            Dictionary<string, string> revocations, retired;
            return TryReadRevocations(directory, out revocations, out retired) ? retired : null;
        }

        private static bool ReadIds(JsonNode node, List<string> ids)
        {
            if (node == null) return true;          // a record written before this list existed
            var list = node as JsonArray;
            if (list == null) return false;
            foreach (JsonNode item in list)
            {
                string id = item == null ? "" : (item.GetValue<string>() ?? "").Trim();
                if (id.Length > 0) ids.Add(id);
            }
            return true;
        }

        private static bool Contains(List<string> ids, string id)
        {
            foreach (string listed in ids)
                if (string.Equals(listed, id, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Whether the user has allowed <paramref name="moduleId"/> the shared Claude Code sign-in; false too when the
        /// record could not be read, which only the gate (the overload below) tells apart.</summary>
        internal static bool IsGranted(string directory, string moduleId)
        {
            bool readable;
            return IsGranted(directory, moduleId, out readable);
        }

        /// <param name="readable">False when grants.json or the revocations file is there and could not be read now, or is
        /// damaged: no answer.</param>
        /// <remarks>An Allow under an outstanding revocation it was not given over reads as NOT granted (N-audit-1201-F-C07):
        /// the uninstall that recorded the revocation has not finished forgetting it, and a module installed since under the
        /// same id must not inherit it. The store's gate, the Modules row and the start question all read this.</remarks>
        internal static bool IsGranted(string directory, string moduleId, out bool readable)
        {
            readable = true;
            string id = (moduleId ?? "").Trim();
            if (id.Length == 0 || string.IsNullOrWhiteSpace(directory)) return false;
            bool granted, notAsked;
            readable = TryReadCountedAnswer(directory, id, out granted, out notAsked);
            return readable && granted;
        }

        /// <summary>Whether the user answered no for <paramref name="moduleId"/> (Don't ask again, or Revoke sign-in), so the
        /// start question is not asked for it. Under an outstanding revocation it was not given over, no (N-audit-1201-F-C07).</summary>
        internal static bool IsNotAsked(string directory, string moduleId)
        {
            string id = (moduleId ?? "").Trim();
            if (id.Length == 0 || string.IsNullOrWhiteSpace(directory)) return false;
            bool granted, notAsked;
            return TryReadCountedAnswer(directory, id, out granted, out notAsked) && notAsked;
        }

        /// <summary>Whether grants.json and the revocations file can be read now (missing counts): the start question asks
        /// nothing while either cannot, since an Allow pressed then could not be recorded (Record reads both). One snapshot,
        /// under the grants' lock, as every answer is read (round 3).</summary>
        internal static bool AnswersReadable(string directory)
        {
            List<string> grants, notAsked;
            Dictionary<string, string> answeredOver, revocations;
            return !string.IsNullOrWhiteSpace(directory) &&
                   TryReadSnapshot(directory, out grants, out notAsked, out answeredOver, out revocations);
        }

        /// <summary>Both of one module's answers from ONE snapshot (round 3): whether it is allowed and whether it is not to be
        /// asked, as they count. False when the record cannot be read now; the start question then asks nothing for it.</summary>
        internal static bool TryReadAnswer(string directory, string moduleId, out bool granted, out bool notAsked)
        {
            granted = false;
            notAsked = false;
            string id = (moduleId ?? "").Trim();
            if (id.Length == 0 || string.IsNullOrWhiteSpace(directory)) return false;
            return TryReadCountedAnswer(directory, id, out granted, out notAsked);
        }

        /// <summary>Record the user's Allow (<paramref name="allowed"/> true) or Revoke for one module; false when the record
        /// could not be written. A Revoke is an answer, so the start question is not asked for that module again; an Allow
        /// clears that. Under its own lock, so two windows of the app cannot lose each other's change.</summary>
        internal static bool SetGrant(string directory, string moduleId, bool allowed, Action<string, string> log)
        {
            bool recorded = Record(directory, moduleId, allowed, !allowed, log,
                "claude-code-signin " + (allowed ? "allowed" : "no longer allowed") + " by the user");
            if (recorded && allowed) AnnounceGrant(directory, (moduleId ?? "").Trim());
            return recorded;
        }

        /// <summary>The start question's "Don't ask again": no grant, and the question is not asked for it again.</summary>
        internal static bool SetNotAsked(string directory, string moduleId, Action<string, string> log)
        {
            return Record(directory, moduleId, false, true, log, "claude-code-signin not allowed, and not to be asked again, by the user");
        }

        /// <summary>An uninstall applied: the module's grant AND its recorded no go, so a module installed later under the
        /// same id is asked afresh.</summary>
        internal static bool ForgetGrant(string directory, string moduleId, Action<string, string> log)
        {
            return Record(directory, moduleId, false, false, log, "claude-code-signin answer forgotten");
        }

        /// <summary>How many tries a grants write gets, RecordRetryDelay apart (the independent review's P3-7: a write that
        /// meets a passing reader, or an indexer, fails once and lands on the next try).</summary>
        internal const int RecordAttempts = 3;
        internal static readonly TimeSpan RecordRetryDelay = TimeSpan.FromMilliseconds(100);

        private static bool Record(string directory, string moduleId, bool granted, bool notAsked, Action<string, string> log, string line)
        {
            string id = (moduleId ?? "").Trim();
            if (id.Length == 0 || string.IsNullOrWhiteSpace(directory)) return false;
            try
            {
                System.IO.Directory.CreateDirectory(directory);
                string path = GrantsPath(directory);
                using (IDisposable lease = GrantsLock(directory))
                {
                    if (lease == null) return false;
                    List<string> grants, declined;
                    Dictionary<string, string> answeredOver;
                    // A record that cannot be read now, or is damaged, is kept as it is and the answer refused: rewriting it
                    // from what could be read would drop every other module's answer (P3-15).
                    if (!TryReadAnswers(directory, out grants, out declined, out answeredOver))
                    {
                        if (log != null) try { log(id, "credentials: the answer was not recorded: grants.json could not be read"); } catch { }
                        return false;
                    }
                    Predicate<string> same = delegate (string g) { return string.Equals(g, id, StringComparison.OrdinalIgnoreCase); };
                    grants.RemoveAll(same);
                    declined.RemoveAll(same);
                    answeredOver.Remove(id);
                    if (granted) grants.Add(id.ToLowerInvariant());
                    if (notAsked) declined.Add(id.ToLowerInvariant());
                    // AN ANSWER GIVEN OVER AN OUTSTANDING REVOCATION (N-audit-1201-F-C07) carries that revocation's generation,
                    // so it counts at once and the start that finishes the revocation keeps it: the user's explicit decision,
                    // made after the uninstall was recorded, supersedes it. A revocations file that cannot be read refuses the
                    // answer, as an unreadable grants.json does: it could hold one the answer must be given over.
                    if (granted || notAsked)
                    {
                        Dictionary<string, string> revocations;
                        if (!TryReadRevocations(directory, out revocations))
                        {
                            if (log != null) try { log(id, "credentials: the answer was not recorded: the record of sign-in answers to forget could not be read"); } catch { }
                            return false;
                        }
                        string revoked;
                        if (revocations.TryGetValue(id, out revoked)) answeredOver[id] = revoked;
                    }
                    if (!WriteWithRetries(path, GrantsJson(grants, declined, answeredOver))) return false;
                }
                if (log != null) try { log(id, "credentials: " + line); } catch { }
                return true;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// The question the app asks at start for a module that declares ModulePermissions.ClaudeCodeSignIn and holds no
    /// recorded answer (host 1.8.0; the coordinator's finding of 2026-10-29). The MSI installs AI Brain and Remembrance
    /// itself, and a module placed in the modules folder by hand loads the same way: neither ever passes the Modules pane's
    /// update question, the one other place a grant was given, so an upgrade from 1.7.1 left both modules with their old
    /// token waiting and no grant, and their Claude Code calls stopped. Asked through the host's own question card
    /// (ITrayQuestions' queue, attributed to the module by the host's record of it), once per module per start, and only
    /// the user's press of Allow grants: a timeout, a held card that expired, a withdrawal, the app closing or a refused
    /// question records nothing, and the question comes back at the next start. "Don't ask again" records a no, as Revoke
    /// sign-in on the Modules row does; that row stays the place to change either answer.
    /// </summary>
    internal static class SignInGrantQuestion
    {
        internal const string Key = "claude-code-signin.grant";
        internal const string AllowChoice = "allow";
        internal const string NotNowChoice = "not-now";
        internal const string NeverChoice = "never";

        /// <summary>How long the card waits while it can be seen. Not RunsWhileHeld: a grant must be a press the user saw.</summary>
        internal static readonly TimeSpan Wait = TimeSpan.FromMinutes(10);

        /// <summary>The loaded modules the start question is for: each declares ClaudeCodeSignIn, holds no grant and has no
        /// recorded no, in load order, ids once.</summary>
        internal static List<string> ModulesToAsk(IEnumerable<ModuleInfo> loaded, string directory)
        {
            var ask = new List<string>();
            // Nothing while grants.json cannot be read: every answer the user gave could be in it.
            if (loaded == null || !HostCredentialStore.AnswersReadable(directory)) return ask;
            foreach (ModuleInfo info in loaded)
            {
                if (info == null || string.IsNullOrWhiteSpace(info.Id)) continue;
                if ((info.Permissions & ModulePermissions.ClaudeCodeSignIn) != ModulePermissions.ClaudeCodeSignIn) continue;
                string id = info.Id.Trim();
                // Both answers from one snapshot of the record (round 3), never two reads a completion could fall between.
                bool granted, notAsked;
                if (!HostCredentialStore.TryReadAnswer(directory, id, out granted, out notAsked) || granted || notAsked) continue;
                bool listed = false;
                foreach (string a in ask) if (string.Equals(a, id, StringComparison.OrdinalIgnoreCase)) listed = true;
                if (!listed) ask.Add(id);
            }
            return ask;
        }

        /// <summary>How the question names a module (the independent review's P3-5): its name AND its id, since the name is the
        /// module's own choice and the id is what the grant is recorded under, shortened with an ellipsis so the text always
        /// fits the 240 characters the card takes. A long name used to make the question refused, and the module never asked.</summary>
        internal static string Who(string displayName, string moduleId, int room)
        {
            string id = (moduleId ?? "").Trim();
            string name = string.IsNullOrWhiteSpace(displayName) ? id : displayName.Trim();
            string idPart = name.Equals(id, StringComparison.OrdinalIgnoreCase) || id.Length == 0 ? "" : " (" + id + ")";
            string who = name + idPart;
            if (who.Length <= room) return who;
            if (idPart.Length + 2 > room) return who.Substring(0, Math.Max(1, room - 1)) + "…";
            return name.Substring(0, Math.Max(1, room - idPart.Length - 1)) + "…" + idPart;
        }

        /// <summary>The question for one module, named as the host records it, with its id.</summary>
        internal static TrayQuestion For(string displayName, string moduleId)
        {
            int room = TrayQuestionRules.MaxText - (ModulePermissionConsent.StartQuestionText("x").Length - 1);
            return new TrayQuestion
            {
                Key = Key,
                Title = "Shared Claude Code sign-in",
                Text = ModulePermissionConsent.StartQuestionText(Who(displayName, moduleId, room)),
                Choices = new[]
                {
                    new TrayChoice(AllowChoice, "Allow"),
                    new TrayChoice(NotNowChoice, "Not now"),
                    new TrayChoice(NeverChoice, "Don't ask again"),
                },
                TimeoutChoiceId = NotNowChoice,
                Timeout = Wait,
                RunsWhileHeld = false,
            };
        }

        /// <summary>Act on the answer: the grant only for the user's press of Allow, the recorded no only for their press of
        /// Don't ask again, and nothing for anything else. Returns the word logged.</summary>
        internal static string Apply(string directory, string moduleId, TrayAnswer answer, Action<string, string> log)
        {
            string word;
            if (answer == null || answer.Outcome != TrayQuestionOutcome.Chosen) word = "unanswered";
            else if (string.Equals(answer.ChoiceId, AllowChoice, StringComparison.Ordinal))
                word = HostCredentialStore.SetGrant(directory, moduleId, true, log) ? "allowed" : NotRecorded;
            else if (string.Equals(answer.ChoiceId, NeverChoice, StringComparison.Ordinal))
                word = HostCredentialStore.SetNotAsked(directory, moduleId, log) ? "not allowed, not to be asked again" : "not recorded";
            else word = "not now";
            if (log != null)
                try { log(moduleId, "credentials: the start question for the shared Claude Code sign-in ended " + (answer == null ? "with no answer" : answer.Outcome.ToString()) + ": " + word); } catch { }
            return word;
        }

        // THE ALLOW THAT WAS NOT RECORDED (the coordinator's condition for accepting the review's P3-7): when the user pressed
        // Allow and the grant could not be written, the card has gone, so a second card says so and offers to try again, once.
        // Only its press of Try again records anything; anything else leaves the start question for the next start.
        internal const string RetryKey = "claude-code-signin.grant-retry";
        internal const string RetryChoice = "retry";
        internal const string NotRecorded = "allowed, not recorded";

        internal static TrayQuestion RetryFor(string displayName, string moduleId)
        {
            int room = TrayQuestionRules.MaxText - (ModulePermissionConsent.RetryQuestionText("x").Length - 1);
            return new TrayQuestion
            {
                Key = RetryKey,
                Title = "Shared Claude Code sign-in",
                Text = ModulePermissionConsent.RetryQuestionText(Who(displayName, moduleId, room)),
                Choices = new[] { new TrayChoice(RetryChoice, "Try again"), new TrayChoice(NotNowChoice, "Not now") },
                TimeoutChoiceId = NotNowChoice,
                Timeout = Wait,
                RunsWhileHeld = false,
            };
        }

        /// <summary>The second card's answer: the grant only for the user's press of Try again. Returns the word logged.</summary>
        internal static string ApplyRetry(string directory, string moduleId, TrayAnswer answer, Action<string, string> log)
        {
            string word;
            if (answer == null || answer.Outcome != TrayQuestionOutcome.Chosen || !string.Equals(answer.ChoiceId, RetryChoice, StringComparison.Ordinal))
                word = "not tried again";
            else word = HostCredentialStore.SetGrant(directory, moduleId, true, log) ? "allowed" : NotRecorded;
            if (log != null)
                try { log(moduleId, "credentials: the retry of the shared Claude Code sign-in's Allow ended: " + word); } catch { }
            return word;
        }
    }
}
