using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.Ai;
using DesktopAICompanion.Modules;
using DesktopAICompanion.ModuleKit;   // EmbeddedResources
using DesktopAICompanion.CodingAgent;   // the coding-agent CLI runner (shared/CodingAgentCli, lane feature/cli-backend)

namespace DesktopAICompanion.AiBrainModule
{
    /// <summary>
    /// The AI-brain module: the optional, off-by-default screen-commentary LLM. It owns the "ask about my screen"
    /// flow through host services: a drop responder at priority 10 that outranks Fortunes on the host's global
    /// drop schedule (the module's own idle loop went in 1.2.3), a poke responder (the text path, the one exception
    /// to vision-for-every-remark), a global hotkey, two tray rows and the "AI Brain" options pane, plus the
    /// emotion->animation reaction. The brain lifecycle (generation/supersede, prepare/retire) is
    /// <see cref="AiSessionManager"/>; settings and the DPAPI-scoped keys are the module's own store
    /// (engine/AiSettings). OFF by default (its own AiBrainEnabled), so a fresh install does nothing until enabled
    /// from the tray or the pane. (This summary described an idle-commentary loop and "no tray/Options UI yet" long
    /// after both had changed, RA-054.)
    /// </summary>
    public sealed class AiBrainModule : IModule
    {
        private IHost _host;
        private SynchronizationContext _ui;                 // captured on the UI thread in Init
        private readonly AiSessionManager _session = new AiSessionManager();
        /// <summary>The session, for the module self-test only: it asserts what a pane action does to the LIVE
        /// brain (R-015).</summary>
        internal AiSessionManager SessionForDiagnostics { get { return _session; } }
        private AiSettings _settings;
        private CancellationTokenSource _lifetime = new CancellationTokenSource();
        private IDisposable _dropResponder;
        private IDisposable _pokeResponder;
        private IDisposable _hotkey;
        private Action<bool> _fullscreenChanged;
        // Remembrance's busy flag is READ AT USE (RemembrancePhase) and never subscribed to, so there is no handler field
        // here and nothing for Shutdown to detach. These two are what a reading leaves behind. The raw value last
        // logged as malformed or stale, so the same value read again at the next decision is not logged again (UI
        // thread only); and whether the last reading was busy, for the cloud+local composite's fallover, which runs on a
        // pool thread where the flag itself is not read (volatile for that reason).
        private string _remembranceLoggedValue;
        private volatile bool _remembranceBusyAtLastRead;
        private ICompanion _lastPet;                              // most-recently-seen pet (screen-context anchor)
        // Still load-bearing without the old idle timer: it keeps a hotkey ask and a drop that land within
        // 30s of each other from becoming two answers in a row. Stamped when an ask STARTS (Ask) and again when its
        // answer ARRIVES (RecordRemark, BACKLOG N-audit-1106-124): stamped at the start alone, a slow ask (a large
        // vision model, a cold CLI) had used the 30 s up before it spoke, and a drop could add a second AI remark
        // straight after it. Ticks behind Interlocked, because the answer's stamp is written on the pool thread the
        // ask ends on and the drop reads it on the UI thread. On the module's clock (UtcNow), so the self-test can
        // stand for a slow ask by moving it.
        private long _lastInteractionTicks = DateTime.MinValue.Ticks;

        // Model-picker dropdowns: explicit-refresh-only caches (no TTL - populated by the "Refresh ...
        // models" actions, empty until the user clicks one) and the retained SettingField objects the pane's
        // Schema holds, so a refresh can mutate .Options IN PLACE on those same objects (the only way a
        // PaneAction.ReloadPaneAfter rebuild picks up a fresh list - see RefreshModelFieldOptions).
        private readonly List<ModelListing> _localModels = new List<ModelListing>();
        private readonly List<ModelListing> _cloudModels = new List<ModelListing>();
        // Maps a displayed dropdown LABEL back to its underlying model id for the current pane session.
        // A label can carry a size prefix and/or an uncensored suffix (see FormatModelLabel), so recovering
        // the id needs this lookup rather than a fixed string pattern; every label FormatModelLabel produces
        // (both for Load's current-value and for each listed model) registers itself here first, and Load
        // always runs before Save can be called, so a lookup here always succeeds for anything the user
        // could have actually picked from a dropdown.
        private readonly Dictionary<string, string> _modelIdByLabel = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// Guards <see cref="_localModels"/>, <see cref="_cloudModels"/> and <see cref="_modelIdByLabel"/>.
        ///
        /// The two "Refresh ... models" pane actions can be in flight together -- the host disables only
        /// the button that was clicked -- and both resume on a POOL thread after their
        /// ConfigureAwait(false), then Clear/AddRange one list and call RefreshModelFieldOptions, which
        /// reads BOTH lists and writes the label dictionary through FormatModelLabel. Concurrently that is
        /// a List being rebuilt while another thread enumerates it and two threads writing one
        /// Dictionary: torn dropdowns at best, a corrupted dictionary or InvalidOperationException at
        /// worst. LoadPaneValues reads the same three from the UI thread, so the race does not even need
        /// two refreshes -- one refresh plus a pane open is enough.
        ///
        /// Monitor is reentrant, so the coarse lock in each refresh action and the fine ones in
        /// FormatModelLabel / ResolveModelId nest safely on the same thread. The coarse one is what makes
        /// "replace the list, then rebuild the options from it" atomic rather than merely thread-safe in
        /// pieces.
        /// </summary>
        private readonly object _modelsLock = new object();

        /// <summary>
        /// The VRAM residency sentence, refreshed OFF the UI thread.
        ///
        /// MEASURED 2026-09-27 with the same mechanism OllamaClient uses (HttpClient, 2s deadline,
        /// literal 127.0.0.1 so no DNS): server running 5-56 ms, server REFUSED 2005-2008 ms, host
        /// unreachable 2010 ms. A refused localhost connection does not fail fast -- it burns the whole
        /// deadline and comes back as TaskCanceledException. So the old synchronous call did not cost
        /// 2 seconds in a rare hung-server case; it cost 2 seconds for every user who does not have
        /// Ollama running, on every options-pane open, and three pane actions rebuild the pane.
        ///
        /// Hence: never block the pane on it. Serve the last answer, refresh behind, and say "checking"
        /// the first time rather than freezing while we find out.
        /// </summary>
        private volatile string _vramResident;
        private long _vramStampTicks;
        private int _vramProbing;
        private const int VramFreshnessSeconds = 5;
        private SettingField _textModelField;
        private SettingField _visionModelField;
        private SettingField _cloudTextModelField;
        private SettingField _cloudVisionModelField;
        // The CLI card's four model and effort rows (lane feature/cli-model-effort), retained like the four above so Load
        // can rebuild their Options IN PLACE: Codex's from the runner's cached catalog, and all four with the saved value
        // unioned in (a closed Enum shows a missing value as nothing and Apply then blanks it). The host reads a pane's
        // Schema after its Load (OptionsWindow.Build), so Options set in Load are what that build shows.
        private SettingField _cliClaudeModelField;
        private SettingField _cliClaudeEffortField;
        private SettingField _cliCodexModelField;
        private SettingField _cliCodexEffortField;
        // The Codex model dropdown's labels back to their slugs, rebuilt at each Load (under _modelsLock, like
        // _modelIdByLabel, which it is kept apart from: a Codex label and a cloud model's label may read alike).
        private readonly Dictionary<string, string> _codexModelByLabel = new Dictionary<string, string>(StringComparer.Ordinal);
        // The labels the first 1.5.0 build gave a model that takes no images (FormerCodexNoImagesNote), to their slugs:
        // read back, never offered, and kept apart from the map above so CodexModelLabel never answers with one.
        private readonly Dictionary<string, string> _codexModelByFormerLabel = new Dictionary<string, string>(StringComparer.Ordinal);

        private static readonly string[] NoAnimation = new string[0];

        // The coding-agent CLI runner (lane feature/cli-backend, 1.3.0): ONE per module instance, built in Init over this
        // module's own storage folder and shared by every brain the session builds, both auditions and the card's Validate
        // and Update CLI, so one CLI call at a time holds for the whole module (the runner's gate).
        private CodingAgentCli _cli;

        /// <summary>Test seam: the runner Init uses instead of building its own, set before Init (one over a fake CLI).
        /// Null in the shipped module. Same shape as BrainFactoryForDiagnostics.</summary>
        internal CodingAgentCli CliForDiagnostics;

        /// <summary>The runner Init built or was handed, for the self-test.</summary>
        internal CodingAgentCli CliRunnerForDiagnostics { get { return _cli; } }

        /// <summary>Test seam: the folder Init's OCR scratch sweep looks in (N-audit-1106-126), set before Init, so the
        /// self-test plants its images in a folder of its own. Null in the shipped module, which sweeps %TEMP%, where
        /// RunOcrAsync writes them. Same shape as CliForDiagnostics.</summary>
        internal string OcrScratchDirectoryForDiagnostics;

        // The sweep Init started, so the self-test can wait for it rather than sleep and hope.
        private Task<int> _ocrScratchSweep;

        /// <summary>The OCR scratch sweep Init started, for the self-test; null before Init.</summary>
        internal Task<int> OcrScratchSweepForDiagnostics { get { return _ocrScratchSweep; } }

        // "Brain runs on", the owner's approved four (mockup AB2, 2026-10-06), and the conditions the cards that only one
        // engine reads carry, as CardEnabledWhen on each card's first field since lane feature/layout-aibrain (host 1.4.0;
        // EnabledWhen's syntax, several values with '|'). The host compares the option TEXT on screen, so these are labels;
        // the two CLI labels are CodingAgents.ChoiceLabel's, and the self-test pins that they agree. Local and cloud are
        // two options, so the cloud dropdown no longer carries "(none)".
        internal const string BrainRunsOnLocal = "Local model";
        internal const string BrainRunsOnCloud = "Cloud provider";
        internal const string CliCardGroup = "Coding-agent CLI";
        /// <summary>Live for the local model and for a cloud provider, whose fallback is the local slot.</summary>
        internal const string OnLocalOrCloud = "brainRunsOn=" + BrainRunsOnLocal + "|" + BrainRunsOnCloud;
        internal const string OnCloud = "brainRunsOn=" + BrainRunsOnCloud;
        internal const string OnCliOnly = "brainRunsOn=Claude Code CLI|Codex CLI";
        /// <summary>The sign-in token row: Claude Code's alone, so live only while Claude Code is the CLI on screen.</summary>
        internal const string OnClaudeCliOnly = "brainRunsOn=Claude Code CLI";
        /// <summary>The Codex model and effort rows: live only while Codex is the CLI on screen (feature/cli-model-effort).</summary>
        internal const string OnCodexCliOnly = "brainRunsOn=Codex CLI";

        /// <summary>What Use vision leaves to OCR, engine by engine (AiBrain.AskAboutScreenAsync: the vision path sends the
        /// screenshot and runs no OCR; the poke passes allowVision=false), and what a blank OCR engine resolves to
        /// (ResolveTesseract, then RunOcrAsync's Windows fallback). Lane feature/cli-runner-aibrain (BACKLOG
        /// N-cli-model-effort-01): it said "any remark whose model cannot see images", and on the local and cloud slots no
        /// remark is read as text for that. With Use vision on and a model the backend reports blind, AiModelPolicy.ChooseModel
        /// (its listedButCannotSee branch) substitutes a model that can see on the local slot, or ends the turn saying none is
        /// available, and on a cloud primary ends it on "can't see images, and I don't switch models"; only a CLI turn for a
        /// Codex model whose catalog says it takes no images is read the screen as text (AiBrain.SendsScreenshot).</summary>
        internal const string OcrWhenLine =
            "Only for text: with Use vision on, the poke reaction and, on Codex CLI, a remark whose chosen model takes no images; with it off, every remark. " +
            "With Use vision on, the local model and a cloud provider never read the screen as text for a model that cannot see images: " +
            "the local model switches to one that can (or says it found none), and a cloud provider says the model can't see images. " +
            "Tesseract is optional: left blank, an installed one is used if found, and otherwise Windows' own OCR.";

        public ModuleInfo Info { get; } = new ModuleInfo
        {
            Id = "aibrain",
            Name = "AI Brain",
            Version = "1.8.2",   // 1.8.2: AI Brain works as before. This release republishes it after two misplaced code
                                 //        comments were attached to the methods they describe (the backlog marathon of
                                 //        2026-12-01).
                                 // 1.8.1: When local availability returns first, a cloud check can still be running.
                                 //        Once a newer cloud check has reported, an older result can no longer
                                 //        overwrite it and change where the next remark goes (F-A3). The settings
                                 //        file's cross-session lock releases the Windows identity it opens to read the
                                 //        current user (F-A15, in the shared ModuleKit) (the backlog marathon of
                                 //        2026-12-01).
                                 // 1.8.0: needs host 1.13.0. The Triggers card says whether the Ask hotkey registered
                                 //        and, when Windows refused it, why (IHotkeyRegistration, N-audit-1106-013).
                                 //        "Allow cloud data sharing" moves, under the same setting key, to the AI
                                 //        brain card, which no engine choice greys, and every refusal that needs it
                                 //        names that card (N-audit-1106-121).
                                 // 1.7.1: from the 2026-11-06 audit (BACKLOG N-audit-1106-009..012, -122..-126, -128, -129).
                                 //        Refresh local models and Refresh cloud models list against the provider,
                                 //        base URL, key and local endpoint on screen, applied or not. A switch to the
                                 //        custom provider keeps a base URL typed in the same Apply. A connection
                                 //        dropped after the response headers is retried and falls over to the local
                                 //        model like any other transport failure. The CLI card's Goes through row
                                 //        names everything a remark sends (both window titles, other apps' names, the
                                 //        window or the whole monitor). The Status card says the local fallback is off
                                 //        when its endpoint is not on this computer. The hotkey and the tray row find
                                 //        another companion seen on screen when the last one is gone. The drop's 30 s
                                 //        guard also runs from when an answer arrives. The "keep" warm-up loads the
                                 //        model the first remark will send, a substitute included. Screen images a
                                 //        timed-out Tesseract read left in %TEMP% are removed at each start, whatever
                                 //        the brain runs on. On the cloud with the local fallback, a remark goes
                                 //        straight to the local model while the cloud's last check got no answer. The
                                 //        Ollama auto-start listens on the local endpoint's own address and port. A
                                 //        cloud that answers its check with a redirect is still asked, so a base URL
                                 //        that redirects stays an error on each remark, not a silent local answer
                                 //        (N-bd-w3-aibrain-1-01). Test connection says a base URL that redirects
                                 //        answered with a redirect from its host and to check the URL, where it said
                                 //        the host was not reachable, and Refresh models names a redirect the same
                                 //        way (N-bd-w4-aibrain-1-01). Show me 5 examples and 5 about my screen name it
                                 //        the same way, where they said to start the provider (N-bd-w5-aibrain-1-01),
                                 //        with the local fallback on and no local model running too
                                 //        (N-bd-w7-aibrain-1-01). The Status card's last ask names such a redirect
                                 //        (http-301), where it said the engine was not reachable (N-bd-w7-aibrain-1-02).
                                 // 1.7.0: one Claude Code sign-in, shared with Remembrance (host 1.8.0's
                                 //        IHostCredentials, BACKLOG N-cli-token-02, the owner's decision of
                                 //        2026-10-29). The host keeps the token once, behind a grant the user gives on
                                 //        the consent screen or at the start question
                                 //        (ModulePermissions.ClaudeCodeSignIn, so MinHostVersion rises to 1.8.0). A
                                 //        valid token saved before moves into it on the first start, and the module's
                                 //        own copy is deleted once the shared save has succeeded; Remove token removes
                                 //        it for every allowed module. The "About Haiku" note shows only while Haiku is
                                 //        the chosen model (SettingField.VisibleWhen, host 1.8.0, BACKLOG
                                 //        N-coordinator-02). From the 2026-10-29 audit: when Apply refuses a sign-in
                                 //        token, the CLI card's Status row says why and never shows the token; Remove
                                 //        token no longer closes a shared sign-in that holds nothing, so Remembrance's
                                 //        old token still moves into it; the old token moves in the background, never
                                 //        while Settings opens or applies (N-audit-20261029-01, -02, -05). An API key
                                 //        Apply refuses says why on the Status row at the top of the pane, never the key
                                 //        (N-audit-runner-01).
                                 // 1.6.0: privacy and correctness in the shared CLI runner and the CLI card (campaign
                                 //        2026-10-26). Every Claude Code model call names --permission-mode default, so
                                 //        auto mode's classifier context (the module's work folder 13 more times, the
                                 //        home folder and the Windows user name) no longer goes with it, and every
                                 //        Codex model call turns Codex's own analytics off (-c
                                 //        analytics.enabled=false). A -c key Codex says it ignored fails the call
                                 //        closed and is said as ignored. New switch, off by default: "Keep my Claude
                                 //        Code settings out of companion calls" (--setting-sources ""). One CLI row per
                                 //        CLI, following the radio, filled in when its details read lands; an "About
                                 //        Haiku" row warns that Haiku may repeat names it reads on the screen (14 of
                                 //        112 remarks in a 2026-10-27 test). A CLI turn's persona carries a stronger
                                 //        no-names rule (the same test: names read off the screen fell from 6 to 0 of
                                 //        112 remarks on opus/medium). The pane reloads its Info rows after a remark,
                                 //        an audition and a Validate. Remove token greys with the token row while Codex
                                 //        CLI is chosen (host 1.7.0's PaneAction.EnabledWhen, so MinHostVersion rises
                                 //        from 1.5.0 to 1.7.0). Smaller: a stopped call logs no-exit; a Validate across
                                 //        an Apply of another choice records no tick; Codex's real effort refusal is
                                 //        read as one; a model at capacity has its own answer; Remove token retries a
                                 //        held file; a plain Codex failure drops Codex's leading WARNING lines; a
                                 //        managed MCP refusal has its own sentence; the OCR row says what each engine
                                 //        does; no cloud provider is stored that nobody chose; the recovery warning
                                 //        names the delete failure's type.
                                 // 1.5.6: what Codex itself adds to a call, apart from the user's own
                                 //        ~/.codex/AGENTS.md, names no folder or profile path, on Codex 0.160.1, and a
                                 //        Codex that refuses one of its settings says so in one sentence
                                 //        (lane feature/codex-config-refusal; BACKLOG N-codex-revert-levers-01 and
                                 //        -02). The screenshot: Codex labels every -i image with its path as given,
                                 //        <image name=[Image #1] path="...">, and no setting removes the label, so on
                                 //        an installed copy every screenshot question named the module's folder under
                                 //        %LOCALAPPDATA%, the Windows account with it. A Codex call that carries a
                                 //        screenshot now starts in its own call folder with -i screen.png (the owner:
                                 //        "Shorten it"), and is not started when the image is not there, because Codex
                                 //        answers such a call without the picture and exits 0. The skills section:
                                 //        every Codex call, text or screenshot, sent a skill-roots table naming folders
                                 //        under the user's profile; -c skills.include_instructions=false now turns it
                                 //        off on every model call (the owner: "Turn it off"), a privacy control, not
                                 //        one of 1.5.4's removed token levers. Measured offline on Codex 0.160.1, no
                                 //        model call: the image is byte for byte the same and, the user's own AGENTS.md
                                 //        aside, nothing Codex adds to the request holds a folder or profile path. What
                                 //        the user's own ask sends still
                                 //        can (the front window's title, the title of the window the companion stands
                                 //        on, the OCR text or the screenshot itself, engine/AiBrain.cs
                                 //        DescribeScreenContext), and a Codex that renamed the skills
                                 //        key would send the section again with nothing failing (BACKLOG
                                 //        N-codex-config-refusal-04). The refusal (the owner: "for the clearer message,
                                 //        yes lets tackle that"): an unknown --disable name, one of the call's flags
                                 //        Codex no longer takes, a value it will not take for one of them, or one of
                                 //        its -c keys given a value Codex will not take failed every remark, audition
                                 //        and Validate as "Codex failed" followed by Codex's own words. Now the answer
                                 //        names the setting as Codex wrote it and what to do: from a Codex newer than
                                 //        0.160.1, the one this AI Brain was made for, an update from the Modules pane
                                 //        or another engine under Brain runs on meanwhile; from an older one, Update
                                 //        CLI. Codex's words follow in brackets, only the line or lines the refusal was
                                 //        read from (no warning Codex wrote before them, nor clap's tip and usage), and
                                 //        the CLI card's Status row and the Status card's last ask name the setting and
                                 //        what to do. Each kind counts only at the start of a line and only for a
                                 //        setting the call passed: "Error: Unknown feature flag: <name>", clap's
                                 //        "error: unexpected argument '<flag>' found" and, for a flag whose value is
                                 //        the module's own (-s, --disable), "error: invalid value '<value>' for '<flag>
                                 //        ...'" (exit 2), and a config-load error ("Error loading config.toml: ") whose
                                 //        next line names a key the call set, "in `<key>`", whose config.toml-file form
                                 //        reads byte for byte the same; a table Codex names, and a refused value of the
                                 //        model or the screenshot's file, stay plain failures. No retry and no setting
                                 //        dropped: ten of the
                                 //        twelve --disable switches are safety or privacy controls that fail closed by
                                 //        the owner's decision. Remembrance 2.3.6 carries the same runner.
                                 // 1.5.5: each Codex feature switch is sent in the form its purpose needs (lane
                                 //        feature/codex-feature-switches, an owner decision). A switch that must fail
                                 //        closed stays --disable, twelve of them: ten safety or privacy switches, and
                                 //        image_generation and worktrees as 1.5.2 sent them. Codex 0.160.1 answers an
                                 //        unknown --disable name with exit 1 before any request, so on that version's
                                 //        behaviour a rename stops the call rather than quietly turning the feature
                                 //        back on. Among the twelve is view_image again, Codex's tool that reads an
                                 //        image file from disk, back since 1.5.4 and off again as a privacy control:
                                 //        "If a Codex update renames it, calls fail rather than quietly turning it back
                                 //        on, the same trade the other safety switches already make." The five that
                                 //        only cut tokens, multi_agent, skill_search, tool_suggest, goals and
                                 //        mentions_v2, go as -c features.<name>=false, which Codex 0.160.1 ignores when
                                 //        it does not know the name (measured offline), so on that version's behaviour
                                 //        a rename costs tokens instead of failing every remark, audition and Validate
                                 //        (the owner: "Interesting, lets then change to "Ignore-if-unknown form" then,
                                 //        thank you"); a later Codex could tighten this, as 0.160.1 already refuses a
                                 //        bad key inside the agents.* and tools.* tables. Measured offline on Codex
                                 //        0.160.1, no model call: all five still read off, and on all eight listed
                                 //        models the request differs from 1.5.4's only by the image-file tool, 174
                                 //        tokens fewer offline on the seven code-mode models and 108 on gpt-5.5; a
                                 //        Validate measured 10,383 input tokens through the runner and 10,384 in the
                                 //        app against 10,529 / 10,530, as predicted, and a screenshot question still
                                 //        answered. Remembrance 2.3.5 carries the same runner.
                                 // 1.5.4: a Codex call is back to 1.5.2's command line (lane feature/codex-revert-levers,
                                 //        an owner decision). 1.5.3's seven agent-scaffolding levers saved 5,154 input
                                 //        tokens a call on gpt-6.1-sol, and four of them were settings a later Codex could
                                 //        refuse: offline on Codex 0.160.1 an unknown --disable feature exits 1, and so does
                                 //        a bad key inside the agents.* or tools.* tables, which would fail every remark,
                                 //        audition and Validate (two of the other three are top-level keys 0.160.1 ignores
                                 //        when unknown; skills.* was not measured). The owner's rule: "if we are doing
                                 //        things to cut down on tokens, that may later cause it to fail, i would rather
                                 //        just use more tokens".
                                 //        The shared runner passes none of the seven again, and web search is Codex's
                                 //        default again (cached), as in 1.5.2, whose arguments measured 10,529 input
                                 //        tokens on a Validate. Everything 1.5.2 sent stays: the sixteen --disable
                                 //        features, the read-only sandbox, the user's config and rules left out, the zero
                                 //        project_doc_max_bytes and the two preambles off. Remembrance 2.3.4 carries the
                                 //        same runner.
                                 // 1.5.3: a Codex call carries none of Codex's agent scaffolding (lane feature/codex-levers,
                                 //        a cost fix; BACKLOG N-codex-overhead-01). On the automatic pick, gpt-6.1-sol, the
                                 //        one model measured, every Codex model call, remarks, auditions and Validate, sent
                                 //        about 5,100 input tokens of tools and instructions the companion never uses:
                                 //        sub-agents (the shipped --disable multi_agent is never consulted on gpt-6.1-sol,
                                 //        which takes that setting from its own catalog entry), the skills list, the
                                 //        ask-the-user tool, collaboration mode, the image and sleep tools and web search.
                                 //        The shared runner now passes seven levers after the --disable list, on every
                                 //        Codex model call and on none of the probes. The coordinator's live measurement
                                 //        (2026-10-12, Codex 0.160.1) took a Validate from 10,529 input tokens to 5,375
                                 //        with the answer still right, web search alone 2,456 of it, and a screenshot
                                 //        question with the six others still read its image. None is a top-level
                                 //        requirements.toml key, but an organisation's [features] table can pin the image
                                 //        and sleep tools and its allowed_web_search_modes governs web search; what Codex
                                 //        0.160.1 does when such a pin conflicts with a lever was not measured, and it may
                                 //        refuse the configuration (BACKLOG N-codex-levers-01). The user's own
                                 //        ~/.codex/AGENTS.md still goes, as PRIVACY.md says. Remembrance 2.3.3 carries the
                                 //        same runner.
                                 // 1.5.2: a Codex call reads no project AGENTS.md (lane feature/codex-project-docs, a
                                 //        privacy fix; BACKLOG N-cli-home-files-05). Codex sends every AGENTS.md from the
                                 //        nearest folder holding a .git down to its working folder, so wherever a .git sat
                                 //        above the installed module's folder, every AGENTS.md from there down went with
                                 //        every remark, %USERPROFILE%\AGENTS.md among them on a profile kept in Git: the
                                 //        coordinator's live check (2026-10-11, Codex 0.160.1) saw a canary there read and
                                 //        obeyed, +115 input tokens. The shared runner now passes -c
                                 //        project_doc_max_bytes=0 on every Codex model call, remarks, auditions and
                                 //        Validate, and on none of the probes; in the same check it removed exactly the
                                 //        canary. Codex's own ~/.codex/AGENTS.md still goes, as PRIVACY.md says. A
                                 //        managed_config.toml outranks the flag on macOS and Linux only: Codex
                                 //        0.160.1 ignores that file on Windows, the MDM layer is macOS-only, and
                                 //        requirements.toml, what enforces on Windows, has no field for this key
                                 //        (the binary's strings, not measured), so nothing an organisation deploys
                                 //        here outranks it. Remembrance 2.3.2 carries the same runner.
                                 // 1.5.1: a Claude Code call leaves the user's own setup out (lane feature/cli-home-files, a
                                 //        privacy and cost fix). An installed module runs Claude Code in a folder under
                                 //        %LOCALAPPDATA%, and Claude Code reads every CLAUDE.md up to the drive root, so the
                                 //        user's own %USERPROFILE%\CLAUDE.md, and AGENTS.md through its built-in agents-md,
                                 //        went with every remark: about 4,100 extra input tokens a call on the maintainer's
                                 //        machine (measured 2026-10-10; 919 tokens with the fix). The shared runner's
                                 //        --settings now excludes every CLAUDE.md, CLAUDE.local.md and AGENTS.md around
                                 //        the call's folder, turns the user's hooks off (a hook planted in the folder's own
                                 //        settings was handed the prompt and the answer, and its output reached the
                                 //        model) and stops the claude.ai connector fetch. None of an organisation's
                                 //        controls is switched off: managed settings, managed instructions and managed
                                 //        hooks still apply. A hook's events in the stream are never taken as the answer,
                                 //        quoted or logged. Goes through Claude Code says so in one added sentence.
                                 //        Remembrance 2.3.1 carries the same runner.
                                 // 1.5.0: a model and an effort for each coding-agent CLI (the owner, 2026-10-09: cheap
                                 //        calls on a small model, heavy ones on a large one). Until now every Claude Code
                                 //        call ran on whatever the user's own setup resolved, which on the owner's machine
                                 //        was Opus at xhigh: one identical one-word call cost $0.0407 there against
                                 //        $0.0011 on Haiku (Claude Code's own list-price estimate, measured that day). The
                                 //        shared runner (shared/CodingAgentCli) now gives Claude Code --model with an alias
                                 //        (haiku, sonnet or opus, never a full id: the user's two organisations serve
                                 //        different catalogs) and --effort on every call, and Codex the chosen slug and
                                 //        effort in place of its automatic pick and its fixed low; turns the advisor tool
                                 //        and the title request off on each Claude Code call and takes off
                                 //        CLAUDE_CODE_EFFORT_LEVEL, which outranks --effort; refuses any other value before
                                 //        anything starts; reads the model that ANSWERED from the stream (asked for haiku
                                 //        and answered on another is said, and is not an error); calls Claude Code's
                                 //        wrong-model and organisation-restriction words a refused model; leaves the
                                 //        automatic pick alone when a model the user chose is refused; and keeps Codex's
                                 //        own list of models beside the pick, for the card. Remembrance 2.3.0 carries the
                                 //        same runner. The pane half: the Coding-agent CLI card gains "Claude Code model"
                                 //        and "Claude Code effort", live only on Claude Code, and "Codex model" and "Codex
                                 //        effort", live only on Codex (Haiku, Sonnet, Opus or Claude Code's default; Low,
                                 //        Medium or High; Automatic or the models Codex's own catalog lists, by name, read
                                 //        from the runner's cache so a pane open starts no Codex). No xhigh or max: every
                                 //        call here is bounded. An existing install moves to the defaults, one named
                                 //        constant each in AiSettings (Claude Code on opus at medium effort, Codex on
                                 //        Automatic at low, both chosen by a measured eval of 2026-10-09), and a value
                                 //        this version does not offer is kept, shown, and refused by the runner rather
                                 //        than replaced. Every remark, both auditions and Validate run on the card's
                                 //        choice; Validate tests the model and effort on screen before Apply and names the
                                 //        one that answered; the CLI row and the Status card name the model and effort and
                                 //        what last answered, where the CLI row said "its default model". With Use vision
                                 //        on, a chosen Codex model whose catalog says it takes no images is read the screen
                                 //        as text, before the capture. The review of the same day: each Claude Code call's
                                 //        --settings sets the effort and both levers in its env block, because a user's
                                 //        own settings.json env block outranked the child's environment (confirmed live the
                                 //        same evening: a plant in the child's own .claude settings files raised the old
                                 //        build to xhigh with the Opus advisor, and this one stayed at medium with none);
                                 //        a Codex effort the chosen model's catalog entry does
                                 //        not list is refused before the call, naming both; the checks know every model
                                 //        Codex's catalog holds, a hidden one included, under the installed binary's
                                 //        fingerprint; a stream that names no model is never said as if the alias asked for
                                 //        had answered; what a CLI or its catalog says, and a saved model or effort, are
                                 //        shown without control or bidi characters, and a saved value over 96 characters
                                 //        is refused rather than cut into an allowed word; nothing a sign-in change made
                                 //        stale is recorded; the Status card says what the CLI row says of what last
                                 //        answered, Claude Code's fallback included, and what that call asked for when it
                                 //        was not the choice saved; a refusal of the module's own default says it is the
                                 //        default; Goes through it names the OCR path for a chosen Codex model that takes
                                 //        no images; and the persona audition's header names the CLI, model and effort.
                                 //        The first on-screen walk (round 2): the model labels are the plain names, Haiku,
                                 //        Sonnet and Opus, and a Codex model its catalog's name with no note, while a value
                                 //        handed back under the first build's labels still maps; what last answered is a
                                 //        remark's or an audition's, never a Validate's; the card's Status row is the most
                                 //        recent Validate of either CLI and names it; "signed in as" and "Goes through" are
                                 //        one row per CLI, the pair for the CLI on screen live, and a Validate reads the
                                 //        sign-in of the CLI it tested; the audition starts no probe of the CLI; an
                                 //        automatic pick no user could type is held to its catalog entry's efforts; and the
                                 //        card reads its details again when a sign-in change dropped a read in flight.
                                 //        The review of round 2 and the second on-screen walk (round 3): an update drops the
                                 //        card's details, so a Validate after it names the new version; a Validate on a CLI
                                 //        that is not installed says so in its signed-in row, and a row nothing has read says
                                 //        which CLI to choose before Validate; a details read the caller stops keeps nothing;
                                 //        an Apply that saves another model or effort for a CLI forgets that CLI's Validate
                                 //        tick; the automatic pick is said one way in every row, "automatic pick (gpt-6.1-sol)
                                 //        at low effort"; the Status card describes one call, its last remark, with the model
                                 //        that remark ran on (what last answered is the CLI row's to say); and the CLI row on
                                 //        the local slot says "No CLI in use", without "yet".
                                 // 1.4.0: a fullscreen app stands AI Brain down only where it matters (the owner,
                                 //        2026-10-07: Ctrl+Alt+P did nothing on Claude Code while a game ran on ANOTHER
                                 //        monitor, and AgentFlow kept talking; "if it's on a monitor that does NOT have a
                                 //        fullscreen app it is not suppressed, if it's on a fullscreen in-use monitor it
                                 //        auto-suppresses"). Two questions where there was one. Can the user see the
                                 //        companion? Asked of the host per companion (ICompanionStandDown, host 1.5.0):
                                 //        a companion that moved to a free monitor answers, on every engine, and one that
                                 //        hides with nowhere to go does not, since the host would hold its line until the
                                 //        game ends. Does the local model need the graphics card a game is using? Only on
                                 //        the local slot, which is what the stand-down switch now governs, beside
                                 //        Remembrance's in the Local server card: there it still releases the model and
                                 //        declines, the hotkey now SAYS why to a companion in view, and a cloud slot's
                                 //        fallback to the local model is held back while the game runs. Claude Code,
                                 //        Codex and a cloud provider load nothing on this machine and go ahead.
                                 // 1.3.3: Validate keeps a typed sign-in token that answers (the owner, 2026-10-07: "apply
                                 //        did not become clickable after validate was pressed"). Validate rebuilds the pane,
                                 //        the host's rebuild empties a secret's box, and an Apply then had nothing to save,
                                 //        so 1.3.2's "press Apply to keep it" could not be followed. A token that does not
                                 //        answer is not saved. In shared/CodingAgentCli; Remembrance 2.1.3 carries it too.
                                 // 1.3.2: "What it sees" says Tesseract is optional (owner, 2026-10-07): the OCR engine's
                                 //        blank box says "(optional)" where it said "(auto-detect)", and a new row says when
                                 //        OCR reads the screen at all (with Use vision on, only the poke reaction and a remark
                                 //        whose model cannot see) and that Windows' own OCR stands in without Tesseract.
                                 //        That part is wording: nothing reads the screen differently. And the shared CLI runner's
                                 //        token fixes (the owner's Update CLI failed on 2026-10-07 with a web address
                                 //        saved as the token): Update CLI and the version check no longer carry the
                                 //        token, the token box refuses a web address and any character no token holds,
                                 //        a saved value that is not a token is said as that and never sent, and
                                 //        Validate's tick on a typed token says it is not saved yet.
                                 // 1.3.1: finds Claude Code and Codex where 1.3.0 said "not installed" (the owner's other
                                 //        workstation, 2026-10-07): a WinGet install (its package folder, which WinGet
                                 //        reaches through a link the trust rules refuse, or puts on a PATH a host started
                                 //        earlier never saw), the PATH saved since the app started, and the Claude Code
                                 //        inside VS Code's extension; Update CLI leaves WinGet's and VS Code's copies to
                                 //        them and says how. The CLI card gains an optional Claude sign-in token (owner
                                 //        request, same day): a `claude setup-token` token this module's Claude Code calls
                                 //        run on instead of Claude Code's own sign-in, handed to those children alone,
                                 //        sealed with DPAPI in the runner's folder, tested by Validate before Apply, and
                                 //        deleted by Remove token. All of it in shared/CodingAgentCli, so Remembrance
                                 //        2.1.1 carries the same.
                                 // 1.3.0: can run on a coding-agent CLI instead of a model server (owner decision,
                                 //        2026-10-06). "Brain runs on" chooses "Local model", "Cloud provider", "Claude
                                 //        Code CLI" or "Codex CLI"; a settings file written before this has no CLI key
                                 //        and reads its old slot, and the cloud dropdown's "(none)" left the list (the
                                 //        radio says whether the cloud is used; the provider is remembered while it is
                                 //        not). With a CLI chosen EVERY call goes through it: the drop, the poke, the
                                 //        hotkey, the tray row and both auditions, text and vision alike, with the persona
                                 //        as the CLI's short system prompt (Claude Code) or instructions file (Codex), and
                                 //        choosing it is the consent. Claude Code runs on its default model; Codex on the
                                 //        model its own `codex debug models` lists first (the lowest priority among the
                                 //        listed ones, image-capable for a vision turn), picked once per installed CLI
                                 //        version. Nothing loads into Ollama on that path, so Remembrance's busy flag stands
                                 //        nothing down there. The pane is the owner's approved mockup (AB2), built on host
                                 //        1.4.0's settings primitives, so MinHostVersion rises to 1.4.0: a full-width Status
                                 //        card first (on or off, what it runs on, vision, the last remark), the AI brain and
                                 //        Coding-agent CLI cards pinned, then Persona, Triggers (the Ask hotkey and the
                                 //        fullscreen stand-down, which a CLI still reads), "What it sees" (Use vision beside
                                 //        the OCR engine, now a path field whose own Browse replaces "Choose OCR engine…"),
                                 //        and the three engine cards, Fallback folded into Cloud provider. A card whose
                                 //        engine is not chosen greys WHOLE, its buttons with it, and says why under its
                                 //        title (CardEnabledWhen), and so does the CLI card off a CLI; Local provider has
                                 //        a Test connection of its own, the local slot's, since the one in Cloud provider
                                 //        greys on the local model. The CLI card names the CLI, its version and
                                 //        model, the account it is signed into, the last Validate and what goes through it;
                                 //        Validate makes one tiny call and names what is wrong in plain words; Update CLI
                                 //        runs the CLI's own update, refuses while a call runs, and then removes the npm
                                 //        staging folder an update leaves beside a package it could not delete. The buttons
                                 //        that serve one engine also refuse in words on another. No call leaves a session
                                 //        behind (--no-session-persistence, --ephemeral). The runner is shared with
                                 //        Remembrance (shared/CodingAgentCli). Lane feature/cli-backend, and the layout lane
                                 //        feature/layout-aibrain; their decisions are under those headings in
                                 //        docs/DESIGN-REGISTER.md.
                                 // 1.2.0: stands down while Remembrance runs a local model, so a remark cannot
                                 //        evict the model of a transcription or a summary in progress (owner
                                 //        request, 2026-10-02). Remembrance publishes `remembrance.busy` on the
                                 //        host's shared context; AI Brain reads it at each decision with
                                 //        ReadContext, never through a subscription, and makes it a second,
                                 //        release-free reason beside the fullscreen guard, which is unchanged.
                                 //        While the flag is set and fresh (`at` within 8 hours) and the new
                                 //        switch "Stand down while Remembrance is transcribing or summarizing" is
                                 //        on, the drop and the poke decline on the local slot so Fortunes
                                 //        speaks, the hotkey and the tray row are declined with one short
                                 //        spoken line (the companion stays on screen, so silence would read as
                                 //        broken) and a log line under a category of their own, the Status row
                                 //        names the phase, the auditions
                                 //        and a local Test connection answer that Remembrance is using the local
                                 //        model, and an Apply warms nothing and evicts nothing. Nothing is
                                 //        released for this reason, and while it holds a fullscreen app's
                                 //        release waits too, because AI Brain's model can be the very model
                                 //        Remembrance is using. A cloud slot's requests go ahead; only its
                                 //        fallback to the local slot waits. A malformed or stale value fails
                                 //        open and is logged once. Lane feature/aibrain-standdown; its decisions
                                 //        are under that heading in docs/DESIGN-REGISTER.md.
                                 // 1.1.14: the 2026-09-29 audit campaign, lane fix/aibrain. Vision, when on,
                                 //         applies to every remark including the unprompted drop (owner
                                 //         decision, BUG-010): the code stood, the label and comments changed,
                                 //         and the module self-test pins the drop's routing. The hotkey and
                                 //         the tray row honour the fullscreen stand-down. LaunchProcess is
                                 //         declared. The settings store reads a BOM'd or UTF-16 file, keeps a
                                 //         rejected primary as ai-settings.corrupt-*.json, says in the log
                                 //         when it could not load, restores an empty endpoint or hotkey, and
                                 //         has no %TEMP% fallback root. A cloud slot needs a model before the
                                 //         brain builds; the cloud+local composite can be enumerated, so a bad
                                 //         cloud id is re-validated (BUG-002); a vision model the marker list
                                 //         does not know is used, not refused; an answered 401 is reachable
                                 //         and described as a rejected key, and the log files answered
                                 //         statuses as http-<n>; model listings read under their own 8 MiB
                                 //         cap; the failure line names the model sent and the host built
                                 //         against; a substitution is announced before any capture. The
                                 //         reachability probes are bounded by their own 10 s deadline and
                                 //         the composite runs both legs at once; the warm-up carries the
                                 //         residency's keep_alive; an Apply that leaves the backend as it
                                 //         was keeps the model resident; the timed-out dispose releases the
                                 //         model before disposing the backend; a reply that completed is
                                 //         never discarded to a deadline that fired during the read; the
                                 //         audition holds its model between samples and warms nothing; a
                                 //         fallover picks the local model by whether the request carries an
                                 //         image. The brain factory reads a private copy of the settings
                                 //         taken on the UI thread, and a factory that throws is logged; the
                                 //         inventory is taken when the backend is first seen up and again
                                 //         when it comes back, and the pane's Refresh reaches the live
                                 //         brain; the OCR engine resolves once per brain and the PATH walk
                                 //         throws nothing; Windows OCR is fed the capture's pixels, not a
                                 //         PNG round trip; the audition guard is interlocked. Lane
                                 //         fix/deadcode (same version, zip not yet republished): the seven
                                 //         Fortunes-era settings fields, the local provider presets and the
                                 //         "ollama" branches behind them, the legacy-root read that could
                                 //         never run, the second downscale and the OCR display name nothing
                                 //         showed are gone; an unknown provider id changes nothing; the
                                 //         audition pane shows each sample's latency; a live-vision audition
                                 //         carries one instruction; the probe names a throwing group and
                                 //         survives a renamed reflected field. Every item is
                                 //         dispositioned in BACKLOG.md; decisions under `#### fix/aibrain`
                                 //         and `#### fix/deadcode` in docs/DESIGN-REGISTER.md.
                                 //         Round 2 (2026-09-30, the early regression review): UseVision joined
                                 //         the backend fingerprint; model listings run under their own 30 s
                                 //         bound and an empty re-list keeps the previous inventory; "Test
                                 //         OCR" and "Choose OCR engine" reset the LIVE brain's Tesseract
                                 //         cache; the substitution loop excludes a reported-blind model as
                                 //         the gate does; a cloud primary never substitutes a missing model
                                 //         (R-011, R-014, R-015, R-020, R-022).
                                 //         Phase 8 burn-down (2026-09-30, lane burn/aibrain, same version): the
                                 //         audition, Test OCR and Test connection read the pane's PENDING values
                                 //         through PaneAction.InvokeWithPendingAsync, a member host 1.2.5 added,
                                 //         so MinHostVersion is RAISED from 1.1.0 to 1.2.5 in this version (the
                                 //         publish round must carry it into the catalog entry); a typed
                                 //         key that cannot be stored refuses the save and says why; the pane shows
                                 //         whether the brain started and the tray row hides while it has not; a save refused for its key
                                 //         leaves the live settings untouched (N-burn-aibrain-02, 2026-10-01);
                                 //         every explicit-ask refusal is logged; a model refresh names an answered
                                 //         401; the audition applies the cloud no-substitution rule, evicts within
                                 //         2 s and cuts samples at code points; the release names the substitute a
                                 //         turn sent and the local model the composite warmed by PATH; the composite
                                 //         cannot enumerate while its primary is down and an unknown inventory is
                                 //         re-listed; the session owns the backend fingerprint; a chosen OCR path
                                 //         survives a walk in flight; a held settings file is not corruption, the
                                 //         load warning names the backup's fate and a failed default write, a save
                                 //         over a missing file keeps unknown keys, the residency token is clamped
                                 //         and the active-slot snapshot cannot be saved; the probe has no SKIP line
                                 //         and guards every check (RA-054 to RA-087, R-012, R-013, R-016 to R-019,
                                 //         R-021, R-023).
                                 // 1.1.13: the emotion reaction reached 18/54, 35/54, 8/54, 8/54 and
                                 //         8/54 companions. "thinking" fires on EVERY ask, so on 46 of
                                 //         54 it silently did nothing -- the eSheep-era names it used
                                 //         are absent from the 32 converted shimeji. Original names
                                 //         kept FIRST, so nothing that worked changes; the tail is a
                                 //         fallback. Now 42/42/39/40/43. Also dropped a write-only
                                 //         _generation field.  // 1.1.12: exposes SelfTest on the module class, so --module-selftest runs
                                 //         AiEngineProbe through the convention the gate and CI use.
                                 // 1.1.11: the options pane no longer freezes for 2s when Ollama is not
                                 //         running. The VRAM line was a synchronous network call on the UI
                                 //         thread; a REFUSED localhost connection burns the full 2s deadline
                                 //         rather than failing fast, so that was the common case, not the
                                 //         worst one. It is served from cache and refreshed behind now.
                                 // 1.1.10: settings saves from the UI are bounded at 1.5s instead of the 10s
                                 //         cross-session budget, so a hung second instance can no longer freeze
                                 //         the settings window; and the tray AI toggle now says when a save
                                 //         failed instead of silently reverting on the next launch.
                                 // 1.1.9: the local and cloud "Refresh models" actions raced. Both resume on a
                                 //        pool thread and rebuilt the shared model lists and label map with no
                                 //        synchronisation, and a pane open read the same three from the UI
                                 //        thread. All three are guarded now.   // 1.1.8: the fullscreen release now unloads the model it actually loaded. The local
                                 //        leg of the fallback ignored its argument and always passed the TEXT model,
                                 //        so after a cloud-primary fallback had loaded local llava:13b (~8 GB) the
                                 //        vision model kept its VRAM for the whole game.
                                 // 1.1.7: dead code out, no behaviour change. DisposeWithin was byte-for-byte
                                 //        DisposeForDiagnostics with no callers, and CredentialIdentity had none
                                 //        either while decrypting the API key on every call.
                                 // 1.1.6: "Test connection" reports whether it got an ANSWER; a saved vision
                                 //        model the filter rejects is still offered; and the drop and poke
                                 //        responders no longer claim a turn they declined.
                                 // 1.1.4: the persona audition can run against the REAL screen ("5 about
                                 //        my screen"), which is the more honest test. Needed a real
                                 //        anti-repetition mechanism first: the prompt's "do not repeat
                                 //        anything you have said recently" was INERT, because each
                                 //        sample is an independent single-turn request and nothing told
                                 //        the model what it had already said. Five asks about one
                                 //        unchanging screen came back near-identical; now each prompt
                                 //        carries the previous remarks, bounded to the last four.
                                 // 1.1.3: a failed AI turn now says WHICH failure it was (backend
                                 //        availability transitions, request latency/attempts/parse
                                 //        outcome, and the OCR engine plus every silent `return ""` in
                                 //        the tesseract path), and the Persona card gained "Show me 5
                                 //        examples" -- five remarks across five canned scenes, so a
                                 //        disposition is judged by its voice. Reports the model that
                                 //        answered, because ChooseModel substitutes silently.
                                 // 1.1.2: republished so the bundled ModuleKit.dll no longer carries the
                                 //        maintainer's absolute build path (Contracts + ModuleKit moved to
                                 //        DebugType=embedded). NO functional change here; the bump exists
                                 //        because the catalog offers an update by VERSION, so without it the
                                 //        cleaned payload would only ever reach new installs.
                                 // 1.1.1: the shipped TextModel default was llama3.1:8b, a model that was
                                 //        never in the measured comparison and that the Readme tables do
                                 //        not mention, so a fresh install pointed its text model at
                                 //        something the user very likely did not have. Now gemma3:4b,
                                 //        matching VisionModel so one download serves both jobs and the
                                 //        backend can keep a single model resident. The value was
                                 //        duplicated across five sites; all are now in step.
                                 // 1.1.0: NEW: screen reactions capture the FOREGROUND WINDOW rather than the
                                 //        whole monitor, and the prompt names what else is open. Needs host
                                 //        1.1.0 for ScreenContext.ForegroundWindowBounds / .Windows.
                                 // 1.0.0: rebased with the host for the Desktop AI Companion rename. Not a
                                 //        rollback -- the previous line below is the higher number, and
                                 //        every module restarts its numbering here alongside the app.
                                 // 1.4.0: NEW: "Stand down while a fullscreen app is running" -- releases the
                                 //        model and lets free fortunes speak instead, so a local model cannot
                                 //        claim VRAM beside a game that already owns it. Releases on the
                                 //        TRANSITION (host FullscreenChanged), because a model loaded before
                                 //        the game started is not helped by merely declining to load. Needs
                                 //        host 1.9.9 for the fullscreen predicate + event.
                                 // 1.3.0: NEW: "Model residency" -- one choice for how long a local model may
                                 //        hold VRAM, defaulting to unloading after each remark. Replaces
                                 //        "Preload model on launch", which could contradict a short eject
                                 //        window (it pinned keep_alive to 10m) and needed a paragraph of
                                 //        explanation; one setting cannot disagree with itself. The pane now
                                 //        reads GET /api/ps and reports what is ACTUALLY resident -- model,
                                 //        GB, seconds to eviction -- instead of printing a documented default
                                 //        that OLLAMA_KEEP_ALIVE can override on the user's own machine.
                                 // 1.2.3: unprompted commentary now rides the HOST's global "Randomly drop a
                                 //        fortune / insight" schedule. The module's own idle timer and its
                                 //        three settings (Idle commentary / min / max) are gone: two
                                 //        schedules were driving the same model into the same bubble with no
                                 //        shared cooldown. The Ask hotkey is unchanged.
                                 // 1.2.2: payload refresh only, no behaviour change -- the bundled ModuleKit
                                 //        was 4 commits stale. See the note on Fortunes 1.2.4.
                                 // 1.2.1: the tray icon is the blue brain glyph, not the retired red-X
                                 //        disable-ai.png. 0f3def7 changed the source but never republished the
                                 //        payload, so every download still carried the old icon -- and because
                                 //        the version did not move, no update was ever offered. This bump is
                                 //        what actually ships that change.
                                 // 1.2.0: the question, the thinking cue and the answer all belong to ONE pet
                                 //        (and an answer whose pet has gone is dropped, not handed to another)
                                 // 1.1.2: helpers come from DesktopAICompanion.ModuleKit instead of local copies
                                 // 1.1.1: OCR output is decoded as UTF-8 (was the ANSI codepage -> "asÂ®")
                                 // 1.1.0: reads the screen with Windows' built-in OCR when Tesseract is absent
            // 1.9.9 is the host that added IHost.IsFullscreenActive + FullscreenChanged, which the
            // stand-down-for-a-game guard needs. Declaring it means an older host refuses this module with a
            // legible reason instead of loading it and failing at a missing member. (1.5.0 added the pet-aware
            // responders and IsCompanionAlive, which this also uses.)
            // Raised to 1.1.0 because the screen-reaction path now reads
            // ScreenContext.ForegroundWindowBounds and .Windows, both introduced by that host. This is the
            // first module to raise its floor since the 1.0.0 rebase flattened every one of them, so it is
            // also the first to exercise the sequencing rule: do NOT publish this to the catalog until host
            // 1.1.0 has shipped, or the catalog offers users a module their host correctly refuses.
            // Raised to 1.2.5 on 2026-09-30 (RA-055): the three pane actions set PaneAction.InvokeWithPendingAsync,
            // which host 1.2.5 introduced, and an older host would fail at the missing member while running Init.
            // The shipping host is 1.2.6, so the sequencing rule above is already satisfied.
            // Raised to 1.4.0 on 2026-10-07 (lane feature/layout-aibrain): the pane sets SettingField.CardEnabledWhen
            // on the four cards one engine reads, and declares the OCR engine as SettingKind.FilePath with
            // SettingField.FileExtensions and SettingField.EmptyHint, all members host 1.4.0 introduced; an older host
            // would fail at the missing setters while running Init. The sequencing rule applies again: the catalog
            // entry's minHostVersion moves to 1.4.0 with this publish, and not before host 1.4.0 ships.
            // Raised to 1.5.0 on 2026-10-07 (lane feature/fullscreen-per-monitor): the stand-down asks the host whether
            // the companion is in view through ICompanionStandDown, which host 1.5.0 introduced. Contracts is the host's
            // shared assembly, so on an older host the interface type itself is missing and the method naming it fails
            // to compile at its first call; the floor makes that host refuse the module with a legible reason instead.
            // Publish only after app 1.5.0 has shipped.
            // Raised to 1.13.0 on 2026-11-28 (backlog burn-down lane D, N-audit-1106-013): the Triggers card reads
            // IHotkeyRegistration, which host 1.13.0 introduced in Contracts; on an older host the interface type is
            // missing and the method naming it fails at its first call. Publish only after app 1.13.0 has shipped.
            MinHostVersion = "1.13.0",
            // LaunchProcess: this module starts `ollama serve` (engine\OllamaClient.TryStartServer) and runs
            // tesseract.exe as a child for OCR (engine\AiBrain.RunOcrAsync), and no flag had ever said so on
            // the consent screen (F226: the flag shipped in host 1.2.5 naming this module as a holder, and no
            // module declared it). A disclosure, not a gate, like every flag in the enum. Declaring an existing
            // flag needs no MinHostVersion raise.
            // ClaudeCodeSignIn (host 1.8.0, lane feature/host-abi-180, BACKLOG N-cli-token-02): the Claude Code sign-in token
            // is the one the host keeps for every module the user allows (IHostCredentials). Enforced, unlike the rest: the
            // host's store answers this module only while the user allows it, on its row in the Modules pane or by saying
            // yes to the update that adds the flag.
            Permissions = ModulePermissions.Speech | ModulePermissions.Animation |
                          ModulePermissions.ScreenContext | ModulePermissions.Network |
                          ModulePermissions.Hotkey | ModulePermissions.Storage |
                          ModulePermissions.LaunchProcess | ModulePermissions.ClaudeCodeSignIn,
        };

        public void Init(IHost host)
        {
            _host = host;
            _ui = SynchronizationContext.Current;   // the WinForms UI-thread context (host loads modules there)

            // Give the engine a way into the diagnostic log. Until this existed the whole of
            // modules/AiBrain had ONE IHost.Log call, in a module that fails by returning null on
            // purpose -- so every failure looked like "nothing to say" (BUG-002). Set before anything
            // else here so a fault during the rest of Init is itself recorded.
            AiBrain.LogSink = delegate(string line)
            {
                IHost h = _host;
                if (h == null) return;
                try { h.Log(Info.Id, line); } catch { }
            };

            try
            {
                IModuleStorage storage = host.GetStorage("aibrain");
                if (storage != null && !string.IsNullOrEmpty(storage.DataDirectory))
                {
                    AiPaths.SetRoot(storage.DataDirectory);
                    MigrateFromBaseIfNeeded(storage.DataDirectory);   // one-time, non-destructive
                }
                _settings = AiSettings.Load();
                // Said out loud. Load never throws, and until 2026-09-29 it also could not SAY anything: a
                // corrupt primary recovered from the backup, a lock that timed out and a host that gave no
                // storage all produced a settings object and nothing in the file SUPPORT.md asks for (F096,
                // F098, N-gates-02). One line, once, at the start of the module's life.
                if (!string.IsNullOrEmpty(_settings.LoadWarning))
                    try { host.Log(Info.Id, "settings: " + _settings.LoadWarning); } catch { }
            }
            catch { _settings = new AiSettings(); }

            // Full-screen OCR images a timed-out Tesseract run could not delete (N-audit-1106-126). RunOcrAsync sweeps them
            // before each Tesseract call, and only then, so once the brain read the screen another way (Windows OCR, a
            // vision model, a CLI) they stayed in %TEMP% for good. Swept once per start as well, whatever the engine and
            // whether the brain is on. On a pool thread: Init runs on the UI thread and %TEMP% can hold thousands of files.
            // The sweep's own one-hour floor keeps another instance's image in flight. Rejected: a sweep in Shutdown, which
            // a crash or a killed process never reaches, and whose hour floor would keep this session's last images anyway.
            string ocrScratch = OcrScratchDirectoryForDiagnostics ?? Path.GetTempPath();
            _ocrScratchSweep = Task.Run(delegate { return AiBrain.SweepStaleOcrScratch(ocrScratch); });

            // The coding-agent CLI runner over this module's own folder (lane feature/cli-backend). With no storage it
            // answers every call "no data folder" rather than running a CLI from anywhere else. Its log lines are outcome
            // words, exit codes, durations and model ids, never a prompt, an answer or an account.
            string cliScratch = null;
            try
            {
                IModuleStorage cliStorage = host.GetStorage("aibrain");
                if (cliStorage != null && !string.IsNullOrEmpty(cliStorage.DataDirectory))
                    cliScratch = Path.Combine(cliStorage.DataDirectory, "cli");
            }
            catch { cliScratch = null; }
            // The Claude Code sign-in token's store (host 1.8.0, BACKLOG N-cli-token-02): the host's shared one when it answers
            // IHostCredentials, which every host this module loads on does (MinHostVersion), else the runner's own file in
            // cliScratch, which a test double that answers none gets. Constructing the runner reads nothing: the first use
            // moves this module's old token into the shared store, after the host has published the module.
            IHostCredentials sharedSignIn = host as IHostCredentials;
            _cli = CliForDiagnostics ?? new CodingAgentCli(cliScratch, delegate(string line)
            {
                IHost h = _host;
                if (h == null) return;
                try { h.Log(Info.Id, line); } catch { }
            }, sharedSignIn, Info.Id);
            // A details read the CLI rows started behind the cache tells an open pane when it lands (lane
            // feature/cli-followups, BACKLOG N-remembrance-backlog-01): until then the saved CLI's row said "checking…
            // reopen this pane in a moment" and kept saying it while the pane stayed open. CodingAgentCli.DetailsRead says
            // why the reload this causes starts no read of its own.
            _cli.DetailsRead = delegate { NotifyPaneInfoChanged(); };
            // Another module changed the shared sign-in (host 1.8.0): the runner drops its Claude Code readings when the
            // revision is not one it holds already (its own save's is), and the open pane reads afresh. A hint only: the
            // runner also checks the revision before it serves a cached reading. Unsubscribed in Shutdown.
            if (sharedSignIn != null)
            {
                _sharedSignIn = sharedSignIn;
                _sharedSignInChanged = OnSharedSignInChanged;
                sharedSignIn.CredentialChanged += _sharedSignInChanged;
            }

            // Track the current pet for the screen-context anchor; harmless while the brain is off.
            host.CompanionSpawned += OnPetSeen;
            host.CompanionLanded += OnPetSeen;
            host.CompanionPoked += OnPetPoked;
            // Outrank Fortunes (priority 0) on the shared drop: when the brain is on, the drop is an AI
            // insight and this responder handles it; when off, it declines and Fortunes speaks instead.
            _dropResponder = host.RegisterCompanionDropResponder(10, OnDrop);
            // Same for the first poke of a session, except the user's "Trigger Speech" preference can
            // override this ordering entirely (or randomize it).
            _pokeResponder = host.RegisterCompanionPokeResponder(Info.Id, 10, OnPokeReaction);

            // A game STARTING is the only moment we can hand VRAM back before it is needed rather than after,
            // so this is an event rather than something checked at our own next tick (which could be 15
            // minutes away, long after the game has failed to get the memory).
            _fullscreenChanged = OnFullscreenChanged;
            host.FullscreenChanged += _fullscreenChanged;

            // Contribute the AI tray items (S5a): the host merges these into the tray, re-evaluating
            // DynamicText/Visible on each open. This is the module's own enable/ask entry point now that the
            // base's AI tray items are gone (closes the S4 accept-the-gap).
            host.AddTrayItems(new[]
            {
                new TrayItem
                {
                    Label = "Enable AI", Group = 50, Order = 0,
                    DynamicText = delegate { return (_settings != null && _settings.AiBrainEnabled) ? "Disable AI" : "Enable AI"; },
                    Click = ToggleEnabled,
                    IconPng = LoadIconResource("ai-brain.png"),
                },
                new TrayItem
                {
                    Label = "Ask about my screen", Group = 50, Order = 1,
                    // Offered only while the brain is actually STARTED. On the stored switch alone the row stayed
                    // visible, and inert, after CanUse had refused the configuration (a cloud slot with no model,
                    // consent missing, a bad endpoint): the one signal was a log line (R-013). The toggle above keeps
                    // reading the switch, because the switch is what it flips; the pane's Status row says why.
                    Visible = delegate { return _session.Enabled; },
                    Click = delegate { Ask(null, true); },
                    IconPng = LoadIconResource("monitor.png"),
                },
            });

            // Model-picker dropdowns: build the retained SettingField objects first (so a later refresh can
            // mutate .Options on these SAME objects) and seed their Options from whatever's already saved
            // (the caches are empty pre-refresh, so this is just the safety-net current-value entry - see
            // RefreshModelFieldOptions/BuildModelOptions). No EnabledWhen of their own: each greys with its CARD (host
            // 1.4.0 CardEnabledWhen on the card's first field, below), the local pair unless the brain runs on the local
            // model or a cloud provider (whose fallback is the local slot), the cloud pair unless it runs on the cloud.
            _textModelField = new SettingField { Id = "textModel", Label = "Local text model", Kind = SettingKind.Enum, Group = "Local provider" };
            _visionModelField = new SettingField { Id = "visionModel", Label = "Local vision model", Kind = SettingKind.Enum, Group = "Local provider" };
            _cloudTextModelField = new SettingField { Id = "cloudTextModel", Label = "Cloud text model", Kind = SettingKind.Enum, Group = "Cloud provider" };
            _cloudVisionModelField = new SettingField { Id = "cloudVisionModel", Label = "Cloud vision model", Kind = SettingKind.Enum, Group = "Cloud provider" };
            RefreshModelFieldOptions();
            // The CLI card's model and effort for each CLI (lane feature/cli-model-effort, owner decision 2026-10-09). Each
            // pair carries an EnabledWhen of its own, strictly narrower than the card's gate on the same field (the
            // sign-in token row's rule): the Claude Code pair is read only on Claude Code, the Codex pair only on Codex,
            // and a field is never live while nothing reads it. Fixed option lists, no LoadPending or ReloadOnChange: on
            // this pane that path meets two open host bugs (N-modules-update-all-02, N-pane-rebuild-02), and nothing here
            // depends on another row. Codex's list is the runner's cached catalog, rebuilt at each Load
            // (RefreshCliChoiceOptions), so a Validate or an Apply on Codex, which rebuild the pane, bring it in.
            _cliClaudeModelField = new SettingField { Id = "cliClaudeModel", Label = "Claude Code model", Kind = SettingKind.Enum, Group = CliCardGroup, EnabledWhen = OnClaudeCliOnly };
            _cliClaudeEffortField = new SettingField { Id = "cliClaudeEffort", Label = "Claude Code effort", Kind = SettingKind.Enum, Group = CliCardGroup, EnabledWhen = OnClaudeCliOnly };
            _cliCodexModelField = new SettingField { Id = "cliCodexModel", Label = "Codex model", Kind = SettingKind.Enum, Group = CliCardGroup, EnabledWhen = OnCodexCliOnly };
            _cliCodexEffortField = new SettingField { Id = "cliCodexEffort", Label = "Codex effort", Kind = SettingKind.Enum, Group = CliCardGroup, EnabledWhen = OnCodexCliOnly };
            RefreshCliChoiceOptions(_settings);

            // Contribute the AI config as a schema-driven OptionsPane (S5b): the host renders it in the WPF
            // settings window and round-trips values through this Load/Save, which persist to the module's
            // own AiSettings store. Exercises every field kind (bool/int/text/enum/secret).
            //
            // CARDS IN THE ORDER OF THE OWNER'S APPROVED MOCKUP (AB2, 2026-10-06; lanes feature/cli-backend and
            // feature/layout-aibrain): a full-width Status card pinned first; the AI brain card (the switch and "Brain runs
            // on") and the Coding-agent CLI card pinned beside it; then the cards that apply to every engine (Persona,
            // Triggers, and "What it sees", which holds Use vision beside the OCR engine because a screenshot goes to
            // whichever engine runs); then the three engine cards. Fallback folds into Cloud provider.
            //
            // WHOLE-CARD GREYING (host 1.4.0, SettingField.CardEnabledWhen, read from a card's FIRST field). The three
            // engine cards and the CLI card each carry ONE condition on their first field, and no row in them carries an
            // EnabledWhen of its own unless it is strictly narrower than its card's (the CLI card's sign-in token row, and
            // since 1.5.0 its model and effort rows and its per-CLI "signed in as" and "Goes through" rows, each about one
            // CLI alone): the host greys every row and every button
            // of the card together and puts "Not used
            // while “Brain runs on” is <engine>." under the title, and one string per card cannot drift out of step the
            // way a copy on each row could. The values are still collected and saved unchanged, so a greyed card keeps
            // what the user set. The cards nothing gates (Status, AI brain, Persona, Triggers, What it sees) set none, and
            // a field the module still reads on every engine must sit in one of them: inside a greyed card the host
            // disables the whole body, so no row there can stay live (OptionsWindow.DressCard).
            // Kept, so a remark, an audition and a Validate can ask the host to reload its Info rows while the pane is open
            // (NotifyInfoChanged, NotifyPaneInfoChanged below).
            _pane = new OptionsPane
            {
                Title = "AI Brain",
                Schema = new[]
                {
                    // Whether the brain STARTED, and why not when it did not: CanUse's refusal used to live in the
                    // diagnostic log alone while Save reported success (R-013). See BrainStatusLine. Since 1.3.0 its own
                    // card, full width and first (owner, 2026-10-06), and one line that says what the brain runs on, whether
                    // it sees the screen, and how the last remark went (StatusRowLine).
                    new SettingField { Id = "brainStatus", Label = "Status", Kind = SettingKind.Info, Group = "Status", FullWidth = true, PinTop = true },
                    new SettingField { Id = "enabled", Label = "Enable AI brain", Kind = SettingKind.Bool, Group = "AI brain", PinTop = true },
                    // The engine, one choice of four (feature/cli-backend). The radio never greys; everything else that only
                    // one engine reads does, so a field is never live while nothing reads it.
                    new SettingField { Id = "brainRunsOn", Label = "Brain runs on", Kind = SettingKind.Radio, Options = BrainRunsOnLabels(), Group = "AI brain" },
                    // In the AI brain card, which no engine greys, since N-audit-1106-121 (owner decision (a)): it governs every
                    // non-loopback endpoint, an Ollama on another computer as much as a cloud provider, and in the Cloud
                    // provider card it greyed with that card on Local model, where the refusal sent the user to it anyway.
                    new SettingField { Id = "cloudConsent", Label = "Allow cloud data sharing", Kind = SettingKind.Bool, Group = "AI brain" },
                    // ---- the coding-agent CLI card: the rows in the mockup's order, then Validate and Update CLI ----
                    // Greyed whole, its two buttons included, unless a CLI is chosen on screen (the mockup's cw).
                    // ONE CLI ROW PER CLI (lane feature/cli-runner-aibrain, BACKLOG N-cli-model-effort-15), each with its CLI's
                    // EnabledWhen, the way the signed-in and Goes through rows have been since round 2 of lane
                    // feature/cli-model-effort: the one "CLI" row described the SAVED CLI in live text while the rows under it
                    // followed the radio, so with Codex on screen and not applied it read "Claude Code: checking..." (the third
                    // on-screen walk). The Claude Code row is the card's first field, so it carries the card's flags too (PinTop,
                    // CardEnabledWhen); its own EnabledWhen is strictly narrower, as the token row's is. Refused: a label saying
                    // the row describes the saved CLI, the brief's fallback, since one row per CLI was workable.
                    new SettingField { Id = "cliNameClaude", Label = "Claude Code CLI", Kind = SettingKind.Info, Group = CliCardGroup, PinTop = true, CardEnabledWhen = OnCliOnly, EnabledWhen = OnClaudeCliOnly },
                    new SettingField { Id = "cliNameCodex", Label = "Codex CLI", Kind = SettingKind.Info, Group = CliCardGroup, EnabledWhen = OnCodexCliOnly },
                    // ONE "Signed in as" ROW PER CLI, and below one "Goes through" row per CLI (round 2 of lane
                    // feature/cli-model-effort, 2026-10-09). The first on-screen walk chose Codex and did not apply it, and the
                    // card still said "Every remark goes to Anthropic" and named the Claude Code account: Load describes the
                    // SAVED choice and cannot know the radio. Each row now names its CLI and carries that CLI's EnabledWhen, so
                    // the row for the CLI on screen is live and the other is greyed, with no LoadPending or ReloadOnChange
                    // cascade (two open host bugs on that path, N-modules-update-all-02 and N-pane-rebuild-02). The saved
                    // CLI's account is read as before (CachedDetails); the other's is what was last read of it, never a read
                    // started by a pane open, and a Validate on it reads it (CodingAgentCli.ValidateAsync).
                    new SettingField { Id = "cliAccountClaude", Label = "Claude Code signed in as", Kind = SettingKind.Info, Group = CliCardGroup, EnabledWhen = OnClaudeCliOnly },
                    new SettingField { Id = "cliAccountCodex", Label = "Codex signed in as", Kind = SettingKind.Info, Group = CliCardGroup, EnabledWhen = OnCodexCliOnly },
                    // The optional sign-in token (owner request, 2026-10-07; aibrain 1.3.1): a `claude setup-token` token that
                    // this module's Claude Code calls run on instead of Claude Code's own sign-in. Since host 1.8.0 it is the ONE
                    // token the host keeps for every module the user allows (IHostCredentials, BACKLOG N-cli-token-02), sealed
                    // there and never in this module's settings; before, the CLI runner's folder. Load hands back only "set";
                    // blank keeps the saved one, and Remove token below removes it. Its own EnabledWhen inside the card,
                    // because Codex never reads it.
                    new SettingField { Id = "cliToken", Label = "Claude sign-in token (optional)", Kind = SettingKind.Secret, Group = CliCardGroup, EnabledWhen = OnClaudeCliOnly },
                    // The model and effort each CLI runs on (lane feature/cli-model-effort), above Status because Validate
                    // tests what they show.
                    _cliClaudeModelField,
                    // The warning on the Haiku choice (lane feature/cli-followups, BACKLOG N-measure-model-03, the owner's
                    // decision of 2026-10-27, "Warn on the Haiku choice"): right under the model row, SHOWN only while that row
                    // shows Haiku and greyed with the Claude Code rows off Claude Code (HaikuNoteWhen says why the two gates).
                    new SettingField { Id = "cliClaudeHaikuNote", Label = "About Haiku", Kind = SettingKind.Info, Group = CliCardGroup, VisibleWhen = HaikuNoteWhen, EnabledWhen = OnClaudeCliOnly },
                    _cliClaudeEffortField,
                    // The opt-in that keeps the user's own Claude Code settings files out of this module's calls (lane
                    // feature/cli-runner-aibrain, BACKLOG N-cli-home-files-01, the owner's decision: off by default).
                    // Claude Code's alone, so live only while Claude Code is the CLI on screen, like the token row.
                    new SettingField { Id = "cliClaudeSettingsOut", Label = CodingAgentCliText.LeaveOutOwnClaudeSettingsLabel, Kind = SettingKind.Bool, Group = CliCardGroup, EnabledWhen = OnClaudeCliOnly },
                    _cliCodexModelField,
                    _cliCodexEffortField,
                    // The most recent Validate of either CLI, naming it (round 2): whichever CLI the radio shows, the row
                    // describes the last press, so a pending Codex Validate never sits under an older Claude Code tick.
                    new SettingField { Id = "cliStatus", Label = "Status", Kind = SettingKind.Info, Group = CliCardGroup },
                    new SettingField { Id = "cliSendsClaude", Label = "Goes through Claude Code", Kind = SettingKind.Info, Group = CliCardGroup, EnabledWhen = OnClaudeCliOnly },
                    new SettingField { Id = "cliSendsCodex", Label = "Goes through Codex", Kind = SettingKind.Info, Group = CliCardGroup, EnabledWhen = OnCodexCliOnly },
                    new SettingField { Id = "companionName", Label = "Companion name", Kind = SettingKind.Text, Group = "Persona" },
                    new SettingField { Id = "userName", Label = "Your name (optional)", Kind = SettingKind.Text, Group = "Persona" },
                    new SettingField { Id = "disposition", Label = "Disposition", Kind = SettingKind.Enum, Options = DispositionNames(), Group = "Persona" },
                    // Unprompted commentary has no controls here on purpose: it rides the host's global
                    // "Randomly drop a fortune / insight" schedule in Preferences via OnDrop. The hotkey is
                    // the only trigger this module still owns, because it is the only one that is its own.
                    new SettingField { Id = "hotkey", Label = "Ask hotkey", Kind = SettingKind.Text, Group = "Triggers" },
                    // Whether Windows took it (N-audit-1106-013): a combo another application holds never fired and nothing said.
                    new SettingField { Id = "hotkeyStatus", Label = "Ask hotkey status", Kind = SettingKind.Info, Group = "Triggers" },
                    // Vision, when on, applies to EVERY remark about the screen: the hotkey, the tray row and
                    // the unprompted drop alike, so the companion reacts to what is actually on screen rather
                    // than to OCR text. Owner decision 2026-09-29 (BUG-010): the label used to say "on explicit
                    // asks" while OnDrop had always allowed vision; the code stood and the words changed. The
                    // poke reaction is the one exception and stays on the text path (see OnPokeReaction). It sits
                    // in "What it sees", not in Local provider, since 1.3.0: every engine takes the screenshot.
                    new SettingField { Id = "useVision", Label = "Use vision (send a screenshot, not OCR text, with each remark)", Kind = SettingKind.Bool, Group = "What it sees" },
                    // Screen reading uses this OCR engine whenever vision is off, a Codex model chosen on a CLI takes no
                    // images, or the remark is the poke reaction (always text); OcrWhenLine says what the other engines do. Blank = search the usual install locations, then PATH,
                    // then Windows' own OCR. A PATH FIELD since lane feature/layout-aibrain (host 1.4.0, the FilePath
                    // kind): the 177 DIP editor column showed only the tail of a real path ("…ract-OCR\tesseract.exe"),
                    // the field shows the file's name with its folder under it and the whole path on hover, and its own
                    // Browse (the host's Open dialog on .exe, the filter "Choose OCR engine…" used) replaces that button.
                    // It stores exactly what the Text kind stored, the full path, so no settings file changes. The label
                    // names the file to pick, because the host titles the Browse dialog with it; AB2's "(used when vision
                    // is off)" is not true of the poke. The EmptyHint said "(auto-detect)" until 1.3.2, which beside a
                    // "Get Tesseract…" button read as a requirement (the owner, 2026-10-07: "dont i NOT need tesseract if
                    // using CLI?"). It is not one on any engine, so the box says so in the few characters it shows (about
                    // 125 px of a 13-character hint), and the row below says when OCR runs at all.
                    new SettingField
                    {
                        Id = "tesseractPath",
                        Label = "OCR engine (tesseract.exe)",
                        Kind = SettingKind.FilePath,
                        FileExtensions = new[] { "exe" },
                        EmptyHint = "(optional)",
                        Group = "What it sees",
                    },
                    // When OCR reads the screen at all (1.3.2), true on every engine and whatever is saved, so it is one
                    // fixed sentence (OcrWhenLine) rather than a line that would describe the saved Use vision while the
                    // box above shows an unapplied one.
                    new SettingField { Id = "ocrWhen", Label = "When OCR is used", Kind = SettingKind.Info, Group = "What it sees" },
                    // Local provider (always available; defaults to Ollama but can instead speak the
                    // generic OpenAI-compatible /v1 protocol for llama.cpp/LM Studio/other local servers). The card is
                    // live on the local model and on the cloud, whose fallback is this slot.
                    new SettingField { Id = "localBackendKind", Label = "Local backend", Kind = SettingKind.Enum, Options = LocalBackendKindLabels(), Group = "Local provider", CardEnabledWhen = OnLocalOrCloud },
                    new SettingField { Id = "endpoint", Label = "Local endpoint (base URL)", Kind = SettingKind.Text, Group = "Local provider" },
                    _textModelField,
                    _visionModelField,
                    // The fullscreen stand-down, in Local provider since 1.4.0 (lane feature/fullscreen-per-monitor). It is
                    // the graphics-card guard and nothing else now: whether the user can SEE the companion is the host's
                    // per-companion stand-down, asked on every engine with no switch (ICompanionStandDown), so this governs
                    // only what loads a model on this machine: the local slot, and the cloud slot's fallback to it. That is
                    // exactly where this card is live (OnLocalOrCloud), so on a CLI, where 1.3.x still read it, it greys
                    // with the card and nothing reads it. Not Local server: that card is Ollama's, and llama.cpp or LM
                    // Studio behind the OpenAI-compatible kind fill the graphics card just the same. It sat in Triggers
                    // from lane feature/layout-aibrain until here, because a CLI read it then.
                    new SettingField
                    {
                        Id = "standDownFullscreen",
                        Label = "Stand down while a fullscreen app is running (releases VRAM; the Ask hotkey says why, fortunes speak instead)",
                        Kind = SettingKind.Bool,
                        Group = "Local provider",
                    },
                    // Local server (Ollama only): live where the Local provider card is, for the same reason.
                    new SettingField { Id = "autoStart", Label = "Start Ollama automatically", Kind = SettingKind.Bool, Group = "Local server (Ollama only)", CardEnabledWhen = OnLocalOrCloud },
                    // The stand-down's second reason, worded as the owner asked for it (2026-10-02). The Status row says
                    // when it applies. A CLI loads nothing into Ollama, so nothing stands down for Remembrance there, and
                    // this one greys with its card where its sibling above does not.
                    new SettingField
                    {
                        Id = "standDownRemembrance",
                        Label = "Stand down while Remembrance is transcribing or summarizing",
                        Kind = SettingKind.Bool,
                        Group = "Local server (Ollama only)",
                    },
                    // ONE choice, not a "preload" switch plus an eject window that could contradict it.
                    // Defaults to unloading: the module holds VRAM only for a remark it has already made.
                    new SettingField
                    {
                        Id = "residency",
                        Label = "Model residency (how long it may hold VRAM)",
                        Kind = SettingKind.Enum,
                        Options = ResidencyLabels(),
                        Group = "Local server (Ollama only)",
                    },
                    // Deliberately NOT a sentence claiming "the default is 5 minutes". It is 5 minutes in
                    // Ollama's docs, but OLLAMA_KEEP_ALIVE overrides it server-wide, so the claim would be
                    // wrong on exactly the machines whose owner had tuned it. This reads /api/ps and reports
                    // what is actually resident, which is the honest version of "say whatever the default is".
                    new SettingField { Id = "vramStatus", Label = "In VRAM right now", Kind = SettingKind.Info, Group = "Local server (Ollama only)" },
                    // Cloud provider (primary when "Brain runs on" says so), live on the cloud alone. Its dropdown no longer
                    // offers "(none)": the radio says whether the cloud is used, and the dropdown which provider
                    // (feature/cli-backend, AB1/AB2).
                    new SettingField { Id = "cloudProvider", Label = "Cloud provider", Kind = SettingKind.Enum, Options = CloudProviderLabels(), Group = "Cloud provider", CardEnabledWhen = OnCloud },
                    new SettingField { Id = "cloudEndpoint", Label = "Cloud base URL", Kind = SettingKind.Text, Group = "Cloud provider" },
                    new SettingField { Id = "apiKey", Label = "API key (cloud providers)", Kind = SettingKind.Secret, Group = "Cloud provider" },
                    _cloudTextModelField,
                    _cloudVisionModelField,
                    // Fallback: the runtime half is FallbackBackend, built by CreateBrain whenever a cloud provider is
                    // primary and this is on (F094; this line said "a later change" long after it shipped, RA-054). Folded
                    // into the Cloud provider card in 1.3.0 (AB2): it is read only when the cloud is primary.
                    new SettingField { Id = "useLocalFallback", Label = "Use local provider as fallback", Kind = SettingKind.Bool, Group = "Cloud provider" },
                },
                Load = LoadPaneValues,
                Save = SavePaneValues,
                Actions = new[]
                {
                    // Two actions rather than one action plus a mode switch, and deliberately: pressing one of two
                    // buttons is inherently exclusive and needs no Apply, and the "which screen" choice is not a
                    // setting worth persisting. (The pending-values reason this used to give went with RA-055: the
                    // actions below now DO see what is on screen.)
                    //
                    // Both delegates on the three actions that read settings. InvokeWithPendingAsync (host 1.2.5)
                    // is handed the pane as it stands and wins when set, so the audition, Test OCR and Test
                    // connection answer about what the user is looking at rather than about the last Apply; the
                    // saved-values delegate stays as the documented fallback shape (RA-055, adopting the member
                    // F227 recorded as having no adopter). MinHostVersion is 1.2.5 for this.
                    new PaneAction { Label = "Show me 5 examples", InvokeAsync = PreviewDispositionAsync, InvokeWithPendingAsync = PreviewDispositionPendingAsync, Group = "Persona" },
                    new PaneAction { Label = "5 about my screen", InvokeAsync = PreviewDispositionLiveAsync, InvokeWithPendingAsync = PreviewDispositionLivePendingAsync, Group = "Persona" },
                    // The CLI card's two buttons act on the CLI chosen ON SCREEN. Both rebuild the pane after, so the CLI,
                    // Signed in as and Status rows show what the press just learnt (feature/cli-backend). Off a CLI they grey
                    // with their card, and each still answers PickACliFirst if a press reaches it anyway.
                    new PaneAction { Label = "Validate", InvokeWithPendingAsync = ValidateCliPendingAsync, Group = CliCardGroup, ReloadPaneAfter = true },
                    new PaneAction { Label = "Update CLI", InvokeWithPendingAsync = UpdateCliPendingAsync, Group = CliCardGroup, ReloadPaneAfter = true },
                    // Deletes the saved sign-in token at once (there is nothing to Apply), so Claude Code runs on its own
                    // sign-in again; the pane rebuilds so Signed in as says so. Live only while Claude Code is the CLI on
                    // screen, like the token row it clears (PaneAction.EnabledWhen, host 1.7.0; BACKLOG
                    // N-cli-model-effort-05): it stayed pressable with Codex chosen while the row above it greyed, because a
                    // button could grey only with its whole card. It still deletes only the Claude Code token if a press
                    // reaches it anyway, and says so.
                    new PaneAction { Label = "Remove token", InvokeAsync = RemoveCliTokenAsync, Group = CliCardGroup, ReloadPaneAfter = true, EnabledWhen = OnClaudeCliOnly },
                    // No "Choose OCR engine…" since lane feature/layout-aibrain: the OCR engine field's own Browse opens the
                    // same host dialog on .exe. That button also SAVED the pick behind Apply's back; the field makes it an
                    // unsaved edit like any other, Test OCR (pending-aware) tests it before Apply, and Apply rebuilds the
                    // live brain, which resolves the engine afresh from the path it is built with.
                    new PaneAction { Label = "Get Tesseract…", InvokeAsync = GetTesseractAsync, Group = "What it sees" },
                    new PaneAction { Label = "Test OCR", InvokeAsync = TestOcrAsync, InvokeWithPendingAsync = TestOcrPendingAsync, Group = "What it sees" },
                    // The engine cards' buttons grey with their card (CardEnabledWhen, host 1.4.0), so none can be pressed
                    // for an engine it does not serve. Each still refuses in plain words if a press reaches it anyway, the
                    // refusals feature/cli-backend wrote when a PaneAction could not grey at all, kept as the second line of
                    // defence: the card's gate and the button's refusal are two readings of the same rule.
                    new PaneAction { Label = "Refresh local models", InvokeAsync = RefreshLocalModelsAsync, InvokeWithPendingAsync = RefreshLocalModelsPendingAsync, Group = "Local provider", ReloadPaneAfter = true },
                    // The LOCAL slot's own Test connection (lane feature/layout-aibrain). The one Test connection used to sit
                    // in Cloud provider and test whichever slot was active, so on the local model it was the local slot's
                    // only test; AB2 greys that card whole off the cloud, which would have taken the test from every local
                    // install. So each card now tests its own slot: this one the local model (on the cloud, its fallback),
                    // the Cloud provider card's the cloud. The host keys a button's result by card and label, so two buttons
                    // may share the label.
                    new PaneAction { Label = "Test connection", InvokeAsync = TestLocalConnectionAsync, InvokeWithPendingAsync = TestLocalConnectionPendingAsync, Group = "Local provider" },
                    new PaneAction { Label = "Test connection", InvokeAsync = TestConnectionAsync, InvokeWithPendingAsync = TestConnectionPendingAsync, Group = "Cloud provider" },
                    new PaneAction { Label = "Refresh cloud models", InvokeAsync = RefreshCloudModelsAsync, InvokeWithPendingAsync = RefreshCloudModelsPendingAsync, Group = "Cloud provider", ReloadPaneAfter = true },
                },
            };
            host.AddOptionsPane(_pane);

            ApplyState();
        }

        /// <summary>
        /// Guard against a second audition starting while one is running. Five sequential generations is
        /// the one action in this pane long enough for an impatient user to press twice, and the backlog
        /// called that out: pressing it repeatedly while comparing characters would otherwise queue 25
        /// generations against one local model. The press arrives on the UI thread, but the CLEAR does not:
        /// the audition awaits with ConfigureAwait(false), so its finally runs on a pool thread. An earlier
        /// comment here claimed a single-thread model the code had stopped following (F062); the flag is an
        /// int taken and released with interlocked operations, so the check and the set are one step and a
        /// second press gets an explanation instead of silently doubling the work.
        /// </summary>
        private int _auditionRunning;

        /// <summary>Claim the audition slot; false when one is already running.</summary>
        internal bool TryBeginAudition()
        {
            return Interlocked.CompareExchange(ref _auditionRunning, 1, 0) == 0;
        }

        /// <summary>Release the audition slot, from whichever thread the audition ended on.</summary>
        internal void EndAudition()
        {
            Interlocked.Exchange(ref _auditionRunning, 0);
        }

        /// <summary>
        /// "Show me 5 examples" for the Persona card: generate one remark per canned scene so a
        /// disposition can be judged by how it SOUNDS rather than by its name.
        ///
        /// Two entry points per button. <c>PaneAction.InvokeAsync</c> reads the SAVED settings and says so in
        /// the header; <c>PaneAction.InvokeWithPendingAsync</c> (host 1.2.5) is handed the pane as it stands and
        /// auditions THAT, so the user hears the disposition they just picked in the dropdown before committing
        /// to it. The rule this comment used to record, "a module cannot see a pending field value", was true
        /// until host 1.2.5 added the member; F227 noted it had no adopter, and this is the adoption (RA-055). The
        /// host prefers the pending-aware delegate when both are set. The pending copy is detached (CloneForBrain),
        /// so nothing an audition does with it can reach the settings file.
        /// </summary>
        private Task<string> PreviewDispositionAsync()
        {
            return PreviewDispositionAsync(false);
        }

        private Task<string> PreviewDispositionPendingAsync(IReadOnlyDictionary<string, string> pending)
        {
            return PreviewDispositionAsync(false, pending);
        }

        /// <summary>
        /// "5 about my screen": the same audition, but against the REAL screen instead of canned scenes.
        ///
        /// The more honest of the two, and the maintainer's point when asking for it: it is literally
        /// what the companion would say about what you are doing, carrying every quirk a real turn has
        /// (the capture clamped to the COMPANION's monitor, the OCR engine that is actually installed,
        /// the vision downscale). Needs a companion on screen, because ScreenContext is anchored to one
        /// and MonitorBounds means "the monitor the companion is on".
        /// </summary>
        private Task<string> PreviewDispositionLiveAsync()
        {
            return PreviewDispositionAsync(true);
        }

        private Task<string> PreviewDispositionLivePendingAsync(IReadOnlyDictionary<string, string> pending)
        {
            return PreviewDispositionAsync(true, pending);
        }

        // internal, not private: the module self-test presses it with the slot held (F062).
        internal Task<string> PreviewDispositionAsync(bool live)
        {
            return PreviewDispositionAsync(live, null);
        }

        /// <param name="pending">The pane's on-screen values, or null to audition the saved settings (RA-055).</param>
        internal async Task<string> PreviewDispositionAsync(bool live, IReadOnlyDictionary<string, string> pending)
        {
            if (!TryBeginAudition()) return "⏳ Already generating examples — give it a moment.";
            try { return await RunAuditionAsync(live, pending).ConfigureAwait(false); }
            finally
            {
                EndAudition();
                // An audition sample is a real call, so the CLI row's "last answered" may have moved (lane
                // feature/cli-runner-aibrain, N-cli-model-effort-07).
                NotifyPaneInfoChanged();
            }
        }

        /// <summary>
        /// The settings as the pane shows them right now: a detached copy of the live instance with the on-screen
        /// values applied through the same mapping Save uses, so an action asked about "what is on screen" answers
        /// about exactly what Apply would store. It cannot be saved (CloneForBrain marks it), so nothing an action
        /// does with it reaches the file. Null, with the reason, when a typed key could not be stored on the copy
        /// (no provider or endpoint to scope it to, or DPAPI refused): the action would otherwise run on a key
        /// other than the one typed (RA-055).
        /// </summary>
        private AiSettings PendingSettings(AiSettings live, IReadOnlyDictionary<string, string> values, out string error)
        {
            AiSettings pending = live.CloneForBrain();
            if (!ApplyPaneValues(pending, values, out error)) return null;
            return pending;
        }

        private async Task<string> RunAuditionAsync(bool live, IReadOnlyDictionary<string, string> pending)
        {
            AiSettings saved = _settings;
            if (saved == null) return "✗ No settings.";
            string pendingError = null;
            AiSettings s = pending == null ? saved : PendingSettings(saved, pending, out pendingError);
            if (s == null) return "✗ " + pendingError;
            // Remembrance running a local model (lane feature/aibrain-standdown, Addendum 1): an audition on the LOCAL slot
            // is five chats to a model Remembrance may be using on the same server, so nothing is sent. A cloud audition
            // goes ahead with its local fallback held back (the hold CreateBrain wires in below). Read here, on the UI
            // thread, before the first await, and read FIRST, whatever the slot: the reading is what that hold consults.
            if (RemembrancePhase() != null && IsLocalSlot(s)) return RemembranceBusyAnswer;

            string dispositionName = DispositionNameForId(s.Disposition);

            // A live audition reads the screen through a companion handle, so one has to be out. Said
            // plainly rather than falling back to canned scenes, which would silently answer a different
            // question than the one the button asks.
            ScreenContext liveContext = null;
            string petZone = null;
            if (live)
            {
                IHost host = _host;
                ReanchorIfGone(host);   // N-audit-1106-123, as the hotkey's ask does
                ICompanion pet = _lastPet;
                if (host == null) return "✗ No host.";
                if (pet == null || !host.IsCompanionAlive(pet))
                    return "✗ No companion on screen to look through — add one from the tray, then try again.";
                try { liveContext = host.CaptureScreenContext(pet); }
                catch (Exception ex) { return "✗ Couldn't read the screen: " + ex.Message; }
                if (liveContext == null)
                    return "✗ Couldn't read the screen (the companion went away).";
                petZone = liveContext.WindowUnderCompanion;
            }

            // A cloud provider means five billable requests per press, and the persona is exactly the
            // thing a user presses repeatedly while comparing. CreateBrain already refuses a non-local
            // endpoint without CloudDataConsent, so the consent gate is inherited rather than
            // reimplemented; what is added here is telling the user the COST before they spend it.
            // A CLI audition has no endpoint to check and no consent switch to read: choosing the CLI is the user's
            // statement that their remarks go through it (owner decision, 2026-10-06), and the header counts the calls
            // (feature/cli-backend).
            CodingAgentKind auditionCli = IsCliSlot(s) ? CodingAgents.FromId(s.CliBackend) : CodingAgentKind.None;
            string endpoint = SelectedEndpoint(s);
            string normalized = "";
            string endpointError;
            if (auditionCli == CodingAgentKind.None && !AiEndpointPolicy.TryNormalize(endpoint, out normalized, out endpointError))
                return "✗ " + endpointError;
            bool cloud = auditionCli == CodingAgentKind.None && !AiEndpointPolicy.IsLoopbackEndpoint(normalized);
            if (cloud && !s.CloudDataConsent)
                return "✗ " + NoConsentFirst + " — an audition sends " +
                       DispositionScenes.All.Length + " requests to your provider.";

            // Per sample rather than for the run, so one stuck generation costs one example instead of
            // all five. Floor of 20s because a local 4B model answering a text prompt is ~400ms but a
            // cold first load is seconds, and a ceiling so a misconfigured timeout cannot pin the pane.
            TimeSpan perSample = TimeSpan.FromSeconds(Math.Max(20, Math.Min(90, s.TimeoutSeconds)));
            // A whole-run bound as well: PaneAction has no cancel affordance, so "cancellable" here means
            // "cannot run forever". The engine also honours this token between samples.
            TimeSpan whole = TimeSpan.FromSeconds(perSample.TotalSeconds * DispositionScenes.All.Length + 15);

            try
            {
                AiBrain brain;
                // A short positive keep_alive for the audition's Ollama client under "unload" residency: five
                // back-to-back samples with keep_alive:0 raced Ollama's eviction and could pay up to four extra
                // cold loads (F070). Evicted explicitly when the run ends, below. Built through the seam when the
                // self-test set one, so the three decisions this method makes (the keep_alive window, no warm-up,
                // the eviction at the end) are pinned where they are MADE and not only on the helpers they call
                // (RA-073).
                int? keepAlive = AuditionKeepAliveSeconds(s);
                Func<AiSettings, int?, AiBrain> factory = AuditionBrainFactoryForDiagnostics;
                try { brain = factory != null ? factory(s, keepAlive) : CreateBrain(s, keepAlive, LocalFallbackHold, _cli); }
                catch (Exception ex) { return "✗ " + ex.Message; }

                using (brain)
                using (var run = new CancellationTokenSource(whole))
                {
                    // Fills the model inventory, so ChooseModel can tell "configured model is missing"
                    // from "backend is down" instead of producing five identical silences (BUG-002). No warm-up:
                    // the canned samples run on the text model and the live ones load whatever they use on their
                    // first sample; PrepareAsync's warm-up belongs to the launch routine (F063). A probe the host answered
                    // with a redirect is named as Test connection names it, from the reason the probe kept: "Not reachable"
                    // sent the user to start a provider that had answered (N-bd-w5-aibrain-1-01).
                    if (!await brain.PrepareAsync(run.Token, false).ConfigureAwait(false))
                        return auditionCli != CodingAgentKind.None
                            ? CodingAgentCliText.Describe(auditionCli, new CliAnswer { Outcome = CliOutcome.NotInstalled }, null)
                            : ProbeRefusalLine(brain.LastProbeFailure, normalized, " — start the provider and try again.");

                    DispositionAudition audition =
                        await brain.SampleDispositionAsync(
                            s.Disposition, liveContext, petZone, perSample, run.Token)
                            .ConfigureAwait(false);
                    // The VRAM back now, under "unload": the samples held the model for a minute between them, and
                    // the residency's promise is that it is gone after the remark. Bounded like a retirement's
                    // eviction (RA-056): on a cloud composite this round-trips to local Ollama for a model the canned
                    // samples never loaded, about 4 s per request against nothing listening on localhost, and it
                    // used to run under the chat deadline (120 s by default) with the pane waiting on it.
                    if (string.Equals(s.ModelResidency, AiSettings.ResidencyUnload, StringComparison.OrdinalIgnoreCase))
                        await UnloadWithinAsync(brain, AuditionUnloadBudget, run.Token).ConfigureAwait(false);
                    // On a CLI the header names the CLI and the model and effort the samples asked for, the choice on
                    // screen when pressed from the pane (review finding F16: it named the brain's own "claude-code-cli",
                    // so two auditions on two models read alike). No details: the short form names no pick, and asking
                    // the cache for them started a probe of the CLI's version and sign-in whenever none was fresh, which
                    // an Update CLI pressed next then answered "Not now" for (round 2, the fix pass's skeptic).
                    return FormatAudition(dispositionName, audition, cloud, live, pending != null,
                        auditionCli == CodingAgentKind.None ? null
                            : CodingAgents.ChoiceLabel(auditionCli) + ", " + CliChoicePhrase(auditionCli, s, null, true));
                }
            }
            catch (OperationCanceledException)
            {
                return "✗ Gave up after " + (int)whole.TotalSeconds + "s — the provider is too slow for an audition.";
            }
            catch (Exception ex) { return "✗ " + ex.Message; }
        }

        /// <summary>
        /// Render an audition. Names the persona (so previewing the saved one is obvious), labels each
        /// sample with the scene that produced it (so a character that only works on code is visible), and
        /// reports failures per sample rather than collapsing the run into one error.
        /// </summary>
        /// <param name="cliRanOn">On a CLI, the CLI and the model and effort the samples asked for ("Claude Code CLI, haiku at
        /// low effort"), said where the model goes and in place of the brain's own id, which on a CLI names no model; null
        /// off a CLI.</param>
        private static string FormatAudition(
            string dispositionName, DispositionAudition audition, bool cloud, bool live, bool pendingValues, string cliRanOn = null)
        {
            IReadOnlyList<DispositionSample> samples = audition == null ? null : audition.Samples;
            if (samples == null || samples.Count == 0)
                return "✗ No examples were produced.";

            var sb = new StringBuilder();
            // Which settings this is an audition OF. The pending-aware press names the dropdown's choice, unsaved;
            // the saved-values press says so, as it always has (RA-055).
            sb.Append(dispositionName).Append(pendingValues ? " — as shown in the pane, not yet applied" : " — as currently saved");
            if (cliRanOn != null) sb.Append(" · ").Append(cliRanOn);
            else if (!string.IsNullOrEmpty(audition.ModelUsed)) sb.Append(" · ").Append(audition.ModelUsed);
            sb.Append(live ? " · your real screen" : " · made-up scenes");
            if (cloud) sb.Append(" · ").Append(samples.Count).Append(" cloud requests");
            else if (cliRanOn != null) sb.Append(" · ").Append(samples.Count).Append(" calls");
            sb.Append(pendingValues
                ? "\nHit Apply to keep it, or pick another and press again."
                : "\nChange the dropdown and hit Apply to audition a different one.");
            // A substituted model has to be said out loud here. ChooseModel swaps in whatever is
            // available when the configured id is missing, and a user auditioning personas on a model
            // they never picked would blame the character for the model's output.
            if (!string.IsNullOrEmpty(audition.Advisory))
                sb.Append("\n⚠ ").Append(audition.Advisory);

            int ok = 0;
            int index = 0;
            foreach (DispositionSample sample in samples)
            {
                index++;
                sb.Append("\n\n");
                // Canned mode labels each remark with the scene that produced it, because the scene is
                // what varies. Live mode asks about ONE screen, so the label would be the same five
                // times; numbering is what carries information there.
                sb.Append("• [").Append(live ? index.ToString(CultureInfo.InvariantCulture) : sample.SceneLabel).Append("] ");
                if (sample.Ok)
                {
                    ok++;
                    sb.Append(Ellipsize(sample.Text, 220));
                }
                else
                {
                    sb.Append("✗ ").Append(sample.Error);
                }
                // The sample's own latency, so "the provider is too slow" (the timeout message's guess) can be
                // read off the pane: one cold-load count followed by four warm sub-second ones is the residency
                // story in a line. The diagnostic log carried this per request; the pane threw it away (F076).
                sb.Append(" · ")
                  .Append((sample.ElapsedMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture))
                  .Append(" s");
            }
            if (ok == 0)
                sb.Append("\n\nNothing came back. The diagnostic log records why, under Modules.");
            return sb.ToString();
        }

        // internal, not private: the module self-test cuts a sample that ends in an emoji through it (RA-057).
        internal static string Ellipsize(string value, int maximum)
        {
            string one = (value ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            // At a code-point boundary, the helper the OCR text goes through two lines from the other cut: a sample
            // is model text and can end in an emoji, and a plain Substring at a UTF-16 index split the pair and put a
            // lone surrogate (U+FFFD on screen) in the pane (RA-057).
            return one.Length > maximum ? UnicodeTextProgress.TruncateAtCodePointBoundary(one, maximum) + "…" : one;
        }

        /// <summary>Test-connection actions for the WPF pane, one per slot card since lane feature/layout-aibrain: build the
        /// card's slot's backend from the settings, probe availability + a tiny chat, and report a status line. Async so
        /// the pane stays responsive. Saved and pending entry points, as for the audition (RA-055): the pending one tests
        /// the provider, endpoint, key and model on screen. The Cloud provider card's tests the cloud slot and refuses off
        /// the cloud, as Refresh cloud models does; the Local provider card's tests the local slot, which on the cloud is
        /// the fallback. There used to be one button, in Cloud provider, testing whichever slot was active.</summary>
        private Task<string> TestConnectionAsync()
        {
            return TestConnectionAsync(_settings, false);
        }

        private Task<string> TestConnectionPendingAsync(IReadOnlyDictionary<string, string> pending)
        {
            return TestConnectionPendingAsync(pending, false);
        }

        private Task<string> TestLocalConnectionAsync()
        {
            return TestConnectionAsync(_settings, true);
        }

        private Task<string> TestLocalConnectionPendingAsync(IReadOnlyDictionary<string, string> pending)
        {
            return TestConnectionPendingAsync(pending, true);
        }

        private Task<string> TestConnectionPendingAsync(IReadOnlyDictionary<string, string> pending, bool localSlot)
        {
            AiSettings saved = _settings;
            if (saved == null) return Task.FromResult("No settings.");
            string error;
            AiSettings s = PendingSettings(saved, pending, out error);
            return s == null ? Task.FromResult("✗ " + error) : TestConnectionAsync(s, localSlot);
        }

        /// <param name="localSlot">True for the Local provider card's button, which tests the local slot; false for the
        /// Cloud provider card's, which tests the cloud slot.</param>
        private async Task<string> TestConnectionAsync(AiSettings s, bool localSlot)
        {
            if (s == null) return "No settings.";
            // On a CLI there is no endpoint here to test; the CLI card's Validate tests the CLI (feature/cli-backend).
            if (IsCliSlot(s)) return NotUsedWhileRunningOn(CodingAgents.ChoiceLabel(CodingAgents.FromId(s.CliBackend)));
            // The Cloud provider card's button serves the cloud slot alone: on the local model its card is greyed, and a
            // press that reaches it anyway is refused the way Refresh cloud models refuses (lane feature/layout-aibrain).
            if (!localSlot && IsLocalSlot(s)) return NotUsedWhileRunningOn(BrainRunsOnLocal);
            // A local Test connection is a chat to the local model (lane feature/aibrain-standdown, Addendum 1), so nothing
            // is sent while Remembrance may be using it, the cloud's fallback test included. A cloud test goes to the cloud
            // alone and is unaffected.
            if (localSlot && RemembrancePhase() != null) return RemembranceBusyAnswer;
            string endpoint = localSlot ? s.Endpoint : s.OpenAiBaseUrl;
            string normalized, err;
            if (!AiEndpointPolicy.TryNormalize(endpoint, out normalized, out err)) return "✗ " + err;
            if (!AiEndpointPolicy.IsLoopbackEndpoint(normalized) && !s.CloudDataConsent)
                return NoConsentAnswer;
            try
            {
                TimeSpan timeout = TimeSpan.FromSeconds(Math.Max(10, Math.Min(120, s.TimeoutSeconds)));
                bool local = localSlot;
                Func<AiSettings, string, bool, ICompanionBrainBackend> seam = ConnectionTestBackendForDiagnostics;
                ICompanionBrainBackend backend = seam != null
                    ? seam(s, normalized, local)
                    : local
                        ? BuildLocalBackend(s, normalized, timeout)
                        : (ICompanionBrainBackend)new OpenAiCompatBackend(normalized, s.ApiKey, timeout);
                using (backend)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    if (!await backend.IsAvailableAsync(CancellationToken.None).ConfigureAwait(false))
                        return ProbeRefusalLine(backend, normalized);
                    // Test the card's own slot: the cloud model on the Cloud provider card, the local one on Local provider.
                    // A blank cloud model is refused, not defaulted: this used to substitute the LOCAL default
                    // "gemma3:4b" and report the provider's 400 (F101).
                    string activeModel = local ? s.TextModel : s.CloudTextModel;
                    if (string.IsNullOrWhiteSpace(activeModel))
                        return local
                            ? "✗ No local text model is set."
                            : "✗ Pick a cloud text model first (Refresh cloud models, then choose one).";
                    string model = activeModel.Trim();
                    var msgs = new List<ChatMessage> { ChatMessage.System("Reply with OK."), ChatMessage.User("OK?", null) };
                    string reply = await backend.ChatAsync(model, msgs, false, CancellationToken.None).ConfigureAwait(false);
                    sw.Stop();
                    return TestConnectionVerdict(reply, model, sw.ElapsedMilliseconds);
                }
            }
            catch (AiBackendHttpException ex) { return DescribeHttpFailure(ex, normalized); }
            catch (Exception ex) { return "✗ " + ex.Message; }
        }

        /// <summary>
        /// Test connection's line for a probe that answered "not reachable", from the reason the probe kept
        /// (<see cref="IAvailabilityProbeStatus"/>). The probe reads every answer as reachable but a redirect, which it
        /// refuses (SendAndCheckAnsweredAsync) and keeps as an AiBackendHttpException; that is the host's own answer, so it
        /// gets the line an answered status gets, HTTP 30x from the host with what to check. This said "Not reachable at"
        /// for it, which sent the user to the network for a base URL that redirects (N-bd-w4-aibrain-1-01). A transport
        /// failure, a timeout, and a backend that keeps no reason (OllamaClient, whose probe is a success probe) still say
        /// not reachable. Rejected: following the redirect to see where it goes, which is what the no-redirect transport
        /// exists to never do with a key on the request.
        /// </summary>
        internal static string ProbeRefusalLine(ICompanionBrainBackend backend, string endpoint)
        {
            IAvailabilityProbeStatus probe = backend as IAvailabilityProbeStatus;
            return ProbeRefusalLine(probe == null ? null : probe.LastProbeFailure, endpoint, "");
        }

        /// <summary>The same line from the reason itself, for a caller that holds a brain and not its backend: the persona
        /// audition, whose not-reachable line goes on to say what to do (<paramref name="notReachableAdvice"/>, appended to
        /// that line alone). The audition said "Not reachable at" for a base URL that redirects, as Test connection did
        /// before N-bd-w4-aibrain-1-01, because PrepareAsync's false was all it read (N-bd-w5-aibrain-1-01).</summary>
        internal static string ProbeRefusalLine(Exception lastProbeFailure, string endpoint, string notReachableAdvice)
        {
            AiBackendHttpException answered = lastProbeFailure as AiBackendHttpException;
            if (answered != null) return DescribeHttpFailure(answered, endpoint);
            return "✗ Not reachable at " + endpoint + notReachableAdvice;
        }

        /// <summary>
        /// The pane's line for an answered HTTP failure: the status, the host it came from, the likely cause
        /// for the ones a user can fix themselves, and the provider's own words when it sent any. "AI backend
        /// returned HTTP 401." named neither the host nor the key (F107), and the provider's error.message
        /// ("Insufficient credits", "not a valid model ID") was never read at all (F080). Pane text only; the
        /// diagnostic log carries the status category.
        /// </summary>
        internal static string DescribeHttpFailure(AiBackendHttpException ex, string endpoint)
        {
            string host = AiBrain.DescribeEndpoint(endpoint);
            string cause;
            switch (ex.StatusCode)
            {
                case 401:
                case 403: cause = "the provider rejected the API key"; break;
                case 402: cause = "the provider wants payment or credits on this key"; break;
                case 404: cause = "check the base URL (it usually ends in /v1) and the model id"; break;
                case 429: cause = "the provider is rate-limiting this key"; break;
                default:
                    // A redirect, over the range EnsureNotRedirect refuses: the host answered and pointed elsewhere, and
                    // the request is not sent on, so the fix is the URL (N-bd-w4-aibrain-1-01). It had no cause and read
                    // as a bare "HTTP 301 from <host>".
                    if (ex.StatusCode >= 300 && ex.StatusCode <= 399)
                        cause = "the base URL redirects, and a redirect is never followed; check the base URL (it usually ends in /v1)";
                    else cause = ex.StatusCode >= 500 ? "the provider is having trouble; try again later" : "";
                    break;
            }
            string line = "✗ HTTP " + ex.StatusCode.ToString(CultureInfo.InvariantCulture) + " from " + host +
                          (cause.Length > 0 ? ": " + cause : "");
            if (!string.IsNullOrEmpty(ex.ProviderMessage)) line += " (" + ex.ProviderMessage + ")";
            return line;
        }

        // "Choose OCR engine…" (browse to a tesseract.exe the auto-detect missed, save it, test it) left in lane
        // feature/layout-aibrain: the OCR engine is a host 1.4.0 path field now, whose Browse opens the same dialog on
        // .exe and puts the pick in the field as an unsaved edit. Test OCR answers for the pick before Apply, and Apply
        // rebuilds the live brain with it. The button saved behind Apply's back, the one action in this pane that did.

        /// <summary>
        /// "Get Tesseract…": open the official download page. Screen reading works without it (Windows'
        /// built-in engine is the fallback), but Tesseract generally reads dense text better, so this is
        /// how a user finds the upgrade instead of having to know it exists. The standard installer lands
        /// in %ProgramFiles%\Tesseract-OCR, which auto-detect already checks — so after installing, "Test
        /// OCR" just goes green with no path to configure.
        /// </summary>
        private Task<string> GetTesseractAsync()
        {
            IHost host = _host;
            if (host == null) return Task.FromResult("No host.");
            const string url = "https://tesseract-ocr.github.io/tessdoc/Installation.html";
            bool opened = host.OpenLink(Info.Id, url);
            return Task.FromResult(opened
                ? "Opened the Tesseract install guide. Install it, then click Test OCR."
                : ("Couldn't open a browser — see " + url));
        }

        /// <summary>"Test OCR" action: run the OCR self-test (resolve tesseract + read a known image) so a
        /// missing/broken engine surfaces as a red status instead of silently making remarks screen-blind. Saved and
        /// pending entry points (RA-055): the pending one tests the path in the pane's OCR engine field, applied or not.</summary>
        // internal, not private: the module self-test presses it and asserts what it does to the LIVE brain (R-015).
        internal Task<string> TestOcrAsync()
        {
            return TestOcrAsync(_settings ?? new AiSettings());
        }

        private Task<string> TestOcrPendingAsync(IReadOnlyDictionary<string, string> pending)
        {
            AiSettings saved = _settings ?? new AiSettings();
            string error;
            AiSettings s = PendingSettings(saved, pending, out error);
            return s == null ? Task.FromResult("✗ " + error) : TestOcrAsync(s);
        }

        private async Task<string> TestOcrAsync(AiSettings s)
        {
            try
            {
                string verdict;
                using (var probe = new AiBrain(null, s))
                    verdict = await probe.SelfTestOcrAsync(CancellationToken.None).ConfigureAwait(false);
                // The probe above is a throwaway. The brain that reads screens lives in the session and cached its
                // own resolution when it was built, so until 2026-09-30 this button went green after an install while
                // every remark kept the engine the live brain had resolved at build time (R-015). Forget that cache,
                // with the path the SAVED settings name: a path browsed to but not applied is tested on the throwaway
                // above and must not re-point the live brain at an engine the settings do not name yet (Apply rebuilds
                // the brain anyway, RA-055), while an engine installed since the brain was built is found at once.
                AiSettings live = _settings;
                _session.ForgetOcrResolution(live != null ? live.TesseractPath : s.TesseractPath);
                return verdict;
            }
            catch (Exception ex) { return "✗ OCR test failed: " + ex.Message; }
        }

        // ---- "Brain runs on" and the coding-agent CLI card (lane feature/cli-backend, 1.3.0) ------------------------

        private const string RunsOnLocalId = "local";
        private const string RunsOnCloudId = "cloud";

        private static readonly string[] BrainRunsOnOptions =
        {
            BrainRunsOnLocal,
            BrainRunsOnCloud,
            "Claude Code CLI",
            "Codex CLI",
        };

        internal static string[] BrainRunsOnLabels()
        {
            return (string[])BrainRunsOnOptions.Clone();
        }

        /// <summary>The radio's option for these settings: a CLI when one is chosen, else the cloud when a provider is
        /// primary, else the local model. A file written before 1.3.0 has no CLI, so it reads its old slot.</summary>
        internal static string BrainRunsOnLabel(AiSettings s)
        {
            if (s == null) return BrainRunsOnLocal;
            CodingAgentKind agent = CodingAgents.FromId(s.CliBackend);
            if (agent != CodingAgentKind.None) return CodingAgents.ChoiceLabel(agent);
            return string.IsNullOrEmpty(s.Provider) ? BrainRunsOnLocal : BrainRunsOnCloud;
        }

        /// <summary>The radio's id for an option's text ("local", "cloud", "claude", "codex"), or null for text that is no
        /// option (the "" an unmatched radio row collects), which then changes nothing: Remembrance's folder-layout rule.</summary>
        internal static string BrainRunsOnIdForLabel(string label)
        {
            string value = (label ?? "").Trim();
            if (string.Equals(value, BrainRunsOnLocal, StringComparison.Ordinal)) return RunsOnLocalId;
            if (string.Equals(value, BrainRunsOnCloud, StringComparison.Ordinal)) return RunsOnCloudId;
            if (string.Equals(value, CodingAgents.ChoiceLabel(CodingAgentKind.Claude), StringComparison.Ordinal)) return CodingAgents.ClaudeId;
            if (string.Equals(value, CodingAgents.ChoiceLabel(CodingAgentKind.Codex), StringComparison.Ordinal)) return CodingAgents.CodexId;
            return null;
        }

        /// <summary>The cloud provider the dropdown names when the cloud is not primary: the one last chosen, kept while
        /// the brain runs elsewhere, so choosing Cloud provider again restores it; OpenAI for an install that never chose.</summary>
        private static string RememberedCloudProvider(AiSettings s)
        {
            string id = CloudProviderIdForLabel(s != null ? s.LastCloudProvider : "");
            return id.Length > 0 ? id : "openai";
        }

        /// <summary>The engine the pane SHOWS (BUG-013's lesson: an action answers about the screen), else the saved one.</summary>
        private string RunsOnOnScreen(IReadOnlyDictionary<string, string> pending)
        {
            string label;
            if (pending != null && pending.TryGetValue("brainRunsOn", out label))
            {
                string id = BrainRunsOnIdForLabel(label);
                if (id != null) return id;
            }
            AiSettings s = _settings;
            return BrainRunsOnIdForLabel(BrainRunsOnLabel(s));
        }

        private CodingAgentKind CliOnScreen(IReadOnlyDictionary<string, string> pending)
        {
            return CodingAgents.FromId(RunsOnOnScreen(pending));
        }

        /// <summary>The consent refusals, naming where the switch is (N-audit-1106-121): they said only "Approve cloud data
        /// sharing", while the switch sat in a card the local model greys.</summary>
        internal const string NoConsentFirst = "Turn on “Allow cloud data sharing” in the AI brain card first";
        internal const string NoConsentAnswer = "✗ " + NoConsentFirst + ".";
        internal const string NoConsentForEndpoint =
            "Turn on “Allow cloud data sharing” in the AI brain card before using an AI endpoint on another computer.";

        /// <summary>Diagnostics: the handle the host gave back for the Ask hotkey, null while none is registered.</summary>
        internal IDisposable HotkeyForDiagnostics { get { return _hotkey; } }

        /// <summary>
        /// The Ask hotkey's status row (N-audit-1106-013, owner decision A): whether the handle the host gave back registered,
        /// from IHotkeyRegistration (host 1.13.0), and the host's reason when it did not. No handle: the module registers the
        /// hotkey only while the AI brain is on and its configuration is usable. A handle without the interface is a host
        /// older than it, which MinHostVersion excludes outside a test double. Pure.
        /// </summary>
        internal static string HotkeyStatusLine(string combo, IDisposable handle)
        {
            if (handle == null) return "Not registered: the hotkey is registered while the AI brain is on.";
            IHotkeyRegistration registration = handle as IHotkeyRegistration;
            if (registration == null) return "Asked for; this version of the app does not say whether Windows accepted it.";
            if (registration.Registered) return "✓ " + (combo ?? "").Trim() + " is registered.";
            string reason = string.IsNullOrWhiteSpace(registration.Reason) ? "the hotkey was not registered" : registration.Reason.Trim();
            return "✗ " + char.ToUpperInvariant(reason[0]) + reason.Substring(1) + ". Choose another combination and Apply.";
        }

        internal const string PickACliFirst = "⚠ Pick Claude Code CLI or Codex CLI under \"Brain runs on\" first.";

        /// <summary>The plain refusal a button gives while the engine on screen is one it does not serve. Written when a
        /// PaneAction could not grey at all; since host 1.4.0 the button greys with its card (CardEnabledWhen), and this
        /// stays as the second line of defence for a press that reaches the module anyway (lane feature/layout-aibrain).
        /// The card's own line says the same thing in the host's words: Not used while “Brain runs on” is ….</summary>
        internal static string NotUsedWhileRunningOn(string runsOnLabel)
        {
            return "✗ Not used while the brain runs on " + runsOnLabel + ".";
        }

        /// <summary>That refusal for a local- or cloud-only button while a CLI is on screen, or null.</summary>
        internal string CliRefusal(IReadOnlyDictionary<string, string> pending)
        {
            CodingAgentKind agent = CliOnScreen(pending);
            return agent == CodingAgentKind.None ? null : NotUsedWhileRunningOn(CodingAgents.ChoiceLabel(agent));
        }

        /// <summary>Refresh local models serves the local slot, which the cloud's fallback uses too: refused on a CLI only.
        /// Lists against the local backend kind and endpoint ON SCREEN (BACKLOG N-audit-1106-009): it took this delegate
        /// and read only the radio from it, listing the SAVED endpoint, so an endpoint typed and not applied yet listed
        /// the old server's models. The detached PendingSettings copy every other pending-aware action uses (RA-055).</summary>
        private Task<string> RefreshLocalModelsPendingAsync(IReadOnlyDictionary<string, string> pending)
        {
            string refusal = CliRefusal(pending);
            if (refusal != null) return Task.FromResult(refusal);
            AiSettings saved = _settings;
            if (saved == null) return Task.FromResult("✗ No settings.");
            string error;
            AiSettings s = PendingSettings(saved, pending, out error);
            return s == null ? Task.FromResult("✗ " + error) : RefreshLocalModelsAsync(s);
        }

        /// <summary>Refresh cloud models serves the cloud slot alone: refused unless the cloud is the engine on screen. Lists
        /// against the provider, base URL and key ON SCREEN (N-audit-1106-009): on the saved ones, an unapplied provider
        /// switch listed the old provider's catalogue, and a first-time cloud setup, with no provider saved yet, was told
        /// to select the provider it had just selected.</summary>
        private Task<string> RefreshCloudModelsPendingAsync(IReadOnlyDictionary<string, string> pending)
        {
            string runsOn = RunsOnOnScreen(pending);
            if (!string.Equals(runsOn, RunsOnCloudId, StringComparison.Ordinal))
                return Task.FromResult(NotUsedWhileRunningOn(
                    runsOn == RunsOnLocalId ? BrainRunsOnLocal : CodingAgents.ChoiceLabel(CodingAgents.FromId(runsOn))));
            AiSettings saved = _settings;
            if (saved == null) return Task.FromResult("✗ No settings.");
            string error;
            AiSettings s = PendingSettings(saved, pending, out error);
            return s == null ? Task.FromResult("✗ " + error) : RefreshCloudModelsAsync(s);
        }

        /// <summary>Validate: one tiny call through the CLI on screen, on the model and effort on screen (1.5.0), off the UI
        /// thread, answered in plain words: the model that answered and the effort when it did; otherwise not installed,
        /// not signed in, sign-in expired, model refused (and "press Update CLI" when the CLI is too old for it), a model
        /// or effort the runner does not pass on, timed out. Cancelled by Shutdown.</summary>
        private Task<string> ValidateCliPendingAsync(IReadOnlyDictionary<string, string> pending)
        {
            CodingAgentKind agent = CliOnScreen(pending);
            if (agent == CodingAgentKind.None) return Task.FromResult(PickACliFirst);
            CodingAgentCli cli = _cli;
            if (cli == null) return Task.FromResult("✗ This module has no CLI runner (it was not initialised).");
            // A sign-in token typed and not applied yet is the one tested, like the CLI on screen; one that cannot be a
            // token is refused in words before anything runs.
            string typedToken = null;
            string onScreen;
            if (agent == CodingAgentKind.Claude && pending != null && pending.TryGetValue("cliToken", out onScreen) &&
                !string.IsNullOrEmpty(onScreen))
            {
                string refusal = CodingAgentCli.CheckClaudeToken(onScreen, out typedToken);
                if (refusal != null) return Task.FromResult("✗ " + refusal);
            }
            // The model and effort on screen for that CLI, applied or not (feature/cli-model-effort), read here on the UI
            // thread; Validate does not save them, they wait for Apply like every other row.
            string model, effort;
            CliChoiceOnScreen(agent, pending, out model, out effort);
            // The settings opt-in on screen too (lane feature/cli-runner-aibrain): Validate tests the call a remark would make.
            bool leaveOutOwnSettings = LeaveOutOwnClaudeSettingsOnScreen(pending);
            CancellationToken token;
            try { token = _lifetime.Token; } catch (ObjectDisposedException) { return Task.FromResult("✗ AI Brain is shutting down."); }
            return Task.Run(async delegate
            {
                CliAnswer answer = await cli.ValidateAsync(agent, token, typedToken, model, effort,
                    agent == CodingAgentKind.Claude && leaveOutOwnSettings).ConfigureAwait(false);
                // The CLI rows read details this Validate may have just fetched (N-cli-model-effort-07); the press's own
                // rebuild shows them too, and the notification is inert once that has happened.
                NotifyPaneInfoChanged();
                // A refusal of this module's own default says so (review finding F14).
                return CodingAgentCliText.Describe(agent, answer, CodingAgentCli.ValidateTimeout, AiSettings.DefaultCliModelFor(agent));
            });
        }

        /// <summary>Remove token: delete the saved Claude sign-in token now; the runner logs the delete and says what
        /// happened.</summary>
        private Task<string> RemoveCliTokenAsync()
        {
            CodingAgentCli cli = _cli;
            if (cli == null) return Task.FromResult("✗ This module has no CLI runner (it was not initialised).");
            return Task.Run(delegate { return cli.RemoveClaudeToken(); });
        }

        /// <summary>Update CLI: the CLI's own update, off the UI thread; the runner refuses while any call of this module's
        /// is running. Not cancelled by Shutdown on purpose: stopping an npm install halfway is worse than letting it end.</summary>
        private Task<string> UpdateCliPendingAsync(IReadOnlyDictionary<string, string> pending)
        {
            CodingAgentKind agent = CliOnScreen(pending);
            if (agent == CodingAgentKind.None) return Task.FromResult(PickACliFirst);
            CodingAgentCli cli = _cli;
            if (cli == null) return Task.FromResult("✗ This module has no CLI runner (it was not initialised).");
            return Task.Run(delegate { return cli.UpdateAsync(agent, CancellationToken.None); });
        }

        // ---- the CLI card's model and effort rows (lane feature/cli-model-effort, aibrain 1.5.0) -------------------------
        //
        // The pane shows labels and the settings store what the runner takes, mapped here the way the slot model dropdowns
        // map theirs. Claude Code by ALIAS (CodingAgentCli.ClaudeModelAliases; never a full id, because the user's two
        // organisations serve different catalogs, so an alias is what resolves in whichever serves the call), with "" for
        // Claude Code's own default; the efforts the runner passes on (CodingAgentCli.Efforts), no xhigh or max because
        // every call here is bounded (AiSettings' fields say why); Codex by the slugs its own catalog lists, by name, with
        // "" for the runner's automatic pick. Text that is no option maps to NULL, which changes nothing: the "" a closed
        // Enum hands back for a value it could not show would otherwise read as Claude Code's default, which on the
        // owner's machine is Opus at xhigh, the spend this lane exists to cut.

        // The plain names, nothing said about speed or usage (the owner, 2026-10-09: "for the model names, you dont need to
        // explain them, just Haiku, Sonnet, Opus is fine for the label, the user will know what they are"). The first
        // on-screen walk also found the two long labels cut off in the 177 DIP editor column.
        private static readonly string[][] ClaudeModelChoices =
        {
            new[] { "Haiku", "haiku" },
            new[] { "Sonnet", "sonnet" },
            new[] { "Opus", "opus" },
            new[] { "Claude Code's default", "" },
        };

        // THE WARNING ON THE HAIKU CHOICE (lane feature/cli-followups, BACKLOG N-measure-model-03, the owner's decision of
        // 2026-10-27: "Warn on the Haiku choice"; AI Brain keeps offering Haiku). Lane measure-model ran AI Brain's remark
        // prompt with the stronger no-names rule (N-cli-model-effort-03, part 1 of 2) over 112 synthetic screens per model,
        // two judges reading every remark, on 2026-10-27: with the rule, both judges found a name or private detail read off
        // the screen in 14 of Haiku's 112 remarks (at low effort), 0 of Opus's (at medium and at low) and 1 of Sonnet's (at
        // low); without it 19, 6, 13 and 22. So Haiku is the one choice the rule does not hold, and the card says so where it
        // is chosen. An Info row under the model row, and not the option's text: the option is the plain name by the owner's
        // ruling of 2026-10-09, the first build's longer labels were cut off in the 177 DIP editor column, and no option text
        // of that width holds the figure. Remembrance is left out on purpose: its summaries are meant to name the meeting's
        // participants.
        //
        // Two gates since host 1.8.0 (lane feature/host-abi-180, BACKLOG N-coordinator-02). SettingField.VisibleWhen names
        // the MODEL row, so the note is SHOWN exactly while the dropdown on screen shows Haiku, applied or not, and gone
        // under any other model; until 1.8.0 that was its EnabledWhen, the one condition a row could take, and the note sat
        // on the card greyed under Sonnet and Opus. Its EnabledWhen is now the radio's, like the Claude Code rows around it,
        // so with Codex CLI on screen and Haiku still showing in the greyed Claude Code model row the note greys with that
        // row; with one condition it stayed live there. Refused: gating it on the radio alone, which would show it under
        // Opus; and an Info value that names Haiku only when it is SAVED, which says nothing of a choice on screen until
        // Apply. The layout check lets this row be the one shown only on another row of its card (AiEngineProbe.Layout.cs).

        /// <summary>The Haiku note's gate: the Claude Code model row showing Haiku's label (ClaudeModelChoices).</summary>
        internal const string HaikuNoteWhen = "cliClaudeModel=Haiku";

        /// <summary>What the Haiku note says, with the measured figures (lane feature/cli-followups).</summary>
        internal const string HaikuNote =
            "⚠ Haiku may repeat names and other private details it reads on the screen, though told not to: in a test on 112 " +
            "sample screens (2026-10-27), 14 of its remarks did, against none of Opus's and 1 of Sonnet's.";

        /// <summary>The labels this version's first build showed, read as their alias and never offered, so a value handed
        /// back under one still maps (round 2); without them it would be text that is no option, which changes nothing.</summary>
        private static readonly string[][] FormerClaudeModelLabels =
        {
            new[] { "Haiku (fastest, lightest on usage)", "haiku" },
            new[] { "Opus (most capable, heaviest on usage)", "opus" },
        };

        private static readonly string[][] EffortChoices =
        {
            new[] { "Low", "low" },
            new[] { "Medium", "medium" },
            new[] { "High", "high" },
        };

        /// <summary>The label Codex's automatic pick goes by: the word the runner's no-images sentence names.</summary>
        internal const string CodexAutomaticLabel = "Automatic";

        /// <summary>What this version's first build added to the label of a Codex model the catalog says takes no images.
        /// No label carries it now (the owner, 2026-10-09: "same for codex, simple and short is fine"): the image rule is
        /// the runner's and the brain's (AiBrain.SendsScreenshot), the CLI row and Goes through Codex say what it does, and
        /// the pane explains a refusal when one happens. A value handed back with it still maps to its slug.</summary>
        internal const string FormerCodexNoImagesNote = " (takes no images)";

        /// <summary>The fixed options of a two-column choice list, with the saved value unioned in when it is none of them
        /// (shown as itself, so a value this version does not offer is visible and survives an Apply).</summary>
        private static string[] ChoiceOptions(string[][] choices, string saved)
        {
            var options = new List<string>(choices.Length + 1);
            bool known = false;
            foreach (string[] choice in choices)
            {
                options.Add(choice[0]);
                if (string.Equals(choice[1], saved ?? "", StringComparison.Ordinal)) known = true;
            }
            if (!known && !string.IsNullOrEmpty(saved)) options.Insert(0, saved);
            return options.ToArray();
        }

        private static string ChoiceLabel(string[][] choices, string value)
        {
            foreach (string[] choice in choices)
                if (string.Equals(choice[1], value ?? "", StringComparison.Ordinal)) return choice[0];
            return value ?? "";
        }

        /// <summary>The value for an option's text, or null for text that is no option (which then changes nothing).</summary>
        private static string ChoiceValue(string[][] choices, string label)
        {
            string text = (label ?? "").Trim();
            foreach (string[] choice in choices)
                if (string.Equals(choice[0], text, StringComparison.Ordinal)) return choice[1];
            return null;
        }

        internal static string[] ClaudeModelOptions(string saved) { return ChoiceOptions(ClaudeModelChoices, saved); }
        internal static string ClaudeModelLabel(string alias) { return ChoiceLabel(ClaudeModelChoices, alias); }

        internal static string ClaudeModelForLabel(string label)
        {
            return ChoiceValue(ClaudeModelChoices, label) ?? ChoiceValue(FormerClaudeModelLabels, label);
        }
        internal static string[] EffortOptions(string saved) { return ChoiceOptions(EffortChoices, saved); }
        internal static string EffortLabel(string effort) { return ChoiceLabel(EffortChoices, effort); }
        internal static string EffortForLabel(string label) { return ChoiceValue(EffortChoices, label); }

        /// <summary>The aliases and efforts the rows offer, for the self-test's check that they are the runner's.</summary>
        internal static IEnumerable<string> ClaudeModelValuesForDiagnostics()
        {
            foreach (string[] choice in ClaudeModelChoices) yield return choice[1];
        }

        internal static IEnumerable<string> EffortValuesForDiagnostics()
        {
            foreach (string[] choice in EffortChoices) yield return choice[1];
        }

        /// <summary>
        /// The Codex model dropdown: Automatic, then the models Codex's own catalog lists, by their plain display names
        /// (lowest priority first, as the runner keeps them), no note in any label (round 2: a model that takes no images
        /// said so until then); the saved slug unioned in as itself when the list does not hold it. Registers each
        /// label's slug for <see cref="CodexModelForLabel"/>.
        /// The list is the runner's CACHED one (CachedCodexModels), never fetched here: Load runs on every pane open, a
        /// Claude Code user's included, and a fetch would start Codex for a pane that did not ask about it. It fills when
        /// a Codex call, a Validate on Codex or the card's details for a saved Codex run the pick, and both buttons and an
        /// Apply rebuild the pane.
        /// </summary>
        internal string[] CodexModelOptions(string saved)
        {
            List<CodingAgentCli.CodexModelEntry> listed = _cli == null ? null : _cli.CachedCodexModels();
            var options = new List<string> { CodexAutomaticLabel };
            lock (_modelsLock)
            {
                _codexModelByLabel.Clear();
                _codexModelByFormerLabel.Clear();
                _codexModelByLabel[CodexAutomaticLabel] = "";
                bool savedListed = string.IsNullOrEmpty(saved);
                if (listed != null)
                    foreach (CodingAgentCli.CodexModelEntry entry in listed)
                    {
                        if (entry == null || string.IsNullOrEmpty(entry.Slug)) continue;
                        string label = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.Slug : entry.DisplayName.Trim();
                        if (!entry.TakesImages && !_codexModelByFormerLabel.ContainsKey(label + FormerCodexNoImagesNote))
                            _codexModelByFormerLabel[label + FormerCodexNoImagesNote] = entry.Slug;
                        // Two models a catalog names alike (or one named "Automatic") are told apart by their slugs.
                        if (_codexModelByLabel.ContainsKey(label)) label = label + " · " + entry.Slug;
                        if (_codexModelByLabel.ContainsKey(label)) continue;
                        _codexModelByLabel[label] = entry.Slug;
                        options.Add(label);
                        if (string.Equals(entry.Slug, saved, StringComparison.Ordinal)) savedListed = true;
                    }
                if (!savedListed)
                {
                    // Shown as itself (before the catalog is cached, or a slug it does not list: sent as chosen, F102),
                    // and told apart from a listed model whose name happens to read the same.
                    string savedLabel = _codexModelByLabel.ContainsKey(saved) ? saved + " (chosen)" : saved;
                    _codexModelByLabel[savedLabel] = saved;
                    options.Insert(1, savedLabel);
                }
            }
            return options.ToArray();
        }

        /// <summary>The label <see cref="CodexModelOptions"/> gave this slug at the last Load, or the slug itself.</summary>
        internal string CodexModelLabel(string slug)
        {
            string value = slug ?? "";
            lock (_modelsLock)
                foreach (KeyValuePair<string, string> kv in _codexModelByLabel)
                    if (string.Equals(kv.Value, value, StringComparison.Ordinal)) return kv.Key;
            return value.Length == 0 ? CodexAutomaticLabel : value;
        }

        /// <summary>The slug for a Codex dropdown label ("" for Automatic), or for a label the first 1.5.0 build gave it, or
        /// null for text that is no option.</summary>
        internal string CodexModelForLabel(string label)
        {
            string text = (label ?? "").Trim();
            if (text.Length == 0) return null;
            string slug;
            lock (_modelsLock)
                if (_codexModelByLabel.TryGetValue(text, out slug) || _codexModelByFormerLabel.TryGetValue(text, out slug)) return slug;
            return null;
        }

        /// <summary>Rebuild the four rows' Options in place from the saved values (and Codex's cached list). Called at Init
        /// and at every Load, on the UI thread, before the host reads the Schema.</summary>
        private void RefreshCliChoiceOptions(AiSettings s)
        {
            if (_cliClaudeModelField == null) return;
            _cliClaudeModelField.Options = ClaudeModelOptions(s != null ? s.CliClaudeModel : AiSettings.DefaultClaudeModel);
            _cliClaudeEffortField.Options = EffortOptions(s != null ? s.CliClaudeEffort : AiSettings.DefaultClaudeEffort);
            _cliCodexModelField.Options = CodexModelOptions(s != null ? s.CliCodexModel : AiSettings.DefaultCodexModel);
            _cliCodexEffortField.Options = EffortOptions(s != null ? s.CliCodexEffort : AiSettings.DefaultCodexEffort);
        }

        /// <summary>The model and effort the card SHOWS for <paramref name="agent"/>, applied or not, as the runner takes
        /// them: each row's on-screen option, else the saved value (a row handed over as no option, or not at all).
        /// Validate tests these, as it tests the CLI and the token on screen. Reads the label maps, so it runs on the UI
        /// thread, before Validate's Task.Run.</summary>
        internal void CliChoiceOnScreen(CodingAgentKind agent, IReadOnlyDictionary<string, string> pending,
            out string model, out string effort)
        {
            AiSettings s = _settings ?? new AiSettings();
            model = s.CliModelFor(agent);
            effort = s.CliEffortFor(agent);
            if (pending == null || agent == CodingAgentKind.None) return;
            bool claude = agent == CodingAgentKind.Claude;
            string shown, mapped;
            if (pending.TryGetValue(claude ? "cliClaudeModel" : "cliCodexModel", out shown))
            {
                mapped = claude ? ClaudeModelForLabel(shown) : CodexModelForLabel(shown);
                if (mapped != null) model = mapped;
            }
            if (pending.TryGetValue(claude ? "cliClaudeEffort" : "cliCodexEffort", out shown))
            {
                mapped = EffortForLabel(shown);
                if (mapped != null) effort = mapped;
            }
        }

        /// <summary>"Keep my Claude Code settings out of companion calls" as the pane shows it, applied or not, else as saved
        /// (lane feature/cli-runner-aibrain): text that is no Bool changes nothing, as every Bool row's does.</summary>
        private bool LeaveOutOwnClaudeSettingsOnScreen(IReadOnlyDictionary<string, string> pending)
        {
            AiSettings s = _settings;
            bool value = s != null && s.CliLeaveOutClaudeSettings;
            string shown;
            bool parsed;
            if (pending != null && pending.TryGetValue("cliClaudeSettingsOut", out shown) && bool.TryParse(shown, out parsed)) value = parsed;
            return value;
        }

        /// <summary>The saved choice for <paramref name="agent"/> as the card and the Status card say it: "haiku at low
        /// effort", "Claude Code's default model at low effort", "vision-second at high effort", or Codex's automatic pick and
        /// its effort ("automatic pick (gpt-6.1-sol) at low effort", CodexPickPhrase, the same words in every row since round
        /// 3); a chosen Codex model that takes no images says what Use vision does with it, outside the short form.</summary>
        internal string CliChoicePhrase(CodingAgentKind agent, AiSettings s, CodingAgentCli.CliDetails details, bool shortForm)
        {
            if (s == null || agent == CodingAgentKind.None) return "";
            string model = s.CliModelFor(agent);
            string effort = s.CliEffortFor(agent);
            string at = " at " + (effort.Length > 0 ? effort : CodingAgentCli.DefaultEffort) + " effort";
            if (agent == CodingAgentKind.Claude)
                return (model.Length > 0 ? model : "Claude Code's default model") + at;
            if (model.Length == 0)
                return CodexPickPhrase(details, s.UseVision) + at;
            bool blind = _cli != null && _cli.CodexModelTakesImages(model) == false;
            return model + at + (blind && s.UseVision && !shortForm
                ? " (it takes no images, so with Use vision on its remarks read the screen as text)"
                : "");
        }

        /// <summary>The Codex model chosen in the card is one its own catalog says takes no images, so with Use vision on its
        /// remarks read the screen as text (AiBrain.SendsScreenshot). The test CliChoicePhrase makes, for the card's
        /// "Goes through it" row (review finding F15: that row said a screenshot goes while the remarks sent OCR text).
        /// Unknown is not a no (F102): a slug the cached catalog does not hold gets the screenshot, and is said to.</summary>
        private bool ChosenCodexModelTakesNoImages(AiSettings s, CodingAgentKind agent)
        {
            if (s == null || agent != CodingAgentKind.Codex) return false;
            string model = s.CliModelFor(agent).Trim();
            return model.Length > 0 && _cli != null && _cli.CodexModelTakesImages(model) == false;
        }

        /// <summary>What answered last on this CLI, for the card's CLI row ("; last answered on X at low effort"), or ""
        /// before anything has answered this session: the last REAL call, a remark or an audition sample, never a Validate (round 2: after an unapplied Validate of gpt-5.6-luna the Status
        /// card read "its automatic pick at low effort, last answered on gpt-5.6-luna", as if Luna were the pick; a
        /// Validate's answer is the card's Status row's). Worded by the runner (CodingAgentCliText.LastAnsweredOn),
        /// Remembrance's rows too, so a fallback or an asked-for note is said the same way in every row (review finding
        /// F10: this card's short form had dropped the fallback), and an answer to a call that asked for another model or
        /// effort than the one saved says what that call asked for (F13: "sonnet at high effort, last answered on
        /// claude-opus-5-5" read as a model swap after an Apply, or an audition of a choice on screen). The Status card said
        /// it too until round 3, in a short form, beside a "last remark" that was another call (an audition sample answers
        /// here and is no remark); the card's remark now names its own model (StatusRowLine).</summary>
        private string LastAnsweredPhrase(CodingAgentKind agent, AiSettings s)
        {
            CliAnswer last = _cli == null || agent == CodingAgentKind.None || s == null ? null : _cli.LastAnswered(agent);
            string on = CodingAgentCliText.LastAnsweredOn(agent, last, s == null ? "" : s.CliModelFor(agent),
                s == null ? "" : s.CliEffortFor(agent), true);
            return on.Length == 0 ? "" : "; last answered " + on;
        }

        /// <summary>The card's row for <paramref name="agent"/>, one row per CLI since lane feature/cli-runner-aibrain (BACKLOG
        /// N-cli-model-effort-15; the row for the CLI on screen is live): its version, the model and effort this module's
        /// calls on it run on, and what last answered. The SAVED CLI's details come from the runner's cache, refreshed behind
        /// (CachedDetails); another CLI's are what was last read of it (KeptDetails) and no read is started for it, so a pane
        /// open starts no CLI the user did not choose, as the signed-in rows keep it (CliAccountLine). Until the one row
        /// described the saved CLI whatever the radio showed ("Claude Code: checking..." under Codex on screen, the third
        /// on-screen walk), and said "No CLI in use" on the local slot.</summary>
        private string CliNameLine(CodingAgentKind agent, CodingAgentKind saved, AiSettings s)
        {
            if (agent == CodingAgentKind.None) return "";
            string product = CodingAgents.ProductName(agent);
            bool isSaved = agent == saved;
            CodingAgentCli.CliDetails details = _cli == null ? null : isSaved ? _cli.CachedDetails(agent) : _cli.KeptDetails(agent);
            // "checking…" alone since lane feature/cli-followups: the read it waits for tells the open pane when it lands
            // (CodingAgentCli.DetailsRead), where the row asked the user to reopen the pane.
            if (details == null) return isSaved ? product + ": checking…" : CliNameNotReadYet(agent);
            if (!details.Installed) return CodingAgentCliText.NotInstalledRow(agent);
            string named = product + (details.Version.Length > 0 ? " " + details.Version : "") +
                           (details.Where.Length > 0 ? " (" + details.Where + ")" : "");
            // The model and effort chosen in this card, and the model that last ANSWERED (lane feature/cli-model-effort):
            // until 1.5.0 Claude Code's row said "its default model", which was whatever the user's own setup resolved.
            return named + ", " + CliChoicePhrase(agent, s, details, false) + LastAnsweredPhrase(agent, s);
        }

        /// <summary>Codex's automatic pick as every row says it: "automatic pick (gpt-6.1-sol)", with the screenshot one too
        /// when vision is on and they differ, where the pick is known, and "automatic pick" where it is not (no details read
        /// yet, a catalog that listed none, the audition's header, which reads none). Round 3, the owner's plain-voice rule:
        /// the CLI row said "gpt-6.1-sol, the first model this Codex lists" and the Status card "its automatic pick", two
        /// phrasings of one value, and no row explains what the pick is.</summary>
        internal static string CodexPickPhrase(CodingAgentCli.CliDetails details, bool vision)
        {
            if (details == null || (details.TextModel == null && details.VisionModel == null)) return "automatic pick";
            string text = details.TextModel ?? details.VisionModel;
            string picture = details.VisionModel ?? details.TextModel;
            if (!vision || string.Equals(text, picture, StringComparison.Ordinal))
                return "automatic pick (" + (vision ? picture : text) + ")";
            return "automatic pick (" + text + ", and " + picture + " for a screenshot)";
        }

        /// <summary>What the "signed in as" row of <paramref name="agent"/>, when it is not the saved CLI, says before anything
        /// has read it: the step that reads it, true whichever CLI the radio shows (round 3, the second on-screen walk: "Not
        /// checked yet. Press Validate." stood in Codex's greyed row while Claude Code was chosen, and pressing Validate then
        /// checked Claude Code). "Under" and not "above": the radio is in the AI brain card, beside this one.</summary>
        internal static string CliAccountNotReadYet(CodingAgentKind agent)
        {
            return "Not checked yet. Choose " + CodingAgents.ChoiceLabel(agent) + " under \"Brain runs on\", then press Validate.";
        }

        /// <summary>The CLI row of <paramref name="agent"/>, when it is not the saved CLI, before anything has read it: the
        /// signed-in row's words with the product ahead (lane feature/cli-runner-aibrain), true whichever CLI the radio shows.</summary>
        internal static string CliNameNotReadYet(CodingAgentKind agent)
        {
            return CodingAgents.ProductName(agent) + ": not checked yet. Choose " + CodingAgents.ChoiceLabel(agent) +
                   " under \"Brain runs on\", then press Validate.";
        }

        /// <summary>The card's "signed in as" row for <paramref name="agent"/>, one row per CLI since round 2 (the row for
        /// the CLI on screen is live). The SAVED CLI's comes from the runner's cache, refreshed behind as before
        /// (CachedDetails). Another CLI's is what was last read of it (KeptDetails) and no read is started for it, so that
        /// opening the pane starts no CLI the user did not choose, a Claude Code user's Codex included (the rule
        /// CodexModelOptions keeps for the same reason); a Validate on it reads it, and the rebuild after shows it.</summary>
        private string CliAccountLine(CodingAgentKind agent, CodingAgentKind saved)
        {
            if (agent == CodingAgentKind.None || _cli == null) return "";
            bool isSaved = agent == saved;
            CodingAgentCli.CliDetails details = isSaved ? _cli.CachedDetails(agent) : _cli.KeptDetails(agent);
            if (details == null) return isSaved ? "Checking…" : CliAccountNotReadYet(agent);
            // The CLI row says a saved CLI is not installed; nothing else says it of the other one.
            return details.Installed ? details.SignedIn : isSaved ? "" : CodingAgentCliText.NotInstalledRow(agent);
        }

        /// <summary>The card's "Status" row: the most recent Validate of EITHER CLI this session, which names the CLI it
        /// tested, with when and how long (round 2). It was the saved CLI's alone, so on the first on-screen walk a pending
        /// Codex Validate answered beside the button while the row under it kept the older Claude Code tick: two green
        /// ticks naming different CLIs.</summary>
        private string CliStatusLine()
        {
            string last = _cli == null ? null : _cli.LatestValidation();
            string refusal = _tokenApplyRefusal;
            return (refusal == null ? "" : "✗ Not applied: " + refusal + "  |  ") + (last ?? "Not validated yet. Press Validate.");
        }

        // The reason the last Apply was refused over the sign-in token, shown first on the Status row until the next Apply
        // (BACKLOG N-audit-20261029-05), or null. Written and read on the UI thread (Save, Load).
        private string _tokenApplyRefusal;

        // The reason the last Apply was refused over the cloud API key, shown on the pane's top Status row (StatusRowLine)
        // until the next Apply (BACKLOG N-audit-runner-01), or null; never the key. Written and read on the UI thread.
        // It outlives an abandoned edit as the token's does (N-audit-20261029-06, docs/BLOCKED.md).
        private string _keyApplyRefusal;

        /// <summary>The card's "Goes through" row for <paramref name="agent"/>, one row per CLI since round 2 (the row for
        /// the CLI on screen is live): one plain account of what leaves the machine on this path. The privacy row, so it
        /// must never name the saved CLI's vendor under a radio that shows the other (the first on-screen walk: "Every
        /// remark goes to Anthropic" with Codex chosen).</summary>
        /// <param name="modelTakesNoImages">The Codex model chosen takes no images (ChosenCodexModelTakesNoImages), so with
        /// Use vision on the screen's text goes, as the remarks send it (review finding F15).</param>
        internal static string CliSendsLine(AiSettings s, CodingAgentKind agent, bool modelTakesNoImages)
        {
            string to = agent == CodingAgentKind.None ? "Anthropic (Claude Code) or OpenAI (Codex)" : CodingAgents.Vendor(agent);
            bool vision = s != null && s.UseVision;
            // Said from what a remark SENDS (BACKLOG N-audit-1106-010): AiBrain.DescribeScreenContext puts the front
            // window's title, the title of the window the companion stands on and up to MaximumOtherWindowsDescribed other
            // apps' names into every remark, and AiBrain.ChooseCaptureBounds shoots the companion's whole monitor when the
            // front window is too small or not on it. The row named the persona and the front window's title alone, and
            // "a screenshot of the window". The module self-test pins these words to those two functions.
            return "Every remark goes to " + to + " through it, with your persona, the front window's title, the title of the window " +
                   "the companion stands on and the names of up to " +
                   AiBrain.MaximumOtherWindowsDescribed.ToString(CultureInfo.InvariantCulture) +
                   " other apps open on the companion's monitor: " +
                   (vision && modelTakesNoImages
                       ? "Use vision is on, but the Codex model chosen takes no images, so Ask, the hotkey, the tray row, the random drops and the poke reaction each send the text read off the screen (OCR) instead of a screenshot."
                       : vision
                       ? "Ask, the hotkey, the tray row and the random drops each send a screenshot of the front window, or of the companion's whole monitor when that window is too small or not on it (Use vision is on), and the poke reaction the text read off the screen."
                       : "Ask, the hotkey, the tray row, the random drops and the poke reaction each send the text read off the screen (OCR); with Use vision on, a screenshot instead.") +
                   " The persona auditions go the same way." +
                   // aibrain 1.5.1 (lane feature/cli-home-files): what a Claude Code call leaves out of the user's own setup.
                   (agent == CodingAgentKind.Claude ? " " + CodingAgentCliText.ClaudeOwnSetupLeftOut : "") +
                   // And, with the opt-in saved on, the settings files too and what that drops (lane feature/cli-runner-aibrain).
                   (agent == CodingAgentKind.Claude && s != null && s.CliLeaveOutClaudeSettings
                       ? " " + CodingAgentCliText.ClaudeOwnSettingsFilesLeftOut : "");
        }

        // ---- the Status card (owner, 2026-10-06): one line, true when read ----------------------------------------
        //
        // "On.  |  runs on: Claude Code CLI 2.1.292, opus at medium effort  |  vision: on  |  last remark 14:02 (5.2 s, on
        // claude-opus-5-5)". The first part is BrainStatusLine, unchanged (off, not started and why, standing down for
        // Remembrance); then the engine (on a CLI, since 1.5.0, its model and effort), whether the screen is sent as a
        // picture, and how this session's last remark went, with the model it ran on. One call, the last remark (round 3, the
        // second on-screen walk): until then the runs-on part also said what last answered, which is any real call, an
        // audition sample included, so "last answered on claude-haiku-5-5 ... last remark 22:40" read as one call that was
        // two, and on the local slot the card named a remark the CLI had made. What last answered is the CLI row's to say.
        // Never an account: the CLI card says that.

        private readonly object _remarkSync = new object();
        private DateTime _lastRemarkAt;
        private long _lastRemarkMs = -1;
        private string _lastRemarkFailure;
        private string _lastRemarkModel = "";

        /// <summary>Record how a started turn ended: the time, how long, on failure why (a class, never a message), and the
        /// model the remark ran on (BrainResponse.AnsweredOn, the backend's word for it; null or "" when it did not answer
        /// or the model is not known). Kept with the remark, so a CLI remark still names its CLI model after Local model is
        /// applied. Called from AskCoreAsync on the pool thread; read at Load on the UI thread, hence the lock.</summary>
        internal void RecordRemark(DateTime atLocal, long elapsedMilliseconds, string failure, string answeredOn)
        {
            string model = CodingAgentCli.Displayable(answeredOn);
            lock (_remarkSync)
            {
                _lastRemarkAt = atLocal;
                _lastRemarkMs = elapsedMilliseconds;
                _lastRemarkFailure = failure;
                _lastRemarkModel = failure == null ? model : "";
            }
            // An answer came back and is about to be spoken: the drop's 30 s "AI spoke very recently" guard runs from
            // here as well as from the ask's start (N-audit-1106-124). A turn with no answer said nothing, so it moves
            // nothing; its start already did.
            if (failure == null) Interlocked.Exchange(ref _lastInteractionTicks, UtcNow().Ticks);
            NotifyPaneInfoChanged();
        }

        /// <summary>The pane Init handed the host, for NotifyPaneInfoChanged; null before Init.</summary>
        private OptionsPane _pane;

        /// <summary>
        /// Ask the host to reload this pane's Info rows if it is open (OptionsPane.NotifyInfoChanged, host 1.6.1; lane
        /// feature/cli-runner-aibrain, BACKLOG N-cli-model-effort-07, AI Brain's half): after a remark, an audition and a
        /// Validate, so the Status card's last remark and the CLI rows' "last answered" show what just happened while the
        /// pane stays open. They kept what Load had read until the next rebuild (the walk: "last remark 18:36" 47 s after an
        /// 18:43 answer), the gap the register's "A module cannot push a live value into an open options pane" named and host
        /// 1.6.1 closed. Callable from any thread (the host marshals it); inert while the pane is closed, whose next open
        /// reads the latest values anyway. Load stays what a pane open already ran: cached reads, plus the behind-the-scenes
        /// refreshes CachedDetails and VramStatusLine start when theirs are stale, so a notification never waits on a child
        /// process or the network. Since lane feature/cli-followups the details read CachedDetails starts notifies once when
        /// it lands (CodingAgentCli.DetailsRead, BACKLOG N-remembrance-backlog-01), and the reload that follows finds that
        /// reading fresh and starts none, so no notification starts another. Needs host 1.6.1, whose MinHostVersion the
        /// coordinator sets with this module's version.
        /// </summary>
        private void NotifyPaneInfoChanged()
        {
            OptionsPane pane = _pane;
            if (pane == null) return;
            try { pane.NotifyInfoChanged(); } catch { }
        }

        // The shared Claude Code sign-in (host 1.8.0): the host's store and this module's handler on it, kept so Shutdown
        // removes exactly what Init added.
        private IHostCredentials _sharedSignIn;
        private Action<HostCredentialId, long> _sharedSignInChanged;

        /// <summary>The host's CredentialChanged, on its UI thread: the runner drops its Claude Code readings when the
        /// revision is new to it, and only then does the open pane read afresh (through the host's coalescing InfoChanged
        /// route, which marshals). A module shut down, or a runner gone, does nothing.</summary>
        private void OnSharedSignInChanged(HostCredentialId credential, long revision)
        {
            if (credential != HostCredentialId.ClaudeCodeSignIn) return;
            CodingAgentCli cli = _cli;
            if (_host == null || cli == null) return;
            if (cli.NoteSharedSignInChanged(revision)) NotifyPaneInfoChanged();
        }

        /// <summary>The handler Init added to the host's CredentialChanged, or null: the self-check's view.</summary>
        internal bool SubscribedToSharedSignInForDiagnostics { get { return _sharedSignInChanged != null; } }

        internal string StatusRowLine(AiSettings s, string remembrancePhase)
        {
            string head = BrainStatusLine(s, remembrancePhase);
            if (s == null) return head;
            var parts = new List<string> { head };
            string keyRefusal = _keyApplyRefusal;   // the last Apply refused over the cloud key (N-audit-runner-01)
            if (keyRefusal != null) parts.Add("✗ Not applied: " + keyRefusal);
            parts.Add("runs on: " + RunsOnPhrase(s));
            parts.Add("vision: " + (s.UseVision ? "on" : "off"));
            DateTime at;
            long ms;
            string failure, ranOn;
            lock (_remarkSync)
            {
                at = _lastRemarkAt;
                ms = _lastRemarkMs;
                failure = _lastRemarkFailure;
                ranOn = _lastRemarkModel;
            }
            if (ms < 0) parts.Add("no remark yet this session");
            else if (failure == null)
                parts.Add("last remark " + at.ToString("HH:mm", CultureInfo.InvariantCulture) + " (" +
                          (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s" +
                          (ranOn.Length > 0 ? ", on " + ranOn : "") + ")");
            else
                parts.Add("last ask " + at.ToString("HH:mm", CultureInfo.InvariantCulture) + " had no answer (" + failure + ")");
            return string.Join("  |  ", parts);
        }

        /// <summary>What the brain runs on, as the Status card says it: the CLI and its version, the cloud provider and its
        /// model (and whether the local fallback is on), or the local backend and its model.</summary>
        private string RunsOnPhrase(AiSettings s)
        {
            CodingAgentKind agent = CodingAgents.FromId(s.CliBackend);
            if (agent != CodingAgentKind.None)
            {
                CodingAgentCli.CliDetails details = _cli == null ? null : _cli.CachedDetails(agent);
                string version = details != null && details.Version.Length > 0 ? " " + details.Version : "";
                // The model and effort chosen (feature/cli-model-effort). What last answered is the CLI row's since round 3;
                // the card's last remark names the model it ran on.
                return CodingAgents.ChoiceLabel(agent) + version + ", " + CliChoicePhrase(agent, s, details, true);
            }
            string model = (s.UseVision ? s.VisionModel : s.TextModel) ?? "";
            if (!IsLocalSlot(s))
            {
                string cloudModel = (s.UseVision ? s.CloudVisionModel : s.CloudTextModel) ?? "";
                // The fallback as CreateBrain builds it (LocalFallbackWired, N-audit-1106-122): ticked with a local endpoint
                // that is not on this computer, the brain is cloud-only, and the card says so and why.
                string wiredLocal;
                return "cloud " + (s.Provider ?? "") + (cloudModel.Length > 0 ? " " + cloudModel : "") +
                       (!s.UseLocalFallback ? ""
                           : LocalFallbackWired(s, out wiredLocal) ? ", local fallback on"
                           : ", local fallback off (it needs a local endpoint on this computer)");
            }
            bool ollama = !string.Equals(s.LocalBackendKind, "openai-compat", StringComparison.OrdinalIgnoreCase);
            return "local " + (ollama ? "Ollama" : "OpenAI-compatible server") + (model.Length > 0 ? " " + model : "");
        }

        private IReadOnlyDictionary<string, string> LoadPaneValues()
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            AiSettings s = _settings;
            if (s != null)
            {
                d["enabled"] = s.AiBrainEnabled ? "true" : "false";
                // The Remembrance reason is read from the shared context HERE, at Load (Addendum 1); the rest of the
                // line still comes from the settings alone.
                // Since 1.3.0 the Status card's whole line (StatusRowLine), which begins with BrainStatusLine's answer.
                d["brainStatus"] = StatusRowLine(s, RemembranceBlockingPhase());
                d["companionName"] = s.CompanionName ?? "";
                d["userName"] = s.UserName ?? "";
                d["disposition"] = DispositionNameForId(s.Disposition);
                // Local provider slot (always available; Ollama-native by default, or a generic
                // OpenAI-compatible /v1 server such as llama.cpp/LM Studio).
                d["localBackendKind"] = LocalBackendKindLabelForId(s.LocalBackendKind);
                d["endpoint"] = s.Endpoint ?? "";
                // SNAPSHOT under the lock, FORMAT outside it. The lock guards the two list copies and
                // nothing else: the label formatting below and VramStatusLine stay outside it. (This used
                // to cite VramStatusLine's "blocking model query -- up to a couple of seconds" as the thing
                // kept out of the critical section; that line has been a cached string plus a pool-thread
                // probe since 1.1.11, F064.) Copying two short lists costs nothing and gives the four label
                // reads below a consistent view even if a refresh replaces a list midway.
                ModelListing[] localSnapshot, cloudSnapshot;
                lock (_modelsLock)
                {
                    localSnapshot = _localModels.ToArray();
                    cloudSnapshot = _cloudModels.ToArray();
                }
                d["textModel"] = FormatModelLabel(s.TextModel, localSnapshot);
                d["visionModel"] = FormatModelLabel(s.VisionModel, localSnapshot);
                d["useVision"] = s.UseVision ? "true" : "false";
                d["tesseractPath"] = s.TesseractPath ?? "";
                d["ocrWhen"] = OcrWhenLine;
                d["autoStart"] = s.AutoStartServer ? "true" : "false";
                d["residency"] = ResidencyLabel(s.ModelResidency);
                d["standDownFullscreen"] = s.StandDownForFullscreen ? "true" : "false";
                d["standDownRemembrance"] = s.StandDownForRemembrance ? "true" : "false";
                d["vramStatus"] = VramStatusLine(s);
                // Cloud provider slot.
                // While the cloud is not primary the dropdown names the provider it would use, the one last chosen
                // (feature/cli-backend: "(none)" left the list, since the radio says whether the cloud is used).
                d["cloudProvider"] = CloudProviderLabelForId(string.IsNullOrEmpty(s.Provider) ? RememberedCloudProvider(s) : s.Provider);
                d["cloudEndpoint"] = s.OpenAiBaseUrl ?? "";
                d["cloudTextModel"] = FormatModelLabel(s.CloudTextModel, cloudSnapshot);
                d["cloudVisionModel"] = FormatModelLabel(s.CloudVisionModel, cloudSnapshot);
                d["cloudConsent"] = s.CloudDataConsent ? "true" : "false";
                d["apiKey"] = string.IsNullOrEmpty(s.ApiKey) ? "" : "set";   // cloud-key presence hint; never the plaintext
                d["useLocalFallback"] = s.UseLocalFallback ? "true" : "false";
                d["hotkey"] = s.Hotkey ?? "";
                d["hotkeyStatus"] = HotkeyStatusLine(s.Hotkey, _hotkey);
                // The radio and the CLI card (feature/cli-backend): the CLI row about the SAVED choice, served from the
                // runner's cache and refreshed behind (a pane open never waits on a child process). After Apply the host
                // rebuilds a pane carrying Info rows, so a new choice shows its own rows at once. The "signed in as" and
                // "Goes through" rows are one per CLI, each live while its CLI is on screen (round 2).
                CodingAgentKind cli = CodingAgents.FromId(s.CliBackend);
                d["brainRunsOn"] = BrainRunsOnLabel(s);
                d["cliNameClaude"] = CliNameLine(CodingAgentKind.Claude, cli, s);
                d["cliNameCodex"] = CliNameLine(CodingAgentKind.Codex, cli, s);
                d["cliClaudeSettingsOut"] = s.CliLeaveOutClaudeSettings ? "true" : "false";
                d["cliAccountClaude"] = CliAccountLine(CodingAgentKind.Claude, cli);
                d["cliAccountCodex"] = CliAccountLine(CodingAgentKind.Codex, cli);
                // The saved sign-in token's presence and never the token: the host's Secret box shows "a value is saved".
                // Read only: an old copy's move into the shared store runs on a pool thread (N-audit-20261029-02).
                d["cliToken"] = _cli != null && _cli.ClaudeTokenShowsAsSaved() ? "set" : "";
                // The four model and effort rows (feature/cli-model-effort): their Options first, so the label each value
                // loads as is one the dropdown offers (Codex's labels are registered by the rebuild).
                RefreshCliChoiceOptions(s);
                d["cliClaudeModel"] = ClaudeModelLabel(s.CliClaudeModel);
                d["cliClaudeHaikuNote"] = HaikuNote;
                d["cliClaudeEffort"] = EffortLabel(s.CliClaudeEffort);
                d["cliCodexModel"] = CodexModelLabel(s.CliCodexModel);
                d["cliCodexEffort"] = EffortLabel(s.CliCodexEffort);
                d["cliStatus"] = CliStatusLine();
                d["cliSendsClaude"] = CliSendsLine(s, CodingAgentKind.Claude, false);
                d["cliSendsCodex"] = CliSendsLine(s, CodingAgentKind.Codex, ChosenCodexModelTakesNoImages(s, CodingAgentKind.Codex));
            }
            return d;
        }

        private bool SavePaneValues(IReadOnlyDictionary<string, string> values)
        {
            AiSettings s = _settings;
            if (s == null || values == null) return false;
            _tokenApplyRefusal = null;   // the last Apply's refusal goes with the next Apply (N-audit-20261029-05)
            _keyApplyRefusal = null;     // and the cloud key's (N-audit-runner-01)
            // The Claude sign-in token FIRST, before anything is written onto the live settings: one that is not a token,
            // or cannot be sealed, refuses the whole Apply (nothing saved, the typed values stay on screen, the reason in
            // the log, which never carries the token). Present only when the user typed one; blank keeps the saved one.
            // It is a store of its own, so a cloud key refused below leaves a good token saved; the two cannot meet in
            // one Apply in practice, since the token's row is live only on Claude Code and the cloud card only on the cloud.
            string typedToken;
            if (values.TryGetValue("cliToken", out typedToken) && !string.IsNullOrEmpty(typedToken))
            {
                CodingAgentCli cli = _cli;
                string tokenError = "the module has no CLI runner";
                if (cli == null || !cli.TrySetClaudeToken(typedToken, out tokenError))
                {
                    try { if (_host != null) _host.Log(Info.Id, "sign-in token not stored: " + tokenError); } catch { }
                    // And on the CLI card's Status row (BACKLOG N-audit-20261029-05): the host's dialog says only that the
                    // settings could not be saved, and the reason was in the log alone. The runner's reasons never carry
                    // the token. Cleared by the next Apply.
                    _tokenApplyRefusal = tokenError;
                    NotifyPaneInfoChanged();
                    return false;
                }
            }
            string keyError;
            // Judged on a detached copy BEFORE anything is written onto the live instance (N-burn-aibrain-02):
            // ApplyPaneValues writes every other field before it reaches the key, so a save refused for its key
            // used to leave the live settings carrying the pane's typed values, unsaved and unapplied, until the
            // next Apply or restart. The copy is PendingSettings' (the mapping the pending-aware actions already
            // use), and the live write runs only once the copy has proved the key storable; its own answer is
            // still read, so a key refused between the two calls cannot be dropped silently. One short-circuit,
            // one decision, so a single mutant can defeat it.
            bool storable = PendingSettings(s, values, out keyError) != null && ApplyPaneValues(s, values, out keyError);
            if (!storable)
            {
                // A key was typed and NOT stored: no cloud provider or endpoint to scope it to, or DPAPI refused.
                // Persisting the rest and answering true made the host report a saved pane with the key silently
                // dropped, and the pane's "set" hint then described a key that did not exist (RA-058). Nothing is
                // saved or applied: the host says these settings could not be saved, the typed values stay on
                // screen for the user to fix and press again, and the running brain keeps the saved configuration.
                // The reason goes to the log, the channel the pane's bool cannot carry.
                try { if (_host != null) _host.Log(Info.Id, "api key not stored: " + keyError); } catch { }
                // And on the pane's Status row (BACKLOG N-audit-runner-01), as a refused sign-in token is said on the CLI
                // card's: the host's dialog says only that the settings could not be saved. The top row rather than the CLI
                // card's, which is greyed while the brain runs on the cloud, and the cloud card has no Status row of its own.
                // TrySetApiKey's reasons never carry the key. Cleared by the next Apply.
                _keyApplyRefusal = string.IsNullOrEmpty(keyError) ? "the API key could not be stored." : keyError;
                NotifyPaneInfoChanged();
                return false;
            }
            bool ok = s.SaveWithin(AiSettings.UiSaveBudgetMilliseconds);
            ForgetValidationsOfReplacedChoices(s);
            ApplyState();   // re-apply triggers/backend to reflect the new config
            return ok;
        }

        /// <summary>After an Apply: each CLI's last Validate goes when the model or effort now saved for that CLI is not the
        /// one it tested, so the card's Status row never shows a tick for a choice no longer in use (round 3, the second
        /// on-screen walk: the tick for gpt-6.1-sol at low stayed after GPT-6-Astra at medium was applied, through a close
        /// and a reopen). A choice validated on screen and then applied as it was keeps its tick. On the live settings the
        /// Apply has just written, whether or not the file write succeeded: they are what the next call runs on.</summary>
        private void ForgetValidationsOfReplacedChoices(AiSettings s)
        {
            CodingAgentCli cli = _cli;
            if (cli == null || s == null) return;
            foreach (CodingAgentKind agent in new[] { CodingAgentKind.Claude, CodingAgentKind.Codex })
                cli.ForgetValidationUnlessTested(agent, s.CliModelFor(agent), s.CliEffortFor(agent));
        }

        /// <summary>
        /// Write the pane's values onto <paramref name="s"/>: every field the schema declares, in the order the
        /// cloud key needs (provider and endpoint before the key that is scoped to them). Shared by Save (onto the
        /// live instance) and by the pending-aware actions (onto a detached copy), so an action asked about "what is
        /// on screen" maps the pane exactly as Apply would (RA-055). False, with the reason, when a typed key could
        /// not be stored; every other field is applied regardless.
        /// </summary>
        private bool ApplyPaneValues(AiSettings s, IReadOnlyDictionary<string, string> values, out string keyError)
        {
            keyError = null;
            bool keyStored = true;
            string v;
            bool b;
            if (values.TryGetValue("enabled", out v) && bool.TryParse(v, out b)) s.AiBrainEnabled = b;
            if (values.TryGetValue("companionName", out v)) s.CompanionName = (v ?? "").Trim();
            if (values.TryGetValue("userName", out v)) s.UserName = (v ?? "").Trim();
            if (values.TryGetValue("disposition", out v)) s.Disposition = DispositionIdForName(v);
            // ---- Local provider slot: always present; Ollama-native by default, or a generic
            // OpenAI-compatible /v1 server (llama.cpp/LM Studio/other) via localBackendKind ----
            if (values.TryGetValue("localBackendKind", out v)) s.LocalBackendKind = LocalBackendKindIdForLabel(v);
            if (values.TryGetValue("endpoint", out v) && !string.IsNullOrWhiteSpace(v)) s.Endpoint = v.Trim();
            if (values.TryGetValue("textModel", out v) && !string.IsNullOrWhiteSpace(v)) s.TextModel = ResolveModelId(v);
            if (values.TryGetValue("visionModel", out v) && !string.IsNullOrWhiteSpace(v)) s.VisionModel = ResolveModelId(v);
            if (values.TryGetValue("useVision", out v) && bool.TryParse(v, out b)) s.UseVision = b;
            // Blank is meaningful here (= auto-detect), so unlike endpoint/model this one accepts an empty
            // value rather than treating it as "leave unchanged".
            if (values.TryGetValue("tesseractPath", out v)) s.TesseractPath = (v ?? "").Trim();
            if (values.TryGetValue("autoStart", out v) && bool.TryParse(v, out b)) s.AutoStartServer = b;
            if (values.TryGetValue("residency", out v)) s.ModelResidency = ResidencyFromLabel(v);
            if (values.TryGetValue("standDownFullscreen", out v) && bool.TryParse(v, out b)) s.StandDownForFullscreen = b;
            if (values.TryGetValue("standDownRemembrance", out v) && bool.TryParse(v, out b)) s.StandDownForRemembrance = b;
            // ---- Cloud provider slot ----
            // Switching the cloud provider prefills its preset endpoint (the stale endpoint field is ignored
            // on a switch); "(none)" clears the cloud selection (local-only); keeping the provider honors an
            // edited cloud endpoint. Reuses the unchanged SelectProviderEndpoint/UpdateSelectedProviderEndpoint.
            // ---- Brain runs on (feature/cli-backend, mockup AB2), decided before the cloud dropdown is read ----
            // A CLI wins over both slots and leaves them as they were, so choosing either again restores it. "Local model"
            // clears the cloud primary and remembers which provider the dropdown names. "Cloud provider", and a pane that
            // hands over no radio at all (an older caller), let the dropdown choose, as it always did; its legacy
            // "(none)" still means local for such a caller, and under "Cloud provider" means the remembered provider.
            // The cloud base URL as Load showed it (LoadPaneValues: s.OpenAiBaseUrl), read before a provider switch below
            // replaces it, so a field the user EDITED can be told from the stale one a switch ignores (N-audit-1106-011).
            string shownCloudEndpoint = (s.OpenAiBaseUrl ?? "").Trim();
            string runsOn = null;
            if (values.TryGetValue("brainRunsOn", out v)) runsOn = BrainRunsOnIdForLabel(v);   // null: no option, no change
            if (runsOn != null)
                s.CliBackend = CodingAgents.FromId(runsOn) != CodingAgentKind.None ? runsOn : "";
            bool cloudProviderChanged = false;
            if (string.Equals(runsOn, RunsOnLocalId, StringComparison.Ordinal))
            {
                string onScreen;
                string named = values.TryGetValue("cloudProvider", out onScreen) ? CloudProviderIdForLabel(onScreen) : "";
                if (!string.IsNullOrEmpty(s.Provider)) s.LastCloudProvider = s.Provider;
                // Stored only when the dropdown says something Load did not show (lane feature/cli-runner-aibrain, BACKLOG
                // N-cli-model-effort-11): with no provider saved, Load shows RememberedCloudProvider, which is "openai" for an
                // install that never chose, so every Local model Apply wrote "LastCloudProvider": "openai", a choice nobody
                // made, and a later change of that fallback would not have reached such an install. Compared with what Load
                // shows from these same settings, so a provider picked in the dropdown while Local model is chosen is kept.
                else if (named.Length > 0 && !string.Equals(named, RememberedCloudProvider(s), StringComparison.Ordinal))
                    s.LastCloudProvider = named;
                s.Provider = "";
            }
            else if (CodingAgents.FromId(runsOn) != CodingAgentKind.None)
            {
                // A CLI: the slot underneath stays exactly as it was.
            }
            else if (values.TryGetValue("cloudProvider", out v))
            {
                string newProvider = CloudProviderIdForLabel(v);
                if (newProvider.Length == 0 && string.Equals(runsOn, RunsOnCloudId, StringComparison.Ordinal))
                    newProvider = RememberedCloudProvider(s);
                cloudProviderChanged = !string.Equals(newProvider, s.Provider ?? "", StringComparison.OrdinalIgnoreCase);
                if (string.IsNullOrEmpty(newProvider))
                    s.Provider = "";   // "(none)" -> local-only; leaves the remembered cloud endpoint intact
                else
                    s.SelectProviderEndpoint(newProvider, cloudProviderChanged);
            }
            if (string.Equals(runsOn, RunsOnCloudId, StringComparison.Ordinal) && string.IsNullOrEmpty(s.Provider))
            {
                // "Cloud provider" chosen with no dropdown value handed over: the remembered provider, so the radio's
                // choice is never stored as the local slot.
                s.SelectProviderEndpoint(RememberedCloudProvider(s), true);
                cloudProviderChanged = true;
            }
            // A switch to "custom" with a base URL typed in the same Apply keeps the typed URL (BACKLOG N-audit-1106-011).
            // A switch otherwise ignores the field, which still shows the OLD provider's URL; for custom that loaded the
            // remembered custom URL, empty the first time, so the typed one was dropped and a key typed beside it refused
            // the whole Apply ("Select a provider and valid endpoint"). Honoured only when it differs from what Load
            // showed: the field left as it was is the stale URL, and the remembered custom one still wins over it. A
            // preset provider keeps its prefill on a switch, as the comment above says.
            string typedCloudEndpoint = values.TryGetValue("cloudEndpoint", out v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
            bool typedOverSwitch = cloudProviderChanged && typedCloudEndpoint != null &&
                string.Equals(s.Provider, "custom", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(typedCloudEndpoint, shownCloudEndpoint, StringComparison.Ordinal);
            if ((!cloudProviderChanged || typedOverSwitch) && !string.IsNullOrEmpty(s.Provider) && typedCloudEndpoint != null)
                s.UpdateSelectedProviderEndpoint(typedCloudEndpoint);
            // Cloud models are optional (empty = unset), so unlike the local models they may be cleared.
            if (values.TryGetValue("cloudTextModel", out v)) s.CloudTextModel = ResolveModelId((v ?? "").Trim());
            if (values.TryGetValue("cloudVisionModel", out v)) s.CloudVisionModel = ResolveModelId((v ?? "").Trim());
            if (values.TryGetValue("cloudConsent", out v) && bool.TryParse(v, out b)) s.CloudDataConsent = b;
            // Secret: only present when the user typed a new key; scoped to the CURRENT cloud provider +
            // endpoint (set just above), so it must run after the provider/endpoint fields. Its answer is the
            // method's: a false here and its reason used to be discarded (RA-058).
            if (values.TryGetValue("apiKey", out v) && !string.IsNullOrEmpty(v)) keyStored = s.TrySetApiKey(v, out keyError);
            // ---- The CLI card's model and effort rows (feature/cli-model-effort) ----
            // All four whichever CLI is chosen: a greyed row is still collected and keeps its value, as every greyed
            // card's does. A row handed over as no option's text maps to null and changes nothing (see
            // ClaudeModelChoices), so a value the dropdown could not show is never replaced by Claude Code's default.
            string chosen;
            if (values.TryGetValue("cliClaudeModel", out v) && (chosen = ClaudeModelForLabel(v)) != null) s.CliClaudeModel = chosen;
            if (values.TryGetValue("cliClaudeEffort", out v) && (chosen = EffortForLabel(v)) != null) s.CliClaudeEffort = chosen;
            if (values.TryGetValue("cliCodexModel", out v) && (chosen = CodexModelForLabel(v)) != null) s.CliCodexModel = chosen;
            if (values.TryGetValue("cliCodexEffort", out v) && (chosen = EffortForLabel(v)) != null) s.CliCodexEffort = chosen;
            // The settings opt-in (lane feature/cli-runner-aibrain), collected whichever CLI is chosen, as every greyed row is.
            if (values.TryGetValue("cliClaudeSettingsOut", out v) && bool.TryParse(v, out b)) s.CliLeaveOutClaudeSettings = b;
            // ---- Fallback + triggers ----
            if (values.TryGetValue("useLocalFallback", out v) && bool.TryParse(v, out b)) s.UseLocalFallback = b;
            if (values.TryGetValue("hotkey", out v) && !string.IsNullOrWhiteSpace(v)) s.Hotkey = v.Trim();
            return keyStored;
        }

        // Disposition enum: the pane shows the friendly Name, the setting stores the Id. The catalog itself
        // (curated characters, each a complete tone+voice instruction) lives in Dispositions.cs, shared with
        // the runtime prompt builder.
        private static string[] DispositionNames()
        {
            var names = new List<string>(Dispositions.All.Length);
            foreach (Dispositions.Disposition d in Dispositions.All) names.Add(d.Name);
            return names.ToArray();
        }
        private static string DispositionNameForId(string id)
        {
            foreach (Dispositions.Disposition d in Dispositions.All)
                if (string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)) return d.Name;
            foreach (Dispositions.Disposition d in Dispositions.All)
                if (string.Equals(d.Id, Dispositions.DefaultId, StringComparison.OrdinalIgnoreCase)) return d.Name;
            return "";
        }
        private static string DispositionIdForName(string name)
        {
            foreach (Dispositions.Disposition d in Dispositions.All)
                if (string.Equals(d.Name, name, StringComparison.Ordinal)) return d.Id;
            return Dispositions.DefaultId;
        }

        // Tray-item icons (TrayItem.IconPng): read once at Init from the module's own embedded PNGs, so the
        // base can show them without the ABI depending on System.Drawing. Null on any failure -- a
        // missing/malformed icon must never break the tray item, which is ModuleKit's contract too.
        private static byte[] LoadIconResource(string fileName)
        {
            return EmbeddedResources.LoadBytes(typeof(AiBrainModule).Assembly, fileName);
        }

        // Cloud-provider dropdown (schema v2): only the CLOUD selectors, with a friendly "(none)" for the
        // empty (local-only) value. The dropdown shows the label; the setting stores the id ("" for none).
        // The local presets (ollama/lmstudio/llamacpp) are intentionally NOT offered — the local slot is the
        // fixed Endpoint field now, not a Provider choice.
        private static string[] CloudProviderLabels()
        {
            // "(none)" left the list in 1.3.0 (mockup AB2): "Brain runs on" says whether the cloud is used. The label is
            // still READ (CloudProviderIdForLabel), so an older caller that hands it over still means local.
            return new[] { "openai", "openrouter", "custom" };
        }
        private static string CloudProviderLabelForId(string id)
        {
            switch ((id ?? "").Trim().ToLowerInvariant())
            {
                case "openai": return "openai";
                case "openrouter": return "openrouter";
                case "custom": return "custom";
                default: return "openai";   // "" / legacy local id / unknown: the dropdown has no "(none)" any more
            }
        }
        private static string CloudProviderIdForLabel(string label)
        {
            switch ((label ?? "").Trim().ToLowerInvariant())
            {
                case "openai": return "openai";
                case "openrouter": return "openrouter";
                case "custom": return "custom";
                default: return "";   // "(none)" or anything unrecognized -> local-only
            }
        }

        // Local-backend dropdown: which protocol the LOCAL slot speaks (see AiSettings.LocalBackendKind).
        // Only two choices, so a straight label<->id mapping (no "none" case — local is always available).
        private const string OllamaNativeLabel = "Ollama (native)";
        private const string LocalCompatLabel = "Generic OpenAI-compatible (llama.cpp / LM Studio / other)";
        private static string[] LocalBackendKindLabels()
        {
            return new[] { OllamaNativeLabel, LocalCompatLabel };
        }
        private static string LocalBackendKindLabelForId(string id)
        {
            return string.Equals(id, "openai-compat", StringComparison.OrdinalIgnoreCase)
                ? LocalCompatLabel : OllamaNativeLabel;
        }
        private static string LocalBackendKindIdForLabel(string label)
        {
            return string.Equals((label ?? "").Trim(), LocalCompatLabel, StringComparison.OrdinalIgnoreCase)
                ? "openai-compat" : "ollama";
        }

        // ---- Model-picker dropdowns (local + cloud text/vision) --------------------------------------

        /// <summary>
        /// Formats a model id into its dropdown label — <c>"SIZE · id · uncensored"</c>, with the size
        /// prefix present only when <paramref name="models"/> has a listing for this id with a known
        /// <see cref="ModelListing.SizeBytes"/> (a real value from Ollama's own "size" field — a solid proxy
        /// for VRAM/weight footprint; the generic OpenAI-compatible list has no such metadata, so cloud/
        /// openai-compat entries never get a size prefix) and the uncensored suffix only when
        /// <see cref="AiModelPolicy.LooksUncensored"/> matches. Registers the (label, id) pair into
        /// <see cref="_modelIdByLabel"/> as a side effect so <see cref="ResolveModelId"/> can reverse it —
        /// a variable-length size prefix can't be recovered by a fixed string pattern the way the old
        /// suffix-only scheme could.
        /// </summary>
        private string FormatModelLabel(string id, IReadOnlyList<ModelListing> models)
        {
            if (string.IsNullOrEmpty(id)) return "";
            long? size = null;
            if (models != null)
                foreach (ModelListing m in models)
                    if (m != null && string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
                    {
                        size = m.SizeBytes;
                        break;
                    }
            var parts = new List<string>(3);
            if (size.HasValue) parts.Add(FormatSize(size.Value));
            parts.Add(id);
            if (AiModelPolicy.LooksUncensored(id)) parts.Add("uncensored");
            string label = string.Join(" · ", parts);
            lock (_modelsLock) _modelIdByLabel[label] = id;
            return label;
        }

        // Look up a label the pane returned back to id (registered by FormatModelLabel). A label that was
        // never produced by FormatModelLabel this session (shouldn't normally happen — Load always runs
        // before Save) falls back to treating it as a raw id, so a save is never silently lost.
        private string ResolveModelId(string label)
        {
            string id;
            lock (_modelsLock)
                if (!string.IsNullOrEmpty(label) && _modelIdByLabel.TryGetValue(label, out id)) return id;
            return label ?? "";
        }

        // A rough, human-scannable VRAM/weight-footprint size: whole MB under 1GB, one-decimal GB above.
        // Decimal (1000-based) units, matching the common informal convention for a plain "GB"/"MB" label.
        private static string FormatSize(long bytes)
        {
            const double MB = 1_000_000.0;
            const double GB = 1_000_000_000.0;
            if (bytes < 0) return "";
            return bytes >= GB
                ? (bytes / GB).ToString("0.0", CultureInfo.InvariantCulture) + "GB"
                : Math.Round(bytes / MB).ToString(CultureInfo.InvariantCulture) + "MB";
        }

        /// <summary>
        /// Builds one dropdown's Options: every listed model (or only vision-capable ones when
        /// <paramref name="visionOnly"/> — the UNION of what the backend reported and the
        /// <see cref="AiModelPolicy.LooksVisionCapable"/> heuristic, because Ollama's /api/tags omits
        /// "vision" for some models that have it), tagged/sorted so uncensored-leaning
        /// models (<see cref="AiModelPolicy.LooksUncensored"/> — an advisory for personas that need a model
        /// to actually comply, e.g. Samuel/Triumph; never a hard filter) come first, each labeled with its
        /// known size (see <see cref="FormatModelLabel"/>) when available. SAFETY INVARIANT: the
        /// currently-saved value is always unioned in (labeled the same way), even if the fetch hasn't run
        /// yet, came back empty, or doesn't cover it — the pane's Enum dropdown is a closed, non-editable
        /// ComboBox (see PaneView.Build), so a value missing from Options would show nothing selected and a
        /// save would silently blank the field.
        /// </summary>
        internal string[] BuildModelOptions(IReadOnlyList<ModelListing> models, string currentValue, bool visionOnly)
        {
            var uncensoredLabels = new List<string>();
            var otherLabels = new List<string>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (models != null)
                foreach (ModelListing model in models)
                {
                    // Contains, NOT Add. seenIds is what the union guard at the bottom consults to decide
                    // whether the saved value still needs inserting, so an id must not count as "already
                    // offered" until it has survived the vision filter below. Marking it here meant a saved
                    // vision model the filter rejects was neither listed NOR unioned back in -- and the
                    // dropdown is a closed ComboBox, so it showed nothing selected and the next save wrote
                    // the blank. That is exactly what the SAFETY INVARIANT above says cannot happen.
                    if (model == null || string.IsNullOrEmpty(model.Id) || seenIds.Contains(model.Id)) continue;
                    // UNION, not fallback. `??` only fires when the backend reported nothing, and
                    // Ollama's /api/tags reports a capabilities array that is INCOMPLETE for the Gemma
                    // family. Measured 2026-09-10 on one machine:
                    //
                    //   gemma3:4b              /api/show: completion,vision   /api/tags: completion
                    //   gemma4:26b             /api/show: completion,vision,… /api/tags: completion,…
                    //   mistral-small3.2:24b   /api/show: completion,vision,… /api/tags: vision,…
                    //
                    // So VisionFromCapabilities saw ["completion"], correctly returned false rather than
                    // null, and `??` treated an incomplete report as authoritative -- which hid the
                    // RECOMMENDED vision model from its own dropdown, while the "gemma3" name marker that
                    // exists for precisely this case was never consulted.
                    //
                    // Re-measured 2026-09-30 on Ollama 0.34.4: /api/tags and /api/show AGREE for gemma3:4b,
                    // gemma4:12b and gemma4:26b, so the under-report belongs to older servers. The union stays
                    // here because such a server may still be in use and a hidden model is the worse failure;
                    // the ASK trusts a reported false (AiModelPolicy.ChooseModel, F102 and R-020).
                    //
                    // The asymmetry decides the direction: a false positive is visible and recoverable
                    // (the user picks a model that cannot see, and changes it), while a false negative
                    // hides a working model with no way to discover it exists. /api/show would be
                    // authoritative but costs one request per model on every pane open; revisit if the
                    // name markers ever go stale enough to matter.
                    bool isVision = AiModelPolicy.IsVisionCapable(model.Id, model.Vision);
                    if (visionOnly && !isVision) continue;
                    seenIds.Add(model.Id);
                    (AiModelPolicy.LooksUncensored(model.Id) ? uncensoredLabels : otherLabels).Add(FormatModelLabel(model.Id, models));
                }
            var result = new List<string>(uncensoredLabels.Count + otherLabels.Count + 1);
            result.AddRange(uncensoredLabels);
            result.AddRange(otherLabels);
            if (!string.IsNullOrEmpty(currentValue) && seenIds.Add(currentValue))
                result.Insert(0, FormatModelLabel(currentValue, models));
            return result.ToArray();
        }

        /// <summary>
        /// The verdict half of "Test connection", separate from the I/O so it can be asserted with no
        /// server at all.
        ///
        /// An empty reply is a FAILURE, and that is the whole point. The caller used to discard the
        /// reply and report a green tick, so what it proved was that nothing threw -- and neither backend
        /// throws on a 200 carrying no content: OpenAiCompatBackend.ChatAsync returns "" when the choices
        /// array is missing or empty, and OllamaClient.ChatAsync has the same shape. A model id the
        /// provider does not serve, an exhausted quota and a moderation refusal all land there, and all
        /// three were reported as "connected".
        /// </summary>
        internal static string TestConnectionVerdict(string reply, string model, long elapsedMilliseconds)
        {
            if (string.IsNullOrWhiteSpace(reply))
                return "✗ " + model + " answered with nothing — check the model id, the quota, and whether the provider refused.";
            return "✓ connected · " + model + " OK " +
                   (elapsedMilliseconds / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "s";
        }

        /// <summary>
        /// Rebuild the four model dropdowns' Options IN PLACE on the retained SettingField objects (the only
        /// way a refresh becomes visible to the pane — Schema itself is never rebuilt; PaneView re-reads
        /// Options fresh on each rebuild triggered by a PaneAction's ReloadPaneAfter). Called once at Init
        /// (the caches start empty, so this just seeds the current-value safety net) and again at the end of
        /// each "Refresh ... models" action.
        /// </summary>
        private void RefreshModelFieldOptions()
        {
            AiSettings s = _settings;
            lock (_modelsLock)
            {
                _textModelField.Options = BuildModelOptions(_localModels, s != null ? s.TextModel : "", false);
                _visionModelField.Options = BuildModelOptions(_localModels, s != null ? s.VisionModel : "", true);
                _cloudTextModelField.Options = BuildModelOptions(_cloudModels, s != null ? s.CloudTextModel : "", false);
                _cloudVisionModelField.Options = BuildModelOptions(_cloudModels, s != null ? s.CloudVisionModel : "", true);
            }
        }

        private static int CountUncensored(IReadOnlyList<ModelListing> models)
        {
            int count = 0;
            if (models != null)
                foreach (ModelListing m in models)
                    if (m != null && AiModelPolicy.LooksUncensored(m.Id)) count++;
            return count;
        }

        /// <summary>
        /// The status line of a "Refresh ... models" press. An empty list is named for its CAUSE (RA-059): both
        /// ListModelsAsync implementations fold every failure into an empty list by contract, because the brain
        /// reads empty as "unknown, do not complain", so an answered 401 read here as "No models found at <url>"
        /// and sent the user to check the URL rather than the key. An answered status gets F107's wording, the
        /// line "Test connection" gives for the same answer; a transport failure says not reachable; only a
        /// listing that answered and was empty says no models.
        /// </summary>
        internal static string ModelListStatus(IReadOnlyList<ModelListing> models, string target, Exception listingFailure)
        {
            if (models == null || models.Count == 0)
            {
                AiBackendHttpException answered = listingFailure as AiBackendHttpException;
                if (answered != null) return DescribeHttpFailure(answered, target);
                if (listingFailure != null)
                    return "✗ Not reachable at " + target + " (" + AiBrain.DescribeError(listingFailure) + ")";
                return "✗ No models found at " + target;
            }
            int uncensoredCount = CountUncensored(models);
            return "✓ " + models.Count.ToString(CultureInfo.InvariantCulture) + " model(s) found" +
                (uncensoredCount > 0
                    ? " (" + uncensoredCount.ToString(CultureInfo.InvariantCulture) + " tagged uncensored)"
                    : "");
        }

        /// <summary>"Refresh local models" pane action: lists whatever the LOCAL slot's configured backend
        /// reports (Ollama's real capabilities, or the generic /v1 id-only list for openai-compat), caches
        /// it, and rebuilds the local text/vision dropdowns from it.</summary>
        private Task<string> RefreshLocalModelsAsync()
        {
            return RefreshLocalModelsAsync(_settings);
        }

        /// <param name="s">The settings listed against: the saved ones, or the pane's pending copy (N-audit-1106-009).</param>
        private async Task<string> RefreshLocalModelsAsync(AiSettings s)
        {
            if (s == null) return "✗ No settings.";
            string normalized, error;
            if (!AiEndpointPolicy.TryNormalize(s.Endpoint, out normalized, out error))
                return "✗ " + error;
            TimeSpan timeout = TimeSpan.FromSeconds(Math.Max(10, Math.Min(120, s.TimeoutSeconds)));
            try
            {
                IReadOnlyList<ModelListing> models;
                Exception listingFailure = null;
                Func<AiSettings, string, bool, ICompanionBrainBackend> seam = ListingBackendForDiagnostics;
                using (ICompanionBrainBackend backend = seam != null ? seam(s, normalized, true) : BuildLocalBackend(s, normalized, timeout))
                {
                    models = await ListBackendModelsAsync(backend, CancellationToken.None).ConfigureAwait(false)
                             ?? (IReadOnlyList<ModelListing>)new List<ModelListing>();
                    IModelListingStatus status = backend as IModelListingStatus;
                    if (status != null) listingFailure = status.LastListingFailure;   // RA-059
                }
                // One critical section: swapping the list and rebuilding the dropdowns from it is a
                // single logical update, so a concurrent cloud refresh cannot read a half-replaced list.
                lock (_modelsLock)
                {
                    _localModels.Clear();
                    _localModels.AddRange(models);
                    RefreshModelFieldOptions();
                }
                // The live brain re-lists its own backend too, so the pane and the brain agree about what is
                // installed: a model pulled mid-session stayed "missing" to the brain until the next Apply (F071).
                _ = _session.RefreshInventoryAsync(_lifetime.Token);
                return ModelListStatus(models, normalized, listingFailure);
            }
            catch (Exception ex) { return "✗ " + ex.Message; }
        }

        /// <summary>"Refresh cloud models" pane action: lists the configured cloud endpoint's models
        /// (generic /v1, id-only), caches it, and rebuilds the cloud text/vision dropdowns from it.</summary>
        private Task<string> RefreshCloudModelsAsync()
        {
            return RefreshCloudModelsAsync(_settings);
        }

        /// <param name="s">The settings listed against: the saved ones, or the pane's pending copy (N-audit-1106-009).</param>
        private async Task<string> RefreshCloudModelsAsync(AiSettings s)
        {
            if (s == null) return "✗ No settings.";
            if (string.IsNullOrEmpty(s.Provider)) return "✗ Select a cloud provider first.";
            string normalized, error;
            if (!AiEndpointPolicy.TryNormalize(s.OpenAiBaseUrl, out normalized, out error))
                return "✗ " + error;
            TimeSpan timeout = TimeSpan.FromSeconds(Math.Max(10, Math.Min(120, s.TimeoutSeconds)));
            try
            {
                IReadOnlyList<ModelListing> models;
                Exception listingFailure = null;
                Func<AiSettings, string, bool, ICompanionBrainBackend> seam = ListingBackendForDiagnostics;
                using (ICompanionBrainBackend backend = seam != null ? seam(s, normalized, false) : new OpenAiCompatBackend(normalized, s.ApiKey, timeout))
                {
                    models = await ListBackendModelsAsync(backend, CancellationToken.None).ConfigureAwait(false)
                             ?? (IReadOnlyList<ModelListing>)new List<ModelListing>();
                    IModelListingStatus status = backend as IModelListingStatus;
                    if (status != null) listingFailure = status.LastListingFailure;   // RA-059
                }
                lock (_modelsLock)
                {
                    _cloudModels.Clear();
                    _cloudModels.AddRange(models);
                    RefreshModelFieldOptions();
                }
                _ = _session.RefreshInventoryAsync(_lifetime.Token);   // as above (F071)
                return ModelListStatus(models, normalized, listingFailure);
            }
            catch (Exception ex) { return "✗ " + ex.Message; }
        }

        /// <summary>Tray toggle: flip the module's own AiBrainEnabled, persist, and (re)build the brain.</summary>
        private void ToggleEnabled()
        {
            AiSettings s = _settings;
            if (s == null) return;
            s.AiBrainEnabled = !s.AiBrainEnabled;
            // SAYS SO WHEN IT FAILS. This was `try { s.Save(); } catch { }`, which discarded both the
            // return value and the exception -- so a toggle that did not persist looked exactly like one
            // that did, and came back on the next launch with no explanation. That matters more now the
            // budget is bounded: a contended save can legitimately return false.
            bool persisted;
            try { persisted = s.SaveWithin(AiSettings.UiSaveBudgetMilliseconds); }
            catch (Exception ex)
            {
                persisted = false;
                if (_host != null) _host.Log(Info.Id, "AI toggle not saved: " + ex.GetType().Name);
            }
            if (!persisted && _host != null)
                _host.Log(Info.Id, "AI toggle applied for this session but NOT saved; it will revert on restart");
            ApplyState();
        }

        private void OnPetSeen(ICompanion pet) { if (pet != null) { _lastPet = pet; NotePetSeen(pet); } }
        private void OnPetPoked(PokeInfo info) { if (info != null && info.Pet != null) { _lastPet = info.Pet; NotePetSeen(info.Pet); } }

        // Every companion seen (spawned, landed or poked), most recent last, bounded; UI thread only, like _lastPet. The
        // hotkey, the tray row and the live audition anchor on _lastPet, and once that ONE companion was removed they
        // refused "no companion" with others still on screen, until another spawned, landed or was poked (BACKLOG
        // N-audit-1106-123). The host's ABI lists no companions (IsCompanionAlive is its one question), so the module
        // keeps what it has seen; a companion that has done none of the three since this module loaded stays unknown.
        private readonly List<ICompanion> _seenPets = new List<ICompanion>();
        private const int SeenPetsKept = 32;

        private void NotePetSeen(ICompanion pet)
        {
            _seenPets.Remove(pet);
            _seenPets.Add(pet);
            if (_seenPets.Count > SeenPetsKept) _seenPets.RemoveAt(0);
        }

        /// <summary>When the remembered companion has gone, the most recently seen one still on screen takes its place,
        /// and the ones found gone are forgotten. Called where _lastPet is about to be read for an ask with no companion
        /// of its own.</summary>
        private void ReanchorIfGone(IHost host)
        {
            ICompanion last = _lastPet;
            if (host == null || (last != null && host.IsCompanionAlive(last))) return;
            for (int i = _seenPets.Count - 1; i >= 0; i--)
            {
                ICompanion candidate = _seenPets[i];
                if (candidate != null && host.IsCompanionAlive(candidate)) { _lastPet = candidate; return; }
                _seenPets.RemoveAt(i);
            }
        }

        /// <summary>
        /// Drop responder, and since 1.2.3 the ONLY schedule for unprompted commentary: the host's global
        /// "Randomly drop a fortune / insight" setting drives this, and the module no longer runs a timer of
        /// its own. When the brain is enabled this takes the tick as an AI insight (returns handled, so
        /// Fortunes stays quiet); otherwise it declines and a local fortune speaks.
        /// </summary>
        private bool OnDrop(ICompanion pet)
        {
            if (!_session.Enabled) return false;
            // Decline if the AI spoke very recently (a hotkey ask landing just before a drop), so the user
            // gets a fortune rather than two model answers back to back. This is the one piece of the old
            // idle-loop suppression worth keeping, and declining is strictly better than going silent
            // because the responder chain falls through to Fortunes.
            if ((UtcNow() - new DateTime(Interlocked.Read(ref _lastInteractionTicks), DateTimeKind.Utc)).TotalSeconds < 30) return false;
            // Don't load several GB of VRAM next to a game that already owns it. Declining is exactly right
            // here rather than going silent: the responder chain falls through to Fortunes, so the pet still
            // says something, it just says something free. Only on the local slot since 1.4.0: a CLI or a cloud
            // provider loads nothing here, and whether this companion can be SEEN is Ask's per-companion question.
            if (GpuGuardBlocks()) return false;
            // The stand-down's second reason (lane feature/aibrain-standdown, 1.2.0): Remembrance running a local model.
            // Declined the same silent way, so Fortunes speaks instead, and with nothing released, because AI Brain's
            // model can be the very one Remembrance is using (RemembranceBlockingPhase).
            if (RemembranceBlockingPhase() != null) return false;
            // allowVision: TRUE, deliberately, and pinned by the module self-test. A drop is unprompted
            // commentary, and with UseVision on it is a vision turn exactly like the hotkey and the tray row:
            // the owner's decision of 2026-09-29 (BUG-010, docs/ISSUES-post-1.0.0.md) is that vision, when
            // enabled, applies to every remark, because the screen is what the remark is about. The audit
            // proposed `false` here to match a label written for the module's OLD idle loop; the label was
            // what changed. Only the poke stays text-only, and OnPokeReaction says why.
            return Ask(pet, true);
        }

        // ---- the fullscreen stand-down: two questions since 1.4.0 (lane feature/fullscreen-per-monitor) ----
        //
        // Until 1.3.3 one check, FullscreenBlocked, declined every remark on every engine whenever a fullscreen window
        // existed on ANY monitor, on two premises: a model loading beside a game can take it down, and the companion is
        // hidden during a game anyway. The first is true of the local model only. The second is true of one monitor
        // only: with a game on one screen the companion moves to a free one and is in plain view, and the owner pressed
        // Ctrl+Alt+P at it on 2026-10-07, on Claude Code, and got nothing (the log said "ask declined: fullscreen
        // stand-down"). So the two premises are two questions now. GpuGuardBlocks: is a game running while this would
        // run the LOCAL model (the switch governs it, nothing else does)? CompanionStoodDown: can the user see the
        // companion this turn belongs to (the host's own per-companion answer, every engine, no switch)?

        /// <summary>Whether a fullscreen app is running and the switch says to stand down for one. Also records the reading
        /// for the cloud slot's fallback (LocalFallbackHold), as RemembrancePhase does for its reason. UI thread.</summary>
        private bool FullscreenNow()
        {
            bool active = false;
            if (_settings != null && _settings.StandDownForFullscreen)
            {
                try { active = _host != null && _host.IsFullscreenActive; } catch { active = false; }
            }
            _fullscreenAtLastRead = active;
            return active;
        }

        /// <summary>
        /// The graphics-card guard: true when a fullscreen app is running, the switch is on, and this turn would run on the
        /// LOCAL model. While a game runs it also releases anything already resident, on any slot (a cloud slot's fallback
        /// may have loaded one), which is the half that actually protects a game: a model loaded BEFORE the game started
        /// is not helped by declining to load. A cloud or CLI turn goes ahead; the cloud's fallback to the local model is
        /// held back by the reading this takes (LocalFallbackHold). Cheap: the host answers from the scan the pets run.
        /// </summary>
        private bool GpuGuardBlocks()
        {
            if (!FullscreenNow()) return false;
            ReleaseModelForFullscreen();
            return IsLocalSlot(_settings);
        }

        /// <summary>
        /// Whether the companion is stood down for a fullscreen window, as the host decides it: hidden with no free monitor,
        /// or on a blocked one on its way to a free one (ICompanionStandDown, host 1.5.0). The host holds such a
        /// companion's speech until its screen clears, so a turn for it would be answered after the game, or a paid CLI or
        /// cloud call would be spent on a line nobody sees now. No switch: this is not a preference, it is whether the
        /// answer can be seen. A host without the interface (only a test double, under MinHostVersion 1.5.0) gets the
        /// any-monitor answer, the conservative one, which is what every companion on one monitor sees anyway. A host
        /// that throws counts as in view, as FullscreenBlocked failed open before it.
        /// </summary>
        private static bool CompanionStoodDown(IHost host, ICompanion pet)
        {
            if (host == null || pet == null) return false;
            try
            {
                var standDown = host as ICompanionStandDown;
                return standDown != null ? standDown.IsCompanionStoodDown(pet) : host.IsFullscreenActive;
            }
            catch { return false; }
        }

        /// <summary>The fullscreen reading the UI thread last took (FullscreenNow, OnFullscreenChanged), for the cloud
        /// slot's fallback, which is decided on a pool thread.</summary>
        private volatile bool _fullscreenAtLastRead;

        /// <summary>
        /// Evict the local model so a game gets its VRAM back. Best-effort and fire-and-forget: this runs
        /// while a game is starting, which is the worst possible moment to block on anything.
        ///
        /// WITHHELD while Remembrance is running a local model (lane feature/aibrain-standdown). The release is a
        /// keep_alive:0 for each id this brain may have loaded, and AI Brain's default id can be the very model
        /// Remembrance is using on the same server: a game starting mid-transcription would evict it, and the per-check
        /// release in FullscreenBlocked would evict it again before each later chunk of Remembrance's map-reduce
        /// summary. Addendum 1 of the brief withdrew the release from the Remembrance reason for exactly that; this
        /// applies it to the overlap. Neither reason lets AI Brain send anything new, so what stays resident is only
        /// what was there already. Recorded under `#### feature/aibrain-standdown` in docs/DESIGN-REGISTER.md.
        /// </summary>
        private void ReleaseModelForFullscreen()
        {
            if (RemembrancePhase() != null) return;
            try
            {
                _ = _session.ReleaseModelAsync(_lifetime.Token);
            }
            catch { }
        }

        /// <summary>Host said a fullscreen app appeared or went away. Appearing is the one that matters: it is
        /// the only moment we can release VRAM BEFORE the game needs it rather than after.</summary>
        private void OnFullscreenChanged(bool active)
        {
            bool standingDown = active && _settings != null && _settings.StandDownForFullscreen;
            // Recorded on BOTH edges: a game starting mid-turn holds that turn's fallback back, and one closing frees it.
            _fullscreenAtLastRead = standingDown;
            if (!standingDown) return;
            ReleaseModelForFullscreen();
        }

        // ---- the stand-down's second reason: Remembrance running a local model (lane feature/aibrain-standdown) ----
        //
        // Remembrance publishes `remembrance.busy` on the host's shared context while whisper or its Ollama summary runs
        // (RemembranceBusyFlag). AI Brain reads it AT USE, at each decision, on the UI thread, with ReadContext: the
        // register's settled pattern for a value read when it is needed (docs/DESIGN-REGISTER.md, "IHost.ContextChanged
        // is the push half"), and all this reason needs, because it has nothing to do ON the change. It declines and
        // releases nothing (Addendum 1 of the brief: AI Brain's default gemma3:4b can be the very model Remembrance is
        // using on the same server). Reading at use also honours a flag published before this module loaded, and
        // leaves no handler for Shutdown to detach.

        /// <summary>The pane's answer to an action that would send a chat to the local model while Remembrance is busy.</summary>
        internal const string RemembranceBusyAnswer = "⚠ Remembrance is using the local model right now. Try again when it finishes.";

        /// <summary>What the companion says when the hotkey or the tray row is declined while Remembrance is busy.</summary>
        internal const string RemembranceBusySpokenLine = "Remembrance is using the model right now. Ask me again when it's done.";

        /// <summary>What the companion says when the hotkey or the tray row is declined by the graphics-card guard: a
        /// fullscreen app is running and the brain runs on the local model (1.4.0).</summary>
        internal const string FullscreenGpuSpokenLine = "A fullscreen app is running, so I'm leaving the graphics card to it. Ask me again when it closes.";

        /// <summary>
        /// Say <see cref="RemembranceBusySpokenLine"/> through the normal speech path, to the companion the declined ask
        /// was for: the hotkey and the tray row have none of their own and use the last one seen, as a started turn
        /// does. Nothing is said when that companion is gone; the log line Ask writes beside this one still stands.
        /// One line, and nothing else: no thinking cue, no emotion, since no turn started.
        /// </summary>
        private static void SayRemembranceBusy(IHost host, ICompanion pet)
        {
            SayIfInView(host, pet, RemembranceBusySpokenLine);
        }

        /// <summary>
        /// Say a declined explicit ask's reason to the companion it was for, when the user can see that companion (1.4.0).
        /// Nothing when it is gone, and nothing when it is stood down for a fullscreen window: the host would hold the
        /// line and say it after the game, by which time "ask me again" answers a question nobody remembers asking. The
        /// log line Ask writes beside it stands either way.
        /// </summary>
        private static void SayIfInView(IHost host, ICompanion pet, string line)
        {
            if (pet == null || !host.IsCompanionAlive(pet) || CompanionStoodDown(host, pet)) return;
            try { host.Say(pet, line); } catch { }
        }

        /// <summary>
        /// Remembrance's phase while its flag is set and fresh and this module's switch is on; null otherwise: clear,
        /// absent, stale, malformed, or the switch off, in which case the context is not read at all. A malformed or a
        /// stale value fails open and is logged once, so the same value read at every later decision adds no line,
        /// while a recurrence after a clean reading is logged again. Every reading also sets what the cloud+local
        /// composite's fallover consults (LocalFallbackHold). UI thread.
        /// </summary>
        private string RemembrancePhase()
        {
            AiSettings s = _settings;
            IHost host = _host;
            string phase = null;
            if (s != null && s.StandDownForRemembrance && host != null)
            {
                string raw;
                try { raw = host.ReadContext(RemembranceBusyFlag.Key); }
                catch { raw = ""; }
                string malformed;
                RemembranceBusyFlag flag = RemembranceBusyFlag.Parse(raw, out malformed);
                DateTime now = UtcNow();
                if (malformed != null)
                {
                    LogRemembranceValueOnce(raw, "remembrance.busy ignored: " + malformed);
                }
                else if (flag != null && !flag.IsFreshAt(now))
                {
                    LogRemembranceValueOnce(raw, "remembrance.busy ignored: it was published at " +
                        flag.AtUtc.ToString("o", CultureInfo.InvariantCulture) + ", more than " +
                        ((int)RemembranceBusyFlag.StaleAfter.TotalHours).ToString(CultureInfo.InvariantCulture) +
                        (flag.AtUtc > now ? " hours ahead of this clock" : " hours ago"));
                }
                else
                {
                    _remembranceLoggedValue = null;   // a clean reading: the next bad value is news again
                    if (flag != null) phase = flag.Phase;
                }
            }
            _remembranceBusyAtLastRead = phase != null;
            return phase;
        }

        /// <summary>The phase when it blocks a request to the LOCAL slot: RemembrancePhase on a local slot, and null on a
        /// cloud one, whose requests go ahead (Addendum 1: this reason protects the local GPU only).</summary>
        private string RemembranceBlockingPhase()
        {
            string phase = RemembrancePhase();
            return phase != null && IsLocalSlot(_settings) ? phase : null;
        }

        /// <summary>
        /// Why the cloud+local composite may NOT fall over to the local slot now, or null when it may: not while the UI
        /// thread's most recent reading of Remembrance's flag was busy, and since 1.4.0 not while its most recent reading
        /// of a fullscreen app said one was running (a cloud turn goes ahead during a game; its fallback would load the
        /// local model beside it). CreateBrain hands it to FallbackBackend, which calls it on the pool thread a cloud
        /// failure arrives on and logs the reason, so it answers from those readings rather than reading anything there.
        /// Every remark's decision takes both readings (the drop, the poke, the hotkey and the tray row all pass Ask's
        /// checks), as does an audition's press, so for a remark they are at the latest the ones its own turn started
        /// from; a game starting mid-turn is read by OnFullscreenChanged.
        /// </summary>
        private string LocalFallbackHold()
        {
            if (_remembranceBusyAtLastRead) return "Remembrance is using the local model";
            if (_fullscreenAtLastRead) return "a fullscreen app is running, and the local model would load beside it";
            return null;
        }

        /// <summary>Log a line about a published value once: the same value read again at a later decision is not
        /// logged again. UI thread.</summary>
        private void LogRemembranceValueOnce(string raw, string line)
        {
            if (string.Equals(raw, _remembranceLoggedValue, StringComparison.Ordinal)) return;
            _remembranceLoggedValue = raw;
            IHost host = _host;
            if (host == null) return;
            try { host.Log(Info.Id, line); } catch { }
        }

        /// <summary>Test seam: the clock the flag's freshness is judged by. Null in the shipped module; the self-test
        /// moves it past the 8-hour bound rather than waiting eight hours.</summary>
        internal Func<DateTime> UtcNowForDiagnostics;

        private DateTime UtcNow()
        {
            Func<DateTime> clock = UtcNowForDiagnostics;
            return clock != null ? clock() : DateTime.UtcNow;
        }

        /// <summary>The composite's fallover decision as the module answers it, for the self-test: null when it may fall
        /// over, else the reason it may not.</summary>
        internal string LocalFallbackHoldForDiagnostics() { return LocalFallbackHold(); }

        /// <summary>Poke responder: the first poke of a session becomes an AI quip about the screen when
        /// the brain is on. Declines when off, so Fortunes (or nothing) handles it instead. Text-only —
        /// a vision glance can take tens of seconds, far too slow to feel like a reaction to a click.</summary>
        private bool OnPokeReaction(ICompanion pet)
        {
            if (!_session.Enabled) return false;
            if (GpuGuardBlocks()) return false;   // same rule as the drop; Fortunes answers instead
            if (RemembranceBlockingPhase() != null) return false;   // and the drop's second reason, likewise
            return Ask(pet, false);
        }

        // ---- the ask flow (mirrors the old StartUp.AskAboutScreen) --------------------------------

        /// <summary>
        /// Kick off one screen-commentary turn for a specific pet, on the UI thread (the drop, the poke, the
        /// hotkey, the tray row). <paramref name="subject"/> is the pet this turn belongs to; the hotkey and the
        /// tray row have no natural one, so they pass null and fall back to the last pet seen. Returns TRUE only
        /// when a turn was actually STARTED. (Two summaries sat here, the first naming an idle tick that went in
        /// 1.2.3, RA-054.)
        ///
        /// The drop and poke responders forward this as their "handled" answer. The chain runs highest
        /// priority first until one handler returns true and this module registers at 10 to outrank
        /// Fortunes, so claiming a turn that was declined is what makes the pet go silent instead of
        /// falling through to a fortune. Both callers used to `Ask(...); return true;`, which reported
        /// "handled" for all four of the early returns below -- most often RequestInProgress, i.e. exactly
        /// while a slow vision load is already running and a second poke arrives.
        ///
        /// The two hotkey/tray callers use this as a statement and ignore the result, which is correct: there is
        /// no responder chain behind them to fall through to. That is also why THEIR refusals are logged and the
        /// responders' are not (RA-060, extending F067's one line to every early return): a declined drop falls
        /// through to a fortune the user hears, while a dropped hotkey press is silent to the user and, until
        /// 2026-09-30, to the log SUPPORT.md asks for.
        /// </summary>
        private bool Ask(ICompanion subject, bool allowVision)
        {
            IHost host = _host;
            AiSessionManager session = _session;
            bool explicitPath = subject == null;
            if (host == null) return false;
            // The hotkey's and the tray row's companion, before any line below reads _lastPet (N-audit-1106-123).
            if (explicitPath) ReanchorIfGone(host);
            if (!session.Enabled) return Declined(host, explicitPath, "brain off");
            if (!host.SpeechEnabled) return Declined(host, explicitPath, "speech off");
            // One in-flight ask at a time, so at most one pending subject. Per-pet concurrency (two pets
            // asked at once) is BACKLOG #16(a) and deliberately not attempted here.
            if (session.RequestInProgress) return Declined(host, explicitPath, "busy");
            // The graphics-card guard applies to EVERY entry point, not only the two responders. A global hotkey is
            // delivered while a game has focus, and the explicit path allows vision, so a press during a game
            // used to load the vision model beside the game the setting exists to protect (F067). The responders
            // keep their own call in front of this one: declining THERE is what lets the chain fall through to
            // Fortunes, and the source invariant asserts it there. The explicit path has no chain behind it, so a
            // refusal here would be silent to the user and to the log SUPPORT.md asks for; hence the line, for
            // every caller that reaches it, and since 1.4.0 the reason SAID to a companion in view. F067 chose the
            // log alone because "on a single monitor the companion is hidden while the game runs"; on two monitors
            // it is not, and a press that only logged read as broken (the owner, 2026-10-07). SayIfInView still
            // says nothing to a hidden companion, which is the single-monitor case F067 was right about.
            if (GpuGuardBlocks())
            {
                LogDeclined(host, "fullscreen stand-down");
                if (explicitPath) SayIfInView(host, _lastPet, FullscreenGpuSpokenLine);
                return false;
            }
            // The second reason, Remembrance running a local model (lane feature/aibrain-standdown), through the
            // explicit-path decline the other refusals use (RA-060) and under a category of its own, because "busy"
            // already means a turn in progress. On a cloud slot this answers null and the turn goes ahead; the reading
            // it took is what that turn's fallback decision sees (RemembrancePhase).
            //
            // This one is also SAID (SayRemembranceBusy), as the fullscreen refusal above has been since 1.4.0: the owner's
            // decision of 2026-10-02, because the companion stays on screen while Remembrance works, so a hotkey press that
            // only logged would read as broken. Said only to a companion in view (SayIfInView). Only the hotkey and
            // the tray row reach here in practice: the drop and the poke decline before they call Ask, silently, so
            // Fortunes answers (the order invariant in tests/runtime-hardening-selftest.ps1 pins that), and a
            // responder that lost its own check would SPEAK here instead of falling through, which is what the module
            // self-test's silent-drop check catches.
            string remembrancePhase = RemembranceBlockingPhase();
            if (remembrancePhase != null)
            {
                SayRemembranceBusy(host, subject ?? _lastPet);
                return Declined(host, explicitPath, "remembrance stand-down (" + remembrancePhase + ")");
            }
            ICompanion pet = subject ?? _lastPet;
            if (pet == null || !host.IsCompanionAlive(pet)) return Declined(host, explicitPath, "no companion");
            // The companion's own stand-down (1.4.0, host 1.5.0's ICompanionStandDown), on every engine: one hidden
            // with no free monitor would have its answer held until the game ends, so the turn is not started at all
            // and nothing is said (it could not be seen). One that moved to a free monitor is in view and answers,
            // which is the owner's rule of 2026-10-07. After the companion check, so a refusal names the right reason.
            if (CompanionStoodDown(host, pet))
                return Declined(host, explicitPath, "companion stood down for a fullscreen window");

            Interlocked.Exchange(ref _lastInteractionTicks, UtcNow().Ticks);
            ScreenContext ctx;
            try { ctx = host.CaptureScreenContext(pet); } catch { ctx = null; }
            if (ctx == null) return Declined(host, explicitPath, "capture failed");

            // A "pondering" cue while the model responds (we are on the UI thread here). It belongs to the pet
            // being asked: PlayAnimationAll + SayAll made EVERY pet ponder a question only one of them was
            // asked, which is the same bug the answer below had.
            try { PlayEmotionOn(host, pet, "thinking"); host.Say(pet, "…"); } catch { }

            Func<ScreenContext, string, bool, ICompanion, Task> sink = AskSinkForDiagnostics;
            _ = sink != null
                ? sink(ctx, ctx.WindowUnderCompanion, allowVision, pet)
                : AskCoreAsync(session, ctx, ctx.WindowUnderCompanion, allowVision, pet);
            return true;
        }

        /// <summary>A refusal on the explicit path (the hotkey, the tray row) is said in the log with its category;
        /// a responder's is not, because the chain falls through to Fortunes and the user hears a fortune (RA-060).
        /// Always false: the turn was not started.</summary>
        private bool Declined(IHost host, bool explicitPath, string reason)
        {
            if (explicitPath) LogDeclined(host, reason);
            return false;
        }

        private void LogDeclined(IHost host, string reason)
        {
            try { host.Log(Info.Id, "ask declined: " + reason); } catch { }
        }

        /// <summary>
        /// Test seam: where a STARTED turn goes instead of <see cref="AskCoreAsync"/>. Null in the shipped
        /// module. The module self-test sets it to record the routing decision each entry point makes, which
        /// pet and whether vision was allowed, WITHOUT the turn reaching the session and a backend: the decision
        /// under test is made before this point, by OnDrop, OnPokeReaction, the tray row and the hotkey, and
        /// everything after it needs a screen, a model and a network. Same shape as
        /// AiSessionManager.ReconfigureAdmittedForDiagnostics. It exists because BUG-010 was a routing
        /// argument that four sentences described and nothing asserted.
        /// </summary>
        internal Func<ScreenContext, string, bool, ICompanion, Task> AskSinkForDiagnostics;

        /// <summary>Play the first animation this pet actually defines for an emotion. The module owns the
        /// emotion -&gt; candidates mapping, so this needs no host verb beyond TryPlayAnimation.</summary>
        private void PlayEmotionOn(IHost host, ICompanion pet, string emotion)
        {
            if (host == null || pet == null) return;
            foreach (string name in EmotionAnimations(emotion))
                if (host.TryPlayAnimation(pet, name)) break;
        }

        private async Task AskCoreAsync(AiSessionManager session, ScreenContext ctx, string petZone, bool allowVision, ICompanion subject)
        {
            BrainResponse r;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try { r = await session.AskAsync(ctx, petZone, allowVision, _lifetime.Token).ConfigureAwait(false); }
            catch { r = null; }
            // The Status card's "last remark" (feature/cli-backend): when, how long, and on failure the brain's own
            // class for it (a category, never a message: the CLI's words can name an account); since round 3 of lane
            // feature/cli-model-effort, with the model this response says it ran on, so the card's remark is one call.
            RecordRemark(DateTime.Now, clock.ElapsedMilliseconds,
                r != null && !string.IsNullOrWhiteSpace(r.Text) ? null : (session.LastAskFailure ?? "nothing came back"),
                r != null ? r.AnsweredOn : null);
            if (r == null || string.IsNullOrWhiteSpace(r.Text)) return;

            // Apply on the UI thread: map the emotion to an animation, then speak.
            PostToUi(delegate
            {
                IHost host = _host;
                if (host == null) return;
                // The subject is carried through rather than re-read from _lastPet, which CompanionSpawned,
                // CompanionLanded and CompanionPoked all move -- and a model round trip is easily long enough for that to
                // happen. If the pet that asked is gone, DROP the answer. Handing it to a different pet is the
                // same bug wearing a hat: that pet showed no "…" and was never asked.
                if (!host.IsCompanionAlive(subject))
                {
                    host.Log(Info.Id, "answer dropped: the companion it was for is no longer on screen");
                    return;
                }
                try
                {
                    PlayEmotionOn(host, subject, r.Emotion);
                    host.Say(subject, r.Text);
                }
                catch { }
            });
        }

        // ---- state application (mirrors ApplyAiBrainState + ApplyAiTriggers) ----------------------

        /// <summary>Build/retire the backend and (re)arm the hotkey from the current settings. (The idle loop this
        /// used to name went in 1.2.3, F064.)</summary>
        private void ApplyState()
        {
            AiSettings s = _settings ?? new AiSettings();
            // Publish the user's name so other modules (the fortunes welcome) address them the same when the
            // brain is on; clear it when off so they fall back to their own default (the Windows user name).
            try { if (_host != null) _host.SetOwnerName((s.AiBrainEnabled && !string.IsNullOrWhiteSpace(s.UserName)) ? s.UserName.Trim() : ""); }
            catch { }
            string err = null;
            bool allowed = s.AiBrainEnabled && CanUse(s, out err);
            // The reason the brain is NOT being built, said once per Apply. `err` was computed and dropped, so
            // an invalid endpoint, a missing consent or a missing cloud model disabled the brain with nothing
            // in the log while the tray row still read "Disable AI" (F101, F099).
            if (s.AiBrainEnabled && !allowed && _host != null)
                try { _host.Log(Info.Id, "AI brain not started: " + err); } catch { }
            bool prepare = allowed && (s.AutoStartServer || s.WarmUpDesired);
            // A private copy, taken HERE on the UI thread. The factory below runs on a pool thread once the previous
            // brain has retired (up to ~2 s later), and it used to read the live instance: a pane Save in that
            // window rotated the key or replaced a collection under CreateBrain's read (F068, F100). The copy
            // cannot be saved.
            AiSettings forBrain = s.CloneForBrain();
            // Retire WITHOUT evicting when the replacement targets the same backend and models. Every Apply
            // rebuilds the brain (the persona is read from its settings clone, so a name or disposition edit must
            // reach a NEW brain, and a fingerprint that skipped the rebuild would have to know every field the
            // brain reads), but under "keep" or "server" residency the old brain's retirement also evicted a model
            // the user asked to keep resident, so a hotkey edit cost a cold reload (F095, F065). The fingerprint
            // names every field that decides WHICH model is resident WHERE and nothing else; under "unload" the
            // model is gone after each remark anyway, so the eviction on retire stays (it is free there). The
            // COMPARISON is the session's, made at retire time against the brain it actually has: recorded here,
            // when the Apply was issued, the fingerprint described the brain the session WOULD build, and an Apply
            // cancelled while queued behind an ask left its fingerprint behind for the next one to match (R-012).
            bool keepResident = !string.Equals(s.ModelResidency, AiSettings.ResidencyUnload, StringComparison.OrdinalIgnoreCase);
            // While Remembrance runs a local model (lane feature/aibrain-standdown, Addendum 1): this rebuild warms nothing
            // and the brain it retires is disposed without its eviction, because AI Brain's model can be the very one
            // Remembrance is using on the same server. The first ask after the flag clears pays a cold start, and a model
            // the old brain kept resident is left to its own keep_alive (under "keep", until something unloads it).
            // Recorded under `#### feature/aibrain-standdown` in docs/DESIGN-REGISTER.md.
            bool leaveModelsAlone = RemembrancePhase() != null;
            Func<AiSettings, AiBrain> factorySeam = BrainFactoryForDiagnostics;

            // Fire-and-forget: the session serializes generations, so a stale config can never apply.
            _ = _session.ReconfigureForBackendAsync(
                allowed
                    ? (Func<AiBrain>)delegate
                    {
                        return factorySeam != null
                            ? factorySeam(forBrain)
                            : CreateBrain(forBrain, forBrain.KeepAliveForRequests, LocalFallbackHold, _cli);
                    }
                    : null,
                allowed,
                prepare,
                _lifetime.Token,
                allowed ? BackendFingerprint(s) : null,
                keepResident,
                leaveModelsAlone);

            if (_hotkey != null) { try { _hotkey.Dispose(); } catch { } _hotkey = null; }
            if (allowed && s.HotkeyEnabled && _host != null)
                _hotkey = _host.RegisterHotkey(s.Hotkey, delegate { Ask(null, true); });

        }

        // ---- brain construction (mirrors StartUp.CreateBrain / CanUseAiConfiguration) -------------

        /// <summary>
        /// Every setting that decides which model is resident where: the local slot's endpoint, protocol and two
        /// models, the cloud selector with its endpoint and models, the fallback switch, the residency, the
        /// executable path, and whether vision is on. UseVision joined on 2026-09-30 (R-011): it decides which of the
        /// two models the warm-up and every ask load, so under "keep" a vision toggle left the vision model resident
        /// for nothing until shutdown; the cost is one cold reload on that toggle, which is the eviction the residency
        /// otherwise never gets. Persona fields are deliberately absent: the brain is rebuilt on every Apply
        /// regardless, and this decides only whether its retirement EVICTS (F095). Handed to the session, which owns
        /// the live brain's fingerprint and compares at retire time (R-012). Internal so the self-test can pin what
        /// is and is not in it.
        /// </summary>
        internal static string BackendFingerprint(AiSettings s)
        {
            return string.Join("\n", new[]
            {
                s.Endpoint ?? "", s.LocalBackendKind ?? "", s.TextModel ?? "", s.VisionModel ?? "",
                s.Provider ?? "", s.OpenAiBaseUrl ?? "", s.CloudTextModel ?? "", s.CloudVisionModel ?? "",
                s.UseLocalFallback ? "fallback" : "no-fallback", s.ModelResidency ?? "", s.OllamaPath ?? "",
                s.UseVision ? "vision" : "text", s.CliBackend ?? "",
            });
        }

        /// <summary>
        /// The keep_alive the AUDITION brain's Ollama client sends. Under the default "unload" residency every chat
        /// carries keep_alive:0, so five back-to-back samples raced Ollama's eviction and could pay up to four extra
        /// loads, about 5 s each on gemma3:4b against about 400 ms of inference (F070; the repo's one recorded
        /// audition timing, 5498/3803/419/380/385 ms, shows the race being won three times out of five). The
        /// audition is a burst the module itself issues, so it holds the model for a minute between samples and
        /// PreviewDispositionAsync evicts explicitly when the run ends. The other residencies keep their own value:
        /// "keep" is resident anyway and "server" defers to Ollama.
        /// </summary>
        internal static int? AuditionKeepAliveSeconds(AiSettings s)
        {
            return string.Equals(s.ModelResidency, AiSettings.ResidencyUnload, StringComparison.OrdinalIgnoreCase)
                ? (int?)AuditionKeepAliveWindowSeconds
                : s.KeepAliveForRequests;
        }

        private const int AuditionKeepAliveWindowSeconds = 60;

        /// <summary>The live settings, for the module self-test only: it reads the seeded endpoint (RA-072) and
        /// flips the residency between audition presses (RA-073).</summary>
        internal AiSettings SettingsForDiagnostics { get { return _settings; } }

        /// <summary>
        /// Test seam: builds the audition's brain in place of <see cref="CreateBrain(AiSettings, int?, Func{bool})"/>, handed
        /// the settings and the keep_alive the audition decided on. Null in the shipped module. It exists because
        /// the audition's three decisions (the keep_alive window, no warm-up, the eviction at the end) are made in
        /// RunAuditionAsync and were asserted only on the helpers they call, so reverting any of the three call
        /// sites compiled and left both self-test flags green (RA-073). Same shape as AskSinkForDiagnostics.
        /// </summary>
        internal Func<AiSettings, int?, AiBrain> AuditionBrainFactoryForDiagnostics;

        /// <summary>
        /// Test seam: builds the LIVE brain in place of CreateBrain, handed the private settings copy ApplyState took.
        /// Null in the shipped module; set before Init, which is the first ApplyState. It exists so the Remembrance
        /// stand-down checks can put a counting double behind the session and assert what reaches a backend (a
        /// reachability probe, a warm-up, an eviction) and what never does, with no server of any kind. Same shape as
        /// AuditionBrainFactoryForDiagnostics.
        /// </summary>
        internal Func<AiSettings, AiBrain> BrainFactoryForDiagnostics;

        /// <summary>
        /// Test seam: the backend a "Refresh ... models" press lists through, handed the settings it lists against, the
        /// normalized endpoint and whether it is the local slot (true) or the cloud's (false). Null in the shipped module,
        /// which builds the real client from those same three. It exists so the self-test can see WHICH settings a press
        /// listed against, the pending copy or the saved ones (BACKLOG N-audit-1106-009), with no server of any kind.
        /// </summary>
        internal Func<AiSettings, string, bool, ICompanionBrainBackend> ListingBackendForDiagnostics;

        /// <summary>
        /// Test seam: the backend a "Test connection" press probes and chats through, handed the settings it tests, the
        /// normalized endpoint and whether it is the local slot (true) or the cloud's (false). Null in the shipped module,
        /// which builds the real client from those same three. It exists so the self-test can put the real
        /// OpenAiCompatBackend over a handler double behind the press and see the pane line a redirecting base URL gets
        /// (BACKLOG N-bd-w4-aibrain-1-01), with no server of any kind. Same shape as ListingBackendForDiagnostics.
        /// </summary>
        internal Func<AiSettings, string, bool, ICompanionBrainBackend> ConnectionTestBackendForDiagnostics;

        /// <summary>How long the audition waits for its end-of-run eviction before handing the pane its text:
        /// RetireBrainAsync's own bound, for the same reason (RA-056).</summary>
        private static readonly TimeSpan AuditionUnloadBudget = TimeSpan.FromSeconds(2);

        /// <summary>Evict the brain's models within a budget. An unload still pending afterwards is observed and
        /// left to the brain's disposal, which follows at once in the caller's using block and aborts it (RA-056).
        /// Internal so the self-test can drive it against a backend whose unload never completes.</summary>
        internal static async Task UnloadWithinAsync(AiBrain brain, TimeSpan budget, CancellationToken ct)
        {
            using (var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                bounded.CancelAfter(budget);
                Task unload;
                try { unload = brain.UnloadAsync(bounded.Token); }
                catch { return; }
                Task completed = await Task.WhenAny(unload, Task.Delay(budget, ct)).ConfigureAwait(false);
                if (completed == unload)
                {
                    try { await unload.ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    catch { }
                }
                else
                {
                    AiEndpointPolicy.ObserveTaskFailure(unload);
                }
            }
        }

        /// <summary>
        /// The "Status" row of the pane: whether the brain is off, started, or NOT started and why. CanUse's refusal
        /// (an invalid endpoint, consent missing, a cloud slot with no model: the two F101 gates) had no channel
        /// but the diagnostic log: Save reported success, the tray offered an inert "Ask about my screen" (hidden
        /// now: the row is gated on the session, not on the stored switch) and nothing on the pane said why remarks
        /// never came (R-013). Read from the SETTINGS rather than the session, so it is right the moment the pane
        /// reloads after Apply and needs no wait on the pool thread that builds the brain.
        /// </summary>
        internal static string BrainStatusLine(AiSettings s)
        {
            return BrainStatusLine(s, null);
        }

        /// <param name="remembrancePhase">The phase Remembrance's flag names while it blocks the local slot
        /// (RemembranceBlockingPhase, read from the shared context at the pane's Load), or null. Said only for a brain that
        /// would otherwise read "On.": one that is off or not started has nothing to stand down, and its own line is the
        /// one to read.</param>
        internal static string BrainStatusLine(AiSettings s, string remembrancePhase)
        {
            if (s == null) return "No settings.";
            if (!s.AiBrainEnabled) return "Off. Tick \"Enable AI brain\" and Apply to start it.";
            string why;
            if (!CanUse(s, out why)) return "Not started: " + why;
            if (remembrancePhase != null) return "Standing down while Remembrance is " + remembrancePhase + ".";
            return "On.";
        }

        // internal, not private: the self-test builds a cloud-primary brain from settings alone (no network is
        // touched by construction) to assert what the failure line will name as its endpoint (F073).
        internal static AiBrain CreateBrain(AiSettings s)
        {
            return CreateBrain(s, s.KeepAliveForRequests);
        }

        /// <param name="localKeepAliveSeconds">The keep_alive the LOCAL Ollama client puts on each chat request: the
        /// residency's own value for the live brain, a short positive window for the audition brain (F070).</param>
        /// <param name="localFallbackHold">Asked by the cloud+local composite before each fallover: the reason it may
        /// not fall over, or null when it may; a null delegate always allows one. The module passes LocalFallbackHold,
        /// so a fallover waits while Remembrance is busy or (1.4.0) a fullscreen app runs (lane
        /// feature/aibrain-standdown).</param>
        /// <param name="cli">The module's coding-agent CLI runner, which a CLI slot's backend calls through (lane
        /// feature/cli-backend). Null builds a runner with no folder, whose every call answers "no data folder".</param>
        internal static AiBrain CreateBrain(AiSettings s, int? localKeepAliveSeconds, Func<string> localFallbackHold = null,
            CodingAgentCli cli = null)
        {
            // A CLI slot first: it has no endpoint, consent or model of the user's, so none of the checks below apply.
            // Its brain names the CLI where the others name a host, never substitutes (there is nothing to list), and
            // its calls are bounded by the same per-request timeout as any backend's.
            if (IsCliSlot(s))
            {
                CodingAgentKind agent = CodingAgents.FromId(s.CliBackend);
                // The CLI card's model and effort for this CLI (feature/cli-model-effort), through the constructor and not
                // the brain's model id: see CodingAgentBackend. An Apply builds a new brain whatever changed, so a new
                // model or effort reaches the next remark without being part of BackendFingerprint, which decides only
                // whether a retirement EVICTS, and a CLI holds nothing in VRAM to evict.
                var cliBackend = new CodingAgentBackend(cli, agent, TimeSpan.FromSeconds(s.TimeoutSeconds),
                    s.CliModelFor(agent), s.CliEffortFor(agent), s.CliLeaveOutClaudeSettings);
                AiBrain cliBrain = new AiBrain(cliBackend, s.ActiveSlotSnapshot());
                cliBrain.BackendHostDescription = CodingAgents.IdOf(agent) + "-cli";
                cliBrain.SubstituteMissingModel = false;
                cliBrain.ModelLister = null;
                cliBrain.ModelTakesNoImages = cliBackend.ChosenModelTakesNoImages;
                // The model a remark ran on is the one the runner read from the stream, not the brain's id, which on a CLI
                // slot is the CLI's name (round 3: the Status card's last remark names it).
                cliBrain.AnsweredModel = cliBackend.LastAnsweredModel;
                return cliBrain;
            }
            string endpoint = SelectedEndpoint(s);
            string normalized, error;
            if (!AiEndpointPolicy.TryNormalize(endpoint, out normalized, out error))
                throw new InvalidDataException(error);
            if (!AiEndpointPolicy.IsLoopbackEndpoint(normalized) && !s.CloudDataConsent)
                throw new InvalidOperationException("Cloud data consent is required for a non-local AI endpoint.");

            TimeSpan timeout = TimeSpan.FromSeconds(s.TimeoutSeconds);
            // The host(s) the brain will name in its log lines: the endpoint it was built against, plus the
            // local leg when one is wrapped in below. The snapshot the brain receives keeps the LOCAL Endpoint
            // for a cloud-primary brain, so without this every line said "endpoint=localhost" (F073).
            string backendHosts = AiBrain.DescribeEndpoint(normalized);
            // No cloud selected (Provider == "") -> the LOCAL backend (BuildLocalBackend: Ollama-native or a
            // generic OpenAI-compatible /v1 server per LocalBackendKind). A cloud selector -> the OpenAI-
            // compatible backend with the cloud-scoped key; and when "use local as fallback" is on and the
            // local slot is a valid loopback endpoint, wrap it in a FallbackBackend so a retryable cloud
            // failure fails over to the local model. The brain's settings snapshot carries the active
            // (primary) slot's models; the composite maps to the local models on fallback.
            ICompanionBrainBackend backend;
            if (IsLocalSlot(s))
            {
                backend = BuildLocalBackend(s, normalized, timeout, localKeepAliveSeconds);
            }
            else
            {
                ICompanionBrainBackend cloud = new OpenAiCompatBackend(normalized, s.ApiKey, timeout);
                string localNormalized;
                if (LocalFallbackWired(s, out localNormalized))
                {
                    ICompanionBrainBackend local = BuildLocalBackend(s, localNormalized, timeout, localKeepAliveSeconds);
                    backend = new FallbackBackend(cloud, local, s.CloudVisionModel, s.TextModel, s.VisionModel)
                    {
                        LocalFallbackHold = localFallbackHold,
                    };
                    backendHosts += "->" + AiBrain.DescribeEndpoint(localNormalized);
                }
                else
                {
                    backend = cloud;
                }
            }
            AiBrain brain = new AiBrain(backend, s.ActiveSlotSnapshot());
            brain.BackendHostDescription = backendHosts;
            // On the cloud with the local fallback, the model a remark ran on is the slot that served it (round 3), which a
            // fallover makes the local one; everywhere else it is the id sent.
            FallbackBackend composite = backend as FallbackBackend;
            if (composite != null) brain.AnsweredModel = composite.LastServedModel;
            // Substitution (BUG-002: a configured model the backend lacks is replaced by the first usable listing) is a
            // courtesy for a local backend, where the first listing is free. A cloud primary bills every request, so a
            // model the user never chose is not sent there: the ask ends on an advisory naming the host (R-022).
            brain.SubstituteMissingModel = IsLocalSlot(s);
            // Let the brain re-validate its configured model against what the backend actually offers
            // (BUG-002). Uses the SAME listing call the Options pane uses, so the two can never disagree
            // about what is installed. Captures the backend the brain owns, not a fresh one.
            brain.ModelLister = delegate(CancellationToken ct) { return ListBackendModelsAsync(backend, ct); };
            return brain;
        }

        /// <summary>
        /// Whether a cloud-primary brain is built with the local fallback (the composite above): the switch on AND the
        /// local slot a valid LOOPBACK endpoint, the only local leg the cloud's consent does not already cover. ONE rule
        /// for CreateBrain and the Status card (RunsOnPhrase), because the card said "local fallback on" whenever the
        /// switch was ticked, and with Ollama on another machine the brain it described was cloud-only (BACKLOG
        /// N-audit-1106-122). <paramref name="localNormalized"/> is the local endpoint the leg is built against when true.
        /// </summary>
        internal static bool LocalFallbackWired(AiSettings s, out string localNormalized)
        {
            localNormalized = null;
            string localError;
            return s != null && s.UseLocalFallback &&
                   AiEndpointPolicy.TryNormalize(s.Endpoint, out localNormalized, out localError) &&
                   AiEndpointPolicy.IsLoopbackEndpoint(localNormalized);
        }

        /// <summary>
        /// List what a backend offers, or NULL when that backend cannot enumerate. Null and empty mean different
        /// things downstream: <see cref="AiModelPolicy.ChooseModel"/> treats an unknown inventory as "do not
        /// complain", so a backend that cannot enumerate must not be able to make the brain claim a model is
        /// missing. Through <see cref="IModelLister"/> rather than two type tests: the type tests answered null
        /// for the cloud+local composite, i.e. for every cloud user who left the default fallback on, so a
        /// removed or mistyped cloud id was never re-validated and BUG-002's spoken advisory never fired on the
        /// configuration it was written for (F103).
        /// </summary>
        internal static async Task<IReadOnlyList<ModelListing>> ListBackendModelsAsync(
            ICompanionBrainBackend backend, CancellationToken ct)
        {
            IModelLister lister = backend as IModelLister;
            if (lister == null) return null;
            return await lister.ListModelsAsync(ct).ConfigureAwait(false);
        }

        // internal, not private: the self-test asserts the cloud-slot rule below without a host.
        internal static bool CanUse(AiSettings s, out string error)
        {
            error = null;
            if (s == null) { error = "AI settings are unavailable."; return false; }
            // A CLI slot needs nothing configured here: no endpoint, no model, and no consent switch, because choosing
            // the CLI is the consent (owner decision, 2026-10-06: "If the feature is enabled, the user is well aware").
            // Whether the CLI is installed and signed in is the CLI card's to say, at use (feature/cli-backend).
            if (IsCliSlot(s)) return true;
            string normalized;
            if (!AiEndpointPolicy.TryNormalize(SelectedEndpoint(s), out normalized, out error)) return false;
            if (!AiEndpointPolicy.IsLoopbackEndpoint(normalized) && !s.CloudDataConsent)
            {
                error = NoConsentForEndpoint;
                return false;
            }
            // A cloud slot has no model until the user picks one: the dropdown is empty until "Refresh cloud
            // models" runs, so a first-time cloud setup naturally leaves it blank, and the brain used to fill
            // the blank with the LOCAL default "gemma3:4b" and send that to the provider: HTTP 400 on every
            // remark, logged as unreachable, or with the fallback off a silent substitution to whatever the
            // provider listed first, billed to the user's key (F101). Refused here, where ApplyState logs the
            // reason, rather than discovered one remark at a time.
            if (!IsLocalSlot(s))
            {
                if (string.IsNullOrWhiteSpace(s.CloudTextModel))
                {
                    error = "Pick a cloud text model first (Refresh cloud models, then choose one).";
                    return false;
                }
                if (s.UseVision && string.IsNullOrWhiteSpace(s.CloudVisionModel))
                {
                    error = "Pick a cloud vision model first (Refresh cloud models, then choose one), or turn vision off.";
                    return false;
                }
            }
            return true;
        }

        // Schema v2: the LOCAL slot is active (Ollama at Endpoint) when no cloud provider is selected
        // (Provider == ""); any cloud selector (openai/openrouter/custom) makes the cloud slot primary.
        // A CLI slot is neither (feature/cli-backend): it wins over the cloud selector, and nothing on it is local, so the
        // Remembrance stand-down, which protects the local GPU, never applies there.
        private static bool IsLocalSlot(AiSettings s)
        {
            return s == null || (!IsCliSlot(s) && string.IsNullOrEmpty(s.Provider));
        }

        internal static bool IsCliSlot(AiSettings s)
        {
            return s != null && CodingAgents.FromId(s.CliBackend) != CodingAgentKind.None;
        }

        private static string SelectedEndpoint(AiSettings s)
        {
            return IsLocalSlot(s) ? s.Endpoint : s.OpenAiBaseUrl;
        }

        /// <summary>
        /// Build the LOCAL backend for a normalized local endpoint: the native <see cref="OllamaClient"/> (its
        /// lifecycle features — auto-start/warm-up/unload via <see cref="AiSettings.OllamaPath"/> — only make
        /// sense here) when <see cref="AiSettings.LocalBackendKind"/> is Ollama-native, else a generic
        /// <see cref="OpenAiCompatBackend"/> (llama.cpp/LM Studio/other — those lifecycle calls are already
        /// harmless no-ops on that backend) with no key, since local servers don't need one. Shared by
        /// <see cref="TestConnectionAsync"/> and both local-backend sites in <see cref="CreateBrain"/> so the
        /// LOCAL slot is never hardcoded to one protocol.
        /// </summary>
        // The residency dropdown. Labels carry the trade-off so the choice is legible without a help panel;
        // the STORED value is the stable token, so rewording a label cannot invalidate a saved setting.
        private const string ResidencyUnloadLabel = "Unload after each remark (frees VRAM)";
        private const string ResidencyKeepLabel = "Keep loaded while the app runs (fastest)";
        private const string ResidencyServerLabel = "Leave it to Ollama";

        internal static string[] ResidencyLabels()
        {
            return new[] { ResidencyUnloadLabel, ResidencyKeepLabel, ResidencyServerLabel };
        }

        internal static string ResidencyLabel(string stored)
        {
            if (string.Equals(stored, AiSettings.ResidencyKeep, StringComparison.OrdinalIgnoreCase)) return ResidencyKeepLabel;
            if (string.Equals(stored, AiSettings.ResidencyServer, StringComparison.OrdinalIgnoreCase)) return ResidencyServerLabel;
            return ResidencyUnloadLabel;
        }

        // An unrecognised label falls back to the DEFAULT rather than throwing or storing the label text: the
        // pane is the only thing that produces these, so anything else means the schema moved under us.
        internal static string ResidencyFromLabel(string label)
        {
            if (string.Equals(label, ResidencyKeepLabel, StringComparison.Ordinal)) return AiSettings.ResidencyKeep;
            if (string.Equals(label, ResidencyServerLabel, StringComparison.Ordinal)) return AiSettings.ResidencyServer;
            return AiSettings.ResidencyUnload;
        }

        /// <summary>
        /// What is resident in VRAM right now, read from the server rather than asserted.
        ///
        /// Also states the reload cost, which is real and is paid per remark under "unload": better said here than
        /// discovered as lag. This comment used to describe a second thing, "Preload model on launch" pinning
        /// keep_alive to 10 minutes and outliving a short eject window; that setting was folded into the residency
        /// choice in 1.3.0 and the last trace of its 10-minute pin, in OllamaClient.WarmUpAsync, went with F106.
        /// </summary>
        private string VramStatusLine(AiSettings s)
        {
            // No "these two settings fight each other" paragraph any more: there is one setting, and it cannot
            // disagree with itself. What is left is the honest cost of the choice actually made.
            string cost;
            if (string.Equals(s.ModelResidency, AiSettings.ResidencyUnload, StringComparison.OrdinalIgnoreCase))
                // "a second or two" was optimistic by roughly an order of magnitude. Measured on
                // gemma3:4b, the recommended and smallest sensible model: cold load about 5 seconds on
                // the text path and about 11 with an image, against ~60ms and ~400ms warm. A bigger
                // model is worse. Quoting the real range matters because this setting's whole purpose
                // is trading latency for VRAM, and a user cannot make that trade against a wrong number.
                cost = "  The model reloads for each remark, which costs roughly five seconds — ten or more " +
                       "for a vision glance, and longer on a larger model — that is the trade for the VRAM.";
            else if (string.Equals(s.ModelResidency, AiSettings.ResidencyKeep, StringComparison.OrdinalIgnoreCase))
                cost = "  The model stays loaded for the whole session, so remarks are instant and the VRAM is held throughout.";
            else
                cost = "  Ollama decides (documented as 5 minutes, unless OLLAMA_KEEP_ALIVE is set on this machine).";

            if (!string.Equals(s.LocalBackendKind, "ollama", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(s.LocalBackendKind))
                return "This setting is Ollama-only; the selected local backend has no equivalent.";

            // Serve what we last learned, and start a refresh if it has gone stale. Never wait.
            string cached = _vramResident;
            long stamp = Interlocked.Read(ref _vramStampTicks);
            bool stale = stamp == 0 ||
                (DateTime.UtcNow - new DateTime(stamp, DateTimeKind.Utc)).TotalSeconds > VramFreshnessSeconds;
            if (stale) BeginVramProbe(s);
            return (cached ?? "Checking what is resident…") + cost;
        }

        /// <summary>
        /// Refresh <see cref="_vramResident"/> on a pool thread. At most one in flight: a pane that
        /// rebuilds three times in a row must not start three probes, each holding a socket for two
        /// seconds against a server that is not there.
        /// </summary>
        private void BeginVramProbe(AiSettings s)
        {
            if (Interlocked.CompareExchange(ref _vramProbing, 1, 0) != 0) return;
            Task.Run(delegate
            {
                try { _vramResident = ProbeVramResident(s); }
                catch { _vramResident = "Could not ask the server what is resident (it may not be running)."; }
                finally
                {
                    Interlocked.Exchange(ref _vramStampTicks, DateTime.UtcNow.Ticks);
                    Interlocked.Exchange(ref _vramProbing, 0);
                }
            });
        }

        /// <summary>The network half of the VRAM line, with no UI thread anywhere near it.</summary>
        private static string ProbeVramResident(AiSettings s)
        {
            try
            {
                using (var client = new OllamaClient(
                    AiEndpointPolicy.NormalizeOrThrow(
                        string.IsNullOrWhiteSpace(s.Endpoint) ? "http://localhost:11434" : s.Endpoint,
                        "endpoint"),
                    TimeSpan.FromSeconds(2),
                    s.OllamaPath))
                {
                    IReadOnlyList<OllamaClient.RunningModel> running =
                        client.RunningModelsAsync(CancellationToken.None).GetAwaiter().GetResult();
                    if (running == null || running.Count == 0)
                        return "Nothing resident — no model is holding VRAM.";

                    var sb = new StringBuilder();
                    foreach (OllamaClient.RunningModel m in running)
                    {
                        if (sb.Length > 0) sb.Append("; ");
                        sb.Append(m.Name);
                        if (m.VramBytes > 0)
                            sb.Append(" (").Append((m.VramBytes / (1024.0 * 1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture)).Append(" GB");
                        else sb.Append(" (VRAM unreported");
                        if (m.ExpiresAt.HasValue)
                        {
                            double secs = (m.ExpiresAt.Value - DateTimeOffset.UtcNow).TotalSeconds;
                            sb.Append(", ").Append(secs <= 0
                                ? "evicting now"
                                : "evicts in " + Math.Round(secs) + "s");
                        }
                        sb.Append(')');
                    }
                    return sb.ToString();
                }
            }
            catch
            {
                // Not reachable is a legitimate answer, not an error to explain: the server may simply be off.
                return "Could not ask the server what is resident (it may not be running).";
            }
        }

        // internal, not private: this is the seam where a settings value becomes a live client, and mutation
        // testing showed nothing covered it -- breaking the propagation was SILENT. A correct setting nobody
        // plumbs through is the exact failure this project's rule about source-text checks warns about.
        internal static ICompanionBrainBackend BuildLocalBackend(AiSettings s, string normalizedLocalEndpoint, TimeSpan timeout)
        {
            return BuildLocalBackend(s, normalizedLocalEndpoint, timeout, s.KeepAliveForRequests);
        }

        /// <param name="keepAliveSeconds">What the Ollama client puts on each chat request; the residency's value
        /// for the live brain (the overload above), a short window for the audition brain (F070).</param>
        internal static ICompanionBrainBackend BuildLocalBackend(
            AiSettings s, string normalizedLocalEndpoint, TimeSpan timeout, int? keepAliveSeconds)
        {
            if (string.Equals(s.LocalBackendKind, "openai-compat", StringComparison.OrdinalIgnoreCase))
                return new OpenAiCompatBackend(normalizedLocalEndpoint, "", timeout);
            // keep_alive is an Ollama-native field, so the residency setting only reaches the Ollama client.
            // On an OpenAI-compat server it has no equivalent and is silently not applied, which is why the
            // pane says the setting is Ollama-only rather than appearing to work everywhere.
            return new OllamaClient(normalizedLocalEndpoint, timeout, s.OllamaPath)
            {
                KeepAliveSeconds = keepAliveSeconds,
            };
        }

        /// <summary>
        /// Prioritized candidate animations per emotion; the host plays the first one each pet's XML
        /// defines. Neutral/unknown => no forced animation.
        ///
        /// CHOSEN BY COVERAGE, and the original names are kept FIRST so no companion that already
        /// reacted changes what it plays. The tail is a fallback for the pets that silently did
        /// nothing, because StartUp.PlayAnimationOnAll tries each candidate and then does nothing at
        /// all -- so a list that misses is indistinguishable from a feature that is switched off.
        ///
        /// MEASURED 2026-09-28 across all 54 Companions/*/animations.xml, case-insensitively, the
        /// same comparison FormCompanion.TryPlayAnimation uses:
        ///
        ///     emotion    shipped candidates      reached   with the fallback
        ///     happy      flower, jump, boing       18/54          42/54
        ///     excited    run, jump, boing          35/54          42/54
        ///     sad        sleep1a, sleep2a           8/54          39/54
        ///     thinking   sleep1a                    8/54          40/54
        ///     confused   rotate1a, boing            8/54          43/54
        ///
        /// The old table came from the eSheep-era StartUp code, and 32 of this corpus are converted
        /// shimeji with entirely different names. "thinking" fires on EVERY ask, immediately before
        /// the reply, so on 46 of 54 companions the reaction users were told about never happened.
        /// boing exists on exactly ONE companion; flower on one.
        ///
        /// NOTHING REACHES ALL 54, and that is not a list that can be improved into existence: the
        /// intersection across this corpus is EMPTY, and the four names on 50+ pets are the engine's
        /// reserved lifecycle animations -- fall 53, drag 52, kill 51, sync 50 -- so a "safe" list
        /// built from them would offer to play the dying animation. AgentFlow's PetAnimations.cs
        /// records the same measurement for its own dropdown and reached the same conclusion.
        /// </summary>
        private static string[] EmotionAnimations(string emotion)
        {
            if (string.IsNullOrWhiteSpace(emotion)) return NoAnimation;
            switch (emotion.Trim().ToLowerInvariant())
            {
                case "happy":    return new string[] { "flower", "jump", "boing", "bounce", "run", "walk" };
                case "excited":  return new string[] { "run", "jump", "boing", "dash", "bounce", "walk" };
                case "sad":      return new string[] { "sleep1a", "sleep2a", "sit", "sit_down", "sitwithlegsup", "stand" };
                case "thinking": return new string[] { "sleep1a", "sit", "sit_down", "stand", "turn" };
                case "confused": return new string[] { "rotate1a", "boing", "turn", "tripping", "stand", "walk" };
                default:         return NoAnimation;
            }
        }

        /// <summary>
        /// The engine's reserved lifecycle animations. They are the ONLY names present on nearly
        /// every companion, which makes them the tempting answer to "what is safe to play" and the
        /// wrong one: playing `kill` as a reaction to a cheerful reply is not a coverage win.
        /// </summary>
        internal static readonly string[] ReservedLifecycleAnimations =
            new string[] { "fall", "drag", "kill", "sync", "spawn" };

        /// <summary>The emotions this module maps, for the self-test to iterate rather than restate.</summary>
        internal static readonly string[] MappedEmotions =
            new string[] { "happy", "excited", "sad", "thinking", "confused" };

        /// <summary>Test seam: the candidate list for an emotion, without reaching a live host.</summary>
        internal static string[] EmotionAnimationsForSelfTest(string emotion)
        {
            return EmotionAnimations(emotion);
        }

        /// <summary>One-time, non-destructive migration: if the module has no settings yet but the base
        /// ai-settings.json exists, copy it (including the DPAPI-encrypted keys, decryptable by the same
        /// Windows user) into the module store. The base file is left intact: the host reads it once more for
        /// the random-drop bridge (LocalData.MigrateRandomDropIfAbsent). Any Fortunes-era keys it carries land
        /// in this module's ExtensionData, inert (F093; the base has not read them since the Fortunes module
        /// took its own settings).</summary>
        private static void MigrateFromBaseIfNeeded(string moduleDir)
        {
            try
            {
                string moduleFile = Path.Combine(moduleDir, "ai-settings.json");
                if (File.Exists(moduleFile)) return;

                string baseRoot = Environment.GetEnvironmentVariable("DESKTOP_AI_COMPANION_DATA_ROOT");
                if (string.IsNullOrWhiteSpace(baseRoot))
                    baseRoot = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "DesktopAICompanion");
                string baseFile = Path.Combine(baseRoot, "ai-settings.json");
                if (!File.Exists(baseFile)) return;

                File.Copy(baseFile, moduleFile, false);
            }
            catch { }
        }

        private void PostToUi(Action action)
        {
            if (action == null) return;
            SynchronizationContext ui = _ui;
            if (ui != null) ui.Post(delegate { action(); }, null);
            else action();
        }


        /// <summary>
        /// The module's own self-test, for <c>--module-selftest=aibrain</c>.
        ///
        /// A DELEGATION, not a second set of assertions: AiEngineProbe.Run already holds them, and the host's
        /// dedicated flag has run it for a long time. What was missing was the entry point ON THE MODULE
        /// TYPE, which is what the convention looks for -- so this module reported "the module exposes
        /// static bool SelfTest(out string detail)" and stopped after four generic checks, while its real
        /// assertions ran only under the other flag.
        ///
        /// Safe to name this SelfTest now. It used not to be: the harness once took the FIRST
        /// <c>bool SelfTest(out string)</c> anywhere in the assembly, so a helper could beat the module's
        /// own entry point (Reminder had six). That was fixed -- ModuleConventionSelfTest resolves it
        /// against the module TYPE -- and the comments elsewhere warning about it are stale.
        /// </summary>
        public static bool SelfTest(out string detail)
        {
            return AiEngineProbe.Run(out detail);
        }
        public void Shutdown()
        {
            IHost host = _host;
            if (host != null)
            {
                host.CompanionSpawned -= OnPetSeen;
                host.CompanionLanded -= OnPetSeen;
                if (_fullscreenChanged != null)
                {
                    try { host.FullscreenChanged -= _fullscreenChanged; } catch { }
                    _fullscreenChanged = null;
                }
                host.CompanionPoked -= OnPetPoked;
            }
            // Unsubscribing is not Remove token: the shared sign-in stays for the other modules allowed it.
            IHostCredentials sharedSignIn = _sharedSignIn;
            if (sharedSignIn != null && _sharedSignInChanged != null)
            {
                try { sharedSignIn.CredentialChanged -= _sharedSignInChanged; } catch { }
                _sharedSignInChanged = null;
            }
            _sharedSignIn = null;
            if (_dropResponder != null) { try { _dropResponder.Dispose(); } catch { } _dropResponder = null; }
            if (_pokeResponder != null) { try { _pokeResponder.Dispose(); } catch { } _pokeResponder = null; }
            if (_hotkey != null) { try { _hotkey.Dispose(); } catch { } _hotkey = null; }
            try { _lifetime.Cancel(); _lifetime.Dispose(); } catch { }
            try { _session.Dispose(); } catch { }
            // The sink is a STATIC field holding a delegate over this instance. Leaving it set would keep
            // the module alive past unload and route lines at a nulled host, so it is cleared here. The
            // delegate re-reads _host each call, so an in-flight line during teardown is a no-op, not a
            // throw.
            AiBrain.LogSink = null;
            _host = null;
        }
    }
}

namespace DesktopAICompanion.CodingAgent
{
    /// <summary>What the shared coding-agent runner's sentences call this module and the row where its user picks the
    /// engine (lane feature/codex-config-refusal, aibrain 1.5.6; the declaration in shared/CodingAgentCli says why it is a
    /// partial class): Info.Name above, and the label of the "Brain runs on" radio. CheckCliPaneLayout
    /// (engine/AiEngineProbe.Cli.cs) holds both to those, so a renamed module or radio is seen.</summary>
    internal static partial class CodingAgentModuleWords
    {
        internal const string Module = "AI Brain";
        internal const string EngineRow = "Brain runs on";
    }
}
