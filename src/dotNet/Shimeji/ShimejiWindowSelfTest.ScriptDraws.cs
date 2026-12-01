using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace DesktopAICompanion.Shimeji
{
    internal static partial class ShimejiWindowSelfTest
    {
        /// <summary>A member's nodes: the route to one behaviour (10, "Go") running <paramref name="runs"/>, then the actions.
        /// Every action is a Floor Stay with one image pose unless the caller set its act.</summary>
        private static XmlData.RootNode ScDocument(string title, XmlData.AnimationNode go, params XmlData.AnimationNode[] actions)
        {
            XmlData.AnimationNode route = ScNode(1, "route");
            route.Route = new XmlData.RouteNode();
            route.Sequence.Next = new[] { new XmlData.NextNode { Value = 10, Probability = 1 } };
            var nodes = new List<XmlData.AnimationNode> { route, go };
            nodes.AddRange(actions);
            return new XmlData.RootNode
            {
                Header = new XmlData.HeaderNode { Title = title, Features = "tick actions behaviours expressions lifecycle", Clock = "tick" },
                Image = new XmlData.ImageNode
                {
                    TilesX = 2, TilesY = 1, Png = PngHeader(128, 64),
                    AnchorX = 32, AnchorXSpecified = true, AnchorY = 64, AnchorYSpecified = true,
                },
                Animations = new XmlData.AnimationsNode { Animation = nodes.ToArray() },
            };
        }

        private static XmlData.AnimationNode ScNode(int id, string name)
        {
            var still = new XmlData.MovingNode { X = "0", Y = "0", Interval = "40" };
            return new XmlData.AnimationNode
            {
                Id = id, Name = name, Start = still, End = still,
                Sequence = new XmlData.SequenceNode { RepeatCount = "0", Next = new XmlData.NextNode[0] },
            };
        }

        private static XmlData.AnimationNode ScGo(string runs, params XmlData.BindNode[] binds)
        {
            XmlData.AnimationNode go = ScNode(10, "beh:Go");
            go.Behaviour = new XmlData.BehaviourNode { Name = "Go", Runs = runs, Frequency = 1, Bind = binds.Length == 0 ? null : binds };
            return go;
        }

        private static XmlData.AnimationNode ScStay(int id, string name, XmlData.GuardNode guard, params XmlData.ParamNode[] parameters)
        {
            XmlData.AnimationNode node = ScNode(id, name);
            node.Act = new XmlData.ActNode
            {
                Type = "Stay", Border = "Floor", Params = parameters.Length == 0 ? null : parameters, Guard = guard,
                Variants = new XmlData.VariantsNode { Variant = new[] { new XmlData.VariantNode { Pose = new[] { new XmlData.PoseNode { Frame = 0, Ticks = 1 } } } } },
            };
            return node;
        }

        /// <summary>Skip (Sk): Go runs Skip (30), whose action-cached Duration skips its first direct call, so every draw of
        /// it is the second call.</summary>
        private static XmlData.RootNode SkDocument()
        {
            return ScDocument("Sk", ScGo("Skip"), ScStay(30, "Skip", null,
                new XmlData.ParamNode { Name = "Duration", Value = "false ? Math.random() : 3 + Math.random() * 0", Cache = "action" }));
        }

        /// <summary>Cached binding (Cb): Go binds an action-cached Duration onto Hold (30), whose guard reads it by name.</summary>
        private static XmlData.RootNode CbDocument()
        {
            return ScDocument("Cb", ScGo("Hold", new XmlData.BindNode { Name = "Duration", Value = "Math.random() * 0 + 6", Cache = "action" }),
                ScStay(30, "Hold", new XmlData.GuardNode { When = "Duration > 0" }));
        }

        /// <summary>Transform (Ta): Go runs Seq (20) of Morph (30), a one-tick Transform into Tb whose behaviour Tb lacks, so
        /// the companion carries on as Tb in Ta's Seq, then Stand (31), whose frame-cached Duration draws every tick.</summary>
        private static XmlData.RootNode TaDocument()
        {
            XmlData.AnimationNode seq = ScNode(20, "Seq");
            seq.Act = new XmlData.ActNode
            {
                Type = "Sequence",
                Children = new XmlData.ChildrenNode
                {
                    Mode = "sequence",
                    Child = new[] { new XmlData.CompositeChildNode { Animation = "Morph" }, new XmlData.CompositeChildNode { Animation = "Stand" } },
                },
            };
            XmlData.AnimationNode morph = ScNode(30, "Morph");
            morph.Act = new XmlData.ActNode
            {
                Type = "Embedded", Class = "Transform",
                Params = new[]
                {
                    new XmlData.ParamNode { Name = "TransformMascot", Value = "Tb", Cache = "none" },
                    new XmlData.ParamNode { Name = "TransformBehavior", Value = "Missing", Cache = "none" },
                },
                Variants = new XmlData.VariantsNode { Variant = new[] { new XmlData.VariantNode { Pose = new[] { new XmlData.PoseNode { Frame = 0, Ticks = 1 } } } } },
            };
            XmlData.RootNode ta = ScDocument("Ta", ScGo("Seq"), seq, morph,
                ScStay(31, "Stand", null, new XmlData.ParamNode { Name = "Duration", Value = "Math.random() * 0 + 50", Cache = "frame" }));
            ta.Header.Features += " packs";   // TransformMascot names another pack member
            return ta;
        }

        private static XmlData.RootNode TbDocument()
        {
            return ScDocument("Tb", ScGo("Idle"), ScStay(30, "Idle", null, new XmlData.ParamNode { Name = "Duration", Value = "50", Cache = "none" }));
        }

        private static string ScAction(string set, string path) { return set + "|conf/actions.xml|/Mascot[1]/ActionList[1]/" + path; }
        private static string ScBehaviour(string set) { return set + "|conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Behavior[1]"; }

        /// <summary>A map for an Sc document: <paramref name="actions"/> as "id=Action[n]" pairs, poses of each action's one
        /// variant and pose (Pose[1] of Animation[1] of its Action[n]), the optional children "node:index=path", and the raw
        /// scriptDrawSites (null leaves it out, for a map/3).</summary>
        private static string ScMap(string set, string schema, string[] actions, string[] children, string rows, string[] posed = null)
        {
            var b = new StringBuilder("{\"schema\":" + JsonLine.Quote(schema) + ",\"imageSet\":" + JsonLine.Quote(set)
                + ",\"frames\":[{\"frame\":0,\"image\":\"img/" + set + "/a.png\"},{\"frame\":1,\"image\":\"img/" + set + "/b.png\"}],\"actions\":{");
            var poses = new List<string>();
            for (int i = 0; i < actions.Length; i++)
            {
                string[] pair = actions[i].Split('=');
                if (i > 0) b.Append(',');
                b.Append(JsonLine.Quote(pair[0])).Append(':').Append(JsonLine.Quote(ScAction(set, pair[1])));
                if (posed == null || Array.IndexOf(posed, pair[0]) >= 0)
                    poses.Add(JsonLine.Quote(pair[0] + ":0:0") + ":{\"refKey\":" + JsonLine.Quote(ScAction(set, pair[1] + "/Animation[1]/Pose[1]")) + ",\"index\":0}");
            }
            b.Append("},\"children\":{");
            for (int i = 0; i < children.Length; i++)
            {
                string[] pair = children[i].Split('=');
                if (i > 0) b.Append(',');
                b.Append(JsonLine.Quote(pair[0])).Append(':').Append(JsonLine.Quote(ScAction(set, pair[1])));
            }
            b.Append("},\"behaviours\":{\"10\":" + JsonLine.Quote(ScBehaviour(set)) + "},\"sourceNames\":{},\"poses\":{" + string.Join(",", poses)
                + "},\"soundParameters\":[]");
            if (rows != null) b.Append(",\"scriptDrawSites\":").Append(rows);
            return b.Append('}').ToString();
        }

        private static string SkMap(string schema = ParityMap.SchemaV4, string set = "Sk")
        {
            return ScMap(set, schema, new[] { "30=Action[1]" }, new string[0], schema == ParityMap.Schema ? null
                : "[" + SdRow("action:30:Duration", "false ? Math.random() : 3 + Math.random() * 0", "action",
                    SdCall(1, 8, ScAction(set, "Action[1]"), "Duration", 1), SdCall(2, 28, ScAction(set, "Action[1]"), "Duration", 2)) + "]");
        }

        private static string CbMap()
        {
            return ScMap("Cb", ParityMap.SchemaV4, new[] { "30=Action[1]" }, new string[0],
                "[" + SdRow("behaviour:10:Duration", "Math.random() * 0 + 6", "action", SdCall(1, 0, ScBehaviour("Cb"), "Duration", 1)) + "]");
        }

        private static string TaMap()
        {
            return ScMap("Ta", ParityMap.SchemaV4, new[] { "20=Action[1]", "30=Action[2]", "31=Action[3]" },
                new[] { "20:0=Action[1]/ActionReference[1]", "20:1=Action[1]/ActionReference[2]" },
                "[" + SdRow("action:31:Duration", "Math.random() * 0 + 50", "frame", SdCall(1, 0, ScAction("Ta", "Action[3]"), "Duration", 1)) + "]",
                new[] { "30", "31" });
        }

        private static string TbMap()
        {
            return ScMap("Tb", ParityMap.SchemaV4, new[] { "30=Action[1]" }, new string[0], "[]");
        }

        /// <summary>
        /// A parity run of the members given (name, document, map text; a null map writes none) through ParityRun's own
        /// run below the command: the scenario read and claimed, the loaded engine read, observation on or off. Starts m1 of
        /// <paramref name="start"/> in Go on a splitmix64 stream for <paramref name="ticks"/> ticks. Gives the exit code, the
        /// trace text (null for none) and the log.
        /// </summary>
        private static string[] ScRun(string root, string label, string start, int ticks, bool scriptSites, params string[][] members)
        {
            string[] prepared = ScPrepare(root, label, start, ticks, members);
            string scenario = prepared[0], pets = prepared[1];
            string trace = Path.Combine(root, "trace-" + label + ".jsonl");
            var build = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "commit", "selftest" }, { "exeSha256", new string('0', 64) }, { "engineSha256", new string('1', 64) }, { "converterSha256", new string('2', 64) },
            };
            var log = new StringWriter();
            string exit;
            try
            {
                ParityRun.ScenarioFile file = ParityRun.ScenarioFile.Read(scenario);
                string refusal;
                ParityLoadedEngine engine = ParityLoadedEngine.Read(ParityEnginePaths.Process, out refusal);
                if (ParityRun.TraceClaim.Claim(file, pets, trace, null, log) == null || engine == null) exit = "claim " + refusal;
                else exit = ParityRun.Run(file, pets, trace, build, log, false, engine, true, scriptSites).ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception e)
            {
                exit = "threw";
                log.Write(e.GetType().Name + ": " + e.Message);
            }
            return new[] { exit, File.Exists(trace) ? File.ReadAllText(trace) : null, log.ToString() };
        }

        /// <summary>The pets folder and scenario file <see cref="ScRun"/> runs: each member's animations.xml and its map (a
        /// null map writes none), a stand-in pack, and a splitmix64 scenario starting m1 of <paramref name="start"/> in Go.
        /// Gives the scenario path and the pets folder.</summary>
        private static string[] ScPrepare(string root, string label, string start, int ticks, params string[][] members)
        {
            string pets = Path.Combine(root, "pets-" + label);
            foreach (string[] m in members)
            {
                string member = Path.Combine(pets, m[0]);
                Directory.CreateDirectory(member);
                File.WriteAllText(Path.Combine(member, "animations.xml"), m[1], new UTF8Encoding(false));
                if (m[2] != null) File.WriteAllText(Path.Combine(member, "parity-map.json"), m[2], new UTF8Encoding(false));
            }
            string pack = Path.Combine(root, "pack");
            Directory.CreateDirectory(pack);
            File.WriteAllText(Path.Combine(pack, "readme.txt"), "a generated stand-in pack\n", new UTF8Encoding(false));
            string scenario = Path.Combine(root, "S-" + label + ".json");
            File.WriteAllText(scenario, "{\"schema\":\"shimeji-parity-scenario/1\",\"id\":\"S-" + label + "\",\"description\":\"generated\","
                + "\"pack\":\"pack\",\"screens\":[{\"x\":0,\"y\":0,\"w\":1280,\"h\":720}],\"workArea\":{\"x\":0,\"y\":0,\"w\":1280,\"h\":680},"
                + "\"dpiScale\":1.0,\"ticks\":" + ticks + ",\"rng\":{\"kind\":\"splitmix64\",\"seed\":\"0x0123456789abcdef\"},\"settings\":{},"
                + "\"mascots\":[{\"sid\":\"m1\",\"imageSet\":" + JsonLine.Quote(start) + ",\"behavior\":\"Go\",\"anchor\":[640,680],\"lookRight\":false}],"
                + "\"activeWindow\":[{\"tick\":0,\"visible\":false}],\"input\":[{\"tick\":0,\"cursor\":[100,100]}]}", new UTF8Encoding(false));
            return new[] { scenario, pets };
        }

        /// <summary>Each rng-draw line of a trace as "site occurrence scriptSite-or-reason", the scriptSite as ref|attr|k.</summary>
        private static List<string> ScDraws(string trace)
        {
            var draws = new List<string>();
            if (trace == null) return draws;
            foreach (string line in trace.Split('\n'))
            {
                if (!line.Contains("\"kind\":\"rng-draw\"")) continue;
                using (JsonDocument d = JsonDocument.Parse(line))
                {
                    JsonElement e = d.RootElement, s, u;
                    string where = "";
                    if (e.TryGetProperty("scriptSite", out s))
                        where = s.ValueKind == JsonValueKind.Null
                            ? " null " + (e.TryGetProperty("unresolved", out u) ? u.GetString() : "(no reason)")
                            : " " + s.GetProperty("ref").GetString() + "|" + s.GetProperty("attr").GetString() + "|" + s.GetProperty("k").GetRawText();
                    draws.Add(e.GetProperty("site").GetString() + " " + e.GetProperty("occurrence").GetRawText() + where);
                }
            }
            return draws;
        }

        private static string ScHeader(string trace) { return trace == null ? "" : trace.Split('\n')[0]; }

        /// <summary>A trace with its header dropped and each script draw's scriptSite and unresolved removed (CONTRACT v1.5
        /// 12.5's comparison of an observation-on and an observation-off run); the writer puts both last on the line.</summary>
        private static string ScStripped(string trace)
        {
            if (trace == null) return null;
            var kept = new StringBuilder();
            string[] lines = trace.Split('\n');
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                int at = line.IndexOf(",\"scriptSite\":", StringComparison.Ordinal);
                kept.Append(at < 0 ? line : line.Substring(0, at) + "}").Append('\n');
            }
            return kept.ToString();
        }

        /// <summary>The same program text and tree with other direct-call offsets, as no parser would make one: the
        /// injected-offset witness (CONTRACT v1.5 12.2, an impossible runtime offset).</summary>
        private static ScriptProgram ScWithSites(ScriptProgram program, params int[] sites)
        {
            object root = typeof(ScriptProgram).GetField("_root", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(program);
            return new ScriptProgram(program.Source, (SafeScript.Node)root, new List<int>(sites));
        }

        /// <summary>One leg of the injected-offset witness, through ParityRun's own world: Skip's Duration replaced by a program
        /// whose direct-call list holds no offset its evaluation reaches, from the start (the fault arises in CreateAtStart's
        /// wrapper) or after a clean start (when Skip is entered again inside a step, TickMascot.Tick's wrapper). The fault must
        /// leave the run, nothing be drawn for it, and the footer count the draws actually written. Null when it holds.</summary>
        private static string ScInjected(bool atStart)
        {
            XmlData.RootNode document = SkDocument();
            TickType type = TickType.Compile("Sk", document);
            ParityMap map = ParityMap.Parse(SkMap());
            map.Apply(type, document);
            TickActDef skip = type.ActionsById[30];
            TickParamDef real = skip.Params["Duration"];
            var injected = new TickParamDef("Duration", real.Cache, ScriptValue.Null, ScWithSites(real.Program, 999));
            if (atStart) skip.Params["Duration"] = injected;
            var counting = new ParCountingRandom();
            var trace = new StringWriter { NewLine = "\n" };
            var writer = new ParityTraceWriter(trace, new Dictionary<string, ParityMap>(StringComparer.Ordinal) { { "Sk", map } });
            TickWorld world;
            using (JsonDocument doc = JsonDocument.Parse("{\"screens\":[{\"x\":0,\"y\":0,\"w\":1280,\"h\":720}],\"workArea\":{\"x\":0,\"y\":0,\"w\":1280,\"h\":680},\"settings\":{}}"))
                world = ParityRun.ParityWorld(new ParityEnvironment(doc.RootElement), counting, new ParitySettings(doc.RootElement), writer);
            world.AddType(type);
            world.Start();
            string thrown = "nothing";
            int steps = 0;
            try
            {
                world.CreateAtStart("m1", type, new TickPoint(640, 680), false, "Go");
                world.ActivateStartup();
                skip.Params["Duration"] = injected;
                for (steps = 1; steps <= 8; steps++) world.StepOnce();
            }
            catch (Exception e) { thrown = e.GetType().Name; }
            var log = new StringWriter { NewLine = "\n" };
            int exit = ParityRun.Finish(writer, 8, thrown == "nothing" ? "complete" : "error", null, log);
            string footer = LastLine(trace.ToString());
            int lines = Lines(trace.ToString(), "\"kind\":\"rng-draw\"").Count;
            bool where = atStart ? steps == 0 && writer.Draws == 0 : steps >= 1 && steps <= 8 && writer.Draws > 0;
            return thrown == "TickAttributionException" && counting.Draws == writer.Draws && lines == writer.Draws && exit == 1 && where
                && footer.Contains("\"status\":\"error\",\"draws\":" + writer.Draws + ",") ? null
                : "thrown " + thrown + " at step " + steps + ", draws made " + counting.Draws + ", written " + writer.Draws + " (" + lines + " lines), exit " + exit + ", footer " + footer;
        }

        /// <summary>
        /// marathon-1201 lane sdraw, the host half of CONTRACT v1.5 12.1 and 12.3: a script draw is one engine draw, then a
        /// lookup of (owner member's map, program, call) that evaluates nothing; the trace writes site "script:draw" with
        /// scriptSite {ref, attr, k} or null and a reason; the header declares scriptSites only when every member's map/4 is
        /// verified and observation is on; an impossible offset or an unbound program ends the run in error before anything
        /// else steps, with no fabricated draw or site. Each label runs in its own try.
        /// </summary>
        private static void CheckParityScriptDraws(Action<bool, string> check, string root)
        {
            Directory.CreateDirectory(root);
            Action<string, Func<string>> leg = (label, body) =>
            {
                string fault;
                try { fault = body(); }
                catch (Exception e) { fault = "threw " + e.GetType().Name + ": " + e.Message; }
                check(fault == null, label + (fault == null ? "" : " (" + fault + ")"));
            };
            string sk = Serialize(SkDocument(), Color.Red, Color.Blue), cb = Serialize(CbDocument(), Color.Red, Color.Blue);
            string ta = Serialize(TaDocument(), Color.Red, Color.Blue), tb = Serialize(TbDocument(), Color.Red, Color.Blue);
            string skRef = ScAction("Sk", "Action[1]");

            leg("parity script draw: WITNESS a map/4 run declares scriptSites and resolves every script draw", () =>
            {
                string[] run = ScRun(root, "witness", "Sk", 8, true, new[] { "Sk", sk, SkMap() });
                List<string> draws = ScDraws(run[1]);
                bool resolved = draws.Exists(d => d.StartsWith("script:draw ", StringComparison.Ordinal))
                    && draws.TrueForAll(d => !d.StartsWith("script:draw ", StringComparison.Ordinal) || d.EndsWith(" " + skRef + "|Duration|2", StringComparison.Ordinal));
                return run[0] == "0" && ScHeader(run[1]).Contains(",\"scriptSites\":1") && resolved ? null
                    : "exit " + run[0] + ", header " + ScHeader(run[1]) + ", draws " + string.Join("; ", draws) + ", log " + OneLine(run[2]);
            });

            leg("parity script draw: a skipped first call is source ordinal 2 on the run's first draw", () =>
            {
                string[] run = ScRun(root, "skip", "Sk", 2, true, new[] { "Sk", sk, SkMap() });
                List<string> draws = ScDraws(run[1]);
                string first = draws.Count == 0 ? "none" : draws[0];
                return first == "script:draw 1 " + skRef + "|Duration|2" ? null : "first draw " + first + ", exit " + run[0] + ", log " + OneLine(run[2]);
            });

            leg("parity script draw: a program retained across a failed Transform names its original member", () =>
            {
                string[] run = ScRun(root, "transform", "Ta", 4, true, new[] { "Ta", ta, TaMap() }, new[] { "Tb", tb, TbMap() });
                string trace = run[1] ?? "";
                int transform = trace.IndexOf("\"kind\":\"transform\"", StringComparison.Ordinal);
                List<string> after = ScDraws(transform < 0 ? "" : trace.Substring(transform));
                bool asTb = trace.Contains("\"imageSet\":\"Tb\"");
                string standRef = ScAction("Ta", "Action[3]") + "|Duration|1";
                return run[0] == "0" && transform >= 0 && asTb && after.Count > 0 && after.TrueForAll(d => d.EndsWith(" " + standRef, StringComparison.Ordinal)) ? null
                    : "exit " + run[0] + ", transform " + (transform >= 0) + ", as Tb " + asTb + ", draws after " + string.Join("; ", after) + ", log " + OneLine(run[2]);
            });

            leg("parity script draw: a cached binding draws once and names its definition slot", () =>
            {
                string[] run = ScRun(root, "cached", "Cb", 4, true, new[] { "Cb", cb, CbMap() });
                List<string> draws = ScDraws(run[1]);
                return run[0] == "0" && draws.Count == 1 && draws[0] == "script:draw 1 " + ScBehaviour("Cb") + "|Duration|1" ? null
                    : "exit " + run[0] + ", draws " + string.Join("; ", draws) + ", log " + OneLine(run[2]);
            });

            leg("parity script draw: observation adds no draw (sites on and off agree after removing only scriptSite and unresolved)", () =>
            {
                string[] on = ScRun(root, "observed", "Ta", 6, true, new[] { "Ta", ta, TaMap() }, new[] { "Tb", tb, TbMap() });
                string[] off = ScRun(root, "unobserved", "Ta", 6, false, new[] { "Ta", ta, TaMap() }, new[] { "Tb", tb, TbMap() });
                int onDraws = ScDraws(on[1]).Count, offDraws = ScDraws(off[1]).Count;
                bool same = on[1] != null && ScStripped(on[1]) == ScStripped(off[1]);
                return on[0] == "0" && off[0] == "0" && onDraws > 0 && onDraws == offDraws && same ? null
                    : "exits " + on[0] + "/" + off[0] + ", draws " + onDraws + "/" + offDraws + ", stripped traces equal " + same;
            });

            leg("parity script draw: a map/3 member's draws are unresolved map-legacy, and no member set holding one declares scriptSites", () =>
            {
                string[] legacy = ScRun(root, "legacy", "Sk", 2, true, new[] { "Sk", sk, SkMap(ParityMap.Schema) });
                string[] mixed = ScRun(root, "mixed", "Sk", 2, true, new[] { "Sk", sk, SkMap() }, new[] { "Tb", tb, ScMap("Tb", ParityMap.Schema, new[] { "30=Action[1]" }, new string[0], null) });
                List<string> legacyDraws = ScDraws(legacy[1]), mixedDraws = ScDraws(mixed[1]);
                bool legacyOk = legacy[0] == "0" && !ScHeader(legacy[1]).Contains("scriptSites") && legacyDraws.Count > 0
                    && legacyDraws.TrueForAll(d => !d.StartsWith("script:draw ", StringComparison.Ordinal) || d.EndsWith(" null map-legacy", StringComparison.Ordinal));
                bool mixedOk = mixed[0] == "0" && !ScHeader(mixed[1]).Contains("scriptSites") && mixedDraws.Count > 0 && mixedDraws[0] == "script:draw 1 " + skRef + "|Duration|2";
                // No member at all is no member verified: the capability needs at least one.
                bool noneOk = !new ParityTraceWriter(new StringWriter(), new Dictionary<string, ParityMap>(StringComparer.Ordinal)).ScriptSitesDeclared;
                return legacyOk && mixedOk && noneOk ? null : "legacy exit " + legacy[0] + " " + ScHeader(legacy[1]) + " " + string.Join("; ", legacyDraws)
                    + " | mixed exit " + mixed[0] + " " + ScHeader(mixed[1]) + " " + string.Join("; ", mixedDraws) + " | no member declares " + !noneOk;
            });

            leg("parity script draw: sites-off writes map-absent and no scriptSites", () =>
            {
                string[] off = ScRun(root, "sites-off", "Sk", 2, false, new[] { "Sk", sk, SkMap() });
                List<string> draws = ScDraws(off[1]);
                bool offOk = off[0] == "0" && !ScHeader(off[1]).Contains("scriptSites") && draws.Count > 0
                    && draws.TrueForAll(d => !d.StartsWith("script:draw ", StringComparison.Ordinal) || d.EndsWith(" null map-absent", StringComparison.Ordinal));
                return offOk ? null : "off exit " + off[0] + " " + ScHeader(off[1]) + " " + string.Join("; ", draws);
            });

            // CONTRACT v1.5 12.5 (Codex A's review of 5607c1ab): with observation off no call table is bound at all, and every map
            // is still validated. Read at the map (Apply) and in a real run (ParityRun.PetsLoaded, the maps the run applied).
            leg("parity script draw: sites-off verifies every map/4 and installs no call table; an observed run installs one per drawing program", () =>
            {
                XmlData.RootNode document = SkDocument();
                var faults = new List<string>();
                foreach (bool observed in new[] { true, false })
                {
                    TickType type = TickType.Compile("Sk", document);
                    ParityMap map = ParityMap.Parse(SkMap());
                    map.Apply(type, document, observed);
                    ParityMap.ScriptSite[] sites;
                    bool found = map.TryGetScriptSites(type.ActionsById[30].Params["Duration"].Program, out sites);
                    if (!map.ScriptSitesVerified || map.ScriptSiteTableCount != (observed ? 1 : 0) || found != observed)
                        faults.Add((observed ? "observed" : "sites-off") + " Apply: verified " + map.ScriptSitesVerified + ", tables " + map.ScriptSiteTableCount + ", lookup " + found);
                    var seen = new List<string>();
                    ParityRun.PetsLoaded = pets => { foreach (KeyValuePair<TickType, ParityMap> p in pets) seen.Add(p.Key.Name + " " + p.Value.ScriptSitesVerified + " " + p.Value.ScriptSiteTableCount); };
                    string[] run;
                    try { run = ScRun(root, "tables-" + (observed ? "on" : "off"), "Sk", 2, observed, new[] { "Sk", sk, SkMap() }); }
                    finally { ParityRun.PetsLoaded = null; }
                    string want = "Sk True " + (observed ? 1 : 0);
                    if (run[0] != "0" || string.Join("; ", seen) != want)
                        faults.Add((observed ? "observed" : "sites-off") + " run: exit " + run[0] + ", maps " + string.Join("; ", seen) + " where " + want);
                }
                return faults.Count == 0 ? null : string.Join(" | ", faults);
            });

            leg("parity script draw: a malformed map/4 is refused in both observation modes, by the reader and by a run, before any state", () =>
            {
                XmlData.RootNode document = SkDocument();
                string broken = SkMap().Replace("\"emittedOffset\":28", "\"emittedOffset\":27");
                const string reason = "parity map scriptDrawSites row 0 call 1 has emittedOffset 27, but direct call 2 of the program at 'action:30:Duration' is at 28 (wrong offset)";
                var faults = new List<string>();
                foreach (bool observed in new[] { true, false })
                {
                    string reader;
                    try
                    {
                        ParityMap.Parse(broken).Apply(TickType.Compile("Sk", document), document, observed);
                        reader = "accepted";
                    }
                    catch (InvalidDataException e) { reader = e.Message; }
                    string[] run = ScRun(root, "broken-" + (observed ? "on" : "off"), "Sk", 2, observed, new[] { "Sk", sk, broken });
                    if (reader != reason || run[0] != "2" || run[1] != null || !run[2].Contains(reason))
                        faults.Add((observed ? "observed" : "sites-off") + ": reader " + reader + "; run exit " + run[0] + (run[1] == null ? ", no trace" : ", a trace"));
                }
                return faults.Count == 0 ? null : string.Join(" | ", faults);
            });

            leg("parity script draw: an offset that is no direct call ends the run in error before it draws (injected-offset witness)", () =>
            {
                string atStart = ScInjected(true), inStep = ScInjected(false);
                return atStart == null && inStep == null ? null : "at startup: " + (atStart ?? "ok") + " | in a step: " + (inStep ?? "ok");
            });

            leg("parity script draw: outside a parity run an attribution fault ends only its companion, reported, with no draw", () =>
            {
                XmlData.RootNode document = SkDocument();
                TickType type = TickType.Compile("Sk", document);
                TickActDef skip = type.ActionsById[30];
                TickParamDef real = skip.Params["Duration"];
                skip.Params["Duration"] = new TickParamDef("Duration", real.Cache, ScriptValue.Null, ScWithSites(real.Program, 999));
                var counting = new ParCountingRandom();
                var faults = new StringWriter { NewLine = "\n" };
                var writer = new ParityTraceWriter(faults, new Dictionary<string, ParityMap>(StringComparer.Ordinal));
                TickWorld world = ParMuteWorld(writer, true, counting);
                world.AddType(type);
                world.Start();
                string thrown = "nothing";
                TickMascot m = null;
                try { m = world.CreateAtStart("m1", type, new TickPoint(640, 680), false, "Go"); }
                catch (Exception e) { thrown = e.GetType().Name; }
                bool reported = faults.ToString().Contains("TickAttributionException");
                return thrown == "nothing" && m != null && m.Disposing && counting.Draws == 0 && reported ? null
                    : "thrown " + thrown + ", disposing " + (m != null && m.Disposing) + ", draws " + counting.Draws + ", reported " + reported;
            });

            leg("parity script draw: a program missing from its owner's verified map/4 ends the run in error, its draw consumed and unwritten", () =>
            {
                XmlData.RootNode document = SkDocument();
                TickType sk1 = TickType.Compile("Sk", document), sk2 = TickType.Compile("Sk2", document);
                ParityMap map1 = ParityMap.Parse(SkMap()), map2 = ParityMap.Parse(SkMap(set: "Sk2"));
                map1.Apply(sk1, document);
                map2.Apply(sk2, document);
                var counting = new ParCountingRandom();
                var trace = new StringWriter { NewLine = "\n" };
                var writer = new ParityTraceWriter(trace, new Dictionary<string, ParityMap>(StringComparer.Ordinal) { { "Sk", map1 }, { "Sk2", map2 } });
                TickWorld world = ParMuteWorld(writer, true, counting);
                world.AddType(sk1);
                world.AddType(sk2);
                TickAction action = world.BuildAction(sk1, "Skip", null);
                action.OwnerType = sk2;
                string thrown = "nothing";
                try
                {
                    action.Init(new TickMascot(world, "m1", sk2));
                    action.HasNext();
                }
                catch (Exception e) { thrown = e.GetType().Name; }
                return thrown == "TickAttributionException" && counting.Draws == 1 && writer.Draws == 0 && !trace.ToString().Contains("rng-draw") ? null
                    : "thrown " + thrown + ", draws made " + counting.Draws + ", written " + writer.Draws;
            });

            // Labelled "parity run:" with the command's other labels, so a mutant of the command's build gates fails it in that group.
            leg("parity run: the command's sites-off token runs with observation off, and only that token does", () =>
            {
                string[] none = { ParityRunCommand.Flag, "s", "p", "t", "c" };
                string[] traceOff = { ParityRunCommand.Flag, "s", "p", "t", "c", ParityRunCommand.TraceOffFlag };
                string[] sitesOff = { ParityRunCommand.Flag, "s", "p", "t", "c", ParityRunCommand.SitesOffFlag };
                string[] both = { ParityRunCommand.Flag, "s", "p", "t", "c", ParityRunCommand.TraceOffFlag, ParityRunCommand.SitesOffFlag };
                string asked = ParityRunCommand.SitesOffAsked(none, 0) + " " + ParityRunCommand.SitesOffAsked(traceOff, 0) + " "
                    + ParityRunCommand.SitesOffAsked(sitesOff, 0) + " " + ParityRunCommand.SitesOffAsked(both, 0) + " " + ParityRunCommand.TraceOffAsked(both, 0);
                if (asked != "False False True True True") return "asked " + asked;
                // Through the command itself: the same scenario and map/4 pets, once plain and once with the token.
                string[] prepared = ScPrepare(root, "cli", "Sk", 2, new[] { "Sk", sk, SkMap() });
                string converter = Path.Combine(root, "converter-cli");
                Directory.CreateDirectory(converter);
                File.WriteAllBytes(Path.Combine(converter, "stand-in.dll"), new byte[] { 0x4D, 0x5A });
                string plainTrace = Path.Combine(root, "trace-cli-plain.jsonl"), offTrace = Path.Combine(root, "trace-cli-sites-off.jsonl");
                var plainLog = new StringWriter();
                var offLog = new StringWriter();
                int plainExit = ParityRunCommand.Execute(new[] { ParityRunCommand.Flag, prepared[0], prepared[1], plainTrace, converter }, 0, plainLog, typeof(ParityRun).Assembly, true);
                int offExit = ParityRunCommand.Execute(new[] { ParityRunCommand.Flag, prepared[0], prepared[1], offTrace, converter, ParityRunCommand.SitesOffFlag },
                    0, offLog, typeof(ParityRun).Assembly, true);
                string plain = File.Exists(plainTrace) ? File.ReadAllText(plainTrace) : null, off = File.Exists(offTrace) ? File.ReadAllText(offTrace) : null;
                // Each command trace, its header aside (build values, runId, the capability), is ParityRun's own in-process
                // run of the same scenario with that observation setting: the command passes the token through, and what
                // either setting writes is the other labels' to judge.
                string[] on = ScRun(root, "cli-in-on", "Sk", 2, true, new[] { "Sk", sk, SkMap() });
                string[] unobserved = ScRun(root, "cli-in-off", "Sk", 2, false, new[] { "Sk", sk, SkMap() });
                Func<string, string> body = t => t == null ? null : t.Substring(t.IndexOf('\n') + 1);
                bool plainOk = plainExit == 0 && plain != null && body(plain) == body(on[1]);
                bool offOk = offExit == 0 && off != null && body(off) == body(unobserved[1]);
                return plainOk && offOk ? null : "plain exit " + plainExit + " same as observed run " + plainOk + " " + OneLine(plainLog.ToString())
                    + " | sites-off exit " + offExit + " same as unobserved run " + offOk + " " + OneLine(offLog.ToString());
            });
        }
    }
}
