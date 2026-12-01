using System;
using System.Collections.Generic;
using System.Text;
using DesktopAICompanion.Tools.ShimejiConvert;   // PetGraph.ReservedEntryPointNames, the one reserved-name array (F432)

namespace DesktopAICompanion.PetStudioModule
{
    /// <summary>
    /// Assertions for <see cref="BehaviourChain"/>, living in the module rather than host-side.
    ///
    /// The host keeps no compile-time reference to any module, so <c>--petstudio-selftest</c> drives this
    /// assembly by reflection. Reflecting far enough to build an <c>IList&lt;ChainStep&gt;</c> and a
    /// <c>IDictionary&lt;int, AnimNode&gt;</c> from outside would make the assertions unreadable and would test
    /// the reflection as much as the logic, so the host passes in a fixture pet and calls one entry point.
    ///
    /// Named RunChecks, NOT SelfTest: the module's one <c>public static bool SelfTest(out string)</c> is
    /// <c>PetStudioModule.SelfTest</c>, and <c>--module-selftest=petstudio</c> finds it deterministically
    /// (ModuleConventionSelfTest.TryFindSelfTest: the module's own type first, then every other IModule type, then
    /// every type, and two candidates in one tier are reported as an ambiguity rather than resolved by GetTypes()
    /// order, F339). A helper of that shape would still be a second candidate in the last tier, so the two check
    /// classes keep the other name. Until 1.1.18 this header described the finder before F339, which took the first
    /// match in the assembly and could pick a helper over the module (RA-134).
    /// </summary>
    internal static class BehaviourChainSelfCheck
    {
        internal static bool RunChecks(string fixturePetXml, out string detail)
        {
            var sb = new StringBuilder();
            bool ok = true;
            try
            {
                PetReport report = PetAnalyzer.Analyze(fixturePetXml);
                if (!report.IsValid || report.Nodes.Count < 4)
                {
                    detail = "the fixture companion did not analyze, so nothing below could be exercised: " + report.Error;
                    return false;
                }

                var byId = new Dictionary<int, AnimNode>();
                foreach (AnimNode n in report.Nodes) byId[n.Id] = n;

                ok &= ClassifyIsHonest(sb, report, byId);
                ok &= ClassifyCoversEveryKind(sb);
                ok &= ResyncDropsOnlyAgainstAGraph(sb, report, byId);
                ok &= BuildProducesARunnableChain(sb, fixturePetXml, report, byId);
                ok &= RepeatMakesDistinctNodes(sb, fixturePetXml, report);
                ok &= StartsFacingRightOnlyWhenAsked(sb, fixturePetXml, report);
                ok &= LimitsHold(sb, fixturePetXml, report);
                // The ReportFailure wiring (a failed open reaches the diagnostic log as a category, never as the
                // path-carrying message) is asserted in PetStudioModule.SelfTest, its one home since 1.1.18. It
                // sat here because no module SelfTest existed and the gate ran none; both premises went in the
                // 2026-09-29 campaign, and the copy here then ran twice per --module-selftest=petstudio (RA-134).
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("  EXC " + ex.GetType().Name + ": " + ex.Message);
            }
            detail = sb.ToString();
            return ok;
        }

        private static bool Check(StringBuilder sb, string what, bool pass)
        {
            sb.AppendLine((pass ? "  ok   " : "  FAIL ") + what);
            return pass;
        }

        /// <summary>
        /// Every branch of <see cref="BehaviourChain.Classify"/>, on hand-built nodes, because the fixture cannot
        /// supply them all: it has no child edge, and its border edges are chosen so the best-probability pick
        /// never sees two candidates (RA-132). Gravity and Child are what the strip paints as "needing contact"
        /// and Live; the within-kind pick is what makes a tooltip say "weight 90" rather than "weight 10" for the
        /// same pair; Joins and RepeatJoin are the two entry points the strip actually calls.
        /// </summary>
        private static bool ClassifyCoversEveryKind(StringBuilder sb)
        {
            bool ok = true;
            var from = new AnimNode { Id = 1, Name = "from" };
            from.Edges.Add(new AnimEdge { To = 2, Probability = 100, Kind = "gravity" });
            from.Edges.Add(new AnimEdge { To = 3, Probability = 100, Kind = "child" });
            from.Edges.Add(new AnimEdge { To = 4, Probability = 10, Kind = "border", Only = "taskbar" });
            from.Edges.Add(new AnimEdge { To = 4, Probability = 90, Kind = "border", Only = "vertical" });
            from.Edges.Add(new AnimEdge { To = 5, Probability = 0, Kind = "sequence" });
            from.Edges.Add(new AnimEdge { To = 5, Probability = 5, Kind = "sequence" });
            from.Edges.Add(new AnimEdge { To = 6, Probability = 50, Kind = "border" });
            from.Edges.Add(new AnimEdge { To = 6, Probability = 100, Kind = "gravity" });

            ChainJoin gravity = BehaviourChain.Classify(from, 2);
            ok &= Check(sb, "a gravity-only edge classifies as Gravity, natural when unsupported",
                gravity.Kind == ChainLink.Gravity && gravity.IsNatural && gravity.Probability == 100);
            ok &= Check(sb, "a child-only edge classifies as Child",
                BehaviourChain.Classify(from, 3).Kind == ChainLink.Child);
            ChainJoin heavier = BehaviourChain.Classify(from, 4);
            ok &= Check(sb, "two border edges to one target: the heavier wins and brings its own flag (weight 90, only=vertical)",
                heavier.Kind == ChainLink.Border && heavier.Probability == 90 && heavier.Only == "vertical");
            ChainJoin live = BehaviourChain.Classify(from, 5);
            ok &= Check(sb, "a zero-weight twin loses to the edge that can be taken (weight 5)",
                live.Kind == ChainLink.Sequence && live.Probability == 5);
            // codexA F-A4: kind order beat weight ACROSS kinds, so a zero-weight sequence edge outranked a live border edge
            // to the same target and the tooltip said "plays next on its own (weight 0)". In both edge orders, and a pair
            // joined by zero-weight edges alone, which nothing will ever take, is forced.
            var mixed = new AnimNode { Id = 11, Name = "mixed" };
            mixed.Edges.Add(new AnimEdge { To = 12, Probability = 0, Kind = "sequence" });
            mixed.Edges.Add(new AnimEdge { To = 12, Probability = 50, Kind = "border", Only = "taskbar" });
            var reversed = new AnimNode { Id = 13, Name = "reversed" };
            reversed.Edges.Add(new AnimEdge { To = 12, Probability = 50, Kind = "border", Only = "taskbar" });
            reversed.Edges.Add(new AnimEdge { To = 12, Probability = 0, Kind = "sequence" });
            var dead = new AnimNode { Id = 14, Name = "dead" };
            dead.Edges.Add(new AnimEdge { To = 12, Probability = 0, Kind = "sequence" });
            dead.Edges.Add(new AnimEdge { To = 12, Probability = 0, Kind = "gravity" });
            ChainJoin onContact = BehaviourChain.Classify(mixed, 12);
            ChainJoin onContactReversed = BehaviourChain.Classify(reversed, 12);
            ChainJoin never = BehaviourChain.Classify(dead, 12);
            ok &= Check(sb, "a zero-weight edge never wins the display: a live border edge beside it is natural on contact, and zero-weight edges alone are forced",
                onContact.Kind == ChainLink.Border && onContact.Probability == 50 && onContact.Only == "taskbar"
                && onContact.Describe().Contains("natural on contact")
                && onContactReversed.Kind == ChainLink.Border && onContactReversed.Probability == 50
                && never.Kind == ChainLink.Forced && never.Describe().StartsWith("FORCED"));
            ok &= Check(sb, "border is preferred over gravity when a pair has both",
                BehaviourChain.Classify(from, 6).Kind == ChainLink.Border);

            var byId = new Dictionary<int, AnimNode> { { 1, from }, { 2, new AnimNode { Id = 2 } }, { 3, new AnimNode { Id = 3 } } };
            var steps = new List<ChainStep>
            {
                new ChainStep { AnimationId = 1 }, new ChainStep { AnimationId = 2 }, new ChainStep { AnimationId = 3 },
            };
            List<ChainJoin> joins = BehaviourChain.Joins(steps, byId);
            ok &= Check(sb, "Joins over three steps is Entry, then each join in order (#1 -> #2 natural by gravity, #2 -> #3 forced)",
                joins.Count == 3 && joins[0].Kind == ChainLink.Entry && joins[1].Kind == ChainLink.Gravity &&
                joins[2].Kind == ChainLink.Forced);

            var looper = new AnimNode { Id = 7 };
            looper.Edges.Add(new AnimEdge { To = 7, Probability = 100, Kind = "sequence" });
            var once = new AnimNode { Id = 8 };
            var nodes = new Dictionary<int, AnimNode> { { 7, looper }, { 8, once } };
            ok &= Check(sb, "a x1 step has no repeat join",
                BehaviourChain.RepeatJoin(new ChainStep { AnimationId = 7, Repeat = 1 }, nodes) == null);
            ChainJoin natural = BehaviourChain.RepeatJoin(new ChainStep { AnimationId = 7, Repeat = 3 }, nodes);
            ok &= Check(sb, "a node that re-enters itself repeats naturally (Sequence)",
                natural != null && natural.Kind == ChainLink.Sequence);
            ChainJoin forced = BehaviourChain.RepeatJoin(new ChainStep { AnimationId = 8, Repeat = 2 }, nodes);
            ok &= Check(sb, "WITNESS a node with no self-edge repeats FORCED",
                forced != null && forced.Kind == ChainLink.Forced);
            return ok;
        }

        /// <summary>
        /// A re-analysis drops the steps whose animation is gone, and ONLY when there is a graph to be gone from.
        /// The rejected report (an unclosed tag mid-edit, Open of a refused file, a refused import) has an empty
        /// node list, and until 1.1.18 the strip resynced against it: every step "missing", the whole chain dropped,
        /// no undo, and the status blamed the companion (RA-145). The rule is pinned here as a pure function; the
        /// wiring (RenderMap hands PetReport.IsValid to Resync) is a source invariant.
        /// </summary>
        private static bool ResyncDropsOnlyAgainstAGraph(StringBuilder sb, PetReport report, Dictionary<int, AnimNode> byId)
        {
            bool ok = true;
            var steps = new List<ChainStep>
            {
                new ChainStep { AnimationId = report.Nodes[0].Id, Name = report.Nodes[0].Name },
                new ChainStep { AnimationId = report.Nodes[1].Id, Name = report.Nodes[1].Name },
                new ChainStep { AnimationId = 999999, Name = "gone" },
            };
            List<ChainStep> known = BehaviourChain.StepsToDrop(steps, byId, true);
            ok &= Check(sb, "WITNESS a re-analysis with a graph drops exactly the step whose animation is gone (#999999)",
                known.Count == 1 && known[0].AnimationId == 999999);
            var empty = new Dictionary<int, AnimNode>();
            ok &= Check(sb, "a rejected re-parse drops no timeline step: with no graph there is nothing to compare against, so the author's chain survives a typo (RA-145)",
                BehaviourChain.StepsToDrop(steps, empty, false).Count == 0);
            ok &= Check(sb, "WITNESS the same empty node list, with a graph claimed, drops every step -- what the rejected report handed the strip until 1.1.18",
                BehaviourChain.StepsToDrop(steps, empty, true).Count == 3);
            ok &= Check(sb, "a null node list is no graph either",
                BehaviourChain.StepsToDrop(steps, null, true).Count == 0);
            return ok;
        }

        /// <summary>
        /// A join must report what the pet's graph actually says, and the three answers must be
        /// distinguishable. This is the assertion the colour coding rests on: if Classify called a forced
        /// transition natural, the timeline would be confidently wrong.
        /// </summary>
        private static bool ClassifyIsHonest(StringBuilder sb, PetReport report, Dictionary<int, AnimNode> byId)
        {
            bool ok = true;

            // Find one real example of each kind in the fixture, so the cases are exercised against a pet
            // rather than a hand-built stub. A fixture that cannot supply one is a FAILURE, not a skip: a
            // silently unexercised assertion is worse than an absent one.
            AnimNode seqFrom = null; int seqTo = 0;
            AnimNode borderFrom = null; int borderTo = 0; string borderFlag = null;
            foreach (AnimNode n in report.Nodes)
                foreach (AnimEdge e in n.Edges)
                {
                    if (!byId.ContainsKey(e.To)) continue;
                    if (seqFrom == null && e.Kind == "sequence") { seqFrom = n; seqTo = e.To; }
                    // A border edge to a target the SAME node cannot also reach by sequence, or the
                    // preference rule would (correctly) answer "sequence" and this case would prove nothing.
                    // And one that CARRIES A REAL FLAG, and is the node's only border edge to that target
                    // so Classify's best-probability pick cannot choose a differently flagged twin. The
                    // first qualifying edge in the bundled graph is walk -> rotate1a only="none", the
                    // DEFAULT value, so a Classify that flattened every flag to "none" passed the
                    // propagation check below (F153). "vertical" or "taskbar" is what the tooltip's
                    // distinction is about, so that is what gets asserted.
                    if (borderFrom == null && e.Kind == "border" && !HasEdge(n, e.To, "sequence")
                        && !string.IsNullOrEmpty(e.Only) && e.Only != "none" && CountEdges(n, e.To, "border") == 1)
                    {
                        borderFrom = n; borderTo = e.To; borderFlag = e.Only;
                    }
                }

            if (!Check(sb, "the fixture supplies a sequence edge to classify", seqFrom != null)) return false;
            if (!Check(sb, "the fixture supplies a FLAGGED border-only edge to classify"
                           + (borderFrom == null ? "" : " (" + borderFrom.Id + " -> " + borderTo + " only=" + borderFlag + ")"),
                    borderFrom != null)) return false;
            // The literal, so a fixture change that quietly moved this check onto a weaker edge is visible:
            // in the bundled graph it is walk (#1) -> vertical_walk_up (#37), only="vertical". It runs on BOTH
            // fixtures this class is handed -- the module's embedded selftest-companion.xml and, through
            // --petstudio-selftest, the host's own src/Resources/animations.xml -- so it also pins that the two
            // are still the same graph. If the bundled pet changes, refresh the embedded fixture from it; the
            // label says so, because a gate line that blamed the chain compiler for an art change was the
            // wrong pointer (R-035).
            ok &= Check(sb, "WITNESS the fixture is the bundled eSheep graph: the flagged edge is walk #1 -> vertical_walk_up #37 only=\"vertical\" (if the bundled pet changed, refresh Resources/selftest-companion.xml from it)",
                borderFrom.Id == 1 && borderTo == 37 && borderFlag == "vertical");

            ChainJoin seq = BehaviourChain.Classify(seqFrom, seqTo);
            ok &= Check(sb, "a <next> edge classifies as Sequence (natural)",
                seq.Kind == ChainLink.Sequence && seq.IsNatural);

            ChainJoin border = BehaviourChain.Classify(borderFrom, borderTo);
            ok &= Check(sb, "a border-only edge classifies as Border, not Sequence",
                border.Kind == ChainLink.Border && border.IsNatural);
            // The only= flag is the difference between "on contact" and "on contact with the taskbar", and a
            // jump's landing is the second. Losing it would make the tooltip a guess. Compared against the
            // edge the analyzer reported, not against a helper that re-implemented Classify's pick.
            ok &= Check(sb, "the border join carries the edge's only= flag through (expected '" + borderFlag
                           + "', got '" + border.Only + "')",
                border.Only == borderFlag);

            // A pair with no edge at all. Searched rather than assumed: on a densely wired pet most pairs
            // qualify, but asserting that without checking would be asserting the fixture.
            AnimNode a = null; int unreachedTarget = -1;
            foreach (AnimNode from in report.Nodes)
            {
                foreach (AnimNode to in report.Nodes)
                {
                    if (from.Id == to.Id || HasAnyEdge(from, to.Id)) continue;
                    a = from; unreachedTarget = to.Id; break;
                }
                if (a != null) break;
            }
            if (!Check(sb, "the fixture supplies an unconnected pair to classify", a != null)) return false;
            ChainJoin forced = BehaviourChain.Classify(a, unreachedTarget);
            ok &= Check(sb, "an absent edge classifies as Forced (and IsNatural is false)",
                forced.Kind == ChainLink.Forced && !forced.IsNatural);

            // Preference: sequence beats border when the SAME pair has both, because a sequence edge is the
            // one the pet takes without help from the world.
            AnimNode both = null; int bothTo = 0;
            foreach (AnimNode n in report.Nodes)
                foreach (AnimEdge e in n.Edges)
                    if (both == null && e.Kind == "border" && HasEdge(n, e.To, "sequence")) { both = n; bothTo = e.To; }
            if (both != null)
                ok &= Check(sb, "sequence is preferred over border when a pair has both",
                    BehaviourChain.Classify(both, bothTo).Kind == ChainLink.Sequence);
            else
                sb.AppendLine("  note the fixture has no pair carrying both a sequence and a border edge; " +
                              "the preference rule is unexercised on this companion");

            // A null source (a step whose animation vanished under an edit) must be Forced, not a throw.
            ok &= Check(sb, "a missing source animation classifies as Forced rather than throwing",
                BehaviourChain.Classify(null, 1).Kind == ChainLink.Forced);
            return ok;
        }

        /// <summary>
        /// "Start facing right" must prepend a synthetic flip and spawn into IT, and must do nothing at all
        /// when it is not asked for.
        ///
        /// The second half is the one worth asserting. The engine starts every companion facing left, and a
        /// preview that silently flipped would be a debugger lying about the direction being watched -- the
        /// exact class of defect this whole pane exists to expose. So the default path is asserted to emit no
        /// flip node and to spawn straight into the first step, not merely "to work".
        /// </summary>
        private static bool StartsFacingRightOnlyWhenAsked(StringBuilder sb, string fixturePetXml, PetReport report)
        {
            bool ok = true;
            var steps = new List<ChainStep>();
            int wanted = Math.Min(2, report.Nodes.Count);
            for (int i = 0; i < wanted; i++)
                steps.Add(new ChainStep { AnimationId = report.Nodes[i].Id, Name = report.Nodes[i].Name, Repeat = 1 });

            string error;
            XmlData.RootNode plain;
            string ignored;
            string plainXml = BehaviourChain.BuildDebugXml(fixturePetXml, steps, false, false, out error);
            if (!Check(sb, "a chain builds with facing left, the default (" + (error ?? "") + ")",
                    plainXml != null && CompanionXmlValidator.TryParse(plainXml, out plain, out ignored)))
                return false;
            CompanionXmlValidator.TryParse(plainXml, out plain, out ignored);

            XmlData.AnimationNode noFlip = FindByName(plain, BehaviourChain.ClonePrefix + "0_faceright");
            ok &= Check(sb, "facing left emits NO flip node", noFlip == null);
            ok &= Check(sb, "facing left spawns straight into the first step",
                plain.Spawns != null && plain.Spawns.Spawn != null && plain.Spawns.Spawn.Length == 1 &&
                plain.Spawns.Spawn[0].Next != null &&
                plain.Spawns.Spawn[0].Next.Value ==
                    plain.Animations.Animation[plain.Animations.Animation.Length - wanted].Id);

            string rightXml = BehaviourChain.BuildDebugXml(fixturePetXml, steps, false, true, out error);
            XmlData.RootNode right;
            if (!Check(sb, "a chain builds with facing right (" + (error ?? "") + ")",
                    rightXml != null && CompanionXmlValidator.TryParse(rightXml, out right, out ignored)))
                return false;
            CompanionXmlValidator.TryParse(rightXml, out right, out ignored);

            XmlData.AnimationNode flip = FindByName(right, BehaviourChain.ClonePrefix + "0_faceright");
            if (!Check(sb, "facing right emits a flip node", flip != null)) return false;

            // The engine applies a flip at AnimationStep >= lastStep, so ONE frame is what makes it turn and
            // hand on in a single tick. More than one frame would hold the wrong pose on screen first.
            ok &= Check(sb, "the flip node is a single frame carrying <action>flip</action>",
                flip.Sequence != null && flip.Sequence.Action == "flip" &&
                flip.Sequence.Frame != null && flip.Sequence.Frame.Length == 1);

            // It must borrow the first step's own first frame, or the one tick it is up shows unrelated art.
            // Layout of the faceRight build: [originals ...][clones, `wanted` of them][flip]. So the first
            // clone sits `wanted` back from the flip, which is last.
            XmlData.AnimationNode firstClone =
                right.Animations.Animation[right.Animations.Animation.Length - 1 - wanted];
            ok &= Check(sb, "the flip borrows the first step's own first frame",
                firstClone != null && firstClone.Sequence != null && firstClone.Sequence.Frame != null &&
                firstClone.Sequence.Frame.Length > 0 &&
                flip.Sequence.Frame[0] == firstClone.Sequence.Frame[0]);

            ok &= Check(sb, "the flip hands on to the first step",
                OnlyEdgeIs(flip.Sequence.Next, firstClone.Id));

            // A gravity node would make the companion fall for the tick the flip is on screen.
            ok &= Check(sb, "the flip node has no <gravity>, so it cannot fall mid-turn", flip.Gravity == null);

            ok &= Check(sb, "facing right spawns into the flip, not into the first step",
                right.Spawns != null && right.Spawns.Spawn != null && right.Spawns.Spawn.Length == 1 &&
                right.Spawns.Spawn[0].Next != null && right.Spawns.Spawn[0].Next.Value == flip.Id);

            // Everything else must be untouched: the flip is one extra animation, not a re-wiring.
            ok &= Check(sb, "facing right adds exactly one animation and changes nothing else",
                right.Animations.Animation.Length == plain.Animations.Animation.Length + 1);
            return ok;
        }

        private static XmlData.AnimationNode FindByName(XmlData.RootNode root, string name)
        {
            if (root == null || root.Animations == null || root.Animations.Animation == null) return null;
            foreach (XmlData.AnimationNode a in root.Animations.Animation)
                if (a != null && string.Equals(a.Name, name, StringComparison.Ordinal))
                    return a;
            return null;
        }

        /// <summary>
        /// The compiled pet must be one the HOST will run, and the chain in it must be deterministic. Both
        /// halves matter: a chain that validates but branches is a debugger that shows you something other
        /// than what you asked for, which is worse than no debugger.
        /// </summary>
        private static bool BuildProducesARunnableChain(StringBuilder sb, string fixturePetXml, PetReport report, Dictionary<int, AnimNode> byId)
        {
            bool ok = true;
            var steps = new List<ChainStep>();
            int wanted = Math.Min(3, report.Nodes.Count);
            for (int i = 0; i < wanted; i++)
                steps.Add(new ChainStep { AnimationId = report.Nodes[i].Id, Name = report.Nodes[i].Name, Repeat = 1 });

            string error;
            string built = BehaviourChain.BuildDebugXml(fixturePetXml, steps, false, out error);
            if (!Check(sb, "a 3-step chain builds (" + (error ?? "") + ")", built != null)) return false;

            // The drift guard, the same one the analyzer test makes: the module compiles its own copy of the
            // host's validator, so agreement is the entire justification for source-linking it.
            XmlData.RootNode parsed;
            string hostError;
            // Parse FIRST, label SECOND. Arguments evaluate left to right, so building the label around
            // (hostError = "") ran before TryParse could fill it and every rejection printed "()" -- the
            // reason discarded at exactly the moment it was the only thing worth having.
            bool hostAccepted = CompanionXmlValidator.TryParse(built, out parsed, out hostError) && parsed != null;
            ok &= Check(sb, "the host's validator accepts the compiled chain (" + (hostError ?? "") + ")",
                hostAccepted);
            if (parsed == null) return false;

            PetReport after = PetAnalyzer.Analyze(built);
            ok &= Check(sb, "the compiled chain analyzes as a valid companion", after.IsValid);

            // The clones: the last `wanted` animations, since BuildDebugXml appends them.
            var clones = new List<XmlData.AnimationNode>();
            for (int i = parsed.Animations.Animation.Length - wanted; i < parsed.Animations.Animation.Length; i++)
                clones.Add(parsed.Animations.Animation[i]);

            ok &= Check(sb, "one clone per step was appended", clones.Count == wanted);
            ok &= Check(sb, "the original animations are all still there (originals + clones)",
                parsed.Animations.Animation.Length == report.Nodes.Count + wanted);
            ok &= OriginalsUntouched(sb, fixturePetXml, parsed, "a 3-step chain");

            ok &= MagicNamesAreNeverCloned(sb, fixturePetXml, report);

            // Determinism: every exit of every non-final clone points at exactly the next clone.
            bool wired = true;
            for (int i = 0; i < clones.Count - 1; i++)
            {
                int next = clones[i + 1].Id;
                wired &= OnlyEdgeIs(clones[i].Sequence != null ? clones[i].Sequence.Next : null, next);
                wired &= clones[i].Border != null && OnlyEdgeIs(clones[i].Border.Next, next);
                if (clones[i].Gravity != null) wired &= OnlyEdgeIs(clones[i].Gravity.Next, next);
            }
            ok &= Check(sb, "every exit of every non-final clone points at the next clone alone", wired);

            // A border edge is not optional on a chained clone: an animation that ends on contact (a jump does)
            // would otherwise leave the chain at the border and never reach the next step.
            bool borderPresent = true;
            for (int i = 0; i < clones.Count - 1; i++)
                if (clones[i].Border == null) borderPresent = false;
            ok &= Check(sb, "every chained clone has a border exit, so a contact-terminated step still advances",
                borderPresent);

            // Gravity is replaced, never added or removed: adding one to a wall pose drops the pet off the
            // wall, removing one leaves it hanging in mid-air.
            bool gravityMatches = true;
            for (int i = 0; i < clones.Count; i++)
            {
                XmlData.AnimationNode original = FindById(parsed, report.Nodes[i].Id);
                if (original == null) continue;
                if ((original.Gravity == null) != (clones[i].Gravity == null)) gravityMatches = false;
            }
            ok &= Check(sb, "a clone has a <gravity> node exactly when its original did", gravityMatches);

            // The last clone hands back to the pet's own graph, so behaviour after the chain is real behaviour
            // and the originals stay reachable rather than the debug pet dead-ending.
            XmlData.AnimationNode lastOriginal = FindById(parsed, report.Nodes[wanted - 1].Id);
            XmlData.AnimationNode lastClone = clones[clones.Count - 1];
            int originalEdges = lastOriginal != null && lastOriginal.Sequence != null && lastOriginal.Sequence.Next != null
                ? lastOriginal.Sequence.Next.Length : 0;
            int lastEdges = lastClone.Sequence != null && lastClone.Sequence.Next != null ? lastClone.Sequence.Next.Length : 0;
            ok &= Check(sb, "the final clone keeps the original's own exits (" + lastEdges + " vs " + originalEdges + ")",
                lastEdges == originalEdges);

            // One spawn, into step 1. Otherwise half the runs start with a four-second fall from the top.
            ok &= Check(sb, "the debug companion has exactly one spawn and it enters step 1",
                parsed.Spawns != null && parsed.Spawns.Spawn != null && parsed.Spawns.Spawn.Length == 1 &&
                parsed.Spawns.Spawn[0].Next != null && parsed.Spawns.Spawn[0].Next.Value == clones[0].Id);

            // Looping closes the ring rather than handing back.
            string loopError;
            string looped = BehaviourChain.BuildDebugXml(fixturePetXml, steps, true, out loopError);
            // Folded into ok, like every Check here: the host's --petstudio-selftest reads only this method's bool, so a
            // FAIL written and not folded passed it while the looped chain stopped building (N-audit-1106-308). The parse
            // below is a Check too, for the same reason: a looped chain the validator refused skipped the ring check with
            // nothing written at all.
            bool loopBuilt = Check(sb, "a looped chain builds (" + (loopError ?? "") + ")", looped != null);
            ok &= loopBuilt;
            if (loopBuilt)
            {
                XmlData.RootNode loopParsed;
                string e2;
                bool loopParses = CompanionXmlValidator.TryParse(looped, out loopParsed, out e2);
                ok &= Check(sb, "a looped chain is a companion the host accepts (" + (e2 ?? "") + ")", loopParses);
                if (loopParses)
                {
                    XmlData.AnimationNode first = loopParsed.Animations.Animation[loopParsed.Animations.Animation.Length - wanted];
                    XmlData.AnimationNode last = loopParsed.Animations.Animation[loopParsed.Animations.Animation.Length - 1];
                    ok &= Check(sb, "a looped chain's last step returns to its first",
                        last.Sequence != null && OnlyEdgeIs(last.Sequence.Next, first.Id));
                }
            }
            return ok;
        }

        /// <summary>
        /// The originals, edge for edge: every animation the fixture declares has, after the build, the same
        /// Sequence.Next, the same Border (present or not, and its Next) and the same Gravity (likewise) as
        /// before it, element-wise on Value, Probability and OnlyFlag. Until 1.1.18 this was a COUNT (originals
        /// + clones), which a build that also rewired a source -- a clone sharing its source's Sequence node, or
        /// PointEveryExitAt aimed at flat[i] instead of clones[i] -- passed while looping the pet into the chain
        /// for ever after the last step (RA-135). Compared against a fresh parse of the fixture, not against the
        /// analyzer's nodes, so the comparison is of the same DTOs through the same deserializer.
        /// </summary>
        private static bool OriginalsUntouched(StringBuilder sb, string fixturePetXml, XmlData.RootNode after, string what)
        {
            XmlData.RootNode before;
            string parseError;
            // Parse FIRST, label SECOND (the argument-order lesson BuildProducesARunnableChain records).
            bool parsedBefore = CompanionXmlValidator.TryParse(fixturePetXml, out before, out parseError) &&
                                before != null && before.Animations != null && before.Animations.Animation != null;
            if (!Check(sb, what + ": the fixture parses again for a before-graph (" + (parseError ?? "") + ")", parsedBefore))
                return false;

            int compared = 0;
            var differing = new List<string>();
            foreach (XmlData.AnimationNode original in before.Animations.Animation)
            {
                if (original == null) continue;
                XmlData.AnimationNode rebuilt = FindById(after, original.Id);
                if (rebuilt == null) { differing.Add("#" + original.Id + " missing"); continue; }
                compared++;
                if (!SameEdges(original.Sequence != null ? original.Sequence.Next : null,
                               rebuilt.Sequence != null ? rebuilt.Sequence.Next : null))
                    differing.Add("#" + original.Id + " sequence");
                if ((original.Border == null) != (rebuilt.Border == null) ||
                    (original.Border != null && !SameEdges(original.Border.Next, rebuilt.Border.Next)))
                    differing.Add("#" + original.Id + " border");
                if ((original.Gravity == null) != (rebuilt.Gravity == null) ||
                    (original.Gravity != null && !SameEdges(original.Gravity.Next, rebuilt.Gravity.Next)))
                    differing.Add("#" + original.Id + " gravity");
            }
            return Check(sb, what + ": the original animations are left untouched, edge for edge (" + compared + " compared" +
                             (differing.Count > 0 ? "; differs: " + string.Join(", ", differing.ToArray()) : "") + ")",
                compared > 0 && compared == before.Animations.Animation.Length && differing.Count == 0);
        }

        private static bool SameEdges(XmlData.NextNode[] a, XmlData.NextNode[] b)
        {
            int countA = a == null ? 0 : a.Length, countB = b == null ? 0 : b.Length;
            if (countA != countB) return false;
            for (int i = 0; i < countA; i++)
            {
                if ((a[i] == null) != (b[i] == null)) return false;
                if (a[i] == null) continue;
                if (a[i].Value != b[i].Value || a[i].Probability != b[i].Probability ||
                    !string.Equals(a[i].OnlyFlag ?? "none", b[i].OnlyFlag ?? "none", StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// A clone must never carry one of the four magic names: the loader binds fall / drag / kill / sync per
        /// node in document order, so the LAST exact match wins, and the clones are appended after the originals
        /// -- a clone called "fall" would BECOME the pet's falling animation and the debug pet would stop falling
        /// correctly (RA-131; until 1.1.18 this said the host took the FIRST, which understated the hazard).
        ///
        /// The chain here is built FROM the magic-named animations on purpose. Chaining the pet's first three
        /// animations proved nothing: they are not magic-named, so dropping the prefix entirely left this
        /// assertion green. Found by mutation testing, which is the only thing that would have found it. The
        /// names come from the one array (F432), so a fifth entry point is chained the day it exists (RA-139).
        /// </summary>
        private static bool MagicNamesAreNeverCloned(StringBuilder sb, string fixturePetXml, PetReport report)
        {
            string[] magic = PetGraph.ReservedEntryPointNames;
            var steps = new List<ChainStep>();
            foreach (AnimNode n in report.Nodes)
                foreach (string m in magic)
                    if (string.Equals(n.Name, m, StringComparison.OrdinalIgnoreCase))
                        steps.Add(new ChainStep { AnimationId = n.Id, Name = n.Name, Repeat = 1 });

            // A fixture with none of them cannot exercise this, and saying so is the point: a silently
            // unexercised guard is what this whole check exists to stop.
            if (!Check(sb, "the fixture supplies magic-named animations to chain (" + steps.Count + " found)",
                    steps.Count > 0))
                return false;

            string error;
            string built = BehaviourChain.BuildDebugXml(fixturePetXml, steps, false, out error);
            if (!Check(sb, "a chain of magic-named animations builds (" + (error ?? "") + ")", built != null))
                return false;

            XmlData.RootNode parsed;
            string parseError;
            bool validated = CompanionXmlValidator.TryParse(built, out parsed, out parseError);
            if (!Check(sb, "the magic-name chain validates (" + (parseError ?? "") + ")", validated))
                return false;

            var names = new List<string>();
            var duplicated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool unique = true, magicSafe = true;
            for (int i = parsed.Animations.Animation.Length - steps.Count; i < parsed.Animations.Animation.Length; i++)
                names.Add(parsed.Animations.Animation[i].Name ?? "");
            foreach (string name in names)
                foreach (string m in magic)
                    if (string.Equals(name, m, StringComparison.OrdinalIgnoreCase)) magicSafe = false;
            // And unique across the WHOLE pet, not just among the clones: two animations sharing a name means
            // anything resolving by name (a module's reaction list, the debug menu) gets whichever its own
            // lookup picks -- the loader takes the last, a first-match search the first (RA-131).
            foreach (XmlData.AnimationNode a in parsed.Animations.Animation)
                if (a != null && !duplicated.Add(a.Name ?? "")) unique = false;

            bool ok = Check(sb, "cloning a magic-named animation does not produce a magic-named clone (" +
                string.Join(", ", names.ToArray()) + ")", magicSafe);
            ok &= Check(sb, "every animation name in the debug companion is still unique", unique);
            return ok;
        }

        /// <summary>
        /// "Play it 10 times" must become 10 nodes, not one node pointing at itself. A self-edge is an infinite
        /// loop, which is a different behaviour and one the user did not ask for.
        /// </summary>
        private static bool RepeatMakesDistinctNodes(StringBuilder sb, string fixturePetXml, PetReport report)
        {
            var steps = new List<ChainStep>
            {
                new ChainStep { AnimationId = report.Nodes[0].Id, Name = report.Nodes[0].Name, Repeat = 4 },
            };
            string error;
            string built = BehaviourChain.BuildDebugXml(fixturePetXml, steps, false, out error);
            if (!Check(sb, "a x4 chip builds (" + (error ?? "") + ")", built != null)) return false;

            XmlData.RootNode parsed;
            string parseError;
            if (!Check(sb, "the x4 chain validates", CompanionXmlValidator.TryParse(built, out parsed, out parseError)))
                return false;

            bool ok = Check(sb, "a x4 chip becomes FOUR distinct animations, not one self-loop",
                parsed.Animations.Animation.Length == report.Nodes.Count + 4);
            // The repeated SOURCE in particular: four clones of one original is where a shared Sequence node
            // or a rewired flat[i] shows first, and the self-edge scan below reads the clones only (RA-135).
            ok &= OriginalsUntouched(sb, fixturePetXml, parsed, "a x4 chip");

            var ids = new HashSet<int>();
            for (int i = parsed.Animations.Animation.Length - 4; i < parsed.Animations.Animation.Length; i++)
                ids.Add(parsed.Animations.Animation[i].Id);
            ok &= Check(sb, "the four clones have four distinct ids", ids.Count == 4);

            bool noSelfEdge = true;
            for (int i = parsed.Animations.Animation.Length - 4; i < parsed.Animations.Animation.Length - 1; i++)
            {
                XmlData.AnimationNode c = parsed.Animations.Animation[i];
                if (c.Sequence != null && c.Sequence.Next != null)
                    foreach (XmlData.NextNode n in c.Sequence.Next)
                        if (n != null && n.Value == c.Id) noSelfEdge = false;
            }
            ok &= Check(sb, "no chained clone points at itself", noSelfEdge);
            return ok;
        }

        private static bool LimitsHold(StringBuilder sb, string fixturePetXml, PetReport report)
        {
            bool ok = true;
            string error;

            ok &= Check(sb, "an empty timeline is refused with a reason",
                BehaviourChain.BuildDebugXml(fixturePetXml, new List<ChainStep>(), false, out error) == null &&
                !string.IsNullOrEmpty(error));

            ok &= Check(sb, "a step naming an animation the companion does not have is refused with a reason",
                BehaviourChain.BuildDebugXml(fixturePetXml,
                    new List<ChainStep> { new ChainStep { AnimationId = 999999, Repeat = 1 } }, false, out error) == null &&
                !string.IsNullOrEmpty(error));

            // Over the cap: one step repeated past MaxChainNodes. Refused rather than truncated, because a
            // silently shortened chain is a chain that does not match the timeline on screen.
            var huge = new List<ChainStep>();
            for (int i = 0; i < BehaviourChain.MaxChainNodes; i++)
                huge.Add(new ChainStep { AnimationId = report.Nodes[0].Id, Repeat = BehaviourChain.MaxRepeatPerStep });
            ok &= Check(sb, "a chain over the node cap is refused rather than truncated",
                BehaviourChain.BuildDebugXml(fixturePetXml, huge, false, out error) == null &&
                !string.IsNullOrEmpty(error));

            // RA-148: the cap's VALUE and its UNIT, at the edge. Two chips whose repeats sum to exactly
            // MaxChainNodes build; one more play is refused, and the refusal counts plays. The far-over case
            // above (2048 plays) proved only that some cap exists.
            int first = report.Nodes[0].Id;
            var atCap = new List<ChainStep>
            {
                new ChainStep { AnimationId = first, Repeat = BehaviourChain.MaxRepeatPerStep },
                new ChainStep { AnimationId = first, Repeat = BehaviourChain.MaxChainNodes - BehaviourChain.MaxRepeatPerStep },
            };
            ok &= Check(sb, "a chain of exactly " + BehaviourChain.MaxChainNodes + " plays builds (" + (error ?? "") + ")",
                BehaviourChain.Plays(atCap) == BehaviourChain.MaxChainNodes &&
                BehaviourChain.BuildDebugXml(fixturePetXml, atCap, false, out error) != null);
            var overCap = new List<ChainStep>(atCap) { new ChainStep { AnimationId = first, Repeat = 1 } };
            string overError;
            string overBuilt = BehaviourChain.BuildDebugXml(fixturePetXml, overCap, false, out overError);
            ok &= Check(sb, "one play over the cap is refused, and the refusal counts in plays (" + (overError ?? "") + ")",
                overBuilt == null && (overError ?? "").IndexOf((BehaviourChain.MaxChainNodes + 1) + " animations", StringComparison.Ordinal) >= 0 &&
                overError.IndexOf("plays", StringComparison.Ordinal) >= 0);
            // The strip's own rules agree with the compiler's, so a chain the strip accepts is one Run builds.
            ok &= Check(sb, "the strip refuses a chip once the chain plays " + BehaviourChain.MaxChainNodes + " and accepts it at one fewer",
                !BehaviourChain.CanAddStep(atCap) &&
                BehaviourChain.CanAddStep(new List<ChainStep>
                {
                    new ChainStep { AnimationId = first, Repeat = BehaviourChain.MaxRepeatPerStep },
                    new ChainStep { AnimationId = first, Repeat = BehaviourChain.MaxChainNodes - BehaviourChain.MaxRepeatPerStep - 1 },
                }));
            var nearlyFull = new List<ChainStep>
            {
                new ChainStep { AnimationId = first, Repeat = BehaviourChain.MaxRepeatPerStep },
                new ChainStep { AnimationId = first, Repeat = BehaviourChain.MaxRepeatPerStep - 1 },
                new ChainStep { AnimationId = first, Repeat = 1 },
            };
            ok &= Check(sb, "a chip's repeat is capped by the room the chain has left: the third of [32, 31, 1] may not repeat at all, the second of [32, 1] may reach 32",
                BehaviourChain.MaxRepeatFor(nearlyFull, 2) == 1 &&
                BehaviourChain.MaxRepeatFor(new List<ChainStep>
                {
                    new ChainStep { AnimationId = first, Repeat = BehaviourChain.MaxRepeatPerStep },
                    new ChainStep { AnimationId = first, Repeat = 1 },
                }, 1) == BehaviourChain.MaxRepeatPerStep);
            ok &= Check(sb, "WITNESS a lone chip may repeat MaxRepeatPerStep times, and no chip may repeat more",
                BehaviourChain.MaxRepeatFor(new List<ChainStep> { new ChainStep { AnimationId = first, Repeat = 1 } }, 0)
                    == BehaviourChain.MaxRepeatPerStep);

            ok &= Check(sb, "junk XML is refused with a reason",
                BehaviourChain.BuildDebugXml("not xml", new List<ChainStep> { new ChainStep { AnimationId = 1 } },
                    false, out error) == null && !string.IsNullOrEmpty(error));
            return ok;
        }

        // ---- small helpers ----

        private static bool HasEdge(AnimNode node, int to, string kind)
        {
            foreach (AnimEdge e in node.Edges)
                if (e != null && e.To == to && e.Kind == kind) return true;
            return false;
        }

        private static bool HasAnyEdge(AnimNode node, int to)
        {
            foreach (AnimEdge e in node.Edges)
                if (e != null && e.To == to) return true;
            return false;
        }

        private static int CountEdges(AnimNode node, int to, string kind)
        {
            int count = 0;
            foreach (AnimEdge e in node.Edges)
                if (e != null && e.To == to && e.Kind == kind) count++;
            return count;
        }

        private static XmlData.AnimationNode FindById(XmlData.RootNode root, int id)
        {
            if (root.Animations == null || root.Animations.Animation == null) return null;
            foreach (XmlData.AnimationNode a in root.Animations.Animation)
                if (a != null && a.Id == id) return a;
            return null;
        }

        private static bool OnlyEdgeIs(XmlData.NextNode[] edges, int target)
        {
            return edges != null && edges.Length == 1 && edges[0] != null && edges[0].Value == target;
        }
    }
}
