using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using Microsoft.Win32;
using DesktopAICompanion.ModuleKit;   // UnicodeTextProgress: the host's twin in RuntimeGeometry.cs went with RA-253

namespace DesktopAICompanion
{
    internal static partial class Program
    {
        private static readonly IList<string> Failures = new List<string>();
        private static string _testRoot;

        private static int Main()
        {
            Run("AppPaths CoreTests data root isolation", TestCurrentDataRootIsolation);
            if (Failures.Count == 0)
                RunRegressionGroups();
            return ReportResult();
        }

        private static void TestCurrentDataRootIsolation()
        {
            string installedRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopAICompanion");
            string dataRoot = AppPaths.DataRoot;
            AssertFalse(string.Equals(dataRoot, installedRoot, StringComparison.OrdinalIgnoreCase) ||
                dataRoot.StartsWith(installedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "CoreTests cannot run in the installed application's data directory.");
        }

        private static void RunRegressionGroups()
        {
            _testRoot = Path.Combine(
                Path.GetTempPath(),
                "DesktopAICompanion.CoreTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_testRoot);

            try
            {
                Run("AppPaths installed layouts", TestInstalledLayouts);
                Run("AppPaths portable marker and override", TestPortableMarkerAndOverride);
                Run("AppPaths current-directory independence", TestCurrentDirectoryIndependence);
                Run("Settings fresh defaults and clamps", TestFreshDefaultsAndClamps);
                Run("Settings explicit writes survive stale views", TestSettingsExplicitWrites);
                Run("Same-pet startup notice episode", TestSamePetStartupNotices);
                Run("Stale-pet startup notice episode", TestStalePetStartupNotices);
                Run("Delayed startup notice generation", TestSupersededStartupNotice);
                Run("Cross-pet startup notice delivery", TestCrossPetStartupNotice);
                Run("Sibling startup notice deliveries", TestSiblingStartupNotices);
                Run("Fullscreen stand-down dismisses a visible speech bubble", TestFullscreenSpeechStandDown);
                Run("DesktopWindows surface occlusion stops at its z-order bound", TestSurfaceOcclusionWalkBound);
                Run("Settings legacy volume migration", TestLegacyVolumeMigration);
                Run("Settings one-time migration", TestOneTimeMigration);
                Run("Settings atomic backup", TestAtomicBackup);
                Run("Settings corrupt-primary recovery", TestCorruptPrimaryRecovery);
                Run("Settings recovery notice", TestCorruptPrimaryRecoveryNotice);
                Run("Settings future-schema advice", TestFutureSchemaAdviceNamesBackup);
                Run("Settings future-schema preservation", TestFutureSchemaPreservation);
                Run("Settings pet-mix v1->v2 migration", TestSettingsPetMixMigration);
                Run("Settings pet-mix validation", TestSettingsPetMixValidation);
                Run("Settings pet-mix cross-process merge", TestSettingsPetMixMerge);
                Run("Settings per-pet size validation", TestSettingsPetSizeValidation);
                Run("Settings per-pet monitor pin validation", TestSettingsPetMonitorValidation);
                Run("Settings theme mode normalization", TestSettingsThemeMode);
                Run("Settings audio-device id normalization", TestSettingsAudioDevice);
                Run("Settings muted-pets validation", TestSettingsMutedPets);
                Run("Settings active-pet id normalization", TestSettingsActivePetId);
                Run("Settings random-drop validation", TestSettingsRandomDrop);
                Run("Settings trigger-speech validation", TestSettingsTriggerSpeech);
                Run("Settings module-update check toggle", TestSettingsMonthlyModuleUpdateCheck);
                Run("Settings partial document", TestSettingsPartialDocument);
                Run("Settings quiet test seed", TestSettingsQuietSeed);
                Run("Settings lock-failure fallback", TestSettingsLockFailureFallback);
                Run("Settings UTF-8 byte-order mark", TestSettingsUtf8ByteOrderMark);
                Run("Settings merged random-drop pair", TestSettingsMergedRandomDropPair);
                Run("Settings held primary is not corruption", TestSettingsHeldPrimaryIsNotCorruption);
                Run("Settings list merge across instances", TestSettingsListMergeAcrossInstances);
                Run("Settings capped pet mix merge refuses a dropped change", TestSettingsCappedPetMixMerge);
                Run("Settings capped muted pets merge refuses a dropped change", TestSettingsCappedMutedPetsMerge);
                Run("Settings capped pet mix merge refuses dropping the other instance's entry", TestSettingsCappedPetMixOtherEntry);
                Run("C33 tray menu clips whole code points", TestTrayMenuQuestionText);
                Run("Tray questions: a press at or after the absolute deadline answers TimedOut", TestTrayQuestionDeadlinePress);
                Run("Tray questions: a card that could not be shown is not reported as shown", TestTrayQuestionFailedShow);
                Run("Tray questions: the Answer row's override admits only the question it chose", TestTrayQuestionPresentingOverrideScope);
                Run("Tray questions: a question is charged only for time after it was asked", TestTrayQuestionChargeSinceAsked);
                Run("Tray questions: an ordinary question is charged only for time on the card", TestTrayQuestionChargeSinceShown);
                Run("Tray questions: a clock that steps back charges nothing", TestTrayQuestionBackwardClock);
                Run("Diagnostic log launch rotation", TestDiagnosticLogLaunchRotation);
                Run("Diagnostic log second instance", TestDiagnosticLogSecondInstance);
                Run("Startup registration migration and removal", TestStartupRegistrationMigration);
                Run("DOT export title comment", TestXmlToDotTitleComment);
                Run("Kill fade arithmetic", TestKillFade);
                Run("Scale level mapping", TestScaleMapping);
                Run("Monitor local/virtual layouts", TestMonitorLayouts);
                Run("AI capture monitor selection", TestCaptureMonitorSelection);
                Run("Window landing coordinate sentinel", TestWindowLandingCoordinateSentinel);
                Run("Window-follow relative scaling", TestWindowFollowRelativeScaling);
                Run("Retiring pet runtime ownership", TestRetiringPetRuntimeOwnership);
                Run("Unicode speech and logical sprite anchoring", TestSpeechGeometryAndUnicode);
                Run("Screen dimensions and fullscreen detection", TestMetricsAndFullscreen);
                Run("ModuleKit atomic file writes", TestModuleKitAtomicFile);
                Run("Atomic replace fallback past MAX_PATH", TestAtomicReplaceFallbackPastMaxPath);
                Run("ModuleKit embedded resources", TestModuleKitEmbeddedResources);
                Run("ModuleKit unicode boundaries", TestModuleKitUnicodeBoundaries);
                Run("ModuleKit json settings store", TestModuleKitJsonSettingsStore);
                Run("ModuleKit module paths", TestModuleKitModulePaths);
                Run("ModuleKit self-test probe", TestModuleKitSelfTestProbe);
                Run("ModuleKit recording host", TestModuleKitRecordingHost);
                Run("ModuleKit settings doubles", TestModuleKitSettingsDoubles);
                Run("ModuleKit shipped symbols", TestModuleKitShippedSymbols);
                Run("ModuleKit wav audio", TestModuleKitWavAudio);
                Run("ModuleKit cross-session lock disposes its identity handles", TestModuleKitCrossSessionLockHandles);
                Run("ModuleKit speech style fields hand out their own option menus", TestModuleKitSpeechStyleOptions);
                Run("SafeScript arithmetic and precedence", TestSafeScriptArithmeticAndPrecedence);
                Run("SafeScript logic and comparison", TestSafeScriptLogicAndComparison);
                Run("SafeScript object model", TestSafeScriptObjectModel);
                Run("SafeScript variables and names", TestSafeScriptVariablesAndNames);
                Run("SafeScript random draws and Math", TestSafeScriptRandomAndMath);
                Run("SafeScript refusals and faults", TestSafeScriptRefusalsAndFaults);
                Run("SafeScript JS edge semantics", TestSafeScriptJsEdges);
                Run("SafeScript bounds what evaluations build", TestSafeScriptEvaluationBounds);
                Run("SafeScript statements: sequences, completion values and the statements feature", TestSafeScriptStatements);
                Run("SafeScript globals: var, hoisting, sibling reads, shadowed parameters and the cap", TestSafeScriptGlobals);
                Run("SafeScript update and compound operators", TestSafeScriptUpdates);
                Run("SafeScript undefined, typeof and absent properties", TestSafeScriptUndefined);
                Run("SafeScript companion references, bounds and value chains", TestSafeScriptReferences);
                Run("SafeScript translate moves the live anchor", TestSafeScriptTranslate);
                Run("SafeScript members of primitives: a string's length, absent properties, unmodelled members refused", TestSafeScriptPrimitiveMembers);
                Run("SafeScript names the engine's global object owns are refused", TestSafeScriptEngineNames);
                Run("SafeScript a line terminator before a postfix update is not one", TestSafeScriptNewlineBeforeUpdate);
                Run("SafeScript a lookup's weak reference does not keep its companion alive", TestSafeScriptWeakReferenceIsWeak);
                Run("Tick script globals: one store per action activation, read by sibling scripts; the script lookup", TestTickScriptGlobalsLifetime);
                Run("Tick scripted Affordance: typed as getAffordance(), a binding over the action's offers", TestTickScriptedAffordance);
                Run("Tick manager counts active source image sets", TestManagerImageSetCount);
                Run("Tick engine selection draws once over every root condition", TestTickSelection);
                Run("Tick engine caches are lazy and kept by kind", TestTickCaches);
                Run("Tick engine action clock", TestTickActionClock);
                Run("Tick engine Breed queues and names lineage", TestTickBreed);
                Run("Tick engine Transform in place", TestTickTransform);
                Run("Tick engine Breed: a failed birth reports its fault, then its refusal", TestTickBirthErrorOrder);
                Run("Tick engine Move ends and clamps at its target", TestTickMove);
                Run("Tick engine lost ground enters Fall", TestTickLostGround);
                Run("Tick engine: an internal fault ends one companion, reported, and the step goes on", TestTickInternalFault);
                Run("Tick engine: offers are blank as Java's trim judges them", TestTickOfferBlank);
                Run("Tick engine: parity startup adds the start companions without a step", TestTickStartupPriming);
                Run("Tick engine: a start companion whose first behaviour cannot be built is reported and never joins", TestTickStartCannotBuild);
                Run("Tick engine: behaviours that cannot start hand on a bounded number of times, then end the companion", TestTickHandOffBound);
                Run("Tick literals: a hexadecimal floating literal reads as Double.parseDouble reads it", TestTickHexLiterals);
                Run("Tick literals: a literal is trimmed as Java's trim() trims it, and nothing else", TestTickLiteralJavaTrim);
                Run("Tick clock: the host steps on the source's 40 ms wall clock, whatever its timer's period", TestTickClockPacer);
                Run("Tick instant Look and Offset apply at initialisation", TestTickLookAndOffset);
                Run("Tick instant Mute and BringToFront", TestTickMuteAndFront);
                Run("Tick SelfDestruct disposes on its penultimate tick", TestTickSelfDestruct);
                Run("Tick type scale applies as the source's Scaling", TestTickScale);
                Run("Tick environment keeps a window that only touches the work area", TestTickWindowIntersects);
                Run("Tick input press drags, release throws only a dragged companion", TestTickInputDrag);
                Run("Tick input hotspots hold, re-enter and mirror", TestTickInputHotspot);
                Run("Tick input to a companion not active at dispatch: dropped, or told to the parity hook", TestTickInputInactiveTarget);
                Run("Tick motion Fall: velocity, resistance and gravity accumulate as the source's doubles", TestTickMotionFallArithmetic);
                Run("Tick motion Fall: a floor in the 80 px sweep or a wall stops it and ends the fall", TestTickMotionFallStops);
                Run("Tick motion Fall: a floor where two stacked screens meet is passed through", TestTickMotionFallSeparator);
                Run("Tick motion Fall: remainders outlive a re-init, velocities restart", TestTickMotionFallReinit);
                Run("Tick motion Jump: re-aims with the arc each step and truncates toward zero", TestTickMotionJumpAim);
                Run("Tick motion Jump: publishes its velocity before the pose and lands with none", TestTickMotionJumpPose);
                Run("Tick motion Dragged: follows the cursor at its offset, facing left, with the damped foot sway", TestTickMotionDraggedFollows);
                Run("Tick motion Dragged: a 5 px move restarts the clock; the regist time extends on a draw", TestTickMotionDraggedRegist);
                Run("Tick motion Dragged: OffsetType Origin measures from the image centre", TestTickMotionDraggedOrigin);
                Run("Tick motion Dragged: the work area follows the dragged companion", TestTickMotionDraggedWorkArea);
                Run("Tick motion Regist: plays to its last tick, draws a facing, loses the ground; 5 px off ends it", TestTickMotionRegist);
                Run("Tick bordered action: a re-init whose scripted BorderType turns blank keeps the border it had", TestTickBorderKeptOnBlankReinit);
                Run("Tick arrival: a pack's startup behaviour runs once the drop-in's Fall lands", TestTickArrivalBehaviour);
                Run("Tick host faults: a repeated fault is logged three times, then once as suppressed", TestTickFaultThrottle);
                Run("Tick host faults: a changing value is one fault, and one type cannot spend another's distinct limit", TestTickFaultThrottleIdentity);
                Run("Tick motion Turn: faces LookRight and plays only on a change", TestTickMotionTurn);
                Run("Tick motion Turn: without LookRight it flips every tick", TestTickMotionTurnFlips);
                Run("Tick motion Turn: an instance that has turned plays again when re-initialised", TestTickMotionTurnReinit);
                Run("Tick motion MoveWithTurn: the last variant is the turn", TestTickMotionMoveWithTurn);
                Run("Tick motion Broadcast: the deprecated aliases run as their bases", TestTickMotionBroadcast);
                Run("Tick motion BreedMove: breeds after each BornInterval step, never while turning", TestTickMotionBreedMove);
                Run("Tick motion BreedJump: breeds at its new anchor each BornInterval step, capped as Breed is", TestTickMotionBreedJump);
                Run("Tick motion BreedFall: breeds as it falls, under the Breeding toggle", TestTickMotionBreedFall);
                Run("Tick motion Breed variants: BornCount or BornInterval below 1 cannot start", TestTickMotionBreedValidation);
                Run("Tick host refusals: refused births reach the app's log through a throttle keyed by type and reason", TestTickBirthRefusalsThrottled);
                Run("Tick host refusals: a refusal's count stops at its last logged repeat, and each type keeps its own", TestTickRefusalCountSaturates);
                Run("Tick social ScanMove: picks the first offering companion in manager order, once, and reserves nothing", TestTickSocialScanMoveFirst);
                Run("Tick social ScanMove: exact arrival enters its Behavior, then the target's TargetBehavior, then TargetLook", TestTickSocialScanMoveArrival);
                Run("Tick social ScanMove: a missing name is reported and leaves its companion as it was", TestTickSocialScanMoveMissing);
                Run("Tick social ScanMove: ends when its target stops offering", TestTickSocialScanMoveLost);
                Run("Tick social ScanJump: jumps at its target with the arc and lands within one step", TestTickSocialScanJump);
                Run("Tick social ScanJump: ends when its target stops offering", TestTickSocialScanJumpLost);
                Run("Tick social ScanInteract: rescans when its target stops offering and faces the new one", TestTickSocialScanInteractReacquire);
                Run("Tick social ScanInteract: on its last tick a non-blank Behavior enters both; a blank one blocks the target's", TestTickSocialScanInteractEnd);
                Run("Tick social ScanInteract: Condition and Duration end it (policy:scaninteract-precedence)", TestTickSocialScanInteractPolicy);
                Run("Tick social Interact: holds while two or more companions share its anchor", TestTickSocialInteract);
                Run("Tick social fallback: a turned-off arrival or Interact behaviour falls in labelled fallback, ahead of partner", TestTickSocialFallbackCause);
                Run("Tick social ComplexMove: Characteristics split exactly; it breeds (not while turning) and scans as named", TestTickSocialComplexMove);
                Run("Tick social ComplexMove: arrival is guarded when scanning is off (policy:complexmove-guarded)", TestTickSocialComplexMovePolicy);
                Run("Tick social ComplexMove: scanning, it ends when its target stops offering", TestTickSocialComplexMoveLost);
                Run("Tick social ComplexJump: scanning it lands on its target; plain, it jumps and breeds", TestTickSocialComplexJump);
                Run("Tick social ComplexJump: scanning, it ends when its target stops offering", TestTickSocialComplexJumpLost);
                Run("Tick windows WalkWithIE: carries the window by the exact grip at its lower corner, both facings", TestTickWindowsWalkCarries);
                Run("Tick windows WalkWithIE: a grip 1 px off, or the window gone, loses the ground", TestTickWindowsWalkLosesGround);
                Run("Tick windows switch: off, the animation plays and no window moves; Throwing off ends the action", TestTickWindowsSwitchOff);
                Run("Tick windows FallWithIE: the window falls with the companion", TestTickWindowsFallCarries);
                Run("Tick windows JumpWithIE: the window jumps with the companion", TestTickWindowsJumpCarries);
                Run("Tick windows ThrowIE: moves the window by facing-signed InitialVX and InitialVY + int(age * Gravity)", TestTickWindowsThrow);
                Run("Tick windows MinimizeIE: minimises at the end of its animation, standing anywhere", TestTickWindowsMinimize);
                Run("Tick windows desktop: found only shown, not minimised and on the screen; a move shows at the next step", TestTickWindowsDesktopModel);
                Run("Tick windows title rules: blacklist wins, whitelist admits, blacklist-only admits the rest, neither admits none", TestTickWindowsTitleRules);
                Run("Tick windows walk: the first eligible window in z-order; a maximised one ends the walk", TestTickWindowsWalkOrder);
                Run("Tick windows safety: each refused kind of window is refused", TestTickWindowsSafety);
                Run("Tick windows safety clamp: a moved or thrown window stays inside its work area", TestTickWindowsClamp);
                Run("Tick sound apply: a pose's clip starts when not running, and again once finished while the pose names it", TestTickSoundApply);
                Run("Tick sound apply: one clip is shared by every companion naming it; another volume is another clip", TestTickSoundShared);
                Run("Tick sound apply: the current type's Sounds setting gates it; a transformed companion plays its applied pose's clip", TestTickSoundSettingAndTransform);
                Run("Tick sound Mute: a named Sound stops the initiator's running clips by prefix, at any volume, wherever they play", TestTickSoundMuteNamed);
                Run("Tick sound Mute: no Sound stops every clip of every type, only while the initiator's sounds are on", TestTickSoundMuteAll);
                Run("Tick engine: a string parameter read as a Number is told once per (type, parameter), outside the observer", TestTickNonStringRead);
                Run("Tick Mute read: selection is the incoming definition object, never the own one", TestTickMuteReadIncoming);
                Run("Tick Mute read: the activation is the Mute action, owned by the holding type in the retained state", TestTickMuteReadActivation);
                Run("Tick Mute read: a local is reported Local, not absent", TestTickMuteReadLocal);
                Run("Tick Mute read: a Sounds-off local null is observed once with no event", TestTickMuteReadLocalNullSoundsOff);
                Run("Tick Mute read: every read reaches the observer once, a Sounds-off null through the no-event site", TestTickMuteReadEveryBranch);
                Run("Tick Mute read: the kind is taken before display coercion", TestTickMuteReadKind);
                Run("Tick Mute read: a self-referencing Sound read is Faulted", TestTickMuteReadFaulted);
                Run("Tick Mute read: observing adds no evaluation, exact draw count", TestTickMuteReadDraws);
                Run("Tick Mute read: an observation exception is a provenance defect and never reaches the engine", TestTickMuteReadObservationFault);
                Run("Tick Mute read: an exception from the engine's own read is not caught by observation", TestTickMuteReadEngineThrow);
                Run("Tick sound volume: decibels of gain, read from the pose, clamped to the control's range", TestTickSoundVolume);
                Run("Tick settings store: a per-type choice survives a restart, a merge and a save that could not read the file", TestTickSettingsPersist);
                Run("Tick settings defaults: lifecycle on, window actions off, a toggle its header default, anything else off", TestTickSettingsDefaults);
                Run("Tick settings toggles: a turned-off toggle keeps its behaviour from being chosen or entered", TestTickSettingsToggleOff);
                Run("Tick pane rows: a clock spelled with CDATA, a character reference or a space in its tag is the tick clock", TestTickClockSpellings);
                Run("Tick settings transform: a transformed companion reads its new type's switches", TestTickSettingsTransform);
                Run("Tick settings retained state: a root candidate is filtered by the companion's current type's switches", TestTickSettingsRetainedRoot);
                Run("Tick settings retained state: a next-list candidate is filtered by the companion's current type's switches", TestTickSettingsRetainedNext);
                Run("Tick settings fallback: a turned-off behaviour entered by name falls in labelled fallback, an enabled one forced", TestTickSettingsFallbackCause);
                Run("Tick hotspot receiver: L2 retained, Beta.H enabled, builds through the holding type", TestTickReceiverL2);
                Run("Tick hotspot receiver: L3 retained, Beta.H absent, drags through the holding type", TestTickReceiverL3);
                Run("Tick hotspot receiver: L4 retained, Beta.H switched off, drags through the holding type", TestTickReceiverL4);
                Run("Tick hotspot receiver: controls L0, L1 and L5 are the same under every receiver mutant", TestTickReceiverControls);
                Run("Tick settings rows: the pane offers only what the type uses", TestTickSettingsRows);
                Run("Tick packs resolution: a member key resolves inside its own pack, never another pack's", TestTickPacksResolveInScope);
                Run("Tick packs fallback: a missing member keeps the current type, one diagnostic per (type, reference)", TestTickPacksFallback);
                Run("Tick packs resolver: the host stages an unknown member once, from the asker's pack only", TestTickPacksResolver);
                Run("Tick packs reinstall: a reference that failed while its member was uninstalled resolves once the installed companions change", TestTickPacksReinstall);
                Run("Pack members: a main card lists every other folder naming its pack, two copies as two rows", TestPackMembersFound);
                Run("Tick packs conflict: a second type claiming a held member key never replaces the first, and is reported once", TestTickPacksReferenceConflict);
                Run("Tick packs startup: the startup member and behaviour, and the egg preference only for an egg", TestTickPacksStartPlan);
                Run("Tick packs index: library first, then folder order; a duplicate is reported and never wins", TestTickPacksIndex);
                Run("Tick packs validator: one main, unique keys, references, one transparency, an egg that hatches", TestTickPacksValidator);
                Run("Tick packs settings: Arrive as an egg defaults on and a turned-off one survives saves", TestTickPacksEggPreference);
                Run("Tick studio reachability: route, runs, composite and hotspot edges reach what the runtime runs", TestTickStudioStructuralEdges);
                Run("Tick studio reachability: a zero-weight selection is listed and never followed", TestTickStudioZeroWeight);
                Run("Tick studio reachability: a next-list entry continues with its root namesake's list", TestTickStudioNextContinuation);
                Run("Tick studio reachability: Fall, Dragged, Thrown and this member's startup behaviour are roots", TestTickStudioEngineRoots);
                Run("Tick studio reachability: a literal behaviour name an action or binding sets is an edge", TestTickStudioNamedBehaviours);
                Run("Tick geometry: a pose's own anchor and size make the bounds, mirrored as the source mirrors an image", TestTickGeometryBounds);
                Run("Tick geometry: a scale makes a pose's anchor and sizes round(v * s) with halves up, and a whole cell the sprite store's", TestTickGeometryScale);
                Run("Tick geometry: the off-screen drop-in tests the pose image's edges, not the cell's", TestTickGeometryOffScreen);
                Run("Tick geometry: a right-facing hotspot mirrors across the pose image's width, pressed and held", TestTickGeometryHotspot);
                Run("Tick geometry: Dragged's Origin offset reads the image the last pose set, facing and all", TestTickGeometryDragged);
                Run("Tick geometry: Regist's Origin offset reads the last pose's anchor", TestTickGeometryRegist);
                // One group per scanner vector, "Parity scan vector NAME" (ParityScanTests.cs).
                RunParityScanGroups();
                RunParityTracePathGroups();
                // F-A31: the trace writer's motion memory forgets companions that left (ParityMotionTests.cs).
                RunParityMotionGroups();
                // F-A30: a retired preview's record goes only when nothing of it is left (TickRetiredPreviewsTests.cs).
                RunTickRetiredPreviewGroups();
                // F-A28, F-A29: the parity run's starter-namespace and dpiScale admission rules (ParityScenarioRulesTests.cs).
                RunParityScenarioRuleGroups();
                // policy:birth-cap's write-recorded limit and birth decision, one group per check (TickPolicyTests.cs).
                RunTickPolicyGroups();
            }
            finally
            {
                try { Directory.Delete(_testRoot, true); }
                catch { }
            }
        }

        private static int ReportResult()
        {
            if (Failures.Count == 0)
            {
                Console.WriteLine(
                    "PASS: " + _groups.ToString(CultureInfo.InvariantCulture) +
                    " DesktopAICompanion core regression groups.");
                return 0;
            }

            Console.Error.WriteLine(
                "FAIL: " + Failures.Count.ToString(CultureInfo.InvariantCulture) +
                " regression group(s).");
            foreach (string failure in Failures)
                Console.Error.WriteLine("  " + failure);
            return 1;
        }

        // Counted rather than hardcoded: the literal in the summary line had drifted five groups
        // behind reality, so it reported 26 while 31 groups ran.
        private static int _groups;

        private static void Run(string name, Action test)
        {
            _groups++;
            try
            {
                test();
                Console.WriteLine("PASS: " + name);
            }
            catch (Exception exception)
            {
                Failures.Add(name + ": " + exception.Message);
            }
        }

        private static void TestInstalledLayouts()
        {
            string local = NewDirectory("paths-installed", "Local");
            // The PRE-RENAME literal on purpose. This asserts the probe for the old pre-MSI install root,
            // %LOCALAPPDATA%\DesktopPet, which is a fixed historical location and does not move with the
            // product name. Renaming it here would also make it collide with the new data root, so the test
            // would pass while asserting something else entirely.
            string legacyExe = Path.Combine(local, "DesktopPet");
            string msiExe = Path.Combine(local, "Programs", AppPaths.ProductName);

            AppPathLayout legacy = AppPaths.Resolve(
                legacyExe + Path.DirectorySeparatorChar, local, null, false);
            AssertTrue(legacy.IsInstalled, "Legacy install root was not recognized.");
            AssertFalse(legacy.IsPortable, "Legacy install root was classified as portable.");
            AssertPathEqual(Path.Combine(local, "DesktopAICompanion"), legacy.DataRoot);

            AppPathLayout msi = AppPaths.Resolve(
                msiExe.ToUpperInvariant(), local, null, false);
            AssertTrue(msi.IsInstalled, "MSI install root was not recognized.");
            AssertPathEqual(Path.Combine(local, "DesktopAICompanion"), msi.DataRoot);

            AppPathLayout looseCopy = AppPaths.Resolve(
                Path.Combine(local, "DesktopAICompanion-copy"), local, null, false);
            AssertFalse(looseCopy.IsInstalled, "A similarly named loose copy was treated as installed.");
            AssertPathEqual(Path.Combine(local, "DesktopAICompanion-copy", "data"), looseCopy.DataRoot);
        }

        private static void TestPortableMarkerAndOverride()
        {
            string local = NewDirectory("paths-portable", "Local");
            string installedExe = Path.Combine(local, "Programs", AppPaths.ProductName);
            AppPathLayout marker = AppPaths.Resolve(installedExe, local, null, true);
            AssertTrue(marker.IsPortable, "Portable marker did not override install-location detection.");
            AssertPathEqual(Path.Combine(installedExe, "data"), marker.DataRoot);

            string customRoot = NewDirectory("paths-portable", "IsolatedData");
            AppPathLayout overridden = AppPaths.Resolve(
                installedExe, local, customRoot + Path.DirectorySeparatorChar, false);
            AssertTrue(overridden.IsInstalled, "A data override unexpectedly changed product mode.");
            AssertTrue(overridden.IsDataRootOverridden,
                "The explicit data-root override was not recorded.");
            AssertPathEqual(customRoot, overridden.DataRoot);

            AssertThrows<ArgumentException>(
                delegate { AppPaths.Resolve(installedExe, local, "relative-data", false); },
                "A relative data-root override was accepted.");
            AssertThrows<ArgumentException>(
                delegate { AppPaths.Resolve(installedExe, local, "C:relative-data", false); },
                "A drive-relative data-root override was accepted.");
            AssertThrows<ArgumentException>(
                delegate
                {
                    AppPaths.Resolve(
                        installedExe,
                        local,
                        Path.DirectorySeparatorChar + "root-relative-data",
                        false);
                },
                "A current-drive-rooted data-root override was accepted.");
            AssertThrows<ArgumentException>(
                delegate
                {
                    new AppSettingsStore(
                        "C:relative-settings.json",
                        null);
                },
                "The settings store accepted a drive-relative output path.");
            AssertThrows<ArgumentException>(
                delegate
                {
                    new AppSettingsStore(
                        Path.DirectorySeparatorChar + "root-relative-settings.json",
                        null);
                },
                "The settings store accepted a current-drive-rooted output path.");
            // TestBoundedDataMigration ran here until 2026-09-30. It pinned AppPaths.TryMigrateFilesOnce, a
            // roaming-root copy utility whose only production entry (PrepareFortunesDirectory) nothing called;
            // both went together rather than keeping ~200 lines green for a test alone (F357).
        }

        private static void TestCurrentDirectoryIndependence()
        {
            string original = Environment.CurrentDirectory;
            string firstCwd = NewDirectory("paths-cwd", "one");
            string secondCwd = NewDirectory("paths-cwd", "two");
            string local = NewDirectory("paths-cwd", "Local");
            string executable = NewDirectory("paths-cwd", "Application");

            try
            {
                Environment.CurrentDirectory = firstCwd;
                AppPathLayout first = AppPaths.Resolve(executable, local, null, false);
                Environment.CurrentDirectory = secondCwd;
                AppPathLayout second = AppPaths.Resolve(executable, local, null, false);

                AssertPathEqual(first.ExecutableDirectory, second.ExecutableDirectory);
                AssertPathEqual(first.DataRoot, second.DataRoot);

                // Exercise the resolver with private directory names in both policy states.
                IList<string> legacy = AppPaths.ResolveLegacySettingsFiles(true, executable, local);
                AssertEqual(2, legacy.Count, "The enabled resolver did not yield exactly its two anchored candidates.");
                AssertPathEqual(Path.Combine(executable, "DesktopPet.config"), legacy[0]);
                AssertPathEqual(Path.Combine(local, "DesktopPet", "DesktopPet.config"), legacy[1]);
                AssertEqual(0, AppPaths.ResolveLegacySettingsFiles(false, executable, local).Count,
                    "An overridden layout must have no legacy candidates.");

                IList<string> current = AppPaths.LegacySettingsFiles;
                if (AppPaths.IsDataRootOverridden)
                {
                    AssertEqual(0, current.Count, "The live getter must return no candidates with a data-root override.");
                    // Inspect the same process anchors the enabled getter uses. This only forms path strings.
                    current = AppPaths.ResolveLegacySettingsFiles(true);
                }
                string localAppData = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                AssertEqual(2, current.Count, "The process lookup did not yield exactly its two anchored candidates.");
                AssertPathEqual(Path.Combine(AppPaths.ExecutableDirectory, "DesktopPet.config"), current[0]);
                AssertPathEqual(Path.Combine(localAppData, "DesktopPet", "DesktopPet.config"), current[1]);
            }
            finally
            {
                Environment.CurrentDirectory = original;
            }
        }

        private static void TestFreshDefaultsAndClamps()
        {
            string directory = NewDirectory("settings-defaults");
            string path = Path.Combine(directory, "settings.json");
            var store = new AppSettingsStore(path, new string[0]);
            AppSettingsDocument fresh = store.Load();

            AssertEqual(0.3, fresh.Volume, "Fresh volume was not exactly 0.3.");
            AssertEqual(1, fresh.ScaleLevel, "Fresh scale level was not 1.");
            AssertEqual(1, fresh.AutoStartPets, "Fresh pet count was not 1.");
            AssertEqual(6, fresh.SpeechDurationSeconds, "Fresh speech duration was not 6.");
            AssertTrue(File.Exists(path), "Fresh settings were not persisted.");

            fresh.Volume = double.NaN;
            fresh.ScaleLevel = 99;
            fresh.AutoStartPets = 99;
            fresh.SpeechDurationSeconds = 99;
            AssertTrue(store.Save(fresh), "Clamped settings could not be saved.");

            AppSettingsDocument high = new AppSettingsStore(path, null).Load();
            AssertEqual(0.3, high.Volume, "NaN volume did not return to 0.3.");
            AssertEqual(3, high.ScaleLevel, "Scale upper clamp failed.");
            AssertEqual(16, high.AutoStartPets, "Pet-count upper clamp failed.");
            AssertEqual(30, high.SpeechDurationSeconds, "Speech-duration upper clamp failed.");

            high.Volume = -10.0;
            high.ScaleLevel = -10;
            high.AutoStartPets = -10;
            high.SpeechDurationSeconds = -10;
            AssertTrue(store.Save(high), "Lower-bound settings could not be saved.");

            AppSettingsDocument low = new AppSettingsStore(path, null).Load();
            AssertEqual(0.0, low.Volume, "Volume lower clamp failed.");
            AssertEqual(1, low.ScaleLevel, "Scale lower clamp failed.");
            AssertEqual(1, low.AutoStartPets, "Pet-count lower clamp failed.");
            AssertEqual(2, low.SpeechDurationSeconds, "Speech-duration lower clamp failed.");
        }

        /// <summary>
        /// N-audit-1106-051: both forms used to be 0.3 ("0.3" and "30"), which is also the default the importer starts
        /// from, so an importer that never read Volume at all passed this group (the vacuity F384 fixed for backup
        /// recovery). 0.55 is no default, so dropping the Volume import or the percentage division changes the number.
        /// </summary>
        private static void TestLegacyVolumeMigration()
        {
            AssertLegacyVolume("0.55", 0.55, "normalized");
            AssertLegacyVolume("55", 0.55, "percentage");
        }

        private static void AssertLegacyVolume(string persisted, double expected, string suffix)
        {
            string directory = NewDirectory("settings-legacy-" + suffix);
            string legacy = Path.Combine(directory, "DesktopAICompanion.config");
            string current = Path.Combine(directory, "settings.json");
            File.WriteAllText(
                legacy,
                "<configuration><appSettings><add key=\"Volume\" value=\"" +
                persisted +
                "\"/><add key=\"Scale\" value=\"3\"/><add key=\"AutostartPets\" value=\"99\"/>" +
                "</appSettings></configuration>",
                new UTF8Encoding(false));

            AppSettingsDocument migrated =
                new AppSettingsStore(current, new[] { legacy }).Load();
            AssertEqual(expected, migrated.Volume, "Legacy " + suffix + " volume migrated incorrectly.");
            AssertEqual(3, migrated.ScaleLevel, "Legacy scale did not migrate.");
            AssertEqual(16, migrated.AutoStartPets, "Migrated pet count was not clamped.");
        }

        private static void TestOneTimeMigration()
        {
            string directory = NewDirectory("settings-one-time");
            string legacy = Path.Combine(directory, "user.config");
            string current = Path.Combine(directory, "settings.json");
            // A non-default legacy volume (N-audit-1106-051): with "30" the expected 0.3 was also the fresh default, so
            // a store that never read userSettings (user.config) imported nothing, fell back to defaults and passed.
            WriteLegacyUserSettings(legacy, "Volume", "55");

            AppSettingsDocument first =
                new AppSettingsStore(current, new[] { legacy }).Load();
            AssertEqual(0.55, first.Volume, "Initial user.config migration failed (0.3 would mean nothing was imported).");

            WriteLegacyUserSettings(legacy, "Volume", "80");
            AppSettingsDocument second =
                new AppSettingsStore(current, new[] { legacy }).Load();
            AssertEqual(0.55, second.Volume, "Legacy settings were re-imported over settings.json.");
        }

        private static void TestAtomicBackup()
        {
            string directory = NewDirectory("settings-backup");
            string path = Path.Combine(directory, "settings.json");
            var store = new AppSettingsStore(path, null);
            AppSettingsDocument settings = store.Load();
            settings.Volume = 0.7;
            AssertTrue(store.Save(settings), "Second atomic write failed.");
            AssertTrue(File.Exists(store.BackupPath), "Atomic replace did not create a backup.");

            JsonNode primary = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            JsonNode backup = JsonNode.Parse(File.ReadAllText(store.BackupPath, Encoding.UTF8));
            AssertEqual(0.7, (double)primary["volume"], "Primary did not contain the new value.");
            AssertEqual(0.3, (double)backup["volume"], "Backup did not contain the previous value.");
            AssertEqual(0, Directory.GetFiles(directory, "*.tmp").Length, "A temporary file was left behind.");
        }

        private static void TestCorruptPrimaryRecovery()
        {
            string directory = NewDirectory("settings-recovery");
            string path = Path.Combine(directory, "settings.json");
            var originalStore = new AppSettingsStore(path, null);
            AppSettingsDocument settings = originalStore.Load();
            settings.Volume = 0.8;
            AssertTrue(originalStore.Save(settings), "Could not create recovery backup.");
            // A SECOND save, so the backup holds a NON-DEFAULT value. After one save the .bak holds the
            // defaults document the first Load wrote (volume 0.3), and 0.3 is also exactly what a store
            // that never consults its backup falls back to -- so every assertion in this group passed
            // identically on a store with the backup read deleted (F384). With 0.8 in the .bak and 0.9 in
            // the primary, "restored from the backup" and "reset to defaults" are different numbers.
            settings.Volume = 0.9;
            AssertTrue(originalStore.Save(settings), "Could not move a non-default value into the backup.");
            AssertEqual(
                0.8,
                (double)JsonNode.Parse(File.ReadAllText(originalStore.BackupPath, Encoding.UTF8))["volume"],
                "WITNESS: the backup does not hold the non-default previous value, so recovery could not be told from a reset.");

            const string corrupt = "{";
            File.WriteAllText(path, corrupt, new UTF8Encoding(false));
            byte[] corruptBytes = File.ReadAllBytes(path);
            byte[] goodBackup = File.ReadAllBytes(originalStore.BackupPath);
            settings.Volume = 0.6;
            Console.WriteLine("WITNESS: C22 attempting two stale saves against an unreadable primary.");
            for (int attempt = 0; attempt < 2; attempt++)
            {
                AssertTrue(!originalStore.Save(settings) &&
                    corruptBytes.AsSpan().SequenceEqual(File.ReadAllBytes(path)) &&
                    goodBackup.AsSpan().SequenceEqual(File.ReadAllBytes(originalStore.BackupPath)) &&
                    Directory.GetFiles(directory, "settings.corrupt-*.json").Length == 0,
                    "C22_UNREADABLE_SAVE: each save must refuse and preserve both files for Load.");
            }
            var recoveryStore = new AppSettingsStore(path, null);
            AppSettingsDocument recovered = recoveryStore.Load();

            AssertEqual(0.8, recovered.Volume,
                "The previous valid backup was not recovered (0.3 would mean the store fell back to defaults).");
            AssertTrue(
                !string.IsNullOrEmpty(recoveryStore.LastRecoveryFile) &&
                File.Exists(recoveryStore.LastRecoveryFile),
                "The corrupt primary was not preserved.");
            AssertEqual(
                corrupt,
                File.ReadAllText(recoveryStore.LastRecoveryFile, Encoding.UTF8),
                "The preserved corrupt file changed.");
            AssertEqual(
                0.8,
                (double)JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))["volume"],
                "The recovered primary does not match the backup.");
            // The rewrite after PreserveCorruptPrimary is a File.Move onto a missing primary, which must
            // leave the .bak it restored from intact.
            AssertEqual(
                0.8,
                (double)JsonNode.Parse(File.ReadAllText(recoveryStore.BackupPath, Encoding.UTF8))["volume"],
                "Recovery destroyed the backup it restored from.");
            AssertTrue(Directory.GetFiles(directory, "settings.corrupt-*.json").Length == 1 &&
                goodBackup.AsSpan().SequenceEqual(File.ReadAllBytes(recoveryStore.BackupPath)),
                "C22_EXPLICIT_RECOVERY: Load must preserve exactly one corrupt copy and the original backup bytes.");
            Console.WriteLine("WITNESS: C22 explicit Load restored the backup after both refusals.");
        }

        /// <summary>
        /// N-audit-1106-032: an unreadable settings.json was replaced by the backup or by the DEFAULTS and nobody was
        /// told; LastLoadWarning stayed null on that path and LastRecoveryFile was read only here. The store now says
        /// what replaced the file and where it was kept (LastRecoveryNotice), and leaves LastLoadWarning, whose startup
        /// box says changes may not be saved, alone. Both ways out are asserted, because a notice written on one branch
        /// only is the shape a refactor of LoadCore would leave.
        /// </summary>
        private static void TestCorruptPrimaryRecoveryNotice()
        {
            const string corrupt = "{ this is not valid json";

            string cleanDirectory = NewDirectory("settings-notice-clean");
            var cleanStore = new AppSettingsStore(Path.Combine(cleanDirectory, "settings.json"), null);
            cleanStore.Load();
            AssertTrue(
                string.IsNullOrEmpty(cleanStore.LastRecoveryNotice),
                "Recovery notice: a first-run load with no settings file at all produced one.");

            // Backup path: a valid backup replaces the unreadable primary.
            string directory = NewDirectory("settings-notice-backup");
            string path = Path.Combine(directory, "settings.json");
            var writer = new AppSettingsStore(path, null);
            AppSettingsDocument settings = writer.Load();
            settings.Volume = 0.8;
            AssertTrue(writer.Save(settings), "Could not create the backup for the notice check.");
            File.WriteAllText(path, corrupt, new UTF8Encoding(false));
            var fromBackup = new AppSettingsStore(path, null);
            fromBackup.Load();
            string notice = fromBackup.LastRecoveryNotice ?? "";
            AssertTrue(
                notice.Length > 0 && notice.Contains("backup") &&
                !string.IsNullOrEmpty(fromBackup.LastRecoveryFile) && notice.Contains(fromBackup.LastRecoveryFile),
                "Recovery notice: a corrupt primary restored from the backup said nothing, or did not name the kept file: " + notice);
            AssertTrue(
                string.IsNullOrEmpty(fromBackup.LastLoadWarning),
                "Recovery notice: a recovered load raised the storage-unavailable warning instead of its own notice.");

            // Defaults path: no backup, no legacy file, so the session starts from the defaults.
            string bareDirectory = NewDirectory("settings-notice-defaults");
            string barePath = Path.Combine(bareDirectory, "settings.json");
            File.WriteAllText(barePath, corrupt, new UTF8Encoding(false));
            var fromDefaults = new AppSettingsStore(barePath, null);
            AppSettingsDocument reset = fromDefaults.Load();
            AssertEqual(0.3, reset.Volume, "WITNESS: the corrupt primary with no backup did not fall back to the defaults.");
            string resetNotice = fromDefaults.LastRecoveryNotice ?? "";
            AssertTrue(
                resetNotice.Contains("default settings") &&
                !string.IsNullOrEmpty(fromDefaults.LastRecoveryFile) && resetNotice.Contains(fromDefaults.LastRecoveryFile),
                "Recovery notice: a corrupt primary reset to DEFAULTS said nothing, or did not name the kept file: " + resetNotice);
        }

        /// <summary>
        /// N-audit-1106-256: the future-schema warning told the user to move "the file" aside and named settings.json
        /// only. Every save by the newer build rotates its previous document into settings.json.bak, so a user who
        /// followed the advice reached the backup read, the same read-only session, and a warning naming a file that
        /// was gone. Built the way the user meets it: settings.json moved aside, a newer-schema settings.json.bak left.
        /// </summary>
        private static void TestFutureSchemaAdviceNamesBackup()
        {
            string directory = NewDirectory("settings-future-advice");
            string path = Path.Combine(directory, "settings.json");
            File.WriteAllText(
                path + ".bak",
                "{\r\n  \"schemaVersion\": 99,\r\n  \"volume\": 0.7\r\n}",
                new UTF8Encoding(false));
            var store = new AppSettingsStore(path, null);
            AppSettingsDocument loaded = store.Load();
            AssertEqual(99, loaded.SchemaVersion, "WITNESS: the newer-schema backup was not the document read.");
            string warning = store.LastLoadWarning ?? "";
            AssertTrue(
                warning.Contains(store.BackupPath) && warning.Contains(path),
                "Future-schema advice: the warning does not name both settings files, so moving the one it names changes nothing: " + warning);
        }

        private static void TestFutureSchemaPreservation()
        {
            string directory = NewDirectory("settings-future");
            string path = Path.Combine(directory, "settings.json");
            const string future =
                "{\r\n  \"schemaVersion\": 99,\r\n  \"volume\": 0.7,\r\n" +
                "  \"scaleLevel\": 2,\r\n  \"futureOnly\": { \"keep\": true }\r\n}";
            byte[] original = new UTF8Encoding(false).GetBytes(future);
            File.WriteAllBytes(path, original);

            var store = new AppSettingsStore(path, null);
            AppSettingsDocument loaded = store.Load();
            AssertEqual(99, loaded.SchemaVersion, "Future schema version was changed in memory.");
            AssertEqual(0.7, loaded.Volume, "Known future-schema fields were not read.");
            AssertTrue(
                string.IsNullOrEmpty(store.LastRecoveryFile),
                "A future schema was incorrectly preserved as corrupt.");
            AssertBytesEqual(original, File.ReadAllBytes(path), "Loading rewrote the future settings file.");

            loaded.Volume = 0.2;
            AssertFalse(store.Save(loaded), "A future-schema settings document was overwritten.");
            AssertBytesEqual(original, File.ReadAllBytes(path), "Saving rewrote the future settings file.");

            var unloadedStore = new AppSettingsStore(path, null);
            AssertFalse(
                unloadedStore.Save(AppSettingsDocument.CreateDefault()),
                "Save-before-load overwrote an on-disk future schema.");
            AssertBytesEqual(original, File.ReadAllBytes(path), "Save-before-load changed the future file.");

            string mergePath = Path.Combine(directory, "settings-merge.json");
            File.WriteAllText(
                mergePath,
                "{\n" +
                "  \"schemaVersion\": 1,\n" +
                "  \"volume\": 0.3,\n" +
                "  \"scaleLevel\": 1,\n" +
                "  \"autoStartCompanions\": 1,\n" +
                "  \"multiScreen\": false,\n" +
                "  \"windowForeground\": false,\n" +
                "  \"stealTaskbarFocus\": false,\n" +
                "  \"speechEnabled\": true,\n" +
                "  \"speechDurationSeconds\": 6,\n" +
                "  \"xml\": \"\",\n" +
                "  \"images\": \"\",\n" +
                "  \"icon\": \"\",\n" +
                "  \"futureSameSchema\": { \"keep\": true }\n" +
                "}",
                new UTF8Encoding(false));

            var firstStore = new AppSettingsStore(mergePath, null);
            var secondStore = new AppSettingsStore(mergePath, null);
            AppSettingsDocument first = firstStore.Load();
            AppSettingsDocument second = secondStore.Load();
            first.Volume = 0.6;
            AssertTrue(firstStore.Save(first), "First stale-snapshot settings save failed.");
            second.SpeechEnabled = false;
            AssertTrue(secondStore.Save(second), "Second stale-snapshot settings save failed.");

            JsonNode merged = JsonNode.Parse(File.ReadAllText(mergePath, Encoding.UTF8));
            AssertEqual(0.6, (double)merged["volume"],
                "A stale settings save lost another process's volume change.");
            AssertFalse((bool)merged["speechEnabled"],
                "The stale settings writer did not save its own change.");
            AssertTrue((bool)merged["futureSameSchema"]["keep"],
                "A same-schema unknown settings field was discarded.");
        }

        private static void TestSettingsPetMixMigration()
        {
            string directory = NewDirectory("settings-petmix-migrate");
            string path = Path.Combine(directory, "settings.json");
            // A schema-v1 doc with a legacy scalar count and blob and NO companion-mix list.
            //
            // The key is spelled with the CURRENT name deliberately. A historically accurate v1 file would
            // say "autoStartPets", but no such file can reach a 1.0.0 install: the product moved to a new
            // data root at the same time it renamed its settings keys, so nothing on disk is both v1-shaped
            // and readable. What is still worth testing, and what this covers, is the SHAPE migration --
            // a scalar count becoming a one-entry mix keyed to the active ("") companion, and the legacy
            // XML blob surviving. Renaming the key here does not weaken that; pointing it at a key the
            // deserialiser no longer binds would just make the test pass vacuously with a count of 0.
            File.WriteAllText(
                path,
                "{\n" +
                "  \"schemaVersion\": 1,\n" +
                "  \"volume\": 0.3,\n" +
                "  \"scaleLevel\": 1,\n" +
                "  \"autoStartCompanions\": 3,\n" +
                "  \"speechDurationSeconds\": 6,\n" +
                "  \"xml\": \"legacy-blob\"\n" +
                "}",
                new UTF8Encoding(false));

            AppSettingsDocument migrated = new AppSettingsStore(path, null).Load();
            AssertEqual(2, migrated.SchemaVersion, "A v1 doc was not upgraded to schema 2.");
            AssertTrue(migrated.Pets != null && migrated.Pets.Count == 1,
                "v1 migration did not seed a single pet-mix entry.");
            AssertTrue(migrated.Pets[0].Id == "" && migrated.Pets[0].Count == 3,
                "v1 migration did not carry the legacy count onto the active ('') pet.");
            AssertEqual("legacy-blob", migrated.Xml, "v1 migration lost the legacy pet XML.");

            JsonNode onDisk = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            AssertEqual(2, (int)onDisk["schemaVersion"], "The upgraded schema version was not persisted.");
            AssertTrue(onDisk["companions"] is JsonArray, "The migrated pets array was not written to disk.");
        }

        private static void TestSettingsPetMixValidation()
        {
            string directory = NewDirectory("settings-petmix-validate");
            string path = Path.Combine(directory, "settings.json");
            var store = new AppSettingsStore(path, new string[0]);
            AppSettingsDocument doc = store.Load();

            doc.Pets = new List<CompanionCountEntry>
            {
                new CompanionCountEntry { Id = "pink_sheep", Count = 2 },
                new CompanionCountEntry { Id = "pink_sheep", Count = 3 },          // dupe -> summed to 5
                new CompanionCountEntry { Id = "../evil", Count = 1 },             // path separator -> dropped
                new CompanionCountEntry { Id = "", Count = 0 },                    // floor to 1, "" kept
                null,                                                         // dropped
                new CompanionCountEntry { Id = new string('x', 200), Count = 1 },  // over-long id -> dropped
                // A preview pet's synthetic registry id, which must never reach this list in the first
                // place (transient types are excluded from the on-screen mix). This is the second line of
                // defence: the ':' makes it fail IsAcceptablePetId, so even a leak upstream cannot leave a
                // dead id in the startup mix, where it would silently cost the user a pet on next launch.
                new CompanionCountEntry { Id = "preview:abc123", Count = 1 }
            };
            AssertTrue(store.Save(doc), "Pet-mix validation doc could not be saved.");

            AppSettingsDocument reloaded = new AppSettingsStore(path, null).Load();
            AssertTrue(reloaded.Pets.Count == 2, "Pet-mix was not deduped/filtered to two entries.");
            foreach (CompanionCountEntry entry in reloaded.Pets)
                AssertTrue(entry.Id.IndexOf(':') < 0,
                    "A synthetic preview id survived pet-mix validation and would be spawned at startup.");
            AssertTrue(reloaded.Pets[0].Id == "pink_sheep" && reloaded.Pets[0].Count == 5,
                "Duplicate ids were not summed.");
            AssertTrue(reloaded.Pets[1].Id == "" && reloaded.Pets[1].Count == 1,
                "The active ('') entry with a zero count was not kept and floored to 1.");

            // Running-total cap across all types.
            var capStore = new AppSettingsStore(path, null);
            AppSettingsDocument cap = capStore.Load();
            cap.Pets = new List<CompanionCountEntry>
            {
                new CompanionCountEntry { Id = "a", Count = 10 },
                new CompanionCountEntry { Id = "b", Count = 10 }
            };
            AssertTrue(capStore.Save(cap), "Pet-mix cap doc could not be saved.");
            AppSettingsDocument capped = new AppSettingsStore(path, null).Load();
            int total = 0;
            foreach (CompanionCountEntry entry in capped.Pets) total += entry.Count;
            AssertEqual(16, total, "The running pet total was not capped to 16.");
            AssertTrue(capped.Pets.Count == 2 && capped.Pets[1].Count == 6,
                "The cap did not truncate the second type to fit within 16.");
        }

        private static void TestSettingsPetMixMerge()
        {
            string directory = NewDirectory("settings-petmix-merge");
            string path = Path.Combine(directory, "settings.json");
            File.WriteAllText(
                path,
                "{\n" +
                "  \"schemaVersion\": 2,\n" +
                "  \"volume\": 0.3,\n" +
                "  \"scaleLevel\": 1,\n" +
                "  \"autoStartCompanions\": 1,\n" +
                "  \"speechEnabled\": true,\n" +
                "  \"speechDurationSeconds\": 6,\n" +
                "  \"xml\": \"\",\n" +
                "  \"companions\": [ { \"id\": \"pingus\", \"count\": 1 } ],\n" +
                "  \"futureSameSchema\": { \"keep\": true }\n" +
                "}",
                new UTF8Encoding(false));

            var firstStore = new AppSettingsStore(path, null);
            var secondStore = new AppSettingsStore(path, null);
            AppSettingsDocument first = firstStore.Load();
            AppSettingsDocument second = secondStore.Load();
            // The seed must BIND. This fixture wrote the pre-rename "pets" key, which rode along as extension data
            // while the mix under test started EMPTY, so PetMixEquals' element-wise compare never ran and a
            // length-only regression would have passed (F385). Putting the old key back is the killing mutation.
            AssertTrue(first.Pets.Count == 1 && first.Pets[0].Id == "pingus" && first.Pets[0].Count == 1,
                "Merge fixture's seeded mix was not read; the key no longer binds.");

            first.Pets = new List<CompanionCountEntry> { new CompanionCountEntry { Id = "red_sheep", Count = 2 } };
            AssertTrue(firstStore.Save(first), "First pet-mix save failed.");
            second.SpeechEnabled = false;   // stale writer, unrelated field
            AssertTrue(secondStore.Save(second), "Second stale save failed.");

            JsonNode merged = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            JsonArray pets = (JsonArray)merged["companions"];
            AssertTrue(
                pets.Count == 1 && (string)pets[0]["id"] == "red_sheep" && (int)pets[0]["count"] == 2,
                "A stale save lost the other process's pet-mix change.");
            AssertFalse((bool)merged["speechEnabled"], "The stale writer did not save its own change.");
            AssertTrue((bool)merged["futureSameSchema"]["keep"],
                "A same-schema unknown field was discarded across the pet-mix merge.");
            AssertTrue(merged["pets"] == null, "A stale 'pets' key rode along as extension data.");
        }

        private static void TestSettingsPetSizeValidation()
        {
            string directory = NewDirectory("settings-petsize-validate");
            string path = Path.Combine(directory, "settings.json");
            var store = new AppSettingsStore(path, new string[0]);
            AppSettingsDocument doc = store.Load();

            doc.PetSizes = new List<CompanionSizeEntry>
            {
                new CompanionSizeEntry { Id = "pingus", Level = 2 },
                new CompanionSizeEntry { Id = "pingus", Level = 3 },              // dupe -> last wins (3)
                new CompanionSizeEntry { Id = "../evil", Level = 2 },             // path separator -> dropped
                new CompanionSizeEntry { Id = "follows_global", Level = 0 },      // level 0 -> dropped (no override)
                new CompanionSizeEntry { Id = "outofrange", Level = 9 },          // level out of range -> dropped
                new CompanionSizeEntry { Id = "", Level = 1 },                    // "" (active pet) allowed
                null,                                                         // dropped
                new CompanionSizeEntry { Id = new string('x', 200), Level = 1 }   // over-long id -> dropped
            };
            AssertTrue(store.Save(doc), "Pet-size validation doc could not be saved.");

            AppSettingsDocument reloaded = new AppSettingsStore(path, null).Load();
            AssertTrue(reloaded.PetSizes.Count == 2, "Pet-sizes were not deduped/filtered to two entries.");
            AssertTrue(reloaded.PetSizes[0].Id == "pingus" && reloaded.PetSizes[0].Level == 3,
                "Duplicate size ids did not keep the last level.");
            AssertTrue(reloaded.PetSizes[1].Id == "" && reloaded.PetSizes[1].Level == 1,
                "The active ('') size override was not kept.");
        }

        /// <summary>
        /// The per-pet monitor pins are validated on load like every other persisted list (RA-300): until
        /// 2026-10-01 companionMonitors was the one list Normalize left uncapped, undeduplicated and id-unchecked,
        /// while GetPetMonitor scanned it per spawn and per fullscreen tick. Mirrors the size-override case.
        /// </summary>
        private static void TestSettingsPetMonitorValidation()
        {
            string directory = NewDirectory("settings-petmonitor-validate");
            string path = Path.Combine(directory, "settings.json");
            var store = new AppSettingsStore(path, new string[0]);
            AppSettingsDocument doc = store.Load();

            var pins = new List<CompanionMonitorEntry>
            {
                new CompanionMonitorEntry { Id = "pingus", Display = 0 },
                new CompanionMonitorEntry { Id = "PINGUS", Display = 1 },             // dupe (case-insensitive) -> last wins (1)
                new CompanionMonitorEntry { Id = "../evil", Display = 0 },            // path separator -> dropped
                new CompanionMonitorEntry { Id = "", Display = 0 },                   // "" is not a pinnable type -> dropped
                new CompanionMonitorEntry { Id = "unpinned", Display = -1 },          // negative = unpinned -> dropped
                null,                                                                  // dropped
                new CompanionMonitorEntry { Id = new string('x', 200), Display = 0 }, // over-long id -> dropped
                new CompanionMonitorEntry { Id = "hornet", Display = 7 },             // kept: the upper bound is checked at read time
            };
            for (int i = 0; i < 300; i++)
                pins.Add(new CompanionMonitorEntry { Id = "flood" + i, Display = 0 });   // past the 256 cap
            doc.PetMonitors = pins;
            AssertTrue(store.Save(doc), "Pet-monitor validation doc could not be saved.");

            AppSettingsDocument reloaded = new AppSettingsStore(path, null).Load();
            AssertEqual(AppSettingsDocument.MaximumPetSizeEntries, reloaded.PetMonitors.Count,
                "Pet-monitor pins were not deduped, filtered and capped on load.");
            AssertTrue(reloaded.PetMonitors[0].Id == "pingus" && reloaded.PetMonitors[0].Display == 1,
                "Duplicate pin ids did not keep the last display.");
            AssertTrue(reloaded.PetMonitors[1].Id == "hornet" && reloaded.PetMonitors[1].Display == 7,
                "A pin to a display beyond today's screens was not kept for the screen's return.");
            bool unsafeKept = false;
            foreach (CompanionMonitorEntry entry in reloaded.PetMonitors)
                if (entry.Id == "" || entry.Id == "../evil" || entry.Id == "unpinned" || entry.Id.Length > AppSettingsDocument.MaximumPetIdLength)
                    unsafeKept = true;
            AssertFalse(unsafeKept, "An empty, unsafe, over-long or unpinned entry survived the load.");
        }

        private static void TestSettingsThemeMode()
        {
            string directory = NewDirectory("settings-thememode");
            string path = Path.Combine(directory, "settings.json");
            AppSettingsDocument fresh = new AppSettingsStore(path, new string[0]).Load();
            AssertTrue(fresh.ThemeMode == "system", "Fresh theme mode was not 'system'.");

            var store = new AppSettingsStore(path, null);
            AppSettingsDocument doc = store.Load();
            doc.ThemeMode = "DARK";                                   // case-insensitive on load
            AssertTrue(store.Save(doc), "Theme doc could not be saved.");
            AssertTrue(new AppSettingsStore(path, null).Load().ThemeMode == "dark",
                "Theme mode was not normalized to lowercase 'dark'.");

            var store2 = new AppSettingsStore(path, null);
            AppSettingsDocument bad = store2.Load();
            bad.ThemeMode = "purple";                                 // invalid -> falls back to system
            AssertTrue(store2.Save(bad), "Bad theme doc could not be saved.");
            AssertTrue(new AppSettingsStore(path, null).Load().ThemeMode == "system",
                "Invalid theme mode did not fall back to 'system'.");
        }

        private static void TestSettingsAudioDevice()
        {
            string directory = NewDirectory("settings-audiodevice");
            string path = Path.Combine(directory, "settings.json");
            AppSettingsDocument fresh = new AppSettingsStore(path, new string[0]).Load();
            AssertTrue(fresh.AudioDeviceId == "", "Fresh audio device id was not empty (default).");

            var store = new AppSettingsStore(path, null);
            AppSettingsDocument doc = store.Load();
            doc.AudioDeviceId = "  42017c51-bf96-47a1-afcc-817d9f324e76  ";   // trimmed on normalize
            AssertTrue(store.Save(doc), "Audio-device doc could not be saved.");
            AssertTrue(new AppSettingsStore(path, null).Load().AudioDeviceId == "42017c51-bf96-47a1-afcc-817d9f324e76",
                "Audio device id was not trimmed on load.");

            var store2 = new AppSettingsStore(path, null);
            AppSettingsDocument bad = store2.Load();
            bad.AudioDeviceId = new string('x', 200);   // over-long -> "" (default)
            AssertTrue(store2.Save(bad), "Over-long audio-device doc could not be saved.");
            AssertTrue(new AppSettingsStore(path, null).Load().AudioDeviceId == "",
                "Over-long audio device id did not fall back to empty.");
        }

        private static void TestSettingsMutedPets()
        {
            string directory = NewDirectory("settings-mutedpets");
            string path = Path.Combine(directory, "settings.json");
            var store = new AppSettingsStore(path, new string[0]);
            AppSettingsDocument doc = store.Load();
            doc.MutedPets = new List<string>
            {
                "pingus",
                "pingus",               // dupe -> one
                "",                     // active pet, allowed
                "../evil",              // path separator -> dropped
                new string('x', 200)    // over-long -> dropped
            };
            AssertTrue(store.Save(doc), "Muted-pets doc could not be saved.");
            AppSettingsDocument reloaded = new AppSettingsStore(path, null).Load();
            AssertTrue(reloaded.MutedPets.Count == 2, "Muted-pets were not deduped/filtered to two entries.");
            AssertTrue(reloaded.MutedPets.Contains("pingus") && reloaded.MutedPets.Contains(""),
                "Muted-pets did not keep 'pingus' and the active ('') entry.");
        }

        private static void TestSettingsActivePetId()
        {
            string directory = NewDirectory("settings-activepet");
            string path = Path.Combine(directory, "settings.json");
            AppSettingsDocument fresh = new AppSettingsStore(path, new string[0]).Load();
            AssertTrue(fresh.ActivePetId == "eSheep", "Fresh active pet id was not the built-in 'eSheep'.");

            var store = new AppSettingsStore(path, null);
            AppSettingsDocument doc = store.Load();
            doc.ActivePetId = "pink_sheep";
            AssertTrue(store.Save(doc), "Active-pet doc could not be saved.");
            AssertTrue(new AppSettingsStore(path, null).Load().ActivePetId == "pink_sheep",
                "A valid active pet id was not kept.");

            var store2 = new AppSettingsStore(path, null);
            AppSettingsDocument bad = store2.Load();
            bad.ActivePetId = "../evil";   // unsafe -> falls back to the built-in
            AssertTrue(store2.Save(bad), "Bad active-pet doc could not be saved.");
            AssertTrue(new AppSettingsStore(path, null).Load().ActivePetId == "eSheep",
                "An unsafe active pet id did not fall back to 'eSheep'.");
        }

        /// <summary>
        /// N-bd-w4-options-ui-1-02: a settings.json that leaves a key out loads that key as a fresh install has it. The
        /// serializer builds the document through its parameterless constructor and sets only the keys the file carries,
        /// so before the fix a non-nullable field read as its CLR default: a file without "volume" muted the app, one
        /// without "speechEnabled" turned speech off. Every non-nullable value field is walked by reflection, so a field
        /// added later without its initializer fails here by key name. The nullable and reference fields keep their own
        /// absent-reads-as-null contract, which the module-update and random-drop groups pin.
        /// </summary>
        private static void TestSettingsPartialDocument()
        {
            string directory = NewDirectory("settings-partial");
            string path = Path.Combine(directory, "settings.json");
            // multiScreen carries a NON-default value: it is the witness that this file was the document read. An
            // unreadable file falls back to CreateDefault, which would pass every comparison below without reading a key.
            File.WriteAllText(path, "{ \"schemaVersion\": 2, \"multiScreen\": true }", new UTF8Encoding(false));
            AppSettingsDocument loaded = new AppSettingsStore(path, null).Load();
            AssertTrue(loaded.MultiScreen, "WITNESS: the partial settings file was not the document read.");

            var compared = new List<string>();
            List<string> wrong = ValueFieldsUnlikeFreshInstall(loaded, new[] { "schemaVersion", "multiScreen" }, compared);
            AssertTrue(
                compared.Contains("volume") && compared.Contains("speechEnabled") && compared.Contains("speechDurationSeconds"),
                "The field walk did not reach volume, speechEnabled and speechDurationSeconds; it compared: " +
                string.Join(", ", compared));
            AssertTrue(wrong.Count == 0,
                "A key the file leaves out did not load as a fresh install's value: " + string.Join("; ", wrong));
        }

        /// <summary>
        /// N-shimeji-1106-17: tests\quiet-settings.json, which every driver that launches the real app copies into its
        /// fresh data root (tests\Set-QuietSettings.ps1), turns the three update checks off and changes nothing else. Its
        /// key set is held to exactly those four keys, and the document it loads as to a fresh install's value fields, so
        /// the seed can neither leave a check on nor quietly change what a soak or smoke is testing. The file is embedded
        /// in this harness, so this grades the very bytes the drivers copy.
        /// </summary>
        private static void TestSettingsQuietSeed()
        {
            string seed;
            using (Stream stream = typeof(Program).Assembly.GetManifestResourceStream("quiet-settings.json"))
            {
                AssertTrue(stream != null, "The quiet settings seed is not embedded in this harness.");
                using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
                    seed = reader.ReadToEnd();
            }
            var keys = new List<string>();
            foreach (KeyValuePair<string, JsonNode> entry in JsonNode.Parse(seed).AsObject())
                keys.Add(entry.Key);
            keys.Sort(StringComparer.Ordinal);
            AssertEqual("appUpdateCheck, companionUpdateCheck, monthlyModuleUpdateCheck, schemaVersion", string.Join(", ", keys),
                "The quiet settings seed carries other keys than the schema version and the three update checks.");

            string directory = NewDirectory("settings-quiet-seed");
            string path = Path.Combine(directory, "settings.json");
            File.WriteAllText(path, seed, new UTF8Encoding(false));
            AppSettingsDocument loaded = new AppSettingsStore(path, null).Load();
            // Absent reads as ON (the ?? true getters), so a null here is a check left on, the same as a true.
            var on = new List<string>();
            if (loaded.MonthlyModuleUpdateCheck != false) on.Add("monthlyModuleUpdateCheck");
            if (loaded.AppUpdateCheck != false) on.Add("appUpdateCheck");
            if (loaded.PetUpdateCheck != false) on.Add("companionUpdateCheck");
            AssertTrue(on.Count == 0, "The quiet settings seed leaves an update check on: " + string.Join(", ", on));
            List<string> wrong = ValueFieldsUnlikeFreshInstall(loaded, new[] { "schemaVersion" }, null);
            AssertTrue(wrong.Count == 0,
                "The quiet settings seed loads a value a fresh install does not have: " + string.Join("; ", wrong));
        }

        /// <summary>Every public non-nullable value field of <paramref name="loaded"/> whose value differs from
        /// CreateDefault's, as "key (actual rather than expected)", skipping <paramref name="skipKeys"/>; each key compared
        /// is added to <paramref name="compared"/> when one is given. Keyed by the JSON name, which is what a file omits.</summary>
        private static List<string> ValueFieldsUnlikeFreshInstall(
            AppSettingsDocument loaded, ICollection<string> skipKeys, List<string> compared)
        {
            AppSettingsDocument fresh = AppSettingsDocument.CreateDefault();
            var wrong = new List<string>();
            foreach (System.Reflection.FieldInfo field in typeof(AppSettingsDocument).GetFields(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (!field.FieldType.IsValueType || Nullable.GetUnderlyingType(field.FieldType) != null) continue;
                var attribute = (System.Text.Json.Serialization.JsonPropertyNameAttribute)Attribute.GetCustomAttribute(
                    field, typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute));
                string key = attribute == null ? field.Name : attribute.Name;
                if (skipKeys.Contains(key)) continue;
                if (compared != null) compared.Add(key);
                object expected = field.GetValue(fresh);
                object actual = field.GetValue(loaded);
                if (!object.Equals(expected, actual))
                    wrong.Add(key + " (" + Convert.ToString(actual, CultureInfo.InvariantCulture) + " rather than " +
                        Convert.ToString(expected, CultureInfo.InvariantCulture) + ")");
            }
            return wrong;
        }

        /// <summary>
        /// The module-update check's persisted toggle (a weekly check since the cadence changed; the key and
        /// the member keep their original "monthly" name, RA-299). The nullable-bool contract is the whole point:
        /// a doc written before the field existed must load as ABSENT and be read as ON, because the same trap
        /// with a plain bool once left SuppressRepeats silently disabled for everyone who upgraded. Also pins
        /// the cross-process merge clause, without which a stale writer would quietly drop a user's opt-out.
        /// </summary>
        private static void TestSettingsMonthlyModuleUpdateCheck()
        {
            string directory = NewDirectory("settings-monthly-update-check");
            string path = Path.Combine(directory, "settings.json");

            AppSettingsDocument fresh = new AppSettingsStore(path, new string[0]).Load();
            AssertTrue(fresh.MonthlyModuleUpdateCheck == true,
                "A fresh install did not default the monthly module-update check to on.");

            // A pre-1.4.2 doc has no such key at all: it must stay ABSENT (null), which LocalData reads as on.
            string olderPath = Path.Combine(directory, "older.json");
            File.WriteAllText(
                olderPath,
                "{\n" +
                "  \"schemaVersion\": 2,\n" +
                "  \"volume\": 0.3,\n" +
                "  \"scaleLevel\": 1,\n" +
                "  \"speechDurationSeconds\": 6\n" +
                "}",
                new UTF8Encoding(false));
            AppSettingsDocument older = new AppSettingsStore(olderPath, null).Load();
            AssertTrue(older.MonthlyModuleUpdateCheck == null,
                "An upgraded doc invented a value for the monthly module-update check instead of leaving it absent.");

            // An explicit opt-out round-trips and is distinguishable from absent.
            var store = new AppSettingsStore(path, null);
            AppSettingsDocument doc = store.Load();
            doc.MonthlyModuleUpdateCheck = false;
            AssertTrue(store.Save(doc), "The monthly module-update opt-out could not be saved.");
            AssertTrue(new AppSettingsStore(path, null).Load().MonthlyModuleUpdateCheck == false,
                "The monthly module-update opt-out did not survive a reload.");

            // Cross-process merge: a stale writer changing something else must not resurrect the check.
            var firstStore = new AppSettingsStore(path, null);
            var secondStore = new AppSettingsStore(path, null);
            AppSettingsDocument first = firstStore.Load();
            AppSettingsDocument second = secondStore.Load();
            first.MonthlyModuleUpdateCheck = true;
            AssertTrue(firstStore.Save(first), "First monthly-check save failed.");
            second.Volume = 0.9;   // stale snapshot: still carries the pre-change opt-out
            AssertTrue(secondStore.Save(second), "Second (stale) monthly-check save failed.");
            AppSettingsDocument merged = new AppSettingsStore(path, null).Load();
            AssertTrue(merged.MonthlyModuleUpdateCheck == true,
                "A stale writer lost the other process's monthly module-update change.");
            AssertEqual(0.9, merged.Volume, "The stale writer did not save its own change.");
        }

        /// <summary>F-B17 (marathon 2026-12-01). A settings.json an editor re-saved with a UTF-8 byte-order mark is the same
        /// settings: it must load as written, with no recovery notice and no backup restored over it. The strict decoder
        /// kept U+FEFF in the string and the JSON reader refused it, so the store treated a readable file as corrupt and
        /// restored the older backup (or the defaults). The AI settings store fixed the same shape as F098.</summary>
        private static void TestSettingsUtf8ByteOrderMark()
        {
            foreach (bool backup in new[] { false, true })
            {
                string directory = NewDirectory("settings-bom-" + (backup ? "with-backup" : "no-backup"));
                string path = Path.Combine(directory, "settings.json");
                const string json = "{\"schemaVersion\":2,\"volume\":0.76}";
                File.WriteAllText(path, json, new UTF8Encoding(true));
                byte[] written = File.ReadAllBytes(path);
                AssertTrue(written.Length > 3 && written[0] == 0xEF && written[1] == 0xBB && written[2] == 0xBF,
                    "WITNESS: the fixture file does not start with a UTF-8 byte-order mark.");
                if (backup) File.WriteAllText(path + ".bak", "{\"schemaVersion\":2,\"volume\":0.41}", new UTF8Encoding(false));
                var store = new AppSettingsStore(path, new string[0]);
                AppSettingsDocument loaded = store.Load();
                AssertEqual(0.76, loaded.Volume,
                    "A settings file with a UTF-8 byte-order mark did not load as written" +
                    (backup ? " (0.41 is the older backup restored over it)." : " (0.3 is the defaults it was replaced with)."));
                AssertTrue(string.IsNullOrEmpty(store.LastRecoveryNotice),
                    "A settings file with a UTF-8 byte-order mark produced a recovery notice: " + store.LastRecoveryNotice);
            }
        }

        /// <summary>F-B18 (marathon 2026-12-01). The random-drop jitter must stay below its interval (NormalizeRandomDrop). Two
        /// stores each normalized their own edit, the merge copied the interval and the jitter separately, and the merged pair
        /// was written unchecked: from 60/0, one editor's interval 5 and the other's jitter 30 both saved and left 5/30 on
        /// disk, in either order, which the next load had to correct with a write of its own.</summary>
        private static void TestSettingsMergedRandomDropPair()
        {
            foreach (bool reverse in new[] { false, true })
                foreach (int jitter in new[] { 2, 30 })
                {
                    string directory = NewDirectory("settings-merge-drop-" + (reverse ? "reverse" : "forward") + "-" + jitter);
                    string path = Path.Combine(directory, "settings.json");
                    File.WriteAllText(path, "{\"schemaVersion\":2,\"randomDropMinutes\":60,\"randomDropJitterMinutes\":0}", new UTF8Encoding(false));
                    var intervalStore = new AppSettingsStore(path, new string[0]);
                    var jitterStore = new AppSettingsStore(path, new string[0]);
                    AppSettingsDocument intervalEdit = intervalStore.Load();
                    AppSettingsDocument jitterEdit = jitterStore.Load();
                    intervalEdit.RandomDropMinutes = 5;
                    jitterEdit.RandomDropJitterMinutes = jitter;
                    bool first = reverse ? jitterStore.Save(jitterEdit) : intervalStore.Save(intervalEdit);
                    bool second = reverse ? intervalStore.Save(intervalEdit) : jitterStore.Save(jitterEdit);
                    AssertTrue(first && second, "WITNESS: one of the two random-drop saves failed.");
                    JsonNode disk = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
                    int diskInterval = (int)disk["randomDropMinutes"];
                    int diskJitter = (int)disk["randomDropJitterMinutes"];
                    string order = reverse ? "jitter first" : "interval first";
                    AssertEqual(5, diskInterval, "WITNESS: the merged interval is not the edit's 5 (" + order + ").");
                    AssertEqual(jitter < 5 ? jitter : 4, diskJitter,
                        "The merged random-drop pair was written with the jitter not below the interval (" + order + ", disk " +
                        diskInterval + "/" + diskJitter + ").");
                    var reload = new AppSettingsStore(path, new string[0]);
                    reload.Load();
                    AssertEqual(0, reload.DurableWrites,
                        "The next load had to correct the merged random-drop pair with a write of its own (" + order + ").");
                }
        }

        /// <summary>F-A37 (marathon 2026-12-01). Two instances share one settings.json, each with its own store and baseline.
        /// Every list-valued setting is a set of per-key choices, and SaveMerged copied the caller's WHOLE list over the
        /// latest document whenever it differed from that caller's baseline: A muted alpha, B muted bravo, both saves answered
        /// true and only bravo stayed muted. Each of the seven lists below gets one edit per instance on a different key, plus
        /// a removal, and a fresh load must hold all of them. WITNESS: two scalar edits through two stores both survive, and
        /// an edit to the SAME key by both is the later writer's.</summary>
        private static void TestSettingsListMergeAcrossInstances()
        {
            string directory = NewDirectory("settings-list-merge");
            CheckStaleSwitchAndEggSaves(Path.Combine(directory, "switch-and-egg.json"));
            string path = Path.Combine(directory, "settings.json");
            var seedStore = new AppSettingsStore(path, new string[0]);
            AppSettingsDocument seed = seedStore.Load();
            seed.MutedPets = new List<string> { "charlie" };
            seed.EggArrivalOff = new List<string> { "charlie" };
            seed.Pets = new List<CompanionCountEntry> { new CompanionCountEntry { Id = "charlie", Count = 1 } };
            seed.PetSizes = new List<CompanionSizeEntry> { new CompanionSizeEntry { Id = "charlie", Level = 2 } };
            seed.PetMonitors = new List<CompanionMonitorEntry> { new CompanionMonitorEntry { Id = "charlie", Display = 1 } };
            seed.TriggerSpeech = new List<TriggerSpeechEntry> { new TriggerSpeechEntry { Id = "charlie", Module = "fortunes" } };
            seed.CompanionSwitches = new List<CompanionSwitchEntry> { new CompanionSwitchEntry { Id = "charlie", Key = "Breeding", On = false } };
            AssertTrue(seedStore.Save(seed), "WITNESS: the seed could not be saved.");

            var storeA = new AppSettingsStore(path, new string[0]);
            var storeB = new AppSettingsStore(path, new string[0]);
            AppSettingsDocument a = storeA.Load();
            AppSettingsDocument b = storeB.Load();

            // A adds alpha everywhere; B adds bravo everywhere and removes charlie everywhere.
            a.MutedPets.Add("alpha");
            a.EggArrivalOff.Add("alpha");
            a.Pets.Add(new CompanionCountEntry { Id = "alpha", Count = 2 });
            a.PetSizes.Add(new CompanionSizeEntry { Id = "alpha", Level = 3 });
            a.PetMonitors.Add(new CompanionMonitorEntry { Id = "alpha", Display = 2 });
            a.TriggerSpeech.Add(new TriggerSpeechEntry { Id = "alpha", Module = "aibrain" });
            a.CompanionSwitches.Add(new CompanionSwitchEntry { Id = "alpha", Key = "Breeding", On = true });
            a.Volume = 0.65;
            b.MutedPets = new List<string> { "bravo" };
            b.EggArrivalOff = new List<string> { "bravo" };
            b.Pets = new List<CompanionCountEntry> { new CompanionCountEntry { Id = "bravo", Count = 3 } };
            b.PetSizes = new List<CompanionSizeEntry> { new CompanionSizeEntry { Id = "bravo", Level = 1 } };
            b.PetMonitors = new List<CompanionMonitorEntry> { new CompanionMonitorEntry { Id = "bravo", Display = 0 } };
            b.TriggerSpeech = new List<TriggerSpeechEntry> { new TriggerSpeechEntry { Id = "bravo", Module = "reminder" } };
            b.CompanionSwitches = new List<CompanionSwitchEntry> { new CompanionSwitchEntry { Id = "bravo", Key = "Transients", On = true } };
            b.MultiScreen = !b.MultiScreen;
            bool expectedMulti = b.MultiScreen;
            AssertTrue(storeA.Save(a), "WITNESS: A's save failed.");
            AssertTrue(storeB.Save(b), "WITNESS: B's save failed.");

            AppSettingsDocument merged = new AppSettingsStore(path, new string[0]).Load();
            AssertEqual(0.65, merged.Volume, "WITNESS: A's scalar edit (volume) was lost across B's save.");
            AssertEqual(expectedMulti, merged.MultiScreen, "WITNESS: B's scalar edit (multi-screen) was lost.");

            Func<IEnumerable<string>, string> join = delegate (IEnumerable<string> keys)
            {
                var sorted = new List<string>(keys);
                sorted.Sort(StringComparer.OrdinalIgnoreCase);
                return string.Join(",", sorted.ToArray());
            };
            var muted = new List<string>(merged.MutedPets);
            var eggs = new List<string>(merged.EggArrivalOff);
            var pets = merged.Pets.ConvertAll(e => e.Id + "=" + e.Count);
            var sizes = merged.PetSizes.ConvertAll(e => e.Id + "=" + e.Level);
            var monitors = merged.PetMonitors.ConvertAll(e => e.Id + "=" + e.Display);
            var speech = merged.TriggerSpeech.ConvertAll(e => e.Id + "=" + e.Module);
            var switches = merged.CompanionSwitches.ConvertAll(e => e.Id + "." + e.Key + "=" + (e.On ? "on" : "off"));
            AssertEqual("alpha,bravo", join(muted), "Muted pets: one instance's edit undid the other's (A muted alpha, B muted bravo and unmuted charlie).");
            AssertEqual("alpha,bravo", join(eggs), "Egg-arrival exceptions: one instance's edit undid the other's.");
            AssertEqual("alpha=2,bravo=3", join(pets), "Pet mix: one instance's edit undid the other's.");
            AssertEqual("alpha=3,bravo=1", join(sizes), "Per-pet sizes: one instance's edit undid the other's.");
            AssertEqual("alpha=2,bravo=0", join(monitors), "Per-pet monitor pins: one instance's edit undid the other's.");
            AssertEqual("alpha=aibrain,bravo=reminder", join(speech), "Trigger speech: one instance's edit undid the other's.");
            AssertEqual("alpha.Breeding=on,bravo.Transients=on", join(switches), "Companion switches: one instance's edit undid the other's.");

            // WITNESS: the same key edited by both is the later writer's, as a scalar is.
            AppSettingsDocument c = storeA.Load();
            AppSettingsDocument d = storeB.Load();
            c.PetSizes.Find(e => e.Id == "alpha").Level = 1;
            d.PetSizes.Find(e => e.Id == "alpha").Level = 2;
            AssertTrue(storeA.Save(c) && storeB.Save(d), "WITNESS: the same-key saves failed.");
            AssertEqual(2, new AppSettingsStore(path, new string[0]).Load().PetSizes.Find(e => e.Id == "alpha").Level,
                "WITNESS: the same key edited by both instances is not the later writer's.");
        }

        private static void CheckStaleSwitchAndEggSaves(string path)
        {
            var siblingStore = new AppSettingsStore(path, new string[0]);
            var staleStore = new AppSettingsStore(path, new string[0]);
            AppSettingsDocument sibling = siblingStore.Load();
            AppSettingsDocument stale = staleStore.Load();

            sibling.Volume = 0.5;
            AssertTrue(siblingStore.Save(sibling), "WITNESS: the sibling could not save its first volume.");
            stale.CompanionSwitches.Add(new CompanionSwitchEntry { Id = "alpha", Key = "Breeding", On = false });
            bool saved = staleStore.Save(stale);
            AppSettingsDocument disk = new AppSettingsStore(path, new string[0]).Load();
            AssertTrue(saved && disk.Volume == 0.5 &&
                disk.CompanionSwitches.Exists(e => e.Id == "alpha" && e.Key == "Breeding" && !e.On),
                "Companion switches: a stale save must persist its switch and keep the sibling's volume.");

            sibling.Volume = 0.75;
            AssertTrue(siblingStore.Save(sibling), "WITNESS: the sibling could not save its second volume.");
            stale.EggArrivalOff.Add("bravo");
            saved = staleStore.Save(stale);
            disk = new AppSettingsStore(path, new string[0]).Load();
            AssertTrue(saved && disk.Volume == 0.75 && disk.EggArrivalOff.Contains("bravo"),
                "Egg-arrival exceptions: a stale save must persist its choice and keep the sibling's volume.");
        }

        /// <summary>F-A37 review (Codex A; the lead's ruling). The key merge carries both instances' additions, and the
        /// normalizers then cap the list: at 15 of 16 on-screen pets, A adds alpha and saves, the stale B adds bravo, and
        /// the merged mix of 17 is cut back to 16 with bravo gone while B's save answered true. B's save must fail and leave
        /// the file exactly as A left it, scalar edit included (no partial write). WITNESS: at 14 of 16 both saves keep
        /// both pets.</summary>
        private static void TestSettingsCappedPetMixMerge()
        {
            foreach (int seedCount in new[] { 14, 15 })
            {
                string directory = NewDirectory("settings-capped-petmix", seedCount.ToString(CultureInfo.InvariantCulture));
                string path = Path.Combine(directory, "settings.json");
                var seedStore = new AppSettingsStore(path, new string[0]);
                AppSettingsDocument seed = seedStore.Load();
                seed.Pets = new List<CompanionCountEntry> { new CompanionCountEntry { Id = "charlie", Count = seedCount } };
                AssertTrue(seedStore.Save(seed), "WITNESS: the pet-mix seed could not be saved.");
                var storeA = new AppSettingsStore(path, new string[0]);
                var storeB = new AppSettingsStore(path, new string[0]);
                AppSettingsDocument a = storeA.Load();
                AppSettingsDocument b = storeB.Load();
                a.Pets.Add(new CompanionCountEntry { Id = "alpha", Count = 1 });
                AssertTrue(storeA.Save(a), "WITNESS: A's pet-mix save failed (seed " + seedCount + ").");
                byte[] afterA = File.ReadAllBytes(path);
                b.Pets.Add(new CompanionCountEntry { Id = "bravo", Count = 1 });
                b.Volume = 0.42;
                bool savedB = storeB.Save(b);
                AppSettingsDocument reloaded = new AppSettingsStore(path, new string[0]).Load();
                string mix = string.Join(",", reloaded.Pets.ConvertAll(e => e.Id + "=" + e.Count).ToArray());
                if (seedCount == 14)
                {
                    AssertTrue(savedB && mix == "charlie=14,alpha=1,bravo=1",
                        "WITNESS: with room for both, the two pet-mix additions did not both save (B " + savedB + ", mix " + mix + ").");
                    continue;
                }
                AssertFalse(savedB,
                    "At 15 of 16 pets, B's save answered true although the merged mix's cap dropped the bravo it added (mix " + mix + ").");
                AssertTrue(Convert.ToBase64String(afterA) == Convert.ToBase64String(File.ReadAllBytes(path)),
                    "A save refused for a capped pet mix still wrote the file (a partial write; mix " + mix + ", volume " + reloaded.Volume + ").");
                AssertEqual("charlie=15,alpha=1", mix, "WITNESS: A's pet-mix addition is not what the file holds after B's refused save.");
            }
        }

        /// <summary>F-A37 rework (Codex A's fixture, the lead's ruling). The cap can cut the OTHER instance's entry instead of
        /// the caller's: from base:15, A appends alpha:1 and saves; B raises base to 16 and saves; the merged base:16,alpha:1
        /// is 17 pets, and Normalize keeps base:16 and drops A's alpha while B's save answered true. B's save must fail and
        /// leave the file exactly as A left it. WITNESS from base:14: both saves keep both edits (base:15, alpha:1).</summary>
        private static void TestSettingsCappedPetMixOtherEntry()
        {
            foreach (int seedCount in new[] { 14, 15 })
            {
                string directory = NewDirectory("settings-capped-other", seedCount.ToString(CultureInfo.InvariantCulture));
                string path = Path.Combine(directory, "settings.json");
                var seedStore = new AppSettingsStore(path, new string[0]);
                AppSettingsDocument seed = seedStore.Load();
                seed.Pets = new List<CompanionCountEntry> { new CompanionCountEntry { Id = "base", Count = seedCount } };
                AssertTrue(seedStore.Save(seed), "WITNESS: the pet-mix seed could not be saved.");
                var storeA = new AppSettingsStore(path, new string[0]);
                var storeB = new AppSettingsStore(path, new string[0]);
                AppSettingsDocument a = storeA.Load();
                AppSettingsDocument b = storeB.Load();
                a.Pets.Add(new CompanionCountEntry { Id = "Alpha", Count = 1 });
                AssertTrue(storeA.Save(a), "WITNESS: A's pet-mix save failed (seed base:" + seedCount + ").");
                byte[] afterA = File.ReadAllBytes(path);
                b.Pets[0].Count = seedCount + 1;
                bool savedB = storeB.Save(b);
                string mix = string.Join(",", new AppSettingsStore(path, new string[0]).Load().Pets.ConvertAll(e => e.Id + ":" + e.Count).ToArray());
                if (seedCount == 14)
                {
                    AssertTrue(savedB && mix == "base:15,Alpha:1",
                        "WITNESS: with room for both, raising base and adding Alpha did not both save (B " + savedB + ", mix " + mix + ").");
                    continue;
                }
                AssertFalse(savedB,
                    "From base:15, B's raise to base:16 answered true although the merged mix's cap dropped the other instance's Alpha (mix " + mix + ").");
                AssertTrue(Convert.ToBase64String(afterA) == Convert.ToBase64String(File.ReadAllBytes(path)),
                    "A save refused because the cap dropped the other instance's entry still wrote the file (mix " + mix + ").");
                AssertEqual("base:15,Alpha:1", mix, "WITNESS: A's Alpha is not what the file holds after B's refused save.");
            }
        }

        /// <summary>F-A37 review, the muted-pets cap (MaximumPetSizeEntries, 256). At 255 mutes A adds alpha and saves, the
        /// stale B adds bravo, and the merged 257 are cut to 256 with bravo gone. B's save must fail and leave the file as A
        /// left it. WITNESS: at 254 both mutes save.</summary>
        private static void TestSettingsCappedMutedPetsMerge()
        {
            foreach (int seedCount in new[] { 254, 255 })
            {
                string directory = NewDirectory("settings-capped-muted", seedCount.ToString(CultureInfo.InvariantCulture));
                string path = Path.Combine(directory, "settings.json");
                var seedStore = new AppSettingsStore(path, new string[0]);
                AppSettingsDocument seed = seedStore.Load();
                seed.MutedPets = new List<string>();
                for (int i = 0; i < seedCount; i++) seed.MutedPets.Add("m" + i.ToString("D3", CultureInfo.InvariantCulture));
                AssertTrue(seedStore.Save(seed), "WITNESS: the muted-pets seed could not be saved.");
                var storeA = new AppSettingsStore(path, new string[0]);
                var storeB = new AppSettingsStore(path, new string[0]);
                AppSettingsDocument a = storeA.Load();
                AppSettingsDocument b = storeB.Load();
                AssertEqual(seedCount, a.MutedPets.Count, "WITNESS: the muted-pets seed did not load whole.");
                a.MutedPets.Add("alpha");
                AssertTrue(storeA.Save(a), "WITNESS: A's mute save failed (seed " + seedCount + ").");
                byte[] afterA = File.ReadAllBytes(path);
                b.MutedPets.Add("bravo");
                b.Volume = 0.42;
                bool savedB = storeB.Save(b);
                List<string> muted = new AppSettingsStore(path, new string[0]).Load().MutedPets;
                bool hasAlpha = muted.Contains("alpha"), hasBravo = muted.Contains("bravo");
                if (seedCount == 254)
                {
                    AssertTrue(savedB && hasAlpha && hasBravo && muted.Count == 256,
                        "WITNESS: with room for both, the two mutes did not both save (B " + savedB + ", " + muted.Count + " muted).");
                    continue;
                }
                AssertFalse(savedB,
                    "At 255 of 256 mutes, B's save answered true although the merged list's cap dropped the bravo it muted (" +
                    muted.Count + " muted, bravo " + hasBravo + ").");
                AssertTrue(Convert.ToBase64String(afterA) == Convert.ToBase64String(File.ReadAllBytes(path)),
                    "A save refused for a capped muted-pets list still wrote the file (a partial write).");
                AssertTrue(hasAlpha && !hasBravo && muted.Count == 256,
                    "WITNESS: A's mute is not what the file holds after B's refused save.");
            }
        }

        /// <summary>F-A32 (marathon 2026-12-01). Another program holding settings.json open for WRITE (a sync or backup client,
        /// an editor) made the read fail with a sharing violation, and the store treated that exactly as malformed JSON: it
        /// kept a "corrupt" copy, deleted the valid primary, restored the older backup into it and told the user the file
        /// could not be read. Each holder below writes nothing. The settings must stay as they are on disk, the session must
        /// not run on the backup, and nothing may be called corrupt; a reader that shares reading is the control.</summary>
        private static void TestSettingsHeldPrimaryIsNotCorruption()
        {
            var holders = new[]
            {
                new { Name = "write, sharing read/write/delete", Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete },
                new { Name = "read/write, sharing read/write", Access = FileAccess.ReadWrite, Share = FileShare.ReadWrite },
            };
            foreach (var holder in holders)
            {
                string directory = NewDirectory("settings-held-primary", holder.Access.ToString());
                string path = Path.Combine(directory, "settings.json");
                var writer = new AppSettingsStore(path, new string[0]);
                AppSettingsDocument doc = writer.Load();
                doc.Volume = 0.55;
                AssertTrue(writer.Save(doc), "WITNESS: could not save the first value.");
                doc.Volume = 0.8;
                AssertTrue(writer.Save(doc), "WITNESS: could not save the second value.");
                AssertEqual(0.55, (double)JsonNode.Parse(File.ReadAllText(writer.BackupPath, Encoding.UTF8))["volume"],
                    "WITNESS: the backup does not hold the older 0.55, so a restore could not be told from a clean read.");
                byte[] before = File.ReadAllBytes(path);

                var held = new AppSettingsStore(path, new string[0]);
                AppSettingsDocument whileHeld;
                bool savedWhileHeld;
                using (new FileStream(path, FileMode.Open, holder.Access, holder.Share))
                {
                    whileHeld = held.Load();
                    savedWhileHeld = held.Save(whileHeld);
                }
                AssertTrue(whileHeld.Volume != 0.55,
                    "A primary held open by another program (" + holder.Name + ") was treated as corrupt and the older backup (0.55) restored over it.");
                AssertTrue(string.IsNullOrEmpty(held.LastRecoveryNotice),
                    "A primary held open by another program (" + holder.Name + ") produced a recovery notice: " + held.LastRecoveryNotice);
                AssertEqual(0, Directory.GetFiles(directory, "settings.corrupt-*").Length,
                    "A primary held open by another program (" + holder.Name + ") was kept aside as a corrupt file.");
                AssertTrue(held.IsReadOnlyFallback && !string.IsNullOrWhiteSpace(held.LastLoadWarning),
                    "A primary held open by another program (" + holder.Name + ") did not leave the session in the read-only fallback with a warning.");
                AssertFalse(savedWhileHeld, "The read-only session saved while the primary was held (" + holder.Name + ").");
                AssertTrue(Convert.ToBase64String(before) == Convert.ToBase64String(File.ReadAllBytes(path)),
                    "The held primary's bytes changed (" + holder.Name + ").");
                AssertEqual(0.8, new AppSettingsStore(path, new string[0]).Load().Volume,
                    "Once released, the primary no longer loads its own 0.8 (" + holder.Name + ").");
            }

            // WITNESS: a reader that shares reading does not stop the load, so the case above is the writer's handle and
            // nothing else.
            {
                string directory = NewDirectory("settings-held-primary", "reader");
                string path = Path.Combine(directory, "settings.json");
                var writer = new AppSettingsStore(path, new string[0]);
                AppSettingsDocument doc = writer.Load();
                doc.Volume = 0.8;
                AssertTrue(writer.Save(doc), "WITNESS: could not save the reader fixture.");
                var read = new AppSettingsStore(path, new string[0]);
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    AssertEqual(0.8, read.Load().Volume, "WITNESS: a shared reader stopped the settings load.");
                    AssertFalse(read.IsReadOnlyFallback, "WITNESS: a shared reader left the session read-only.");
                }
            }
        }

        private static void TestSettingsRandomDrop()
        {
            // Fresh defaults: off / 15 minutes / plus-or-minus 3.
            string directory = NewDirectory("settings-randomdrop");
            string path = Path.Combine(directory, "settings.json");
            AppSettingsDocument fresh = new AppSettingsStore(path, new string[0]).Load();
            AssertTrue(fresh.RandomDropEnabled == false, "Fresh random-drop was not off by default.");
            AssertTrue(fresh.RandomDropMinutes == 15, "Fresh random-drop interval was not 15 minutes.");
            AssertTrue(fresh.RandomDropJitterMinutes == 3, "Fresh random-drop jitter was not 3 minutes.");

            // Custom values round-trip.
            var store = new AppSettingsStore(path, null);
            AppSettingsDocument doc = store.Load();
            doc.RandomDropEnabled = true;
            doc.RandomDropMinutes = 42;
            doc.RandomDropJitterMinutes = 7;
            AssertTrue(store.Save(doc), "Random-drop doc could not be saved.");
            AppSettingsDocument back = new AppSettingsStore(path, null).Load();
            AssertTrue(back.RandomDropEnabled == true && back.RandomDropMinutes == 42 && back.RandomDropJitterMinutes == 7,
                "Custom random-drop values were not preserved.");

            // Clamp: interval to 1..9999, jitter to 0..center-1 (so the interval stays positive).
            var store2 = new AppSettingsStore(path, null);
            AppSettingsDocument bad = store2.Load();
            bad.RandomDropMinutes = 20000;      // over the ceiling -> 9999
            bad.RandomDropJitterMinutes = 50000; // >= center -> center-1
            AssertTrue(store2.Save(bad), "Out-of-range random-drop doc could not be saved.");
            AppSettingsDocument clamped = new AppSettingsStore(path, null).Load();
            AssertTrue(clamped.RandomDropMinutes == 9999, "Random-drop interval was not clamped to 9999.");
            AssertTrue(clamped.RandomDropJitterMinutes == 9998, "Random-drop jitter was not clamped below the center.");

            var store3 = new AppSettingsStore(path, null);
            AppSettingsDocument tight = store3.Load();
            tight.RandomDropMinutes = 10;
            tight.RandomDropJitterMinutes = 100;   // jitter must stay below the (small) center
            AssertTrue(store3.Save(tight), "Tight-interval random-drop doc could not be saved.");
            AppSettingsDocument tightBack = new AppSettingsStore(path, null).Load();
            AssertTrue(tightBack.RandomDropMinutes == 10 && tightBack.RandomDropJitterMinutes == 9,
                "Random-drop jitter was not clamped to center-1 for a small interval.");

            // A pre-rehome settings.json has the keys absent; they must load as null (the signal LocalData's
            // one-time migration uses to seed from the legacy ai-settings.json), not silently defaulted.
            string legacyDir = NewDirectory("settings-randomdrop-absent");
            string legacyPath = Path.Combine(legacyDir, "settings.json");
            File.WriteAllText(legacyPath, "{ \"schemaVersion\": 2 }");
            AppSettingsDocument absent = new AppSettingsStore(legacyPath, null).Load();
            AssertTrue(!absent.RandomDropEnabled.HasValue && !absent.RandomDropMinutes.HasValue && !absent.RandomDropJitterMinutes.HasValue,
                "Absent random-drop keys did not load as null (migration detection would break).");
        }

        private static void TestSettingsTriggerSpeech()
        {
            string directory = NewDirectory("settings-triggerspeech");
            string path = Path.Combine(directory, "settings.json");

            // Fresh: no choice recorded, i.e. "default & random".
            AppSettingsDocument fresh = new AppSettingsStore(path, new string[0]).Load();
            AssertTrue(fresh.TriggerSpeech != null && fresh.TriggerSpeech.Count == 0,
                "Fresh trigger-speech list was not empty.");

            // The global entry (id "") round-trips. Per-pet ids are reserved for a later feature but must
            // already persist, so that work needs no settings migration.
            var store = new AppSettingsStore(path, null);
            AppSettingsDocument doc = store.Load();
            doc.TriggerSpeech = new List<TriggerSpeechEntry>
            {
                new TriggerSpeechEntry { Id = "", Module = "aibrain" },
                new TriggerSpeechEntry { Id = "eSheep", Module = "fortunes" },
            };
            AssertTrue(store.Save(doc), "Trigger-speech doc could not be saved.");
            AppSettingsDocument back = new AppSettingsStore(path, null).Load();
            AssertTrue(back.TriggerSpeech != null && back.TriggerSpeech.Count == 2,
                "Trigger-speech entries were not preserved.");
            AssertTrue(back.TriggerSpeech[0].Id == "" && back.TriggerSpeech[0].Module == "aibrain",
                "The global trigger-speech entry did not round-trip.");
            AssertTrue(back.TriggerSpeech[1].Id == "eSheep" && back.TriggerSpeech[1].Module == "fortunes",
                "The per-pet trigger-speech entry did not round-trip.");

            // Duplicate ids collapse (last wins), matching the per-pet-size list's normalization.
            var store2 = new AppSettingsStore(path, null);
            AppSettingsDocument dupes = store2.Load();
            dupes.TriggerSpeech = new List<TriggerSpeechEntry>
            {
                new TriggerSpeechEntry { Id = "", Module = "fortunes" },
                new TriggerSpeechEntry { Id = "", Module = "aibrain" },
            };
            AssertTrue(store2.Save(dupes), "Duplicate trigger-speech doc could not be saved.");
            AppSettingsDocument collapsed = new AppSettingsStore(path, null).Load();
            AssertTrue(collapsed.TriggerSpeech.Count == 1 && collapsed.TriggerSpeech[0].Module == "aibrain",
                "Duplicate trigger-speech ids did not collapse to the last value.");

            // A doc written before this field existed loads as an empty list, not a crash.
            string legacyDir = NewDirectory("settings-triggerspeech-absent");
            string legacyPath = Path.Combine(legacyDir, "settings.json");
            File.WriteAllText(legacyPath, "{ \"schemaVersion\": 2 }");
            AppSettingsDocument legacy = new AppSettingsStore(legacyPath, null).Load();
            AssertTrue(legacy.TriggerSpeech != null && legacy.TriggerSpeech.Count == 0,
                "An absent trigger-speech key did not load as an empty list.");
        }

        private static void TestSettingsLockFailureFallback()
        {
            string directory = NewDirectory("settings-lock-fallback");
            string path = Path.Combine(directory, "settings.json");
            var store = new AppSettingsStore(path, null, 75);
            AppSettingsDocument fallback;

            using (var heldLock = new FileStream(
                path + ".lock",
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None))
            {
                fallback = store.Load();
                AssertEqual(
                    0.3,
                    fallback.Volume,
                    "Lock failure did not return normalized defaults.");
                AssertTrue(
                    store.IsReadOnlyFallback &&
                    !string.IsNullOrWhiteSpace(store.LastLoadWarning),
                    "Lock failure did not expose the read-only fallback warning.");
                // What this proves is that Save fails while ANOTHER PROCESS holds the settings lock: with the
                // lease held, WithFileLock's IOException fails it whether or not the read-only guard exists.
                AssertFalse(
                    store.Save(fallback),
                    "Save did not fail while another process held the settings lock.");
            }

            // The lock is FREE now, and this is the read that exercises the read-only-fallback guard. While the
            // lease was held the assertion above passed identically with `if (_writesBlockedByLoadFailure)
            // return false;` deleted from AppSettingsStore.Save, so that deletion survived CoreTests and the
            // mutation harness (RA-339). Once the lock frees, the guard is the only thing between a
            // read-only-fallback session and a settings.json rewritten from defaults: on that path _baseline
            // is null, so the merge copies every default field over the user's file. Asserted BEFORE the
            // reload below, which is what clears the flag.
            AssertFalse(
                store.Save(fallback),
                "A fallback snapshot was written once the lock freed: Save ignored the read-only fallback flag.");
            AssertFalse(
                File.Exists(path),
                "A fallback snapshot was written once the lock freed: settings.json exists before the reload.");

            AppSettingsDocument recovered = store.Load();
            AssertFalse(
                store.IsReadOnlyFallback,
                "A successful reload did not leave read-only fallback mode.");
            AssertTrue(
                string.IsNullOrEmpty(store.LastLoadWarning),
                "A successful reload retained the storage warning.");
            AssertTrue(
                File.Exists(path),
                "A successful reload did not persist fresh settings.");
            recovered.Volume = 0.6;
            AssertTrue(
                store.Save(recovered),
                "Settings remained unwritable after the lock was released.");
        }

        /// <summary>
        /// The launch rotation shifts with the CEILING and only Configure's trim applies the user's number
        /// (RA-231). Start() runs before settings exist, so a launch rotation with the field default of 2
        /// deleted diagnostics.2.log .. .19.log on every launch for anyone who kept more than two. Asserted
        /// on CONTENT, so a rotation that shifted the wrong file still fails; then the two settings that
        /// were already right (keep 1 and keep 2) are shown to end where they always did.
        /// </summary>
        private static void TestDiagnosticLogLaunchRotation()
        {
            string directory = NewDirectory("diaglog-launch");
            Func<int, string> slot = delegate(int i)
            {
                return Path.Combine(directory, i == 0 ? "diagnostics.log" : "diagnostics." + i + ".log");
            };

            // Five runs kept by a "keep 5" user, plus a stray .20 left by a larger setting.
            File.WriteAllText(slot(0), "run5");
            File.WriteAllText(slot(1), "run4");
            File.WriteAllText(slot(2), "run3");
            File.WriteAllText(slot(3), "run2");
            File.WriteAllText(slot(4), "run1");
            File.WriteAllText(slot(20), "past the ceiling");
            DiagnosticLog.RotateAtLaunchIn(directory);
            AssertFalse(File.Exists(slot(0)), "The launch rotation left the previous run's file in the live slot.");
            // The property the field-default rotation destroyed comes FIRST: with keep 2 the slots from .2 up
            // are deleted before the shift, so a mutant that rotates with 2 must fail on this line and not on
            // a later one that happens to read a slot it emptied.
            AssertTrue(
                File.Exists(slot(5)) && File.ReadAllText(slot(5)) == "run1" &&
                File.Exists(slot(4)) && File.ReadAllText(slot(4)) == "run2" &&
                File.Exists(slot(3)) && File.ReadAllText(slot(3)) == "run3",
                "The launch rotation discarded an archive a larger keep setting allows.");
            AssertTrue(
                File.Exists(slot(1)) && File.ReadAllText(slot(1)) == "run5" &&
                File.Exists(slot(2)) && File.ReadAllText(slot(2)) == "run4",
                "The launch rotation did not shift the newest runs up by one slot.");
            AssertFalse(File.Exists(slot(20)), "The launch rotation kept a file past the ceiling.");

            // Configure's trim then applies the user's number; keep counts the live file, so five means
            // four archives. The one just shifted out of slot 5 is the oldest and is the one to go.
            DiagnosticLog.TrimArchivesIn(directory, 5);
            AssertTrue(
                File.Exists(slot(4)) && !File.Exists(slot(5)),
                "Trimming to keep 5 did not leave exactly four archives.");

            // WITNESS keep = 2 (the field default): launch shift then trim ends with .1 alone, as before.
            for (int i = 1; i <= 20; i++) if (File.Exists(slot(i))) File.Delete(slot(i));
            File.WriteAllText(slot(0), "latest");
            File.WriteAllText(slot(1), "before");
            DiagnosticLog.RotateAtLaunchIn(directory);
            DiagnosticLog.TrimArchivesIn(directory, 2);
            AssertTrue(
                !File.Exists(slot(0)) && File.Exists(slot(1)) && File.ReadAllText(slot(1)) == "latest" &&
                !File.Exists(slot(2)),
                "At keep 2 the launch did not end with the previous run alone in .1.log.");

            // WITNESS keep = 1: nothing survives the launch but the file the new run will create.
            File.WriteAllText(slot(0), "only");
            DiagnosticLog.RotateAtLaunchIn(directory);
            DiagnosticLog.TrimArchivesIn(directory, 1);
            AssertTrue(
                !File.Exists(slot(0)) && !File.Exists(slot(1)),
                "At keep 1 an archive outlived the launch.");
        }

        /// <summary>
        /// The second allowed instance logs in a folder of its own (N-audit-1106-221). Both slots share one data
        /// root, so a second instance that rotated and trimmed the root moved the first instance's LIVE file to .1
        /// mid-run and deleted the run before it. Driven the way Start and Configure drive a launch: the launch
        /// rotation in the slot's folder, then the keep trim at its lowest setting, the one that deletes most.
        /// </summary>
        private static void TestDiagnosticLogSecondInstance()
        {
            string root = NewDirectory("diaglog-slots");
            string firstLive = Path.Combine(root, "diagnostics.log");
            string firstPrevious = Path.Combine(root, "diagnostics.1.log");
            AssertTrue(DiagnosticLog.DirectoryForSlot(root, 1) == root,
                "WITNESS the first instance does not log in the data root itself, where every earlier version did.");
            File.WriteAllText(firstLive, "first instance, live");
            File.WriteAllText(firstPrevious, "first instance, previous run");

            string second = DiagnosticLog.DirectoryForSlot(root, 2);
            Directory.CreateDirectory(second);
            File.WriteAllText(Path.Combine(second, "diagnostics.log"), "second instance, previous run");
            DiagnosticLog.RotateAtLaunchIn(second);
            DiagnosticLog.TrimArchivesIn(second, 1);

            AssertTrue(File.Exists(firstLive) && File.ReadAllText(firstLive) == "first instance, live",
                "The second instance's launch rotation moved the first instance's live log.");
            AssertTrue(File.Exists(firstPrevious) && File.ReadAllText(firstPrevious) == "first instance, previous run",
                "The second instance's keep trim deleted the first instance's previous run.");
            // WITNESS: the second instance's own launch did rotate, in its own folder.
            AssertFalse(File.Exists(Path.Combine(second, "diagnostics.log")),
                "The second instance's launch did not rotate its own log.");
        }

        /// <summary>
        /// The Run-key migration and removal (RA-267, RA-232), against a throwaway subkey: the redirect
        /// StartupRegistration honours for self-tests points every read and write below at
        /// HKCU\Software\DesktopAICompanion\SelfTest\CoreTests-&lt;run&gt;, deleted afterwards with each empty
        /// parent (the F290 discipline). Nothing here touches the user's real startup entry.
        /// </summary>
        private static void TestStartupRegistrationMigration()
        {
            const string variable = "DESKTOP_AI_COMPANION_STARTUP_TEST_KEY";
            string scratch = @"Software\DesktopAICompanion\SelfTest\CoreTests-" + Guid.NewGuid().ToString("N");
            string previous = Environment.GetEnvironmentVariable(variable);
            Environment.SetEnvironmentVariable(variable, scratch);
            try
            {
                AssertFalse(StartupRegistration.IsEnabled(), "A fresh scratch key already reads as enabled.");
                AssertFalse(StartupRegistration.MigrateLegacy(), "Migration reported a legacy entry where none existed.");
                using (RegistryKey probe = Registry.CurrentUser.OpenSubKey(scratch, false))
                    AssertTrue(probe == null || probe.GetValue(StartupRegistration.ValueName) == null,
                        "Migration with nothing to migrate wrote a Run value.");

                // The upgrade case: only the pre-rename value exists, pointing at the uninstalled product.
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(scratch))
                    key.SetValue(StartupRegistration.LegacyValueName, "\"C:\\old\\DesktopPet.exe\"");
                AssertTrue(StartupRegistration.IsEnabled(), "The legacy value alone did not read as enabled.");
                AssertTrue(StartupRegistration.MigrateLegacy(), "Migration did not report the legacy entry it found.");
                string expected = "\"" + Application.ExecutablePath + "\"";
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(scratch, false))
                {
                    AssertTrue(key != null && key.GetValue(StartupRegistration.LegacyValueName) == null,
                        "The pre-rename Run entry survived the migration.");
                    AssertEqual(expected, key.GetValue(StartupRegistration.ValueName) as string,
                        "The migrated Run entry does not point at this executable.");
                }
                AssertTrue(StartupRegistration.IsEnabled(), "The migrated entry does not read as enabled.");
                AssertFalse(StartupRegistration.MigrateLegacy(), "A second migration reported work to do.");

                // A current value Preferences already saved wins; the legacy one still goes.
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(scratch, true))
                {
                    key.SetValue(StartupRegistration.ValueName, "\"C:\\chosen\\DesktopAICompanion.exe\"");
                    key.SetValue(StartupRegistration.LegacyValueName, "\"C:\\old\\DesktopPet.exe\"");
                }
                AssertTrue(StartupRegistration.MigrateLegacy(), "Migration did not report the second legacy entry.");
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(scratch, false))
                {
                    AssertTrue(key.GetValue(StartupRegistration.LegacyValueName) == null,
                        "The second pre-rename entry survived the migration.");
                    AssertEqual("\"C:\\chosen\\DesktopAICompanion.exe\"",
                        key.GetValue(StartupRegistration.ValueName) as string,
                        "Migration overwrote a Run value Preferences had already saved.");
                }

                // The factory reset's removal: whatever is there goes, and a second call finds nothing.
                string detail;
                AssertEqual(StartupRegistration.RemovalOutcome.Removed, StartupRegistration.Remove(out detail),
                    "Removal did not report the entry it removed.");
                AssertFalse(StartupRegistration.IsEnabled(), "The Run entry survived the factory-reset removal.");
                AssertEqual(StartupRegistration.RemovalOutcome.Nothing, StartupRegistration.Remove(out detail),
                    "A second removal reported an entry to remove.");
                // ...including the value Set(true) writes, which is the one a real reset meets.
                StartupRegistration.Set(true);
                AssertTrue(StartupRegistration.IsEnabled(), "Set(true) did not register the entry.");
                AssertEqual(StartupRegistration.RemovalOutcome.Removed, StartupRegistration.Remove(out detail),
                    "Removal did not remove the entry Set(true) wrote.");
                AssertFalse(StartupRegistration.IsEnabled(), "The entry Set(true) wrote survived removal.");
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
                DeleteRegistryScratch(scratch);
            }
        }

        /// <summary>The scratch key, then each EMPTY parent up to and including Software\DesktopAICompanion,
        /// which the app never creates for itself, so an empty one is this run's leftover (F290's rule).
        /// HKCU\Software itself is never touched.</summary>
        private static void DeleteRegistryScratch(string scratch)
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(scratch, false); } catch { }
            string parent = scratch;
            while (true)
            {
                int cut = parent.LastIndexOf('\\');
                if (cut <= "Software".Length) break;
                parent = parent.Substring(0, cut);
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(parent, false))
                    {
                        if (key == null) continue;
                        if (key.SubKeyCount > 0 || key.ValueCount > 0) break;
                    }
                    Registry.CurrentUser.DeleteSubKey(parent, false);
                }
                catch { break; }
            }
        }

        /// <summary>
        /// The DOT export's title comment (RA-273): a title carrying CR or LF used to end the '#' comment and
        /// leave its remainder as DOT tokens ahead of `digraph`, so Graphviz refused the whole file. Every line
        /// before the digraph must be a comment; WITNESS: a plain title is written as given.
        /// </summary>
        private static void TestXmlToDotTitleComment()
        {
            var model = new XmlData.RootNode
            {
                Header = new XmlData.HeaderNode { Title = "two\r\nlines\nthree" },
                Animations = new XmlData.AnimationsNode
                {
                    Animation = new[]
                    {
                        new XmlData.AnimationNode
                        {
                            Id = 1,
                            Name = "walk",
                            Sequence = new XmlData.SequenceNode
                            {
                                Next = new[] { new XmlData.NextNode { Probability = 100, Value = 1 } },
                            },
                        },
                    },
                },
            };
            string dot = DesktopAICompanion.Tools.XmlToDot.ProcessXml(model);
            string[] lines = dot.Split('\n');
            int graphAt = Array.FindIndex(lines, l => l.StartsWith("digraph PetGraph {", StringComparison.Ordinal));
            AssertTrue(graphAt > 0, "The DOT export has no digraph line.");
            for (int i = 0; i < graphAt; i++)
                AssertTrue(lines[i].TrimEnd('\r').StartsWith("#", StringComparison.Ordinal),
                    "A line before the digraph is not a comment: '" + lines[i].TrimEnd('\r') + "'.");
            AssertTrue(lines[0].Contains("two lines three"), "The title's line breaks were not turned into spaces.");
            AssertTrue(dot.Contains("anim_1 [ label=\"walk (1)\" ]"), "The animation label is not in the export.");

            model.Header.Title = "Sheep";
            AssertTrue(
                DesktopAICompanion.Tools.XmlToDot.ProcessXml(model).StartsWith("# Convert Sheep to Graphviz", StringComparison.Ordinal),
                "A plain title was not written as given.");
        }

        /// <summary>
        /// The engine's kill fade (RA-235): seeded from what the pet shows, so a kill whose own ramp reached 0
        /// closes on its next tick without re-brightening, while a full-opacity kill still fades over ten ticks.
        /// </summary>
        private static void TestKillFade()
        {
            AssertEqual(1.0, KillFade.Seed(1.0), "A full-opacity kill was not seeded at full.");
            AssertEqual(0.0, KillFade.Seed(0.0), "A kill whose ramp reached 0 was re-seeded above 0.");
            AssertEqual(1.0, KillFade.Seed(double.NaN), "An unknown opacity was not seeded at full.");
            AssertEqual(1.0, KillFade.Seed(7.0), "An over-range opacity was not clamped.");

            double fade = KillFade.Seed(0.0);
            double shown;
            bool last = KillFade.Advance(ref fade, out shown);
            AssertTrue(last && shown == 0.0, "A kill that had faded to 0 did not close on its next tick, or re-brightened.");

            fade = KillFade.Seed(1.0);
            int ticks = 0;
            double previous = double.MaxValue;
            do
            {
                last = KillFade.Advance(ref fade, out shown);
                ticks++;
                AssertTrue(shown >= 0.0 && shown <= 1.0 && shown < previous, "The fade did not step down monotonically.");
                previous = shown;
            } while (!last && ticks < 100);
            AssertEqual(10, ticks, "A full-opacity kill did not fade over ten ticks.");
            AssertTrue(shown > 0.0999 && shown < 0.1001, "The last fade tick did not show one step of opacity.");
        }

        private static void TestScaleMapping()
        {
            AssertEqual(1, ScalePolicy.FactorFromLevel(1), "Scale level 1 did not map to 1x.");
            AssertEqual(2, ScalePolicy.FactorFromLevel(2), "Scale level 2 did not map to 2x.");
            AssertEqual(4, ScalePolicy.FactorFromLevel(3), "Scale level 3 did not map to 4x.");
            AssertEqual(1, ScalePolicy.FactorFromLevel(-1), "Low scale level did not clamp.");
            AssertEqual(4, ScalePolicy.FactorFromLevel(99), "High scale level did not clamp.");
            // The FRACTIONAL path is what frames and movement use (FitFactorForFrameD, ScaleD). Until
            // 2026-09-30 these pins held the integer Scale / FitFactorForFrame / StatusText instead, an API
            // production had stopped calling, so a regression in the shipped path could not fail them (F289).
            AssertEqual(42, ScalePolicy.ScaleD(21, 2.0), "Fractional scaling failed.");
            AssertEqual(int.MaxValue, ScalePolicy.ScaleD(int.MaxValue, 4.0), "Positive scaling did not saturate.");
            AssertEqual(int.MinValue, ScalePolicy.ScaleD(int.MinValue, 4.0), "Negative scaling did not saturate.");
            AssertEqual(
                4.0,
                ScalePolicy.FitFactorForFrameD(4.0, 64, 64, 256),
                "A frame that fits at 4x was downgraded.");
            AssertTrue(
                Math.Abs(ScalePolicy.FitFactorForFrameD(4.0, 65, 64, 256) - 256.0 / 65.0) < 1e-9,
                "A 4x frame over the limit was not capped to the limit.");
            AssertEqual(
                0.5,
                ScalePolicy.FitFactorForFrameD(0.25, 2, 64, 256),
                "A frame that would shrink below one pixel was not floored.");
            AssertEqual(
                ScalePolicy.MaximumFactorD,
                ScalePolicy.FitFactorForFrameD(99.0, 4, 4, 256),
                "A requested factor above the maximum was not clamped.");
        }

        private static void TestMonitorLayouts()
        {
            Rectangle[] monitors =
            {
                new Rectangle(0, 0, 1920, 1080),
                new Rectangle(1920, 0, 2560, 1440),
                new Rectangle(-1280, 0, 1280, 1024),
                new Rectangle(0, -1200, 1920, 1200),
                new Rectangle(0, 1080, 1600, 900),
                new Rectangle(-2560, -1440, 2560, 1440)
            };

            foreach (Rectangle monitor in monitors)
            {
                Point local = new Point(37, 59);
                Point expectedVirtual = new Point(monitor.X + 37, monitor.Y + 59);
                Point virtualPoint = DesktopGeometry.MonitorLocalToVirtual(local, monitor);
                AssertEqual(expectedVirtual, virtualPoint, "Monitor-local to virtual conversion failed.");
                AssertEqual(
                    local,
                    DesktopGeometry.VirtualToMonitorLocal(virtualPoint, monitor),
                    "Virtual to monitor-local round trip failed.");
            }
        }

        private static void TestCaptureMonitorSelection()
        {
            Rectangle primary = new Rectangle(0, 0, 1920, 1080);
            Rectangle left = new Rectangle(-2560, -200, 2560, 1440);
            Rectangle upper = new Rectangle(0, -1200, 1920, 1200);
            Rectangle[] monitors = { primary, left, upper };

            AssertEqual(
                left,
                DesktopGeometry.SelectCaptureMonitor(
                    new Rectangle(-2300, 40, 1200, 900),
                    primary,
                    monitors),
                "A foreground window on the left monitor selected primary.");
            AssertEqual(
                upper,
                DesktopGeometry.SelectCaptureMonitor(
                    new Rectangle(100, -1100, 1500, 900),
                    left,
                    monitors),
                "A foreground window on the upper monitor selected the pet monitor.");
            AssertEqual(
                left,
                DesktopGeometry.SelectCaptureMonitor(
                    Rectangle.Empty,
                    left,
                    monitors),
                "Missing foreground geometry did not fall back to the pet monitor.");
            AssertEqual(
                primary,
                DesktopGeometry.SelectCaptureMonitor(
                    new Rectangle(5000, 300, 500, 500),
                    left,
                    monitors),
                "An off-screen foreground window did not select the nearest monitor.");
            AssertEqual(
                left,
                DesktopGeometry.SelectCaptureMonitor(
                    new Rectangle(-500, 100, 1000, 800),
                    left,
                    monitors),
                "Equal monitor overlap did not prefer the pet's monitor.");

            // BUG-003(b): capture follows the COMPANION, not the foreground window. The regression this
            // pins is the reported one -- companion on the left display, active window on the primary,
            // capture showing the primary.
            AssertEqual(
                left,
                DesktopGeometry.SelectCompanionMonitor(left, monitors),
                "A companion on the left monitor did not select the left monitor.");
            AssertEqual(
                upper,
                DesktopGeometry.SelectCompanionMonitor(upper, monitors),
                "A companion on the upper monitor did not select the upper monitor.");
            // A stale or bogus companion rect must still resolve to a REAL monitor, or the capture reads
            // black. Nearest wins, which is the same rule an off-screen foreground window gets.
            AssertEqual(
                primary,
                DesktopGeometry.SelectCompanionMonitor(new Rectangle(5000, 300, 500, 500), monitors),
                "An off-screen companion rect did not select the nearest monitor.");
            // No monitors reported at all: hand the input back rather than inventing geometry.
            AssertEqual(
                left,
                DesktopGeometry.SelectCompanionMonitor(left, new Rectangle[0]),
                "An empty monitor list did not return the companion's own bounds.");
        }

        private static void TestWindowLandingCoordinateSentinel()
        {
            AssertTrue(
                DesktopGeometry.CrossesDescendingBoundary(100.75, 0.30, 101),
                "A fractional downward step crossing a window top was missed.");
            AssertFalse(
                DesktopGeometry.CrossesDescendingBoundary(100.75, 0.20, 101),
                "A fractional downward step short of a window top collided early.");
            AssertFalse(
                DesktopGeometry.CrossesDescendingBoundary(101.0, 0.30, 101),
                "A pet already at a window top was treated as newly crossing it.");

            WindowTopHit upperMonitor = WindowTopHit.At(-875);
            AssertTrue(
                upperMonitor.Found && upperMonitor.Top == -875,
                "A negative upper-monitor window coordinate was treated as no hit.");

            WindowTopHit formerlyAmbiguous = WindowTopHit.At(-1);
            AssertTrue(
                formerlyAmbiguous.Found && formerlyAmbiguous.Top == -1,
                "The former -1 sentinel is not usable as a real window coordinate.");

            AssertFalse(
                WindowTopHit.None.Found,
                "The explicit no-window result was marked as a hit.");
        }

        private static void TestWindowFollowRelativeScaling()
        {
            int scaledLeft;
            AssertTrue(
                DesktopGeometry.TryScaleWindowRelativeX(
                    150,
                    100,
                    300,
                    400,
                    800,
                    out scaledLeft),
                "A valid window resize was rejected.");
            AssertEqual(
                500,
                scaledLeft,
                "The pet's relative horizontal position was not preserved.");

            AssertFalse(
                DesktopGeometry.TryScaleWindowRelativeX(
                    150,
                    100,
                    100,
                    400,
                    800,
                    out scaledLeft),
                "A collapsed previous window was accepted as a divisor.");
            AssertFalse(
                DesktopGeometry.TryScaleWindowRelativeX(
                    150,
                    100,
                    300,
                    400,
                    400,
                    out scaledLeft),
                "A collapsed current window was accepted.");

            AssertTrue(
                DesktopGeometry.TryScaleWindowRelativeX(
                    int.MaxValue,
                    int.MinValue,
                    int.MinValue + 1,
                    int.MinValue,
                    int.MaxValue,
                    out scaledLeft),
                "A large positive resize offset was rejected.");
            AssertEqual(
                int.MaxValue,
                scaledLeft,
                "A large positive resize offset did not saturate safely.");

            AssertTrue(
                DesktopGeometry.TryScaleWindowRelativeX(
                    int.MinValue,
                    int.MaxValue - 1,
                    int.MaxValue,
                    int.MinValue,
                    int.MaxValue,
                    out scaledLeft),
                "A large negative resize offset was rejected.");
            AssertEqual(
                int.MinValue,
                scaledLeft,
                "A large negative resize offset did not saturate safely.");
        }

        /// <summary>
        /// Through the surface production uses (Add, Remove, Drain), since RA-252 removed the Count and
        /// FirstOrDefault that only this group read: exactly-once tracking is Add's return value, and the
        /// count is what Drain hands over and what a second Drain finds left.
        /// </summary>
        private static void TestRetiringPetRuntimeOwnership()
        {
            var registry = new RetiringValueRegistry<object>();
            object retiring = new object();
            object second = new object();
            AssertTrue(
                registry.Add(retiring) &&
                !registry.Add(retiring) &&
                registry.Add(second),
                "Retiring runtime owners were not tracked exactly once.");

            IList<object> reloadDrain = registry.Drain();
            AssertEqual(
                2,
                reloadDrain.Count,
                "Reload did not capture every retiring runtime owner.");
            AssertTrue(
                reloadDrain.Contains(retiring) && reloadDrain.Contains(second),
                "Reload handed over an owner it was not tracking.");
            AssertEqual(
                0,
                registry.Drain().Count,
                "Reload left a retiring owner attached to disposed runtime state.");
            AssertFalse(
                registry.Remove(retiring),
                "A drained retiring owner remained registered.");
            AssertTrue(
                registry.Add(retiring) && registry.Remove(retiring) && registry.Drain().Count == 0,
                "An owner removed before the drain was still handed over.");
        }

        private static void TestSpeechGeometryAndUnicode()
        {
            string emojiText = "A" + char.ConvertFromUtf32(0x1F642) + "B";
            int afterAscii =
                UnicodeTextProgress.NextCodePointBoundary(emojiText, 0);
            int afterEmoji =
                UnicodeTextProgress.NextCodePointBoundary(
                    emojiText,
                    afterAscii);
            AssertEqual(1, afterAscii, "The typewriter skipped the first character.");
            AssertEqual(
                3,
                afterEmoji,
                "The typewriter exposed half of a UTF-16 surrogate pair.");
            AssertTrue(
                char.ConvertToUtf32(emojiText, afterAscii) == 0x1F642,
                "The complete emoji was not available at the next paint boundary.");

            string emoji = char.ConvertFromUtf32(0x1F642);
            string fitsExactly = new string('a', 14) + emoji;
            string splitAtBoundary = new string('a', 15) + emoji;
            string afterBoundary = new string('a', 16) + emoji;
            AssertEqual(
                fitsExactly,
                UnicodeTextProgress.TruncateAtCodePointBoundary(
                    fitsExactly,
                    16),
                "Pet-name truncation removed an emoji that fit exactly.");
            AssertEqual(
                new string('a', 15),
                UnicodeTextProgress.TruncateAtCodePointBoundary(
                    splitAtBoundary,
                    16),
                "Pet-name truncation retained half of a surrogate pair.");
            AssertEqual(
                new string('a', 16),
                UnicodeTextProgress.TruncateAtCodePointBoundary(
                    afterBoundary,
                    16),
                "Pet-name truncation crossed the 16-code-unit boundary.");

            SpriteSpeechAnchor leftFacing =
                DesktopGeometry.GetSpriteSpeechAnchor(
                    -40.5,
                    100.25,
                    120,
                    80,
                    true);
            SpriteSpeechAnchor rightFacing =
                DesktopGeometry.GetSpriteSpeechAnchor(
                    -40.5,
                    100.25,
                    120,
                    80,
                    false);
            AssertEqual(-0.5, leftFacing.X,
                "Left-facing mouth did not use the full logical sprite width.");
            AssertEqual(39.5, rightFacing.X,
                "Right-facing mouth did not use the full logical sprite width.");
            AssertEqual(100.25, leftFacing.Top,
                "Speech anchor top did not use the logical sprite top.");
            AssertEqual(180.25, leftFacing.Bottom,
                "Speech anchor bottom did not use the full logical sprite height.");
        }

        // "Child-position coordinate reproduction" stood here until N-audit-1106-336 (2026-11-07). It re-did the child
        // arithmetic inline (parentLocal + offset, then MonitorLocalToVirtual), so it re-tested the converter pair that
        // TestMonitorLayouts pins (on the same negative-origin monitor) and could not fail on what its label named:
        // FormCompanion applying the monitor origin twice. FormCompanion is not compiled here, so that is now a source
        // invariant in tests/runtime-hardening-selftest.ps1 (w3-tests-core-1), which asserts each crossing's argument.

        private static void TestMetricsAndFullscreen()
        {
            Rectangle monitor = new Rectangle(-1920, 1200, 1920, 1080);
            Rectangle workArea = new Rectangle(-1920, 1200, 1920, 1040);
            ScreenMetrics metrics = DesktopGeometry.Metrics(monitor, workArea);
            AssertEqual(1920, metrics.ScreenWidth, "Screen width included an origin.");
            AssertEqual(1080, metrics.ScreenHeight, "Screen height included an origin.");
            AssertEqual(1920, metrics.WorkAreaWidth, "Work-area width included an origin.");
            AssertEqual(1040, metrics.WorkAreaHeight, "Work-area height included an origin.");
            AssertEqual(
                new Point(-960, 1740),
                DesktopGeometry.Center(monitor),
                "Rectangle center swapped or ignored an axis.");

            AssertTrue(
                DesktopGeometry.IsFullscreenOnMonitor(monitor, monitor),
                "Exact monitor bounds were not detected as fullscreen.");
            AssertFalse(
                DesktopGeometry.IsFullscreenOnMonitor(
                    new Rectangle(-1800, 1300, 800, 600), monitor),
                "A normal window was detected as fullscreen.");
            AssertFalse(
                DesktopGeometry.IsFullscreenOnMonitor(
                    new Rectangle(0, 0, 1920, 1080), monitor),
                "A fullscreen window on another monitor matched this monitor.");
            AssertFalse(
                DesktopGeometry.IsFullscreenOnMonitor(
                    new Rectangle(-1800, 1200, 1920, 1080), monitor),
                "A monitor-sized window shifted right was detected as fullscreen.");
            AssertFalse(
                DesktopGeometry.IsFullscreenOnMonitor(
                    new Rectangle(-2040, 1200, 1920, 1080), monitor),
                "A monitor-sized window shifted left was detected as fullscreen.");
            AssertFalse(
                DesktopGeometry.IsFullscreenOnMonitor(
                    new Rectangle(-1920, 1260, 1920, 1080), monitor),
                "A monitor-sized window shifted down was detected as fullscreen.");
            AssertTrue(
                DesktopGeometry.IsFullscreenOnMonitor(
                    new Rectangle(-1930, 1190, 1940, 1100), monitor),
                "A window covering the complete monitor was not detected as fullscreen.");
            AssertFalse(
                DesktopGeometry.IsFullscreenOnMonitor(Rectangle.Empty, monitor),
                "An empty window was detected as fullscreen.");

            // ChooseRelocationTarget: move a pet off a blocked monitor to the nearest free one.
            var mons = new System.Collections.Generic.List<Rectangle>
            {
                new Rectangle(0, 0, 1920, 1080),
                new Rectangle(1920, 0, 1920, 1080),
                new Rectangle(5000, 0, 1920, 1080),
            };
            AssertEqual(-1,
                DesktopGeometry.ChooseRelocationTarget(0, mons, new[] { false, true, true }),
                "Relocation fired even though the current monitor was clear.");
            AssertEqual(1,
                DesktopGeometry.ChooseRelocationTarget(0, mons, new[] { true, false, false }),
                "Blocked monitor 0 did not relocate to the nearer free monitor 1.");
            AssertEqual(1,
                DesktopGeometry.ChooseRelocationTarget(2, mons, new[] { false, false, true }),
                "Blocked monitor 2 did not pick the nearest free monitor by center distance.");
            AssertEqual(-1,
                DesktopGeometry.ChooseRelocationTarget(0, mons, new[] { true, true, true }),
                "Relocation returned a target when every monitor was blocked.");
            AssertEqual(-1,
                DesktopGeometry.ChooseRelocationTarget(0, mons, new[] { true, false }),
                "Mismatched monitor/blocked lengths were not rejected.");
            AssertEqual(-1,
                DesktopGeometry.ChooseRelocationTarget(5, mons, new[] { true, true, true }),
                "Out-of-range current index was not rejected.");
        }

        private static string NewDirectory(params string[] parts)
        {
            string path = _testRoot;
            foreach (string part in parts)
                path = Path.Combine(path, part);
            Directory.CreateDirectory(path);
            return path;
        }

        private static void WriteLegacyUserSettings(string path, string name, string value)
        {
            File.WriteAllText(
                path,
                "<configuration><userSettings><DesktopAICompanion.Properties.Settings>" +
                "<setting name=\"" + name + "\" serializeAs=\"String\"><value>" +
                value + "</value></setting></DesktopAICompanion.Properties.Settings></userSettings>" +
                "</configuration>",
                new UTF8Encoding(false));
        }

        private static void AssertPathEqual(string expected, string actual)
        {
            AssertTrue(SameDirectory(expected, actual), "Expected path '" + expected + "', got '" + actual + "'.");
        }

        /// <summary>The comparison AssertPathEqual makes, as a predicate, for the groups that need to ask
        /// "is it either of these" rather than assert one.</summary>
        private static bool SameDirectory(string expected, string actual)
        {
            return string.Equals(
                Path.GetFullPath(expected).TrimEnd('\\', '/'),
                Path.GetFullPath(actual).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);
        }

        private static void AssertBytesEqual(byte[] expected, byte[] actual, string message)
        {
            if (expected.Length != actual.Length)
                throw new InvalidOperationException(message);
            for (int index = 0; index < expected.Length; index++)
            {
                if (expected[index] != actual[index])
                    throw new InvalidOperationException(message);
            }
        }

        private static void AssertTrue(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static void AssertFalse(bool condition, string message)
        {
            AssertTrue(!condition, message);
        }

        private static void AssertEqual<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new InvalidOperationException(
                    message + " Expected '" + expected + "', got '" + actual + "'.");
            }
        }

        private static void AssertThrows<TException>(Action action, string message)
            where TException : Exception
        {
            try
            {
                action();
            }
            catch (TException)
            {
                return;
            }
            throw new InvalidOperationException(message);
        }
    }
}
