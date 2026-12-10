using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.Plugins
{
    /// <summary>
    /// --petstudio-selftest: proves the Companion Studio module loads through the real AssemblyLoadContext and that
    /// its analysis agrees with the host's own validator.
    ///
    /// The agreement half is the point. Companion Studio source-links the host's parser rather than copying it, and
    /// the whole justification for that is "its verdict cannot drift from what the host will actually run".
    /// That is a claim worth testing rather than asserting: the module's analyzer and the host's
    /// CompanionXmlValidator are run over the same inputs and required to reach the same conclusion.
    ///
    /// Reflected, because the base keeps no compile-time reference to any module. Skips-pass if absent.
    /// </summary>
    internal static class PetStudioModuleSelfTest
    {
        internal const string FilesFlag = "--petstudio-files-selftest";
        private const string FilesMarker = "dp-petstudio-files-selftest.txt";

        internal static bool RunFiles()
        {
            var sb = new StringBuilder();
            string scratch = null;
            bool ok = false;
            try
            {
                scratch = Path.Combine(Path.GetTempPath(), SelfTestScratch.NameFor("petstudio-files"));
                Directory.CreateDirectory(scratch);
                ok = CheckStudioInstallFile(sb, Path.Combine(scratch, "editor-install"));
                ok &= CheckDeniedAuthoringInstall(sb);
                ok &= RunModuleFileChecks(sb, scratch);
            }
            catch (Exception ex) { ok = false; sb.AppendLine("FAIL: Studio file checks threw " + ex.GetBaseException()); }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(scratch, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            string report = sb.ToString() + (ok ? "RESULT=PASS" : "RESULT=FAIL") + Environment.NewLine;
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), FilesMarker), report); }
            catch (Exception ex)
            {
                Console.Error.WriteLine(sb.ToString() + "FAIL: could not write " + FilesMarker + " (" + ex.Message + ")" +
                    Environment.NewLine + "RESULT=FAIL");
                return false;
            }
            Console.Out.Write(report);
            return ok;
        }

        private static bool CheckDeniedAuthoringInstall(StringBuilder sb)
        {
            ICompanionManager manager = new DenyingCompanionManager();
            var authoring = manager as ICompanionAuthoringInstall;
            string hash, keptFile, inspectError, installError;
            bool denied = authoring != null
                && !authoring.InspectInstallTarget("draft", out hash, out inspectError)
                && hash == null && inspectError != null && inspectError.Contains("Companions permission")
                && !authoring.InstallInspectedType("draft", "<xml/>", null, out keptFile, out installError)
                && keptFile == null && installError != null && installError.Contains("Companions permission");
            return Check(sb, "Studio authoring inspection and install both return the permission refusal", denied);
        }

        private static bool RunModuleFileChecks(StringBuilder sb, string scratch)
        {
            string bundled = Path.Combine(AppContext.BaseDirectory, "modules", "petstudio");
            if (!Check(sb, "Studio file checks require the bundled PetStudio.dll", File.Exists(Path.Combine(bundled, "PetStudio.dll"))))
                return false;
            string modulesRoot = Path.Combine(scratch, "modules");
            SelfTestScratch.CopyTree(bundled, Path.Combine(modulesRoot, "petstudio"));
            using (var loader = new ModuleHost { DataRootForSelfTest = Path.Combine(scratch, "module-data") })
            {
                int loaded = loader.LoadFrom(modulesRoot, new RecordingHost(), s => sb.AppendLine("  " + s));
                if (!Check(sb, "the isolated Studio file-check payload loads", loaded == 1 && loader.Modules.Count == 1)) return false;
                IModule studio = loader.Modules[0];
                if (!Check(sb, "the file-check payload identifies itself as petstudio", studio.Info?.Id == "petstudio")) return false;
                MethodInfo run = studio.GetType().GetMethod("FileSelfTest", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(string).MakeByRefType() }, null);
                if (!Check(sb, "the loaded Studio provides FileSelfTest(out string)",
                    run != null && run.ReturnType == typeof(bool) && run.GetParameters()[0].IsOut)) return false;
                object[] arguments = new object[] { null };
                bool passed = (bool)run.Invoke(null, arguments);
                string detail = arguments[0] as string ?? "";
                bool sawAssertion = false, sawFailure = false;
                foreach (string row in detail.Split('\n'))
                {
                    string line = row.TrimEnd('\r');
                    if (line.Length == 0 || line == "RESULT=PASS" || line == "RESULT=FAIL") continue;
                    if (line.StartsWith("PASS: ", StringComparison.Ordinal) || line.StartsWith("FAIL: ", StringComparison.Ordinal))
                        sawAssertion = true;
                    if (line.StartsWith("FAIL: ", StringComparison.Ordinal) || line.StartsWith("EXC: ", StringComparison.Ordinal) ||
                        line.StartsWith("SKIP: ", StringComparison.Ordinal)) sawFailure = true;
                    sb.AppendLine(line);
                }
                if (!Check(sb, "the loaded Studio returned file-check assertions", sawAssertion)) return false;
                return passed && !sawFailure;
            }
        }

        public static bool Run()
        {
            var sb = new StringBuilder();
            bool ok = true;
            string tempRoot = null;
            try
            {
                string bundled = Path.Combine(AppContext.BaseDirectory, "modules", "petstudio");
                if (!Directory.Exists(bundled))
                {
                    sb.AppendLine("SKIP: no bundled petstudio module at " + bundled);
                    return Finish(sb, true);
                }

                // Isolate so the recording host reflects this module's Init alone. The WHOLE tree (F354):
                // the shipped payload carries a native\ folder, and a top-level copy loaded a module without
                // it, on a code path no installed copy takes.
                tempRoot = SelfTestScratch.Create("petstudio");
                string dest = Path.Combine(tempRoot, "petstudio");
                SelfTestScratch.CopyTree(bundled, dest);
                ok &= Check(sb, "WITNESS the shipped petstudio payload carries a native\\ subfolder",
                    Directory.Exists(Path.Combine(bundled, "native")));
                ok &= Check(sb, "the isolated copy carries the module's subfolders (native\\), not only its top-level files",
                    Directory.Exists(Path.Combine(dest, "native")) &&
                    Directory.GetFiles(Path.Combine(dest, "native"), "*", SearchOption.AllDirectories).Length ==
                    Directory.GetFiles(Path.Combine(bundled, "native"), "*", SearchOption.AllDirectories).Length);

                var host = new RecordingHost();
                using (var loader = new ModuleHost())
                {
                    int loaded = loader.LoadFrom(tempRoot, host, s => sb.AppendLine("  " + s));
                    ok &= Check(sb, "exactly one module loaded (isolated)", loaded == 1);

                    IModule studio = null;
                    foreach (IModule m in loader.Modules)
                        if (m != null && m.Info != null &&
                            string.Equals(m.Info.Id, "petstudio", StringComparison.OrdinalIgnoreCase))
                            studio = m;
                    ok &= Check(sb, "petstudio module reports its id", studio != null);
                    if (studio == null) return Finish(sb, false);

                    ok &= Check(sb, "declares Pets + Storage",
                        studio.Info.Permissions.HasFlag(ModulePermissions.Companions) &&
                        studio.Info.Permissions.HasFlag(ModulePermissions.Storage));
                    // LaunchProcess too (N-petstudio-05): F226 made the studio disclose that it spawns dwebp, and
                    // ffmpeg when present, and only the module's own self-test pinned the disclosure, so the host's
                    // reading of the manifest could not notice it gone. WITNESS the declaration is not a blanket.
                    ok &= Check(sb, "declares LaunchProcess (F226: it spawns dwebp, and ffmpeg when present)",
                        studio.Info.Permissions.HasFlag(ModulePermissions.LaunchProcess));
                    ok &= Check(sb, "WITNESS the declaration is not a blanket: Microphone, which nothing here uses, is not declared",
                        !studio.Info.Permissions.HasFlag(ModulePermissions.Microphone));
                    // Animation, because "Preview highlighted action" calls IHost.TryPlayAnimation. Asserted
                    // even though CompanionHost does NOT gate that verb on it -- TryPlayAnimation takes no
                    // moduleId, so there is no caller identity to check and the declaration unlocks nothing.
                    // It is the module's honest statement of what it does, and an undeclared capability that
                    // happens to work is exactly the thing nobody notices has been dropped.
                    ok &= Check(sb, "declares Animation (it plays animations on the preview)",
                        studio.Info.Permissions.HasFlag(ModulePermissions.Animation));
                    // It needs the companion-manager verbs, so it must declare a host floor at all rather
                    // than loading into anything. This used to assert MinHostVersion != "1.0.0", using
                    // "1.0.0" as a stand-in for "the module named no real floor" -- which stopped being
                    // true when the whole product rebased TO 1.0.0. The capability itself is asserted on
                    // the line above through the Companions permission; what is left to check here is that
                    // a floor is declared and is a parseable version rather than a placeholder string.
                    Version parsedFloor;
                    ok &= Check(sb, "declares a parseable MinHostVersion floor",
                        !string.IsNullOrEmpty(studio.Info.MinHostVersion) &&
                        Version.TryParse(studio.Info.MinHostVersion, out parsedFloor));
                    ok &= Check(sb, "contributes a tray item and an options pane",
                        host.TrayItems.Count >= 1 && host.OptionsPanes.Count >= 1);
                    ok &= Check(sb, "the tray item ships an icon (embedded PNG resolves)",
                        host.TrayItems.Count >= 1 && host.TrayItems[0].IconPng != null && host.TrayItems[0].IconPng.Length > 0);
                    // The ACTION, not the array: `Actions != null` passed on an empty array and on any other
                    // action, while the one thing worth pinning -- that the studio can be opened from the
                    // settings window -- was not pinned (F355). The label ends in U+2026, hence StartsWith.
                    PaneAction openStudio = null;
                    if (host.OptionsPanes.Count > 0 && host.OptionsPanes[0].Actions != null)
                        foreach (PaneAction action in host.OptionsPanes[0].Actions)
                            if (action != null && action.Label != null &&
                                action.Label.StartsWith("Open Companion Studio", StringComparison.Ordinal))
                                openStudio = action;
                    ok &= Check(sb, "opening the studio is offered as a pane action (labelled, with an InvokeAsync)",
                        openStudio != null && openStudio.InvokeAsync != null);

                    ok &= PlayOnPreviewIsOfferedOnlyWhenUsable(sb, studio.GetType().Assembly);
                    ok &= AnalyzerAgreesWithTheHost(sb, studio.GetType().Assembly);
                    ok &= FixtureCarriesTheBundledGraph(sb, studio.GetType().Assembly);
                    ok &= DirectoryPolicyHolds(sb, studio.GetType().Assembly);
                    ok &= ThemeFollowsTheHost(sb, studio.GetType().Assembly);
                    ok &= ImportEngineIsWired(sb, studio.GetType().Assembly);
                    ok &= BehaviourChainIsSound(sb, studio.GetType().Assembly);
                    ok &= ModuleChecksPass(sb, studio.GetType().Assembly,
                        "DesktopAICompanion.PetStudioModule.AnimCapabilitySelfCheck",
                        "the map reports what each animation DOES, not just its name");
                    ok &= ModuleChecksPass(sb, studio.GetType().Assembly,
                        "DesktopAICompanion.PetStudioModule.TickStudioSelfCheck",
                        "a tick-clock companion validates in Studio, walks with the tick edges, and the debugger refuses it by name");
                    ok &= StudioRunsTheAppsFeatures(sb, studio.GetType().Assembly);

                    loader.ShutdownAll(s => sb.AppendLine("  " + s));
                }
                ok &= CheckStudioInstallFile(sb, Path.Combine(tempRoot, "editor-install"));
            }
            catch (Exception ex) { ok = false; sb.AppendLine("EXC: " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                // Expected to fail: the collectible ALC unloads asynchronously, so the module DLL is still
                // mapped. Reported rather than swallowed; the next run's sweep collects the directory.
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(tempRoot, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return Finish(sb, ok);
        }

        /// <summary>
        /// The studio's window theme must follow IHost.IsDarkTheme, not the OS. Only the host knows whether the
        /// user's light/dark/SYSTEM choice resolves to dark, so a module reading the registry is right only while
        /// the host sits on "system" and wrong the moment someone pins the opposite. Driven both ways here, which
        /// is exactly what the retired DESKTOP_AI_COMPANION_FORCE_THEME env override existed to allow.
        /// </summary>
        private static bool ThemeFollowsTheHost(StringBuilder sb, Assembly moduleAssembly)
        {
            Type theme = moduleAssembly.GetType("DesktopAICompanion.PetStudioModule.PetStudioTheme");
            if (!Check(sb, "module exposes PetStudioTheme", theme != null)) return false;
            MethodInfo current = theme.GetMethod("Current", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (!Check(sb, "PetStudioTheme exposes Current(IHost)", current != null)) return false;
            FieldInfo dark = theme.GetField("Dark", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (!Check(sb, "PetStudioTheme exposes Dark", dark != null)) return false;

            bool ok = true;
            ok &= Check(sb, "a dark host gives a dark theme",
                (bool)dark.GetValue(current.Invoke(null, new object[] { new RecordingHost { IsDarkTheme = true } })));
            ok &= Check(sb, "a light host gives a light theme",
                !(bool)dark.GetValue(current.Invoke(null, new object[] { new RecordingHost { IsDarkTheme = false } })));
            // No host at all must not throw: a wrong-but-readable window beats an exception, and it is the
            // direction the host's own resolver fails in too.
            ok &= Check(sb, "no host falls back to light",
                !(bool)dark.GetValue(current.Invoke(null, new object[] { null })));
            return ok;
        }

        /// <summary>
        /// "Preview highlighted action" must be offered only when it can do something: a host, a LIVE preview,
        /// and a NAMED selection. The name is the condition that is easy to lose, because IHost.TryPlayAnimation
        /// resolves by name against the running pet's XML, so an unnamed animation cannot be requested at all
        /// however clearly the map draws it.
        ///
        /// Asserts the RULE, not the button: the four pieces of WPF state that feed it are unreachable headless,
        /// and a rule that silently inverts is the failure worth catching. All four combinations are driven,
        /// because "returns false always" passes any single negative case on its own.
        /// </summary>
        private static bool PlayOnPreviewIsOfferedOnlyWhenUsable(StringBuilder sb, Assembly moduleAssembly)
        {
            Type window = moduleAssembly.GetType("DesktopAICompanion.PetStudioModule.PetStudioWindow");
            if (!Check(sb, "module exposes PetStudioWindow", window != null)) return false;
            MethodInfo can = window.GetMethod("CanPlayOnPreview", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (!Check(sb, "PetStudioWindow exposes CanPlayOnPreview(host, alive, name)", can != null)) return false;

            Func<bool, bool, string, bool> rule = delegate (bool host, bool alive, string name)
            {
                return (bool)can.Invoke(null, new object[] { host, alive, name });
            };

            bool ok = true;
            ok &= Check(sb, "offered with a host, a live preview and a named selection", rule(true, true, "jump"));
            ok &= Check(sb, "withheld with no host", !rule(false, true, "jump"));
            ok &= Check(sb, "withheld with no live preview", !rule(true, false, "jump"));
            ok &= Check(sb, "withheld with nothing selected", !rule(true, true, null));
            ok &= Check(sb, "withheld when the selected animation has no name", !rule(true, true, "   "));
            return ok;
        }

        /// <summary>
        /// Companion Studio now hosts the Shimeji import flow, so the conversion engine must be source-compiled into
        /// this module's own assembly (not a dropped reference) and its bundled base conf must travel embedded.
        /// A full convert is already gated by the CLI's engine self-tests; this proves the wiring survived: the
        /// engine type is present and its embedded base conf parses to the reference census (91 actions).
        /// </summary>
        private static bool ImportEngineIsWired(StringBuilder sb, Assembly moduleAssembly)
        {
            Type engine = moduleAssembly.GetType("DesktopAICompanion.Tools.ShimejiConvert.ShimejiEngine");
            if (!Check(sb, "module compiles in ShimejiEngine (Shimeji import wired)", engine != null)) return false;
            bool ok = Check(sb, "ShimejiEngine exposes ConvertSkin",
                engine.GetMethod("ConvertSkin", BindingFlags.Static | BindingFlags.Public) != null);

            Type parser = moduleAssembly.GetType("DesktopAICompanion.Tools.ShimejiConvert.Shimeji.ShimejiParser");
            MethodInfo bundled = parser != null
                ? parser.GetMethod("ParseBundledConf", BindingFlags.Static | BindingFlags.Public)
                : null;
            if (!Check(sb, "ShimejiParser exposes ParseBundledConf", bundled != null)) return false;
            try
            {
                object cfg = bundled.Invoke(null, null);
                object actionsObj = null;
                FieldInfo f = cfg.GetType().GetField("Actions");
                if (f != null) actionsObj = f.GetValue(cfg);
                else { PropertyInfo p = cfg.GetType().GetProperty("Actions"); if (p != null) actionsObj = p.GetValue(cfg); }
                var actions = actionsObj as System.Collections.ICollection;
                ok &= Check(sb, "bundled base conf embeds and parses (91 actions)", actions != null && actions.Count == 91);
                // The BEHAVIOURS half too. The actions census says nothing about behaviors.xml (groups come
                // from the classifier alone), so the module's embedded copy of that file could vanish and
                // this check would still print the census intact (F442). A frequency table with entries is
                // what proves the second resource parsed.
                object frequencyObj = null;
                FieldInfo ff = cfg.GetType().GetField("BehaviorFrequency");
                if (ff != null) frequencyObj = ff.GetValue(cfg);
                var frequencies = frequencyObj as System.Collections.ICollection;
                ok &= Check(sb, "bundled base behaviours embed and parse (frequency table populated)",
                    frequencies != null && frequencies.Count > 0);
            }
            catch (Exception ex)
            {
                ok &= Check(sb, "bundled base conf parses without throwing (" + ex.GetType().Name + ": " + ex.Message + ")", false);
            }
            return ok;
        }

        /// <summary>
        /// The behaviour debugger compiles a timeline into a throwaway pet, and the host is the thing that has
        /// to run it, so the host gates the assertions even though they live module-side.
        ///
        /// Module-side because the alternative is unreadable: the checks need an IList&lt;ChainStep&gt; and an
        /// IDictionary&lt;int, AnimNode&gt; of types the base cannot reference, so building them from here would
        /// test the reflection as much as the logic. The host supplies the FIXTURE (its own bundled pet, which
        /// is the one pet guaranteed to exist and to be valid) and folds the module's verdict in, so a broken
        /// chain compiler still fails the gate rather than being reported only inside the module.
        ///
        /// A missing entry point is a FAILURE, not a skip. The whole value of these assertions is that they run
        /// on every gate, and a rename that silently stopped invoking them would leave the gate green.
        /// </summary>
        private static bool BehaviourChainIsSound(StringBuilder sb, Assembly moduleAssembly)
        {
            return ModuleChecksPass(sb, moduleAssembly,
                "DesktopAICompanion.PetStudioModule.BehaviourChainSelfCheck",
                "behaviour timeline compiles deterministic, host-valid debug pets");
        }

        /// <summary>
        /// Invoke one module-side <c>RunChecks(string fixturePetXml, out string detail)</c> and fold its
        /// verdict in, echoing its lines so a failure names the assertion rather than the group.
        ///
        /// A missing type or method is a FAILURE, not a skip. These assertions are worth having only because
        /// they run on every gate, and a rename that quietly stopped invoking them would leave it green.
        /// </summary>
        private static bool ModuleChecksPass(StringBuilder sb, Assembly moduleAssembly, string typeName, string verdict)
        {
            Type checks = moduleAssembly.GetType(typeName);
            string shortName = typeName.Substring(typeName.LastIndexOf('.') + 1);
            if (!Check(sb, "module exposes " + shortName, checks != null)) return false;
            MethodInfo run = checks.GetMethod("RunChecks", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (!Check(sb, shortName + " exposes RunChecks", run != null)) return false;

            object[] args = new object[] { Properties.Resources.animations, null };
            bool ok;
            try { ok = (bool)run.Invoke(null, args); }
            catch (Exception ex)
            {
                return Check(sb, shortName + " ran without throwing (" +
                    (ex.InnerException != null ? ex.InnerException.Message : ex.Message) + ")", false);
            }
            string detail = args[1] as string ?? "";
            foreach (string line in detail.Split('\n'))
                if (line.Trim().Length > 0) sb.AppendLine("  " + line.TrimEnd());
            return Check(sb, verdict, ok);
        }

        /// <summary>
        /// The module's analyzer and the host's validator must agree, because the module compiles its own copy
        /// of that validator from the host's source. A disagreement here means the source-link has rotted --
        /// exactly the failure that source-linking is supposed to make impossible, and the reason PetTester
        /// (which link-compiled a file that later moved) broke silently.
        /// </summary>
        private static bool AnalyzerAgreesWithTheHost(StringBuilder sb, Assembly moduleAssembly)
        {
            Type analyzer = moduleAssembly.GetType("DesktopAICompanion.PetStudioModule.PetAnalyzer");
            if (!Check(sb, "module exposes PetAnalyzer", analyzer != null)) return false;
            MethodInfo analyze = analyzer.GetMethod("Analyze", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (!Check(sb, "PetAnalyzer exposes Analyze", analyze != null)) return false;

            string bundledPet = Properties.Resources.animations;
            // A tick-clock companion on the bundled pet's image (the security self-test's fixture): Studio compiles the
            // validator with its own feature hook (modules/PetStudio/StudioFeatures.cs), so the two verdicts agree only
            // while Studio accepts what the app runs.
            XmlData.RootNode classicRoot;
            string classicError;
            string tickCompanion = CompanionXmlValidator.TryParse(bundledPet, out classicRoot, out classicError)
                ? SecuritySelfTest.Serialize(SecuritySelfTest.TickFixture(classicRoot))
                : "";
            XmlData.RootNode tickParsed;
            string tickError;
            bool hostAcceptsTick = CompanionXmlValidator.TryParse(tickCompanion, out tickParsed, out tickError);
            bool ok = Check(sb, "WITNESS the host accepts the tick-clock companion, so agreeing on it is not two refusals"
                                + (hostAcceptsTick ? "" : " (" + tickError + ")"), hostAcceptsTick);
            var cases = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("the bundled pet", bundledPet),
                new KeyValuePair<string, string>("a tick-clock companion", tickCompanion),
                new KeyValuePair<string, string>("a pet with a DTD", "<?xml version=\"1.0\"?><!DOCTYPE animations [<!ENTITY x SYSTEM \"file:///c:/windows/win.ini\">]><animations xmlns=\"https://esheep.petrucci.ch/\"><header><author>&x;</author></header></animations>"),
                new KeyValuePair<string, string>("junk", "not xml at all"),
                new KeyValuePair<string, string>("empty", ""),
            };

            foreach (KeyValuePair<string, string> testCase in cases)
            {
                XmlData.RootNode parsed;
                string hostError;
                bool hostAccepts = CompanionXmlValidator.TryParse(testCase.Value, out parsed, out hostError);

                object report = analyze.Invoke(null, new object[] { testCase.Value });
                bool moduleAccepts = (bool)report.GetType().GetField("IsValid").GetValue(report);

                ok &= Check(sb,
                    "verdicts agree on " + testCase.Key + " (host=" + hostAccepts + ", module=" + moduleAccepts + ")",
                    hostAccepts == moduleAccepts);
            }

            // The bundled pet must also come back with a readable report and no dead animations -- the same
            // invariant --security-selftest asserts host-side, checked here through the module's own path.
            object bundledReport = analyze.Invoke(null, new object[] { bundledPet });
            Type rt = bundledReport.GetType();
            var unreachable = (System.Collections.ICollection)rt.GetField("UnreachableAnimations").GetValue(bundledReport);
            ok &= Check(sb, "the bundled pet reports no unreachable animations", unreachable.Count == 0);

            string described = (string)rt.GetMethod("Describe").Invoke(bundledReport, null);
            ok &= Check(sb, "the report describes the companion in prose",
                !string.IsNullOrWhiteSpace(described) && described.IndexOf("Valid companion", StringComparison.Ordinal) >= 0);

            ok &= AnalysisDataIsSound(sb, bundledReport, rt, unreachable);
            return ok;
        }

        /// <summary>
        /// Companion Studio fills its own copy of the validator's feature set (modules/PetStudio/StudioFeatures.cs), because
        /// the app's hook (Shimeji/TickFeatures.cs) calls into a runtime Studio does not compile. Two lists of the same
        /// tokens can drift, so they are compared here, in both directions: a token the app gains (packs) or Studio
        /// gains alone fails this until the other side is decided, by name.
        /// </summary>
        private static bool StudioRunsTheAppsFeatures(StringBuilder sb, Assembly moduleAssembly)
        {
            Type features = moduleAssembly.GetType("DesktopAICompanion.CompanionFormatFeatures");
            FieldInfo supported = features == null ? null
                : features.GetField("Supported", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (!Check(sb, "module compiles CompanionFormatFeatures.Supported", supported != null)) return false;
            var studio = new List<string>();
            foreach (object token in (System.Collections.IEnumerable)supported.GetValue(null)) studio.Add((string)token);
            var app = new List<string>(CompanionFormatFeatures.Supported);
            studio.Sort(StringComparer.Ordinal);
            app.Sort(StringComparer.Ordinal);
            string studioText = string.Join(" ", studio), appText = string.Join(" ", app);
            bool ok = Check(sb, "WITNESS the app runs tick-clock companions in this build (" + appText + ")", app.Contains(CompanionFormatFeatures.Tick));
            ok &= Check(sb, "the format defines hex-literals", CompanionFormatFeatures.IsDefined("hex-literals"));
            ok &= Check(sb, "the host accepts hex-literals", app.Contains("hex-literals"));
            ok &= Check(sb, "the loaded Studio accepts hex-literals", studio.Contains("hex-literals"));
            ok &= Check(sb, "Studio's supported feature set is the app's (app: " + appText + "; studio: " + studioText + ")",
                studioText == appText);
            return ok;
        }

        /// <summary>
        /// The per-animation data the map and detail panel draw from: every frame index a node references must
        /// land inside the sprite's TilesX×TilesY grid (a frame beyond the sheet renders nothing), and the set
        /// of nodes the map paints "dead" must be exactly the set the host's reachability walk reported. The
        /// second check is the map's answer to the same drift guard the verdict tests give the validator.
        /// </summary>
        private static bool AnalysisDataIsSound(StringBuilder sb, object report, Type rt, System.Collections.ICollection unreachable)
        {
            int tilesX = (int)rt.GetField("TilesX").GetValue(report);
            int tilesY = (int)rt.GetField("TilesY").GetValue(report);
            int tileCount = tilesX * tilesY;
            var nodes = (System.Collections.IEnumerable)rt.GetField("Nodes").GetValue(report);

            var dead = new HashSet<int>();
            foreach (object id in unreachable) dead.Add((int)id);

            int count = 0;
            bool framesInBounds = true;
            var mapDead = new HashSet<int>();
            foreach (object node in nodes)
            {
                count++;
                Type nt = node.GetType();
                int id = (int)nt.GetField("Id").GetValue(node);
                bool reachable = (bool)nt.GetField("IsReachable").GetValue(node);
                if (!reachable) mapDead.Add(id);
                var frames = (int[])nt.GetField("Frames").GetValue(node);
                if (frames != null)
                    foreach (int f in frames)
                        if (f < 0 || f >= tileCount) framesInBounds = false;
            }

            bool ok = Check(sb, "analysis: a node was produced for the pet's animations", count > 0);
            // The grid is asserted on its own (RA-298): the bounds check used to skip its upper half when the
            // analyzer reported a 0x0 grid, so that regression passed it vacuously; now a 0x0 grid fails here
            // and puts every frame out of bounds below.
            ok &= Check(sb, "analysis: the analyzer reports the sprite's tile grid (" + tilesX + "x" + tilesY + ")", tileCount > 0);
            ok &= Check(sb, "analysis: every frame index lands inside the tile grid", framesInBounds);
            ok &= Check(sb, "analysis: the map's dead set equals the host's unreachable set", mapDead.SetEquals(dead));
            return ok;
        }

        /// <summary>
        /// The Open-dialog directory policy (PetStudioPaths.ResolveInitialDir), pinned through the module's own
        /// copy: a remembered folder that still exists wins, else the pet library, else Documents. Kept as a
        /// pure function precisely so it can be asserted here without a window or a real disk.
        /// </summary>
        private static bool DirectoryPolicyHolds(StringBuilder sb, Assembly moduleAssembly)
        {
            Type paths = moduleAssembly.GetType("DesktopAICompanion.PetStudioModule.PetStudioPaths");
            if (!Check(sb, "module exposes PetStudioPaths", paths != null)) return false;
            MethodInfo resolve = paths.GetMethod("ResolveInitialDir",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (!Check(sb, "PetStudioPaths exposes ResolveInitialDir", resolve != null)) return false;

            // Only these folders "exist"; a stale saved path and an absent library must fall through.
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\wip", @"C:\pets", @"C:\docs" };
            Func<string, bool> exists = s => !string.IsNullOrEmpty(s) && existing.Contains(s);

            string a = (string)resolve.Invoke(null, new object[] { @"C:\wip", @"C:\pets", @"C:\docs", exists });
            bool ok = Check(sb, "open dir: a remembered folder that still exists wins", a == @"C:\wip");

            string b = (string)resolve.Invoke(null, new object[] { @"C:\gone", @"C:\pets", @"C:\docs", exists });
            ok &= Check(sb, "open dir: falls back to the pet library when the remembered folder is gone", b == @"C:\pets");

            string c = (string)resolve.Invoke(null, new object[] { "", @"C:\nopets", @"C:\docs", exists });
            ok &= Check(sb, "open dir: falls back to Documents when neither resolves", c == @"C:\docs");
            return ok;
        }

        /// <summary>
        /// The module's embedded self-test companion (Resources/selftest-companion.xml) must carry the SAME graph
        /// as the host's bundled animations.xml: the same animations (id and name) and the same edges (from, to,
        /// kind, probability, only=). The fixture exists so --module-selftest=petstudio can run the chain checks
        /// without the host's resources, and its literal WITNESS (walk #1 -> vertical_walk_up #37) pins the bundled
        /// pet from the module's side; this is the host's side of that agreement (R-035), so the two files cannot
        /// drift apart in silence. Compared through the module's own analyzer, so the comparison is over what the
        /// studio draws, and every difference is NAMED in the line.
        /// </summary>
        private static bool FixtureCarriesTheBundledGraph(StringBuilder sb, Assembly moduleAssembly)
        {
            string fixture = null;
            foreach (string name in moduleAssembly.GetManifestResourceNames())
            {
                if (!name.EndsWith("selftest-companion.xml", StringComparison.OrdinalIgnoreCase)) continue;
                using (Stream stream = moduleAssembly.GetManifestResourceStream(name))
                using (var reader = new StreamReader(stream, new UTF8Encoding(false), true))
                    fixture = reader.ReadToEnd().TrimStart('﻿');
            }
            if (!Check(sb, "parity: the module embeds selftest-companion.xml", fixture != null)) return false;

            Type analyzer = moduleAssembly.GetType("DesktopAICompanion.PetStudioModule.PetAnalyzer");
            MethodInfo analyze = analyzer != null
                ? analyzer.GetMethod("Analyze", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                : null;
            if (!Check(sb, "parity: PetAnalyzer.Analyze is reachable for the fixture", analyze != null)) return false;

            List<string> bundledNodes, bundledEdges, fixtureNodes, fixtureEdges;
            GraphSignature(analyze.Invoke(null, new object[] { Properties.Resources.animations }), out bundledNodes, out bundledEdges);
            GraphSignature(analyze.Invoke(null, new object[] { fixture }), out fixtureNodes, out fixtureEdges);
            bool ok = Check(sb, "parity: WITNESS both graphs have animations and edges to compare (bundled "
                                + bundledNodes.Count + "/" + bundledEdges.Count + ", fixture "
                                + fixtureNodes.Count + "/" + fixtureEdges.Count + ")",
                bundledNodes.Count > 0 && bundledEdges.Count > 0 && fixtureNodes.Count > 0 && fixtureEdges.Count > 0);
            string nodeDifferences = Differences(bundledNodes, fixtureNodes);
            string edgeDifferences = Differences(bundledEdges, fixtureEdges);
            ok &= Check(sb, "parity: the embedded self-test companion carries the bundled graph's animations" + nodeDifferences,
                nodeDifferences.Length == 0);
            ok &= Check(sb, "parity: the embedded self-test companion carries the bundled graph's edges" + edgeDifferences,
                edgeDifferences.Length == 0);
            return ok;
        }

        /// <summary>One sorted line per animation ("id:name") and per edge ("name(id)->to kind p=N only=flag"),
        /// read reflectively from the module's PetReport so the signature is what the studio draws.</summary>
        private static void GraphSignature(object report, out List<string> nodes, out List<string> edges)
        {
            nodes = new List<string>();
            edges = new List<string>();
            if (report == null) return;
            Type rt = report.GetType();
            var nodeList = (System.Collections.IEnumerable)rt.GetField("Nodes").GetValue(report);
            foreach (object node in nodeList)
            {
                Type nt = node.GetType();
                int id = (int)nt.GetField("Id").GetValue(node);
                string name = (string)nt.GetField("Name").GetValue(node) ?? "";
                nodes.Add(id + ":" + name);
                var edgeList = (System.Collections.IEnumerable)nt.GetField("Edges").GetValue(node);
                foreach (object edge in edgeList)
                {
                    Type et = edge.GetType();
                    edges.Add(name + "(" + id + ")->" + et.GetField("To").GetValue(edge) + " " + et.GetField("Kind").GetValue(edge)
                              + " p=" + et.GetField("Probability").GetValue(edge) + " only=" + (et.GetField("Only").GetValue(edge) ?? ""));
                }
            }
            nodes.Sort(StringComparer.Ordinal);
            edges.Sort(StringComparer.Ordinal);
        }

        /// <summary>"" when the two multisets agree; otherwise the differing entries, up to three a side.</summary>
        private static string Differences(List<string> bundled, List<string> fixture)
        {
            var bundledOnly = new List<string>(bundled);
            foreach (string f in fixture) bundledOnly.Remove(f);
            var fixtureOnly = new List<string>(fixture);
            foreach (string b in bundled) fixtureOnly.Remove(b);
            if (bundledOnly.Count == 0 && fixtureOnly.Count == 0) return "";
            return " -- bundled only (" + bundledOnly.Count + "): " + string.Join("; ", bundledOnly.GetRange(0, Math.Min(3, bundledOnly.Count)).ToArray())
                   + " | fixture only (" + fixtureOnly.Count + "): " + string.Join("; ", fixtureOnly.GetRange(0, Math.Min(3, fixtureOnly.Count)).ToArray());
        }

        // The editor's real host file operation, on a private library. No form, pet runtime or module is required.
        internal static bool CheckStudioInstallFile(StringBuilder sb, string scratch)
        {
            string library = Path.Combine(scratch, "library"), bundled = Path.Combine(scratch, "bundled");
            Directory.CreateDirectory(library);
            Directory.CreateDirectory(bundled);
            string seen = null, kept = null, error = null;
            bool Apply(string id, string content, string expected, CatalogWriteHooks testHooks = null)
            {
                return CompanionManagerBridge.StudioTypeFile(bundled, library, id, content == null ? null : Encoding.UTF8.GetBytes(content),
                    expected, out seen, out kept, out error, testHooks);
            }
            bool ok = true;
            string fox = Path.Combine(library, "fox", CatalogTickInstall.FileName);
            bool free = Apply("fox", null, null) && seen == null;
            bool created = Apply("fox", "first draft", null) && kept == null && File.ReadAllText(fox) == "first draft";
            bool seenFirst = Apply("fox", null, null) && seen == CompanionProvenance.HashFile(fox);
            string first = seen;
            bool replaced = Apply("fox", "revised draft", first) && File.ReadAllText(fox) == "revised draft" &&
                kept != null && File.ReadAllText(Path.Combine(library, "fox", kept)) == "first draft";
            ok &= Check(sb, "studio host install: a fresh id creates once and an approved replacement keeps the previous definition",
                free && created && seenFirst && replaced);

            bool inspected = Apply("fox", null, null);
            string askedAbout = seen;
            File.WriteAllText(fox, "an intervening edit");
            bool changed = !Apply("fox", "would replace changed data", askedAbout) && File.ReadAllText(fox) == "an intervening edit";
            ok &= Check(sb, "studio host install: an intervening edit survives a confirmed replacement", inspected && changed);
            string lateDir = Path.Combine(library, "late"), lateXml = Path.Combine(lateDir, CatalogTickInstall.FileName);
            Directory.CreateDirectory(lateDir);
            File.WriteAllText(lateXml, "approved definition");
            bool inspectedLate = Apply("late", null, null);
            string lateApproval = seen;
            var lateWrite = new CatalogWriteHooks { Race = path => File.WriteAllText(path, "intervening definition") };
            bool conflict = !Apply("late", "my draft", lateApproval, lateWrite);
            ok &= Check(sb, "studio host install: a late external edit is kept and reported after replacement",
                inspectedLate && conflict && File.ReadAllText(lateXml) == "my draft" && kept != null &&
                File.ReadAllText(Path.Combine(lateDir, kept)) == "intervening definition" && error.Contains("'late/animations.xml'") &&
                error.Contains(kept) && error.Contains("differs from the version you approved") && error.Contains("did not request a reload"));

            bool freeAtClick = Apply("arrived", null, null) && seen == null;
            string arrivedDir = Path.Combine(library, "arrived"), arrivedXml = Path.Combine(arrivedDir, CatalogTickInstall.FileName);
            Directory.CreateDirectory(arrivedDir);
            File.WriteAllText(arrivedXml, "other install");
            ok &= Check(sb, "studio host install: a create-only choice leaves a newly occupied id unchanged",
                freeAtClick && !Apply("arrived", "would overwrite", null) && File.ReadAllText(arrivedXml) == "other install");

            string catalogDir = Path.Combine(library, "catalog-fox");
            Directory.CreateDirectory(catalogDir);
            string catalogXml = Path.Combine(catalogDir, CatalogTickInstall.FileName);
            File.WriteAllText(catalogXml, "before catalog");
            bool inspectedPlain = Apply("catalog-fox", null, null);
            string approved = seen;
            string legacyStamp = Path.Combine(catalogDir, CatalogTickInstall.StampFileName);
            File.WriteAllText(legacyStamp, "catalog stamp");
            bool nowCatalog = !Apply("catalog-fox", "would replace a catalog companion", approved) && error.Contains("'catalog-fox'") &&
                File.ReadAllText(catalogXml) == "before catalog";
            string legacyRefusal = error;
            sb.AppendLine("INFO: Studio response to a catalog.sha256 containing 'catalog stamp': " + error);
            // N-petstudio-legacy-stamp-refusal-01 (hostfu-1209): the write's refusal of a readable stamp with no record names
            // that file, never a catalog install, in words chosen here; the folder keeps its definition and stamp, and gains
            // no kept copy. Preservation is read and printed before the message is graded, so a wrong-wording mutant still
            // shows it (Codex K's review of 38858375).
            bool legacyKept = File.ReadAllText(catalogXml) == "before catalog" && File.ReadAllText(legacyStamp) == "catalog stamp" &&
                Directory.GetFileSystemEntries(catalogDir).Length == 2;
            ok &= Check(sb, "studio host install: hostfu-1209 a readable legacy catalog stamp is refused at the write by naming the stamp, " +
                "never as a catalog install, and its files are kept (" + legacyRefusal + "; " + CatalogTickInstall.KindOf("catalog-fox", library) +
                "; kept " + legacyKept + ")",
                nowCatalog && legacyKept &&
                legacyRefusal == "Studio cannot use 'catalog-fox' because its folder contains a catalog stamp file named catalog.sha256. Choose another id.");
            // A valid catalog member, plain when inspected, then named by another entry's valid record: the write keeps the
            // ownership wording, and both files stay as they were.
            string memberDir = Directory.CreateDirectory(Path.Combine(library, "member-fox")).FullName;
            string memberXml = Path.Combine(memberDir, CatalogTickInstall.FileName);
            File.WriteAllText(memberXml, "member definition");
            bool inspectedMember = Apply("member-fox", null, null);
            string memberApproved = seen;
            string memberOwner = Directory.CreateDirectory(Path.Combine(library, "member-pack")).FullName;
            var memberRecord = new CatalogInstallRecord { Entry = "member-pack" };
            memberRecord.Released.Add("member-fox");
            byte[] memberRecordBytes = CatalogTickInstall.Serialize(memberRecord);
            string memberRecordPath = Path.Combine(memberOwner, CatalogTickInstall.RecordFileName);
            File.WriteAllBytes(memberRecordPath, memberRecordBytes);
            bool memberRefused = !Apply("member-fox", "would replace a catalog member", memberApproved);
            string memberRefusal = error;
            bool memberKept = File.ReadAllText(memberXml) == "member definition" && Directory.GetFileSystemEntries(memberDir).Length == 1 &&
                File.ReadAllBytes(memberRecordPath).AsSpan().SequenceEqual(memberRecordBytes);
            ok &= Check(sb, "studio host install: hostfu-1209 a valid catalog member is refused at the write as a catalog install, and its files are kept (" +
                memberRefusal + "; " + CatalogTickInstall.KindOf("member-fox", library) + "; kept " + memberKept + ")",
                inspectedMember && memberApproved != null && memberRefused && memberKept &&
                memberRefusal == "'member-fox' belongs to a catalog install. Choose another id.");
            // A record can reserve a helper that has no folder. Folder existence alone cannot authorize creating it.
            string owner = Path.Combine(library, "pack");
            Directory.CreateDirectory(owner);
            var record = new CatalogInstallRecord { Entry = "pack" };
            record.Released.Add("reserved");
            File.WriteAllBytes(Path.Combine(owner, CatalogTickInstall.RecordFileName), CatalogTickInstall.Serialize(record));
            bool reserved = !Apply("reserved", "would create a catalog member", null) && error.Contains("'reserved'") &&
                error.Contains("catalog") && !Directory.Exists(Path.Combine(library, "reserved"));
            ok &= Check(sb, "studio host install: catalog ids and reserved members are refused by name at the write",
                inspectedPlain && nowCatalog && reserved);

            bool RefusesInspection(string id, string message) => !Apply(id, null, null) && error == message;
            bool recordedOwner = RefusesInspection("pack", "'pack' belongs to a catalog install. Choose another id.");
            File.WriteAllText(Path.Combine(owner, CatalogTickInstall.ConflictFileName), "conflict");
            ok &= Check(sb, "studio host install: a valid catalog record proves ownership even while in conflict",
                recordedOwner && RefusesInspection("pack", "'pack' belongs to a catalog install. Choose another id."));

            string standInDir = Directory.CreateDirectory(Path.Combine(library, "studio-standin")).FullName;
            File.WriteAllText(Path.Combine(standInDir, "catalog.pack.json"), "a note");
            bool packStandIn = RefusesInspection("studio-standin",
                "Studio cannot use 'studio-standin' because its folder contains a file named catalog.pack.json. Choose another id.");
            string markerDir = Directory.CreateDirectory(Path.Combine(library, "studio-marker")).FullName;
            File.WriteAllText(Path.Combine(markerDir, "catalog.install.json.conflict"), "a note");
            ok &= Check(sb, "studio host install: readable stand-ins are refused by filename without assigning ownership",
                packStandIn && RefusesInspection("studio-marker",
                    "Studio cannot use 'studio-marker' because its folder contains a file named catalog.install.json.conflict. Choose another id."));

            string mainDir = Directory.CreateDirectory(Path.Combine(library, "studio-main")).FullName;
            string helperDir = Directory.CreateDirectory(Path.Combine(library, "studio-helper")).FullName;
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.FileName),
                "<animations><header><pack id='studio-pack' member='main'/></header></animations>");
            File.WriteAllText(Path.Combine(helperDir, CatalogTickInstall.FileName),
                "<animations><header><pack id='studio-pack' member='helper'/></header></animations>");
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.RecordFileName), "{damaged");
            bool siblingRefused = RefusesInspection("studio-helper",
                "Studio cannot use 'studio-helper' because the catalog status of its folder or pack could not be verified. Choose another id.");
            ok &= Check(sb, "studio host install: damaged catalog records are refused without assigning ownership to either pack member",
                siblingRefused && RefusesInspection("studio-main",
                    "Studio cannot use 'studio-main' because its catalog record could not be verified. Choose another id."));

            Directory.CreateDirectory(Path.Combine(bundled, "bundled-pet"));
            bool bundledRefused = !Apply("bundled-pet", "would shadow", null) && error.Contains("'bundled-pet'") && error.Contains("bundled");
            bool builtInRefused = !Apply(CompanionCatalog.BuiltInPetId, "would shadow", null) && error.Contains(CompanionCatalog.BuiltInPetId);
            Directory.CreateDirectory(Path.Combine(library, "occupied"));
            bool occupied = !Apply("occupied", "would fill a reserved folder", null) &&
                !File.Exists(Path.Combine(library, "occupied", CatalogTickInstall.FileName));
            ok &= Check(sb, "studio host install: built-in, bundled and existing definition-less folders cannot be claimed",
                bundledRefused && builtInRefused && occupied && !Directory.Exists(Path.Combine(library, "bundled-pet")));
            using (IDisposable other = CatalogTickInstall.AcquireLease(library))
                ok &= Check(sb, "studio host install: a held library lease refuses a new write",
                    other != null && !Apply("busy-pet", "would create while busy", null) && error == CatalogTickInstall.BusyText &&
                    !Directory.Exists(Path.Combine(library, "busy-pet")));

            var hashCounts = new List<string>();
            bool CountBackupHashes(int occupiedNames, bool contest)
            {
                string id = contest ? "hash-race" : "hash-" + occupiedNames;
                string dir = Path.Combine(library, id);
                const string original = "displaced Studio definition";
                byte[] originalBytes = Encoding.UTF8.GetBytes(original);
                if (!Apply(id, original, null) || !Apply(id, null, null))
                {
                    hashCounts.Add(id + " setup failed: " + error);
                    return false;
                }
                string approvedHash = seen;
                var existing = Enumerable.Range(1, occupiedNames).Select(n => new byte[] { 0xff, 0, (byte)n, 0xfe }).ToArray();
                for (int n = 1; n <= occupiedNames; n++) File.WriteAllBytes(KeptAt(dir, n), existing[n - 1]);
                const string draft = "new Studio definition";

                string backupPath = null, heldFolder = null;
                var hook = new CatalogWriteHooks { BeforeReplace = intent =>
                {
                    heldFolder = intent.OperationFolder;
                    backupPath = Path.Combine(heldFolder, intent.Backup);
                } };
                int observations = 0, proofs = 0;
                long observedBytes = 0, provenBytes = 0;
                Microsoft.Win32.SafeHandles.SafeFileHandle firstProof = null;
                bool claimed = false, stillHeldOnRetry = false, installed;
                var priorDigest = CatalogFiles.DigestComputedForSelfTest;
                var priorBind = CatalogFiles.BindSeam;
                try
                {
                    CatalogFiles.DigestComputedForSelfTest = (handle, bytes) =>
                    {
                        if (backupPath == null || !string.Equals(CatalogFiles.FinalPathOf(handle), backupPath, StringComparison.OrdinalIgnoreCase)) return;
                        // KeepDisplaced observes the backup with read sharing. KeepAs proves it with an exclusive handle.
                        try
                        {
                            using (File.Open(backupPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
                            observations++;
                            observedBytes += bytes;
                        }
                        catch (IOException ex) when ((ex.HResult & 0xffff) == 32)
                        {
                            proofs++;
                            provenBytes += bytes;
                            if (firstProof == null) firstProof = handle;
                        }
                    };
                    if (contest) CatalogFiles.BindSeam = (folder, identity) =>
                    {
                        if (firstProof != null && !firstProof.IsClosed && string.Equals(folder, heldFolder, StringComparison.OrdinalIgnoreCase))
                        {
                            // Another writer gets the free first name immediately before the non-overwriting rename.
                            if (!claimed)
                            {
                                using (var other = new FileStream(KeptAt(dir, 1), FileMode.CreateNew, FileAccess.Write))
                                    other.WriteByte(42);
                                claimed = true;
                            }
                            else stillHeldOnRetry = true;
                        }
                        return priorBind == null ? identity : priorBind(folder, identity);
                    };
                    installed = Apply(id, draft, approvedHash, hook);
                }
                finally
                {
                    CatalogFiles.DigestComputedForSelfTest = priorDigest;
                    if (contest) CatalogFiles.BindSeam = priorBind;
                }
                hashCounts.Add(id + " observed " + observations + "/" + observedBytes + " bytes, proved " + proofs + "/" + provenBytes + " bytes");
                int slot = occupiedNames + (contest ? 2 : 1);
                string destination = KeptAt(dir, slot);
                string canonical = Path.Combine(dir, CatalogTickInstall.FileName);
                bool copiesIntact = Enumerable.Range(1, occupiedNames).All(n =>
                    File.Exists(KeptAt(dir, n)) && File.ReadAllBytes(KeptAt(dir, n)).SequenceEqual(existing[n - 1]));
                return installed && observations == 1 && observedBytes == originalBytes.Length &&
                    proofs == 1 && provenBytes == originalBytes.Length && copiesIntact &&
                    File.Exists(canonical) && File.ReadAllBytes(canonical).SequenceEqual(Encoding.UTF8.GetBytes(draft)) &&
                    kept == Path.GetFileName(destination) && File.Exists(destination) && File.ReadAllBytes(destination).SequenceEqual(originalBytes) &&
                    (!contest || (claimed && stillHeldOnRetry && File.Exists(KeptAt(dir, 1)) &&
                                  File.ReadAllBytes(KeptAt(dir, 1)).SequenceEqual(new byte[] { 42 })));
            }
            bool emptyNames = CountBackupHashes(0, false);
            bool fiveNames = CountBackupHashes(5, false);
            bool contestedName = CountBackupHashes(0, true);
            ok &= Check(sb, "studio host keep-as: one backup observation and one held proof preserve the bytes with zero, five or a contested kept name (" +
                string.Join("; ", hashCounts) + ")", emptyNames && fiveNames && contestedName);

            // N-studio-replacement-copies-01: retention across both names. Every numbered name is taken, the copy written
            // earliest is kept-500 (not kept-1, so the choice is by age and not by number), and the next successful
            // replacement must leave CatalogFiles.MaximumKept numbered copies and no GUID-named backup: its displaced bytes
            // take kept-500's name. A second one takes the next oldest, kept-1, not the copy the first one just kept.
            string fullDir = Path.Combine(library, "full"), fullXml = Path.Combine(fullDir, CatalogTickInstall.FileName);
            bool fullCreated = Apply("full", "version 0", null);
            var epoch = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (int n = 1; n <= CatalogFiles.MaximumKept; n++)
            {
                string copy = Path.Combine(fullDir, CatalogTickInstall.FileName + ".kept-" + n);
                File.WriteAllText(copy, "kept " + n);
                File.SetLastWriteTimeUtc(copy, n == 500 ? epoch.AddYears(-1) : epoch.AddMinutes(n));
            }
            bool firstReplaced = Apply("full", null, null) && Apply("full", "version 1", seen);
            string firstKept = kept;
            bool secondReplaced = Apply("full", null, null) && Apply("full", "version 2", seen);
            string secondKept = kept;
            string[] names = Directory.GetFiles(fullDir).Select(Path.GetFileName).ToArray();
            int numbered = names.Count(f => f.StartsWith(CatalogTickInstall.FileName + ".kept-", StringComparison.Ordinal));
            bool othersIntact = true;
            for (int n = 2; n <= CatalogFiles.MaximumKept; n++)
                if (n != 500 && File.ReadAllText(Path.Combine(fullDir, CatalogTickInstall.FileName + ".kept-" + n)) != "kept " + n) othersIntact = false;
            ok &= Check(sb, "studio host install: a replacement past the kept-copy limit keeps MaximumKept numbered copies and no backup"
                    + " (kept " + (firstKept ?? "nothing") + ", then " + (secondKept ?? "nothing") + "; " + numbered + " numbered of " + names.Length + " files)",
                fullCreated && firstReplaced && secondReplaced && File.ReadAllText(fullXml) == "version 2"
                && firstKept == CatalogTickInstall.FileName + ".kept-500" && secondKept == CatalogTickInstall.FileName + ".kept-1"
                && File.ReadAllText(Path.Combine(fullDir, firstKept)) == "version 0"
                && File.ReadAllText(Path.Combine(fullDir, secondKept)) == "version 1"
                && numbered == CatalogFiles.MaximumKept && names.Length == CatalogFiles.MaximumKept + 1 && othersIntact);

            // Codex F's review of 57824811: every way the rotation can end, each on its own folder whose 999 numbered names
            // are taken, kept-n written n minutes after the epoch (kept-1 is the oldest). Private ordinary files only.
            string FillKept(string id, string initial = "version 0")
            {
                string dir = Path.Combine(library, id);
                Apply(id, initial, null);
                for (int n = 1; n <= CatalogFiles.MaximumKept; n++)
                {
                    string copy = Path.Combine(dir, CatalogTickInstall.FileName + ".kept-" + n);
                    File.WriteAllText(copy, "kept " + n);
                    File.SetLastWriteTimeUtc(copy, epoch.AddMinutes(n));
                }
                return dir;
            }
            int Numbered(string dir) => Directory.GetFiles(dir).Count(f => Path.GetFileName(f).StartsWith(CatalogTickInstall.FileName + ".kept-", StringComparison.Ordinal));
            int Backups(string dir) => Directory.GetFiles(dir).Count(f => f.EndsWith(".replaced", StringComparison.Ordinal));
            string KeptAt(string dir, int n) => Path.Combine(dir, CatalogTickInstall.FileName + ".kept-" + n);
            string Definition(string dir) => File.ReadAllText(Path.Combine(dir, CatalogTickInstall.FileName));

            // The oldest copy is removed, then the displaced bytes vanish before they take its name.
            string goneDir = FillKept("rot-gone");
            var vanish = new CatalogWriteHooks { AfterRotationRemoved = removed => { foreach (string b in Directory.GetFiles(goneDir, "*.replaced")) File.Delete(b); } };
            bool goneRefused = Apply("rot-gone", null, null) && !Apply("rot-gone", "version 1", seen, vanish);
            ok &= Check(sb, "studio host install: a rotation whose displaced file vanished reports the written draft and requests no reload",
                goneRefused && kept == null && error != null && error.Contains("Your draft was written to 'rot-gone/animations.xml'")
                && error.Contains("'animations.xml.kept-1'") && error.Contains("could not be found") && error.Contains("did not request a reload")
                && Definition(goneDir) == "version 1" && !File.Exists(KeptAt(goneDir, 1))
                && Numbered(goneDir) == CatalogFiles.MaximumKept - 1 && Backups(goneDir) == 0);

            // The displaced bytes change before they take the freed name.
            string alteredDir = FillKept("rot-altered");
            var alter = new CatalogWriteHooks { AfterRotationRemoved = removed => { foreach (string b in Directory.GetFiles(alteredDir, "*.replaced")) File.WriteAllText(b, "edited backup"); } };
            bool alteredRefused = Apply("rot-altered", null, null) && !Apply("rot-altered", "version 1", seen, alter);
            ok &= Check(sb, "studio host install: a rotation whose displaced file changed names it unverified and requests no reload",
                alteredRefused && kept != null && kept.EndsWith(".replaced", StringComparison.Ordinal) && error != null
                && error.Contains("Your draft was written to 'rot-altered/animations.xml'") && error.Contains("'" + kept + "'")
                && error.Contains("could not be verified") && error.Contains("did not request a reload")
                && Definition(alteredDir) == "version 1" && File.ReadAllText(Path.Combine(alteredDir, kept)) == "edited backup"
                && !File.Exists(KeptAt(alteredDir, 1)) && Numbered(alteredDir) == CatalogFiles.MaximumKept - 1 && Backups(alteredDir) == 1);

            // Another file takes the freed name first: the displaced bytes stay, verified, under their backup name.
            string takenDir = FillKept("rot-taken");
            var occupy = new CatalogWriteHooks { AfterRotationRemoved = removed => File.WriteAllText(removed, "arrived in the freed name") };
            bool takenInstalled = Apply("rot-taken", null, null) && Apply("rot-taken", "version 1", seen, occupy);
            ok &= Check(sb, "studio host install: a freed name taken by another file keeps the displaced bytes under their named backup",
                takenInstalled && error == null && kept != null && kept.EndsWith(".replaced", StringComparison.Ordinal)
                && File.ReadAllText(Path.Combine(takenDir, kept)) == "version 0" && File.ReadAllText(KeptAt(takenDir, 1)) == "arrived in the freed name"
                && Definition(takenDir) == "version 1" && Numbered(takenDir) == CatalogFiles.MaximumKept && Backups(takenDir) == 1);

            // The oldest copy is held open with read sharing and no delete sharing: the next oldest gives up its name, three
            // times over, and the folder stays at MaximumKept numbered copies and no backup.
            string heldDir = FillKept("rot-held");
            bool heldEach = true;
            var heldKept = new List<string>();
            using (new FileStream(KeptAt(heldDir, 1), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                for (int round = 1; round <= 3; round++)
                {
                    bool installed = Apply("rot-held", null, null) && Apply("rot-held", "version " + round, seen);
                    heldKept.Add(kept ?? "nothing");
                    heldEach &= installed && error == null && kept == CatalogTickInstall.FileName + ".kept-" + (round + 1)
                        && Numbered(heldDir) == CatalogFiles.MaximumKept && Backups(heldDir) == 0;
                }
            }
            ok &= Check(sb, "studio host install: a held oldest copy is passed over and three replacements keep MaximumKept numbered copies and no backup"
                    + " (kept " + string.Join(", ", heldKept) + ")",
                heldEach && File.ReadAllText(KeptAt(heldDir, 1)) == "kept 1" && Definition(heldDir) == "version 3");

            // The chosen oldest copy is rewritten between its choice and its hash: it is newer than it was chosen for, so it
            // stays and the next oldest gives up its name.
            string retimedDir = FillKept("rot-retimed");
            bool rewritten = false;
            var rewrite = new CatalogWriteHooks
            {
                BeforeRotationObserve = path =>
                {
                    if (rewritten || !path.EndsWith(".kept-1", StringComparison.Ordinal)) return;
                    rewritten = true;
                    File.WriteAllText(path, "rewritten after it was chosen");
                }
            };
            bool retimedInstalled = Apply("rot-retimed", null, null) && Apply("rot-retimed", "version 1", seen, rewrite);
            ok &= Check(sb, "studio host install: a copy rewritten after it was chosen as the oldest is not removed (kept " + (kept ?? "nothing") + ")",
                retimedInstalled && rewritten && kept == CatalogTickInstall.FileName + ".kept-2"
                && File.ReadAllText(KeptAt(retimedDir, 1)) == "rewritten after it was chosen"
                && File.ReadAllText(Path.Combine(retimedDir, kept)) == "version 0" && Numbered(retimedDir) == CatalogFiles.MaximumKept && Backups(retimedDir) == 0);

            // Every numbered copy is held: none can give up its name, so the success names the backup past the limit. All but
            // the last are held with no sharing (skipped at their observation); the last allows reading, so it is hashed and
            // then refused at the exclusive open. One such copy keeps the suite from paying that open's retries 999 times.
            string allHeldDir = FillKept("rot-allheld");
            var holds = new List<FileStream>();
            try
            {
                for (int n = 1; n <= CatalogFiles.MaximumKept; n++)
                    holds.Add(new FileStream(KeptAt(allHeldDir, n), FileMode.Open, FileAccess.Read,
                        n == CatalogFiles.MaximumKept ? FileShare.Read : FileShare.None));
                bool overInstalled = Apply("rot-allheld", null, null) && Apply("rot-allheld", "version 1", seen);
                ok &= Check(sb, "studio host install: when no kept copy can be removed the success names the backup beyond the limit",
                    overInstalled && kept != null && kept.EndsWith(".replaced", StringComparison.Ordinal) && error != null
                    && error.Contains("No kept copy could be removed") && error.Contains("'" + kept + "'")
                    && File.ReadAllText(Path.Combine(allHeldDir, kept)) == "version 0"
                    && Numbered(allHeldDir) == CatalogFiles.MaximumKept && Backups(allHeldDir) == 1);
            }
            finally
            {
                foreach (FileStream hold in holds) hold.Dispose();
            }

            // Codex F's review of 4bbf4a66. Every numbered copy is held, so the scan is exhausted with nothing removed, and the
            // backup is deleted or rewritten during the scan (through the candidate seam): it must be proved again before its
            // name is reported, so neither ends as an install, and every numbered copy is untouched.
            bool OriginalsIntact(string dir)
            {
                for (int n = 1; n <= CatalogFiles.MaximumKept; n++)
                    if (File.ReadAllText(KeptAt(dir, n)) != "kept " + n) return false;
                return true;
            }
            // Every candidate is held with no sharing, so each is skipped at its first observation (no exclusive-open
            // retries), and the install goes through the public bridge so a reload request would be counted.
            bool Exhaust(string id, Action<string> touchBackup)
            {
                string dir = FillKept(id);
                var held = new List<FileStream>();
                var exhaustReloads = new List<string>();
                bool touched = false;
                try
                {
                    for (int n = 1; n <= CatalogFiles.MaximumKept; n++)
                        held.Add(new FileStream(KeptAt(dir, n), FileMode.Open, FileAccess.Read, FileShare.None));
                    var during = new CatalogWriteHooks
                    {
                        BeforeRotationObserve = path =>
                        {
                            if (touched) return;
                            touched = true;
                            foreach (string b in Directory.GetFiles(dir, "*.replaced")) touchBackup(b);
                        }
                    };
                    return Apply(id, null, null)
                        && !CompanionManagerBridge.InstallInspectedBytes(bundled, library, id, Encoding.UTF8.GetBytes("version 1"), seen,
                            exhaustReloads.Add, out kept, out error, during)
                        && touched && exhaustReloads.Count == 0;
                }
                finally
                {
                    foreach (FileStream hold in held) hold.Dispose();
                }
            }
            string exGoneDir = Path.Combine(library, "rot-exhausted-gone");
            bool exGone = Exhaust("rot-exhausted-gone", File.Delete);
            ok &= Check(sb, "studio host install: an exhausted rotation whose backup vanished reports the written draft, removes no copy and requests no reload",
                exGone && kept == null && error != null && error.Contains("Your draft was written to 'rot-exhausted-gone/animations.xml'")
                && error.Contains("The host removed no numbered copy") && error.Contains("could not be found") && error.Contains("did not request a reload")
                && Definition(exGoneDir) == "version 1" && Numbered(exGoneDir) == CatalogFiles.MaximumKept && Backups(exGoneDir) == 0
                && OriginalsIntact(exGoneDir));
            string exAlteredDir = Path.Combine(library, "rot-exhausted-altered");
            bool exAltered = Exhaust("rot-exhausted-altered", b => File.WriteAllText(b, "edited backup"));
            ok &= Check(sb, "studio host install: an exhausted rotation whose backup changed names it unverified, removes no copy and requests no reload",
                exAltered && kept != null && kept.EndsWith(".replaced", StringComparison.Ordinal) && error != null
                && error.Contains("Your draft was written to 'rot-exhausted-altered/animations.xml'") && error.Contains("The host removed no numbered copy")
                && error.Contains("'" + kept + "'") && error.Contains("could not be verified") && error.Contains("did not request a reload")
                && File.ReadAllText(Path.Combine(exAlteredDir, kept)) == "edited backup" && Definition(exAlteredDir) == "version 1"
                && Numbered(exAlteredDir) == CatalogFiles.MaximumKept && Backups(exAlteredDir) == 1 && OriginalsIntact(exAlteredDir));

            // A numbered name is freed after KeepAs found them all taken and before the scan: the displaced bytes take it and
            // no other copy is removed.
            string vacantDir = FillKept("rot-vacant");
            var freeOne = new CatalogWriteHooks { BeforeRotationScan = folderPath => File.Delete(KeptAt(vacantDir, 500)) };
            bool vacantInstalled = Apply("rot-vacant", null, null) && Apply("rot-vacant", "version 1", seen, freeOne);
            bool othersKept = true;
            for (int n = 1; n <= CatalogFiles.MaximumKept; n++)
                if (n != 500 && File.ReadAllText(KeptAt(vacantDir, n)) != "kept " + n) othersKept = false;
            ok &= Check(sb, "studio host install: a numbered name freed before the scan takes the displaced bytes and no copy is removed (kept " + (kept ?? "nothing") + ")",
                vacantInstalled && error == null && kept == CatalogTickInstall.FileName + ".kept-500"
                && File.ReadAllText(KeptAt(vacantDir, 500)) == "version 0" && othersKept && Definition(vacantDir) == "version 1"
                && Numbered(vacantDir) == CatalogFiles.MaximumKept && Backups(vacantDir) == 0);

            // The public route (InstallInspectedType after its XML check): a rotation that lost the displaced bytes still
            // wrote the draft, so the cached name goes although the install failed, and no reload is requested.
            string cacheDir = FillKept("rot-cache", "<animations><header><petname>Old Fox</petname></header></animations>");
            string primed = CompanionCatalog.DisplayNameForId("rot-cache", library, bundled);
            var forgotten = new List<string>();
            var reloads = new List<string>();
            Action<string> listen = forgottenId => forgotten.Add(forgottenId);
            bool cacheInstalled = true;
            CompanionCatalog.Forgotten += listen;
            try
            {
                var cacheVanish = new CatalogWriteHooks
                {
                    AfterRotationRemoved = removed => { foreach (string b in Directory.GetFiles(cacheDir, "*.replaced")) File.Delete(b); }
                };
                cacheInstalled = Apply("rot-cache", null, null) && CompanionManagerBridge.InstallInspectedBytes(bundled, library, "rot-cache",
                    Encoding.UTF8.GetBytes("<animations><header><petname>New Fox Two</petname></header></animations>"), seen, reloads.Add,
                    out kept, out error, cacheVanish);
            }
            finally
            {
                CompanionCatalog.Forgotten -= listen;
            }
            string after = CompanionCatalog.DisplayNameForId("rot-cache", library, bundled);
            ok &= Check(sb, "studio host install: a public-route install whose rotation lost the displaced bytes clears the cached name and requests no reload ("
                    + primed + ", then " + after + ")",
                !cacheInstalled && kept == null && error != null && error.Contains("could not be found") && reloads.Count == 0
                && forgotten.Contains("rot-cache") && primed == "Old Fox" && after == "New Fox Two");

            // Codex F's review of 93a95ee9, the public route again: the draft reads back as written and only then do the
            // displaced bytes go (removed after the replace, before settlement), so the write is a Conflict with no kept
            // name and no rotation runs. The target holds the draft all the same, so the cached name goes; the install
            // still fails and requests no reload. No full archive folder is needed.
            string settleDir = Path.Combine(library, "settle-cache");
            string settleDraft = "<animations><header><petname>New Hare</petname></header></animations>";
            bool settleCreated = Apply("settle-cache", "<animations><header><petname>Old Hare</petname></header></animations>", null);
            string settlePrimed = CompanionCatalog.DisplayNameForId("settle-cache", library, bundled);
            var settleForgotten = new List<string>();
            var settleReloads = new List<string>();
            Action<string> settleListen = forgottenId => settleForgotten.Add(forgottenId);
            bool settleInspected = false, settleInstalled = true;
            CompanionCatalog.Forgotten += settleListen;
            try
            {
                var loseBeforeSettling = new CatalogWriteHooks
                {
                    AfterReplace = target => { foreach (string b in Directory.GetFiles(settleDir, "*.replaced")) File.Delete(b); }
                };
                settleInspected = Apply("settle-cache", null, null);
                settleInstalled = CompanionManagerBridge.InstallInspectedBytes(bundled, library, "settle-cache", Encoding.UTF8.GetBytes(settleDraft),
                    seen, settleReloads.Add, out kept, out error, loseBeforeSettling);
            }
            finally
            {
                CompanionCatalog.Forgotten -= settleListen;
            }
            string settleAfter = CompanionCatalog.DisplayNameForId("settle-cache", library, bundled);
            ok &= Check(sb, "studio host install: a verified draft whose displaced file vanished before settlement clears the cached name and requests no reload ("
                    + settlePrimed + ", then " + settleAfter + ")",
                settleCreated && settleInspected && !settleInstalled && kept == null && error != null && error.Contains("could not be found")
                && settleReloads.Count == 0 && Definition(settleDir) == settleDraft && Backups(settleDir) == 0 && Numbered(settleDir) == 0
                && settleForgotten.Contains("settle-cache") && settlePrimed == "Old Hare" && settleAfter == "New Hare");

            // Codex F's review of 1bd6e115: the replace succeeds, then another writer puts a third version in the canonical
            // file and the displaced bytes go, so the read-back finds neither the draft nor a kept name: a Conflict with
            // TargetWritten false. The canonical file changed all the same, so the cached name goes; the install fails and
            // requests no reload.
            string thirdDir = Path.Combine(library, "third-cache");
            string thirdVersion = "<animations><header><petname>Third Hare</petname></header></animations>";
            bool thirdCreated = Apply("third-cache", "<animations><header><petname>Old Hare</petname></header></animations>", null);
            string thirdPrimed = CompanionCatalog.DisplayNameForId("third-cache", library, bundled);
            var thirdForgotten = new List<string>();
            var thirdReloads = new List<string>();
            Action<string> thirdListen = forgottenId => thirdForgotten.Add(forgottenId);
            bool thirdInspected = false, thirdInstalled = true;
            CompanionCatalog.Forgotten += thirdListen;
            try
            {
                var thirdWriter = new CatalogWriteHooks
                {
                    AfterReplace = target =>
                    {
                        File.WriteAllText(target, thirdVersion);
                        foreach (string b in Directory.GetFiles(thirdDir, "*.replaced")) File.Delete(b);
                    }
                };
                thirdInspected = Apply("third-cache", null, null);
                thirdInstalled = CompanionManagerBridge.InstallInspectedBytes(bundled, library, "third-cache",
                    Encoding.UTF8.GetBytes("<animations><header><petname>New Hare</petname></header></animations>"), seen, thirdReloads.Add,
                    out kept, out error, thirdWriter);
            }
            finally
            {
                CompanionCatalog.Forgotten -= thirdListen;
            }
            string thirdAfter = CompanionCatalog.DisplayNameForId("third-cache", library, bundled);
            ok &= Check(sb, "studio host install: a replace whose read-back found a third version and no displaced file clears the cached name and requests no reload ("
                    + thirdPrimed + ", then " + thirdAfter + ")",
                thirdCreated && thirdInspected && !thirdInstalled && kept == null && error != null
                && error.Contains("Conflict") && error.Contains("does not read back as the bytes written")
                && thirdReloads.Count == 0 && Definition(thirdDir) == thirdVersion && Backups(thirdDir) == 0 && Numbered(thirdDir) == 0
                && thirdForgotten.Contains("third-cache") && thirdPrimed == "Old Hare" && thirdAfter == "Third Hare");

            // Codex F's review of 93a95ee9: a vacancy the rotation observes itself costs no archive. All 999 names are
            // taken and listed by the scan; then another writer removes the oldest, kept-1, at its own evaluation (before its
            // observation), between its observation and its re-time read (round 4b), or between that read and its removal.
            // The displaced bytes take kept-1 through the
            // hash-bound rename, nothing is evicted, and the 998 other copies are untouched. KeepInOldestName is called on
            // the held folder directly, so its outcome (no Evicted name) is read, not inferred.
            CatalogDisplaced RotateFreeing(string id, CatalogWriteHooks hooks, out string dir, out string backupName)
            {
                dir = FillKept(id);
                backupName = "." + CatalogTickInstall.FileName + "." + Guid.NewGuid().ToString("N") + ".replaced";
                File.WriteAllText(Path.Combine(dir, backupName), "displaced");
                string backupSha = CompanionProvenance.HashFile(Path.Combine(dir, backupName));
                CatalogFolderOpen open = CatalogFiles.OpenFolder(library, id);
                if (open.Folder == null) return null;
                using (CatalogFolder folder = open.Folder)
                    return folder.KeepInOldestName(backupName, CatalogTickInstall.FileName, backupSha, hooks);
            }
            bool TookFreedName(CatalogDisplaced outcome, string dir, string backupName)
            {
                if (outcome == null || outcome.Name != CatalogTickInstall.FileName + ".kept-1" || outcome.Evicted != null
                    || outcome.Missing || outcome.Unresolved || outcome.OverLimit) return false;
                if (!File.Exists(KeptAt(dir, 1)) || File.ReadAllText(KeptAt(dir, 1)) != "displaced" || File.Exists(Path.Combine(dir, backupName))) return false;
                for (int n = 2; n <= CatalogFiles.MaximumKept; n++)
                    if (!File.Exists(KeptAt(dir, n)) || File.ReadAllText(KeptAt(dir, n)) != "kept " + n) return false;
                return Numbered(dir) == CatalogFiles.MaximumKept && Backups(dir) == 0;
            }
            bool freedAtObserve = false;
            var freeAtObserve = new CatalogWriteHooks
            {
                BeforeRotationObserve = path =>
                {
                    if (freedAtObserve || !path.EndsWith(".kept-1", StringComparison.Ordinal)) return;
                    freedAtObserve = true;
                    File.Delete(path);
                }
            };
            string observeDir, observeBackup;
            CatalogDisplaced observed = RotateFreeing("rot-freed-observe", freeAtObserve, out observeDir, out observeBackup);
            ok &= Check(sb, "studio host rotation: a copy freed at its evaluation takes the displaced bytes, evicts nothing and keeps the 998 others ("
                    + (observed == null ? "no outcome" : (observed.Name ?? "no name") + ", evicted " + (observed.Evicted ?? "none")) + ")",
                freedAtObserve && TookFreedName(observed, observeDir, observeBackup));
            bool freedAtRemove = false;
            var freeAtRemove = new CatalogWriteHooks
            {
                BeforeRotationRemove = path =>
                {
                    if (freedAtRemove || !path.EndsWith(".kept-1", StringComparison.Ordinal)) return;
                    freedAtRemove = true;
                    File.Delete(path);
                }
            };
            string removeDir, removeBackup;
            CatalogDisplaced removedFirst = RotateFreeing("rot-freed-remove", freeAtRemove, out removeDir, out removeBackup);
            ok &= Check(sb, "studio host rotation: a copy gone at its removal takes the displaced bytes, evicts nothing and keeps the 998 others ("
                    + (removedFirst == null ? "no outcome" : (removedFirst.Name ?? "no name") + ", evicted " + (removedFirst.Evicted ?? "none")) + ")",
                freedAtRemove && TookFreedName(removedFirst, removeDir, removeBackup));
            // The lead's ruling on round 4's residuals: kept-1 is removed after its observation and before its write time is
            // re-read, which finds the name absent. The same vacancy, so the same outcome.
            bool freedAtRetime = false;
            var freeAtRetime = new CatalogWriteHooks
            {
                BeforeRotationRetime = path =>
                {
                    if (freedAtRetime || !path.EndsWith(".kept-1", StringComparison.Ordinal)) return;
                    freedAtRetime = true;
                    File.Delete(path);
                }
            };
            string retimeDir, retimeBackup;
            CatalogDisplaced retimedFirst = RotateFreeing("rot-freed-retime", freeAtRetime, out retimeDir, out retimeBackup);
            ok &= Check(sb, "studio host rotation: a copy gone at its re-time read takes the displaced bytes, evicts nothing and keeps the 998 others ("
                    + (retimedFirst == null ? "no outcome" : (retimedFirst.Name ?? "no name") + ", evicted " + (retimedFirst.Evicted ?? "none")) + ")",
                freedAtRetime && TookFreedName(retimedFirst, retimeDir, retimeBackup));

            // Codex F's review of 93a95ee9, at the outcome, with no operating-system failure induced: a rename that completed
            // and whose final path then failed verification answers Unresolved with the backup name. Studio names it as where
            // the previous definition was last verified, not as where it is, and says what the HOST removed, since another
            // writer may have freed a name too.
            string lastBackup = "." + CatalogTickInstall.FileName + "." + Guid.NewGuid().ToString("N") + ".replaced";
            string lastWrote = "Your draft was written to 'moved/" + CatalogTickInstall.FileName + "'. ";
            // The reasons are the ones RenameIfUnchanged gives (Codex F's review of 1bd6e115): the final path could not be read,
            // or it reads back as another path than the one asked for.
            string requestedKept = Path.Combine(library, "moved", CatalogTickInstall.FileName + ".kept-3");
            string landedElsewhere = Path.Combine(library, "elsewhere", CatalogTickInstall.FileName + ".kept-3");
            string unreadReason = CatalogFiles.RenamedElsewhereReason(lastBackup, null, requestedKept);
            string elsewhereReason = CatalogFiles.RenamedElsewhereReason(lastBackup, landedElsewhere, requestedKept);
            string renamedUnread = CatalogFiles.Act(CatalogActResult.Unsafe, null, unreadReason).ToString();
            string renamedElsewhere = CatalogFiles.Act(CatalogActResult.Unsafe, null, elsewhereReason).ToString();
            string unplaced = CompanionManagerBridge.RotationFailureText(lastWrote, lastBackup,
                new CatalogDisplaced { Name = lastBackup, Unverified = true, Unresolved = true, Reason = renamedUnread });
            string unplacedEvicted = CompanionManagerBridge.RotationFailureText(lastWrote, lastBackup,
                new CatalogDisplaced { Name = lastBackup, Unverified = true, Unresolved = true, Evicted = CatalogTickInstall.FileName + ".kept-7", Reason = renamedElsewhere });
            ok &= Check(sb, "studio host install: an unverified rotation names the backup as last verified there, and any removal as the host's own",
                unplaced != null && unplaced.StartsWith(lastWrote, StringComparison.Ordinal) && unplaced.Contains("The host removed no numbered copy")
                && unplaced.Contains("was last verified as '" + lastBackup + "'") && !unplaced.Contains("was kept as")
                && unplaced.Contains(renamedUnread) && unplaced.Contains("did not request a reload")
                && unplacedEvicted != null && unplacedEvicted.Contains("the host removed the kept copy '" + CatalogTickInstall.FileName + ".kept-7'")
                && unplacedEvicted.Contains("was last verified as '" + lastBackup + "'") && !unplacedEvicted.Contains("was kept as"));
            // The exact reasons, and Studio's text carrying each verbatim: nothing claims the bytes left the folder.
            ok &= Check(sb, "studio host install: a rename whose final path could not be read or differs says only that",
                unreadReason == lastBackup + " was renamed, but its final location could not be read"
                && elsewhereReason == lastBackup + " was renamed, but its final path reads " + landedElsewhere + ", not " + requestedKept
                && renamedUnread == "Unsafe: " + unreadReason && renamedElsewhere == "Unsafe: " + elsewhereReason
                && unplaced != null && unplaced.Contains("(" + renamedUnread + ")") && !unplaced.Contains("renamed outside")
                && unplacedEvicted != null && unplacedEvicted.Contains("(" + renamedElsewhere + ")") && !unplacedEvicted.Contains("renamed outside"));
            return ok;
        }

        private static bool Check(StringBuilder sb, string name, bool cond) { sb.AppendLine((cond ? "PASS: " : "FAIL: ") + name); return cond; }
        private static bool Finish(StringBuilder sb, bool ok)
        {
            sb.AppendLine(ok ? "RESULT=PASS" : "RESULT=FAIL");
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "dp-petstudio-selftest.txt"), sb.ToString()); } catch { }
            Console.Out.Write(sb.ToString());
            return ok;
        }

        private sealed class FakeCompanion : ICompanion
        {
            public int Id { get { return 1; } }
            public bool IsBusy { get { return false; } }
            public string TypeId { get { return ""; } }
        }

        /// <summary>A headless IHost: Companion Studio only needs it to contribute UI and hand back a pet manager.</summary>
        private sealed class RecordingHost : IHost
        {
            public string HostVersion { get { return "9999.0.0"; } }
            public bool SpeechEnabled { get { return true; } }
            public double Volume { get { return 0.5; } }
            public string OwnerName { get { return ""; } }
            public void SetOwnerName(string name) { }

            public readonly List<TrayItem> TrayItems = new List<TrayItem>();
            public readonly List<OptionsPane> OptionsPanes = new List<OptionsPane>();

            public event Action<ICompanion> CompanionSpawned;
            public event Action<PokeInfo> CompanionPoked;
            public event Action<ICompanion> CompanionLanded;
            public event Action HostShutdown;
            // Never called: it exists so the events count as "used" under TreatWarningsAsErrors (CS0067).
            internal void TouchEvents() { CompanionSpawned?.Invoke(new FakeCompanion()); CompanionPoked?.Invoke(null); CompanionLanded?.Invoke(null); HostShutdown?.Invoke(); }

            public void Say(ICompanion pet, string text) { }
            public void SayAll(string text) { }
            public void Say(ICompanion pet, string text, DesktopAICompanion.Modules.SpeechStyle style) { Say(pet, text); }
            public void SayAll(string text, DesktopAICompanion.Modules.SpeechStyle style) { SayAll(text); }
            public bool TryPlayAnimation(ICompanion pet, string animationName) { return true; }
            public void PlayAnimationAll(IReadOnlyList<string> animationCandidates) { }
            public ScreenContext CaptureScreenContext(ICompanion pet) { return new ScreenContext { WindowTitle = "", ProcessName = "", MonitorBounds = new PixelRect(0, 0, 1920, 1080) }; }
            public IDisposable RegisterHotkey(string combo, Action onPressed) { return new Noop(); }
            public IModuleStorage GetStorage(string moduleId) { return null; }
            public IModuleSettings GetSettings(string moduleId) { return null; }
            public IDisposable RegisterDropResponder(int priority, Func<bool> onDrop) { return new Noop(); }
            public IDisposable RegisterPokeResponder(string moduleId, int priority, Func<bool> onPoke) { return new Noop(); }
            public IDisposable RegisterCompanionDropResponder(int priority, Func<ICompanion, bool> onDrop) { return new Noop(); }
            public IDisposable RegisterCompanionPokeResponder(string moduleId, int priority, Func<ICompanion, bool> onPoke) { return new Noop(); }
            public bool IsCompanionAlive(ICompanion pet) { return pet != null; }
            // Fullscreen is environmental, so a double reports "no game running" unless a test says
            // otherwise; FullscreenActive lets one say otherwise.
            public bool FullscreenActive;
            public bool IsFullscreenActive { get { return FullscreenActive; } }
            public event Action<bool> FullscreenChanged;
            public void RaiseFullscreen(bool on)
            {
                FullscreenActive = on;
                var h = FullscreenChanged; if (h != null) h(on);
            }
            public bool PlaySound(string moduleId, byte[] audio, double volume) { return false; }
            public bool PlayNotificationSound(string moduleId) { return false; }
            public bool StopSound(string moduleId) { return false; }
            public IDisposable RegisterSpeechResponder(string moduleId, int priority, Func<SpeechRequest, bool> onSpeech) { return new Noop(); }
            public System.Threading.Tasks.Task<IReadOnlyList<CatalogItem>> FetchCatalogItemsAsync(string kind) { return System.Threading.Tasks.Task.FromResult((IReadOnlyList<CatalogItem>)new List<CatalogItem>()); }
            public System.Threading.Tasks.Task<byte[]> DownloadCatalogItemAsync(string kind, string id) { return System.Threading.Tasks.Task.FromResult(new byte[0]); }
            public ICompanionManager GetCompanionManager(string moduleId) { return new DenyingCompanionManager(); }
            // Settable so the theme assertion can drive the module BOTH ways without touching the machine's
            // OS setting -- which is the whole point of the module reading this instead of the registry.
            public bool IsDarkTheme { get; set; }
            public void Log(string moduleId, string message) { }
            public IReadOnlyList<string> PickFilesToOpen(string title, string fileKindLabel, IReadOnlyList<string> extensions) { return new List<string>(); }
            public bool OpenLink(string moduleId, string httpsUrl) { return false; }
            public void AddTrayItems(IEnumerable<TrayItem> items) { if (items != null) TrayItems.AddRange(items); }
            public void AddOptionsPane(OptionsPane pane) { if (pane != null) OptionsPanes.Add(pane); }
            public void PublishContext(string moduleId, string key, string valueJson) { }
            public string ReadContext(string key) { return ""; }
            public event Action<string> ContextChanged { add { } remove { } }

            private sealed class Noop : IDisposable { public void Dispose() { } }
        }
    }
}
