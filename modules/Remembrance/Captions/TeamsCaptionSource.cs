using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Automation;

namespace DesktopAICompanion.RemembranceModule.CaptionReader
{
    /// <summary>
    /// Reads Microsoft Teams' live captions from its own window through UI Automation (N-remembrance-captions-01, lane bl/f;
    /// lanes\f\DESIGN.md of the 2026-11-25 burn-down, section 1).
    ///
    /// WHERE. The top-level windows of every ms-teams process (new Teams), found through UI Automation's root, the shape
    /// tests\tray-menu-smoke.ps1 uses; a popped-out captions window is one of them. Window titles are never read: they carry
    /// the meeting's name, and the search does not need them.
    ///
    /// WHAT. Only inside the captions region a <see cref="Profile"/> names, by language-neutral properties first
    /// (AutomationId, a ClassName token, the control type; a localized Name only as a last resort). A loose rule ("a list
    /// whose items hold a name and a text") would also match the meeting chat, and reading chat into a captions file would
    /// be a privacy defect, so there is no fallback heuristic: with no profile that matches, the read says so.
    ///
    /// NO PROFILE SHIPS YET. Nobody on this side has seen the captions region's tree, and a guessed selector could read the
    /// wrong panel. Until the owner runs tools\remembrance\Describe-TeamsCaptions.ps1 in a real meeting and the profiles
    /// are written from its output, <see cref="Profiles"/> is empty and every read with Teams open is "not readable (no
    /// profile)", which the module shows as the not-readable outcome, never as an empty captions file.
    ///
    /// HOW. Properties only, through one cache request per read (Microsoft's caching guidance: one cross-process call for
    /// every property of every element, not one per property). No control pattern, no focus, no input, no window message:
    /// nothing a meeting participant could see. Called on a pool thread by the module's single-flight gate, never on the UI
    /// thread (Microsoft's UI Automation threading guidance), and never throws.
    /// </summary>
    internal sealed class TeamsCaptionSource : ICaptionSource
    {
        /// <summary>The process new Teams runs as.</summary>
        internal const string TeamsProcessName = "ms-teams";
        /// <summary>How often a search for the captions region may run while none is found: the search walks a large tree.</summary>
        internal static readonly TimeSpan LocateEvery = TimeSpan.FromSeconds(5);

        /// <summary>
        /// How one placement of Teams' captions is built. A property left null is not tested. The container is found by a
        /// descendant search under each Teams window; its items are the elements of <see cref="ItemType"/> at
        /// <see cref="ItemDepth"/> below it; in each item the speaker and the text are Text elements chosen by AutomationId,
        /// ClassName token or position.
        /// </summary>
        internal sealed class Profile
        {
            public string Name { get; set; } = "";
            public ControlType ContainerType { get; set; }
            public string ContainerAutomationId { get; set; }
            public string ContainerClassToken { get; set; }
            /// <summary>Localized, so only when nothing else marks the container.</summary>
            public string ContainerName { get; set; }
            public ControlType ItemType { get; set; }
            /// <summary>1 for the container's own children.</summary>
            public int ItemDepth { get; set; } = 1;
            public string SpeakerAutomationId { get; set; }
            public string SpeakerClassToken { get; set; }
            /// <summary>The speaker's position among the item's Text elements when no id marks it; -1 for none.</summary>
            public int SpeakerIndex { get; set; } = -1;
            public string TextAutomationId { get; set; }
            public string TextClassToken { get; set; }
            /// <summary>The text's position among the item's Text elements when no id marks it; -1 for the last.</summary>
            public int TextIndex { get; set; } = -1;
            /// <summary>One item holding only a speaker heads the text items after it, until the next such item.</summary>
            public bool Grouped { get; set; }
        }

        /// <summary>The shipped profiles: NONE until the owner's probe output arrives (the coordinator's decision Q1 of
        /// 2026-11-25). Never a guess.</summary>
        internal static readonly Profile[] Profiles = new Profile[0];

        private readonly Func<IReadOnlyList<AutomationElement>> _windows;
        private readonly Func<bool> _teamsRunning;
        private readonly IReadOnlyList<Profile> _profiles;
        internal bool HasLayoutProfile => _profiles.Count > 0;
        private readonly TimeSpan _locateEvery;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private AutomationElement _container;
        private Profile _containerProfile;
        private TimeSpan? _lastLocate;

        public TeamsCaptionSource() : this(TeamsWindows, Profiles, LocateEvery, TeamsRunning) { }

        /// <summary>For the self-test: the windows to look in instead of Teams', the profiles to look for, and how soon a
        /// search may run again after one that found nothing.</summary>
        internal TeamsCaptionSource(Func<IReadOnlyList<AutomationElement>> windows, IReadOnlyList<Profile> profiles, TimeSpan locateEvery)
            : this(windows, profiles, locateEvery, delegate { return false; }) { }

        /// <summary>The same, with whether a Teams process runs at all, which tells "no window" from "not running".</summary>
        internal TeamsCaptionSource(Func<IReadOnlyList<AutomationElement>> windows, IReadOnlyList<Profile> profiles, TimeSpan locateEvery,
            Func<bool> teamsRunning)
        {
            _windows = windows ?? TeamsWindows;
            _teamsRunning = teamsRunning ?? TeamsRunning;
            _profiles = profiles ?? Profiles;
            _locateEvery = locateEvery;
        }

        public CaptionRead Read()
        {
            string profileName = _containerProfile != null ? _containerProfile.Name : "";
            try
            {
                IReadOnlyList<AutomationElement> windows = _windows();
                if (windows == null || windows.Count == 0)
                {
                    _container = null;
                    _containerProfile = null;
                    _lastLocate = null;
                    // A Teams process with no window UI Automation can see is not "Teams is not running" (lane bl/f review).
                    return CaptionRead.NoClient(_teamsRunning() ? CaptionRead.NoWindowWhy : "");
                }
                if (!HasLayoutProfile) return CaptionRead.Unreadable(CaptionRead.NoProfileWhy, "");
                if (_container != null)
                {
                    CaptionRead held = ReadRegion(_container, _containerProfile);
                    // AN EMPTY REGION IS CONFIRMED, at most once a locate interval. A provider may keep answering for an
                    // element taken out of its window, with no children rather than an error (WPF does: measured on the
                    // self-test's synthetic window), and a closed captions pane would then read as captions on with
                    // nobody talking, for the rest of the meeting. Lines on screen need no such check.
                    bool confirm = held != null && held.Kind == CaptionReadKind.Lines && held.Lines.Count == 0 &&
                                   (!_lastLocate.HasValue || _clock.Elapsed - _lastLocate.Value >= _locateEvery);
                    if (held != null && !confirm) return held;
                    // Gone (re-rendered or closed), or empty and due a check: look again now.
                    _container = null;
                    _containerProfile = null;
                    _lastLocate = null;
                }
                if (_lastLocate.HasValue && _clock.Elapsed - _lastLocate.Value < _locateEvery) return CaptionRead.NoneShowing();
                _lastLocate = _clock.Elapsed;
                foreach (AutomationElement window in windows)
                    foreach (Profile profile in _profiles)
                    {
                        AutomationElement found = Locate(window, profile);
                        if (found == null) continue;
                        CaptionRead read = ReadRegion(found, profile);
                        if (read == null) continue;
                        _container = found;
                        _containerProfile = profile;
                        return read;
                    }
                return CaptionRead.NoneShowing();
            }
            catch (Exception ex)
            {
                _container = null;
                _containerProfile = null;
                return CaptionRead.Unreadable(ex.GetType().Name, profileName);
            }
        }

        /// <summary>The top-level windows of every ms-teams process, through UI Automation's root.</summary>
        /// <summary>Whether any ms-teams process runs.</summary>
        internal static bool TeamsRunning()
        {
            Process[] processes = Process.GetProcessesByName(TeamsProcessName);
            foreach (Process process in processes) process.Dispose();
            return processes.Length > 0;
        }

        internal static IReadOnlyList<AutomationElement> TeamsWindows()
        {
            var windows = new List<AutomationElement>();
            Process[] processes = Process.GetProcessesByName(TeamsProcessName);
            try
            {
                foreach (Process process in processes)
                {
                    AutomationElementCollection found = AutomationElement.RootElement.FindAll(TreeScope.Children,
                        new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id));
                    foreach (AutomationElement window in found) windows.Add(window);
                }
            }
            finally
            {
                foreach (Process process in processes) process.Dispose();
            }
            return windows;
        }

        /// <summary>The first element under <paramref name="window"/> that is this profile's container, or null.</summary>
        private static AutomationElement Locate(AutomationElement window, Profile profile)
        {
            var conditions = new List<Condition>();
            if (profile.ContainerType != null) conditions.Add(new PropertyCondition(AutomationElement.ControlTypeProperty, profile.ContainerType));
            if (!string.IsNullOrEmpty(profile.ContainerAutomationId))
                conditions.Add(new PropertyCondition(AutomationElement.AutomationIdProperty, profile.ContainerAutomationId));
            if (!string.IsNullOrEmpty(profile.ContainerName))
                conditions.Add(new PropertyCondition(AutomationElement.NameProperty, profile.ContainerName));
            if (conditions.Count == 0) return null;   // a profile that names nothing would match everything
            Condition condition = conditions.Count == 1 ? conditions[0] : new AndCondition(conditions.ToArray());
            if (string.IsNullOrEmpty(profile.ContainerClassToken)) return window.FindFirst(TreeScope.Descendants, condition);
            foreach (AutomationElement candidate in window.FindAll(TreeScope.Descendants, condition))
                if (HasClassToken(candidate.Current.ClassName, profile.ContainerClassToken)) return candidate;
            return null;
        }

        /// <summary>Test seam: a cache request for the region's own element only, so reading its children fails as a cache
        /// that cannot answer does. False in the shipped module.</summary>
        internal static bool ElementOnlyCacheForDiagnostics;

        private static CacheRequest RegionRequest()
        {
            var request = new CacheRequest { TreeScope = ElementOnlyCacheForDiagnostics ? TreeScope.Element : TreeScope.Element | TreeScope.Descendants };
            request.Add(AutomationElement.NameProperty);
            request.Add(AutomationElement.ControlTypeProperty);
            request.Add(AutomationElement.AutomationIdProperty);
            request.Add(AutomationElement.ClassNameProperty);
            request.Add(AutomationElement.RuntimeIdProperty);
            return request;
        }

        /// <summary>One read of a found region: its lines, "not readable (layout)" when it has items and none parses, or
        /// null when the element is gone.</summary>
        private static CaptionRead ReadRegion(AutomationElement container, Profile profile)
        {
            AutomationElement root;
            try { root = container.GetUpdatedCache(RegionRequest()); }
            catch (ElementNotAvailableException) { return null; }
            List<CaptionLine> lines;
            return Parse(root, profile, out lines)
                ? CaptionRead.Showing(lines, profile.Name)
                : CaptionRead.Unreadable(CaptionRead.LayoutWhy, profile.Name);
        }

        /// <summary>
        /// The lines a cached region holds. False when it does not parse: it has elements under it and not one item yields a
        /// text, which is what a changed layout looks like. An empty region parses, as no lines: captions on, nobody talking.
        /// </summary>
        internal static bool Parse(AutomationElement root, Profile profile, out List<CaptionLine> lines)
        {
            lines = new List<CaptionLine>();
            var items = new List<AutomationElement>();
            CollectAtDepth(root, profile, 0, items);
            int children = CachedChildren(root).Count;
            if (children == 0) return true;
            if (items.Count == 0) return false;
            string groupSpeaker = "";
            foreach (AutomationElement item in items)
            {
                var texts = new List<AutomationElement>();
                CollectTexts(item, texts);
                AutomationElement speaker = Pick(texts, profile.SpeakerAutomationId, profile.SpeakerClassToken, profile.SpeakerIndex, false);
                AutomationElement text = Pick(texts, profile.TextAutomationId, profile.TextClassToken, profile.TextIndex, true);
                if (text != null && speaker != null && ReferenceEquals(text, speaker)) text = null;
                string speakerName = speaker != null ? Cached(speaker, AutomationElement.NameProperty) : "";
                string words = text != null ? Cached(text, AutomationElement.NameProperty) : "";
                if (profile.Grouped && speakerName.Length > 0 && words.Length == 0)
                {
                    groupSpeaker = speakerName;
                    continue;
                }
                if (words.Length == 0) continue;
                if (speakerName.Length == 0 && profile.Grouped) speakerName = groupSpeaker;
                lines.Add(new CaptionLine(KeyOf(item), speakerName, words));
            }
            return lines.Count > 0;
        }

        private static void CollectAtDepth(AutomationElement element, Profile profile, int depth, List<AutomationElement> into)
        {
            foreach (AutomationElement child in CachedChildren(element))
            {
                if (depth + 1 == profile.ItemDepth)
                {
                    if (profile.ItemType == null || Equals(child.GetCachedPropertyValue(AutomationElement.ControlTypeProperty), profile.ItemType))
                        into.Add(child);
                }
                else if (depth + 1 < profile.ItemDepth) CollectAtDepth(child, profile, depth + 1, into);
            }
        }

        private static void CollectTexts(AutomationElement element, List<AutomationElement> into)
        {
            foreach (AutomationElement child in CachedChildren(element))
            {
                if (Equals(child.GetCachedPropertyValue(AutomationElement.ControlTypeProperty), ControlType.Text)) into.Add(child);
                CollectTexts(child, into);
            }
        }

        private static AutomationElement Pick(List<AutomationElement> texts, string automationId, string classToken, int index, bool lastByDefault)
        {
            if (!string.IsNullOrEmpty(automationId) || !string.IsNullOrEmpty(classToken))
            {
                foreach (AutomationElement t in texts)
                {
                    if (!string.IsNullOrEmpty(automationId) && Cached(t, AutomationElement.AutomationIdProperty) == automationId) return t;
                    if (!string.IsNullOrEmpty(classToken) && HasClassToken(Cached(t, AutomationElement.ClassNameProperty), classToken)) return t;
                }
                return null;
            }
            if (index >= 0) return index < texts.Count ? texts[index] : null;
            return lastByDefault && texts.Count > 0 ? texts[texts.Count - 1] : null;
        }

        private static IReadOnlyList<AutomationElement> CachedChildren(AutomationElement element)
        {
            var list = new List<AutomationElement>();
            AutomationElementCollection children;
            // NO CATCH (lane bl/f review): a cache that cannot hand over its children has established nothing, and an empty
            // list here read as "captions on, nobody talking". The failure reaches Read, which makes it "not readable".
            children = element.CachedChildren;
            if (children == null) return list;
            foreach (AutomationElement child in children) list.Add(child);
            return list;
        }

        private static string Cached(AutomationElement element, AutomationProperty property)
        {
            object value = element.GetCachedPropertyValue(property, true);
            return value as string ?? "";
        }

        private static string KeyOf(AutomationElement element)
        {
            int[] id = element.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) as int[];
            return id == null || id.Length == 0 ? "" : string.Join(".", id);
        }

        internal static bool HasClassToken(string className, string token)
        {
            if (string.IsNullOrEmpty(className) || string.IsNullOrEmpty(token)) return false;
            foreach (string part in className.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                if (string.Equals(part, token, StringComparison.Ordinal)) return true;
            return false;
        }
    }
}
