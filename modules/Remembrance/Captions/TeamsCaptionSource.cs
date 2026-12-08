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
    /// ONE REGION OR NONE. Text is returned only from a region a search found as the only one. A SEARCH looks in every
    /// Teams window with every profile and takes every match, never only the first: per window and profile, one FindAll
    /// over the window's descendants that tests the properties of candidates (control type, AutomationId, Name) against
    /// the container's, then the ClassName of each match when the profile names a class token, and each match's RuntimeId,
    /// which reduces the matches to physical regions. Two or more regions, in one window or one per window, read as "not
    /// readable (ambiguous)" with no lines, and none of them is fetched: tree order must never decide whether the captions
    /// or a panel a profile also matches (the chat) is read. Only when exactly one region remains does the search fetch
    /// it, through one cache request for the region and its descendants, their Names included. One region found by
    /// several profiles counts once, and only when every one of them parses it to the same lines, the same items (by
    /// RuntimeId) with the same speaker and text in the same order; otherwise it is ambiguous too.
    ///
    /// BETWEEN SEARCHES the held region alone is re-read, and only while Teams' windows,
    /// as this read found them, are the ones the search looked in. Every read asks each Teams window for its RuntimeId; a
    /// window gone, a window added, or a RuntimeId that cannot be read or is empty means a full search at once, and the
    /// search drops the held region and anything else the last search established. With the same windows, the held read is
    /// one cache request for the held region and its descendants, their Names included, and the region's own container
    /// properties in that cache are checked again against every profile that found it, by the same tests a search finds a
    /// container by. A region that no longer matches is treated as gone and a full search runs at once; its lines are not
    /// returned, though the cache request has already brought its descendants' Names into this process. With no region
    /// held and the same windows, a read inside the interval says again what the last search established (none showing,
    /// ambiguous, a failure) and fetches nothing from any region. With unchanged windows and the default interval,
    /// a periodic search is due five seconds after the previous search began. A second matching region is found at
    /// the next search, which can be postponed if no read is available when the search is due.
    ///
    /// A READ THAT THROWS (any read: taking the window list, reading the windows' identity, a search or a held read) is
    /// "not readable" with the exception's type, and so is every read after it that finds the same windows, until the next
    /// search: "none showing" is what only a search establishes, one that found nothing or whose one region was gone (or no
    /// longer the container) by the time it was read.
    ///
    /// ONE PROFILE SHIPS (marathon-1201): Teams 26304 with captions at the bottom of the meeting window, written from the
    /// owner's selector check in a real meeting, never guessed. A placement, a Teams version or a display language it does
    /// not match reads as no captions found (or "not readable (layout)" when a region it names is there and its items do
    /// not parse), never as another panel. Each further profile is written the same way, from
    /// tools\remembrance\Describe-TeamsCaptions.ps1 or a selector check run in a real meeting. A source given no profile
    /// at all says "not readable (no profile)".
    ///
    /// HOW. Properties only: a region is fetched through one cache request (Microsoft's caching guidance: one cross-process
    /// call for every property of every element, not one per property). Outside that request the reader asks only for the
    /// window list (by ProcessId), each window's RuntimeId and nothing else of a window, and the properties a search tests
    /// (above). No control pattern, no focus, no input, no window message: nothing a meeting participant could see. Called
    /// on a pool thread by the module's single-flight gate, never on the UI thread (Microsoft's UI Automation threading
    /// guidance), and never throws.
    /// </summary>
    internal sealed class TeamsCaptionSource : ICaptionSource
    {
        /// <summary>The process new Teams runs as.</summary>
        internal const string TeamsProcessName = "ms-teams";
        /// <summary>Time from the start of one search until another periodic search is due when Teams' windows stay
        /// the same. Walking a large tree on every read would be costly. A read that observes changed windows searches
        /// immediately.</summary>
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

        /// <summary>
        /// The shipped profiles, each written from a real meeting and never a guess (the coordinator's decision Q1 of
        /// 2026-11-25 held none back until then).
        ///
        /// TEAMS 26304, CAPTIONS AT THE BOTTOM (marathon-1201), from the owner's selector check on Teams 26304.
        /// Observed: a Group named exactly "Live Captions" with seven children in order, a Slider (no children), a list
        /// Group, then five Buttons (no children each). The list holds an empty Group before each item Group, and each item
        /// Group holds exactly two Text elements with no children. Hence items are the Groups two levels down (the empty
        /// ones yield no text and add no line), and the speaker and the words are the item's Text elements by position.
        ///
        /// LIMITS. Nothing but the localized Name marks the container (no AutomationId, no class token), so a Teams
        /// display language other than English names it differently and does not match: captions there read as not
        /// found. Other Teams versions may build the region differently, and other placements (top, the side panel,
        /// popped out) were not observed. SPEAKER FIRST IS A HYPOTHESIS: in the sample every first Text was 12
        /// characters and every second 20 to 126, which fits a name then the words; the owner's first real-meeting check
        /// confirms or swaps it. If, before the first caption, the container still holds its Slider and Buttons around a
        /// list with no text item, Parse reads it "not readable (layout)", not "no lines": left strict until that empty
        /// state has been seen.
        /// </summary>
        internal static readonly Profile[] Profiles =
        {
            new Profile
            {
                Name = "Teams 26304, captions at the bottom",
                ContainerType = ControlType.Group,
                ContainerName = "Live Captions",
                ItemType = ControlType.Group,
                ItemDepth = 2,
                SpeakerIndex = 0,
                TextIndex = 1,
                Grouped = false,
            },
        };

        private readonly Func<IReadOnlyList<AutomationElement>> _windows;
        private readonly Func<bool> _teamsRunning;
        private readonly IReadOnlyList<Profile> _profiles;
        internal bool HasLayoutProfile => _profiles.Count > 0;
        private readonly TimeSpan _locateEvery;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Func<TimeSpan> _now;
        /// <summary>The one region the last search found and could read, until it goes or the next search.</summary>
        private Region _held;
        /// <summary>The last search found more than one region (or one its profiles disagree on): said again until the next.</summary>
        private bool _ambiguous;
        /// <summary>A read threw since the last search started (taking the window list, reading the windows' identity, the
        /// search itself or a read of the held region): the read that said so ("not readable" with the exception's type),
        /// said again until the next search.</summary>
        private CaptionRead _failed;
        /// <summary>The identity of the windows the last search looked in (<see cref="WindowSet"/>); null before any search
        /// and when it could not be told.</summary>
        private string _searchedWindows;
        private TimeSpan? _lastLocate;

        /// <summary>One physical region: the element, its RuntimeId as a key ("" when it has none, which matches no other),
        /// and every profile that found it, in search order.</summary>
        private sealed class Region
        {
            public readonly AutomationElement Element;
            public readonly string Key;
            public readonly List<Profile> Profiles = new List<Profile>();

            public Region(AutomationElement element, string key)
            {
                Element = element;
                Key = key;
            }
        }

        public TeamsCaptionSource() : this(TeamsWindows, Profiles, LocateEvery, TeamsRunning) { }

        /// <summary>For the self-test: the windows to look in instead of Teams', the profiles to look for, and how soon the
        /// whole search may run again (zero: at every read).</summary>
        internal TeamsCaptionSource(Func<IReadOnlyList<AutomationElement>> windows, IReadOnlyList<Profile> profiles, TimeSpan locateEvery)
            : this(windows, profiles, locateEvery, delegate { return false; }) { }

        /// <summary>The same, with whether a Teams process runs at all, which tells "no window" from "not running".</summary>
        internal TeamsCaptionSource(Func<IReadOnlyList<AutomationElement>> windows, IReadOnlyList<Profile> profiles, TimeSpan locateEvery,
            Func<bool> teamsRunning) : this(windows, profiles, locateEvery, teamsRunning, null) { }

        /// <summary>The same, with the clock the locate interval is measured on, so the self-test can step it rather than
        /// wait it out. Null is the source's own stopwatch.</summary>
        internal TeamsCaptionSource(Func<IReadOnlyList<AutomationElement>> windows, IReadOnlyList<Profile> profiles, TimeSpan locateEvery,
            Func<bool> teamsRunning, Func<TimeSpan> clock)
        {
            _windows = windows ?? TeamsWindows;
            _teamsRunning = teamsRunning ?? TeamsRunning;
            _profiles = profiles ?? Profiles;
            _locateEvery = locateEvery;
            _now = clock;
        }

        private TimeSpan Now() { return _now != null ? _now() : _clock.Elapsed; }

        public CaptionRead Read()
        {
            string profileName = _held != null ? _held.Profiles[0].Name : "";
            try
            {
                IReadOnlyList<AutomationElement> windows = _windows();
                if (windows == null || windows.Count == 0)
                {
                    _held = null;
                    _ambiguous = false;
                    _failed = null;
                    _lastLocate = null;
                    // A Teams process with no window UI Automation can see is not "Teams is not running" (lane bl/f review).
                    return CaptionRead.NoClient(_teamsRunning() ? CaptionRead.NoWindowWhy : "");
                }
                if (!HasLayoutProfile) return CaptionRead.Unreadable(CaptionRead.NoProfileWhy, "");
                // THE SAME WINDOWS, OR A SEARCH NOW (marathon-1201, captions-r3). What a search established (the region it
                // holds, none, ambiguous, a failure) is about the windows it looked in: a window no longer among Teams'
                // windows may keep answering for its elements, and a window added may hold a second region. A read whose
                // windows are not exactly those, by RuntimeId, or whose windows' RuntimeIds cannot all be read, searches.
                string shown = WindowSet(windows);
                if (shown == null || shown != _searchedWindows)
                    return Search(windows, shown);
                bool due = !_lastLocate.HasValue || Now() - _lastLocate.Value >= _locateEvery;
                if (_held != null)
                {
                    // With the same windows, the periodic search becomes due one interval after the previous search began
                    // (five seconds by default). The next available read then searches even while a region still has lines.
                    // A delayed read can postpone discovery of a second matching region. A change in the windows above or
                    // loss of the held region below can trigger an earlier search. The same search confirms an empty region:
                    // a provider may keep answering for an element taken out of its window,
                    // with no children rather than an error (WPF does: measured on the self-test's synthetic window), and a
                    // closed captions pane would then read as captions on with nobody talking, for the rest of the meeting.
                    // Between searches the held region alone is read, and its lines are returned only while it is still its
                    // profiles' container (ReadRegion).
                    if (!due)
                    {
                        CaptionRead held = ReadRegion(_held);
                        if (held != null)
                        {
                            if (IsAmbiguous(held))
                            {
                                _held = null;
                                _ambiguous = true;
                            }
                            return held;
                        }
                    }
                    // Gone (re-rendered, closed, or no longer the container), or due a search: look again now, everywhere.
                    // The search drops the held region.
                }
                else if (!due)
                {
                    // A READ THAT THREW IS SAID AGAIN until the next search, ahead of anything else: no search since has found
                    // the region missing, so "none showing" would be a finding nobody made.
                    if (_failed != null) return _failed;
                    return _ambiguous ? Ambiguous() : CaptionRead.NoneShowing();
                }
                return Search(windows, shown);
            }
            catch (Exception ex)
            {
                _held = null;
                // REMEMBERED UNTIL THE NEXT SEARCH (marathon-1201, captions-r3): the interval bounds what a broken tree costs,
                // so the next reads inside it do not search again; they say this instead.
                _failed = CaptionRead.Unreadable(ex.GetType().Name, profileName);
                return _failed;
            }
        }

        /// <summary>
        /// Every region every profile finds in every window, one per RuntimeId, and the read of it only when exactly one
        /// remains. Two or more are ambiguous before any of them is read, so no caption text is fetched at all. Records the
        /// windows it looked in (<paramref name="shown"/>, their identity) and drops what the last search established, the
        /// held region and a remembered failure included, for every caller.
        /// </summary>
        private CaptionRead Search(IReadOnlyList<AutomationElement> windows, string shown)
        {
            _lastLocate = Now();
            _searchedWindows = shown;
            _held = null;
            _ambiguous = false;
            _failed = null;
            var regions = new List<Region>();
            foreach (AutomationElement window in windows)
                foreach (Profile profile in _profiles)
                    foreach (AutomationElement found in Locate(window, profile))
                        AddRegion(regions, found, profile);
            if (regions.Count == 0) return CaptionRead.NoneShowing();
            if (regions.Count > 1)
            {
                _ambiguous = true;
                return Ambiguous();
            }
            CaptionRead read = ReadRegion(regions[0]);
            if (read == null) return CaptionRead.NoneShowing();   // gone, or no longer the container, between the search and the read
            if (IsAmbiguous(read)) _ambiguous = true;
            else _held = regions[0];
            return read;
        }

        /// <summary>A found element joined to the region it already is (the same RuntimeId), or added as a new one. One gone
        /// before its id could be read is left out, as a region gone before its read always was.</summary>
        private static void AddRegion(List<Region> regions, AutomationElement found, Profile profile)
        {
            int[] id;
            try { id = found.GetRuntimeId(); }
            catch (ElementNotAvailableException) { return; }
            string key = id == null || id.Length == 0 ? "" : string.Join(".", id);
            foreach (Region region in regions)
            {
                if (key.Length == 0 || region.Key != key) continue;
                if (!region.Profiles.Contains(profile)) region.Profiles.Add(profile);
                return;
            }
            var added = new Region(found, key);
            added.Profiles.Add(profile);
            regions.Add(added);
        }

        /// <summary>The identity of a set of windows: their RuntimeIds, each once, in order, joined. Null when any window's
        /// RuntimeId cannot be read or is empty: an unknown set, which matches no set, itself included. The RuntimeId is the
        /// only thing read from a window here.</summary>
        private static string WindowSet(IReadOnlyList<AutomationElement> windows)
        {
            var ids = new SortedSet<string>(StringComparer.Ordinal);
            foreach (AutomationElement shown in windows)
            {
                int[] id;
                try { id = WindowRuntimeIdForDiagnostics != null ? WindowRuntimeIdForDiagnostics(shown) : shown.GetRuntimeId(); }
                catch (ElementNotAvailableException) { return null; }
                if (id == null || id.Length == 0) return null;
                ids.Add(string.Join(".", id));
            }
            return string.Join(" ", ids);
        }

        /// <summary>Test seam: a window's RuntimeId as <see cref="WindowSet"/> reads it, in place of GetRuntimeId, so the
        /// self-test can make it throw ElementNotAvailableException or come back empty, which a live window's does not.
        /// NULL DURING ORDINARY CAPTURE: nothing but the module self-test sets it (CaptionSelfCheck.UnknownWindowSearches,
        /// which puts it back to null in a finally). It is static, so while that self-test runs, a second reader in the same
        /// loaded instance of this assembly would see the override too; isolating concurrent readers would need it to be
        /// an instance dependency instead.</summary>
        internal static Func<AutomationElement, int[]> WindowRuntimeIdForDiagnostics;

        private static CaptionRead Ambiguous() { return CaptionRead.Unreadable(CaptionRead.AmbiguousWhy, ""); }

        private static bool IsAmbiguous(CaptionRead read)
        {
            return read.Kind == CaptionReadKind.Unreadable && read.Why == CaptionRead.AmbiguousWhy;
        }

        /// <summary>Whether any ms-teams process runs.</summary>
        internal static bool TeamsRunning()
        {
            Process[] processes = Process.GetProcessesByName(TeamsProcessName);
            foreach (Process process in processes) process.Dispose();
            return processes.Length > 0;
        }

        /// <summary>The top-level windows of every ms-teams process, through UI Automation's root.</summary>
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

        /// <summary>EVERY element under <paramref name="window"/> that is this profile's container, never only the first: a
        /// second match must be seen, so that it makes the read ambiguous instead of tree order choosing one.</summary>
        private static List<AutomationElement> Locate(AutomationElement window, Profile profile)
        {
            var found = new List<AutomationElement>();
            var conditions = new List<Condition>();
            // The same tests as the held region's re-check (IsContainer): both take them from ContainerTests.
            foreach (KeyValuePair<AutomationProperty, object> test in ContainerTests(profile))
                conditions.Add(new PropertyCondition(test.Key, test.Value));
            if (conditions.Count == 0) return found;   // a profile that names nothing would match everything
            Condition condition = conditions.Count == 1 ? conditions[0] : new AndCondition(conditions.ToArray());
            foreach (AutomationElement candidate in window.FindAll(TreeScope.Descendants, condition))
                if (HasContainerClass(profile, delegate { return candidate.Current.ClassName; }))
                    found.Add(candidate);
            return found;
        }

        /// <summary>The property tests that make an element a profile's container, besides the class token: the control type,
        /// the AutomationId and the Name, each only where the profile names it. ONE LIST for Locate's search condition and
        /// the held region's re-check (<see cref="IsContainer"/>), so a property added here reaches both.</summary>
        private static List<KeyValuePair<AutomationProperty, object>> ContainerTests(Profile profile)
        {
            var tests = new List<KeyValuePair<AutomationProperty, object>>();
            if (profile.ContainerType != null)
                tests.Add(new KeyValuePair<AutomationProperty, object>(AutomationElement.ControlTypeProperty, profile.ContainerType));
            if (!string.IsNullOrEmpty(profile.ContainerAutomationId))
                tests.Add(new KeyValuePair<AutomationProperty, object>(AutomationElement.AutomationIdProperty, profile.ContainerAutomationId));
            if (!string.IsNullOrEmpty(profile.ContainerName))
                tests.Add(new KeyValuePair<AutomationProperty, object>(AutomationElement.NameProperty, profile.ContainerName));
            return tests;
        }

        /// <summary>Whether a cached element is still this profile's container, by the tests <see cref="Locate"/> found it
        /// by: each of <see cref="ContainerTests"/> equal on the cached value (exactly, as the search's property conditions
        /// compare), and the class token through <see cref="HasContainerClass"/>.</summary>
        private static bool IsContainer(AutomationElement cached, Profile profile)
        {
            foreach (KeyValuePair<AutomationProperty, object> test in ContainerTests(profile))
                if (!Equals(cached.GetCachedPropertyValue(test.Key, true), test.Value)) return false;
            return HasContainerClass(profile, delegate { return Cached(cached, AutomationElement.ClassNameProperty); });
        }

        /// <summary>The container test's class-token half, one predicate for Locate's filter and the held region's re-check:
        /// true when the profile names no token, else when the token is a whole word of the ClassName. The ClassName is asked
        /// for only when a token is named, so Locate makes no extra cross-process call for a profile without one.</summary>
        private static bool HasContainerClass(Profile profile, Func<string> className)
        {
            return string.IsNullOrEmpty(profile.ContainerClassToken) || HasClassToken(className(), profile.ContainerClassToken);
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

        /// <summary>One read of a found region, through one cache request whatever the number of profiles that found it: its
        /// lines, "not readable (layout)" when it has items and none parses, "not readable (ambiguous)" when the profiles
        /// that found it do not make the same of it, or null when the element is gone or is no longer the container of every
        /// profile that found it. The first profile names the read.</summary>
        private static CaptionRead ReadRegion(Region region)
        {
            AutomationElement root;
            try { root = region.Element.GetUpdatedCache(RegionRequest()); }
            catch (ElementNotAvailableException) { return null; }
            // STILL THE CONTAINER, OR GONE (marathon-1201, captions-r3): the same element, the same RuntimeId, can stop being
            // a profile's container (renamed, its children replaced), and its rows must then never be returned as captions.
            // Tested on the root's own properties in the cache just fetched, so no further cross-process call; that cache
            // already holds the descendants' Names, which are dropped here, not returned.
            foreach (Profile profile in region.Profiles)
                if (!IsContainer(root, profile)) return null;
            CaptionRead first = null;
            foreach (Profile profile in region.Profiles)
            {
                List<CaptionLine> lines;
                CaptionRead read = Parse(root, profile, out lines)
                    ? CaptionRead.Showing(lines, profile.Name)
                    : CaptionRead.Unreadable(CaptionRead.LayoutWhy, profile.Name);
                if (first == null) first = read;
                else if (!SameParse(first, read)) return Ambiguous();
            }
            return first;
        }

        /// <summary>Whether two profiles made the same of one region: both not parsing, or the same lines in the same order,
        /// each the same item (its key) with the same speaker and text. Items taken at different levels (a wrapper and the
        /// row inside it) can show the same words under different keys, and the log revises its history by key, so that is
        /// a disagreement too (marathon-1201, captions-r3).</summary>
        private static bool SameParse(CaptionRead a, CaptionRead b)
        {
            if (a.Kind != b.Kind || a.Why != b.Why || a.Lines.Count != b.Lines.Count) return false;
            for (int i = 0; i < a.Lines.Count; i++)
                if (a.Lines[i].Key != b.Lines[i].Key || a.Lines[i].Speaker != b.Lines[i].Speaker || a.Lines[i].Text != b.Lines[i].Text)
                    return false;
            return true;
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
