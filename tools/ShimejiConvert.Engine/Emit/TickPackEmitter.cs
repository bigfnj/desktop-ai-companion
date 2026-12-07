using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Xml.Linq;
using DesktopAICompanion.Tools.ShimejiConvert.Shimeji;

namespace DesktopAICompanion.Tools.ShimejiConvert.Emit
{
    /// <summary>A strict tick-format lowering. Unsupported source constructs fail with their source location;
    /// it refuses rather than approximates. It does not change the classic converter or claim action-family
    /// support. Each pose retains its source image bounds inside a top-left-aligned sheet cell.</summary>
    public static class TickPackEmitter
    {
        // How many sprite decodes ReadSprite has started in this process (N-tick-decode-pixel-budget-01), for the
        // self-test that proves a candidate refused by its declared size was never one of them.
        internal static int SpriteDecodes;
        private static readonly XNamespace Ns = "https://esheep.petrucci.ch/";
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly HashSet<string> Types = Set("Stay Move Animate Sequence Select Embedded");
        // UserBehavior's BEHAVIOURNAME_FALL, _THROWN and _DRAGGED: the names BehaviorBuilder never lets be toggleable.
        private static readonly HashSet<string> RequiredBehaviours = Set("Fall Thrown Dragged");
        // The source's InstantAction subclasses, which the host's TickInstantFamily builds as TickInstantAction.
        private static readonly HashSet<string> InstantClasses = Set("Look Offset Mute BringToFront");
        // The closed class list of grimoire/06 section 5: every class the host's tick runtime constructs
        // (TickWorld.CreateEmbedded and its four family files), the deprecated Broadcast aliases included.
        private static readonly HashSet<string> Classes = Set("Fall Jump Dragged Regist Look Turn Offset Mute BringToFront SelfDestruct "
            + "Breed BreedMove BreedJump BreedFall Transform ScanMove ScanJump ScanInteract Interact ComplexMove ComplexJump "
            + "MoveWithTurn Broadcast BroadcastStay BroadcastMove BroadcastJump WalkWithIE FallWithIE JumpWithIE ThrowIE MinimizeIE");
        // Every parameter some host class reads, by the exact name its family file reads (ActionBase's Duration,
        // Condition, Draggable, Affordance, BorderType and Loop; then TickMotionFamily, TickInstantFamily,
        // TickSocialFamily, TickWindowFamily, Breed and Transform), which is the source's English schema name. A name
        // no class reads stays refused, so a misspelt attribute is not carried as a parameter nothing uses.
        private static readonly HashSet<string> Parameters = Set("Duration Condition Draggable Affordance BorderType Loop TargetX TargetY InitialVX InitialVY RegistanceX RegistanceY Gravity OffsetX OffsetY OffsetType BornX BornY BornBehavior BornMascot BornCount BornTransient TransformMascot TransformBehavior "
            + "LookRight X Y Sound VelocityParam Arc BornInterval Behavior TargetBehavior TargetLook Look Characteristics IeOffsetX IeOffsetY");
        // An action-context script sees the parameters any class reads and the locals the source publishes, as the
        // validator's scope does (ShimejiFormatValidator.ScopeFor, which also adds the action's own and bound names;
        // every name this emitter writes is already in KnownParameters, so the two scopes agree).
        private static readonly Func<string, bool> ActionScope = name =>
            Array.IndexOf(ShimejiFormatValidator.KnownParameters, name) >= 0 || Array.IndexOf(ShimejiFormatValidator.Locals, name) >= 0;
        // Source configuration constants are substituted as strings in behavior selection before parsing.
        private static readonly Func<string, bool> SelectionScope = name => false;

        /// <summary>F-A23: null except while the tick-emitter self-test's concurrent-output-claim case runs, which uses it to
        /// play a second writer publishing the output after this one passed its TICK_OUTPUT_EXISTS check.</summary>
        internal static Action<string> AfterOutputCheckForSelfTest;

        /// <summary>N-tick-decode-predecode-residual-01: null except while a tick-emitter self-test case runs. Told the path of
        /// every sprite ReadSprite is about to decode, after its declared size was admitted, so a case can prove that one
        /// particular read never started a decode (<see cref="SpriteDecodes"/> counts them all).</summary>
        internal static Action<string> BeforeSpriteDecodeForSelfTest;

        /// <summary>N-tick-decode-predecode-residual-01 (3): null except while the render-reread self-test case runs, which uses
        /// it to replace a sprite after the member's frames were measured and laid out and before the page render rereads them.</summary>
        internal static Action<string> BeforeRenderForSelfTest;

        /// <summary>F-A23: the prefix of the private sibling a pack is staged in before its one rename onto the output.</summary>
        internal const string PackStagePrefix = ".tickpack-";

        /// <summary>Convert every immediate img/member directory. Returns the emitted animations.xml paths.
        /// The output is separate from the source pack; every member also gets a parity-map.json.
        /// <paramref name="recoverMissingNext"/> is decision 64's call-scoped choice, false unless the caller selects it:
        /// false refuses a next entry that names no root behaviour (TICK_NEXT_MISSING); true drops it with a warning
        /// (policy:next-missing-dropped, never exact). One the source never selects is dropped under both, with its own
        /// warning (decision 117, TICK_NEXT_MISSING_UNSELECTABLE).</summary>
        public static IReadOnlyList<string> ConvertPack(string packRoot, string outDir, string mainMember = null, bool recoverMissingNext = false)
        {
            IReadOnlyList<string> warnings;
            return ConvertPack(packRoot, outDir, mainMember, out warnings, recoverMissingNext);
        }

        /// <summary>As above; <paramref name="warnings"/> receives skipped image-set notices, never-selected next entries
        /// dropped (decision 117) and typed dropped next entries, each prefixed with its image set, for the caller
        /// to report (review D55-A: such a correction is a policy divergence, never silent).</summary>
        public static IReadOnlyList<string> ConvertPack(string packRoot, string outDir, string mainMember, out IReadOnlyList<string> warnings,
            bool recoverMissingNext = false)
        {
            packRoot = Path.GetFullPath(packRoot ?? throw new ArgumentNullException("packRoot"));
            outDir = Path.GetFullPath(outDir ?? throw new ArgumentNullException("outDir"));
            // F-A23 (Codex A's review of the draft): GetFullPath keeps a trailing separator, and "out\" + ".partial-..." is a
            // folder INSIDE the output, so the staged pack was created there and its rename onto the output always refused.
            // The root-aware trim leaves "C:\" whole, which the existence check below refuses anyway.
            outDir = Path.TrimEndingDirectorySeparator(outDir);
            SafeEntry(packRoot);
            if (Inside(packRoot, outDir)) throw new InvalidDataException("Tick output must be outside its source pack.");
            SafeEntry(outDir);
            if (Directory.Exists(outDir) || File.Exists(outDir))
                throw new InvalidDataException("TICK_OUTPUT_EXISTS: choose a new output directory.");
            if (AfterOutputCheckForSelfTest != null) AfterOutputCheckForSelfTest(outDir);
            List<PreparedMember> found = PrepareMembers(packRoot, false, recoverMissingNext);
            if (mainMember != null && found.Any(m => m.Skipped && m.Name == mainMember))
                throw new InvalidDataException("TICK_PACK_MAIN_SKIPPED: the main image set '" + mainMember
                    + "' has no configuration the source loads, so it is skipped.");
            List<PreparedMember> prepared = found.Where(m => !m.Skipped).ToList();
            if (prepared.Count == 0) throw new InvalidDataException("TICK_PACK_EMPTY: no image set of this pack has a configuration the source loads.");
            if (mainMember != null && !prepared.Any(m => m.Name == mainMember))
                throw new InvalidDataException("TICK_PACK_MAIN_UNKNOWN: the requested main image set is not in this pack.");
            if (mainMember != null && HiddenInSourceChooser(mainMember))
                throw new InvalidDataException("TICK_PACK_MAIN_HIDDEN: the main image set '" + mainMember + "' must be visible.");
            if (prepared.Any(m => m.CrossMember) || mainMember != null || prepared.Any(m => HiddenInSourceChooser(m.Name)))
            {
                if (mainMember == null)
                    throw new InvalidDataException("TICK_PACK_MAIN_REQUIRED: provide the main image set for pack output.");
                // Output formatting and converter changes must not change a source pack's identity.
                string packId = SourcePackId(prepared);
                foreach (PreparedMember member in prepared)
                {
                    XDocument document = XDocument.Parse(member.Xml);
                    XElement header = document.Root.Element(Ns + "header");
                    XElement features = header.Element(Ns + "features");
                    if (!features.Value.Split(' ').Contains("packs")) features.Value += " packs";
                    // Preserve the source chooser's explicit visibility rule. Startup and egg roles
                    // still require caller metadata rather than inference from a name.
                    bool hidden = HiddenInSourceChooser(member.Name);
                    string role = member.Name == mainMember ? "main" : hidden ? "helper" : "form";
                    header.Add(E("pack", new XAttribute("id", packId), new XAttribute("member", member.Name),
                        new XAttribute("role", role), new XAttribute("hidden", hidden)));
                    member.Xml = document.ToString();
                }
            }
            // Review item 2 (r4): what this API writes is what the host accepts. Each member goes through the host's
            // validator, every format feature enabled, before anything is written, and one it refuses refuses the pack by
            // name, as the pack API (PackConversion) already refuses it.
            foreach (PreparedMember member in prepared)
            {
                // All maps are prepared before any output file exists. A provenance defect refuses only callers
                // requesting map output; the in-memory product API never reads Map when IncludeParityMaps is false.
                string parityMap = member.Map;
                if (string.IsNullOrEmpty(parityMap)) throw new InvalidDataException("TICK_MAP_MISSING: no parity map was prepared.");
                XmlData.RootNode validated;
                string invalid;
                if (!DesktopAICompanion.CompanionXmlValidator.TryParseWithFeatures(member.Xml, DesktopAICompanion.CompanionFormatFeatures.All, out validated, out invalid))
                    throw new InvalidDataException("TICK_OUTPUT_INVALID: image set '" + member.Name + "': the host's validator refuses the emitted document: " + invalid);
            }
            // Prepare every member before writing, so an unsupported input does not leave half a pack.
            //
            // F-A23 (phase F audit, 2026-12-01): the check above runs before member preparation, so two writers naming one
            // new output both passed it, and the second's CreateDirectory and WriteAllText replaced the first's members while
            // both reported success. Now the whole pack is written into a private sibling and renamed onto the output, which
            // fails when the output exists by then: one writer publishes, the other is refused TICK_OUTPUT_EXISTS and its
            // sibling is removed, so a refused writer changes nothing.
            //
            // The sibling's name is short and does not grow with the output's (Codex A's review of 1e80a225: the output's leaf
            // plus a 41-character suffix passed the 255-character name limit at a 215-character leaf, which 7e4d430d
            // accepted). It is created only if nothing is there, and only a sibling this call created is ever removed.
            string staging = Path.Combine(Path.GetDirectoryName(outDir), PackStagePrefix + Guid.NewGuid().ToString("N").Substring(0, 16));
            SafeEntry(staging);
            if (Directory.Exists(staging) || File.Exists(staging))
                throw new IOException("Tick output staging name " + staging + " is already taken; run the conversion again.");
            bool staged = false;
            var paths = new List<string>();
            try
            {
                Directory.CreateDirectory(staging);
                staged = true;
                foreach (PreparedMember member in prepared)
                {
                    string directory = Path.Combine(staging, member.Name);
                    SafeEntry(directory);
                    Directory.CreateDirectory(directory);
                    string xml = Path.Combine(directory, "animations.xml"), map = Path.Combine(directory, "parity-map.json");
                    SafeEntry(xml);
                    SafeEntry(map);
                    File.WriteAllText(xml, member.Xml, new UTF8Encoding(false));
                    File.WriteAllText(map, member.Map, new UTF8Encoding(false));
                    paths.Add(Path.Combine(outDir, member.Name, "animations.xml"));
                }
                try { Directory.Move(staging, outDir); }
                catch (IOException) when (Directory.Exists(outDir) || File.Exists(outDir))
                {
                    throw new InvalidDataException("TICK_OUTPUT_EXISTS: another writer published this output first; choose a new output directory.");
                }
            }
            finally
            {
                if (staged && Directory.Exists(staging)) Directory.Delete(staging, true);
            }
            warnings = found.SelectMany(member => member.Warnings.Select(warning => "Image set '" + member.Name + "': " + warning))
                .Concat(found.SelectMany(member => member.Dropped.Select(item => "Image set '" + member.Name + "': " + PreparedMember.DroppedWarning(item))))
                .Concat(found.SelectMany(member => member.DroppedClips.Select(item => "Image set '" + member.Name + "': " + PreparedMember.DroppedClipWarning(item))))
                .ToList().AsReadOnly();
            return paths.AsReadOnly();
        }

        /// <summary>Every member prepared, or refused when <paramref name="captureRefusals"/> holds. <paramref
        /// name="recoverMissingNext"/> is the caller's decision-64 choice, passed to each member and kept nowhere else.</summary>
        internal static List<PreparedMember> PrepareMembers(string packRoot, bool captureRefusals, bool recoverMissingNext = false)
        {
            packRoot = Path.GetFullPath(packRoot ?? throw new ArgumentNullException("packRoot"));
            SafeEntry(packRoot);
            string images = Path.Combine(packRoot, "img");
            SafeEntry(images);
            if (!Directory.Exists(images)) throw new InvalidDataException("Tick pack needs an img directory.");
            string[] members = Directory.GetDirectories(images);
            Array.Sort(members, StringComparer.Ordinal);
            if (members.Length == 0) throw new InvalidDataException("Tick pack has no image-set members.");
            // Whether the members disagree on the schema the source looks engine behaviour names up in (RuntimeSchema).
            // A member that fails to parse is refused below and judged by nothing here.
            //
            // N-audit-1106-380: each member's configuration is parsed ONCE. This census needs the parsed configuration
            // only for its RuntimeSchema, and the build loop below needs the same object, so the census keeps what it
            // parsed and the build loop takes it from here. A member whose census parse (or schema read) threw is kept
            // out and parsed again below, which raises the same failure there, so the TICK_MEMBER_CONFIGURATION mapping
            // and the capture filter see exactly what they saw when every member was parsed twice. The cost is holding
            // the parsed members until each is built instead of one at a time. (Each parse also reads every document
            // twice, a bounded census pass and then the materialising pass in ShimejiParser.LoadXml: that is deliberate
            // and stays.)
            var runtimeSchemas = new HashSet<ShimejiSourceSchema>();
            var parsed = new Dictionary<string, ShimejiSourceConfig>(StringComparer.Ordinal);
            int parses = 0;
            foreach (string memberPath in members)
            {
                if (!ShimejiParser.HasSourceConfiguration(packRoot, Path.GetFileName(memberPath))) continue;
                try
                {
                    SafeEntry(memberPath);
                    parses++;
                    ShimejiSourceConfig census = ShimejiParser.ParseSourcePack(packRoot, Path.GetFileName(memberPath));
                    runtimeSchemas.Add(RuntimeSchema(census));
                    parsed[memberPath] = census;
                }
                catch (Exception failure) when (failure is InvalidDataException || failure is IOException
                    || failure is UnauthorizedAccessException || failure is System.Xml.XmlException
                    || failure is ArgumentException || failure is ExternalException) { }
            }
            bool mixedRuntime = runtimeSchemas.Count > 1;
            var prepared = new List<PreparedMember>();
            foreach (string memberPath in members)
            {
                string member = Path.GetFileName(memberPath);
                // Decision 69, a source-compatible mapping: the source drops an image set whose configuration it cannot
                // find and loads the rest (Main.java:289-294, :478-484), so such a set is skipped, with a warning.
                if (!ShimejiParser.HasSourceConfiguration(packRoot, member))
                {
                    prepared.Add(new PreparedMember { Name = member, Skipped = true, Warnings = new List<string> {
                        "TICK_MEMBER_SKIPPED: no configuration of its own where the source looks (conf/<set>/, img/<set>/conf/) and no "
                        + "shared conf/ default, so the source does not load this image set; it is skipped, and a Breed or "
                        + "Transform naming it finds no member. Checked " + ConfigurationLocations(packRoot, member) } });
                    continue;
                }
                try
                {
                    SafeEntry(memberPath);
                    ShimejiSourceConfig source;
                    if (parsed.TryGetValue(memberPath, out source)) parsed.Remove(memberPath);
                    else
                    {
                        parses++;
                        try { source = ShimejiParser.ParseSourcePack(packRoot, member); }
                        catch (Exception missing) when (missing is FileNotFoundException || missing is DirectoryNotFoundException)
                        {
                            throw new InvalidDataException("TICK_MEMBER_CONFIGURATION: image set '" + member
                                + "' could not load its configuration. Checked " + ConfigurationLocations(packRoot, member)
                                + ". " + missing.Message, missing);
                        }
                    }
                    prepared.Add(new MemberBuilder(packRoot, member, source, mixedRuntime) { RecoverMissingNext = recoverMissingNext }.Build());
                }
                catch (Exception failure) when (failure is InvalidDataException || failure is IOException
                    || failure is UnauthorizedAccessException || failure is System.Xml.XmlException
                    || failure is ArgumentException || failure is ExternalException)
                {
                    if (!captureRefusals) throw;
                    // N-shimeji-1106-08: the refusal as it was raised, with no "<member>: " prefix. Its one caller, the pack
                    // API, files it under the member's report and prefixes its pack error with "Image set '<member>': ", so
                    // the prefix added here made the line name the member twice before the diagnostic (which, like
                    // TICK_NEXT_MISSING, may name it again, as it must for ConvertPack's throwing path).
                    prepared.Add(new PreparedMember { Name = member, Error = failure.Message });
                }
            }
            LastPrepareParseCount = parses;
            return prepared;
        }

        /// <summary>How many configuration parses the last <see cref="PrepareMembers"/> that returned made: one per
        /// member with a configuration, plus one for each whose census parse failed. Exposed for the tick self-test,
        /// which is the only way to see from outside that the census parse is reused (N-audit-1106-380).</summary>
        internal static int LastPrepareParseCount;

        private static string ConfigurationLocations(string packRoot, string member)
        {
            return "'" + Path.Combine(packRoot, "conf", member) + "', '" + Path.Combine(packRoot, "img", member, "conf")
                + "', and shared '" + Path.Combine(packRoot, "conf") + "'";
        }

        internal static string SourcePackId(IEnumerable<PreparedMember> members)
        {
            PreparedMember[] prepared = members.ToArray();
            if (prepared.Length == 0 || prepared.Any(m => m.Error != null || m.SourceIdentity == null))
                throw new InvalidDataException("TICK_PACK_ID_UNAVAILABLE: source preparation is incomplete.");
            return "shimeji-" + Hash(Encoding.UTF8.GetBytes("shimeji-source-pack/1\n"
                + string.Join("\n", prepared.Select(m => m.Name + "\n" + m.SourceIdentity)))).Substring(0, 24);
        }

        /// <summary>
        /// The schema the source looks its engine behaviours up in. <c>Configuration.schema</c> is ONE field that every
        /// <c>load</c> reassigns (Configuration.java:62), and Main loads the action document, then the behaviour
        /// document, then an information document when there is one (Main.java:371, 418, 437). UserBehavior and
        /// Configuration read it at run time for the behaviour a ground loss, a drag and a release enter
        /// (<c>schema.getString("Fall")</c>, UserBehavior.java:164, 192, 272, 303; Configuration.java:245, 282), so a
        /// member whose last document is Japanese enters 落下する, ドラッグされる and 投げられる there.
        /// </summary>
        internal static ShimejiSourceSchema RuntimeSchema(ShimejiSourceConfig source)
        {
            if (source.Information != null) return source.Information.Schema;
            return source.Behaviors != null ? source.Behaviors.Schema : ShimejiSourceSchema.Base;
        }

        /// <summary>The behaviours the host enters by name on its own events, which are always these English names
        /// (TickRuntime's BuildBehaviourByName(type, "Fall"), TickReachability.EngineBehaviours).</summary>
        private static readonly string[] EngineBehaviourKeys = { "Fall", "Dragged", "Thrown" };

        /// <summary>The validator's limit on the sheet's tile count along each axis ("Sprite tile counts must be between 1
        /// and 256", CompanionXmlValidator), which it states inline rather than as a constant.</summary>
        internal const int MaxTilesPerAxis = 256;

        /// <summary>
        /// Decision 70: the host decodes a clip only up to <c>AudioOutput.MaximumClipDecodedSamples</c>, 60 s at its mixer
        /// format (44.1 kHz stereo float, <c>AudioOutput.MixFormat</c>); a longer clip validates and then stays silent.
        /// src/dotNet/AudioOutput.cs is compiled neither here nor in Pet Studio, so these are the host's figures restated,
        /// and the engine's build fails when AudioOutput.cs or this file stops reading them (ShimejiConvert.Engine.csproj,
        /// target AssertClipDecodeCap): bound, not copied.
        /// </summary>
        internal const int MaximumClipDecodedSamples = 60 * 44100 * 2;
        internal const int MixerSampleRate = 44100;
        internal const int MixerChannels = 2;

        /// <summary>The behaviour-naming parameters the host classes read (Interact and the scan classes' Behavior and
        /// TargetBehavior, the Breed family's BornBehavior, Transform's TransformBehavior).</summary>
        private static readonly string[] BehaviourParameters = { "Behavior", "TargetBehavior", "BornBehavior", "TransformBehavior" };

        internal static bool HiddenInSourceChooser(string name)
        {
            return name.StartsWith(".", StringComparison.Ordinal)
                || string.Equals(name, "unused", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The source Variable constant kind, before the Mute string cast: exact booleans, otherwise
        /// Java Double.parseDouble after String.trim (only U+0000 through U+0020), otherwise a String. This lexical
        /// test intentionally accepts overflow, underflow, NaN and Infinity, and never uses the host's .NET Trim.</summary>
        internal static string SourceSoundKind(string value)
        {
            if (value == "true" || value == "false") return "boolean";
            int start = 0, end = value.Length;
            while (start < end && value[start] <= 0x20) start++;
            while (end > start && value[end - 1] <= 0x20) end--;
            string trimmed = value.Substring(start, end - start);
            return JavaDoubleConstant.IsMatch(trimmed) ? "number" : "string";
        }

        private const string JavaDecimalMagnitude = @"(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?";
        private const string JavaHexMagnitude = @"0[xX](?:[0-9a-fA-F]+(?:\.[0-9a-fA-F]*)?|\.[0-9a-fA-F]+)[pP][+-]?[0-9]+";

        private static readonly Regex JavaDoubleConstant = new Regex(
            @"\A[+-]?(?:NaN|Infinity|(?:" + JavaDecimalMagnitude + "|" + JavaHexMagnitude + @")[fFdD]?)\z",
            RegexOptions.CultureInvariant);

        // Detect both Java trim and the older hosts' Unicode whitespace trim. Only the header needs this wider
        // recognition: an NBSP-padded hex spelling is still emitted verbatim and interpreted as text by the host.
        private static readonly Regex PreservedHexLiteral = new Regex(
            @"\A[\s\x00-\x20]*[+-]?" + JavaHexMagnitude + @"[fFdD]?[\s\x00-\x20]*\z", RegexOptions.CultureInvariant);

        private static bool UsesHexLiteral(XElement element)
        {
            return (element.Name == Ns + "param" || element.Name == Ns + "bind")
                && (string)element.Attribute("cache") == "none"
                && PreservedHexLiteral.IsMatch((string)element.Attribute("value"));
        }

        internal sealed class PreparedMember
        {
            public string Name, Xml, SourceIdentity, Error;
            private string _map;
            internal Func<string> MapFactory;
            /// <summary>Parity-only metadata is materialized on demand, after the product XML is complete. The public
            /// pack API does not read this property unless the caller selected IncludeParityMaps.</summary>
            public string Map
            {
                get
                {
                    if (MapFactory != null)
                    {
                        string generated = MapFactory();
                        _map = generated;
                        MapFactory = null;
                    }
                    return _map;
                }
                set { _map = value; MapFactory = null; }
            }
            public bool CrossMember;
            /// <summary>Decision 69: an img folder the source does not load, as it has no configuration anywhere the source
            /// looks; it carries only its warning, and no caller converts it.</summary>
            public bool Skipped;
            // Root names as the emitter actually writes them, including this member's schema mapping.
            public IReadOnlyDictionary<string, string> BehaviourNames = new Dictionary<string, string>(StringComparer.Ordinal);
            /// <summary>Notices for skipped image sets (decision 69), and for a prepared one each next entry naming no
            /// root behaviour that the source never selects and that was dropped (decision 117,
            /// TICK_NEXT_MISSING_UNSELECTABLE): source-compatible mappings, which lose nothing. Next-entry recovery
            /// records its losses in <see cref="Dropped"/> instead.</summary>
            public List<string> Warnings = new List<string>();
            /// <summary>PD-1: one item per next entry that recovery dropped (decision 64, policy:next-missing-dropped): the
            /// behaviour as its Name, the entry's name and source key in its Detail. Never merged: two entries that share
            /// a behaviour, a name or a text are two items. The pack API files each under the member's Residue.Dropped,
            /// with one pack warning (<see cref="DroppedWarning"/>).</summary>
            public List<ResidueItem> Dropped = new List<ResidueItem>();
            /// <summary>pf/sound-limits: one item per played clip that recovery dropped because the host cannot carry it
            /// (policy:sound-clip-dropped): "Sound '&lt;the pose's Sound&gt;'" as its Name, the reason in its Detail. The pack
            /// API files each under the member's Residue.Dropped with one pack warning (<see cref="DroppedClipWarning"/>).</summary>
            public List<ResidueItem> DroppedClips = new List<ResidueItem>();

            /// <summary>The pack warning for one dropped entry, without its image-set prefix.</summary>
            internal static string DroppedWarning(ResidueItem item)
            {
                return "Behaviour '" + item.Name + "': " + item.Detail;
            }

            /// <summary>The pack warning for one dropped clip, without its image-set prefix.</summary>
            internal static string DroppedClipWarning(ResidueItem item)
            {
                return item.Name + ": " + item.Detail;
            }
        }
        private sealed class RootBehaviour
        {
            public ShimejiSourceElement Source;
            public string Condition;
            public int Id;
            // The source origins of Condition's direct calls (map/4), the enclosing Conditions' first.
            public ScriptOrigin Origins;
        }

        // CONTRACT v1.5 12.2 (map/4): one direct Math.random() call of an emitted expression, named by the source element,
        // the attribute as the source spells it, and its 1-based position among that attribute's direct calls.
        internal sealed class CallOrigin
        {
            public string RefKey, Attribute;
            public int Ordinal;
        }

        // The origins of an emitted expression's direct calls, in emitted order, annotated on the element that carries the
        // expression (a param, a bind, an edge). Like the Sound annotation it never enters animations.xml and is read only
        // while the parity map is written, so a defect in it refuses only a conversion that asks for maps (P1-G).
        internal sealed class ScriptOrigin
        {
            public readonly List<CallOrigin> Calls = new List<CallOrigin>();
            // Why the origins could not be established (the source text and the lowered body differ in their direct calls),
            // or null.
            public string Defect;

            // A merged selection condition: Combine writes "(first) && (second)", so the first's calls come first.
            public static ScriptOrigin Join(ScriptOrigin first, ScriptOrigin second)
            {
                if (first == null) return second;
                var joined = new ScriptOrigin { Defect = first.Defect ?? second.Defect };
                joined.Calls.AddRange(first.Calls);
                joined.Calls.AddRange(second.Calls);
                return joined;
            }
        }
        private sealed class Frame
        {
            public string Image, Path;
            public int X, Y, Width, Height;
        }
        private sealed class PairAnchor { public int X, Y; }
        /// <summary>A sheet page after the first (grimoire/06 section 3, feature 'pages').</summary>
        private sealed class SheetPage { public int TilesX, TilesY; public byte[] Png; }

        private sealed class MemberBuilder
        {
            // Match the host's per-activation limits before preparing any output files.
            private const int ActivationDepthLimit = 32, ActivationSizeLimit = 4096;
            private sealed class ActivationBounds { public int Count, Depth; }
            private readonly string _pack, _member;
            private readonly ShimejiSourceConfig _source;
            private readonly Dictionary<string, string> _selectionConstants = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly List<XElement> _nodes = new List<XElement>();
            private readonly Dictionary<string, ShimejiSourceElement> _actions = new Dictionary<string, ShimejiSourceElement>(StringComparer.Ordinal);
            // Each nested action element and its node name (its Name, or the name an anonymous one is given).
            private readonly Dictionary<ShimejiSourceElement, string> _nestedNames = new Dictionary<ShimejiSourceElement, string>();
            // Global action name -> the union of custom variables references and behaviours bind to it (ScopeFor).
            private readonly Dictionary<string, HashSet<string>> _boundCustom = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            // Unlike ordinary missing custom names, engine/context fall back to source global objects. They need
            // the intersection of ALL invocation bindings, including an invocation that supplies no custom names.
            private readonly Dictionary<string, HashSet<string>> _alwaysBoundCustom = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            // A localized animation guard can name a coordinate supplied by the action or by every caller.
            private readonly Dictionary<string, List<ShimejiSourceElement>> _coordinateCallers = new Dictionary<string, List<ShimejiSourceElement>>(StringComparer.Ordinal);
            private readonly HashSet<string> _coordinateConflicts = new HashSet<string>(StringComparer.Ordinal);
            private static readonly string[] Coordinates = { "TargetX", "TargetY", "FootX" };
            // The scope ScriptParameter parses in: the action whose variable map the attribute being lowered joins.
            private Func<string, bool> _scope;
            // The action whose map the parameter being lowered joins, for the NaN pass's reader (NaNReading).
            private ShimejiSourceElement _readerAction;
            // Every identifier a script of this member's two documents mentions (Carried).
            private readonly HashSet<string> _scriptNames = new HashSet<string>(StringComparer.Ordinal);

            /// <summary>A custom variable is carried when some script of this member names it. One that nothing reads is
            /// an inert variable in the source, which changes nothing; it stays refused as an attribute nothing reads, as
            /// every unread name has been, so a misspelt attribute is still caught rather than carried.</summary>
            private bool Carried(ShimejiSourceAttribute attribute)
            {
                return IsCustom(attribute) && _scriptNames.Contains(attribute.SourceName);
            }

            private IEnumerable<ShimejiSourceAttribute> ParameterAttributes(ShimejiSourceElement source)
            {
                foreach (ShimejiSourceAttribute attribute in source.Attributes)
                {
                    if (attribute.IsNamespaceDeclaration) continue;
                    if (attribute.SchemaKey == null && !Carried(attribute))
                    {
                        // ActionBase looks up Draggable. This other spelling is an ordinary action
                        // variable. Only the observed unread literal is eligible for recovery.
                        if (RecoverMissingNext && IsCustom(attribute) && attribute.SourceName == "Dragable"
                            && attribute.Cache == ShimejiSourceCache.Literal && attribute.RawValue == "false")
                        {
                            _warnings.Add("TICK_UNREAD_ATTRIBUTE_DROPPED: dropped unread Dragable=\"false\" at " + attribute.SourceKey);
                            continue;
                        }
                        Fail(source, "unrecognised source attribute '" + attribute.QualifiedName + "'");
                    }
                    yield return attribute;
                }
            }
            private readonly HashSet<string> _globalActions = new HashSet<string>(StringComparer.Ordinal);
            private readonly HashSet<string> _boundAffordances = new HashSet<string>(StringComparer.Ordinal);
            private readonly List<ShimejiSourceElement> _actionOrder = new List<ShimejiSourceElement>();
            private readonly Dictionary<string, RootBehaviour> _roots = new Dictionary<string, RootBehaviour>(StringComparer.Ordinal);
            private readonly List<string> _rootOrder = new List<string>();
            private readonly List<Frame> _frames = new List<Frame>();
            // The pixels of every frame in _frames, decoded so far (N-tick-decode-pixel-budget-01). Every frame takes a
            // cell of its own size on a page or the one sheet, so a member whose frames need more than the host's paged
            // budget is refused whatever comes next (TICK_SHEET_BUDGET, or the one sheet's 4096 px sides): AddFrame
            // refuses the frame that would cross it by its PNG header, before decoding it.
            private long _framePixels;
            // A paged member's frames by their tile (PagedComposite), null at an empty cell; null for a one-sheet member.
            private Frame[] _pagedFrames;
            private readonly Dictionary<string, int> _frameIds = new Dictionary<string, int>(StringComparer.Ordinal);
            private readonly Dictionary<string, PairAnchor> _pairAnchors = new Dictionary<string, PairAnchor>(StringComparer.Ordinal);
            private readonly Dictionary<string, string> _actionMap = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly Dictionary<string, string> _behaviourMap = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly Dictionary<string, string> _childMap = new Dictionary<string, string>(StringComparer.Ordinal);
            // CONTRACT v1.1 section 9 (decision 67): node id -> the source's name, for every behaviour or action node whose
            // emitted name is not it (an engine behaviour renamed for the host, an anonymous nested action named after its
            // place). A null value is a Name the source element does not have, "" an empty one; a node absent here kept
            // its source name. The parity trace writes these names; the runtime never reads them.
            private readonly Dictionary<string, string> _sourceNames = new Dictionary<string, string>(StringComparer.Ordinal);
            // N-shimeji-1106-13: a zero-duration source pose is omitted, but still consumes its source ordinal.
            // Keep provenance on the emitted object until the final variants are known: omitted all-zero animations
            // also shift variant indexes. Neither ordinal belongs in the product XML or changes its runtime.
            private sealed class PoseOrigin
            {
                public string RefKey;
                public int Index;
            }
            // One annotation per emitted definition, not per normalized value or action name. An annotation never
            // enters animations.xml; its location is assigned only while writing the parity map.
            private sealed class SoundOrigin
            {
                public string Value;
                public ShimejiSourceCache Cache;
            }
            // The origins of the body Script lowered last, taken at once by ScriptParameter or SelectionCondition.
            private ScriptOrigin _lastOrigins;
            private int _next = 2;
            // The feature tokens the validator demands for what this member USES (grimoire/06 sections 1 and 10).
            private bool _lifecycle, _social, _windows, _hotspots, _expressions, _variables, _statements;
            // Embedded audio assets by canonical Sound identity, in first-use order. Runtime clips additionally use
            // the pose's volume (TickClip): two volumes share these bytes but have independent playback state.
            // DecodedSeconds: set, under recovery only, when the clip decodes past the host's cap (Clip), so the member's
            // build drops it (CarriedClips) instead of the pose refusing the member. Only the metadata is held until
            // the complete set of sounds to embed passes the host limits.
            private sealed class SoundClip
            {
                public string Id, SourceName, Path, DecodedSeconds;
                public long Length;
                public DesktopAICompanion.WavFormat.WaveLayout Layout;
                public bool Used;
            }
            private readonly Dictionary<string, SoundClip> _clips = new Dictionary<string, SoundClip>(StringComparer.Ordinal);
            private readonly List<SoundClip> _clipOrder = new List<SoundClip>();
            // Source identity predates asset deduplication: only paths of played source spellings enter its manifest.
            // A composite-only alias must not acquire Used merely because another spelling shares its bytes.
            private sealed class SoundSource { public string Name, PackPath; public SoundClip Clip; public bool Used; }
            private readonly Dictionary<string, SoundSource> _soundSources = new Dictionary<string, SoundSource>(StringComparer.Ordinal);
            private sealed class MuteSound { public ShimejiSourceAttribute Attribute; public ShimejiSourceElement Owner; public string Prefix; }
            private readonly List<MuteSound> _muteSounds = new List<MuteSound>();
            // PD-1: the next entries recovery dropped, one item each (PreparedMember.Dropped).
            private readonly List<ResidueItem> _dropped = new List<ResidueItem>();
            // pf/sound-limits: the played clips recovery dropped, one item each (PreparedMember.DroppedClips).
            private readonly List<ResidueItem> _droppedClips = new List<ResidueItem>();
            // Decision 117: the next entries the source never selects, dropped under both settings (PreparedMember.Warnings).
            private readonly List<string> _warnings = new List<string>();
            // Decision 64: whether this call selected recovery of a next entry naming no root behaviour (EmitNextEntries).
            // The same choice drops a played clip the host cannot carry (pf/sound-limits, CarriedClips).
            internal bool RecoverMissingNext;
            // Header toggles, one per Toggleable behaviour name, in first-seen order.
            private readonly List<string> _toggles = new List<string>();
            // Source behaviour name -> the host's engine name, for a member whose RuntimeSchema is Japanese
            // (落下する is the Fall the source enters); empty for a base one, whose engine names are the host's already.
            private readonly Dictionary<string, string> _engineNames = new Dictionary<string, string>(StringComparer.Ordinal);
            // Some member of this pack looks engine names up in another schema than this one (see BehaviourValue).
            private readonly bool _mixedRuntime;

            public MemberBuilder(string pack, string member, ShimejiSourceConfig source, bool mixedRuntime = false)
            {
                _pack = pack; _member = member; _source = source; _mixedRuntime = mixedRuntime;
                foreach (string key in EngineBehaviourKeys)
                {
                    string sourceName = ShimejiParser.SchemaString(RuntimeSchema(source), key);
                    if (sourceName != key) _engineNames.Add(sourceName, key);
                }
            }

            /// <summary>The name a source behaviour has in the emitted document: its engine name when the source enters
            /// it on an engine event, else its own.</summary>
            private string BehaviourName(string sourceName)
            {
                string engine;
                return _engineNames.TryGetValue(sourceName, out engine) ? engine : sourceName;
            }

            /// <summary>
            /// A behaviour-naming parameter's value as the host must read it. A literal naming one of this member's own
            /// behaviours gets that behaviour's emitted name; the target of BornBehavior and TransformBehavior is the
            /// born or transformed member (or this one), so the mapping holds only while every member of the pack
            /// looks engine names up in the same schema, and a literal engine name in a pack that mixes them refuses.
            /// TargetBehavior names a behaviour of the PARTNER, which can be any companion, so an engine name there
            /// refuses in every member; so does a scripted value in a renaming member, which could evaluate to a renamed
            /// name.
            /// </summary>
            private string BehaviourValue(ShimejiSourceAttribute attribute, ShimejiSourceElement owner)
            {
                bool engineName = EngineBehaviourKeys.Any(key => key == attribute.RawValue
                    || ShimejiParser.SchemaString(ShimejiSourceSchema.Japanese, key) == attribute.RawValue);
                // Review F-107-A: in EVERY member, not only a renaming one. A partner converted from a Japanese-runtime
                // source is known to the host by "Fall" and to the source by its own spelling, and a base one the other
                // way round, so a literal engine name in either spelling holds for some partners only.
                if (attribute.Name == "TargetBehavior" && engineName && attribute.Cache == ShimejiSourceCache.Literal)
                    Fail(owner, "TICK_ENGINE_NAME_PARTNER " + attribute.QualifiedName + ": '" + attribute.RawValue
                        + "' names a partner's engine behaviour, whose name depends on the partner's schema");
                if (_mixedRuntime && engineName && attribute.Cache == ShimejiSourceCache.Literal)
                    Fail(owner, "TICK_ENGINE_NAME_MIXED " + attribute.QualifiedName + ": the pack's members look engine behaviour names up in different schemas, so '"
                        + attribute.RawValue + "' cannot be mapped for its target");
                if (_engineNames.Count == 0) return attribute.RawValue;
                if (attribute.Cache != ShimejiSourceCache.Literal)
                    Fail(owner, "TICK_ENGINE_NAME_SCRIPTED " + attribute.QualifiedName
                        + ": this member's engine behaviours are renamed for the host, and a scripted behaviour name cannot follow them");
                return BehaviourName(attribute.RawValue);
            }

            public PreparedMember Build()
            {
                if (_source.Information != null) CheckInformation(_source.Information);
                if (_source.Actions == null || _source.Behaviors == null) throw new InvalidDataException("Tick pack needs both action and behaviour documents.");
                // A Japanese action document's enumerated VALUES are Japanese too: ActionType and BorderValue map them
                // through the document's own schema, exactly as the source compares them (see SchemaValue).
                CheckRoot(_source.Actions.Root);
                CheckRoot(_source.Behaviors.Root);
                // Configuration.load collects the direct Constant children first. Main loads actions before behaviors;
                // a later occurrence replaces the raw String in the selection map, regardless of its XML position.
                foreach (ShimejiSourceElement constant in _source.Actions.Root.Children.Concat(_source.Behaviors.Root.Children)
                    .Where(element => element.Kind == ShimejiSourceKind.Constant))
                {
                    string name = Required(constant, "Name");
                    if (name == "mascot") continue; // Configuration.buildNextBehavior always replaces this entry.
                    if (!Identifier.IsMatch(name) || !DesktopAICompanion.SafeScript.CanInlineBinding(name))
                        Fail(constant, "TICK_SELECTION_CONSTANT_NAME: cannot represent the selection binding '" + name + "'");
                    ShimejiSourceAttribute value = constant.Attribute("Value");
                    _selectionConstants[name] = value == null ? null : value.RawValue;
                }
                foreach (ShimejiSourceElement list in _source.Actions.Root.Children)
                {
                    if (list.Kind == ShimejiSourceKind.Constant) continue;
                    if (list.Kind != ShimejiSourceKind.ActionList) Fail(list, "only ActionList is supported at the action document root");
                    Check(list);
                    foreach (ShimejiSourceElement action in list.Children)
                    {
                        if (action.Kind != ShimejiSourceKind.Action) Fail(action, "expected a source Action");
                        string name = Required(action, "Name");
                        if (_actions.ContainsKey(name)) Fail(action, "duplicate action '" + name + "'");
                        _actions.Add(name, action);
                        _globalActions.Add(name);
                        _actionOrder.Add(action);
                    }
                }
                foreach (ShimejiSourceElement list in _source.Behaviors.Root.Children)
                {
                    if (list.Kind == ShimejiSourceKind.Constant) continue;
                    if (list.Kind != ShimejiSourceKind.BehaviorList) Fail(list, "only BehaviorList is supported at the behaviour document root");
                    Check(list);
                    CollectRoots(list, null);
                }
                if (_roots.Count == 0 || _actions.Count == 0) throw new InvalidDataException("Tick member has no actions or root behaviours: " + _member);
                // Under a Japanese RuntimeSchema an English "Fall" is an ordinary behaviour the source never enters on
                // an event, and the host would; the Japanese one takes that name here, so the two cannot both exist.
                foreach (string key in EngineBehaviourKeys)
                    if (_engineNames.ContainsValue(key) && _roots.ContainsKey(key))
                        Fail(_roots[key].Source, "TICK_ENGINE_NAME_COLLISION: '" + key + "' is an ordinary behaviour under this member's Japanese schema, and the host enters a behaviour of that name on its own events");
                // The names the member's scripts mention (Carried), then the union and intersection of custom names
                // supplied by every global-action invocation. Include zero-frequency and conditional entries: a
                // named entry can still run, and a condition is not proof that an unbound path is unreachable.
                foreach (ShimejiSourceDocument scripted in new[] { _source.Actions, _source.Behaviors })
                    foreach (ShimejiSourceElement element in scripted.Root.DescendantsAndSelf())
                        foreach (ShimejiSourceAttribute attribute in element.Attributes)
                            if (attribute.Cache != ShimejiSourceCache.Literal)
                            {
                                foreach (Match token in ScriptToken.Matches(attribute.Expression)) _scriptNames.Add(token.Value);
                                NoteCoordinateConflicts(attribute.Expression);
                            }
                foreach (ShimejiSourceElement element in _source.Actions.Root.DescendantsAndSelf())
                    if (element.Kind == ShimejiSourceKind.ActionReference) NoteBindings(LiteralRaw(element, "Name"), element);
                foreach (ShimejiSourceElement element in _source.Behaviors.Root.DescendantsAndSelf())
                    if (element.Kind == ShimejiSourceKind.Behavior || element.Kind == ShimejiSourceKind.BehaviorReference)
                        NoteBindings(LiteralRaw(element, "Action") ?? LiteralRaw(element, "Name"), element);
                // Source image pairs are loaded eagerly, including from unused actions. Their cache
                // excludes the authored anchor, so later poses with the same pair use the first one.
                foreach (ShimejiSourceElement action in _actionOrder) IndexPairAnchors(action);
                foreach (ShimejiSourceElement action in _actionOrder) EmitAction(action, false);
                ValidateActivations();
                foreach (string name in _rootOrder) _roots[name].Id = _next++;
                foreach (string name in _rootOrder)
                {
                    RootBehaviour root = _roots[name];
                    EmitBehaviour(root.Source, root.Condition, root.Id);
                }
                ValidateMuteSounds();
                XElement route = Node(1, "route", E("route"));
                foreach (string name in _rootOrder)
                {
                    RootBehaviour root = _roots[name];
                    route.Element(Ns + "sequence").Add(Edge(root.Id, Int(root.Source, "Frequency", null), root.Condition, root.Origins));
                }
                _nodes.Insert(0, route);
                int anchorX, anchorY, tilesX, tilesY;
                List<SheetPage> pages;
                byte[] png = Composite(out anchorX, out anchorY, out tilesX, out tilesY, out pages);
                // Token order is fixed so a member that uses none of the newer extensions keeps its exact earlier bytes.
                string features = "tick actions behaviours" + (_lifecycle ? " lifecycle" : "") + (_social ? " social" : "")
                    + (_windows ? " windows" : "") + (_hotspots ? " hotspots" : "");
                if (_expressions || _nodes.SelectMany(n => n.Descendants()).Any(n => n.Attribute("when") != null)) features += " expressions";
                if (_variables) features += " variables";
                if (_statements) features += " statements";
                List<SoundClip> clips = _clipOrder.Where(c => c.Used).ToList();
                // pf/sound-limits: under recovery a played clip the host cannot carry is dropped, never emitted, before
                // anything reads the clip list (the 'wav' token, the sounds, the limits below); by default it refuses.
                if (RecoverMissingNext) clips = CarriedClips(clips);
                CheckAudioLimits(clips);
                // grimoire/06 sections 1 and 3: every clip is a WAV (Clip refuses anything else), so 'wav' is declared.
                if (clips.Count > 0) features += " wav";
                // grimoire/06 section 3: a member no single grid holds keeps its frames on pages, declared by 'pages'.
                if (pages != null) features += " pages";
                if (_nodes.SelectMany(n => n.Descendants()).Any(UsesHexLiteral))
                    features += " " + DesktopAICompanion.CompanionFormatFeatures.HexLiterals;
                // Display names have a shorter host limit than exact pack member keys.
                int displayLength = Math.Min(_member.Length, 128);
                if (displayLength < _member.Length && char.IsHighSurrogate(_member[displayLength - 1])) displayLength--;
                string displayName = _member.Substring(0, displayLength);
                var header = E("header", E("author", "ShimejiConvert"), E("title", _member), E("petname", displayName),
                    E("version", "1"), E("info", "Tick conversion; unsupported constructs are refused."), E("application", 1),
                    E("icon", Convert.ToBase64String(IconBuilder.BuildIco(null))), E("features", features), E("clock", "tick"));
                // grimoire/06 section 2: one switch per Toggleable name, labelled with it. No default is written:
                // every Toggleable behaviour starts enabled in the source, which is the format's absent default.
                if (_toggles.Count > 0)
                    header.Add(E("toggles", _toggles.Select(t => E("toggle", new XAttribute("id", t), new XAttribute("label", t)))));
                var document = new XDocument(new XDeclaration("1.0", "utf-8", null), E("animations", header,
                    E("image", E("tilesx", tilesX), E("tilesy", tilesY), E("png", Convert.ToBase64String(png)),
                        E("transparency", "Alpha"), E("anchorx", anchorX), E("anchory", anchorY),
                        pages == null ? null : E("pages", pages.Select(p => E("page", E("tilesx", p.TilesX), E("tilesy", p.TilesY),
                            E("png", Convert.ToBase64String(p.Png)))))),
                    E("spawns", E("spawn", new XAttribute("id", 0), new XAttribute("probability", 1),
                        E("x", "0"), E("y", "0"), E("next", new XAttribute("probability", 1), 1))),
                    E("animations", _nodes), E("childs"),
                    // One named asset per canonical Sound identity a pose plays, its bytes unchanged (the WAV lane's rule: id,
                    // format, probability 0, no loop, no animationid).
                    clips.Count == 0 ? null : E("sounds", clips.Select(c => E("sound", new XAttribute("id", c.Id),
                        new XAttribute("format", "wav"), E("probability", 0), E("base64", EmbedClip(c)))))));
                var frameMap = new List<object>();
                Frame[] mapped = _pagedFrames ?? _frames.ToArray();
                for (int i = 0; i < mapped.Length; i++)
                {
                    Frame frame = mapped[i];
                    if (frame == null) continue;
                    frameMap.Add(new { frame = i, image = frame.Image, anchor = new[] { frame.X, frame.Y }, size = new[] { frame.Width, frame.Height } });
                }
                var poseMap = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (XElement node in _nodes)
                {
                    XElement action = node.Element(Ns + "act");
                    XElement variants = action == null ? null : action.Element(Ns + "variants");
                    if (variants == null) continue;
                    int variantIndex = 0;
                    foreach (XElement variant in variants.Elements(Ns + "variant"))
                    {
                        int poseIndex = 0;
                        foreach (XElement pose in variant.Elements(Ns + "pose"))
                        {
                            PoseOrigin origin = pose.Annotation<PoseOrigin>();
                            // A permanently false synthetic variant used for an action ending at once has no source
                            // pose. It can never be applied and supplies no source-pose evidence (decision 68).
                            if (origin != null)
                                poseMap.Add((string)node.Attribute("id") + ":" + variantIndex.ToString(Invariant) + ":" + poseIndex.ToString(Invariant),
                                    new { refKey = origin.RefKey, index = origin.Index });
                            poseIndex++;
                        }
                        variantIndex++;
                    }
                }
                string xml = document.ToString();
                int largestImage = pages == null || pages.Count == 0 ? png.Length : Math.Max(png.Length, pages.Max(p => p.Png.Length));
                int xmlBytes = Encoding.UTF8.GetByteCount(xml);
                if (largestImage > DesktopAICompanion.CompanionXmlValidator.MaximumImageBytes
                    || xmlBytes > DesktopAICompanion.CompanionXmlValidator.MaximumXmlBytes)
                    throw new InvalidDataException("Tick member exceeds the host's image or XML byte limit: " + _member
                        + " (largest image " + largestImage + " of " + DesktopAICompanion.CompanionXmlValidator.MaximumImageBytes
                        + " bytes, XML " + xmlBytes + " of " + DesktopAICompanion.CompanionXmlValidator.MaximumXmlBytes + " bytes)");
                bool crossMember = _nodes.SelectMany(n => n.Descendants()).Any(n =>
                    (n.Name == Ns + "param" || n.Name == Ns + "bind") &&
                    IsMemberParameter((string)n.Attribute("name")));
                return new PreparedMember { Name = _member, Xml = xml,
                    MapFactory = () => JsonSerializer.Serialize(new { schema = "shimeji-parity-map/4", imageSet = _member,
                        frames = frameMap, actions = _actionMap, children = _childMap, behaviours = _behaviourMap,
                        sourceNames = _sourceNames, poses = poseMap, soundParameters = SoundParameters(), scriptDrawSites = ScriptDrawSites() },
                        new JsonSerializerOptions { WriteIndented = true }) + "\n",
                    CrossMember = crossMember, Dropped = _dropped, DroppedClips = _droppedClips,
                    Warnings = _warnings, SourceIdentity = SourceIdentity(), BehaviourNames = _rootOrder.ToDictionary(name => name, BehaviourName, StringComparer.Ordinal) };
            }

            private List<object> SoundParameters()
            {
                var rows = new List<object>();
                foreach (XElement node in _nodes)
                {
                    int id = (int)node.Attribute("id");
                    string key = Key(id), source;
                    XElement action = node.Element(Ns + "act");
                    if (action != null)
                    {
                        foreach (XElement parameter in SoundDefinitions(action, "param"))
                        {
                            if (!_actionMap.TryGetValue(key, out source)) throw SoundProvenance("action source is missing at " + key);
                            AddSoundParameter(rows, "action", id, null, parameter, source);
                        }
                        XElement children = action.Element(Ns + "children");
                        if (children != null)
                        {
                            int index = 0;
                            foreach (XElement child in children.Elements(Ns + "child"))
                            {
                                foreach (XElement binding in SoundDefinitions(child, "bind"))
                                {
                                    if (!_childMap.TryGetValue(key + ":" + index.ToString(Invariant), out source))
                                        throw SoundProvenance("child source is missing at " + key + ":" + index.ToString(Invariant));
                                    AddSoundParameter(rows, "child", id, index, binding, source);
                                }
                                index++;
                            }
                        }
                    }
                    XElement behaviour = node.Element(Ns + "behaviour");
                    if (behaviour != null)
                        foreach (XElement binding in SoundDefinitions(behaviour, "bind"))
                        {
                            if (!_behaviourMap.TryGetValue(key, out source)) throw SoundProvenance("behaviour source is missing at " + key);
                            AddSoundParameter(rows, "behaviour", id, null, binding, source);
                        }
                }
                return rows;
            }

            private static IEnumerable<XElement> SoundDefinitions(XElement parent, string tag)
            {
                return parent.Elements(Ns + tag).Where(parameter => (string)parameter.Attribute("name") == "Sound");
            }

            private void AddSoundParameter(List<object> rows, string kind, int nodeId, int? childIndex,
                XElement parameter, string sourceRefKey)
            {
                SoundOrigin origin = parameter.Annotation<SoundOrigin>();
                string value = (string)parameter.Attribute("value"), cache = (string)parameter.Attribute("cache");
                if (origin == null || value == null || cache == null)
                    throw SoundProvenance("Sound definition lacks its source, value or cache at " + kind + " " + Key(nodeId));
                bool literal = origin.Cache == ShimejiSourceCache.Literal;
                string expectedCache = literal ? "none" : origin.Cache == ShimejiSourceCache.Action ? "action" : "frame";
                if (cache != expectedCache || sourceRefKey == null || !sourceRefKey.StartsWith(_member + "|", StringComparison.Ordinal))
                    throw SoundProvenance("Sound definition disagrees with its source at " + kind + " " + Key(nodeId));
                var row = new Dictionary<string, object>(StringComparer.Ordinal) { { "kind", kind }, { "nodeId", nodeId } };
                if (childIndex.HasValue) row.Add("childIndex", childIndex.Value);
                row.Add("sourceRefKey", sourceRefKey);
                row.Add("emittedValue", value);
                row.Add("emittedCache", cache);
                row.Add("mode", literal ? "literal" : "evaluated");
                if (literal)
                {
                    row.Add("sourceValue", origin.Value);
                    row.Add("sourceKind", SourceSoundKind(origin.Value));
                }
                rows.Add(row);
            }

            private static InvalidDataException SoundProvenance(string reason)
            {
                return new InvalidDataException("TICK_MAP_SOUND_PROVENANCE: " + reason);
            }

            /// <summary>
            /// CONTRACT v1.5 12.2, map/4's scriptDrawSites: one row per emitted expression the host compiles to a program
            /// with at least one direct call, keyed by the slot the host finds that program at (action, child, behaviour,
            /// guard, variant or edge, with compiled positions), holding the emitted text and cache and, per direct call,
            /// its ordinal, the UTF-16 offset of its Math token in the emitted text (the host parser's RandomSites, read
            /// here with that same parser) and its source origin. The emitted XML is walked as TickType.Compile walks it: an
            /// action's params, guard, variants and its children's binds, a behaviour's binds, and every node's edges, the
            /// route's included. A literal or an empty expression compiles to no program and has no row; an empty list is a
            /// member with no program that draws.
            /// </summary>
            private List<object> ScriptDrawSites()
            {
                var rows = new List<object>();
                foreach (XElement node in _nodes)
                {
                    string id = (string)node.Attribute("id");
                    XElement action = node.Element(Ns + "act");
                    if (action != null)
                    {
                        foreach (XElement parameter in action.Elements(Ns + "param"))
                            AddScriptSite(rows, "action:" + id + ":" + (string)parameter.Attribute("name"), parameter, "value", true);
                        // A converted guard or variant reads a parameter (a guard's when names Condition, a variant's when names
                        // AnimationCondition<n>) and carries no direct call, so neither ever has an origin: ScriptSiteRow refuses
                        // one that would draw, which asserts that (the host still reads guard and variant rows of a hand-built map).
                        XElement guard = action.Element(Ns + "guard");
                        if (guard != null)
                            foreach (string attribute in new[] { "when", "duration", "draggable" })
                                AddScriptSite(rows, "guard:" + id + ":" + attribute, guard, attribute, false);
                        XElement variants = action.Element(Ns + "variants");
                        if (variants != null)
                        {
                            int index = 0;
                            foreach (XElement variant in variants.Elements(Ns + "variant"))
                                AddScriptSite(rows, "variant:" + id + ":" + (index++).ToString(Invariant), variant, "when", false);
                        }
                        XElement children = action.Element(Ns + "children");
                        if (children != null)
                        {
                            int index = 0;
                            foreach (XElement child in children.Elements(Ns + "child"))
                            {
                                foreach (XElement binding in child.Elements(Ns + "bind"))
                                    AddScriptSite(rows, "child:" + id + ":" + index.ToString(Invariant) + ":" + (string)binding.Attribute("name"), binding, "value", true);
                                index++;
                            }
                        }
                    }
                    XElement behaviour = node.Element(Ns + "behaviour");
                    if (behaviour != null)
                        foreach (XElement binding in behaviour.Elements(Ns + "bind"))
                            AddScriptSite(rows, "behaviour:" + id + ":" + (string)binding.Attribute("name"), binding, "value", true);
                    XElement sequence = node.Element(Ns + "sequence");
                    if (sequence != null)
                    {
                        int index = 0;
                        foreach (XElement edge in sequence.Elements(Ns + "next"))
                            AddScriptSite(rows, "edge:" + id + ":" + (index++).ToString(Invariant), edge, "when", false);
                    }
                }
                return rows;
            }

            /// <summary>One expression's row (<see cref="ScriptSiteRow"/>), when it draws. A parameter or binding is a
            /// program only with a cache; a guard, variant or edge expression always is, and its cache is none.</summary>
            private void AddScriptSite(List<object> rows, string slot, XElement element, string attribute, bool parameter)
            {
                string text = (string)element.Attribute(attribute);
                string cache = parameter ? (string)element.Attribute("cache") : "none";
                if (string.IsNullOrEmpty(text) || (parameter && cache == "none")) return;
                Dictionary<string, object> row = ScriptSiteRow(_member, slot, text, cache, element.Annotation<ScriptOrigin>());
                if (row != null) rows.Add(row);
            }

            /// <param name="origins">The source origins of <paramref name="condition"/>'s direct calls (map/4): each enclosing
            /// Condition's, outermost first, as Combine writes them.</param>
            private void CollectRoots(ShimejiSourceElement parent, string condition, ScriptOrigin origins = null)
            {
                foreach (ShimejiSourceElement node in parent.Children)
                {
                    if (node.Kind == ShimejiSourceKind.Condition)
                    {
                        Check(node, "Condition");
                        ScriptOrigin own;
                        string selected = SelectionCondition(node, out own);
                        CollectRoots(node, CheckedCombine(condition, selected, node), ScriptOrigin.Join(origins, own));
                    }
                    else if (node.Kind == ShimejiSourceKind.Behavior)
                    {
                        string name = Required(node, "Name");
                        if (!_roots.ContainsKey(name)) _rootOrder.Add(name);
                        ScriptOrigin own;
                        string selected = SelectionCondition(node, out own);
                        _roots[name] = new RootBehaviour { Source = node, Condition = CheckedCombine(condition, selected, node), Origins = ScriptOrigin.Join(origins, own) };
                    }
                    // Configuration.loadBehaviors takes only Condition and Behaviour children (Configuration.java:104-121):
                    // any other child of the root list, or of a Condition in it, is never read, so it is skipped.
                }
            }

            /// <summary>The key whose <c>schema.getString</c> in the action document's schema equals <paramref name="raw"/>,
            /// ordinally, among the keys the source compares that attribute with; null when none does. This is the
            /// source's own test (<c>type.equals(schema.getString("Stay"))</c>, ActionBuilder.java:101-138, and
            /// <c>schema.getString("Floor").equals(borderType)</c>, BorderedAction.java:44-49), with the schema the
            /// action was built under: ActionBuilder takes the configuration's schema while its document loads, which is
            /// the action document's (Configuration.java:62). So a Japanese document's 静止 is Stay, and its English
            /// "Stay" is no type at all. OffsetType (Origin) and a Characteristics piece (Breed, Scan) are compared the
            /// same way, but the Japanese schema has no override for those keys (ShimejiParser's facts), so their values
            /// read the same in both vocabularies and pass through unmapped.</summary>
            private string SchemaValue(string raw, params string[] keys)
            {
                foreach (string key in keys)
                    if (string.Equals(ShimejiParser.SchemaString(_source.Actions.Schema, key), raw, StringComparison.Ordinal)) return key;
                return null;
            }

            private string ActionType(ShimejiSourceElement source)
            {
                string raw = Required(source, "Type");
                if (_source.Actions.Schema == ShimejiSourceSchema.Base)
                {
                    if (!Types.Contains(raw)) Fail(source, "unsupported action type '" + raw + "'");
                    return raw;
                }
                string type = SchemaValue(raw, "Embedded", "Move", "Stay", "Animate", "Sequence", "Select");
                if (type == null)
                    Fail(source, "TICK_SCHEMA_VALUE_UNMAPPED Type: '" + raw + "' is none of the action types in this document's Japanese schema");
                return type;
            }

            /// <summary>A literal BorderType as the host reads it: Floor, Wall, Ceiling or empty. A base document's value is
            /// checked as before; a Japanese one is mapped (地面 is Floor), and one that maps to nothing refuses by name.</summary>
            private string BorderValue(ShimejiSourceAttribute attribute, ShimejiSourceElement owner)
            {
                string raw = attribute.RawValue;
                if (_source.Actions.Schema == ShimejiSourceSchema.Base || raw == "") return raw;
                string border = SchemaValue(raw, "Floor", "Wall", "Ceiling");
                if (border == null)
                    Fail(owner, "TICK_SCHEMA_VALUE_UNMAPPED BorderType: '" + raw + "' is none of the borders in this document's Japanese schema");
                return border;
            }

            /// <summary>The node name of an action element: its Name, or the name an anonymous nested action was given.</summary>
            private string ActionName(ShimejiSourceElement source)
            {
                string name;
                return _nestedNames.TryGetValue(source, out name) ? name : Required(source, "Name");
            }

            private int EmitAction(ShimejiSourceElement source, bool nested, string anonymousName = null)
            {
                string type = ActionType(source), name, sourceName = null;
                bool anonymous = false;
                if (nested)
                {
                    // A nested Action is built from its own element where it stands (ActionBuilder.java:68-70); the
                    // source never looks it up by name, so it may have none (the stock configuration's composites
                    // inline anonymous ones). The format names every action node, so an anonymous one is named after its
                    // place, "<parent>/<position among the parent's children>", which no reference can name; a
                    // collision with any other action's name still refuses, as a duplicate nested name does.
                    name = Value(source, "Name");
                    // The source's own name for the trace: null when the element has no Name, "" when it is empty.
                    if (string.IsNullOrEmpty(name)) { sourceName = name; anonymous = true; name = anonymousName; }
                    if (name == null) Fail(source, "missing Name");
                    if (_actions.ContainsKey(name)) Fail(source, "a nested action needs a unique name for this first lowering: '" + name + "'");
                    _actions.Add(name, source);
                    _nestedNames.Add(source, name);
                }
                else name = Required(source, "Name");
                int id = _next++;
                var act = E("act", new XAttribute("type", type));
                string cls = Value(source, "Class");
                if (type == "Embedded")
                {
                    const string prefix = "com.group_finity.mascot.action.";
                    if (cls == null || !cls.StartsWith(prefix, StringComparison.Ordinal) || !Classes.Contains(cls.Substring(prefix.Length)))
                        Fail(source, "unsupported embedded class '" + cls + "'");
                    cls = cls.Substring(prefix.Length);
                    act.Add(new XAttribute("class", cls));
                    // The feature token each family needs, judged by the validator's own class lists (grimoire/06
                    // section 10: what a document USES is declared). ComplexMove and ComplexJump add theirs by
                    // their Characteristics (NoteCharacteristics).
                    if (Array.IndexOf(ShimejiFormatValidator.LifecycleClasses, cls) >= 0) _lifecycle = true;
                    if (Array.IndexOf(ShimejiFormatValidator.SocialClasses, cls) >= 0) _social = true;
                    if (Array.IndexOf(ShimejiFormatValidator.WindowClasses, cls) >= 0) _windows = true;
                }
                // ActionBuilder reads Class for every action but uses it only for an Embedded type (ActionBuilder.java:
                // 50, 101-126); a Move, Stay, Animate or composite is built from its type whatever Class says, so a Class
                // there is ignored (and, as on every action, never written as a parameter).
                XElement guard = null, offers = null;
                Func<string, bool> scope = ScopeFor(source);
                _scope = scope;
                _readerAction = source;
                foreach (ShimejiSourceAttribute attribute in ParameterAttributes(source))
                {
                    if (attribute.SchemaKey == "Name" || attribute.SchemaKey == "Type" || attribute.SchemaKey == "Class") continue;
                    if (Carried(attribute))
                    {
                        act.Add(CustomParameter("param", attribute, source));
                        continue;
                    }
                    if (!Parameters.Contains(attribute.Name)) Fail(source, "unsupported action attribute '" + attribute.QualifiedName + "'");
                    act.Add(MemberParameter("param", attribute, null, source));
                    // The source reads Affordance from the active parameter map. A fixed offer list is equivalent
                    // only when a literal is never rebound. Scripts and overridden defaults use CurrentOffers' parameter path.
                    if (attribute.Name == "Affordance" && !JavaBlank(attribute.RawValue))
                    {
                        _social = true;
                        if (attribute.Cache == ShimejiSourceCache.Literal && !_boundAffordances.Contains(name))
                        {
                            if (attribute.RawValue.Length > 256) Fail(source, "TICK_OFFER_LIMIT: an offer is at most 256 characters");
                            offers = E("offers", E("offer", new XAttribute("value", attribute.RawValue)));
                        }
                    }
                    // grimoire/06 4.1: a source Condition written with a cache wrapper is a cached parameter that the
                    // guard's when NAMES, so a ${} Condition holds its first value across both checks of a step. The
                    // runtime's guard read evaluates that name through the parameter, so its cache and its draw site
                    // (param:Condition) are the parameter's own. A literal Condition stays a plain parameter, as before.
                    if (attribute.Name == "Condition" && attribute.Cache != ShimejiSourceCache.Literal)
                        guard = E("guard", new XAttribute("when", "Condition"));
                    // A scripted BorderType is read through its parameter at init (BorderedAction.java:39-51, and
                    // TickBorderedAction.Init reads the parameter first); the act's border attribute is the literal form.
                    if (attribute.Name == "BorderType" && attribute.Cache == ShimejiSourceCache.Literal)
                    {
                        string border = BorderValue(attribute, source);
                        if (border == "Floor" || border == "Wall" || border == "Ceiling" || border == "")
                            act.Add(new XAttribute("border", border));
                        else if (SourceSoundKind(border) != "string")
                            Fail(source, "unsupported border '" + attribute.RawValue + "': the source requires a string");
                        // An unrecognised string selects no border. Its parameter above retains the original spelling.
                    }
                }
                XElement node = Node(id, name, act);
                _nodes.Add(node);
                _actionMap.Add(Key(id), Ref(_source.Actions, source));
                if (anonymous) _sourceNames.Add(Key(id), sourceName);
                bool composite = type == "Sequence" || type == "Select";
                XElement variants = E("variants"), children = E("children", new XAttribute("mode", type == "Select" ? "select" : "sequence"));
                // Parameters a scripted Animation Condition is lowered to; they join the act's own parameters, ahead of
                // the guard and the variants as the schema orders them.
                var conditions = new List<XElement>();
                int childIndex = 0, animationIndex = 0, position = 0;
                // Decision 68 and review N2: what an Animation whose every pose has Duration 0 does in this action. The
                // source never plays one under Sequence or Select or in an instant class (ActionBuilder.java:107-113,
                // 133-136), nor one after an unconditional Animation (ActionBase.getAnimation takes the first effective,
                // ActionBase.java:192-201). In an Animate or Interact action, hasNext is false at once (Animate.java:38-42,
                // Interact.java:34-36), so the action ends before its first step. Only a class that steps the animation
                // (Stay, Move and the others) reaches getPoseAt's division by the length 0 (Animation.java:54-56).
                string zeroLength = composite || (type == "Embedded" && InstantClasses.Contains(cls)) ? "unplayed"
                    : type == "Animate" || (type == "Embedded" && cls == "Interact") ? "ends" : "steps";
                bool shadowed = false, endsAtOnce = false;
                foreach (ShimejiSourceElement child in source.Children)
                {
                    position++;
                    if (child.Kind == ShimejiSourceKind.Animation)
                    {
                        // Composite animations do not run, but the source still loads their images.
                        _scope = scope;
                        _readerAction = source;
                        XElement variant = EmitVariant(child, ++animationIndex, composite ? null : conditions, zeroLength == "steps" && !shadowed);
                        if (variant == null && zeroLength == "ends" && !shadowed)
                        {
                            if (animationIndex != 1 || !Unconditional(child))
                                Fail(child, "TICK_POSE_ZERO_LENGTH_SELECTABLE: every pose of this Animation has Duration 0, and it is chosen only "
                                    + "while its own or an earlier Animation's condition says so; ending the action then has no form here");
                            endsAtOnce = true;
                        }
                        if (variant != null && !composite && !endsAtOnce) variants.Add(variant);
                        if (Unconditional(child)) shadowed = true;
                    }
                    else if (composite && (child.Kind == ShimejiSourceKind.ActionReference || child.Kind == ShimejiSourceKind.Action))
                    {
                        string target;
                        if (child.Kind == ShimejiSourceKind.Action)
                        {
                            EmitAction(child, true, name + "/" + position.ToString(Invariant));
                            target = ActionName(child);
                        }
                        else target = Required(child, "Name");
                        if (child.Kind == ShimejiSourceKind.ActionReference && !_globalActions.Contains(target))
                            Fail(child, "missing global action '" + target + "'");
                        var reference = E("child", new XAttribute("animation", target));
                        if (child.Kind == ShimejiSourceKind.ActionReference)
                        {
                            // A reference's bindings are evaluated in the variable map of the action it builds
                            // (ActionRef passes them in, ActionBuilder.createVariables), so their scope is the target's.
                            _scope = ScopeFor(_actions[target]);
                            _readerAction = _actions[target];
                            foreach (ShimejiSourceAttribute attribute in ParameterAttributes(child))
                            {
                                if (attribute.SchemaKey == "Name") continue;
                                if (Carried(attribute))
                                {
                                    reference.Add(CustomParameter("bind", attribute, child));
                                    continue;
                                }
                                if (!Parameters.Contains(attribute.Name)) Fail(child, "unsupported reference binding '" + attribute.QualifiedName + "'");
                                reference.Add(MemberParameter("bind", attribute, _actions[target], child));
                            }
                        }
                        children.Add(reference);
                        _childMap.Add(Key(id) + ":" + childIndex++, Ref(_source.Actions, child));
                    }
                    else Fail(child, "unsupported child of action '" + name + "'");
                }
                act.Add(conditions);
                if (guard != null) act.Add(guard);
                if (offers != null) act.Add(offers);
                if (composite)
                {
                    if (!children.Elements().Any()) Fail(source, "empty composite");
                    act.Add(children);
                }
                else if (!variants.Elements().Any() && type == "Embedded" && InstantClasses.Contains(cls))
                {
                    // An instant class is built without animations (Look, Offset, Mute and BringToFront have only the
                    // (schema, params) constructor ActionBuilder falls back to, ActionBuilder.java:107-113) and ends in
                    // the step it starts (InstantAction.java), as the host's TickInstantAction does, which reads no
                    // variant. So one with no Animation, the stock configuration's shape, writes no <variants>.
                }
                else
                {
                    // Decision 68: the action ends before its first step. The host's Animate and Interact end there too
                    // when no variant holds (TickAnimate.HasNext: no variant, not in time), as its behaviour's Init then
                    // hands to the next behaviour; the one variant never holds and its image-less pose is never shown.
                    if (endsAtOnce)
                        variants = E("variants", E("variant", new XAttribute("when", "false"),
                            E("pose", new XAttribute("frame", -1), new XAttribute("ticks", 1), new XAttribute("dx", 0), new XAttribute("dy", 0))));
                    if (!variants.Elements().Any()) Fail(source, "posed action has no Animation");
                    act.Add(variants);
                }
                return id;
            }

            private void ValidateActivations()
            {
                var known = new Dictionary<string, ActivationBounds>(StringComparer.Ordinal);
                var active = new HashSet<string>(StringComparer.Ordinal);
                var path = new List<string>();
                foreach (ShimejiSourceElement action in _actions.Values)
                    InspectActivation(action, known, active, path);
            }

            private ActivationBounds InspectActivation(ShimejiSourceElement source,
                Dictionary<string, ActivationBounds> known, HashSet<string> active, List<string> path)
            {
                string name = ActionName(source);
                if (active.Contains(name))
                    Fail(source, "TICK_COMPOSITE_CYCLE: activation repeats '" + name + "' (" + string.Join(" -> ", path) + ").");
                if (path.Count >= ActivationDepthLimit)
                    Fail(source, "TICK_COMPOSITE_DEPTH: activation exceeds " + ActivationDepthLimit + " actions deep.");
                ActivationBounds cached;
                if (known.TryGetValue(name, out cached))
                {
                    // Reused subtrees still consume the caller's remaining depth budget.
                    if (path.Count + cached.Depth > ActivationDepthLimit)
                        Fail(source, "TICK_COMPOSITE_DEPTH: activation exceeds " + ActivationDepthLimit + " actions deep.");
                    return cached;
                }
                active.Add(name);
                path.Add(name);
                int count = 1, depth = 1;
                string type = ActionType(source);
                if (type == "Sequence" || type == "Select")
                    foreach (ShimejiSourceElement child in source.Children)
                    {
                        if (child.Kind != ShimejiSourceKind.Action && child.Kind != ShimejiSourceKind.ActionReference) continue;
                        ActivationBounds bounds = InspectActivation(
                            _actions[child.Kind == ShimejiSourceKind.Action ? ActionName(child) : Required(child, "Name")], known, active, path);
                        count += bounds.Count;
                        if (count > ActivationSizeLimit)
                            Fail(source, "TICK_COMPOSITE_SIZE: activation builds more than " + ActivationSizeLimit + " actions.");
                        depth = Math.Max(depth, 1 + bounds.Depth);
                    }
                path.RemoveAt(path.Count - 1);
                active.Remove(name);
                var result = new ActivationBounds { Count = count, Depth = depth };
                known.Add(name, result);
                return result;
            }

            /// <summary>An Animation with no Condition, or a literal true one: once it is in an action's list, the source's
            /// getAnimation never reaches a later one.</summary>
            private static bool Unconditional(ShimejiSourceElement animation)
            {
                ShimejiSourceAttribute condition = animation.Attribute("Condition");
                return condition == null || (condition.Cache == ShimejiSourceCache.Literal && condition.RawValue.Trim() == "true");
            }

            /// <summary>One source Animation as a variant, or null for one whose every pose has Duration 0 where
            /// <paramref name="refuseZeroLength"/> is false (decision 68: the caller knows the source never plays it, or
            /// that it ends the action); where it is true, such an Animation refuses (TICK_POSE_ZERO_LENGTH).</summary>
            private XElement EmitVariant(ShimejiSourceElement source, int index, List<XElement> conditions, bool refuseZeroLength)
            {
                Check(source, "Condition", "IsTurn");
                var variant = E("variant");
                ShimejiSourceAttribute scripted = source.Attribute("Condition");
                if (scripted != null && scripted.Cache != ShimejiSourceCache.Literal)
                {
                    // grimoire/06 4.1: the source caches an Animation Condition by its own ${}/#{} kind
                    // (Animation.java:39-47) while the format evaluates a variant's when at every lookup, so the body
                    // becomes a parameter with that cache and the when names it. The name is not a source parameter
                    // name (those are all in Parameters), so no source attribute or binding can collide with it. A
                    // composite's animations never play: their body is still checked, and nothing is written.
                    string parameter = "AnimationCondition" + index.ToString(Invariant);
                    XElement lowered = ScriptParameter("param", parameter, scripted, source);
                    if (conditions != null) conditions.Add(lowered);
                    variant.Add(new XAttribute("when", parameter));
                }
                else
                {
                    string condition = SelectionCondition(source);
                    if (condition != null) variant.Add(new XAttribute("when", condition));
                }
                if (source.Attribute("IsTurn") != null) variant.Add(new XAttribute("turn", Bool(source, "IsTurn")));
                // grimoire/06 sections 3 and 4.1: a variant's <hotspots> follow its poses (the schema's order), whatever
                // order the source interleaves Pose and Hotspot children in.
                var hotspots = new List<XElement>();
                bool anyPose = false;
                int sourcePoseIndex = 0;
                foreach (ShimejiSourceElement child in source.Children)
                {
                    if (child.Kind == ShimejiSourceKind.Hotspot)
                    {
                        hotspots.Add(EmitHotspot(child));
                        continue;
                    }
                    if (child.Kind != ShimejiSourceKind.Pose) Fail(child, "only Pose and Hotspot are supported in an Animation");
                    int sourceIndex = sourcePoseIndex++;
                    Check(child, "Image", "ImageRight", "ImageAnchor", "Velocity", "Duration", "Sound", "Volume");
                    int dx, dy;
                    Pair(Required(child, "Velocity"), child, out dx, out dy);
                    int ticks = Int(child, "Duration", null);
                    anyPose = true;
                    // A pose of Duration 0 is never the current pose: Animation.getPoseAt subtracts each pose's duration
                    // from the time and returns the first that takes it below zero (Animation.java:54-67), which 0 never
                    // does, so its image is never shown, its velocity never applied and its Sound never played, and it
                    // adds nothing to the animation's length (:70-78). Its image, anchor and clip still load with the
                    // configuration, so they are checked as any pose's are, and the pose is left out.
                    bool neverCurrent = ticks == 0;
                    if (!neverCurrent && (ticks < 1 || ticks > 100000)) Fail(child, "pose duration must be 1 to 100000");
                    string image = Value(child, "Image");
                    string right = Value(child, "ImageRight");
                    if (neverCurrent)
                    {
                        if (image != null)
                        {
                            int ignoredX, ignoredY;
                            Pair(Required(child, "ImageAnchor"), child, out ignoredX, out ignoredY);
                            CheckSprite(image, child, "Image");
                            if (right != null) CheckSprite(right, child, "ImageRight");
                        }
                        else if (right != null) Fail(child, "TICK_RIGHT_ONLY_UNSUPPORTED: a right-only pose can depend on an earlier image-pair cache entry");
                        string neverPlayed = Value(child, "Sound");
                        if (neverPlayed != null) { Clip(neverPlayed, child); PoseVolume(child); }
                        continue;
                    }
                    var pose = E("pose", new XAttribute("frame", -1), new XAttribute("ticks", ticks), new XAttribute("dx", dx), new XAttribute("dy", dy));
                    pose.AddAnnotation(new PoseOrigin { RefKey = Ref(_source.Actions, child), Index = sourceIndex });
                    if (image != null)
                    {
                        int x, y;
                        Pair(Required(child, "ImageAnchor"), child, out x, out y);
                        PairAnchor effective = _pairAnchors[PairKey(image, right, child)];
                        int frame = AddFrame(image, effective.X, effective.Y, child, "Image");
                        pose.SetAttributeValue("frame", frame);
                        pose.Add(new XAttribute("ax", effective.X), new XAttribute("ay", effective.Y),
                            new XAttribute("w", _frames[frame].Width), new XAttribute("h", _frames[frame].Height));
                        if (right != null)
                        {
                            int rightFrame = AddFrame(right, effective.X, effective.Y, child, "ImageRight");
                            pose.Add(new XAttribute("right", rightFrame),
                                new XAttribute("rw", _frames[rightFrame].Width), new XAttribute("rh", _frames[rightFrame].Height));
                        }
                    }
                    else if (right != null) Fail(child, "TICK_RIGHT_ONLY_UNSUPPORTED: a right-only pose can depend on an earlier image-pair cache entry");
                    // AnimationBuilder.java:104-105 and 147-166: a pose's Sound loads at configuration load, for every
                    // animation (a composite's too, which never plays), at the pose's Volume in dB (0 when absent). A
                    // clip that fails to load refuses the whole image set, so Clip refuses the member the same way.
                    string soundText = Value(child, "Sound");
                    if (soundText != null)
                    {
                        SoundClip clip = Clip(soundText, child);
                        float volume = PoseVolume(child);
                        if (conditions != null)
                        {
                            clip.Used = true;
                            _soundSources[soundText].Used = true;
                            pose.Add(new XAttribute("sound", clip.Id));
                            if (volume != 0) pose.Add(new XAttribute("volume", volume.ToString("R", Invariant)));
                        }
                    }
                    variant.Add(pose);
                }
                // Every pose 0 long: the animation's length is 0, and getPoseAt's `time %= getDuration()` divides by it.
                if (!variant.Elements().Any() && anyPose)
                {
                    if (refuseZeroLength)
                        Fail(source, "TICK_POSE_ZERO_LENGTH: every pose of this Animation has Duration 0, and the source divides by its length 0");
                    return null;
                }
                if (!variant.Elements().Any()) Fail(source, "Animation has no poses");
                if (hotspots.Count > 64) Fail(source, "TICK_HOTSPOT_LIMIT: an Animation has at most 64 hotspots in this format");
                if (hotspots.Count > 0)
                {
                    variant.Add(E("hotspots", hotspots));
                    // A composite's animations are not written (conditions is null there), so they use nothing.
                    if (conditions != null) _hotspots = true;
                }
                return variant;
            }

            /// <summary>A source Hotspot (Hotspot.java): a Rectangle or an Ellipse at Origin with Size, in the image's
            /// pixels, and the behaviour a press on it enters; without one the press is held (a head-pat).</summary>
            private XElement EmitHotspot(ShimejiSourceElement source)
            {
                Check(source, "Shape", "Origin", "Size", "Behaviour");
                string shape = Required(source, "Shape");
                // The source's two shapes, matched as it matches them: shapeText.equalsIgnoreCase("Rectangle") and
                // ("Ellipse") (AnimationBuilder.java:192-196), so "rectangle" and "ELLIPSE" are those shapes. Any other
                // name refuses rather than guesses, as the source refuses it (HotspotShapeNotSupported).
                string kind = JavaEqualsIgnoreCase(shape, "Rectangle") ? "rect" : JavaEqualsIgnoreCase(shape, "Ellipse") ? "ellipse" : null;
                if (kind == null) Fail(source, "TICK_HOTSPOT_SHAPE_UNSUPPORTED: Shape '" + shape + "' is neither Rectangle nor Ellipse");
                int x, y, width, height;
                Pair(Required(source, "Origin"), source, out x, out y);
                Pair(Required(source, "Size"), source, out width, out height);
                if (new[] { x, y, width, height }.Any(v => v < -4096 || v > 4096))
                    Fail(source, "hotspot origin or size is outside this lowering's geometry limits");
                var hotspot = E("hotspot", new XAttribute("shape", kind),
                    new XAttribute("origin", x.ToString(Invariant) + "," + y.ToString(Invariant)),
                    new XAttribute("size", width.ToString(Invariant) + "," + height.ToString(Invariant)));
                string behaviour = Value(source, "Behaviour");
                if (behaviour != null)
                {
                    // A missing target is skipped on the initial press. If it appears under an existing hold,
                    // the runtime instead tries to enter it. Both checks require the original unresolved name.
                    bool resolved = _roots.ContainsKey(behaviour);
                    if (!resolved && _engineNames.Any(pair => pair.Value == behaviour && _roots.ContainsKey(pair.Key)))
                        Fail(source, "TICK_HOTSPOT_NAME_COLLISION: missing hotspot target '" + behaviour
                            + "' would name a different behaviour after engine-name translation");
                    hotspot.Add(new XAttribute("behaviour", resolved ? BehaviourName(behaviour) : behaviour));
                }
                return hotspot;
            }

            private void IndexPairAnchors(ShimejiSourceElement action)
            {
                // The builder loads direct animations before recursing into nested actions.
                foreach (ShimejiSourceElement animation in action.Children.Where(n => n.Kind == ShimejiSourceKind.Animation))
                    foreach (ShimejiSourceElement pose in animation.Children.Where(n => n.Kind == ShimejiSourceKind.Pose))
                    {
                        string image = Value(pose, "Image");
                        if (image == null) continue;
                        string key = PairKey(image, Value(pose, "ImageRight"), pose);
                        int x, y;
                        Pair(Required(pose, "ImageAnchor"), pose, out x, out y);
                        if (!_pairAnchors.ContainsKey(key)) _pairAnchors.Add(key, new PairAnchor { X = x, Y = y });
                    }
                foreach (ShimejiSourceElement nested in action.Children.Where(n => n.Kind == ShimejiSourceKind.Action))
                    IndexPairAnchors(nested);
            }

            private string PairKey(string left, string right, ShimejiSourceElement source)
            {
                // AnimationBuilder joins ImageRight to the member name as text, unlike Image.
                // Only the leading-separator form stays in this lowering's member-local subset.
                if (right != null && (right.Length == 0 || (right[0] != '/' && right[0] != '\\')))
                    Fail(source, "TICK_RIGHT_PATH_UNSUPPORTED: ImageRight needs a leading separator for a member-local sprite");
                string prefix = ".\\img\\" + _member + "\\";
                return prefix + SpriteRelative(left, source).Replace('/', '\\')
                    + (right == null ? "" : prefix + SpriteRelative(right, source).Replace('/', '\\'));
            }

            private void EmitBehaviour(ShimejiSourceElement source, string condition, int id)
            {
                string name = Required(source, "Name"), runs = Value(source, "Action") ?? name;
                if (!_globalActions.Contains(runs)) Fail(source, "behaviour names missing global action '" + runs + "'");
                int frequency = Int(source, "Frequency", null);
                if (frequency < 0 || frequency > 1000000) Fail(source, "unsupported behaviour frequency");
                bool add = true;
                bool rootDefinition = source.Kind == ShimejiSourceKind.Behavior;
                foreach (ShimejiSourceElement list in rootDefinition ? source.Children : Enumerable.Empty<ShimejiSourceElement>())
                {
                    // BehaviorBuilder reads only its NextBehaviourList children (BehaviorBuilder.java:82, selectChildren);
                    // any other child, the official default configuration's <NextBehavior> among them, is never read,
                    // so the behaviour keeps the root list and gains no edge from it (grimoire/06 4.2). Ignored here too.
                    if (list.Kind != ShimejiSourceKind.NextBehaviorList) continue;
                    Check(list, "Add");
                    add = Bool(list, "Add");
                }
                var behaviour = E("behaviour", new XAttribute("name", BehaviourName(name)), new XAttribute("runs", runs),
                    new XAttribute("frequency", frequency), new XAttribute("hidden", Bool(source, "Hidden")));
                if (rootDefinition) behaviour.Add(new XAttribute("add", add));
                // A behaviour's bindings are passed to the action it runs (BehaviorBuilder.java:72-78), whose scope they take.
                _scope = ScopeFor(_actions[runs]);
                _readerAction = _actions[runs];
                foreach (ShimejiSourceAttribute attribute in ParameterAttributes(source))
                {
                    if (new[] { "Name", "Action", "Frequency", "Hidden", "Condition" }.Contains(attribute.SchemaKey)) continue;
                    if (attribute.SchemaKey == "Toggleable")
                    {
                        // grimoire/06 section 2: a Toggleable behaviour is a header toggle the user can turn off. The
                        // source keys a disabled behaviour by NAME (DisabledBehaviours.<imageSet>, Main.java:1420), so
                        // the toggle id is the name, and each element that says Toggleable itself (a root Behavior or
                        // a BehaviorReference) names that toggle; one that does not stays ungated, as its builder does.
                        // The builder overrides the flag for the three behaviours the engine needs: a behaviour named
                        // exactly Fall, Thrown or Dragged is never toggleable, whatever it says (BehaviorBuilder.java:59-68,
                        // the literal English names, not the schema's), so it gets no toggle and writes no header switch.
                        if (Bool(source, "Toggleable") && !RequiredBehaviours.Contains(name))
                        {
                            if (name.Length > 64)
                                Fail(source, "TICK_TOGGLE_ID_LIMIT: a Toggleable behaviour's name is its toggle id, at most 64 characters in this format");
                            behaviour.Add(new XAttribute("toggle", name));
                            if (!_toggles.Contains(name)) _toggles.Add(name);
                        }
                        continue;
                    }
                    if (_source.Actions.Schema != _source.Behaviors.Schema)
                        Fail(source, "cross-schema behaviour bindings need raw target-schema resolution before lowering");
                    if (Carried(attribute))
                    {
                        behaviour.Add(CustomParameter("bind", attribute, source));
                        continue;
                    }
                    if (!Parameters.Contains(attribute.Name)) Fail(source, "unsupported behaviour binding '" + attribute.QualifiedName + "'");
                    behaviour.Add(MemberParameter("bind", attribute, _actions[runs], source));
                }
                XElement node = Node(id, "beh:" + BehaviourName(name), behaviour);
                _nodes.Add(node);
                _behaviourMap.Add(Key(id), Ref(_source.Behaviors, source));
                if (BehaviourName(name) != name) _sourceNames.Add(Key(id), name);
                // Continuations are subsequently looked up through the ROOT behaviour by name by the host.
                if (rootDefinition)
                    foreach (ShimejiSourceElement list in source.Children)
                        if (list.Kind == ShimejiSourceKind.NextBehaviorList) EmitNextEntries(list, null, node.Element(Ns + "sequence"), name, false);
            }

            /// <summary><paramref name="scriptedCondition"/>: some enclosing Condition is a script. <paramref
            /// name="enclosingFalse"/>: some enclosing Condition is the literal false (decision 117 reads it only when no
            /// enclosing Condition is a script).</summary>
            /// <param name="origins">The source origins of <paramref name="condition"/>'s direct calls (map/4), as for
            /// CollectRoots.</param>
            private void EmitNextEntries(ShimejiSourceElement parent, string condition, XElement sequence, string owner, bool scriptedCondition,
                bool enclosingFalse = false, ScriptOrigin origins = null)
            {
                foreach (ShimejiSourceElement entry in parent.Children)
                {
                    if (entry.Kind == ShimejiSourceKind.Condition)
                    {
                        Check(entry, "Condition");
                        ShimejiSourceAttribute wrapper = entry.Attribute("Condition");
                        ScriptOrigin own;
                        string selected = SelectionCondition(entry, out own);
                        // SelectionCondition has refused a literal other than true or false, so "false" is the whole test.
                        EmitNextEntries(entry, CheckedCombine(condition, selected, entry), sequence, owner,
                            scriptedCondition || (wrapper != null && wrapper.Cache != ShimejiSourceCache.Literal),
                            enclosingFalse || (wrapper != null && wrapper.Cache == ShimejiSourceCache.Literal && wrapper.RawValue == "false"),
                            ScriptOrigin.Join(origins, own));
                    }
                    else if (entry.Kind == ShimejiSourceKind.BehaviorReference)
                    {
                        string name = Required(entry, "Name");
                        if (!_roots.ContainsKey(name))
                        {
                            // Decision 55, a recorded correction of a source defect. Such an entry is built from its own
                            // element and can be selected and run; when its behaviour ends the source looks the ROOT
                            // builder of that name up and dereferences it unchecked (Configuration.java:210-211), and the
                            // NullPointerException ends the tick thread (Mascot.java:545-554 catches CantBeAliveException
                            // only, Manager.java:88-108 InterruptedException only), stopping every companion. The entry
                            // is dropped instead, and the caller is warned. A list left empty lowers as the source runs one:
                            // with Add false the candidates are cleared and, weighing nothing, the companion drops in and
                            // falls (Configuration.java:208-245); with Add true the root list stays. Its Frequency is still
                            // read (the source parses it at load, BehaviorBuilder.java:53), and a literal Condition still
                            // checked; a scripted condition, which the source evaluates at every selection and which may
                            // draw, cannot be dropped without changing that, so it stays refused.
                            ShimejiSourceAttribute own = entry.Attribute("Condition");
                            if (scriptedCondition || (own != null && own.Cache != ShimejiSourceCache.Literal))
                                Fail(entry, "next reference needs a root behaviour named '" + name
                                    + "' (TICK_NEXT_MISSING_SCRIPTED: its condition is a script the source evaluates at every selection)");
                            // Decision 117 (N-audit-1106-151), a source-compatible mapping. With its own and every enclosing
                            // condition literal, an entry whose literal Frequency is 0, or whose effective literal condition
                            // is false, is never selected and no script is evaluated for it, so the crash decision 55 guards
                            // against cannot happen through it. Dropping it changes neither the weight total nor the draw
                            // count, so it is dropped under both settings, with a warning naming it, and it is not residue
                            // (nothing the source does is lost). Its Frequency and Condition are validated as recovery
                            // validates them. The rejected alternative, refusing it as decision 64 refuses a selectable
                            // entry, asserted a crash that cannot happen there and offered recovery as a policy divergence
                            // where there is none. Any scripted condition, own or enclosing, was refused just above.
                            if (NeverSelectedLiteral(entry, own, enclosingFalse))
                            {
                                int weight = Int(entry, "Frequency", null);
                                string selected = SelectionCondition(entry);
                                string why = weight == 0 ? "its Frequency is 0" : selected == "false" ? "its Condition is false"
                                    : "an enclosing Condition is false";
                                _warnings.Add("TICK_NEXT_MISSING_UNSELECTABLE: behaviour '" + owner + "': the next entry '" + name
                                    + "' names no root behaviour, but " + why + ", so the source never selects it; it was dropped,"
                                    + " which changes no selection (entry " + entry.SourceKey + ")");
                                continue;
                            }
                            // Decision 64: the drop below is a policy divergence the caller must select; by default the
                            // entry refuses, by name.
                            if (!RecoverMissingNext)
                                Fail(entry, "TICK_NEXT_MISSING: image set '" + _member + "', behaviour '" + owner + "': the next entry '" + name
                                    + "' names no root behaviour, and the source stops every companion when its behaviour ends; "
                                    + "converting with recovery drops it (policy:next-missing-dropped)");
                            Int(entry, "Frequency", null);
                            SelectionCondition(entry);
                            _dropped.Add(new ResidueItem { Name = owner, Detail = "the next entry '" + name + "' names no root behaviour and was dropped;"
                                + " the source stops its tick thread when that entry's behaviour ends (policy:next-missing-dropped; entry "
                                + entry.SourceKey + ")" });
                            continue;
                        }
                        int id = _next++;
                        ScriptOrigin entryOrigins;
                        string entryCondition = SelectionCondition(entry, out entryOrigins);
                        string when = CheckedCombine(condition, entryCondition, entry);
                        EmitBehaviour(entry, when, id);
                        sequence.Add(Edge(id, Int(entry, "Frequency", null), when, ScriptOrigin.Join(origins, entryOrigins)));
                    }
                    // BehaviorBuilder.loadBehaviors takes only Condition and BehaviourReference children
                    // (BehaviorBuilder.java:102-121): any other child of a next list is never read, so it is skipped.
                }
            }

            /// <summary>Decision 117: whether a next entry the caller has already found to have no scripted condition, its
            /// own or an enclosing one, can never be selected: its Frequency is the literal Java integer 0, or its own
            /// Condition or an enclosing one is the literal false. Reads without refusing, so an entry this does not
            /// match keeps the refusal it had (TICK_NEXT_MISSING); the caller validates one it does match.</summary>
            private static bool NeverSelectedLiteral(ShimejiSourceElement entry, ShimejiSourceAttribute own, bool enclosingFalse)
            {
                ShimejiSourceAttribute weight = entry.Attribute("Frequency");
                int frequency;
                bool zero = weight != null && weight.Cache == ShimejiSourceCache.Literal
                    && int.TryParse(weight.RawValue, NumberStyles.AllowLeadingSign, Invariant, out frequency) && frequency == 0;
                return zero || enclosingFalse || (own != null && own.Cache == ShimejiSourceCache.Literal && own.RawValue == "false");
            }

            private int AddFrame(string image, int x, int y, ShimejiSourceElement source, string attribute)
            {
                if (x < -4096 || x > 4096 || y < -4096 || y > 4096) Fail(source, "authored anchor is outside this lowering's geometry limits");
                string relative = SpriteRelative(image, source);
                if (!relative.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) Fail(source, "only PNG sprites are supported");
                string path = Path.GetFullPath(Path.Combine(_pack, "img", _member, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!Inside(Path.Combine(_pack, "img", _member), path)) Fail(source, "sprite leaves its image set");
                SafeEntry(path);
                string key = relative + "|" + x + "|" + y;
                int index;
                if (_frameIds.TryGetValue(key, out index)) return index;
                if (_frames.Count >= SpriteSheetBuilder.MaxTiles) Fail(source, "too many sprite identities");
                // GDI+'s filename entry point has a shorter path limit than managed file I/O.
                ReadSprite(path, bitmap =>
                {
                    if (bitmap.Width > SpriteSheetBuilder.MaxSheetDimension || bitmap.Height > SpriteSheetBuilder.MaxSheetDimension)
                        Fail(source, "sprite exceeds image dimension limit");
                    index = _frames.Count;
                    _frames.Add(new Frame { Image = "img/" + _member + "/" + relative, Path = path, X = x, Y = y,
                        Width = bitmap.Width, Height = bitmap.Height });
                    _framePixels += (long)bitmap.Width * bitmap.Height;
                }, source, attribute, (width, height) =>
                {
                    long pixels = (long)width * height;
                    if (pixels > DesktopAICompanion.CompanionXmlValidator.MaximumPagedPixels - _framePixels)
                        Fail(source, "TICK_DECODE_BUDGET: sprite '" + relative + "' is " + width + " x " + height + " (" + pixels
                            + " pixels), and this member's frames already need " + _framePixels + " of the host's paged budget of "
                            + DesktopAICompanion.CompanionXmlValidator.MaximumPagedPixels + " pixels, so it was not decoded.");
                });
                _frameIds.Add(key, index);
                return index;
            }

            /// <summary>A sprite the source loads but never shows (a pose of Duration 0): checked as AddFrame checks one
            /// (inside the image set, PNG, readable, within the dimension limit), and given no frame.</summary>
            private void CheckSprite(string image, ShimejiSourceElement source, string attribute)
            {
                string relative = SpriteRelative(image, source);
                if (!relative.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) Fail(source, "only PNG sprites are supported");
                string path = Path.GetFullPath(Path.Combine(_pack, "img", _member, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!Inside(Path.Combine(_pack, "img", _member), path)) Fail(source, "sprite leaves its image set");
                SafeEntry(path);
                ReadSprite(path, bitmap =>
                {
                    if (bitmap.Width > SpriteSheetBuilder.MaxSheetDimension || bitmap.Height > SpriteSheetBuilder.MaxSheetDimension)
                        Fail(source, "sprite exceeds image dimension limit");
                }, source, attribute, (width, height) =>
                {
                    // N-tick-decode-predecode-residual-01 (1): the same limit, held to the size the header declares BEFORE GDI+
                    // decodes the sprite. It was checked only in the callback above, after the whole image had been decoded. The
                    // callback stays for an image that decodes to another size than its header declares.
                    if (width > SpriteSheetBuilder.MaxSheetDimension || height > SpriteSheetBuilder.MaxSheetDimension)
                        Fail(source, "TICK_SPRITE_DIMENSION: sprite '" + relative + "' is " + width + " x " + height + ", past the image dimension limit of "
                            + SpriteSheetBuilder.MaxSheetDimension + " a side, so it was not decoded.");
                });
            }

            // GDI+ calls corrupt images "Parameter is not valid" (and sometimes OutOfMemoryException). Keep the
            // actual opened file in every decoding refusal, including zero-length poses and the compositor's reread.
            // N-tick-decode-pixel-budget-01: admitDeclaredSize sees the sprite's declared size BEFORE GDI+ decodes it, and refuses
            // by throwing. N-tick-decode-predecode-residual-01 (2): a PNG's size is its IHDR's; any other image GDI+ would decode
            // (a JPEG, GIF or BMP saved as .png) has its size read from its header by WIC, which decodes no pixels for that, and
            // a file whose size neither can read is refused rather than decoded unmeasured. Until then a file with no PNG header
            // skipped admitDeclaredSize and was decoded whole before anything judged it.
            private static void ReadSprite(string path, Action<Bitmap> use, ShimejiSourceElement source = null, string attribute = null,
                Action<int, int> admitDeclaredSize = null)
            {
                try
                {
                    using (var input = File.OpenRead(path))
                    {
                        if (admitDeclaredSize != null)
                        {
                            var header = new byte[24];
                            int length = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
                            input.Position = 0;
                            int width, height;
                            if (length != header.Length || !DesktopAICompanion.CompanionXmlValidator.TryReadPngDimensions(header, out width, out height))
                                ReadHeaderSize(input, path, out width, out height);
                            admitDeclaredSize(width, height);
                        }
                        if (BeforeSpriteDecodeForSelfTest != null) BeforeSpriteDecodeForSelfTest(path);
                        System.Threading.Interlocked.Increment(ref TickPackEmitter.SpriteDecodes);
                        using (var bitmap = new Bitmap(input)) use(bitmap);
                    }
                }
                catch (FileNotFoundException missing) when (source != null)
                {
                    throw new FileNotFoundException(source.SourceKey + ": TICK_SPRITE_MISSING " + attribute + ": " + missing.Message,
                        path, missing);
                }
                catch (DirectoryNotFoundException missing) when (source != null)
                {
                    throw new DirectoryNotFoundException(source.SourceKey + ": TICK_SPRITE_MISSING " + attribute + ": " + missing.Message, missing);
                }
                catch (Exception failure) when (failure is ArgumentException || failure is ExternalException
                    || failure is OutOfMemoryException)
                {
                    throw new InvalidDataException("TICK_SPRITE_READ: could not read sprite '" + path + "': " + failure.Message, failure);
                }
            }

            /// <summary>N-tick-decode-predecode-residual-01 (2): the size the header of a sprite with no PNG header declares, read
            /// by WIC with BitmapCacheOption.None, which parses the header and decodes no pixels (the bundle loader's WIC route,
            /// WebPLoader.DecodeStream, relies on the same). Refuses (TICK_SPRITE_READ) a file WIC cannot size, since GDI+ would
            /// then decode it with nothing admitted. Leaves <paramref name="input"/> at its start for the decode.</summary>
            private static void ReadHeaderSize(Stream input, string path, out int width, out int height)
            {
                try
                {
                    System.Windows.Media.Imaging.BitmapDecoder decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
                        input, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.None);
                    if (decoder.Frames == null || decoder.Frames.Count == 0) throw new InvalidDataException("no frame in its header");
                    width = decoder.Frames[0].PixelWidth;
                    height = decoder.Frames[0].PixelHeight;
                }
                catch (Exception failure) when (!(failure is OutOfMemoryException))
                {
                    throw new InvalidDataException("TICK_SPRITE_READ: could not read sprite '" + path + "': its size could not be read from its header ("
                        + failure.Message + "), so it was not decoded.", failure);
                }
                input.Position = 0;
                if (width <= 0 || height <= 0)
                    throw new InvalidDataException("TICK_SPRITE_READ: could not read sprite '" + path + "': its header declares " + width + " x " + height + ".");
            }

            private static string SpriteRelative(string image, ShimejiSourceElement source)
            {
                string relative = image.TrimStart('/', '\\').Replace('\\', '/');
                if (relative.Length == 0 || relative.Split('/').Any(p => p == ".." || p == "." || p.Contains(":"))) Fail(source, "unsafe sprite path '" + image + "'");
                return string.Join("/", relative.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries));
            }

            private string SourceIdentity()
            {
                // Hash only known source inputs, never generated XML, cache paths or output files.
                // Parsing and image loading already restrict these entries to the source pack.
                var paths = new SortedSet<string>(StringComparer.Ordinal);
                paths.Add(_source.Actions.PackRelativePath.Replace('\\', '/'));
                paths.Add(_source.Behaviors.PackRelativePath.Replace('\\', '/'));
                // The information document is a source input too: it decides the schema engine names are read in.
                if (_source.Information != null) paths.Add(_source.Information.PackRelativePath.Replace('\\', '/'));
                foreach (SoundSource sound in _soundSources.Values.Where(s => s.Used)) paths.Add(sound.PackPath);
                foreach (Frame frame in _frames) paths.Add(frame.Image);
                var manifest = new StringBuilder();
                foreach (string relative in paths)
                {
                    string path = Path.GetFullPath(Path.Combine(_pack, relative.Replace('/', Path.DirectorySeparatorChar)));
                    if (!Inside(_pack, path)) throw new InvalidDataException("Source identity input leaves its pack.");
                    SafeEntry(path);
                    manifest.Append(HashFile(path)).Append("  ").Append(relative).Append('\n');
                }
                return Hash(Encoding.UTF8.GetBytes(manifest.ToString()));
            }

            private XElement MemberParameter(string tag, ShimejiSourceAttribute attribute, ShimejiSourceElement target,
                ShimejiSourceElement owner)
            {
                if (IsMemberParameter(attribute.Name) && attribute.RawValue == _member)
                {
                    ShimejiSourceAttribute inherited = target == null ? null : target.Attribute(attribute.SchemaKey);
                    // Dropping a binding must not expose a different member inherited from the action.
                    if (inherited == null || inherited.RawValue == _member) return null;
                }
                if (attribute.Name == "Characteristics") NoteCharacteristics(attribute, target ?? owner);
                if (attribute.Name == "Affordance" && target != null)
                    _social = true;
                return Parameter(tag, attribute, owner);
            }

            /// <summary>ComplexMove and ComplexJump need 'lifecycle' and 'social' by their Characteristics, split on
            /// commas and compared exactly as the runtime does (ComplexMove.java, ComplexJump.java), and both when it
            /// is scripted (grimoire/06 section 10). A binding is judged by the action it binds.</summary>
            private void NoteCharacteristics(ShimejiSourceAttribute attribute, ShimejiSourceElement action)
            {
                string cls = action == null ? null : Value(action, "Class");
                if (cls != "com.group_finity.mascot.action.ComplexMove" && cls != "com.group_finity.mascot.action.ComplexJump") return;
                bool scripted = attribute.Cache != ShimejiSourceCache.Literal;
                string[] pieces = attribute.RawValue.Split(',');
                if (scripted || pieces.Contains("Breed")) _lifecycle = true;
                if (scripted || pieces.Contains("Scan")) _social = true;
            }

            private XElement Parameter(string tag, ShimejiSourceAttribute attribute, ShimejiSourceElement owner)
            {
                XElement parameter = ParameterValue(tag, attribute, owner);
                if ((string)parameter.Attribute("cache") == "none")
                    CheckNumericPadding((string)parameter.Attribute("value"), attribute, owner);
                if (attribute.Name == "Sound")
                    parameter.AddAnnotation(new SoundOrigin { Value = attribute.RawValue, Cache = attribute.Cache });
                return parameter;
            }

            private void CheckNumericPadding(string value, ShimejiSourceAttribute attribute, ShimejiSourceElement owner)
            {
                // Old hosts called .NET Trim() before reading a Java number. Hex spellings have their own feature.
                string trimmed = value.Trim();
                if (trimmed.Length == value.Length || !JavaDoubleConstant.IsMatch(trimmed) || PreservedHexLiteral.IsMatch(trimmed))
                    return;
                // The numeric spelling is ASCII, so any Unicode whitespace above U+0020 is in the discarded
                // padding. Java's trim keeps it, making the same literal a string. Name the first one as written.
                foreach (char c in value)
                {
                    if (c > ' ' && char.IsWhiteSpace(c))
                        Fail(owner, "TICK_NUMERIC_PADDING: member '" + _member + "', attribute '" + attribute.QualifiedName
                            + "' contains U+" + ((int)c).ToString("X4", Invariant) + " around a numeric literal."
                            + " Supported hosts read it as different types. Remove all surrounding whitespace if you intended a number.");
                }
            }

            private XElement ParameterValue(string tag, ShimejiSourceAttribute attribute, ShimejiSourceElement owner)
            {
                // The host reads a BorderType parameter by its English value (TickBorderedAction.Init), the source by the
                // action document's schema: a Japanese literal is written mapped, and a Japanese script, whose value is
                // known only at run time, cannot be.
                bool japaneseBorder = attribute.Name == "BorderType" && _source.Actions.Schema == ShimejiSourceSchema.Japanese;
                if (attribute.Name == "Sound" && _readerAction != null
                    && Value(_readerAction, "Class") == "com.group_finity.mascot.action.Mute")
                {
                    // Check after every action and binding has been emitted: later poses can introduce aliases whose
                    // source prefix match differs from the canonical one. Scripts remain exact when ids are unchanged.
                    if (attribute.Cache != ShimejiSourceCache.Literal)
                    {
                        _muteSounds.Add(new MuteSound { Attribute = attribute, Owner = owner });
                        return ScriptParameter(tag, attribute.Name, attribute, owner);
                    }
                    string normalized = SoundId(attribute.RawValue);
                    // A directory prefix must keep its boundary: "dir/" must not also match "directory/".
                    if (normalized.Length > 0 && (attribute.RawValue.EndsWith("/", StringComparison.Ordinal)
                        || attribute.RawValue.EndsWith("\\", StringComparison.Ordinal)))
                        normalized += "/";
                    if (JavaDoubleConstant.IsMatch(normalized.Trim()))
                    {
                        CheckNumericPadding(normalized, attribute, owner);
                        Fail(owner, "TICK_SOUND_MUTE_NUMERIC: Mute Sound '" + attribute.RawValue + "' becomes '" + normalized
                            + "', which older hosts read as a number. Use a nonnumeric sound prefix.");
                    }
                    if (normalized != attribute.RawValue && _scriptNames.Contains("Sound"))
                        Fail(owner, "TICK_SOUND_MUTE_OBSERVED: a script reads Sound, whose Mute prefix needs normalization");
                    _muteSounds.Add(new MuteSound { Attribute = attribute, Owner = owner, Prefix = normalized });
                    return E(tag, new XAttribute("name", attribute.Name), new XAttribute("value", normalized), new XAttribute("cache", "none"));
                }
                if (Array.IndexOf(BehaviourParameters, attribute.Name) >= 0)
                {
                    string named = BehaviourValue(attribute, owner);
                    if (attribute.Cache == ShimejiSourceCache.Literal && named != attribute.RawValue)
                        return E(tag, new XAttribute("name", attribute.Name), new XAttribute("value", named), new XAttribute("cache", "none"));
                }
                if (attribute.Cache != ShimejiSourceCache.Literal)
                {
                    if (japaneseBorder)
                        Fail(owner, "TICK_SCHEMA_SCRIPTED_VALUE " + attribute.QualifiedName
                            + ": a scripted BorderType in a Japanese document yields a Japanese value the host cannot map at run time");
                    return ScriptParameter(tag, attribute.Name, attribute, owner);
                }
                if (japaneseBorder)
                    return E(tag, new XAttribute("name", attribute.Name), new XAttribute("value", BorderValue(attribute, owner)), new XAttribute("cache", "none"));
                // Keep the spelling, including padding. TickType.ParseLiteral applies Java's numeric
                // and whitespace rules when the host compiles a literal parameter or custom binding.
                return E(tag, new XAttribute("name", attribute.Name), new XAttribute("value", attribute.RawValue), new XAttribute("cache", "none"));
            }

            /// <summary>
            /// The scope a script in an action's variable map sees: what ActionScope holds, plus the action's own custom
            /// variables and the union of ordinary custom variables a reference or behaviour binds to it. engine and
            /// context instead need an own literal scalar or a literal scalar on EVERY invocation: without one the source reads
            /// a global object, while the host has no value. A BehaviorReference supplies only its own bindings, not
            /// its root behaviour's, and an inline action inherits none from its parent. The host validator's broader
            /// union cannot prove this property. An action with no eligible custom variable keeps ActionScope itself.
            /// </summary>
            private Func<string, bool> ScopeFor(ShimejiSourceElement action)
            {
                var declared = new HashSet<string>(StringComparer.Ordinal);
                foreach (ShimejiSourceAttribute attribute in action.Attributes)
                    if (Carried(attribute) && (!HasGlobalFallback(attribute.SourceName) || ProvenGlobalScalar(attribute))) declared.Add(attribute.SourceName);
                var names = new HashSet<string>(declared, StringComparer.Ordinal);
                HashSet<string> bound;
                string own = _nestedNames.ContainsKey(action) ? null : LiteralRaw(action, "Name");
                if (own != null && _boundCustom.TryGetValue(own, out bound)) names.UnionWith(bound);
                foreach (string global in new[] { "engine", "context" })
                {
                    HashSet<string> every;
                    if (!declared.Contains(global) && (own == null || !_alwaysBoundCustom.TryGetValue(own, out every) || !every.Contains(global)))
                        names.Remove(global);
                }
                // SafeScript SPEC rule 2: the scripts of one action share one global store, so a name any of them declares
                // (var) or assigns is in scope for its siblings. Bindings onto the action are not searched: a name only a
                // binding declares stays refused in its siblings.
                names.UnionWith(SiblingGlobals(action));
                if (names.Count == 0) return ActionScope;
                return name => ActionScope(name) || names.Contains(name);
            }

            /// <summary>The script globals the action's own scripted attributes and its Animation Conditions declare or
            /// assign, read with the host's parser in an open scope (a script that does not parse adds nothing and is
            /// refused where it is lowered).</summary>
            private static IEnumerable<string> SiblingGlobals(ShimejiSourceElement action)
            {
                var found = new HashSet<string>(StringComparer.Ordinal);
                var scripted = new List<ShimejiSourceAttribute>(action.Attributes.Where(a => !a.IsNamespaceDeclaration && a.Cache != ShimejiSourceCache.Literal));
                foreach (ShimejiSourceElement animation in action.Children.Where(n => n.Kind == ShimejiSourceKind.Animation))
                    scripted.AddRange(animation.Attributes.Where(a => !a.IsNamespaceDeclaration && a.Cache != ShimejiSourceCache.Literal));
                foreach (ShimejiSourceAttribute attribute in scripted)
                {
                    DesktopAICompanion.ScriptProgram program;
                    string error;
                    if (DesktopAICompanion.SafeScript.TryParse(BeanProperties(attribute.Expression), name => true, out program, out error))
                        found.UnionWith(program.Globals);
                }
                return found;
            }

            /// <summary>Records Affordance overrides and the custom variables a reference or behaviour binds to its
            /// target action. Empty custom binding sets participate in the intersection, so one
            /// binding site cannot make a different unbound path appear safe.</summary>
            private void NoteBindings(string target, ShimejiSourceElement element)
            {
                if (target == null) return;
                if (_source.Actions.Schema == ShimejiSourceSchema.Japanese)
                {
                    List<ShimejiSourceElement> callers;
                    if (!_coordinateCallers.TryGetValue(target, out callers))
                        _coordinateCallers.Add(target, callers = new List<ShimejiSourceElement>());
                    callers.Add(element);
                }
                if (element.Attribute("Affordance") != null) _boundAffordances.Add(target);
                var supplied = new HashSet<string>(StringComparer.Ordinal);
                foreach (ShimejiSourceAttribute attribute in element.Attributes)
                {
                    if (!Carried(attribute)) continue;
                    if (!HasGlobalFallback(attribute.SourceName) || ProvenGlobalScalar(attribute)) supplied.Add(attribute.SourceName);
                    HashSet<string> names;
                    if (!_boundCustom.TryGetValue(target, out names)) _boundCustom.Add(target, names = new HashSet<string>(StringComparer.Ordinal));
                    names.Add(attribute.SourceName);
                }
                HashSet<string> every;
                if (!_alwaysBoundCustom.TryGetValue(target, out every)) _alwaysBoundCustom.Add(target, supplied);
                else every.IntersectWith(supplied);
            }

            private static string LiteralRaw(ShimejiSourceElement element, string key)
            {
                ShimejiSourceAttribute attribute = element.Attribute(key);
                return attribute != null && attribute.Cache == ShimejiSourceCache.Literal ? attribute.RawValue : null;
            }

            private static bool HasGlobalFallback(string name) { return name == "engine" || name == "context"; }

            // Presence alone does not prove a scalar: engine="${engine ? 5 : 7}" can read the source object before
            // assignment on an unbound entry. Keep these exceptional bindings to finite decimal literals until a
            // separate RHS analysis can prove more. Ordinary custom parameters retain their existing script support.
            private static bool ProvenGlobalScalar(ShimejiSourceAttribute attribute)
            {
                double value;
                return Regex.IsMatch(attribute.RawValue, @"^[ \t\r\n]*[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?[ \t\r\n]*$")
                    && double.TryParse(attribute.RawValue, NumberStyles.Float, Invariant, out value)
                    && !double.IsNaN(value) && !double.IsInfinity(value);
            }

            /// <summary>A custom variable as a parameter or binding, by its source name: a literal as written, a script as
            /// its body and cache, parsed in the scope of the action whose map it joins.</summary>
            private XElement CustomParameter(string tag, ShimejiSourceAttribute attribute, ShimejiSourceElement owner)
            {
                if (HasGlobalFallback(attribute.SourceName) && !ProvenGlobalScalar(attribute))
                    Fail(owner, "TICK_GLOBAL_BINDING_UNPROVEN " + attribute.QualifiedName + ": engine/context bindings require a finite decimal scalar literal");
                if (attribute.Cache != ShimejiSourceCache.Literal) return ScriptParameter(tag, attribute.SourceName, attribute, owner);

                CheckNumericPadding(attribute.RawValue, attribute, owner);
                return E(tag, new XAttribute("name", attribute.SourceName), new XAttribute("value", attribute.RawValue), new XAttribute("cache", "none"));
            }

            /// <summary>A ${} or #{} source value as a parameter or binding (<see cref="ScriptParameterValue"/>), annotated with
            /// the source origins of its direct calls (map/4): <paramref name="owner"/>'s element and the attribute as written,
            /// so a parameter moved onto a reference or behaviour keeps that element, and a lowered Animation Condition its
            /// Animation.</summary>
            private XElement ScriptParameter(string tag, string name, ShimejiSourceAttribute attribute, ShimejiSourceElement owner)
            {
                _lastOrigins = null;
                XElement parameter = ScriptParameterValue(tag, name, attribute, owner);
                // Script records them for every body it lowers, and a body it cannot lower has already refused.
                parameter.AddAnnotation(_lastOrigins);
                _lastOrigins = null;
                return parameter;
            }

            /// <summary>A ${} or #{} source value as a parameter or binding: the BODY, without its wrapper, whose kind
            /// becomes the cache (grimoire/06 4.1: ${} is "action", #{} is "frame").</summary>
            private XElement ScriptParameterValue(string tag, string name, ShimejiSourceAttribute attribute, ShimejiSourceElement owner)
            {
                string reading = NaNReading(name, _readerAction);
                // Decision 54, review D54-A: the lowered parameter is also a variable of the action's map, under its
                // source name (ActionBuilder.java:171-179), so a script can read it by name, and that reader sees the
                // source's NaN where the lowering writes the reader's value (`${TargetX != 0}` is true there, false
                // here). Only the class's own reader is cited, so a member any script of which names the parameter
                // refuses.
                if (reading != null && NaNLowering.Mentions(attribute.Expression)
                    && (_scriptNames.Contains(name) || _scriptNames.Contains(attribute.SourceName)))
                    Fail(owner, "TICK_NAN_READER " + attribute.QualifiedName + ": a script of this member names '" + attribute.SourceName
                        + "', a variable that holds NaN in the source where this lowering writes " + reading);
                string body = Script(attribute, owner, _scope ?? ActionScope, reading);
                return E(tag, new XAttribute("name", name), new XAttribute("value", body),
                    new XAttribute("cache", attribute.Cache == ShimejiSourceCache.Action ? "action" : "frame"));
            }

            /// <summary>
            /// A source script body, checked with the host's own tick grammar: SafeScript.TryParse, the parser the
            /// validator runs on every tick when and parameter value (ShimejiFormatValidator.ParseExpression), in the
            /// scope the validator gives that attribute. A body the grammar does not take is REFUSED with the
            /// attribute's qualified name and the parser's message, never approximated: Java and JavaScript forms
            /// outside the script grammar, including hexadecimal floating-point expressions, stop here.
            /// </summary>
            private string Script(ShimejiSourceAttribute attribute, ShimejiSourceElement owner, Func<string, bool> scope,
                string nanReading = null)
            {
                DesktopAICompanion.ScriptProgram program;
                string error;
                // Getter calls first, so a NaN part reads the same whether it calls getScreen() or names screen
                // (review nit: the call form was refused as impure while the property form lowered).
                string text = BeanProperties(attribute.Expression);
                if (owner.Kind == ShimejiSourceKind.Animation && scope != SelectionScope && _readerAction != null)
                    text = BindAnimationCoordinates(text, _readerAction);
                if (_selectionConstants.Count != 0 && scope == SelectionScope && owner.Kind != ShimejiSourceKind.Animation)
                    text = BindSelectionConstants(text, owner);
                // Decision 54: Math.random named without a call is NaN in the source (NaNLowering); it lowers only
                // where this attribute's reader makes NaN a fixed value, and refuses by name everywhere else. Each part
                // the pass replaces is first checked in this attribute's scope, with Math.random as a number (review
                // D54-B): a name or member there that the source would fail on must not vanish into the fixed value.
                if (NaNLowering.Mentions(text))
                {
                    if (nanReading == null)
                        Fail(owner, "TICK_NAN_READER " + attribute.QualifiedName
                            + ": Math.random without a call is NaN, and no cited reader of this attribute makes NaN a fixed value");
                    try
                    {
                        text = NaNLowering.Lower(text, nanReading, part =>
                        {
                            DesktopAICompanion.ScriptProgram partProgram;
                            string partError;
                            return DesktopAICompanion.SafeScript.TryParse(part, scope, out partProgram, out partError) ? null : partError;
                        });
                    }
                    catch (NaNLowering.Refusal refusal)
                    {
                        int colon = refusal.Message.IndexOf(':');
                        Fail(owner, refusal.Message.Substring(0, colon) + " " + attribute.QualifiedName + refusal.Message.Substring(colon));
                    }
                }
                string body = text;
                bool parsed = DesktopAICompanion.SafeScript.TryParse(body, scope, out program, out error);
                if (!parsed) Fail(owner, "TICK_EXPRESSION_UNSUPPORTED " + attribute.QualifiedName + ": " + error);
                _expressions = true;
                _lastOrigins = Origins(attribute, owner, program);
                // The validator demands 'variables' of an expression its parser finds reading or writing them, and
                // 'statements' of one that uses the statement grammar or the extended object model.
                if (program != null && program.UsesVariables) _variables = true;
                if (program != null && program.UsesStatements) _statements = true;
                // Nashorn reads an absent Java property as undefined, and so does the host; the script runs as the source's
                // does, but a read of nothing is usually a mistake in the skin, so it is named (SPEC rule 4).
                if (program != null)
                    foreach (string absent in program.AbsentProperties)
                        _warnings.Add("TICK_SCRIPT_ABSENT_PROPERTY: " + attribute.QualifiedName + " reads '" + absent
                            + "', which the source's object has no property for; it reads undefined there and here");
                return body;
            }

            /// <summary>The source origins of a lowered body's direct calls (<see cref="AttributeOrigins"/>): the element that
            /// holds the attribute, in its own document, and the attribute as the source spells it.</summary>
            private ScriptOrigin Origins(ShimejiSourceAttribute attribute, ShimejiSourceElement owner, DesktopAICompanion.ScriptProgram program)
            {
                return AttributeOrigins(Ref(OwnerDocument(owner), owner), attribute.QualifiedName, attribute.Expression,
                    attribute.QualifiedName + " at " + owner.SourceKey, program);
            }

            /// <summary>The document an attribute-bearing element belongs to: a Behavior, BehaviorReference or Condition is the
            /// behaviour document's, an Action, ActionReference or Animation the action document's.</summary>
            private ShimejiSourceDocument OwnerDocument(ShimejiSourceElement owner)
            {
                return owner.Kind == ShimejiSourceKind.Behavior || owner.Kind == ShimejiSourceKind.BehaviorReference
                    || owner.Kind == ShimejiSourceKind.Condition ? _source.Behaviors : _source.Actions;
            }

            /// <summary>A selection condition as <see cref="SelectionCondition(ShimejiSourceElement)"/> gives it, with the
            /// source origins of its direct calls (none for a literal or an absent one).</summary>
            private string SelectionCondition(ShimejiSourceElement source, out ScriptOrigin origins)
            {
                _lastOrigins = null;
                string condition = SelectionCondition(source);
                origins = _lastOrigins ?? new ScriptOrigin();
                _lastOrigins = null;
                return condition;
            }

            /// <summary>
            /// A pose's Sound, resolved and checked as the source loads it. AnimationBuilder.java:151-156 looks for
            /// sound/<Sound>, then sound/<image set>/<Sound>, and otherwise takes img/<image set>/sound/<Sound> without
            /// looking; SoundLoader.java:21-24 opens it with javax.sound, and any failure there (no file, a format
            /// javax.sound does not read, such as MP3) refuses the image set (AnimationBuilder.java:161-165,
            /// Main.java:478-484). The format is decided from the BYTES, never the name: a RIFF/WAVE the host decodes
            /// (WavFormat, the host's own rule) becomes a named clip; MP3 bytes refuse as the source refuses them; a
            /// WAVE the host's rule rejects refuses by name, unrepaired. That rule reads a clip's sizes as javax.sound
            /// does (pf/sound-limits), so the corpus's two clips with a bad header field (a RIFF size counting its own
            /// header, a block align of 1 for 16-bit mono) are named clips now, their bytes unchanged.
            /// Separator/case aliases share one embedded asset; Mute prefix match sets must remain source-exact.
            /// Volume remains on the pose: the host's runtime cache keys (image set, id, volume), not bytes alone.
            /// </summary>
            private SoundClip Clip(string soundText, ShimejiSourceElement pose)
            {
                SoundClip clip;
                string id = SoundId(soundText);
                SoundSource prior;
                if (_soundSources.TryGetValue(soundText, out prior)) return prior.Clip;
                if (id.Length < 1 || id.Length > 64)
                    Fail(pose, "TICK_SOUND_ID_LIMIT: a normalized Sound id must be 1 to 64 characters in this format");
                // Paths.get(".", "sound", Sound) joins the text under the folder, a leading separator included, and the
                // file system resolves its dot segments as Windows does ("sound/../../x" is outside the install). A
                // candidate that leaves the pack is somewhere this conversion cannot see, so it is passed over as absent;
                // the last, which the source takes without looking, must be inside.
                // Paths.get drops repeated and trailing separators. Preserve case for probing and the old source
                // manifest, while resolving every new spelling before sharing an already loaded canonical asset.
                string relative = SoundRelative(soundText);
                if (relative.Length == 0 || relative.IndexOf(':') >= 0)
                    Fail(pose, "TICK_SOUND_PATH: Sound '" + soundText + "' does not name a file inside the pack");
                string[] candidates = { "sound/" + relative, "sound/" + _member + "/" + relative, "img/" + _member + "/sound/" + relative };
                string path = null;
                foreach (string candidate in candidates)
                {
                    string full = Path.GetFullPath(Path.Combine(_pack, candidate.Replace('/', Path.DirectorySeparatorChar)));
                    bool last = candidate == candidates[2];
                    if (!Inside(_pack, full))
                    {
                        if (last) Fail(pose, "TICK_SOUND_PATH: Sound '" + soundText + "' leaves the pack");
                        continue;
                    }
                    SafeEntry(full);
                    // Review N6 (r4): the source's exists() is true for a directory too, so it takes one (AnimationBuilder.java:
                    // 151-153) and then cannot load it, which refuses the image set.
                    if (File.Exists(full) || Directory.Exists(full) || last) { path = full; break; }
                }
                if (Directory.Exists(path))
                    Fail(pose, "TICK_SOUND_DIRECTORY: Sound '" + soundText + "' names a directory, which the source takes and then cannot load, so it refuses this image set");
                string chosen = Path.GetRelativePath(Path.GetFullPath(_pack), path).Replace('\\', '/');
                if (!File.Exists(path))
                    Fail(pose, "TICK_SOUND_MISSING: Sound '" + soundText + "' names no clip in sound/, sound/<image set>/ or img/<image set>/sound/, so the source refuses this image set");
                if (_clips.TryGetValue(id, out clip))
                {
                    _soundSources.Add(soundText, new SoundSource { Name = soundText, PackPath = chosen, Clip = clip });
                    return clip;
                }
                string reason, decodedSeconds = null;
                byte[] header;
                long length;
                bool decodable;
                DesktopAICompanion.WavFormat.WaveLayout layout;
                using (var stream = File.OpenRead(path))
                {
                    length = stream.Length;
                    decodable = DesktopAICompanion.WavFormat.TryParse(stream, out layout, out reason, out header);
                }
                if (DesktopAICompanion.WavFormat.HasWaveHeader(header))
                {
                    if (!decodable)
                        Fail(pose, "TICK_SOUND_WAV: clip '" + soundText + "' " + reason + ", which the host's WAV rule refuses; no header repair is made");
                    if (layout.HasDataBeforeFormat)
                        Fail(pose, "TICK_SOUND_WAV_CHUNK_ORDER: clip '" + soundText
                            + "' has a data chunk before fmt. Older hosts play that earlier chunk. Export the WAV with fmt before data.");
                    // Decision 70: what the clip decodes to at the mixer format, from the layout the host's one parse
                    // proved (its frames, resampled to the mixer rate, times the mixer channels).
                    long frames = layout.DataLength / Math.Max(1, layout.BlockAlign);
                    long decoded = (long)Math.Ceiling(frames * (double)MixerSampleRate / layout.SampleRate) * MixerChannels;
                    if (decoded > MaximumClipDecodedSamples)
                    {
                        if (!RecoverMissingNext)
                            Fail(pose, "TICK_SOUND_DECODE_LIMIT: clip '" + soundText + "' decodes to " + (frames / (double)layout.SampleRate).ToString("0.0", Invariant)
                                + " s, past the " + (MaximumClipDecodedSamples / MixerChannels / MixerSampleRate) + " s the host decodes; it would stay silent");
                        decodedSeconds = (frames / (double)layout.SampleRate).ToString("0.0", Invariant);
                    }
                }
                else if (DesktopAICompanion.Mp3Format.LooksLikeMp3(header, out reason))
                    Fail(pose, "TICK_SOUND_MP3: clip '" + soundText + "' holds MP3 audio, which the source's javax.sound cannot open, so the source refuses this image set");
                else
                    Fail(pose, "TICK_SOUND_FORMAT: clip '" + soundText + "' is neither a RIFF/WAVE nor MP3; the host plays WAV clips");
                clip = new SoundClip { Id = id, SourceName = soundText, Path = path, Length = length, Layout = layout, DecodedSeconds = decodedSeconds };
                _clips.Add(id, clip);
                _clipOrder.Add(clip);
                _soundSources.Add(soundText, new SoundSource { Name = soundText, PackPath = chosen, Clip = clip });
                return clip;
            }

            private void ValidateMuteSounds()
            {
                foreach (MuteSound mute in _muteSounds)
                    foreach (SoundSource sound in _soundSources.Values.Where(s => s.Used))
                    {
                        if (mute.Attribute.Cache != ShimejiSourceCache.Literal)
                        {
                            if (sound.Name != sound.Clip.Id)
                                Fail(mute.Owner, "TICK_SOUND_MUTE_SCRIPTED: a computed Mute Sound cannot be normalized to clip ids");
                        }
                        // The source's cache keeps the authored Sound spelling and matches its prefix ordinally.
                        // In particular, '/' is not an empty prefix and case folding must not add another match.
                        else if (sound.Name.StartsWith(mute.Attribute.RawValue, StringComparison.Ordinal)
                            != sound.Clip.Id.StartsWith(mute.Prefix, StringComparison.Ordinal))
                            Fail(mute.Owner, "TICK_SOUND_MUTE_MATCH: canonical clip ids change the source match set of Mute Sound '"
                                + mute.Attribute.RawValue + "'");
                    }
            }

            private static string SoundRelative(string text)
            {
                return string.Join("/", text.Replace('\\', '/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries));
            }

            private static string SoundId(string text)
            {
                return SoundRelative(text).ToLowerInvariant();
            }

            /// <summary>A pose's Volume, the clip's gain in dB (AnimationBuilder.java:105, Float.parseFloat, default 0).
            /// The source sets it as the clip's MASTER_GAIN, which throws outside the control's range and so refuses the
            /// image set (grimoire/06 section 3: -80 to +6.02 dB); the host would clamp, so a value outside refuses
            /// here, as does one Float.parseFloat would not read.</summary>
            private static float PoseVolume(ShimejiSourceElement pose)
            {
                string text = Value(pose, "Volume");
                if (text == null) return 0;
                float volume;
                // Review N6 (r4): Float.parseFloat trims as Java's String.trim does, only chars up to U+0020; a no-break
                // space stays and makes the text unreadable, where .NET's Trim would strip it.
                string trimmed = text.Trim(Enumerable.Range(0, 0x21).Select(c => (char)c).ToArray());
                if (!float.TryParse(trimmed, NumberStyles.Float, Invariant, out volume) || float.IsNaN(volume) || float.IsInfinity(volume))
                    Fail(pose, "TICK_SOUND_VOLUME: Volume '" + text + "' is not a number the source reads");
                if (volume < -80f || volume > 6.0206f)
                    Fail(pose, "TICK_SOUND_VOLUME: Volume '" + text + "' dB is outside the gain range the source can set (-80 to 6.02)");
                return volume;
            }

            /// <summary>
            /// pf/sound-limits, under recovery only: the played clips the host can carry, in their order. A clip that decodes
            /// past the host's cap is dropped, then one larger than its per-clip limit, then, while the rest together pass
            /// the document's audio total, the largest left (the earlier id on a tie). The source plays each of them, so
            /// each is a loss, filed by <see cref="DropClip"/>. What is returned is inside every limit CheckAudioLimits
            /// checks, so recovery never emits a clip past them.
            /// </summary>
            private List<SoundClip> CarriedClips(List<SoundClip> clips)
            {
                int clipLimit = DesktopAICompanion.CompanionXmlValidator.MaximumAudioBytesFor(new XmlData.SoundNode { Format = "wav" });
                var carried = new List<SoundClip>();
                foreach (SoundClip clip in clips)
                {
                    if (clip.DecodedSeconds != null)
                        DropClip(clip, "the clip decodes to " + clip.DecodedSeconds + " s, past the " + (MaximumClipDecodedSamples / MixerChannels / MixerSampleRate)
                            + " s the host decodes");
                    else if (clip.Length > clipLimit)
                        DropClip(clip, "the clip is " + clip.Length + " bytes, past the host's per-clip limit of " + clipLimit + " bytes");
                    else carried.Add(clip);
                }
                long total = carried.Sum(c => c.Length);
                while (total > DesktopAICompanion.CompanionXmlValidator.MaximumAudioBytesTotal)
                {
                    SoundClip largest = carried.OrderByDescending(c => c.Length).ThenBy(c => c.Id, StringComparer.Ordinal).First();
                    DropClip(largest, "the member's played clips total " + total + " bytes, past the " + DesktopAICompanion.CompanionXmlValidator.MaximumAudioBytesTotal
                        + " bytes of audio one document may hold, and this clip (" + largest.Length + " bytes) was the largest left");
                    carried.Remove(largest);
                    total -= largest.Length;
                }
                return carried;
            }

            /// <summary>Drop a played clip: every pose that names it loses its sound and volume, and so keeps its timing
            /// and plays nothing, as the host plays a pose with no Sound; the loss is one named residue item.</summary>
            private void DropClip(SoundClip clip, string why)
            {
                foreach (XElement pose in _nodes.SelectMany(n => n.Descendants(Ns + "pose")))
                    if ((string)pose.Attribute("sound") == clip.Id)
                    {
                        pose.SetAttributeValue("sound", null);
                        pose.SetAttributeValue("volume", null);
                    }
                _droppedClips.Add(new ResidueItem { Name = "Sound '" + clip.SourceName + "'", Detail = why + ", so it was dropped; the source plays it,"
                    + " and every pose that names it keeps its timing here and plays no sound (policy:sound-clip-dropped)" });
            }

            /// <summary>
            /// The host's audio limits, by name (review item 10, r4). Each clip is compared with the limit the host's own
            /// CompanionXmlValidator.MaximumAudioBytesFor gives a sound that declares a format, as every clip written here
            /// declares "wav" (MaximumDeclaredAudioBytesPerSound; an undeclared sound would get MaximumAudioBytesPerSound),
            /// and the clips together with MaximumAudioBytesTotal: bound constants, so a host that raises a limit is
            /// followed with no converter change. The comparison is direct, so the refusal names the clip or the total
            /// whatever else the validator would report first; through the validator's first error, a member whose
            /// document failed earlier on something else reached the pack API with an unnamed size refusal.
            /// </summary>
            private void CheckAudioLimits(List<SoundClip> clips)
            {
                if (clips.Count == 0) return;
                SoundClip largest = clips.OrderByDescending(c => c.Length).First();
                int perClip = DesktopAICompanion.CompanionXmlValidator.MaximumAudioBytesFor(new XmlData.SoundNode { Format = "wav" });
                if (largest.Length > perClip)
                    throw new InvalidDataException("TICK_SOUND_CLIP_LIMIT: the host refuses clip '" + largest.SourceName + "' (" + largest.Length
                        + " bytes) as larger than its per-clip limit of " + perClip + " bytes: " + _member);
                long total = clips.Sum(c => c.Length);
                if (total > DesktopAICompanion.CompanionXmlValidator.MaximumAudioBytesTotal)
                    throw new InvalidDataException("TICK_SOUND_DOCUMENT_LIMIT: the host refuses the member's " + clips.Count + " clips (" + total
                        + " bytes) as more audio than one document may hold: " + _member);
            }

            // The two passes may see different files. Allocate only the admitted byte count and check the reopened
            // clip's length and decoded layout before embedding it. File.OpenRead excludes writers on Windows.
            private static string EmbedClip(SoundClip clip)
            {
                if (clip.DecodedSeconds != null)
                    throw new InvalidDataException("TICK_SOUND_DECODE_LIMIT: clip '" + clip.SourceName + "' exceeds the decode limit");
                return EncodeAdmittedWave(clip.Path, clip.SourceName, clip.Length, clip.Layout);
            }

            /// <summary>
            /// The value the source's reader makes of NaN for <paramref name="parameter"/> of <paramref name="action"/>, or
            /// null when no reader this pass can cite fixes it. TargetX and TargetY of a Move are read as
            /// <c>eval(..., Number.class, ...).intValue()</c> (Move.java:147-154) and of an embedded Jump the same way
            /// (Jump.java:103-110): ActionBase.eval casts the script's Double (ActionBase.java:218-230), and Java narrows NaN
            /// to the int 0 (JLS 5.1.3), so the companion targets 0. Every other reader (a double, a boolean, a string, or a
            /// subclass this pass has not read) is not claimed.
            /// </summary>
            private string NaNReading(string parameter, ShimejiSourceElement action)
            {
                if (action == null || (parameter != "TargetX" && parameter != "TargetY")) return null;
                string type = ActionType(action);
                if (type == "Move") return "0";
                if (type == "Embedded" && Value(action, "Class") == "com.group_finity.mascot.action.Jump") return "0";
                return null;
            }

            // A script-global write under either spelling, or a free use of the English name in the source,
            // can make the two names independently visible. Leave such coordinates to the ordinary parser.
            private void NoteCoordinateConflicts(string expression)
            {
                if (_source.Actions.Schema != ShimejiSourceSchema.Japanese) return;
                foreach (string key in Coordinates)
                {
                    string local = ShimejiParser.SchemaString(_source.Actions.Schema, key);
                    if (!expression.Contains(local) && !expression.Contains(key)) continue;
                    string body = BeanProperties(expression);
                    List<DesktopAICompanion.SafeScript.Token> tokens;
                    DesktopAICompanion.ScriptProgram program;
                    string error;
                    if (!DesktopAICompanion.SafeScript.Lexer.TryLex(body, out tokens, out error)
                        || !DesktopAICompanion.SafeScript.TryParse(body, name => true, out program, out error)
                        || program == null || program.Globals.Contains(local))
                    {
                        _coordinateConflicts.Add(key);
                        continue;
                    }
                    for (int i = 0; i < tokens.Count; i++)
                        if (BareName(tokens, i, key)) _coordinateConflicts.Add(key);
                }
            }

            private static bool BareName(List<DesktopAICompanion.SafeScript.Token> tokens, int i, string name)
            {
                return tokens[i].Kind == DesktopAICompanion.SafeScript.TokenKind.Name && tokens[i].Text == name
                    && (i == 0 || tokens[i - 1].Kind != DesktopAICompanion.SafeScript.TokenKind.Op || tokens[i - 1].Text != ".");
            }

            private string BindAnimationCoordinates(string body, ShimejiSourceElement action)
            {
                if (_source.Actions.Schema != ShimejiSourceSchema.Japanese) return body;
                foreach (string key in Coordinates)
                {
                    string local = ShimejiParser.SchemaString(_source.Actions.Schema, key);
                    if (!body.Contains(local) || _coordinateConflicts.Contains(key)) continue;
                    // ActionBuilder.createVariables stores the authored names. Translation is valid only when
                    // the source coordinate exists on every entry and no caller binds another spelling to this slot.
                    if (key == "FootX")
                    {
                        // Dragged.java publishes its schema's FootX immediately before selecting the animation.
                        // TickDragged.Tick publishes the same value as FootX at that same point.
                        if (ActionType(action) != "Embedded" || LiteralRaw(action, "Class") != "com.group_finity.mascot.action.Dragged") continue;
                    }
                    else if (!EveryCallerBindsCoordinate(action, key, local)) continue;
                    List<DesktopAICompanion.SafeScript.Token> tokens;
                    string error;
                    if (!DesktopAICompanion.SafeScript.Lexer.TryLex(body, out tokens, out error)) continue;
                    var result = new StringBuilder(body.Length);
                    int start = 0;
                    for (int i = 0; i < tokens.Count; i++)
                    {
                        if (!BareName(tokens, i, local)) continue;
                        result.Append(body, start, tokens[i].Offset - start).Append(key);
                        start = tokens[i].Offset + local.Length;
                    }
                    if (start != 0) body = result.Append(body, start, body.Length - start).ToString();
                }
                return body;
            }

            private bool EveryCallerBindsCoordinate(ShimejiSourceElement action, string key, string local)
            {
                ShimejiSourceAttribute own = action.Attribute(key);
                if (own != null && own.QualifiedName != local) return false;
                List<ShimejiSourceElement> callers;
                string target = _nestedNames.ContainsKey(action) ? null : LiteralRaw(action, "Name");
                if (target == null || !_coordinateCallers.TryGetValue(target, out callers)) return own != null;
                foreach (ShimejiSourceElement caller in callers)
                {
                    ShimejiSourceAttribute binding = caller.Attribute(key) ?? own;
                    if (binding == null || binding.QualifiedName != local) return false;
                }
                return true;
            }

            private string BindSelectionConstants(string text, ShimejiSourceElement owner)
            {
                // The host parses header constants as typed literals. Inlining a *quoted* source value preserves
                // the source's string comparisons and coercions even for "07", "false", and script-looking text.
                // Use the parser's tokens so a member or a word inside a quoted string retains its own meaning.
                List<DesktopAICompanion.SafeScript.Token> tokens;
                string error;
                if (text.Length > DesktopAICompanion.SafeScript.MaximumLength
                    || !DesktopAICompanion.SafeScript.Lexer.TryLex(text, out tokens, out error))
                    return text; // The ordinary parser supplies the named refusal.
                var result = new StringBuilder(text.Length);
                int start = 0;
                for (int i = 0; i < tokens.Count; ++i)
                {
                    var token = tokens[i];
                    string value;
                    if (token.Kind != DesktopAICompanion.SafeScript.TokenKind.Name || !_selectionConstants.TryGetValue(token.Text, out value)
                        || (i > 0 && tokens[i - 1].Kind == DesktopAICompanion.SafeScript.TokenKind.Op && tokens[i - 1].Text == "."))
                        continue;
                    if ((value != null && value.Length > DesktopAICompanion.SafeScript.MaximumLength)
                        || result.Length > DesktopAICompanion.SafeScript.MaximumLength)
                        Fail(owner, "TICK_SELECTION_CONSTANT_LIMIT: the condition exceeds the expression length limit");
                    result.Append(text, start, token.Offset - start);
                    result.Append(JsonSerializer.Serialize(value));
                    start = token.Offset + token.Text.Length;
                }
                return start == 0 ? text : result.Append(text, start, text.Length - start).ToString();
            }

            /// <summary>A Behavior, BehaviorReference, Condition or Animation selection condition: a literal boolean as
            /// before, or a script body written as the when with no cache (grimoire/06 4.3: parsed afresh per check).</summary>
            private string SelectionCondition(ShimejiSourceElement source)
            {
                ShimejiSourceAttribute attribute = source.Attribute("Condition");
                if (attribute == null) return null;
                if (attribute.Cache != ShimejiSourceCache.Literal) return Script(attribute, source, SelectionScope);
                string value = attribute.RawValue;
                if (value != "true" && value != "false") Fail(source, "only literal boolean selection conditions are lowered yet");
                return value;
            }

            /// <summary>The conjunction an edge carries must itself fit the grammar's limits (length, tokens, depth),
            /// which its separately checked parts can each meet while the whole does not.</summary>
            private string CheckedCombine(string first, string second, ShimejiSourceElement source)
            {
                string combined = Combine(first, second);
                if (combined == null || (first == null) || (second == null)) return combined;
                DesktopAICompanion.ScriptProgram program;
                string error;
                if (!DesktopAICompanion.SafeScript.TryParse(combined, SelectionScope, out program, out error))
                    Fail(source, "TICK_EXPRESSION_UNSUPPORTED combined Condition: " + error);
                return combined;
            }

            /// <summary>Whether a grid satisfies every limit the host's validator puts on a sheet: each side within
            /// SpriteSheetBuilder.MaxSheetDimension, each axis within MaxTilesPerAxis tiles, and at most
            /// SpriteSheetBuilder.MaxTiles tiles in all (CompanionXmlValidator's tile checks).</summary>
            private static bool SheetFits(int tilesX, int tilesY, int width, int height)
            {
                return tilesX >= 1 && tilesY >= 1 && tilesX <= MaxTilesPerAxis && tilesY <= MaxTilesPerAxis
                    && (long)tilesX * tilesY <= SpriteSheetBuilder.MaxTiles
                    && (long)tilesX * width <= SpriteSheetBuilder.MaxSheetDimension && (long)tilesY * height <= SpriteSheetBuilder.MaxSheetDimension;
            }

            private byte[] Composite(out int anchorX, out int anchorY, out int tilesX, out int tilesY, out List<SheetPage> pages)
            {
                pages = null;
                if (_frames.Count == 0) throw new InvalidDataException("Tick member needs at least one visible pose: " + _member);
                int width = _frames.Max(frame => frame.Width), height = _frames.Max(frame => frame.Height);
                // The host's TICK cap (768), not the classic one: the host validator grades this sheet as a tick companion's.
                if (width < 1 || height < 1 || width > SpriteSheetBuilder.MaxTickCell || height > SpriteSheetBuilder.MaxTickCell)
                    throw new InvalidDataException("Tick sheet requires cells outside 1.." + SpriteSheetBuilder.MaxTickCell + "; this lowering never rescales source geometry.");
                anchorX = _frames[0].X; anchorY = _frames[0].Y;
                tilesX = (int)Math.Ceiling(Math.Sqrt(_frames.Count));
                tilesY = (_frames.Count + tilesX - 1) / tilesX;
                // The near-square grid is this lowering's choice, not the source's, which loads each image on its own.
                // When it does not fit the host's sheet (303 cells 256 wide need 18 columns, 4608 pixels, where 16
                // columns of 19 rows fit), the sheet takes as many columns as fit, within the validator's 256 per axis
                // (CompanionXmlValidator's tile counts), and the rows that needs; only a member no grid fits refuses. A
                // member the near-square grid fits keeps it, so its sheet is unchanged.
                if (!SheetFits(tilesX, tilesY, width, height))
                {
                    // Review N3: of the grids that satisfy every host limit (SheetFits), the one with the fewest cells, then
                    // the fewest columns. A widest-first choice could pass the sides and break the tile count: 1000 cells of
                    // 17 x 129 went 240 x 5, 1200 tiles, where 40 x 25 fits.
                    int bestX = 0, bestY = 0;
                    for (int x = 1; x <= Math.Min(_frames.Count, MaxTilesPerAxis); x++)
                    {
                        int y = (_frames.Count + x - 1) / x;
                        if (SheetFits(x, y, width, height) && (bestX == 0 || (long)x * y < (long)bestX * bestY)) { bestX = x; bestY = y; }
                    }
                    if (bestX == 0)
                    {
                        // grimoire/06 section 3, feature 'pages': no one grid holds the member, and the source loads each
                        // image on its own, so its frames go on pages of their own size instead (PagedComposite).
                        pages = PagedComposite(width, height);
                        SheetPage first = pages[0];
                        pages.RemoveAt(0);
                        anchorX = _frames[0].X; anchorY = _frames[0].Y;
                        tilesX = first.TilesX;
                        tilesY = first.TilesY;
                        return first.Png;
                    }
                    tilesX = bestX;
                    tilesY = bestY;
                }
                return RenderPage(Enumerable.Range(0, _frames.Count).ToList(), tilesX, tilesY, width, height);
            }

            /// <summary>
            /// The frames on pages (grimoire/06 section 3): one page per frame size, in the order the sizes first appear,
            /// so every cell IS its frame and every pose shows its whole cell, drawn from the top-left as before; a size
            /// with more frames than one page holds continues on the next. Each page's grid is the fewest cells, then the
            /// fewest columns, that fit the host's sheet (SheetFits). The frames are renumbered in page order, and every
            /// pose's frame and right with them, so the parity map's frames (image, anchor, size) still describe the poses
            /// that show them; no pixel, size or anchor changes. Refused by name when the pages need more pixels than the
            /// host's paged budget (TICK_SHEET_BUDGET).
            /// </summary>
            private List<SheetPage> PagedComposite(int largestWidth, int largestHeight)
            {
                var order = new List<int>();
                var layout = new List<Tuple<List<int>, int, int, int, int>>();
                long pixels = 0;
                foreach (var size in Enumerable.Range(0, _frames.Count).GroupBy(i => new { _frames[i].Width, _frames[i].Height }))
                {
                    int w = size.Key.Width, h = size.Key.Height;
                    int perPage = Math.Min(Math.Min(SpriteSheetBuilder.MaxSheetDimension / w, MaxTilesPerAxis)
                        * Math.Min(SpriteSheetBuilder.MaxSheetDimension / h, MaxTilesPerAxis), SpriteSheetBuilder.MaxTiles);
                    List<int> members = size.ToList();
                    for (int start = 0; start < members.Count; start += perPage)
                    {
                        List<int> chunk = members.Skip(start).Take(perPage).ToList();
                        int bestX = 0, bestY = 0;
                        for (int x = 1; x <= Math.Min(chunk.Count, MaxTilesPerAxis); x++)
                        {
                            int y = (chunk.Count + x - 1) / x;
                            if (SheetFits(x, y, w, h) && (bestX == 0 || (long)x * y < (long)bestX * bestY)) { bestX = x; bestY = y; }
                        }
                        layout.Add(Tuple.Create(chunk, bestX, bestY, w, h));
                        order.AddRange(chunk);
                        // A page's trailing cells are empty and never shown, but the host stages them, so they count.
                        pixels += (long)bestX * w * bestY * h;
                        // The empty cells number on too: the next page starts after them.
                        for (int pad = chunk.Count; pad < bestX * bestY; pad++) order.Add(-1);
                    }
                }
                // More cells than the host holds (only a page's empty trailing cells can add any) is left to the host's
                // validator, which every emitted member passes before anything is written: it refuses "too many tiles".
                if (pixels > DesktopAICompanion.CompanionXmlValidator.MaximumPagedPixels)
                    throw new InvalidDataException("TICK_SHEET_BUDGET: " + _frames.Count + " frames of up to " + largestWidth + " x " + largestHeight
                        + " need " + pixels + " pixels on pages, past the host's paged budget of "
                        + DesktopAICompanion.CompanionXmlValidator.MaximumPagedPixels + ".");
                // Renumber: old frame index -> its tile in page order.
                var renumber = new Dictionary<int, int>();
                for (int tile = 0; tile < order.Count; tile++) if (order[tile] >= 0) renumber.Add(order[tile], tile);
                var pages = new List<SheetPage>();
                foreach (var page in layout)
                    pages.Add(new SheetPage { TilesX = page.Item2, TilesY = page.Item3,
                        Png = RenderPage(page.Item1, page.Item2, page.Item3, page.Item4, page.Item5) });
                foreach (XElement pose in _nodes.SelectMany(n => n.Descendants(Ns + "pose")))
                {
                    int frame = (int)pose.Attribute("frame");
                    if (frame >= 0) pose.SetAttributeValue("frame", renumber[frame]);
                    XAttribute right = pose.Attribute("right");
                    if (right != null) right.Value = renumber[(int)right].ToString(Invariant);
                }
                var frames = new Frame[order.Count];
                foreach (KeyValuePair<int, int> moved in renumber) frames[moved.Value] = _frames[moved.Key];
                // Empty cells have no frame: the map lists the shown frames only, each under its new index.
                _pagedFrames = frames;
                foreach (string key in _frameIds.Keys.ToList()) _frameIds[key] = renumber[_frameIds[key]];
                return pages;
            }

            /// <summary>A grid of <paramref name="tilesX"/> by <paramref name="tilesY"/> cells of the given size holding
            /// <paramref name="frames"/> in order, each at its cell's top-left, as a PNG.</summary>
            private byte[] RenderPage(List<int> frames, int tilesX, int tilesY, int width, int height)
            {
                if (BeforeRenderForSelfTest != null) BeforeRenderForSelfTest(_member);
                using (var sheet = new Bitmap(tilesX * width, tilesY * height, PixelFormat.Format32bppArgb))
                {
                    BitmapData destination = sheet.LockBits(new Rectangle(0, 0, sheet.Width, sheet.Height),
                        ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        var blank = new byte[checked(sheet.Width * 4)];
                        for (int y = 0; y < sheet.Height; y++)
                            Marshal.Copy(blank, 0, IntPtr.Add(destination.Scan0, checked(y * destination.Stride)), blank.Length);
                        for (int i = 0; i < frames.Count; i++)
                        {
                            Frame frame = _frames[frames[i]];
                            int tile = i, columns = tilesX;
                            // N-tick-decode-predecode-residual-01 (3): the reread is admitted by its declared size too, and the only size
                            // it may declare is the one the first read measured and the layout and the paged budget were planned on. A
                            // file replaced between the two reads was decoded here in full before CopyPixels compared what it held.
                            ReadSprite(frame.Path, bitmap => CopyPixels(bitmap, destination, (tile % columns) * width, (tile / columns) * height,
                                frame.Width, frame.Height), null, null, (declaredWidth, declaredHeight) =>
                            {
                                if (declaredWidth != frame.Width || declaredHeight != frame.Height)
                                    throw new InvalidDataException("TICK_SPRITE_CHANGED: sprite '" + frame.Image + "' was measured " + frame.Width + " x "
                                        + frame.Height + " and now declares " + declaredWidth + " x " + declaredHeight
                                        + "; it changed during the conversion, so it was not decoded again. Convert again.");
                            });
                        }
                    }
                    finally { sheet.UnlockBits(destination); }
                    using (var output = new MemoryStream())
                    {
                        sheet.Save(output, ImageFormat.Png);
                        return output.ToArray();
                    }
                }
            }

            private string Ref(ShimejiSourceDocument document, ShimejiSourceElement source)
            { return _member + "|" + document.PackRelativePath.Replace('\\', '/') + "|" + source.SourceElementPath; }
        }

        private static XElement E(string name, params object[] content) { return new XElement(Ns + name, content); }
        private static XElement Node(int id, string name, XElement kind)
        {
            return E("animation", new XAttribute("id", id), E("name", name),
                E("start", E("x", "0"), E("y", "0"), E("interval", "40")),
                E("end", E("x", "0"), E("y", "0"), E("interval", "40")),
                kind, E("sequence", new XAttribute("repeat", "0"), new XAttribute("repeatfrom", 0)));
        }
        private static XElement Edge(int id, int weight, string condition, ScriptOrigin origins = null)
        {
            var edge = E("next", new XAttribute("probability", weight), id);
            if (condition != null) edge.Add(new XAttribute("when", condition));
            if (origins != null) edge.AddAnnotation(origins);
            return edge;
        }

        /// <summary>CONTRACT v1.5 12.1's direct calls in a source script: a zero-argument call to the non-computed member
        /// random of the global Math, a Math no '.' precedes. Counted on the text's tokens, so whitespace between them does
        /// not change a call and a string holding the text contributes none. -1 when the text does not lex.</summary>
        internal static int SourceDirectCalls(string expression)
        {
            List<DesktopAICompanion.SafeScript.Token> tokens;
            string error;
            if (expression == null || !DesktopAICompanion.SafeScript.Lexer.TryLex(expression, out tokens, out error)) return -1;
            int calls = 0;
            for (int i = 0; i + 4 < tokens.Count; i++)
                if (TokenIs(tokens[i], DesktopAICompanion.SafeScript.TokenKind.Name, "Math")
                    && (i == 0 || !TokenIs(tokens[i - 1], DesktopAICompanion.SafeScript.TokenKind.Op, "."))
                    && TokenIs(tokens[i + 1], DesktopAICompanion.SafeScript.TokenKind.Op, ".")
                    && TokenIs(tokens[i + 2], DesktopAICompanion.SafeScript.TokenKind.Name, "random")
                    && TokenIs(tokens[i + 3], DesktopAICompanion.SafeScript.TokenKind.Op, "(")
                    && TokenIs(tokens[i + 4], DesktopAICompanion.SafeScript.TokenKind.Op, ")"))
                    calls++;
            return calls;
        }

        private static bool TokenIs(DesktopAICompanion.SafeScript.Token token, DesktopAICompanion.SafeScript.TokenKind kind, string text)
        { return token.Kind == kind && token.Text == text; }

        /// <summary>
        /// CONTRACT v1.5 12.1 and 12.2: the source origin of each direct call of a lowered body, numbered from 1 in the
        /// attribute's own source order, calls a branch skips at run time included. Every rewrite between the source text and
        /// the body keeps an attribute's direct calls one for one and in order (BeanProperties, BindAnimationCoordinates and
        /// BindSelectionConstants rewrite names and getters; NaNLowering refuses to drop a draw), so the k-th direct call of
        /// the body is the k-th of the source. That is checked rather than assumed: the source text's own direct calls are
        /// counted (<see cref="SourceDirectCalls"/>), and a different count is a defect the map writer refuses with.
        /// </summary>
        internal static ScriptOrigin AttributeOrigins(string refKey, string attribute, string sourceExpression, string where,
            DesktopAICompanion.ScriptProgram program)
        {
            var origins = new ScriptOrigin();
            int emitted = program == null ? 0 : program.RandomSites.Count;
            int source = SourceDirectCalls(sourceExpression);
            if (source != emitted)
                origins.Defect = where + " has " + source + " direct Math.random() calls in its source text and " + emitted + " in its lowered body";
            for (int k = 1; k <= emitted; k++)
                origins.Calls.Add(new CallOrigin { RefKey = refKey, Attribute = attribute, Ordinal = k });
            return origins;
        }

        /// <summary>
        /// One scriptDrawSites row (CONTRACT v1.5 12.2), or null for an expression with no direct call: the slot, the emitted
        /// text and cache, and per direct call its ordinal, the UTF-16 offset of its Math token in the emitted text (the
        /// host parser's RandomSites, read with that same parser) and its source origin. The origins must be exactly one per
        /// direct call, carry no defect, form for each (source refKey, attribute) one contiguous block numbered from 1 and
        /// name <paramref name="member"/>; anything else refuses the map by name (TICK_MAP_SCRIPT_PROVENANCE). The host
        /// verifies the same rows against its own compiled programs; these checks keep a lowering that lost an origin from
        /// writing a map at all.
        /// </summary>
        internal static Dictionary<string, object> ScriptSiteRow(string member, string slot, string text, string cache, ScriptOrigin origin)
        {
            DesktopAICompanion.ScriptProgram program;
            string error;
            if (!DesktopAICompanion.SafeScript.TryParse(text, name => true, out program, out error))
                throw ScriptProvenance("the expression at " + slot + " does not parse: " + error);
            IReadOnlyList<int> sites = program.RandomSites;
            if (origin != null && origin.Defect != null) throw ScriptProvenance(origin.Defect + " (" + slot + ")");
            int claimed = origin == null ? 0 : origin.Calls.Count;
            if (claimed != sites.Count)
                throw ScriptProvenance(slot + " has " + sites.Count + " direct calls and " + claimed + " source origins");
            if (sites.Count == 0) return null;
            CheckSourceBlocks(member, slot, origin.Calls);
            var calls = new List<object>();
            for (int i = 0; i < sites.Count; i++)
            {
                CallOrigin call = origin.Calls[i];
                calls.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "ordinal", i + 1 }, { "emittedOffset", sites[i] }, { "sourceRefKey", call.RefKey },
                    { "sourceAttribute", call.Attribute }, { "sourceOrdinal", call.Ordinal },
                });
            }
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "slot", slot }, { "emittedValue", text }, { "emittedCache", cache }, { "calls", calls },
            };
        }

        /// <summary>CONTRACT v1.5 12.2: within a slot, each (source refKey, attribute) pair's calls are one contiguous block
        /// whose source ordinals are 1 to its length, and every refKey names the member.</summary>
        private static void CheckSourceBlocks(string member, string slot, List<CallOrigin> calls)
        {
            var finished = new HashSet<string>(StringComparer.Ordinal);
            string open = null;
            int next = 0;
            foreach (CallOrigin call in calls)
            {
                if (call.RefKey == null || !call.RefKey.StartsWith(member + "|", StringComparison.Ordinal))
                    throw ScriptProvenance(slot + " has a call whose source refKey does not name member " + member);
                if (string.IsNullOrEmpty(call.Attribute))
                    throw ScriptProvenance(slot + " has a call whose source attribute is empty");
                string block = call.RefKey + "\n" + call.Attribute;
                if (block != open)
                {
                    if (open != null) finished.Add(open);
                    if (finished.Contains(block))
                        throw ScriptProvenance(slot + ": the calls of " + call.Attribute + " at " + call.RefKey + " are not one contiguous block");
                    open = block;
                    next = 1;
                }
                if (call.Ordinal != next++)
                    throw ScriptProvenance(slot + ": the calls of " + call.Attribute + " at " + call.RefKey + " are not numbered from 1 in order");
            }
        }

        private static InvalidDataException ScriptProvenance(string reason)
        {
            return new InvalidDataException("TICK_MAP_SCRIPT_PROVENANCE: " + reason);
        }
        /// <summary>Java's <c>String.equalsIgnoreCase</c> (String.regionMatches with ignoreCase): equal lengths, and each
        /// pair of UTF-16 units equal, or equal upper-cased, or equal lower-cased after upper-casing. .NET's invariant
        /// casing leaves the dotless i (U+0131) and the dotted capital I (U+0130) unmapped where Java's Character maps
        /// them to I and i, so those two are mapped here; so "Ellıpse" is an Ellipse in both. Not OrdinalIgnoreCase,
        /// which compares upper-cased units only.</summary>
        private static bool JavaEqualsIgnoreCase(string value, string other)
        {
            if (value == null || other == null || value.Length != other.Length) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char a = value[i], b = other[i];
                if (a == b) continue;
                char upperA = JavaUpper(a), upperB = JavaUpper(b);
                if (upperA == upperB || JavaLower(upperA) == JavaLower(upperB)) continue;
                return false;
            }
            return true;
        }
        private static char JavaUpper(char c) { return c == (char)0x131 ? 'I' : char.ToUpperInvariant(c); }
        private static char JavaLower(char c) { return c == (char)0x130 ? 'i' : char.ToLowerInvariant(c); }
        /// <summary>Java's <c>trim().length() == 0</c>: every character at or below U+0020 (TickAction.IsJavaBlank).</summary>
        private static bool JavaBlank(string value)
        {
            foreach (char c in value) if (c > ' ') return false;
            return true;
        }
        private static bool IsMemberParameter(string name)
        { return name == "BornMascot" || name == "TransformMascot"; }
        internal static string EncodeAdmittedWave(string path, string sourceName, long admittedLength,
            DesktopAICompanion.WavFormat.WaveLayout admittedLayout)
        {
            SafeEntry(path);
            using (var stream = File.OpenRead(path))
            {
                if (stream.Length != admittedLength)
                    throw new InvalidDataException("TICK_SOUND_CHANGED: clip '" + sourceName + "' changed size during conversion");
                byte[] bytes = new byte[checked((int)admittedLength)];
                stream.ReadExactly(bytes, 0, bytes.Length);
                DesktopAICompanion.WavFormat.WaveLayout current;
                string reason;
                if (!DesktopAICompanion.WavFormat.TryParse(bytes, out current, out reason) || !current.Equals(admittedLayout))
                    throw new InvalidDataException("TICK_SOUND_CHANGED: clip '" + sourceName + "' changed audio format or sample layout during conversion");
                return Convert.ToBase64String(bytes);
            }
        }

        private static string Hash(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>The same digest as <see cref="Hash"/> of the file's bytes, read as a stream (review of 52fe1fab: the
        /// source identity no longer holds a whole clip or sprite in memory to hash it).</summary>
        private static string HashFile(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
        private static IEnumerable<ShimejiSourceAttribute> Attributes(ShimejiSourceElement source)
        {
            foreach (ShimejiSourceAttribute attribute in source.Attributes)
            {
                if (attribute.IsNamespaceDeclaration) continue;
                if (attribute.SchemaKey == null) Fail(source, "unrecognised source attribute '" + attribute.QualifiedName + "'");
                // A ${} or #{} value is judged where it is used: a parameter or binding lowers it (Parameter), a
                // selection or Animation condition writes it as a when, and every other attribute reads it as
                // literal text (Value).
                yield return attribute;
            }
        }
        /// <summary>
        /// An information document (info.xml). Main loads it as one more configuration document, after the action and
        /// behaviour ones (Main.java:420-438), and Configuration.load takes four kinds of root child from it
        /// (Configuration.java:64-99): Constant, ActionList and BehaviourList, which would join the member's
        /// configuration and which this lowering does not merge, so each refuses by name; and Information, whose Name,
        /// PreviewImage, SplashImage(s) and Artist/Scripter/Commissioner/Support credits (Configuration.java:133-172)
        /// only the image-set chooser and the information window read (ImageSetChooser.java:189-195,
        /// InformationWindow.java:73-192, Main.java:307 and 1556 deciding whether to show that window). No mascot reads
        /// them, so they have no runtime effect and nothing is written for them. Any other root child is never read.
        /// The one runtime effect of the document is its schema, which becomes the configuration's (RuntimeSchema).
        /// </summary>
        private static void CheckInformation(ShimejiSourceDocument information)
        {
            CheckRoot(information.Root);
            foreach (ShimejiSourceElement child in information.Root.Children)
                if (child.SchemaKey == "Constant" || child.SchemaKey == "ActionList" || child.SchemaKey == "BehaviourList")
                    Fail(child, "TICK_INFORMATION_CONFIGURATION: the source loads this " + child.SchemaKey
                        + " from the information document as configuration, which this lowering does not merge");
        }

        /// <summary>A configuration document's root element. The source reads none of its attributes: Configuration.load
        /// only asks the root for its children (hasChild, selectChildren; Configuration.java:41-102), and Main hands it the
        /// document element and nothing else (Main.java:371, 418, 437). So a root attribute, such as the schema-location
        /// pair the stock configuration's root carries, is ignored here exactly as there, and writes nothing. Its direct
        /// text is not read either (see Check). The method does nothing; it is kept, with its call sites, as the anchor
        /// of the mutation cases that put a root check back (review F-008-A).</summary>
        private static void CheckRoot(ShimejiSourceElement root)
        {
            // Nothing on a configuration root is read: not its attributes, not its text.
        }
        // A member call with no arguments to a JavaBean getter: ".getScreen()", ".isLookRight()".
        private static readonly Regex BeanGetter = new Regex(@"\.\s*(?:get|is)([A-Z][A-Za-z0-9_]*)\s*\(\s*\)");

        /// <summary>
        /// A script with each zero-argument JavaBean getter call written as the property it reads, outside string
        /// literals: "mascot.environment.getScreen().bottom" is "mascot.environment.screen.bottom". Nashorn's bean
        /// linkage evaluates both forms with the same call (a property of a Java object is its getX or isX method), and
        /// the host's object model is that bean surface (grimoire/06 section 6), so the two read the same value. The
        /// property is spelt as java.beans.Introspector.decapitalize spells it ("getIE" is "IE"). A getter the host does
        /// not model is still refused by the grammar, under its property name. A script with no such call is unchanged.
        /// </summary>
        private static string BeanProperties(string script)
        {
            var result = new StringBuilder(script.Length);
            int start = 0;
            for (int i = 0; i <= script.Length; i++)
            {
                bool end = i == script.Length;
                char c = end ? '\0' : script[i];
                if (end || c == '\'' || c == '"')
                {
                    result.Append(BeanGetter.Replace(script.Substring(start, i - start), m => "." + Decapitalize(m.Groups[1].Value)));
                    if (end) break;
                    int close = i + 1;
                    while (close < script.Length && script[close] != c) close += script[close] == '\\' ? 2 : 1;
                    close = Math.Min(close + 1, script.Length);
                    result.Append(script, i, close - i);
                    i = close - 1;
                    start = close;
                }
            }
            return result.ToString();
        }

        private static string Decapitalize(string name)
        {
            if (name.Length > 1 && char.IsUpper(name[0]) && char.IsUpper(name[1])) return name;
            return char.ToLowerInvariant(name[0]) + name.Substring(1);
        }

        // SafeScript.Lexer starts a name at a letter, '_' or '$' and also permits decimal digits after it.
        private const string IdentifierPattern = @"[\p{L}_$][\p{L}\p{Nd}_$]*";
        private static readonly Regex ScriptToken = new Regex(IdentifierPattern);
        private static readonly Regex Identifier = new Regex(@"\A" + IdentifierPattern + @"\z");
        // Names a custom variable may not take: the grammar's own words (and, in IsCustom, the prefix of the parameters
        // this emitter generates for scripted Animation Conditions); and the names of the script engine's global object,
        // which a script's free name resolves to ahead of the action's variables (one engine, Script.java:19, evaluated
        // against the variable map, :65; review F-1e06-A): ECMAScript 5.1's globals (section 15.1, with escape and
        // unescape from B.2) and Nashorn's own (print, load, the Java access objects and package roots, the typed
        // arrays). An attribute of one of these names is not carried, so a script reading it refuses by name.
        private static readonly HashSet<string> ReservedNames = Set("mascot Math true false null "
            // N-bd-parity-recheck-05: the pinned JDK 8 DraftBridgeProbe measures explicit engine/context bindings
            // as custom scalars, so finite decimal literal bindings may be carried. ScopeFor requires an action declaration or bindings on every
            // invocation path before a script can read them; a union of some binders would admit unmodelled global
            // objects on the other paths. arguments stays a global object even when bound and must remain reserved.
            + "arguments "
            + "NaN Infinity undefined eval parseInt parseFloat isNaN isFinite decodeURI decodeURIComponent encodeURI "
            + "encodeURIComponent escape unescape Object Function Array String Boolean Number Date RegExp JSON Error "
            + "EvalError RangeError ReferenceError SyntaxError TypeError URIError "
            + "print load loadWithNewGlobal exit quit Java JavaImporter JSAdapter Packages java javax javafx com edu net org "
            + "ArrayBuffer DataView Int8Array Uint8Array Uint8ClampedArray Int16Array Uint16Array Int32Array Uint32Array "
            + "Float32Array Float64Array");

        /// <summary>
        /// An attribute the schema does not name, on an Action, ActionReference, Behavior or BehaviorReference, is a
        /// variable of the source's action map all the same: ActionBuilder puts EVERY attribute of the action and every
        /// incoming parameter into it (ActionBuilder.java:56, 171-179), ActionRef passes its own attributes in, and a
        /// behaviour passes its extra attributes (BehaviorBuilder.java:72-78). The stock configuration binds one
        /// (a "Gap" its sibling TargetX script reads). Such a custom variable is lowered under its source name when that
        /// name is a plain identifier the format can carry: not namespace-qualified, not a parameter or local the host
        /// reads (an English Duration in a Japanese document is an inert variable to the source but the duration to the
        /// host, so it stays refused), and not a word of the grammar.
        /// </summary>
        private static bool IsCustom(ShimejiSourceAttribute attribute)
        {
            return attribute.SchemaKey == null && !attribute.IsNamespaceDeclaration && attribute.Prefix == ""
                && string.IsNullOrEmpty(attribute.NamespaceName) && Identifier.IsMatch(attribute.SourceName)
                && Array.IndexOf(ShimejiFormatValidator.KnownParameters, attribute.SourceName) < 0
                && Array.IndexOf(ShimejiFormatValidator.Locals, attribute.SourceName) < 0
                && !ReservedNames.Contains(attribute.SourceName)
                && !attribute.SourceName.StartsWith("AnimationCondition", StringComparison.Ordinal);
        }

        /// <summary>An element's attributes against the keys it may carry. Its direct text is not judged: the source's
        /// Entry lists element children only (Entry.java:117-123) and reads text only for an Information child
        /// (Configuration.java:133-172, through Entry.getText), so a stray text node in an Animation, an Action or a
        /// list (in the corpus, a pose that lost its opening bracket) is never read there, and is ignored here.</summary>
        private static void Check(ShimejiSourceElement source, params string[] allowed)
        {
            foreach (ShimejiSourceAttribute attribute in Attributes(source))
                if (!allowed.Contains(attribute.SchemaKey)) Fail(source, "unsupported attribute '" + attribute.QualifiedName + "'");
        }
        private static string Value(ShimejiSourceElement source, string key)
        {
            ShimejiSourceAttribute attribute = source.Attribute(key);
            if (attribute == null) return null;
            // Names, types, classes, pose and hotspot geometry, frequencies and flags are not script parameters.
            if (attribute.Cache != ShimejiSourceCache.Literal)
                Fail(source, "TICK_LITERAL_ONLY " + key + ": this attribute is not a script parameter, and a ${} or #{} value here is not lowered");
            return attribute.RawValue;
        }
        private static string Required(ShimejiSourceElement source, string key)
        {
            string value = Value(source, key);
            if (string.IsNullOrEmpty(value)) Fail(source, "missing " + key);
            return value;
        }
        private static int Int(ShimejiSourceElement source, string key, int? fallback)
        {
            string text = Value(source, key);
            if (text == null && fallback.HasValue) return fallback.Value;
            int result;
            if (text == null || !int.TryParse(text, NumberStyles.AllowLeadingSign, Invariant, out result))
                throw new InvalidDataException(source.SourceKey + ": " + key + " must be a literal Java integer");
            return result;
        }
        private static bool Bool(ShimejiSourceElement source, string key)
        { return string.Equals(Value(source, key), "true", StringComparison.OrdinalIgnoreCase); }
        private static void Pair(string value, ShimejiSourceElement source, out int x, out int y)
        {
            x = 0;
            y = 0;
            string[] parts = value.Split(',');
            if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.AllowLeadingSign, Invariant, out x)
                || !int.TryParse(parts[1], NumberStyles.AllowLeadingSign, Invariant, out y))
                throw new InvalidDataException(source.SourceKey + ": expected a literal integer pair");
        }
        private static string Combine(string first, string second)
        { return first == null ? second : second == null ? first : "(" + first + ") && (" + second + ")"; }
        private static string Key(int id) { return id.ToString(Invariant); }
        private static HashSet<string> Set(string text) { return new HashSet<string>(text.Split(' '), StringComparer.Ordinal); }
        private static void Fail(ShimejiSourceElement source, string message)
        { throw new InvalidDataException(source.SourceKey + " (" + source.Line + "," + source.Column + "): " + message); }
        private static bool Inside(string root, string path)
        {
            root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            path = Path.GetFullPath(path);
            return string.Equals(root, path, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        /// <summary>Copy <paramref name="source"/> into its cell at (x,y). The sheet's geometry came from AddFrame's
        /// read of the file and this is a second read, so a sprite replaced in between (an editor saving, a sync
        /// client) arrived at its new size and its rows went out through raw Marshal.Copy past its cell, or past the
        /// sheet's buffer (N-audit-1106-152). A size other than the one measured is refused, smaller included: the
        /// frame is no longer the one the graph was built from.</summary>
        internal static void CopyPixels(Bitmap source, BitmapData destination, int x, int y, int measuredWidth, int measuredHeight)
        {
            if (source.Width != measuredWidth || source.Height != measuredHeight)
                throw new InvalidDataException("TICK_SPRITE_CHANGED: a sprite measured " + measuredWidth + " x " + measuredHeight
                    + " is " + source.Width + " x " + source.Height + " on its second read; it changed during the conversion, so convert again.");
            BitmapData pixels = source.LockBits(new Rectangle(0, 0, source.Width, source.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[checked(source.Width * 4)];
                for (int line = 0; line < source.Height; line++)
                {
                    Marshal.Copy(IntPtr.Add(pixels.Scan0, checked(line * pixels.Stride)), row, 0, row.Length);
                    Marshal.Copy(row, 0, IntPtr.Add(destination.Scan0, checked((y + line) * destination.Stride + x * 4)), row.Length);
                }
            }
            finally { source.UnlockBits(pixels); }
        }
        private static void SafeEntry(string path)
        {
            string full = Path.GetFullPath(path), current = Path.GetPathRoot(full);
            foreach (string part in full.Substring(current.Length).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string lower = part.ToLowerInvariant();
                if (lower.EndsWith(".env", StringComparison.Ordinal) || lower.StartsWith(".env.", StringComparison.Ordinal)
                    || lower == ".npmrc" || lower == "credentials" || lower.StartsWith("privatekey", StringComparison.Ordinal)
                    || new[] { ".pem", ".key", ".p12", ".pfx", ".keystore" }.Any(s => lower.EndsWith(s, StringComparison.Ordinal)))
                    throw new InvalidDataException("Protected path refused: " + part);
                current = Path.Combine(current, part);
                if ((Directory.Exists(current) || File.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Reparse path refused: " + current);
            }
        }
    }

    /// <summary>
    /// Decision 54: a script naming <c>Math.random</c> without calling it, as the stock configuration does once in a
    /// TargetX (<c>... : edge - Math.random*100</c>), is reproduced as the source evaluates it. Nashorn coerces the function
    /// object to a number, NaN, and draws nothing; NaN then flows through arithmetic and the Math functions as
    /// ECMAScript defines, and the attribute's reader turns it into a value. Where that reader is an int reader
    /// (<c>eval(..., Number.class, ...).intValue()</c>, Java's narrowing of NaN being 0, JLS 5.1.3), the NaN-valued part is
    /// written as the literal 0 the source ends up with. This pass works on the source text: it parses the script into
    /// spans, decides which subtrees are statically NaN, and replaces each NaN-valued result branch.
    ///
    /// It lowers only what it can prove. Refused, each by name (TICK_NAN_*): NaN reaching a comparison, a logical
    /// operator, a negation or a ternary's condition (their outcome is a control decision, not a value the reader fixes);
    /// a + whose other operand is not statically a number (it could concatenate a string); Math.pow (pow(NaN, 0) is 1); a
    /// NaN subtree holding a call that is not a pure Math function, or a Math.random() draw, which writing 0 would drop;
    /// NaN anywhere but the result itself or a ternary branch that is the result; NaN passed only past the arguments a
    /// Math function reads (TICK_NAN_ARITY); a replaced part whose other names and members do not check in the
    /// attribute's scope (TICK_NAN_UNCHECKED); a reader this pass cannot cite, and a parameter some script of the member
    /// reads by name (TICK_NAN_READER).
    /// </summary>
    internal static class NaNLowering
    {
        internal sealed class Refusal : Exception
        {
            public Refusal(string message) : base(message) { }
        }

        private enum Kind { Number, Text, Name, Op, End }

        private struct Token
        {
            public Kind Kind;
            public string Text;
            public int Start, End;
        }

        private sealed class Node
        {
            public string Op;                 // "num", "str", "name", "member", "call", "index", "unary", "binary", "ternary", "paren"
            public string Text;               // operator, name or member
            public int Start, End;
            public List<Node> Children = new List<Node>();
            public bool NaN, Numeric, Pure = true;
        }

        // ECMAScript Math functions whose result is NaN when an argument is NaN (15.8.2: abs, ceil, cos, floor, max, min,
        // round, sin, sqrt, atan2). pow is NOT here: pow(NaN, 0) is 1.
        private static readonly HashSet<string> NaNFunctions = new HashSet<string>(StringComparer.Ordinal)
        { "abs", "ceil", "cos", "floor", "max", "min", "round", "sin", "sqrt", "atan2" };

        // Object-model properties that are numbers (grimoire/06 section 6: anchor x and y, the Area fields, the cursor,
        // the counts).
        private static readonly HashSet<string> NumericMembers = new HashSet<string>(StringComparer.Ordinal)
        { "x", "y", "dx", "dy", "left", "top", "right", "bottom", "width", "height", "dleft", "dtop", "dright", "dbottom", "count", "totalCount", "PI" };

        /// <summary>True when the script names Math.random without a call (a cheap check before parsing).</summary>
        internal static bool Mentions(string script)
        {
            int at = 0;
            while ((at = script.IndexOf("Math.random", at, StringComparison.Ordinal)) >= 0)
            {
                int next = at + "Math.random".Length;
                while (next < script.Length && char.IsWhiteSpace(script[next])) next++;
                if (next >= script.Length || script[next] != '(') return true;
                at = next;
            }
            return false;
        }

        /// <summary>The script with each NaN-valued result written as <paramref name="fixedValue"/>, or a Refusal.
        /// <paramref name="check"/>, when given, is asked about each part before it is replaced, with every uncalled
        /// Math.random in it written as 0 (Probe), and returns null or the reason the part does not check.</summary>
        internal static string Lower(string script, string fixedValue, Func<string, string> check = null)
        {
            List<Token> tokens = Tokenize(script);
            int position = 0;
            Node root = Ternary(tokens, ref position);
            if (tokens[position].Kind != Kind.End) throw new Refusal("TICK_NAN_SHAPE: the script is not one expression this pass reads");
            var replacements = new List<Node>();
            Collect(root, true, replacements);
            if (replacements.Count == 0) throw new Refusal("TICK_NAN_PARTIAL: NaN is not the value of the script or of one of its result branches");
            var result = new StringBuilder();
            int copied = 0;
            replacements.Sort((a, b) => a.Start.CompareTo(b.Start));
            foreach (Node node in replacements)
            {
                // Review D54-B: the source still evaluates the replaced part's names and members, and an unknown one
                // there is a ReferenceError or TypeError, not NaN; writing the fixed value would hide it.
                string reason = check == null ? null : check(Probe(script.Substring(node.Start, node.End - node.Start)));
                if (reason != null)
                    throw new Refusal("TICK_NAN_UNCHECKED: the part written as " + fixedValue + " does not check in this attribute's scope ("
                        + reason + "), so the source may fail there rather than read NaN");
                result.Append(script, copied, node.Start - copied).Append(fixedValue);
                copied = node.End;
            }
            result.Append(script, copied, script.Length - copied);
            return result.ToString();
        }

        /// <summary><paramref name="part"/> with each uncalled Math.random written as the number 0, so what else it
        /// names can be checked by the tick grammar, which refuses Math.random as a value.</summary>
        internal static string Probe(string part)
        {
            List<Token> t = Tokenize(part);
            var result = new StringBuilder();
            int copied = 0;
            for (int i = 0; i + 2 < t.Count; i++)
                if (t[i].Kind == Kind.Name && t[i].Text == "Math" && (i == 0 || !Is(t, i - 1, ".")) && Is(t, i + 1, ".")
                    && t[i + 2].Kind == Kind.Name && t[i + 2].Text == "random" && !Is(t, i + 3, "("))
                {
                    result.Append(part, copied, t[i].Start - copied).Append('0');
                    copied = t[i + 2].End;
                }
            result.Append(part, copied, part.Length - copied);
            return result.ToString();
        }

        /// <summary>How many leading arguments a NaN-propagating Math function reads (ECMAScript 5.1 15.8.2): one,
        /// two for atan2, and every one for max and min. An argument past those is evaluated and ignored.</summary>
        private static int NaNArity(string function)
        {
            if (function == "atan2") return 2;
            if (function == "max" || function == "min" || function == null || !NaNFunctions.Contains(function)) return int.MaxValue;
            return 1;
        }

        /// <summary>The NaN results to replace: the root, or ternary branches that are themselves results. NaN found
        /// anywhere else refuses.</summary>
        private static void Collect(Node node, bool isResult, List<Node> replacements)
        {
            if (node.Op == "paren") { Collect(node.Children[0], isResult, replacements); return; }
            if (node.NaN)
            {
                if (!isResult) throw new Refusal("TICK_NAN_PARTIAL: NaN flows into an expression whose value is not the script's");
                if (!node.Pure) throw new Refusal("TICK_NAN_IMPURE: the NaN subexpression holds a call or a draw that writing its fixed value would drop");
                replacements.Add(node);
                return;
            }
            if (node.Op == "ternary")
            {
                Collect(node.Children[1], isResult, replacements);
                Collect(node.Children[2], isResult, replacements);
            }
        }

        private static List<Token> Tokenize(string s)
        {
            var tokens = new List<Token>();
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                int start = i;
                if (char.IsDigit(c) || (c == '.' && i + 1 < s.Length && char.IsDigit(s[i + 1])))
                {
                    while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '.')) i++;
                    tokens.Add(new Token { Kind = Kind.Number, Text = s.Substring(start, i - start), Start = start, End = i });
                    continue;
                }
                if (char.IsLetter(c) || c == '_' || c == '$')
                {
                    while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_' || s[i] == '$')) i++;
                    tokens.Add(new Token { Kind = Kind.Name, Text = s.Substring(start, i - start), Start = start, End = i });
                    continue;
                }
                if (c == '\'' || c == '"')
                {
                    i++;
                    while (i < s.Length && s[i] != c) i += s[i] == '\\' ? 2 : 1;
                    if (i >= s.Length) throw new Refusal("TICK_NAN_SHAPE: an unterminated string");
                    i++;
                    tokens.Add(new Token { Kind = Kind.Text, Text = s.Substring(start, i - start), Start = start, End = i });
                    continue;
                }
                string op = null;
                foreach (string candidate in new[] { "===", "!==", "==", "!=", "<=", ">=", "&&", "||", "<", ">", "+", "-", "*", "/", "%", "!", "?", ":", "(", ")", ",", ".", "[", "]" })
                    if (string.CompareOrdinal(s, i, candidate, 0, candidate.Length) == 0) { op = candidate; break; }
                if (op == null) throw new Refusal("TICK_NAN_SHAPE: a character this pass does not read");
                i += op.Length;
                tokens.Add(new Token { Kind = Kind.Op, Text = op, Start = start, End = i });
            }
            tokens.Add(new Token { Kind = Kind.End, Text = "", Start = s.Length, End = s.Length });
            return tokens;
        }

        private static bool Is(List<Token> t, int p, string op) { return t[p].Kind == Kind.Op && t[p].Text == op; }

        private static Node Ternary(List<Token> t, ref int p)
        {
            Node condition = Binary(t, ref p, 0);
            if (!Is(t, p, "?")) return condition;
            p++;
            Node yes = Ternary(t, ref p);
            if (!Is(t, p, ":")) throw new Refusal("TICK_NAN_SHAPE: a ternary without its ':'");
            p++;
            Node no = Ternary(t, ref p);
            if (condition.NaN) throw new Refusal("TICK_NAN_CONDITION: NaN is a ternary's condition");
            var node = new Node { Op = "ternary", Start = condition.Start, End = no.End };
            node.Children.Add(condition); node.Children.Add(yes); node.Children.Add(no);
            node.Pure = condition.Pure && yes.Pure && no.Pure;
            node.Numeric = yes.Numeric && no.Numeric;
            return node;
        }

        private static readonly string[][] Levels = {
            new[] { "||" }, new[] { "&&" }, new[] { "==", "!=", "===", "!==" }, new[] { "<", "<=", ">", ">=" },
            new[] { "+", "-" }, new[] { "*", "/", "%" } };

        private static Node Binary(List<Token> t, ref int p, int level)
        {
            if (level == Levels.Length) return Unary(t, ref p);
            Node left = Binary(t, ref p, level + 1);
            while (t[p].Kind == Kind.Op && Array.IndexOf(Levels[level], t[p].Text) >= 0)
            {
                string op = t[p].Text;
                p++;
                Node right = Binary(t, ref p, level + 1);
                var node = new Node { Op = "binary", Text = op, Start = left.Start, End = right.End };
                node.Children.Add(left); node.Children.Add(right);
                node.Pure = left.Pure && right.Pure;
                if (left.NaN || right.NaN)
                {
                    if (level < 4) throw new Refusal("TICK_NAN_COMPARED: NaN reaches '" + op + "', a comparison or logical operator");
                    // + is numeric addition only when the other operand is a number; else it would concatenate text.
                    if (op == "+" && !((left.NaN || left.Numeric) && (right.NaN || right.Numeric)))
                        throw new Refusal("TICK_NAN_PLUS_UNTYPED: NaN meets '+' with an operand that may be text");
                    node.NaN = true;
                }
                node.Numeric = level >= 4 && (op != "+" || (left.Numeric || left.NaN) && (right.Numeric || right.NaN));
                left = node;
            }
            return left;
        }

        private static Node Unary(List<Token> t, ref int p)
        {
            if (t[p].Kind == Kind.Op && (t[p].Text == "-" || t[p].Text == "+" || t[p].Text == "!"))
            {
                Token op = t[p];
                p++;
                Node operand = Unary(t, ref p);
                if (operand.NaN && op.Text == "!") throw new Refusal("TICK_NAN_COMPARED: NaN reaches '!'");
                var node = new Node { Op = "unary", Text = op.Text, Start = op.Start, End = operand.End, Pure = operand.Pure };
                node.Children.Add(operand);
                node.NaN = operand.NaN;
                node.Numeric = op.Text != "!";
                return node;
            }
            return Postfix(t, ref p);
        }

        private static Node Postfix(List<Token> t, ref int p)
        {
            Node node = Primary(t, ref p);
            string path = node.Op == "name" ? node.Text : null;
            while (true)
            {
                if (Is(t, p, "."))
                {
                    p++;
                    if (t[p].Kind != Kind.Name) throw new Refusal("TICK_NAN_SHAPE: a member without a name");
                    if (node.NaN) throw new Refusal("TICK_NAN_PARTIAL: a member of NaN");
                    var member = new Node { Op = "member", Text = t[p].Text, Start = node.Start, End = t[p].End, Pure = node.Pure };
                    member.Children.Add(node);
                    path = path == null ? null : path + "." + t[p].Text;
                    member.Numeric = NumericMembers.Contains(t[p].Text);
                    p++;
                    node = member;
                    // Math.random named and not called: NaN, and no draw.
                    if (path == "Math.random" && !Is(t, p, "(")) { node.NaN = true; node.Numeric = true; }
                    continue;
                }
                if (Is(t, p, "("))
                {
                    p++;
                    var call = new Node { Op = "call", Text = path, Start = node.Start };
                    call.Children.Add(node);
                    string function = path != null && path.StartsWith("Math.", StringComparison.Ordinal) ? path.Substring(5) : null;
                    // Review D54-C: NaN reaches the result only through an argument the function reads.
                    bool anyNaN = false, ignoredNaN = false, allPure = node.Pure;
                    int count = 0;
                    if (!Is(t, p, ")"))
                        while (true)
                        {
                            Node argument = Ternary(t, ref p);
                            call.Children.Add(argument);
                            if (argument.NaN)
                            {
                                if (count < NaNArity(function)) anyNaN = true;
                                else ignoredNaN = true;
                            }
                            count++;
                            allPure &= argument.Pure;
                            if (Is(t, p, ",")) { p++; continue; }
                            break;
                        }
                    if (!Is(t, p, ")")) throw new Refusal("TICK_NAN_SHAPE: a call without its ')'");
                    call.End = t[p].End;
                    p++;
                    bool pureMath = function != null && (NaNFunctions.Contains(function) || function == "pow");
                    call.Pure = allPure && pureMath;
                    call.Numeric = function != null;
                    if (anyNaN)
                    {
                        if (function == null || !NaNFunctions.Contains(function))
                            throw new Refusal("TICK_NAN_FUNCTION: NaN reaches '" + (path ?? "a call") + "', whose result for NaN this pass does not fix");
                        call.NaN = true;
                    }
                    else if (ignoredNaN)
                        throw new Refusal("TICK_NAN_ARITY: NaN is passed to '" + path + "' past the arguments it reads; the source ignores it, and this pass does not drop it");
                    path = null;
                    node = call;
                    continue;
                }
                if (Is(t, p, "["))
                {
                    p++;
                    Node index = Ternary(t, ref p);
                    if (!Is(t, p, "]")) throw new Refusal("TICK_NAN_SHAPE: an index without its ']'");
                    if (node.NaN || index.NaN) throw new Refusal("TICK_NAN_PARTIAL: NaN used as or in an index");
                    var indexed = new Node { Op = "index", Start = node.Start, End = t[p].End, Pure = node.Pure && index.Pure };
                    p++;
                    path = null;
                    node = indexed;
                    continue;
                }
                return node;
            }
        }

        private static Node Primary(List<Token> t, ref int p)
        {
            Token token = t[p];
            if (token.Kind == Kind.Number)
            {
                p++;
                return new Node { Op = "num", Text = token.Text, Start = token.Start, End = token.End, Numeric = true };
            }
            if (token.Kind == Kind.Text) { p++; return new Node { Op = "str", Start = token.Start, End = token.End }; }
            if (token.Kind == Kind.Name) { p++; return new Node { Op = "name", Text = token.Text, Start = token.Start, End = token.End }; }
            if (Is(t, p, "("))
            {
                p++;
                Node inner = Ternary(t, ref p);
                if (!Is(t, p, ")")) throw new Refusal("TICK_NAN_SHAPE: a '(' without its ')'");
                var paren = new Node { Op = "paren", Start = token.Start, End = t[p].End, NaN = inner.NaN, Numeric = inner.Numeric, Pure = inner.Pure };
                paren.Children.Add(inner);
                p++;
                return paren;
            }
            throw new Refusal("TICK_NAN_SHAPE: an unexpected token");
        }

    }
}
