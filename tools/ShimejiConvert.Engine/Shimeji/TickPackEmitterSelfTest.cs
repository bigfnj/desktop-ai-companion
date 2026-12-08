using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DesktopAICompanion.Tools.ShimejiConvert.Emit;

namespace DesktopAICompanion.Tools.ShimejiConvert.Shimeji
{
    /// <summary>Exercise the real tick emitter with original synthetic XML and RGBA art.</summary>
    public static class TickPackEmitterSelfTest
    {
        public static bool Run(out string detail, string onlyCase = null)
        {
            var output = new StringBuilder("tick-pack-emitter self-test: executing conversion witnesses\n");
            var cases = new[] {
                new { Name = "graph-bindings-and-origins", Run = (Action)GraphBindings },
                new { Name = "sprite-pixels-and-identity", Run = (Action)SpritePixels },
                new { Name = "sprite-dpi72", Run = (Action)SpriteDpi72 },
                new { Name = "lifecycle-parameters", Run = (Action)LifecycleParameters },
                new { Name = "expression-placements", Run = (Action)ExpressionPlacements },
                new { Name = "expression-variables", Run = (Action)ExpressionVariables },
                new { Name = "expression-statements", Run = (Action)ExpressionStatements },
                new { Name = "expression-grammar-refusal", Run = (Action)ExpressionGrammarRefusal },
                new { Name = "affordance-script-cache", Run = (Action)AffordanceScriptCache },
                new { Name = "unrecognised-border", Run = (Action)UnrecognisedBorder },
                new { Name = "missing-pose-image", Run = (Action)MissingPoseImage },
                new { Name = "literal-only-refusal", Run = (Action)LiteralOnlyRefusal },
                new { Name = "class-motion", Run = (Action)ClassMotion },
                new { Name = "class-instant", Run = (Action)ClassInstant },
                new { Name = "class-breeding", Run = (Action)ClassBreeding },
                new { Name = "class-social", Run = (Action)ClassSocial },
                new { Name = "class-broadcast", Run = (Action)ClassBroadcast },
                new { Name = "class-complex", Run = (Action)ClassComplex },
                new { Name = "class-windows", Run = (Action)ClassWindows },
                new { Name = "hotspot-lowering", Run = (Action)HotspotLowering },
                new { Name = "hotspot-shape-case", Run = (Action)HotspotShapeCase },
                new { Name = "hotspot-refusal", Run = (Action)HotspotRefusal },
                new { Name = "offer-lowering", Run = (Action)OfferLowering },
                new { Name = "offer-binding-override", Run = (Action)OfferBindingOverride },
                new { Name = "mixed-pose-geometry", Run = (Action)MixedPoseGeometry },
                new { Name = "paged-sheets", Run = (Action)PagedSheetChecks },
                new { Name = "decode-budget", Run = (Action)DecodeBudgetChecks },
                new { Name = "decode-boundary", Run = (Action)DecodeBoundary },
                new { Name = "predecode-zero-duration", Run = (Action)PredecodeZeroDuration },
                new { Name = "predecode-unrecognised-header", Run = (Action)PredecodeUnrecognisedHeader },
                new { Name = "predecode-render-reread", Run = (Action)PredecodeRenderReread },
                new { Name = "explicit-right-geometry", Run = (Action)ExplicitRightGeometry },
                new { Name = "pair-anchor-cache", Run = (Action)PairAnchorCache },
                new { Name = "pair-anchor-preload-order", Run = (Action)PairAnchorPreloadOrder },
                new { Name = "pair-anchor-identity", Run = (Action)PairAnchorIdentity },
                new { Name = "right-only-refusal", Run = (Action)RightOnlyRefusal },
                new { Name = "right-path-refusal", Run = (Action)RightPathRefusal },
                new { Name = "existing-output-refusal", Run = (Action)ExistingOutputRefusal },
                new { Name = "concurrent-output-claim", Run = (Action)ConcurrentOutputClaim },
                new { Name = "trailing-separator-output", Run = (Action)TrailingSeparatorOutput },
                new { Name = "long-output-leaf", Run = (Action)LongOutputLeaf },
                new { Name = "private-action-reference-refusal", Run = (Action)PrivateReferenceRefusal },
                new { Name = "private-behavior-action-refusal", Run = (Action)PrivateBehaviorRefusal },
                new { Name = "composite-cycle-refusal", Run = (Action)CompositeCycleRefusal },
                new { Name = "composite-depth-refusal", Run = (Action)CompositeDepthRefusal },
                new { Name = "composite-size-refusal", Run = (Action)CompositeSizeRefusal },
                new { Name = "hidden-pack-members", Run = (Action)HiddenPackMembers },
                new { Name = "explicit-pack-metadata", Run = (Action)ExplicitPackMetadata },
                new { Name = "java-hex-literals", Run = (Action)JavaHexLiterals },
                new { Name = "java-whitespace-literals", Run = (Action)JavaWhitespaceLiterals },
                new { Name = "numeric-padding-compatibility", Run = (Action)NumericPaddingCompatibility },
                new { Name = "hex-literal-sites", Run = (Action)HexLiteralSites },
                new { Name = "hex-literal-exclusions", Run = (Action)HexLiteralExclusions },
                new { Name = "hex-literal-members", Run = (Action)HexLiteralMembers },
                new { Name = "declaration-order", Run = (Action)DeclarationOrder },
                new { Name = "missing-add-false", Run = (Action)MissingAddFalse },
                new { Name = "duplicate-root-last-definition", Run = (Action)DuplicateRoot },
                new { Name = "enclosing-conditions", Run = (Action)EnclosingConditions },
                new { Name = "selection-constants", Run = (Action)SelectionConstants },
                new { Name = "prepare-all-members", Run = (Action)PrepareAllMembers },
                new { Name = "prepare-parses-once", Run = (Action)PrepareParsesOnce },
                new { Name = "cross-schema-refusal", Run = (Action)CrossSchemaRefusal },
                new { Name = "toggle-lowering", Run = (Action)ToggleLowering },
                new { Name = "toggle-required-names", Run = (Action)ToggleRequiredNames },
                new { Name = "toggle-id-refusal", Run = (Action)ToggleIdRefusal },
                new { Name = "root-attributes-ignored", Run = (Action)RootAttributesIgnored },
                new { Name = "stray-text-ignored", Run = (Action)StrayTextIgnored },
                new { Name = "instant-without-animation", Run = (Action)InstantWithoutAnimation },
                new { Name = "anonymous-nested-actions", Run = (Action)AnonymousNestedActions },
                new { Name = "custom-variables", Run = (Action)CustomVariables },
                new { Name = "unread-dragable-recovery", Run = (Action)UnreadDragableRecovery },
                new { Name = "nashorn-globals", Run = (Action)NashornGlobals },
                new { Name = "nashorn-binding-paths", Run = (Action)NashornBindingPaths },
                new { Name = "ignored-behaviour-children", Run = (Action)IgnoredBehaviourChildren },
                new { Name = "ignored-list-entries", Run = (Action)IgnoredListEntries },
                new { Name = "class-on-plain-action", Run = (Action)ClassOnPlainAction },
                new { Name = "bean-getter-scripts", Run = (Action)BeanGetterScripts },
                new { Name = "nan-scripts", Run = (Action)NaNScripts },
                new { Name = "nan-refusal", Run = (Action)NaNRefusal },
                new { Name = "next-missing-dropped", Run = (Action)NextMissingDropped },
                new { Name = "next-missing-unselectable", Run = (Action)NextMissingUnselectable },
                new { Name = "sound-lowering", Run = (Action)SoundLowering },
                new { Name = "sound-identity", Run = (Action)SoundIdentity },
                new { Name = "sound-resolution", Run = (Action)SoundResolution },
                new { Name = "sound-mute-refusal", Run = (Action)SoundMuteRefusal },
                new { Name = "sound-mute-numeric-prefix", Run = (Action)SoundMuteNumericPrefix },
                new { Name = "sound-wav-chunk-order", Run = (Action)SoundWavChunkOrder },
                new { Name = "sound-mute-match-sets", Run = (Action)SoundMuteMatchSets },
                new { Name = "sound-scripted-mute", Run = (Action)SoundScriptedMute },
                new { Name = "source-sound-constant-kinds", Run = (Action)SourceSoundConstantKinds },
                new { Name = "sound-parameter-map-origins", Run = (Action)SoundParameterMapOrigins },
                new { Name = "sound-parameter-map-kinds", Run = (Action)SoundParameterMapKinds },
                new { Name = "sound-alias-order", Run = (Action)SoundAliasOrder },
                new { Name = "sound-source-identity", Run = (Action)SoundSourceIdentity },
                new { Name = "sprite-read-diagnostics", Run = (Action)SpriteReadDiagnostics },
                new { Name = "sound-refusal", Run = (Action)SoundRefusal },
                new { Name = "sound-source-sizes", Run = (Action)SoundSourceSizes },
                new { Name = "sound-read-budget", Run = (Action)SoundReadBudget },
                new { Name = "sound-admitted-source", Run = (Action)SoundAdmittedSource },
                new { Name = "sound-recovery", Run = (Action)SoundRecovery },
                new { Name = "configuration-spelling", Run = (Action)ConfigurationSpelling },
                new { Name = "sheet-layout", Run = (Action)SheetLayout },
                new { Name = "conf-less-member-skipped", Run = (Action)ConfLessMemberSkipped },
                new { Name = "zero-duration-poses", Run = (Action)ZeroDurationPoses },
                new { Name = "information-lowering", Run = (Action)InformationLowering },
                new { Name = "own-set-binding-reset", Run = (Action)OwnSetBindingReset },
                new { Name = "japanese-schema-values", Run = (Action)JapaneseSchemaValues },
                new { Name = "japanese-coordinate-guards", Run = (Action)JapaneseCoordinateGuards },
                new { Name = "japanese-schema-refusal", Run = (Action)JapaneseSchemaRefusal },
                new { Name = "japanese-engine-names", Run = (Action)JapaneseEngineNames },
                new { Name = "japanese-engine-name-refusal", Run = (Action)JapaneseEngineNameRefusal },
                new { Name = "ignored-reference-lists", Run = (Action)IgnoredReferenceLists },
                new { Name = "cross-member-pack-metadata", Run = (Action)CrossMemberPackMetadata },
                new { Name = "pack-source-identity", Run = (Action)PackSourceIdentity },
                new { Name = "tick-cell-cap", Run = (Action)TickCellCap },
                new { Name = "sprite-changed-refusal", Run = (Action)SpriteChangedRefusal },
                new { Name = "source-names-map", Run = (Action)SourceNamesMap },
                new { Name = "source-pose-map", Run = (Action)SourcePoseMap },
                new { Name = "script-draw-sites", Run = (Action)ScriptDrawSites },
                new { Name = "script-draw-site-checks", Run = (Action)ScriptDrawSiteChecks },
            };
            if (onlyCase != null && !cases.Any(c => c.Name == onlyCase))
            {
                detail = "tick-pack-emitter unknown case: " + onlyCase;
                return false;
            }
            foreach (var item in cases.Where(c => onlyCase == null || c.Name == onlyCase))
            {
                try { item.Run(); output.AppendLine("  tick-pack-emitter PASS " + item.Name); }
                catch (Exception error)
                {
                    output.AppendLine("  FAIL TickPackEmitterSelfTest/" + item.Name + ": " + error.Message);
                    detail = output.ToString().TrimEnd();
                    return false;
                }
            }
            detail = output.ToString().TrimEnd();
            return true;
        }

        private static void Require(bool condition, string witness)
        { if (!condition) throw new InvalidOperationException(witness); }

        private static readonly XNamespace Ns = "https://esheep.petrucci.ch/";

        private static IEnumerable<XElement> Nodes(XDocument document)
        { return document.Root.Element(Ns + "animations").Elements(Ns + "animation"); }

        private static XElement NamedNode(XDocument document, string name)
        { return Nodes(document).Single(n => n.Element(Ns + "name").Value == name); }

        private static XElement RootBehavior(XDocument document, string name)
        {
            XElement route = Nodes(document).Single(n => n.Element(Ns + "route") != null);
            return route.Element(Ns + "sequence").Elements(Ns + "next")
                .Select(edge => Nodes(document).Single(n => n.Attribute("id").Value == edge.Value))
                .Single(n => n.Element(Ns + "behaviour").Attribute("name").Value == name);
        }

        private static string Bound(XElement owner, string tag, string name)
        {
            XElement binding = owner.Elements(Ns + tag).Single(p => p.Attribute("name").Value == name);
            Require(binding.Attribute("cache").Value == "none", "literal binding acquired an expression cache");
            return binding.Attribute("value").Value;
        }

        private static void GraphBindings()
        {
            using (var fixture = new Fixture())
            {
                XDocument document = fixture.Convert();
                Validate(document, "base fixture");
                XElement route = Nodes(document).Single(n => n.Element(Ns + "route") != null);
                XElement idle = RootBehavior(document, "Idle");
                XElement idleEdge = route.Element(Ns + "sequence").Elements(Ns + "next")
                    .Single(e => e.Value == idle.Attribute("id").Value);
                Require(idleEdge.Attribute("probability").Value == "0"
                    && idle.Element(Ns + "behaviour").Attribute("frequency").Value == "0",
                    "zero-frequency root became an automatic choice");
                Require(idle.Element(Ns + "behaviour").Attribute("hidden").Value == "true"
                    && Bound(idle.Element(Ns + "behaviour"), "bind", "Duration") == "99", "root behavior parameters lost");
                XElement main = RootBehavior(document, "Main");
                Require(main.Element(Ns + "behaviour").Attribute("add").Value == "false",
                    "non-additive continuation became additive");
                XElement[] next = main.Element(Ns + "sequence").Elements(Ns + "next").ToArray();
                Require(next.Length == 2 && next.Select(e => e.Attribute("probability").Value).SequenceEqual(new[] { "2", "3" }),
                    "next references were merged or reweighted");
                XElement[] targets = next.Select(e => Nodes(document).Single(n => n.Attribute("id").Value == e.Value)).ToArray();
                Require(next[0].Value != next[1].Value && next.All(e => e.Value != idle.Attribute("id").Value),
                    "next references were replaced by the root behavior");
                Require(targets.Select(n => n.Element(Ns + "behaviour").Attribute("runs").Value).SequenceEqual(new[] { "Stand", "Walk" })
                    && targets.Select(n => Bound(n.Element(Ns + "behaviour"), "bind", "TargetX")).SequenceEqual(new[] { "77", "88" })
                    && targets.Select(n => Bound(n.Element(Ns + "behaviour"), "bind", "Duration")).SequenceEqual(new[] { "5", "6" }),
                    "independent next-reference action or binding lost");
                XElement composite = NamedNode(document, "Composite");
                XElement[] children = composite.Element(Ns + "act").Element(Ns + "children").Elements(Ns + "child").ToArray();
                Require(children.Select(e => e.Attribute("animation").Value).SequenceEqual(new[] { "Walk", "Inline", "Walk" })
                    && Bound(children[0], "bind", "TargetX") == "11" && Bound(children[2], "bind", "TargetX") == "22"
                    && Bound(children[2], "bind", "Duration") == "3", "composite child order or reference binding lost");
                using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(fixture.MapPath)))
                {
                    JsonElement behaviorMap = map.RootElement.GetProperty("behaviours");
                    string prefix = "A|conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Behavior[1]/NextBehaviorList[1]/BehaviorReference[";
                    Require(behaviorMap.GetProperty(next[0].Value).GetString() == prefix + "1]"
                        && behaviorMap.GetProperty(next[1].Value).GetString() == prefix + "2]",
                        "next-reference parity origins point at declarations");
                    string key = composite.Attribute("id").Value;
                    JsonElement childMap = map.RootElement.GetProperty("children");
                    string actionPrefix = "A|conf/actions.xml|/Mascot[1]/ActionList[1]/Action[1]/";
                    Require(childMap.GetProperty(key + ":0").GetString() == actionPrefix + "ActionReference[1]"
                        && childMap.GetProperty(key + ":1").GetString() == actionPrefix + "Action[1]"
                        && childMap.GetProperty(key + ":2").GetString() == actionPrefix + "ActionReference[2]",
                        "composite child parity origins lost raw source order");
                }
            }
        }

        private static void SpritePixels() { CheckSpritePixels(96, true); }
        private static void SpriteDpi72() { CheckSpritePixels(72, false); }

        private static void CheckSpritePixels(float dpi, bool alpha)
        {
            using (var fixture = new Fixture())
            {
                SavePng(Path.Combine(fixture.Pack, "img", "A", "p.png"), false, 4, dpi, alpha);
                SavePng(Path.Combine(fixture.Pack, "img", "A", "q.png"), true, 4, dpi, alpha);
                XDocument document = fixture.Convert();
                XElement image = document.Root.Element(Ns + "image");
                int tilesX = int.Parse(image.Element(Ns + "tilesx").Value), tilesY = int.Parse(image.Element(Ns + "tilesy").Value);
                Require(image.Element(Ns + "anchorx").Value == "2" && image.Element(Ns + "anchory").Value == "3",
                    "authored anchor moved to the cell bottom");
                using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(fixture.MapPath)))
                using (var bytes = new MemoryStream(Convert.FromBase64String(image.Element(Ns + "png").Value)))
                using (var sheet = new Bitmap(bytes))
                {
                    JsonElement[] frames = map.RootElement.GetProperty("frames").EnumerateArray().ToArray();
                    Require(frames.Length == 2 && frames.Select(f => f.GetProperty("image").GetString())
                        .OrderBy(s => s, StringComparer.Ordinal).SequenceEqual(new[] { "img/A/p.png", "img/A/q.png" }),
                        "frame identities lost pack-relative source image paths");
                    Require(sheet.Width / tilesX == 4 && sheet.Height / tilesY == 6, "source image was cropped or rescaled");
                    foreach (JsonElement frame in frames)
                    {
                        int index = frame.GetProperty("frame").GetInt32();
                        Require(frame.GetProperty("anchor").EnumerateArray().Select(v => v.GetInt32()).SequenceEqual(new[] { 2, 3 })
                            && frame.GetProperty("size").EnumerateArray().Select(v => v.GetInt32()).SequenceEqual(new[] { 4, 6 }),
                            "frame map lost source anchor or bounds");
                        using (var original = new Bitmap(Path.Combine(fixture.Pack, frame.GetProperty("image").GetString().Replace('/', Path.DirectorySeparatorChar))))
                        {
                            Require(Math.Abs(original.HorizontalResolution - dpi) < 0.1 && Math.Abs(original.VerticalResolution - dpi) < 0.1,
                                "sprite DPI witness did not survive PNG encoding");
                            byte[] expected = PixelBytes(original, new Rectangle(0, 0, 4, 6));
                            byte[] actual = PixelBytes(sheet, new Rectangle((index % tilesX) * 4, (index / tilesX) * 6, 4, 6));
                            Require(actual.SequenceEqual(expected), alpha ? "colored low-alpha RGBA bytes changed" : "72-DPI opaque pixel bytes changed");
                            if (alpha)
                                Require(expected[0] == 77 && expected[1] == 128 && expected[2] == 255 && expected[3] == 10
                                    && expected[4] == 50 && expected[5] == 100 && expected[6] == 200 && expected[7] == 1,
                                    "colored low-alpha witness is degenerate");
                        }
                    }
                    int p = frames.Single(f => f.GetProperty("image").GetString() == "img/A/p.png").GetProperty("frame").GetInt32();
                    int q = frames.Single(f => f.GetProperty("image").GetString() == "img/A/q.png").GetProperty("frame").GetInt32();
                    XElement[] poses = NamedNode(document, "Stand").Element(Ns + "act").Element(Ns + "variants")
                        .Element(Ns + "variant").Elements(Ns + "pose").ToArray();
                    Require(poses.Select(e => int.Parse(e.Attribute("frame").Value)).SequenceEqual(new[] { p, q, p, -1 }),
                        "reused image identity or image-less pose lost");
                    Require(poses.Select(e => e.Attribute("ticks").Value).SequenceEqual(new[] { "2", "3", "4", "1" }),
                        "pose timing was flattened");
                }
            }
        }

        private static void LifecycleParameters()
        {
            using (var fixture = new Fixture())
            {
                XDocument document = fixture.Convert();
                Require(document.Root.Element(Ns + "header").Element(Ns + "features").Value.Split(' ').Contains("lifecycle"),
                    "lifecycle feature token missing");
                XElement breed = NamedNode(document, "Born").Element(Ns + "act");
                Require(breed.Attribute("class").Value == "Breed" && Bound(breed, "param", "BornX") == "7"
                    && Bound(breed, "param", "BornY") == "5" && Bound(breed, "param", "BornBehavior") == "Idle"
                    && !breed.Elements(Ns + "param").Any(p => p.Attribute("name").Value == "BornMascot") && Bound(breed, "param", "BornCount") == "2"
                    && Bound(breed, "param", "BornTransient") == "true" && Bound(breed, "param", "Duration") == "4",
                    "Breed lifecycle parameters lost");
                XElement transform = NamedNode(document, "Change").Element(Ns + "act");
                Require(transform.Attribute("class").Value == "Transform" && !transform.Elements(Ns + "param").Any(p => p.Attribute("name").Value == "TransformMascot")
                    && Bound(transform, "param", "TransformBehavior") == "Idle" && Bound(transform, "param", "Duration") == "3",
                    "Transform lifecycle parameters lost");
            }
        }

        private static string Refusal(Fixture fixture, string expected)
        {
            try { TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output); }
            catch (InvalidDataException error)
            {
                Require(error.Message.IndexOf(expected, StringComparison.Ordinal) >= 0, "wrong refusal: " + error.Message);
                return error.Message;
            }
            throw new InvalidOperationException("conversion accepted an input requiring refusal: " + expected);
        }

        /// <summary>The emitted member passes the host's own document validator with every format feature enabled,
        /// the check PackConversion applies. ConvertPack has run the same check on the same text before writing
        /// since 98d687d (TICK_OUTPUT_INVALID), and the paritypack verb writes through ConvertPack, so on a document
        /// read back from ConvertPack's output this cannot fail while that check stands; it is a second line that
        /// can fail only if ConvertPack's own check were removed and the emitter then wrote a member the host
        /// refuses (N-audit-1106-162 corrected the earlier claim that
        /// paritypack writes without it). On a document from PrepareMembers, which validates nothing, it is the
        /// only validation.</summary>
        private static void Validate(XDocument document, string what)
        {
            XmlData.RootNode root;
            string error;
            Require(DesktopAICompanion.CompanionXmlValidator.TryParseWithFeatures(document.ToString(),
                DesktopAICompanion.CompanionFormatFeatures.All, out root, out error),
                "host validator refused the emitted " + what + ": " + error);
        }

        private static string[] Features(XDocument document)
        { return document.Root.Element(Ns + "header").Element(Ns + "features").Value.Split(' '); }

        /// <summary>A scripted parameter or binding: its body and cache, asserting the element exists once.</summary>
        private static string Scripted(XElement owner, string tag, string name, string cache)
        {
            XElement[] found = owner.Elements(Ns + tag).Where(p => p.Attribute("name").Value == name).ToArray();
            Require(found.Length == 1, "scripted " + tag + " " + name + " is missing or repeated");
            Require((string)found[0].Attribute("cache") == cache,
                "scripted " + tag + " " + name + " lost its " + cache + " cache (found '" + (string)found[0].Attribute("cache") + "')");
            return found[0].Attribute("value").Value;
        }

        private static XElement RouteEdge(XDocument document, string behaviour)
        {
            XElement route = Nodes(document).Single(n => n.Element(Ns + "route") != null);
            string id = RootBehavior(document, behaviour).Attribute("id").Value;
            return route.Element(Ns + "sequence").Elements(Ns + "next").Single(e => e.Value == id);
        }

        // Each expression placement of grimoire/06 4.1 and 4.3: an action parameter (${} action, #{} frame), a
        // scripted action Condition (a cached parameter the guard's when names), a scripted Animation Condition
        // (a cached parameter the variant's when names), a reference and a behaviour binding, and the behaviour and
        // <Condition> selection conditions (the edge's when, no cache). It replaces the first lowering's
        // expression-refusal case, whose ${1 + 2} binding now converts; its successor is expression-grammar-refusal.
        private static void ExpressionPlacements()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement walk = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk");
                walk.SetAttributeValue("TargetX", "${mascot.environment.cursor.x}");
                walk.SetAttributeValue("TargetY", "#{mascot.environment.cursor.y + 1}");
                XElement stand = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand");
                stand.SetAttributeValue("Condition", "#{mascot.anchor.x > 0}");
                stand.Element("Animation").SetAttributeValue("Condition", "${mascot.lookRight}");
                stand.Add(S("Animation", A("Condition", "#{!mascot.lookRight}"), Pose("/p.png", 2)));
                actions.Descendants("ActionReference").First().SetAttributeValue("TargetX", "${1 + 2}");
                fixture.Actions(actions);
                XDocument behaviors = BuildBehaviors();
                XElement main = behaviors.Descendants("Behavior").First();
                main.SetAttributeValue("Condition", "${mascot.totalCount < 5}");
                XElement reference = main.Descendants("BehaviorReference").First();
                reference.SetAttributeValue("TargetX", "#{mascot.anchor.x}");
                reference.SetAttributeValue("Condition", "#{mascot.count > 0}");
                XElement idle = behaviors.Descendants("Behavior").Single(b => (string)b.Attribute("Name") == "Idle");
                idle.ReplaceWith(S("Condition", A("Condition", "${mascot.dragging == false}"), new XElement(idle)));
                fixture.Behaviors(behaviors);
                XDocument document = fixture.Convert();

                XElement walkAct = NamedNode(document, "Walk").Element(Ns + "act");
                Require(Scripted(walkAct, "param", "TargetX", "action") == "mascot.environment.cursor.x"
                    && Scripted(walkAct, "param", "TargetY", "frame") == "mascot.environment.cursor.y + 1",
                    "action parameter body lost or its wrapper kept");
                Require(walkAct.Element(Ns + "guard") == null, "a scripted parameter other than Condition acquired a guard");
                XElement standAct = NamedNode(document, "Stand").Element(Ns + "act");
                Require(Scripted(standAct, "param", "Condition", "frame") == "mascot.anchor.x > 0",
                    "scripted action Condition lost its cached parameter");
                XElement guard = standAct.Element(Ns + "guard");
                Require(guard != null && (string)guard.Attribute("when") == "Condition",
                    "scripted action Condition: the guard's when does not name its cached parameter");
                XElement[] variants = standAct.Element(Ns + "variants").Elements(Ns + "variant").ToArray();
                Require(variants.Length == 2 && (string)variants[0].Attribute("when") == "AnimationCondition1"
                    && (string)variants[1].Attribute("when") == "AnimationCondition2",
                    "scripted Animation Condition: the variant's when does not name its parameter");
                Require(Scripted(standAct, "param", "AnimationCondition1", "action") == "mascot.lookRight"
                    && Scripted(standAct, "param", "AnimationCondition2", "frame") == "!mascot.lookRight",
                    "scripted Animation Condition lost its cached parameter");
                string[] order = standAct.Elements().Select(e => e.Name.LocalName).ToArray();
                Require(order.Length >= 3 && order[order.Length - 1] == "variants" && order[order.Length - 2] == "guard"
                    && order.Take(order.Length - 2).All(n => n == "param"),
                    "act children leave the schema's param, guard, variants order");
                XElement child = NamedNode(document, "Composite").Element(Ns + "act").Element(Ns + "children").Elements(Ns + "child").First();
                Require(Scripted(child, "bind", "TargetX", "action") == "1 + 2", "reference binding body lost");

                XElement mainEdge = RouteEdge(document, "Main");
                Require((string)mainEdge.Attribute("when") == "mascot.totalCount < 5" && mainEdge.Attribute("cache") == null,
                    "behaviour selection condition is not the route edge's uncached when");
                Require((string)RouteEdge(document, "Idle").Attribute("when") == "mascot.dragging == false",
                    "enclosing <Condition> script is not the route edge's when");
                XElement nextEdge = RootBehavior(document, "Main").Element(Ns + "sequence").Elements(Ns + "next").First();
                Require((string)nextEdge.Attribute("when") == "mascot.count > 0", "next-reference selection condition lost");
                XElement nextNode = Nodes(document).Single(n => n.Attribute("id").Value == nextEdge.Value);
                Require(Scripted(nextNode.Element(Ns + "behaviour"), "bind", "TargetX", "frame") == "mascot.anchor.x",
                    "behaviour binding body lost");
                Require(Features(document).Contains("expressions") && !Features(document).Contains("variables"),
                    "scripted member declared the wrong expression features");
                Validate(document, "expression placements");
            }
        }

        // An expression the parser finds reading or writing mascot.variables needs feature 'variables'.
        private static void ExpressionVariables()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Change")
                    .SetAttributeValue("Condition", "${mascot.variables.put('kept', 7) == null}");
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                // The validator first, so an undeclared token is reported in the host's own words.
                Validate(document, "variables member");
                Require(Features(document).Contains("variables") && Features(document).Contains("expressions"),
                    "expression reading mascot.variables did not declare variables");
            }
        }

        // SafeScript statements: the synthetic equivalents of the shapes that used to refuse as TICK_EXPRESSION_UNSUPPORTED
        // now lower, declare 'statements', validate, and keep their bodies; a sibling script reads a var another script of
        // the same action declares; an absent property is warned by name; a malformed script still refuses.
        private static void ExpressionStatements()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement stand = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand");
                stand.SetAttributeValue("Condition", "#{var seen = typeof seen == 'undefined' ? 1 : seen + 1; mascot.variables['k'] ++; true}");
                stand.SetAttributeValue("Duration", "${mascot.variables['d'] = seen; 3}");
                XElement walk = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk");
                walk.SetAttributeValue("TargetX", "${var t = mascot.getManager( ).getMascotWithAffordance('Offer'); t != null && t.get( ) != null"
                    + " ? t.get( ).anchor.x : mascot.anchor.x + mascot.getBounds().width}");
                walk.SetAttributeValue("Condition", "${mascot.environment.activeIE.bottom < mascot.environment.bottom}");
                fixture.Actions(actions);
                string refusal;
                IReadOnlyList<string> warnings = ConvertInto(fixture, "statements", null, new[] { "A" }, out refusal);
                Require(refusal == null, "a statement-grammar script was refused: " + refusal);
                Require(warnings.Count(w => w.Contains("TICK_SCRIPT_ABSENT_PROPERTY") && w.Contains("'mascot.environment.bottom'")) >= 1
                    && warnings.All(w => !w.Contains("TICK_SCRIPT_ABSENT_PROPERTY") || w.Contains("'mascot.environment.bottom'")),
                    "the absent property was not warned by its path, or something else was: " + string.Join(" | ", warnings));
                XDocument document = fixture.Convert();
                Validate(document, "statements member");
                Require(Features(document).Contains("statements") && Features(document).Contains("variables"),
                    "a member using the statement grammar did not declare 'statements'");
                XElement walkAct = NamedNode(document, "Walk").Element(Ns + "act");
                Require(Scripted(walkAct, "param", "TargetX", "action").Contains("mascot.manager.getMascotWithAffordance('Offer')")
                    && Scripted(walkAct, "param", "TargetX", "action").Contains("mascot.bounds.width"),
                    "the reference script's body was not kept with its getters as properties");
            }
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").SetAttributeValue("Condition", "${true}");
                fixture.Actions(actions);
                Require(!Features(fixture.Convert()).Contains("statements"), "WITNESS: a member using only expressions declared 'statements'");
            }
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").SetAttributeValue("Condition", "${var x = ${1}}");
                fixture.Actions(actions);
                Refusal(fixture, "TICK_EXPRESSION_UNSUPPORTED Condition: ");
            }
            using (var fixture = new Fixture())
            {
                // An action attribute named action is replaced by the Action object at ActionBase.init, so a script reading
                // it is refused by name rather than run on the carried scalar.
                XDocument actions = BuildActions();
                XElement stand = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand");
                stand.SetAttributeValue("action", "7");
                stand.SetAttributeValue("Condition", "${action === 7}");
                fixture.Actions(actions);
                Refusal(fixture, "TICK_EXPRESSION_UNSUPPORTED Condition: 'action' is the action object the source binds there");
            }
            using (var fixture = new Fixture())
            {
                // A Java String member a string reaches in the source is refused, not warned as absent.
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand")
                    .SetAttributeValue("Condition", "${var label = 'walk'; typeof label.startsWith == 'function'}");
                fixture.Actions(actions);
                Refusal(fixture, "TICK_EXPRESSION_UNSUPPORTED Condition: '.startsWith' is not part of the object model");
            }
            using (var fixture = new Fixture())
            {
                // A name no script of the action declares and no scope holds still refuses.
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").SetAttributeValue("Duration", "${seen + 1}");
                fixture.Actions(actions);
                Refusal(fixture, "TICK_EXPRESSION_UNSUPPORTED Duration: ");
            }
        }

        // The successor of expression-refusal: a body outside the host's tick grammar refuses, naming the
        // attribute and the parser's message, with no partial output. Unknown names, a hexadecimal floating
        // expression and an action-only name in a selection condition refuse the same way.
        private static void ExpressionGrammarRefusal()
        {
            foreach (string body in new[] { "${1 +}", "${Nope + 1}", "${0x1p4}" })
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Descendants("ActionReference").First().SetAttributeValue("TargetX", body);
                    fixture.Actions(actions);
                    string message = Refusal(fixture, "TICK_EXPRESSION_UNSUPPORTED TargetX: ");
                    Require(message.IndexOf("actions.xml#", StringComparison.Ordinal) >= 0
                        && message.IndexOf("ActionReference[1]", StringComparison.Ordinal) >= 0,
                        "expression refusal lost its source locator");
                    Require(!Directory.Exists(fixture.Output), "refused expression left a partial output");
                }
            using (var fixture = new Fixture())
            {
                XDocument behaviors = BuildBehaviors();
                behaviors.Descendants("Behavior").First().SetAttributeValue("Condition", "${TargetX > 0}");
                fixture.Behaviors(behaviors);
                Refusal(fixture, "TICK_EXPRESSION_UNSUPPORTED Condition: ");
                Require(!Directory.Exists(fixture.Output), "selection condition naming an action parameter left output");
            }
        }

        private static void AffordanceScriptCache()
        {
            foreach (string wrapper in new[] { "$", "#" })
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand")
                    .SetAttributeValue("Affordance", wrapper + "{mascot.variables['key']}");
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "scripted offer");
                XElement act = NamedNode(document, "Stand").Element(Ns + "act");
                XElement param = act.Elements(Ns + "param").Single(p => (string)p.Attribute("name") == "Affordance");
                Require((string)param.Attribute("cache") == (wrapper == "$" ? "action" : "frame")
                    && (string)param.Attribute("value") == "mascot.variables['key']" && act.Element(Ns + "offers") == null
                    && Features(document).Contains("social"), "scripted offer lost its variable read, cache, or social feature");
            }
        }

        private static void UnrecognisedBorder()
        {
            foreach (string raw in new[] { "None", "floor", "42", "true", "Floor" })
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk").SetAttributeValue("BorderType", raw);
                fixture.Actions(actions);
                if (raw == "42" || raw == "true") { Refusal(fixture, "the source requires a string"); continue; }
                XDocument document = fixture.Convert();
                Validate(document, "border parameter");
                XElement act = NamedNode(document, "Walk").Element(Ns + "act");
                Require(Bound(act, "param", "BorderType") == raw && (string)act.Attribute("border") == (raw == "Floor" ? raw : null),
                    "border parameter lost its value or selected the wrong surface");
            }
        }

        private static void MissingPoseImage()
        {
            foreach (string attribute in new[] { "Image", "ImageRight" })
            foreach (int duration in new[] { 0, 3 })
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement pose = actions.Descendants("Pose").First();
                pose.SetAttributeValue(attribute, "/absent.png");
                pose.SetAttributeValue("Duration", duration);
                fixture.Actions(actions);
                try { TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output); }
                catch (FileNotFoundException missing)
                {
                    Require(missing.Message.Contains("TICK_SPRITE_MISSING " + attribute + ":")
                        && missing.Message.Contains("Pose[1]") && missing.Message.Contains("absent.png"),
                        "missing sprite lost its pose or image side");
                    continue;
                }
                throw new InvalidOperationException("missing sprite accepted");
            }
        }

        // An attribute the source reads as literal text keeps refusing a script-shaped value.
        private static void LiteralOnlyRefusal()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Pose").First().SetAttributeValue("Duration", "${2}");
                fixture.Actions(actions);
                Refusal(fixture, "TICK_LITERAL_ONLY Duration");
                Require(!Directory.Exists(fixture.Output), "script-shaped pose duration left output");
            }
        }

        // ---- every class of grimoire/06 section 5, one case per family. Each converts the base fixture with the
        // family's actions added, passes the emitted member through the host validator FIRST (so an undeclared
        // feature is named in the host's words), then checks each action's class and its parameters by the names
        // the host's family files read.

        private static XElement Embedded(string name, string cls, params object[] content)
        {
            return S("Action", A("Name", name), A("Type", "Embedded"), A("Class", "com.group_finity.mascot.action." + cls),
                content, S("Animation", Pose("/p.png", 2)));
        }

        private static XDocument ConvertWith(Fixture fixture, string what, params XElement[] extra)
        {
            XDocument actions = BuildActions();
            actions.Root.Element("ActionList").Add(extra);
            fixture.Actions(actions);
            XDocument document = fixture.Convert();
            Validate(document, what);
            return document;
        }

        /// <summary>The action's class and each name=value literal parameter, exactly.</summary>
        private static void RequireAct(XDocument document, string action, string cls, params string[] parameters)
        {
            XElement act = NamedNode(document, action).Element(Ns + "act");
            Require((string)act.Attribute("class") == cls, action + " lost its class " + cls);
            foreach (string pair in parameters)
            {
                string[] parts = pair.Split(new[] { '=' }, 2);
                Require(act.Elements(Ns + "param").Any(p => p.Attribute("name").Value == parts[0])
                    && Bound(act, "param", parts[0]) == parts[1], action + " (" + cls + ") lost parameter " + parts[0]);
            }
        }

        private static void ClassMotion()
        {
            using (var fixture = new Fixture())
            {
                XDocument document = ConvertWith(fixture, "motion classes",
                    Embedded("Hop", "Jump", A("TargetX", 10), A("TargetY", 20), A("VelocityParam", 12), A("Arc", "false")),
                    Embedded("Hold", "Regist", A("OffsetX", 3), A("OffsetType", "Origin")),
                    Embedded("Spin", "Turn", A("LookRight", "true")),
                    S("Action", A("Name", "Pivot"), A("Type", "Embedded"), A("Class", "com.group_finity.mascot.action.MoveWithTurn"),
                        A("TargetX", 50), S("Animation", Pose("/p.png", 2)), S("Animation", Pose("/q.png", 3))));
                RequireAct(document, "Hop", "Jump", "TargetX=10", "TargetY=20", "VelocityParam=12", "Arc=false");
                RequireAct(document, "Hold", "Regist", "OffsetX=3", "OffsetType=Origin");
                RequireAct(document, "Spin", "Turn", "LookRight=true");
                RequireAct(document, "Pivot", "MoveWithTurn", "TargetX=50");
                Require(NamedNode(document, "Pivot").Element(Ns + "act").Element(Ns + "variants").Elements(Ns + "variant").Count() == 2,
                    "MoveWithTurn lost its turn animation");
                // The negative control for the family tokens below: no social or window class, no such token.
                Require(!Features(document).Contains("social") && !Features(document).Contains("windows"),
                    "a member with no social or window class declared social or windows");
            }
        }

        private static void ClassInstant()
        {
            using (var fixture = new Fixture())
            {
                XDocument document = ConvertWith(fixture, "instant classes",
                    Embedded("Face", "Look", A("LookRight", "false")),
                    Embedded("Nudge", "Offset", A("X", 2), A("Y", -3)),
                    Embedded("Hush", "Mute", A("Sound", "chime")),
                    Embedded("Raise", "BringToFront"),
                    Embedded("Vanish", "SelfDestruct", A("Duration", 3)));
                RequireAct(document, "Face", "Look", "LookRight=false");
                RequireAct(document, "Nudge", "Offset", "X=2", "Y=-3");
                RequireAct(document, "Hush", "Mute", "Sound=chime");
                RequireAct(document, "Raise", "BringToFront");
                RequireAct(document, "Vanish", "SelfDestruct", "Duration=3");
            }
        }

        private static void ClassBreeding()
        {
            using (var fixture = new Fixture())
            {
                // A member whose only lifecycle classes are these three still declares 'lifecycle'.
                ConfigureGraph(fixture, new[] {
                    S("Action", A("Name", "Stand"), A("Type", "Stay"), S("Animation", Pose("/p.png", 1))),
                    Embedded("Trail", "BreedMove", A("TargetX", 600), A("BornInterval", 4), A("BornBehavior", "Main")),
                    Embedded("Hop", "BreedJump", A("TargetX", 700), A("TargetY", 680), A("VelocityParam", 10), A("BornInterval", 3)),
                    Embedded("Drop", "BreedFall", A("BornInterval", 5), A("InitialVY", 2)) }, "Stand");
                XDocument document = fixture.Convert();
                Validate(document, "breeding classes");
                RequireAct(document, "Trail", "BreedMove", "TargetX=600", "BornInterval=4", "BornBehavior=Main");
                RequireAct(document, "Hop", "BreedJump", "TargetX=700", "TargetY=680", "VelocityParam=10", "BornInterval=3");
                RequireAct(document, "Drop", "BreedFall", "BornInterval=5", "InitialVY=2");
                Require(Features(document).Contains("lifecycle"), "BreedMove, BreedJump and BreedFall declared no lifecycle");
            }
        }

        private static void ClassSocial()
        {
            using (var fixture = new Fixture())
            {
                XDocument document = ConvertWith(fixture, "social classes",
                    Embedded("Seek", "ScanMove", A("Affordance", "Hug"), A("Behavior", "Idle"), A("TargetBehavior", "Idle"), A("TargetLook", "true")),
                    Embedded("Leap", "ScanJump", A("Affordance", "Hug"), A("Behavior", "Idle"), A("VelocityParam", 9), A("Arc", "true")),
                    Embedded("Watch", "ScanInteract", A("Affordance", "Wave"), A("Behavior", "Idle"), A("Look", "false"), A("Duration", 6)),
                    Embedded("Huddle", "Interact", A("Behavior", "Idle"), A("Duration", 6)));
                RequireAct(document, "Seek", "ScanMove", "Affordance=Hug", "Behavior=Idle", "TargetBehavior=Idle", "TargetLook=true");
                RequireAct(document, "Leap", "ScanJump", "Affordance=Hug", "VelocityParam=9", "Arc=true");
                RequireAct(document, "Watch", "ScanInteract", "Affordance=Wave", "Look=false");
                RequireAct(document, "Huddle", "Interact", "Behavior=Idle");
                Require(Features(document).Contains("social"), "social classes declared no social feature");
            }
            using (var fixture = new Fixture())
            {
                // A social class with no Affordance, so no offer can be what declares 'social': the class must.
                ConfigureGraph(fixture, new[] { Embedded("Huddle", "Interact", A("Behavior", "Main"), A("Duration", 6)) }, "Huddle");
                XDocument document = fixture.Convert();
                Validate(document, "Interact-only member");
                Require(Features(document).Contains("social"), "an Interact-only member declared no social feature");
            }
        }

        private static void ClassBroadcast()
        {
            using (var fixture = new Fixture())
            {
                XDocument document = ConvertWith(fixture, "deprecated Broadcast aliases",
                    Embedded("Call", "Broadcast", A("Affordance", "Wave"), A("Duration", 4)),
                    Embedded("CallStay", "BroadcastStay", A("Affordance", "Wave")),
                    Embedded("CallMove", "BroadcastMove", A("Affordance", "Wave"), A("TargetX", 300)),
                    Embedded("CallJump", "BroadcastJump", A("Affordance", "Wave"), A("TargetX", 300), A("TargetY", 600)));
                RequireAct(document, "Call", "Broadcast", "Affordance=Wave");
                RequireAct(document, "CallStay", "BroadcastStay", "Affordance=Wave");
                RequireAct(document, "CallMove", "BroadcastMove", "Affordance=Wave", "TargetX=300");
                RequireAct(document, "CallJump", "BroadcastJump", "Affordance=Wave", "TargetY=600");
                // The aliases offer their Affordance like any action (section 5: "Deprecated aliases").
                foreach (string name in new[] { "Call", "CallStay", "CallMove", "CallJump" })
                    Require((string)NamedNode(document, name).Element(Ns + "act").Elements(Ns + "offers").Elements(Ns + "offer")
                        .Select(o => o.Attribute("value")).SingleOrDefault() == "Wave", name + " lost its offer");
            }
        }

        private static void ClassComplex()
        {
            // Characteristics decides the feature tokens, split on commas and compared exactly; a scripted one
            // needs both, and a binding is judged by the action it binds.
            var cases = new[] {
                new { Cls = "ComplexMove", Own = "Breed", Bind = (string)null, Lifecycle = true, Social = false },
                new { Cls = "ComplexJump", Own = "Scan", Bind = (string)null, Lifecycle = false, Social = true },
                new { Cls = "ComplexMove", Own = "Breed ,Scan", Bind = (string)null, Lifecycle = false, Social = true },
                new { Cls = "ComplexJump", Own = "${'Breed'}", Bind = (string)null, Lifecycle = true, Social = true },
                new { Cls = "ComplexMove", Own = (string)null, Bind = "Breed,Scan", Lifecycle = true, Social = true },
            };
            foreach (var c in cases)
                using (var fixture = new Fixture())
                {
                    XElement complex = Embedded("Combo", c.Cls, A("TargetX", 400));
                    if (c.Own != null) complex.SetAttributeValue("Characteristics", c.Own);
                    XElement sequence = S("Action", A("Name", "Run"), A("Type", "Sequence"), S("ActionReference", A("Name", "Combo")));
                    if (c.Bind != null) sequence.Element("ActionReference").SetAttributeValue("Characteristics", c.Bind);
                    ConfigureGraph(fixture, new[] { complex, sequence }, "Run");
                    XDocument document = fixture.Convert();
                    string what = c.Cls + " Characteristics " + (c.Own ?? "bound " + c.Bind);
                    Validate(document, what);
                    Require((string)NamedNode(document, "Combo").Element(Ns + "act").Attribute("class") == c.Cls, what + " lost its class");
                    Require(Features(document).Contains("lifecycle") == c.Lifecycle && Features(document).Contains("social") == c.Social,
                        what + " declared lifecycle " + Features(document).Contains("lifecycle") + ", social " + Features(document).Contains("social"));
                }
        }

        private static void ClassWindows()
        {
            using (var fixture = new Fixture())
            {
                XDocument document = ConvertWith(fixture, "window classes",
                    Embedded("Carry", "WalkWithIE", A("TargetX", 500), A("IeOffsetX", 1), A("IeOffsetY", 2)),
                    Embedded("Ride", "FallWithIE", A("IeOffsetX", 0), A("Gravity", 2)),
                    Embedded("Vault", "JumpWithIE", A("TargetX", 500), A("TargetY", 600), A("IeOffsetY", 4)),
                    Embedded("Toss", "ThrowIE", A("InitialVX", 32), A("InitialVY", -10), A("Gravity", "0.5")),
                    Embedded("Shrink", "MinimizeIE", A("Duration", 6)));
                RequireAct(document, "Carry", "WalkWithIE", "TargetX=500", "IeOffsetX=1", "IeOffsetY=2");
                RequireAct(document, "Ride", "FallWithIE", "IeOffsetX=0", "Gravity=2");
                RequireAct(document, "Vault", "JumpWithIE", "TargetY=600", "IeOffsetY=4");
                RequireAct(document, "Toss", "ThrowIE", "InitialVX=32", "InitialVY=-10", "Gravity=0.5");
                RequireAct(document, "Shrink", "MinimizeIE", "Duration=6");
                Require(Features(document).Contains("windows"), "window classes declared no windows feature");
            }
        }

        // ---- hotspots and offers (grimoire/06 sections 3, 4.1 and 7)

        private static void HotspotLowering()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement animation = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Element("Animation");
                // Interleaved with the poses on purpose: the format puts a variant's hotspots after its poses.
                animation.AddFirst(S("Hotspot", A("Shape", "Rectangle"), A("Origin", "0,1"), A("Size", "4,3"), A("Behavior", "Idle")));
                animation.Add(S("Hotspot", A("Shape", "Ellipse"), A("Origin", "-2,2"), A("Size", "3,5")));
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "hotspot member");
                XElement variant = NamedNode(document, "Stand").Element(Ns + "act").Element(Ns + "variants").Element(Ns + "variant");
                Require(variant.Elements().Last().Name == Ns + "hotspots" && variant.Elements(Ns + "pose").Count() == 4,
                    "hotspots are not the variant's last child after its four poses");
                XElement[] spots = variant.Element(Ns + "hotspots").Elements(Ns + "hotspot").ToArray();
                Require(spots.Length == 2 && (string)spots[0].Attribute("origin") == "0,1" && (string)spots[0].Attribute("size") == "4,3"
                    && (string)spots[1].Attribute("origin") == "-2,2" && (string)spots[1].Attribute("size") == "3,5",
                    "hotspot origin or size lost");
                Require((string)spots[0].Attribute("shape") == "rect" && (string)spots[1].Attribute("shape") == "ellipse",
                    "hotspot shape is not the source's Rectangle or Ellipse");
                Require((string)spots[0].Attribute("behaviour") == "Idle", "hotspot lost its behaviour");
                Require(spots[1].Attribute("behaviour") == null, "a hotspot without a behaviour acquired one");
                Require(Features(document).Contains("hotspots"), "hotspot member declared no hotspots feature");
            }
            using (var fixture = new Fixture())
            {
                string[] plain = Features(fixture.Convert());
                Require(!plain.Contains("hotspots") && !plain.Contains("social"), "a member with no hotspot or offer declared hotspots or social");
            }
        }

        // The source matches a hotspot's Shape with equalsIgnoreCase (AnimationBuilder.java:192-196): any case of
        // Rectangle or Ellipse is that shape, a dotless i included (Java maps it to I), and a name that is neither in
        // any case still refuses.
        private static void HotspotShapeCase()
        {
            var shapes = new[] {
                new { Shape = "rectangle", Kind = "rect" }, new { Shape = "RECTANGLE", Kind = "rect" },
                new { Shape = "ELLIPSE", Kind = "ellipse" }, new { Shape = "eLLiPsE", Kind = "ellipse" },
                new { Shape = "Ell" + (char)0x131 + "pse", Kind = "ellipse" },
            };
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement animation = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Element("Animation");
                foreach (var shape in shapes) animation.Add(S("Hotspot", A("Shape", shape.Shape), A("Origin", "0,0"), A("Size", "2,2")));
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "case-varied hotspot member");
                string[] kinds = NamedNode(document, "Stand").Descendants(Ns + "hotspot").Select(h => (string)h.Attribute("shape")).ToArray();
                Require(kinds.SequenceEqual(shapes.Select(s => s.Kind)),
                    "a case variant of Rectangle or Ellipse did not lower to its shape: " + string.Join(", ", kinds));
            }
            foreach (string unknown in new[] { "rectangles", "ELIPSE" })
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Element("Animation")
                        .Add(S("Hotspot", A("Shape", unknown), A("Origin", "0,0"), A("Size", "2,2")));
                    fixture.Actions(actions);
                    Refusal(fixture, "TICK_HOTSPOT_SHAPE_UNSUPPORTED: Shape '" + unknown + "'");
                }
        }

        // The successor of the first lowering's "only Pose is supported in an Animation": a Hotspot converts, and
        // any other child or an unknown shape still refuses.
        private static void HotspotRefusal()
        {
            var inputs = new[] {
                new { Child = S("Hotspot", A("Shape", "Circle"), A("Origin", "0,0"), A("Size", "2,2")), Expected = "TICK_HOTSPOT_SHAPE_UNSUPPORTED" },
                new { Child = S("Constant", A("Name", "k"), A("Value", "1")), Expected = "only Pose and Hotspot are supported in an Animation" },
            };
            foreach (var input in inputs)
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Element("Animation").Add(input.Child);
                    fixture.Actions(actions);
                    Refusal(fixture, input.Expected);
                    Require(!Directory.Exists(fixture.Output), "hotspot refusal left output: " + input.Expected);
                }
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement animation = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Element("Animation");
                foreach (string target in new[] { "Ghost", "Idle" })
                    animation.Add(S("Hotspot", A("Shape", "Rectangle"), A("Origin", "0,0"), A("Size", "2,2"), A("Behavior", target)));
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "overlapping hotspots");
                Require(NamedNode(document, "Stand").Descendants(Ns + "hotspot").Select(h => (string)h.Attribute("behaviour"))
                    .SequenceEqual(new[] { "Ghost", "Idle" }), "missing hotspot lost its target or shadowed its neighbour");
            }
        }

        private static void OfferLowering()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement stand = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand");
                stand.SetAttributeValue("Affordance", "Hug");
                stand.SetAttributeValue("Condition", "${true}");
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk").SetAttributeValue("Affordance", " ");
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "offer member");
                XElement act = NamedNode(document, "Stand").Element(Ns + "act");
                XElement[] offers = act.Elements(Ns + "offers").Elements(Ns + "offer").ToArray();
                Require(offers.Length == 1 && (string)offers[0].Attribute("value") == "Hug", "a literal Affordance lost its offer");
                Require(Bound(act, "param", "Affordance") == "Hug", "a literal Affordance lost the parameter the scan classes read");
                string[] order = act.Elements().Select(e => e.Name.LocalName).ToArray();
                Require(order.SkipWhile(n => n == "param").SequenceEqual(new[] { "guard", "offers", "variants" }),
                    "act children leave the schema's param, guard, offers, variants order");
                XElement walk = NamedNode(document, "Walk").Element(Ns + "act");
                Require(walk.Element(Ns + "offers") == null && Bound(walk, "param", "Affordance") == " ",
                    "a Java-blank Affordance wrote an offer the runtime would skip");
                Require(Features(document).Contains("social"), "offer member declared no social feature");
            }
            using (var fixture = new Fixture())
            {
                // Onto an action without its own Affordance the runtime offers the bound parameter: no <offers>, social.
                XDocument behaviors = BuildBehaviors();
                behaviors.Descendants("Behavior").Single(b => (string)b.Attribute("Name") == "Idle").SetAttributeValue("Affordance", "Wave");
                fixture.Behaviors(behaviors);
                XDocument document = fixture.Convert();
                Validate(document, "bound offer member");
                Require(Bound(RootBehavior(document, "Idle").Element(Ns + "behaviour"), "bind", "Affordance") == "Wave"
                    && NamedNode(document, "Stand").Element(Ns + "act").Element(Ns + "offers") == null,
                    "an Affordance binding was not kept as a binding");
                Require(Features(document).Contains("social"), "a bound Affordance declared no social feature");
            }
        }

        private static void OfferBindingOverride()
        {
            foreach (string value in new[] { "Wave", "#{'Wave'}" })
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk").SetAttributeValue("Affordance", "Hug");
                actions.Descendants("ActionReference").First().SetAttributeValue("Affordance", value);
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "overridden offer");
                XElement act = NamedNode(document, "Walk").Element(Ns + "act");
                XElement bind = NamedNode(document, "Composite").Descendants(Ns + "bind").Single(p => (string)p.Attribute("name") == "Affordance");
                Require(Bound(act, "param", "Affordance") == "Hug" && act.Element(Ns + "offers") == null
                    && (string)bind.Attribute("value") == (value == "Wave" ? "Wave" : "'Wave'")
                    && (string)bind.Attribute("cache") == (value == "Wave" ? "none" : "frame"),
                    "a static offer masked the reference binding or the unbound default was lost");
            }
        }

        private static void MixedPoseGeometry()
        {
            using (var fixture = new Fixture())
            {
                SavePng(Path.Combine(fixture.Pack, "img", "A", "q.png"), true, 7, height: 4);
                XDocument source = BuildActions();
                foreach (XElement pose in source.Descendants("Pose").Where(p => (string)p.Attribute("Image") == "/q.png"))
                    pose.SetAttributeValue("ImageAnchor", "-2,9");
                fixture.Actions(source);
                XDocument document = fixture.Convert();
                XElement[] poses = NamedNode(document, "Stand").Element(Ns + "act").Element(Ns + "variants")
                    .Element(Ns + "variant").Elements(Ns + "pose").ToArray();
                Require(Geometry(poses[0], "ax", "ay", "w", "h").SequenceEqual(new[] { 2, 3, 4, 6 })
                    && Geometry(poses[1], "ax", "ay", "w", "h").SequenceEqual(new[] { -2, 9, 7, 4 }),
                    "mixed pose geometry lost each image's authored anchor or dimensions");
                Require(poses[3].Attribute("frame").Value == "-1" && poses[3].Attribute("right") == null,
                    "image-less pose acquired a visible frame");
                using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(fixture.MapPath)))
                    foreach (JsonElement frame in map.RootElement.GetProperty("frames").EnumerateArray())
                    {
                        int[] anchor = frame.GetProperty("image").GetString() == "img/A/q.png" ? new[] { -2, 9 } : new[] { 2, 3 };
                        Require(frame.GetProperty("anchor").EnumerateArray().Select(v => v.GetInt32()).SequenceEqual(anchor),
                            "mixed frame map replaced authored anchors with a shared default");
                    }
                CheckGeometrySheet(fixture, document, 7, 6);
            }
        }

        private static void ExplicitRightGeometry()
        {
            using (var fixture = new Fixture())
            {
                SavePng(Path.Combine(fixture.Pack, "img", "A", "q.png"), true, 7, height: 4);
                XDocument source = BuildActions();
                XElement pose = source.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand")
                    .Element("Animation").Elements("Pose").First();
                pose.SetAttributeValue("ImageAnchor", "1,5");
                pose.SetAttributeValue("ImageRight", "/q.png");
                fixture.Actions(source);
                XDocument document = fixture.Convert();
                XElement emitted = NamedNode(document, "Stand").Element(Ns + "act").Element(Ns + "variants")
                    .Element(Ns + "variant").Elements(Ns + "pose").First();
                Require(Geometry(emitted, "ax", "ay", "w", "h", "rw", "rh")
                    .SequenceEqual(new[] { 1, 5, 4, 6, 7, 4 }),
                    "explicit right image lost left anchor or independent right dimensions");
                using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(fixture.MapPath)))
                {
                    JsonElement[] frames = map.RootElement.GetProperty("frames").EnumerateArray().ToArray();
                    int left = int.Parse(emitted.Attribute("frame").Value), right = int.Parse(emitted.Attribute("right").Value);
                    Require(left != right && frames.Single(f => f.GetProperty("frame").GetInt32() == left).GetProperty("image").GetString() == "img/A/p.png"
                        && frames.Single(f => f.GetProperty("frame").GetInt32() == right).GetProperty("image").GetString() == "img/A/q.png",
                        "explicit right pose points at a left or mirrored source frame");
                    Require(frames.Where(f => f.GetProperty("frame").GetInt32() == left || f.GetProperty("frame").GetInt32() == right)
                        .All(f => f.GetProperty("anchor").EnumerateArray().Select(v => v.GetInt32()).SequenceEqual(new[] { 1, 5 })),
                        "explicit pair frame map lost the authored left anchor");
                }
                CheckGeometrySheet(fixture, document, 7, 6);
            }
        }

        private static void PairAnchorCache()
        {
            using (var fixture = new Fixture())
            {
                XDocument source = BuildActions();
                XElement animation = source.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Element("Animation");
                animation.RemoveNodes();
                XElement first = Pose("/q.png", 2), second = Pose("/q.png", 3);
                first.SetAttributeValue("ImageAnchor", "1,5"); second.SetAttributeValue("ImageAnchor", "-3,8");
                first.SetAttributeValue("ImageRight", "/p.png"); second.SetAttributeValue("ImageRight", "/p.png");
                animation.Add(first, second);
                // Other actions must not preload this pair with the fixture's default anchor.
                foreach (XElement other in source.Descendants("Action").Where(a => (string)a.Attribute("Name") != "Stand").Descendants("Pose"))
                    if ((string)other.Attribute("Image") == "/q.png") other.SetAttributeValue("Image", "/p.png");
                fixture.Actions(source);
                XDocument document = fixture.Convert();
                XElement[] poses = NamedNode(document, "Stand").Element(Ns + "act").Element(Ns + "variants")
                    .Element(Ns + "variant").Elements(Ns + "pose").ToArray();
                Require(poses.Length == 2 && poses.All(p => Geometry(p, "ax", "ay").SequenceEqual(new[] { 1, 5 })),
                    "same image-pair identity did not retain its first loaded anchor");
                using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(fixture.MapPath)))
                {
                    JsonElement[] frames = map.RootElement.GetProperty("frames").EnumerateArray()
                        .Where(f => f.GetProperty("image").GetString() == "img/A/q.png").ToArray();
                    Require(frames.Length == 1 && frames[0].GetProperty("anchor").EnumerateArray().Select(v => v.GetInt32()).SequenceEqual(new[] { 1, 5 })
                        && poses.Select(p => p.Attribute("frame").Value).Distinct().Count() == 1,
                        "pair-cache parity map disagrees with the effective pose anchor or duplicates its frame");
                    int right = int.Parse(poses[0].Attribute("right").Value);
                    JsonElement[] rightFrames = map.RootElement.GetProperty("frames").EnumerateArray()
                        .Where(f => f.GetProperty("frame").GetInt32() == right).ToArray();
                    Require(rightFrames.Length == 1 && poses.Select(p => p.Attribute("right").Value).Distinct().Count() == 1
                        && rightFrames[0].GetProperty("anchor").EnumerateArray().Select(v => v.GetInt32()).SequenceEqual(new[] { 1, 5 }),
                        "pair-cache right parity map disagrees with the effective pose anchor or duplicates its frame");
                }
            }
        }

        private static IEnumerable<int> Geometry(XElement pose, params string[] names)
        { return names.Select(name => int.Parse(pose.Attribute(name).Value)); }

        private static void PairAnchorPreloadOrder()
        {
            using (var fixture = new Fixture())
            {
                XDocument source = BuildActions();
                XElement direct = Pose("/q.png", 1), nested = Pose("/q.png", 1);
                direct.SetAttributeValue("ImageAnchor", "8,-4"); nested.SetAttributeValue("ImageAnchor", "-3,9");
                // It is unused and the nested child precedes the direct animation in XML.
                // Source construction still loads the direct animation before the child's pair.
                source.Root.Element("ActionList").AddFirst(S("Action", A("Name", "UnusedPreload"), A("Type", "Sequence"),
                    S("Action", A("Name", "PreloadChild"), A("Type", "Stay"), S("Animation", nested)),
                    S("Animation", direct)));
                fixture.Actions(source);
                XDocument document = fixture.Convert();
                XElement stand = NamedNode(document, "Stand").Element(Ns + "act").Element(Ns + "variants").Element(Ns + "variant");
                XElement q = stand.Elements(Ns + "pose").ElementAt(1);
                Require(Geometry(q, "ax", "ay").SequenceEqual(new[] { 8, -4 }),
                    "unused action or direct-before-nested pair preload order was ignored");
                XElement child = NamedNode(document, "PreloadChild").Element(Ns + "act").Element(Ns + "variants").Element(Ns + "variant").Element(Ns + "pose");
                Require(Geometry(child, "ax", "ay").SequenceEqual(new[] { 8, -4 }),
                    "nested action replaced the pair anchor loaded by its parent's direct animation");
            }
        }

        private static void RightOnlyRefusal()
        {
            using (var fixture = new Fixture())
            {
                XDocument source = BuildActions();
                source.Descendants("Pose").Single(p => p.Attribute("Image") == null).SetAttributeValue("ImageRight", "/q.png");
                fixture.Actions(source);
                Refusal(fixture, "TICK_RIGHT_ONLY_UNSUPPORTED");
                Require(!Directory.Exists(fixture.Output), "right-only refusal left a partial output");
            }
        }

        private static void PairAnchorIdentity()
        {
            using (var fixture = new Fixture())
            {
                // Register this exact fixture path so cleanup includes its containing directory.
                fixture.Write("img/A/sub/p.png", "");
                SavePng(Path.Combine(fixture.Pack, "img", "A", "sub", "p.png"), false);
                XElement plain = Pose("/p.png", 1), alias = Pose("p.png", 1), explicitSame = Pose("/p.png", 1),
                    upperCase = Pose("/P.png", 1), repeated = Pose("/sub//p.png", 1), collapsed = Pose("/sub/p.png", 1),
                    explicitAlias = Pose("/p.png", 1);
                plain.SetAttributeValue("ImageAnchor", "1,5"); alias.SetAttributeValue("ImageAnchor", "-2,6");
                explicitSame.SetAttributeValue("ImageAnchor", "2,4"); explicitSame.SetAttributeValue("ImageRight", "/p.png");
                upperCase.SetAttributeValue("ImageAnchor", "3,3");
                repeated.SetAttributeValue("ImageAnchor", "4,2"); collapsed.SetAttributeValue("ImageAnchor", "9,8");
                explicitAlias.SetAttributeValue("ImageAnchor", "8,9"); explicitAlias.SetAttributeValue("ImageRight", "//p.png");
                fixture.Actions(new XDocument(S("Mascot", S("ActionList", S("Action", A("Name", "Stand"), A("Type", "Stay"),
                    S("Animation", plain, alias, explicitSame, upperCase, repeated, collapsed, explicitAlias))))));
                fixture.Behaviors(new XDocument(S("Mascot", S("BehaviorList", S("Behavior", A("Name", "Main"),
                    A("Action", "Stand"), A("Frequency", 1))))));
                XDocument document = fixture.Convert();
                XElement[] poses = NamedNode(document, "Stand").Element(Ns + "act").Element(Ns + "variants")
                    .Element(Ns + "variant").Elements(Ns + "pose").ToArray();
                Require(poses.Length == 7 && Geometry(poses[0], "ax", "ay").SequenceEqual(new[] { 1, 5 })
                    && Geometry(poses[1], "ax", "ay").SequenceEqual(new[] { 1, 5 }),
                    "image-pair left leading separator aliases acquired independent anchors");
                Require(Geometry(poses[2], "ax", "ay").SequenceEqual(new[] { 2, 4 })
                    && Geometry(poses[6], "ax", "ay").SequenceEqual(new[] { 2, 4 })
                    && poses[2].Attribute("right") != null && poses[6].Attribute("right") != null,
                    "image-pair absent right and explicit same right shared an anchor or lost explicit pixels");
                Require(Geometry(poses[3], "ax", "ay").SequenceEqual(new[] { 3, 3 }),
                    "image-pair cache key lost Java ordinal case sensitivity");
                Require(Geometry(poses[4], "ax", "ay").SequenceEqual(new[] { 4, 2 })
                    && Geometry(poses[5], "ax", "ay").SequenceEqual(new[] { 4, 2 }),
                    "image-pair repeated internal separators acquired independent anchors");
            }
        }

        private static void RightPathRefusal()
        {
            using (var fixture = new Fixture())
            {
                XDocument source = BuildActions();
                source.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand")
                    .Element("Animation").Elements("Pose").First().SetAttributeValue("ImageRight", "q.png");
                fixture.Actions(source);
                Refusal(fixture, "TICK_RIGHT_PATH_UNSUPPORTED");
                Require(!Directory.Exists(fixture.Output), "member-relative right-path refusal left a partial output");
            }
        }

        private static void CheckGeometrySheet(Fixture fixture, XDocument document, int width, int height)
        {
            XElement image = document.Root.Element(Ns + "image");
            int tilesX = int.Parse(image.Element(Ns + "tilesx").Value), tilesY = int.Parse(image.Element(Ns + "tilesy").Value);
            using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(fixture.MapPath)))
            using (var bytes = new MemoryStream(Convert.FromBase64String(image.Element(Ns + "png").Value)))
            using (var sheet = new Bitmap(bytes))
            {
                Require(sheet.Width / tilesX == width && sheet.Height / tilesY == height,
                    "mixed sheet cell is not the maximum source width and height");
                foreach (JsonElement frame in map.RootElement.GetProperty("frames").EnumerateArray())
                {
                    int index = frame.GetProperty("frame").GetInt32();
                    using (var original = new Bitmap(Path.Combine(fixture.Pack, frame.GetProperty("image").GetString().Replace('/', Path.DirectorySeparatorChar))))
                    {
                        Require(frame.GetProperty("size").EnumerateArray().Select(v => v.GetInt32()).SequenceEqual(new[] { original.Width, original.Height }),
                            "mixed frame map replaced authored dimensions with cell dimensions");
                        var cell = new Rectangle((index % tilesX) * width, (index / tilesX) * height, width, height);
                        Require(PixelBytes(sheet, new Rectangle(cell.X, cell.Y, original.Width, original.Height))
                            .SequenceEqual(PixelBytes(original, new Rectangle(0, 0, original.Width, original.Height))),
                            "mixed sprite pixels are not copied at the cell top-left");
                        if (original.Width < width)
                            Require(PixelBytes(sheet, new Rectangle(cell.X + original.Width, cell.Y, width - original.Width, height)).All(b => b == 0),
                                "mixed sprite right padding is not transparent");
                        if (original.Height < height)
                            Require(PixelBytes(sheet, new Rectangle(cell.X, cell.Y + original.Height, original.Width, height - original.Height)).All(b => b == 0),
                                "mixed sprite bottom padding is not transparent");
                    }
                }
            }
        }

        private static void ExistingOutputRefusal()
        {
            using (var fixture = new Fixture())
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fixture.XmlPath));
                File.WriteAllText(fixture.XmlPath, "owner xml", new UTF8Encoding(false));
                File.WriteAllText(fixture.MapPath, "owner map", new UTF8Encoding(false));
                Refusal(fixture, "TICK_OUTPUT_EXISTS");
                // tick-existing-output-refusal removes the early directory check. This invalid pack then fails during
                // preparation. Accepting any refusal here would let that mutation survive.
                fixture.Actions(new XDocument(S("Mascot", S("ActionList"))));
                Refusal(fixture, "TICK_OUTPUT_EXISTS");
                Require(File.ReadAllText(fixture.XmlPath) == "owner xml" && File.ReadAllText(fixture.MapPath) == "owner map",
                    "existing output changed during refusal");
            }
        }

        /// <summary>F-A23 (Codex A's review of the draft): a new output named with a trailing separator, either one, publishes
        /// its member and map as the plain name does, with no staging folder left inside the output or beside it.</summary>
        private static void TrailingSeparatorOutput()
        {
            foreach (char separator in new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar })
                using (var fixture = new Fixture())
                {
                    string spelled = fixture.Output + separator;
                    string failure = null;
                    try { TickPackEmitter.ConvertPack(fixture.Pack, spelled); }
                    catch (InvalidDataException error) { failure = error.Message; }
                    string[] staged = StrayEntries(fixture);
                    Require(failure == null && File.Exists(fixture.XmlPath) && File.Exists(fixture.MapPath) && staged.Length == 0,
                        "trailing separator: output '" + spelled + "' did not publish its member and map ("
                        + (failure ?? "no refusal") + "; " + staged.Length + " staging folder(s) left)");
                }
        }

        /// <summary>Whatever the fixture holds besides its source pack, its output and the output's member folder, removed
        /// before the caller's verdict so the fixture's own disposal cannot replace that failure with its own. Found by
        /// position, not by name, so a staging folder of any name is found.</summary>
        private static string[] StrayEntries(Fixture fixture)
        {
            var stray = new List<string>();
            foreach (string entry in Directory.GetFileSystemEntries(fixture.Root))
                if (!string.Equals(entry, fixture.Pack, StringComparison.OrdinalIgnoreCase) && !string.Equals(entry, fixture.Output, StringComparison.OrdinalIgnoreCase))
                    stray.Add(entry);
            if (Directory.Exists(fixture.Output))
                foreach (string entry in Directory.GetFileSystemEntries(fixture.Output))
                    if (!string.Equals(entry, Path.GetDirectoryName(fixture.XmlPath), StringComparison.OrdinalIgnoreCase)) stray.Add(entry);
            foreach (string entry in stray)
                if (Directory.Exists(entry)) Directory.Delete(entry, true); else if (File.Exists(entry)) File.Delete(entry);
            return stray.ToArray();
        }

        /// <summary>F-A23 (Codex A's review of 1e80a225): an output whose folder name is 215 characters publishes as it did at
        /// 7e4d430d. The staging sibling's name must not grow with the output's: the leaf plus a 41-character suffix passed
        /// the 255-character limit. No staging folder is left beside it.</summary>
        private static void LongOutputLeaf()
        {
            using (var fixture = new Fixture())
            {
                string output = Path.Combine(fixture.Root, new string('o', 215));
                string failure = null;
                try
                {
                    try { TickPackEmitter.ConvertPack(fixture.Pack, output); }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { failure = error.GetType().Name + ": " + error.Message; }
                    bool published = File.Exists(Path.Combine(output, "A", "animations.xml")) && File.Exists(Path.Combine(output, "A", "parity-map.json"));
                    var stray = new List<string>();
                    foreach (string entry in Directory.GetFileSystemEntries(fixture.Root))
                        if (!string.Equals(entry, fixture.Pack, StringComparison.OrdinalIgnoreCase) && !string.Equals(entry, output, StringComparison.OrdinalIgnoreCase))
                            stray.Add(entry);
                    foreach (string entry in stray) if (Directory.Exists(entry)) Directory.Delete(entry, true);
                    Require(failure == null && published && stray.Count == 0,
                        "long output leaf: a 215-character output folder name did not publish its member and map ("
                        + (failure ?? "no failure") + "; " + stray.Count + " staging folder(s) left)");
                }
                finally
                {
                    if (Directory.Exists(output)) Directory.Delete(output, true);
                }
            }
        }

        /// <summary>F-A23: a second writer publishes the output after this conversion passed its TICK_OUTPUT_EXISTS check
        /// and before it writes (the window two simultaneous paritypack runs on one new directory both fell into). This one
        /// is refused, the other writer's member is left exactly as it published it, and no staging sibling remains.
        /// WITNESS: the same conversion with no second writer publishes its member.</summary>
        private static void ConcurrentOutputClaim()
        {
            using (var fixture = new Fixture())
            {
                TickPackEmitter.AfterOutputCheckForSelfTest = delegate (string outDir)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(fixture.XmlPath));
                    File.WriteAllText(fixture.XmlPath, "first writer xml", new UTF8Encoding(false));
                    File.WriteAllText(fixture.MapPath, "first writer map", new UTF8Encoding(false));
                };
                try { Refusal(fixture, "TICK_OUTPUT_EXISTS"); }
                finally { TickPackEmitter.AfterOutputCheckForSelfTest = null; }
                Require(File.ReadAllText(fixture.XmlPath) == "first writer xml" && File.ReadAllText(fixture.MapPath) == "first writer map",
                    "concurrent output: the refused writer replaced the first writer's published member");
                string[] staged = StrayEntries(fixture);
                Require(staged.Length == 0 && Directory.GetFileSystemEntries(fixture.Root).Length == 2,
                    "concurrent output: the refused writer left its staging directory beside the output");
            }
            using (var fixture = new Fixture())
            {
                XDocument document = fixture.Convert();
                Require(document.Root.Name.Namespace == Ns && Directory.GetFileSystemEntries(fixture.Root).Length == 2,
                    "concurrent output: WITNESS a lone writer did not publish its member, or left its staging directory");
            }
        }

        private static void PrivateReferenceRefusal()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").First().Add(S("ActionReference", A("Name", "Inline")));
                fixture.Actions(actions);
                Refusal(fixture, "missing global action 'Inline'");
                Require(!Directory.Exists(fixture.Output), "private-action reference refusal left a partial output");
            }
        }

        private static void PrivateBehaviorRefusal()
        {
            using (var fixture = new Fixture())
            {
                XDocument behaviors = BuildBehaviors();
                behaviors.Descendants("Behavior").First().SetAttributeValue("Action", "Inline");
                fixture.Behaviors(behaviors);
                Refusal(fixture, "behaviour names missing global action 'Inline'");
                Require(!Directory.Exists(fixture.Output), "private behavior action refusal left a partial output");
            }
        }

        private static void JavaHexLiterals()
        {
            CheckRawLiterals(new[] { "2f" }, false);
            CheckRawLiterals(new[] { "0x1p4", "-0X1.8P-4F", "+0x.8p+2d", "0x1p99999", "0x1p-99999" }, true);
        }

        private static void JavaWhitespaceLiterals()
        {
            // Java's numeric reader strips only U+0000 through U+0020. Each of these
            // larger separators makes the padded spelling a string. ASCII space is the numeric control.
            var paddingCases = new[] { " ", "\u0085", "\u00a0", "\u2007", "\u3000", "\u2028", "\u2029" };
            CheckRawLiterals(paddingCases.SelectMany(padding => new[] { padding + "0x1p4", "0x1p4" + padding,
                padding + "0x1p4" + padding }), true);
        }

        private static int HexTokenCount(XDocument member)
        {
            return member.Root.Element(Ns + "header").Element(Ns + "features").Value.Split(' ')
                .Count(token => token == "hex-literals");
        }

        private static void CheckRawLiterals(IEnumerable<string> literals, bool needsHex)
        {
            foreach (string literal in literals)
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Descendants("Action").First().SetAttributeValue("Duration", literal);
                    actions.Root.Element("ActionList").Add(S("Action", A("Name", "Pace"), A("Type", "Stay"),
                        A("Speed", literal), A("Duration", "${Speed*2}"), S("Animation", Pose("/p.png", 1))));
                    fixture.Actions(actions);
                    XDocument document = fixture.Convert();
                    Require(HexTokenCount(document) == (needsHex ? 1 : 0), "wrong hex-literals count for '" + literal + "'");
                    Require(Bound(NamedNode(document, "Composite").Element(Ns + "act"), "param", "Duration") == literal,
                        "the standard literal changed during conversion");
                    Require(Bound(NamedNode(document, "Pace").Element(Ns + "act"), "param", "Speed") == literal,
                        "the custom literal changed during conversion");
                }
        }

        // One qualifying value per document, so a parameter cannot hide a missing binding or vice versa.
        private static void HexLiteralSites()
        {
            foreach (string site in new[] { "act", "child", "behaviour" })
                foreach (string name in new[] { "TargetX", "Speed" })
                    foreach (string literal in new[] { "0x1p4", " -0X1.8P-4F ", "+0x.8p+2d" })
                        CheckHexLiteralSite(site, name, literal);
        }

        private static void CheckHexLiteralSite(string site, string name, string literal)
        {
            using (var fixture = new Fixture())
            {
                SetLiteralAtSite(fixture, site, name, literal);
                XDocument output = fixture.Convert();
                int matching = output.Descendants(Ns + (site == "act" ? "param" : "bind"))
                    .Count(p => p.Parent.Name == Ns + site && (string)p.Attribute("name") == name
                        && (string)p.Attribute("value") == literal && (string)p.Attribute("cache") == "none");
                Require(matching == 1 && HexTokenCount(output) == 1, "missing hex literal at " + site + "/" + name + " for '" + literal + "'");
            }
        }

        private static void SetLiteralAtSite(Fixture fixture, string site, string name, string literal)
        {
            XDocument actions = BuildActions(), behaviours = BuildBehaviors();
            XElement composite = actions.Descendants("Action").First();
            XElement walk = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk");
            XElement target = site == "child" ? walk : composite;
            target.SetAttributeValue("Speed", "2");
            target.SetAttributeValue("Duration", "${Speed*2}");
            XElement source = site == "act" ? composite : site == "child" ? composite.Element("ActionReference")
                : behaviours.Descendants("Behavior").First();
            source.SetAttributeValue(name, literal);
            fixture.Actions(actions);
            fixture.Behaviors(behaviours);
        }

        private static void RequirePaddingRefusal(string site, string name, string value, string code)
        {
            using (var fixture = new Fixture())
            {
                SetLiteralAtSite(fixture, site, name, value);
                Refusal(fixture, "TICK_NUMERIC_PADDING: member 'A', attribute '" + name + "' contains U+" + code);
                Require(!Directory.Exists(fixture.Output), "a refused padded number left a partial pack");
            }
        }

        private static void NumericPaddingCompatibility()
        {
            const string mixedPadding = "\u20092\u00a0";
            foreach (string site in new[] { "act", "child", "behaviour" })
                foreach (string name in new[] { "TargetX", "Speed" })
                {
                    foreach (string value in new[] { "\u00a02", "2\u00a0", "\u00a02\u00a0", " \u00a0 -2.5e+3D \u00a0 ", "+.5F\u00a0" })
                        RequirePaddingRefusal(site, name, value, "00A0");
                    RequirePaddingRefusal(site, name, mixedPadding, "2009");
                }
            // All .NET whitespace above Java's U+0020 trim boundary, including NEL, Zs, Zl and Zp.
            const string spaces = "\u0085\u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007"
                + "\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000";
            foreach (char space in spaces)
                RequirePaddingRefusal("act", "TargetX", space + "2", ((int)space).ToString("X4"));
            RequirePaddingRefusal("child", "TargetX", "\u00a0NaN\u00a0", "00A0");
            RequirePaddingRefusal("act", "Speed", "\u00a0-Infinity", "00A0");
            RequirePaddingRefusal("behaviour", "TargetX", "+Infinity \u202f", "202F");
            RequirePaddingRefusal("act", "TargetX", "2 \u2007\u2009", "2007");
            CheckRawLiterals(new[] { mixedPadding.Trim(), " 2 ", " NaN ", "+Infinity", "\u00a0two\u00a0", "2\u00a03",
                "\u00a02e+", "\u2007NaNf", "InfinityD\u3000", "\u200b2", "\u2009\u0662" }, false);
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                // Mute drops the slash. Removing just NBSP would leave the thin space for older hosts to trim.
                actions.Root.Element("ActionList").Add(Embedded("Hush", "Mute", A("Sound", "/" + mixedPadding)));
                fixture.Member("B");
                fixture.Write("img/B/conf/actions.xml", actions.ToString());
                fixture.Write("img/B/conf/behaviors.xml", BuildBehaviors().ToString());
                var members = TickPackEmitter.PrepareMembers(fixture.Pack, true);
                Require(members.Single(m => m.Name == "A").Error == null, "the clean sibling was refused");
                string error = members.Single(m => m.Name == "B").Error;
                Require(error != null && error.Contains("TICK_NUMERIC_PADDING: member 'B', attribute 'Sound' contains U+2009"),
                    "wrong member or attribute for the normalized Mute value: " + error);
                Require(error.EndsWith("Remove all surrounding whitespace if you intended a number.", StringComparison.Ordinal),
                    "the mixed-padding remedy must cover the thin space as well as U+00A0: " + error);
            }
            using (var fixture = new Fixture())
            {
                SetLiteralAtSite(fixture, "act", "TargetX", "${'\u00a02\u00a0'}");
                XElement script = NamedNode(fixture.Convert(), "Composite").Element(Ns + "act")
                    .Elements(Ns + "param").Single(p => (string)p.Attribute("name") == "TargetX");
                Require((string)script.Attribute("cache") == "action" && ((string)script.Attribute("value")).Contains("\u00a02\u00a0"),
                    "the script containing a padded string changed during conversion");
            }
        }

        private static void HexLiteralExclusions()
        {
            CheckRawLiterals(new[] { "0x10", "0x1p", "0x.p2", "0x1p4!", "value 0x1p4", "2.5e3D" }, false);
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Root.Element("ActionList").Add(S("Action", A("Name", "0x1p4"), A("Type", "Stay"),
                    A("Duration", "${'0x1p4'}"), S("Animation", Pose("/p.png", 1))));
                actions.Descendants("Action").First().Add(S("ActionReference", A("Name", "0x1p4")));
                fixture.Actions(actions);
                XDocument output = fixture.Convert();
                Require(NamedNode(output, "Composite").Descendants(Ns + "child").Any(child => (string)child.Attribute("animation") == "0x1p4"),
                    "the exclusion fixture must emit the hex-looking action name as a child reference");
                XElement script = NamedNode(output, "0x1p4").Element(Ns + "act").Element(Ns + "param");
                Require((string)script.Attribute("cache") == "action" && ((string)script.Attribute("value")).Contains("0x1p4")
                    && HexTokenCount(output) == 0, "a name or script string acquired the literal feature");
            }
        }

        private static void HexLiteralMembers()
        {
            foreach (string tagged in new[] { "A", "B" })
                using (var fixture = new Fixture())
                {
                    fixture.Member("B");
                    XDocument actions = BuildActions();
                    XElement action = actions.Descendants("Action").First();
                    action.SetAttributeValue("Duration", "0x1p4");
                    action.SetAttributeValue("TargetX", "0x1p1");
                    fixture.Write("img/" + tagged + "/conf/actions.xml", actions.ToString());
                    fixture.Write("img/" + tagged + "/conf/behaviors.xml", BuildBehaviors().ToString());
                    XDocument a = fixture.Convert("A");
                    XDocument b = XDocument.Load(Path.Combine(fixture.Output, "B", "animations.xml"));
                    Require(HexTokenCount(a) == (tagged == "A" ? 1 : 0) && HexTokenCount(b) == (tagged == "B" ? 1 : 0),
                        "hex-literals must appear exactly once on " + tagged + " alone");
                }
        }

        private static string[] RouteNames(XDocument document)
        {
            XElement route = Nodes(document).Single(n => n.Element(Ns + "route") != null);
            return route.Element(Ns + "sequence").Elements(Ns + "next")
                .Select(e => Nodes(document).Single(n => n.Attribute("id").Value == e.Value)
                    .Element(Ns + "behaviour").Attribute("name").Value).ToArray();
        }

        private static void DeclarationOrder()
        {
            using (var fixture = new Fixture())
                Require(RouteNames(fixture.Convert()).SequenceEqual(new[] { "Main", "Idle", "BornBehavior", "ChangeBehavior" }),
                    "root route changed declaration order");
        }

        private static void MissingAddFalse()
        {
            using (var fixture = new Fixture())
            {
                XDocument source = BuildBehaviors();
                source.Descendants("NextBehaviorList").First().Attribute("Add").Remove();
                fixture.Behaviors(source);
                Require(RootBehavior(fixture.Convert(), "Main").Element(Ns + "behaviour").Attribute("add").Value == "false",
                    "present next list with missing Add became additive");
            }
        }

        private static void DuplicateRoot()
        {
            using (var fixture = new Fixture())
            {
                XDocument source = BuildBehaviors();
                source.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "Main"), A("Action", "Walk"),
                    A("Frequency", 23), A("Duration", 101)));
                fixture.Behaviors(source);
                XDocument document = fixture.Convert();
                Require(RouteNames(document).SequenceEqual(new[] { "Main", "Idle", "BornBehavior", "ChangeBehavior" }),
                    "duplicate root did not retain first position");
                XElement root = RootBehavior(document, "Main");
                XElement behavior = root.Element(Ns + "behaviour");
                Require(behavior.Attribute("runs").Value == "Walk" && behavior.Attribute("frequency").Value == "23"
                    && Bound(behavior, "bind", "Duration") == "101" && behavior.Attribute("add").Value == "true",
                    "duplicate root did not use last definition");
                using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(fixture.MapPath)))
                    Require(map.RootElement.GetProperty("behaviours").GetProperty(root.Attribute("id").Value).GetString()
                        == "A|conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Behavior[5]", "duplicate root refKey points at discarded definition");
            }
        }

        private static void SelectionConstants()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Root.AddFirst(S("Constant", A("Name", "threshold"), A("Value", "1")));
                fixture.Actions(actions);
                XDocument behaviors = BuildBehaviors();
                behaviors.Descendants("Behavior").First().SetAttributeValue("Condition",
                    "${mascot.totalCount < threshold && threshold === '07' && 'threshold'.length === 9}");
                // The source collects *all* root constants before selection, including ones after the list.
                behaviors.Root.Add(S("Constant", A("Name", "threshold"), A("Value", "07")));
                behaviors.Root.Add(S("Constant", A("Name", "totalCount"), A("Value", "shadow")));
                fixture.Behaviors(behaviors);
                XDocument emitted = fixture.Convert();
                Require(emitted.Descendants().Attributes("when").Any(a =>
                    a.Value == "mascot.totalCount < \"07\" && \"07\" === '07' && 'threshold'.length === 9"),
                    "selection constant lost its source string value, override order, or literal boundary");
            }
        }

        private static void EnclosingConditions()
        {
            using (var fixture = new Fixture())
            {
                XDocument source = BuildBehaviors();
                XElement main = source.Descendants("Behavior").First();
                main.SetAttributeValue("Condition", "true");
                main.ReplaceWith(S("Condition", A("Condition", "false"), new XElement(main)));
                main = source.Descendants("Behavior").First();
                XElement list = main.Element("NextBehaviorList");
                XElement[] references = list.Elements().ToArray();
                references[0].SetAttributeValue("Condition", "true");
                foreach (XElement reference in references) reference.Remove();
                list.Add(S("Condition", A("Condition", "false"), references));
                fixture.Behaviors(source);
                XDocument document = fixture.Convert();
                XElement root = RootBehavior(document, "Main");
                XElement route = Nodes(document).Single(n => n.Element(Ns + "route") != null);
                XElement edge = route.Element(Ns + "sequence").Elements(Ns + "next").Single(e => e.Value == root.Attribute("id").Value);
                Require(edge.Attribute("when").Value == "(false) && (true)", "enclosing root condition was dropped");
                Require(root.Element(Ns + "sequence").Elements(Ns + "next").First().Attribute("when").Value == "(false) && (true)",
                    "enclosing next-reference condition was dropped");
            }
        }

        private static void PrepareAllMembers()
        {
            using (var fixture = new Fixture())
            {
                fixture.Member("B");
                XDocument actions = BuildActions();
                // A body outside the grammar, now that a well-formed one converts.
                actions.Descendants("Action").First().SetAttributeValue("Duration", "${2 +}");
                fixture.Write("img/B/conf/actions.xml", actions.ToString());
                fixture.Write("img/B/conf/behaviors.xml", BuildBehaviors().ToString());
                Refusal(fixture, "TICK_EXPRESSION_UNSUPPORTED Duration");
                Require(!Directory.Exists(fixture.Output), "member A was written before invalid member B was prepared");
            }
        }

        // N-audit-1106-380: PrepareMembers parsed every member's configuration twice, once for the RuntimeSchema census
        // and once to build it. Two good members take two parses; a member whose parse fails is parsed again by the
        // build loop so its refusal is raised (and captured) exactly as before, which makes three members four parses.
        private static void PrepareParsesOnce()
        {
            using (var fixture = new Fixture())
            {
                fixture.Member("B");
                List<TickPackEmitter.PreparedMember> good = TickPackEmitter.PrepareMembers(fixture.Pack, false);
                Require(good.Count == 2 && good.All(m => m.Error == null && !m.Skipped),
                    "WITNESS prepare parses: the two-member fixture did not prepare both members");
                Require(TickPackEmitter.LastPrepareParseCount == 2,
                    "prepare parses: two members took " + TickPackEmitter.LastPrepareParseCount + " configuration parses, not one each");
                fixture.Member("C");
                fixture.Write("img/C/conf/actions.xml", "<Mascot><ActionList>");
                fixture.Write("img/C/conf/behaviors.xml", BuildBehaviors().ToString());
                List<TickPackEmitter.PreparedMember> mixed = TickPackEmitter.PrepareMembers(fixture.Pack, true);
                TickPackEmitter.PreparedMember broken = mixed.SingleOrDefault(m => m.Name == "C");
                Require(mixed.Count == 3 && broken != null && !string.IsNullOrEmpty(broken.Error)
                    && mixed.Where(m => m.Name != "C").All(m => m.Error == null),
                    "WITNESS prepare parses: a member whose configuration does not parse was not captured as refused beside two prepared ones");
                Require(TickPackEmitter.LastPrepareParseCount == 4,
                    "prepare parses: two good members and one unparseable member took " + TickPackEmitter.LastPrepareParseCount
                    + " configuration parses, not one each plus the refused member's second");
            }
        }

        private static void CrossSchemaRefusal()
        {
            using (var fixture = new Fixture())
            {
                fixture.Behaviors(new XDocument(S("Mascot", S("行動リスト", S("行動", A("名前", "Main"),
                    A("動作", "Stand"), A("頻度", 1), A("長さ", 2))))));
                Refusal(fixture, "cross-schema behaviour bindings");
                Require(!Directory.Exists(fixture.Output), "cross-schema refusal left output");
            }
        }

        // Replaces toggle-refusal ("toggleable behaviours are not lowered yet"): grimoire/06 section 2 defines header
        // toggles, so a Toggleable behaviour converts. Its successor refusal is toggle-id-refusal.
        private static void ToggleLowering()
        {
            using (var fixture = new Fixture())
            {
                XDocument source = BuildBehaviors();
                XElement idle = source.Descendants("Behavior").Single(b => (string)b.Attribute("Name") == "Idle");
                idle.SetAttributeValue("Toggleable", "true");
                // The first next reference (named Idle) says Toggleable itself; the second does not.
                source.Descendants("BehaviorReference").First().SetAttributeValue("Toggleable", "TRUE");
                source.Descendants("Behavior").Single(b => (string)b.Attribute("Name") == "BornBehavior").SetAttributeValue("Toggleable", "false");
                fixture.Behaviors(source);
                XDocument document = fixture.Convert();
                Validate(document, "toggle member");
                XElement[] toggles = document.Root.Element(Ns + "header").Elements(Ns + "toggles").Elements(Ns + "toggle").ToArray();
                Require(toggles.Length == 1 && (string)toggles[0].Attribute("id") == "Idle" && (string)toggles[0].Attribute("label") == "Idle"
                    && toggles[0].Attribute("default") == null, "header toggles are not one Idle switch with no default");
                Require((string)RootBehavior(document, "Idle").Element(Ns + "behaviour").Attribute("toggle") == "Idle",
                    "Toggleable behaviour lost its toggle");
                XElement[] next = RootBehavior(document, "Main").Element(Ns + "sequence").Elements(Ns + "next")
                    .Select(e => Nodes(document).Single(n => n.Attribute("id").Value == e.Value).Element(Ns + "behaviour")).ToArray();
                Require((string)next[0].Attribute("toggle") == "Idle" && next[1].Attribute("toggle") == null,
                    "a next reference's own Toggleable was not what decides its toggle");
                Require(RootBehavior(document, "BornBehavior").Element(Ns + "behaviour").Attribute("toggle") == null,
                    "Toggleable false acquired a toggle");
            }
            using (var fixture = new Fixture())
                Require(fixture.Convert().Root.Element(Ns + "header").Element(Ns + "toggles") == null,
                    "a member with no Toggleable behaviour wrote header toggles");
        }

        // The source never lets the three required behaviours be toggled (BehaviorBuilder overrides Toggleable for the
        // exact names Fall, Thrown and Dragged), so neither a root Behavior nor a next BehaviorReference of those names
        // gets a toggle or a header switch, while an ordinary Toggleable behaviour beside them still does.
        private static void ToggleRequiredNames()
        {
            using (var fixture = new Fixture())
            {
                XDocument source = BuildBehaviors();
                source.Descendants("Behavior").Single(b => (string)b.Attribute("Name") == "Idle").SetAttributeValue("Toggleable", "true");
                foreach (string name in new[] { "Fall", "Thrown", "Dragged" })
                    source.Root.Element("BehaviorList").Add(S("Behavior", A("Name", name), A("Action", "Stand"), A("Frequency", 0),
                        A("Toggleable", "true")));
                source.Descendants("NextBehaviorList").First().Add(S("BehaviorReference", A("Name", "Fall"), A("Action", "Stand"),
                    A("Frequency", 1), A("Toggleable", "true")));
                fixture.Behaviors(source);
                XDocument document = fixture.Convert();
                Validate(document, "required-name toggle member");
                string[] toggles = document.Root.Element(Ns + "header").Elements(Ns + "toggles").Elements(Ns + "toggle")
                    .Select(t => (string)t.Attribute("id")).ToArray();
                Require(toggles.SequenceEqual(new[] { "Idle" }),
                    "header toggles are not the one ordinary Idle switch: " + string.Join(", ", toggles));
                foreach (string name in new[] { "Fall", "Thrown", "Dragged" })
                    Require(RootBehavior(document, name).Element(Ns + "behaviour").Attribute("toggle") == null,
                        "required behaviour " + name + " acquired a toggle");
                XElement reference = RootBehavior(document, "Main").Element(Ns + "sequence").Elements(Ns + "next")
                    .Select(e => Nodes(document).Single(n => n.Attribute("id").Value == e.Value).Element(Ns + "behaviour"))
                    .Single(b => (string)b.Attribute("name") == "Fall");
                Require(reference.Attribute("toggle") == null, "a next reference named Fall acquired a toggle");
                Require((string)RootBehavior(document, "Idle").Element(Ns + "behaviour").Attribute("toggle") == "Idle",
                    "WITNESS the ordinary Toggleable behaviour beside the required ones lost its toggle");
            }
        }

        // A toggle id is at most 64 characters (the validator's rule), and the id is the behaviour's name.
        private static void ToggleIdRefusal()
        {
            using (var fixture = new Fixture())
            {
                XDocument source = BuildBehaviors();
                source.Root.Element("BehaviorList").Add(S("Behavior", A("Name", new string('T', 65)), A("Action", "Stand"),
                    A("Frequency", 0), A("Toggleable", "true")));
                fixture.Behaviors(source);
                // review-tick-toggle admits the 65-character id here. Output validation then refuses it under another
                // code, so accepting any refusal would miss the converter's off-by-one error.
                Refusal(fixture, "TICK_TOGGLE_ID_LIMIT");
                Require(!Directory.Exists(fixture.Output), "toggle id refusal left output");
            }
        }

        // The source reads no attribute of a configuration document's root (Configuration.load selects its children
        // only), so a root carrying a namespace-qualified schema location, its namespace declaration and any other
        // attribute converts to exactly the bytes the bare root does. The root's TEXT is covered by stray-text-ignored
        // below, which replaced the refusal this case used to assert: it converts to the same bytes too (N-audit-1106-382).
        private static void RootAttributesIgnored()
        {
            XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
            string plain;
            using (var fixture = new Fixture())
                plain = fixture.Convert().ToString();
            using (var fixture = new Fixture())
            {
                foreach (XDocument document in new[] { BuildActions(), BuildBehaviors() })
                {
                    document.Root.Add(new XAttribute(XNamespace.Xmlns + "xsi", xsi.NamespaceName),
                        new XAttribute(xsi + "schemaLocation", "urn:example Mascot.xsd"), new XAttribute("version", "2"));
                    if (document.Root.Element("ActionList") != null) fixture.Actions(document); else fixture.Behaviors(document);
                }
                string decorated = fixture.Convert().ToString();
                Require(decorated == plain, "a root attribute the source never reads changed the emitted member");
            }
        }

        // Direct text in a configuration element is never read by the source (its Entry lists element children only),
        // so text on the roots, in an ActionList, an Action, an Animation, a BehaviorList and a Behavior converts to
        // exactly the bytes the member has without it. Replaces root-attributes-ignored's root-text refusal.
        private static void StrayTextIgnored()
        {
            string plain;
            using (var fixture = new Fixture())
                plain = fixture.Convert().ToString();
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Root.AddFirst("root text");
                actions.Root.Element("ActionList").AddFirst("list text");
                XElement stand = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand");
                stand.AddFirst("action text");
                stand.Element("Animation").AddFirst("Pose Image=/p.png ImageAnchor=2,3 Velocity=0,0 Duration=2 /");
                fixture.Actions(actions);
                XDocument behaviours = BuildBehaviors();
                behaviours.Root.Element("BehaviorList").AddFirst("behaviour list text");
                behaviours.Descendants("Behavior").First().AddFirst("behaviour text");
                fixture.Behaviors(behaviours);
                XDocument document = fixture.Convert();
                Validate(document, "stray-text member");
                Require(document.ToString() == plain, "stray text the source never reads changed the emitted member");
            }
        }

        // An instant embedded class (Look, Offset, Mute, BringToFront) is built without animations and ends in the step
        // it starts, so one written with no Animation, as the stock configuration writes them, converts to an act with
        // its parameters and no <variants>; a posed action with no Animation, embedded or not, still refuses.
        private static void InstantWithoutAnimation()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                Func<string, string, object[], XElement> bare = (name, cls, content) => S("Action", A("Name", name), A("Type", "Embedded"),
                    A("Class", "com.group_finity.mascot.action." + cls), content);
                actions.Root.Element("ActionList").Add(bare("Face", "Look", new object[] { A("LookRight", "true") }),
                    bare("Nudge", "Offset", new object[] { A("X", 1), A("Y", -2) }), bare("Hush", "Mute", new object[] { A("Sound", "chime") }),
                    bare("Raise", "BringToFront", new object[0]));
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "instant-without-animation member");
                foreach (string[] row in new[] { new[] { "Face", "Look" }, new[] { "Nudge", "Offset" }, new[] { "Hush", "Mute" }, new[] { "Raise", "BringToFront" } })
                {
                    XElement act = NamedNode(document, row[0]).Element(Ns + "act");
                    Require((string)act.Attribute("class") == row[1] && act.Element(Ns + "variants") == null,
                        "instant action " + row[0] + " without an Animation is not a bare " + row[1] + " act");
                }
                Require(Bound(NamedNode(document, "Nudge").Element(Ns + "act"), "param", "Y") == "-2"
                    && Bound(NamedNode(document, "Face").Element(Ns + "act"), "param", "LookRight") == "true",
                    "an instant action without an Animation lost its parameters");
            }
            foreach (XElement posed in new[] {
                S("Action", A("Name", "Drop"), A("Type", "Embedded"), A("Class", "com.group_finity.mascot.action.Fall")),
                S("Action", A("Name", "Wait"), A("Type", "Stay")) })
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Root.Element("ActionList").Add(posed);
                    fixture.Actions(actions);
                    Refusal(fixture, "posed action has no Animation");
                }
        }

        // A nested Action is built where it stands and never looked up by name, so it may have none: an anonymous one
        // (no Name, or an empty one) becomes an action node named after its place, <parent>/<position>, at any depth,
        // referenced by its composite and host-validated; a global action that already has that name refuses.
        private static void AnonymousNestedActions()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Root.Element("ActionList").Add(S("Action", A("Name", "Chain"), A("Type", "Sequence"),
                    S("Action", A("Type", "Stay"), A("Duration", 2), S("Animation", Pose("/p.png", 1))),
                    S("ActionReference", A("Name", "Stand")),
                    S("Action", A("Name", ""), A("Type", "Select"),
                        S("Action", A("Type", "Embedded"), A("Class", "com.group_finity.mascot.action.Look"), A("LookRight", "true"))),
                    S("Action", A("Name", "Named"), A("Type", "Stay"), S("Animation", Pose("/q.png", 1)))));
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "anonymous nested action member");
                string[] children = NamedNode(document, "Chain").Element(Ns + "act").Element(Ns + "children").Elements(Ns + "child")
                    .Select(c => (string)c.Attribute("animation")).ToArray();
                Require(children.SequenceEqual(new[] { "Chain/1", "Stand", "Chain/3", "Named" }),
                    "anonymous nested actions are not named after their place: " + string.Join(", ", children));
                Require((string)NamedNode(document, "Chain/1").Element(Ns + "act").Attribute("type") == "Stay"
                    && (string)NamedNode(document, "Chain/3").Element(Ns + "act").Element(Ns + "children").Element(Ns + "child").Attribute("animation") == "Chain/3/1"
                    && (string)NamedNode(document, "Chain/3/1").Element(Ns + "act").Attribute("class") == "Look",
                    "an anonymous nested action's node, or one nested inside it, is not the source's action");
            }
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Root.Element("ActionList").Add(
                    S("Action", A("Name", "Chain"), A("Type", "Sequence"), S("Action", A("Type", "Stay"), S("Animation", Pose("/p.png", 1)))),
                    S("Action", A("Name", "Chain/1"), A("Type", "Stay"), S("Animation", Pose("/p.png", 1))));
                fixture.Actions(actions);
                Refusal(fixture, "a nested action needs a unique name for this first lowering: 'Chain/1'");
            }
        }

        private static void UnreadDragableRecovery()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement action = S("Action", A("Name", "Odd"), A("Type", "Stay"), A("Dragable", "false"), S("Animation", Pose("/p.png", 1)));
                actions.Root.Element("ActionList").Add(action);
                fixture.Actions(actions);
                Refusal(fixture, "unrecognised source attribute 'Dragable'");
                var recovered = TickPackEmitter.PrepareMembers(fixture.Pack, true, true).Single();
                Require(recovered.Error == null, "recovery refused the unread Dragable literal: " + recovered.Error);
                Require(recovered.Warnings.Count == 1 && recovered.Warnings[0].Contains("dropped unread Dragable=\"false\"")
                    && recovered.Warnings[0].Contains("actions.xml#/") && recovered.Warnings[0].Contains("@Dragable"),
                    "recovery did not name the dropped attribute and its source location: " + string.Join(" | ", recovered.Warnings));
                Require(!NamedNode(XDocument.Parse(recovered.Xml), "Odd").Descendants(Ns + "param").Any(p =>
                    (string)p.Attribute("name") == "Dragable" || (string)p.Attribute("name") == "Draggable"),
                    "recovery emitted an unread variable or changed the drag setting");

                action.SetAttributeValue("Duration", "${Dragable ? 3 : 2}");
                fixture.Actions(actions);
                var read = TickPackEmitter.PrepareMembers(fixture.Pack, true, true).Single();
                Require(read.Error == null && read.Warnings.Count == 0
                    && Bound(NamedNode(XDocument.Parse(read.Xml), "Odd").Element(Ns + "act"), "param", "Dragable") == "false",
                    "recovery lost a script's ordinary Dragable binding: " + read.Error);
                action.Attribute("Duration").Remove();
                action.Attribute("Dragable").Remove();
                foreach (XAttribute other in new[] { A("Dragabble", "false"), A("Dragable", "${false}"), A("Dragable", "true") })
                {
                    action.Add(other);
                    fixture.Actions(actions);
                    string error = TickPackEmitter.PrepareMembers(fixture.Pack, true, true).Single().Error ?? "";
                    Require(error.Contains("unrecognised source attribute '" + other.Name + "'"),
                        "recovery admitted an unreviewed name or value: " + other + " " + error);
                    other.Remove();
                }
            }
        }

        // An attribute the schema does not name is a variable of the source's action map: on an action, a reference
        // or a behaviour it is lowered under its own name, and a script in that map can read it (a reference's TargetX
        // reading the Gap it binds beside it, an action's Duration reading its own Speed, an action's TargetX reading
        // the Step its behaviour binds). A grammar word, a custom variable no script reads, or a name no binding
        // declares, still refuses.
        private static void CustomVariables()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement list = actions.Root.Element("ActionList");
                list.Add(S("Action", A("Name", "Chase"), A("Type", "Sequence"),
                        S("ActionReference", A("Name", "Walk"), A("TargetX", "#{mascot.environment.cursor.x+Gap}"), A("Gap", "${mascot.anchor.x < 0 ? 1 : 2}"))),
                    S("Action", A("Name", "Pace"), A("Type", "Stay"), A("Speed", "3"), A("Duration", "${Speed*2}"), S("Animation", Pose("/p.png", 1))),
                    S("Action", A("Name", "Stride"), A("Type", "Move"), A("TargetX", "${mascot.anchor.x+Step}"), S("Animation", Pose("/q.png", 1))));
                fixture.Actions(actions);
                XDocument behaviours = BuildBehaviors();
                behaviours.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "Striding"), A("Action", "Stride"), A("Frequency", 0), A("Step", "4")));
                fixture.Behaviors(behaviours);
                XDocument document = fixture.Convert();
                Validate(document, "custom-variable member");
                XElement child = NamedNode(document, "Chase").Element(Ns + "act").Element(Ns + "children").Element(Ns + "child");
                Require(Scripted(child, "bind", "Gap", "action") == "mascot.anchor.x < 0 ? 1 : 2"
                    && Scripted(child, "bind", "TargetX", "frame") == "mascot.environment.cursor.x+Gap",
                    "a reference's custom Gap binding, or the TargetX that reads it, was not lowered");
                XElement pace = NamedNode(document, "Pace").Element(Ns + "act");
                Require(Bound(pace, "param", "Speed") == "3" && Scripted(pace, "param", "Duration", "action") == "Speed*2",
                    "an action's own custom variable, or the script that reads it, was not lowered");
                Require(Bound(RootBehavior(document, "Striding").Element(Ns + "behaviour"), "bind", "Step") == "4"
                    && Scripted(NamedNode(document, "Stride").Element(Ns + "act"), "param", "TargetX", "action") == "mascot.anchor.x+Step",
                    "a behaviour's custom binding, or the action script that reads it, was not lowered");
            }
            var refusals = new[] {
                new { Attribute = A("mascot", "1"), Expected = "unrecognised source attribute 'mascot'" },
                new { Attribute = A("Unread", "1"), Expected = "unrecognised source attribute 'Unread'" },
                new { Attribute = A("TargetX", "${Nope}"), Expected = "TICK_EXPRESSION_UNSUPPORTED TargetX" },
            };
            foreach (var r in refusals)
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Root.Element("ActionList").Add(S("Action", A("Name", "Odd"), A("Type", "Move"), r.Attribute, S("Animation", Pose("/p.png", 1))));
                    fixture.Actions(actions);
                    Refusal(fixture, r.Expected);
                }
            // Review F-1e06-A: a script's free name resolves on the engine's global object first, so a variable named
            // like a global (Number, Date) is not what the script reads there; it is not carried, and the script refuses.
            foreach (string global in new[] { "Number", "Date" })
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Root.Element("ActionList").Add(S("Action", A("Name", "Odd"), A("Type", "Move"),
                        A("TargetX", "${" + global + " * 10}"), A(global, "5"), S("Animation", Pose("/p.png", 1))));
                    fixture.Actions(actions);
                    // Refused as a name of the engine's global object (SafeScript.EngineBuiltins), whatever binds it.
                    Refusal(fixture, "TICK_EXPRESSION_UNSUPPORTED TargetX: '" + global + "' names the engine's global object");
                }
        }

        private static void NashornGlobals()
        {
            // DraftBridgeProbe's pinned-JDK8 controls distinguish explicit scalar bindings from unbound objects.
            // Exercise each owner whose attributes join an action's variable map; the value 5 is the probe's control.
            foreach (string name in new[] { "engine", "context" })
                foreach (string owner in new[] { "Action", "NestedAction", "ActionReference", "Behavior", "BehaviorReference" })
                    NashornBoundScalar(name, owner);

            foreach (string global in new[] { "engine", "context", "arguments" })
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Root.Element("ActionList").Add(S("Action", A("Name", "Global"), A("Type", "Move"),
                        A("TargetX", "${" + global + " * 10}"), S("Animation", Pose("/p.png", 1))));
                    fixture.Actions(actions);
                    // Inspect the emitter's preparation result before the independent host validator can refuse it.
                    // A widened emitter scope must fail this assertion even if the host still rejects the output.
                    bool refused = false;
                    try { TickPackEmitter.PrepareMembers(fixture.Pack, false); }
                    catch (InvalidDataException error)
                    {
                        // engine and context are refused by scope (a bound scalar is carried); arguments is the engine's own.
                        string expected = global == "arguments" ? "TICK_EXPRESSION_UNSUPPORTED TargetX: 'arguments' names the engine's global object"
                            : "TICK_EXPRESSION_UNSUPPORTED TargetX: unknown name '" + global + "'";
                        Require(error.Message.Contains(expected),
                            "nashorn-globals: an unbound object received the wrong refusal: " + global + ": " + error.Message);
                        refused = true;
                    }
                    Require(refused, "nashorn-globals: an unbound object was accepted: " + global);
                    Require(!Directory.Exists(fixture.Output), "nashorn-globals: an unbound object left partial output: " + global);
                }

            // The same explicit binding that shadows engine/context cannot shadow arguments on the measured runtime.
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Root.Element("ActionList").Add(S("Action", A("Name", "Global"), A("Type", "Move"),
                    A("TargetX", "${arguments * 10}"), A("arguments", "5"), S("Animation", Pose("/p.png", 1))));
                fixture.Actions(actions);
                Refusal(fixture, "TICK_EXPRESSION_UNSUPPORTED TargetX: 'arguments' names the engine's global object");
                Require(!Directory.Exists(fixture.Output), "nashorn-globals: a bound arguments object left partial output");
            }
            // WITNESS: the names are case-sensitive globals, not forbidden custom-variable prefixes.
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Root.Element("ActionList").Add(S("Action", A("Name", "Local"), A("Type", "Move"),
                    A("TargetX", "${Engine + contextValue + argumentsValue}"), A("Engine", "1"),
                    A("contextValue", "2"), A("argumentsValue", "3"), S("Animation", Pose("/p.png", 1))));
                fixture.Actions(actions);
                XElement local = NamedNode(fixture.Convert(), "Local").Element(Ns + "act");
                Require(Bound(local, "param", "Engine") == "1" && Bound(local, "param", "contextValue") == "2"
                    && Bound(local, "param", "argumentsValue") == "3",
                    "nashorn-globals: ordinary case-distinct and suffixed custom variables remain usable");
            }
        }

        private static void NashornBoundScalar(string name, string owner)
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions(), behaviours = BuildBehaviors();
                XElement scalar = S("Action", A("Name", "Global"), A("Type", "Move"),
                    A("TargetX", "${" + name + " * 10}"), S("Animation", Pose("/p.png", 1)));
                XElement list = actions.Root.Element("ActionList");
                if (owner == "Action" || owner == "NestedAction") scalar.SetAttributeValue(name, "5");
                if (owner == "NestedAction") list.Add(S("Action", A("Name", "GlobalSequence"), A("Type", "Sequence"), scalar));
                else list.Add(scalar);
                if (owner == "ActionReference")
                    list.Add(S("Action", A("Name", "GlobalSequence"), A("Type", "Sequence"),
                        S("ActionReference", A("Name", "Global"), A(name, "5"))));
                if (owner == "Behavior")
                    behaviours.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "GlobalBehavior"),
                        A("Action", "Global"), A("Frequency", 0), A(name, "5")));
                if (owner == "BehaviorReference")
                    behaviours.Descendants("NextBehaviorList").First().Add(S("BehaviorReference", A("Name", "Idle"),
                        A("Action", "Global"), A("Frequency", 1), A(name, "5")));
                fixture.Actions(actions);
                fixture.Behaviors(behaviours);
                XDocument document;
                try { document = fixture.Convert(); }
                catch (InvalidDataException error)
                {
                    throw new InvalidOperationException("nashorn-globals: a bound " + name + " scalar was refused: " + owner + ": " + error.Message);
                }
                XElement act = NamedNode(document, "Global").Element(Ns + "act"), binding = act;
                string tag = "param";
                if (owner == "ActionReference")
                {
                    binding = NamedNode(document, "GlobalSequence").Element(Ns + "act").Element(Ns + "children").Element(Ns + "child");
                    tag = "bind";
                }
                if (owner == "Behavior" || owner == "BehaviorReference")
                {
                    binding = Nodes(document).Select(n => n.Element(Ns + "behaviour"))
                        .Single(b => b != null && (string)b.Attribute("runs") == "Global");
                    tag = "bind";
                }
                Require(binding.Elements(Ns + tag).Count(p => (string)p.Attribute("name") == name
                    && (string)p.Attribute("value") == "5" && (string)p.Attribute("cache") == "none") == 1
                    && Scripted(act, "param", "TargetX", "action") == name + " * 10",
                    "nashorn-globals: WITNESS a bound scalar and its reader survive: " + name + ": " + owner);
                Validate(document, "bound " + name + " scalar on " + owner);
            }
        }

        // engine/context have a source global-object fallback. One incoming scalar must not license an unbound
        // invocation of the same action. Ordinary custom names keep their existing union scope.
        private static void NashornBindingPaths()
        {
            foreach (string name in new[] { "engine", "context" })
            {
                foreach (string owner in new[] { "Behavior", "ActionReference", "BehaviorReference" })
                {
                    NashornInvocationPaths(name, owner, false, false, false);
                    NashornInvocationPaths(name, owner, false, false, true);
                    NashornInvocationPaths(name, owner, true, false, false);
                    NashornInvocationPaths(name, owner, false, true, false);
                }
                foreach (string owner in new[] { "MagicBehavior", "ConditionalBehavior", "CrossKind" })
                    NashornInvocationPaths(name, owner, false, false, false);
                NashornBindingRhs(name, false);
                NashornBindingRhs(name, true);
                foreach (bool named in new[] { true, false })
                    using (var fixture = new Fixture())
                    {
                        XDocument actions = BuildActions();
                        XElement inline = S("Action", A("Type", "Move"), A("TargetX", "${" + name + " ? 100 : 200}"),
                            S("Animation", Pose("/p.png", 1)));
                        if (named) inline.SetAttributeValue("Name", "InlineGlobal");
                        actions.Root.Element("ActionList").Add(S("Action", A("Name", "GlobalSequence"), A("Type", "Sequence"), inline));
                        fixture.Actions(actions);
                        XDocument behaviours = BuildBehaviors();
                        behaviours.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "GlobalEntry"),
                            A("Action", "GlobalSequence"), A("Frequency", 0), A(name, "5")));
                        fixture.Behaviors(behaviours);
                        NashornPathRefusal(fixture, name, named ? "named-inline-parent-binding" : "anonymous-inline-parent-binding");
                    }
                foreach (string value in new[] { "${" + name + " ? 5 : 7}", "${2+3}", "true", "NaN", "Infinity", "1e999" })
                    using (var fixture = new Fixture())
                    {
                        XDocument actions = BuildActions();
                        actions.Root.Element("ActionList").Add(S("Action", A("Name", "Global"), A("Type", "Move"),
                            A(name, value), A("TargetX", "${" + name + " ? 100 : 200}"), S("Animation", Pose("/p.png", 1))));
                        fixture.Actions(actions);
                        NashornScalarRefusal(fixture, name, value);
                    }
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions(), behaviours = BuildBehaviors();
                    actions.Root.Element("ActionList").Add(S("Action", A("Name", "Global"), A("Type", "Move"), A(name, "5"),
                        A("TargetX", "${" + name + " ? 100 : 200}"), S("Animation", Pose("/p.png", 1))));
                    behaviours.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "GlobalEntry"), A("Action", "Global"),
                        A("Frequency", 0), A(name, "${" + name + " ? 5 : 7}")));
                    fixture.Actions(actions);
                    fixture.Behaviors(behaviours);
                    NashornScalarRefusal(fixture, name, "incoming-self-read");
                }
            }
            // The tick source-pack path requires both configuration documents; it does not generate default entries.
            // PrepareMembers reports the missing file as its coded TICK_MEMBER_CONFIGURATION refusal (a1e1906, Codex's
            // converter lane), with the FileNotFoundException kept as the inner exception; this check was written on a
            // branch from before that lane and expected the bare exception, so it now requires the coded form.
            using (var fixture = new Fixture())
            {
                File.Delete(Path.Combine(fixture.Pack, "conf", "behaviors.xml"));
                bool missing = false;
                try { TickPackEmitter.PrepareMembers(fixture.Pack, false); }
                catch (InvalidDataException refused) when (refused.Message.StartsWith("TICK_MEMBER_CONFIGURATION:", StringComparison.Ordinal)
                    && refused.InnerException is FileNotFoundException) { missing = true; }
                Require(missing, "M2-binding-paths: missing source behaviours unexpectedly generated invocation paths");
            }
        }

        private static void NashornInvocationPaths(string name, string owner, bool allBound, bool declared, bool reverse)
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions(), behaviours = BuildBehaviors();
                XElement global = S("Action", A("Name", "Global"), A("Type", "Move"),
                    A("TargetX", "${" + name + " ? 100 : 200}"), S("Animation", Pose("/p.png", 1)));
                if (declared) global.SetAttributeValue(name, "7");
                actions.Root.Element("ActionList").Add(global);
                XElement first, second;
                if (owner == "ActionReference" || owner == "CrossKind")
                {
                    first = S("ActionReference", A("Name", "Global"), A(name, "5"));
                    second = S("ActionReference", A("Name", "Global"));
                    actions.Root.Element("ActionList").Add(S("Action", A("Name", "GlobalSequence"), A("Type", "Sequence"),
                        owner == "CrossKind" ? new[] { second } : reverse ? new[] { second, first } : new[] { first, second }));
                    behaviours.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "GlobalEntry"),
                        A("Action", "GlobalSequence"), A("Frequency", 0)));
                    if (owner == "CrossKind")
                        behaviours.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "GlobalBound"),
                            A("Action", "Global"), A("Frequency", 0), A(name, "5")));
                }
                else if (owner == "BehaviorReference")
                {
                    // No Action on the reference: its own Name resolves Global. Its root's scalar is NOT inherited.
                    first = S("Behavior", A("Name", "Global"), A("Action", "Global"), A("Frequency", 0), A(name, "5"));
                    second = S("BehaviorReference", A("Name", "Global"), A("Frequency", 1));
                    behaviours.Descendants("NextBehaviorList").First().Add(second);
                    if (reverse) behaviours.Root.Element("BehaviorList").Add(first);
                    else behaviours.Root.Element("BehaviorList").AddFirst(first);
                }
                else
                {
                    first = S("Behavior", A("Name", "GlobalBound"), A("Action", "Global"), A("Frequency", 0), A(name, "5"));
                    second = S("Behavior", A("Name", owner == "MagicBehavior" ? "Fall" : "GlobalPlain"),
                        A("Action", "Global"), A("Frequency", owner == "MagicBehavior" ? 0 : 1));
                    XElement secondEntry = owner == "ConditionalBehavior" ? S("Condition", A("Condition", "false"), second) : second;
                    behaviours.Root.Element("BehaviorList").Add(reverse ? secondEntry : first, reverse ? first : secondEntry);
                }
                if (allBound) second.SetAttributeValue(name, "7");
                fixture.Actions(actions);
                fixture.Behaviors(behaviours);
                string path = owner + (reverse ? "-plain-first" : "-bound-first");
                if (!allBound && !declared)
                {
                    NashornPathRefusal(fixture, name, path);
                    return;
                }
                XDocument document;
                try { document = fixture.Convert(); }
                catch (InvalidDataException error)
                {
                    throw new InvalidOperationException("M2-binding-paths: a proven scalar path was refused: " + name + ": " + path
                        + (declared ? ": action-declared" : ": all-bound") + ": " + error.Message);
                }
                XElement[] bindings = document.Descendants().Where(e => (e.Name == Ns + "param" || e.Name == Ns + "bind")
                    && (string)e.Attribute("name") == name).ToArray();
                Require(bindings.Length == 2 && bindings.Count(e => (string)e.Attribute("value") == "5" && (string)e.Attribute("cache") == "none") == 1
                    && bindings.Count(e => e.Name == Ns + (declared ? "param" : "bind") && (string)e.Attribute("value") == "7"
                        && (string)e.Attribute("cache") == "none") == 1
                    && Scripted(NamedNode(document, "Global").Element(Ns + "act"), "param", "TargetX", "action") == name + " ? 100 : 200",
                    "M2-binding-paths: WITNESS scalar bindings and reader survive: " + name + ": " + path
                        + (declared ? ": action-declared" : ": all-bound"));
                Validate(document, "proven " + name + " scalar paths on " + owner);
            }
        }

        private static void NashornPathRefusal(Fixture fixture, string name, string path)
        {
            bool refused = false;
            try { TickPackEmitter.PrepareMembers(fixture.Pack, false); }
            catch (InvalidDataException error)
            {
                Require(error.Message.Contains("TICK_EXPRESSION_UNSUPPORTED TargetX: unknown name '" + name + "'"),
                    "M2-binding-paths: wrong unbound-path refusal: " + name + ": " + path + ": " + error.Message);
                refused = true;
            }
            Require(refused, "M2-binding-paths: an unbound invocation was accepted: " + name + ": " + path);
            Require(!Directory.Exists(fixture.Output), "M2-binding-paths: refused preparation left output: " + name + ": " + path);
        }

        private static void NashornBindingRhs(string name, bool allBound)
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions(), behaviours = BuildBehaviors();
                actions.Root.Element("ActionList").Add(S("Action", A("Name", "Global"), A("Type", "Move"),
                    A("TargetX", "0"), S("Animation", Pose("/p.png", 1))));
                string reader = "${" + name + " ? 100 : 200}";
                XElement first = S("Behavior", A("Name", "GlobalBound"), A("Action", "Global"), A("Frequency", 0),
                    A(name, "5"), A("TargetX", reader));
                XElement second = S("Behavior", A("Name", "GlobalPlain"), A("Action", "Global"), A("Frequency", 1), A("TargetX", reader));
                if (allBound) second.SetAttributeValue(name, "7");
                behaviours.Root.Element("BehaviorList").Add(first, second);
                fixture.Actions(actions);
                fixture.Behaviors(behaviours);
                if (!allBound)
                {
                    NashornPathRefusal(fixture, name, "binding-rhs-mixed");
                    return;
                }
                XDocument document = fixture.Convert();
                XElement[] bound = Nodes(document).Select(n => n.Element(Ns + "behaviour"))
                    .Where(b => b != null && (string)b.Attribute("runs") == "Global").ToArray();
                Require(bound.Length == 2 && bound.All(b => Scripted(b, "bind", "TargetX", "action") == name + " ? 100 : 200")
                    && bound.Select(b => Bound(b, "bind", name)).OrderBy(v => v).SequenceEqual(new[] { "5", "7" }),
                    "M2-binding-paths: WITNESS ordinary binding RHS reads proven scalars: " + name);
                Validate(document, "proven " + name + " in ordinary binding RHS");
            }
        }

        private static void NashornScalarRefusal(Fixture fixture, string name, string value)
        {
            bool refused = false;
            try { TickPackEmitter.PrepareMembers(fixture.Pack, false); }
            catch (InvalidDataException error)
            {
                Require(error.Message.Contains("TICK_GLOBAL_BINDING_UNPROVEN " + name + ": engine/context bindings require a finite decimal scalar literal"),
                    "M2-binding-paths: wrong unproven scalar refusal: " + name + ": " + value + ": " + error.Message);
                refused = true;
            }
            Require(refused, "M2-binding-paths: an unproven scalar was accepted: " + name + ": " + value);
            Require(!Directory.Exists(fixture.Output), "M2-binding-paths: unproven special binding left output: " + name + ": " + value);
        }

        // 1.0.23 reads only a Behavior's NextBehaviorList children: a <NextBehavior> (the official default
        // configuration's element) or any other child is never read, so the behaviour converts as if it were absent:
        // the same bytes, its add left at the root reading, and none of the ignored element's references as edges.
        private static void IgnoredBehaviourChildren()
        {
            string plain;
            using (var fixture = new Fixture())
                plain = fixture.Convert().ToString();
            using (var fixture = new Fixture())
            {
                XDocument behaviours = BuildBehaviors();
                XElement idle = behaviours.Descendants("Behavior").Single(b => (string)b.Attribute("Name") == "Idle");
                idle.Add(S("NextBehavior", A("Add", "false"), S("BehaviorReference", A("Name", "Main"), A("Frequency", 5))),
                    S("Note", A("Text", "x")));
                fixture.Behaviors(behaviours);
                XDocument document = fixture.Convert();
                Validate(document, "ignored behaviour children member");
                Require(document.ToString() == plain, "a behaviour child the source never reads changed the emitted member");
            }
        }

        // Replaces information-refusal: an information document holding only <Information> (a name, a preview, credits)
        // converts to exactly the bytes the member has without it, since no mascot reads that metadata; a Constant, an
        // ActionList or a BehaviourList in it, which the source would load as configuration, refuses by name.
        // Both behaviour-list readers take only Condition and Behaviour (root list) or BehaviourReference (next list)
        // children: a NextBehavior or a BehaviorReference straight in the root list or in a Condition there, and an
        // unknown element in a next list, convert to exactly the bytes the member has without them.
        private static void IgnoredListEntries()
        {
            string plain;
            using (var fixture = new Fixture())
                plain = fixture.Convert().ToString();
            using (var fixture = new Fixture())
            {
                XDocument behaviours = BuildBehaviors();
                XElement list = behaviours.Root.Element("BehaviorList");
                list.Add(S("Condition", A("Condition", "true"), S("NextBehavior", S("BehaviorReference", A("Name", "Idle"), A("Frequency", 1)))),
                    S("BehaviorReference", A("Name", "Idle"), A("Frequency", 4)));
                behaviours.Descendants("NextBehaviorList").First().Add(S("Aside", A("Name", "Idle")));
                fixture.Behaviors(behaviours);
                XDocument document = fixture.Convert();
                Validate(document, "ignored list entries member");
                Require(document.ToString() == plain, "a behaviour-list child the source never reads changed the emitted member");
            }
        }

        // A Class on an action whose Type is not Embedded is never used by the source (ActionBuilder builds the class
        // only for Embedded), so it converts to exactly the bytes the action has without it.
        private static void ClassOnPlainAction()
        {
            string plain;
            using (var fixture = new Fixture())
                plain = fixture.Convert().ToString();
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk")
                    .SetAttributeValue("Class", "com.group_finity.mascot.action.Fall");
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "Class on a Move member");
                Require(document.ToString() == plain, "a Class on a non-Embedded action changed the emitted member");
            }
        }

        // A zero-argument JavaBean getter call reads what its property does in Nashorn, so a script written with
        // getScreen() or isLookRight() is lowered as the property form the host models; one inside a string is left
        // alone, and a getter the host does not model still refuses under its property name.
        private static void BeanGetterScripts()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement walk = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk");
                walk.SetAttributeValue("TargetX", "${mascot.environment.getScreen().right - 10}");
                walk.SetAttributeValue("TargetY", "#{mascot.isLookRight() ? mascot.environment.getWorkArea().bottom : 0}");
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand")
                    .SetAttributeValue("Condition", "${'a.getX()' != 'b' && mascot.environment.screen.width > 0}");
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "bean-getter member");
                XElement act = NamedNode(document, "Walk").Element(Ns + "act");
                Require(Scripted(act, "param", "TargetX", "action") == "mascot.environment.screen.right - 10"
                    && Scripted(act, "param", "TargetY", "frame") == "mascot.lookRight ? mascot.environment.workArea.bottom : 0",
                    "a JavaBean getter call was not written as its property");
                Require(Scripted(NamedNode(document, "Stand").Element(Ns + "act"), "param", "Condition", "action")
                    == "'a.getX()' != 'b' && mascot.environment.screen.width > 0", "a getter call inside a string literal was rewritten");
            }
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk")
                    .SetAttributeValue("TargetX", "${mascot.getManager().count}");
                fixture.Actions(actions);
                Refusal(fixture, "TICK_EXPRESSION_UNSUPPORTED TargetX");
            }
        }

        // Decision 54: Math.random named without a call is NaN in Nashorn, with no draw, and a Move's or a Jump's int
        // TargetX/TargetY reader makes NaN 0 (Move.java:147-154, Jump.java:103-110). So the stock ternary's NaN branch,
        // a whole-NaN Move TargetY and a whole-NaN Jump TargetX lower to 0, and the other branch, with its real draw,
        // stays as written.
        private static void NaNScripts()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement list = actions.Root.Element("ActionList");
                list.Add(S("Action", A("Name", "Roam"), A("Type", "Sequence"), S("ActionReference", A("Name", "Walk"),
                        A("TargetX", "${mascot.lookRight ? mascot.environment.workArea.left+Math.random()*100 : mascot.environment.workArea.right-Math.random*100}"),
                        A("TargetY", "#{-(Math.random) * 3}"))),
                    S("Action", A("Name", "Leap"), A("Type", "Embedded"), A("Class", "com.group_finity.mascot.action.Jump"),
                        A("TargetX", "${Math.max(Math.random * 2, 5)}"), S("Animation", Pose("/p.png", 1))),
                    // A getter call inside the NaN part reads as its property does (getters are rewritten first), and NaN
                    // in max's later argument still reaches the result; the checked parts name only known members.
                    S("Action", A("Name", "Hop"), A("Type", "Move"),
                        A("TargetX", "${mascot.lookRight ? 5 : mascot.environment.getScreen().right - Math.random*10}"),
                        A("TargetY", "${Math.max(5, Math.random)}"), S("Animation", Pose("/p.png", 1))));
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "NaN-lowered member");
                // The stock ternary first: its mutation case names this assertion.
                XElement child = NamedNode(document, "Roam").Element(Ns + "act").Element(Ns + "children").Element(Ns + "child");
                Require(Scripted(child, "bind", "TargetX", "action") == "mascot.lookRight ? mascot.environment.workArea.left+Math.random()*100 : 0",
                    "the stock ternary's NaN branch was not written as the int reader's 0: " + Scripted(child, "bind", "TargetX", "action"));
                Require(Scripted(child, "bind", "TargetY", "frame") == "0", "a whole-NaN Move TargetY was not written as 0");
                Require(Scripted(NamedNode(document, "Leap").Element(Ns + "act"), "param", "TargetX", "action") == "0",
                    "a whole-NaN Jump TargetX was not written as 0");
                XElement hop = NamedNode(document, "Hop").Element(Ns + "act");
                Require(Scripted(hop, "param", "TargetX", "action") == "mascot.lookRight ? 5 : 0",
                    "a getter call inside a NaN part did not lower as its property form does: " + Scripted(hop, "param", "TargetX", "action"));
                Require(Scripted(hop, "param", "TargetY", "action") == "0", "NaN in Math.max's second argument did not reach the result");
            }
        }

        // Every shape the NaN pass cannot prove refuses by name: NaN reaching a comparison, a + with text, a NaN part
        // holding a draw, NaN inside a value that is not the result, Math.pow, and a reader no source line fixes.
        private static void NaNRefusal()
        {
            var cases = new[] {
                new { Name = "TargetX", Value = "${mascot.anchor.x < Math.random*100 ? 1 : 2}", Expected = "TICK_NAN_COMPARED TargetX" },
                new { Name = "TargetX", Value = "${'a' + Math.random}", Expected = "TICK_NAN_PLUS_UNTYPED TargetX" },
                new { Name = "TargetX", Value = "${Math.random()*2 - Math.random*3}", Expected = "TICK_NAN_IMPURE TargetX" },
                new { Name = "TargetX", Value = "${1 + (mascot.lookRight ? 2 : Math.random)}", Expected = "TICK_NAN_PARTIAL TargetX" },
                new { Name = "TargetX", Value = "${Math.pow(Math.random, 0)}", Expected = "TICK_NAN_FUNCTION TargetX" },
                new { Name = "Duration", Value = "${Math.random*10}", Expected = "TICK_NAN_READER Duration" },
                // Review D54-B: a name or member the source would fail on is not hidden inside the fixed value.
                new { Name = "TargetX", Value = "${mascot.lookRight ? 10 : Bogus - Math.random*100}", Expected = "TICK_NAN_UNCHECKED TargetX" },
                new { Name = "TargetX", Value = "${mascot.environment.bogus.x - Math.random}", Expected = "TICK_NAN_UNCHECKED TargetX" },
                // Review D54-C: an argument past the function's arity is ignored by the source, so NaN there is not the result.
                new { Name = "TargetX", Value = "${Math.abs(300, Math.random)}", Expected = "TICK_NAN_ARITY TargetX" },
                new { Name = "TargetX", Value = "${Math.atan2(1, 2, Math.random)}", Expected = "TICK_NAN_ARITY TargetX" },
            };
            foreach (var c in cases)
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk").SetAttributeValue(c.Name, c.Value);
                    fixture.Actions(actions);
                    Refusal(fixture, c.Expected);
                    Require(!Directory.Exists(fixture.Output), "NaN refusal left output: " + c.Expected);
                }
            // N-audit-1106-163: the tokenizer's own refusals. A character this pass does not read (a lone '&') and a string
            // that never closes each refuse as TICK_NAN_SHAPE; without either throw the tokenizer runs on into a null
            // operator or past the end of the text, and the named refusal became an unhandled exception. Any exception
            // is caught here and its type printed, so that regression reads as this check failing, not as a crash.
            var shapes = new[] {
                new { Label = "an unread character", Value = "${Math.random*2 & 1}", Expected = "TICK_NAN_SHAPE TargetX: a character this pass does not read" },
                new { Label = "an unterminated string", Value = "${Math.random*2 + 'abc}", Expected = "TICK_NAN_SHAPE TargetX: an unterminated string" },
            };
            foreach (var shape in shapes)
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk").SetAttributeValue("TargetX", shape.Value);
                    fixture.Actions(actions);
                    string outcome;
                    try { TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output); outcome = "accepted"; }
                    catch (InvalidDataException error) { outcome = error.Message; }
                    catch (Exception error) { outcome = error.GetType().Name + ": " + error.Message; }
                    Require(outcome.IndexOf(shape.Expected, StringComparison.Ordinal) >= 0,
                        "a NaN script with " + shape.Label + " was not refused as " + shape.Expected + " (" + outcome + ")");
                    Require(!Directory.Exists(fixture.Output), "a NaN shape refusal left output: " + shape.Label);
                }
            // Review D54-A: the lowered TargetX is also the action's variable, which another script reads by name. The
            // source's Condition sees NaN != 0 (true) facing left; a lowered one would see 0 != 0. Read in the same
            // action and in another one, it refuses.
            foreach (string reader in new[] { "Walk", "Stand" })
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk")
                        .SetAttributeValue("TargetX", "${mascot.lookRight ? 10 : 500 - Math.random*100}");
                    actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == reader).SetAttributeValue("Condition", "${TargetX != 0}");
                    fixture.Actions(actions);
                    Refusal(fixture, "TICK_NAN_READER TargetX: a script of this member names 'TargetX'");
                    Require(!Directory.Exists(fixture.Output), "a NaN reader refusal left output: " + reader);
                }
            // Review D54-D: only a Move's and an embedded Jump's TargetX/TargetY reader is cited. The same script on a
            // Stay, or on an embedded class that is not a Jump (a Breed), has no reader this pass can cite.
            foreach (string holder in new[] { "Stand", "Born" })
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == holder).SetAttributeValue("TargetX", "${Math.random*5}");
                    fixture.Actions(actions);
                    bool refused = false;
                    try { TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output); }
                    catch (InvalidDataException error)
                    {
                        refused = error.Message.IndexOf("TICK_NAN_READER TargetX: Math.random without a call is NaN", StringComparison.Ordinal) >= 0;
                    }
                    Require(refused, "a NaN TargetX on " + holder + ", a class with no cited int reader, was not refused as TICK_NAN_READER");
                }
            // Review N4 (r4): the behaviour document's scripts are in the name set too. A behaviour binding reads the
            // lowered TargetX by name (its extra attributes join the action's map, BehaviorBuilder.java:72-78).
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk")
                    .SetAttributeValue("TargetX", "${mascot.lookRight ? 10 : 500 - Math.random*100}");
                fixture.Actions(actions);
                XDocument behaviours = BuildBehaviors();
                behaviours.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "Chase"), A("Action", "Walk"), A("Frequency", 0),
                    A("TargetY", "${TargetX}")));
                fixture.Behaviors(behaviours);
                bool refused = false;
                try { TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output); }
                catch (InvalidDataException error)
                {
                    refused = error.Message.IndexOf("TICK_NAN_READER TargetX: a script of this member names 'TargetX'", StringComparison.Ordinal) >= 0;
                }
                Require(refused, "a NaN-lowered TargetX that a behaviour-document script reads by name was lowered");
            }
            // Review N4 (r4): and a custom variable that only a behaviour-document script names is carried.
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk").SetAttributeValue("Gap", "4");
                fixture.Actions(actions);
                XDocument behaviours = BuildBehaviors();
                behaviours.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "Chase"), A("Action", "Walk"), A("Frequency", 0),
                    A("TargetX", "${Gap * 2}")));
                fixture.Behaviors(behaviours);
                XDocument document = fixture.Convert();
                Require(Bound(NamedNode(document, "Walk").Element(Ns + "act"), "param", "Gap") == "4",
                    "a custom variable named only by a behaviour-document script was not carried");
            }
        }

        // Decisions 55 and 64: a next entry naming no root behaviour refuses by default (TICK_NEXT_MISSING, naming the
        // image set, the behaviour and the entry); only a call that selects recovery drops it, with a warning, a policy
        // divergence (the source stops every companion when that entry's behaviour ends). A list recovery empties lowers
        // as the source runs an empty list, its Add kept. An entry under a scripted condition, its own or an enclosing
        // one, refuses under both settings. The choice belongs to the call: omitted is false, and calls do not leak.
        private static XDocument DanglingBehaviours()
        {
            XDocument behaviours = BuildBehaviors();
            behaviours.Descendants("NextBehaviorList").First().Add(S("BehaviorReference", A("Name", "Ghost"), A("Action", "Stand"), A("Frequency", 4)));
            behaviours.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "Lone"), A("Action", "Stand"), A("Frequency", 0),
                S("NextBehaviorList", A("Add", "false"), S("BehaviorReference", A("Name", "Ghost"), A("Frequency", 1)))),
                S("Behavior", A("Name", "Keep"), A("Action", "Stand"), A("Frequency", 0),
                    S("NextBehaviorList", A("Add", "true"), S("Condition", A("Condition", "true"), S("BehaviorReference", A("Name", "Ghost"), A("Frequency", 1))))));
            return behaviours;
        }

        /// <summary>One conversion into its own output under the fixture, removed afterwards: the warnings, or the
        /// refusal. <paramref name="recover"/> null omits the argument.</summary>
        private static IReadOnlyList<string> ConvertInto(Fixture fixture, string name, bool? recover, string[] members, out string refusal)
        {
            string output = Path.Combine(fixture.Root, name);
            IReadOnlyList<string> warnings = null;
            refusal = null;
            try
            {
                // A pack of several members names its main one (the fixture's members breed into each other).
                string main = members.Length > 1 ? members[0] : null;
                if (recover == null) TickPackEmitter.ConvertPack(fixture.Pack, output, main, out warnings);
                else TickPackEmitter.ConvertPack(fixture.Pack, output, main, out warnings, recover.Value);
            }
            catch (InvalidDataException error) { refusal = error.Message; }
            finally
            {
                foreach (string member in members)
                {
                    foreach (string file in new[] { "animations.xml", "parity-map.json" })
                        if (File.Exists(Path.Combine(output, member, file))) File.Delete(Path.Combine(output, member, file));
                    if (Directory.Exists(Path.Combine(output, member))) Directory.Delete(Path.Combine(output, member), false);
                }
                if (Directory.Exists(output)) Directory.Delete(output, false);
            }
            return warnings;
        }

        private static void NextMissingDropped()
        {
            using (var fixture = new Fixture())
            {
                fixture.Behaviors(DanglingBehaviours());
                // Strict, the argument omitted: refused by name, nothing written.
                Refusal(fixture, "TICK_NEXT_MISSING: image set 'A', behaviour 'Main': the next entry 'Ghost' names no root behaviour");
                Require(!Directory.Exists(fixture.Output), "a strict refusal left output");
                // Recovery selected for this call: the entries are dropped.
                TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output, null, true);
                XDocument document = XDocument.Load(fixture.XmlPath);
                Validate(document, "dropped next entry member");
                Require(RootBehavior(document, "Main").Element(Ns + "sequence").Elements(Ns + "next").Count() == 2,
                    "the next entry naming no root behaviour was not dropped from Main's list");
                XElement lone = RootBehavior(document, "Lone"), keep = RootBehavior(document, "Keep");
                Require(!lone.Element(Ns + "sequence").Elements(Ns + "next").Any() && (string)lone.Element(Ns + "behaviour").Attribute("add") == "false"
                    && !keep.Element(Ns + "sequence").Elements(Ns + "next").Any() && (string)keep.Element(Ns + "behaviour").Attribute("add") == "true",
                    "an emptied next list lost its Add");
                Require(!Nodes(document).Any(n => (string)n.Element(Ns + "behaviour")?.Attribute("name") == "Ghost"), "a dropped entry left a node");
                // PD-1: one structured item per dropped entry, its behaviour as the name, and no plain warning for it.
                TickPackEmitter.PreparedMember recovered = TickPackEmitter.PrepareMembers(fixture.Pack, true, true).Single();
                ResidueItem[] droppedItems = recovered.Dropped.ToArray();
                Require(droppedItems.Length == 3 && droppedItems.All(i => i.Detail.IndexOf("the next entry 'Ghost' names no root behaviour and was dropped", StringComparison.Ordinal) >= 0
                        && i.Detail.Contains("policy:next-missing-dropped") && i.Detail.Contains("behaviors.xml#/"))
                    && droppedItems.Any(i => i.Name == "Lone") && droppedItems.Select(i => i.Detail).Distinct().Count() == 3 && recovered.Warnings.Count == 0,
                    "no residue item names each dropped entry and its behaviour: " + string.Join(" | ", droppedItems.Select(i => i.Name + ": " + i.Detail)));
                string unselected = TickPackEmitter.PrepareMembers(fixture.Pack, true).Single().Error ?? "";
                Require(unselected.IndexOf("TICK_NEXT_MISSING: image set 'A'", StringComparison.Ordinal) >= 0,
                    "preparation without the choice did not refuse: " + unselected);
                // Review D55-A: the pack API a caller writes with reports them too, each under its image set, once.
                string refusal;
                IReadOnlyList<string> reported = ConvertInto(fixture, "warned", true, new[] { "A" }, out refusal);
                Require(refusal == null && reported.Count == 3 && reported.All(w => w.StartsWith("Image set 'A': Behaviour '", StringComparison.Ordinal)
                    && w.IndexOf("the next entry 'Ghost' names no root behaviour and was dropped", StringComparison.Ordinal) >= 0),
                    "the pack conversion reports no dropped entry: " + (refusal ?? string.Join(" | ", reported)));
                // Explicit false refuses; and the calls are independent of each other.
                ConvertInto(fixture, "explicit-false", false, new[] { "A" }, out refusal);
                Require(refusal != null && refusal.IndexOf("TICK_NEXT_MISSING: image set 'A'", StringComparison.Ordinal) >= 0,
                    "an explicit false did not refuse: " + refusal);
                ConvertInto(fixture, "recovered-again", true, new[] { "A" }, out refusal);
                Require(refusal == null, "a recovered call after a strict one refused: " + refusal);
                ConvertInto(fixture, "omitted-again", null, new[] { "A" }, out refusal);
                Require(refusal != null && refusal.IndexOf("TICK_NEXT_MISSING: image set 'A'", StringComparison.Ordinal) >= 0,
                    "a recovered call leaked its choice into a later call that omitted it");
            }
            // Two members: each dropped entry is reported exactly once, under its own image set.
            using (var fixture = new Fixture())
            {
                XDocument alpha = BuildBehaviors();
                alpha.Descendants("NextBehaviorList").First().Add(S("BehaviorReference", A("Name", "Ghost"), A("Action", "Stand"), A("Frequency", 4)));
                fixture.Behaviors(alpha);
                fixture.Member("B");
                XDocument beta = BuildBehaviors();
                beta.Descendants("NextBehaviorList").First().Add(S("BehaviorReference", A("Name", "Phantom"), A("Action", "Stand"), A("Frequency", 4)));
                fixture.Write("conf/B/actions.xml", BuildActions().ToString());
                fixture.Write("conf/B/behaviors.xml", beta.ToString());
                string refusal;
                IReadOnlyList<string> reported = ConvertInto(fixture, "two", true, new[] { "A", "B" }, out refusal);
                Require(refusal == null && reported.Count == 2
                    && reported.Count(w => w.StartsWith("Image set 'A': Behaviour 'Main': the next entry 'Ghost'", StringComparison.Ordinal)) == 1
                    && reported.Count(w => w.StartsWith("Image set 'B': Behaviour 'Main': the next entry 'Phantom'", StringComparison.Ordinal)) == 1,
                    "two members' dropped entries were not each reported once: " + (refusal ?? string.Join(" | ", reported)));
            }
            // Scripted conditions, own and enclosing, refuse under both settings.
            foreach (bool recover in new[] { false, true })
            {
                using (var fixture = new Fixture())
                {
                    XDocument behaviours = BuildBehaviors();
                    behaviours.Descendants("NextBehaviorList").First().Add(S("BehaviorReference", A("Name", "Ghost"), A("Action", "Stand"),
                        A("Frequency", 4), A("Condition", "${Math.random() < 0.5}")));
                    fixture.Behaviors(behaviours);
                    string refusal;
                    ConvertInto(fixture, "own", recover, new[] { "A" }, out refusal);
                    Require(refusal != null && refusal.IndexOf("TICK_NEXT_MISSING_SCRIPTED", StringComparison.Ordinal) >= 0,
                        "an entry whose own condition is a script was not refused as scripted (recovery " + recover + "): " + refusal);
                }
                // Review D55-C: a dangling entry under an enclosing scripted Condition stays refused too.
                using (var fixture = new Fixture())
                {
                    XDocument behaviours = BuildBehaviors();
                    behaviours.Descendants("NextBehaviorList").First().Add(S("Condition", A("Condition", "${mascot.lookRight}"),
                        S("BehaviorReference", A("Name", "Ghost"), A("Action", "Stand"), A("Frequency", 4))));
                    fixture.Behaviors(behaviours);
                    string refusal;
                    ConvertInto(fixture, "enclosing", recover, new[] { "A" }, out refusal);
                    Require(refusal != null && refusal.IndexOf("TICK_NEXT_MISSING_SCRIPTED", StringComparison.Ordinal) >= 0,
                        "a dangling entry under a scripted enclosing Condition was dropped, not refused (recovery " + recover + "): " + refusal);
                }
            }
        }

        /// <summary>Main's base list with <paramref name="entry"/> added after its two Idle entries.</summary>
        private static XDocument WithNextEntry(XElement entry)
        {
            XDocument behaviours = BuildBehaviors();
            behaviours.Descendants("NextBehaviorList").First().Add(entry);
            return behaviours;
        }

        private static XElement Ghost(params object[] attributes)
        { return S("BehaviorReference", A("Name", "Ghost"), A("Action", "Stand"), attributes); }

        // Decision 117 (N-audit-1106-151), a source-compatible mapping: a next entry naming no root behaviour whose own and
        // enclosing conditions are all literal, and whose literal Frequency is 0 or whose effective literal condition is
        // false, is never selected by the source, so it is dropped under every setting with one warning naming it, and is
        // no residue. A scripted condition, own or enclosing, still refuses under both settings, whatever the Frequency
        // or a literal false beside it; a selectable entry still refuses unless the caller selects recovery; and the
        // dropped entry's Frequency and Condition are validated as recovery validates them.
        private static void NextMissingUnselectable()
        {
            var unselectable = new[]
            {
                new { Case = "Frequency 0", Entry = (Func<XElement>)(() => Ghost(A("Frequency", 0))), Why = "its Frequency is 0" },
                new { Case = "signed Frequency 0 under a literal true Condition",
                    Entry = (Func<XElement>)(() => S("Condition", A("Condition", "true"), Ghost(A("Frequency", "-0"), A("Condition", "true")))),
                    Why = "its Frequency is 0" },
                new { Case = "own Condition false", Entry = (Func<XElement>)(() => Ghost(A("Frequency", 4), A("Condition", "false"))),
                    Why = "its Condition is false" },
                // The false wrapper is the OUTER one, so its state must survive the true wrapper inside it.
                new { Case = "outer enclosing Condition false",
                    Entry = (Func<XElement>)(() => S("Condition", A("Condition", "false"), S("Condition", A("Condition", "true"),
                        Ghost(A("Frequency", 4), A("Condition", "true"))))),
                    Why = "an enclosing Condition is false" },
            };
            foreach (var item in unselectable)
                foreach (bool? recover in new bool?[] { null, false, true })
                    using (var fixture = new Fixture())
                    {
                        fixture.Behaviors(WithNextEntry(item.Entry()));
                        string refusal;
                        IReadOnlyList<string> warnings = ConvertInto(fixture, "unselectable", recover, new[] { "A" }, out refusal);
                        string expected = "Image set 'A': TICK_NEXT_MISSING_UNSELECTABLE: behaviour 'Main': the next entry 'Ghost' names no root"
                            + " behaviour, but " + item.Why + ", so the source never selects it; it was dropped";
                        Require(refusal == null, "a never-selected next entry was refused, not dropped (recovery " + (recover?.ToString() ?? "omitted")
                            + "): " + item.Case + ": " + refusal);
                        Require(warnings.Count == 1 && warnings[0].StartsWith(expected, StringComparison.Ordinal)
                            && warnings[0].Contains("(entry behaviors.xml#/"),
                            "a dropped never-selected next entry was not reported once, by name and reason: " + item.Case + ": " + string.Join(" | ", warnings));
                        TickPackEmitter.PreparedMember member = TickPackEmitter.PrepareMembers(fixture.Pack, true, recover ?? false).Single();
                        Require(member.Error == null && member.Dropped.Count == 0 && member.Warnings.Count == 1,
                            "a never-selected next entry was filed as residue (a policy drop) or not warned once: " + item.Case + ": "
                            + (member.Error ?? string.Join(" | ", member.Dropped.Select(d => d.Detail))));
                        XDocument document = XDocument.Parse(member.Xml);
                        Validate(document, "never-selected next entry member");
                        Require(RootBehavior(document, "Main").Element(Ns + "sequence").Elements(Ns + "next").Count() == 2
                            && !Nodes(document).Any(n => (string)n.Element(Ns + "behaviour")?.Attribute("name") == "Ghost"),
                            "a never-selected next entry left an edge or a node: " + item.Case);
                    }
            // Scripted conditions refuse whatever stands beside them: a Frequency of 0, a literal false.
            var scripted = new[]
            {
                new { Case = "Frequency 0, own Condition scripted",
                    Entry = (Func<XElement>)(() => Ghost(A("Frequency", 0), A("Condition", "${Math.random() < 0.5}"))) },
                new { Case = "Frequency 0 under a scripted Condition",
                    Entry = (Func<XElement>)(() => S("Condition", A("Condition", "${mascot.lookRight}"), Ghost(A("Frequency", 0)))) },
                new { Case = "own Condition false under a scripted Condition",
                    Entry = (Func<XElement>)(() => S("Condition", A("Condition", "${mascot.lookRight}"), Ghost(A("Frequency", 4), A("Condition", "false")))) },
                new { Case = "own Condition scripted under a false Condition",
                    Entry = (Func<XElement>)(() => S("Condition", A("Condition", "false"), Ghost(A("Frequency", 4), A("Condition", "${mascot.lookRight}")))) },
            };
            foreach (var item in scripted)
                foreach (bool recover in new[] { false, true })
                    using (var fixture = new Fixture())
                    {
                        fixture.Behaviors(WithNextEntry(item.Entry()));
                        string refusal;
                        ConvertInto(fixture, "scripted", recover, new[] { "A" }, out refusal);
                        Require(refusal != null && refusal.IndexOf("TICK_NEXT_MISSING_SCRIPTED", StringComparison.Ordinal) >= 0,
                            "a scripted next entry naming no root behaviour was not refused as scripted (recovery " + recover + "): "
                            + item.Case + ": " + refusal);
                    }
            // A selectable entry (positive weight, literal true) keeps decision 64: strict refuses it, recovery files it as
            // a policy drop, and neither gives it the never-selected warning.
            using (var fixture = new Fixture())
            {
                fixture.Behaviors(WithNextEntry(S("Condition", A("Condition", "true"), Ghost(A("Frequency", 4), A("Condition", "true")))));
                string refusal;
                ConvertInto(fixture, "selectable", null, new[] { "A" }, out refusal);
                Require(refusal != null && refusal.IndexOf("TICK_NEXT_MISSING: image set 'A', behaviour 'Main': the next entry 'Ghost'", StringComparison.Ordinal) >= 0,
                    "a selectable next entry naming no root behaviour was not refused by default: " + refusal);
                TickPackEmitter.PreparedMember recovered = TickPackEmitter.PrepareMembers(fixture.Pack, true, true).Single();
                Require(recovered.Error == null && recovered.Warnings.Count == 0
                    && recovered.Dropped.Count(d => d.Detail.Contains("policy:next-missing-dropped")) == 1,
                    "a recovered selectable next entry was not filed as one policy drop: " + (recovered.Error ?? string.Join(" | ", recovered.Warnings)));
            }
            // Validation of a never-selected entry: a Frequency that is no literal Java integer, or a Condition that is no
            // literal boolean, refuses as it would under recovery.
            var invalid = new[]
            {
                new { Case = "own Condition false, Frequency not an integer", Entry = (Func<XElement>)(() => Ghost(A("Frequency", "x"), A("Condition", "false"))),
                    Refusal = "Frequency must be a literal Java integer" },
                new { Case = "Frequency 0, Condition not a literal boolean", Entry = (Func<XElement>)(() => Ghost(A("Frequency", 0), A("Condition", "False"))),
                    Refusal = "only literal boolean selection conditions are lowered yet" },
            };
            foreach (var item in invalid)
                using (var fixture = new Fixture())
                {
                    fixture.Behaviors(WithNextEntry(item.Entry()));
                    string refusal;
                    ConvertInto(fixture, "invalid", null, new[] { "A" }, out refusal);
                    Require(refusal != null && refusal.IndexOf(item.Refusal, StringComparison.Ordinal) >= 0,
                        "a never-selected next entry skipped the validation recovery applies: " + item.Case + ": " + refusal);
                }
        }

        // Round 4: a pose of Duration 0 is never the source's current pose, so it is left out; its image is still loaded
        // (a missing one refuses as the source's load does), and an Animation whose every pose is 0 long refuses.
        private static void ZeroDurationPoses()
        {
            using (var fixture = new Fixture())
            {
                fixture.Write("img/A/z.png", "");
                SavePng(Path.Combine(fixture.Pack, "img", "A", "z.png"), true, 5, height: 5);
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk").Element("Animation")
                    .Add(Pose("/z.png", 0), Pose("/p.png", 3));
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "zero-duration pose member");
                string ticks = string.Join(",", NamedNode(document, "Walk").Descendants(Ns + "pose").Select(p => (string)p.Attribute("ticks")));
                Require(ticks == "2,3", "a pose of Duration 0 was not left out: ticks " + ticks);
                int tiles = int.Parse(document.Root.Element(Ns + "image").Element(Ns + "tilesx").Value)
                    * int.Parse(document.Root.Element(Ns + "image").Element(Ns + "tilesy").Value);
                Require(tiles < 4, "a never-shown pose's image was given a sheet cell");
            }
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk").Element("Animation").Add(Pose("/gone.png", 0));
                fixture.Actions(actions);
                // A missing sprite refuses as any pose's does: the file read fails, which the pack API reports as a refusal.
                bool refused = false;
                try { TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output); }
                catch (FileNotFoundException error) { refused = error.Message.IndexOf("gone.png", StringComparison.Ordinal) >= 0; }
                Require(refused, "a never-shown pose's missing image was not refused as the source's load refuses it");
            }
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement walk = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk");
                walk.Element("Animation").ReplaceNodes(Pose("/p.png", 0), Pose("/q.png", 0));
                fixture.Actions(actions);
                Refusal(fixture, "TICK_POSE_ZERO_LENGTH");
            }
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk").Element("Animation").Add(Pose("/p.png", -1));
                fixture.Actions(actions);
                Refusal(fixture, "pose duration must be 1 to 100000");
            }
            // Review M2 (r4): a 0-long pose's Sound is still resolved and checked as the source loads it. A missing clip
            // refuses; a present one is checked and written nowhere (no <sound>, no 'wav').
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement silent = Pose("/p.png", 0);
                silent.SetAttributeValue("Sound", "/gone.wav");
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk").Element("Animation").Add(silent);
                fixture.Actions(actions);
                Refusal(fixture, "TICK_SOUND_MISSING: Sound '/gone.wav'");
            }
            using (var fixture = new Fixture())
            {
                WriteBytes(fixture, "sound/kept.wav", Wave(100, 3));
                XDocument actions = BuildActions();
                XElement silent = Pose("/p.png", 0);
                silent.SetAttributeValue("Sound", "/kept.wav");
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk").Element("Animation").Add(silent);
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Require(!document.Descendants(Ns + "sound").Any() && !Features(document).Contains("wav"),
                    "a clip only a never-played pose names was written");
            }
            // Review M4 (r4): a 0-long pose still loads its image, so it claims the image pair's first-loaded anchor; a
            // later shown pose of the same image carries that anchor, as the source's pair cache gives it.
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement first = Pose("/p.png", 0);
                first.SetAttributeValue("ImageAnchor", "7,9");
                XElement shown = Pose("/p.png", 2);
                shown.SetAttributeValue("ImageAnchor", "1,1");
                actions.Root.Element("ActionList").AddFirst(S("Action", A("Name", "Early"), A("Type", "Stay"), S("Animation", first, shown)));
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                XElement pose = NamedNode(document, "Early").Element(Ns + "act").Element(Ns + "variants").Element(Ns + "variant").Element(Ns + "pose");
                Require((string)pose.Attribute("ax") == "7" && (string)pose.Attribute("ay") == "9",
                    "a never-shown pose did not claim its image's first-loaded anchor: " + (string)pose.Attribute("ax") + "," + (string)pose.Attribute("ay"));
            }
            // Decision 68 and review N2: the refusal above (a Move steps its animation) stays only where a stepping class
            // can play the all-zero Animation. An Animate or an Interact ends at once: one variant that never holds. Under
            // a Sequence, in an instant class (Look) or after an unconditional Animation, the source never plays it.
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement list = actions.Root.Element("ActionList");
                list.Add(S("Action", A("Name", "Wave"), A("Type", "Animate"), S("Animation", Pose("/p.png", 0), Pose("/q.png", 0))),
                    S("Action", A("Name", "Hug"), A("Type", "Embedded"), A("Class", "com.group_finity.mascot.action.Interact"), A("Behavior", "Idle"),
                        S("Animation", Pose("/p.png", 0))),
                    S("Action", A("Name", "Rest"), A("Type", "Stay"), S("Animation", Pose("/p.png", 3)), S("Animation", Pose("/q.png", 0))),
                    S("Action", A("Name", "Chain"), A("Type", "Sequence"), S("Animation", Pose("/q.png", 0)), S("ActionReference", A("Name", "Stand"))),
                    S("Action", A("Name", "Glance"), A("Type", "Embedded"), A("Class", "com.group_finity.mascot.action.Look"), S("Animation", Pose("/p.png", 0))));
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "all-zero animations the source never steps");
                foreach (string ends in new[] { "Wave", "Hug" })
                {
                    XElement[] variants = NamedNode(document, ends).Element(Ns + "act").Element(Ns + "variants").Elements(Ns + "variant").ToArray();
                    Require(variants.Length == 1 && (string)variants[0].Attribute("when") == "false"
                        && variants[0].Elements(Ns + "pose").Count() == 1 && (string)variants[0].Element(Ns + "pose").Attribute("frame") == "-1",
                        "an all-zero Animation in an Animate or Interact did not lower to an action that ends at once: " + ends);
                }
                Require(NamedNode(document, "Rest").Element(Ns + "act").Element(Ns + "variants").Elements(Ns + "variant").Count() == 1,
                    "an all-zero Animation after an unconditional one was not left out");
            }
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Root.Element("ActionList").Add(S("Action", A("Name", "Wave"), A("Type", "Animate"),
                    S("Animation", A("Condition", "${mascot.lookRight}"), Pose("/p.png", 0)), S("Animation", Pose("/q.png", 2))));
                fixture.Actions(actions);
                Refusal(fixture, "TICK_POSE_ZERO_LENGTH_SELECTABLE");
            }
        }

        // Decision 69: an image set with no configuration anywhere the source looks (its own conf/<set>/ or
        // img/<set>/conf/, or a shared conf/ default) is one the source drops while it loads the rest (Main.java:289-294,
        // :478-484). It is skipped with a warning; the pack refuses only when it is the main or the startup member, and
        // a Breed naming it finds no member. A set the shared default configures is NOT skipped.
        private static void ConfLessMemberSkipped()
        {
            using (var fixture = new Fixture())
            {
                // A's configuration moves to conf/A/, so the pack has no shared default; B has sprites and nothing else.
                fixture.Write("conf/A/actions.xml", File.ReadAllText(Path.Combine(fixture.Pack, "conf", "actions.xml")));
                fixture.Write("conf/A/behaviors.xml", File.ReadAllText(Path.Combine(fixture.Pack, "conf", "behaviors.xml")));
                File.Delete(Path.Combine(fixture.Pack, "conf", "actions.xml"));
                File.Delete(Path.Combine(fixture.Pack, "conf", "behaviors.xml"));
                fixture.Member("B");
                Require(!ShimejiParser.HasSourceConfiguration(fixture.Pack, "B") && ShimejiParser.HasSourceConfiguration(fixture.Pack, "A"),
                    "the source's configuration lookup was not reproduced for a set with none");
                IReadOnlyList<string> warnings;
                IReadOnlyList<string> paths = TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output, "A", out warnings);
                Require(paths.Count == 1 && paths[0] == fixture.XmlPath
                    && warnings.Count(w => w.StartsWith("Image set 'B': TICK_MEMBER_SKIPPED", StringComparison.Ordinal)) == 1,
                    "a set with no configuration was not skipped with one warning: " + paths.Count + " | " + string.Join(" | ", warnings));
                Require(warnings.Any(w => w.Contains(Path.Combine(fixture.Pack, "conf", "B"))
                    && w.Contains(Path.Combine(fixture.Pack, "img", "B", "conf"))),
                    "configuration diagnostic: skipped member must name its own attempted configuration folders");
                string refusal = null;
                try { TickPackEmitter.ConvertPack(fixture.Pack, Path.Combine(fixture.Root, "main-b"), "B"); }
                catch (InvalidDataException failure) { refusal = failure.Message; }
                Require(refusal != null && refusal.StartsWith("TICK_PACK_MAIN_SKIPPED", StringComparison.Ordinal),
                    "a skipped set accepted as the main member: " + refusal);
                // The pack API: options may name the skipped set; it cannot be the main or the startup member.
                var members = new Dictionary<string, PackMemberOptions>(StringComparer.Ordinal)
                    { { "A", new PackMemberOptions { Role = "main", Hidden = false } }, { "B", new PackMemberOptions { Role = "form", Hidden = false } } };
                string error;
                PackConversionResult accepted = ShimejiEngine.ConvertPack(fixture.Pack, new PackConversionOptions { MainMember = "A", Members = members }, out error);
                Require(accepted != null && accepted.Accepted && accepted.Members.Count == 1 && accepted.Members[0].SourceKey == "A"
                    && accepted.Warnings.Count(w => w.StartsWith("Image set 'B': TICK_MEMBER_SKIPPED", StringComparison.Ordinal)) == 1,
                    "the pack API refused, or did not skip with one warning, a pack whose options name its skipped set: " + error);
                var asMain = new Dictionary<string, PackMemberOptions>(StringComparer.Ordinal)
                    { { "B", new PackMemberOptions { Role = "main", Hidden = false } }, { "A", new PackMemberOptions { Role = "form", Hidden = false } } };
                PackConversionResult mainRefused = ShimejiEngine.ConvertPack(fixture.Pack, new PackConversionOptions { MainMember = "B", Members = asMain }, out error);
                Require(mainRefused != null && !mainRefused.Accepted && mainRefused.Errors.Any(e => e.StartsWith("TICK_PACK_MAIN_SKIPPED", StringComparison.Ordinal)),
                    "the pack API accepted a skipped main member: " + error);
                PackConversionResult startupRefused = ShimejiEngine.ConvertPack(fixture.Pack, new PackConversionOptions { MainMember = "A", Members = members,
                    Startup = new PackStartupOptions { Member = "B", Behaviour = "Main" } }, out error);
                Require(startupRefused != null && !startupRefused.Accepted && startupRefused.Errors.Any(e => e.StartsWith("TICK_PACK_STARTUP_SKIPPED", StringComparison.Ordinal)),
                    "the pack API accepted a skipped startup member: " + error);
                // A Breed naming the skipped set finds no member: the pack's missing-member rule (a warning), not a refusal.
                XDocument breeding = BuildActions();
                breeding.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Born").SetAttributeValue("BornMascot", "B");
                fixture.Write("conf/A/actions.xml", breeding.ToString());
                PackConversionResult breedsSkipped = ShimejiEngine.ConvertPack(fixture.Pack, new PackConversionOptions { MainMember = "A", Members = members }, out error);
                Require(breedsSkipped != null && breedsSkipped.Accepted
                    && breedsSkipped.Warnings.Any(w => !w.Contains("TICK_MEMBER_SKIPPED") && w.Contains("'B'")),
                    "a Breed naming a skipped set was not treated as naming a missing member: " + (error ?? string.Join(" | ", breedsSkipped.Warnings)));
            }
            // Control: with the shared conf/ default, the source configures B from it, so B is a member.
            using (var fixture = new Fixture())
            {
                fixture.Write("conf/A/actions.xml", File.ReadAllText(Path.Combine(fixture.Pack, "conf", "actions.xml")));
                File.Delete(Path.Combine(fixture.Pack, "conf", "actions.xml"));
                File.Delete(Path.Combine(fixture.Pack, "conf", "behaviors.xml"));
                Refusal(fixture, "TICK_MEMBER_CONFIGURATION: image set 'A'");
                IReadOnlyList<TickPackEmitter.PreparedMember> prepared = TickPackEmitter.PrepareMembers(fixture.Pack, true);
                Require(prepared[0].Error.Contains(Path.Combine(fixture.Pack, "conf", "A"))
                    && prepared[0].Error.Contains(Path.Combine(fixture.Pack, "img", "A", "conf")),
                    "configuration diagnostic: missing half of a member configuration must name its own folders");
            }
            using (var fixture = new Fixture())
            {
                fixture.Member("B");
                Require(ShimejiParser.HasSourceConfiguration(fixture.Pack, "B"), "the shared conf/ default was not found for a set without its own");
                IReadOnlyList<string> warnings;
                IReadOnlyList<string> paths = TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output, "A", out warnings);
                Require(paths.Count == 2 && !warnings.Any(w => w.Contains("TICK_MEMBER_SKIPPED")),
                    "a set the shared conf/ default configures was skipped");
            }
        }

        // Round 4 and review N3: the near-square sheet grid is this lowering's choice. A member it does not fit takes,
        // of the grids that satisfy every host limit, the one with the fewest cells, then the fewest columns: 257
        // distinct 256x8 frames (17 columns near-square, 4352 pixels) go 2 by 129; 290 distinct 8x256 frames (17 rows,
        // 4352 pixels) go 29 by 10; 1000 distinct 17x129 frames (32 rows, 4128 pixels) go 40 by 25, where the old
        // widest-first fallback took 240 by 5, 1200 tiles, past the host's 1024. Every sprite is generated here.
        private static void SheetLayout()
        {
            var cases = new[] {
                new { Count = 257, Width = 256, Height = 8, TilesX = 2, TilesY = 129 },
                new { Count = 290, Width = 8, Height = 256, TilesX = 29, TilesY = 10 },
                new { Count = 1000, Width = 17, Height = 129, TilesX = 40, TilesY = 25 },
            };
            foreach (var c in cases)
                using (var fixture = new Fixture())
                {
                    var poses = new List<XElement>();
                    for (int i = 0; i < c.Count; i++)
                    {
                        string name = "w" + i + ".png";
                        fixture.Write("img/A/" + name, "");
                        SavePng(Path.Combine(fixture.Pack, "img", "A", name), i % 2 == 1, c.Width, height: c.Height);
                        poses.Add(Pose("/" + name, 1));
                    }
                    // At most 250 poses an animation (the schema's 512 per variant), each animation its own action.
                    var actions = new List<XElement>();
                    for (int start = 0; start < poses.Count; start += 250)
                        actions.Add(S("Action", A("Name", "Stand" + (start == 0 ? "" : start.ToString())), A("Type", "Stay"),
                            S("Animation", poses.Skip(start).Take(250))));
                    fixture.Actions(new XDocument(S("Mascot", S("ActionList", actions))));
                    fixture.Behaviors(new XDocument(S("Mascot", S("BehaviorList", S("Behavior", A("Name", "Main"),
                        A("Action", "Stand"), A("Frequency", 1))))));
                    XDocument document = fixture.Convert();
                    XElement image = document.Root.Element(Ns + "image");
                    string grid = image.Element(Ns + "tilesx").Value + " by " + image.Element(Ns + "tilesy").Value;
                    Require(grid == c.TilesX + " by " + c.TilesY, "a member the near-square grid does not fit was laid out " + grid
                        + ", not " + c.TilesX + " by " + c.TilesY);
                    Validate(document, "re-laid sheet member " + grid);
                    if (c.Count != 257) continue;
                    // Review N3: MaxTilesPerAxis restates an inline validator literal, so the validator is asked: one tile
                    // more on an axis is refused by exactly that bound.
                    image.Element(Ns + "tilesx").Value = (TickPackEmitter.MaxTilesPerAxis + 1).ToString();
                    XmlData.RootNode ignored;
                    string error;
                    bool accepted = DesktopAICompanion.CompanionXmlValidator.TryParseWithFeatures(document.ToString(),
                        DesktopAICompanion.CompanionFormatFeatures.All, out ignored, out error);
                    Require(!accepted && error != null && error.Contains("between 1 and " + TickPackEmitter.MaxTilesPerAxis + "."),
                        "the validator's tile-axis bound is not MaxTilesPerAxis (" + TickPackEmitter.MaxTilesPerAxis + "): " + error);
                }
            // A member no one grid fits goes on pages (N-audit-1106-163's refusal is gone): the "paged-sheets" case.
            // Review item 2: what the file API writes, the host accepts. A variant of 513 poses is past the schema's 512,
            // which the emitter does not count, so the host's validator refuses it, and nothing is written.
            using (var fixture = new Fixture())
            {
                XDocument many = BuildActions();
                many.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Element("Animation")
                    .ReplaceNodes(Enumerable.Range(0, 513).Select(i => Pose("/p.png", 1)));
                fixture.Actions(many);
                Refusal(fixture, "TICK_OUTPUT_INVALID: image set 'A': the host's validator refuses the emitted document");
                Require(!Directory.Exists(fixture.Output), "a document the host refuses was written");
            }
        }

        /// <summary>
        /// grimoire/06 section 3, feature 'pages' (the corpus's TICK_SHEET_NO_GRID members). 26 distinct 768x768 frames:
        /// at most 5 fit across 4096 pixels, and 26 cells in 5 columns need 6 rows, 4608 pixels, so no one grid holds them
        /// (N-audit-1106-163 refused them by name). They now go on pages of their own size, and the conversion keeps every
        /// pose's geometry: the same image, anchor and size per pose as a one-sheet member would carry, every cell's pixels
        /// the source image's own, unpadded from the top-left, and the host's validator accepts it. Smaller frames of
        /// another size share the member, so a page per size and the renumbering are both exercised. And a member whose
        /// pages would pass the host's paged budget is refused by name (TICK_SHEET_BUDGET), writing nothing.
        /// </summary>
        private static void PagedSheetChecks()
        {
            using (var fixture = new Fixture())
            {
                var poses = new List<XElement>();
                var sources = new List<string>();
                for (int i = 0; i < 30; i++)
                {
                    // Frames 0, 7, 14, 21 and 28 are 40 x 50, the rest 768 x 768: sizes interleave, so page order is not
                    // source order and every pose must be renumbered.
                    bool small = i % 7 == 0;
                    string name = (small ? "small" : "big") + i + ".png";
                    fixture.Write("img/A/" + name, "");
                    string path = Path.Combine(fixture.Pack, "img", "A", name);
                    SavePng(path, i % 2 == 1, small ? 40 : 768, height: small ? 50 : 768);
                    using (var bitmap = new Bitmap(path))
                    {
                        // A per-image mark, so two frames of one size can never pass for each other.
                        bitmap.SetPixel(i % bitmap.Width, (i * 3) % bitmap.Height, Color.FromArgb(255, 10 + i, 200 - i, 7 * i % 256));
                        bitmap.Save(path + ".tmp", ImageFormat.Png);
                    }
                    File.Delete(path);
                    File.Move(path + ".tmp", path);
                    sources.Add(path);
                    XElement pose = Pose("/" + name, 1);
                    pose.SetAttributeValue("ImageAnchor", (small ? 20 + i : 384 + i) + "," + (small ? 50 : 760 - i));
                    poses.Add(pose);
                }
                fixture.Actions(new XDocument(S("Mascot", S("ActionList", S("Action", A("Name", "Stand"), A("Type", "Stay"),
                    S("Animation", poses))))));
                fixture.Behaviors(new XDocument(S("Mascot", S("BehaviorList", S("Behavior", A("Name", "Main"),
                    A("Action", "Stand"), A("Frequency", 1))))));
                string outcome;
                try { TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output); outcome = "accepted"; }
                catch (Exception error) { outcome = error.GetType().Name + ": " + error.Message; }
                Require(outcome == "accepted", "30 frames no one grid holds did not convert on pages (" + outcome + ")");
                if (outcome != "accepted") return;
                XDocument document = XDocument.Load(Path.Combine(fixture.Output, "A", "animations.xml"));
                XElement image = document.Root.Element(Ns + "image");
                Require(document.Root.Element(Ns + "header").Element(Ns + "features").Value.Split(' ').Contains("pages"),
                    "a paged member does not declare 'pages'");
                var sheets = new List<Tuple<int, int, string>> { Tuple.Create((int)image.Element(Ns + "tilesx"),
                    (int)image.Element(Ns + "tilesy"), image.Element(Ns + "png").Value) };
                XElement pagesElement = image.Element(Ns + "pages");
                Require(pagesElement != null, "a paged member wrote no pages");
                if (pagesElement == null) return;
                foreach (XElement page in pagesElement.Elements(Ns + "page"))
                    sheets.Add(Tuple.Create((int)page.Element(Ns + "tilesx"), (int)page.Element(Ns + "tilesy"), page.Element(Ns + "png").Value));
                // One page of 40 x 50 (5 cells) and two of 768 x 768 (25 and 0 left over... 25 cells hold 25 frames).
                Require(sheets.Count == 2, "30 frames in two sizes took " + sheets.Count + " pages, not 2");
                Validate(document, "paged member");
                // Tile -> (page, cell) and the cell's pixels, for the pixel comparison.
                var cells = new List<Bitmap>();
                try
                {
                    foreach (var sheet in sheets)
                        using (var decoded = new Bitmap(new MemoryStream(Convert.FromBase64String(sheet.Item3))))
                        {
                            int w = decoded.Width / sheet.Item1, h = decoded.Height / sheet.Item2;
                            for (int c = 0; c < sheet.Item1 * sheet.Item2; c++)
                                cells.Add(decoded.Clone(new Rectangle(c % sheet.Item1 * w, c / sheet.Item1 * h, w, h), PixelFormat.Format32bppArgb));
                        }
                    List<XElement> shown = document.Descendants(Ns + "pose").ToList();
                    Require(shown.Count == 30, "the paged member shows " + shown.Count + " poses, not 30");
                    var map = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Output, "A", "parity-map.json")));
                    var mapFrames = map.RootElement.GetProperty("frames").EnumerateArray().ToDictionary(f => f.GetProperty("frame").GetInt32());
                    for (int i = 0; i < 30 && i < shown.Count; i++)
                    {
                        bool small = i % 7 == 0;
                        XElement pose = shown[i];
                        int frame = (int)pose.Attribute("frame");
                        string geometry = (int)pose.Attribute("ax") + "," + (int)pose.Attribute("ay") + " " + (int)pose.Attribute("w") + "x" + (int)pose.Attribute("h");
                        string expected = (small ? 20 + i : 384 + i) + "," + (small ? 50 : 760 - i) + " " + (small ? "40x50" : "768x768");
                        Require(geometry == expected, "paged pose " + i + " has geometry " + geometry + ", not the source's " + expected);
                        Require(frame >= 0 && frame < cells.Count && cells[frame].Width == (small ? 40 : 768) && cells[frame].Height == (small ? 50 : 768),
                            "paged pose " + i + " shows frame " + frame + ", whose cell is not its image's size");
                        System.Text.Json.JsonElement entry;
                        Require(mapFrames.TryGetValue(frame, out entry) && entry.GetProperty("image").GetString() == "img/A/" + (small ? "small" : "big") + i + ".png",
                            "the parity map does not name pose " + i + "'s image under its frame " + frame);
                        if (frame < 0 || frame >= cells.Count) continue;
                        using (var source = new Bitmap(sources[i]))
                            Require(SamePixels(source, cells[frame]), "paged frame " + frame + " is not pose " + i + "'s source image, pixel for pixel");
                    }
                }
                finally { foreach (Bitmap cell in cells) cell.Dispose(); }
            }
            // The paged budget: 42 distinct 768x768 frames take a page of 25 cells and one of 20 (17 frames, 4 by 5, the
            // fewest cells that fit), 45 cells of 768 x 768 = 26,542,080 pixels, past the host's 24 Mi (25,165,824): the
            // empty cells count, as the host stages them. Refused by name, and nothing is written. (41 frames, 25 + 16
            // cells, 24,182,784 pixels, would fit.) The frames themselves, 42 x 589,824 = 24,772,608 pixels, are inside
            // the budget, so the decode budget (the "decode-budget" case, which takes this member's 43rd frame) admits
            // every one of them and the refusal is the pages'. This was 43 frames until N-tick-decode-pixel-budget-01.
            {
                int decoded;
                string outcome = ConvertLargeFrames(42, out decoded);
                Require(outcome.IndexOf("TICK_SHEET_BUDGET: 42 frames of up to 768 x 768 need 26542080 pixels", StringComparison.Ordinal) >= 0,
                    "42 distinct 768x768 frames were not refused as TICK_SHEET_BUDGET (" + outcome + ")");
            }
        }

        /// <summary>A member of <paramref name="count"/> distinct 768 x 768 frames, converted: the refusal text (or
        /// "accepted"), how many sprite decodes the conversion started, and a check that a refusal wrote nothing.</summary>
        private static string ConvertLargeFrames(int count, out int decoded)
        {
            using (var fixture = new Fixture())
            {
                var poses = new List<XElement>();
                for (int i = 0; i < count; i++)
                {
                    string name = "big" + i + ".png";
                    fixture.Write("img/A/" + name, "");
                    SavePng(Path.Combine(fixture.Pack, "img", "A", name), i % 2 == 1, 768, height: 768);
                    poses.Add(Pose("/" + name, 1));
                }
                fixture.Actions(new XDocument(S("Mascot", S("ActionList", S("Action", A("Name", "Stand"), A("Type", "Stay"),
                    S("Animation", poses))))));
                fixture.Behaviors(new XDocument(S("Mascot", S("BehaviorList", S("Behavior", A("Name", "Main"),
                    A("Action", "Stand"), A("Frequency", 1))))));
                string outcome;
                int before = TickPackEmitter.SpriteDecodes;
                try { TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output); outcome = "accepted"; }
                catch (InvalidDataException error) { outcome = error.Message; }
                catch (Exception error) { outcome = error.GetType().Name + ": " + error.Message; }
                decoded = TickPackEmitter.SpriteDecodes - before;
                if (outcome != "accepted") Require(!Directory.Exists(fixture.Output), "a member past a pixel budget left output");
                return outcome;
            }
        }

        /// <summary>
        /// N-tick-decode-pixel-budget-01: a member's frames are refused by the PNG header's size BEFORE they are decoded once
        /// they would need more than the host's paged budget (MaximumPagedPixels, 24 Mi), which the frames' pages can
        /// never be smaller than. Each frame here is admissible on its own (768 x 768, 589,824 pixels, the tick cell cap),
        /// the first 42 fit (24,772,608), and the 43rd crosses what is left (393,216): it is refused by name, and the
        /// conversion decoded the 42 it admitted and not the 43rd. A per-image guard passes this member: no image is over
        /// any limit on its own.
        /// </summary>
        private static void DecodeBudgetChecks()
        {
            int decoded;
            string outcome = ConvertLargeFrames(43, out decoded);
            Require(outcome.IndexOf("TICK_DECODE_BUDGET: sprite 'big42.png' is 768 x 768 (589824 pixels), and this member's frames already need "
                    + "24772608 of the host's paged budget of 25165824 pixels, so it was not decoded.", StringComparison.Ordinal) >= 0 && decoded == 42,
                "TICK_DECODE_BUDGET: the 43rd 768x768 frame was decoded or not refused by name past the remaining paged budget ("
                + decoded + " decodes; " + outcome + ")");
        }

        /// <summary>
        /// N-tick-decode-budget-boundary-01: the tick decode budget admits a frame whose pixels exactly equal what is left.
        /// 96 distinct 512 x 512 frames are 25,165,824 pixels, the host's whole paged budget, so the 96th meets a remaining
        /// budget of exactly its own 262,144 pixels. They lay out as a page of 64 cells (8 by 8) and one of 32 (4 by 8) with
        /// no empty cell, so the pages are inside the budget as well and the member converts. Converting is not enough: a
        /// converter that admitted the 96th frame and then dropped it (its pose showing another frame, the page keeping an empty
        /// cell) would convert too. So the output is read back: 96 poses show 96 distinct frames, and the 96th pose's cell, on
        /// the page the output declares for it, holds edge95.png's own colour (TICK_DECODE_BOUNDARY_OUTPUT).
        /// </summary>
        private static void DecodeBoundary()
        {
            Require(96L * 512 * 512 == DesktopAICompanion.CompanionXmlValidator.MaximumPagedPixels,
                "WITNESS: TICK_DECODE_BOUNDARY: 96 frames of 512 x 512 no longer fill the paged budget exactly");
            using (var fixture = new Fixture())
            {
                var poses = new List<XElement>();
                for (int i = 0; i < 96; i++)
                {
                    string name = "edge" + i + ".png";
                    fixture.Write("img/A/" + name, "");
                    SaveSolid(Path.Combine(fixture.Pack, "img", "A", name), 512, 512, Color.FromArgb(255, i, 255 - i, 90), ImageFormat.Png);
                    poses.Add(Pose("/" + name, 1));
                }
                LargeFramesMember(fixture, poses);
                string outcome;
                int before = TickPackEmitter.SpriteDecodes;
                try { TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output); outcome = "accepted"; }
                catch (Exception error) { outcome = error.GetType().Name + ": " + error.Message; }
                int decoded = TickPackEmitter.SpriteDecodes - before;
                Require(outcome == "accepted",
                    "TICK_DECODE_BOUNDARY: 96 frames of 512 x 512 exactly filling the host's paged budget were not all admitted (" + decoded
                    + " decodes; " + outcome + ")");
                // N-tick-decode-budget-boundary-01, the cold read's residual: the 96th frame must be IN the output, not only
                // admitted. The pages in the output's order (the image's own grid, then its <pages>) number the tiles the poses
                // name, as the paged-member case reads them.
                XDocument document = XDocument.Load(fixture.XmlPath);
                XElement image = document.Root.Element(Ns + "image");
                var sheets = new List<Tuple<int, int, string>> { Tuple.Create((int)image.Element(Ns + "tilesx"),
                    (int)image.Element(Ns + "tilesy"), image.Element(Ns + "png").Value) };
                XElement pagesElement = image.Element(Ns + "pages");
                if (pagesElement != null)
                    foreach (XElement page in pagesElement.Elements(Ns + "page"))
                        sheets.Add(Tuple.Create((int)page.Element(Ns + "tilesx"), (int)page.Element(Ns + "tilesy"), page.Element(Ns + "png").Value));
                int[] frames = document.Descendants(Ns + "pose").Select(p => (int)p.Attribute("frame")).ToArray();
                int tile = frames.Length == 96 ? frames[95] : -1;
                string shown = "no cell";
                foreach (var sheet in sheets)
                {
                    int cells = sheet.Item1 * sheet.Item2;
                    if (tile >= 0 && tile < cells)
                    {
                        using (var bytes = new MemoryStream(Convert.FromBase64String(sheet.Item3)))
                        using (var page = new Bitmap(bytes))
                        {
                            int w = page.Width / sheet.Item1, h = page.Height / sheet.Item2;
                            int left = tile % sheet.Item1 * w, top = tile / sheet.Item1 * h;
                            Color first = page.GetPixel(left, top), last = page.GetPixel(left + w - 1, top + h - 1);
                            shown = "a " + w + "x" + h + " cell of " + first.A + "," + first.R + "," + first.G + "," + first.B
                                + (first.ToArgb() == last.ToArgb() ? "" : " to " + last.A + "," + last.R + "," + last.G + "," + last.B);
                        }
                        break;
                    }
                    tile -= cells;
                }
                int distinct = frames.Distinct().Count();
                Require(frames.Length == 96 && distinct == 96 && shown == "a 512x512 cell of 255,95,160,90",
                    "TICK_DECODE_BOUNDARY_OUTPUT: the 96th frame, admitted at exactly the remaining paged budget, is not in the converted output ("
                    + frames.Length + " poses showing " + distinct + " distinct frames; the 96th pose's frame " + (frames.Length == 96 ? frames[95] : -1)
                    + " shows " + shown + ", not edge95.png's 512x512 cell of 255,95,160,90)");
            }
        }

        /// <summary>The member <see cref="ConvertLargeFrames"/> builds: one Stay action playing <paramref name="poses"/>.</summary>
        private static void LargeFramesMember(Fixture fixture, List<XElement> poses)
        {
            fixture.Actions(new XDocument(S("Mascot", S("ActionList", S("Action", A("Name", "Stand"), A("Type", "Stay"),
                S("Animation", poses))))));
            fixture.Behaviors(new XDocument(S("Mascot", S("BehaviorList", S("Behavior", A("Name", "Main"),
                A("Action", "Stand"), A("Frequency", 1))))));
        }

        /// <summary>Convert the fixture's pack, recording the file name of every sprite ReadSprite starts to decode: the
        /// refusal text (or "accepted") and those names, in order.</summary>
        private static string ConvertRecordingDecodes(Fixture fixture, List<string> decoded)
        {
            TickPackEmitter.BeforeSpriteDecodeForSelfTest = path => decoded.Add(Path.GetFileName(path));
            try
            {
                TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output);
                return "accepted";
            }
            catch (Exception error) { return error.GetType().Name + ": " + error.Message; }
            finally { TickPackEmitter.BeforeSpriteDecodeForSelfTest = null; }
        }

        /// <summary>
        /// N-tick-decode-predecode-residual-01 (1): a pose of Duration 0 never shows its sprite, but the source loads it, so
        /// it is read and held to the image dimension limit (4096 a side). That limit was checked on the decoded bitmap; it
        /// is now checked on the PNG header's size before anything is decoded. A 4097 x 1 sprite is refused by name and never
        /// decoded. CONTROL: at exactly 4096 x 1 it is read, the member converts, and the sprite is not on the page, whose
        /// cells stay the 4 x 6 of the member's shown frames.
        /// </summary>
        private static void PredecodeZeroDuration()
        {
            foreach (int width in new[] { SpriteSheetBuilder.MaxSheetDimension + 1, SpriteSheetBuilder.MaxSheetDimension })
                using (var fixture = new Fixture())
                {
                    fixture.Write("img/A/wide.png", "");
                    SaveSolid(Path.Combine(fixture.Pack, "img", "A", "wide.png"), width, 1, Color.FromArgb(255, 30, 60, 90), ImageFormat.Png);
                    XDocument actions = BuildActions();
                    actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk").Element("Animation").Add(Pose("/wide.png", 0));
                    fixture.Actions(actions);
                    var decoded = new List<string>();
                    string outcome = ConvertRecordingDecodes(fixture, decoded);
                    if (width > SpriteSheetBuilder.MaxSheetDimension)
                    {
                        Require(outcome.Contains("TICK_SPRITE_DIMENSION: sprite 'wide.png' is " + width + " x 1, past the image dimension limit of "
                                + SpriteSheetBuilder.MaxSheetDimension + " a side, so it was not decoded.")
                            && !decoded.Contains("wide.png") && !Directory.Exists(fixture.Output),
                            "PREDECODE_ZERO_DURATION: a never-shown pose's sprite past the dimension limit was decoded or not refused by name ("
                            + decoded.Count(d => d == "wide.png") + " decodes of it; " + outcome + ")");
                        continue;
                    }
                    Require(outcome == "accepted" && decoded.Contains("wide.png"),
                        "PREDECODE_ZERO_DURATION_CONTROL: a never-shown pose's sprite at the dimension limit was refused or not read (" + outcome + ")");
                    XElement image = XDocument.Load(fixture.XmlPath).Root.Element(Ns + "image");
                    int tilesX = int.Parse(image.Element(Ns + "tilesx").Value), tilesY = int.Parse(image.Element(Ns + "tilesy").Value);
                    using (var bytes = new MemoryStream(Convert.FromBase64String(image.Element(Ns + "png").Value)))
                    using (var sheet = new Bitmap(bytes))
                        Require(sheet.Width / tilesX == 4 && sheet.Height / tilesY == 6,
                            "PREDECODE_ZERO_DURATION_CONTROL: a never-shown pose's sprite at the dimension limit was put on the page (cell "
                            + sheet.Width / tilesX + "x" + sheet.Height / tilesY + ")");
                }
        }

        /// <summary>
        /// N-tick-decode-predecode-residual-01 (2): a sprite whose first bytes are no PNG header is still one GDI+ decodes (here
        /// a JPEG saved as .png). It skipped the decode budget's admission and was decoded whole. Its size is now read from its
        /// header first. A 4096 x 4096 frame takes 16 Mi of the 24 Mi paged budget, and the JPEG's 4096 x 2049 is 4,096 pixels
        /// more than the 8 Mi left: it is refused by name as TICK_DECODE_BUDGET and never decoded. CONTROL: the same kind of
        /// file at a size that fits (4 x 6) converts, so the header read admits a readable image rather than refusing it.
        /// </summary>
        private static void PredecodeUnrecognisedHeader()
        {
            using (var fixture = new Fixture())
            {
                fixture.Write("img/A/big.png", "");
                SaveSolid(Path.Combine(fixture.Pack, "img", "A", "big.png"), 4096, 4096, Color.FromArgb(255, 200, 40, 40), ImageFormat.Png);
                fixture.Write("img/A/over.png", "");
                SaveSolid(Path.Combine(fixture.Pack, "img", "A", "over.png"), 4096, 2049, Color.FromArgb(255, 40, 40, 200), ImageFormat.Jpeg);
                LargeFramesMember(fixture, new List<XElement> { Pose("/big.png", 1), Pose("/over.png", 1) });
                var decoded = new List<string>();
                string outcome = ConvertRecordingDecodes(fixture, decoded);
                Require(outcome.Contains("TICK_DECODE_BUDGET: sprite 'over.png' is 4096 x 2049 (8392704 pixels), and this member's frames already need "
                        + "16777216 of the host's paged budget of 25165824 pixels, so it was not decoded.")
                    && decoded.Count == 1 && decoded[0] == "big.png" && !Directory.Exists(fixture.Output),
                    "PREDECODE_UNRECOGNISED_HEADER: a sprite with no PNG header past the remaining paged budget was decoded or not refused by name ("
                    + string.Join(",", decoded) + " decoded; " + outcome + ")");
            }
            using (var fixture = new Fixture())
            {
                SaveSolid(Path.Combine(fixture.Pack, "img", "A", "q.png"), 4, 6, Color.FromArgb(255, 40, 200, 40), ImageFormat.Jpeg);
                var decoded = new List<string>();
                string outcome = ConvertRecordingDecodes(fixture, decoded);
                Require(outcome == "accepted" && decoded.Contains("q.png"),
                    "PREDECODE_UNRECOGNISED_HEADER_CONTROL: a JPEG saved as .png inside the budget was not admitted (" + outcome + ")");
            }
        }

        /// <summary>
        /// N-tick-decode-predecode-residual-01 (3): the page render reads every shown frame a second time. That read had no
        /// admission: it trusted the first read's size, so a file replaced between the two reads was decoded whole before
        /// CopyPixels compared it. Here q.png (measured 4 x 6) is replaced with a 5 x 7 image after the frames were measured
        /// and laid out, before the render. It is refused by name, as TICK_SPRITE_CHANGED, and the render decodes it no more.
        /// </summary>
        private static void PredecodeRenderReread()
        {
            using (var fixture = new Fixture())
            {
                string q = Path.Combine(fixture.Pack, "img", "A", "q.png");
                bool replaced = false;
                var decoded = new List<string>();
                int beforeRender = -1;
                TickPackEmitter.BeforeRenderForSelfTest = member =>
                {
                    if (replaced) return;
                    replaced = true;
                    beforeRender = decoded.Count;
                    SavePng(q, true, 5, height: 7);
                };
                string outcome;
                try { outcome = ConvertRecordingDecodes(fixture, decoded); }
                finally { TickPackEmitter.BeforeRenderForSelfTest = null; }
                Require(replaced, "WITNESS: PREDECODE_RENDER_REREAD: the conversion never reached its page render");
                List<string> rendered = decoded.Skip(beforeRender).ToList();
                Require(outcome.Contains("TICK_SPRITE_CHANGED: sprite 'img/A/q.png' was measured 4 x 6 and now declares 5 x 7; it changed during the conversion, so it was not decoded again.")
                    && !rendered.Contains("q.png") && !Directory.Exists(fixture.Output),
                    "PREDECODE_RENDER_REREAD: a sprite replaced after planning was decoded again or not refused by name (rendered "
                    + string.Join(",", rendered) + "; " + outcome + ")");
            }
        }

        /// <summary>A <paramref name="width"/> x <paramref name="height"/> image of one colour in <paramref name="format"/>:
        /// cheap to write and to decode at any size, unlike <see cref="SavePng"/>'s per-pixel pattern.</summary>
        private static void SaveSolid(string path, int width, int height, Color colour, ImageFormat format)
        {
            using (var image = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(image)) g.Clear(colour);
                image.Save(path, format);
            }
        }

        private static bool SamePixels(Bitmap a, Bitmap b)
        {
            if (a.Width != b.Width || a.Height != b.Height) return false;
            int[] p = Argb(a), q = Argb(b);
            for (int i = 0; i < p.Length; i++)
            {
                // Fully transparent pixels draw nothing whatever their colour; every other pixel must match exactly.
                if ((p[i] >> 24) == 0 && (q[i] >> 24) == 0) continue;
                if (p[i] != q[i]) return false;
            }
            return true;
        }

        private static int[] Argb(Bitmap bitmap)
        {
            var pixels = new int[bitmap.Width * bitmap.Height];
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < bitmap.Height; y++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * bitmap.Width, bitmap.Width);
            }
            finally { bitmap.UnlockBits(data); }
            return pixels;
        }

        /// <summary>A PCM RIFF/WAVE clip of <paramref name="data"/> sample bytes in the given shape, the samples a ramp.</summary>
        private static byte[] RawWave(int rate, short channels, short bits, int data)
        {
            short align = (short)(channels * bits / 8);
            var b = new byte[44 + data];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(b, 0);
            BitConverter.GetBytes(36 + data).CopyTo(b, 4);
            Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(b, 8);
            BitConverter.GetBytes(16).CopyTo(b, 16);
            BitConverter.GetBytes((short)1).CopyTo(b, 20);
            BitConverter.GetBytes(channels).CopyTo(b, 22);
            BitConverter.GetBytes(rate).CopyTo(b, 24);
            BitConverter.GetBytes(rate * align).CopyTo(b, 28);
            BitConverter.GetBytes(align).CopyTo(b, 32);
            BitConverter.GetBytes(bits).CopyTo(b, 34);
            Encoding.ASCII.GetBytes("data").CopyTo(b, 36);
            BitConverter.GetBytes(data).CopyTo(b, 40);
            for (int i = 0; i < data; i++) b[44 + i] = (byte)(96 + i % 64);
            return b;
        }

        /// <summary>A synthetic 16-bit PCM mono RIFF/WAVE clip of <paramref name="samples"/> frames at 22.05 kHz.</summary>
        private static byte[] Wave(int samples, int seed)
        {
            var data = new byte[samples * 2];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(((i * 37 + seed) % 2000) - 1000);
                data[2 * i] = (byte)(value & 0xFF);
                data[2 * i + 1] = (byte)((value >> 8) & 0xFF);
            }
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + data.Length); writer.Write(Encoding.ASCII.GetBytes("WAVE"));
                writer.Write(Encoding.ASCII.GetBytes("fmt ")); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
                writer.Write(22050); writer.Write(44100); writer.Write((short)2); writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(data.Length); writer.Write(data);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static void WriteBytes(Fixture fixture, string relative, byte[] bytes)
        {
            fixture.Write(relative, "");
            File.WriteAllBytes(Path.Combine(fixture.Pack, relative.Replace('/', Path.DirectorySeparatorChar)), bytes);
        }

        /// <summary>Sets Sound (and Volume) on the Stand action's first pose and Sound on its second.</summary>
        private static XDocument SoundActions(string first, string volume, string second)
        {
            XDocument actions = BuildActions();
            XElement[] poses = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Descendants("Pose").ToArray();
            if (first != null) poses[0].SetAttributeValue("Sound", first);
            if (volume != null) poses[0].SetAttributeValue("Volume", volume);
            if (second != null) poses[1].SetAttributeValue("Sound", second);
            return actions;
        }

        // Pose Sound and Volume (grimoire/06 section 3, the WAV lane's rule): each Sound resolves as the source's
        // AnimationBuilder does (sound/, then sound/<set>/, then img/<set>/sound/), becomes one named WAV clip by its
        // canonical Sound text with its bytes unchanged, and each pose names it with its Volume in dB; 'wav' is declared.
        private static void SoundLowering()
        {
            using (var fixture = new Fixture())
            {
                byte[] tone = Wave(400, 1), shadow = Wave(300, 2), beep = Wave(200, 3);
                WriteBytes(fixture, "sound/tone.wav", tone);
                WriteBytes(fixture, "img/A/sound/tone.wav", shadow);
                WriteBytes(fixture, "img/A/sound/beep.wav", beep);
                fixture.Actions(SoundActions("/tone.wav", "-6.5", "beep.wav"));
                // A dot path the source joins under sound/<set>/ and resolves inside the pack: sound/A/../../x.wav is x.wav.
                WriteBytes(fixture, "up.wav", Wave(150, 6));
                XDocument withUp = SoundActions("/tone.wav", "-6.5", "beep.wav");
                withUp.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Descendants("Pose").ElementAt(2)
                    .SetAttributeValue("Sound", "../../up.wav");
                fixture.Actions(withUp);
                XDocument document = fixture.Convert();
                Validate(document, "sounded member");
                Require(Features(document).Contains("wav"), "a member with clips declared no 'wav'");
                XElement[] sounds = document.Root.Element(Ns + "sounds").Elements(Ns + "sound").ToArray();
                Require(sounds.Length == 3 && (string)sounds[0].Attribute("id") == "tone.wav" && (string)sounds[1].Attribute("id") == "beep.wav"
                    && (string)sounds[2].Attribute("id") == "../../up.wav"
                    && sounds.All(s => (string)s.Attribute("format") == "wav" && s.Element(Ns + "probability").Value == "0" && s.Element(Ns + "loop") == null),
                    "the clips are not one named WAV sound per canonical Sound identity");
                Require(Convert.FromBase64String(sounds[0].Element(Ns + "base64").Value).SequenceEqual(tone)
                    && Convert.FromBase64String(sounds[1].Element(Ns + "base64").Value).SequenceEqual(beep),
                    "a clip's bytes changed, or the source's resolution order (sound/ before img/<set>/sound/) was not kept");
                XElement[] poses = NamedNode(document, "Stand").Element(Ns + "act").Descendants(Ns + "pose").ToArray();
                Require((string)poses[0].Attribute("sound") == "tone.wav" && (string)poses[0].Attribute("volume") == "-6.5"
                    && (string)poses[1].Attribute("sound") == "beep.wav" && poses[1].Attribute("volume") == null
                    && (string)poses[2].Attribute("sound") == "../../up.wav" && poses[3].Attribute("sound") == null,
                    "a pose lost its clip or its Volume");
            }
            using (var fixture = new Fixture())
            {
                XDocument plain = fixture.Convert();
                Require(plain.Root.Element(Ns + "sounds") == null && !Features(plain).Contains("wav"),
                    "a member without clips wrote sounds or declared 'wav'");
            }
        }

        private static void SoundIdentity()
        {
            using (var fixture = new Fixture())
            {
                byte[] audio = Wave(200, 1);
                WriteBytes(fixture, "sound/tone.wav", audio);
                XDocument actions = SoundActions("/Tone.wav", "-6", "\\tone.wav");
                XElement[] source = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Descendants("Pose").ToArray();
                source[1].SetAttributeValue("Volume", 0);
                source[2].SetAttributeValue("Sound", "tone.wav");
                source[2].SetAttributeValue("Volume", "-6");
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                XElement[] assets = document.Root.Element(Ns + "sounds").Elements(Ns + "sound").ToArray();
                Require(assets.Length == 1 && (string)assets[0].Attribute("id") == "tone.wav",
                    "sound identity: separator and case aliases must share one embedded asset");
                Require(Convert.FromBase64String(assets[0].Element(Ns + "base64").Value).SequenceEqual(audio),
                    "sound identity: WITNESS canonicalization changed WAV bytes");
                XElement[] poses = NamedNode(document, "Stand").Element(Ns + "act").Descendants(Ns + "pose").ToArray();
                Require(poses.Take(3).All(p => (string)p.Attribute("sound") == "tone.wav")
                    && (string)poses[0].Attribute("volume") == "-6" && poses[1].Attribute("volume") == null
                    && (string)poses[2].Attribute("volume") == "-6",
                    "sound identity: WITNESS one asset must retain separate runtime volumes");
            }
            using (var fixture = new Fixture())
            {
                WriteBytes(fixture, "sound/tone.wav", Wave(200, 1));
                XDocument actions = SoundActions("/Tone.wav", null, null);
                actions.Root.Element("ActionList").Add(Embedded("HushAlias", "Mute", A("Sound", "/To")));
                actions.Root.Element("ActionList").Add(S("Action", A("Name", "HushByReference"), A("Type", "Sequence"),
                    S("ActionReference", A("Name", "HushAlias"), A("Sound", "/To"))));
                fixture.Actions(actions);
                XDocument behaviors = BuildBehaviors();
                behaviors.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "HushByBehavior"), A("Action", "HushAlias"),
                    A("Frequency", 0), A("Hidden", "true"), A("Sound", "/To")));
                fixture.Behaviors(behaviors);
                XDocument document = fixture.Convert();
                XElement[] poses = NamedNode(document, "Stand").Element(Ns + "act").Descendants(Ns + "pose").ToArray();
                string prefix = Bound(NamedNode(document, "HushAlias").Element(Ns + "act"), "param", "Sound");
                Require(prefix == "to" && ((string)poses[0].Attribute("sound")).StartsWith(prefix, StringComparison.Ordinal),
                    "sound identity: Mute must use the canonical ordinal clip prefix");
                Require(Bound(NamedNode(document, "HushByReference").Element(Ns + "act").Element(Ns + "children").Element(Ns + "child"), "bind", "Sound") == "to"
                    && Bound(RootBehavior(document, "HushByBehavior").Element(Ns + "behaviour"), "bind", "Sound") == "to",
                    "sound identity: Mute reference and behavior bindings must use the canonical prefix");
            }
            using (var fixture = new Fixture())
            {
                WriteBytes(fixture, "sound/dir/tone.wav", Wave(100, 1));
                WriteBytes(fixture, "sound/directory/tone.wav", Wave(100, 2));
                XDocument actions = SoundActions("DIR\\tone.wav", null, "directory/tone.wav");
                actions.Root.Element("ActionList").Add(Embedded("HushDirectory", "Mute", A("Sound", "DIR\\")));
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                string prefix = Bound(NamedNode(document, "HushDirectory").Element(Ns + "act"), "param", "Sound");
                string[] clips = NamedNode(document, "Stand").Descendants(Ns + "pose")
                    .Where(p => p.Attribute("sound") != null).Select(p => (string)p.Attribute("sound")).ToArray();
                Require(prefix == "dir/" && clips[0].StartsWith(prefix, StringComparison.Ordinal)
                    && !clips[1].StartsWith(prefix, StringComparison.Ordinal),
                    "sound identity: Mute directory prefix must keep its separator boundary");
            }
        }

        private static void SoundResolution()
        {
            using (var fixture = new Fixture())
            {
                byte[] middle = Wave(200, 1), shadow = Wave(210, 2), fallback = Wave(220, 3);
                WriteBytes(fixture, "sound/A/tier.wav", middle);
                WriteBytes(fixture, "img/A/sound/tier.wav", shadow);
                WriteBytes(fixture, "img/A/sound/fallback.wav", fallback);
                fixture.Actions(SoundActions("tier.wav", "-80", "fallback.wav"));
                XDocument document = fixture.Convert();
                XElement[] clips = document.Root.Element(Ns + "sounds").Elements(Ns + "sound").ToArray();
                Require(Convert.FromBase64String(clips.Single(s => (string)s.Attribute("id") == "tier.wav").Element(Ns + "base64").Value).SequenceEqual(middle),
                    "sound resolution: sound/set must precede img/set/sound");
                Require(Convert.FromBase64String(clips.Single(s => (string)s.Attribute("id") == "fallback.wav").Element(Ns + "base64").Value).SequenceEqual(fallback),
                    "sound resolution: WITNESS image-set fallback must still load");
                Require((string)NamedNode(document, "Stand").Descendants(Ns + "pose").First().Attribute("volume") == "-80",
                    "sound resolution: WITNESS exact minus-80 dB bound must be retained");
            }
            using (var fixture = new Fixture())
            {
                WriteBytes(fixture, "sound/tone.wav", Wave(100, 1));
                fixture.Actions(SoundActions("tone.wav", "-80.01", null));
                Refusal(fixture, "TICK_SOUND_VOLUME: Volume '-80.01'");
            }
            foreach (bool valid in new[] { false, true })
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    XElement pose = Pose("/p.png", 1);
                    pose.SetAttributeValue("Sound", "composite.wav");
                    actions.Root.Element("ActionList").Add(S("Action", A("Name", "CompositeClip"), A("Type", "Sequence"),
                        S("Animation", pose), S("ActionReference", A("Name", "Stand"))));
                    fixture.Actions(actions);
                    if (!valid) Refusal(fixture, "TICK_SOUND_MISSING: Sound 'composite.wav'");
                    else
                    {
                        WriteBytes(fixture, "sound/composite.wav", Wave(100, 2));
                        XDocument document = fixture.Convert();
                        Require(document.Root.Element(Ns + "sounds") == null,
                            "sound resolution: WITNESS composite-only loaded clip must not be emitted as played");
                    }
                }
        }

        private static void SoundMuteRefusal()
        {
            foreach (bool observed in new[] { false, true })
                using (var fixture = new Fixture())
                {
                    WriteBytes(fixture, "sound/tone.wav", Wave(100, 1));
                    XDocument actions = SoundActions("/tone.wav", null, null);
                    XElement mute = Embedded("HushAlias", "Mute", A("Sound", observed ? "/to" : "${'/TO'}"));
                    if (observed) mute.SetAttributeValue("Condition", "${Sound == '/to'}");
                    actions.Root.Element("ActionList").Add(mute);
                    fixture.Actions(actions);
                    Refusal(fixture, observed ? "TICK_SOUND_MUTE_OBSERVED" : "TICK_SOUND_MUTE_SCRIPTED");
                }
        }

        private static void SoundMuteNumericPrefix()
        {
            foreach (string prefix in new[] { "/01.wav", "/01/", "/01", "/ 01", "/1", "/0X1P1", "0x1p1", "1d" })
                using (var fixture = new Fixture())
                {
                    WriteBytes(fixture, "sound/01.wav", Wave(100, 1));
                    WriteBytes(fixture, "sound/10.wav", Wave(100, 2));
                    XDocument actions = SoundActions("/01.wav", null, "/10.wav");
                    actions.Root.Element("ActionList").Add(Embedded("HushNumeric", "Mute", A("Sound", prefix)));
                    fixture.Actions(actions);
                    if (prefix != "/01.wav" && prefix != "/01/")
                    {
                        Refusal(fixture, "TICK_SOUND_MUTE_NUMERIC: Mute Sound '" + prefix
                            + "' becomes '" + prefix.TrimStart('/').ToLowerInvariant() + "'");
                        Require(!Directory.Exists(fixture.Output), "numeric Mute refusal wrote output");
                    }
                    else
                    {
                        XDocument doc = fixture.Convert();
                        XElement act = NamedNode(doc, "HushNumeric").Element(Ns + "act");
                        Require(Bound(act, "param", "Sound") == prefix.Substring(1)
                            && doc.Root.Element(Ns + "sounds").Elements(Ns + "sound")
                                .Select(s => (string)s.Attribute("id")).SequenceEqual(new[] { "01.wav", "10.wav" }),
                            "numeric Mute control lost its text prefix or either clip");
                    }
                }
        }

        private static void SoundWavChunkOrder()
        {
            byte[] wave = Wave(2205, 1);
            byte[] early = new byte[2000];
            Encoding.ASCII.GetBytes("data").CopyTo(early, 0);
            foreach (string chunk in new[] { "JUNK", "data" })
                using (var fixture = new Fixture())
                {
                    byte[] clip;
                    using (var stream = new MemoryStream())
                    using (var writer = new BinaryWriter(stream))
                    {
                        writer.Write(wave, 0, 4);
                        writer.Write(wave.Length + early.Length);
                        writer.Write(wave, 8, 4);
                        writer.Write(Encoding.ASCII.GetBytes(chunk));
                        writer.Write(early.Length);
                        writer.Write(early);
                        writer.Write(wave, 12, wave.Length - 12);
                        writer.Flush();
                        clip = stream.ToArray();
                    }
                    DesktopAICompanion.WavFormat.WaveLayout layout;
                    string reason;
                    Require(DesktopAICompanion.WavFormat.TryParse(clip, out layout, out reason)
                        && layout.DataOffset == 2052 && layout.DataLength == 4410,
                        "WAV order fixture did not expose the post-fmt samples: " + reason);
                    WriteBytes(fixture, "sound/order.wav", clip);
                    fixture.Actions(SoundActions("/order.wav", null, null));
                    if (chunk == "data")
                    {
                        Refusal(fixture, "TICK_SOUND_WAV_CHUNK_ORDER: clip '/order.wav' has a data chunk before fmt");
                        Require(!Directory.Exists(fixture.Output), "WAV chunk order refusal wrote output");
                    }
                    else
                    {
                        XElement sound = fixture.Convert().Root.Element(Ns + "sounds").Element(Ns + "sound");
                        Require(Convert.FromBase64String(sound.Element(Ns + "base64").Value).SequenceEqual(clip),
                            "WAV chunk order control changed the admitted clip");
                    }
                }
        }

        private static void SoundMuteMatchSets()
        {
            // A Mute is ordinal over authored clip names. Case and leading separators can each distinguish names
            // that become one canonical asset; a single host prefix cannot preserve a partial alias match.
            foreach (string[] row in new[] {
                new[] { "Bgm.wav", "bgm_hit.wav", "Bgm" },
                new[] { "Bgm.wav", "bgm_hit.wav", "bgm" },
                new[] { "/tone.wav", "tone.wav", "/" },
                new[] { "/tone.wav", "tone.wav", "tone" },
                new[] { "Bgm.wav", "bgm.wav", "Bgm" } })
                foreach (int route in new[] { 0, 1, 2 })
                    using (var fixture = new Fixture())
                    {
                        WriteBytes(fixture, "sound/" + row[0].TrimStart('/'), Wave(100, 1));
                        WriteBytes(fixture, "sound/" + row[1], Wave(100, 2));
                        XDocument actions = SoundActions(row[0], null, row[1]);
                        XElement mute = Embedded("HushMatch", "Mute", route == 0 ? A("Sound", row[2]) : null);
                        actions.Root.Element("ActionList").AddFirst(mute);
                        if (route == 1)
                            actions.Root.Element("ActionList").Add(S("Action", A("Name", "HushReference"), A("Type", "Sequence"),
                                S("ActionReference", A("Name", "HushMatch"), A("Sound", row[2]))));
                        if (route == 2)
                        {
                            XDocument behaviors = BuildBehaviors();
                            behaviors.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "HushBehavior"), A("Action", "HushMatch"),
                                A("Frequency", 0), A("Hidden", "true"), A("Sound", row[2])));
                            fixture.Behaviors(behaviors);
                        }
                        fixture.Actions(actions);
                        Refusal(fixture, "TICK_SOUND_MUTE_MATCH: canonical clip ids change the source match set of Mute Sound '" + row[2] + "'");
                        Require(!Directory.Exists(fixture.Output), "sound mute match sets: refusal wrote output");
                    }
            using (var fixture = new Fixture())
            {
                WriteBytes(fixture, "sound/Bgm.wav", Wave(100, 1));
                XDocument actions = SoundActions("Bgm.wav", null, null);
                actions.Root.Element("ActionList").Add(Embedded("HushSafe", "Mute", A("Sound", "Bgm")));
                fixture.Actions(actions);
                Require(Bound(NamedNode(fixture.Convert(), "HushSafe").Element(Ns + "act"), "param", "Sound") == "bgm",
                    "sound mute match sets: WITNESS a source-exact normalized match must convert");
            }
        }

        private static void SoundScriptedMute()
        {
            using (var fixture = new Fixture())
            {
                WriteBytes(fixture, "sound/voice1.wav", Wave(100, 1));
                WriteBytes(fixture, "sound/voice2.wav", Wave(100, 2));
                XDocument actions = SoundActions("voice1.wav", null, "voice2.wav");
                actions.Root.Element("ActionList").AddFirst(Embedded("HushScript", "Mute", A("Sound", "${'voice'}")));
                actions.Root.Element("ActionList").Add(S("Action", A("Name", "HushScriptReference"), A("Type", "Sequence"),
                    S("ActionReference", A("Name", "HushScript"), A("Sound", "${'voice'}"))));
                // An unplayed composite alias does not create a runtime clip whose id a Mute could observe.
                XElement unplayed = Pose("/p.png", 1);
                unplayed.SetAttributeValue("Sound", "/VOICE1.wav");
                actions.Root.Element("ActionList").Elements("Action").Single(a => (string)a.Attribute("Name") == "Composite")
                    .AddFirst(S("Animation", unplayed));
                fixture.Actions(actions);
                XDocument behaviors = BuildBehaviors();
                behaviors.Root.Element("BehaviorList").Add(S("Behavior", A("Name", "HushScriptBehavior"), A("Action", "HushScript"),
                    A("Frequency", 0), A("Hidden", "true"), A("Sound", "${'voice'}")));
                fixture.Behaviors(behaviors);
                XDocument document = fixture.Convert();
                Validate(document, "scripted Mute canonical clips");
                XElement[] binds = document.Descendants().Where(e => (e.Name == Ns + "param" || e.Name == Ns + "bind")
                    && (string)e.Attribute("name") == "Sound").ToArray();
                Require(binds.Length == 3 && binds.All(e => (string)e.Attribute("value") == "'voice'" && (string)e.Attribute("cache") == "action"),
                    "sound scripted mute: unchanged clip ids must preserve computed params and bindings");
            }
        }

        // These expected kinds are independent source-constant examples. In particular, .NET Trim and the
        // compiled host kind give the wrong answer for Unicode padding, capital booleans and normalized strings.
        private static void SourceSoundConstantKinds()
        {
            string[] numbers = { "0", "01", "+1", "-1", "1.", ".5", "1e2", "-1E-2F", "1d", "0x1p1",
                "+0X1.FP-2D", "-.0", "NaN", "+NaN", "-Infinity", "Infinity", " 1 ", "\t1\r\n", "1e9999999" };
            string[] strings = { "", " ", "null", "TRUE", "False", " true", "false ", "/1", "/true", "/0X1P1",
                "\u00a01", "\u00851", "1\u2003", "\u30001", "\u0661", "nan", "infinity", "NaNf", "InfinityD",
                "0x1", "0x1p", "1e", "1_0", "1,0", ".", "+", "1 2" };
            foreach (string value in numbers)
                Require(TickPackEmitter.SourceSoundKind(value) == "number", "source-sound-constant-kinds: number misclassified: " + value);
            foreach (string value in strings)
                Require(TickPackEmitter.SourceSoundKind(value) == "string", "source-sound-constant-kinds: string misclassified: " + value);
            foreach (string value in new[] { "true", "false" })
                Require(TickPackEmitter.SourceSoundKind(value) == "boolean", "source-sound-constant-kinds: exact boolean misclassified: " + value);
            Require(TickPackEmitter.SourceSoundKind(((char)0x1c) + "1" + ((char)0x1f)) == "number",
                "source-sound-constant-kinds: Java trim excludes no character below U+0021");
        }

        private static JsonElement SoundRow(JsonElement[] rows, string kind, int id, int? childIndex = null)
        {
            return rows.Single(row => row.GetProperty("kind").GetString() == kind && row.GetProperty("nodeId").GetInt32() == id
                && (!childIndex.HasValue || row.GetProperty("childIndex").GetInt32() == childIndex.Value));
        }

        private static void RequireSoundRow(JsonElement row, string source, string emitted, string cache, string mode,
            string sourceValue = null, string sourceKind = null)
        {
            var expected = new HashSet<string>(new[] { "kind", "nodeId", "sourceRefKey", "emittedValue", "emittedCache", "mode" }, StringComparer.Ordinal);
            if (row.GetProperty("kind").GetString() == "child") expected.Add("childIndex");
            if (mode == "literal") { expected.Add("sourceValue"); expected.Add("sourceKind"); }
            Require(expected.SetEquals(row.EnumerateObject().Select(property => property.Name)),
                "sound-parameter-map: a row has missing or surplus properties");
            Require(row.GetProperty("sourceRefKey").GetString() == source
                && row.GetProperty("emittedValue").GetString() == emitted
                && row.GetProperty("emittedCache").GetString() == cache && row.GetProperty("mode").GetString() == mode,
                "sound-parameter-map: source, emitted text, explicit cache or mode differs at " + source);
            if (mode == "literal")
                Require(row.GetProperty("sourceValue").GetString() == sourceValue && row.GetProperty("sourceKind").GetString() == sourceKind,
                    "sound-parameter-map: source spelling or source constant kind differs at " + source);
        }

        private static void SoundParameterMapOrigins()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions(), behaviours = BuildBehaviors();
                actions.Root.Element("ActionList").Add(
                    Embedded("HushMap", "Mute", A("Sound", "/TO")),
                    S("Action", A("Name", "HushSequence"), A("Type", "Sequence"), A("Sound", "outer"),
                        S("ActionReference", A("Name", "HushMap"), A("Sound", "/to")),
                        S("Action", A("Name", "InlineHush"), A("Type", "Embedded"), A("Class", "com.group_finity.mascot.action.Mute"), A("Sound", "")),
                        S("ActionReference", A("Name", "HushMap"), A("Sound", "${'1'}")),
                        S("ActionReference", A("Name", "HushMap"), A("Sound", "#{'frame'}")),
                        S("ActionReference", A("Name", "HushMap"))),
                    S("Action", A("Name", "UnselectedSound"), A("Type", "Stay"), A("Sound", "same"), S("Animation", Pose("/p.png", 1))));
                behaviours.Root.Element("BehaviorList").Add(
                    S("Behavior", A("Name", "HushRoot"), A("Action", "HushMap"), A("Frequency", 0), A("Sound", "/TRUE"),
                        S("NextBehaviorList", S("BehaviorReference", A("Name", "HushRoot"), A("Action", "HushMap"), A("Frequency", 1), A("Sound", "/01/")))));
                fixture.Actions(actions); fixture.Behaviors(behaviours);
                XDocument document = fixture.Convert();
                Validate(document, "sound-parameter-map-origins");
                using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(fixture.MapPath)))
                {
                    JsonElement root = map.RootElement;
                    Require(root.GetProperty("schema").GetString() == "shimeji-parity-map/4", "sound-parameter-map: schema is not map/4");
                    JsonElement[] rows = root.GetProperty("soundParameters").EnumerateArray().ToArray();
                    Require(rows.Length == 9, "sound-parameter-map: every emitted Sound definition, including non-Mute and unselected, must have one row");
                    Func<string, int> id = name => (int)NamedNode(document, name).Attribute("id");
                    const string actionPath = "A|conf/actions.xml|/Mascot[1]/ActionList[1]/";
                    const string behaviourPath = "A|conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Behavior[5]";
                    RequireSoundRow(SoundRow(rows, "action", id("HushMap")), actionPath + "Action[6]", "to", "none", "literal", "/TO", "string");
                    RequireSoundRow(SoundRow(rows, "action", id("HushSequence")), actionPath + "Action[7]", "outer", "none", "literal", "outer", "string");
                    RequireSoundRow(SoundRow(rows, "action", id("InlineHush")), actionPath + "Action[7]/Action[1]", "", "none", "literal", "", "string");
                    RequireSoundRow(SoundRow(rows, "action", id("UnselectedSound")), actionPath + "Action[8]", "same", "none", "literal", "same", "string");
                    RequireSoundRow(SoundRow(rows, "child", id("HushSequence"), 0), actionPath + "Action[7]/ActionReference[1]", "to", "none", "literal", "/to", "string");
                    RequireSoundRow(SoundRow(rows, "child", id("HushSequence"), 2), actionPath + "Action[7]/ActionReference[2]", "'1'", "action", "evaluated");
                    RequireSoundRow(SoundRow(rows, "child", id("HushSequence"), 3), actionPath + "Action[7]/ActionReference[3]", "'frame'", "frame", "evaluated");
                    int rootId = (int)RootBehavior(document, "HushRoot").Attribute("id");
                    RequireSoundRow(SoundRow(rows, "behaviour", rootId), behaviourPath, "true", "none", "literal", "/TRUE", "string");
                    int nextId = (int)RootBehavior(document, "HushRoot").Element(Ns + "sequence").Element(Ns + "next");
                    RequireSoundRow(SoundRow(rows, "behaviour", nextId), behaviourPath + "/NextBehaviorList[1]/BehaviorReference[1]", "01/", "none", "literal", "/01/", "string");
                    Require(!rows.Any(row => row.GetProperty("kind").GetString() == "child" && row.GetProperty("nodeId").GetInt32() == id("HushSequence")
                        && (row.GetProperty("childIndex").GetInt32() == 1 || row.GetProperty("childIndex").GetInt32() == 4)),
                        "sound-parameter-map: inline action or absent binding acquired a child Sound row");
                }
            }
        }

        private static void SoundParameterMapKinds()
        {
            var cases = new[] {
                new { Value = "/TO", Emitted = "to", Kind = "string" },
                new { Value = "/1/", Emitted = "1/", Kind = "string" },
                new { Value = "/true", Emitted = "true", Kind = "string" },
                new { Value = "TRUE", Emitted = "true", Kind = "string" },
                new { Value = "False", Emitted = "false", Kind = "string" },
                new { Value = "/01/", Emitted = "01/", Kind = "string" },
                new { Value = "/0X1P1/", Emitted = "0x1p1/", Kind = "string" },
                new { Value = "\u2007clip1", Emitted = "\u2007clip1", Kind = "string" },
                new { Value = "", Emitted = "", Kind = "string" },
                new { Value = "/", Emitted = "", Kind = "string" },
                new { Value = "\\", Emitted = "", Kind = "string" },
                new { Value = "null", Emitted = "null", Kind = "string" },
                new { Value = " 1 ", Emitted = " 1 ", Kind = "number" },
                new { Value = "Infinity", Emitted = "infinity", Kind = "number" },
                new { Value = "-Infinity", Emitted = "-infinity", Kind = "number" },
                new { Value = "NaN", Emitted = "nan", Kind = "number" },
                new { Value = "0x1p1", Emitted = "0x1p1", Kind = "number" },
                new { Value = "1d", Emitted = "1d", Kind = "number" },
                new { Value = "true", Emitted = "true", Kind = "boolean" },
                new { Value = "false", Emitted = "false", Kind = "boolean" }
            };
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                for (int i = 0; i < cases.Length; i++)
                {
                    string name = "Kind" + i, value = cases[i].Value;
                    // Ordinary actions can carry these numeric Sound parameters. A Mute refuses them on older-host compatibility grounds.
                    XElement action = value == "0x1p1" || value == "1d" || value == " 1 "
                        ? S("Action", A("Name", name), A("Type", "Stay"), A("Sound", value), S("Animation", Pose("/p.png", 1)))
                        : Embedded(name, "Mute", A("Sound", value));
                    actions.Root.Element("ActionList").Add(action);
                }
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "sound-parameter-map-kinds");
                using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(fixture.MapPath)))
                {
                    JsonElement[] rows = map.RootElement.GetProperty("soundParameters").EnumerateArray().ToArray();
                    Require(rows.Length == cases.Length, "sound-parameter-map-kinds: a distinct literal definition was lost or combined");
                    for (int i = 0; i < cases.Length; i++)
                    {
                        int nodeId = (int)NamedNode(document, "Kind" + i).Attribute("id");
                        RequireSoundRow(SoundRow(rows, "action", nodeId),
                            "A|conf/actions.xml|/Mascot[1]/ActionList[1]/Action[" + (6 + i) + "]",
                            cases[i].Emitted, "none", "literal", cases[i].Value, cases[i].Kind);
                    }
                }
            }
        }

        private static void SoundAliasOrder()
        {
            foreach (bool trailingFirst in new[] { true, false })
                using (var fixture = new Fixture())
                {
                    byte[] audio = Wave(100, 1);
                    WriteBytes(fixture, "sound/a.wav", audio);
                    fixture.Actions(SoundActions(trailingFirst ? "a.wav/" : "a.wav", null, trailingFirst ? "a.wav" : "a.wav/"));
                    XDocument document = fixture.Convert();
                    XElement[] assets = document.Root.Element(Ns + "sounds").Elements(Ns + "sound").ToArray();
                    Require(assets.Length == 1 && (string)assets[0].Attribute("id") == "a.wav"
                        && Convert.FromBase64String(assets[0].Element(Ns + "base64").Value).SequenceEqual(audio),
                        "sound alias order: trailing-separator aliases must resolve in either order");
                }
        }

        private static void SoundSourceIdentity()
        {
            foreach (bool compositeOnly in new[] { false, true })
                using (var fixture = new Fixture())
                {
                    WriteBytes(fixture, "sound/tone.wav", Wave(100, 1));
                    XDocument actions = SoundActions(compositeOnly ? "tone.wav" : "Tone.wav", null, compositeOnly ? null : "tone.wav");
                    XElement compositePose = Pose("/p.png", 1);
                    compositePose.SetAttributeValue("Sound", "Tone.wav");
                    actions.Root.Element("ActionList").Elements("Action").Single(a => (string)a.Attribute("Name") == "Composite")
                        .AddFirst(S("Animation", compositePose));
                    fixture.Actions(actions);
                    // Independently reproduce the pre-deduplication manifest: exact resolved path spellings of
                    // played clips only, plus config and sprite inputs, sorted ordinally. No emitter helpers are used.
                    var paths = new SortedSet<string>(StringComparer.Ordinal) {
                        "conf/actions.xml", "conf/behaviors.xml", "img/A/p.png", "img/A/q.png", "sound/tone.wav" };
                    if (!compositeOnly) paths.Add("sound/Tone.wav");
                    var manifest = new StringBuilder();
                    foreach (string path in paths)
                        manifest.Append(IdentityHash(File.ReadAllBytes(Path.Combine(fixture.Pack, path.Replace('/', Path.DirectorySeparatorChar)))))
                            .Append("  ").Append(path).Append('\n');
                    string expected = "shimeji-" + IdentityHash(Encoding.UTF8.GetBytes("shimeji-source-pack/1\nA\n"
                        + IdentityHash(Encoding.UTF8.GetBytes(manifest.ToString())))).Substring(0, 24);
                    string actual = (string)fixture.Convert("A").Root.Element(Ns + "header").Element(Ns + "pack").Attribute("id");
                    Require(actual == expected, compositeOnly
                        ? "sound source identity: composite-only spelling must stay outside the old manifest"
                        : "sound source identity: all played case spellings must retain the old pack id");
                }
        }

        private static string IdentityHash(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private static void SpriteReadDiagnostics()
        {
            foreach (int ticks in new[] { 1, 0 })
                using (var fixture = new Fixture())
                {
                    fixture.Write("img/A/corrupt.png", "not a PNG");
                    XDocument actions = BuildActions();
                    XElement stand = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand");
                    stand.Element("Animation").AddFirst(Pose("/corrupt.png", ticks));
                    fixture.Actions(actions);
                    Refusal(fixture, "TICK_SPRITE_READ: could not read sprite '" + Path.Combine(fixture.Pack, "img", "A", "corrupt.png") + "'");
                    Require(!Directory.Exists(fixture.Output), "sprite diagnostics: refusal wrote output");
                }
            using (var fixture = new Fixture())
                Require(fixture.Convert().Root != null, "sprite diagnostics: WITNESS valid sprites must still convert");
        }

        // What the source cannot load refuses the member, by name: a Sound naming no file, MP3 bytes (whatever the
        // name), a WAVE the host's rule rejects (here one cut inside its fmt chunk, which the source cannot open either),
        // a Volume outside the gain range, a path out of the pack, an id over 64 characters, and a clip larger than the
        // host's per-clip limit.
        private static void SoundRefusal()
        {
            byte[] good = Wave(100, 4);
            byte[] mp3 = new byte[64];
            mp3[0] = 0x49; mp3[1] = 0x44; mp3[2] = 0x33;
            byte[] truncated = good.Take(30).ToArray();
            var cases = new[] {
                new { File = (string)null, Bytes = good, Sound = "/none.wav", Volume = (string)null, Expected = "TICK_SOUND_MISSING: Sound '/none.wav'" },
                new { File = "sound/fake.wav", Bytes = mp3, Sound = "/fake.wav", Volume = (string)null, Expected = "TICK_SOUND_MP3: clip '/fake.wav'" },
                new { File = "sound/cut.wav", Bytes = truncated, Sound = "/cut.wav", Volume = (string)null, Expected = "TICK_SOUND_WAV: clip '/cut.wav' is truncated: its 'fmt ' chunk runs past the end" },
                new { File = "sound/ok.wav", Bytes = good, Sound = "/ok.wav", Volume = "7", Expected = "TICK_SOUND_VOLUME: Volume '7'" },
                new { File = "sound/ok.wav", Bytes = good, Sound = "/ok.wav", Volume = "loud", Expected = "TICK_SOUND_VOLUME: Volume 'loud'" },
                // Review N6 (r4): Java's trim keeps a no-break space, so Float.parseFloat refuses the text.
                new { File = "sound/ok.wav", Bytes = good, Sound = "/ok.wav", Volume = "\u00A0-6", Expected = "TICK_SOUND_VOLUME: Volume '\u00A0-6' is not a number" },
                new { File = (string)null, Bytes = good, Sound = "../../../../ok.wav", Volume = (string)null, Expected = "TICK_SOUND_PATH: Sound '../../../../ok.wav' leaves the pack" },
                new { File = (string)null, Bytes = good, Sound = new string('s', 65), Volume = (string)null, Expected = "TICK_SOUND_ID_LIMIT" },
                // One byte over the host's per-clip limit for a declared-format clip, yet under 60 s (48 kHz 16-bit stereo,
                // its last frame part of one); SoundSourceSizes converts a clip of exactly the limit.
                new { File = "sound/big.wav", Bytes = RawWave(48000, 2, 16, DesktopAICompanion.CompanionXmlValidator.MaximumDeclaredAudioBytesPerSound - 43),
                    Sound = "/big.wav", Volume = (string)null, Expected = "TICK_SOUND_CLIP_LIMIT: the host refuses clip '/big.wav'" },
                // Three clips each inside the per-clip limit (2.75 MiB of 48 kHz 16-bit stereo, 15 s) and together past the
                // host's per-document total of 8 MiB, while the document stays inside its 12 MiB XML limit.
                new { File = "sound/a.wav", Bytes = RawWave(48000, 2, 16, 2883584), Sound = "/a.wav", Volume = (string)null,
                    Expected = "TICK_SOUND_DOCUMENT_LIMIT: the host refuses the member's 3 clips" },
                // Decision 70: 61 s of 8 kHz 8-bit mono is 488 kB, well inside the byte limits, and decodes past the
                // host's 60 s at its mixer format.
                new { File = "sound/long.wav", Bytes = RawWave(8000, 1, 8, 61 * 8000), Sound = "/long.wav", Volume = (string)null,
                    Expected = "TICK_SOUND_DECODE_LIMIT: clip '/long.wav' decodes to 61.0 s, past the 60 s the host decodes" },
            };
            foreach (var c in cases)
                using (var fixture = new Fixture())
                {
                    if (c.File != null) WriteBytes(fixture, c.File, c.Bytes);
                    XDocument actions = SoundActions(c.Sound, c.Volume, null);
                    if (c.File == "sound/a.wav")
                    {
                        // The total case: two more clips of the same size, each on its own pose of the same animation.
                        WriteBytes(fixture, "sound/b.wav", c.Bytes);
                        WriteBytes(fixture, "sound/c.wav", c.Bytes);
                        XElement[] poses = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Descendants("Pose").ToArray();
                        poses[1].SetAttributeValue("Sound", "/b.wav");
                        poses[2].SetAttributeValue("Sound", "/c.wav");
                    }
                    fixture.Actions(actions);
                    Refusal(fixture, c.Expected);
                    Require(!Directory.Exists(fixture.Output), "sound refusal left output: " + c.Expected);
                }
            // Review N6 (r4): a Sound naming a directory under sound/ is the one the source takes, and cannot load, even
            // with a file of that name under img/<set>/sound/; a Volume trimmed of tabs is read, as Java's trim strips them.
            using (var fixture = new Fixture())
            {
                fixture.Write("sound/d.wav/keep.txt", "");
                WriteBytes(fixture, "img/A/sound/d.wav", good);
                fixture.Actions(SoundActions("d.wav", null, null));
                Refusal(fixture, "TICK_SOUND_DIRECTORY: Sound 'd.wav' names a directory");
            }
            using (var fixture = new Fixture())
            {
                WriteBytes(fixture, "sound/ok.wav", good);
                fixture.Actions(SoundActions("/ok.wav", "\t-6 ", null));
                XDocument document = fixture.Convert();
                Require((string)NamedNode(document, "Stand").Element(Ns + "act").Descendants(Ns + "pose").First().Attribute("volume") == "-6",
                    "a Volume with the whitespace Java's trim strips was not read");
            }
            // Review item 10 (r4): the clip is named even when the host's validator would refuse the document first for
            // something else: here a variant of 513 poses, past the schema's 512, which the emitter does not count.
            using (var fixture = new Fixture())
            {
                WriteBytes(fixture, "sound/big.wav", RawWave(48000, 2, 16, DesktopAICompanion.CompanionXmlValidator.MaximumDeclaredAudioBytesPerSound + 64));
                XDocument actions = SoundActions("/big.wav", null, null);
                actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Element("Animation")
                    .Add(Enumerable.Range(0, 513).Select(i => Pose("/p.png", 1)));
                fixture.Actions(actions);
                Refusal(fixture, "TICK_SOUND_CLIP_LIMIT: the host refuses clip '/big.wav'");
            }
        }

        // pf/sound-limits: a clip the source opens converts, embedded with its bytes unchanged. A clip cut 10 bytes short of
        // what its header claims (the source plays the whole frames present, and so does the host's WAV rule), and a clip of
        // exactly the host's per-clip limit for a declared clip (the document's whole audio; 43.7 s of 48 kHz 16-bit stereo,
        // inside the 60 s decode cap). SoundRefusal holds the limit plus one byte.
        private static void SoundSourceSizes()
        {
            byte[] good = Wave(100, 4);
            int limit = DesktopAICompanion.CompanionXmlValidator.MaximumDeclaredAudioBytesPerSound;
            foreach (byte[] bytes in new[] { good.Take(good.Length - 10).ToArray(), RawWave(48000, 2, 16, limit - 44) })
                using (var fixture = new Fixture())
                {
                    WriteBytes(fixture, "sound/clip.wav", bytes);
                    fixture.Actions(SoundActions("/clip.wav", null, null));
                    XDocument document = fixture.Convert();
                    string[] embedded = document.Descendants(Ns + "sound").Select(s => (string)s.Element(Ns + "base64")).ToArray();
                    Require(embedded.Length == 1 && embedded[0] == Convert.ToBase64String(bytes),
                        "sound source sizes: a clip of " + bytes.Length + " bytes did not convert with its bytes unchanged (" + embedded.Length + " clips)");
                }
        }

        // A valid short WAV may be followed by megabytes of ancillary bytes. Refusal and recovery must decide what to
        // carry from metadata. The current-thread allocation ceiling is smaller than the one rejected source buffer.
        private static void SoundReadBudget()
        {
            const int MiB = 1024 * 1024;
            foreach (bool recovery in new[] { false, true })
                using (var fixture = new Fixture())
                {
                    byte[] good = Wave(100, 4);
                    WriteBytes(fixture, "sound/large.wav", good);
                    WriteBytes(fixture, "sound/keep.wav", good);
                    using (var file = File.OpenWrite(Path.Combine(fixture.Pack, "sound", "large.wav")))
                        file.SetLength(24L * MiB);
                    fixture.Actions(SoundActions("/large.wav", null, "/keep.wav"));
                    long start = GC.GetAllocatedBytesForCurrentThread();
                    if (recovery)
                    {
                        IReadOnlyList<string> warnings;
                        TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output, null, out warnings, true);
                        XElement sound = XDocument.Load(fixture.XmlPath).Descendants(Ns + "sound").Single();
                        Require((string)sound.Attribute("id") == "keep.wav" && (string)sound.Element(Ns + "base64") == Convert.ToBase64String(good)
                            && warnings.Any(w => w.Contains("/large.wav") && w.Contains("policy:sound-clip-dropped")),
                            "sound read budget: recovery lost its kept bytes or its drop reason");
                    }
                    else Refusal(fixture, "TICK_SOUND_CLIP_LIMIT: the host refuses clip '/large.wav'");
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                    Require(allocated < 12L * MiB, "sound read budget: " + (recovery ? "recovery" : "strict")
                        + " materialized the oversized source clip (" + allocated + " bytes allocated)");
                }
            using (var fixture = new Fixture())
            {
                foreach (string name in new[] { "a.wav", "b.wav" })
                {
                    string relative = "sound/" + name;
                    WriteBytes(fixture, relative, Wave(100, 4));
                    using (var file = File.OpenWrite(Path.Combine(fixture.Pack, relative)))
                        file.SetLength(5L * MiB);
                }
                fixture.Actions(SoundActions("/a.wav", null, "/b.wav"));
                long start = GC.GetAllocatedBytesForCurrentThread();
                Refusal(fixture, "TICK_SOUND_DOCUMENT_LIMIT: the host refuses the member's 2 clips");
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                Require(allocated < 8L * MiB, "sound read budget: strict import materialized clips beyond the document total ("
                    + allocated + " bytes allocated)");
            }
        }

        private static void SoundAdmittedSource()
        {
            using (var fixture = new Fixture())
            {
                byte[] original = Wave(100, 4);
                DesktopAICompanion.WavFormat.WaveLayout layout;
                string reason;
                Require(DesktopAICompanion.WavFormat.TryParse(original, out layout, out reason), "sound admission: " + reason);
                string path = Path.Combine(fixture.Pack, "sound", "change.wav");
                WriteBytes(fixture, "sound/change.wav", original);
                Require(TickPackEmitter.EncodeAdmittedWave(path, "change.wav", original.Length, layout) == Convert.ToBase64String(original),
                    "sound admission: unchanged bytes did not survive");
                foreach (string kind in new[] { "size", "audio format" })
                {
                    byte[] changed = kind == "size" ? original.Concat(new byte[2]).ToArray() : RawWave(48000, 2, 16, original.Length - 44);
                    File.WriteAllBytes(path, changed);
                    string refusal = "accepted";
                    try { TickPackEmitter.EncodeAdmittedWave(path, "change.wav", original.Length, layout); }
                    catch (InvalidDataException e) { refusal = e.Message; }
                    Require(refusal.StartsWith("TICK_SOUND_CHANGED: clip 'change.wav' changed " + kind, StringComparison.Ordinal),
                        "sound admission: changed " + kind + " escaped its own refusal: " + refusal);
                }
            }
        }

        // pf/sound-limits: under recovery (the decision-64 choice) a played clip the host cannot carry is dropped instead of
        // refusing the member: one that decodes past 60 s, one past the per-clip limit, and, while the member's clips pass the
        // document total, the largest left. Each drop is one named warning and one Dropped residue item in the pack API
        // (policy:sound-clip-dropped); every pose that named the clip keeps its ticks and has no sound or volume; the clips
        // kept are untouched. The same fixture without recovery refuses by its code, and what recovery emits is inside every
        // host limit (bytes per clip, the document total, the decode cap).
        private static void SoundRecovery()
        {
            const int Mi = 1024 * 1024;
            int perClip = DesktopAICompanion.CompanionXmlValidator.MaximumDeclaredAudioBytesPerSound;
            int total = DesktopAICompanion.CompanionXmlValidator.MaximumAudioBytesTotal;
            byte[] keep = Wave(100, 4);
            var cases = new[]
            {
                new { Name = "decode", Files = new[] { "long.wav", "keep.wav" }, Bytes = new[] { RawWave(8000, 1, 8, 61 * 8000), keep },
                    Dropped = "long.wav", Refusal = "TICK_SOUND_DECODE_LIMIT: clip '/long.wav' decodes to 61.0 s",
                    Why = "the clip decodes to 61.0 s, past the 60 s the host decodes" },
                new { Name = "per-clip", Files = new[] { "big.wav", "keep.wav" }, Bytes = new[] { RawWave(48000, 2, 16, perClip - 43), keep },
                    Dropped = "big.wav", Refusal = "TICK_SOUND_CLIP_LIMIT: the host refuses clip '/big.wav'",
                    Why = "the clip is " + (perClip + 1) + " bytes, past the host's per-clip limit of " + perClip + " bytes" },
                // 3, 4 and 2 MiB, 9 MiB together: the largest, the middle one, goes and 5 MiB stay.
                new { Name = "total", Files = new[] { "a.wav", "b.wav", "c.wav" },
                    Bytes = new[] { RawWave(48000, 2, 16, 3 * Mi - 44), RawWave(48000, 2, 16, 4 * Mi - 44), RawWave(48000, 2, 16, 2 * Mi - 44) },
                    Dropped = "b.wav", Refusal = "TICK_SOUND_DOCUMENT_LIMIT: the host refuses the member's 3 clips (" + 9 * Mi + " bytes)",
                    Why = "the member's played clips total " + 9 * Mi + " bytes, past the " + total
                        + " bytes of audio one document may hold, and this clip (" + 4 * Mi + " bytes) was the largest left" },
            };
            foreach (var c in cases)
            {
                Func<Fixture> build = delegate
                {
                    var fixture = new Fixture();
                    XDocument actions = SoundActions(null, null, null);
                    XElement[] poses = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand").Descendants("Pose").ToArray();
                    for (int i = 0; i < c.Files.Length; i++)
                    {
                        WriteBytes(fixture, "sound/" + c.Files[i], c.Bytes[i]);
                        poses[i].SetAttributeValue("Sound", "/" + c.Files[i]);
                        poses[i].SetAttributeValue("Volume", "-3");
                    }
                    fixture.Actions(actions);
                    return fixture;
                };
                using (Fixture strict = build()) Refusal(strict, c.Refusal);
                using (Fixture fixture = build())
                {
                    IReadOnlyList<string> warnings;
                    TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output, null, out warnings, true);
                    XDocument document = XDocument.Load(fixture.XmlPath);
                    string expected = "Image set 'A': Sound '/" + c.Dropped + "': " + c.Why + ", so it was dropped; the source plays it,"
                        + " and every pose that names it keeps its timing here and plays no sound (policy:sound-clip-dropped)";
                    Require(warnings.Count(w => w.Contains("policy:sound-clip-dropped")) == 1 && warnings.Contains(expected),
                        "sound recovery (" + c.Name + "): the drop is not one named warning: " + string.Join(" | ", warnings));
                    string[] kept = c.Files.Where(f => f != c.Dropped).ToArray();
                    XElement[] sounds = document.Descendants(Ns + "sound").ToArray();
                    Require(sounds.Select(e => (string)e.Attribute("id")).SequenceEqual(kept),
                        "sound recovery (" + c.Name + "): the clips emitted are " + string.Join(",", sounds.Select(e => (string)e.Attribute("id"))));
                    for (int i = 0; i < c.Files.Length; i++)
                        if (c.Files[i] != c.Dropped)
                            Require(System.Convert.ToBase64String(c.Bytes[i]) == (string)sounds.Single(e => (string)e.Attribute("id") == c.Files[i]).Element(Ns + "base64"),
                                "sound recovery (" + c.Name + "): a kept clip's bytes changed");
                    XElement[] emittedPoses = NamedNode(document, "Stand").Element(Ns + "act").Descendants(Ns + "pose").ToArray();
                    XElement[] named = emittedPoses.Take(c.Files.Length).ToArray();
                    for (int i = 0; i < c.Files.Length; i++)
                    {
                        bool dropped = c.Files[i] == c.Dropped;
                        Require(dropped ? named[i].Attribute("sound") == null && named[i].Attribute("volume") == null
                                : (string)named[i].Attribute("sound") == c.Files[i] && (string)named[i].Attribute("volume") == "-3",
                            "sound recovery (" + c.Name + "): pose " + i + " is " + named[i]);
                    }
                    // Hard limits: every clip emitted is inside each host limit.
                    long sum = 0;
                    foreach (XElement sound in sounds)
                    {
                        byte[] bytes = System.Convert.FromBase64String((string)sound.Element(Ns + "base64"));
                        DesktopAICompanion.WavFormat.WaveLayout layout;
                        string why;
                        Require(DesktopAICompanion.WavFormat.TryParse(bytes, out layout, out why), "sound recovery: an emitted clip does not parse: " + why);
                        long frames = layout.DataLength / layout.BlockAlign;
                        long decoded = (long)Math.Ceiling(frames * (double)TickPackEmitter.MixerSampleRate / layout.SampleRate) * TickPackEmitter.MixerChannels;
                        Require(bytes.Length <= perClip && decoded <= TickPackEmitter.MaximumClipDecodedSamples,
                            "sound recovery (" + c.Name + "): an emitted clip passes a host limit (" + bytes.Length + " bytes, " + decoded + " samples)");
                        sum += bytes.Length;
                    }
                    Require(sum <= total, "sound recovery (" + c.Name + "): the emitted clips total " + sum + " bytes");
                }
                // Review of 52fe1fab: the source identity is the source's whatever recovery drops. Every played clip's file
                // is in its manifest, the dropped one included, though recovery keeps no bytes of it and the identity hashes
                // files by path; reproduced here independently, as SoundSourceIdentity does, with no emitter helper.
                using (Fixture fixture = build())
                {
                    var paths = new SortedSet<string>(StringComparer.Ordinal) { "conf/actions.xml", "conf/behaviors.xml", "img/A/p.png", "img/A/q.png" };
                    foreach (string file in c.Files) paths.Add("sound/" + file);
                    var manifest = new StringBuilder();
                    foreach (string path in paths)
                        manifest.Append(IdentityHash(File.ReadAllBytes(Path.Combine(fixture.Pack, path.Replace('/', Path.DirectorySeparatorChar)))))
                            .Append("  ").Append(path).Append('\n');
                    string expected = "shimeji-" + IdentityHash(Encoding.UTF8.GetBytes("shimeji-source-pack/1\nA\n"
                        + IdentityHash(Encoding.UTF8.GetBytes(manifest.ToString())))).Substring(0, 24);
                    IReadOnlyList<string> ignored;
                    TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output, "A", out ignored, true);
                    string actual = (string)XDocument.Load(fixture.XmlPath).Root.Element(Ns + "header").Element(Ns + "pack").Attribute("id");
                    Require(actual == expected, "sound recovery (" + c.Name + "): the pack id is not the source's: " + actual + " against " + expected);
                }
                // The pack API (Studio's path) files the drop under the member's Dropped residue, which the import-loss
                // summary renders under "Dropped entirely", and as one pack warning.
                using (Fixture fixture = build())
                {
                    string error;
                    PackConversionResult result = PackConverter.Convert(fixture.Pack,
                        new PackConversionOptions { MainMember = "A", RecoverMissingNext = true }, out error);
                    PackMemberConversionResult member = result == null ? null : result.Members.SingleOrDefault(m => m.SourceKey == "A");
                    string residue = member == null ? "" : member.Residue.ToText("A");
                    Require(result != null && result.Accepted && member != null
                        && member.Residue.Dropped.Count(i => i.Detail.Contains("policy:sound-clip-dropped")) == 1
                        && residue.Contains("Dropped entirely (1):" + Environment.NewLine + "  - Sound '/" + c.Dropped + "': " + c.Why)
                        && result.Warnings.Count(w => w.StartsWith("Image set 'A': Sound '/" + c.Dropped + "': ", StringComparison.Ordinal)) == 1,
                        "sound recovery (" + c.Name + "): the pack API does not report the drop: " + (result == null ? error : result.Error + " | " + residue));
                }
            }
        }

        // H3: a configuration file spelt otherwise on disk ("Actions.xml", "CONF") is named as the pack spells it in the
        // parity map's references, which are the source's refKeys; two entries that differ only in case refuse by name.
        private static void ConfigurationSpelling()
        {
            using (var fixture = new Fixture())
            {
                string conf = Path.Combine(fixture.Pack, "conf");
                File.Move(Path.Combine(conf, "actions.xml"), Path.Combine(conf, "Actions.xml"));
                fixture.Convert();
                using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(fixture.MapPath)))
                {
                    string[] actionRefs = map.RootElement.GetProperty("actions").EnumerateObject().Select(p => p.Value.GetString()).ToArray();
                    Require(actionRefs.Length > 0 && actionRefs.All(r => r.StartsWith("A|conf/Actions.xml|", StringComparison.Ordinal)),
                        "a configuration file is named by the probe's spelling, not the pack's: " + actionRefs.FirstOrDefault());
                }
                File.Move(Path.Combine(conf, "Actions.xml"), Path.Combine(conf, "actions.xml"));
            }
            Require(ShimejiParser.SpelledEntry(new[] { "Img", "Conf" }, "conf") == "Conf"
                && ShimejiParser.SpelledEntry(new[] { "img" }, "conf") == "conf", "an entry is not matched ignoring case, or a missing one not left as given");
            bool refused = false;
            try { ShimejiParser.SpelledEntry(new[] { "actions.xml", "Actions.xml" }, "actions.xml"); }
            catch (InvalidDataException error) { refused = error.Message.StartsWith("SOURCE_PATH_AMBIGUOUS: 'actions.xml'", StringComparison.Ordinal); }
            Require(refused, "two entries differing only in case were not refused by name");
        }

        private static void InformationLowering()
        {
            string plain;
            using (var fixture = new Fixture())
                plain = fixture.Convert().ToString();
            using (var fixture = new Fixture())
            {
                fixture.Write("conf/info.xml", new XDocument(S("Mascot", A("version", "1"), S("Information", S("Name", "Synthetic"),
                    S("PreviewImage", "p.png"), S("Artist", A("Name", "someone"), A("URL", "https://example.invalid/")),
                    S("SplashImages", S("SplashImage", "q.png"))))).ToString());
                XDocument document = fixture.Convert();
                Validate(document, "member with an information document");
                Require(document.ToString() == plain, "information metadata changed the emitted member");
            }
            foreach (string list in new[] { "Constant", "ActionList", "BehaviorList" })
                using (var fixture = new Fixture())
                {
                    fixture.Write("conf/info.xml", new XDocument(S("Mascot", S("Information", S("Name", "Synthetic")), S(list))).ToString());
                    Refusal(fixture, "TICK_INFORMATION_CONFIGURATION");
                    Require(!Directory.Exists(fixture.Output), "information configuration refusal left output: " + list);
                }
        }

        private static void OwnSetBindingReset()
        {
            using (var fixture = new Fixture())
            {
                fixture.Member("B");
                XDocument source = BuildActions();
                XElement composite = source.Descendants("Action").First();
                composite.RemoveNodes();
                composite.Add(S("ActionReference", A("Name", "Born"), A("BornMascot", "A")));
                source.Descendants("Action").Single(e => (string)e.Attribute("Name") == "Born").SetAttributeValue("BornMascot", "B");
                fixture.Actions(source);
                XDocument document = fixture.Convert("A");
                Require(Bound(NamedNode(document, "Born").Element(Ns + "act"), "param", "BornMascot") == "B",
                    "foreign default member was lost");
                XElement child = NamedNode(document, "Composite").Element(Ns + "act").Element(Ns + "children").Element(Ns + "child");
                Require(child.Elements(Ns + "bind").Count(p => p.Attribute("name").Value == "BornMascot") == 1,
                    "own-set binding reset to a foreign default was dropped");
                Require(Bound(child, "bind", "BornMascot") == "A", "own-set binding reset to a foreign default was dropped");
            }
        }

        private static void CompositeCycleRefusal()
        {
            using (var fixture = new Fixture())
            {
                XDocument source = BuildActions();
                source.Descendants("Action").First().Add(S("ActionReference", A("Name", "Composite")));
                fixture.Actions(source);
                string error = Refusal(fixture, "TICK_COMPOSITE_CYCLE");
                Require(error.Contains("actions.xml") && error.Contains("/Mascot[1]/ActionList[1]/Action["),
                    "composite cycle refusal lost its source locator");
                Require(!Directory.Exists(fixture.Output), "composite cycle refusal wrote output");
            }
        }

        private static void ConfigureGraph(Fixture fixture, IEnumerable<XElement> actions, string entry)
        {
            fixture.Actions(new XDocument(S("Mascot", S("ActionList", actions))));
            fixture.Behaviors(new XDocument(S("Mascot", S("BehaviorList",
                S("Behavior", A("Name", "Main"), A("Action", entry), A("Frequency", 1))))));
        }

        private static IEnumerable<XElement> DepthGraph(int depth, bool leafFirst)
        {
            var actions = new List<XElement>();
            for (int i = 0; i < depth - 1; i++)
                actions.Add(S("Action", A("Name", "Depth" + i), A("Type", "Sequence"),
                    S("ActionReference", A("Name", i == depth - 2 ? "Stand" : "Depth" + (i + 1)))));
            actions.Add(S("Action", A("Name", "Stand"), A("Type", "Stay"), S("Animation", Pose("/p.png", 1))));
            if (leafFirst) actions.Reverse();
            return actions;
        }

        private static void CompositeDepthRefusal()
        {
            foreach (bool leafFirst in new[] { false, true })
            {
                using (var positive = new Fixture())
                {
                    ConfigureGraph(positive, DepthGraph(32, leafFirst), "Depth0");
                    Require(positive.Convert().Root != null, "32-deep activation boundary was refused");
                }
                using (var invalid = new Fixture())
                {
                    ConfigureGraph(invalid, DepthGraph(33, leafFirst), "Depth0");
                    string error = Refusal(invalid, "TICK_COMPOSITE_DEPTH");
                    Require(error.Contains("actions.xml"), "composite depth refusal lost its source locator");
                    Require(!Directory.Exists(invalid.Output), "composite depth refusal wrote output");
                }
            }
        }

        private static IEnumerable<XElement> SizeGraph(bool tooLarge)
        {
            XElement root = S("Action", A("Name", "Wide"), A("Type", "Sequence"),
                S("ActionReference", A("Name", "Double10")), S("ActionReference", A("Name", "Double10")),
                S("ActionReference", A("Name", "Stand")));
            if (tooLarge) root.Add(S("ActionReference", A("Name", "Stand")));
            var actions = new List<XElement> { root };
            for (int i = 10; i >= 1; i--)
            {
                string child = i == 1 ? "Stand" : "Double" + (i - 1);
                actions.Add(S("Action", A("Name", "Double" + i), A("Type", "Sequence"),
                    S("ActionReference", A("Name", child)), S("ActionReference", A("Name", child))));
            }
            actions.Add(S("Action", A("Name", "Stand"), A("Type", "Stay"), S("Animation", Pose("/p.png", 1))));
            return actions;
        }

        private static void CompositeSizeRefusal()
        {
            using (var positive = new Fixture())
            {
                ConfigureGraph(positive, SizeGraph(false), "Wide");
                Require(positive.Convert().Root != null, "4096-action activation boundary was refused");
            }
            using (var invalid = new Fixture())
            {
                ConfigureGraph(invalid, SizeGraph(true), "Wide");
                string error = Refusal(invalid, "TICK_COMPOSITE_SIZE");
                Require(error.Contains("actions.xml"), "composite size refusal lost its source locator");
                Require(!Directory.Exists(invalid.Output), "composite size refusal wrote output");
            }
        }

        /// <summary>N-audit-1106-152: the compositor's second read of a sprite is held to the size the first read measured.
        /// A 5 x 5 bitmap where 4 x 4 was measured went into its 4 x 4 cell through raw Marshal.Copy, past the cell (the
        /// sheet here is 8 x 8, so even the unguarded copy stays inside its buffer); it is refused by name instead. WITNESS: the measured size copies, pixel for pixel.</summary>
        private static void SpriteChangedRefusal()
        {
            using (var sheet = new Bitmap(8, 8, PixelFormat.Format32bppArgb))
            using (var same = new Bitmap(4, 4, PixelFormat.Format32bppArgb))
            using (var grown = new Bitmap(5, 5, PixelFormat.Format32bppArgb))
            {
                same.SetPixel(3, 3, Color.FromArgb(255, 10, 20, 30));
                BitmapData destination = sheet.LockBits(new Rectangle(0, 0, 8, 8), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                string refusal = null;
                try
                {
                    try { TickPackEmitter.CopyPixels(grown, destination, 0, 0, 4, 4); }
                    catch (InvalidDataException changed) { refusal = changed.Message; }
                    TickPackEmitter.CopyPixels(same, destination, 0, 0, 4, 4);
                }
                finally { sheet.UnlockBits(destination); }
                Require(refusal != null && refusal.Contains("TICK_SPRITE_CHANGED"),
                    "a sprite that grew between the measuring read and the compositing read was copied at its new size");
                Require(sheet.GetPixel(3, 3).ToArgb() == Color.FromArgb(255, 10, 20, 30).ToArgb(),
                    "WITNESS: a sprite at its measured size did not copy into its cell");
            }
        }

        /// <summary>A tick member's cell is its largest image at the source's own size up to the host's TICK cap (768, past
        /// the classic 256), graded by the host validator as a tick companion; one pixel past the cap is refused by name.</summary>
        private static void TickCellCap()
        {
            using (var wide = new Fixture())
            {
                SavePng(Path.Combine(wide.Pack, "img", "A", "q.png"), true, 650, height: 320);
                XDocument document = wide.Convert();
                XElement image = document.Root.Element(Ns + "image");
                int tilesX = int.Parse(image.Element(Ns + "tilesx").Value), tilesY = int.Parse(image.Element(Ns + "tilesy").Value);
                using (var bytes = new MemoryStream(Convert.FromBase64String(image.Element(Ns + "png").Value)))
                using (var sheet = new Bitmap(bytes))
                    Require(sheet.Width / tilesX == 650 && sheet.Height / tilesY == 320,
                        "tick cell cap: a 650 x 320 image was not kept at its own size (cell " + sheet.Width / tilesX + "x" + sheet.Height / tilesY + ")");
            }
            using (var over = new Fixture())
            {
                SavePng(Path.Combine(over.Pack, "img", "A", "q.png"), true, SpriteSheetBuilder.MaxTickCell + 1);
                Refusal(over, "Tick sheet requires cells outside 1.." + SpriteSheetBuilder.MaxTickCell + ";");
                Require(!Directory.Exists(over.Output), "tick cell cap: the refused member wrote output");
            }
        }

        private static void HiddenPackMembers()
        {
            foreach (string name in new[] { ".Ball", "unused", "UNUSED", "UnusedSide", "Visible" })
            {
                using (var fixture = new Fixture())
                {
                    fixture.Member(name);
                    if (TickPackEmitter.HiddenInSourceChooser(name))
                    {
                        string error = null;
                        try { TickPackEmitter.ConvertPack(fixture.Pack, fixture.Output, name); }
                        catch (InvalidDataException failure) { error = failure.Message; }
                        Require(error != null && error.StartsWith("TICK_PACK_MAIN_HIDDEN", StringComparison.Ordinal)
                            && !Directory.Exists(fixture.Output), "hidden main: chooser-hidden main must refuse before output: " + name);
                    }
                    fixture.Convert("A");
                    XElement pack = XDocument.Load(Path.Combine(fixture.Output, name, "animations.xml")).Root
                        .Element(Ns + "header").Element(Ns + "pack");
                    bool hidden = name == ".Ball" || name == "unused" || name == "UNUSED";
                    Require((string)pack.Attribute("hidden") == (hidden ? "true" : "false"),
                        "source chooser visibility was lost for member " + name);
                    Require((string)pack.Attribute("role") == (hidden ? "helper" : "form"),
                        "source chooser helper/form role was lost for member " + name);
                }
            }
        }

        private static void ExplicitPackMetadata()
        {
            using (var fixture = new Fixture())
            {
                ConfigureGraph(fixture, new[] { S("Action", A("Name", "Stand"), A("Type", "Stay"), S("Animation", Pose("/p.png", 1))) }, "Stand");
                XDocument document = fixture.Convert("A");
                XElement header = document.Root.Element(Ns + "header"), pack = header.Element(Ns + "pack");
                Require(pack != null && (string)pack.Attribute("member") == "A" && (string)pack.Attribute("role") == "main"
                    && header.Element(Ns + "features").Value.Split(' ').Contains("packs"),
                    "explicit main request lost its pack metadata");
            }
            using (var fixture = new Fixture())
            {
                fixture.Member(".Ball");
                ConfigureGraph(fixture, new[] { S("Action", A("Name", "Stand"), A("Type", "Stay"), S("Animation", Pose("/p.png", 1))) }, "Stand");
                Refusal(fixture, "TICK_PACK_MAIN_REQUIRED");
                Require(!Directory.Exists(fixture.Output), "hidden member without a main wrote output");
                fixture.Convert("A");
                XElement helper = XDocument.Load(Path.Combine(fixture.Output, ".Ball", "animations.xml")).Root
                    .Element(Ns + "header").Element(Ns + "pack");
                Require(helper != null && (string)helper.Attribute("hidden") == "true" && (string)helper.Attribute("role") == "helper",
                    "hidden member without cross references lost its chooser visibility metadata");
            }
        }

        /// <summary>A synthetic Japanese-vocabulary pose (ポーズ): image, anchor, velocity, duration.</summary>
        private static XElement JaPose(string image, int duration)
        {
            return S("ポーズ", A("画像", image), A("基準座標", "2,3"), A("移動速度", "0,0"), A("長さ", duration));
        }

        // N-shimeji-1106-13: emitted pose/variant positions are not their source positions after zero-length omissions.
        // These fixtures exercise the written map, including image-less poses and interleaved hotspots, without a host.
        private static void SourcePoseMap()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement walk = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk");
                walk.Element("Animation").ReplaceNodes(Pose("/p.png", 0),
                    S("Hotspot", A("Shape", "Rectangle"), A("Origin", "0,0"), A("Size", "1,1")),
                    Pose("/q.png", 2), Pose("/p.png", 0), Pose(null, 3));
                actions.Root.Element("ActionList").Add(
                    S("Action", A("Name", "Rest"), A("Type", "Stay"),
                        S("Animation", Pose("/p.png", 1)),
                        S("Animation", Pose("/q.png", 0)),
                        S("Animation", Pose("/p.png", 0), Pose("/q.png", 2))),
                    S("Action", A("Name", "Wave"), A("Type", "Animate"), S("Animation", Pose("/p.png", 0))));
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Validate(document, "source-pose-map");
                using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(fixture.MapPath)))
                {
                    Require(map.RootElement.GetProperty("schema").GetString() == "shimeji-parity-map/4"
                        && map.RootElement.GetProperty("soundParameters").GetArrayLength() == 0
                        && map.RootElement.GetProperty("scriptDrawSites").GetArrayLength() == 0,
                        "source-pose-map: map schema 4 requires empty Sound and script draw tables when no definition has one");
                    JsonElement poses = map.RootElement.GetProperty("poses");
                    string walkId = (string)NamedNode(document, "Walk").Attribute("id");
                    JsonElement first = poses.GetProperty(walkId + ":0:0"), second = poses.GetProperty(walkId + ":0:1");
                    Require(first.GetProperty("index").GetInt32() == 1 && second.GetProperty("index").GetInt32() == 3,
                        "source-pose-map: omitted poses keep their source ordinals and hotspots consume none");
                    Require(first.GetProperty("refKey").GetString() == "A|conf/actions.xml|/Mascot[1]/ActionList[1]/Action[3]/Animation[1]/Pose[2]"
                        && second.GetProperty("refKey").GetString() == "A|conf/actions.xml|/Mascot[1]/ActionList[1]/Action[3]/Animation[1]/Pose[4]",
                        "source-pose-map: each live pose retains its exact source Pose refKey");
                    XElement[] live = NamedNode(document, "Walk").Descendants(Ns + "pose").ToArray();
                    Require(live.Length == 2 && (string)live[1].Attribute("frame") == "-1",
                        "source-pose-map: the image-less pose witness is not present in the emitted variant");
                    string restId = (string)NamedNode(document, "Rest").Attribute("id");
                    Require(poses.GetProperty(restId + ":0:0").GetProperty("index").GetInt32() == 0,
                        "source-pose-map: a pose with no omitted predecessor keeps source index zero");
                    JsonElement shifted;
                    Require(poses.TryGetProperty(restId + ":1:0", out shifted),
                        "source-pose-map: omitted animations retain final emitted variant positions");
                    Require(shifted.GetProperty("index").GetInt32() == 1
                        && shifted.GetProperty("refKey").GetString() == "A|conf/actions.xml|/Mascot[1]/ActionList[1]/Action[6]/Animation[3]/Pose[2]",
                        "source-pose-map: final variant indexes follow omitted animations while origins stay source-relative");
                    string waveId = (string)NamedNode(document, "Wave").Attribute("id");
                    Require(!poses.EnumerateObject().Any(p => p.Name.StartsWith(waveId + ":", StringComparison.Ordinal)),
                        "source-pose-map: a permanently false synthetic pose claims no source evidence");
                    int sourceBacked = document.Descendants(Ns + "act").SelectMany(a => a.Elements(Ns + "variants"))
                        .SelectMany(v => v.Elements(Ns + "variant")).SelectMany(v => v.Elements(Ns + "pose")).Count() - 1;
                    Require(poses.EnumerateObject().Count() == sourceBacked,
                        "source-pose-map: every emitted source pose has exactly one final-position entry");
                }
            }
        }

        /// <summary>One scriptDrawSites row as one line: slot, [emitted value], cache, then each call as {ordinal offset
        /// refKey attribute sourceOrdinal}, with the numbers as their raw JSON tokens.</summary>
        private static string DrawRow(JsonElement row)
        {
            var b = new StringBuilder(row.GetProperty("slot").GetString() + " [" + row.GetProperty("emittedValue").GetString() + "] "
                + row.GetProperty("emittedCache").GetString());
            foreach (JsonElement call in row.GetProperty("calls").EnumerateArray())
                b.Append(" {").Append(call.GetProperty("ordinal").GetRawText()).Append(' ').Append(call.GetProperty("emittedOffset").GetRawText())
                    .Append(' ').Append(call.GetProperty("sourceRefKey").GetString()).Append(' ').Append(call.GetProperty("sourceAttribute").GetString())
                    .Append(' ').Append(call.GetProperty("sourceOrdinal").GetRawText()).Append('}');
            return b.ToString();
        }

        /// <summary>A declared row in <see cref="DrawRow"/>'s form. Each origin is "refKey attribute sourceOrdinal"; the k-th
        /// call's offset is where the k-th "Math." starts in <paramref name="value"/>, found by plain search (no fixture
        /// here holds "Math." anywhere but in a direct call).</summary>
        private static string DeclaredDrawRow(string slot, string value, string cache, params string[] origins)
        {
            var b = new StringBuilder(slot + " [" + value + "] " + cache);
            int at = -1;
            for (int k = 0; k < origins.Length; k++)
            {
                at = value.IndexOf("Math.", at + 1, StringComparison.Ordinal);
                b.Append(" {").Append(k + 1).Append(' ').Append(at).Append(' ').Append(origins[k]).Append('}');
            }
            return b.ToString();
        }

        /// <summary>
        /// CONTRACT v1.5 12.2 (marathon-1201 lane sdraw): map/4's scriptDrawSites for a member with a drawing program in every
        /// slot kind the converter emits. Walk's own TargetX skips its first call at run time and still numbers both. Stand's
        /// scripted Condition is the cached parameter its guard names, and the guard has no row; its first Animation's
        /// Condition is lowered to AnimationCondition1, named by that Animation. The first reference to Walk moves a TargetX
        /// onto the child slot. Main (inside a root Condition) and the next reference (inside a next-list Condition) carry
        /// behaviour bindings and merged selection conditions, each contributor with source ordinal 1, outermost first. A
        /// literal Affordance spelled like a call compiles to no program and has no row. Every row is declared here.
        /// </summary>
        private static void ScriptDrawSites()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                XElement composite = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Composite");
                composite.Elements("ActionReference").First().SetAttributeValue("TargetX", "${Math.random() * 0 + 11}");
                XElement stand = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Stand");
                stand.SetAttributeValue("Condition", "#{Math.random() < 2}");
                stand.SetAttributeValue("Affordance", "Math.random()");
                stand.Element("Animation").SetAttributeValue("Condition", "${Math.random() < 2 && Math.random() < 3}");
                stand.Add(S("Animation", Pose("/p.png", 2)));
                XElement walk = actions.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Walk");
                walk.SetAttributeValue("TargetX", "${1 > 2 ? Math.random() : Math.random() * 100}");
                fixture.Actions(actions);
                XDocument behaviors = BuildBehaviors();
                XElement main = behaviors.Descendants("Behavior").First();
                main.SetAttributeValue("Condition", "#{Math.random() >= 0}");
                main.SetAttributeValue("Duration", "${Math.random() < 2 ? 9 : 8}");
                XElement stood = main.Descendants("BehaviorReference").First();
                stood.SetAttributeValue("Condition", "${Math.random() < 5}");
                stood.SetAttributeValue("TargetX", "#{Math.random() * 0 + 77}");
                stood.ReplaceWith(S("Condition", A("Condition", "${Math.random() < 4}"), new XElement(stood)));
                main.ReplaceWith(S("Condition", A("Condition", "${Math.random() < 2}"), new XElement(main)));
                fixture.Behaviors(behaviors);
                XDocument document = fixture.Convert();
                Validate(document, "script-draw-sites");

                Func<string, string> id = name => (string)NamedNode(document, name).Attribute("id");
                string mainId = (string)RootBehavior(document, "Main").Attribute("id");
                XElement[] routeEdges = Nodes(document).Single(n => n.Element(Ns + "route") != null).Element(Ns + "sequence").Elements(Ns + "next").ToArray();
                int mainEdge = Array.FindIndex(routeEdges, e => e.Value == mainId);
                string referenceId = RootBehavior(document, "Main").Element(Ns + "sequence").Elements(Ns + "next").First().Value;
                const string actionKey = "A|conf/actions.xml|/Mascot[1]/ActionList[1]/";
                const string outer = "A|conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Condition[1]";
                const string mainKey = outer + "/Behavior[1]";
                const string nextCondition = mainKey + "/NextBehaviorList[1]/Condition[1]";
                const string referenceKey = nextCondition + "/BehaviorReference[1]";
                var declared = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    { "walk", DeclaredDrawRow("action:" + id("Walk") + ":TargetX", "1 > 2 ? Math.random() : Math.random() * 100", "action",
                        actionKey + "Action[3] TargetX 1", actionKey + "Action[3] TargetX 2") },
                    { "animation", DeclaredDrawRow("action:" + id("Stand") + ":AnimationCondition1", "Math.random() < 2 && Math.random() < 3", "action",
                        actionKey + "Action[2]/Animation[1] Condition 1", actionKey + "Action[2]/Animation[1] Condition 2") },
                    { "condition", DeclaredDrawRow("action:" + id("Stand") + ":Condition", "Math.random() < 2", "frame", actionKey + "Action[2] Condition 1") },
                    { "child", DeclaredDrawRow("child:" + id("Composite") + ":0:TargetX", "Math.random() * 0 + 11", "action",
                        actionKey + "Action[1]/ActionReference[1] TargetX 1") },
                    { "main", DeclaredDrawRow("behaviour:" + mainId + ":Duration", "Math.random() < 2 ? 9 : 8", "action", mainKey + " Duration 1") },
                    { "reference", DeclaredDrawRow("behaviour:" + referenceId + ":TargetX", "Math.random() * 0 + 77", "frame", referenceKey + " TargetX 1") },
                    { "route", DeclaredDrawRow("edge:1:" + mainEdge, "(Math.random() < 2) && (Math.random() >= 0)", "none",
                        outer + " Condition 1", mainKey + " Condition 1") },
                    { "next", DeclaredDrawRow("edge:" + mainId + ":0", "(Math.random() < 4) && (Math.random() < 5)", "none",
                        nextCondition + " Condition 1", referenceKey + " Condition 1") },
                };
                using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(fixture.MapPath)))
                {
                    JsonElement[] rows = map.RootElement.GetProperty("scriptDrawSites").EnumerateArray().ToArray();
                    var written = rows.ToDictionary(r => r.GetProperty("slot").GetString(), DrawRow, StringComparer.Ordinal);
                    Func<string, string> found = key =>
                    {
                        string slot = declared[key].Substring(0, declared[key].IndexOf(' '));
                        string row;
                        return written.TryGetValue(slot, out row) ? row : "no row for " + slot;
                    };
                    var expectedSlots = declared.Values.Select(r => r.Substring(0, r.IndexOf(' '))).OrderBy(s => s, StringComparer.Ordinal).ToArray();
                    Require(map.RootElement.GetProperty("schema").GetString() == "shimeji-parity-map/4"
                        && written.Keys.OrderBy(s => s, StringComparer.Ordinal).SequenceEqual(expectedSlots) && rows.Length == expectedSlots.Length,
                        "script-draw-sites: every drawing program has exactly one row, and a literal spelled like a call has none: "
                        + string.Join(", ", written.Keys));
                    Require(found("walk") == declared["walk"],
                        "script-draw-sites: an action parameter's calls carry their ordinal, Math offset and source ordinal, a skipped first call included: " + found("walk"));
                    Require(found("animation") == declared["animation"],
                        "script-draw-sites: a lowered Animation Condition is its parameter's row, named by the Animation: " + found("animation"));
                    Require(found("condition") == declared["condition"] && !written.Keys.Any(s => s.StartsWith("guard:", StringComparison.Ordinal) || s.StartsWith("variant:", StringComparison.Ordinal)),
                        "script-draw-sites: a guard or variant that reads a parameter has no row; the parameter has: " + found("condition"));
                    Require(found("child") == declared["child"],
                        "script-draw-sites: a reference's binding is the child row, named by the reference: " + found("child"));
                    Require(found("main") == declared["main"] && found("reference") == declared["reference"],
                        "script-draw-sites: a behaviour's binding is the behaviour row, named by its Behavior or BehaviorReference: " + found("main") + " | " + found("reference"));
                    Require(found("route") == declared["route"] && found("next") == declared["next"],
                        "script-draw-sites: a merged selection condition names each contributor with source ordinal 1, outermost first: " + found("route") + " | " + found("next"));
                    Require(rows.All(r => r.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal)
                            .SequenceEqual(new[] { "calls", "emittedCache", "emittedValue", "slot" })
                        && r.GetProperty("calls").EnumerateArray().All(c => c.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal)
                            .SequenceEqual(new[] { "emittedOffset", "ordinal", "sourceAttribute", "sourceOrdinal", "sourceRefKey" }))),
                        "script-draw-sites: each row holds exactly slot, emittedValue, emittedCache and calls, and each call exactly its five fields");
                }
            }
        }

        /// <summary>
        /// The map/4 writer's own refusals (CONTRACT v1.5 12.2), reached with crafted origins through the two helpers the
        /// writer builds every row with, since no source pack makes a correct lowering lose an origin. Each rule is its own
        /// label and compares the whole TICK_MAP_SCRIPT_PROVENANCE message with a declared one, so another refusal or another
        /// exception type fails rather than substitutes; the labels run in the order the helper checks.
        /// </summary>
        private static void ScriptDrawSiteChecks()
        {
            Func<string, DesktopAICompanion.ScriptProgram> parse = text =>
            {
                DesktopAICompanion.ScriptProgram program;
                string error;
                Require(DesktopAICompanion.SafeScript.TryParse(text, name => true, out program, out error), "script-draw-site-checks: a fixture did not parse: " + error);
                return program;
            };
            const string x = "A|conf/actions.xml|/Mascot[1]/ActionList[1]/Action[1]", y = "A|conf/actions.xml|/Mascot[1]/ActionList[1]/Action[2]";
            Func<string, string, int, TickPackEmitter.CallOrigin> call = (refKey, attribute, ordinal) =>
                new TickPackEmitter.CallOrigin { RefKey = refKey, Attribute = attribute, Ordinal = ordinal };
            Func<TickPackEmitter.CallOrigin[], TickPackEmitter.ScriptOrigin> origins = calls =>
            {
                var made = new TickPackEmitter.ScriptOrigin();
                made.Calls.AddRange(calls);
                return made;
            };
            Func<string, TickPackEmitter.ScriptOrigin, string> refusal = (text, origin) =>
            {
                try { TickPackEmitter.ScriptSiteRow("A", "action:2:TargetX", text, "action", origin); return "accepted"; }
                catch (InvalidDataException error) { return error.Message; }
                catch (Exception error) { return error.GetType().Name + ": " + error.Message; }
            };
            const string at = "TICK_MAP_SCRIPT_PROVENANCE: action:2:TargetX";

            string counted = string.Join(",", new[] { "Math.random()", " Math . random ( ) ", "'Math.random()' + \"Math.random()\"", "a.Math.random()",
                "Math.random(1)", "Math.random", "Math.random() < Math.random()", "#" }.Select(TickPackEmitter.SourceDirectCalls));
            Require(counted == "1,1,0,0,0,0,2,-1",
                "script-draw-site-checks: direct calls are counted on tokens, never in a string, behind a member or with an argument: " + counted);

            TickPackEmitter.ScriptOrigin equal = TickPackEmitter.AttributeOrigins(x, "TargetX", "Math.random() + Math.random()", "TargetX at here",
                parse("Math.random() + Math.random()"));
            TickPackEmitter.ScriptOrigin differs = TickPackEmitter.AttributeOrigins(x, "TargetX", "Math.random() + Math.random()", "TargetX at here",
                parse("Math.random()"));
            string numbered = string.Join("; ", equal.Calls.Select(c => c.RefKey + " " + c.Attribute + " " + c.Ordinal));
            Require(equal.Defect == null && numbered == x + " TargetX 1; " + x + " TargetX 2"
                && differs.Defect == "TargetX at here has 2 direct Math.random() calls in its source text and 1 in its lowered body",
                "script-draw-site-checks: a source text whose direct calls differ from its lowered body's is a defect; equal ones are numbered from 1: "
                + (equal.Defect ?? numbered) + " | " + (differs.Defect ?? "no defect"));

            string none = refusal("Math.random()", null), two = refusal("Math.random()", origins(new[] { call(x, "TargetX", 1), call(x, "TargetX", 2) }));
            Require(none == at + " has 1 direct calls and 0 source origins" && two == at + " has 1 direct calls and 2 source origins",
                "script-draw-site-checks: a call count other than the origin count is refused, none or two for one: " + none + " | " + two);

            TickPackEmitter.ScriptOrigin defective = origins(new[] { call(x, "TargetX", 1) });
            defective.Defect = "TargetX at here has 2 direct Math.random() calls in its source text and 1 in its lowered body";
            string defect = refusal("Math.random()", defective);
            Require(defect == "TICK_MAP_SCRIPT_PROVENANCE: " + defective.Defect + " (action:2:TargetX)",
                "script-draw-site-checks: an origin defect is refused with its reason: " + defect);

            string foreign = refusal("Math.random()", origins(new[] { call("B|conf/actions.xml|/Mascot[1]/ActionList[1]/Action[1]", "TargetX", 1) }));
            Require(foreign == at + " has a call whose source refKey does not name member A",
                "script-draw-site-checks: a call whose refKey names another member is refused: " + foreign);

            string unnamed = refusal("Math.random()", origins(new[] { call(x, "", 1) }));
            Require(unnamed == at + " has a call whose source attribute is empty",
                "script-draw-site-checks: a call with an empty source attribute is refused: " + unnamed);

            string reopened = refusal("Math.random() + Math.random() + Math.random()",
                origins(new[] { call(x, "TargetX", 1), call(y, "TargetX", 1), call(x, "TargetX", 2) }));
            Require(reopened == at + ": the calls of TargetX at " + x + " are not one contiguous block",
                "script-draw-site-checks: a source block that is not contiguous is refused: " + reopened);

            string misnumbered = refusal("Math.random()", origins(new[] { call(x, "TargetX", 2) }));
            Require(misnumbered == at + ": the calls of TargetX at " + x + " are not numbered from 1 in order",
                "script-draw-site-checks: a source block not numbered from 1 is refused: " + misnumbered);

            Dictionary<string, object> row = TickPackEmitter.ScriptSiteRow("A", "action:2:TargetX", "false ? Math.random() : Math.random() * 100", "action",
                origins(new[] { call(x, "TargetX", 1), call(x, "TargetX", 2) }));
            string shaped = row == null ? "no row" : JsonSerializer.Serialize(row);
            Require(shaped == "{\"slot\":\"action:2:TargetX\",\"emittedValue\":\"false ? Math.random() : Math.random() * 100\",\"emittedCache\":\"action\",\"calls\":["
                    + "{\"ordinal\":1,\"emittedOffset\":8,\"sourceRefKey\":\"" + x + "\",\"sourceAttribute\":\"TargetX\",\"sourceOrdinal\":1},"
                    + "{\"ordinal\":2,\"emittedOffset\":24,\"sourceRefKey\":\"" + x + "\",\"sourceAttribute\":\"TargetX\",\"sourceOrdinal\":2}]}"
                && TickPackEmitter.ScriptSiteRow("A", "action:2:TargetX", "1 + 2", "action", null) == null,
                "script-draw-site-checks: a drawing expression's row has each call's ordinal, Math offset and origin, and a call-free one has none: " + shaped);
        }

        /// <summary>CONTRACT v1.1 section 9 (decision 67): the parity map names the source's name of every node whose
        /// emitted name differs. A nameless nested action maps to null and an empty-named one to "" (never the synthetic
        /// place name), a renamed engine behaviour to its Japanese name, and a node that kept its name has no entry.</summary>
        private static void SourceNamesMap()
        {
            Func<string, Dictionary<string, JsonElement>> sourceNames = path =>
            {
                using (JsonDocument map = JsonDocument.Parse(File.ReadAllText(path)))
                    return map.RootElement.GetProperty("sourceNames").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
            };
            using (var fixture = new Fixture())
            {
                XDocument actions = BuildActions();
                actions.Root.Element("ActionList").Add(S("Action", A("Name", "Chain"), A("Type", "Sequence"),
                    S("Action", A("Type", "Stay"), A("Duration", 2), S("Animation", Pose("/p.png", 1))),
                    S("Action", A("Name", ""), A("Type", "Stay"), A("Duration", 2), S("Animation", Pose("/q.png", 1))),
                    S("Action", A("Name", "Named"), A("Type", "Stay"), S("Animation", Pose("/q.png", 1)))));
                fixture.Actions(actions);
                XDocument document = fixture.Convert();
                Func<string, string> id = name => NamedNode(document, name).Attribute("id").Value;
                Dictionary<string, JsonElement> names = sourceNames(fixture.MapPath);
                JsonElement nameless, empty;
                Require(names.TryGetValue(id("Chain/1"), out nameless) && nameless.ValueKind == JsonValueKind.Null,
                    "source-names: a nameless nested action is not mapped to null");
                Require(names.TryGetValue(id("Chain/2"), out empty) && empty.ValueKind == JsonValueKind.String && empty.GetString() == "",
                    "source-names: an empty-named nested action is not mapped to the empty string");
                Require(!names.ContainsKey(id("Named")) && !names.ContainsKey(id("Chain")),
                    "source-names: a node that kept its name has an entry");
            }
            using (var fixture = new Fixture())
            {
                fixture.Actions(JapaneseEngineActions(A("生まれた時の行動", "落下する")));
                fixture.Behaviors(JapaneseEngineBehaviours());
                XDocument document = fixture.Convert();
                Dictionary<string, JsonElement> names = sourceNames(fixture.MapPath);
                JsonElement fall;
                Require(names.TryGetValue(RootBehavior(document, "Fall").Attribute("id").Value, out fall) && fall.GetString() == "落下する",
                    "source-names: a renamed engine behaviour is not mapped to its source name");
                Require(!names.ContainsKey(RootBehavior(document, "Main").Attribute("id").Value),
                    "source-names: an unrenamed behaviour has an entry");
            }
        }

        /// <summary>A Japanese action document's enumerated values, read through its own schema as the source compares
        /// them (ActionBuilder.java:101-138, BorderedAction.java:44-49): every Type value and every BorderType value of
        /// schema_ja, the literal BorderType written mapped both as the act's border and as its parameter (the host
        /// reads the parameter first), and a reference binding of BorderType mapped too. Replaces action-schema-refusal,
        /// which refused every Japanese action document outright; its successor refusal is japanese-schema-refusal.</summary>
        private static void JapaneseSchemaValues()
        {
            using (var fixture = new Fixture())
            {
                fixture.Actions(new XDocument(S("Mascot", S("動作リスト",
                    S("動作", A("名前", "Stand"), A("種類", "静止"), A("枠", "地面"), S("アニメーション", JaPose("/p.png", 2))),
                    S("動作", A("名前", "Climb"), A("種類", "移動"), A("枠", "壁"), A("目的地X", 5), S("アニメーション", JaPose("/q.png", 2))),
                    S("動作", A("名前", "Hang"), A("種類", "固定"), A("枠", "天井"), S("アニメーション", JaPose("/p.png", 3))),
                    S("動作", A("名前", "Drop"), A("種類", "組み込み"), A("クラス", "com.group_finity.mascot.action.Fall"),
                        S("アニメーション", JaPose("/q.png", 1))),
                    S("動作", A("名前", "Pick"), A("種類", "選択"), S("動作参照", A("名前", "Stand")), S("動作参照", A("名前", "Hang"))),
                    S("動作", A("名前", "Chain"), A("種類", "複合"), A("繰り返し", "true"),
                        S("動作参照", A("名前", "Stand"), A("枠", "天井")), S("動作参照", A("名前", "Climb")))))));
                fixture.Behaviors(new XDocument(S("Mascot", S("行動リスト",
                    S("行動", A("名前", "Main"), A("動作", "Chain"), A("頻度", 3)),
                    S("行動", A("名前", "Other"), A("動作", "Pick"), A("頻度", 1)),
                    S("行動", A("名前", "Drop"), A("頻度", 0))))));
                XDocument document = fixture.Convert();
                Validate(document, "Japanese-vocabulary member");
                var expected = new[] { new[] { "Stand", "Stay", "Floor" }, new[] { "Climb", "Move", "Wall" }, new[] { "Hang", "Animate", "Ceiling" },
                    new[] { "Drop", "Embedded", null }, new[] { "Pick", "Select", null }, new[] { "Chain", "Sequence", null } };
                foreach (string[] row in expected)
                {
                    XElement act = NamedNode(document, row[0]).Element(Ns + "act");
                    Require((string)act.Attribute("type") == row[1],
                        "Japanese Type of " + row[0] + " became '" + (string)act.Attribute("type") + "', expected " + row[1]);
                    Require((string)act.Attribute("border") == row[2],
                        "Japanese BorderType of " + row[0] + " became '" + (string)act.Attribute("border") + "', expected " + (row[2] ?? "none"));
                    if (row[2] != null)
                        Require(Bound(act, "param", "BorderType") == row[2],
                            "Japanese BorderType parameter of " + row[0] + " kept its source value: " + Bound(act, "param", "BorderType"));
                }
                Require((string)NamedNode(document, "Drop").Element(Ns + "act").Attribute("class") == "Fall", "Japanese Embedded class lost");
                XElement chain = NamedNode(document, "Chain").Element(Ns + "act");
                Require(Bound(chain.Element(Ns + "children").Elements(Ns + "child").First(), "bind", "BorderType") == "Ceiling",
                    "a Japanese BorderType reference binding kept its source value");
                Require((string)chain.Element(Ns + "children").Attribute("mode") == "sequence"
                    && (string)NamedNode(document, "Pick").Element(Ns + "act").Element(Ns + "children").Attribute("mode") == "select",
                    "a Japanese composite lost its mode");
                // The keys the source also reads by value have no Japanese override, so their values pass through
                // unmapped; if the facts ever gave them one, these would need mapping too.
                foreach (string key in new[] { "Origin", "Breed", "Scan" })
                    Require(ShimejiParser.SchemaString(ShimejiSourceSchema.Japanese, key) == key,
                        "the Japanese schema now overrides the by-value key " + key);
            }
        }

        /// <summary>The Japanese engine behaviours: a member whose behaviour document is Japanese enters 落下する,
        /// ドラッグされる and 投げられる on a ground loss, a drag and a release (UserBehavior.java, through the configuration's
        /// schema), which the host enters as Fall, Dragged and Thrown, so each takes that name everywhere a literal
        /// names it: the route, a next reference, a hotspot and a BornBehavior. Other names stay as they are.</summary>
        private static void JapaneseEngineNames()
        {
            using (var fixture = new Fixture())
            {
                fixture.Actions(JapaneseEngineActions(A("生まれた時の行動", "落下する")));
                fixture.Behaviors(JapaneseEngineBehaviours());
                XDocument document = fixture.Convert();
                Validate(document, "Japanese engine-name member");
                string[] routeNames = Nodes(document).Single(n => n.Element(Ns + "route") != null).Element(Ns + "sequence").Elements(Ns + "next")
                    .Select(e => (string)Nodes(document).Single(n => n.Attribute("id").Value == e.Value).Element(Ns + "behaviour").Attribute("name")).ToArray();
                Require(new[] { "Fall", "Dragged", "Thrown" }.All(routeNames.Contains),
                    "route behaviours do not carry the host's engine names: " + string.Join(", ", routeNames));
                foreach (string name in new[] { "Fall", "Dragged", "Thrown", "Main" })
                    Require(RootBehavior(document, name).Element(Ns + "name").Value == "beh:" + name,
                        "route behaviour " + name + " missing after the engine-name mapping");
                Require(!Nodes(document).Any(n => n.Element(Ns + "name").Value.IndexOf("落下する", StringComparison.Ordinal) >= 0
                    || (string)n.Element(Ns + "behaviour")?.Attribute("name") == "落下する"), "a Japanese engine name survived");
                XElement next = Nodes(document).Single(n => n.Attribute("id").Value
                    == RootBehavior(document, "Main").Element(Ns + "sequence").Elements(Ns + "next").Single().Value);
                Require((string)next.Element(Ns + "behaviour").Attribute("name") == "Fall", "a next reference to 落下する was not renamed");
                Require(Bound(NamedNode(document, "Born").Element(Ns + "act"), "param", "BornBehavior") == "Fall",
                    "a literal BornBehavior naming 落下する was not renamed");
                XElement hotspot = NamedNode(document, "Stand").Descendants(Ns + "hotspot").Single();
                Require((string)hotspot.Attribute("behaviour") == "Thrown", "a hotspot naming 投げられる was not renamed");
            }
        }

        private static void JapaneseCoordinateGuards()
        {
            const string guard = "目的地Y < mascot.anchor.y && 目的地X === 5 && 差2 === 2 && '目的地Y' !== 'TargetY'";
            foreach (string mode in new[] { "bound", "missing", "shadow", "canonical", "other-family" })
            {
                using (var fixture = new Fixture())
                {
                    XDocument actions = JapaneseEngineActions(A("生まれた時の行動", "Main"));
                    XElement stand = actions.Descendants("動作").Single(a => (string)a.Attribute("名前") == "Stand");
                    stand.SetAttributeValue("目的地X", "5");
                    string text = mode == "shadow" ? "var 目的地Y = 8; 目的地Y === 8" : guard;
                    stand.Element("アニメーション").SetAttributeValue("条件", "#{" + text + "}");
                    XElement held = actions.Descendants("動作").Single(a => (string)a.Attribute("名前") == "Hold");
                    held.Element("アニメーション").SetAttributeValue("条件", "#{footX < mascot.anchor.x}");
                    if (mode == "other-family") held.SetAttributeValue("クラス", "com.group_finity.mascot.action.Fall");
                    if (mode == "canonical")
                        stand.SetAttributeValue("長さ", "${TargetY + 1}");
                    fixture.Actions(actions);
                    XDocument behaviours = JapaneseEngineBehaviours();
                    behaviours.Descendants("行動").Single(b => (string)b.Attribute("名前") == "Main").SetAttributeValue("目的地Y", "400");
                    // An unrelated unread attribute still refuses. Only introduce this custom binding where the guard reads it.
                    if (mode != "shadow")
                        behaviours.Descendants("行動").Single(b => (string)b.Attribute("名前") == "Main").SetAttributeValue("差2", "2");
                    if (mode == "missing")
                        behaviours.Root.Element("行動リスト").Add(S("行動", A("名前", "Other"), A("動作", "Stand"), A("頻度", 0)));
                    fixture.Behaviors(behaviours);
                    if (mode == "missing" || mode == "canonical" || mode == "other-family")
                    {
                        try { fixture.Convert(); }
                        catch (InvalidDataException ex)
                        {
                            Require(ex.Message.Contains("TICK_EXPRESSION_UNSUPPORTED"), "Unexpected localized guard refusal: " + ex.Message);
                            continue;
                        }
                        throw new InvalidOperationException("Localized coordinate guard accepted an unproven " + mode + " mapping");
                    }
                    XDocument document = fixture.Convert();
                    XElement act = NamedNode(document, "Stand").Element(Ns + "act");
                    string lowered = act.Elements(Ns + "param").Single(p => ((string)p.Attribute("name")).StartsWith("AnimationCondition", StringComparison.Ordinal)).Attribute("value").Value;
                    Require(lowered == (mode == "shadow" ? text : "TargetY < mascot.anchor.y && TargetX === 5 && 差2 === 2 && '目的地Y' !== 'TargetY'"),
                        "Localized coordinate guard lost an authored binding, quoted name or script global: " + lowered);
                    XElement drag = NamedNode(document, "Hold").Element(Ns + "act");
                    Require(drag.Elements(Ns + "param").Any(p => (string)p.Attribute("value") == "FootX < mascot.anchor.x"),
                        "Localized coordinate guard lost the Dragged action's published FootX");
                }
            }
        }

        private static XDocument JapaneseEngineActions(XAttribute bornBehaviour)
        {
            return new XDocument(S("Mascot", S("動作リスト",
                S("動作", A("名前", "Stand"), A("種類", "静止"), A("枠", "地面"), S("アニメーション", JaPose("/p.png", 2),
                    S("Hotspot", A("Shape", "Rectangle"), A("Origin", "0,0"), A("Size", "2,2"), A("行動", "投げられる")))),
                S("動作", A("名前", "Drop"), A("種類", "組み込み"), A("クラス", "com.group_finity.mascot.action.Fall"), S("アニメーション", JaPose("/q.png", 1))),
                S("動作", A("名前", "Hold"), A("種類", "組み込み"), A("クラス", "com.group_finity.mascot.action.Dragged"), S("アニメーション", JaPose("/p.png", 1))),
                S("動作", A("名前", "Born"), A("種類", "組み込み"), A("クラス", "com.group_finity.mascot.action.Breed"), A("長さ", 4), bornBehaviour,
                    S("アニメーション", JaPose("/q.png", 4))))));
        }

        private static XDocument JapaneseEngineBehaviours(params XElement[] extra)
        {
            return new XDocument(S("Mascot", S("行動リスト",
                S("行動", A("名前", "Main"), A("動作", "Stand"), A("頻度", 3),
                    S("次の行動リスト", A("追加", "true"), S("行動参照", A("名前", "落下する"), A("動作", "Drop"), A("頻度", 1)))),
                S("行動", A("名前", "落下する"), A("動作", "Drop"), A("頻度", 0)),
                S("行動", A("名前", "ドラッグされる"), A("動作", "Hold"), A("頻度", 0)),
                S("行動", A("名前", "投げられる"), A("動作", "Drop"), A("頻度", 0)),
                S("行動", A("名前", "Breeding"), A("動作", "Born"), A("頻度", 0)),
                extra)));
        }

        /// <summary>What the engine-name mapping cannot follow refuses by name: an English "Fall" that is an ordinary
        /// behaviour under a Japanese schema (the host would enter it on events), a scripted behaviour name in a
        /// renaming member, and a literal engine name in a pack whose members look those names up in different
        /// schemas.</summary>
        private static void JapaneseEngineNameRefusal()
        {
            using (var fixture = new Fixture())
            {
                XDocument actions = JapaneseEngineActions(A("生まれた時の行動", "Main"));
                actions.Descendants("Hotspot").Single().SetAttributeValue("行動", "Fall");
                fixture.Actions(actions);
                fixture.Behaviors(JapaneseEngineBehaviours());
                Refusal(fixture, "TICK_HOTSPOT_NAME_COLLISION");
            }
            using (var fixture = new Fixture())
            {
                fixture.Actions(JapaneseEngineActions(A("生まれた時の行動", "Main")));
                fixture.Behaviors(JapaneseEngineBehaviours(S("行動", A("名前", "Fall"), A("動作", "Drop"), A("頻度", 0))));
                Refusal(fixture, "TICK_ENGINE_NAME_COLLISION: 'Fall'");
                Require(!Directory.Exists(fixture.Output), "engine-name collision left output");
            }
            using (var fixture = new Fixture())
            {
                fixture.Actions(JapaneseEngineActions(A("生まれた時の行動", "${'Main'}")));
                fixture.Behaviors(JapaneseEngineBehaviours());
                Refusal(fixture, "TICK_ENGINE_NAME_SCRIPTED 生まれた時の行動");
            }
            using (var fixture = new Fixture())
            {
                fixture.Actions(JapaneseEngineActions(A("生まれた時の行動", "Main")));
                fixture.Behaviors(JapaneseEngineBehaviours());
                fixture.Member("B");
                XDocument english = BuildActions();
                english.Descendants("Action").Single(a => (string)a.Attribute("Name") == "Born").SetAttributeValue("BornBehavior", "Fall");
                fixture.Write("conf/B/actions.xml", english.ToString());
                fixture.Write("conf/B/behaviors.xml", BuildBehaviors().ToString());
                Refusal(fixture, "TICK_ENGINE_NAME_MIXED BornBehavior");
            }
            // Review Q7: TargetBehavior names a behaviour of the PARTNER, whose schema this member cannot know, so a
            // renaming member's literal Japanese engine name refuses rather than be renamed for a partner that may not be.
            using (var fixture = new Fixture())
            {
                XDocument actions = JapaneseEngineActions(A("生まれた時の行動", "Main"));
                actions.Root.Element("動作リスト").Add(S("動作", A("名前", "Seek"), A("種類", "組み込み"),
                    A("クラス", "com.group_finity.mascot.action.ScanMove"), A("Affordance", "Hug"), A("行動", "Main"),
                    A("TargetBehavior", "落下する"), S("アニメーション", JaPose("/p.png", 2))));
                fixture.Actions(actions);
                fixture.Behaviors(JapaneseEngineBehaviours());
                Refusal(fixture, "TICK_ENGINE_NAME_PARTNER TargetBehavior: '落下する'");
                Require(!Directory.Exists(fixture.Output), "a partner engine-name refusal left output");
            }
            // Review F-107-A: a base member's literal engine name for the partner refuses as well, in either spelling;
            // a converted Japanese-runtime partner is "Fall" to the host and "落下する" to its source.
            foreach (string partner in new[] { "Fall", "落下する" })
                using (var fixture = new Fixture())
                {
                    XDocument actions = BuildActions();
                    actions.Root.Element("ActionList").Add(Embedded("Seek", "ScanMove", A("Affordance", "Hug"), A("Behavior", "Idle"),
                        A("TargetBehavior", partner)));
                    fixture.Actions(actions);
                    Refusal(fixture, "TICK_ENGINE_NAME_PARTNER TargetBehavior: '" + partner + "'");
                }
        }

        /// <summary>A Japanese document's value with no source mapping refuses by name: English Type and BorderType
        /// values (the source compares them with 静止 and 地面 and matches nothing), and a scripted BorderType, whose
        /// Japanese value the host could not map at run time.</summary>
        private static void JapaneseSchemaRefusal()
        {
            var cases = new[] {
                new { Type = "Stay", Border = "地面", Expected = "TICK_SCHEMA_VALUE_UNMAPPED Type: 'Stay'" },
                new { Type = "静止", Border = "Floor", Expected = "TICK_SCHEMA_VALUE_UNMAPPED BorderType: 'Floor'" },
                new { Type = "静止", Border = "${'地面'}", Expected = "TICK_SCHEMA_SCRIPTED_VALUE 枠" },
            };
            foreach (var c in cases)
                using (var fixture = new Fixture())
                {
                    fixture.Actions(new XDocument(S("Mascot", S("動作リスト", S("動作", A("名前", "Stand"),
                        A("種類", c.Type), A("枠", c.Border), S("アニメーション", JaPose("/p.png", 2)))))));
                    fixture.Behaviors(new XDocument(S("Mascot", S("行動リスト", S("行動", A("名前", "Main"),
                        A("動作", "Stand"), A("頻度", 1))))));
                    Refusal(fixture, c.Expected);
                    Require(!Directory.Exists(fixture.Output), "Japanese value refusal left output");
                }
        }

        private static void IgnoredReferenceLists()
        {
            using (var fixture = new Fixture())
            {
                XDocument source = BuildBehaviors();
                source.Descendants("BehaviorReference").First().Add(S("NextBehaviorList", A("Add", false),
                    S("BehaviorReference", A("Name", "Ghost"), A("Action", "Stand"), A("Frequency", 1))));
                fixture.Behaviors(source);
                XDocument document = fixture.Convert();
                XElement main = RootBehavior(document, "Main");
                XElement[] references = main.Element(Ns + "sequence").Elements(Ns + "next")
                    .Select(edge => Nodes(document).Single(node => node.Attribute("id").Value == edge.Value)).ToArray();
                Require(references.Length == 2 && references.All(node => !node.Element(Ns + "sequence").Elements(Ns + "next").Any()
                    && node.Element(Ns + "behaviour").Attribute("add") == null),
                    "off-route reference acquired its own outgoing edges or Add override");
                Require(!Nodes(document).Any(node => (string)node.Element(Ns + "behaviour")?.Attribute("name") == "Ghost"),
                    "ignored reference list created a Ghost behaviour");
            }
        }

        private static void CrossMemberPackMetadata()
        {
            using (var fixture = new Fixture())
            {
                fixture.Member("B");
                XDocument first = fixture.Convert("A");
                XDocument second = XDocument.Load(Path.Combine(fixture.Output, "B", "animations.xml"));
                XElement[] headers = new[] { first, second }.Select(document => document.Root.Element(Ns + "header")).ToArray();
                Require(headers.All(header => header.Element(Ns + "features").Value.Split(' ').Contains("packs")),
                    "cross-member pack feature declaration missing");
                XElement[] packs = headers.Select(header => header.Element(Ns + "pack")).ToArray();
                Require(packs.All(pack => pack != null) && packs[0].Attribute("id").Value == packs[1].Attribute("id").Value
                    && !string.IsNullOrEmpty(packs[0].Attribute("id").Value)
                    && packs.Select(pack => pack.Attribute("member").Value).SequenceEqual(new[] { "A", "B" })
                    && packs.Select(pack => pack.Attribute("role").Value).SequenceEqual(new[] { "main", "form" }),
                    "cross-member output lost shared pack identity or explicit main/form metadata");
                Require(!NamedNode(first, "Born").Element(Ns + "act").Elements(Ns + "param").Any(p => p.Attribute("name").Value == "BornMascot")
                    && Bound(NamedNode(second, "Born").Element(Ns + "act"), "param", "BornMascot") == "A",
                    "own-set omission removed or changed a foreign member reference");
            }
        }

        private static void PackSourceIdentity()
        {
            using (var fixture = new Fixture())
            {
                fixture.Member("B");
                XDocument first = fixture.Convert("A");
                XDocument second = fixture.ConvertSeparate("repeat", "A");
                string originalId = (string)first.Root.Element(Ns + "header").Element(Ns + "pack").Attribute("id");
                Require(originalId == (string)second.Root.Element(Ns + "header").Element(Ns + "pack").Attribute("id"),
                    "pack identity depends on output directory");
                XDocument source = BuildActions();
                source.AddFirst(new XComment("source identity witness"));
                fixture.Actions(source);
                XDocument revised = fixture.ConvertSeparate("revised", "A");
                Require(originalId != (string)revised.Root.Element(Ns + "header").Element(Ns + "pack").Attribute("id"),
                    "pack identity came from emitted XML instead of source bytes");
                first.Root.Element(Ns + "header").Element(Ns + "pack").Attribute("id").Remove();
                revised.Root.Element(Ns + "header").Element(Ns + "pack").Attribute("id").Remove();
                Require(XNode.DeepEquals(first, revised), "source-only comment unexpectedly changed emitted content");
            }
        }

        private static byte[] PixelBytes(Bitmap image, Rectangle rectangle)
        {
            BitmapData data = image.LockBits(rectangle, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var result = new byte[rectangle.Width * rectangle.Height * 4];
                for (int row = 0; row < rectangle.Height; row++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), result, row * rectangle.Width * 4, rectangle.Width * 4);
                return result;
            }
            finally { image.UnlockBits(data); }
        }

        private static XElement S(string name, params object[] content) { return new XElement(name, content); }
        private static XAttribute A(string name, object value) { return new XAttribute(name, value); }
        private static XElement Pose(string image, int ticks)
        {
            var pose = S("Pose", A("Velocity", "0,0"), A("Duration", ticks));
            if (image != null) pose.Add(A("Image", image), A("ImageAnchor", "2,3"));
            return pose;
        }

        private static XDocument BuildActions()
        {
            return new XDocument(S("Mascot", S("ActionList",
                S("Action", A("Name", "Composite"), A("Type", "Sequence"),
                    S("ActionReference", A("Name", "Walk"), A("TargetX", 11)),
                    S("Action", A("Name", "Inline"), A("Type", "Stay"), S("Animation", Pose("/p.png", 1))),
                    S("ActionReference", A("Name", "Walk"), A("TargetX", 22), A("Duration", 3))),
                S("Action", A("Name", "Stand"), A("Type", "Stay"), S("Animation", Pose("/p.png", 2), Pose("/q.png", 3), Pose("p.png", 4), Pose(null, 1))),
                S("Action", A("Name", "Walk"), A("Type", "Move"), A("TargetX", 99), A("TargetY", 10), S("Animation", Pose("/q.png", 2))),
                S("Action", A("Name", "Born"), A("Type", "Embedded"), A("Class", "com.group_finity.mascot.action.Breed"),
                    A("Duration", 4), A("BornX", 7), A("BornY", 5), A("BornBehavior", "Idle"), A("BornMascot", "A"),
                    A("BornCount", 2), A("BornTransient", "true"), S("Animation", Pose("/p.png", 4))),
                S("Action", A("Name", "Change"), A("Type", "Embedded"), A("Class", "com.group_finity.mascot.action.Transform"),
                    A("Duration", 3), A("TransformMascot", "A"), A("TransformBehavior", "Idle"), S("Animation", Pose("/q.png", 3))))));
        }

        private static XDocument BuildBehaviors()
        {
            return new XDocument(S("Mascot", S("BehaviorList",
                S("Behavior", A("Name", "Main"), A("Action", "Composite"), A("Frequency", 17), A("Duration", 9),
                    S("NextBehaviorList", A("Add", "false"),
                        S("BehaviorReference", A("Name", "Idle"), A("Action", "Stand"), A("Frequency", 2), A("TargetX", 77), A("Duration", 5)),
                        S("BehaviorReference", A("Name", "Idle"), A("Action", "Walk"), A("Frequency", 3), A("TargetX", 88), A("Duration", 6)))),
                S("Behavior", A("Name", "Idle"), A("Action", "Stand"), A("Frequency", 0), A("Hidden", "true"), A("Duration", 99)),
                S("Behavior", A("Name", "BornBehavior"), A("Action", "Born"), A("Frequency", 0)),
                S("Behavior", A("Name", "ChangeBehavior"), A("Action", "Change"), A("Frequency", 0)))));
        }

        private static void SavePng(string path, bool alternate, int width = 4, float dpi = 96, bool alpha = true, int height = 6)
        {
            using (var image = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                image.SetResolution(dpi, dpi);
                int seed = alternate ? 71 : 19;
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                        image.SetPixel(x, y, Color.FromArgb(255, (x * 43 + seed) % 256, (y * 37 + seed) % 256, (x * 17 + y * 13 + seed) % 256));
                if (alpha)
                {
                    image.SetPixel(0, 0, Color.FromArgb(10, 255, 128, 77));
                    image.SetPixel(1, 0, Color.FromArgb(1, 200, 100, 50));
                    image.SetPixel(2, 0, Color.FromArgb(254, 255, 255, 255));
                    image.SetPixel(1, 1, Color.FromArgb(0, 0, 0, 0));
                }
                image.SetPixel(width - 1, height - 1, alternate ? Color.Cyan : Color.Magenta);
                image.Save(path, ImageFormat.Png);
            }
        }

        private sealed class Fixture : IDisposable
        {
            internal readonly string Root, Pack, Output, XmlPath, MapPath;
            private readonly string _actions, _behaviors, _p, _q;
            private readonly List<string> _extraFiles = new List<string>();
            private readonly List<string> _extraDirectories = new List<string>();
            private readonly List<string> _members = new List<string> { "A" };

            internal Fixture()
            {
                string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
                Root = Path.Combine(temp, "tick-pack-" + Guid.NewGuid().ToString("N"));
                Require(string.Equals(Path.GetDirectoryName(Path.GetFullPath(Root)), temp, StringComparison.OrdinalIgnoreCase),
                    "fixture escaped the task temp directory");
                Pack = Path.Combine(Root, "source"); Output = Path.Combine(Root, "output");
                Directory.CreateDirectory(Path.Combine(Pack, "conf"));
                Directory.CreateDirectory(Path.Combine(Pack, "img", "A"));
                _actions = Path.Combine(Pack, "conf", "actions.xml"); _behaviors = Path.Combine(Pack, "conf", "behaviors.xml");
                _p = Path.Combine(Pack, "img", "A", "p.png"); _q = Path.Combine(Pack, "img", "A", "q.png");
                XmlPath = Path.Combine(Output, "A", "animations.xml"); MapPath = Path.Combine(Output, "A", "parity-map.json");
                Actions(BuildActions());
                File.WriteAllText(_behaviors, BuildBehaviors().ToString(), new UTF8Encoding(false));
                SavePng(_p, false); SavePng(_q, true);
            }

            internal void Actions(XDocument document)
            { File.WriteAllText(_actions, document.ToString(), new UTF8Encoding(false)); }

            internal void Behaviors(XDocument document)
            { File.WriteAllText(_behaviors, document.ToString(), new UTF8Encoding(false)); }

            internal void Write(string relative, string content)
            {
                string path = Path.GetFullPath(Path.Combine(Pack, relative.Replace('/', Path.DirectorySeparatorChar)));
                Require(path.StartsWith(Pack + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "fixture write escaped source pack");
                string directory = Path.GetDirectoryName(path);
                var create = new Stack<string>();
                while (!Directory.Exists(directory)) { create.Push(directory); directory = Path.GetDirectoryName(directory); }
                while (create.Count > 0) { directory = create.Pop(); Directory.CreateDirectory(directory); _extraDirectories.Add(directory); }
                File.WriteAllText(path, content, new UTF8Encoding(false));
                if (!_extraFiles.Contains(path)) _extraFiles.Add(path);
            }

            internal void Member(string name)
            {
                string directory = Path.Combine(Pack, "img", name);
                Directory.CreateDirectory(directory);
                _extraDirectories.Add(directory);
                _members.Add(name);
                foreach (string image in new[] { "p", "q" })
                {
                    string path = Path.Combine(directory, image + ".png");
                    SavePng(path, image == "q");
                    _extraFiles.Add(path);
                }
            }

            internal XDocument Convert(string mainMember = null)
            {
                IReadOnlyList<string> paths = mainMember == null ? TickPackEmitter.ConvertPack(Pack, Output) : TickPackEmitter.ConvertPack(Pack, Output, mainMember);
                Require(paths.Count == _members.Count && paths.Contains(XmlPath) && File.Exists(MapPath), "actual emitter did not produce its member XML and parity map");
                return XDocument.Load(XmlPath);
            }

            internal XDocument ConvertSeparate(string name, string mainMember)
            {
                string output = Path.Combine(Root, name);
                Require(string.Equals(Path.GetDirectoryName(output), Root, StringComparison.OrdinalIgnoreCase),
                    "separate conversion output escaped the fixture");
                try
                {
                    TickPackEmitter.ConvertPack(Pack, output, mainMember);
                    return XDocument.Load(Path.Combine(output, "A", "animations.xml"));
                }
                finally
                {
                    foreach (string member in _members)
                    {
                        string directory = Path.Combine(output, member);
                        foreach (string file in new[] { "animations.xml", "parity-map.json" })
                        {
                            string path = Path.Combine(directory, file);
                            if (File.Exists(path)) File.Delete(path);
                        }
                        if (Directory.Exists(directory)) Directory.Delete(directory, false);
                    }
                    if (Directory.Exists(output)) Directory.Delete(output, false);
                }
            }

            public void Dispose()
            {
                foreach (string member in _members)
                {
                    string directory = Path.Combine(Output, member);
                    foreach (string file in new[] { Path.Combine(directory, "animations.xml"), Path.Combine(directory, "parity-map.json") })
                        if (File.Exists(file)) File.Delete(file);
                    if (Directory.Exists(directory)) Directory.Delete(directory, false);
                }
                foreach (string file in _extraFiles) if (File.Exists(file)) File.Delete(file);
                foreach (string directory in _extraDirectories.OrderByDescending(d => d.Length))
                    if (Directory.Exists(directory)) Directory.Delete(directory, false);
                foreach (string file in new[] { _actions, _behaviors, _p, _q, XmlPath, MapPath })
                    if (File.Exists(file)) File.Delete(file);
                foreach (string directory in new[] { Path.Combine(Output, "A"), Output, Path.Combine(Pack, "img", "A"),
                    Path.Combine(Pack, "img"), Path.Combine(Pack, "conf"), Pack, Root })
                    if (Directory.Exists(directory)) Directory.Delete(directory, false);
                Require(!Directory.Exists(Root), "temporary tick emitter fixture remains");
            }
        }
    }
}
