using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using DesktopAICompanion.Tools.ShimejiConvert.Shimeji;
using XmlData;

namespace DesktopAICompanion.Tools.ShimejiConvert.Emit
{
    /// <summary>The output of a conversion: the pet, its serialized XML, the honest loss report, and the
    /// reachability verdict the acceptance check reads.</summary>
    public sealed class ConversionResult
    {
        /// <summary>The reason conversion stopped before it produced an XML document, or null when
        /// the document is available to publish or inspect, including after a validation failure.</summary>
        public static string MissingDocumentReason(ConversionResult result, string error)
        {
            if (result != null && result.Root != null && !string.IsNullOrEmpty(result.EmittedXml)) return null;
            if (!string.IsNullOrEmpty(error)) return error;
            if (result != null && !string.IsNullOrEmpty(result.Error)) return result.Error;
            return "Conversion produced no XML document.";
        }

        public RootNode Root;
        public string EmittedXml;
        public ResidueReport Residue;
        public GraphReport Graph;
        public bool Valid;         // the app's own validator accepted the emitted XML
        // The emitted text is a FIXED POINT of parse -> serialize: what the app reads back serializes to the
        // same bytes. Not "parses again": for text this serializer just wrote, a second parse could only ever
        // repeat the first's verdict (F427).
        public bool RoundTrips;
        public string Error;       // validator/emit error, if any

        /// <summary>The machine-checkable acceptance bar: validates, round-trips, and every animation is
        /// reachable (terminals are allowed -- they respawn by design).</summary>
        public bool Accepted { get { return Valid && RoundTrips && Graph != null && Graph.Unreachable.Count == 0; } }
    }

    /// <summary>
    /// Builds a valid, reachable desktopPet pet from a parsed Shimeji skin + its composited sheet.
    ///
    /// v1 is a HUB-AND-SPOKE state machine: each Group1 primitive with sprites becomes one animation, a
    /// standing pose is the hub, and the hub can reach every spoke (which returns to it). This uses every
    /// sprite and produces a lively pet that walks / sits / falls / is draggable, but it does NOT reproduce
    /// Shimeji's conditional Markov behaviour selection -- that simplification is stated in the residue, not
    /// hidden. Group2 actions actually used are recorded as degraded, Group3 as dropped, and the four magic names
    /// (fall / drag / kill / sync) are emitted (kill/sync synthesised, as Shimeji has no equivalent).
    /// </summary>
    public static class PetEmitter
    {
        private const int TickMs = 40;
        private const int MinInterval = 20;
        private const int MaxInterval = 4000;   // cap idle holds at a restful-but-not-frozen 4s

        // A locomotion sequence's repeat count is chosen so the whole walk lasts about this long before the
        // pet re-decides (keep walking / rest / turn), regardless of how slow the source frames are. The old
        // fixed count ran a slow animation (a multi-second Creep) for 6 repeats = 7 passes = ~36s of gliding
        // in one direction -- the "walks weird" report. Total time is (repeat+1) * one-pass duration (see
        // AnimationRuntimeLimits.CalculateTotalSteps: frameCount + frameCount*repeat with repeatfrom 0), so
        // repeat = round(target / passMs) - 1, bounded below by a single pass and above by the old ceiling.
        private const int TargetLocoMs = 2500;
        private const int MinLocoRepeats = 0;   // 0 = play once (AnimationXML: a value of 0 or 1 is no-repeat)
        private const int MaxLocoRepeats = 6;   // the previous fixed value; a fast walk never runs longer than before

        // How long a RESTING pose stays on screen. This has been wrong in BOTH directions, and the resolution
        // is that a rest is not one thing -- it is two, and they want opposite lengths.
        //
        //   * The HUB (Stand) is the pose the pet returns to between every action. Held long, it reads as the
        //     pet standing around doing nothing: it was 9.6s and 67% of every cycle, which is the "doesn't do
        //     anything" report. It must be BRIEF.
        //   * A PERFORMANCE (Sprawl, dangle-legs-with-butterflies, eat-a-berry) is a thing the pet is DOING,
        //     and the user wants to watch it. Cut to ~1.2s (the over-correction after the first fix) it flashes
        //     by unreadably. It must LINGER.
        //
        // So the dwell is split by role. The hand-authored sheep does not need this because its hub is a
        // fast-cycling blink and it has no long performances; a converted pet has rich idle actions and a
        // sticky hub, so the two are timed apart.
        private const int HubDwellMs = 2000;     // the return-to pose: brief, so the pet does not loiter
        // A performance: 9-12s, long enough to actually watch.
        //
        // Shimeji holds a Stay action for as long as the BEHAVIOUR that ran it says to, and the behaviour
        // layer is exactly what this converter does not reproduce. Emitting repeat="0" therefore turned
        // every rest into one pass: Hornet's BePet lasted 0.2s and read as a twitch. Only Stay-type
        // actions get a budget; a one-shot performance (Animate: a trip, a bounce, a needle throw) must
        // still play once.
        private const int RestDwellMs = 11000;
        // A rest's per-frame interval is capped so a "hold this frame for 3 seconds" baked into a source
        // interval (Stand's 3000ms) cannot freeze the animation; the dwell is reached by repeating instead. A
        // real performance's pacing (100-300ms/frame) sits well under this and is untouched.
        private const int MaxRestIntervalMs = 700;
        private const int MaxRestRepeats = 200;  // enough for a short cycle to reach 11s; bounded against runaway

        /// <summary>
        /// Guards the three static fields this class carries across one conversion (`HubSpokes`,
        /// `CollapsedInto`, `ExpandedSetPieces`). Zero when no conversion is running.
        ///
        /// The single-threaded assumption was DOCUMENTED and not enforced: the comment on HubSpokes
        /// says "Single-threaded emit, so a static is safe and keeps the signatures clean", and
        /// nothing checked it. Two overlapping conversions would have one replacing the hub-spoke list
        /// the other is still walking, so one pet's hub could emit edges to the other pet's animation
        /// ids, with the residue accounting crossed the same way.
        ///
        /// Not reachable in the product today, and that is exactly why it is worth asserting: it is
        /// defended by a CALLER -- PetStudio refuses a second import while one is converting, and its
        /// window is a singleton -- rather than by this type. The CLI and the self-tests are strictly
        /// sequential. "Defended by structure rather than by an assertion" is a shape this repo has
        /// had to correct before, so the assertion goes where the assumption lives.
        /// </summary>
        private static int _emitInFlight;

        /// <summary>
        /// The guarded entry point. Throws rather than serialising: a second concurrent conversion is
        /// a caller bug, and quietly queueing it would hide the bug while making the caller slow for
        /// a reason it cannot see.
        ///
        /// A thin wrapper rather than a try/finally around the whole body, which has many exit paths.
        /// </summary>
        public static ConversionResult Emit(ShimejiConfig config, SpriteSheet sheet, Func<string, Bitmap> load, string skinName, Func<string, byte[]> loadSound = null)
        {
            if (System.Threading.Interlocked.CompareExchange(ref _emitInFlight, 1, 0) != 0)
            {
                throw new InvalidOperationException(
                    "PetEmitter.Emit is not re-entrant: it carries per-conversion state in static " +
                    "fields (HubSpokes, CollapsedInto, ExpandedSetPieces), so a second concurrent " +
                    "conversion would corrupt both. Serialise the callers.");
            }
            try { return EmitCore(config, sheet, load, skinName, loadSound); }
            finally
            {
                // Drop the conversion's graph before the flag. After EmitCore returns these three are dead
                // but still rooted: HubSpokes held every floor Emitted -- each with its ShimejiAction, the
                // action's SubtreeBlob string, poses and reference list -- until the NEXT conversion replaced
                // it, or for the life of the PetStudio module's load context after one import (F430). Not
                // the pixels: bitmaps are disposed by the compositor and the sheet belongs to the result.
                // Bounded and small, but there is nothing to keep it for.
                HubSpokes = new List<Emitted>();
                CollapsedInto = new Dictionary<string, Emitted>(StringComparer.Ordinal);
                ExpandedSetPieces = new HashSet<string>(StringComparer.Ordinal);
                System.Threading.Interlocked.Exchange(ref _emitInFlight, 0);
            }
        }

        /// <summary>The refusal of the first top-level action whose name an earlier one already has, or null
        /// (N-converter-duplicate-action-early-01). ShimejiEngine.ConvertSkin and BundleConverter.ConvertBundle run it once
        /// parsing ends, before any sprite is loaded; EmitCore keeps its own check, worded the same, for a caller that hands
        /// <see cref="Emit"/> a config directly.</summary>
        internal static string DuplicateActionNameError(ShimejiConfig config)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (ShimejiAction action in config.Actions)
                if (action != null && !string.IsNullOrEmpty(action.Name) && !names.Add(action.Name))
                    return DuplicateActionNameMessage(action.Name);
            return null;
        }

        private static string DuplicateActionNameMessage(string name)
        {
            return "Duplicate action name '" + name + "'. Give each top-level action its own name.";
        }

        /// <summary>How much per-conversion state the three statics still hold: zero between conversions.
        /// Exposed for the self-test, which is the only way to assert the release in the finally above
        /// without making the fields themselves visible.</summary>
        internal static int RetainedConversionState
        {
            get { return HubSpokes.Count + CollapsedInto.Count + ExpandedSetPieces.Count; }
        }

        private static ConversionResult EmitCore(ShimejiConfig config, SpriteSheet sheet, Func<string, Bitmap> load, string skinName, Func<string, byte[]> loadSound = null)
        {
            var result = new ConversionResult { Residue = new ResidueReport() };
            var actionNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (ShimejiAction action in config.Actions)
            {
                if (!string.IsNullOrEmpty(action.Name) && !actionNames.Add(action.Name))
                {
                    result.Error = DuplicateActionNameMessage(action.Name);
                    return result;
                }
            }
            CollapsedInto = new Dictionary<string, Emitted>(StringComparer.Ordinal);   // per-conversion, not per-process
            skinName = string.IsNullOrWhiteSpace(skinName) ? "Shimeji" : skinName.Trim();
            // Classic frame indexes cannot be -1. Keep an image-less pose as a real blank tile, rather than
            // deleting its time/velocity slot (or its whole action). SpriteSheetBuilder.Build reserves that tile
            // before it chooses the grid and the scale, so a sheet built from PosesToComposite already carries it
            // and is played as it is: its encoding is the one Build measured against the XML budget
            // (N-bd-codex-converter-1-01). Only a sheet the caller built some other way lacks it, and that one
            // gets the tile appended on a copy (the caller owns its sheet), refused where the append crosses a cap.
            if (PosesToComposite(config).Any(p => p != null && string.IsNullOrEmpty(p.Image))
                && !sheet.FrameIndexByKey.ContainsKey(ImageLessFrameKey))
            {
                string blankError;
                sheet = WithImageLessFrame(sheet, out blankError);
                if (sheet == null) { result.Error = blankError; return result; }
            }

            // --- gather sprite-bearing primitives and the magic sources ---
            ShimejiAction fallAction = FirstWithClass(config, "Fall");
            ShimejiAction dragAction = FirstWithClass(config, "Dragged");

            var spokes = new List<Emitted>();
            foreach (ShimejiAction a in config.Actions)
            {
                bool gaze = IsGazeAction(a);
                if (!IsFloorAction(a) && !gaze) continue;      // the floor region (no ceiling/embedded)
                if (a == fallAction) continue;                 // becomes the 'fall' magic animation
                List<int> frames = FramesOf(a, sheet);
                if (frames.Count == 0) continue;               // no sprites (e.g. Look/Offset) -> not an animation
                spokes.Add(new Emitted { Name = SanitizeName(a.Name), Source = a, Frames = frames, IsGaze = gaze });
            }
            spokes = CollapseDirectionPairs(spokes);

            // The WALL region: a separate set, deliberately NOT reachable from the floor hub. Entry is only
            // ever a vertical-border edge on a locomotion animation, which is what stops a wall-cling from
            // playing in the middle of the screen -- the reason wall actions were excluded outright before.
            var wallSpokes = new List<Emitted>();
            foreach (ShimejiAction a in config.Actions)
            {
                if (!IsWallAction(a)) continue;
                List<int> frames = FramesOf(a, sheet);
                if (frames.Count == 0) continue;
                wallSpokes.Add(new Emitted { Name = SanitizeName(a.Name), Source = a, Frames = frames });
            }
            wallSpokes = CollapseDirectionPairs(wallSpokes);

            // The CEILING region. Reachable ONLY from the wall region's climb, via an only="horizontal" edge,
            // so like the wall it can never play mid-screen -- and unlike the wall it cannot even be entered
            // from the floor, since a floor animation never travels upward to reach the top border.
            var ceilingSpokes = new List<Emitted>();
            foreach (ShimejiAction a in config.Actions)
            {
                if (!IsCeilingAction(a)) continue;
                List<int> frames = FramesOf(a, sheet);
                if (frames.Count == 0) continue;
                ceilingSpokes.Add(new Emitted { Name = SanitizeName(a.Name), Source = a, Frames = frames });
            }
            ceilingSpokes = CollapseDirectionPairs(ceilingSpokes);
            // The ceiling is reached by an only="horizontal" edge on a wall spoke that CLIMBS, so a wall
            // region alone is not enough: something has to travel upward.
            //
            // KinitoPET is the case that surfaced this. Its ClimbWall is dropped (it branches on
            // mascot.anchor.*, which this format cannot express), leaving only a static GrabWall -- so the
            // ceiling animations were emitted with nothing able to reach them, and the pet failed acceptance
            // on an unreachable animation.
            //
            // Rather than lose the ceiling, synthesise the climb: a grab pose IS the pet gripping a wall, and
            // giving it upward velocity is what climbing looks like. The same move the emitter already makes
            // for 'turn', which is a hub frame with a flip attached. Only if that fails does the region go.
            SynthesiseClimbIfNeeded(wallSpokes);
            if (!wallSpokes.Any(WillClimb)) ceilingSpokes.Clear();

            // AND THE WALL ITSELF NEEDS A WAY IN, which the two clears above never asked. Every inbound edge to
            // a wall spoke is one of: a travelling floor spoke's only="vertical" / window-left / window-right
            // border edge (BuildSpoke's sideTravel), another wall spoke, or a ceiling spoke's exit --
            // and the ceiling is entered only from a climbing wall spoke or from a JUMP's only="window-bottom"
            // edge. The hub's choice list is floor spokes only; fall/drag/sync/turn route to the hub or to
            // fall; chain steps route to their successor. So a skin with wall art but no travelling floor
            // action, and no jump-plus-ceiling pair, emitted every wall animation with zero inbound edges:
            // Graph.Unreachable non-empty, Accepted false, the CLI exiting 1 and refusing to write the file,
            // on XML the app's own validator accepted and would play. The `turn` guard further down records
            // the identical failure for the identical reason and was applied to `turn` alone (F429).
            //
            // Decided here, where the ceiling was decided, and from the FLOOR spokes only: `spokes` is final
            // at this point (chain entries join it later, and a chain step never carries border edges), and
            // the degenerate hub added below has no source. Both regions go together when the wall goes,
            // because a ceiling without a wall cannot be left or (without a jump) entered. BuildResidue is
            // told what was emitted rather than left to re-derive it from the config, so the report says
            // "left out: nothing can reach the wall" instead of "Wall climbing IS converted".
            bool anyLocomotion = spokes.Any(NeedsSideBorder);
            bool wallReachable = anyLocomotion || (ceilingSpokes.Count > 0 && spokes.Any(Launches));
            if (!wallReachable)
            {
                wallSpokes.Clear();
                ceilingSpokes.Clear();
            }

            // A hub every spoke can return to. Prefer a standing pose, then a drawable fallback: an
            // image-less action keeps its time slot, but must not hide an otherwise visible skin at idle.
            Emitted hub = spokes.FirstOrDefault(e => e.Source != null && string.Equals(e.Source.Name, "Stand", StringComparison.OrdinalIgnoreCase))
                          ?? spokes.FirstOrDefault(e => PosesOf(e).Any(p => p != null && !string.IsNullOrEmpty(p.Image)))
                          ?? spokes.FirstOrDefault();
            if (hub == null)
            {
                // Degenerate skin with no usable primitive: synthesise a one-frame stand on tile 0.
                hub = new Emitted { Name = "stand", Source = null, Frames = new List<int> { 0 } };
                spokes.Add(hub);
            }

            // --- assemble the ordered animation list and assign ids ---
            var all = new List<Emitted>();
            all.AddRange(spokes);
            all.AddRange(wallSpokes);
            all.AddRange(ceilingSpokes);

            Emitted fall = null, drag = null;
            if (fallAction != null)
            {
                List<int> f = FramesOf(fallAction, sheet);
                if (f.Count > 0) fall = new Emitted { Name = "fall", Source = fallAction, Frames = f };
            }
            if (fall == null) fall = new Emitted { Name = "fall", Source = null, Frames = hub.Frames };
            all.Add(fall);

            if (dragAction != null)
            {
                List<int> d = DragSwingFramesOf(dragAction, sheet);
                if (d.Count > 0) drag = new Emitted { Name = "drag", Source = dragAction, Frames = d };
            }
            if (drag == null) drag = new Emitted { Name = "drag", Source = null, Frames = hub.Frames };
            all.Add(drag);

            var kill = new Emitted { Name = "kill", Source = null, Frames = hub.Frames };
            var sync = new Emitted { Name = "sync", Source = null, Frames = hub.Frames };
            // A one-frame "turn" that flips facing, so a walker reaching a screen edge turns and heads back
            // instead of standing against the wall doing idles forever.
            //
            // The name must not collide with a spoke's. Several skins already have an action called "Turn",
            // and emitting a second animation with that name shipped pets carrying TWO <animation> nodes
            // named "turn" -- only one of which had <action>flip</action>. Anything resolving an animation by
            // name (IHost.TryPlayAnimation, the debug menu, a module's reaction list) takes the FIRST match,
            // so which one you got was down to emit order.
            string turnName = UniqueName("turn", spokes, wallSpokes, ceilingSpokes);
            var turn = new Emitted { Name = turnName, Source = null, Frames = hub.Frames };
            all.Add(kill);
            all.Add(sync);

            // ONLY IF SOMETHING CAN REACH IT. `turn`'s sole inbound edge is the border turn added under
            // `if (loco)` further down, so a skin with no Type="Move" action gave it zero inbound edges --
            // and Graph.Unreachable.Count then made ConversionResult.Accepted false and the CLI exit 1, on
            // a pet that was otherwise valid and playable. Measured on a three-action fixture:
            // unreachable=1 (turn), accepted=False.
            //
            // Same move the emitter already makes one screenful up for the ceiling, which clears
            // ceilingSpokes when nothing will climb, and now for the wall region too: do not emit a region
            // nothing can enter. Hand-trimmed and single-pose skins hit this; the shipped corpus never did,
            // because every one carries a Walk. `anyLocomotion` is decided beside those region clears.
            if (anyLocomotion) all.Add(turn);

            // Drop the source's `_left` / `_right` suffixes now the WHOLE name set exists -- including
            // fall/drag/kill/sync and the resolved `turn` -- because whether a rename is safe depends on the
            // other names, and doing it per-spoke could rename `turn_left` onto a `turn` added later.
            {
                var emittedNames = new List<string>();
                foreach (Emitted e in all) emittedNames.Add(e.Name);
                Dictionary<string, string> undirect = UndirectNames(emittedNames);
                if (undirect.Count > 0)
                    foreach (Emitted e in all)
                    {
                        string bare;
                        if (e.Name != null && undirect.TryGetValue(e.Name, out bare)) e.Name = bare;
                    }
            }

            // Set-pieces last, after the name-undirecting pass so their synthetic `<seq>_<n>_<member>`
            // names are left alone, and before Ids are handed out so the chain can reference them.
            List<Emitted> chainSteps = ExpandSetPieces(config, sheet, spokes, all, hub);

            for (int i = 0; i < all.Count; i++) all[i].Id = i + 1;

            // --- build each animation node ---
            HubSpokes = spokes;   // so the hub's <next> set can reach every spoke
            Dictionary<string, int> spokeWeights = BuildSpokeWeights(config);
            foreach (Emitted s in spokes) s.Weight = HubWeightFor(s, hub, spokeWeights);
            // Then guarantee a minimum share, which needs the WHOLE set and so cannot live in HubWeightFor.
            // Without it the damped weights still leave a long tail that is technically reachable and
            // practically invisible: the shipped corpus had 392 of 609 hub options below 1%, the worst at
            // 0.03% (~54 minutes of idling to appear once).
            ApplyHubMinimumShare(spokes, hub);

            // Where a floor walker enters the wall. Prefer a climbing (Move) primitive over a static grab, so
            // hitting an edge actually goes somewhere; null when the skin has no wall sprites, in which case
            // everything below degrades to the previous floor-only behaviour.
            //
            // WillClimb, not ClimbsUpward, for the reason BuildWallSpoke's border edges already give: the
            // source poses do not know about the climb SynthesiseClimbIfNeeded invented, which lives in
            // e.ForcedVelY. Asking the source here meant that on the synthesis path no spoke "climbed", so the
            // entry fell back to wallSpokes[0] whatever spoke had been given the climb -- a Descend first in
            // source order took a floor walker straight down into the floor border and back to `fall`, and
            // the synthesised climb and the ceiling behind it were never entered from the floor (F425).
            Emitted wallEntry = wallSpokes.FirstOrDefault(WillClimb)
                                ?? wallSpokes.FirstOrDefault();

            // Where a climbing pet enters the ceiling, and where a ceiling walker gets back onto a wall.
            // Prefer a DESCENDING wall pose for the exit: leaving the ceiling onto a climb would send the pet
            // straight back up into the border it just left. Same predicate, for the same reason: a
            // synthesised climber's SOURCE is static, so `!ClimbsUpward(source)` picked it as the exit and
            // sent the ceiling walker back up the wall it had just climbed.
            Emitted ceilingEntry = ceilingSpokes.FirstOrDefault();
            Emitted wallExit = wallSpokes.FirstOrDefault(e => !WillClimb(e))
                               ?? wallSpokes.FirstOrDefault();

            // Where a jump LANDS into, so the pet arrives on its feet and keeps moving rather than flipping
            // and standing still. The pet's most-used ground locomotion, taken from the hub weights already
            // computed above: that is the source's own statement of what this character mostly does, and it
            // needs no naming convention to survive a corpus written in five languages. A launcher is excluded
            // -- landing a jump into another jump is the re-jump edge's job, and picking one here would give a
            // pet two different hops in a row with no beat between them.
            Emitted landRun = spokes
                .Where(s => s != hub && IsLocomotion(s) && !Launches(s))
                .OrderByDescending(s => s.Weight)
                .FirstOrDefault();

            var nodes = new List<AnimationNode>();
            foreach (Emitted e in spokes)
                nodes.Add(BuildSpoke(e, hub, fall, turn, wallEntry, wallExit, ceilingEntry, landRun));
            // The non-entry steps of each set-piece. Built the same way as a spoke so they inherit the jump
            // arcs, walk budgets and dwell timing, but absent from HubSpokes so nothing can select them
            // directly -- their only route in is the chain.
            foreach (Emitted e in chainSteps)
                nodes.Add(BuildSpoke(e, hub, fall, turn, wallEntry, wallExit, ceilingEntry, landRun));
            foreach (Emitted e in wallSpokes)
                nodes.Add(BuildWallSpoke(e, fall, wallSpokes, ceilingEntry, hub));
            foreach (Emitted e in ceilingSpokes)
                nodes.Add(BuildCeilingSpoke(e, fall, wallExit, ceilingSpokes));
            nodes.Add(BuildFall(fall, hub));
            nodes.Add(BuildDrag(drag, fall));
            nodes.Add(BuildKill(kill));
            nodes.Add(BuildSync(sync, hub));
            // Paired with the `all.Add(turn)` guard above: emitting the NODE while leaving it out of the
            // name set would put an animation in the file that nothing references, which is the same
            // unreachable-state defect from the other direction.
            if (anyLocomotion) nodes.Add(BuildTurn(turn, hub));

            // --- header (with a generated icon from the hub's first sprite) ---
            var header = BuildHeader(skinName, config, hub, load);

            var root = new RootNode
            {
                Header = header,
                Image = new ImageNode
                {
                    TilesX = sheet.TilesX,
                    TilesY = sheet.TilesY,
                    Png = sheet.Base64Png,
                    // "Alpha" is the host's reserved keyword (Xml.AlphaTransparencyKeyword) selecting the
                    // per-pixel render path; any real colour name keeps the magenta colour-key path.
                    Transparency = sheet.IsAlpha ? "Alpha" : "Magenta",
                },
                Spawns = new SpawnsNode
                {
                    Spawn = new[]
                    {
                        // Both spawns land ON-SCREEN (a spawn's <next> takes probability but NOT only): one
                        // drops in from the top, one appears standing on the floor. An off-screen "walk in
                        // from the edge" needs a locomotion next -- routing it to the stationary hub left the
                        // pet standing off-screen and invisible.
                        new SpawnNode { Id = 1, Probability = 50, X = "random*(screenW-imageW-50)/100+25", Y = "-imageH-20", Next = Next(fall.Id, 100, null) },
                        new SpawnNode { Id = 2, Probability = 50, X = "random*(screenW-imageW-50)/100+25", Y = "areaH-imageH", Next = Next(hub.Id, 100, null) },
                    },
                },
                Animations = new AnimationsNode { Animation = nodes.ToArray() },
                Childs = new ChildsNode(),   // Breed is Group3 -> no children
            };

            // --- sounds: transcode each sounded action's clip to MP3 and attach it to that animation. The
            // desktopPet format ties a sound to an animation (played at its start), so a per-pose clip is
            // mapped to the whole animation via its FIRST sounded pose; per-pose timing is not reproduced. All
            // best-effort -- a missing clip / no transcoder just leaves it silent. ---
            //
            // BUDGETED HERE, PER EMBEDDING, AGAINST THE ROOM THE SHEET LEFT. Two budgets were written as if
            // each were the only consumer of the 12 MiB: the compositor accepts a sheet as soon as it plus a
            // 256 KiB markup allowance fits, and SoundBaker allowed a fixed 3 MiB of MP3 while knowing nothing
            // about the sheet, so a frame-heavy skin that landed near the cap plus a few clips was ACCEPTED on
            // a box without ffmpeg and refused with "Pet XML exceeds the 12 MiB limit" on one with it (F435).
            // And the baker charges a CLIP once while this loop embeds it once per animation that plays it --
            // a sounded action that is also a set-piece member is embedded as the spoke and again as every
            // chain step -- so the emitted audio could exceed what the baker believed it allowed (F426). One
            // running total over what is actually WRITTEN, checked against the sheet's own projection and the
            // validator's per-sound and total audio caps, is the number both findings wanted. A clip that does
            // not fit is skipped, not the conversion: the residue says how many were dropped for room.
            //
            // And against the validator's COUNT cap (R-068): one <sound> node is written per sounded emitted
            // animation and the animation cap is 1024, so 300 posed actions all naming one 20 KiB footstep
            // passed every byte check here and produced a document the validator refuses on its 256th node.
            // Each refusal is counted under its own cause, because the residue used to file a clip over the
            // per-clip cap under "the sprite sheet left no room", which sends the user to the wrong number.
            //
            // The base64 is built only for an embedding that FITS, and once per distinct clip (RA-371): the
            // room test needs only the encoded LENGTH, which is a closed form (4 chars per 3 bytes, rounded up
            // to a whole quad), and the string it used to build first was ~1.4M chars of garbage per refused
            // 1 MiB clip on exactly the path whose purpose is not to write it. SoundBaker hands back the same
            // byte[] for every animation that plays a clip, so the memo is keyed on the array's identity and a
            // clip embedded N times is encoded once; the emitted document is byte-identical either way.
            long xmlRoom = (long)SpriteSheetBuilder.XmlBudgetBytes - ProjectedXmlBytesOf(sheet);
            long audioBase64 = 0, audioBytes = 0;
            int soundWanted = 0, soundCaptured = 0, soundNoRoom = 0, soundOverClipCap = 0, soundNoSlot = 0;
            var soundNodes = new List<SoundNode>();
            var encodedByClip = new Dictionary<byte[], string>(ReferenceEqualityComparer.Instance);
            foreach (Emitted e in all)
            {
                if (e.Source == null) continue;
                string clip = FirstSoundClip(e.Source);
                if (clip == null) continue;
                soundWanted++;
                if (loadSound == null) continue;
                byte[] mp3;
                try { mp3 = loadSound(clip); } catch { mp3 = null; }
                if (mp3 == null || mp3.Length == 0) continue;
                if (mp3.Length > DesktopAICompanion.CompanionXmlValidator.MaximumAudioBytesPerSound) { soundOverClipCap++; continue; }
                if (soundNodes.Count >= DesktopAICompanion.CompanionXmlValidator.MaximumSounds) { soundNoSlot++; continue; }
                long encodedLength = Base64LengthOf(mp3.Length);
                bool fits = audioBytes + mp3.Length <= DesktopAICompanion.CompanionXmlValidator.MaximumAudioBytesTotal
                            && audioBase64 + encodedLength + SoundMarkupAllowanceBytes <= xmlRoom;
                if (!fits) { soundNoRoom++; continue; }
                string base64;
                if (!encodedByClip.TryGetValue(mp3, out base64))
                {
                    base64 = Convert.ToBase64String(mp3);
                    encodedByClip[mp3] = base64;
                }
                audioBytes += mp3.Length;
                audioBase64 += base64.Length + SoundMarkupAllowanceBytes;
                soundNodes.Add(new SoundNode
                {
                    Id = e.Id,
                    Probability = 100,
                    Loop = 0,
                    Base64 = base64,
                });
                soundCaptured++;
            }
            if (soundNodes.Count > 0)
                root.Sounds = new SoundsNode { Sound = soundNodes.ToArray() };

            BuildResidue(config, result.Residue, sheet.IsAlpha, all, wallSpokes.Count > 0, ceilingSpokes.Count > 0,
                ClippedCeilingFrames(ceilingSpokes, sheet));
            AppendSoundResidue(result.Residue, soundWanted, soundCaptured, loadSound != null, soundNoRoom, soundOverClipCap, soundNoSlot);

            // --- validate + round-trip + reachability ---
            result.Root = root;
            result.EmittedXml = ShimejiEngine.Serialize(root);
            RootNode reparsed;
            string error;
            result.Valid = ShimejiEngine.TryValidate(result.EmittedXml, out reparsed, out error);
            result.Error = error;
            if (result.Valid)
            {
                result.Graph = ShimejiEngine.Analyze(reparsed);
                // A FIXED-POINT check, not a second validation. ShimejiEngine.RoundTrips (serialize, then
                // validate again) is the right oracle for the CLI's verify verb on HAND-AUTHORED pets, where
                // whether the DTOs can express a file someone typed is a real question. Here the input is text
                // this same serializer wrote from these same DTOs, so a second TryParse could only repeat the
                // first's verdict -- at the price of a second XSD compile, deserialize, base64 decode and full
                // PNG decode of a sheet up to 12 MiB, plus every sound's sniff, per conversion (F427). What CAN
                // fail independently is determinism: what the app reads back must serialize to the very bytes
                // that were written. A DTO member that does not round-trip, or an element the text omits that
                // the DTO reads back as its default and writes out again, shows up here as a first-difference
                // offset rather than passing in silence. One extra Serialize of the reparsed tree, no decode.
                string again = ShimejiEngine.Serialize(reparsed);
                result.RoundTrips = string.Equals(again, result.EmittedXml, StringComparison.Ordinal);
                if (!result.RoundTrips && string.IsNullOrEmpty(result.Error))
                    result.Error = "the emitted XML is not a fixed point of parse -> serialize: "
                        + FirstDifference(result.EmittedXml, again);
            }
            else
            {
                result.Graph = ShimejiEngine.Analyze(root);
            }
            return result;
        }

        private sealed class Emitted
        {
            public int Id;
            public string Name;
            public ShimejiAction Source; // null for synthesised animations
            public List<int> Frames;
            public int Weight = HubBaseWeight; // how often the hub selects this spoke (source behaviour frequency + baseline)
            // Overrides the vertical velocity read from the source poses. Set only when a wall region has
            // sprites but no CLIMBING action, so a static grab pose can be animated upward -- see
            // SynthesiseClimbIfNeeded.
            public int? ForcedVelY;
            // One step of a converted SET-PIECE. When set, this animation's only exit is that animation, at
            // probability 100, so a scripted run plays in order and always completes. That is the whole
            // reason a set-piece can be converted at all: a member like "walk off screen" is only safe when
            // the return leg is structurally its sole successor, not a weighted option among many.
            public Emitted ChainNext;
            // Name to look this spoke's hub weight up by, when that is not Source.Name. A set-piece chain
            // entry is the one case: its Source is the run's FIRST MEMBER, but the frequency a behaviour
            // declared belongs to the SEQUENCE. Keying on Source.Name would credit the entry with the
            // member's own weight and double-count the sequence's -- once on the entry, once on every
            // member the behaviour also resolves to.
            public string WeightKey;
            // Number of steps in the set-piece this animation ENTERS; 1 for everything else. A hub weight is
            // a selection probability, but what the artist's Frequency describes is how much of the pet's
            // LIFE an activity should occupy, and those two only coincide for spokes of similar length. An
            // eight-member chain picked as often as a one-shot Sit occupies roughly eight times the minutes.
            // Dividing by the length is not a fudge factor: it is what makes the existing weight mean the
            // thing it already claims to mean.
            public int ChainLength = 1;
            // A gaze pose: emitted with the faceCursor sequence action so it is aimed at the pointer on
            // entry, rather than held facing an arbitrary direction.
            public bool IsGaze;
        }

        private static ShimejiAction FirstWithClass(ShimejiConfig config, string shortClass)
        {
            foreach (ShimejiAction a in config.Actions)
                if (string.Equals(a.Class, shortClass, StringComparison.Ordinal)) return a;
            return null;
        }

        /// <summary>The length Convert.ToBase64String produces for <paramref name="byteCount"/> bytes (no line
        /// breaks): four characters per three bytes, padded to a whole quad. Lets the sound loop's room test
        /// run without building the string it may then throw away (RA-371).</summary>
        internal static long Base64LengthOf(long byteCount)
        {
            return byteCount <= 0 ? 0 : 4L * ((byteCount + 2) / 3);
        }

        /// <summary>
        /// True when some top-level action's PLAYED variant names a Sound clip: the emitter's own view of what
        /// an embedding could ask for (FirstSoundClip reads the same poses), as opposed to the parser's
        /// document-wide census, which also counts poses inside nested composites and non-played variants
        /// that no embedding ever reads (RA-377). ShimejiEngine.ConvertSkin gates the ffmpeg probe on this.
        /// </summary>
        internal static bool HasSoundedEmittableAction(ShimejiConfig config)
        {
            if (config == null) return false;
            foreach (ShimejiAction a in config.Actions)
                if (a != null && FirstSoundClip(a) != null) return true;
            return false;
        }

        /// <summary>
        /// A wall primitive: Group1, has sprites, not Embedded, and its border context is Wall.
        ///
        /// Deliberately does NOT inherit IsFloorAction's rejection of upward velocity. On the floor a negative
        /// VelY launches the pet off the top of the screen, which is why that guard exists; on a wall climbing
        /// up IS the behaviour. The separation is what makes it safe to allow one and not the other.
        ///
        /// Wall poses need no anchor rework: the reference conf anchors ClimbWall and GrabWall at the same
        /// 64,128 as Stand and Walk, so admitting them to the sheet cannot change cell geometry. (Ceiling poses
        /// anchor at 64,48 and DO need normalising, which is why they are a separate step.)
        /// </summary>
        internal static bool IsWallAction(ShimejiAction a)
        {
            if (a == null) return false;
            // Group1 OR Group2. Group2 means "the SELECTION CONDITION needs host
            // state we do not have" (ShimejiModel: a condition referencing cursor/anchor/activeIE), not "the
            // animation is unconvertible" -- and the wall region replaces Shimeji's conditional selection with
            // its own border-driven graph, so that condition was never going to be honoured either way. The
            // emitter already discards conditions everywhere by using Animations[0] only.
            // Without this, the reference conf contributes GrabWall (Group1) but NOT ClimbWall (Group2), so
            // the pet grabs the wall and hangs there motionless -- half a feature.
            // Group3 stays out: those are Embedded classes (window throwing, breeding), which is code.
            if (a.Group != FidelityGroup.Group1 && a.Group != FidelityGroup.Group2) return false;
            if (a.Animations.Count == 0 || a.Animations[0].Poses.Count == 0) return false;
            if (a.Class != null) return false;
            return string.Equals(a.BorderType, "Wall", StringComparison.Ordinal);
        }

        /// <summary>A name no emitted spoke already uses, so two animations can never share one. The magic
        /// names (fall/drag/kill/sync) are safe because the emitter takes those actions over as the magic
        /// animation rather than emitting them as spokes; "turn" is synthesised, so it can collide.</summary>
        private static string UniqueName(string preferred, params IEnumerable<Emitted>[] taken)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (IEnumerable<Emitted> set in taken)
                if (set != null)
                    foreach (Emitted e in set)
                        if (e != null && e.Name != null) used.Add(e.Name);
            if (!used.Contains(preferred)) return preferred;
            for (int n = 2; n < 100; n++)
            {
                string candidate = preferred + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!used.Contains(candidate)) return candidate;
            }
            return preferred + Guid.NewGuid().ToString("N").Substring(0, 4);
        }

        /// <summary>
        /// Give a wall region an upward climb when the source did not supply one.
        ///
        /// A skin can have perfectly good wall SPRITES and still lose its climbing ACTION, because the climb
        /// was the thing that branched on host state this format cannot express (KinitoPET's ClimbWall reads
        /// mascot.anchor.*). What is left is a static grab, and the whole wall-and-ceiling chain needs
        /// something that moves up.
        ///
        /// A grab pose is the pet gripping a wall, so animating it upward reads as climbing. Applied to the
        /// LAST wall spoke rather than the first, so a descend (which the collapse tends to order after the
        /// grab) is not the one commandeered; if that leaves the region with a single spoke, that spoke both
        /// climbs and is the ceiling entry, which is exactly what a one-pose wall skin can support.
        /// </summary>
        private static void SynthesiseClimbIfNeeded(List<Emitted> wallSpokes)
        {
            if (wallSpokes.Count == 0) return;
            if (wallSpokes.Any(WillClimb)) return;

            // Prefer a spoke that is not already descending: turning a descend into a climb would fight the
            // source's own intent, and the border edges route descend -> fall deliberately.
            Emitted target = wallSpokes.LastOrDefault(e => e.Source == null || !DescendsDownward(e.Source))
                             ?? wallSpokes[wallSpokes.Count - 1];
            target.ForcedVelY = SynthesisedClimbVelY;
        }

        // Matches the hand-authored sheep's wall_slide (y=-30) in intent but far gentler, because this is a
        // STATIC pose being slid upward rather than a real climb cycle: fast enough to read as climbing,
        // slow enough that a single frame does not look like it is being yanked.
        private const int SynthesisedClimbVelY = -6;

        private static bool WillClimb(Emitted e)
        {
            if (e == null) return false;
            if (e.ForcedVelY.HasValue) return e.ForcedVelY.Value < 0;
            return e.Source != null && ClimbsUpward(e.Source);
        }

        private static bool DescendsDownward(ShimejiAction a)
        {
            foreach (ShimejiPose p in PosesOf(a))
                if (p != null && p.VelY > 0) return true;
            return false;
        }

        /// <summary>
        /// Source actions merged away by <see cref="CollapseDirectionPairs"/> as duplicates or left/right
        /// mirrors, each mapped to the sibling that SURVIVED it. Converted, just not under their own name,
        /// and the accounting needs to say so rather than report them as unexplained; and a set-piece that
        /// names a merged member must play the survivor's poses, not the member's own, because the survivor
        /// is the variant whose velocity matches the unmirrored art (N-tools-01). A name set alone could
        /// answer the first question and not the second.
        /// </summary>
        private static Dictionary<string, Emitted> CollapsedInto = new Dictionary<string, Emitted>(StringComparer.Ordinal);

        private static void RecordCollapsed(Emitted loser, Emitted survivor)
        {
            if (loser == null || loser.Source == null || loser.Source.Name == null) return;
            CollapsedInto[loser.Source.Name] = survivor;
            // A survivor that is itself replaced takes its earlier losers with it: with A(+2) kept first,
            // B(+2) merged into A, then C(-2) replacing A as the leftward variant, B must point at C, or
            // a chain naming B would be built from an Emitted that is no longer in the spoke list.
            foreach (string name in new List<string>(CollapsedInto.Keys))
                if (ReferenceEquals(CollapsedInto[name], loser)) CollapsedInto[name] = survivor;
        }

        /// <summary>
        /// The action whose poses a set-piece step for <paramref name="member"/> is built from: the sibling
        /// it was collapsed into, when it was, else itself. Same frames either way, by the collapse rule.
        /// </summary>
        private static ShimejiAction SurvivorOf(ShimejiAction member)
        {
            Emitted survivor;
            if (member != null && member.Name != null && CollapsedInto.TryGetValue(member.Name, out survivor)
                && survivor != null && survivor.Source != null)
                return survivor.Source;
            return member;
        }

        /// <summary>
        /// Collapse direction pairs into one animation each.
        ///
        /// A source skin stores ONE set of artwork and then defines walk_left AND walk_right over the very
        /// same frames, because the player is expected to MIRROR one of them. This engine does exactly that:
        /// <c>FormCompanion.GetSpriteFrame</c> draws <c>Xml.GetSpriteFrame(index, !IsMovingLeft)</c>, so unmirrored
        /// art is the left-facing direction and the mirror is applied when the pet faces right.
        ///
        /// Emitting BOTH variants therefore produced a pet that moonwalked. With the default
        /// IsMovingLeft=true, walk_left drew left-facing art moving left (right), while walk_right drew the
        /// same left-facing art moving RIGHT (wrong); after a flip the two swapped which one was broken. Half
        /// of all locomotion was wrong in either facing, which reads as "the pet only ever faces left".
        ///
        /// So keep ONE animation per identical frame list and let the flip handle facing, exactly as every
        /// hand-authored pet does. Identity is the FRAME LIST, not the name: it needs no naming convention,
        /// and it cannot merge two animations that genuinely differ in artwork. Where there is a choice the
        /// leftward variant wins, because unmirrored art is what the engine treats as left-facing.
        /// </summary>
        private static List<Emitted> CollapseDirectionPairs(List<Emitted> candidates)
        {
            var kept = new List<Emitted>();
            foreach (Emitted e in candidates)
            {
                // IsGaze has to match. A gaze and an ordinary rest are frequently the SAME drawing held still
                // (Ralsei's gaze fallback is his sit pose), so frames and velocities agree and the collapse
                // would happily merge them -- keeping whichever came first and, half the time, discarding the
                // faceCursor tag that is the only difference between the two.
                //
                // Whether it LAUNCHES has to match too, for the same reason one step further. An embedded Jump
                // declares its launch on the action (Class, VelocityParam), not in a pose, so its poses read
                // Velocity="0,0" and a jump drawn with the rest pose's own art matches a Stay pose frame for
                // frame and velocity for velocity. Merged, whichever came first survived: the jump vanished
                // into a stationary pose, or, in the other order, the rest pose launched into an arc (Codex
                // finding C01). Class and Type are not compared wholesale on purpose: a left/right pair with
                // different Types is still one behaviour, and the arc is the one difference BuildSpoke makes.
                int existing = kept.FindIndex(k => k.IsGaze == e.IsGaze && Launches(k) == Launches(e)
                                                   && SameFrames(k, e) && MirrorsOrDuplicates(k, e));
                if (existing < 0) { kept.Add(e); continue; }
                // Prefer the LEFTWARD variant: unmirrored art is what the engine treats as left-facing.
                // Whichever loses, record it: its source action is real and converted, just merged into an
                // identical sibling, and the residue must be able to say that rather than leave it silent.
                if (FirstVelX(e) < 0 && FirstVelX(kept[existing]) >= 0)
                {
                    RecordCollapsed(kept[existing], e);
                    kept[existing] = e;
                }
                else RecordCollapsed(e, kept[existing]);
            }
            return kept;
        }

        private static bool SameFrames(Emitted a, Emitted b)
        {
            if (a.Frames.Count != b.Frames.Count) return false;
            for (int i = 0; i < a.Frames.Count; i++) if (a.Frames[i] != b.Frames[i]) return false;
            return true;
        }

        /// <summary>
        /// True only when two same-framed animations are the SAME behaviour: either an exact duplicate, or a
        /// left/right pair (horizontal velocity mirrored, vertical velocity identical).
        ///
        /// Comparing frame lists alone is not enough, and getting that wrong cost KinitoPET its wall climb.
        /// Its GrabWall and ClimbWall are built from the very same four images -- because the art IS the pet
        /// gripping a wall -- but GrabWall holds still (0,0 throughout) while ClimbWall travels up
        /// (0,0 / 0,-1 / 0,-2 / 0,-1). Two genuinely different behaviours over one set of drawings. Merging
        /// them kept the static grab, threw away the climb, and with it the only route to the ceiling.
        /// </summary>
        private static bool MirrorsOrDuplicates(Emitted a, Emitted b)
        {
            List<ShimejiPose> pa = PosesOf(a), pb = PosesOf(b);
            if (pa.Count != pb.Count) return false;
            bool identical = true, mirrored = true;
            for (int i = 0; i < pa.Count; i++)
            {
                if (pa[i].VelX != pb[i].VelX || pa[i].VelY != pb[i].VelY) identical = false;
                if (pa[i].VelX != -pb[i].VelX || pa[i].VelY != pb[i].VelY) mirrored = false;
                if (!identical && !mirrored) return false;
            }
            return identical || mirrored;
        }

        private static List<ShimejiPose> PosesOf(Emitted e)
        {
            return e == null ? new List<ShimejiPose>() : PosesOf(e.Source);
        }

        /// <summary>
        /// The poses of the variant an action actually PLAYS: <see cref="VariantFor"/>'s pick, which is
        /// Animations[0] for everything but a gaze and the unconditional catch-all for a gaze.
        ///
        /// Every reader of an action's timing, velocity, sound or icon goes through here, not through
        /// Animations[0]. FramesOf and PosesToComposite already asked VariantFor which variant the pet plays;
        /// BuildSpoke, the wall and ceiling builders, IsLocomotion, ClimbsUpward, DescendsDownward, LaunchVelY,
        /// FirstSoundClip and the hub icon each read Animations[0] on their own, so a gaze's FRAMES came from
        /// the catch-all while its intervals, its rest dwell arithmetic and its sound clip came from the
        /// first, cursor-conditioned variant it does not play (F428). For a non-gaze the two agree, which is
        /// why it never showed; for a gaze whose variants differ in Duration the pose cycled at the wrong
        /// pace. "Which variant" is decided once, in VariantFor, and consumed here.
        /// </summary>
        private static List<ShimejiPose> PosesOf(ShimejiAction a)
        {
            ShimejiAnimation variant = VariantFor(a);
            return variant == null ? new List<ShimejiPose>() : variant.Poses;
        }

        private static int FirstVelX(Emitted e)
        {
            List<ShimejiPose> poses = PosesOf(e);
            return poses.Count > 0 ? poses[0].VelX : 0;
        }

        /// <summary>
        /// A GAZE primitive: a stationary floor pose whose only reason to exist is the pointer
        /// ("sit and look at the mouse"). Admitted as Group1 OR Group2, and emitted with the
        /// <c>faceCursor</c> sequence action so it is actually aimed.
        ///
        /// A cursor condition makes the whole action Group2. Floor admission keeps moving cursor actions
        /// out; this stationary subset can use faceCursor rather than throwing away the pointer response.
        /// The wall region already makes the Group2 argument (a lost SELECTION condition is not an
        /// unconvertible animation), and here it is stronger: the condition is not being discarded, it is
        /// being IMPLEMENTED. "Face whichever way the pointer is" is exactly what faceCursor does.
        ///
        /// Stationary only. A cursor-conditioned action that MOVES is a chase, which needs per-tick steering
        /// this format cannot express, and admitting one would give a pet that lurches off in a fixed
        /// direction whenever it felt like chasing.
        /// </summary>
        internal static bool IsGazeAction(ShimejiAction a)
        {
            if (a == null) return false;
            if (a.Group != FidelityGroup.Group1 && a.Group != FidelityGroup.Group2) return false;
            if (a.Animations.Count == 0 || a.Animations[0].Poses.Count == 0) return false;
            if (a.Class != null) return false;   // Embedded behaviour (Pinched is Dragged), handled elsewhere
            if (a.BorderType != null && !string.Equals(a.BorderType, "Floor", StringComparison.Ordinal)) return false;
            if (Has(a.SubtreeBlob, "activeIE")) return false;   // a window target is not a floor gaze
            if (!Has(a.SubtreeBlob, "cursor")) return false;
            // EVERY variant, not just the first: the whole point of the cascade is that any of them can be the
            // one that plays, so one moving variant makes the action a chase however still the others are.
            foreach (ShimejiAnimation variant in a.Animations)
            {
                if (variant == null) continue;
                foreach (ShimejiPose p in variant.Poses)
                    if (p != null && (p.VelX != 0 || p.VelY != 0)) return false;   // moving => a chase, not a gaze
            }
            return true;
        }

        /// <summary>
        /// Ordinal, matching <c>ActionClassifier.Has</c>. These two run over the SAME SubtreeBlob looking
        /// for the same lowercase tokens, and they disagreed: this one was OrdinalIgnoreCase. The blob
        /// includes the action's Name, so an action merely CALLED something with "Cursor" in it was
        /// emitted as a gaze while the classifier reported no cursor state. Beyond the stray
        /// <c>faceCursor</c> tag, <c>VariantFor</c> then switches to the last-unconditional-variant rule
        /// instead of Animations[0], and <c>CollapseDirectionPairs</c> refuses to merge it with an
        /// identical non-gaze sibling because IsGaze is part of the match key.
        ///
        /// Ordinal is the correct reading rather than merely the consistent one: every token tested for
        /// here and in the classifier is a case-sensitive Shimeji identifier (activeIE, totalCount,
        /// TargetX, Math.random), and "cursor" comes from mascot.environment.cursor.
        /// </summary>
        private static bool Has(string blob, string needle)
        {
            return blob != null && blob.IndexOf(needle, StringComparison.Ordinal) >= 0;
        }

        /// <summary>
        /// The <see cref="ShimejiAnimation"/> variant to use for an action. Animations[0] for everything
        /// except a gaze, where it is the UNCONDITIONAL fallback variant.
        ///
        /// Every other action's variants are alternatives whose first is as good as any. A gaze's are not:
        /// they are a cascade over where the pointer is, and taking the first would pin the pet in whichever
        /// extreme the author happened to write at the top. Measured across the seven skins that ship one, the
        /// first variant is always <c>cursor.y &lt; screen.height/2.5</c> or <c>/2</c> -- "the pointer is near
        /// the top of the screen" -- so Animations[0] is a pet permanently craning upward.
        ///
        /// The last variant carries no Condition in all four shapes present in the corpus (2, 3 and 7 variants
        /// wide), because Shimeji takes the first match top to bottom and an author must end the cascade with a
        /// catch-all or the action can fail to resolve. That catch-all is by construction the neutral pose, and
        /// it is the one frame that is correct under a horizontal-only aim.
        ///
        /// A median pick was the alternative and is wrong on the widest case: Serial Designation J's seven
        /// variants split on cursor.x as well as cursor.y, so the middle of the list is "up and to the left",
        /// not "level".
        /// </summary>
        private static ShimejiAnimation VariantFor(ShimejiAction a)
        {
            if (a == null || a.Animations.Count == 0) return null;
            if (!IsGazeAction(a)) return a.Animations[0];
            for (int i = a.Animations.Count - 1; i >= 0; i--)
            {
                ShimejiAnimation v = a.Animations[i];
                if (v != null && v.Poses.Count > 0 && string.IsNullOrWhiteSpace(v.Condition)) return v;
            }
            return a.Animations[0];
        }

        /// <summary>
        /// A ceiling primitive: the same admission rules as <see cref="IsWallAction"/>, but BorderType Ceiling.
        ///
        /// Group2 is admitted for the same reason as the wall: the reference conf makes ClimbCeiling
        /// conditional, and the emitter replaces Shimeji's conditional selection with its own border-driven
        /// graph anyway.
        ///
        /// Unlike the wall, these poses DO need an anchor rework. The reference conf anchors GrabCeiling and
        /// ClimbCeiling at 64,48 rather than the 64,128 that Stand and Walk use, because for a hanging mascot
        /// the contact point is near the top of the sprite. Compositing them under the floor convention would
        /// hang them from their feet, so <see cref="PosesToComposite"/> marks them AnchorToTop.
        /// </summary>
        internal static bool IsCeilingAction(ShimejiAction a)
        {
            if (a == null) return false;
            if (a.Group != FidelityGroup.Group1 && a.Group != FidelityGroup.Group2) return false;
            if (a.Animations.Count == 0 || a.Animations[0].Poses.Count == 0) return false;
            if (a.Class != null) return false;
            return string.Equals(a.BorderType, "Ceiling", StringComparison.Ordinal);
        }

        /// <summary>
        /// A floor-appropriate primitive: Group1 or Group2, has poses, Floor (or unset) border context, and either
        /// not Embedded at all or one of the frame-playing embedded classes (see
        /// <see cref="IsFramePlayingEmbeddedClass"/> -- Jump/Regist/Broadcast*/MoveWithTurn in, Look/Offset/Fall/
        /// Dragged/SelfDestruct out). Wall/ceiling/climb primitives are excluded from the floor behaviour --
        /// they would play nonsensically on the floor -- and emitted in their own regions.
        /// </summary>
        internal static bool IsFloorAction(ShimejiAction a)
        {
            // Group2 may lose selection state while keeping frames. Window navigation and moving cursor
            // chases need targets or steering, so they cannot become arbitrary hub choices or merged weights.
            if (a == null || (a.Group != FidelityGroup.Group1 && a.Group != FidelityGroup.Group2)) return false;
            if (Has(a.SubtreeBlob, "activeIE")) return false;
            if (Has(a.SubtreeBlob, "cursor") && !IsGazeAction(a)) return false;
            if (a.Animations.Count == 0 || a.Animations[0].Poses.Count == 0) return false;
            // Embedded actions used to be refused wholesale here, which silently contradicted the
            // classifier. ActionClassifier already grades Regist as Group1 "drag-resist animation; plays
            // as ordinary frames", the Broadcast family and MoveWithTurn as Group1 "converts as ordinary
            // frames", and Jump as Group1 "jump arc" -- then the emitter declined all of them and the
            // residue report listed them as "not attempted". Measured in the 2026-09-25 corpus census:
            // Jumping unattempted in 11 of the 12 desktop-sourced companions and Resisting in 11, the
            // single widest remaining converter gap.
            //
            // Fall / Dragged / SelfDestruct stay excluded because they become the magic fall/drag/kill
            // animations, and emitting them as spokes as well would duplicate them. Look and Offset are a
            // facing change and a positional nudge, not animations.
            if (a.Class != null && !IsFramePlayingEmbeddedClass(a)) return false;
            if (a.BorderType != null && !string.Equals(a.BorderType, "Floor", StringComparison.Ordinal)) return false;
            // Upward velocity used to be rejected outright here, because an unbounded climb or fling launches
            // the pet off the top of the screen. That guard also refused every JUMP: 81 actions across 27
            // pets, more than any other single gap, and the widest of the lot.
            //
            // It was never a format or engine limitation. The hand-authored pets jump constantly --
            // yellow_sheep carries 22 upward-start animations, its `jump` being -15 up then +20 down, and NOT
            // ONE of them has a <gravity> element, because the whole arc lives in the start/end
            // interpolation. Gravity would end the jump the instant the pet left the ground.
            //
            // So an upward floor action is admitted, and BuildSpoke emits it as a bounded arc (clamped launch,
            // forced descent, no gravity) rather than passing the source velocity through. Bounded is what
            // makes it safe: whatever the source asked for, the pet comes back down.
            return true;
        }

        /// <summary>
        /// Embedded classes whose frames are an ordinary animation, so they belong on the floor graph.
        ///
        /// ONE list, owned by the classifier (<see cref="ActionClassifier.FramePlayingClasses"/>), so the two
        /// halves of the contract cannot drift. The switch that used to live here was the emitter's private
        /// copy of that list, and ClassifierSelfTest's "agreement" check compared it against itself: a class
        /// added to either side alone passed in silence (F446). Adding a class now means adding it THERE, and
        /// the self-test grades a synthetic action of every listed class through both halves.
        /// </summary>
        internal static bool IsFramePlayingEmbeddedClass(ShimejiAction a)
        {
            return a != null && ActionClassifier.IsFramePlayingClass(a.Class);
        }

        /// <summary>
        /// The strongest upward velocity anywhere in a floor action, as a negative number (0 = never rises).
        /// </summary>
        private static int LaunchVelY(ShimejiAction a)
        {
            int strongest = 0;
            foreach (ShimejiPose p in PosesOf(a))
                if (p != null && p.VelY < strongest) strongest = p.VelY;
            return strongest;
        }

        /// <summary>
        /// True when a floor action LAUNCHES: it rises, and it rises hard enough to mean it. Emitted as a
        /// solved arc rather than with the source's own velocities, so neither a pathological launch nor a
        /// gentle drift decides how high the pet goes.
        ///
        /// The <see cref="JumpMinLaunchY"/> floor matters because the alternative is not "a smaller jump": an
        /// action that drifts up 5px per tick and has its end forced to +20 spends most of its sequence
        /// falling, which is how Grapple1 shipped as a 16px twitch and `fly` as an 8px one. Below the floor
        /// the rise is FLATTENED instead (see BuildSpoke), which keeps the animation and its sprites and only
        /// discards the vertical component the floor cannot carry safely.
        /// </summary>
        private static bool Launches(Emitted e)
        {
            return e != null && e.Source != null && QualifiesAsJump(e.Source);
        }

        /// <summary>Whether an action converts to a jump. Public so BuildResidue reports exactly the set
        /// BuildSpoke emits, rather than a second opinion about it.</summary>
        internal static bool QualifiesAsJump(ShimejiAction a)
        {
            if (a == null || a.Animations.Count == 0) return false;
            // An embedded Jump declares its launch in VelocityParam on the ACTION, not in a pose, so its
            // poses read Velocity="0,0" and the velocity test alone scores it flat -- admitting it to the
            // floor graph without this would emit a jump animation that never leaves the ground. The arc
            // the converter emits is its own bounded one regardless of the source's number (see the
            // JumpPeakPx note below), so the class is sufficient evidence of intent.
            if (string.Equals(a.Class, "Jump", StringComparison.Ordinal)) return true;
            return LaunchVelY(a) <= JumpMinLaunchY;
        }

        /// <summary>True when an action rises, but too weakly to be a jump: its vertical velocity is dropped
        /// and the animation plays flat along the ground.</summary>
        internal static bool RiseIsFlattened(ShimejiAction a)
        {
            int launch = LaunchVelY(a);
            return launch < 0 && launch > JumpMinLaunchY;
        }

        // ---- the jump arc -------------------------------------------------------------------------------
        //
        // The first version clamped the source's launch velocity to -15 and forced the end to +20, then let
        // the LOCOMOTION budget pick the step count. That was wrong in a way only a measurement shows: with a
        // linear start->end ramp, the height a jump reaches depends on the number of STEPS, not just on the
        // launch velocity. Replaying the engine's own interpolation over the 32 jumps in the shipped corpus
        // gave a bimodal disaster -- 16 of them peaked under 20px (Hornet's Grapple1 at 16px, jump_up_left at
        // 11px: a twitch) and the other 16 at 72px (PullUpShimeji2 and friends, whose 3 frames were repeated
        // to 21 steps by MaxLocoRepeats: a fling). Nothing landed in between, and nobody chose either number.
        //
        // So the invariant is the PEAK HEIGHT, and the launch velocity is solved for it. Target and descent
        // are yellow_sheep's `jump` measured rather than guessed: -15 up, +20 down over its 14 authored frames
        // rises 48px and is airborne 1.2s.
        //
        // Public where the `rejump` migration needs them: it re-arcs the pets already shipped, and two
        // implementations of one policy drift. Same reason HubWeightFromFrequency and RepeatCountForBudget
        // are public.
        public const int JumpPeakPx = 48;
        public const int JumpDescentY = 20;

        // How far a jump may travel SIDEWAYS over the whole arc. The vertical fix exposed this one: Hornet's
        // Grapple4 is a grapple-hook dash at -100px per tick, and once the arc lasted a proper 15 steps it
        // crossed 1500px, so the pet reached a screen EDGE before it reached the ground and the landing set
        // almost never fired (measured: 16 of 18 jumps ended at a side border, 1 landed). yellow_sheep's jump
        // travels 10px per tick over 14 steps, so 150px is the sheep's own span rather than a new number.
        // Per-tick rather than total, because the cap has to be expressed in the units the format carries.
        public const int JumpSpanPx = 150;
        private const int JumpArcSteps = 14;    // the step budget a jump aims for, from the sheep
        private const int JumpTargetMs = 1200;  // ...and its airtime, which sets a FLAT interval
        private const int MaxJumpRepeats = 20;  // enough for a single-frame jump to reach JumpArcSteps
        private const int JumpLaunchMinMag = 4; // search bounds for the solved launch velocity
        private const int JumpLaunchMaxMag = 40;

        // Weakest upward velocity that still means "this action is a jump". Every genuine jump in the corpus
        // launches at -8 (jump_up_left, jumping) or -15 (Launching, PullUpShimeji2); the only things below
        // that line are Hornet's Grapple1 at -5 (a grapple-hook pose) and 1l2yvz73's `fly` at -5 (a flight
        // cycle). Velocity cannot separate a jump from a pull-up, and no naming convention would survive the
        // corpus's five languages, so this filters only what is too weak to be a jump at all.
        public const int JumpMinLaunchY = -8;

        // A jump's LANDING. Until now the only floor-eligible border edge a locomotion spoke carried was
        // `turn` (weight 2, only="none"), so every landing was a facing flip -- a pet that hopped straight up
        // reversed direction on the way down -- followed by the hub's full idle dwell. The hand-authored sheep
        // resolve a landing from a weighted set of MOVEMENT and recovery actions (from yellow_sheep's `jump`:
        // run 25, jump 30, run_jump_flip 25, jump_down 10, run_fail 5, ground_slide_short 5) and never into an
        // idle, which is the whole reason the sheep reads as landing on its feet. Against BorderTurnWeight = 2
        // these make a landing continue into motion 3 times in 4.
        public const int LandRejumpWeight = 3;
        public const int LandRunWeight = 3;

        /// <summary>
        /// Height in px an arc of <paramref name="totalSteps"/> steps rises before it turns over, replaying
        /// FormCompanion's per-step interpolation exactly (<c>y_k = y0 + (yN - y0) * k / (totalSteps - 1)</c>,
        /// applied once per tick). Shared by the solver and the self-test so the assertion and the code under
        /// test cannot drift apart.
        /// </summary>
        public static double ArcRisePx(int launchY, int descentY, int totalSteps)
        {
            if (totalSteps < 1 || launchY >= 0) return 0.0;
            int interp = totalSteps <= 1 ? 1 : totalSteps - 1;
            double height = 0.0, peak = 0.0;
            for (int k = 0; k < totalSteps; k++)
            {
                double y = launchY + (totalSteps > 1 ? (double)(descentY - launchY) * k / interp : 0.0);
                if (height - y < 0) break;   // the descent has brought it back to the ground
                height -= y;                 // engine y is positive DOWNWARD
                if (height > peak) peak = height;
            }
            return peak;
        }

        /// <summary>
        /// The launch velocity that makes an arc of <paramref name="totalSteps"/> steps rise about
        /// <see cref="JumpPeakPx"/>. An integer search rather than the closed form, because the quantity that
        /// has to be right is the SUM the engine actually accumulates, not its continuous approximation, and
        /// the search is over 37 candidates once per animation. Ties go to the gentler launch.
        /// </summary>
        public static int SolveJumpLaunchY(int totalSteps)
        {
            int best = -JumpLaunchMinMag;
            double bestErr = double.MaxValue;
            for (int mag = JumpLaunchMinMag; mag <= JumpLaunchMaxMag; mag++)
            {
                double err = Math.Abs(ArcRisePx(-mag, JumpDescentY, totalSteps) - JumpPeakPx);
                if (err < bestErr - 1e-9) { bestErr = err; best = -mag; }
            }
            return best;
        }

        /// <summary>
        /// Repeat count bringing a jump's declared sequence closest to <see cref="JumpArcSteps"/>. A jump is
        /// NOT budgeted like a walk: the loco budget measures 2.5s of travel, which on a 3-frame pose at 40ms
        /// hit the repeat ceiling and produced the 21-step, 72px fling. Ties go to the smaller repeat, so a
        /// source that already has enough frames is played once rather than looped over its own apex.
        /// </summary>
        public static int JumpRepeatCount(int frameCount, int repeatFrom)
        {
            if (frameCount < 1) return 0;
            int rf = Math.Max(0, Math.Min(frameCount - 1, repeatFrom));
            int span = Math.Max(1, frameCount - rf);
            int best = 0, bestErr = int.MaxValue;
            for (int repeat = 0; repeat <= MaxJumpRepeats; repeat++)
            {
                int err = Math.Abs(frameCount + span * repeat - JumpArcSteps);
                if (err < bestErr) { bestErr = err; best = repeat; }
            }
            return best;
        }

        /// <summary>
        /// Steps the emitted jump will actually declare, which is what the launch velocity must be solved
        /// against. Mirrors <c>AnimationRuntimeLimits.CalculateTotalSteps</c> (frames + (frames - repeatFrom) *
        /// repeat) for the repeat this emitter chooses. <paramref name="repeatFrom"/> is the value the caller
        /// WRITES on the sequence: a jump has no mount, so BuildSpoke and the `rejump` migration pass 0, but
        /// the solver takes it rather than assuming it, because "the emitter always writes repeatfrom=0" was
        /// an invariant stated here while the surface poses were about to stop honouring it, and an arc solved
        /// for a different number of steps than the sequence declares reaches the wrong height, silently.
        /// </summary>
        public static int JumpStepCount(int frameCount, int repeatFrom)
        {
            if (frameCount < 1) return 1;
            int rf = Math.Max(0, Math.Min(frameCount - 1, repeatFrom));
            return frameCount + (frameCount - rf) * JumpRepeatCount(frameCount, rf);
        }

        /// <summary>
        /// A jump's horizontal velocity, bounded so the arc cannot cross more than
        /// <see cref="JumpSpanPx"/> before it lands. Sign and any smaller value are kept, so a vertical hop
        /// stays vertical and a gentle forward jump is untouched.
        /// </summary>
        public static int ClampJumpVelX(int velX, int totalSteps)
        {
            int max = Math.Max(1, JumpSpanPx / Math.Max(1, totalSteps));
            if (velX > max) return max;
            if (velX < -max) return -max;
            return velX;
        }

        /// <summary>
        /// A jump's per-frame interval: FLAT, and set from the airtime budget rather than inherited.
        ///
        /// Flat is the load-bearing part. The interval is interpolated start->end like everything else, and
        /// Hornet's Grapple4 inherited its source's 80ms -> 4000ms ramp: three steps, of which the middle one
        /// held her motionless 12px off the ground for two seconds before the third brought her down. An arc
        /// is the one thing in the format that must not change pace.
        /// </summary>
        public static int JumpInterval(int totalSteps)
        {
            int ms = (int)Math.Round((double)JumpTargetMs / Math.Max(1, totalSteps),
                MidpointRounding.AwayFromZero);
            if (ms < MinInterval) ms = MinInterval;
            if (ms > MaxInterval) ms = MaxInterval;
            return ms;
        }

        // Passes the drag sequence repeats before it would end on its own. At ~100ms a frame that is minutes
        // of holding, which is the point: the animation must never run out while the pet is still held.
        private const int DragRepeatPasses = 240;

        /// <summary>The fewest and most members a Sequence may have to be converted as a set-piece chain.</summary>
        private const int MinSetPieceMembers = 2;
        private const int MaxSetPieceMembers = 8;

        /// <summary>
        /// The STRUCTURAL admission of a set-piece, decided from the config alone: <paramref name="seq"/> is a
        /// Group1 Sequence of 2..8 members, every member resolves to a Group1 posed action that is not itself a
        /// composite and not a wall or ceiling pose, and a member absorbed elsewhere (Look is a facing change,
        /// Offset a nudge, Fall/Dragged/SelfDestruct become the magic animations) is skipped rather than
        /// refusing the run. True with the members that will be STEPS in <paramref name="members"/>; false
        /// when the sequence is not a set-piece at all.
        ///
        /// ONE copy, read by <see cref="SetPieceMemberNames"/> (the compositor's side: which sprites must reach
        /// the sheet) and <see cref="ExpandSetPieces"/> (the emitter's side: which runs become chains). The two
        /// used to carry the seven clauses hand-copied, with the member bounds as literals in one and constants
        /// in the other, and a summary claiming a sharing that did not exist (RA-374). They must make the SAME
        /// choice or the frames the emitter asks for were never drawn, and the failure is a refused chain whose
        /// legs the residue then blames on the skin as "not attempted". The emitter adds the one clause only it
        /// can judge, the sheet-dependent FramesOf check, and its own recovers/played gates.
        /// </summary>
        private static bool TryResolveSetPieceMembers(ShimejiAction seq, Dictionary<string, ShimejiAction> byName,
                                                      out List<ShimejiAction> members)
        {
            members = null;
            if (seq == null || !string.Equals(seq.Type, "Sequence", StringComparison.Ordinal)) return false;
            if (seq.Group != FidelityGroup.Group1 || seq.ReferencedActions == null) return false;
            if (seq.ReferencedActions.Count < MinSetPieceMembers || seq.ReferencedActions.Count > MaxSetPieceMembers) return false;

            var resolved = new List<ShimejiAction>();
            foreach (string name in seq.ReferencedActions)
            {
                ShimejiAction m;
                if (!byName.TryGetValue(name, out m)) return false;
                if (m.Group != FidelityGroup.Group1) return false;
                if (string.Equals(m.Type, "Sequence", StringComparison.Ordinal)
                    || string.Equals(m.Type, "Select", StringComparison.Ordinal)) return false;
                if (IsWallAction(m) || IsCeilingAction(m)) return false;
                if (m.Class != null && !IsFramePlayingEmbeddedClass(m)) continue;
                ShimejiAnimation v = VariantFor(m);
                if (v == null || v.Poses.Count == 0) return false;
                resolved.Add(m);
            }
            if (resolved.Count < MinSetPieceMembers) return false;
            members = resolved;
            return true;
        }

        /// <summary>
        /// Names of the actions that are members of a convertible SET-PIECE, decided from the config alone
        /// through <see cref="TryResolveSetPieceMembers"/>, the same admission <see cref="ExpandSetPieces"/> applies.
        /// Config-only by necessity: the sheet does not exist yet when the compositor needs this answer.
        /// </summary>
        public static HashSet<string> SetPieceMemberNames(ShimejiConfig config)
        {
            var members = new HashSet<string>(StringComparer.Ordinal);
            var byName = new Dictionary<string, ShimejiAction>(StringComparer.Ordinal);
            foreach (ShimejiAction a in config.Actions)
                if (a.Name != null && !byName.ContainsKey(a.Name)) byName[a.Name] = a;

            foreach (ShimejiAction seq in config.Actions)
            {
                List<ShimejiAction> resolved;
                if (!TryResolveSetPieceMembers(seq, byName, out resolved)) continue;
                foreach (ShimejiAction m in resolved) members.Add(m.Name);
            }
            return members;
        }

        /// <summary>
        /// The poses the converter will actually use (floor + wall + ceiling animations, plus the fall/drag
        /// sources and every set-piece member), so the compositor sizes the sheet to exactly those frames and
        /// keeps the cell tight.
        ///
        /// The cell is sized as max(AnchorY), which the FLOOR poses set at 128 in the reference conf. Wall
        /// poses share that anchor, so they were free. Ceiling poses anchor at 48 and are marked AnchorToTop
        /// here, which makes them span (height - 48) = 80px downward from the cell top: inside the 128 the
        /// floor already needs, IN THE REFERENCE CONF, and a ceiling anchor that low does not raise
        /// max(AnchorY), so admitting them does not pad the cell there. That padding is the exact failure the
        /// old exclusion existed to avoid (pet floats, ground detection breaks), so the self-test asserts it
        /// for its fixture rather than leaving it to this comment.
        ///
        /// Nothing holds another skin to the 80-in-128 shape. A ceiling pose that hangs further below its grip
        /// than the cell is tall loses its lowest rows to the tile clip. This comment used to call that
        /// "comfortably inside" for every skin, unenforced (N-audit-1106-399). The compositor now measures the
        /// painted rows it cuts (<see cref="SpriteSheet.ClippedCeilingRows"/>) and the residue names those
        /// frames; the cell is not grown for them (SpriteSheetBuilder.Compose says why).
        /// </summary>
        public static List<ShimejiPose> PosesToComposite(ShimejiConfig config)
        {
            var poses = new List<ShimejiPose>();
            ShimejiAction fall = FirstWithClass(config, "Fall");
            ShimejiAction drag = FirstWithClass(config, "Dragged");
            HashSet<string> setPieceMembers = SetPieceMemberNames(config);
            foreach (ShimejiAction a in config.Actions)
            {
                bool ceiling = IsCeilingAction(a);
                // Gaze belongs here explicitly. Before Group2 floor admission, its cursor condition left it
                // out of IsFloorAction, so its sprite was never drawn into the sheet,
                // FramesOf found no matching key, and the spoke was dropped for having zero frames -- silently,
                // one step before the faceCursor tag that was supposed to be the whole point.
                // Set-piece members belong here for the same reason the gaze does: they are emitted as chain
                // steps, so their sprites must be in the sheet even though IsFloorAction rejects them
                // (they carry BorderType="None"). Capybara's gator ride is the case -- four of its legs were
                // silently reduced to zero frames without this.
                bool setPieceMember = a.Name != null && setPieceMembers.Contains(a.Name);
                if (!(IsFloorAction(a) || IsWallAction(a) || ceiling || IsGazeAction(a) || a == fall || a == drag
                      || setPieceMember)) continue;

                // The DRAG action is the one place every <Animation> block matters, not just the first. Its
                // blocks are not alternatives to choose between -- they are the frames of a SWING, one per
                // horizontal offset band between the pet's body and the cursor. Compositing only Animations[0]
                // is why a dragged pet used to hang frozen in a single extreme pose.
                if (a == drag)
                {
                    // ONE pose per variant, matching what DragSwingFramesOf will actually reference.
                    //
                    // This used to composite every pose of every variant while the referencing side took
                    // only Poses[0] of each -- so poses[1..] were drawn into the sheet and never named by
                    // anything. Measured across the 31 shipped pets: 174 unreferenced tiles, of which 138
                    // are legitimate grid-tail padding and 36 are interior waste in contiguous runs
                    // consistent with exactly this. They count against the 1024-tile cap and the 12 MiB
                    // budget for nothing.
                    //
                    // The referencing side is the one that is RIGHT, and its docstring says why: the swing
                    // is one frame per horizontal offset band, so a variant's extra poses are a
                    // sub-animation whose frames would break the index-to-offset mapping the host relies
                    // on. Drawing what will never be referenced is the defect; taking Poses[0] is not.
                    foreach (ShimejiAnimation swingFrame in a.Animations)
                        if (swingFrame != null && swingFrame.Poses.Count > 0)
                            poses.Add(swingFrame.Poses[0]);
                    continue;
                }

                ShimejiAnimation variant = VariantFor(a);
                if (variant != null)
                    foreach (ShimejiPose p in variant.Poses)
                    {
                        // Marked on the shared pose object on purpose: FramesOf later looks the frame up by
                        // FrameKey, and the flag is part of that key, so the tile the emitter references and
                        // the tile the compositor drew have to agree.
                        if (ceiling) p.AnchorToTop = true;
                        poses.Add(p);
                    }
            }
            return poses;
        }

        /// <summary>
        /// The drag animation's frames as a SWING ARC, one per pose variant, ordered body-far-left to
        /// body-far-right.
        ///
        /// Every other action treats multiple &lt;Animation&gt; blocks as conditional ALTERNATIVES and takes
        /// the first. Drag is the exception: its blocks are the frames of one motion, each gated on a band of
        /// horizontal offset between the pet and the cursor
        /// (<c>#{FootX &lt; cursor.x-120}</c>, <c>-30</c>, <c>-10</c>, centred, <c>+30</c>, ...). Taking only
        /// the first left a dragged pet frozen in the furthest-left pose.
        ///
        /// SOURCE ORDER IS THE SWING ORDER, and that is not a coincidence to be re-derived: Shimeji evaluates
        /// these conditions top to bottom and takes the first match, so an author MUST write them in
        /// ascending offset order for the cascade to work at all. Parsing the thresholds back out would add a
        /// fragile expression parser to re-learn something the file already guarantees.
        ///
        /// One frame per variant: a variant with several poses is a sub-animation of its own, and mixing those
        /// into the arc would break the index-to-offset mapping the host relies on.
        /// </summary>
        private static List<int> DragSwingFramesOf(ShimejiAction a, SpriteSheet sheet)
        {
            var frames = new List<int>();
            if (a == null) return frames;
            foreach (ShimejiAnimation variant in a.Animations)
            {
                if (variant == null || variant.Poses.Count == 0) continue;
                int index;
                string key = string.IsNullOrEmpty(variant.Poses[0].Image) ? ImageLessFrameKey : variant.Poses[0].FrameKey;
                if (sheet.FrameIndexByKey.TryGetValue(key, out index))
                    frames.Add(index);
            }
            // A single-variant drag (most Android bundles) behaves exactly as before: one frame, no swing.
            return frames;
        }

        private static List<int> FramesOf(ShimejiAction a, SpriteSheet sheet)
        {
            var frames = new List<int>();
            ShimejiAnimation variant = VariantFor(a);
            if (variant == null) return frames;
            // One animation only: multiple <Animation> blocks are conditional alternatives, not a sequence.
            // WHICH one is VariantFor's business, and it must be the same choice PosesToComposite made or the
            // frame key looked up here was never drawn into the sheet.
            foreach (ShimejiPose p in variant.Poses)
            {
                int idx;
                if (p != null && sheet.FrameIndexByKey.TryGetValue(string.IsNullOrEmpty(p.Image) ? ImageLessFrameKey : p.FrameKey, out idx))
                    frames.Add(idx);
            }
            return frames;
        }

        /// <summary>
        /// The frames of the EMITTED ceiling animations that the compositor cut off at the bottom of their tile,
        /// each as "image (N rows)", in animation then pose order, one entry per image (N-audit-1106-399). Read
        /// through the same FrameKey lookup FramesOf plays, so a pose collapsed onto another image's identical
        /// tile is named under its own image, and a ceiling region the emitter left out names nothing.
        /// </summary>
        private static List<string> ClippedCeilingFrames(List<Emitted> ceilingSpokes, SpriteSheet sheet)
        {
            var named = new List<string>();
            if (sheet.ClippedCeilingRows.Count == 0) return named;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Emitted e in ceilingSpokes)
                foreach (ShimejiPose p in PosesOf(e))
                {
                    int tile, rows;
                    if (p == null || string.IsNullOrEmpty(p.Image) || !sheet.FrameIndexByKey.TryGetValue(p.FrameKey, out tile)
                        || !sheet.ClippedCeilingRows.TryGetValue(tile, out rows) || !seen.Add(p.Image)) continue;
                    named.Add(p.Image + " (" + rows + (rows == 1 ? " row)" : " rows)"));
                }
            return named;
        }

        // A real FrameKey always has anchor separators, so this cannot collide with authored art. The builder
        // owns the key now that it reserves the tile; one spelling, so the two can never disagree.
        private const string ImageLessFrameKey = SpriteSheet.ImageLessFrameKey;

        /// <summary>
        /// The FALLBACK for a caller's sheet that has no reserved blank tile (Build reserves one for every sheet
        /// built from <see cref="PosesToComposite"/>): append it on a copy, in the first free slot or a new row.
        /// Every refusal below is reachable from a sheet that was itself inside the caps, and the emitter
        /// self-test drives each one: the tile count (a full 1024-tile grid), the height (a full grid already
        /// 4096 rows tall) and the post-encode XML budget (a sheet whose re-encode crosses it). The width and
        /// pixel clauses cannot fire on their own: a new row leaves the width alone, and inside 4096 on both sides
        /// the pixel cap is implied (the compositor self-test asserts that identity). They are kept so this
        /// method states every cap the validator applies rather than only the ones an append can reach.
        /// </summary>
        private static SpriteSheet WithImageLessFrame(SpriteSheet source, out string error)
        {
            error = null;
            int slots = source.TilesX * source.TilesY;
            var used = new HashSet<int>(source.FrameIndexByKey.Values);
            int blank = 0;
            while (blank < slots && used.Contains(blank)) blank++;
            int rows = source.TilesY + (blank == slots ? 1 : 0);
            int width = source.TilesX * source.CellWidth, height = rows * source.CellHeight;
            if ((long)source.TilesX * rows > SpriteSheetBuilder.MaxTiles || width > SpriteSheetBuilder.MaxSheetDimension
                || height > SpriteSheetBuilder.MaxSheetDimension || (long)width * height > DesktopAICompanion.CompanionXmlValidator.MaximumImagePixels)
            {
                error = "An image-less pose needs one blank sprite tile, but the sheet is already at the host's size or tile limit.";
                return null;
            }
            var result = new SpriteSheet { TilesX = source.TilesX, TilesY = rows, CellWidth = source.CellWidth,
                CellHeight = source.CellHeight, Scale = source.Scale, IsAlpha = source.IsAlpha };
            foreach (KeyValuePair<string, int> frame in source.FrameIndexByKey) result.FrameIndexByKey.Add(frame.Key, frame.Value);
            result.FrameIndexByKey.Add(ImageLessFrameKey, blank);
            // The drawn tiles keep their indexes and pixels on the copy, so what Compose measured as cut off still is.
            foreach (KeyValuePair<int, int> clipped in source.ClippedCeilingRows) result.ClippedCeilingRows.Add(clipped.Key, clipped.Value);
            using (var input = new System.IO.MemoryStream(source.PngBytes ?? Convert.FromBase64String(source.Base64Png)))
            using (var original = new Bitmap(input))
            using (var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                    Color clear = source.IsAlpha ? Color.Transparent : Color.Magenta;
                    graphics.Clear(clear);
                    graphics.DrawImageUnscaled(original, 0, 0);
                    using (var brush = new SolidBrush(clear))
                        graphics.FillRectangle(brush, (blank % source.TilesX) * source.CellWidth,
                            (blank / source.TilesX) * source.CellHeight, source.CellWidth, source.CellHeight);
                }
                using (var output = new System.IO.MemoryStream())
                { bitmap.Save(output, System.Drawing.Imaging.ImageFormat.Png); result.PngBytes = output.ToArray(); }
            }
            result.Base64Png = Convert.ToBase64String(result.PngBytes);
            result.ProjectedXmlBytes = result.Base64Png.Length + SpriteSheetBuilder.MarkupAllowanceBytes;
            if (result.ProjectedXmlBytes > SpriteSheetBuilder.XmlBudgetBytes)
            {
                error = "Adding the image-less pose's blank tile would exceed the host's XML byte limit.";
                return null;
            }
            return result;
        }

        /// <summary>
        /// A resting pose: a Shimeji Stay action (Stand, Sit, Sprawl, SitWithLegsUp, GrabWall...) as opposed
        /// to an Animate performance. Type is the right discriminator because it is the source's own
        /// statement of intent: Stay means "hold this", Animate means "play this through".
        /// </summary>
        private static bool IsRestingPose(Emitted e)
        {
            if (e.Source == null) return false;
            if (IsLocomotion(e)) return false;
            return string.Equals(e.Source.Type, "Stay", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Is this animation TRAVEL, as opposed to a performance that happens to move?
        ///
        /// Type first, and that is the fix. Velocity alone cannot tell walking from stumbling: a
        /// trip moves the pet 8px a frame along the ground and so looked exactly like a walk, which
        /// handed it the locomotion edge "65% keep going, 35% re-decide". A pet then tripped 2.9
        /// times in a row on average and five or more times in 18% of runs. Reported from a real
        /// desktop 2026-09-22 as a companion getting stuck tripping, on 24 of the 31 converted
        /// pets that ship.
        ///
        /// The source already answers this and the answer was sitting unread. The stock conf says
        /// `Walk` and `Run` are Type="Move" while `Tripping` is Type="Animate", and the emitter's
        /// own comment beside the repeat logic calls an Animate "a one-shot performance (a trip, a
        /// bounce, a needle throw) which plays exactly once". IsRestingPose three lines below even
        /// states the principle outright: "Type is the right discriminator because it is the
        /// source's own statement of intent." This method simply never applied it.
        ///
        /// SURGICAL BY CONSTRUCTION: adding a condition can only ever REMOVE the locomotion
        /// classification, never grant it, so nothing that loops today starts looping differently.
        /// ClimbWall and ClimbCeiling are Move and keep their loops; GrabWall and GrabCeiling are
        /// Stay and were never locomotion. The velocity test stays as the second half, because a
        /// Move action that never moves is not travel either.
        /// </summary>
        private static bool IsLocomotion(Emitted e)
        {
            if (e.Source == null) return false;
            if (!string.Equals(e.Source.Type, "Move", StringComparison.OrdinalIgnoreCase)) return false;
            foreach (ShimejiPose p in PosesOf(e.Source))
                if (p != null && (p.VelX != 0 || p.VelY != 0)) return true;
            return false;
        }

        // A travelling performance still meets a screen/window side. Give it an answer there without
        // giving Animate/Stay the Move-only repeats and keep-going edge that made trips loop indefinitely.
        private static bool NeedsSideBorder(Emitted e)
        {
            if (IsLocomotion(e)) return true;
            if (e.Source == null || Launches(e)) return false;
            List<ShimejiPose> poses = PosesOf(e);
            // BuildSpoke writes these endpoints. Interior velocity that its one start/end pair cannot retain
            // does not make the emitted performance travel, so it cannot make a wall region reachable either.
            return poses.Count > 0 && (poses[0].VelX != 0 || poses[poses.Count - 1].VelX != 0);
        }

        /// <summary>Does this wall action actually move UP the wall? Used to prefer a climb over a static grab
        /// as the wall entry point.</summary>
        private static bool ClimbsUpward(ShimejiAction a)
        {
            foreach (ShimejiPose p in PosesOf(a))
                if (p != null && p.VelY < 0) return true;
            return false;
        }

        // Relative weights on a locomotion animation's border edge. The turn is only="none" so it is eligible
        // at EVERY border; the climb is only="vertical" so it competes only at a left/right screen edge, where
        // these weights make it win 1 in 3. Everywhere else the pet still just turns around.
        private const int BorderTurnWeight = 2;
        private const int BorderClimbWeight = 1;

        // How long one wall sequence should last before the pet re-decides (climb on / grab / let go).
        // A TIME budget, not a fixed repeat count. The first version used a fixed 3, which is the exact
        // mistake TargetLocoMs exists to prevent: on Hornet's 32-frame climb at 640..160ms that produced a
        // FIFTY-ONE SECOND sequence inching up ~256px, so the pet appeared stuck to the wall.
        //
        // Still used for a STATIC hold (a grab pose), where a time budget is exactly right. A pose that
        // TRAVELS along the surface uses the reach budget below instead.
        private const int TargetWallMs = 5000;
        private const int MaxWallRepeats = 6;

        // ---- crossing a surface in ONE sequence ----
        //
        // Read off yellow_sheep's own wall animations, and the shape is not what it looks like. Its climbs are
        // NOT fast: walk_up rises 2px per step at 150ms, which is 13px/s -- slower per pixel than Hornet's
        // converted climb. What it does differently is REPEAT ~20000 times, so one sequence covers the whole
        // wall and the "keep climbing / let go" roll never happens mid-climb. roll_up (8008 steps) and chasew2
        // (3003) are the same trick.
        //
        // The converted pets budgeted by TIME instead, so Hornet's 32-frame climb ran once, covered 32px, and
        // then rolled a 34% chance of letting go -- every 12.8 seconds. Reaching the top of a 940px screen took
        // 30 consecutive survivals: 1 in 203,000 wall entries, about one visit per FIVE YEARS of running. No
        // converted pet had ever touched the ceiling, which is why the region looked like it worked and did not.
        //
        // So: a constant speed, a flat interval, and enough repeats to cross any realistic screen. The surplus
        // repeats cost nothing, because the pet stops at the border long before the sequence ends. That is
        // exactly why the sheep can afford 20000 of them.
        //
        // 6px per 100ms is 60px/s, the middle of the sheep's own 13-100px/s band (chasew2 53, wall_slide_run
        // 57, king_run_up and roll_up 100).
        private const int SurfacePxPerStep = 6;
        private const int SurfaceIntervalMs = 100;
        /// <summary>Distance one pass must be able to cover: a 4K screen's longer side, with margin, so the
        /// same number serves a vertical climb and a horizontal ceiling walk on any display.</summary>
        private const int SurfaceReachPx = 4000;
        // A one-frame cycle is the worst case: its repeat cap must still permit the promised crossing.
        private const int MaxSurfaceRepeats = (SurfaceReachPx + SurfacePxPerStep - 1) / SurfacePxPerStep;

        /// <summary>
        /// Repeat count so one pass covers <see cref="SurfaceReachPx"/> at <see cref="SurfacePxPerStep"/>, for a
        /// sequence that repeats from frame <paramref name="repeatFrom"/>.
        ///
        /// Solved against the steps the engine will actually take -- frames + (frames - repeatFrom) * repeat,
        /// <c>AnimationRuntimeLimits.CalculateTotalSteps</c> -- and rounded UP, because a pass that falls short
        /// of the reach is a pass that rolls the let-go dice mid-climb. The caller passes the repeatfrom it
        /// WRITES: this used to assume 0, which was true of every sequence the emitter produced and false of
        /// the shape the format's <c>repeatfrom</c> exists for, a mount that plays once ahead of the cycle that
        /// repeats. At repeatFrom 0 the result is what it always was, so no shipped pet moves.
        ///
        /// Public because the `reclimb` migration applies the identical policy to already-emitted pets, and two
        /// implementations of one number would drift.
        /// </summary>
        public static int SurfaceRepeatForReach(int frameCount, int repeatFrom)
        {
            if (frameCount < 1) return 0;
            int rf = Math.Max(0, Math.Min(frameCount - 1, repeatFrom));
            int span = frameCount - rf;   // the frames one repeat replays
            int stepsNeeded = (SurfaceReachPx + SurfacePxPerStep - 1) / SurfacePxPerStep;
            int repeat = frameCount >= stepsNeeded ? 0 : (stepsNeeded - frameCount + span - 1) / span;
            if (repeat < 0) repeat = 0;
            if (repeat > MaxSurfaceRepeats) repeat = MaxSurfaceRepeats;
            return repeat;
        }

        /// <summary>Distance one emitted pass actually covers, replaying the engine's own step count for the
        /// repeatfrom the node carries, for the self-test to assert against the reach rather than against the
        /// repeat count.</summary>
        public static int SurfaceReachOf(int frameCount, int repeat, int repeatFrom)
        {
            if (frameCount < 1) return 0;
            int rf = Math.Max(0, Math.Min(frameCount - 1, repeatFrom));
            return (frameCount + (frameCount - rf) * Math.Max(0, repeat)) * SurfacePxPerStep;
        }

        /// <summary>The distance a crossing surface pass is solved to cover, so a check can ask "did the pass
        /// reach it" against the number the solver used rather than a threshold of its own.</summary>
        public static int SurfaceReachTargetPx { get { return SurfaceReachPx; } }

        /// <summary>
        /// How many leading poses of a travelling surface spoke are its MOUNT: the frames that play once as the
        /// pet takes its grip, ahead of the cycle that repeats. Returned as the <c>repeatfrom</c> the node
        /// should carry; 0 when the whole block is the cycle.
        ///
        /// Two declared facts have to agree before a prefix is claimed, and both come from the source's own
        /// action block rather than from the emitted numbers, which is why no migration rung can do this:
        ///   * the leading poses do not travel along the surface axis (per-pose Velocity 0 on the wall's Y or
        ///     the ceiling's X) while later poses do -- the author's own statement that the pet is still taking
        ///     hold during those frames; and
        ///   * the source declared the block plays ONCE (<see cref="ShimejiAction.PlaysOnce"/>: a classic
        ///     Type="Animate", or a bundle animation whose loop is ONESHOT), so the converter's reach loop is
        ///     imposing a repetition the author never asked for, and the intro must not be part of it.
        /// The second condition is what keeps this off the stock ClimbWall. The Shimeji-EE reference conf and
        /// every export of it open the climb with a still pose in a two-beat hold-step-step-step rhythm that the
        /// reference player loops WHOLE (base conf, Rick, Gakupo, Ralsei, Hornet; Bugcat Capoo and eleven more
        /// Android bundles among the shipped pets, measured 2026-09-30): a leading still pose inside a declared
        /// loop is a pause, not a mount, and the whole block stays the cycle. Repeat from inside that rhythm and
        /// the pet would lose one of its two pauses on every replay of twenty-odd shipped pets.
        ///
        /// What this cannot see, and says so: brq51bkr, the skin that surfaced the defect, authors its 26-frame
        /// climb as ONESHOT with dy=-2 on every frame, the four turn-onto-the-wall frames included, and no other
        /// block of that bundle owns those sprites, so nothing in its data marks where the mount ends. That pet
        /// keeps its hand-set repeatfrom=4, which the `reclimb` migration now preserves instead of flattening.
        /// A synthesised climb (<see cref="Emitted.ForcedVelY"/>) has invented velocity and no mount.
        /// </summary>
        private static int MountPrefixLength(Emitted e, bool horizontalSurface)
        {
            if (e == null || e.Source == null || !e.Source.PlaysOnce || e.ForcedVelY.HasValue) return 0;
            List<ShimejiPose> poses = PosesOf(e);
            int prefix = 0;
            foreach (ShimejiPose p in poses)
            {
                int travel = p == null ? 0 : (horizontalSurface ? p.VelX : p.VelY);
                if (travel != 0) break;
                prefix++;
            }
            // A prefix that is the whole list is a hold, not a mount, and a cycle with no still opening has none.
            return prefix > 0 && prefix < poses.Count ? prefix : 0;
        }

        // At the TOP of a climb: carry on across the ceiling, or let go. Weighted so the ceiling wins roughly
        // 2 in 3, because reaching the top is already the rare outcome of a 1-in-3 wall entry and a ceiling
        // walk is the payoff for it. Both edges live on the wall climb spoke only.
        private const int BorderCeilingWeight = 2;
        private const int BorderTopReleaseWeight = 1;

        // Walking off the SIDE of a window: grip it, or turn round. Against BorderTurnWeight = 2 this makes
        // the grip win 1 in 3, the same odds as entering the wall at a screen edge, and for the same reason:
        // it should be a thing the pet sometimes does, not the thing it always does. A pet that gripped every
        // window edge it met would spend its life on the outside of a browser window.
        private const int BorderWindowGripWeight = 1;
        // Arriving at the top of a window while climbing its side: come over the lip and stand, or let go.
        // Weighted toward standing, because getting there took a 1-in-3 grip and a whole climb, and dropping
        // off at the last moment throws that away.
        private const int BorderWindowTopWeight = 3;
        // Reaching the end of a window's UNDERSIDE while hanging: swing onto the side of the frame, or drop.
        // It competes with a fall edge weighted 100, so this is deliberately generous -- a pet that walked
        // the length of an overhang and then simply fell off every time would look like it had run out of
        // ideas rather than made a decision.
        private const int BorderWindowCornerWeight = 200;

        /// <summary>
        /// One wall animation. Two things make this different from a floor spoke, and both are load-bearing:
        ///
        ///   * NO &lt;gravity&gt; element. Presence of that element is what tells the engine to fall when
        ///     nothing is underneath, so OMITTING it is precisely what keeps the pet clinging to the wall.
        ///     This is how the hand-authored sheep do it (wall_slide has no gravity node).
        ///   * The border edge is only="none" -> fall, so reaching the top, the taskbar or a window edge means
        ///     letting go. Ceiling behaviour will later refine the only="horizontal" case specifically.
        /// </summary>
        private static AnimationNode BuildWallSpoke(Emitted e, Emitted fall, IList<Emitted> wallSpokes, Emitted ceilingEntry, Emitted hub)
        {
            List<ShimejiPose> poses = PosesOf(e);
            // Only the VERTICAL component is kept: horizontal motion on a wall would walk the pet off it, so
            // the source's VelX is read and discarded on purpose rather than never read.
            // ForcedVelY wins: this spoke is a static grab pose being animated upward because the skin lost
            // its real climb (see SynthesiseClimbIfNeeded).
            int vy0 = e.ForcedVelY ?? (poses.Count > 0 ? poses[0].VelY : 0);
            int vyN = e.ForcedVelY ?? (poses.Count > 0 ? poses[poses.Count - 1].VelY : 0);
            int iv0 = poses.Count > 0 ? Interval(poses[0].Duration) : 200;
            int ivN = poses.Count > 0 ? Interval(poses[poses.Count - 1].Duration) : 200;
            int repeat = RepeatCountForBudget(SequencePassMs(poses), TargetWallMs, MaxWallRepeats);

            // A pose that CLIMBS crosses the wall in one sequence; a static grab keeps its time budget, because
            // a hold is meant to end and re-decide. Constant speed rather than the source's ramp for the same
            // reason BuildFall uses one: the sequence self-loops, and a ramp snaps back to the slow start speed
            // on every loop and visibly pulses. Hornet's source ramps 0 -> -2, which also halved its average
            // speed to 1px per step.
            // ANY vertical motion crosses, not just upward: a DESCENDING wall pose is the one a pet uses to
            // climb back down, and leaving it short means descending 56px and then rolling the same let-go
            // dice. Direction is preserved, or every descent would be silently turned into a climb.
            // Over every pose, not the two ends: this used to read the FIRST and LAST pose, and a mount changes
            // what the first one says -- a declared one-shot climb whose intro holds still reads vy0 == 0. The
            // first pose that moves decides direction, which is what the two-end read answered on every shipped
            // shape (the stock climb opens still and ends moving), and the synthesised climb's invented
            // velocity wins as before. The repeatfrom the node WRITES is the same value the reach solver is
            // fed, which is the coupling the mount-prefix fix had to keep honest.
            int firstVy = 0;
            if (e.ForcedVelY.HasValue) firstVy = e.ForcedVelY.Value;
            else foreach (ShimejiPose p in poses) if (p != null && p.VelY != 0) { firstVy = p.VelY; break; }
            bool travels = firstVy != 0;
            int repeatFrom = 0;
            if (travels)
            {
                int direction = firstVy < 0 ? -1 : 1;
                vy0 = vyN = direction * SurfacePxPerStep;
                iv0 = ivN = SurfaceIntervalMs;
                repeatFrom = MountPrefixLength(e, false);
                repeat = SurfaceRepeatForReach(e.Frames.Count, repeatFrom);
            }

            var next = new List<NextNode>();
            foreach (Emitted other in wallSpokes)
                next.Add(Next(other.Id, other == e ? 60 : 20, "none"));   // keep climbing, or switch wall pose
            if (fall != null) next.Add(Next(fall.Id, 25, "none"));        // or let go

            var node = new AnimationNode
            {
                Id = e.Id,
                Name = e.Name,
                Start = Moving(0, vy0, iv0, 1.0),
                End = Moving(0, vyN, ivN, 1.0),
                Sequence = new SequenceNode
                {
                    RepeatFromFrame = repeatFrom,
                    RepeatCount = repeat.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Frame = e.Frames.ToArray(),
                    Next = next.ToArray(),
                },
            };
            // Deliberately no Gravity: that is the cling.
            //
            // Border edges, most specific first. only="horizontal" is the TOP of the screen, and it is
            // attached HERE and nowhere else: that is what makes the ceiling reachable by climbing and
            // unreachable any other way. A floor animation could not use it even if it had the edge, because
            // IsFloorAction rejects upward velocity, so nothing on the floor ever travels up to meet it.
            var border = new List<NextNode>();
            // WillClimb, not ClimbsUpward. ClimbsUpward reads the SOURCE poses; WillClimb also honours
            // e.ForcedVelY, which is where SynthesiseClimbIfNeeded puts the upward velocity it invents for a
            // skin whose wall art is a static grab. Asking the source meant a synthesised climb answered
            // "no", so it got neither the only="horizontal" edge into the ceiling nor the only="window-top"
            // edge onto a window lip. The ceiling spokes were then emitted with nothing pointing at them,
            // Graph.Unreachable came back non-empty, Accepted was false and the CLI exited 1 -- which is the
            // exact failure the synthesis was written to prevent. Invisible on the shipped corpus only
            // because KinitoPET has since gained a real ClimbWall, so nothing reaches the synthesis path.
            bool climbs = WillClimb(e);
            if (ceilingEntry != null && climbs)
                border.Add(Next(ceilingEntry.Id, BorderCeilingWeight, "horizontal"));
            // The top of a WINDOW is a surface the pet can stand on, not a dead end, so a pet climbing the
            // side of one comes over the lip and walks along the title bar. Only a climbing spoke can arrive
            // here: the host checks the window's BOTTOM for downward motion, so a descending pose reaching
            // the top edge is not a state that exists.
            if (hub != null && climbs)
                border.Add(Next(hub.Id, BorderWindowTopWeight, "window-top"));
            if (fall != null)
            {
                // 100 only when letting go is the ONLY thing on offer -- a screen top on a skin with no
                // ceiling art. Where something else is eligible this competes with it instead, which is
                // what keeps the pre-existing 2:1 ceiling-vs-fall split at the screen top exactly as it was.
                border.Add(Next(fall.Id, border.Count > 0 ? BorderTopReleaseWeight : 100, "none"));
            }
            if (border.Count > 0) node.Border = new HitNode { Next = border.ToArray() };
            return node;
        }

        /// <summary>
        /// One ceiling animation. Structurally a wall spoke turned through ninety degrees:
        ///
        ///   * NO &lt;gravity&gt;, which is the cling, exactly as on the wall.
        ///   * Only the HORIZONTAL velocity component is kept. Vertical motion while pinned to the ceiling
        ///     would either fight the engine's PositionY pin or drop the pet, and dropping is what the
        ///     weighted fall edge is for.
        ///   * only="vertical" leaves for the wall at a left/right screen edge, so a pet that crosses the
        ///     whole ceiling climbs back DOWN a wall instead of vanishing. Falls back to the fall animation
        ///     when the skin has no wall region to return to.
        /// </summary>
        private static AnimationNode BuildCeilingSpoke(Emitted e, Emitted fall, Emitted wallExit, IList<Emitted> ceilingSpokes)
        {
            List<ShimejiPose> poses = PosesOf(e);
            int vx0 = poses.Count > 0 ? poses[0].VelX : 0;
            int vxN = poses.Count > 0 ? poses[poses.Count - 1].VelX : 0;
            int iv0 = poses.Count > 0 ? Interval(poses[0].Duration) : 200;
            int ivN = poses.Count > 0 ? Interval(poses[poses.Count - 1].Duration) : 200;
            int repeat = RepeatCountForBudget(SequencePassMs(poses), TargetWallMs, MaxWallRepeats);

            // Same reach budget as the wall, turned through ninety degrees: a ceiling walk that stops every
            // 32px rolls the let-go dice before it can reach a corner, so it never finds the only="vertical"
            // edge that would take it back down a wall. A static hang keeps its time budget.
            // Over every pose, as on the wall: a one-shot hang whose intro holds still has vx0 == 0 and still
            // travels. Direction is the first pose that moves.
            int firstVx = 0;
            foreach (ShimejiPose p in poses) if (p != null && p.VelX != 0) { firstVx = p.VelX; break; }
            bool travels = firstVx != 0;
            int repeatFrom = 0;
            if (travels)
            {
                int direction = firstVx < 0 ? -1 : 1;
                vx0 = vxN = direction * SurfacePxPerStep;
                iv0 = ivN = SurfaceIntervalMs;
                repeatFrom = MountPrefixLength(e, true);
                repeat = SurfaceRepeatForReach(e.Frames.Count, repeatFrom);
            }

            var next = new List<NextNode>();
            foreach (Emitted other in ceilingSpokes)
                next.Add(Next(other.Id, other == e ? 60 : 20, "none"));   // keep going, or switch ceiling pose
            if (fall != null) next.Add(Next(fall.Id, 25, "none"));        // or let go

            var node = new AnimationNode
            {
                Id = e.Id,
                Name = e.Name,
                Start = Moving(vx0, 0, iv0, 1.0),
                End = Moving(vxN, 0, ivN, 1.0),
                Sequence = new SequenceNode
                {
                    RepeatFromFrame = repeatFrom,
                    RepeatCount = repeat.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Frame = e.Frames.ToArray(),
                    Next = next.ToArray(),
                },
            };
            // Deliberately no Gravity: that is the cling.
            var border = new List<NextNode>();
            if (wallExit != null)
            {
                border.Add(Next(wallExit.Id, 100, "vertical"));
                // ...and the corners of a WINDOW's underside, which are the same situation one scale down:
                // walk to the end of the overhang and swing onto the side of the frame. Without these a pet
                // hanging under a window reaches the corner and its only option is only="none", i.e. drop.
                border.Add(Next(wallExit.Id, BorderWindowCornerWeight, "window-left"));
                border.Add(Next(wallExit.Id, BorderWindowCornerWeight, "window-right"));
            }
            if (fall != null) border.Add(Next(fall.Id, 100, "none"));
            if (border.Count > 0) node.Border = new HitNode { Next = border.ToArray() };
            return node;
        }

        private static AnimationNode BuildSpoke(Emitted e, Emitted hub, Emitted fall, Emitted turn, Emitted wallEntry, Emitted wallExit, Emitted ceilingEntry, Emitted landRun)
        {
            // The variant the pet PLAYS (PosesOf -> VariantFor), so a gaze's intervals and dwell come from
            // the same catch-all its frames do.
            List<ShimejiPose> poses = PosesOf(e);
            int vx0 = poses.Count > 0 ? poses[0].VelX : 0;
            int vy0 = poses.Count > 0 ? poses[0].VelY : 0;
            int vxN = poses.Count > 0 ? poses[poses.Count - 1].VelX : 0;
            int vyN = poses.Count > 0 ? poses[poses.Count - 1].VelY : 0;
            int iv0 = poses.Count > 0 ? Interval(poses[0].Duration) : 200;
            int ivN = poses.Count > 0 ? Interval(poses[poses.Count - 1].Duration) : 200;
            bool loco = IsLocomotion(e);
            bool sideTravel = NeedsSideBorder(e);

            // PHASE 1 of a jump, the LAUNCH. Nothing about the arc is inherited: the launch velocity is solved
            // from the step count so the pet always rises about JumpPeakPx, the descent is forced, and the
            // interval is flat. Passing the source's numbers through is what made the shipped jumps range from
            // an 11px twitch to a 72px fling with a two-second mid-air freeze in the middle of one of them.
            bool jump = Launches(e);
            int jumpSteps = 0;
            // What every floor node WRITES as repeatfrom, and what the jump solver is fed. A jump has no mount
            // (its frames are the arc), so this is 0; it is a named value rather than two literals so the two
            // cannot be edited apart, which is the coupling JumpStepCount's summary describes.
            const int floorRepeatFrom = 0;
            if (jump)
            {
                jumpSteps = JumpStepCount(e.Frames.Count, floorRepeatFrom);
                vy0 = SolveJumpLaunchY(jumpSteps);
                vyN = JumpDescentY;
                iv0 = ivN = JumpInterval(jumpSteps);
                vx0 = ClampJumpVelX(vx0, jumpSteps);
                vxN = ClampJumpVelX(vxN, jumpSteps);
            }
            else if (vy0 < 0 || vyN < 0)
            {
                // Rises, but not hard enough to be a jump (Grapple1 at -5, `fly` at -5). The rise is dropped
                // rather than the animation: on the floor an upward velocity with no arc behind it is either a
                // twitch or, before jumps existed at all, a reason to refuse the action outright. Flat keeps
                // the sprites and reports the loss in the residue.
                if (vy0 < 0) vy0 = 0;
                if (vyN < 0) vyN = 0;
            }

            NextNode[] next;
            if (e == hub) next = HubChoices(hub);
            // A SET-PIECE step. Checked before the jump and locomotion cases on purpose: the chain is the
            // only thing making these members safe to emit, so nothing may override it. A weighted exit here
            // would let the pet stop half way through and, for an off-screen leg, strand itself.
            else if (e.ChainNext != null) next = new[] { Next(e.ChainNext.Id, 100, "none") };
            // PHASE 2 of a jump, the DESCENT. A jump hands to `fall` rather than looping on itself or
            // returning to a standing hub, which is the shape yellow_sheep uses (`jump` -> `jump_down2`, a
            // dedicated falling pose that keeps going until something is underneath). It matters only when the
            // arc outlives the drop -- jumping off a window, or a source sequence longer than its own airtime
            // -- but in exactly that case the old edges put a STANDING pose in mid-air.
            else if (jump) next = new[] { Next(fall.Id, 100, "none") };
            else if (loco) next = new[] { Next(e.Id, 65, "none"), Next(hub.Id, 35, "none") }; // keep walking (same heading), or return to the hub to re-decide
            else next = new[] { Next(hub.Id, 100, "none") };

            // Four cases: an arc to a fixed height, a walk to a distance budget, a REST to a dwell, and a
            // one-shot performance (Animate: a trip, a bounce, a needle throw) which plays exactly once.
            int repeatCount;
            if (jump)
            {
                repeatCount = JumpRepeatCount(e.Frames.Count, floorRepeatFrom);
            }
            else if (loco)
            {
                repeatCount = LocoRepeatCount(SequencePassMs(poses));
            }
            else if (IsRestingPose(e))
            {
                // The hub is brief; every other rest is a performance and lingers.
                int target = e == hub ? HubDwellMs : RestDwellMs;
                if (e.Frames.Count == 1)
                {
                    // The single frame's interval IS the dwell, so choose it to hit the target directly.
                    int restInterval;
                    SingleFrameRestTiming(target, out restInterval, out repeatCount);
                    iv0 = restInterval;
                    ivN = restInterval;
                }
                else
                {
                    // A cycle: cap each frame's interval so a "hold for 3s" baked into a source interval cannot
                    // freeze the animation, then repeat the capped pass to reach the target. Nearest rather
                    // than up, so a long performance lands inside the 9-12s band instead of overshooting. The
                    // repeat estimate uses the CAPPED intervals (the ones the engine actually plays).
                    iv0 = Math.Min(iv0, MaxRestIntervalMs);
                    ivN = Math.Min(ivN, MaxRestIntervalMs);
                    int cappedPassMs = e.Frames.Count * ((iv0 + ivN) / 2);
                    repeatCount = RepeatCountForBudget(cappedPassMs, target, MaxRestRepeats);
                }
            }
            else
            {
                repeatCount = 0;
            }

            var node = new AnimationNode
            {
                Id = e.Id,
                Name = e.Name,
                Start = Moving(vx0, vy0, iv0, 1.0),
                End = Moving(vxN, vyN, ivN, 1.0),
                Sequence = new SequenceNode
                {
                    RepeatFromFrame = floorRepeatFrom,
                    RepeatCount = repeatCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Frame = e.Frames.ToArray(),
                    Next = next,
                    // A gaze pose is aimed at the pointer when it starts. Without this the animation still
                    // plays, but facing whichever way the pet happened to be looking, which is the whole
                    // point of "sit and look at the mouse" missed.
                    Action = e.IsGaze ? "faceCursor" : null,
                },
            };
            // Gravity routes to `fall` the moment nothing is underneath -- correct for a walk that steps off
            // an edge, fatal for a jump, which is airborne by design and would be cut off at frame one. Not
                // one of yellow_sheep's 22 upward animations carries a gravity node, for exactly this reason.
            // The arc's forced descent brings the pet down instead, and `fall`'s own border edge lands it.
            //
            // A SET-PIECE STEP gets neither gravity nor border, and that is the only thing that makes the
            // run a guarantee rather than a hope. ChainNext controls the SEQUENCE edge alone, so without
            // this a locomotion step still took turn / wallEntry / window-left|right on border contact and
            // any non-jump step still handed to `fall`, and `fall` returns to the hub -- abandoning the run
            // part-way. Capybara's gator ride carries Walk and Dash, both Type="Move", so the two chains
            // that already shipped in 8162ab9 had exactly this hole. A leg that walks the pet off screen is
            // only safe when its return leg cannot be skipped. The chain's last step hands to the hub, which
            // has its own gravity, so a run that ends mid-air still recovers.
            // `e != fall` cannot currently be false: BuildSpoke is reached only from `spokes` and
            // `chainSteps`, and `fall` is added to neither (only to `all`). Kept anyway, because what it
            // guards is not hypothetical -- routing `fall` through here would hand it gravity pointing at
            // itself -- and the whole cost is one reference comparison.
            bool chained = e.ChainNext != null;
            if (fall != null && e != fall && !jump && !chained)
                node.Gravity = new HitNode { Next = new[] { Next(fall.Id, 100, "none") } };
            // A chained step still needs an ANSWER to a border, just not an escape. Sending it to the next
            // step keeps the run intact and in order while letting a wall end the current leg early, which
            // is what a walk-off-screen leg should do anyway. Giving it nothing was measurably worse than
            // giving it the wrong thing: with the border ignored, a locomoting step drives the pet into the
            // screen edge and keeps pushing for the rest of its frames. Across the 13 desktop pets that
            // multiplied wall ARRIVALS 2-5x while climbs fell (Hornet 13.3 -> 69.6 arrivals, 4.4 -> 2.7
            // climbs), i.e. the pet spent the difference mashed against the edge doing nothing.
            if (chained)
                node.Border = new HitNode { Next = new[] { Next(e.ChainNext.Id, 100, "none") } };
            // Keep jump beside sideTravel. A jump is not always locomotion: IsLocomotion requires
            // Type="Move", and the canonical Shimeji jump is Type="Embedded" Class="...action.Jump" whose
            // launch lives in VelocityParam while its poses read Velocity="0,0". Gating the whole border
            // block on loco therefore emitted every CLASS-BASED jump with no <border> element at all, which
            // is precisely the defect the landing edges below were written to fix. Measured across the
            // shipped pets: 27 jump-shaped animations carried no border node against 49 that did, and the
            // 27 are the embedded ones -- Jumping in every pet, plus PullUpShimeji2, Launching, Lay an Egg2
            // and Hypnosis!2. So every one of those hops ended in `fall` and then the hub's idle dwell, and
            // the residue report told the user it would "either hop again or run off rather than stopping
            // dead". The `rejump` migration (Program.cs) already attaches these edges to any hub-selectable
            // gravity-less riser, so the migration and the emitter disagreed, with the migration right.
            if ((sideTravel || jump) && !chained)
            {
                // Reach an edge -> turn (flip) and head back. At a LEFT/RIGHT screen edge specifically, the
                // pet may instead grab the wall and climb: both entries are eligible there, so the weights
                // decide (climb wins 1 in 3). At any other border only the only="none" turn matches, so
                // behaviour away from the walls is exactly what it was.
                //
                // Side travel's edges. A non-locomotion jump must NOT get the
                // only="none" turn: that edge is eligible at the taskbar too, and a turn there is the exact
                // "every landing was a facing flip into the hub's idle dwell" outcome the taskbar edges
                // below exist to replace -- 30 of 31 landings on Hornet, before they were added.
                var borderNext = new List<NextNode>();
                if (sideTravel) borderNext.Add(Next(turn.Id, BorderTurnWeight, "none"));
                if (sideTravel && wallEntry != null) borderNext.Add(Next(wallEntry.Id, BorderClimbWeight, "vertical"));
                // The SIDE of a window is the same surface as a screen edge as far as the art is concerned,
                // and every converted pet already carries wall poses it could previously only use at the two
                // screen edges. This is the entry: walk off the side of a window you are standing on and
                // grip it instead of turning round.
                //
                // The DESCENDING pose, not the climbing one. Entering on a climb would send the pet straight
                // up into the window's top edge it just left, come over the lip, and put it back where it
                // started -- a loop that costs a tick and shows nothing. Going down is the behaviour worth
                // having, and the wall spokes chain among themselves, so it can still turn and climb back up.
                if (sideTravel && wallExit != null)
                {
                    borderNext.Add(Next(wallExit.Id, BorderWindowGripWeight, "window-left"));
                    borderNext.Add(Next(wallExit.Id, BorderWindowGripWeight, "window-right"));
                }
                // And the UNDERSIDE of a window, reachable only by jumping into it. Attached to jump spokes
                // and nowhere else, which is the same discipline the ceiling region uses at the screen top:
                // a walk cannot travel upward, so it can never meet this border however the edge is written,
                // but stating it here means the graph says so rather than relying on the physics to.
                if (ceilingEntry != null && jump)
                    borderNext.Add(Next(ceilingEntry.Id, 100, "window-bottom"));
                // PHASE 3 of a jump, the LANDING -- on only="taskbar" specifically, because the floor is the
                // surface a jump from the floor arrives back at. A descent that instead meets a window top
                // belongs to `fall`, which is where phase 2 sends it and which already has that edge.
                //
                // Without these the ONLY floor-eligible edge here is the only="none" turn, so every landing
                // was a facing flip into the hub's idle dwell: measured on Hornet, 30 of 31 landings went
                // turn -> Stand and then sat down about a third of the time. Re-jumping is what lets a
                // converted pet chain hops the way the sheep does, and it is unreachable any other way: the
                // taskbar border fires long before the sequence ends (12 steps of 28 on Grapple1), so the
                // locomotion self-edge a jump used to carry could never fire.
                if (jump)
                {
                    borderNext.Add(Next(e.Id, LandRejumpWeight, "taskbar"));
                    if (landRun != null && landRun != e)
                        borderNext.Add(Next(landRun.Id, LandRunWeight, "taskbar"));
                }
                // AND THE THREE SITUATIONS A NON-LOCOMOTION JUMP WAS LEFT WITH NOTHING FOR.
                //
                // The `only="none"` turn above is withheld from a non-loco jump on purpose, for the
                // reason stated there, and that reasoning stands. The consequence was that such a
                // state's ONLY border edges were `taskbar` and `window-bottom`, so at a screen side,
                // the screen top, or a window top nothing was eligible: SetNextGeneralAnimation
                // returned -1, FormCompanion set bLeavingScreen, and the pet walked off the screen
                // and respawned -- re-rolling its monitor under multiscreen, which is a companion
                // teleporting.
                //
                // MEASURED across the 54 shipped companions with the host's own Eligible: 87 such
                // (state, situation) pairs in 14 converted pets, split exactly 29 / 29 / 29 over
                // VERTICAL, HORIZONTAL and WINDOW|WINDOW_TOP. The affected states are the embedded
                // risers -- Jumping in most pets, plus PullUpShimeji2, Launching, Lay an Egg2 and
                // Hypnosis!2 -- which are the same 27 the landing edges above were written for.
                //
                // Named situations rather than `none`, so no taskbar-eligible edge is added and the
                // landing behaviour measured on Hornet is untouched. `fall` rather than `turn`: a
                // turn flips facing and returns to the hub, which is idle behaviour for a pet that
                // is still in the air, while `fall` is this emitter's descend-and-land state and
                // already carries the window-top edge a descent needs.
                if (jump && !loco && fall != null)
                {
                    borderNext.Add(Next(fall.Id, 100, "vertical"));
                    borderNext.Add(Next(fall.Id, 100, "horizontal"));
                    borderNext.Add(Next(fall.Id, 100, "window-top"));
                }
                // A jump with no landRun and no ceiling has only its taskbar re-jump, which is still a
                // border worth having. An empty set is not: emitting <border></border> would say the pet has
                // an opinion about edges and then offer nothing.
                if (borderNext.Count > 0) node.Border = new HitNode { Next = borderNext.ToArray() };
            }
            return node;
        }

        // Flip facing, then return to the hub (which will pick a walk that now heads the other way).
        private static AnimationNode BuildTurn(Emitted turn, Emitted hub)
        {
            return new AnimationNode
            {
                Id = turn.Id,
                Name = turn.Name,
                Start = Moving(0, 0, 120, 1.0),
                End = Moving(0, 0, 120, 1.0),
                Sequence = new SequenceNode
                {
                    RepeatFromFrame = 0,
                    RepeatCount = "0",
                    Frame = turn.Frames.ToArray(),
                    Action = "flip",
                    Next = new[] { Next(hub.Id, 100, "none") },
                },
            };
        }

        // The hub can reach every spoke (so nothing is orphaned), weighted by each spoke's source behaviour
        // frequency: a character that walks and runs a lot in Shimeji does so here too, instead of a flat pick
        // that gave its many idle poses the same odds as its few movement ones (the "shuffles animations but
        // never goes anywhere" report).
        private static NextNode[] HubChoices(Emitted hub)
        {
            var list = new List<NextNode>();
            // handled by caller passing the full spoke list via a closure-free field:
            foreach (Emitted s in HubSpokes)
                list.Add(Next(s.Id, Math.Max(1, s.Weight), "none"));
            if (list.Count == 0) list.Add(Next(hub.Id, 100, "none"));
            return list.ToArray();
        }

        /// <summary>The header author every converted pet carries. The reweight migration matches on this to
        /// be certain it only ever touches converter output, never a hand-authored pet.</summary>
        public const string ConvertedAuthor = "Converted from a Shimeji skin";

        /// <summary>Header version stamped by the CURRENT emitter. See BuildHeader for why it matters.</summary>
        //
        // REBASED TO 1.0 alongside the product's own 1.0.0, and the whole chain moved down with it so the
        // pre-1.0 history became 0.1 through 0.8. Renumbering only the CURRENT stamp is what would have been
        // unsafe: "1.0" was already the oldest format, the one `reweight` gates on, so a fresh conversion
        // stamped 1.0 would have been mistaken for a pre-damping pet, had its frequencies recovered from
        // weights that are already curved and floored, and been curved a second time. Measured on hornet:
        // locomotion 31.9% -> 20.8% and the hub pool 664 -> 375. Moving the entire chain has no such
        // collision, and the migrations are dev-side CLI verbs the app never runs, so nothing on a user's
        // machine depends on these strings.
        //
        // History, in the new numbering:
        // 0.1 flat hub weights -> 0.2 damped+floored weights -> 0.3 adds the ceiling region -> 0.4 gives the
        // jump a solved arc, a descent and a landing -> 0.5 lets a climb CROSS the wall in one sequence, so
        // the ceiling is reachable at all -> 0.6 shortened EVERY rest to ~1.2s (which over-corrected: it also
        // cut the performances you want to watch) -> 0.7 splits the dwell by role: the hub is brief so the pet
        // does not loiter, performances linger 9-12s -> 0.8 drops sprite cells that are byte-identical to
        // another cell, which the sheet builder used to keep because it deduped by image NAME and two source
        // files can hold the same picture -> 1.0 drops the _left/_right suffix from an action name, because a
        // converted pet mirrors its whole sheet on `<action>flip</action>` and every animation therefore
        // plays in both directions, AND budgets the reachability floor (see HubFloorBudgetPercent). Each
        // migration rewrites exactly one version and skips the rest, which is what makes a run idempotent.
        //
        // -> 1.1 stops classifying a performance that happens to travel as locomotion, so a trip no longer
        // carries the "65% do it again" self-edge; what `reloop` produces.
        //
        // This alignment is a point in time, not a property: the format moves on its own while the product
        // moves independently. The number is a migration gate, not a release version.
        //
        // -> 1.2 gives a non-locomotion jump somewhere to go at a screen side, the screen top and a
        // window top. Before it, such a state's only border edges were `taskbar` and `window-bottom`,
        // so meeting any other border left NOTHING eligible: the host returned -1, set
        // bLeavingScreen, and the pet walked off the screen and respawned with its monitor re-rolled
        // under multiscreen. Measured across the 54 shipped companions: 87 such (state, situation)
        // pairs in 14 converted pets. What `reground` produces.
        public const string ConvertedFormatVersion = "1.2";

        /// <summary>
        /// The version emitted while a non-locomotion jump carried border edges for the floor and a
        /// window underside and NOTHING ELSE, so a screen side, the screen top or a window top left it
        /// with no eligible transition at all and the pet left the screen instead of landing.
        ///
        /// Not a hypothetical: measured over all 54 shipped companions with the host's own
        /// TNextAnimation.Eligible, 87 (state, situation) pairs across 14 converted pets, splitting
        /// exactly 29 / 29 / 29 over VERTICAL, HORIZONTAL and WINDOW|WINDOW_TOP. What the `reground`
        /// migration looks for.
        /// </summary>
        public const string ConvertedFormatVersionUngroundedJumps = "1.1";

        /// <summary>The version emitted while <see cref="IsLocomotion"/> judged by velocity alone, so any
        /// performance that moved the pet along the ground -- a trip, a bounce -- was handed the locomotion
        /// self-edge and repeated itself 2.9 times on average; what the `reloop` migration looks for.</summary>
        public const string ConvertedFormatVersionSelfLoopingIdles = "1.0";

        /// <summary>The version emitted before the hub weighting was damped and floored; what the reweight
        /// migration looks for.</summary>
        public const string ConvertedFormatVersionFlatWeights = "0.1";

        /// <summary>What the reweight migration STAMPS, which is its own version rather than whatever the
        /// emitter is currently on. It fixes the hub weights and nothing else, so stamping the latest would
        /// claim the ceiling and the jump arc for a pet that has neither, and every later migration gates on
        /// an exact version and would then skip it.</summary>
        public const string ConvertedFormatVersionDampedWeights = "0.2";

        /// <summary>The version emitted while a jump was the source's own velocities clamped into a bounded
        /// arc, before the arc was solved for a height; what the `rejump` migration looks for.</summary>
        public const string ConvertedFormatVersionLooseJumps = "0.3";

        /// <summary>The version emitted while a wall climb was budgeted by TIME, so it covered ~32px and then
        /// rolled a 34% chance of letting go; what the `reclimb` migration looks for.</summary>
        public const string ConvertedFormatVersionShortClimbs = "0.4";

        /// <summary>The version emitted while a rest held ~9s and single-frame poses held 10s, so a pet stood
        /// idle 79% of the time; what the `restdwell` migration looks for.</summary>
        public const string ConvertedFormatVersionLongRests = "0.5";

        /// <summary>The version emitted while EVERY rest was ~1.2s, cutting the performances short; what the
        /// `restsplit` migration looks for, to restore long performances while keeping the hub brief.</summary>
        public const string ConvertedFormatVersionFlatRests = "0.6";

        /// <summary>The version emitted while the sheet could hold two byte-identical cells, because
        /// <see cref="Shimeji.SpriteSheetBuilder"/> deduped poses by image NAME and a skin can ship the same
        /// picture under several filenames; what the `dedupe` migration looks for.</summary>
        public const string ConvertedFormatVersionDuplicateCells = "0.7";

        /// <summary>The version emitted while an action still carried a `_left` / `_right` suffix taken
        /// verbatim from the source skin, which reads as a restriction the pet does not have; what the
        /// `undirect` migration looks for.</summary>
        public const string ConvertedFormatVersionDirectionalNames = "0.8";

        /// <summary>
        /// THE MIGRATION LADDER, declared once so a migration cannot invent its own rung.
        ///
        /// Each entry is: the format version a pet is AT, the CLI verb that moves it on, and the version that
        /// verb stamps. A full run of the verbs in this order walks a pet from any rung to
        /// <see cref="ConvertedFormatVersion"/>.
        ///
        /// It exists because six of the eight migrations used to stamp the LATEST version instead of their
        /// own next rung, and the damage was invisible: a pet at 0.3 ran `rejump`, which fixed its jumps and
        /// stamped 1.1, and then `reclimb`, `restsplit`, `dedupe` and `undirect` each printed
        /// "skip (already at format 1.1)". The pet ended up claiming to be fully migrated while still
        /// carrying short climbs, wrong rest dwells, duplicate sprite cells and _left/_right action names.
        /// Measured on cartman forced to 0.3, before this table existed. Only `reweight` (0.1 -> 0.2) and
        /// `dedupe` (0.7 -> 0.8) were doing it correctly, and the comment on
        /// <see cref="ConvertedFormatVersionDampedWeights"/> had the whole rule written down all along.
        ///
        /// Two rungs are deliberately not one-to-one:
        ///   0.5 AND 0.6 both go to `restsplit`, which lands them at 0.7. A 0.5 pet has long rests and a 0.6
        ///   pet has uniformly short ones, and restsplit sets an absolute target per ROLE rather than
        ///   adjusting what is there, so it is correct from either. The retired `restdwell` used to own 0.5.
        ///   0.2 has NO onward verb. 0.3 is the version that gained the ceiling region, and a region needs
        ///   sprite frames that only a conversion from the source skin can produce. A pet stranded at 0.2
        ///   must be re-converted, and <see cref="FormatVersionIsStranded"/> is what makes the tool say so
        ///   instead of printing a skip line that reads like "nothing to do".
        /// </summary>
        private static readonly string[][] FormatLadder = new string[][]
        {
            new[] { ConvertedFormatVersionFlatWeights,      "reweight",  ConvertedFormatVersionDampedWeights },
            new[] { ConvertedFormatVersionLooseJumps,       "rejump",    ConvertedFormatVersionShortClimbs },
            new[] { ConvertedFormatVersionShortClimbs,      "reclimb",   ConvertedFormatVersionLongRests },
            new[] { ConvertedFormatVersionLongRests,        "restsplit", ConvertedFormatVersionDuplicateCells },
            new[] { ConvertedFormatVersionFlatRests,        "restsplit", ConvertedFormatVersionDuplicateCells },
            new[] { ConvertedFormatVersionDuplicateCells,   "dedupe",    ConvertedFormatVersionDirectionalNames },
            new[] { ConvertedFormatVersionDirectionalNames, "undirect",  ConvertedFormatVersionSelfLoopingIdles },
            // Targets the NAMED 1.1, not ConvertedFormatVersion. Pointing it at the current version
            // would carry a pet from 1.0 straight past the `reground` rung below, which is exactly the
            // skip-everything-after-me defect this file's ladder walk was written to catch.
            new[] { ConvertedFormatVersionSelfLoopingIdles, "reloop",    ConvertedFormatVersionUngroundedJumps },
            new[] { ConvertedFormatVersionUngroundedJumps,  "reground",  ConvertedFormatVersion },
        };

        /// <summary>
        /// The version a migration must stamp when it accepts a pet at <paramref name="current"/>.
        ///
        /// A migration calls this rather than naming a constant, so the rung it advances to is the one the
        /// ladder declares and the two can never disagree. Returns <see cref="ConvertedFormatVersion"/> for a
        /// pet already at the current version, which is what lets `reloop` re-run idempotently on one.
        /// </summary>
        public static string NextFormatVersionAfter(string current)
        {
            if (string.Equals(current, ConvertedFormatVersion, StringComparison.Ordinal))
                return ConvertedFormatVersion;
            foreach (string[] rung in FormatLadder)
                if (string.Equals(rung[0], current, StringComparison.Ordinal)) return rung[2];
            return current;   // no rung: the caller should not have accepted this pet
        }

        /// <summary>The CLI verb that moves a pet off <paramref name="current"/>, or null when none can.</summary>
        public static string MigrationVerbFor(string current)
        {
            foreach (string[] rung in FormatLadder)
                if (string.Equals(rung[0], current, StringComparison.Ordinal)) return rung[1];
            return null;
        }

        /// <summary>
        /// True when a pet is at a converted format that no migration can move on, and is not already
        /// current. Today that is only 0.2: see the ladder's own note for why a migration cannot add a
        /// ceiling region. A caller that finds this should tell the user to RE-CONVERT rather than print a
        /// skip line, because "skip (already at format 0.2)" reads as "nothing to do" and means the opposite.
        /// </summary>
        public static bool FormatVersionIsStranded(string current)
        {
            if (string.IsNullOrEmpty(current)) return false;
            if (string.Equals(current, ConvertedFormatVersion, StringComparison.Ordinal)) return false;
            return MigrationVerbFor(current) == null;
        }

        /// <summary>
        /// The ladder itself, as {from, verb, next} triples in chronological order. Exposed so the self-test
        /// can assert the SHAPE of the table and not merely that walking it terminates: a rung that stamps
        /// the current version directly also terminates, and that is precisely the defect the table replaced.
        /// </summary>
        public static List<string[]> FormatLadderRungs()
        {
            var copy = new List<string[]>(FormatLadder.Length);
            foreach (string[] rung in FormatLadder) copy.Add(new[] { rung[0], rung[1], rung[2] });
            return copy;
        }

        /// <summary>Every format version this converter has ever stamped, oldest first, ending with the
        /// current one. The self-test walks it to prove each rung reaches <see cref="ConvertedFormatVersion"/>.</summary>
        public static List<string> KnownFormatVersions()
        {
            var seen = new List<string>();
            foreach (string[] rung in FormatLadder)
            {
                if (!seen.Contains(rung[0])) seen.Add(rung[0]);
                if (!seen.Contains(rung[2])) seen.Add(rung[2]);
            }
            if (!seen.Contains(ConvertedFormatVersion)) seen.Add(ConvertedFormatVersion);
            return seen;
        }

        /// <summary>Per-step travel a crossing surface pose is given. Public for the migration.</summary>
        public static int SurfaceStepPx { get { return SurfacePxPerStep; } }

        /// <summary>Flat interval a crossing surface pose is given. Public for the migration.</summary>
        public static int SurfaceStepIntervalMs { get { return SurfaceIntervalMs; } }

        public const int HubBaseWeight = 4;
        private const int MaxResolveDepth = 8;   // guard the reference walk against deep or cyclic composites

        /// <summary>Smallest share of the hub's pool any single spoke may have, as a percentage.</summary>
        public const double HubMinimumSharePercent = 1.5;

        /// <summary>
        /// Total share of the hub's pool the reachability floor is allowed to consume, across ALL spokes.
        ///
        /// This exists because a flat per-spoke floor silently eats the whole pool on a richly animated
        /// skin: the cost is spokeCount * HubMinimumSharePercent, so 1.5% each is 30% at 20 spokes and
        /// 94.5% at 63. Past roughly 40 spokes there is nothing left for the frequency curve to say
        /// anything with, and ApplyMinimumShare converges to a near-uniform split -- which is exactly what
        /// HubWeightFromFrequency's square root was chosen to AVOID. Two passes with opposite goals, and
        /// the floor won.
        ///
        /// MEASURED, not theorised. Of 30 converted companions, six had the ordering erased: uzi at 63
        /// spokes was down to 11.1% locomotion weight against 30-37% for the small skins, and its wall and
        /// ceiling animations -- which it ships art for -- played about half as often as its peers'.
        ///
        /// 35% puts the crossover at 35/1.5 = 23 spokes, so every skin at or below that is byte-identical
        /// and needs no republish. Above it the floor shrinks rather than the ordering dying.
        ///
        /// NO FORMAT-VERSION BUMP FOR THIS ONE, deliberately, against the convention above. Those versions
        /// mark emitter behaviour that a MIGRATION later had to repair, and gate that migration. This defect
        /// cannot be migrated: a floored weight has already lost the frequency it came from, so the only
        /// repair is re-conversion from the source skin. The seven affected companions were re-converted, and
        /// a new number would then mean "emitted while the floor was flat" while sitting on 24 files whose
        /// output the fix does not change and for which no migration will ever exist.
        /// </summary>
        public const double HubFloorBudgetPercent = 35.0;

        /// <summary>
        /// The floor actually applied to a pool of <paramref name="spokeCount"/> spokes: the requested
        /// per-spoke share, or the budget split evenly, whichever is smaller. Never returns zero for a
        /// positive request, because a spoke on a zero floor is one the pet can never reach -- reachability
        /// is the reason the floor exists at all, and only its SIZE is negotiable.
        /// </summary>
        public static double EffectiveMinimumSharePercent(int spokeCount, double requestedPercent)
        {
            if (requestedPercent <= 0 || spokeCount <= 0) return requestedPercent;
            return Math.Min(requestedPercent, HubFloorBudgetPercent / spokeCount);
        }

        /// <summary>Damping applied to a source frequency before it becomes a weight.</summary>
        private const double HubFrequencyScale = 3.0;

        /// <summary>
        /// Turn an accumulated source behaviour frequency into a hub selection weight.
        ///
        /// The square root is the point. BuildSpokeWeights SUMS a frequency every time a behaviour references
        /// an action, so locomotion (referenced by many composites) accumulated to ~1100 while a one-off pose
        /// stayed at the baseline of 4 -- a 326x spread nobody chose, which fell out of the summing. Taking the
        /// root keeps the ORDERING (a character that walks a lot still walks a lot) while collapsing the range
        /// to roughly 10-25x, and the minimum-share pass then bounds the tail.
        ///
        /// A LINEAR CURVE WAS TRIED AND IS WORSE. Do not "fix" the concavity again without re-reading this.
        /// The argument for linear is seductive: sqrt is concave, so splitting a fixed frequency mass across
        /// more spokes yields more total weight, and a skin's idle poses outnumber its locomotion. Measured
        /// against ground truth, though, linear overshoots badly and sqrt is close:
        ///
        ///     skin        spokes   SOURCE   sqrt (shipped)   linear
        ///     uzi             63    21.4%            11.1%    36.2%
        ///     serial-des-J    59    24.1%            12.1%    34.2%
        ///     cyn             43    22.0%            21.4%    37.5%
        ///     kinitopet       37    22.4%            24.5%    40.9%
        ///     ralsei          37    28.6%            30.2%    42.3%
        ///     capybara        43    28.8%            18.6%    39.2%
        ///
        /// GROUND TRUTH here means share of animation PLAYS: a behaviour worth N resolving to Walk and Sit
        /// produces N walks and N sits, so both leaves take the full N. Two earlier attempts at this metric
        /// were wrong and each flattered a different answer -- counting behaviours by NAME credits
        /// "WalkRightAndSit" wholly to walking, and reading whichever conf a bundle happened to ship first
        /// silently read the shared BASE conf, which is why six unrelated companions all measured an
        /// identical 22.5%. The summing this curve damps is therefore CORRECT, and the residual error
        /// belonged to the reachability floor: see HubFloorBudgetPercent. Budgeting that floor moved uzi from
        /// 11.1% to 21.5% against a true 21.4%, with this curve left alone.
        ///
        /// Public because the reweight migration must apply the identical curve to already-emitted pets; two
        /// implementations of this would drift, exactly as two copies of the walk-time budget would.
        /// </summary>
        public static int HubWeightFromFrequency(int frequency)
        {
            if (frequency <= 0) return HubBaseWeight;
            return HubBaseWeight + (int)Math.Round(HubFrequencyScale * Math.Sqrt(frequency),
                MidpointRounding.AwayFromZero);
        }

        /// <summary>
        /// Raise the smallest weights until none holds less than <see cref="HubMinimumSharePercent"/> of the
        /// pool, so every animation actually plays. Converges because lifting a floored entry raises its own
        /// share faster than it inflates the total; the iteration cap is belt-and-braces.
        ///
        /// <paramref name="excludeIndex"/> is the hub's own re-selection edge and is deliberately left at the
        /// baseline: the hub is also every spoke's RETURN target, so weighting it up makes the pet loiter on
        /// the hub between actions instead of getting on with the next one.
        /// </summary>
        public static void ApplyMinimumShare(IList<int> weights, int excludeIndex, double minimumPercent)
        {
            if (weights == null || weights.Count == 0 || minimumPercent <= 0) return;
            // Budget the floor here rather than at the call sites: both the emitter and the reweight
            // migration call this, and the codebase's own rule is that two copies of one policy drift.
            double floorPercent = EffectiveMinimumSharePercent(weights.Count, minimumPercent);
            for (int pass = 0; pass < 64; pass++)
            {
                long total = 0;
                for (int i = 0; i < weights.Count; i++) total += weights[i];
                if (total <= 0) return;

                int need = (int)Math.Ceiling(total * floorPercent / 100.0);
                bool changed = false;
                for (int i = 0; i < weights.Count; i++)
                {
                    if (i == excludeIndex) continue;
                    if (weights[i] < need) { weights[i] = need; changed = true; }
                }
                if (!changed) return;
            }
        }

        private static void ApplyHubMinimumShare(List<Emitted> spokes, Emitted hub)
        {
            if (spokes == null || spokes.Count == 0) return;
            var weights = new List<int>(spokes.Count);
            int hubIndex = -1;
            for (int i = 0; i < spokes.Count; i++)
            {
                weights.Add(spokes[i].Weight);
                if (spokes[i] == hub) hubIndex = i;
            }
            ApplyMinimumShare(weights, hubIndex, HubMinimumSharePercent);
            for (int i = 0; i < spokes.Count; i++) spokes[i].Weight = weights[i];
        }

        // The hub picks its next action weighted by the source's behaviour frequency (Action= selects the
        // action when present, otherwise Name), plus a small baseline so every spoke
        // stays reachable -- the acceptance check requires it -- even one the source only ever reaches as a
        // transition (Frequency 0 at root). The hub's OWN re-selection stays at the baseline: it is also every
        // spoke's return target, and folding the stand behaviour's often-high frequency back in here would just
        // make the pet loiter on the hub between actions rather than getting on with the next one.
        private static int HubWeightFor(Emitted e, Emitted hub, Dictionary<string, int> spokeWeights)
        {
            if (e == hub) return HubBaseWeight;
            int freq = 0;
            string key = e.WeightKey ?? (e.Source != null ? e.Source.Name : null);
            if (spokeWeights != null && key != null)
                spokeWeights.TryGetValue(key, out freq);
            int w = HubWeightFromFrequency(freq);
            // Length-correct a set-piece entry. See Emitted.ChainLength. Floored at 1 so a long run is
            // always still selectable; ApplyHubMinimumShare then lifts it to the guaranteed share, which is
            // the right outcome -- a scripted run should be occasional, not absent.
            if (e.ChainLength > 1) w = Math.Max(1, w / e.ChainLength);
            return w;
        }

        // Turn root behaviour frequencies into per-spoke selection weights. A <Behavior Name="X" Frequency="N">
        // runs Action= when present and action X otherwise, usually a Sequence/Select composite whose sprites live on the low-level
        // posed actions it references; walk those references down to the actual floor spokes and credit each
        // with N. A behaviour that already names a posed floor action credits it directly. Frequencies
        // accumulate, so an action many behaviours play (Walk is reached by walk-and-sit, walk-and-jump, ...)
        // ends up correctly dominant -- which is what makes the pet actually move.
        private static Dictionary<string, int> BuildSpokeWeights(ShimejiConfig config)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            if (config == null || config.BehaviorFrequency.Count == 0) return result;

            var byName = new Dictionary<string, ShimejiAction>(StringComparer.Ordinal);
            foreach (ShimejiAction a in config.Actions)
                if (a != null && a.Name != null && !byName.ContainsKey(a.Name)) byName[a.Name] = a;

            foreach (KeyValuePair<string, int> kv in BehaviourActionFrequencies(config))
            {
                var spokes = new HashSet<string>(StringComparer.Ordinal);
                ResolveSpokes(kv.Key, byName, spokes, new HashSet<string>(StringComparer.Ordinal), 0);
                foreach (string spoke in spokes)
                {
                    int current;
                    result.TryGetValue(spoke, out current);
                    result[spoke] = current + kv.Value;
                }
            }

            // A merged direction pair carries BOTH behaviours' frequencies. CollapseDirectionPairs keeps one
            // animation for walk_left and walk_right, and the file's own ground truth (HubWeightFromFrequency:
            // share of animation PLAYS, each leaf credited fully) says the survivor should then be selected as
            // often as the two together were. The loser's frequency was computed here under its own name and
            // read by nothing, so a fan skin declaring WalkLeft 50 and WalkRight 50 walked at
            // HubWeightFromFrequency(50) rather than (100) (RA-375). CollapsedInto is complete by the time this
            // runs: every collapse pass precedes the weights.
            foreach (KeyValuePair<string, Emitted> pair in CollapsedInto)
            {
                int lost;
                if (!result.TryGetValue(pair.Key, out lost) || lost == 0) continue;
                if (pair.Value == null || pair.Value.Source == null || pair.Value.Source.Name == null) continue;
                string survivor = pair.Value.Source.Name;
                if (string.Equals(survivor, pair.Key, StringComparison.Ordinal)) continue;
                int current;
                result.TryGetValue(survivor, out current);
                result[survivor] = current + lost;
            }
            return result;
        }

        // Action= may name another action, including a set-piece. Read the canonical names used by the
        // tolerant legacy parser, not source-schema Kind: British, mixed and prefixed confs can have Unknown
        // kinds while their canonical names still identify the same behaviour and transition exclusions.
        // Configs without a usable behaviours projection keep the legacy name-frequency fallback.
        private static Dictionary<string, int> BehaviourActionFrequencies(ShimejiConfig config)
        {
            if (config.Source == null || config.Source.Behaviors == null)
                return config.BehaviorFrequency;
            var frequencies = new Dictionary<string, int>(StringComparer.Ordinal);
            CollectBehaviourActionFrequencies(config.Source.Behaviors.Root, frequencies);
            return frequencies.Count == 0 ? config.BehaviorFrequency : frequencies;
        }

        private static void CollectBehaviourActionFrequencies(ShimejiSourceElement node, Dictionary<string, int> frequencies)
        {
            foreach (ShimejiSourceElement child in node.Children)
            {
                if (child.Name == "Condition" || child.Name == "BehaviorList")
                    CollectBehaviourActionFrequencies(child, frequencies);
                else if (child.Name == "Behavior")
                {
                    ShimejiSourceAttribute name = child.Attributes.FirstOrDefault(a => a.Name == "Name"),
                        action = child.Attributes.FirstOrDefault(a => a.Name == "Action"),
                        frequency = child.Attributes.FirstOrDefault(a => a.Name == "Frequency");
                    int value, previous;
                    if (name == null || frequency == null || !ShimejiParser.ParseInt(frequency.RawValue, out value) || value <= 0) continue;
                    string target = action == null ? name.RawValue : action.RawValue;
                    frequencies.TryGetValue(target, out previous);
                    frequencies[target] = previous + value;
                }
            }
        }

        // Resolve an action name to the set of floor spokes it (transitively) plays. A directly-posed floor
        // action IS a spoke; a composite recurses into the actions it references. Bounded depth + a visited set
        // guard malformed self-referential configs.
        private static void ResolveSpokes(string name, Dictionary<string, ShimejiAction> byName,
            HashSet<string> outSpokes, HashSet<string> visited, int depth)
        {
            if (name == null || depth > MaxResolveDepth || !visited.Add(name)) return;
            ShimejiAction a;
            if (!byName.TryGetValue(name, out a)) return;
            // A CHAINED sequence is a spoke in its own right and stops the walk. Descending into it as well
            // would spend the behaviour's frequency twice -- once on the chain entry that now represents the
            // run, and again on each member the walk reaches -- so the pet would play those members far more
            // often than the artist asked, at the expense of every spoke not in a set-piece. Stopping here is
            // what makes reproducing ORDER weight-neutral: the same frequency, spent on one entry.
            if (ExpandedSetPieces.Contains(name)) { outSpokes.Add(name); return; }
            // A GAZE is a leaf too. EmitCore admits it as a spoke beside the floor actions, but the classifier
            // grades every cursor-conditioned action Group2 and IsFloorAction used to demand Group1, so the walk ended
            // here crediting nothing and a gaze sat at the base weight however often the artist played it
            // (RA-375). It has no ReferencedActions to recurse into, so this is the only place its frequency
            // could land.
            if (IsFloorAction(a) || IsGazeAction(a)) { outSpokes.Add(name); return; }
            foreach (string reference in a.ReferencedActions)
                ResolveSpokes(reference, byName, outSpokes, visited, depth + 1);
        }

        // Set just before building the hub node so HubChoices can see every spoke without threading it
        // through every helper. Single-threaded emit, so a static is safe and keeps the signatures clean.
        private static List<Emitted> HubSpokes = new List<Emitted>();

        /// <summary>Names of the Sequence composites that were converted as chains, so the residue can say
        /// a set-piece was reproduced instead of counting it among the ones that were not.</summary>
        private static HashSet<string> ExpandedSetPieces = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// Names of the Sequence composites a root behaviour actually plays, reached through any depth of
        /// Select/Sequence nesting.
        ///
        /// This is the gate that decides which set-pieces are worth reproducing in order. Structure alone is
        /// far too generous: 555 composites in the corpus have 2..8 posed members, and chaining all of them
        /// would give every pet dozens of extra hub options, diluting the artist's own weighting into noise.
        /// A &lt;Behavior Frequency="N"&gt; naming the run is the artist SAYING the pet should perform it, and
        /// it is the same signal BuildSpokeWeights already trusts for every other weight in the file.
        /// </summary>
        private static HashSet<string> BehaviourReferencedSequences(ShimejiConfig config)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            if (config == null || config.BehaviorFrequency.Count == 0) return found;

            var byName = new Dictionary<string, ShimejiAction>(StringComparer.Ordinal);
            foreach (ShimejiAction a in config.Actions)
                if (a != null && a.Name != null && !byName.ContainsKey(a.Name)) byName[a.Name] = a;

            foreach (KeyValuePair<string, int> kv in BehaviourActionFrequencies(config))
            {
                if (kv.Value <= 0) continue;   // frequency 0 means the artist disabled it
                CollectSequences(kv.Key, byName, found, new HashSet<string>(StringComparer.Ordinal), 0);
            }
            return found;
        }

        private static void CollectSequences(string name, Dictionary<string, ShimejiAction> byName,
            HashSet<string> outSeqs, HashSet<string> visited, int depth)
        {
            if (name == null || depth > MaxResolveDepth || !visited.Add(name)) return;
            ShimejiAction a;
            if (!byName.TryGetValue(name, out a)) return;
            if (string.Equals(a.Type, "Sequence", StringComparison.Ordinal)) outSeqs.Add(name);
            foreach (string reference in a.ReferencedActions)
                CollectSequences(reference, byName, outSeqs, visited, depth + 1);
        }

        /// <summary>
        /// Convert a Shimeji Sequence composite into a deterministic CHAIN of animations.
        ///
        /// A set-piece is a scripted run of other actions. Capybara's gator ride is Walk, Look, OffScreen,
        /// BackOnScreen, GatorRideAction, OffScreen2, BackOnScreen2, Dash, reachable as two behaviours at
        /// Frequency 60. Its members are only safe to emit when the ORDER is guaranteed: a leg that walks
        /// the pet off screen needs the return leg as its sole successor, or the pet leaves the visible area
        /// with nothing able to bring it back. That is why those five were withheld rather than emitted.
        ///
        /// Concatenating the members into one animation is the obvious approach and the format forbids it.
        /// animations.xsd gives an animation exactly one &lt;start&gt; and one &lt;end&gt; step, interpolated
        /// across all of its frames, so a run that reverses direction cannot be expressed at all: the pet
        /// would drift one way throughout. A chain can express it, because each member keeps its own
        /// start/end pair and &lt;next&gt; at probability 100 carries the order.
        ///
        /// Only the FIRST member joins the hub. The rest are reachable solely through the chain, so they
        /// can never be selected in isolation, and the last hands back to the hub.
        ///
        /// Two gates, not one. A chain is built when it RECOVERS a member that is otherwise withheld, or when
        /// a root behaviour with Frequency &gt; 0 actually PLAYS the sequence. Structure alone is not a gate:
        /// 555 composites in the corpus have 2..8 posed members and chaining all of them would bury each
        /// pet's own weighting under dozens of duplicate hub options. Frames are indices into the shared
        /// sheet, so a chain costs animation nodes, not sprite bytes. The structural admission itself is
        /// <see cref="TryResolveSetPieceMembers"/>, shared with the compositor's <see cref="SetPieceMemberNames"/>.
        /// </summary>
        private static List<Emitted> ExpandSetPieces(ShimejiConfig config, SpriteSheet sheet,
                                                     List<Emitted> spokes, List<Emitted> all, Emitted hub)
        {
            var extra = new List<Emitted>();
            ExpandedSetPieces = new HashSet<string>(StringComparer.Ordinal);

            var byName = new Dictionary<string, ShimejiAction>(StringComparer.Ordinal);
            foreach (ShimejiAction a in config.Actions)
                if (a.Name != null && !byName.ContainsKey(a.Name)) byName[a.Name] = a;

            var alreadyEmitted = new HashSet<string>(StringComparer.Ordinal);
            foreach (Emitted e in spokes)
                if (e.Source != null && e.Source.Name != null) alreadyEmitted.Add(e.Source.Name);
            // A member merged away by CollapseDirectionPairs is CONVERTED -- its frames play under the
            // surviving sibling's name -- so it is not withheld, and a sequence naming it recovers nothing.
            // `spokes` is the post-collapse list, so without this the mirrored `walk_right` of a fan skin
            // was absent from the set, every unplayed sequence naming it passed the RECOVERS gate, its chain
            // took a floor share of the hub the design says structure alone must not take, and the residue
            // counted the member as emitted instead of merged (F431). All three collapse passes have run
            // by the time this method is called, so the set is complete here.
            alreadyEmitted.UnionWith(CollapsedInto.Keys);

            HashSet<string> played = BehaviourReferencedSequences(config);

            foreach (ShimejiAction seq in config.Actions)
            {
                // The structural admission is the compositor's too (TryResolveSetPieceMembers), so the members
                // resolved here are exactly the ones whose sprites SetPieceMemberNames sent to the sheet.
                List<ShimejiAction> members;
                if (!TryResolveSetPieceMembers(seq, byName, out members)) continue;

                // Resolve EVERY member or refuse the whole sequence. A partial chain is worse than none:
                // dropping a middle leg is precisely how a member ends up stranded off screen.
                bool ok = true, recovers = false;
                foreach (ShimejiAction m in members)
                {
                    // A member with no frames in the SHEET refuses the whole run, and must not be skipped.
                    // Skipping it produced exactly the hazard this design exists to prevent: the gator ride
                    // emitted as Walk -> OffScreen2 -> Dash, a leg that walks the pet off screen with its
                    // return leg missing. If this fires, the compositor and the emitter have disagreed about
                    // what to draw, which is a bug rather than a property of the skin -- and with one shared
                    // admission the only way left for them to disagree is a caller that composited a
                    // different config from the one it emits.
                    if (FramesOf(m, sheet).Count == 0) { ok = false; break; }
                    if (!alreadyEmitted.Contains(m.Name)) recovers = true;
                }
                // Two ways in, and they answer different questions. RECOVERS is about fidelity of content:
                // a member that is otherwise withheld reaches the pet only through a chain. PLAYED is about
                // fidelity of ORDER: the artist declared a behaviour that performs this run, so the pet
                // should perform it as a run rather than as loose parts the hub shuffles. Either is reason
                // enough; neither implies the other.
                if (!ok || !(recovers || played.Contains(seq.Name))) continue;

                string baseName = SanitizeName(seq.Name);
                var steps = new List<Emitted>();
                for (int i = 0; i < members.Count; i++)
                {
                    // A member CollapseDirectionPairs merged away plays under its SURVIVOR: the survivor is
                    // the leftward variant, whose velocity matches the unmirrored, left-facing art, and the
                    // loser's poses carry the mirror of it. Building the step from the loser's own poses ran
                    // a rightward leg over left-facing frames, a moonwalk inside the run (N-tools-01). Same
                    // frames by the collapse rule, so only the poses move; the step keeps the member's
                    // declared name, which is what the sequence and the residue name.
                    ShimejiAction source = SurvivorOf(members[i]);
                    steps.Add(new Emitted
                    {
                        Name = baseName + "_" + (i + 1) + "_" + SanitizeName(members[i].Name),
                        Source = source,
                        Frames = FramesOf(source, sheet),
                    });
                }
                for (int i = 0; i < steps.Count - 1; i++) steps[i].ChainNext = steps[i + 1];
                steps[steps.Count - 1].ChainNext = hub;
                // The entry carries the SEQUENCE's weight, not its first member's. ResolveSpokes stops at a
                // chained sequence, so the behaviour frequency arrives here exactly once.
                steps[0].WeightKey = seq.Name;
                steps[0].ChainLength = steps.Count;

                ExpandedSetPieces.Add(seq.Name);
                spokes.Add(steps[0]);          // the set-piece's only entry point
                all.Add(steps[0]);
                for (int i = 1; i < steps.Count; i++) { all.Add(steps[i]); extra.Add(steps[i]); }
            }
            return extra;
        }

        private static AnimationNode BuildFall(Emitted fall, Emitted hub)
        {
            return new AnimationNode
            {
                Id = fall.Id,
                Name = "fall",
                // Constant terminal velocity, not an accelerating start->end ramp: the sequence self-loops
                // (below), and a ramp would snap back to the slow start speed on every loop and visibly pulse.
                Start = Moving(0, 10, 40, 1.0),
                End = Moving(0, 10, 40, 1.0),
                Sequence = new SequenceNode
                {
                    RepeatFromFrame = 0,
                    RepeatCount = "20",
                    Frame = fall.Frames.ToArray(),
                    // Keep falling: when the repeats run out mid-air, restart THIS animation (a seamless 1-tick
                    // restart), never hand back to a standing hub. A hub carries gravity->fall, so that round
                    // trip is the ~2s "thinks it hit the floor then keeps falling" stutter. This is esheep64's
                    // canonical self-looping fall.
                    Next = new[] { Next(fall.Id, 100, "none") },
                },
                // The one exit: the instant the pet reaches the floor / a border, land at the hub.
                Border = new HitNode { Next = new[] { Next(hub.Id, 100, "none") } },
            };
        }

        private static AnimationNode BuildDrag(Emitted drag, Emitted fall)
        {
            return new AnimationNode
            {
                Id = drag.Id,
                Name = "drag",
                Start = Moving(0, 0, 100, 1.0),
                End = Moving(0, 0, 100, 1.0),
                Sequence = new SequenceNode
                {
                    RepeatFromFrame = 0,
                    // Long enough to outlast any realistic drag. One pass was fine when drag was a single
                    // frozen frame, but a swing arc has up to 7, so a single pass ENDED mid-drag and dropped
                    // the pet into `fall` while it was still in the user's hand. The host forces `fall` on
                    // MouseUp anyway, so the next edge below is only the belt-and-braces release path.
                    RepeatCount = DragRepeatPasses.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Frame = drag.Frames.ToArray(),
                    Next = new[] { Next(fall.Id, 100, "none") },   // released -> fall
                },
            };
        }

        private static AnimationNode BuildKill(Emitted kill)
        {
            // Fade out, then the engine closes the pet (a terminal animation with no next).
            return new AnimationNode
            {
                Id = kill.Id,
                Name = "kill",
                Start = Moving(0, 0, 60, 1.0),
                End = Moving(0, 0, 60, 0.0),
                Sequence = new SequenceNode
                {
                    RepeatFromFrame = 0,
                    RepeatCount = "3",
                    Frame = kill.Frames.ToArray(),
                    Next = new NextNode[0],
                },
            };
        }

        private static AnimationNode BuildSync(Emitted sync, Emitted hub)
        {
            return new AnimationNode
            {
                Id = sync.Id,
                Name = "sync",
                Start = Moving(0, 0, 100, 1.0),
                End = Moving(0, 0, 100, 1.0),
                Sequence = new SequenceNode
                {
                    RepeatFromFrame = 0,
                    RepeatCount = "0",
                    Frame = sync.Frames.ToArray(),
                    Next = new[] { Next(hub.Id, 100, "none") },
                },
            };
        }

        private static HeaderNode BuildHeader(string skinName, ShimejiConfig config, Emitted hub, Func<string, Bitmap> load)
        {
            string icon = null;
            try
            {
                string iconImage = HubImage(hub);
                if (load != null && iconImage != null)
                    using (Bitmap src = load(iconImage))
                        icon = Convert.ToBase64String(IconBuilder.BuildIco(src));
            }
            catch { /* icon is best-effort; a null becomes a placeholder below */ }
            if (icon == null)
                using (var blank = new Bitmap(IconBuilder.Size, IconBuilder.Size))
                    icon = Convert.ToBase64String(IconBuilder.BuildIco(blank));

            // Keep the character's real name (the validator allows up to 128); only guard against something
            // absurdly long. The Pets gallery reads this <petname> as the display label.
            string petname = skinName.Length > 60 ? skinName.Substring(0, 60) : skinName;
            return new HeaderNode
            {
                Author = ConvertedAuthor,
                // NO " (converted)" suffix. It told the reader nothing they wanted -- the Author line
                // already says the skin was converted -- and the app was stripping it straight back off in
                // CompanionCatalog.ReadHeaderName to get a usable label, which is the tell that it was
                // decoration rather than information.
                Title = skinName,
                Petname = petname,
                // Not decoration: the reweight migration recovers a source frequency as (weight -
                // HubBaseWeight), which only holds for a pet emitted BEFORE the damped curve. It therefore
                // rewrites 0.1 -> 0.2 and skips anything already at 0.2, and new conversions start at the
                // current format so they are never re-curved. Bump this if the hub weighting changes shape.
                Version = ConvertedFormatVersion,
                Info = "Converted from a Shimeji skin by ShimejiConvert. Behaviour is approximated; see the import report for what was simplified or dropped.",
                Application = "1",
                Icon = icon,
            };
        }

        private static string HubImage(Emitted hub)
        {
            List<ShimejiPose> poses = PosesOf(hub);
            return poses.Count > 0 && poses[0] != null ? poses[0].Image : null;
        }

        /// <summary>
        /// An action this converter REFUSES on purpose, rather than one it cannot do.
        ///
        /// Shimeji's Type="OpenURL" opens a link in the user's browser. Three of KinitoPET's actions use it
        /// and one points at a file host (files.catbox.moe). A desktop companion downloaded from a skin
        /// catalogue that can open arbitrary URLs is not a feature to implement later; it is the reason this
        /// bucket says "refused" and not "unsupported". Nothing here should ever grow an emit path.
        ///
        /// It is a BUCKET rather than a silent skip because the residue report's promise is that every source
        /// action is accounted for. These three used to reach none of the buckets and were printed as
        /// UNACCOUNTED -- correctly, since the report could not say what became of them.
        /// </summary>
        internal static bool IsRefusedByPolicy(ShimejiAction a)
        {
            return a != null && string.Equals(a.Type, "OpenURL", StringComparison.OrdinalIgnoreCase);
        }

        /// <param name="wallRegionEmitted">Whether any wall animation was actually emitted. Told rather than
        /// re-derived from the config: the emitter drops the wall and ceiling regions when nothing can reach
        /// them (see EmitCore), and a report that read the config alone said "Wall climbing IS converted"
        /// about a pet that carries no wall animation (F429).</param>
        /// <param name="ceilingRegionEmitted">Likewise for the ceiling.</param>
        /// <param name="clippedCeiling">The emitted ceiling frames the cell height cut off, from
        /// <see cref="ClippedCeilingFrames"/>.</param>
        private static void BuildResidue(ShimejiConfig config, ResidueReport residue, bool alpha,
                                         List<Emitted> emitted, bool wallRegionEmitted, bool ceilingRegionEmitted,
                                         List<string> clippedCeiling)
        {
            ShimejiAction fallAction = FirstWithClass(config, "Fall");
            ShimejiAction dragAction = FirstWithClass(config, "Dragged");
            // Computed up front because "not attempted" must not name an action that a SET-PIECE chain did
            // emit. Capybara's five BorderType="None" legs are the case: withheld as standalone spokes, then
            // emitted as chain steps, and the report claimed both at once until this filter existed.
            var emittedNames = new HashSet<string>(StringComparer.Ordinal);
            var emittedActions = new HashSet<ShimejiAction>();
            foreach (Emitted e in emitted)
                if (e.Source != null)
                {
                    emittedActions.Add(e.Source);
                    if (e.Source.Name != null) emittedNames.Add(e.Source.Name);
                }
            var notOnFloor = new List<string>();
            // The Group2 share of notOnFloor, each entry its name with the classifier's reason, and their names.
            var unusedClassified = new List<string>();
            var unusedClassifiedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (ShimejiAction a in config.Actions)
            {
                if (a.Group == FidelityGroup.Group3)
                    residue.Dropped.Add(new ResidueItem { Name = a.Name, Detail = a.Reason });
                else if (a.Group == FidelityGroup.Group2)
                {
                    // A Group2 wall or ceiling action on a region the emitter LEFT OUT is not "kept but
                    // simplified": it was not kept at all. The left-out note further down owns it, and the
                    // accounting then counts it once, under left out. Listing it here as well printed
                    // "Kept but simplified: ClimbWall ..." a few lines above "left out rather than emitted",
                    // about the same action in the same report (R-069).
                    bool leftOutWithRegion = (!wallRegionEmitted && IsWallAction(a))
                                             || (!ceilingRegionEmitted && IsCeilingAction(a));
                    if (leftOutWithRegion) continue;
                    // Classification says what COULD survive, not what this graph actually uses. Unsupported
                    // embedded classes, excluded contexts and absent frame keys were previously called kept
                    // even when no animation carried them. A collapsed sibling counts only if it survived.
                    Emitted merged;
                    bool used = emittedActions.Contains(a) || (a.Name != null && (ExpandedSetPieces.Contains(a.Name)
                        || (CollapsedInto.TryGetValue(a.Name, out merged) && emitted.Contains(merged))));
                    // Still "not attempted" for the accounting, but with the classifier's reason beside its name: a
                    // window-geometry or cursor-chasing action is left out on purpose, and the converter-gap sentence
                    // below would misdescribe it (N-bd-codex-converter-1-04).
                    if (!used)
                    {
                        notOnFloor.Add(a.Name);
                        unusedClassified.Add(a.Name + (string.IsNullOrEmpty(a.Reason) ? "" : " (" + a.Reason + ")"));
                        unusedClassifiedNames.Add(a.Name);
                        continue;
                    }
                    // A gaze keeps its Group2 classification (the cursor condition IS host state), but the
                    // classifier's stock reason is now false for it: the horizontal half is implemented rather
                    // than pending, and saying otherwise sends a reader looking for a host change that already
                    // shipped. Only the vertical axis is actually lost.
                    residue.Degraded.Add(new ResidueItem
                    {
                        Name = a.Name,
                        Detail = IsGazeAction(a)
                            ? "aims at the pointer horizontally (faceCursor); the up/down variants collapse to the pose the source uses when no cursor-height condition matches"
                            : a.Reason,
                    });
                }
                else if (a.Group == FidelityGroup.Group1 && a.Animations.Count > 0 && a.Animations[0].Poses.Count > 0
                         && !IsFloorAction(a) && !IsWallAction(a) && !IsCeilingAction(a)
                         && a != fallAction && a != dragAction
                         && !(a.Name != null && emittedNames.Contains(a.Name)))
                    // Whatever is left over once floor, wall, ceiling and jump have all had their turn: a
                    // Group1 posed action whose BorderType is none of the four regions.
                    notOnFloor.Add(a.Name);
            }

            // Wall and ceiling actions that DID convert, so the report can say what the pet gained rather than
            // only what it lost. Reported separately from notOnFloor because they are no longer residue.
            var wallConverted = new List<string>();
            var ceilingConverted = new List<string>();
            var jumpConverted = new List<string>();
            var riseFlattened = new List<string>();
            // The jumps the pet CARRIES, read from what was emitted: an animation BuildSpoke gives the arc
            // (Launches), or an action merged into one. Reading QualifiesAsJump off config.Actions instead named
            // every floor jump as converted, including one that never became an animation -- a jump collapsed into
            // a stationary sibling before CollapseDirectionPairs compared Launches (Codex finding C01), or one
            // whose poses have no image, so FramesOf gave it no frames and it was never a spoke.
            var emittedJumps = new HashSet<string>(StringComparer.Ordinal);
            foreach (Emitted e in emitted)
                if (Launches(e) && e.Source.Name != null) emittedJumps.Add(e.Source.Name);
            foreach (KeyValuePair<string, Emitted> merged in CollapsedInto)
                if (Launches(merged.Value)) emittedJumps.Add(merged.Key);
            foreach (ShimejiAction a in config.Actions)
            {
                // No pose-count conjunct here: IsWallAction and IsCeilingAction each reject an empty
                // Animations / empty Poses list before they return true.
                if (IsWallAction(a)) wallConverted.Add(a.Name);
                if (IsCeilingAction(a)) ceilingConverted.Add(a.Name);
                if (a == fallAction || a == dragAction || !IsFloorAction(a)) continue;
                if (QualifiesAsJump(a)) { if (a.Name != null && emittedJumps.Contains(a.Name)) jumpConverted.Add(a.Name); }
                else if (RiseIsFlattened(a)) riseFlattened.Add(a.Name);
            }
            // Region actions the emitter LEFT OUT because nothing could reach them: wall art on a skin with
            // no floor locomotion and no jump into a ceiling, or ceiling art on a skin with no wall. They are
            // converted in neither sense -- not emitted, and not merged into anything -- so the accounting
            // needs a bucket of their own, or a Group1 GrabWall on such a skin reached no bucket at all and
            // the report printed it as UNACCOUNTED, its own word for a reporting bug.
            var leftOutRegion = new List<string>();
            if (!wallRegionEmitted) leftOutRegion.AddRange(wallConverted);
            if (!ceilingRegionEmitted) leftOutRegion.AddRange(ceilingConverted);

            int condNeedsState = config.BehaviorConditions.Count(c => c.Group == FidelityGroup.Group2);
            if (alpha)
                residue.Notes.Add("Smooth edges are preserved: this pet keeps its real (anti-aliased) transparency and the app renders it per-pixel. Because that uses a desktopPet-only render mode, this converted pet will not run in web-esheep or other magenta-key players.");
            else
                residue.Notes.Add("Sprite edges are hard, not anti-aliased: the app renders every pet with a 1-bit magenta transparency key (a pixel is either shown or invisible, no partial transparency), so soft/smooth edges cannot be preserved -- mild for hard-outlined art, more visible on glows or shadows.");
            residue.Notes.Add("The pet gets a coherent FLOOR behaviour (idle / walk-and-turn / fall / drag). Shimeji's full conditional behaviour selection (its Markov chain and " + condNeedsState + " state-dependent conditions) is not reproduced; it wanders and rests rather than following the original's exact routine.");
            // What the pet GAINED is stated from what was emitted, not from what the config offered.
            if (wallRegionEmitted)
                residue.Notes.Add("Wall climbing IS converted: on reaching a left/right screen edge the pet may grab the wall and climb it, then let go and fall. Converted for this skin: " + string.Join(", ", wallConverted) + ".");
            else if (wallConverted.Count > 0)
                residue.Notes.Add("This skin has wall animations (" + string.Join(", ", wallConverted) + ") but no travelling floor animation or jump into a ceiling can reach them. They are left out rather than emitted as animations nothing can reach.");
            if (ceilingRegionEmitted)
                residue.Notes.Add("Ceiling walking IS converted: a pet that climbs a wall to the top of the screen usually carries on across the ceiling, then either drops or climbs back down the far wall. Converted for this skin: " + string.Join(", ", ceilingConverted) + ".");
            // N-audit-1106-399: what the cell height cut off a ceiling pose, said rather than shipped silently.
            if (ceilingRegionEmitted && clippedCeiling.Count > 0)
                residue.Notes.Add("Some ceiling frames lose their lowest rows: every frame of the converted pet has the same height, the tallest any pose stands above its anchor point (a floor pose's feet), and a ceiling pose hangs down from the top of its frame, so whatever it draws lower than that height is cut off. Cut off for this skin, in rows of the converted frame: " + string.Join(", ", clippedCeiling) + ".");
            else if (ceilingConverted.Count > 0)
                residue.Notes.Add("This skin has ceiling animations (" + string.Join(", ", ceilingConverted) + ") but "
                    + (wallConverted.Count == 0
                        ? "no wall animations, and the ceiling is only reachable by climbing a wall."
                        : "its wall region is left out (see above), and the ceiling is only reachable by climbing a wall.")
                    + " They are left out rather than emitted as animations nothing can reach.");
            if (jumpConverted.Count > 0)
                residue.Notes.Add("Jumping IS converted: the pet launches into a fixed-height arc (about " + JumpPeakPx + "px), falls if the arc outlives the drop, and on landing either hops again or runs off rather than stopping dead. The HEIGHT is the converter's, not the source's -- a Shimeji jump describes a per-tick velocity whose result depends on how many frames the action happens to have, which across this corpus ranged from an 11px twitch to a 72px fling. Converted for this skin: " + string.Join(", ", jumpConverted) + ".");
            // Wording matters here. This used to read "Wall, ceiling and jump animations are not represented",
            // which describes a format limitation that does not exist -- the engine handles walls and ceilings
            // (17 of the 22 hand-authored pets use them). Say what is true: these specific animations were not
            // ATTEMPTED, and why.
            // The Group1 leftovers are the converter's gap; a Group2 action no animation uses keeps the reason the
            // classifier gave it, in a sentence of its own, so the gap sentence never claims it.
            List<string> gap = notOnFloor.Where(n => !unusedClassifiedNames.Contains(n)).ToList();
            if (gap.Count > 0)
                residue.Notes.Add("These animations are not attempted: " + string.Join(", ", gap) + ". This is a converter gap rather than a format limit.");
            if (unusedClassified.Count > 0)
                residue.Notes.Add("These animations are not attempted: " + string.Join("; ", unusedClassified)
                    + ". No animation of this pet uses them; the reason beside each is the one its classification gave.");
            if (riseFlattened.Count > 0)
                residue.Notes.Add("These animations rise in the original but too gently to be jumps, so they play flat along the ground instead: " + string.Join(", ", riseFlattened) + ". The sprites and timing are kept; only the upward drift is dropped. Passing it through unchanged is what made a grapple pose and a flight cycle read as broken little jumps.");
            residue.Notes.Add("Per-pose velocity is reduced to one start/end pair per animation, and 'walk to a target x' becomes a fixed-length walk that turns at the screen edge.");

            // ---- complete accounting ---------------------------------------------------------------------
            // A loss report's implicit promise is that it says what became of the source, and this one did
            // not. Measured on the Zim skin: 35 of 98 top-level actions appeared in neither the emitted pet
            // nor any residue list, 32 of them Type="Sequence". Silence is the worst answer here, because an
            // action absorbed on purpose and one quietly lost read identically from outside.
            //
            // Every action now lands in exactly ONE bucket and the buckets must sum to the total. Anything
            // that reaches none of them is named as a reporting bug rather than omitted -- the check can
            // fail, which is the whole point of adding it.
            // emittedNames is hoisted to the top of this method, because "not attempted" needs it too.
            var droppedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (ResidueItem d in residue.Dropped) droppedNames.Add(d.Name);
            var degradedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (ResidueItem d in residue.Degraded) degradedNames.Add(d.Name);
            var notAttemptedNames = new HashSet<string>(notOnFloor, StringComparer.Ordinal);
            var leftOutNames = new HashSet<string>(leftOutRegion, StringComparer.Ordinal);

            int nEmit = 0, nDrop = 0, nDeg = 0, nNot = 0, nAbsorbed = 0, nComposite = 0, nChained = 0, nCollapsed = 0;
            int nRefused = 0, nLeftOut = 0;
            var absorbedNames = new List<string>();
            var refusedNames = new List<string>();
            var collapsedNames = new List<string>();
            var unaccounted = new List<string>();
            foreach (ShimejiAction a in config.Actions)
            {
                string n = a.Name ?? "";
                // Priority order, because the buckets genuinely overlap: a Group2 action is emitted AND recorded as
                // degraded, so counting both lists would double it and the total would not balance.
                if (emittedNames.Contains(n)) { nEmit++; }
                else if (droppedNames.Contains(n)) { nDrop++; }
                else if (degradedNames.Contains(n)) { nDeg++; }
                else if (notAttemptedNames.Contains(n)) { nNot++; }
                // After degraded, so a Group2 wall action the region drop also left out counts once.
                else if (leftOutNames.Contains(n)) { nLeftOut++; }
                else if (a == fallAction || a == dragAction
                         || string.Equals(a.Class, "SelfDestruct", StringComparison.Ordinal)
                         || string.Equals(a.Class, "Look", StringComparison.Ordinal)
                         || string.Equals(a.Class, "Offset", StringComparison.Ordinal))
                {
                    nAbsorbed++;
                    absorbedNames.Add(n);
                }
                else if (a.Name != null && CollapsedInto.ContainsKey(a.Name))
                {
                    nCollapsed++;
                    collapsedNames.Add(a.Name);
                }
                else if (string.Equals(a.Type, "Sequence", StringComparison.Ordinal)
                         || string.Equals(a.Type, "Select", StringComparison.Ordinal))
                {
                    if (a.Name != null && ExpandedSetPieces.Contains(a.Name)) nChained++;
                    else nComposite++;
                }
                else if (IsRefusedByPolicy(a))
                {
                    nRefused++;
                    refusedNames.Add(n);
                }
                else { unaccounted.Add(n); }
            }

            int synthesised = 0;
            foreach (Emitted e in emitted) if (e.Source == null) synthesised++;
            residue.Notes.Add(string.Format(
                "Accounting for all {0} source actions: {1} emitted as animations, {2} dropped, {3} degraded, "
                + "{4} not attempted, {5} absorbed (they become the magic fall/drag/kill animations, the flip "
                + "action, or an offset baked into the sheet), {6} Sequence/Select composites that order OTHER "
                + "actions rather than carrying frames of their own, {9} merged into an identical sibling "
                + "animation, {10} refused by policy, {11} wall/ceiling animations left out because nothing "
                + "could reach them. These sum to the total by construction. "
                + "The pet carries {7} animations rather than {1} because {8} are synthesised by the converter "
                + "with no source action behind them, and an emitted Group2 action is counted here as emitted even though it is "
                + "also listed as degraded.",
                config.Actions.Count, nEmit, nDrop, nDeg, nNot, nAbsorbed, nComposite + nChained,
                emitted.Count, synthesised, nCollapsed, nRefused, nLeftOut));
            if (nChained > 0)
                residue.Notes.Add("Set-pieces CONVERTED as chains (" + nChained + "): "
                    + string.Join(", ", ExpandedSetPieces) + ". Each member is emitted as its own animation "
                    + "and linked with next at probability 100, so the run plays in order and always "
                    + "completes. Only its first step is reachable from the hub; the rest can be entered "
                    + "only through the chain, which is what makes a leg that walks off screen safe to emit "
                    + "at all. Concatenating them into a single animation is NOT possible: the format gives "
                    + "an animation one start and one end velocity for all its frames, so a run that "
                    + "reverses direction would drift one way and never come back.");
            if (collapsedNames.Count > 0)
                residue.Notes.Add("Merged into an identical sibling (" + collapsedNames.Count + "): "
                    + string.Join(", ", collapsedNames) + ". Same frames and same velocities as an animation "
                    + "already emitted, so they are converted, just not under their own name.");
            if (absorbedNames.Count > 0)
                residue.Notes.Add("Absorbed rather than lost: " + string.Join(", ", absorbedNames) + ".");
            if (refusedNames.Count > 0)
                residue.Notes.Add("REFUSED on purpose (" + refusedNames.Count + "): "
                    + string.Join(", ", refusedNames) + ". These open a URL in your browser (Shimeji's "
                    + "Type=\"OpenURL\"). A companion installed from a skin catalogue does not get to open "
                    + "links, so this is a deliberate refusal rather than a converter limitation, and it "
                    + "will not be added later.");
            if (nComposite > 0)
                residue.Notes.Add("The " + nComposite + " Sequence/Select composites are where a skin's "
                    + "SET-PIECES live (a scripted run of other actions, e.g. walk off screen then come back). "
                    + "desktopPet has no composite animation, so the pet performs their MEMBER actions "
                    + "individually via the hub graph and the scripted order is not reproduced. A member whose "
                    + "meaning depends on that order is deliberately withheld rather than emitted alone.");
            if (unaccounted.Count > 0)
                residue.Notes.Add("UNACCOUNTED (" + unaccounted.Count + "): " + string.Join(", ", unaccounted)
                    + ". These reached none of the buckets above, so this report cannot say what became of "
                    + "them. That is a bug in the accounting, not a property of the skin.");

            // (Sound residue is appended by AppendSoundResidue after emit, which knows how many clips were
            // actually captured vs dropped -- BuildResidue can only see that a pose named one.)

            int scriptPoses = config.Poses.Count(p => p.ScriptFlattened);
            residue.MemberNotes.AddRange(config.ClassicPoseNotes);
            if (scriptPoses > 0)
                residue.Notes.Add(scriptPoses + " pose(s) used script-computed durations or velocities; these are flattened to fixed values, so their timing or motion is approximate.");

            int scriptActions = config.Actions.Count(a =>
                a.SubtreeBlob != null && (a.SubtreeBlob.Contains("${") || a.SubtreeBlob.Contains("#{")));
            if (scriptActions > 0)
                residue.Notes.Add(scriptActions + " action(s) use script-computed values (${...} / #{...}) for timing, targets or conditions. desktopPet can't evaluate scripts, so those are approximated by fixed timing and a bounded wander, or dropped.");
        }

        // ---- small builders ----

        private static MovingNode Moving(int x, int y, int intervalMs, double opacity)
        {
            return new MovingNode
            {
                X = x.ToString(CultureInfo.InvariantCulture),
                Y = y.ToString(CultureInfo.InvariantCulture),
                OffsetY = 0,          // anchors are already baked into the sheet
                Opacity = opacity,
                Interval = intervalMs.ToString(CultureInfo.InvariantCulture),
            };
        }

        private static NextNode Next(int target, int probability, string only)
        {
            return new NextNode { Value = target, Probability = probability, OnlyFlag = only };
        }

        private static int Interval(int durationTicks)
        {
            int ms = durationTicks * TickMs;
            if (ms < MinInterval) ms = MinInterval;
            if (ms > MaxInterval) ms = MaxInterval;
            return ms;
        }

        // One full pass of a sequence, in ms: the sum of every pose's clamped frame interval -- the artist's
        // intended pace for one play-through, which is what the walk-time budget is measured against.
        private static int SequencePassMs(List<ShimejiPose> poses)
        {
            if (poses == null || poses.Count == 0) return 0;
            long total = 0;
            foreach (ShimejiPose p in poses) total += Interval(p != null ? p.Duration : 0);
            return total > int.MaxValue ? int.MaxValue : (int)total;
        }

        /// <summary>
        /// Repeat count so a sequence lasts about <paramref name="targetMs"/>, given one pass takes
        /// <paramref name="passMs"/>. Total passes is repeat+1, so repeat = round(target/pass) - 1.
        ///
        /// Exists because "pick a fixed repeat" is wrong twice over and has now been the bug twice: a fast
        /// animation finishes instantly and a slow one runs for the best part of a minute. Budget the TIME and
        /// let the frame rate decide the count.
        /// </summary>
        /// <remarks>
        /// There WAS a roundUp overload, never reached: all four call sites passed false, two of them via
        /// this signature. Its own doc claimed "used for rests, where undershooting is the thing that reads
        /// as wrong", while the rest call site passed false under a comment saying the opposite -- "nearest
        /// rather than up, so a long performance lands inside the 9-12s band instead of overshooting". So
        /// the documentation described a policy the code had decided against, for a caller that did not
        /// exist. Nearest-rounding, for every caller, is the policy.
        /// </remarks>
        public static int RepeatCountForBudget(int passMs, int targetMs, int maxRepeats)
        {
            if (passMs <= 0) return 0;
            double exact = (double)targetMs / passMs;
            int passes = (int)Math.Round(exact, MidpointRounding.AwayFromZero);
            int repeat = passes - 1;
            if (repeat < 0) repeat = 0;
            if (repeat > maxRepeats) repeat = maxRepeats;
            return repeat;
        }

        /// <summary>Dwell for a PERFORMANCE rest (anything but the hub): long enough to watch, 9-12s.</summary>
        public static int RestDwellTargetMs { get { return RestDwellMs; } }

        /// <summary>Dwell for the HUB (the return-to pose): brief, so the pet does not loiter.</summary>
        public static int HubDwellTargetMs { get { return HubDwellMs; } }

        /// <summary>Repeats allowed to reach a rest dwell. Public so the migration matches the emitter.</summary>
        public static int MaxRestRepeatCount { get { return MaxRestRepeats; } }

        /// <summary>Per-frame interval a rest may use, before the cap. Public for the migration.</summary>
        public static int RestIntervalCapMs { get { return MaxRestIntervalMs; } }

        /// <summary>
        /// Timing for a SINGLE-FRAME rest, where the frame interval IS the dwell and so must be chosen rather
        /// than inherited.
        ///
        /// The reference conf authors these as Duration=250, i.e. exactly 10s. Clamping the interval to
        /// MaxInterval (4s) and then repeating can only ever reach multiples of 4 -- 8s for a 10s pose, which
        /// is what shipped and what was reported. Instead pick the fewest passes that keep each interval under
        /// the cap and divide the target evenly between them: 10s becomes 3 passes of 3333ms, which is exactly
        /// 10s on screen while the pet still re-evaluates roughly every 3 seconds.
        ///
        /// Splitting rather than one long interval matters: the interval is the animation's tick, so a single
        /// 10s frame would also mean 10s before the pet notices it should fall.
        /// </summary>
        public static void SingleFrameRestTiming(int targetMs, out int intervalMs, out int repeat)
        {
            if (targetMs < MinInterval) targetMs = MinInterval;
            int passes = (int)Math.Ceiling((double)targetMs / MaxInterval);
            if (passes < 1) passes = 1;
            if (passes > MaxRestRepeats + 1) passes = MaxRestRepeats + 1;
            intervalMs = targetMs / passes;
            if (intervalMs < MinInterval) intervalMs = MinInterval;
            if (intervalMs > MaxInterval) intervalMs = MaxInterval;
            repeat = passes - 1;
        }

        // How many times to REPEAT a locomotion sequence so the whole walk lasts ~TargetLocoMs. Total passes
        // is repeat+1, so repeat = round(target / passMs) - 1, clamped to [MinLocoRepeats, MaxLocoRepeats].
        // Shared by the emitter and the `rebalance` migration so shipped and freshly-converted pets use one
        // policy. passMs <= 0 (unknown timing) keeps the old ceiling.
        public static int LocoRepeatCount(int passMs)
        {
            if (passMs <= 0) return MaxLocoRepeats;
            int passes = (int)Math.Round((double)TargetLocoMs / passMs, MidpointRounding.AwayFromZero);
            int repeat = passes - 1;
            if (repeat < MinLocoRepeats) repeat = MinLocoRepeats;
            if (repeat > MaxLocoRepeats) repeat = MaxLocoRepeats;
            return repeat;
        }

        // The first pose in the variant the action PLAYS that carries a Sound clip, or null. The pet format
        // attaches a sound to an animation (played at its start), so one representative clip per animation is
        // the honest mapping of Shimeji's per-pose sounds. PosesOf, not Animations[0]: a gaze plays its
        // catch-all variant, and attaching the cursor-conditioned variant's clip to it was F428's sound half.
        private static string FirstSoundClip(ShimejiAction a)
        {
            foreach (ShimejiPose p in PosesOf(a))
                if (p != null && !string.IsNullOrWhiteSpace(p.Sound)) return p.Sound;
            return null;
        }

        /// <summary>Where two documents first disagree, with a short window of each, for the round-trip error.</summary>
        private static string FirstDifference(string emitted, string reserialized)
        {
            string a = emitted ?? "", b = reserialized ?? "";
            int n = Math.Min(a.Length, b.Length);
            int at = 0;
            while (at < n && a[at] == b[at]) at++;
            if (at == n && a.Length == b.Length) return "no difference found (lengths " + a.Length + ")";
            const int Window = 48;
            string wa = a.Substring(at, Math.Min(Window, a.Length - at)).Replace("\r", "\\r").Replace("\n", "\\n");
            string wb = b.Substring(at, Math.Min(Window, b.Length - at)).Replace("\r", "\\r").Replace("\n", "\\n");
            return "at offset " + at + " of " + a.Length + "/" + b.Length + " chars, emitted '" + wa
                + "' vs re-serialized '" + wb + "'";
        }

        /// <summary>Markup one &lt;sound&gt; node adds around its base64 -- the element, id, probability and
        /// whitespace -- charged with each embedding so the running total is the document's growth, not the
        /// payload's. Generous: the real figure is under 100 bytes. Internal so the self-test can size a
        /// near-cap projection to admit exactly N embeddings.</summary>
        internal const int SoundMarkupAllowanceBytes = 256;

        /// <summary>What the sheet will cost in the document: the compositor's own projection (its base64
        /// plus the 256 KiB markup allowance), or the same sum recomputed when a caller built the sheet by
        /// hand and left the projection unset.</summary>
        private static long ProjectedXmlBytesOf(SpriteSheet sheet)
        {
            if (sheet.ProjectedXmlBytes > 0) return sheet.ProjectedXmlBytes;
            return (sheet.Base64Png != null ? sheet.Base64Png.Length : 0) + (long)SpriteSheetBuilder.MarkupAllowanceBytes;
        }

        /// <summary>The user-facing residue for the sound loop. Every refusal is named by its own cause and count,
        /// and every figure is formatted from the constant the budget reads, not typed: the loop reads
        /// SpriteSheetBuilder.XmlBudgetBytes and the validator's caps, and this text used to say "12 MiB" and
        /// "8 MiB" as literals that would have stayed put when the constants moved (RA-376), while a clip over
        /// the per-clip cap was filed under "the sprite sheet left no room" (R-068).</summary>
        private static void AppendSoundResidue(ResidueReport residue, int wanted, int captured, bool attempted,
                                               int noRoom, int overClipCap, int noSlot)
        {
            if (wanted <= 0) return;
            if (captured == wanted)
            {
                residue.Notes.Add(captured + " animation sound(s) captured -- transcoded to MP3 and embedded; " +
                    "they play at each animation's start (Shimeji's per-pose sound timing is not reproduced).");
                return;
            }
            var causes = new List<string>();
            if (noRoom > 0)
                causes.Add(noRoom + " because the sprite sheet left no room for the clip under the "
                    + MebibytesOf(SpriteSheetBuilder.XmlBudgetBytes) + " pet limit (or the "
                    + MebibytesOf(DesktopAICompanion.CompanionXmlValidator.MaximumAudioBytesTotal) + " audio total)");
            if (overClipCap > 0)
                causes.Add(overClipCap + " because the clip is over the "
                    + MebibytesOf(DesktopAICompanion.CompanionXmlValidator.MaximumAudioBytesPerSound) + " per-clip cap");
            if (noSlot > 0)
                causes.Add(noSlot + " because the pet format allows at most "
                    + DesktopAICompanion.CompanionXmlValidator.MaximumSounds + " sounds");
            int unexplained = wanted - captured - noRoom - overClipCap - noSlot;
            if (unexplained > 0)
                causes.Add(unexplained + " because the clip was missing, unreadable or refused by the transcoder's own budget");
            if (captured > 0)
                residue.Notes.Add(captured + " of " + wanted + " animation sound(s) captured (MP3, played at " +
                    "animation start); the rest were dropped -- " + string.Join("; ", causes) + ".");
            else
                residue.Notes.Add(wanted + " animation(s) carry sound, but none was captured (" +
                    (!attempted
                        ? "no MP3 transcoder was available: none at native\\ffmpeg.exe beside the converter or as `ffmpeg` on PATH, and "
                          + SoundBaker.FfmpegOverrideVariable + " names none"
                        : string.Join("; ", causes)) +
                    "), so the pet is silent.");
        }

        /// <summary>A byte count as the "N MiB" a user reads, exact when it is a whole number of MiB (every cap
        /// here is) and to one decimal otherwise, so a moved constant never leaves the prose behind.</summary>
        private static string MebibytesOf(long bytes)
        {
            const long Mi = 1024L * 1024L;
            if (bytes % Mi == 0) return (bytes / Mi).ToString(System.Globalization.CultureInfo.InvariantCulture) + " MiB";
            return ((double)bytes / Mi).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MiB";
        }

        // The reserved animation names are PetGraph.ReservedEntryPointNames: one array for the emitter, the graph
        // and PetStudio's AnimCapabilities (F432). Three copies of one fact were kept equal by hand, and the
        // csproj drift check reads the loader, not any of them; tests/runtime-hardening-selftest.ps1 now compares
        // the array with Xml.cs's switch, both ways. OrdinalIgnoreCase here, on purpose: this is collision
        // AVOIDANCE, and refusing "Fall" as well as "fall" is the conservative direction.

        private static string SanitizeName(string name)
        {
            string n = string.IsNullOrWhiteSpace(name) ? "anim" : name.Trim();
            foreach (string m in PetGraph.ReservedEntryPointNames)
                if (string.Equals(n, m, StringComparison.OrdinalIgnoreCase)) return n + "_";
            return n;
        }

        /// <summary>
        /// Drop the `_left` / `_right` suffix a source skin puts on an action name, for the whole name set at
        /// once.
        ///
        /// The suffix describes the art the skin shipped, NOT a restriction on the pet. A converted pet keeps
        /// one copy of each mirrored pair and flips its entire sheet on <c>&lt;action&gt;flip&lt;/action&gt;</c>
        /// (FormCompanion calls FlipOrientation, which mirrors the sprites and negates the x-velocities), so
        /// `walk_left` is really "walk, whichever way the pet is facing". Reading a reachability map full of
        /// `_left` and looking for the missing `_right` is a genuine confusion the maintainer hit.
        ///
        /// Takes the whole set because the two things that make a rename UNSAFE are set-level, and putting
        /// them anywhere but here is how the emitter and the `undirect` migration would drift apart:
        ///   * The result must never be one of <see cref="PetGraph.ReservedEntryPointNames"/>. Xml.cs matches those exactly and
        ///     would start invoking the animation as a system behaviour. (SanitizeName would then append `_`,
        ///     so the name would not even be the one asked for.)
        ///   * The result must not collide with another name, including one produced by another rename in the
        ///     same pass. Two animations sharing a name are indistinguishable in Pet Studio, and a collision
        ///     onto a magic name would shadow the engine's lookup.
        /// </summary>
        /// <returns>Only the names that change, old -&gt; new. Empty when nothing is safe to rename.</returns>
        public static Dictionary<string, string> UndirectNames(IEnumerable<string> names)
        {
            var all = new List<string>();
            if (names != null)
                foreach (string n in names)
                    if (!string.IsNullOrEmpty(n)) all.Add(n);

            var taken = new HashSet<string>(all, StringComparer.OrdinalIgnoreCase);

            // Count proposals first: two animations wanting the same new name must BOTH keep their old one,
            // so the decision cannot depend on iteration order.
            var wantedBy = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var proposal = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string n in all)
            {
                string stripped = StripDirection(n);
                if (stripped == null) continue;
                proposal[n] = stripped;
                int c;
                wantedBy[stripped] = wantedBy.TryGetValue(stripped, out c) ? c + 1 : 1;
            }

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in proposal)
            {
                string dst = kv.Value;
                if (wantedBy[dst] > 1) continue;                 // two claimants: neither wins
                if (taken.Contains(dst)) continue;               // an existing animation already owns it
                bool magic = false;
                foreach (string m in PetGraph.ReservedEntryPointNames)
                    if (string.Equals(dst, m, StringComparison.OrdinalIgnoreCase)) { magic = true; break; }
                if (magic) continue;
                map[kv.Key] = dst;
            }
            return map;
        }

        /// <summary>The bare name with a trailing `_left` / `_right` removed, or null when there is none to
        /// remove or removing it would leave nothing.</summary>
        private static string StripDirection(string name)
        {
            string[] suffixes = { "_left", "_right" };
            foreach (string s in suffixes)
                if (name.Length > s.Length && name.EndsWith(s, StringComparison.OrdinalIgnoreCase))
                    return name.Substring(0, name.Length - s.Length);
            return null;
        }
    }
}
