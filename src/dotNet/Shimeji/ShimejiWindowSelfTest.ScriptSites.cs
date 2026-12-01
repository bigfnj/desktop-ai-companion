using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;

namespace DesktopAICompanion.Shimeji
{
    internal static partial class ShimejiWindowSelfTest
    {
        private const string SdAction = "Sd|conf/actions.xml|/Mascot[1]/ActionList[1]/Action[";
        private const string SdBehaviour = "Sd|conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/";

        /// <summary>
        /// The script-draw fixture (marathon-1201 lane sdraw, CONTRACT v1.5 12.2): a drawing program in every compiled slot
        /// kind. The route's edge to Go (10) and Go's own next edge carry conditions; Go binds Duration onto Seq (20), whose
        /// only child, a reference to Walk (30), binds Draggable; Walk has a two-call frame-cached Draggable, a literal
        /// Duration, a call-free action-cached TargetX, a guard whose when, duration and draggable each draw, and a first
        /// variant whose when draws.
        /// </summary>
        private static XmlData.RootNode SdDocument()
        {
            var still = new XmlData.MovingNode { X = "0", Y = "0", Interval = "40" };
            Func<int, string, XmlData.AnimationNode> node = (id, name) => new XmlData.AnimationNode
            {
                Id = id, Name = name, Start = still, End = still,
                Sequence = new XmlData.SequenceNode { RepeatCount = "0", Next = new XmlData.NextNode[0] },
            };
            Func<int, int, XmlData.PoseNode> pose = (frame, ticks) => new XmlData.PoseNode { Frame = frame, Ticks = ticks };
            XmlData.AnimationNode route = node(1, "route");
            route.Route = new XmlData.RouteNode();
            route.Sequence.Next = new[] { new XmlData.NextNode { Value = 10, Probability = 1, When = "Math.random() < 2" } };
            XmlData.AnimationNode go = node(10, "beh:Go");
            go.Behaviour = new XmlData.BehaviourNode
            {
                Name = "Go", Runs = "Seq", Frequency = 1,
                Bind = new[] { new XmlData.BindNode { Name = "Duration", Value = "Math.random() < 2 ? 50 : 60", Cache = "action" } },
            };
            go.Sequence.Next = new[] { new XmlData.NextNode { Value = 10, Probability = 1, When = "Math.random() >= 0" } };
            XmlData.AnimationNode seq = node(20, "Seq");
            seq.Act = new XmlData.ActNode
            {
                Type = "Sequence",
                Children = new XmlData.ChildrenNode
                {
                    Mode = "sequence",
                    Child = new[]
                    {
                        new XmlData.CompositeChildNode
                        {
                            Animation = "Walk",
                            Bind = new[] { new XmlData.BindNode { Name = "Draggable", Value = "Math.random() < 2", Cache = "action" } },
                        },
                    },
                },
            };
            XmlData.AnimationNode walk = node(30, "Walk");
            walk.Act = new XmlData.ActNode
            {
                Type = "Stay", Border = "Floor",
                Params = new[]
                {
                    new XmlData.ParamNode { Name = "Duration", Value = "3", Cache = "none" },
                    new XmlData.ParamNode { Name = "Draggable", Value = "Math.random() < 2 && Math.random() < 3", Cache = "frame" },
                    new XmlData.ParamNode { Name = "TargetX", Value = "1 + 2", Cache = "action" },
                },
                Guard = new XmlData.GuardNode { When = "Math.random() < 2", Duration = "Math.random() < 2 ? 3 : 4", Draggable = "Math.random() < 2" },
                Variants = new XmlData.VariantsNode
                {
                    Variant = new[]
                    {
                        new XmlData.VariantNode { When = "Math.random() < 2", Pose = new[] { pose(0, 1) } },
                        new XmlData.VariantNode { Pose = new[] { pose(1, 1) } },
                    },
                },
            };
            return new XmlData.RootNode
            {
                Header = new XmlData.HeaderNode { Title = "Sd", Features = "tick actions behaviours expressions", Clock = "tick" },
                Image = new XmlData.ImageNode
                {
                    TilesX = 2, TilesY = 1, Png = PngHeader(128, 64),
                    AnchorX = 32, AnchorXSpecified = true, AnchorY = 64, AnchorYSpecified = true,
                },
                Animations = new XmlData.AnimationsNode { Animation = new[] { route, go, seq, walk } },
            };
        }

        /// <summary>One call of a scriptDrawSites row, its fields in the contract's order.</summary>
        private static string SdCall(int ordinal, int offset, string refKey, string attribute, int sourceOrdinal)
        {
            return "{\"ordinal\":" + ordinal + ",\"emittedOffset\":" + offset + ",\"sourceRefKey\":" + JsonLine.Quote(refKey)
                + ",\"sourceAttribute\":" + JsonLine.Quote(attribute) + ",\"sourceOrdinal\":" + sourceOrdinal + "}";
        }

        private static string SdRow(string slot, string value, string cache, params string[] calls)
        {
            return "{\"slot\":" + JsonLine.Quote(slot) + ",\"emittedValue\":" + JsonLine.Quote(value) + ",\"emittedCache\":" + JsonLine.Quote(cache)
                + ",\"calls\":[" + string.Join(",", calls) + "]}";
        }

        /// <summary>The complete rows for <see cref="SdDocument"/>, one per drawing program, in the order the slots are
        /// listed in its summary. Offsets are the UTF-16 positions of each Math token.</summary>
        private static List<string> SdRows()
        {
            return new List<string>
            {
                SdRow("edge:1:0", "Math.random() < 2", "none", SdCall(1, 0, SdBehaviour + "Condition[1]", "Condition", 1)),
                SdRow("behaviour:10:Duration", "Math.random() < 2 ? 50 : 60", "action", SdCall(1, 0, SdBehaviour + "Condition[1]/Behavior[1]", "Duration", 1)),
                SdRow("edge:10:0", "Math.random() >= 0", "none",
                    SdCall(1, 0, SdBehaviour + "Condition[1]/Behavior[1]/NextBehaviorList[1]/BehaviorReference[1]", "Condition", 1)),
                SdRow("child:20:0:Draggable", "Math.random() < 2", "action", SdCall(1, 0, SdAction + "1]/ActionReference[1]", "Draggable", 1)),
                SdRow("action:30:Draggable", "Math.random() < 2 && Math.random() < 3", "frame",
                    SdCall(1, 0, SdAction + "2]", "Draggable", 1), SdCall(2, 21, SdAction + "2]", "Draggable", 2)),
                SdRow("guard:30:when", "Math.random() < 2", "none", SdCall(1, 0, SdAction + "2]", "Condition", 1)),
                SdRow("guard:30:duration", "Math.random() < 2 ? 3 : 4", "none", SdCall(1, 0, SdAction + "2]", "Duration", 1)),
                SdRow("guard:30:draggable", "Math.random() < 2", "none", SdCall(1, 0, SdAction + "2]", "Draggable", 1)),
                SdRow("variant:30:0", "Math.random() < 2", "none", SdCall(1, 0, SdAction + "2]/Animation[1]", "Condition", 1)),
            };
        }

        /// <summary>A map for <see cref="SdDocument"/>: map/4 by default, <paramref name="rows"/> the raw scriptDrawSites text
        /// (null leaves the property out), <paramref name="extra"/> further raw top-level members (each starting with a comma).</summary>
        private static string SdMap(string rows, string schema = ParityMap.SchemaV4, string extra = "")
        {
            return "{\"schema\":" + JsonLine.Quote(schema) + ",\"imageSet\":\"Sd\","
                + "\"frames\":[{\"frame\":0,\"image\":\"img/Sd/a.png\"},{\"frame\":1,\"image\":\"img/Sd/b.png\"}],"
                + "\"actions\":{\"20\":" + JsonLine.Quote(SdAction + "1]") + ",\"30\":" + JsonLine.Quote(SdAction + "2]") + "},"
                + "\"children\":{\"20:0\":" + JsonLine.Quote(SdAction + "1]/ActionReference[1]") + "},"
                + "\"behaviours\":{\"10\":" + JsonLine.Quote(SdBehaviour + "Condition[1]/Behavior[1]") + "},"
                + "\"sourceNames\":{},\"poses\":{\"30:0:0\":" + ParPoseValue("Sd", 2, 1, 1) + ",\"30:1:0\":" + ParPoseValue("Sd", 2, 2, 1) + "},"
                + "\"soundParameters\":[]" + (rows == null ? "" : ",\"scriptDrawSites\":" + rows) + extra + "}";
        }

        /// <summary>
        /// marathon-1201 lane sdraw, the host half of CONTRACT v1.5 12.2: ParityMap reads shimeji-parity-map/4 beside map/3,
        /// enumerates the compiled slots, checks every scriptDrawSites row against its compiled program, refuses the whole map
        /// on any violation by a named reason, and binds each program's call table by the program OBJECT. One map per rule,
        /// each breaking exactly that rule, and each label compares the reader's whole message with a message declared here, so
        /// another refusal or another exception type (SdApply names its type) fails rather than substitutes. Its own try:
        /// an exception here must not hide another lane's labels.
        /// </summary>
        private static void CheckParityScriptSites(Action<bool, string> check, string root)
        {
            try
            {
                XmlData.RootNode document = SdDocument();
                List<string> complete = SdRows();
                Func<IEnumerable<string>, string> table = rows => "[" + string.Join(",", rows) + "]";
                Func<int, string, string> swap = (index, replacement) =>
                {
                    var changed = new List<string>(complete);
                    changed[index] = replacement;
                    return SdMap(table(changed));
                };
                Func<string, string> apply = json => ParApply(json, document);
                Action<string, string, string> exact = (label, json, expected) =>
                {
                    string got = apply(json);
                    check(got == expected, label + " (" + (got ?? "accepted") + (got == expected ? "" : "; declared " + (expected ?? "accepted")) + ")");
                };
                // Several shapes of one rule under one label: each part must give its own declared message.
                Action<string, List<KeyValuePair<string, string>>> parts = (label, cases) =>
                {
                    var wrong = new List<string>();
                    foreach (KeyValuePair<string, string> c in cases)
                    {
                        string got = apply(c.Key);
                        if (got != c.Value) wrong.Add((got ?? "accepted") + " where " + c.Value);
                    }
                    check(wrong.Count == 0, label + " (" + (wrong.Count == 0 ? cases.Count + " shapes" : string.Join("; ", wrong)) + ")");
                };
                const string at = "parity map scriptDrawSites row ";
                const string badRef = "has a sourceRefKey that is not imageSet|file|path with a pack-relative configuration file and every step from the root LocalName[k]";

                // The WITNESS: every slot kind, accepted, and each compiled program finds its own call table by identity.
                ParityMap witness = ParityMap.Parse(SdMap(table(complete)));
                TickType witnessType = TickType.Compile("Sd", document);
                string witnessFault = null;
                try { witness.Apply(witnessType, document); }
                catch (Exception e) { witnessFault = e.GetType().Name + ": " + e.Message; }
                var bound = new List<string>();
                TickActDef walk = witnessType.ActionsById[30];
                var programs = new List<KeyValuePair<string, ScriptProgram>>
                {
                    new KeyValuePair<string, ScriptProgram>("edge:1:0", witnessType.Root[0].When),
                    new KeyValuePair<string, ScriptProgram>("behaviour:10:Duration", witnessType.BehavioursById[10].Binds["Duration"].Program),
                    new KeyValuePair<string, ScriptProgram>("edge:10:0", witnessType.BehavioursById[10].Next[0].When),
                    new KeyValuePair<string, ScriptProgram>("child:20:0:Draggable", witnessType.ActionsById[20].Children[0].Binds["Draggable"].Program),
                    new KeyValuePair<string, ScriptProgram>("action:30:Draggable", walk.Params["Draggable"].Program),
                    new KeyValuePair<string, ScriptProgram>("guard:30:when", walk.GuardWhen),
                    new KeyValuePair<string, ScriptProgram>("guard:30:duration", walk.GuardDuration),
                    new KeyValuePair<string, ScriptProgram>("guard:30:draggable", walk.GuardDraggable),
                    new KeyValuePair<string, ScriptProgram>("variant:30:0", walk.Variants[0].When),
                    new KeyValuePair<string, ScriptProgram>("action:30:TargetX", walk.Params["TargetX"].Program),
                };
                foreach (KeyValuePair<string, ScriptProgram> p in programs)
                {
                    ParityMap.ScriptSite[] sites;
                    var described = new List<string>();
                    if (witness.TryGetScriptSites(p.Value, out sites))
                        foreach (ParityMap.ScriptSite s in sites) described.Add(s.RefKey.Substring(s.RefKey.LastIndexOf('/') + 1) + " " + s.Attribute + " " + s.SourceOrdinal);
                    bound.Add(p.Key + (sites == null ? " none" : " [" + string.Join(", ", described) + "]"));
                }
                string boundText = string.Join("; ", bound);
                check(witnessFault == null && witness.Version == 4 && witness.ScriptSitesVerified && boundText == "edge:1:0 [Condition[1] Condition 1]; "
                      + "behaviour:10:Duration [Behavior[1] Duration 1]; edge:10:0 [BehaviorReference[1] Condition 1]; "
                      + "child:20:0:Draggable [ActionReference[1] Draggable 1]; action:30:Draggable [Action[2] Draggable 1, Action[2] Draggable 2]; "
                      + "guard:30:when [Action[2] Condition 1]; guard:30:duration [Action[2] Duration 1]; guard:30:draggable [Action[2] Draggable 1]; "
                      + "variant:30:0 [Animation[1] Condition 1]; action:30:TargetX none",
                    "parity map/4: WITNESS a complete map/4 with a row in every slot kind is accepted, and each program finds its own call table ("
                    + (witnessFault ?? boundText) + ")");

                // Legacy: the same document with a map/3 binds no call table, and map/3 keeps its own top-level rule.
                ParityMap legacy = ParityMap.Parse(SdMap(null, ParityMap.Schema));
                string legacyFault = null;
                try { legacy.Apply(TickType.Compile("Sd", document), document); }
                catch (Exception e) { legacyFault = e.GetType().Name + ": " + e.Message; }
                // A map/3 holding scriptDrawSites stays refused by map/3's own unknown-property rule, which the existing label
                // "parity map/3: an unknown top-level property is refused" pins; a second label here would fail beside it.
                check(legacyFault == null && legacy.Version == 3 && !legacy.ScriptSitesVerified,
                    "parity map/3: WITNESS a map/3 still binds beside map/4, as legacy, with no call table (" + (legacyFault ?? "version " + legacy.Version) + ")");
                exact("parity map/4: an unknown top-level property is refused by the map/4 rule", SdMap(table(complete), extra: ",\"extra\":1"),
                    "parity map has the top-level property 'extra'; map/4 allows only schema, imageSet, frames, actions, children, behaviours, sourceNames, poses, soundParameters and scriptDrawSites");

                // Row shape.
                exact("parity map/4: scriptDrawSites absent is refused", SdMap(null), "parity map has no scriptDrawSites (map/4 requires the array)");
                exact("parity map/4: scriptDrawSites that is not an array is refused", SdMap("{}"), "parity map scriptDrawSites is not an array");
                exact("parity map/4: a row that is not an object is refused", swap(0, "\"x\""), at + "0 is not an object");
                exact("parity map/4: a row repeating a property is refused", swap(0, complete[0].Replace("\"emittedCache\":\"none\"", "\"emittedCache\":\"none\",\"emittedCache\":\"none\"")),
                    at + "0 repeats its property 'emittedCache'");
                exact("parity map/4: a row with an unknown property is refused", swap(0, complete[0].Replace("\"emittedCache\":\"none\"", "\"emittedCache\":\"none\",\"site\":1")),
                    at + "0 has the property 'site'; a script draw row holds only slot, emittedValue, emittedCache and calls");
                exact("parity map/4: a row missing a property is refused", swap(0, complete[0].Replace(",\"emittedCache\":\"none\"", "")), at + "0 lacks emittedCache");
                exact("parity map/4: a row field that is not a string is refused", swap(0, complete[0].Replace("\"emittedCache\":\"none\"", "\"emittedCache\":0")),
                    at + "0 has emittedCache that is not a string");
                exact("parity map/4: an emittedCache outside action, frame and none is refused", swap(0, complete[0].Replace("\"emittedCache\":\"none\"", "\"emittedCache\":\"never\"")),
                    at + "0 has emittedCache 'never', not action, frame or none");
                var slots = new List<KeyValuePair<string, string>>();
                // No leading-zero shape here: CanonicalFault's own pose-key label pins that rule, and this label would be a second
                // failure for its existing mutant.
                foreach (string bad in new[] { "act:30:Draggable", "action:30:", "action:30", "child:20:0", "child:20:x:Draggable",
                    "guard:30:Condition", "variant:30:0:1", "edge:1:-1", "behaviour::Duration" })
                    slots.Add(new KeyValuePair<string, string>(swap(4, complete[4].Replace("\"action:30:Draggable\"", JsonLine.Quote(bad))),
                        at + "4 has the slot '" + bad + "', which is not a slot key"));
                parts("parity map/4: a slot that is not a slot key is refused, in each malformed shape", slots);
                exact("parity map/4: calls that is not an array is refused", swap(0, SdRow("edge:1:0", "Math.random() < 2", "none").Replace("\"calls\":[]", "\"calls\":{}")),
                    at + "0 has calls that is not an array");
                exact("parity map/4: an empty calls array is refused", swap(0, SdRow("edge:1:0", "Math.random() < 2", "none")),
                    at + "0 has no calls (a row names a program with at least one direct call)");

                // Call shape.
                string call0 = SdCall(1, 0, SdBehaviour + "Condition[1]", "Condition", 1);
                Func<string, string> withCall = replacement => swap(0, SdRow("edge:1:0", "Math.random() < 2", "none", replacement));
                exact("parity map/4: a call that is not an object is refused", withCall("1"), at + "0 call 0 is not an object");
                exact("parity map/4: a call repeating a property is refused", withCall(call0.Replace("\"ordinal\":1,", "\"ordinal\":1,\"ordinal\":1,")),
                    at + "0 call 0 repeats its property 'ordinal'");
                exact("parity map/4: a call with an unknown property is refused", withCall(call0.Replace("\"ordinal\":1,", "\"ordinal\":1,\"k\":1,")),
                    at + "0 call 0 has the property 'k'; a call holds only ordinal, emittedOffset, sourceRefKey, sourceAttribute and sourceOrdinal");
                exact("parity map/4: a call missing a property is refused", withCall(call0.Replace(",\"sourceOrdinal\":1", "")), at + "0 call 0 lacks sourceOrdinal");
                exact("parity map/4: a call string field that is not a string is refused", withCall(call0.Replace("\"sourceAttribute\":\"Condition\"", "\"sourceAttribute\":1")),
                    at + "0 call 0 has sourceAttribute that is not a string");
                var numbers = new List<KeyValuePair<string, string>>();
                foreach (KeyValuePair<string, string> n in new[]
                {
                    new KeyValuePair<string, string>("\"ordinal\":1", "\"ordinal\":1.0"), new KeyValuePair<string, string>("\"emittedOffset\":0", "\"emittedOffset\":-0"),
                    new KeyValuePair<string, string>("\"sourceOrdinal\":1", "\"sourceOrdinal\":\"1\""), new KeyValuePair<string, string>("\"emittedOffset\":0", "\"emittedOffset\":2147483648"),
                })
                {
                    string field = n.Key.Substring(1, n.Key.IndexOf('"', 1) - 1);
                    numbers.Add(new KeyValuePair<string, string>(withCall(call0.Replace(n.Key, n.Value)),
                        at + "0 call 0 has " + field + " " + n.Value.Substring(n.Value.IndexOf(':') + 1) + ", not a canonical nonnegative Int32"));
                }
                parts("parity map/4: a call number that is not a canonical nonnegative Int32 is refused", numbers);
                exact("parity map/4: a call whose ordinal is not its position is refused", withCall(call0.Replace("\"ordinal\":1,", "\"ordinal\":2,")),
                    at + "0 call 0 has ordinal 2 at position 1");
                var refKeys = new List<KeyValuePair<string, string>>();
                foreach (string bad in new[] { "Sd|/Mascot[1]/BehaviorList[1]/Condition[1]", "Sd|conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Condition",
                    "Sd|conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Condition[0]", "Sd|conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/[1]",
                    // Four parts, the third a valid path: only the part count refuses it.
                    "Sd|conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Condition[1]|/Mascot[1]/BehaviorList[1]/Condition[1]" })
                    refKeys.Add(new KeyValuePair<string, string>(withCall(SdCall(1, 0, bad, "Condition", 1)), at + "0 call 0 " + badRef));
                parts("parity map/4: a malformed sourceRefKey is refused", refKeys);

                // The whole key, not only its last step (Codex A's review of cf7a7437): a configuration file, and every step
                // from the root LocalName[i]. Each rule's label holds the reader's message and a run's: exit 2 and no trace,
                // so no state is written. The run legs use the complete document with only that row's reference changed.
                Func<string, string, string[]> refRun = ParRunner(Path.Combine(root, "refkeys"), "Sd", "Go");
                string refXml = Serialize(document, Color.Red, Color.Blue);
                Func<string, string> refusedByRun = json =>
                {
                    string reader = apply(json);
                    string[] run = refRun(refXml, json);
                    return reader == at + "0 call 0 " + badRef && run[0] == "2" && run[1] == null && run[2].Contains("refused " + run[3] + ": " + at + "0 call 0 " + badRef)
                        ? null : "reader " + (reader ?? "accepted") + "; run exit " + run[0] + (run[1] == null ? ", no trace" : ", a trace");
                };
                string noFile = refusedByRun(withCall(SdCall(1, 0, "Sd||/Mascot[1]/BehaviorList[1]/Condition[1]", "Condition", 1)));
                check(noFile == null, "parity map/4: a sourceRefKey with an empty configuration filename is refused, by the reader and by a run before any state ("
                    + (noFile ?? "both refused") + ")");
                var paths = new List<string>();
                foreach (string bad in new[] { "Sd|conf/behaviors.xml|/Mascot[1]/BehaviorList/Condition[1]", "Sd|conf/behaviors.xml|/Mascot[1]//Condition[1]",
                    "Sd|conf/behaviors.xml|Mascot[1]/BehaviorList[1]/Condition[1]" })
                {
                    string fault = refusedByRun(withCall(SdCall(1, 0, bad, "Condition", 1)));
                    if (fault != null) paths.Add(bad + ": " + fault);
                }
                check(paths.Count == 0, "parity map/4: a sourceRefKey path that is not rooted with every step LocalName[i] is refused, by the reader and by a run before any state ("
                    + (paths.Count == 0 ? "an unindexed intermediate step, an empty step and an unrooted path" : string.Join("; ", paths)) + ")");
                var rooted = new List<string>();
                foreach (string bad in new[] { "Sd|/conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Condition[1]", "Sd|C:/conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Condition[1]" })
                {
                    string fault = refusedByRun(withCall(SdCall(1, 0, bad, "Condition", 1)));
                    if (fault != null) rooted.Add(bad + ": " + fault);
                }
                check(rooted.Count == 0, "parity map/4: a sourceRefKey whose configuration file is not pack-relative is refused, by the reader and by a run before any state ("
                    + (rooted.Count == 0 ? "a rooted and a drive-qualified file" : string.Join("; ", rooted)) + ")");
                string slashed = refusedByRun(withCall(SdCall(1, 0, "Sd|conf" + (char)92 + "behaviors.xml|/Mascot[1]/BehaviorList[1]/Condition[1]", "Condition", 1)));
                check(slashed == null, "parity map/4: a sourceRefKey whose configuration file uses a backslash is refused, by the reader and by a run before any state ("
                    + (slashed ?? "both refused") + ")");
                // An NCName, so a Unicode local name passes (the control) and a name with a space does not.
                string spaced = refusedByRun(withCall(SdCall(1, 0, "Sd|conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Behavior Condition[1]", "Condition", 1)));
                string unicode = apply(withCall(SdCall(1, 0, "Sd|conf/behaviors.xml|/Mascot[1]/" + "\u884c\u52d5\u30ea\u30b9\u30c8" + "[1]/Condition[1]", "Condition", 1)));
                check(spaced == null && unicode == null, "parity map/4: a sourceRefKey step whose name is no XML local name is refused, by the reader and by a run before any state, "
                    + "and a Unicode local name is accepted (" + (spaced ?? "space refused") + "; Unicode control " + (unicode ?? "accepted") + ")");
                exact("parity map/4: a sourceRefKey naming another member is refused", withCall(SdCall(1, 0, "Other|conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Condition[1]", "Condition", 1)),
                    at + "0 call 0 has a sourceRefKey in image set 'Other', not 'Sd'");
                exact("parity map/4: an empty sourceAttribute is refused", withCall(SdCall(1, 0, SdBehaviour + "Condition[1]", "", 1)), at + "0 call 0 has an empty sourceAttribute");
                // Source blocks: the two-call Draggable row re-told as three calls of a merged guard-like slot would not bind, so the
                // block rules are read on that row's own two calls, against blocks a third reference interleaves.
                string draggable = "action:30:Draggable", draggableValue = "Math.random() < 2 && Math.random() < 3";
                exact("parity map/4: a source block that is not contiguous is refused",
                    swap(4, SdRow(draggable, draggableValue, "frame", SdCall(1, 0, SdAction + "2]", "Draggable", 1), SdCall(2, 21, SdAction + "2]", "TargetX", 1),
                        SdCall(3, 21, SdAction + "2]", "Draggable", 2))),
                    at + "4 call 2 reopens the calls of Draggable at " + SdAction + "2] after another source block (each block is contiguous)");
                exact("parity map/4: a source block not numbered from 1 is refused",
                    swap(4, SdRow(draggable, draggableValue, "frame", SdCall(1, 0, SdAction + "2]", "Draggable", 2), SdCall(2, 21, SdAction + "2]", "Draggable", 3))),
                    at + "4 call 0 has sourceOrdinal 2 where its source block gives 1");

                // Binding.
                var repeated = new List<string>(complete) { complete[0] };
                exact("parity map/4: a repeated slot is refused", SdMap(table(repeated)), at + "9 repeats the slot 'edge:1:0'");
                var nothing = new List<KeyValuePair<string, string>>();
                foreach (string none in new[] { "action:99:Draggable", "edge:1:5", "child:20:1:Draggable", "variant:30:1", "guard:20:when", "behaviour:10:TargetX" })
                {
                    var plus = new List<string>(complete) { SdRow(none, "Math.random() < 2", "none", SdCall(1, 0, SdAction + "2]", "Draggable", 1)) };
                    nothing.Add(new KeyValuePair<string, string>(SdMap(table(plus)), at + "9 names '" + none + "', which is no compiled definition (surplus)"));
                }
                parts("parity map/4: a slot naming no compiled definition is refused as surplus", nothing);
                var literal = new List<string>(complete) { SdRow("action:30:Duration", "3", "none", SdCall(1, 0, SdAction + "2]", "Duration", 1)) };
                exact("parity map/4: a slot naming a literal is refused as surplus", SdMap(table(literal)), at + "9 names 'action:30:Duration', which compiles to no program (surplus)");
                var callFree = new List<string>(complete) { SdRow("action:30:TargetX", "1 + 2", "action", SdCall(1, 0, SdAction + "2]", "TargetX", 1)) };
                exact("parity map/4: a slot whose program has no direct call is refused as surplus", SdMap(table(callFree)),
                    at + "9 names 'action:30:TargetX', whose program has no direct call (surplus)");
                exact("parity map/4: an emittedValue that is not the program's source is refused",
                    swap(5, complete[5].Replace("\"Math.random() < 2\"", "\"Math.random() <  2\"")),
                    at + "5 has emittedValue 'Math.random() <  2', not the source 'Math.random() < 2' of the program at 'guard:30:when'");
                var caches = new List<KeyValuePair<string, string>>
                {
                    new KeyValuePair<string, string>(swap(4, complete[4].Replace("\"frame\"", "\"action\"")),
                        at + "4 has emittedCache 'action', but the definition at 'action:30:Draggable' compiles with cache frame"),
                    new KeyValuePair<string, string>(swap(5, complete[5].Replace("\"none\"", "\"frame\"")),
                        at + "5 has emittedCache 'frame', but the definition at 'guard:30:when' compiles with cache none"),
                };
                parts("parity map/4: an emittedCache other than the definition's compiled cache is refused", caches);
                exact("parity map/4: a row missing one of its program's calls is refused",
                    swap(4, SdRow(draggable, draggableValue, "frame", SdCall(1, 0, SdAction + "2]", "Draggable", 1))),
                    at + "4 has 1 calls, but the program at 'action:30:Draggable' has 2 direct calls (missing call)");
                exact("parity map/4: a row with a call its program does not have is refused",
                    swap(5, SdRow("guard:30:when", "Math.random() < 2", "none", SdCall(1, 0, SdAction + "2]", "Condition", 1), SdCall(2, 0, SdAction + "2]", "Condition", 2))),
                    at + "5 has 2 calls, but the program at 'guard:30:when' has 1 direct calls (surplus call)");
                exact("parity map/4: a call at the wrong offset is refused",
                    swap(4, SdRow(draggable, draggableValue, "frame", SdCall(1, 0, SdAction + "2]", "Draggable", 1), SdCall(2, 20, SdAction + "2]", "Draggable", 2))),
                    at + "4 call 1 has emittedOffset 20, but direct call 2 of the program at 'action:30:Draggable' is at 21 (wrong offset)");
                // The run legs: the complete map/4 runs to a trace (WITNESS); a map/4 missing a row is refused by the reader and
                // by a run, exit 2 with no trace, never run as legacy. One label, so removing the rule fails one label.
                Func<string, string, string[]> runMap = ParRunner(root, "Sd", "Go");
                string xml = Serialize(document, Color.Red, Color.Blue);
                string[] good = runMap(xml, SdMap(table(complete)));
                check(good[0] != "2" && good[1] != null,
                    "parity map/4: WITNESS a run reads the complete map/4 and writes a trace (exit " + good[0] + (good[1] == null ? ", no trace: " + OneLine(good[2]) : ", a trace") + ")");
                var short1 = new List<string>(complete);
                short1.RemoveAt(6);
                const string missing = "parity map has no scriptDrawSites row for the program at 'guard:30:duration' (missing)";
                string missingReader = apply(SdMap(table(short1)));
                string[] refused = runMap(xml, SdMap(table(short1)));
                check(missingReader == missing && refused[0] == "2" && refused[1] == null && refused[2].Contains("refused " + refused[3] + ": " + missing),
                    "parity map/4: a drawing program with no row is refused as missing, by the reader and by a run (exit 2, no trace, never legacy) ("
                    + (missingReader ?? "accepted") + "; run exit " + refused[0] + (refused[1] == null ? ", no trace: " : ", a trace: ") + OneLine(refused[2]) + ")");
            }
            catch (Exception e)
            {
                check(false, "parity map/4: the script-site binding checks ran without an exception: " + e);
            }
        }
    }
}
