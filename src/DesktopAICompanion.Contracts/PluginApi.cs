using System;
using System.Collections.Generic;

namespace DesktopAICompanion.Modules
{
    // =====================================================================================
    // DesktopAICompanion plugin ABI (v1). A module is a class implementing IModule, shipped as a DLL that
    // references ONLY this assembly. The host loads it (in an isolated AssemblyLoadContext), calls
    // Init(host) once, and Shutdown() on unload. In Init the module subscribes to host lifecycle
    // events, calls host services, and registers its tray/options contributions. EXCEPT the services
    // gated on a declared permission (GetCompanionManager, PlaySound, PlayNotificationSound, OpenLink,
    // IHostCredentials): the gate reads the host's list of loaded modules, and the host adds a module to
    // it only after its Init returns, so a gated call made DURING Init is refused as though the flag were
    // undeclared. Make those calls later -- from an event, a tray item or a pane action. (The ABI said
    // modules call host services in Init with no exception until N-audit-1106-133.) Everything here is
    // handle-based (ICompanion, not the app's FormCompanion) and framework-agnostic (no WinForms/WPF/System.Drawing)
    // so the contract stays small and stable as the host evolves.
    // =====================================================================================

    /// <summary>A pixel rectangle, so the ABI carries no System.Drawing dependency.</summary>
    public readonly struct PixelRect
    {
        public readonly int X, Y, Width, Height;
        public PixelRect(int x, int y, int width, int height) { X = x; Y = y; Width = width; Height = height; }
    }

    /// <summary>Identity + requirements a module declares to the host.</summary>
    public sealed class ModuleInfo
    {
        public string Id { get; set; }              // stable, unique, path-safe (e.g. "sound", "fortunes")
        public string Name { get; set; }            // display name
        public string Version { get; set; }         // module version (semver-ish string)
        public string MinHostVersion { get; set; }  // minimum host/ABI version this module needs
        public ModulePermissions Permissions { get; set; }
    }

    /// <summary>Coarse capability flags a module declares (surfaced to the user at install/consent time).</summary>
    [Flags]
    public enum ModulePermissions
    {
        None = 0,
        Speech = 1 << 0,        // calls Say/SayAll
        Animation = 1 << 1,     // plays animations. DECLARATIVE: TryPlayAnimation and PlayAnimationAll carry no
                                // caller identity, so the host cannot gate them on it; the flag is the module's
                                // statement of what it does, shown to the user, and nothing more (register, 2026-09-30)
        ScreenContext = 1 << 2, // reads foreground window / captures the screen
        Network = 1 << 3,       // makes network requests
        Hotkey = 1 << 4,        // registers a global hotkey
        Storage = 1 << 5,       // reads/writes its own data folder
        Companions = 1 << 6,          // enumerates/spawns/previews/installs pet types (see IHost.GetCompanionManager)
        Audio = 1 << 7,         // plays sound through the app's shared audio output (IHost.PlaySound)
        Voice = 1 << 8,         // sees every line the pet is about to say, and may speak it instead of
                                // showing the bubble (IHost.RegisterSpeechResponder)
        Microphone = 1 << 9,    // captures the microphone (records audio input)
        SystemAudio = 1 << 10,  // captures the system audio output / loopback (records what you hear)

        // Reads what a coding agent writes on disk about its own work. TWO kinds of file, and the
        // second was missing from this description until 2026-09-17: the session transcripts, and
        // the agent's own permission CONFIGURATION beside them (%USERPROFILE%\.claude\settings.json
        // and its managed and local variants), which AgentFlow reads to know which commands would
        // prompt. An audit pointed out that a strict reading of "transcripts" did not cover those.
        // They are the same disclosure in kind -- one file says what the user did, the other says
        // what they allow -- and a flag whose text omits something the module touches is precisely
        // the failure this flag exists to prevent.
        //
        // The transcripts --
        // Claude Code's %USERPROFILE%\.claude\projects\<slug>\<session>.jsonl and Codex's
        // %USERPROFILE%\.codex\sessions\... -- added in host 1.1.5 for the AgentFlow module.
        //
        // 1.1.5 and not 1.2.0, per docs/VERSIONING.md: this flag adds no CAPABILITY, only a
        // disclosure. A module could already read those files -- nothing here is enforced -- so the
        // flag buys informed consent rather than access, which is a patch-level addition.
        //
        // This is a DISCLOSURE flag, not a gate, and the distinction is deliberate rather than an
        // omission. Like Microphone and SystemAudio, nothing in the host enforces it: a module is an
        // ordinary in-process assembly with the user's full privileges, there is no host API that
        // performs this read on a module's behalf, and so there is nothing to intercept. See
        // docs/module-ecosystem-roadmap.md, which settles that the model here is attribution plus
        // informed consent rather than containment, because containment would be security theatre.
        //
        // It exists because those files are the most sensitive thing any module has ever read. They
        // contain every command the user ran, every path they touched, and the full text of what
        // they typed to the agent. The Modules pane shows declared permissions BEFORE a download,
        // and a module that later widens its set re-prompts rather than widening silently, so the
        // flag is the only place a user can see this coming. A module doing this read while
        // declaring only Speech|Storage would be technically functional and dishonest.
        AgentTranscripts = 1 << 11,

        // Synthesizes keyboard or mouse input into the OS -- SendInput, keybd_event, SendKeys.
        //
        // Added in host 1.1.5, and it is the same patch-level disclosure-not-capability addition as
        // AgentTranscripts above: a module could always P/Invoke SendInput, so the flag buys the
        // user a sentence on the consent screen rather than any new access.
        //
        // Written because a SHIPPED module was already doing it and saying so only in a code
        // comment. modules/BlinkingLed synthesizes a Scroll Lock keypress through SendInput, and
        // its own source said "There is no ModulePermissions flag for synthesizing input, so the
        // consent screen cannot state it; the module name and description carry that disclosure
        // instead." A module name is not a permission disclosure: the pane prints "wants: Speech,
        // Storage" beside it, which is an affirmative claim that those are the two things it does.
        //
        // Declaring it does NOT strand users on an older host. Catalog permissions travel as NAMES
        // and RemoteCatalog.TryParsePermissions deliberately ignores a name it does not know ("a
        // flag from a newer host"), while ModulesPaneControl.PermissionsText enumerates only the
        // flags its own build defines. So a 1.1.4 host shows what it understands and drops this
        // one, which is exactly what it does today, and MinHostVersion does not have to move.
        //
        // The obvious next holder is any module that automates another application. Note what it
        // does NOT cover: Hotkey is the reverse direction (the module RECEIVES a keypress through
        // the host), and this is the module PRESSING one.
        InputSynthesis = 1 << 12,

        // Watches keyboard or mouse activity it was not sent -- a low-level hook, polled key state,
        // raw input, or an idle timer built on GetLastInputInfo.
        //
        // The reverse direction from InputSynthesis above, and NOT the same thing as Hotkey: a
        // hotkey is one combination the user chose and the host delivers, whereas this sees
        // activity the user did not direct at the pet at all.
        //
        // NO MODULE DECLARES THIS TODAY and none needs it: searched on 2026-09-24 for
        // GetAsyncKeyState, GetKeyState, SetWindowsHookEx, GetLastInputInfo and the raw-input
        // registrations, across modules\ and src\ -- zero hits. It is here for the idle-launcher
        // work in docs/BLOCKED.md T58, which is the only thing that has ever wanted it. Said plainly
        // because the honest reading of an undeclared flag is "nobody has needed this yet", and a
        // reader who assumes otherwise will go looking for a holder that does not exist.
        InputMonitoring = 1 << 13,

        // Starts a child process the MODULE chose -- an engine, a converter, a downloaded tool.
        //
        // Unlike InputMonitoring above, this one had holders the day it was added, and that is why it
        // is here rather than waiting for T58: shipped modules spawned executables and no flag said so.
        // The holders, each declaring it beside its Permissions line, named by METHOD rather than by
        // file:line (the first version of this list cited ten line numbers, and every one had drifted
        // onto unrelated code by the 2026-11-06 audit, N-audit-1106-131):
        //   AiBrain       -- `ollama serve` (engine\OllamaClient.TryStartServer), tesseract for OCR
        //                    (engine\AiBrain.RunOcrAsync, with taskkill in AiBrain.KillProcessTree), and
        //                    claude or codex for a reply the user routed to a coding-agent CLI
        //                    (shared\CodingAgentCli, linked in)
        //   Remembrance   -- whisper-cli for every transcription (Transcriber.RunWhisper), the verify probe
        //                    of "Set up Whisper for me" (WhisperInstaller.TryVerify), and claude or codex
        //                    for a summary routed to a coding-agent CLI (the same shared runner)
        //   PetStudio     -- dwebp per sprite of an Android-bundle import (WebPLoader.DwebpToPam) and ffmpeg
        //                    for a skin's sounds when it is on PATH (SoundBaker.ProbeFfmpeg and
        //                    TranscodeWithFfmpeg), all in tools\ShimejiConvert.Engine, source-linked
        //   AgentBroker   -- its broker worker (WorkerSupervisor through WorkerChildLauncher), the coding-agent
        //                    CLIs its client setup runs (AgentClientCommand), and that worker again, elevated,
        //                    to add the LAN firewall rule (LanFirewallElevationRunner)
        // Each module's self-test asserts its own declaration; nothing checks this list, so a new
        // holder adds itself here.
        // This is the same finding that produced InputSynthesis: a shipped module doing something
        // the consent screen never mentioned, where the pane's "wants: Speech, Storage" reads as an
        // affirmative claim that those are the two things it does.
        //
        // DELIBERATELY EXCLUDED: shell-opening something the user can already see. Fortunes reveals
        // its packs folder (FortunesModule.OpenFortunesFolderAsync) and Reminder opens an event URL
        // (ReminderModule.TryOpenUrl), both UseShellExecute on a path or URL the user asked for, in
        // their own default handler. Those are the user's own action taking effect, not the module
        // choosing an executable, and folding them in here would make the flag mean so little that
        // most modules would carry it.
        //
        // Disclosure, not a gate, for the reason the whole enum gives above: a module is an
        // in-process assembly with the user's privileges and there is no host API to intercept.
        LaunchProcess = 1 << 14,

        // Sees WHEN another application is using the microphone -- in practice whether Teams or Zoom
        // holds it right now, and when each last started and stopped -- from the record Windows keeps
        // for its own "an app is using your microphone" indicator (HKCU ...\CapabilityAccessManager\
        // ConsentStore\microphone). No audio: that record holds start and stop times per application
        // and nothing about what was said.
        //
        // Added in host 1.6.0 for Remembrance (an end-of-meeting signal: the meeting app let go of
        // the microphone) and Reminder (a "join the meeting" question withdraws itself once the user
        // has joined). Disclosure only, the same patch-level kind as AgentTranscripts: the key is
        // readable by any process running as the user, so the flag buys a sentence on the consent
        // screen, not access. It rides in a MINOR release only because ITrayQuestions below does.
        // An older host drops the name it does not know (see InputSynthesis above), so declaring it
        // does not move a module's MinHostVersion on its own.
        //
        // Not Microphone, which says the module RECORDS the microphone. A module can hold this one
        // without recording anything (Reminder), and a module that records does not by that alone
        // watch other applications.
        MicrophoneUsage = 1 << 15,

        // Reads, replaces and removes the ONE Claude Code sign-in token the host keeps for every module the user allows
        // (IHostCredentials, host 1.8.0; BACKLOG N-cli-token-02): a `claude setup-token` token that those modules' Claude
        // Code calls run on. AI Brain and Remembrance declare it.
        //
        // ENFORCED, unlike the disclosure flags above, and by more than the declaration: the host's credential store
        // answers a module only when it declares this flag AND the user has allowed it, a grant the host records per
        // module and the user gives or takes back in the Modules pane (or by saying yes to an update that adds the flag, or
        // Allow on the question the app asks at start for a module that declares it and has no answer yet).
        // A module that declares it without a grant is told ConsentRequired; one that does not declare it, Denied. Either
        // way nothing is read, written or moved. The grant is the condition DESIGN-REGISTER.md set in 2026-10-26 for
        // building a store shared across modules (N-cli-token-02 DECLINED, reversed by the owner on 2026-10-29).
        //
        // MINOR, not the patch a disclosure flag is: it rides with IHostCredentials, which lets a module do something it
        // could not do before. An older host drops the name it does not know, and the interface is what raises a module's
        // MinHostVersion to 1.8.0.
        ClaudeCodeSignIn = 1 << 16,
    }

    /// <summary>An on-screen pet, as seen by a module (opaque handle over the host's FormCompanion).</summary>
    public interface ICompanion
    {
        int Id { get; }
        bool IsBusy { get; }   // being dragged / mid-interaction
        // Which pet TYPE this instance is: a folder/catalog id, "eSheep" for the built-in default, or "" when
        // the host cannot resolve one. This is the only join between the event stream (which hands out bare
        // pet handles) and the type-keyed ICompanionManager verbs -- without it a module can receive pets and
        // enumerate types but never correlate the two.
        string TypeId { get; }
    }

    // ---- lifecycle event payloads ----
    public sealed class PokeInfo { public ICompanion Pet { get; set; } public int PokeCount { get; set; } }
    // IdleContext and AnimationInfo were removed before the host froze. Their events (CompanionIdle,
    // AnimationStarted) were declared and bridged but never raised by the host, and shipping a
    // declared-but-silent event in a final contract is a trap: a module author subscribes, sees nothing, and
    // there is no host release left to fix it in. Raising them honestly was the alternative and cost more
    // than it was worth -- the host has no idle policy at all (the real idle predicate, a screen-change
    // delta, lives in the AI-brain module and would have had to ignore a generic host tick), and
    // AnimationInfo.AnimationId is an index into one pet's own XML with no name field and no enumeration
    // verb, so making it usable meant ADDING ABI. Sound reaches the host's own AudioOutput directly, which is
    // what left SoundData/SoundLoop unreachable when the Sound module was retired.

    /// <summary>
    /// One utterance, offered to the speech responders before any bubble is drawn.
    ///
    /// Claiming and suppressing are two separate knobs on purpose. That is what makes the three sensible
    /// behaviours expressible without overloading one bool: bubble only (decline), bubble AND spoken (claim,
    /// leave SuppressBubble false), or spoken INSTEAD of the bubble (claim, set SuppressBubble).
    /// </summary>
    public sealed class SpeechRequest
    {
        public string Text { get; set; }    // host-filled; changing it has no effect
        public ICompanion Pet { get; set; }       // host-filled; null when every pet would have said it (SayAll)
        /// <summary>Module-set: "I am speaking this, do not draw the bubble." Read only from a responder
        /// that claimed the line.</summary>
        public bool SuppressBubble { get; set; }
        /// <summary>
        /// Host-supplied, ONE-SHOT: draw this utterance's bubble now, with an optional extra dwell in seconds
        /// (0 = the user's configured duration).
        ///
        /// It exists because the responder is synchronous and on the UI thread, so a module must decide
        /// whether to claim BEFORE it knows whether its synthesis will succeed. Handing the line back by
        /// calling Say/SayAll does NOT work: SayAll compares against the last line said and, with the default
        /// suppress-repeats preference on, would swallow the replay entirely. Only the host can bypass both
        /// the chain and that guard, so only the host can offer this. Also the way to show a bubble in step
        /// with the audio rather than before it.
        ///
        /// STALENESS IS PER HOST, not per pet (RA-278): a call arriving after ANY later utterance has been
        /// offered -- a line for another pet, a broadcast, the poke sass -- draws nothing, so a late bubble
        /// for pet A is dropped once pet B has been offered a line. Keep the synthesis short or draw the
        /// bubble before it; a per-pet rule waits for a shipped voice module to need it.
        /// The bubble keeps the SpeechStyle the styled Say/SayAll was handed (RA-275).
        /// </summary>
        public Action<double> ShowBubble { get; set; }
    }

    /// <summary>Lightweight, on-UI-thread screen context (foreground window + the pet's monitor).</summary>
    public sealed class ScreenContext
    {
        public string WindowTitle { get; set; }
        public string ProcessName { get; set; }
        public PixelRect MonitorBounds { get; set; }
        public string WindowUnderCompanion { get; set; }   // title of the window the pet is standing on (screen-zone awareness), or null

        /// <summary>
        /// Visual bounds of the foreground window (DWM extended frame, so no invisible resize border),
        /// or a zero-size rect when there is no ordinary foreground window.
        ///
        /// Added in host 1.1.0 so a module can capture the WINDOW rather than the whole monitor. That is
        /// not a micro-optimisation: a monitor capture is downscaled twice before a vision model sees it
        /// (monitor -> 1280 -> 896), which on a 2560-wide display leaves ~6px-tall body text and is the
        /// reason screen reactions read as if the model only saw the wallpaper. A window capture starts
        /// from a smaller source, so far more of the text survives, and it cannot include wallpaper at
        /// all. Zero-size means "no usable window" and the caller should fall back to
        /// <see cref="MonitorBounds"/> rather than capturing a degenerate rect.
        /// </summary>
        public PixelRect ForegroundWindowBounds { get; set; }

        /// <summary>
        /// Ordinary application windows, frontmost first, across every monitor. Never null; empty when
        /// the walk found nothing.
        ///
        /// Added in host 1.1.0. This is the cheap alternative to a screenshot for most of what a
        /// companion says: "the front app is Code, and Outlook and Edge are also open on this monitor"
        /// costs one bounded window enumeration and no inference, where the same knowledge from pixels
        /// costs a capture, a downscale and a vision model that may not be able to read the result. It
        /// also survives cases GDI capture does not, because it never touches the framebuffer.
        ///
        /// PRIVACY: titles routinely contain document names, URLs and mail subjects. This widens what a
        /// module can see from one title to all of them, so a consumer must treat the list as personal
        /// data: never log it, and disclose any use that leaves the machine.
        /// </summary>
        public IReadOnlyList<ScreenWindow> Windows { get; set; }
    }

    /// <summary>
    /// One ordinary application window, as reported in <see cref="ScreenContext.Windows"/>.
    /// Added in host 1.1.0.
    /// </summary>
    public sealed class ScreenWindow
    {
        public string Title { get; set; }
        public string ProcessName { get; set; }
        /// <summary>Visual bounds (DWM extended frame where available).</summary>
        public PixelRect Bounds { get; set; }
        /// <summary>Index of the monitor showing the largest share of this window, or -1 for none.
        /// Largest-share rather than centre-containment, so a small window in a corner is still
        /// attributed to the display it is actually on.</summary>
        public int MonitorIndex { get; set; }
        public bool IsForeground { get; set; }
        /// <summary>0 is frontmost; the list is already in this order.</summary>
        public int ZOrder { get; set; }
    }

    /// <summary>A tray context-menu entry contributed by a module (merged with core items by group/order).</summary>
    public sealed class TrayItem
    {
        public string Label { get; set; }                 // display text ('&' marks the mnemonic)
        public int Group { get; set; }                    // items are grouped (separators between groups)
        public int Order { get; set; }                    // order within a group
        // Evaluated on every menu OPEN, the same cadence as DynamicText below: the host rebuilds the
        // whole module section each time the tray menu is shown. This said "re-evaluated when the host
        // signals a state change" until 2026-09-17, which pointed at a verb that does not exist on
        // IHost. The truth is simpler and stronger -- you get a fresh evaluation without asking.
        public Func<bool> Visible { get; set; }           // null => always visible
        public Func<string> DynamicText { get; set; }     // overrides Label each show (e.g. Enable/Disable) (null => Label)
        public Action Click { get; set; }                 // leaf action (null for a pure submenu)
        public Func<IEnumerable<TrayItem>> BuildChildren { get; set; } // lazy submenu, rebuilt on open (null for a leaf)
        public byte[] IconPng { get; set; }               // optional PNG-encoded icon bytes (null => no icon); kept
                                                            // as raw bytes, not a concrete image type, so the
                                                            // contract carries no System.Drawing dependency
    }

    // ---- options schema (host renders a consistent UI; a module ships no UI code) ----
    // Info is display-only: the host renders the value as text with no editor and never collects it back,
    // so a module can explain state the user can't otherwise see (e.g. "no fortunes match your filters, so
    // the pet will stay silent") instead of failing quietly. A value starting with ✓/✗ is coloured like an
    // action result, matching what the buttons already do.
    // Radio and Header added in 1.1.6, both additive and both inert for a module that never names
    // them. Radio stores exactly what Enum stores -- the chosen string out of Options -- so a module
    // can move a field from one to the other without touching its settings file or migrating
    // anything; only the rendering differs. Header is display-only like Info, but renders its Label
    // as a bold paragraph heading inside the card, which was previously impossible: the only bold
    // text the host emitted was chrome it owned, so "a group name is your only header" and a header
    // cost you a whole card.
    //
    // FilePath and FolderPath added in host 1.4.0, APPENDED so every existing kind keeps its number. Both store
    // exactly what Text stores, the full path as a string, so a field moves between Text and a path kind with
    // no settings migration; only the rendering differs. The box shows the file or folder NAME, the folder it
    // sits in muted under it, and the whole path as its tooltip, because a 177 DIP editor column shows only the
    // tail of a real path. A Browse button opens the HOST's dialog (an Open dialog filtered by
    // SettingField.FileExtensions, or a folder picker) and puts the choice in the field as an UNSAVED edit that
    // Apply saves like any other; a clear button empties it, and SettingField.EmptyHint says what blank means.
    // The box is not typed into. An older host renders an unknown kind with its editor switch's default case,
    // a plain text box of the full path, so a module degrades rather than breaks; it still raises
    // MinHostVersion to 1.4.0 for the two properties below.
    public enum SettingKind { Bool, Int, Text, Enum, Secret, Info, Radio, Header, FilePath, FolderPath }

    public sealed class SettingField
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public SettingKind Kind { get; set; }
        public string[] Options { get; set; }   // for Enum
        // For Int. The HOST clamps the value it hands back to Save into this range, so a bound
        // declared here is a bound the module gets -- as of host 1.1.5. Before that nothing read
        // either property and they were decoration; a module written against an older host should
        // keep validating in its own Save, which is also how it rejects rather than clamps.
        // Leave both at 0 for "no bounds": an Int field with Min == Max is treated as unset.
        public int Min { get; set; }             // for Int
        public int Max { get; set; }             // for Int
        // Optional grouping: fields (and PaneActions) sharing a Group name render in one titled card, and
        // cards flow into responsive columns. null/"" => an untitled default card. Additive since the
        // grouped-settings layout; older modules that don't set it get one default card.
        public string Group { get; set; }

        // ---- 1.1.6 additions. All four are inert when unset, which is what six shipped modules rely on.

        // "otherFieldId=value", e.g. "mode=notify". Null/empty => always enabled.
        //
        // Several values may be given separated by '|' ("mode=notify|auto"), for a field
        // that is live in more than one state. Both sides are trimmed.
        //
        // The host greys this control out whenever the named field's value ON SCREEN is not the one
        // given, and re-enables it live as that field changes -- so a dependent setting can be shown
        // in context rather than vanishing. It disables the EDITOR only: the value is still collected
        // and handed to Save unchanged, because a disabled field that quietly wrote "" over a stored
        // setting would destroy data the user never touched.
        public string EnabledWhen { get; set; }

        // Card-level, both read from the FIRST field of a group and ignored on every other field.
        //
        // Cards are laid out by a masonry panel that drops each into the currently shortest column,
        // so before these there was no way to say "this one is wide" or "this one goes first" -- a
        // module could not predict which column anything landed in. FullWidth spans every column;
        // PinTop sorts the card ahead of the unpinned ones, preserving relative order within each.
        public bool FullWidth { get; set; }
        public bool PinTop { get; set; }

        // Changing this field rebuilds the pane, so a LATER field can depend on the value just chosen.
        //
        // This is what makes a cascade possible ("pick the pet, then pick that pet's animation"):
        // without it the second dropdown could only be rebuilt by applying and reopening. The rebuild
        // goes through OptionsPane.LoadPending, so the new value is visible before it is saved.
        public bool ReloadOnChange { get; set; }

        // ---- host 1.4.0 additions (the settings primitives the approved layout mockups use). Every one is
        // inert when unset, which is what the seven shipped modules rely on: a pane that names none of them
        // renders exactly as it did on 1.3.0. A module that sets one raises its MinHostVersion to 1.4.0.

        // Card-level, read from the group's FIRST field like FullWidth and PinTop, and ignored on every other
        // field. Same syntax and the same comparison as EnabledWhen ("otherFieldId=value", '|' for several
        // values, both sides trimmed, case-insensitive, against the value ON SCREEN). Added in host 1.4.0.
        //
        // While it is not met the host greys the WHOLE card -- every row and every PaneAction in it -- and adds
        // a muted line under the title saying why: Not used while “<that field's Label>” is <its value>. (a
        // Bool reads on/off, an empty value "not set"). A greyed card's buttons refuse a click as well as
        // looking disabled. Like EnabledWhen it greys and never hides, and every value in the card is still
        // collected and handed to Save unchanged. A row's own EnabledWhen still applies inside a live card.
        //
        // One string per card rather than an EnabledWhen per PaneAction: every greyed card the approved
        // layouts draw greys all of its buttons together, and one condition cannot drift out of step with
        // itself the way a copy on each button can. A button that serves only ONE state of a card that is
        // live has its own PaneAction.EnabledWhen since host 1.7.0; a card greyed whole still uses this.
        public string CardEnabledWhen { get; set; }

        // Card-level, read from the group's FIRST field. The card's title row becomes an expander (click it,
        // or Space on it, to open or close the card) with a short count of what is inside beside the title:
        // "1 setting, 4 buttons", where Info and Header rows do not count as settings. A card made only of
        // buttons has no field to carry the flag, so give it a Header first, the rule FullWidth and PinTop
        // already follow. A closed card's fields are still collected and saved like any other. Added in host
        // 1.4.0, for setup and test buttons that otherwise bury the settings they sit beside.
        public bool Collapsible { get; set; }

        // Read only with Collapsible, from the same first field: whether the card starts CLOSED when the pane
        // opens. Schema is read on every build, so a module can open a card when something in it needs
        // attention (Whisper not found, no model installed) and close it otherwise. While the pane stays up a
        // card keeps the state it is showing across every rebuild of that pane -- ReloadOnChange,
        // ReloadPaneAfter, the refresh after Apply -- whatever the rebuilt Schema says here, so an action run
        // inside an opened card does not snap it shut. Added in host 1.4.0.
        public bool StartCollapsed { get; set; }

        // SettingKind.FilePath only: the extensions its Browse dialog filters on, bare and dot-less ("exe",
        // "bin"), as IHost.PickFilesToOpen takes them; "All files" is always offered beside them. Null or empty
        // offers every file. Not a validation rule: Save still checks what it is handed. Added in host 1.4.0.
        public string[] FileExtensions { get; set; }

        // SettingKind.FilePath and FolderPath: what the box says, muted, while the value is blank, e.g.
        // "Documents\Remembrance (the default)" or "(found automatically)". It is also the blank box's tooltip.
        // Only the path kinds draw it; the other kinds ignore it. Added in host 1.4.0.
        public string EmptyHint { get; set; }

        // ---- host 1.8.0 addition. Inert when unset, which is what every module before it relies on.

        // "otherFieldId=value", read exactly as EnabledWhen is, by the same parser: '|' for several values, both sides
        // trimmed, case-insensitive, against the value ON SCREEN, re-evaluated live as that field changes, and able to name
        // a field declared later or a display-only one. Null or empty => always shown, which is every field before host
        // 1.8.0. Added in host 1.8.0 (BACKLOG N-coordinator-02).
        //
        // While it is not met the host HIDES the row, label and all, and the card closes up over it. EnabledWhen greys and
        // never hides, which is right for a setting the user should see is there but does not apply now; this is for a
        // row with nothing to say in the other states, where a greyed copy is only clutter (AI Brain's "About Haiku" note,
        // which greyed under every other model). Hiding changes what is SHOWN and nothing else: a hidden field's value is
        // still collected and handed to Save unchanged, as a greyed one's is, and an edit made before it was hidden is
        // kept and comes back with it. A row may carry both: while shown, its EnabledWhen greys it as before.
        //
        // A module that sets it raises its MinHostVersion to 1.8.0: an older Contracts.dll has no such property, so the
        // method that builds the schema fails to bind its setter on an older host.
        public string VisibleWhen { get; set; }
    }

    /// <summary>An action button on an options pane (e.g. "Test connection", "Clear history"). The host
    /// renders a button; on click it disables it, shows a working hint, awaits <see cref="InvokeAsync"/>
    /// (so a slow network probe never freezes the UI), then shows the returned status string. Runs on the
    /// UI thread; the delegate should offload any blocking work itself (await I/O).</summary>
    public sealed class PaneAction
    {
        public string Label { get; set; }
        public Func<System.Threading.Tasks.Task<string>> InvokeAsync { get; set; }
        // Optional: render this action inside the titled card of the matching field Group (e.g. a
        // "Test connection" button in the "Provider" card). null/"" => the untitled default card.
        public string Group { get; set; }
        // Optional: after this action runs, ask the host to rebuild the pane so refreshed Load() values
        // show (e.g. a "reset to defaults" that rewrites several settings). Default false. The delegate may
        // also set this from inside InvokeAsync — the host reads it after awaiting — so an action can decline
        // the reload (e.g. when the user cancels a confirmation).
        public bool ReloadPaneAfter { get; set; }

        // Treat this action's return value as a FILE PATH to reveal in Explorer rather than a
        // message to show beside the button. Default false. Added 1.1.6, for "show me the log".
        //
        // DELIBERATELY NOT a general "open this path" verb. The host refuses any path outside the
        // app's own data root or the calling module's storage directory, and refuses anything that
        // is not an existing file: an unrestricted open-a-path handed to plugins is a shell-exec
        // primitive wearing a different name. A refused path is reported beside the button like any
        // other failure, so a module cannot tell the difference between "refused" and "opened" by
        // watching the user, only by reading what the host said.
        //
        // A returned value that is empty, or that starts with the usual ✓/✗ result markers, is
        // treated as an ordinary message -- so an action can still report a failure the normal way
        // instead of being forced to produce a path it does not have.
        public bool RevealsPath { get; set; }

        // As InvokeAsync, but handed the values currently ON SCREEN -- including edits the user has
        // not applied yet. Null => the host calls InvokeAsync exactly as before, so this is inert
        // for every module that does not set it. Added 1.2.5.
        //
        // InvokeAsync takes no arguments, so a module action could only ever see SAVED settings.
        // Every "preview what I just chose" affordance in every module hit that: the AiBrain
        // Disposition audition ("show me 5 examples") had to work around it, and BACKLOG.md carried
        // the item from 2026-09-11 naming this exact signature as the fix.
        //
        // The dictionary is the one Save receives, from the same PaneView.Collect(), with the same
        // two shapes worth knowing: a BLANK Secret field is ABSENT rather than empty (so "the user
        // did not retype it" is distinguishable from "the user cleared it"), and an id with no
        // editable control behind it -- Info and Header rows -- is absent too.
        //
        // OptionsPane.LoadPending is the sibling of this on the pane-build side, and the two answer
        // different questions: LoadPending varies what the pane SHOWS when the host rebuilds it,
        // this varies what an action DOES when the user presses it. A module wanting a preview
        // button had to fake the second with the first -- stash the pending dictionary during a
        // ReloadOnChange rebuild and read it back later -- which only works if some field happens to
        // carry ReloadOnChange.
        //
        // Setting this ALONE is enough: the host renders the button when either delegate is set.
        public Func<IReadOnlyDictionary<string, string>, System.Threading.Tasks.Task<string>> InvokeWithPendingAsync { get; set; }

        // "otherFieldId=value", read exactly as SettingField.EnabledWhen is, by the same parser: '|' for several
        // values, both sides trimmed, case-insensitive, against the value ON SCREEN, re-evaluated live as that
        // field changes, and able to name a field declared later or a display-only one. Null or empty => always
        // enabled, which is every action before host 1.7.0. Added in host 1.7.0.
        //
        // While it is not met the host greys the action's whole row, the button and the result line beside it,
        // and the button REFUSES a click as well as looking disabled, the way a button in a card greyed by
        // SettingField.CardEnabledWhen does. It greys and never hides. Inside a card that is itself greyed the
        // row is dimmed once, like a field row with its own EnabledWhen. A message the action wrote stays on
        // the row while it is greyed.
        //
        // For the button CardEnabledWhen cannot express: one that serves only one state of a card that is live.
        // AI Brain's and Remembrance's "Remove token" deletes the Claude Code sign-in token and stayed pressable
        // with Codex CLI chosen while the token row above it greyed (BACKLOG N-cli-model-effort-05). A module
        // that sets it raises its MinHostVersion to 1.7.0: an older Contracts.dll has no such property, so the
        // method that builds the pane fails to bind its setter on an older host.
        public string EnabledWhen { get; set; }
    }

    /// <summary>One checkable row in a <see cref="ListCard"/>: a stable <see cref="Id"/> (passed back to the
    /// toggle callback), a display <see cref="Label"/>, an optional <see cref="Detail"/> (secondary text, e.g.
    /// a line count), and its current <see cref="Checked"/> state. Since host 1.4.0 the Detail renders as a
    /// muted column on the right of the row rather than appended to the label, and a grouped list's headers
    /// count what is ticked ("12 of 18"); both are rendering only, with nothing to set.</summary>
    public sealed class ListItem
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public string Detail { get; set; }
        public bool Checked { get; set; }
        // Optional grouping label. When any item in a card sets it, the host renders one collapsible
        // section per distinct group (items without one fall under "Other") instead of a flat list —
        // the difference between a browsable 150-pack card and an unreadable wall of checkboxes.
        public string Group { get; set; }
    }

    /// <summary>A dynamic, checkable list rendered as one titled card alongside the schema fields — for
    /// content a flat <see cref="SettingField"/> can't express (installed fortune packs, genres, ...). The
    /// module supplies the current items (<see cref="LoadItems"/>, re-read on each pane build) and a toggle
    /// callback (<see cref="SetChecked"/>, invoked per click with the item Id + new state — or once per
    /// changed item at Apply, see <see cref="DeferChanges"/>); optional card-level buttons reuse
    /// <see cref="PaneAction"/> (set <see cref="PaneAction.ReloadPaneAfter"/> on a mutating button — e.g.
    /// rescan/import — to refresh the card). Data + delegates only, so the ABI stays framework-agnostic:
    /// the host owns the WPF.</summary>
    public sealed class ListCard
    {
        public string Title { get; set; }
        public Func<IReadOnlyList<ListItem>> LoadItems { get; set; }
        public Action<string, bool> SetChecked { get; set; }
        public IReadOnlyList<PaneAction> Actions { get; set; }
        // Shown when LoadItems returns nothing. Since host 1.4.0 a hint that starts with ✓ or ✗ is coloured like an
        // action result and drawn in a tinted box, so a module can put a red error block inside the card (a
        // catalog that could not be read) where the plain grey hint read like a placeholder. Every other hint
        // renders as before.
        public string EmptyHint { get; set; }
        // Ask the host for a filter box above the list (live substring match over label/detail/group).
        // Worth setting for any card that can hold more than a screenful.
        public bool Filterable { get; set; }
        // Start collapsed when the card is grouped, so a long list opens as a short list of section
        // headers the user expands, rather than every row at once. Ignored when nothing sets a Group.
        public bool CollapseGroups { get; set; }
        // Set when SetChecked is expensive (it re-reads content, rebuilds an index, ...). The host then
        // treats a click as an edit rather than a command: the box moves at once, the pane goes dirty so
        // Apply lights up, and SetChecked runs once per CHANGED item when the user applies, immediately
        // before OptionsPane.Save — so the module can stage the ids and commit them all in Save. Unapplied
        // ticks are discarded on close or on a ReloadPaneAfter action, exactly like unapplied field edits.
        // Leave false for a card whose ticks feed a button rather than the saved settings (a download
        // basket), where deferring would mean the button sees an empty selection.
        public bool DeferChanges { get; set; }

        // The label of an "all items" row at the top of the list, e.g. "All packs". Null or empty => no row,
        // which is every list before host 1.4.0. The row is tri-state (all ticked, none, some), shows "N of M"
        // ticked, and a click ticks or unticks every item by moving each item's own checkbox, the path a group
        // header's checkbox already uses: each item that changes runs SetChecked, or with DeferChanges is staged
        // for Apply, exactly as if it had been clicked itself. It replaces a pair of Select all / Select none
        // actions. "All" means every item, the ones a filter is hiding included. Added in host 1.4.0.
        public string MasterToggle { get; set; }
    }

    /// <summary>
    /// One item a module can download from the app's content catalog (a fortune pack today). Metadata
    /// only: the host owns the URL, its HTTPS/repository validation, and the SHA-256 verification, so a
    /// module never builds a download URL or decides for itself whether bytes are trustworthy.
    /// </summary>
    public sealed class CatalogItem
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Group { get; set; }         // browsing group ("" when ungrouped)
        public string Description { get; set; }
        public int Bytes { get; set; }
        public int Count { get; set; }            // entries inside the item (lines in a pack); 0 when n/a
    }

    /// <summary>Catalog sections a module can browse (see <see cref="IHost.FetchCatalogItemsAsync"/>).</summary>
    public static class CatalogKinds
    {
        public const string Pack = "pack";        // fortune packs
        public const string Pet = "pet";          // pet types (animations.xml)
    }

    /// <summary>An installed pet TYPE, as the pet manager enumerates it.</summary>
    public sealed class CompanionTypeInfo
    {
        public string TypeId { get; set; }       // folder/catalog id; "eSheep" for the built-in default
        public string DisplayName { get; set; }  // character/display name ("Pearl")
        public bool IsBuiltIn { get; set; }
        // The type's place in a pack, read from its own header (<pack id member role hidden/>) the way the host's pack
        // index reads it (CompanionPackIndex.cs, PackHeaderFacts), from the file the host would stage for this id (the
        // library copy before a bundled one). It lets a module tell which installed types belong to one pack without
        // reading every type's XML: Companion Studio asks it before installing a pack again. PackId and PackMember match
        // exactly (case-sensitive), as the host matches them; PackRole is main, egg, form or helper as the header writes
        // it. A hidden member IS listed by InstalledTypes although Add a companion leaves it out. Null, and PackHidden
        // false, for a type that declares no pack: every classic companion and the built-in default. These describe one
        // type each; two installed types claiming the same pack and member both say so here, and the host's index uses
        // only one of them. Added in 1.10.0; a module that reads them must declare MinHostVersion 1.10.0 (an older
        // Contracts.dll has no such properties, so code that reads one fails against it).
        public string PackId { get; set; }
        public string PackMember { get; set; }
        public string PackRole { get; set; }
        public bool PackHidden { get; set; }
    }

    /// <summary>A count of on-screen pets of one type.</summary>
    public sealed class CompanionCount
    {
        public string TypeId { get; set; }
        public int Count { get; set; }
    }

    /// <summary>
    /// A live TRANSIENT "preview" pet, owned by the module that spawned it (see
    /// <see cref="ICompanionManager.SpawnPreview"/>). It is a real pet on the real desktop, but deliberately
    /// invisible to everything persistent or shared: never written to the app's settings, never restored on
    /// the next launch, never listed in the tray's "Remove a pet" submenu, never reachable by
    /// <see cref="ICompanionManager.RemoveOne"/>, and never announced through <see cref="IHost.CompanionSpawned"/> (nor
    /// made the subject of CompanionPoked/CompanionLanded) — so an author re-previewing their XML twenty times does not
    /// fire twenty welcome fortunes at the user.
    ///
    /// It DOES occupy one of <see cref="ICompanionManager.MaxCompanions"/> slots, so remove it when the user is done
    /// looking. Every preview also dies with the process. <see cref="Remove"/> is idempotent and
    /// <see cref="IDisposable.Dispose"/> calls it, so a <c>using</c> block is a safe way to hold one.
    /// </summary>
    public interface ICompanionPreview : IDisposable
    {
        /// <summary>The preview's pet handle — pass it to Say / TryPlayAnimation / CaptureScreenContext.
        /// Null once the preview has been removed.</summary>
        ICompanion Pet { get; }
        /// <summary>False once the preview is gone (removed by this module, or by the host at shutdown).</summary>
        bool IsAlive { get; }
        /// <summary>Remove it now. Safe to call twice.</summary>
        void Remove();
    }

    /// <summary>
    /// Host service for inspecting, authoring and placing pets, so a module can validate, preview, install
    /// and spawn pet types without owning the host's pet list, its type registry, or its persistence.
    /// Reached via <see cref="IHost.GetCompanionManager"/> (kept off IHost so the root surface stays thin); the
    /// calling module must declare <see cref="ModulePermissions.Companions"/>. Every member runs on the UI thread
    /// and never throws — the fallible ones report a reason instead. A type id is a folder/catalog id, or
    /// "eSheep" for the built-in default; "" means "the active/default pet".
    ///
    /// Deliberately ABSENT, and not by oversight: there is no "use this pet" verb. That operation writes the
    /// pet's XML into the app's settings, closes every pet on screen and resets the persisted mix, and the
    /// host's own Pets pane and tray already own it. A frozen host keeping its most destructive verb to
    /// itself is a feature. Per-type size, sound and voice are likewise absent: those are user preferences
    /// the host's Pets pane owns, and a module writing them would fight that pane with no arbitration.
    /// </summary>
    public interface ICompanionManager
    {
        // ---- inspect ----
        // The writable pet library on disk (…\pets), where InstallType lands a pet and where the user's
        // installed/downloaded pets live. A pet-authoring module uses it to open a file dialog where the
        // author's pets already are, rather than guessing the host's folder layout. Read-only, absolute,
        // and possibly not-yet-created; "" when the host cannot resolve it. Added after the freeze (1.4.6),
        // which the 1.0.0 rename rebase folded into 1.0.0 with every version at or below 1.9.16 (see
        // docs/1.0.0-RENAME-PLAN.md), so every host there is has it and 1.0.0 is the floor to name for it.
        // Naming no floor is not refused either: the load gate (ModuleHostRequirement.IsSatisfied) turns a
        // module away only for a MinHostVersion ABOVE the running host, never for one that under-declares.
        // This said "must declare 1.0.0 or the load-time check refuses it" until N-audit-1106-132.
        string CompanionsDirectory { get; }
        IReadOnlyList<CompanionTypeInfo> InstalledTypes();
        // Read an installed pet type's animations.xml by id -- the writable library, then the bundled pets
        // beside the exe, then the built-in default -- so an authoring/analysis module can open a pet the user
        // already has without knowing (or being able to reach) the host's folder layout. Returns false with a
        // reason when the id is unknown/unsafe or the Companions permission is missing. Added in pre-rebase 1.8.0, which
        // is 1.0.0 now, so every host has it; the floor to name is 1.0.0, and the load gate never refuses a module for
        // naming a lower one or none (see CompanionsDirectory above).
        bool TryReadTypeXml(string typeId, out string animationsXml, out string error);
        // Live pets counted by type, in first-appearance order. PREVIEW pets are deliberately not counted,
        // so this can sum to less than MaxCompanions while IsAtMax is already true.
        IReadOnlyList<CompanionCount> OnScreenMix();
        int MaxCompanions { get; }
        bool IsAtMax { get; }

        // ---- place ----
        bool SpawnOne(string typeId);    // one more pet of an INSTALLED type; false at MaxCompanions / unknown id
        bool RemoveOne(string typeId);   // remove the most recent pet of a type; false when none. Never a preview.

        // ---- author ----
        // Validate a pet XML against the HOST's own parser and limits without spawning anything, so an
        // authoring module ships no schema of its own and its verdict cannot drift from what the host will
        // actually run.
        bool ValidateXml(string animationsXml, out string error);
        // Spawn a transient preview pet from an arbitrary, not-yet-installed animations.xml (validated first,
        // by that same parser). Returns null with a reason when the XML is rejected, the pet cap is reached,
        // too many previews are already up, or the Companions permission is missing. The caller OWNS the returned
        // handle and must remove it.
        ICompanionPreview SpawnPreview(string animationsXml, out string error);
        // Install an authored (or downloaded and decoded) pet type into the user's pet library — the host
        // owns the safe-id check, the validation and the path containment — or remove an installed one.
        // After a successful install the id appears in InstalledTypes() and can be spawned.
        //
        // What each does to pets ON SCREEN differs, and this said "neither touches them" until 2026-09-30
        // (RA-204). InstallType writes the file and then swaps every on-screen copy of that type onto the
        // new definition, best-effort: a copy being dragged, or a type the host defers, keeps the old
        // definition until it is respawned, and the outcome of that swap is not part of this call's result
        // (a true here means the file was written). UninstallType alone leaves on-screen copies exactly as
        // they were; they run on the definition already staged until removed. (F336.)
        bool InstallType(string typeId, string animationsXml, out string error);
        bool UninstallType(string typeId, out string error);
    }

    // ---- a whole-pack preview (host 1.10.0+) ----
    // SpawnPreview takes ONE document, and a preview's pack references resolve only inside the preview's own namespace
    // (its id plus the pack id), never in the installed pack index. So a previewed main member could not reach its other
    // members: its egg startup, a Transform and a Breed all fell back to the main member itself, and an egg could not be
    // previewed hatching. This hands the host EVERY member at once, staged into one preview namespace and resolved from
    // there alone, so an installed pack with the same id is never reached and nothing installed is touched.
    //
    // A separate interface rather than a member of ICompanionManager, for the reason ICompanionStandDown gives about
    // IHost: ModuleKit.Testing.DenyingCompanionManager implements ICompanionManager and ships inside every module's zip,
    // and modules implement it in their own self-test doubles, so a new member there would change every module's payload
    // and break each double's build (and, against a copy already published, its type load). The host's ICompanionManager
    // implements this too, the refusing one included, so a module asks with `pets as ICompanionPackPreview` and declares
    // MinHostVersion 1.10.0, after which the cast cannot come back null except on a test double. ModuleKit carries none.
    public interface ICompanionPackPreview
    {
        // Spawn a transient preview of a whole pack. memberXmlByKey holds every member's animations.xml by its EXACT member
        // key (the header's <pack member>, case-sensitive); mainKey names the main member. Every member is validated by the
        // same parser and limits as SpawnPreview, then the set by the host's pack-level rules (one pack id, unique keys,
        // exactly one main member, one transparency mode, a startup that names a member and one of its behaviours, an egg
        // startup that transforms back into the main member); a reference to a member the set lacks is not refused, it keeps
        // the current type at run time as it does in an installed pack. Each document's header must name the key it is given
        // under, every member must be a tick-clock companion, and mainKey's role must be main. At most 32 members.
        //
        // The main member is spawned and starts as its header's startup says, always (the user's "Arrive as an egg" belongs
        // to an installed type, not to a draft): with an egg startup it arrives as that egg, which then hatches into the main
        // member, and its Transforms and Breeds reach the other members of THIS preview. Members are staged when first
        // named, as an installed pack's are. Pet is the companion that arrived (the egg, and what it becomes).
        //
        // Returns null with a reason when a member or the set is rejected, the pet cap is reached, too many previews are
        // already up, or the Companions permission is missing (the same caps as SpawnPreview; the main member counts as one
        // preview, and a companion the preview breeds is a preview pet too, under the pet cap like any birth). The caller
        // OWNS the returned handle and must remove it; removing it removes every companion the preview produced (the one
        // that arrived, whatever it became, and every companion it bred, a birth still pending included) and closes the
        // namespace. IsAlive is true while any of them is on screen. Like every preview, none of them is persisted, listed
        // in the tray or announced to modules. Added in 1.10.0; a module that calls it must declare MinHostVersion 1.10.0.
        ICompanionPreview SpawnPackPreview(IReadOnlyDictionary<string, string> memberXmlByKey, string mainKey, out string error);
    }

    // ---- a create-new install and a whole listing (added after host 1.12.0) ----
    // InstallType writes over whatever its id holds, and InstalledTypes is a best-effort list: a pet folder that cannot be
    // listed is left out of it, and it stops at 256 types. So no list can prove an id FREE, which a module that allocates new
    // ids needs: a 257th installed id, or one under a root that could not be listed, is absent from every list, and
    // InstallType then replaced its animations.xml (Companion Studio's Install pack; Codex's third look at N-audit-1106-309).
    // This answers both questions where the folders are, in the host.
    //
    // A separate interface, for the reason ICompanionPackPreview gives: ModuleKit's DenyingCompanionManager and every
    // module's own test doubles implement ICompanionManager. The host's ICompanionManager implements this too, the refusing
    // one included, so a module without the permission reads the reason rather than a null cast. A module asks with
    // `pets as ICompanionInstallNew` and needs NO MinHostVersion for it if it names the type only inside a method it calls
    // under a catch of TypeLoadException, and no type of its own implements it: against an older host's Contracts.dll that
    // method fails to compile, the catch reads "not offered", and the module keeps the calls it made before (Companion
    // Studio's HostLibrary). A type that implemented it would fail the module's whole assembly there, which the loader
    // refuses. ModuleKit carries none.
    public interface ICompanionInstallNew
    {
        // Every installed type, as InstalledTypes lists them, or false with a reason when a pet root that exists could not be
        // listed (a folder this account may not read, a disk error) or the walk failed: a failure, never a shorter list. The
        // 256-type cap still applies, so a complete answer does not prove an id free; InstallNewType does.
        bool TryInstalledTypes(out IReadOnlyList<CompanionTypeInfo> types, out string error);
        // InstallType for an id that must be NEW: validated and then written as InstallType writes it, but refused (false,
        // with the reason, nothing written) when the id is installed already in any form: the built-in default's id, a folder
        // of that name beside the exe, or a library folder of that name with or without an animations.xml. The folder is
        // prepared under a private name and published by a move that fails when the destination exists, so nothing already
        // there is written into or replaced, a folder that appears after the check included.
        bool InstallNewType(string typeId, string animationsXml, out string error);
    }

    /// <summary>Optional companion authoring capability. An editor inspects the id before asking to replace it.
    /// The host checks ownership again during the write, under its companion library lease.
    /// Added after host 1.15.0. A module supporting older hosts should keep this type out of its fields,
    /// signatures and implemented interfaces. Cast the manager inside a non-inlined method. At its caller,
    /// handle TypeLoadException or MissingMethodException and offer an update if the capability is absent.
    /// The current host supplies this interface on its refusing manager too, with a permission diagnostic.</summary>
    public interface ICompanionAuthoringInstall
    {
        // Success with a null hash means a new id. An existing writable companion returns its animations.xml SHA-256.
        // Catalog, built-in and bundled ids, and folders without a readable definition, are refused by name.
        bool InspectInstallTarget(string typeId, out string currentSha256, out string error);
        // Null creates a new folder only. Pass an observed hash after the user approves replacing that version.
        // A replacement keeps the displaced definition beside the new one and returns its filename in keptFile.
        // If an external editor changes the file during replacement, false can mean the draft was written
        // and different bytes were kept. Display the host's diagnostic, which says what happened.
        // On success error is normally null; when it is not, it is a note to show with the success (for example that
        // the kept-copy limit could not be held and the previous definition is under a backup name).
        bool InstallInspectedType(string typeId, string animationsXml, string expectedSha256, out string keptFile, out string error);
    }

    /// <summary>A module's settings pane. Declarative schema (host-rendered) is the default; secrets are
    /// write-only and never read back into the UI.</summary>
    public sealed class OptionsPane
    {
        public string Title { get; set; }
        public IReadOnlyList<SettingField> Schema { get; set; }

        // Optional action buttons (S5b), rendered below the fields — the schema is data-only, so anything
        // that runs module behavior (test a connection, clear history, ...) is expressed here.
        public IReadOnlyList<PaneAction> Actions { get; set; }

        // Optional dynamic list cards (S5b): checkable lists a flat schema can't express (fortune packs,
        // genres). Each renders as a titled card alongside the schema groups.
        public IReadOnlyList<ListCard> Lists { get; set; }

        // Persistence (S5b): the module owns its own store (which may be richer than the host's
        // IModuleSettings — e.g. DPAPI-scoped keys), so it supplies these. Load returns the current value of
        // each schema field by Id (Secret fields: return "" or omit — never the plaintext; a non-empty value
        // just signals "a secret is set" for a placeholder hint). On Apply the host calls Save with the
        // edited values by Id; a Secret key is present ONLY when the user typed a new value (blank = keep the
        // stored one). Save returns false if persistence failed. Null Load/Save => a display-only pane.
        public Func<IReadOnlyDictionary<string, string>> Load { get; set; }
        public Func<IReadOnlyDictionary<string, string>, bool> Save { get; set; }

        // As Load, but handed the values currently ON SCREEN -- including edits the user has not
        // applied yet. Null => the host calls Load exactly as before, so this is inert for every
        // module that does not set it. Added 1.1.6.
        //
        // Two things become possible with it, and neither could be done before:
        //
        //   A CASCADE. The host already calls Load BEFORE it reads Schema on every build, which is
        //   how the core pane varies its options per open. What was missing was the PENDING value:
        //   a pane could vary itself from what was SAVED, never from what was just picked. With a
        //   ReloadOnChange field feeding this, "choose a pet, then choose that pet's animation"
        //   works without an Apply and a reopen.
        //
        //   A PREVIEW. This is the channel BACKLOG.md specified for the long-standing "the pane
        //   cannot preview an unapplied dropdown value" item -- "a member carrying the pane's
        //   pending values, which the host already has to hand (it passes the same dictionary to
        //   Save on Apply)". Every "preview what I just chose" affordance in every module hit that.
        public Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> LoadPending { get; set; }

        // Optional live display updates. Notify after a cached Info value changes; the host coalesces
        // notifications onto its UI thread and reloads only existing Info rows. Editable controls,
        // pending values and the pane's layout are retained. No polling runs for this capability.
        // Load/LoadPending must remain quick and side-effect-free for a pane that uses it. A changed
        // schema still needs an explicit pane reload. Notifications while the pane is closed are inert;
        // its next open reads the latest values normally. Callable from any thread.
        public event Action InfoChanged;
        public void NotifyInfoChanged()
        {
            Action changed = InfoChanged;
            if (changed != null) changed();
        }
    }

    /// <summary>Per-module writable data folder (host-provisioned, path-isolated).</summary>
    public interface IModuleStorage
    {
        string DataDirectory { get; }
    }

    /// <summary>
    /// Per-module persisted settings, as strings, in the module's own data folder.
    ///
    /// This said "the host owns the atomic/locked writer and encrypts values whose field Kind is
    /// Secret". Corrected 2026-09-17 after an audit: BOTH halves were false, and a module author
    /// relying on either got the opposite of what they read.
    ///
    /// `Save()` writes through `ModuleKit.AtomicFile` (a temporary file, then a replace) in hosts
    /// built after 2026-11-14 (N-audit-1106-234), so a save lands whole or not at all; older hosts
    /// used a plain `File.WriteAllText` that an interrupted write could truncate. A settings.json that
    /// exists but does not parse is kept beside it as `settings.json.corrupt-<utc>` before the next
    /// save writes a new one, and a handle whose load failed merges only the keys it Set over a file
    /// that reads healthy again by then. Otherwise two `GetSettings` calls still hand back two
    /// INDEPENDENT in-memory dictionaries, so the last `Save` wins. The host serializes handles to one
    /// path inside its own process only; for cross-process safety (two app instances on one data
    /// root), `ModuleKit.CrossSessionLock` is in the DLL that ships beside you.
    ///
    /// Nothing here is ENCRYPTED. This type never sees the settings schema, so it cannot know which
    /// key was declared `SettingKind.Secret` -- the pane's Secret kind controls how a value is
    /// DISPLAYED (write-only, "leave blank to keep it"), not how it is stored. A value you put here
    /// is cleartext JSON on disk. The one module that stores an API key does its own DPAPI
    /// (`modules/AiBrain`), which is the pattern to copy. The Claude Code sign-in token is the one secret
    /// the host keeps for modules, since host 1.8.0: IHostCredentials, behind a grant the user gives.
    ///
    /// Two rules every implementation follows (stated 2026-10-01, RA-213, when the ModuleKit doubles were
    /// found breaking both): keys are compared ORDINALLY, case included, and `Set(key, null)` stores "",
    /// so a later `Get(key, fallback)` answers "" rather than the fallback.
    /// </summary>
    public interface IModuleSettings
    {
        string Get(string key, string fallback);
        int GetInt(string key, int fallback);
        bool GetBool(string key, bool fallback);
        void Set(string key, string value);
        bool Save();
    }

    /// <summary>
    /// Optional per-message speech-bubble styling a module passes with <see cref="IHost.Say(ICompanion,string,SpeechStyle)"/>
    /// / <see cref="IHost.SayAll(string,SpeechStyle)"/>. Every field is "unset" by default (null string / 0 /
    /// false), meaning "use the bubble's default look". A module owns its OWN style (typically loaded from its
    /// settings via ModuleKit's SpeechStyleSettings); the host is a dumb renderer that never stores a style or
    /// attributes one to a module. Additive: later fields default to the current look, so older callers are
    /// unaffected.
    /// </summary>
    public sealed class SpeechStyle
    {
        public string FontFamily { get; set; }   // null/blank => the bubble default (Segoe UI)
        public float FontSize { get; set; }        // points; <= 0 => default (9)
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public string TextColor { get; set; }      // "#RRGGBB" or "#AARRGGBB"; null/blank/invalid => default (black)
    }

    /// <summary>The host surface a module talks to. Events fire on the UI thread; services must be called
    /// on the UI thread unless noted.</summary>
    public interface IHost
    {
        // Read by the LOADER, not by modules: ModuleHost's MinHostVersion gate compares a module's declared
        // floor against this, through the interface so a test double can inject a version (every host-side
        // fake sets it, ModuleKit's RecordingHost defaults it to a high sentinel). A dead-code sweep that
        // counts module callers finds none and must not read that as unused (RA-205).
        string HostVersion { get; }
        bool SpeechEnabled { get; }
        double Volume { get; }          // 0..1
        // The display name the pet should address the user by, shared across modules (e.g. the AI brain
        // publishes it via SetOwnerName; the fortunes welcome reads it). "" when no module has set one, so
        // a consumer falls back to its own default (e.g. the Windows user name).
        string OwnerName { get; }

        // ---- lifecycle events (subscribe in Init) ----
        // Every event here is RAISED by the host. If you are adding one, wire the raise in the same change:
        // CompanionIdle and AnimationStarted were removed at the freeze precisely because they were not.
        event Action<ICompanion> CompanionSpawned;
        event Action<PokeInfo> CompanionPoked;
        event Action<ICompanion> CompanionLanded;
        event Action HostShutdown;

        // ---- host services ----
        // Say(pet, ...) is the DEFAULT for anything that is a reaction -- a poke, a drop, an answer, a landing
        // greeting. It belongs to one pet. SayAll is for announcements to the USER rather than to a pet (the
        // tray's speech test, a once-per-session welcome).
        //
        // SayAll does NOT make every pet speak at once. It used to, and this comment used to warn about it;
        // corrected 2026-09-17, because StartUp.ShowBubbleOnAll now picks exactly ONE speaker via
        // DefaultSpeaker(). Two consequences worth knowing before you choose a verb: the old reason to
        // avoid SayAll is gone, and -- the trap -- SayAll DROPS the message silently when no companion is
        // on screen, which is reachable from a tray entry or a pane. If the line matters, check that a
        // companion exists first. PlayAnimationAll really does hit every pet, so it is no longer the
        // parallel of SayAll despite the name.
        //
        // Speaking to a pet that has gone away is dropped, not redirected -- see IsCompanionAlive.
        void Say(ICompanion pet, string text);
        void SayAll(string text);
        // As Say/SayAll, but with an optional per-message SpeechStyle (font family/size, colour, bold/italic/
        // underline) the bubble renders. A null style -- or any unset field within it -- renders exactly as the
        // plain Say/SayAll, so this is a pure superset. Added in pre-rebase 1.8.0, which is 1.0.0 now: every host has
        // them, and the load gate refuses only a MinHostVersion above the running host, never an under-declared one.
        void Say(ICompanion pet, string text, SpeechStyle style);
        void SayAll(string text, SpeechStyle style);
        bool TryPlayAnimation(ICompanion pet, string animationName);
        // Play an emotion on every live pet: for each pet, the first candidate its XML actually
        // defines wins (the caller owns the emotion->animation-name mapping). Unlike SayAll, which
        // picks one speaker, this really does reach every persistent pet.
        void PlayAnimationAll(IReadOnlyList<string> animationCandidates);
        // Returns NULL for a pet that has gone away or a window handle the host cannot resolve, not an
        // empty ScreenContext. Documented 2026-09-17: both in-tree callers had discovered it by crashing
        // and now guard, and every other nullable member in this file says so explicitly, so the silence
        // here read as "never null".
        ScreenContext CaptureScreenContext(ICompanion pet);
        IDisposable RegisterHotkey(string combo, Action onPressed);
        // NEVER NULL from the shipped host, for any module id and whether or not the module declared
        // Storage: the host provisions <data root>\modules\<id> on first ask and hands it back. Test
        // doubles are another matter -- ModuleKit.Testing.RecordingHost returns null for a storage id no
        // test registered, and some host-side convention hosts return null for everything -- so a module
        // that wants to run under them tolerates a null. ModuleKit's ModulePaths is the tolerant shape:
        // FromStorage(null) yields HasRoot == false and a Warning naming the module, and every path
        // member throws that warning rather than falling back to %TEMP% (N-aibrain-02, 2026-09-30); a
        // module checks HasRoot, logs the Warning and runs with defaults, persisting nothing. (This line
        // said ModulePaths "degrades to scratch space" until RA-206 corrected it; that fallback wrote into
        // a folder nobody owned or swept, and it is gone.) Documented 2026-09-29 (F341): the contract was
        // silent and the two behaviours had to be inferred.
        IModuleStorage GetStorage(string moduleId);
        IModuleSettings GetSettings(string moduleId);

        // Publish the preferred user display name (see OwnerName). A module that owns the user's name (the AI
        // brain) sets it when enabled and clears it ("") when off, so other modules address the user the same.
        void SetOwnerName(string name);

        // Periodic "say something?" tick, arbitrated across modules by priority (higher first) until one
        // handler returns true (handled). Lets the AI module outrank Fortunes for the shared drop loop.
        IDisposable RegisterDropResponder(int priority, Func<bool> onDrop);

        // The FIRST poke of a fresh right-click session ("say something about this?"), arbitrated the same
        // way as the drop: highest priority first until one handler returns true (handled). Separate from
        // the CompanionPoked event, which stays a plain broadcast every module sees: this chain is the one that
        // gets to SPEAK, so exactly one module wins it. The base's own poke escalation (ignore -> sass ->
        // escape) is unaffected and still runs off the raw poke count. A module registered here is also
        // what the user's "Trigger Speech" preference selects between (registration id = module id).
        IDisposable RegisterPokeResponder(string moduleId, int priority, Func<bool> onPoke);

        // ---- pet-aware responders (host 1.0.0+, pre-rebase 1.5.0): PREFER THESE ----
        // Same two arbitrated chains, but told WHICH pet the reaction belongs to. Use them: a reaction is
        // always about one pet, and answering with SayAll makes every pet on screen say the same line at the
        // same moment -- which is what the argument-less versions above forced, because the host had no way to
        // tell a module who was poked. Both styles share ONE priority order, so mixing them is safe and a
        // module that has not migrated still competes fairly.
        //
        // Deliberately NOT overloads of the two members above. A parameterless `delegate { ... }` converts to
        // both Func<bool> and Func<ICompanion,bool> with no better-conversion tie-breaker, so overloading would make
        // `RegisterDropResponder(0, delegate { return true; })` fail to compile as CS0121 for anyone who
        // recompiles -- and LangVersion 7.3 means that spelling is everywhere. Binary compatibility would have
        // survived; source compatibility would not.
        IDisposable RegisterCompanionDropResponder(int priority, Func<ICompanion, bool> onDrop);
        IDisposable RegisterCompanionPokeResponder(string moduleId, int priority, Func<ICompanion, bool> onPoke);

        // Is this pet still on screen? A module can hold an ICompanion indefinitely -- there is no CompanionRemoved event
        // -- so a handle captured before a slow await may name a pet the user has since removed. Check before
        // acting on a stale handle; speaking to a dead pet is silently dropped rather than shown somewhere else.
        //
        // On IHost rather than ICompanion on purpose: ICompanion is implemented by module test doubles (ModuleKit ships
        // FakeCompanion), so adding a member there would break modules on recompile. IHost is implemented only by
        // hosts and their fakes.
        //
        // A PREVIEW pet answers false here for its whole life, while ICompanionPreview.IsAlive answers true
        // (RA-277): previews are transient and are not counted among the persistent pets this walks, so an
        // authoring module must ask the preview handle, not this, before speaking to its preview.
        bool IsCompanionAlive(ICompanion pet);

        // ---- fullscreen (host 1.0.0+, pre-rebase 1.9.9) ----
        // True while a FULLSCREEN window exists on ANY monitor -- foreground or not. Deliberately not "the
        // foreground window is fullscreen": an alt-tabbed game still owns its VRAM and its exclusive swap
        // chain, so the thing a module must avoid disturbing is still there when the game is not focused.
        // Maximised windows do NOT count; they leave the taskbar visible and are ordinary windows.
        //
        // This is the same scan that already keeps pets off a fullscreen game (FullscreenScan), exposed rather
        // than reimplemented, so there is one implementation of one policy and it is the one with the
        // self-test. Cheap to call: the answer is cached on the scan the pets already run.
        //
        // The motivating case is a local LLM: several GB of VRAM claimed while a game already owns it can take
        // the game down, so a module should decline the work and fall back to something free.
        //
        // UI thread, like every service here. "Cached" means cached on the companions' own scan cycle:
        // when nothing has scanned for two seconds (no companion on screen, or startup) a read RUNS the
        // scan itself, about 0.6 ms of window enumeration. The host raises FullscreenChanged on the UI
        // thread even if a caller breaks the thread rule, so a handler never runs on another module's worker.
        bool IsFullscreenActive { get; }

        // Raised when IsFullscreenActive changes, with the new value. Lets a module react to a game STARTING
        // rather than discovering it at its own next tick -- which matters when the reaction is "release the
        // VRAM you are holding", because by the next tick the damage is done.
        //
        // IsFullscreenActive is the VRAM question ("is a game running anywhere?"). Whether the user can SEE a
        // particular companion is a different question with a different answer on more than one monitor: a
        // companion moves off a fullscreen monitor to a free one and is in plain view there. That one is
        // ICompanionStandDown below (host 1.5.0), which the host implements beside this interface.
        event Action<bool> FullscreenChanged;

        // ---- audio (host 1.0.0+, pre-rebase 1.6.0) ----
        // Play a sound through the app's SHARED output: the same mixer and device the pet's own animation
        // sounds use, so one volume and one device picker govern everything the app emits. `audio` is a
        // self-describing container the host decodes (WAV or MP3), which keeps sample formats out of the
        // contract entirely -- ModuleKit's WavAudio.FromPcm wraps raw samples for you.
        // `volume` is 0..1 RELATIVE to the user's master volume, which the host applies: a module can be
        // quieter than the pet, never louder, and a master of 0 means silence.
        // Requires ModulePermissions.Audio. Returns false whenever nothing will be heard -- refused (a call made
        // during Init included, see the header), no usable device, muted, undecodable, more than 2 channels, or
        // over the size cap. That single bool is what
        // lets a caller fall back to showing a bubble instead.
        //
        // Deliberately no completion callback and no IsSoundPlaying: a caller knows the duration of the audio
        // it just produced and can time its own queue, whereas a callback would mean invoking module code from
        // the audio callback thread. The duration is FRAMES / sample rate, a frame being one sample per channel:
        // for the interleaved array WavAudio.FromPcm takes, its length / channels / sample rate (96,000 stereo
        // samples at 48 kHz are 1 s, not 2).
        //
        // THREAD-SAFE, unlike the rest of this interface: PlaySound and StopSound may be called from any
        // thread. The host takes them straight to the shared audio output under its own lock
        // (AudioOutput.PlayOwned / StopOwned) and touches no window on the way; the host's own notification
        // path already hands a custom chime's read and decode to a pool thread, and Reminder 1.0.7 calls
        // PlaySound from one for a custom chime (F188). Whatever thread it comes from, a call that cannot
        // play answers false and never throws. PlayNotificationSound below stays a UI-thread call like every
        // other service here; a module that wants the shared chime off-thread marshals the call.
        bool PlaySound(string moduleId, byte[] audio, double volume);

        // Stop whatever this module is currently playing -- barge-in, or the user switching the voice off.
        // Only ever affects that module's own sounds, never the pet's animation audio. NOT permission-gated:
        // refusing a module the right to go quiet is nonsense, and it is strictly weaker than what it already
        // did to make the sound. True when something was actually cut.
        bool StopSound(string moduleId);

        // Play the notification sound THE USER CHOSE, in Preferences, for the whole application.
        // Gated on ModulePermissions.Audio exactly like PlaySound (so refused during Init, see the
        // header), and it honours the same three layers: the notificationSounds master switch, the
        // master volume, and the output device.
        // Added 1.1.6.
        //
        // It exists because before it, "the app's notification sound" was not a thing a module
        // could reach -- or a thing that existed at all. The only audio a module could make was
        // bytes it shipped itself, so Reminder embedded its own chime, and any second module
        // wanting to chime would have embedded a different one. Four modules, four chimes, none of
        // them the one the user picked.
        //
        // Returns false when it did not play, and deliberately does not say why -- same contract as
        // PlaySound. A module that wants its OWN sound still uses PlaySound; this is for the shared
        // one.
        bool PlayNotificationSound(string moduleId);

        // ---- speech interception (host 1.0.0+, pre-rebase 1.6.0) ----
        // Offered every utterance BEFORE any bubble is drawn, highest priority first, until one responder
        // returns true. Returning true means "I OWN THE OUTPUT of this line; stop offering it" -- which is NOT
        // the same as "I spoke it". Whether a bubble appears is the separate SpeechRequest.SuppressBubble.
        // With nothing registered this is a no-op and behaviour is byte-for-byte what shipped before.
        //
        // Requires ModulePermissions.Voice, checked when the chain is RAISED rather than here: ModuleHost
        // calls Init before adding a module to its loaded list, so a registration-time check would answer
        // false for the very module registering and silently refuse everyone.
        IDisposable RegisterSpeechResponder(string moduleId, int priority, Func<SpeechRequest, bool> onSpeech);

        // Browse and download a module's downloadable content from the app's HTTPS-fetched, SHA-256-pinned
        // catalog (kind = one of CatalogKinds). The HOST performs the catalog fetch, the per-asset URL
        // validation, the download, and the hash verification; the module decides only what to keep and
        // where to write it inside its own storage. Both throw on a network/verification failure, so a
        // caller reports the message rather than trusting partial content.
        //
        // The fetch reads the host's SHARED catalog copy, which lives up to 90 seconds (RA-279, since F334):
        // a module's own "check online" pressed twice inside that window is answered from the copy the
        // first press fetched, and only the host panes' "Check ... online" buttons drop it early. A pack
        // published in the last minute and a half may therefore be missing from a second press.
        System.Threading.Tasks.Task<IReadOnlyList<CatalogItem>> FetchCatalogItemsAsync(string kind);
        System.Threading.Tasks.Task<byte[]> DownloadCatalogItemAsync(string kind, string id);

        // The pet inspection/authoring/placement service (see ICompanionManager). Never null: when the named module
        // has not declared ModulePermissions.Companions a refusing instance is returned (enumerations come back
        // empty, fallible verbs return false with a reason), matching how RegisterHotkey degrades to a no-op
        // handle rather than throwing into a module. A DECLARING module gets the same refusing instance when it
        // asks during its own Init (see the header); its reasons name both causes, the undeclared flag and the
        // call from Init, since the gate cannot tell them apart. That refusal is not kept, so ask again once
        // Init has returned and the real service comes back.
        ICompanionManager GetCompanionManager(string moduleId);

        // True when the app is presenting itself dark. A module that owns a WINDOW needs this to match the
        // rest of the app, and it cannot work it out for itself: the user's choice is light / dark / SYSTEM,
        // and only the host knows which of those is set. Reading the OS theme directly (the only option
        // before this existed) is right for "system" and wrong the moment someone pins the opposite.
        // Re-read it when you build UI rather than caching: a preference change takes effect on the next open.
        bool IsDarkTheme { get; }

        // Write a line to the app's own diagnostic log, tagged with the calling module's id. Before this, a
        // module's only way to report anything was to make the pet SAY it, which is not a diagnostic channel.
        // Deliberately not behind a permission: it is strictly less capable than the storage a module already
        // has, and the alternative is modules inventing private log files nobody knows to look at. Cheap and
        // best-effort -- it never throws, and it is dropped when the log is unavailable.
        void Log(string moduleId, string message);

        // Ask the user to pick existing files. The HOST owns the dialog, so a module needs no UI framework
        // of its own (modules stay data + delegates). Returns the chosen full paths, or an empty list when
        // the user cancels. Extensions are bare, dot-less ("txt"); call from a PaneAction (UI thread).
        IReadOnlyList<string> PickFilesToOpen(string title, string fileKindLabel, IReadOnlyList<string> extensions);

        // Open an HTTPS link in the user's browser (e.g. "where do I download this optional dependency?").
        // Requires the calling module to declare ModulePermissions.Network — launching a browser is weaker
        // than the raw network access that flag already grants, but it IS user-visible, so it stays behind
        // a declared capability rather than being free to any module. The host validates the URL (HTTPS,
        // real host, no userinfo, length-bounded) and swallows failures. Returns false when refused, a call made
        // during Init included (see the header).
        bool OpenLink(string moduleId, string httpsUrl);

        // ---- shared context (host 1.0.0+, pre-rebase 1.9.0) ----
        // A tiny host-mediated key/value channel so one module can hand a fact to another WITHOUT a direct
        // reference — modules load in separate contexts and cannot call each other. The publisher owns its key
        // namespace by convention (dotted, e.g. "meeting.current"); the value is an opaque JSON string the host
        // never parses. Reading an unset key returns "". ContextChanged fires with the key that changed, on the
        // UI thread, so a reader reacts without polling. Live process state, not settings: it is unpersisted and
        // cleared on restart, and deliberately ungated (it is strictly weaker than the storage a module has).
        // Added in pre-rebase 1.9.0, which is 1.0.0 now: every host has them, and the load gate refuses only a
        // MinHostVersion above the running host, never an under-declared one.
        void PublishContext(string moduleId, string key, string valueJson);
        string ReadContext(string key);

        // READ AT USE, unless you must act ON the change. Decided 2026-09-17; the reasoning is in
        // docs/DESIGN-REGISTER.md under "Settled
        // decisions". The host RETAINS every published value for the life of the process, so ReadContext at the
        // instant you need the value cannot miss anything, needs no cached field, and needs no unsubscribe in
        // Shutdown. A SUBSCRIBER sees only changes that happen while it is attached, and a publisher may
        // legitimately publish once an hour before the value is wanted (Reminder publishes meeting.current only
        // when the JSON changes), so a module that loads late, or that only cares at the moment a user presses
        // something, has nothing to gain here and one more handler to detach. Remembrance is the shipped
        // example of the pull: it calls ReadContext inside StartRecording.
        //
        // This event is therefore for the OTHER kind of reader -- one that must do something the moment the
        // fact changes rather than the moment it is used -- including out-of-tree modules, which is why it
        // stays on the ABI. AgentBroker subscribes to AgentFlow's aggregate approval observation and also reads
        // the retained value on attachment for late load; it detaches in Shutdown. ModuleKit.Testing.RecordingHost raises it inline on the
        // caller's thread, which is what the host does for a publish made on the UI thread; a publish from a worker
        // thread is posted to the UI thread here and raised at once on the worker there (N-host-runtime-02), so a
        // subscriber can be unit-tested against the shipped double for UI-thread publishes only.
        event Action<string> ContextChanged;

        // ---- contributions (register in Init) ----
        void AddTrayItems(IEnumerable<TrayItem> items);
        void AddOptionsPane(OptionsPane pane);
    }

    // ---- per-companion fullscreen stand-down (host 1.5.0+) ----
    // Whether the user can see a companion right now, as the host's own stand-down decides it. A companion on a monitor a
    // fullscreen window occupies moves to a free monitor, and is in plain view there; one with nowhere to go (a single
    // screen, every screen blocked, a pinned companion or a child) hides until the screen clears. While it is stood down
    // the host HOLDS its speech, saying only the latest line once the monitor clears, so anything a module would say to
    // it now is either late or lost. That is the question a module must ask before starting work whose only output is
    // something that companion says: IHost.IsFullscreenActive answers "is anything fullscreen anywhere", which on more
    // than one monitor is true while the companion sits in view beside the game (the owner's report of 2026-10-07: AI
    // Brain refused its hotkey on Claude Code because a game ran on ANOTHER monitor).
    //
    // A separate interface rather than a member of IHost, deliberately. ModuleKit.Testing.RecordingHost implements IHost
    // and ships inside every module's zip, so a new IHost member changes every module's payload and forces every module
    // to republish; the last IHost addition (IsFullscreenActive, pre-rebase 1.9.9) did exactly that. The host's IHost
    // implements this too, so a module asks with `host as ICompanionStandDown`; a module that relies on it declares
    // MinHostVersion 1.5.0, after which the cast cannot come back null except on a test double.
    //
    // False for a companion that is not alive, or a preview. UI thread, like every service on IHost.
    public interface ICompanionStandDown
    {
        bool IsCompanionStoodDown(ICompanion pet);
    }

    // ---- whether a hotkey registered (host 1.13.0+) ----
    // IHost.RegisterHotkey hands back a handle whether or not Windows accepted the combo. A combo another application
    // already holds, or one that does not parse, gets a handle that does nothing, and until this interface the module could
    // not tell, so its pane could not say "hotkey unavailable" (N-audit-1106-013; the host's log has named the refusal and
    // the module since the burn-down before). The host's handle implements this too, so a module asks
    // `handle as IHotkeyRegistration`. Null from the cast means a host older than the interface, or a test double; a module
    // that relies on it declares the MinHostVersion of the host that ships it. An optional interface rather than an IHost
    // member, for the reason ICompanionStandDown gives above.
    public interface IHotkeyRegistration
    {
        // True while the hotkey will fire: false when Windows refused it, and false once the handle is disposed, which
        // unregisters it. Read it when you need to know, not once at registration.
        bool Registered { get; }
        // Why it will not, in words a pane can show, e.g. "the hotkey 'Ctrl+Alt+A' will never fire: it is already held by
        // another application or another hotkey (Win32 error 1409)". Null when Registered, and for an empty combo, which
        // asked for nothing.
        string Reason { get; }
    }

    // ---- questions by the clock (host 1.6.0+) ----
    // A module asks the user something with two to four answers -- "Your meeting looks over. Keep recording?" -- and gets
    // back which one they picked, or that nobody answered. The HOST draws it: a small card just above the notification
    // area, never the companion's speech bubble, so a question does not depend on a companion being on screen, does not
    // move with one, and is hidden from screen capture (a meeting title on a card must not appear in a screen share). The
    // owner chose that surface on 2026-10-15; the decisions are under "#### feature/tray-questions" in
    // docs/DESIGN-REGISTER.md.
    //
    // One card at a time; the rest queue. While the user is presenting, a fullscreen window covers the tray's monitor, or
    // the session is locked, the card is HELD rather than shown, and a held question's countdown stands still unless the
    // module said its no-answer outcome is safe to apply unseen (RunsWhileHeld). The countdown is the host's: it renders
    // "No answer in 1:42 -> Stop now" itself, so Text should not carry a time that would go stale on screen.
    //
    // THE HOST APPLIES NOTHING. It reports what happened and the module acts on it, including on a timeout, where the
    // answer carries TimeoutChoiceId exactly as if that button had been pressed. So a module's no-answer behaviour lives in
    // the module, where its tests are.
    //
    // A separate interface rather than a member of IHost, for the reason ICompanionStandDown gives above: a new IHost member
    // changes RecordingHost and so every module's payload. The host's IHost implements this too, so a module asks with
    // `host as ITrayQuestions`, and a module that uses it declares MinHostVersion 1.6.0. There is no soft fallback for an
    // older host: these types live in this assembly, so code that names them fails to load against an older Contracts.dll
    // whether or not the cast would have come back null. A module's self-test supplies its own double (a RecordingHost
    // subclass implementing this), as AI Brain does for ICompanionStandDown; ModuleKit carries none, on purpose.
    public interface ITrayQuestions
    {
        // Callable from any thread. The returned Task NEVER faults and is never cancelled: every way a question can end is
        // an Outcome, and it completes on the UI thread with continuations run asynchronously, so an `await` on the UI
        // thread resumes there and module code never runs inside the host's click handler or timer tick.
        //
        // Cancelling `withdraw` takes the question down and answers Withdrawn. A withdraw races a click: whichever reaches
        // the UI thread first wins, so a module that withdraws must still handle Chosen.
        //
        // The question is COPIED when asked; changing the object afterwards changes nothing on screen. A question the host
        // will not take (see TrayQuestion's rules) answers Refused at once, with Reason saying why.
        System.Threading.Tasks.Task<TrayAnswer> AskAsync(string moduleId, TrayQuestion question,
            System.Threading.CancellationToken withdraw);
    }

    /// <summary>What a module asks. The host refuses (TrayQuestionOutcome.Refused) anything outside these rules rather
    /// than trimming it, so a module learns of the mistake in its own self-test and not from a user's screen.</summary>
    public sealed class TrayQuestion
    {
        // Names the question in the diagnostic log, which is the ONLY part of it the log ever carries: users attach that
        // file to issues, and the text can carry a meeting title. 1-64 characters of [A-Za-z0-9._-]. A second question
        // from the same module with the same Key while the first is pending is refused.
        public string Key { get; set; }

        // Optional heading, up to 64 characters. The card already names the module, from the host's own record of it.
        public string Title { get; set; }

        // The question, 1-240 characters after control characters are stripped and whitespace collapsed. Never logged.
        public string Text { get; set; }

        // Two to four answers, in display order. Ids unique, labels unique ignoring case (a screen reader must be able to
        // tell the buttons apart). Labels up to 24 characters. There is no close button: one of these always ends it.
        public IReadOnlyList<TrayChoice> Choices { get; set; }

        // Which answer applies when nobody answers. Must be one of Choices' ids.
        public string TimeoutChoiceId { get; set; }

        // How long the card waits for an answer once on screen, 15 seconds to 60 minutes. Counts only while the card can
        // be seen, unless RunsWhileHeld.
        public TimeSpan Timeout { get; set; }

        // Optional absolute end, 5 seconds to 24 hours ahead: the question is pointless after it ("join the meeting" past
        // its start). Reached on screen it answers TimedOut; reached while held or queued, Expired. Both carry
        // TimeoutChoiceId.
        public DateTimeOffset? Deadline { get; set; }

        // True when TimeoutChoiceId is safe to apply without the user ever having seen the card ("stop and save the
        // recording"): the countdown then keeps running while the card is held or queued, and such a question goes ahead
        // of ones that are not urgent. False (the default): a held question waits, with its countdown standing still.
        public bool RunsWhileHeld { get; set; }
    }

    /// <summary>One answer on a <see cref="TrayQuestion"/>. Id: 1-32 characters of [A-Za-z0-9._-], returned in
    /// <see cref="TrayAnswer.ChoiceId"/>. Label: what the button says, 1-24 characters, shown literally.</summary>
    public sealed class TrayChoice
    {
        public TrayChoice() { }
        public TrayChoice(string id, string label) { Id = id; Label = label; }
        public string Id { get; set; }
        public string Label { get; set; }
    }

    /// <summary>How a question ended. Numbered from 1 so a default(TrayAnswer) can never read as Chosen.</summary>
    public enum TrayQuestionOutcome
    {
        Chosen = 1,     // the user pressed ChoiceId
        TimedOut = 2,   // seen, not answered: ChoiceId is TimeoutChoiceId
        Expired = 3,    // ended by Deadline, or a RunsWhileHeld countdown, while held or queued: ChoiceId is TimeoutChoiceId
        Withdrawn = 4,  // the module cancelled `withdraw`. ChoiceId null
        Cancelled = 5,  // the host took it down (the app is closing, or the module was unloaded). ChoiceId null; apply
                        // nothing -- the module's own Shutdown owns its cleanup, and this continuation may never run
        Refused = 6,    // never queued: see Reason. ChoiceId null
    }

    /// <summary>The end of a <see cref="TrayQuestion"/>.</summary>
    public sealed class TrayAnswer
    {
        public TrayQuestionOutcome Outcome { get; set; }
        public string ChoiceId { get; set; }

        // Whether the card was on screen at any point, so a module can tell "you saw this and let it go" from "this ended
        // while you were presenting".
        public bool WasShown { get; set; }

        // Refused only: a fixed token such as "no-text", "too-many-choices", "duplicate-key", "rate-limited",
        // "unknown-module", "not-available". Never contains the question's text.
        public string Reason { get; set; }
    }

    // ---- the catalog as listed, refusals included (host 1.7.0+) ----
    // IHost.FetchCatalogItemsAsync answers only the entries the host OFFERS. An entry that breaks one of the host's catalog
    // rules (a description past its bound, a download address that is not this project's, a pack format it does not
    // read) is refused alone and the rest of the catalog stays usable (feature/catalog-insight), so from a module's side
    // a refused entry simply was not there: Fortunes' "Available online" could not say that the pack the user looked for
    // is in the catalog and why it is not offered (BACKLOG N-catalog-insight-05). This answers the same list from the
    // same read, plus the entries of that kind the host refused, each with its id and a fixed category.
    //
    // NEVER THE CATALOG'S OWN TEXT. The host's rule ("description is 1049 characters, the limit is 1024") and the name
    // the catalog gave a refused entry are remote data, which the host's own panes sanitise and bound before showing; a
    // module gets an enum, an integer and an id that passed the host's safe-id rule, or "" when the id itself was the
    // fault. The module words the reason in its own voice; the diagnostic log carries the host's full rule.
    //
    // A separate interface rather than a member of IHost, for the reason ICompanionStandDown gives above: a new IHost
    // member changes RecordingHost and so every module's payload. The host's IHost implements this too, so a module asks
    // with `host as ICatalogListing`, and a module that uses it declares MinHostVersion 1.7.0 (these types live in this
    // assembly, so code that names them fails to load against an older Contracts.dll). A module's self-test supplies its
    // own double, a RecordingHost subclass implementing this; ModuleKit carries none, on purpose.
    public interface ICatalogListing
    {
        // As FetchCatalogItemsAsync, from ONE read of the host's shared catalog copy, so Items and Refused can never
        // describe two different catalogs: Items is exactly what FetchCatalogItemsAsync answers for that read. Throws
        // exactly when it throws (no answer, or a catalog refused whole), so a caller keeps its one failure path. An
        // unknown kind answers two empty lists.
        System.Threading.Tasks.Task<CatalogListing> FetchCatalogListingAsync(string kind);
    }

    /// <summary>Optional catalog operations for a button a module contributes during Init. The host starts
    /// the bound operation only when dispatching that module's action. A module can keep InvokeAsync
    /// for older hosts. A listing includes refused entries, as for ICatalogListing.</summary>
    public interface IPaneCatalogActions
    {
        void BindListing(PaneAction action, string kind,
            Func<System.Threading.Tasks.Task<CatalogListing>, System.Threading.Tasks.Task<string>> show);

        /// <summary>The host snapshots the checked IDs on the action's list card before starting.
        /// Each receive gets verified bytes or a failure, in order, on the UI context. The host
        /// calls finish once for every started batch, including a partial batch on cancellation
        /// or receipt failure, then disposes it even if finish throws.</summary>
        void BindSelectedDownloads<TBatch>(PaneAction action, string kind,
            Func<IReadOnlyList<string>, TBatch> begin,
            Func<TBatch, string, byte[], Exception, System.Threading.Tasks.Task> receive,
            Func<TBatch, System.Threading.Tasks.Task<string>> finish) where TBatch : class, IDisposable;
    }

    /// <summary>One read of the catalog for one kind: what is offered, and what was refused.</summary>
    public sealed class CatalogListing
    {
        // The offered entries, as FetchCatalogItemsAsync would answer them. Never null from the host.
        public IReadOnlyList<CatalogItem> Items { get; set; }

        // The refused entries of the same kind, in catalog order. Never null from the host; empty on a clean read.
        public IReadOnlyList<RefusedCatalogItem> Refused { get; set; }
    }

    /// <summary>A catalog entry the host refused: which one, and the category of rule it broke.</summary>
    public sealed class RefusedCatalogItem
    {
        // The entry's id when the id passed the host's own rules (1 to 64 letters, digits, '.', '_' or '-', not a
        // Windows device name), so it is safe to show and to compare with an installed id. "" when the id was the
        // fault (BadId, DuplicateId) or the whole list was refused (ListUnreadable): Position names it then.
        public string Id { get; set; }

        // 1-based position in its kind's list in catalog.json; 0 for ListUnreadable, which is about the whole list.
        public int Position { get; set; }

        public CatalogRefusalReason Reason { get; set; }
    }

    /// <summary>The category of catalog rule a refused entry broke. A host newer than the module may add categories:
    /// read a value you do not know as <see cref="Other"/>.</summary>
    public enum CatalogRefusalReason
    {
        Other = 0,              // a rule with no category of its own here (and any value a module does not know)
        Unreadable = 1,         // the entry is not a JSON object, or could not be read at all
        ListUnreadable = 2,     // the kind's whole list is not a JSON array, so no entry of the kind is offered
        BadId = 3,              // no id, or one that is not a safe id
        DuplicateId = 4,        // an id an earlier entry of the kind already uses; the earlier entry keeps it and is offered
        BadText = 5,            // no name, or a name, group, author, description or licence longer than the host takes
        UnsupportedFormat = 6,  // a pack whose data format (dataSchema) this host does not read
        BadChecksum = 7,        // the SHA-256 its download would be checked against is not 64 hex characters
        UntrustedAddress = 8,   // its download address is not this project's own file for that id
        OutOfBounds = 9,        // a size or count outside what the host loads (bytes, lines, animations, sounds)
    }

    // ---- one Claude Code sign-in for the modules that use it (host 1.8.0+) ----
    // AI Brain and Remembrance each kept their own `claude setup-token` token, sealed in their own folder, so a user who ran
    // both on Claude Code pasted it twice (BACKLOG N-cli-token-02; the owner's decision of 2026-10-29: build the shared
    // store, and keep ONE token, either one). This is that store: the host keeps one sealed copy and hands it to the
    // modules the user allows. Codex is out of scope on purpose: its refresh tokens are single-use, so a copy shared
    // between two processes would sign one of them out.
    //
    // WHO MAY ASK. A caller passes its own module id (the same self-declared id every IHost verb takes; modules are not
    // contained, see docs/module-ecosystem-roadmap.md). The host answers only a LOADED module that declares
    // ModulePermissions.ClaudeCodeSignIn AND that the user has allowed: the grant is recorded per module by the host, given
    // or taken back on the module's row in the Modules pane, and given by a yes to an update that adds the flag or by Allow
    // on the question the app asks at start for a declaring module with no answer yet (one the MSI installed). Otherwise
    // the answer is Denied (not declared) or ConsentRequired (not allowed), and nothing is read, written or moved. A module
    // is published to the host only after its Init returns, so a call made from Init is refused the same way: ask later.
    //
    // ONE CREDENTIAL, BY A FIXED ID. HostCredentialId names it; there are no free-form keys, and an id this host does not
    // know is Denied.
    //
    // THE STORE'S LIFE. Never used (nothing saved, nothing removed); then holding a token; then removed. A module moving a
    // token it kept before 1.8.0 into the store calls ImportCredentialIfUnset, which takes it only while the store has
    // never been used, or holds something unusable (Unreadable, NotAToken), in ONE host transaction under one lock: once
    // anything has been saved, imported or removed, an import is refused (NotImported), so a token removed through one
    // module is never brought back by another module's old copy. That old copy is the caller's to delete then. A Remove on
    // a store never used removes nothing and leaves it never used (NothingToRemove at revision 0, nothing written, nothing
    // announced): there is no shared sign-in to remove, and closing the store would refuse another module's old token at
    // its first use. Each module's own old copy is that module's to delete.
    //
    // REVISIONS. Every committed change has a new revision; a reading carries the revision it describes, and each commit
    // the revision it made. CredentialChanged is a HINT, raised in this process only: a second instance of the app on the
    // same data folder changes the store without it, so compare the revision of a fresh reading before trusting anything
    // you learnt under an older one, and ignore an event for a revision you already hold (your own commit's included).
    //
    // WHAT "Saved" MEANS. Unsealed and shaped like a token; never that it still signs in, which only a call can show. The
    // owner's "keep one, either" means the token kept may be an expired one when two were saved; the fix is to paste a
    // working one.
    //
    // REMOVE takes the app's saved copy away. It does not revoke the token at Anthropic, a Claude Code child already started
    // keeps the environment it was given, and an older copy of a module that still keeps its own token is not touched.
    //
    // Storage: <data folder>\credentials, sealed with DPAPI for the current Windows user, outside every module's folder, so
    // uninstalling one module leaves the sign-in for the others; a factory reset deletes it with the data folder. Values
    // never reach the log, an event or an outcome.
    //
    // Callable from any thread; each member is short, synchronous file work. A separate interface rather than an IHost
    // member, for the reason ICompanionStandDown gives: RecordingHost and every module's payload stay as they are. A module
    // asks with `host as IHostCredentials` and declares MinHostVersion 1.8.0; a test double implements it on a RecordingHost
    // subclass, and ModuleKit carries none.
    public interface IHostCredentials
    {
        // The credential's state and, when Saved, its value; with the revision the reading describes.
        HostCredentialReading ReadCredential(string moduleId, HostCredentialId credential);

        // Replace whatever is saved with this value: Saved with the new revision, or Refused with the Problem, the saved
        // one left as it was. The host refuses what cannot be a Claude Code sign-in token, by the shared runner's rule
        // (CodingAgentCli.CheckClaudeToken) applied to the value as given, never trimmed: an empty value, one longer than
        // 4,096 characters, a space (a leading or trailing one included), a control character
        // or anything outside printable ASCII, an Anthropic API key (it starts sk-ant-api), a web address (it holds :// or
        // starts www.), and any character outside RFC 6750's bearer-token set (letters, digits and - . _ ~ + /, with = only
        // at the end). Problem names the reason; the module's own check comes first.
        HostCredentialCommit TrySaveCredential(string moduleId, HostCredentialId credential, string value);

        // A token the module kept before 1.8.0: Imported while the store has never been used or holds nothing usable,
        // otherwise NotImported with the store's current revision (see THE STORE'S LIFE above).
        HostCredentialCommit ImportCredentialIfUnset(string moduleId, HostCredentialId credential, string value);

        // Removed (a value was saved, usable or not), or NothingToRemove when nothing was saved (never, or removed already),
        // which writes nothing: a store never used stays open to an import (see THE STORE'S LIFE above).
        HostCredentialCommit RemoveCredential(string moduleId, HostCredentialId credential);

        // After a commit (Saved, Imported, Removed; a NothingToRemove commits nothing) has reached the disk and every lock is
        // released: which credential, and the revision now current. Raised on the UI thread, each handler on its own, so a
        // handler that throws is logged and the others still run. Only to a module the store would answer when it is raised
        // (loaded, declaring the flag, allowed by the user): a module refused the sign-in hears no change and no revision,
        // and hears the next one once it is allowed. The host knows a handler's module from the Init that added it, so
        // SUBSCRIBE IN Init: a handler added at any other time is never called. Unsubscribe in Shutdown.
        event Action<HostCredentialId, long> CredentialChanged;
    }

    /// <summary>The credentials the host keeps for modules (<see cref="IHostCredentials"/>). Fixed, so no module names a
    /// path or a key.</summary>
    public enum HostCredentialId
    {
        ClaudeCodeSignIn = 1,   // a `claude setup-token` token, for Claude Code children's CLAUDE_CODE_OAUTH_TOKEN
    }

    /// <summary>What a reading found. Numbered from 1, so a default value is none of them.</summary>
    public enum HostCredentialState
    {
        None = 1,             // nothing saved: never, or removed
        Saved = 2,            // unsealed and shaped like a token; not proof that it still signs in
        Unreadable = 3,       // saved, but this Windows account cannot unseal it, or the store's file is damaged
        NotAToken = 4,        // unsealed, but nothing a token can be
        Denied = 5,           // the caller is not a loaded module declaring ModulePermissions.ClaudeCodeSignIn
        ConsentRequired = 6,  // declared, but the user has not allowed it for this module
        Unavailable = 7,      // the store could not be read now (its lock timed out, or the disk refused)
    }

    /// <summary>One reading of a host-kept credential.</summary>
    public sealed class HostCredentialReading
    {
        public HostCredentialState State { get; set; }
        // Saved only; null otherwise.
        public string Value { get; set; }
        // The committed revision this reading describes: 0 for a store never written; -1 when no revision was read: the
        // state is a refusal (Denied, ConsentRequired), Unavailable, or Unreadable because the store's file is too damaged
        // to hold one. An Unreadable file that still holds a revision (a value this Windows account cannot unseal, or a
        // state this host does not know) reads at that revision.
        public long Revision { get; set; }
    }

    /// <summary>How a change to a host-kept credential ended. Numbered from 1, so a default value is none of them.</summary>
    public enum HostCredentialOutcome
    {
        Saved = 1,
        Imported = 2,
        NotImported = 3,      // the store has been used, so the caller's old copy is not taken (delete it)
        Removed = 4,
        // Nothing was saved (never, or removed already), and nothing is written: a store never used stays open to an
        // import, one removed already stays closed (see THE STORE'S LIFE). Said "closed to imports all the same" until
        // N-audit-1106-134, which fca125a had reversed.
        NothingToRemove = 5,
        Refused = 6,          // the value is nothing a token can be: see Problem
        Denied = 7,
        ConsentRequired = 8,
        Unavailable = 9,      // nothing was committed: the lock timed out, or the disk or DPAPI refused
    }

    /// <summary>The end of a change to a host-kept credential.</summary>
    public sealed class HostCredentialCommit
    {
        public HostCredentialOutcome Outcome { get; set; }
        // The revision committed (Saved, Imported, Removed), or the current one when nothing was committed and it could
        // be read (NothingToRemove commits nothing: 0 for a store never used, the removal's revision for one removed
        // already); -1 when it could not.
        public long Revision { get; set; }
        // Refused and Unavailable: why, in a short sentence that never carries the value. "" otherwise.
        public string Problem { get; set; }
    }

    /// <summary>A DesktopAICompanion plugin. Implemented by exactly one public class per module DLL.</summary>
    public interface IModule
    {
        ModuleInfo Info { get; }
        void Init(IHost host);
        void Shutdown();
    }
}
