using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace DesktopAICompanion.AgentFlow
{
    /// <summary>
    /// What a read of the Claude Code webview found: the option labels, and the tool being asked
    /// about. An empty <see cref="Options"/> means no prompt was on screen, which is the normal
    /// case and is never an error.
    /// </summary>
    internal sealed class PromptView
    {
        public string TargetId;
        /// <summary>Which agent rendered this prompt. Decides which click expression is used,
        /// because the two panels share no markup at all.</summary>
        public string Agent = CdpApprover.AgentClaude;
        public string ToolName = "";
        /// <summary>
        /// The header's static text with the path removed -- "Make this edit to ?" and so on.
        /// NEVER LOG THIS. Four of the five prompt shapes render their own header, and a shape
        /// nobody has seen yet can put anything in it. It exists to be MATCHED against a table,
        /// and the table's answer is what gets logged.
        /// </summary>
        public string UnsafeHeader = "";
        /// <summary>
        /// The file extension, lowercased, with no dot. Safe: an extension names a kind of file
        /// and never a person. Computed in the renderer precisely so the path stays there.
        /// </summary>
        public string PathExtension = "";
        /// <summary>
        /// The card's IDENTITY: eight hex digits of a 32-bit FNV-1a over the card's visible text with
        /// the option buttons removed, computed in the renderer. Empty when the reader could not hash.
        /// The HASH crosses the wire; the text never does, so this is as safe to hold as the extension.
        /// It is what tells "the same card is still here" from "an identical-looking new card": the
        /// repeat guard keys on it (RA-023, RA-049) and so does the screen one-shot (RA-022). Never
        /// logged; it is an identity, not a description.
        /// </summary>
        public string Fingerprint = "";
        /// <summary>
        /// The card ELEMENT's identity (1.9.1, BUG-017): eight hex digits the renderer mints at random the
        /// first time this module reads that element, and returns for as long as the element lives. Empty
        /// when the reader minted none. Codex reads carry one too since 1.11.0 (see CodexReadExpression).
        ///
        /// It answers what <see cref="Fingerprint"/> cannot. A card's text can be identical across prompts:
        /// an Edit card reads "Make this edit to &lt;path&gt;?" and nothing else, its diff opening in an
        /// editor tab, so every edit to one file hashes alike. Claude Code renders each request in its own
        /// element, keyed by the request's id (read out of webview/index.js 2.1.301:
        /// <c>F(rk0,{request:O,...},O.id)</c>), so a NEW element is a new prompt however alike it reads, and
        /// the SAME element still there after a click is the stuck card the repeat guard exists for.
        /// Random, so it carries nothing; never logged all the same, like the fingerprint.
        /// </summary>
        public string CardId = "";
        /// <summary>True when this read minted <see cref="CardId"/>: the first time this module saw the
        /// element. A card's buttons start disabled and enable 500 ms after it mounts (the same bundle's
        /// <c>[O,w]=S(!0)</c> and its timer), so a disabled row on a first sight is a card still settling,
        /// not one being withheld.</summary>
        public bool FirstSight;
        public List<string> Options = new List<string>();
        /// <summary>Options the UI itself has disabled. Never pressable, whatever they say.</summary>
        public List<bool> Disabled = new List<bool>();
        /// <summary>Every agent panel the sweep that read this card listed (1.12.3), so a press can find the panel
        /// the user is working in, and say so on the press if focus then moved to the pressed card (no focus is ever
        /// moved back: CdpApprover.NoteFocusMoved, once after the sweep since N-audit-1106-111). Null
        /// for a view built outside a sweep: the press then holds focus in the page and has no net.</summary>
        public List<string> Panels;
    }

    /// <summary>
    /// What the sweep asks of its caller for every prompt it can read: a line worth logging (or null for
    /// nothing to say) and whether the prompt was PRESSED. The second answer is the one the sweep acts
    /// on. It used to infer it from the first -- any non-null note ended the sweep -- and a REFUSAL is a
    /// note too, so one standing prompt this module will not press on the first-listed webview ended
    /// every sweep at that target, and a pressable prompt on the next webview was never read, never
    /// pressed and never announced, tick after tick, with the log naming only the first panel (RA-047).
    /// </summary>
    internal delegate string PromptHandler(PromptView view, out bool pressed);

    /// <summary>
    /// Which agent panels one sweep LISTED and which it actually READ (1.11.0, BUG-018), for
    /// <see cref="PressBudget.EndSweep"/>. Read means the page answered: no prompt, or a prompt handed to the
    /// caller. A panel that could not be attached, answered nothing, or showed a card this build cannot read
    /// is listed and not read, so the repeat counts of the cards on it survive the sweep.
    /// </summary>
    internal sealed class SweepCensus
    {
        public readonly List<string> Listed = new List<string>();
        public readonly List<string> Read = new List<string>();
        // A failed target listing or a partially read pass cannot establish an observed zero.
        public bool Complete;
    }

    /// <summary>
    /// Drives the Claude Code webview over the Chrome DevTools Protocol: reads the option rows of a
    /// pending permission prompt, and presses ONE of them when asked to.
    ///
    /// WHY CDP AND NOT KEYSTROKES. Driving the renderer presses a button without focusing, raising
    /// or restoring the window. Keystroke injection needs the window foreground, races with the
    /// user's own typing, and lands wherever focus happens to be -- which for an "approve" action
    /// is an unacceptable failure mode. The cost is a launch flag and one editor restart, handled
    /// by VsCodeSetup, and it reaches Electron hosts only. See docs/agentflow/README.md.
    ///
    /// WHAT THIS FILE DOES NOT DO. It does not decide. It reads text and presses an index it was
    /// given; every judgement belongs to PromptOptions, which refuses anything it does not
    /// recognise. Keeping the reader ignorant of meaning is what stops a selector change from
    /// turning into a wrong click: a DOM that no longer matches yields no options, and no options
    /// is a refusal rather than a guess.
    ///
    /// SELECTORS ARE DERIVED, NOT GUESSED. Read out of the shipped bundle
    /// (~/.vscode/extensions/anthropic.claude-code-&lt;version&gt;/webview/index.js) on 2026-09-18:
    /// the prompt renders a container whose CSS-module class begins "permissionRequestContainer",
    /// and inside it a "buttonContainer" holding one &lt;button&gt; per option, each opening with a
    /// "shortcutNum" span carrying the keyboard digit. The hash suffix ("_qlaBag") is regenerated
    /// per build, so every selector here matches the semantic PREFIX and never the whole class.
    /// </summary>
    /// <summary>What a read of one target actually told us. Five answers, not two.</summary>
    internal enum ReadOutcome
    {
        /// <summary>The target did not answer at all.</summary>
        NoAnswer,
        /// <summary>It answered, but the conversation was not reachable inside it.</summary>
        Unreachable,
        /// <summary>The conversation was reachable and there is no prompt waiting.</summary>
        NoPrompt,
        /// <summary>There is a prompt.</summary>
        Prompt,
        /// <summary>
        /// A prompt card is on screen and this build could not get options out of it.
        ///
        /// The fifth answer, added in 1.4.2 because BUG-006 had no way to be SAID. Every
        /// structural miss below the top-level anchor used to fold into <see cref="NoPrompt"/>,
        /// and the sweep treats that as the ordinary idle case -- so a selector that had stopped
        /// matching and an editor with nothing on screen wrote the identical nothing to the log.
        /// The 2026-09-18 post-mortem in this file separated Unreachable from NoPrompt for
        /// exactly this reason and stopped one level too high.
        ///
        /// It is a REPORTING outcome and never an actionable one: nothing is pressed on a Blind
        /// read, because not being able to read the options is precisely the state in which
        /// pressing would be a guess.
        /// </summary>
        Blind,
    }

    // Partial since agentflow 1.6.0: SessionLimit.cs reads the panel's usage figures and sends the pause message over
    // the same CdpSession and target list, rather than a second copy of the wire code.
    internal static partial class CdpApprover
    {
        /// <summary>
        /// Turn a raw read result into what it means.
        ///
        /// A function rather than three inline string comparisons, because the bug this file
        /// shipped on 2026-09-18 was exactly the collapse of two of these into one. The reader
        /// queried the OUTER webview document, which contains nothing but a nested iframe, so it
        /// answered "no prompt" whether or not a prompt was on screen. Everything downstream was
        /// correct; it was simply never given a prompt to be correct about, and the module looked
        /// like it was working because "nothing to do" is what a healthy idle module says.
        ///
        /// Separating Unreachable from NoPrompt is what makes that sayable out loud, and having
        /// it as a named function is what makes it assertable without a browser.
        /// </summary>
        internal static ReadOutcome Interpret(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return ReadOutcome.NoAnswer;
            if (string.Equals(raw, "unreachable", StringComparison.Ordinal))
                return ReadOutcome.Unreachable;
            if (string.Equals(raw, "none", StringComparison.Ordinal)) return ReadOutcome.NoPrompt;
            if (string.Equals(raw, "blind", StringComparison.Ordinal)) return ReadOutcome.Blind;
            return ReadOutcome.Prompt;
        }

        /// <summary>The read expression, exposed so a self-test can assert it looks where it must.</summary>
        internal static string ReadExpressionForSelfTest { get { return ReadExpression; } }
        internal static string CodexReadExpressionForSelfTest { get { return CodexReadExpression; } }
        internal static string CodexClickExpressionForSelfTest { get { return CodexClickTemplate; } }

        /// <summary>
        /// Returns a JSON string describing the prompt, or the string "none".
        ///
        /// "none" rather than null so the two failure shapes stay apart: a target with no prompt
        /// answers "none", while a target that could not be reached at all yields no value. Only
        /// the second is worth reporting as a fault.
        /// </summary>
        /// <summary>
        /// Resolve the document the conversation is actually IN, and say so when it cannot.
        ///
        /// VS Code nests webviews. The vscode-webview:// target this attaches to holds eight
        /// elements and nothing else: an index.html whose body is a sandboxed same-origin iframe
        /// ("./fake.html"), and the extension's entire UI lives inside THAT. A querySelector on the
        /// outer document therefore finds nothing, ever -- measured 2026-09-18 with a real prompt
        /// on screen: outer 8 elements, inner 6100, four permissionRequest nodes in the inner one.
        ///
        /// The sandbox carries allow-same-origin, so contentDocument is reachable from the parent
        /// and no separate CDP target or isolated world is needed.
        ///
        /// It picks the RICHEST document rather than assuming depth one, and reports the element
        /// count so the caller can tell "I looked and there is no prompt" from "I could not see
        /// anything to look at". That distinction is the whole reason this function exists as
        /// something other than a one-liner: the first version of this file returned 'none' in
        /// both cases, so it answered identically whether or not a prompt was up, and a test that
        /// cannot fail is what let the bug ship.
        /// </summary>
        private const string DocumentPrelude = @"
  function appDocument() {
    var docs = [document];
    var frames = document.querySelectorAll('iframe');
    for (var fi = 0; fi < frames.length; fi++) {
      try { if (frames[fi].contentDocument) docs.push(frames[fi].contentDocument); } catch (e) { }
    }
    var best = null, bestCount = -1;
    for (var di = 0; di < docs.length; di++) {
      var n = docs[di].querySelectorAll('*').length;
      if (n > bestCount) { bestCount = n; best = docs[di]; }
    }
    return { doc: best, elements: bestCount };
  }
  // The bare webview shell is eight elements. A panel with any conversation in it is thousands.
  // Anything under this floor means the content was not reachable, not that it was empty.
  var MinElements = 30;
  // A card's IDENTITY without its text: the card's visible text with one subtree dropped (the option
  // buttons, which travel as options already), hashed to eight hex digits of 32-bit FNV-1a. The hash
  // crosses the wire; the text never does. Math.imul keeps the multiply in 32 bits, where a plain `*`
  // would lose low bits past 2^53. See PromptView.Fingerprint.
  function cardText(root, dropSelector) {
    var clone = root.cloneNode(true);
    var drop = clone.querySelectorAll(dropSelector);
    for (var di = 0; di < drop.length; di++) drop[di].parentNode.removeChild(drop[di]);
    return (clone.textContent || '').replace(/\s+/g, ' ').trim();
  }
  function fingerprint(s) {
    var h = 0x811c9dc5;
    for (var i = 0; i < s.length; i++) h = Math.imul(h ^ s.charCodeAt(i), 16777619) >>> 0;
    return ('0000000' + h.toString(16)).slice(-8);
  }
";

        private const string ReadExpression = @"
(function () {" + DocumentPrelude + @"
  var a = appDocument();
  if (!a.doc || a.elements < MinElements) return 'unreachable';
  var c = a.doc.querySelector('[class*=""permissionRequestContainer""]');
  if (!c) return 'none';
  // Below here the card EXISTS, so anything that goes wrong is a structural miss and must
  // not be reported as an idle editor. See ReadOutcome.Blind.
  var bc = c.querySelector('[class*=""buttonContainer""]');
  if (!bc) return 'blind';
  var out = { tool: '', header: '', ext: '', fp: '', card: '', fresh: false, options: [], disabled: [] };
  // Identity first, and never fatal: a card whose text cannot be hashed is still a card with options.
  try { out.fp = fingerprint(cardText(c, '[class*=""buttonContainer""]')); } catch (e) { out.fp = ''; }
  // The ELEMENT's identity (BUG-017): minted once per element and kept in a WeakMap on this window, so the
  // element is never touched and a card that unmounts takes its entry with it. Never fatal either: a read
  // with no id is the text-only identity this module had before.
  try {
    var ids = window.__agentflowCards || (window.__agentflowCards = new WeakMap());
    var cid = ids.get(c);
    if (!cid) {
      cid = ('0000000' + Math.floor(Math.random() * 4294967296).toString(16)).slice(-8);
      ids.set(c, cid);
      out.fresh = true;
    }
    out.card = cid;
  } catch (e) { out.card = ''; out.fresh = false; }
  var hd = c.querySelector('[class*=""permissionRequestHeader""]');
  if (hd) {
    var st = hd.querySelector('strong');
    if (st) out.tool = (st.textContent || '').trim();
    // The header MINUS the path. Only four of the five prompt shapes name a tool in <strong>;
    // the rest say 'Make this edit to <path>?' and friends, so the static half is the only
    // thing that identifies them. Taken off a clone with the path spans removed, because the
    // point is to leave the path behind rather than to trim it afterwards.
    var clone = hd.cloneNode(true);
    var ps = clone.querySelectorAll('[class*=""permissionPath""]');
    for (var pi = 0; pi < ps.length; pi++) ps[pi].parentNode.removeChild(ps[pi]);
    out.header = (clone.textContent || '').replace(/\s+/g, ' ').trim();
    // The EXTENSION is computed here, in the renderer, and the path itself never crosses the
    // wire. Upstream does file_path.split('/').pop(), which on Windows splits nothing, so this
    // span holds a full absolute path -- exactly the thing the diagnostic log must never carry.
    var p = hd.querySelector('[class*=""permissionPath""]');
    if (p) {
      var m = (p.textContent || '').trim().match(/\.([A-Za-z0-9]{1,8})$/);
      if (m) out.ext = m[1].toLowerCase();
    }
  }
  var btns = bc.querySelectorAll('button');
  for (var i = 0; i < btns.length; i++) {
    var b = btns[i];
    var t = b.textContent || '';
    var n = b.querySelector('[class*=""shortcutNum""]');
    if (n) t = t.substring((n.textContent || '').length);
    out.options.push(t.trim());
    out.disabled.push(!!b.disabled);
  }
  // A button container holding no buttons is the same kind of miss as no container at all.
  // This used to return JSON with an empty options array, which the sweep skipped silently.
  if (out.options.length === 0) return 'blind';
  return JSON.stringify(out);
})()";

        /// <summary>
        /// Press option <c>{0}</c>, but ONLY if its label is still exactly <c>{1}</c>.
        ///
        /// The re-check is the whole point and is not paranoia. Reading, classifying and pressing
        /// are separate round trips, and the webview is live throughout: the prompt can be answered
        /// by the user, replaced by the next one, or re-rendered with the options in a different
        /// order in between. Pressing a remembered INDEX alone would, in exactly that window, press
        /// whatever had moved into position -- and the option that most often sits beside "Yes" is
        /// "Yes, and don't ask again", a permanent grant. So the label travels with the index and
        /// the click is abandoned when they no longer agree.
        ///
        /// Returns clicked, gone, moved or disabled.
        /// </summary>
        /// <summary>
        /// Read a Codex permission prompt.
        ///
        /// ANCHORED ON THE CARD, NOT ON THE DROPDOWN, and the difference is the whole of
        /// BUG-006. This used to open with `button[aria-label="Approval options"]` and return
        /// 'none' when it was absent, on the reasoning that the split button's aria-label was
        /// the one stable hook the card offered. It is not a hook on the CARD at all -- it is a
        /// hook on a control the card only sometimes renders. Verbatim from the shipped bundle
        /// (openai.chatgpt 26.917.62051, webview/assets/app-initial-*.js), the approve control
        /// branches on whether Codex has a wider grant to offer:
        ///
        ///     p = c.scopedApproveAction
        ///     N = p == null ? jsxs(XS,  { ..., type: 'submit', ... })            // plain button
        ///                   : jsxs(Pgi, { ..., secondaryAriaLabel: 'Approval options', ... })
        ///
        /// So every prompt with nothing scoped to offer -- a language runtime, anything Codex
        /// will not generalise into "allow similar commands" -- renders the plain branch and
        /// carries no such element. MEASURED over CDP on 2026-09-23 against a live, unanswered
        /// prompt: `approvalOptionsTrigger=0`, `forms=1`, and the form holding exactly
        /// "Deny Esc" and "Allow once ⏎". The reader returned 'none' on its first line, so
        /// the sweep skipped a prompt that the classifier would have pressed correctly, and
        /// logged nothing at all -- 'none' means "no prompt" and there is no third answer for
        /// "there is one, I just could not find it". See docs/agentflow/agentflow_cdp_probe.py,
        /// which replays both expressions against a live editor.
        ///
        /// The replacement anchor is the card's Tailwind CONTAINER NAME, `@container/approval-
        /// card`. That is not a layout atom: it is the name the authors gave the thing, and
        /// every responsive class on the card (`@max-md/approval-card:...`) is derived from it,
        /// so it cannot be renamed quietly. Buttons are still scoped to the enclosing <form>,
        /// which groups the actions and excludes the header, the command body and its chrome.
        ///
        /// THE TRIGGER IS NOT AN OPTION, and is now OPTIONAL as well. It carries no text, so
        /// returning it would hand the classifier an empty string, and one unrecognised option
        /// refuses the whole prompt -- so including it would make the split-button shape
        /// permanently unactionable while looking like a classifier problem. It is dropped by
        /// identity, not by "skip blank labels", because dropping blanks would also hide a real
        /// option that failed to render. What it must NEVER again do is decide whether there is
        /// a prompt at all.
        ///
        /// EVERY CARD, NOT THE FIRST (1.12.0). This took querySelector's first match, and one Codex panel
        /// can hold two cards at once. Measured live on 2026-10-21 with docs/agentflow/agentflow_codex_card_count.py
        /// (openai.chatgpt 26.1007.21434): a second card stood enabled and visible for 74 s, through fifteen
        /// sweeps, while the first slot refilled with a new request after every press, and was pressed only on
        /// the one sweep that found the first slot empty. So it answers { cards: [...], blind: N }, one entry per
        /// readable card in document order, each minted and shaped exactly as the single card was, and N the
        /// cards on screen it could not read. 'blind' still means no card could be read at all.
        /// </summary>
        private const string CodexReadExpression = @"
(function () {" + DocumentPrelude + @"
  var a = appDocument();
  if (!a.doc || a.elements < MinElements) return 'unreachable';
  var cards = a.doc.querySelectorAll('[class*=""@container/approval-card""]');
  if (!cards.length) return 'none';
  // Below here a card EXISTS. Everything that follows is structure, and a structural miss
  // is not an idle editor -- it is this build having gone blind. See ReadOutcome.Blind.
  var all = [], blind = 0;
  for (var ci = 0; ci < cards.length; ci++) {
    var card = cards[ci];
    var form = card.querySelector('form');
    if (!form) { blind++; continue; }
    var trigger = form.querySelector('button[aria-label=""Approval options""]');
    var out = { tool: '', header: '', ext: '', fp: '', card: '', fresh: false, options: [], disabled: [] };
    // The card minus its form: the command body and header are the identity, the buttons are the options.
    try { out.fp = fingerprint(cardText(card, 'form')); } catch (e) { out.fp = ''; }
    // The card ELEMENT's identity, minted as the Claude reader mints it (BUG-017), since 1.11.0. Left out of
    // 1.9.1 because whether Codex keys this shared component per request was not established. Read live on
    // 2026-10-21 (openai.chatgpt 26.1007.21434): one card kept one element over three reads while its request
    // stood, and the next request, after Allow once, was a new element (N-agentflow-card-identity-01). Same map
    // as the Claude reader, its own variable names, so each reader's lines are their own mutation targets. The
    // click finds its card by this id (1.12.0), so it is what says WHICH of several cards a press is for.
    try {
      var cardIds = window.__agentflowCards || (window.__agentflowCards = new WeakMap());
      var kid = cardIds.get(card);
      if (!kid) {
        kid = ('0000000' + Math.floor(Math.random() * 4294967296).toString(16)).slice(-8);
        cardIds.set(card, kid);
        out.fresh = true;
      }
      out.card = kid;
    } catch (e) { out.card = ''; out.fresh = false; }
    var btns = form.querySelectorAll('button');
    for (var i = 0; i < btns.length; i++) {
      var b = btns[i];
      if (b === trigger) continue;
      out.options.push((b.innerText || b.textContent || '').replace(/\s+/g, ' ').trim());
      out.disabled.push(!!b.disabled);
    }
    if (out.options.length === 0) { blind++; continue; }
    all.push(out);
  }
  if (all.length === 0) return 'blind';
  return JSON.stringify({ cards: all, blind: blind });
})()";

        /// <summary>
        /// Press a Codex option by index, re-checking the label first, exactly as the Claude
        /// clicker does and for the same reason: read, classify and press are separate round
        /// trips and the panel is live throughout.
        ///
        /// The index counts options with the trigger EXCLUDED, so the same filter has to run here
        /// or index 1 means a different button in each expression. For the same reason it has to
        /// anchor on the same element the reader did: anchoring the read on the card and the
        /// click on the dropdown would make the two disagree about which buttons exist on every
        /// prompt that has no dropdown -- which is most of them.
        ///
        /// A plain .click() is enough. That was verified against a live prompt rather than
        /// assumed: the option buttons respond to it, while the split button's own trigger needs
        /// a pointer sequence -- which is why reaching the menu is a separate problem and this
        /// expression does not try.
        ///
        /// TOKENS, NOT string.Format. The first version of this was a format string that
        /// concatenated DocumentPrelude, whose braces are single -- so every call threw
        /// FormatException before the click could happen. Claude's clicker dodges that by
        /// inlining its own doubled-brace copy of the prelude, which works and duplicates the
        /// function. Substituting tokens removes the hazard instead of restating it: there is
        /// no escaping to get right, so there is nothing to get wrong when the JS next changes.
        ///
        /// THE CARD BY ITS ID (1.12.0), token <c>__CARD__</c>. The read hands on every card in a panel, so the
        /// first card is no longer necessarily the one a press was decided on: two cards both offering "Allow
        /// once" would pass the label re-check on either, and the other card may carry a row the classifier
        /// would have refused. So the click looks the card up by the id the reader minted for it, in the same
        /// map, and answers 'gone' when no card on screen carries it. With no id (a reader whose mint threw) it
        /// takes the card only when there is exactly ONE, which is the only case where "the card" is unambiguous.
        /// </summary>
        private const string CodexClickTemplate = @"
(function () {" + DocumentPrelude + FocusActPrelude + @"
  var a = appDocument();
  if (!a.doc) return 'gone';
  var cards = a.doc.querySelectorAll('[class*=""@container/approval-card""]');
  var want = __CARD__;
  var card = null;
  if (want) {
    var minted = window.__agentflowCards;
    for (var ci = 0; minted && ci < cards.length; ci++) {
      if (minted.get(cards[ci]) === want) { card = cards[ci]; break; }
    }
  } else if (cards.length === 1) card = cards[0];
  if (!card) return 'gone';
  var form = card.querySelector('form');
  if (!form) return 'gone';
  var trigger = form.querySelector('button[aria-label=""Approval options""]');
  var opts = [];
  var btns = form.querySelectorAll('button');
  for (var i = 0; i < btns.length; i++) { if (btns[i] !== trigger) opts.push(btns[i]); }
  var idx = __INDEX__;
  if (idx < 0 || idx >= opts.length) return 'gone';
  var b = opts[idx];
  var t = (b.innerText || b.textContent || '').replace(/\s+/g, ' ').trim();
  if (t !== __LABEL__) return 'moved';
  if (b.disabled) return 'disabled';
  // For focus detection (1.12.3): whether this panel had focus at the act.
  agentflowNoteAct(a.doc, __ACTION__);
  b.click();
  return 'clicked';
})()";

        /// <summary>Fill the Codex click template. Separate and internal so the self-test can
        /// build it and prove every token was replaced, which is the check that would have
        /// caught the FormatException before it reached a live prompt.</summary>
        internal static string BuildCodexClick(int index, string expectedLabel)
        {
            return BuildCodexClick(index, expectedLabel, "");
        }

        /// <summary>As above, for the card the reader minted <paramref name="cardId"/> for (1.12.0). JSON-quoted
        /// like the label, so an id is a string literal in the expression whatever it holds.</summary>
        internal static string BuildCodexClick(int index, string expectedLabel, string cardId)
        {
            return BuildCodexClick(index, expectedLabel, cardId, "");
        }

        /// <summary>As above, for press <paramref name="action"/> (1.12.3): the id focus detection asks about.</summary>
        internal static string BuildCodexClick(int index, string expectedLabel, string cardId, string action)
        {
            // The hold's numbers and this module's own action id first: a label is page text and could spell a token.
            return FillActHistory(CodexClickTemplate)
                .Replace("__ACTION__", JsonEncode(action ?? ""))
                .Replace("__INDEX__", index.ToString(CultureInfo.InvariantCulture))
                .Replace("__LABEL__", JsonEncode(expectedLabel ?? ""))
                .Replace("__CARD__", JsonEncode(cardId ?? ""));
        }

        /// <summary>The Claude click, built as <see cref="Click"/> builds it (1.12.3: with the focus hold, for press
        /// <paramref name="action"/>). Internal so the self-test runs the very expression production sends.</summary>
        internal static string BuildClaudeClick(int index, string expectedLabel, string action)
        {
            return string.Format(CultureInfo.InvariantCulture, ClickExpressionFormat,
                index.ToString(CultureInfo.InvariantCulture), JsonEncode(expectedLabel ?? ""),
                FillActHistory(FocusActPrelude), JsonEncode(action ?? ""));
        }

        private const string ClickExpressionFormat = @"
(function () {{
  function appDocument() {{
    var docs = [document];
    var frames = document.querySelectorAll('iframe');
    for (var fi = 0; fi < frames.length; fi++) {{
      try {{ if (frames[fi].contentDocument) docs.push(frames[fi].contentDocument); }} catch (e) {{ }}
    }}
    var best = null, bestCount = -1;
    for (var di = 0; di < docs.length; di++) {{
      var n = docs[di].querySelectorAll('*').length;
      if (n > bestCount) {{ bestCount = n; best = docs[di]; }}
    }}
    return best;
  }}{2}
  var d = appDocument();
  if (!d) return 'gone';
  var c = d.querySelector('[class*=""permissionRequestContainer""]');
  if (!c) return 'gone';
  var bc = c.querySelector('[class*=""buttonContainer""]');
  if (!bc) return 'gone';
  var btns = bc.querySelectorAll('button');
  var i = {0};
  if (i < 0 || i >= btns.length) return 'gone';
  var b = btns[i];
  var t = b.textContent || '';
  var n = b.querySelector('[class*=""shortcutNum""]');
  if (n) t = t.substring((n.textContent || '').length);
  if (t.trim() !== {1}) return 'moved';
  if (b.disabled) return 'disabled';
  // For focus detection (1.12.3): whether this panel had focus at the act.
  agentflowNoteAct(d, {3});
  b.click();
  return 'clicked';
}})()";

        /// <summary>The marker that identifies a Claude Code webview among VS Code's targets.</summary>
        internal const string ClaudeTargetMarker = "extensionId=Anthropic.claude-code";

        /// <summary>
        /// Find a pending prompt and, if <paramref name="press"/> says so, press the approve-once
        /// row. Returns a line worth logging, or null when there was nothing to do.
        ///
        /// One browser connection for the whole sweep. Attaching per target through the BROWSER
        /// endpoint rather than opening each target's own debugger socket, because the per-target
        /// socket answers HTTP 500 here -- measured against VS Code 1.138 / Chrome 148 on
        /// 2026-09-18 -- which is what a target that already has a client looks like. Target.
        /// attachToTarget with flatten works on the same targets the direct socket refuses.
        /// </summary>
        public static string Sweep(int port, Func<PromptView, string> press, int timeoutMs,
                                   out bool sawPanel)
        {
            bool ignored;
            return Sweep(port, press, timeoutMs, out sawPanel, out ignored);
        }

        /// <summary>
        /// <paramref name="sawBlind"/> is the answer BUG-006 had no way to give: a prompt card
        /// was on screen and this build could not get options out of it. The caller needs it
        /// separately from the returned note because the note is only logged, and the one thing
        /// a user must not have to read a log file to discover is that approving has silently
        /// stopped working.
        /// </summary>
        public static string Sweep(int port, Func<PromptView, string> press, int timeoutMs,
                                   out bool sawPanel, out bool sawBlind)
        {
            // A callback that cannot say whether it pressed is read as a REFUSAL, so the sweep records its
            // note and goes on to the next target. The production pass answers through PromptHandler,
            // which is the only form that can stop a sweep; this form is the assertions' shorthand.
            return Sweep(port, delegate (PromptView view, out bool pressed) { pressed = false; return press(view); },
                         timeoutMs, out sawPanel, out sawBlind);
        }

        /// <summary>The sweep with no census, for the assertions that only read what it concludes.</summary>
        internal static string Sweep(int port, PromptHandler handle, int timeoutMs,
                                     out bool sawPanel, out bool sawBlind)
        {
            return Sweep(port, handle, timeoutMs, out sawPanel, out sawBlind, null);
        }

        /// <summary>
        /// The sweep proper. Reads every agent panel once and hands each readable prompt to
        /// <paramref name="handle"/>, which may press it; since 1.11.0 a press no longer ends the pass, so
        /// prompts waiting in three panels are three presses in one sweep rather than one a tick. Since 1.12.0
        /// every card in a panel is handed on, not the first, and a press in a Codex panel is followed by
        /// re-reads of that panel until its queue is drained (<see cref="FollowQueue"/>). Returns the
        /// press notes, joined, when anything was pressed, and every refusal when nothing was. See
        /// <see cref="PromptHandler"/> for why a refusal never ends the pass. <paramref name="census"/>, when
        /// given, is filled with the panels listed and read (see <see cref="SweepCensus"/>).
        /// </summary>
        internal static string Sweep(int port, PromptHandler handle, int timeoutMs,
                                     out bool sawPanel, out bool sawBlind, SweepCensus census)
        {
            return Sweep(port, handle, timeoutMs, out sawPanel, out sawBlind, census, null);
        }

        /// <summary>The sweep, and with a <paramref name="guard"/> (1.12.3) the standing focus guard installed in every
        /// panel it attaches to, on that panel's own read, before it is pressed (see FocusGuardInstallTemplate), and the panel list
        /// handed on with each card for focus detection. Off, it is the 1.12.2 sweep: no guard, no detection.</summary>
        internal static string Sweep(int port, PromptHandler handle, int timeoutMs,
                                     out bool sawPanel, out bool sawBlind, SweepCensus census, FocusGuardTicket guard)
        {
            sawPanel = false;
            sawBlind = false;
            if (census != null) census.Complete = false;
            // The sweep's own clock, for the time it may spend following queues (1.12.0, FollowQueue).
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

            // Both agents, Claude first. They render in separate webviews on the SAME debug
            // port, share no markup, and are read by different expressions -- so the agent
            // travels with the target rather than being inferred from what the page looks like.
            // ONE /json/list, classified by marker (F044): this fetched and parsed the identical
            // document twice, once per agent, so a sweep made three HTTP requests where the
            // HttpClient comment below counted two, and the two reads could disagree if a webview
            // opened between them.
            bool targetsComplete;
            List<KeyValuePair<string, string>> work = AgentTargets(port, timeoutMs, out targetsComplete);
            if (work.Count == 0)
            {
                if (census != null) census.Complete = targetsComplete;
                return null;
            }
            // After the empty-list return, which lists nothing either way.
            if (census != null)
                foreach (KeyValuePair<string, string> listed in work) census.Listed.Add(listed.Key);
            // Every panel listed, handed on with each card so a press can find the panel the user is in (1.12.3). Only
            // with the guard on: off, a press makes no detection probe, as in 1.12.2.
            List<string> panels = guard != null ? work.ConvertAll(listed => listed.Key) : null;
            // ...and the ticket keeps the same list, so the module can forget a closed panel's guard line (N-audit-1106-101).
            if (guard != null) guard.Listed.AddRange(panels);

            string browserUrl = BrowserSocketUrl(port, timeoutMs);
            if (string.IsNullOrEmpty(browserUrl)) return null;

            bool sawReadable = false, sawUnreadableCard = false;
            string blindAgent = null;
            // One note per prompt pressed this pass, in target order (1.11.0).
            var pressedNotes = new List<string>();
            // Every prompt read and left alone this pass, so the caller hears about all of them and not
            // only the first-listed one (RA-047).
            var refusals = new List<string>();
            try
            {
                using (var session = new CdpSession(browserUrl, timeoutMs))
                {
                    foreach (KeyValuePair<string, string> item in work)
                    {
                        string targetId = item.Key;
                        string agent = item.Value;
                        string sessionId;
                        // An attach that THROWS is counted for its panel as unconfirmed, as one that answers null is just
                        // below and as a read that throws is (N-agentflow-focus-02): it went to the generic sweep failure
                        // line alone, so the guard's once-per-panel line never named the panel. The throw is still
                        // rethrown, as the read's is: it comes from the connection itself, so the panels after this one
                        // could not be reached on it, and "the sweep could not finish" stays the sweep's answer.
                        try { sessionId = session.Attach(targetId); }
                        catch (Exception)
                        {
                            if (guard != null) guard.Unconfirmed.Add(new KeyValuePair<string, string>(targetId, agent));
                            throw;
                        }
                        if (sessionId == null)
                        {
                            if (guard != null) guard.Unconfirmed.Add(new KeyValuePair<string, string>(targetId, agent));
                            continue;
                        }
                        try
                        {
                            // The standing guard rides on the read (1.12.3): installed or renewed in the same evaluate, so
                            // it is in place before anything here is pressed and costs no extra round trip.
                            string read = agent == AgentCodex ? CodexReadExpression : ReadExpression;
                            string raw;
                            try { raw = session.Evaluate(sessionId, guard != null ? GuardedRead(read, guard) : read); }
                            catch (Exception)
                            {
                                if (guard != null) guard.Unconfirmed.Add(new KeyValuePair<string, string>(targetId, agent));
                                throw;
                            }
                            if (guard != null) raw = SplitGuardedRead(raw, targetId, agent, guard);
                            ReadOutcome outcome = Interpret(raw);
                            // Unreachable is NOT "no prompt", and the difference is load-bearing:
                            // conflating them is precisely how this shipped unable to see anything
                            // while looking healthy.
                            if (outcome == ReadOutcome.NoAnswer
                                || outcome == ReadOutcome.Unreachable) continue;
                            sawReadable = true;
                            if (outcome == ReadOutcome.NoPrompt)
                            {
                                if (census != null) census.Read.Add(targetId);
                                continue;
                            }
                            // A card that would not yield options. Recorded and carried on
                            // past, never pressed: not being able to read the options is
                            // exactly the state in which pressing would be a guess. Another
                            // target may still hold a prompt this build CAN read, so the
                            // sweep finishes rather than returning here.
                            if (outcome == ReadOutcome.Blind)
                            {
                                sawUnreadableCard = true;
                                if (blindAgent == null) blindAgent = agent;
                                continue;
                            }
                            // Every card the read found (1.12.0): the Codex reader returns all of a panel's
                            // cards, the Claude reader its one. Cards that would not come apart are the same
                            // class of miss as a Blind read, said once for the panel; the rest are still handed on.
                            int blindCards;
                            List<PromptView> views = ParseCards(targetId, raw, out blindCards);
                            if (blindCards > 0 || views.Count == 0)
                            {
                                sawUnreadableCard = true;
                                if (blindAgent == null) blindAgent = agent;
                            }
                            if (views.Count == 0) continue;
                            if (census != null) census.Read.Add(targetId);
                            // The cards this sweep has handed on in this panel, by element, so the queue below
                            // never hands the same card on twice in one sweep (see FollowQueue).
                            var handed = new HashSet<string>(StringComparer.Ordinal);
                            int pressedHere = 0;
                            bool followQueue = false;
                            foreach (PromptView view in views)
                            {
                                view.Panels = panels;
                                if (!HandleCard(view, agent, handle, handed, pressedNotes, refusals)) continue;
                                pressedHere++;
                                // Only a press of a card with an id is followed: without one, nothing could
                                // tell the next card from the card just pressed.
                                if (view.CardId.Length > 0) followQueue = true;
                            }
                            // CONTINUE, never return, out of this target whatever it found. Returning from
                            // here skipped the `sawPanel = sawReadable` below, so every sweep that actually
                            // pressed something reported "cannot see the agent panel" -- the tray went amber
                            // at the exact moment the feature worked.
                            if (followQueue && FollowsQueue(agent))
                                FollowQueue(session, sessionId, targetId, agent, handle, handed, pressedHere,
                                            pressedNotes, refusals, clock, Math.Min(QueueBudgetMs, timeoutMs * 2),
                                            ref sawUnreadableCard, ref blindAgent, panels);
                        }
                        finally { session.Detach(sessionId); }
                    }
                }
            }
            catch (Exception exception)
            {
                // Deliberately broad. The editor closing, the port moving, a target vanishing
                // mid-read: all mean the same thing to the caller, which is that there is no
                // answer, so do nothing. An approver that threw on a closed editor would take the
                // poll down with it.
                //
                // But it SAYS SO now. Returning null here made a sweep that threw identical to a
                // sweep that found nothing, and the two want opposite responses: one is a closed
                // editor, the other is a bug in the reader. Type only, never the message, which
                // is the one string in scope that could carry page text.
                sawPanel = false;
                return "the sweep could not finish (" + exception.GetType().Name + ")";
            }
            // Assigned from the local AFTER the try, so a throw half way through a sweep reports
            // "could not see" rather than leaving a stale true behind: the tray dot goes green on
            // this, and green has to mean a panel was read on THIS pass.
            sawPanel = sawReadable;
            sawBlind = sawUnreadableCard;
            if (census != null)
                census.Complete = targetsComplete && !sawUnreadableCard && census.Listed.TrueForAll(census.Read.Contains);
            // Press notes are returned ALONE. A press is logged every time it happens, and dragging
            // the standing refusals along with them would log those every time too (F029); they are
            // returned on the first tick that presses nothing. The module logs each press on its own
            // line from SweepPass.PressNotes; this joined form is the sweep's answer to its other callers.
            if (pressedNotes.Count > 0) return string.Join(" | ", pressedNotes.ToArray());
            if (!sawReadable)
                return "cannot see inside the agent panel: the debugging port answers, "
                       + "but nothing in it exposes the conversation. Approving cannot work "
                       + "until that is fixed -- it is not the same as 'no prompt waiting'.";
            // Said loudly and named as a BUILD problem, because the user cannot fix it and the
            // only wrong response is to assume the screen is quiet. The agent name is from this
            // file's own constants, never from the page.
            if (sawUnreadableCard) refusals.Add(BlindNote(blindAgent));
            if (refusals.Count == 0) return null;
            // Every prompt left alone, in ONE line, sorted so /json/list order cannot make the same
            // set of standing refusals read as a new outcome to the log's once-per-outcome guard. One
            // refusal is the string it always was.
            refusals.Sort(StringComparer.Ordinal);
            return string.Join(" | ", refusals.ToArray());
        }

        /// <summary>
        /// Hand one card to the caller and file what it said. True when it was PRESSED.
        ///
        /// NEITHER A REFUSAL NOR A PRESS ENDS THE PASS. This broke out on the first non-null note, and a refusal
        /// is a note too, so a plan prompt, an unrecognised option or a disabled row on the first-listed webview
        /// ended every sweep there and starved every later webview of its approvals and announcements (RA-047).
        /// Until 1.11.0 a press still ended it, one click per tick, so prompts waiting in three panels took three
        /// ticks; the owner asked for every panel in one sweep (2026-10-21). That needed the repeat guard to count
        /// per card first (BUG-018): one counter for the module, reset by each different signature, never stood a
        /// stuck card down while another panel kept being pressed. Since 1.12.0 it is every CARD as well: each
        /// card a read returns comes through here, and a Codex panel's queue is followed after a press
        /// (<see cref="FollowQueue"/>). The note is never null on a press in production; the fallback keeps a
        /// press from reading as "nothing found".
        /// </summary>
        private static bool HandleCard(PromptView view, string agent, PromptHandler handle, HashSet<string> handed,
                                       List<string> pressedNotes, List<string> refusals)
        {
            view.Agent = agent;
            if (view.CardId.Length > 0) handed.Add(view.CardId);
            bool didPress;
            string note = handle(view, out didPress);
            if (didPress) { pressedNotes.Add(note ?? "pressed a prompt"); return true; }
            if (note != null) refusals.Add(note);
            return false;
        }

        /// <summary>
        /// The time one sweep may spend following queues, in all panels together, from the sweep's start
        /// (1.12.0). Capped at twice the sweep's own timeout as well, so the follow's own waits end well inside the
        /// sweep connection's lifetime (four timeouts; six seconds in production, where this is three). The budget is
        /// checked before each read, so what keeps a round's presses inside that lifetime too is that a press sleeps
        /// nothing: the 800 ms focus look each press made while another panel had focus took 1.12.3's sweeps past it,
        /// and runs once after the sweep since N-audit-1106-111 (see NoteFocusMoved).
        /// </summary>
        internal const int QueueBudgetMs = 3000;
        /// <summary>How long after a press the panel is watched for the next card. MEASURED 2026-10-21: the next
        /// Codex request's card was in the DOM 26 to 240 ms after AgentFlow's press, with its buttons enabled on
        /// the first sample, so this is three times the slowest seen.</summary>
        internal const int QueueQuietMs = 800;
        /// <summary>The wait between reads of a panel while its queue is followed.</summary>
        internal const int QueuePollMs = 100;
        /// <summary>Presses in one panel in one sweep at which the follow stops, the read's own cards counted with
        /// the queue's. The read's own are all handed on whatever their number (two at most, measured), and the
        /// follow does not start once they reach it. The rate cap still counts every press, and the repeat guard
        /// each card.</summary>
        internal const int QueuePressesPerPanel = 10;

        /// <summary>Whether a press in this agent's panel is followed by re-reads in the same sweep (1.12.0).
        /// Codex only: its next card was measured mounting enabled within 240 ms. Claude Code's next card
        /// enables 500 ms after it mounts and has not been measured queued, so its panel is still read once a
        /// sweep (BACKLOG N-agentflow-claude-queue-01).</summary>
        internal static bool FollowsQueue(string agent)
        {
            return string.Equals(agent, AgentCodex, StringComparison.Ordinal);
        }

        /// <summary>
        /// After a press in a Codex panel, read the SAME panel again until its queue is drained or a bound is
        /// hit, and hand on every card that was not on screen before (1.12.0).
        ///
        /// WHY. Codex shows one approval per thread and holds the rest back: the next request's card mounts
        /// only once the current one is answered, 26 to 240 ms after the press (measured 2026-10-21). One read
        /// per panel per sweep therefore cleared a queue of N in N sweeps, which at the default ten seconds is
        /// what the owner reported as "not clearing multiple Codex requests in a single pass".
        ///
        /// THE SAME CARD IS NEVER HANDED ON TWICE IN ONE SWEEP. A card is new only when its element id is not in
        /// <paramref name="handed"/>, and a card with no id is never new, because nothing could tell it from the
        /// card just pressed. So a card that is only slow to unmount is waited out rather than pressed again,
        /// and the repeat guard still counts one press of a stuck card per sweep, never five inside one.
        ///
        /// BOUNDED three ways: <see cref="QueueQuietMs"/> after the last press with no new card, the sweep's
        /// <paramref name="budgetMs"/>, and <see cref="QueuePressesPerPanel"/>. A round that hands on new cards
        /// and presses none ends it: a refusal is not a queue moving. A new card with a disabled row waits for
        /// the next read, and one still disabled when the window closes is left for the next sweep, which reads
        /// it as any card already seen: announced then if it is still disabled, the cadence BUG-017 set, since
        /// the read here was its first sight.
        /// Every press still goes through <paramref name="handle"/>, so it re-checks the switch, counts against
        /// the rate cap and is logged on its own line, exactly as the read's own cards are.
        /// </summary>
        private static void FollowQueue(CdpSession session, string sessionId, string targetId, string agent,
                                        PromptHandler handle, HashSet<string> handed, int presses,
                                        List<string> pressedNotes, List<string> refusals,
                                        System.Diagnostics.Stopwatch clock, int budgetMs,
                                        ref bool sawUnreadableCard, ref string blindAgent, List<string> panels)
        {
            string expression = agent == AgentCodex ? CodexReadExpression : ReadExpression;
            // The read's own cards are all handed on, however many; the follow does not start once they reach the cap.
            if (presses >= QueuePressesPerPanel) return;
            long quietUntil = clock.ElapsedMilliseconds + QueueQuietMs;
            while (true)
            {
                long stop = Math.Min(quietUntil, budgetMs);
                if (clock.ElapsedMilliseconds + QueuePollMs > stop) return;
                Thread.Sleep(QueuePollMs);
                string raw = session.Evaluate(sessionId, expression);
                ReadOutcome outcome = Interpret(raw);
                if (outcome == ReadOutcome.NoAnswer || outcome == ReadOutcome.Unreachable) return;
                // The pressed card gone and the next not mounted yet: the window is still open.
                if (outcome == ReadOutcome.NoPrompt) continue;
                int blindCards = 0;
                List<PromptView> views = outcome == ReadOutcome.Blind ? null : ParseCards(targetId, raw, out blindCards);
                if (views == null || blindCards > 0 || views.Count == 0)
                {
                    sawUnreadableCard = true;
                    if (blindAgent == null) blindAgent = agent;
                }
                if (views == null || views.Count == 0) return;
                var fresh = new List<PromptView>();
                foreach (PromptView view in views)
                {
                    if (view.CardId.Length == 0 || handed.Contains(view.CardId)) continue;
                    fresh.Add(view);
                }
                // Only cards already handed on: the pressed one still leaving, or a refused one still standing.
                if (fresh.Count == 0) continue;
                // A new card still settling is given the next read to enable.
                var ready = fresh.FindAll(view => !view.Disabled.Contains(true));
                if (ready.Count == 0) continue;
                bool pressedThisRound = false;
                foreach (PromptView view in ready)
                {
                    view.Panels = panels;
                    if (!HandleCard(view, agent, handle, handed, pressedNotes, refusals)) continue;
                    pressedThisRound = true;
                    // The cap, checked where it is reached: mid-round too, when several new cards mount at once.
                    if (++presses >= QueuePressesPerPanel) return;
                }
                if (!pressedThisRound) return;
                quietUntil = clock.ElapsedMilliseconds + QueueQuietMs;
            }
        }

        /// <summary>The note for a card this build could not read. Words from this file, never the page.</summary>
        private static string BlindNote(string agent)
        {
            return "a " + (agent == AgentCodex ? "Codex" : "Claude Code")
                   + " prompt is on screen and this build cannot read its options -- the "
                   + "panel's markup has changed. Nothing was pressed, and this is NOT the "
                   + "same as 'no prompt waiting'. Answer it yourself and report the build.";
        }

        /// <summary>
        /// Press one row of a prompt already read, re-checking its label first.
        ///
        /// Takes its own connection rather than reusing the sweep's, because the click happens
        /// after the classifier has run and the caller decides whether it happens at all; threading
        /// a live session through that decision would put an open debugger socket on the far side
        /// of a branch that usually says no.
        /// </summary>
        // No five-argument overload defaulting the agent to Claude (F045): every press names its agent, because
        // a Codex target pressed with the Claude click expression is exactly the implicit choice the Codex work
        // removed elsewhere, and nothing called the shorter form. And its card (1.12.0): a Codex panel can hold
        // several, so the press names the one it was decided on. The Claude click reads one card and ignores it.
        public static string Click(int port, string targetId, int index, string expectedLabel,
                                   int timeoutMs, string agent, string cardId)
        {
            string focusLook;
            return Click(port, targetId, index, expectedLabel, timeoutMs, agent, cardId, null, out focusLook);
        }

        /// <summary>
        /// As above, with focus detection (1.12.3): <paramref name="panels"/> is every agent panel the sweep
        /// listed; when one of them other than the pressed one has focus before the press, and the press clicked,
        /// <paramref name="focusLook"/> is this press's action id, for the look at where focus went that the sweep makes
        /// once after it has closed its connection (<see cref="NoteFocusMoved"/>, N-audit-1106-111); null otherwise.
        /// Nothing is ever moved back. Null panels: the in-page hold only.
        /// </summary>
        internal static string Click(int port, string targetId, int index, string expectedLabel,
                                     int timeoutMs, string agent, string cardId, IList<string> panels,
                                     out string focusLook)
        {
            focusLook = null;
            if (targetId == null || index < 0 || expectedLabel == null) return "gone";
            string browserUrl = BrowserSocketUrl(port, timeoutMs);
            if (string.IsNullOrEmpty(browserUrl)) return "gone";
            // One id per press, carried by the remember, the act and the net's every look, so no step can act on
            // another press's observation (1.12.3).
            string action = NewFocusAction();
            string expression = string.Equals(agent, AgentCodex, StringComparison.Ordinal)
                ? BuildCodexClick(index, expectedLabel, cardId, action)
                : BuildClaudeClick(index, expectedLabel, action);
            try
            {
                using (var session = new CdpSession(browserUrl, timeoutMs))
                {
                    // Before the press, on this same connection: which other agent panel the user is in, if any.
                    bool elsewhere = OtherPanelHasFocus(session, panels, targetId);
                    string sessionId = session.Attach(targetId);
                    if (sessionId == null) return "gone";
                    string result;
                    try { result = session.Evaluate(sessionId, expression); }
                    finally { session.Detach(sessionId); }
                    if (string.IsNullOrEmpty(result)) return "gone";
                    // No wait here (N-audit-1106-111): this press is inside the sweep's open connection, whose lifetime
                    // is fixed, and the look waits FocusCheckAfterMs. The sweep makes it once, after closing.
                    if (elsewhere && string.Equals(result, "clicked", StringComparison.Ordinal)) focusLook = action;
                    return result;
                }
            }
            catch (Exception) { return "gone"; }
        }

        /// <summary>
        /// Turn the read expression's JSON into a view. Internal so the self-test can exercise the
        /// parsing without a running editor, which is the only half of this file a CI box can see.
        /// </summary>
        internal static PromptView Parse(string targetId, string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                using (JsonDocument document = JsonDocument.Parse(json))
                    return ViewFrom(targetId, document.RootElement);
            }
            catch (JsonException) { return null; }
        }

        /// <summary>
        /// Every card in one read (1.12.0): the Codex reader's <c>{ cards: [...], blind: N }</c>, one view per
        /// card in document order, or the one-card object every other reply is, as one view. <paramref name="blind"/>
        /// is the cards on screen that yielded no options: the reader's own count plus any entry that does not
        /// come apart here. Never null; malformed JSON is no cards.
        /// </summary>
        internal static List<PromptView> ParseCards(string targetId, string json, out int blind)
        {
            blind = 0;
            var views = new List<PromptView>();
            if (string.IsNullOrEmpty(json)) return views;
            try
            {
                using (JsonDocument document = JsonDocument.Parse(json))
                {
                    JsonElement root = document.RootElement;
                    JsonElement cards;
                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("cards", out cards)
                        && cards.ValueKind == JsonValueKind.Array)
                    {
                        JsonElement unread;
                        int counted;
                        if (root.TryGetProperty("blind", out unread) && unread.ValueKind == JsonValueKind.Number
                            && unread.TryGetInt32(out counted) && counted > 0)
                            blind = counted;
                        foreach (JsonElement card in cards.EnumerateArray())
                        {
                            PromptView view = ViewFrom(targetId, card);
                            if (view != null && view.Options.Count > 0) views.Add(view);
                            else blind++;
                        }
                        return views;
                    }
                    PromptView single = ViewFrom(targetId, root);
                    if (single != null && single.Options.Count > 0) views.Add(single);
                    return views;
                }
            }
            catch (JsonException) { return views; }
        }

        /// <summary>One card's object as a view, or null when it is not one. Shared by <see cref="Parse"/> and
        /// <see cref="ParseCards"/>, so a card reads the same alone or beside others.</summary>
        private static PromptView ViewFrom(string targetId, JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object) return null;
            var view = new PromptView
            {
                TargetId = targetId,
                ToolName = Str(root, "tool"),
                UnsafeHeader = Str(root, "header"),
                PathExtension = Str(root, "ext"),
                Fingerprint = Str(root, "fp"),
                CardId = Str(root, "card"),
            };
            JsonElement fresh;
            view.FirstSight = root.TryGetProperty("fresh", out fresh) && fresh.ValueKind == JsonValueKind.True;
            JsonElement options;
            if (!root.TryGetProperty("options", out options)
                || options.ValueKind != JsonValueKind.Array)
                return null;
            foreach (JsonElement option in options.EnumerateArray())
                view.Options.Add(option.ValueKind == JsonValueKind.String
                    ? (option.GetString() ?? "") : "");
            JsonElement disabled;
            if (root.TryGetProperty("disabled", out disabled)
                && disabled.ValueKind == JsonValueKind.Array)
                foreach (JsonElement flag in disabled.EnumerateArray())
                    view.Disabled.Add(flag.ValueKind == JsonValueKind.True);
            // A short disabled list must not make a row look enabled by omission, and it
            // must not throw either. Pad, so index lookups are always in range.
            while (view.Disabled.Count < view.Options.Count) view.Disabled.Add(false);
            return view;
        }

        /// <summary>The marker that identifies a Codex webview among VS Code's targets.
        ///
        /// Codex renders in a webview exactly as Claude Code does, on the same debug port. That
        /// is worth stating because the module's own notes said otherwise for a while: the
        /// transcript-side gap is real, but "Codex is a terminal app so it cannot be pressed"
        /// was wrong, and was measured wrong on 2026-09-21 by reading this list.</summary>
        internal const string CodexTargetMarker = "extensionId=openai.chatgpt";

        internal const string AgentClaude = "claude";
        internal const string AgentCodex = "codex";

        /// <summary>
        /// Every agent webview on the port, each with the agent that owns it, from ONE read of
        /// /json/list: Claude's targets first, then Codex's, each in the order the list gave them,
        /// which is the order the two reads this replaces produced.
        ///
        /// Filtered on extensionId rather than title or URL host, because it is the only stable
        /// identifier available: the title is the user's file name and the vscode-webview:// host
        /// is a per-session GUID.
        /// </summary>
        internal static List<KeyValuePair<string, string>> AgentTargets(int port, int timeoutMs)
        {
            bool complete;
            return AgentTargets(port, timeoutMs, out complete);
        }

        private static List<KeyValuePair<string, string>> AgentTargets(int port, int timeoutMs, out bool complete)
        {
            complete = false;
            var claude = new List<KeyValuePair<string, string>>();
            var codex = new List<KeyValuePair<string, string>>();
            string json = HttpGet(Endpoint(port, "/json/list"), timeoutMs);
            if (string.IsNullOrEmpty(json)) return claude;
            try
            {
                using (JsonDocument document = JsonDocument.Parse(json))
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Array) return claude;
                    bool validRows = true;
                    foreach (JsonElement item in document.RootElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) { validRows = false; continue; }
                        string id = Str(item, "id");
                        JsonElement rawUrl;
                        if (id.Length == 0 || !item.TryGetProperty("url", out rawUrl) || rawUrl.ValueKind != JsonValueKind.String)
                        { validRows = false; continue; }
                        string url = Str(item, "url");
                        if (url.IndexOf(ClaudeTargetMarker, StringComparison.OrdinalIgnoreCase) >= 0)
                            claude.Add(new KeyValuePair<string, string>(id, AgentClaude));
                        else if (url.IndexOf(CodexTargetMarker, StringComparison.OrdinalIgnoreCase) >= 0)
                            codex.Add(new KeyValuePair<string, string>(id, AgentCodex));
                    }
                    complete = validRows;
                }
            }
            catch (JsonException) { }
            claude.AddRange(codex);
            return claude;
        }

        private static string BrowserSocketUrl(int port, int timeoutMs)
        {
            string json = HttpGet(Endpoint(port, "/json/version"), timeoutMs);
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                using (JsonDocument document = JsonDocument.Parse(json))
                    return Str(document.RootElement, "webSocketDebuggerUrl");
            }
            catch (JsonException) { return null; }
        }

        private static string Endpoint(int port, string path)
        {
            return "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + path;
        }

        // ---- the wire -----------------------------------------------------------------------

        /// <summary>
        /// One browser-level CDP connection, with the request/reply matching CDP needs.
        ///
        /// Replies are matched by ID and everything else is discarded, because the socket carries
        /// events as well as answers: attaching to a target immediately produces target lifecycle
        /// notifications, and a reader that took the next message as its reply would read one of
        /// those instead. That failure is intermittent and looks like a flaky editor, which is the
        /// worst way for it to present.
        /// </summary>
        private sealed class CdpSession : IDisposable
        {
            private readonly ClientWebSocket _socket = new ClientWebSocket();
            private readonly CancellationTokenSource _cancel;
            private int _nextId;

            // ONE set of receive buffers per SESSION, not per message. Receive used to allocate a
            // 16 KB byte buffer, a 16 KB char buffer, a Decoder and a StringBuilder for every
            // incoming message, events included, and a sweep is a dozen or more messages per tick
            // -- the same Gen0 churn the HttpClient comment below was written to remove (F046).
            // A session is built and used inside one method on one thread, so nothing here needs
            // a lock; Receive resets the decoder and clears the builder on the way in.
            private readonly byte[] _receiveBuffer = NewReceiveBuffer();
            private readonly char[] _receiveChars = new char[16 * 1024 + 1];
            private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
            private readonly StringBuilder _received = new StringBuilder();

            /// <summary>Every receive buffer this process has ever allocated goes through here, so
            /// a self-test can assert "one per session" by counting rather than by reading source.</summary>
            private static byte[] NewReceiveBuffer()
            {
                Interlocked.Increment(ref _receiveBufferAllocations);
                _receiveBufferAllocationsOnThread++;
                return new byte[16 * 1024];
            }

            public CdpSession(string url, int timeoutMs)
            {
                _cancel = new CancellationTokenSource(Math.Max(1000, timeoutMs * 4));
                try
                {
                    // The no-real-input guard (CdpGuard), on the URL itself: /json/version names the socket, so a port
                    // the GET was allowed to read can still hand back one that is not. Refused, this throws as a connect
                    // to a closed editor does, and every caller already reads that as "VS Code is not there".
                    if (!CdpGuard.Admits(url, "a WebSocket connect")) throw new WebSocketException("refused by AgentFlow's no-real-input guard");
                    // Under the guard the handshake goes through the guard's own handler (no redirect, no proxy), so the
                    // address just checked is the only one it can reach. Outside it, exactly the shipped connect.
                    HttpMessageInvoker guarded = WebSocketInvokerFor(CdpGuard.Active);
                    if (guarded != null) _socket.ConnectAsync(new Uri(url), guarded, _cancel.Token).GetAwaiter().GetResult();
                    else _socket.ConnectAsync(new Uri(url), _cancel.Token).GetAwaiter().GetResult();
                }
                catch
                {
                    // `using (var s = new CdpSession(...))` never binds when the constructor
                    // throws, so Dispose -- the only thing that closes the socket and the token
                    // source -- never runs. And this throws on the most ORDINARY path there is:
                    // the user quits VS Code in the moment between the /json/version GET and
                    // this connect.
                    Dispose();
                    throw;
                }
            }

            public string Attach(string targetId)
            {
                JsonElement reply;
                if (!Send("{\"method\":\"Target.attachToTarget\",\"params\":{\"targetId\":"
                          + JsonEncode(targetId) + ",\"flatten\":true}}", out reply))
                    return null;
                JsonElement result;
                if (!reply.TryGetProperty("result", out result)) return null;
                JsonElement sessionId;
                if (!result.TryGetProperty("sessionId", out sessionId)) return null;
                return sessionId.ValueKind == JsonValueKind.String ? sessionId.GetString() : null;
            }

            public void Detach(string sessionId)
            {
                if (string.IsNullOrEmpty(sessionId)) return;
                JsonElement ignored;
                try
                {
                    Send("{\"method\":\"Target.detachFromTarget\",\"params\":{\"sessionId\":"
                         + JsonEncode(sessionId) + "}}", out ignored);
                }
                catch (Exception) { }
            }

            /// <summary>Runtime.evaluate in one target. Null unless the result is a plain string.</summary>
            public string Evaluate(string sessionId, string expression)
            {
                JsonElement reply;
                if (!Send("{\"sessionId\":" + JsonEncode(sessionId)
                          + ",\"method\":\"Runtime.evaluate\",\"params\":{\"expression\":"
                          + JsonEncode(expression)
                          + ",\"returnByValue\":true,\"awaitPromise\":false}}", out reply))
                    return null;
                JsonElement outer;
                if (!reply.TryGetProperty("result", out outer)) return null;
                // An expression that threw comes back with exceptionDetails and a result of
                // whatever was thrown. Treat it as no answer: the expressions here are written to
                // return a string, so anything else means they did not run as this file assumes.
                if (outer.TryGetProperty("exceptionDetails", out _)) return null;
                JsonElement inner;
                if (!outer.TryGetProperty("result", out inner)) return null;
                JsonElement value;
                if (!inner.TryGetProperty("value", out value)) return null;
                return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            }

            private bool Send(string bodyWithoutId, out JsonElement reply)
            {
                reply = default(JsonElement);
                _nextId++;
                int id = _nextId;
                string json = "{\"id\":" + id.ToString(CultureInfo.InvariantCulture) + ","
                              + bodyWithoutId.Substring(1);
                byte[] payload = Encoding.UTF8.GetBytes(json);
                _socket.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true,
                    _cancel.Token).GetAwaiter().GetResult();

                // Bounded, so a target that only ever sends events cannot hold the poll thread.
                for (int attempt = 0; attempt < 64; attempt++)
                {
                    string message = Receive();
                    if (message == null) return false;
                    try
                    {
                        // `using`, not paired Dispose calls. Two throws here are NOT
                        // JsonException and so escaped both the catch and the disposal,
                        // abandoning a pooled buffer of up to the 1 MiB receive cap:
                        // TryGetProperty throws when the root is not an object, and GetInt32
                        // throws on a number outside int range. Neither is something CDP
                        // produces in normal operation, which is precisely why it would never
                        // have been noticed.
                        using (var document = JsonDocument.Parse(message))
                        {
                            JsonElement replyId;
                            if (document.RootElement.TryGetProperty("id", out replyId)
                                && replyId.ValueKind == JsonValueKind.Number
                                && replyId.GetInt32() == id)
                            {
                                reply = document.RootElement.Clone();
                                return true;
                            }
                        }
                    }
                    catch (JsonException) { }
                    catch (InvalidOperationException) { }
                    catch (FormatException) { }
                }
                return false;
            }

            /// <summary>
            /// One CDP message, reassembled across however many 16 KB frames it arrives in.
            ///
            /// ONE DECODER FOR THE WHOLE MESSAGE. This used to call Encoding.UTF8.GetString on each
            /// chunk in isolation, and a read boundary can land INSIDE a multi-byte sequence: both
            /// halves then decode to U+FFFD and the character is destroyed. A Decoder holds the
            /// partial sequence until the next chunk completes it. That is not cosmetic here. A
            /// mangled option LABEL makes PromptOptions.Classify see an option it does not
            /// recognise, and ONE unrecognised option refuses the whole prompt by design -- so
            /// auto-approve silently stops working and the log blames the capture for misreading a
            /// prompt that was sent correctly.
            ///
            /// AND THE OVER-CAP PATH DRAINS. Breaking out of the loop early left the rest of the
            /// message sitting in the socket, so the NEXT Receive() returned a mid-message tail and
            /// every later reply on this session was offset by one. The cap still bounds what is
            /// KEPT; it no longer desynchronises the stream.
            /// </summary>
            private string Receive()
            {
                _received.Clear();
                _decoder.Reset();
                const int Cap = 1024 * 1024;
                bool capped = false;
                while (true)
                {
                    WebSocketReceiveResult result = _socket
                        .ReceiveAsync(new ArraySegment<byte>(_receiveBuffer), _cancel.Token)
                        .GetAwaiter().GetResult();
                    if (result.MessageType == WebSocketMessageType.Close) return null;
                    if (!capped)
                    {
                        int produced = _decoder.GetChars(_receiveBuffer, 0, result.Count, _receiveChars, 0, false);
                        _received.Append(_receiveChars, 0, produced);
                        if (_received.Length > Cap) capped = true;
                    }
                    if (result.EndOfMessage) break;
                }
                return _received.ToString();
            }

            public void Dispose()
            {
                try
                {
                    if (_socket.State == WebSocketState.Open)
                        _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", _cancel.Token)
                            .GetAwaiter().GetResult();
                }
                catch (Exception) { }
                _socket.Dispose();
                _cancel.Dispose();
            }
        }

        private static int _receiveBufferAllocations;

        // Per THREAD as well as per process (N-scripts-03). The self-test compares the count before and
        // after ONE sweep, and a process-wide static is shared with every other sweep in the process: the
        // app's convention runner's own module instance swept the live editor from a pool thread during
        // one gate run, and the check failed on an allocation that was not its sweep's. A sweep builds
        // and uses its CdpSession on the calling thread, so the thread's own count is exactly the
        // sweep's, whatever another thread allocates meanwhile. (RA-036 also stopped that other sweep.)
        [ThreadStatic] private static int _receiveBufferAllocationsOnThread;

        /// <summary>Receive buffers allocated so far, process-wide. See CdpSession.NewReceiveBuffer.</summary>
        internal static int ReceiveBufferAllocationsForSelfTest
        {
            get { return Volatile.Read(ref _receiveBufferAllocations); }
        }

        /// <summary>Receive buffers allocated on THIS thread, which for a sweep run synchronously on it is the
        /// sweep's own count and nobody else's.</summary>
        internal static int ReceiveBufferAllocationsOnThisThreadForSelfTest
        {
            get { return _receiveBufferAllocationsOnThread; }
        }

        /// <summary>
        /// One client for the life of the process, not one per call.
        ///
        /// The sweep makes two of these calls -- one /json/list (it was one per agent until F044)
        /// and one /json/version -- and a press makes a third, every ten seconds while the module
        /// looks at the panel -- roughly 17,000 HttpClient and SocketsHttpHandler pairs
        /// a day. The `using` did dispose each one, so this was churn rather than unbounded
        /// growth, but every disposal closed a fresh loopback connection into TIME_WAIT: a
        /// steady-state floor of about 48 sockets doing nothing, and a number the next person
        /// to read a netstat would have had to chase.
        ///
        /// The timeout moves to a per-request CancellationToken because a shared client's
        /// Timeout cannot be changed once a request has been made on it.
        /// </summary>
        private static readonly HttpClient Http = new HttpClient();

        /// <summary>
        /// The no-real-input guard's OWN transport (CdpGuard), used only while the guard is on. The guard checks the address
        /// a request starts at; a default handler follows redirects and may go through a proxy, either of which would carry
        /// the request to an address nobody checked. This one does neither, for the GETs and for the WebSocket handshake
        /// alike, so the checked address is the only one reached. A holder class, so the shipped app, which never turns
        /// the guard on, never builds it.
        /// </summary>
        private static class GuardedTransport
        {
            internal static readonly SocketsHttpHandler Handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
            internal static readonly HttpClient Client = new HttpClient(Handler, false);
            internal static readonly HttpMessageInvoker Invoker = new HttpMessageInvoker(Handler, false);
        }

        /// <summary>The client a GET goes through: the guard's own while it is on, the shipped one otherwise.</summary>
        internal static HttpClient HttpFor(bool guarded)
        {
            return guarded ? GuardedTransport.Client : Http;
        }

        /// <summary>What a WebSocket handshake goes through: the guard's own handler while it is on; null otherwise, which
        /// is ClientWebSocket's own, as shipped.</summary>
        internal static HttpMessageInvoker WebSocketInvokerFor(bool guarded)
        {
            return guarded ? GuardedTransport.Invoker : null;
        }

        /// <summary>Self-test: the guard's handler and the shipped client, to read their applied settings with no request.</summary>
        internal static SocketsHttpHandler GuardedHandlerForSelfTest { get { return GuardedTransport.Handler; } }
        internal static HttpClient GuardedClientForSelfTest { get { return GuardedTransport.Client; } }
        internal static HttpMessageInvoker GuardedInvokerForSelfTest { get { return GuardedTransport.Invoker; } }
        internal static HttpClient ShippedClientForSelfTest { get { return Http; } }

        private static string HttpGet(string url, int timeoutMs)
        {
            // The no-real-input guard (CdpGuard): every /json/list and /json/version read comes through here. Refused, it
            // answers nothing, which is what a closed editor answers, so no caller needs to know the guard exists.
            if (!CdpGuard.Admits(url, "an HTTP GET")) return null;
            try
            {
                using (var cancel = new CancellationTokenSource(Math.Max(200, timeoutMs)))
                using (HttpResponseMessage response =
                           HttpFor(CdpGuard.Active).GetAsync(url, cancel.Token).GetAwaiter().GetResult())
                {
                    if (!response.IsSuccessStatusCode) return null;
                    return response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                }
            }
            catch (Exception) { return null; }
        }

        private static string Str(JsonElement element, string name)
        {
            JsonElement value;
            if (!element.TryGetProperty(name, out value)) return "";
            return value.ValueKind == JsonValueKind.String ? (value.GetString() ?? "") : "";
        }

        /// <summary>
        /// Quote a string for embedding in JSON, including inside the click expression.
        ///
        /// JsonSerializer rather than hand-rolled quoting, because the value being embedded is an
        /// option LABEL read back out of someone else's UI: it can hold quotes, backslashes, line
        /// separators and anything else, and a label that broke out of its quotes would turn the
        /// re-check into arbitrary script running in the editor's renderer.
        /// </summary>
        internal static string JsonEncode(string text)
        {
            return JsonSerializer.Serialize(text ?? "");
        }
    }
}
