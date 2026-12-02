using System;
using System.Collections.Generic;
using DesktopAICompanion.Tools.ShimejiConvert;

namespace DesktopAICompanion.PetStudioModule
{
    /// <summary>How a chain gets from one step to the next, in the pet's OWN graph.</summary>
    internal enum ChainLink
    {
        /// <summary>The first step: nothing precedes it.</summary>
        Entry,
        /// <summary>The previous animation lists this one under &lt;next&gt;. The pet does this by itself.</summary>
        Sequence,
        /// <summary>Listed under &lt;border&gt;: natural, but only when the pet reaches a specific edge. A jump
        /// landing is this, and it is why the distinction matters -- a jump ends at its BORDER, long before its
        /// sequence does.</summary>
        Border,
        /// <summary>Listed under &lt;gravity&gt;: natural, but only when nothing is underneath.</summary>
        Gravity,
        /// <summary>A spawned child animation.</summary>
        Child,
        /// <summary>No edge exists. The debugger is inventing this transition.</summary>
        Forced,
    }

    /// <summary>One entry on the timeline: an animation, played <see cref="Repeat"/> times in a row.</summary>
    internal sealed class ChainStep
    {
        public int AnimationId;
        public string Name = "";
        public int Repeat = 1;
        // No Copy() method: the timeline reorders by moving the same instance (F152). The one copy that exists,
        // Run's snapshot for the pool-thread build, is made inline where its reason is written (RA-133).
    }

    /// <summary>What the connector between two timeline chips says.</summary>
    internal sealed class ChainJoin
    {
        public ChainLink Kind = ChainLink.Forced;
        /// <summary>The matched edge's <c>only=</c> flag, "" when unconditional.</summary>
        public string Only = "";
        /// <summary>The weight the pet's own graph gives this edge, so "natural but 1 in 300" is visible
        /// rather than being reported the same as "natural and always".</summary>
        public int Probability;

        public bool IsNatural { get { return Kind != ChainLink.Forced; } }

        public string Describe()
        {
            switch (Kind)
            {
                case ChainLink.Entry: return "chain entry";
                case ChainLink.Sequence: return "natural: plays next on its own (weight " + Probability + ")";
                case ChainLink.Border:
                    return "natural on contact" + (Only.Length > 0 && Only != "none" ? " (only=" + Only + ")" : "") +
                           ", weight " + Probability;
                case ChainLink.Gravity: return "natural when unsupported (weight " + Probability + ")";
                case ChainLink.Child: return "spawns as a child";
                default: return "FORCED: the companion has no edge here";
            }
        }
    }

    /// <summary>
    /// The behaviour debugger's logic, with no UI in it.
    ///
    /// Two things live here. <see cref="Classify"/> answers what the timeline's connectors say, and
    /// <see cref="BuildDebugXml"/> turns a timeline into a pet the ENGINE can run.
    ///
    /// That second one is the whole design. The obvious way to drive a chain is to fire each step at a live pet
    /// through <c>IHost.TryPlayAnimation</c> and move on after the animation's declared length, and it does not
    /// work: an animation that ends on a BORDER ends early, and by a margin that is not small. Hornet's jump
    /// abandoned 16 of its 28 declared steps, so a duration-based sequencer would start the next step while the
    /// previous one was still on screen and quietly run a different chain than the one being watched. There is
    /// no completion signal in the ABI to wait on instead (<c>CompanionLanded</c> is a one-shot startup event, not
    /// floor contact).
    ///
    /// So the chain is not driven from outside at all. It is COMPILED into a throwaway pet whose animations are
    /// wired nose-to-tail, and handed to <c>ICompanionManager.SpawnPreview</c>. The engine then runs it with its own
    /// timing and its own physics, which is the thing being validated in the first place, and needs no new ABI.
    /// </summary>
    internal static class BehaviourChain
    {
        /// <summary>Timeline chips are cloned into the debug pet, one clone per PLAY (a chip at x3 is three
        /// clones), so a chain's flattened play count cannot exceed this. Well above anything usable by hand,
        /// and it bounds the id space and the emitted file. The strip counts in the same unit (<see cref="Plays"/>,
        /// RA-148): until 1.1.18 it refused a 65th CHIP while accepting three chips at x32, and Run then refused
        /// the 96 plays it had let the author build.</summary>
        internal const int MaxChainNodes = 64;
        internal const int MaxRepeatPerStep = 32;

        /// <summary>Prefix on every cloned animation's name. It must not collide with the four magic names
        /// (fall / drag / kill / sync): the loader's switch binds them per node in document order, so the LAST
        /// exact match wins (Xml.cs, PetGraph.ReservedEntryPointNames), and the clones are APPENDED after the
        /// originals -- an unprefixed clone called "fall" would therefore displace the pet's own falling
        /// animation, not lose to it (RA-131). The original name is kept as a suffix so the clone is still
        /// identifiable in a report.</summary>
        internal const string ClonePrefix = "dbg";

        /// <summary>What the debugger says to a tick-clock companion (grimoire/06), which it does not build: Preview runs
        /// one as it is.</summary>
        internal const string TickClockRefusal =
            "The behaviour debugger works on classic companions; this one runs on the Shimeji runtime. " +
            "Use \"Preview on my desktop\" to watch it run.";

        /// <summary>
        /// The timeline steps a re-analysis drops: those whose animation the pet no longer has -- and NONE
        /// when the analysis produced no graph. A rejected text (an unclosed tag during a 750 ms typing pause,
        /// Open of a file the validator refuses, an import whose XML it refuses) has an EMPTY node list, against
        /// which every step is "missing"; dropping against it destroyed the author's whole chain with no undo
        /// while the status said the companion did not have those animations (RA-145). Pure, so the module
        /// self-test can pin both halves; the window passes PetReport.IsValid as <paramref name="graphKnown"/>.
        /// </summary>
        internal static List<ChainStep> StepsToDrop(IList<ChainStep> steps, IDictionary<int, AnimNode> nodes, bool graphKnown)
        {
            var gone = new List<ChainStep>();
            if (steps == null || !graphKnown || nodes == null) return gone;
            foreach (ChainStep s in steps)
                if (s == null || !nodes.ContainsKey(s.AnimationId)) gone.Add(s);
            return gone;
        }

        /// <summary>How many animations a timeline plays in a row: the sum of each chip's repeat, one at least.
        /// This is the unit <see cref="MaxChainNodes"/> bounds, since each play becomes its own clone.</summary>
        internal static int Plays(IList<ChainStep> steps)
        {
            int plays = 0;
            if (steps != null)
                foreach (ChainStep s in steps)
                    if (s != null) plays += Math.Max(1, s.Repeat);
            return plays;
        }

        /// <summary>Whether one more chip (one more play) fits under the cap, so the strip refuses in the unit
        /// the compiler refuses in and a chain the strip accepts is a chain Run builds (RA-148).</summary>
        internal static bool CanAddStep(IList<ChainStep> steps)
        {
            return Plays(steps) + 1 <= MaxChainNodes;
        }

        /// <summary>The most times the step at <paramref name="index"/> may repeat: <see cref="MaxRepeatPerStep"/>,
        /// or what the cap leaves once every OTHER step has played, whichever is smaller, and never below one.</summary>
        internal static int MaxRepeatFor(IList<ChainStep> steps, int index)
        {
            if (steps == null || index < 0 || index >= steps.Count || steps[index] == null) return 1;
            int others = Plays(steps) - Math.Max(1, steps[index].Repeat);
            return Math.Max(1, Math.Min(MaxRepeatPerStep, MaxChainNodes - others));
        }

        /// <summary>
        /// How the pet's own graph gets from <paramref name="from"/> to <paramref name="toId"/>.
        ///
        /// Preference order is sequence, border, gravity, child, and it is not arbitrary: a sequence edge is
        /// the one the pet takes with no help from the world, so if one exists that is the honest answer. Among
        /// edges of one kind, the heaviest wins.
        ///
        /// A zero-weight edge is written down but never taken (the engine never picks one, Animations.cs, and the
        /// surface walk in AnimCapability skips it), so it counts for nothing here, across kinds as well as within
        /// one. It used to win on kind order alone: a zero-weight sequence edge beside a live border edge to the same
        /// target read "natural: plays next on its own (weight 0)" in the connector's tooltip and drew the live stroke
        /// (codexA F-A4). A pair joined only by zero-weight edges is forced, because nothing will take it.
        /// </summary>
        internal static ChainJoin Classify(AnimNode from, int toId)
        {
            if (from == null) return new ChainJoin { Kind = ChainLink.Forced };
            foreach (string kind in new[] { "sequence", "border", "gravity", "child" })
            {
                AnimEdge best = null;
                foreach (AnimEdge e in from.Edges)
                {
                    if (e == null || e.To != toId || e.Kind != kind || e.Probability <= 0) continue;
                    if (best == null || e.Probability > best.Probability) best = e;
                }
                if (best == null) continue;
                return new ChainJoin
                {
                    Kind = kind == "sequence" ? ChainLink.Sequence
                         : kind == "border" ? ChainLink.Border
                         : kind == "gravity" ? ChainLink.Gravity
                         : ChainLink.Child,
                    Only = best.Only ?? "",
                    Probability = best.Probability,
                };
            }
            return new ChainJoin { Kind = ChainLink.Forced };
        }

        /// <summary>The joins for a whole timeline, one per chip (the first is always Entry).</summary>
        internal static List<ChainJoin> Joins(IList<ChainStep> steps, IDictionary<int, AnimNode> nodesById)
        {
            var joins = new List<ChainJoin>();
            if (steps == null) return joins;
            for (int i = 0; i < steps.Count; i++)
            {
                if (i == 0) { joins.Add(new ChainJoin { Kind = ChainLink.Entry }); continue; }
                AnimNode from;
                nodesById.TryGetValue(steps[i - 1].AnimationId, out from);
                joins.Add(Classify(from, steps[i].AnimationId));
            }
            return joins;
        }

        /// <summary>A repeat is a self-transition, so it gets classified too: "does this animation lead back
        /// into itself?" A jump that re-enters itself on landing does, which is exactly what makes
        /// "10x jump back to back" a natural chain rather than a forced one.</summary>
        internal static ChainJoin RepeatJoin(ChainStep step, IDictionary<int, AnimNode> nodesById)
        {
            if (step == null || step.Repeat <= 1) return null;
            AnimNode self;
            nodesById.TryGetValue(step.AnimationId, out self);
            return Classify(self, step.AnimationId);
        }

        /// <summary>
        /// Compile a timeline into a runnable pet.
        ///
        /// Each chip occurrence becomes its own CLONE of the source animation with a fresh id, and every exit
        /// the clone has -- sequence end, border and gravity alike -- is pointed at the next clone. Pointing
        /// all three is what makes the chain deterministic without having to predict which one will fire: an
        /// idle ends at its sequence end, a jump at its border, a walk stepping off a ledge at its gravity
        /// node, and the debugger does not need to know which.
        ///
        /// Cloning rather than rewriting is what keeps the pet honest: the ORIGINAL animations are left exactly
        /// as they are, so the last step can hand back to them and the pet carries on behaving normally, and
        /// nothing being watched has been altered except the joins that were asked for.
        /// </summary>
        internal static string BuildDebugXml(string sourceXml, IList<ChainStep> steps, bool loop, out string error)
        {
            return BuildDebugXml(sourceXml, steps, loop, false, out error);
        }

        /// <summary>
        /// As above, optionally starting the preview facing RIGHT.
        ///
        /// Why this needs to exist: `FormCompanion.IsMovingLeft` is initialised to TRUE and nothing
        /// randomises it, so a previewed chain containing `walk` ALWAYS walks left, and rightward motion is
        /// only ever seen if the chain happens to include the companion's own flip animation. The field's own
        /// comment explains the default ("the original eSheep was a Japanese application, so it was normal to
        /// see something right to left"), but a debugger that can only show you one direction cannot check
        /// smoke row B1.
        ///
        /// Implemented by prepending a SYNTHETIC one-frame animation carrying
        /// <c>&lt;action&gt;flip&lt;/action&gt;</c> and spawning into that instead of into the first step. The
        /// engine applies a flip when <c>AnimationStep &gt;= lastStep</c>, immediately before it picks the
        /// next animation, so a single-frame flip turns the companion and hands straight on.
        ///
        /// **Do NOT implement this by prepending the companion's own `turn`.** A hand-authored companion may
        /// not have one, and the name differs per skin -- converted companions use `turn`/`turn2`, the sheep
        /// do not use that word at all. The compiler controls the XML it emits, so a synthetic flip is the
        /// only version that works for every companion, including one this repo has never seen.
        /// </summary>
        internal static string BuildDebugXml(
            string sourceXml, IList<ChainStep> steps, bool loop, bool faceRight, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(sourceXml)) { error = "No companion XML to build from."; return null; }
            if (steps == null || steps.Count == 0) { error = "The timeline is empty."; return null; }

            XmlData.RootNode root;
            string parseError;
            if (!CompanionXmlValidator.TryParse(sourceXml, out root, out parseError))
            {
                error = "The companion XML does not parse: " + parseError;
                return null;
            }
            // A tick-clock companion is refused before anything is cloned. CloneAnimation builds classic nodes only (no
            // <act>, <behaviour> or <route>) and CopyEdges drops an edge's condition, so the debug pet would lose the very
            // fields that make it run; and its behaviour layer picks what follows, so a chain wired nose-to-tail cannot
            // be expressed in it at all.
            if (ShimejiFormatValidator.IsTickMode(root))
            {
                error = TickClockRefusal;
                return null;
            }
            if (root.Animations == null || root.Animations.Animation == null || root.Animations.Animation.Length == 0)
            {
                error = "The companion has no animations.";
                return null;
            }

            var byId = new Dictionary<int, XmlData.AnimationNode>();
            int maxId = 0;
            foreach (XmlData.AnimationNode a in root.Animations.Animation)
            {
                if (a == null) continue;
                byId[a.Id] = a;
                if (a.Id > maxId) maxId = a.Id;
            }

            // Flatten the timeline: a chip with Repeat = 3 becomes three entries, because a chain of length 3
            // needs three DISTINCT nodes. One node pointed at itself is an infinite loop, not three plays.
            var flat = new List<XmlData.AnimationNode>();
            foreach (ChainStep step in steps)
            {
                XmlData.AnimationNode source;
                if (step == null || !byId.TryGetValue(step.AnimationId, out source))
                {
                    error = "The timeline references animation " + (step == null ? "?" : step.AnimationId.ToString()) +
                            ", which this companion does not have.";
                    return null;
                }
                int repeat = Math.Max(1, Math.Min(MaxRepeatPerStep, step.Repeat));
                for (int i = 0; i < repeat; i++) flat.Add(source);
            }
            if (flat.Count > MaxChainNodes)
            {
                // In PLAYS, the unit the strip's summary uses ("N play(s) across M step(s)"): "96 steps long"
                // against a strip showing 3 steps left the author guessing which x-count to lower (RA-148).
                error = "That chain plays " + flat.Count + " animations in a row; the limit is " + MaxChainNodes + " plays.";
                return null;
            }

            var clones = new List<XmlData.AnimationNode>();
            for (int i = 0; i < flat.Count; i++)
            {
                XmlData.AnimationNode clone = CloneAnimation(flat[i]);
                clone.Id = ++maxId;
                clone.Name = ClonePrefix + (i + 1) + "_" + Sanitize(flat[i].Name);
                clones.Add(clone);
            }

            for (int i = 0; i < clones.Count; i++)
            {
                bool last = i == clones.Count - 1;
                if (!last)
                {
                    PointEveryExitAt(clones[i], clones[i + 1].Id);
                }
                else if (loop)
                {
                    PointEveryExitAt(clones[i], clones[0].Id);
                }
                else
                {
                    // Hand back to the pet's own graph: the last clone keeps the ORIGINAL animation's exits, so
                    // after the chain the pet resumes normal behaviour and what happens next is real behaviour
                    // rather than an artefact of the debug build. It also keeps the original animations
                    // reachable, which a debug pet that dead-ended would not.
                    XmlData.AnimationNode original = flat[i];
                    clones[i].Sequence.Next = CopyEdges(original.Sequence != null ? original.Sequence.Next : null);
                    clones[i].Border = original.Border == null ? null
                        : new XmlData.HitNode { Next = CopyEdges(original.Border.Next) };
                    clones[i].Gravity = original.Gravity == null ? null
                        : new XmlData.HitNode { Next = CopyEdges(original.Gravity.Next) };
                }
            }

            var animations = new List<XmlData.AnimationNode>(root.Animations.Animation);
            animations.AddRange(clones);

            // Facing: spawn into a synthetic flip, which then hands to the first step. It is counted OUTSIDE
            // MaxChainNodes on purpose -- that bound exists to keep a hand-built timeline sane, and one
            // machine-generated node is not the user's doing.
            int entryId = clones[0].Id;
            if (faceRight)
            {
                XmlData.AnimationNode flip = BuildFacingFlip(++maxId, clones[0]);
                animations.Add(flip);
                entryId = flip.Id;
            }
            root.Animations.Animation = animations.ToArray();

            // ONE spawn, straight into the entry step, standing on the floor. The pet's own spawns are replaced
            // rather than added to: half of them drop the pet in from above, and watching a chain start after a
            // four-second fall is not watching the chain.
            root.Spawns = new XmlData.SpawnsNode
            {
                Spawn = new[]
                {
                    new XmlData.SpawnNode
                    {
                        Id = 1,
                        Probability = 100,
                        X = "random*(screenW-imageW-50)/100+25",
                        Y = "areaH-imageH",
                        Next = new XmlData.NextNode { Value = entryId, Probability = 100 },
                    },
                },
            };

            string built = ShimejiEngine.Serialize(root);
            XmlData.RootNode reparsed;
            string checkError;
            if (!CompanionXmlValidator.TryParse(built, out reparsed, out checkError))
            {
                error = "The debug companion did not validate: " + checkError;
                return null;
            }
            return built;
        }

        /// <summary>
        /// Route every way out of an animation to one target.
        ///
        /// The gravity node is REPLACED, never removed. Its presence is what makes the engine drop an
        /// unsupported pet, so deleting it to simplify the wiring would leave the pet hanging in mid-air the
        /// moment it walked off something -- and an animation that had none keeps none, because adding one
        /// would make a wall or ceiling pose fall off the wall it is supposed to be clinging to.
        /// </summary>
        private static void PointEveryExitAt(XmlData.AnimationNode node, int targetId)
        {
            XmlData.NextNode[] one = new[] { new XmlData.NextNode { Value = targetId, Probability = 100, OnlyFlag = "none" } };
            if (node.Sequence == null) node.Sequence = new XmlData.SequenceNode { RepeatCount = "0", Frame = new[] { 0 } };
            node.Sequence.Next = one;
            node.Border = new XmlData.HitNode { Next = one };
            if (node.Gravity != null) node.Gravity = new XmlData.HitNode { Next = one };
        }

        private static XmlData.NextNode[] CopyEdges(XmlData.NextNode[] source)
        {
            if (source == null) return new XmlData.NextNode[0];
            var copy = new List<XmlData.NextNode>(source.Length);
            foreach (XmlData.NextNode n in source)
                if (n != null)
                    copy.Add(new XmlData.NextNode { Value = n.Value, Probability = n.Probability, OnlyFlag = n.OnlyFlag });
            return copy.ToArray();
        }

        private static XmlData.AnimationNode CloneAnimation(XmlData.AnimationNode source)
        {
            var clone = new XmlData.AnimationNode
            {
                Id = source.Id,
                Name = source.Name,
                Start = CloneMoving(source.Start),
                End = CloneMoving(source.End),
                Sequence = new XmlData.SequenceNode
                {
                    RepeatFromFrame = source.Sequence != null ? source.Sequence.RepeatFromFrame : 0,
                    RepeatCount = source.Sequence != null ? source.Sequence.RepeatCount : "0",
                    Frame = source.Sequence != null && source.Sequence.Frame != null
                        ? (int[])source.Sequence.Frame.Clone() : new[] { 0 },
                    Action = source.Sequence != null ? source.Sequence.Action : null,
                    Next = new XmlData.NextNode[0],
                },
            };
            if (source.Border != null) clone.Border = new XmlData.HitNode { Next = new XmlData.NextNode[0] };
            if (source.Gravity != null) clone.Gravity = new XmlData.HitNode { Next = new XmlData.NextNode[0] };
            return clone;
        }

        /// <summary>
        /// A one-frame animation whose only job is to turn the companion round and hand on.
        ///
        /// It borrows the FIRST FRAME of the step it precedes rather than frame 0, so the single tick it is
        /// on screen shows the art the chain is about to show instead of whatever the sheet happens to start
        /// with.
        ///
        /// No <c>&lt;gravity&gt;</c> and no <c>&lt;border&gt;</c> node, and both omissions are deliberate. A
        /// gravity node would make the companion fall for the one tick this is up; a border node cannot fire
        /// in a single tick and would only add an edge to read in a report. Absent gravity is also what the
        /// engine reads as "clinging", which is harmless for one tick on the floor and would matter if this
        /// ever grew a second frame.
        /// </summary>
        private static XmlData.AnimationNode BuildFacingFlip(int id, XmlData.AnimationNode target)
        {
            int frame = target != null && target.Sequence != null && target.Sequence.Frame != null &&
                        target.Sequence.Frame.Length > 0
                ? target.Sequence.Frame[0]
                : 0;
            return new XmlData.AnimationNode
            {
                Id = id,
                Name = ClonePrefix + "0_faceright",
                Start = new XmlData.MovingNode { X = "0", Y = "0", Interval = "40", Opacity = 1.0 },
                End = new XmlData.MovingNode { X = "0", Y = "0", Interval = "40", Opacity = 1.0 },
                Sequence = new XmlData.SequenceNode
                {
                    RepeatFromFrame = 0,
                    RepeatCount = "0",
                    Frame = new[] { frame },
                    Action = "flip",
                    Next = new[]
                    {
                        new XmlData.NextNode
                        {
                            Value = target == null ? 1 : target.Id,
                            Probability = 100,
                            OnlyFlag = "none",
                        },
                    },
                },
            };
        }

        private static XmlData.MovingNode CloneMoving(XmlData.MovingNode source)
        {
            if (source == null) return new XmlData.MovingNode { X = "0", Y = "0", Interval = "200", Opacity = 1.0 };
            return new XmlData.MovingNode
            {
                X = source.X,
                Y = source.Y,
                OffsetY = source.OffsetY,
                Opacity = source.Opacity,
                Interval = source.Interval,
            };
        }

        /// <summary>A clone name the validator will accept: letters, digits and underscores, bounded. Also the
        /// guard against a clone inheriting a magic name, since the prefix is always prepended.</summary>
        private static string Sanitize(string name)
        {
            if (string.IsNullOrEmpty(name)) return "anim";
            var sb = new System.Text.StringBuilder(name.Length);
            foreach (char c in name)
            {
                if (char.IsLetterOrDigit(c) && c < 128) sb.Append(c);
                else if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
                if (sb.Length >= 24) break;
            }
            string cleaned = sb.ToString().Trim('_');
            return cleaned.Length == 0 ? "anim" : cleaned;
        }
    }
}
