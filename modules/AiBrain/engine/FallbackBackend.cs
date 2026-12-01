using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopAICompanion.Ai
{
    /// <summary>
    /// A composite <see cref="ICompanionBrainBackend"/> that runs a PRIMARY backend (a cloud OpenAI-compatible
    /// provider) and, on a retryable failure, fails over to a LOCAL backend (Ollama); while the primary's own probe
    /// last got no answer, a chat goes to the local backend without trying the primary (<see cref="PrimarySkipped"/>). Built by
    /// <c>AiBrainModule.CreateBrain</c> when a cloud provider is primary and "use local as fallback" is on;
    /// the composite is handed to the otherwise-unchanged <see cref="AiBrain"/>, which sees one backend.
    ///
    /// Failure classification is shared with the brain's own retry via <see cref="AiEndpointPolicy.IsRetryable"/>:
    /// a timeout / transient HTTP (408/429/5xx) / transport failure fails over; a DETERMINISTIC failure (a
    /// non-transient 4xx/redirect, e.g. a bad API key) rethrows immediately with no fallback. The primary is
    /// called with the model the brain chose (a cloud model); on fallover the LOCAL model is chosen by the
    /// REQUEST: a message carrying an image runs on the local vision model, anything else on the local text
    /// model (F104). The id mapping in <see cref="LocalModelFor"/> serves only the callers that hold an id and
    /// no request, the id-only warm-up and the release; the brain's warm-up names the PATH instead
    /// (<see cref="WarmUpAsync(string, bool, CancellationToken)"/>), because with one cloud id in both slots the
    /// id says nothing (RA-087, R-021).
    /// </summary>
    internal sealed class FallbackBackend : ICompanionBrainBackend, IModelLister, IAvailabilityProbeStatus
    {
        private readonly ICompanionBrainBackend _primary;
        private readonly ICompanionBrainBackend _local;
        private readonly string _primaryVisionModel;
        private readonly string _localTextModel;
        private readonly string _localVisionModel;
        private string _lastServedModel = "";

        public FallbackBackend(
            ICompanionBrainBackend primary,
            ICompanionBrainBackend local,
            string primaryVisionModel,
            string localTextModel,
            string localVisionModel)
        {
            if (primary == null) throw new ArgumentNullException("primary");
            if (local == null) throw new ArgumentNullException("local");
            _primary = primary;
            _local = local;
            _primaryVisionModel = primaryVisionModel ?? "";
            _localTextModel = localTextModel ?? "";
            _localVisionModel = localVisionModel ?? "";
        }

        /// <summary>The model the last chat went to: the primary's id, or the local model a fallover sent it to (round 3 of
        /// lane feature/cli-model-effort: AI Brain's Status card names the model its last remark ran on, and on this composite
        /// the id the brain sent is the cloud's even when the local slot answered). Read by the brain right after the chat
        /// (AiBrain.AnsweredModel); written before each leg, so a leg that fails leaves no answer to describe.</summary>
        internal string LastServedModel()
        {
            return Volatile.Read(ref _lastServedModel) ?? "";
        }

        public async Task<string> ChatAsync(string model, IList<ChatMessage> messages, bool jsonFormat, CancellationToken ct)
        {
            if (!PrimarySkipped())
            {
                try
                {
                    Volatile.Write(ref _lastServedModel, model ?? "");
                    return await _primary.ChatAsync(model, messages, jsonFormat, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (AiEndpointPolicy.IsRetryable(ex, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    // Held back while Remembrance runs a local model or a fullscreen app runs (LocalFallbackHold): the
                    // cloud's own failure is then the turn's, exactly as it would be with the fallback switched off.
                    if (!LocalLegAllowed()) throw;
                }
            }
            // The path is decided by the REQUEST, not by the id: the brain attaches an image only on the vision
            // path. Comparing the id against the primary's vision model sent every fallover to the local vision
            // model once the user had chosen one multimodal cloud model for both slots, so an OCR text remark
            // loaded local llava:13b (F104). Remembered, so UnloadAsync can release what actually ran.
            string localModel = HasImage(messages) ? _localVisionModel : _localTextModel;
            _lastLocalModel = localModel;
            Volatile.Write(ref _lastServedModel, localModel);
            return await _local.ChatAsync(localModel, messages, jsonFormat, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether this chat goes straight to the local leg because the primary's own probe got no answer last time it was
        /// asked (N-audit-1106-128). The brain probes before every remark (AiBrain.CheckBackendAvailableAsync) and this
        /// composite answers "up" from whichever leg answers first (F105), so a cloud whose traffic is silently dropped
        /// still had every remark sent to it, and each one waited out the connection attempt, or the chat deadline (the
        /// user's timeout, 120 s by default), before the fallover ran, while <see cref="_primaryProbe"/> already said down.
        /// Every probe still asks the primary, so the first one it answers puts the remarks back on it; before any probe
        /// the primary is tried as before. Not while a stand-down holds the local leg back: the cloud is then tried and
        /// its own failure is the turn's, as above. Rejected: racing both legs per remark, which would run the local model
        /// for every remark the cloud answers.
        ///
        /// Not for a probe the cloud answered with a redirect (<see cref="PrimaryRedirected"/>, N-bd-w3-aibrain-1-01). The
        /// probe refuses a redirect (SendAndCheckAnsweredAsync), and while that read as down here, a base URL that
        /// redirects had every remark answered by the local model, its only trace a log line and the Status card's local
        /// model name, where 1.7.0 failed each remark on the redirect for the user to see. A redirect is an answer: plain
        /// HTTP is refused for anything but loopback, so one comes from the configured HTTPS server itself, not from a
        /// network in the way, and the chat fails on it deterministically, which this class's rule keeps from falling
        /// over (a bad key's 401 is the same case, and F107 made the probe read it as up). So the cloud is tried and its
        /// redirect is the turn's error. Rejected: skipping on a redirect and saying so in the pane instead, which would
        /// keep answering from a model the user did not choose until they read it there.
        /// </summary>
        private bool PrimarySkipped()
        {
            if (_primaryProbe != PrimaryDown) return false;
            Func<string> hold = LocalFallbackHold;
            if (hold != null && hold() != null) return false;
            Action<string> sink = AiBrain.LogSink;
            if (sink != null)
            {
                try { sink("fallback: the cloud did not answer its last probe, so the local model answers"); } catch { }
            }
            return true;
        }

        /// <summary>
        /// Asked before each fallover: why it may NOT run, or null when it may; a null delegate, the default, always
        /// allows one. AiBrainModule answers with a reason while Remembrance runs a local model (lane
        /// feature/aibrain-standdown, Addendum 1 of its brief) and, since aibrain 1.4.0, while a fullscreen app runs
        /// (lane feature/fullscreen-per-monitor): both stand-downs protect the LOCAL slot only, so a cloud request still
        /// goes ahead, but a retryable cloud failure must not become a chat to a local model Remembrance may be using, or
        /// one that would load beside a game. It is called on the pool thread the failure arrives on, so the module
        /// answers from what its UI thread last read rather than reading anything here. A reason rather than a bool
        /// since 1.4.0, so the log names the stand-down that held the fallover back; the line said "Remembrance" alone.
        /// </summary>
        internal Func<string> LocalFallbackHold { get; set; }

        /// <summary>Whether a fallover may run now; when it may not, the log says why, since the turn then fails with
        /// the cloud's own error and the reason would otherwise be invisible.</summary>
        private bool LocalLegAllowed()
        {
            Func<string> hold = LocalFallbackHold;
            string reason = hold == null ? null : hold();
            if (reason == null) return true;
            Action<string> sink = AiBrain.LogSink;
            if (sink != null)
            {
                try { sink("fallback held back: " + reason); } catch { }
            }
            return false;
        }

        /// <summary>The local model this composite most recently LOADED: the one a fallover ran on (F104) or the one
        /// the warm-up pinned (RA-087). Null before either. Read by <see cref="UnloadAsync"/>, so the release covers
        /// what was resident rather than only what the id mapping names.</summary>
        private volatile string _lastLocalModel;

        private static bool HasImage(IList<ChatMessage> messages)
        {
            if (messages == null) return false;
            foreach (ChatMessage m in messages)
                if (m != null && m.ImagesBase64 != null && m.ImagesBase64.Length > 0) return true;
            return false;
        }

        // The brain picks the primary (cloud) text or vision model; map it to the matching local model. Only
        // treat it as the vision path when the primary actually has a distinct vision model. Used where only an
        // id is known (the id-only warm-up, the release); ChatAsync decides from the request itself (F104) and
        // the brain's warm-up names the path (RA-087).
        private string LocalModelFor(string primaryModel)
        {
            if (!string.IsNullOrEmpty(_primaryVisionModel) &&
                string.Equals(primaryModel, _primaryVisionModel, StringComparison.Ordinal))
                return _localVisionModel;
            return _localTextModel;
        }

        /// <summary>
        /// Available if EITHER backend is reachable, so a down cloud still lets the local fallback run. BOTH legs
        /// are probed at once and the first "up" wins: probed one after the other, a cloud whose traffic is silently
        /// dropped made every ask wait the whole probe deadline before the local leg was even asked (F105). The
        /// abandoned probe's outcome is observed so it can never become an unobserved fault, and the primary's own
        /// answer is remembered whichever leg won (RA-062, see <see cref="ListModelsAsync"/>).
        /// </summary>
        public async Task<bool> IsAvailableAsync(CancellationToken ct)
        {
            int generation = StartPrimaryProbe();
            Task<bool> primary = _primary.IsAvailableAsync(ct);
            Task<bool> local = _local.IsAvailableAsync(ct);
            RememberPrimaryProbe(primary, generation);
            bool up = await FirstUpAsync(primary, local).ConfigureAwait(false);
            _answeredDown = !up;
            return up;
        }

        /// <summary>
        /// Why the composite's last probe answered "not reachable" (<see cref="IAvailabilityProbeStatus"/>): the reason its
        /// cloud leg's own probe kept, once neither leg answered up; null after a probe either leg answered up, and before
        /// any. The composite is "up" through whichever leg answers, so its "not reachable" means the cloud did not answer
        /// up either, and the cloud's reason is the one a pane line can name: the persona audition's line names the cloud's
        /// base URL, and a redirect there is the cloud's own answer, which a local model that is not running does not
        /// change. Without it, the cloud with the default fallback and no local model running still said "Not reachable at"
        /// the cloud's base URL for one that redirects (N-bd-w7-aibrain-1-01). No reason is kept for the local leg: Ollama's
        /// probe is a success probe and keeps none. Rejected: answering with the cloud's reason whatever the composite
        /// answered, which would name a redirect for a composite its local leg kept up.
        /// </summary>
        public Exception LastProbeFailure
        {
            get
            {
                if (!_answeredDown) return null;
                IAvailabilityProbeStatus status = _primary as IAvailabilityProbeStatus;
                return status == null ? null : status.LastProbeFailure;
            }
        }

        /// <summary>Whether the composite's last probe (IsAvailableAsync, or EnsureServerAsync, which is one) answered "not
        /// reachable": neither leg answered up. Last writer wins, as for the cloud leg's own record of its reason.</summary>
        private volatile bool _answeredDown;

        private static async Task<bool> FirstUpAsync(Task<bool> first, Task<bool> second)
        {
            Task<bool> done = await Task.WhenAny(first, second).ConfigureAwait(false);
            Task<bool> other = done == first ? second : first;
            if (await done.ConfigureAwait(false))
            {
                // The engine's one observe-fault helper (F064). This class carried a byte-equivalent private copy of
                // it until 2026-09-30, beside the one OllamaClient's starter kept (RA-086).
                AiEndpointPolicy.ObserveTaskFailure(other);
                return true;
            }
            return await other.ConfigureAwait(false);
        }

        /// <summary>
        /// What the primary's own probe last answered: <see cref="PrimaryUnknown"/> before any, then up or down.
        /// The composite is "up" through whichever leg answers, so a cloud primary that comes back while local
        /// Ollama stayed up is never a transition of the whole, and the brain's transition re-list (F071) never saw
        /// it: a retired cloud id then failed every turn with http-400, deterministic, no fallover, until the next
        /// Apply or pane Refresh. The brain now re-lists while its inventory is unknown, and this record is what lets
        /// <see cref="ListModelsAsync"/> answer "cannot enumerate" without a request while the primary is away, so
        /// the inventory stays unknown instead of becoming an empty list (RA-062). Down means the probe got no answer;
        /// <see cref="PrimaryRedirected"/> means the cloud answered with something its chat fails on deterministically
        /// (a redirect), which <see cref="PrimarySkipped"/> must not pass over (N-bd-w3-aibrain-1-01). One field, so a
        /// reader never sees half of a record.
        /// </summary>
        private volatile int _primaryProbe;
        private const int PrimaryUnknown = 0;
        private const int PrimaryUp = 1;
        private const int PrimaryDown = 2;
        private const int PrimaryRedirected = 3;
        private volatile Task _primaryProbeRecorded;
        /// <summary>The LAST STARTED probe's answer stands, not the last to finish (codexA F-A3). A probe is left running
        /// once the local leg answers, for up to the probe deadline, so a probe started while the cloud's traffic was
        /// dropped could land after a newer one the cloud answered and record "down" over it: the next remark then went
        /// to the local model and the listing answered null, until the next probe. The reverse, an older "up" landing on
        /// a newer "down", tried the cloud for a remark it had just failed to answer. Each probe takes a generation number
        /// at ENTRY to IsAvailableAsync or EnsureServerAsync, before either leg is asked (<see cref="StartPrimaryProbe"/>),
        /// and an answer older than the one already recorded is dropped. Numbering at entry, not when the answer is
        /// recorded: a call whose cloud probe had started and which was then held up in its local leg used to take its
        /// number after a later call had recorded, and its late answer overwrote the newer one (the reviewer's entry-order
        /// cases).</summary>
        private int _primaryProbeStarted;
        private int _primaryProbeLanded;
        private readonly object _primaryProbeLock = new object();

        /// <summary>This probe's generation, taken before either leg is asked.</summary>
        private int StartPrimaryProbe() { return Interlocked.Increment(ref _primaryProbeStarted); }

        private void RememberPrimaryProbe(Task<bool> probe, int generation)
        {
            _primaryProbeRecorded = probe.ContinueWith(
                delegate(Task<bool> finished)
                {
                    int answer;
                    if (finished.Status != TaskStatus.RanToCompletion) answer = PrimaryDown;
                    else if (finished.Result) answer = PrimaryUp;
                    else answer = PrimaryAnsweredNo() ? PrimaryRedirected : PrimaryDown;
                    lock (_primaryProbeLock)
                    {
                        if (generation < _primaryProbeLanded) return;
                        _primaryProbeLanded = generation;
                        _primaryProbe = answer;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        /// <summary>Whether the primary's "not reachable" was an ANSWER its chat fails on deterministically: the reason
        /// the probe kept (<see cref="IAvailabilityProbeStatus"/>) is an AiBackendHttpException the retry and the fallover
        /// would not act on (<see cref="AiEndpointPolicy.IsRetryable"/>), today the redirect. A primary that keeps no
        /// reason reads as down, as before.</summary>
        private bool PrimaryAnsweredNo()
        {
            IAvailabilityProbeStatus status = _primary as IAvailabilityProbeStatus;
            AiBackendHttpException answered = status == null ? null : status.LastProbeFailure as AiBackendHttpException;
            return answered != null && !answered.IsTransient;
        }

        /// <summary>Completes once the most recent primary probe's answer has been recorded, for the self-test,
        /// which otherwise could only sleep and hope; <see cref="Task.CompletedTask"/> before any probe.</summary>
        internal Task PrimaryProbeRecordedForDiagnostics
        {
            get { return _primaryProbeRecorded ?? Task.CompletedTask; }
        }

        /// <summary>Ready both legs AT ONCE: the local auto-start used to wait behind the cloud probe, which under
        /// a silently dropped route took the whole probe deadline to fail (F105). The cloud's EnsureServer is its
        /// reachability probe, so its answer is remembered here too (RA-062); the local one may launch
        /// `ollama serve`.</summary>
        public async Task<bool> EnsureServerAsync(CancellationToken ct)
        {
            int generation = StartPrimaryProbe();
            Task<bool> primary = _primary.EnsureServerAsync(ct);
            Task<bool> local = _local.EnsureServerAsync(ct);
            RememberPrimaryProbe(primary, generation);
            await Task.WhenAll(primary, local).ConfigureAwait(false);
            bool readied = primary.Result || local.Result;
            _answeredDown = !readied;
            return readied;
        }

        /// <summary>Warm both (best-effort) from an id alone: the primary with its model, the local with the model
        /// that id maps to. The brain does not call this one; it names the path (below).</summary>
        public Task WarmUpAsync(string model, CancellationToken ct)
        {
            return WarmLocalAsync(model, LocalModelFor(model), ct);
        }

        /// <summary>
        /// Warm both for a PATH: the primary with its model, the local with the model a fallover on that path will
        /// run, the vision one when the requests will carry an image, the text one otherwise. Until 2026-09-30 the
        /// brain's "keep" warm-up went through the id mapping, and with one cloud id in both slots and vision OFF
        /// that mapping named the local VISION model, so the launch pinned (keep_alive -1) a model no text fallover
        /// would use, and the text model then loaded beside it on the first fallover: two local models resident
        /// until the next release (RA-087).
        /// </summary>
        public Task WarmUpAsync(string model, bool visionPath, CancellationToken ct)
        {
            return WarmLocalAsync(model, visionPath ? _localVisionModel : _localTextModel, ct);
        }

        private async Task WarmLocalAsync(string primaryModel, string localModel, CancellationToken ct)
        {
            try { await _primary.WarmUpAsync(primaryModel, ct).ConfigureAwait(false); } catch { }
            // Remembered BEFORE the request: what the warm-up loads is what the release has to name, whatever the id
            // mapping says (RA-087), the way a fallover records the model it ran (F104).
            _lastLocalModel = localModel;
            try { await _local.WarmUpAsync(localModel, ct).ConfigureAwait(false); } catch { }
        }

        /// <summary>Release both. The local leg maps the id through <see cref="LocalModelFor"/>, and then also
        /// releases the model this composite last LOADED when that is a different one: the fallover's (F104) or the
        /// warm-up's (RA-087). Hard-coding the text model here once meant that after a cloud-primary fallback had
        /// loaded local llava:13b (~8 GB), the fullscreen release unloaded a text model that may never have been
        /// resident while the vision model held its VRAM for the whole game -- the exact outcome the setting's own
        /// comment calls "a crash guard, not a courtesy".</summary>
        public async Task UnloadAsync(string model, CancellationToken ct)
        {
            try { await _primary.UnloadAsync(model, ct).ConfigureAwait(false); } catch { }
            string mapped = LocalModelFor(model);
            try { await _local.UnloadAsync(mapped, ct).ConfigureAwait(false); } catch { }
            string loaded = _lastLocalModel;
            if (!string.IsNullOrEmpty(loaded) && !string.Equals(loaded, mapped, StringComparison.Ordinal))
                try { await _local.UnloadAsync(loaded, ct).ConfigureAwait(false); } catch { }
        }

        /// <summary>
        /// The PRIMARY's list: those are the ids the brain is configured with, so they are the ones BUG-002's
        /// re-validation has to check. Null when the primary cannot enumerate, which ChooseModel treats as
        /// "unknown, do not complain". The local leg's models are mapped by name on fallover and stay
        /// unvalidated, which is acceptable because they run only after the primary has already failed (F103).
        /// Null as well while the primary's own probe last answered "down" (RA-062): the composite is up through
        /// its local leg, so the brain keeps asking while its inventory is unknown, and a request against a
        /// primary that is away would only tie the ask up on a listing that fails; "cannot enumerate" costs no
        /// request and keeps the inventory unknown until the primary is back. The same for a primary whose probe was
        /// answered with a redirect (N-bd-w3-aibrain-1-01): the listing would be refused on it too, so it asks nothing of
        /// it, as when a redirect read as down.
        /// </summary>
        public Task<IReadOnlyList<ModelListing>> ListModelsAsync(CancellationToken ct)
        {
            IModelLister lister = _primary as IModelLister;
            int probe = _primaryProbe;
            if (lister == null || probe == PrimaryDown || probe == PrimaryRedirected)
                return Task.FromResult<IReadOnlyList<ModelListing>>(null);
            return lister.ListModelsAsync(ct);
        }

        public void Dispose()
        {
            try { _primary.Dispose(); } catch { }
            try { _local.Dispose(); } catch { }
        }
    }
}
