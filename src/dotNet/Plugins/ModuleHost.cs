using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.Plugins
{
    /// <summary>Why a module folder did not end up running. Id is the folder name (which is the module id by
    /// convention) because a module that failed early may never have produced a ModuleInfo to ask.</summary>
    internal sealed class ModuleLoadFailure
    {
        public string Id;
        public string Reason;
        /// <summary>True when the module is fine but this host is too old — it declared a MinHostVersion above
        /// the running version. Worth distinguishing: the fix is updating the app, not reinstalling the module.</summary>
        public bool NeedsNewerHost;
    }

    /// <summary>
    /// Loads plugin module DLLs from a folder, each in its own collectible <see cref="AssemblyLoadContext"/>,
    /// while sharing the single DesktopAICompanion.Contracts assembly from the default context so IModule/IHost
    /// types unify across host and modules. A module that fails to load or init is isolated (logged +
    /// skipped) so one bad module can never take the host down. Sideload layout: &lt;modulesRoot&gt;/&lt;id&gt;/&lt;id&gt;.dll.
    /// </summary>
    internal sealed class ModuleHost : IDisposable
    {
        // Directory was here, assigned once and read by nothing: Loaded is private to this type, and
        // its only consumers are ShutdownAll (Module, Alc) and the Modules projection (Module).
        private sealed class Loaded { public IModule Module; public ModuleLoadContext Alc; public string Folder; public string Id; }
        private readonly List<Loaded> _loaded = new List<Loaded>();
        private readonly List<ModuleLoadFailure> _failures = new List<ModuleLoadFailure>();

        // Published as an immutable array, replaced whole after every Add and on ShutdownAll (RA-276). Modules
        // is read off the UI thread: CompanionHost.PlaySound's permission lookup runs on the caller's thread,
        // and a Reminder chime due at launch plays from a pool thread while LoadFrom is still adding modules.
        // A LINQ projection over the mutable _loaded list could see a growth mid-enumeration; a reader of the
        // array sees the set as it was at the last publish, which is what a permission lookup wants.
        private volatile IModule[] _snapshot = new IModule[0];
        public IReadOnlyList<IModule> Modules { get { return _snapshot; } }
        private void PublishSnapshot() { _snapshot = _loaded.Select(l => l.Module).ToArray(); }

        /// <summary>Folders that looked like a module but did not end up running, with the reason.
        ///
        /// Without this the failure is invisible: the Modules pane enumerates FOLDERS to decide what is
        /// installed, so a broken module counts as installed (and is filtered out of "available"), reports no
        /// live version (so no update is ever offered), and shows "restart to activate" forever — leaving
        /// Uninstall, which deletes the module's settings and keys, as the only way out of a state the user
        /// did not cause.</summary>
        public IReadOnlyList<ModuleLoadFailure> Failures { get { return _failures.ToList(); } }

        private void Fail(string dir, string reason, Action<string> log)
        {
            string id = Path.GetFileName(dir);
            _failures.Add(new ModuleLoadFailure { Id = id, Reason = reason });
            if (log != null) log("module did not load: " + id + " -- " + reason);
        }

        /// <summary>Scan the modules root and load every module folder. Returns the count loaded.</summary>
        public int LoadFrom(string modulesRoot, IHost host, Action<string> log)
        {
            return LoadFrom(modulesRoot, host, log, null);
        }

        /// <summary>
        /// As above, but never loading a folder named in <paramref name="pendingRemoval"/> (F352). Those are
        /// the ids PendingModuleRemovals could not delete this launch -- still locked by a sibling instance
        /// or an indexer -- and loading one would lock its DLL again in THIS process, so the retry on the next
        /// launch fails the same way for as long as the app keeps being restarted. Recorded as a failure with
        /// the reason, so the Modules pane says why rather than "restart to activate".
        /// </summary>
        public int LoadFrom(string modulesRoot, IHost host, Action<string> log, IReadOnlyCollection<string> pendingRemoval)
        {
            if (string.IsNullOrWhiteSpace(modulesRoot) || !Directory.Exists(modulesRoot)) return 0;
            int count = 0;
            // Admitted modules wait here until every folder has been looked at (N-audit-1106-233): a legacy data folder
            // moves to a module's own folder only when exactly one admitted module maps to it, which needs them all.
            // Init then runs in the same order the walk admitted them.
            var admitted = new List<Admitted>();
            foreach (string dir in Directory.GetDirectories(modulesRoot))
            {
                if (IsPendingRemoval(dir, pendingRemoval))
                {
                    Fail(dir, "still being removed: its folder was locked when this launch tried; it goes on a later launch", log);
                    continue;
                }
                ModuleLoadContext alc = null;
                try
                {
                    string dll = FindModuleDll(dir);
                    if (dll == null)
                    {
                        Fail(dir, "no module DLL in the folder", log);
                        continue;
                    }
                    alc = new ModuleLoadContext(dll);
                    Assembly asm = alc.LoadFromAssemblyPath(dll);
                    // A partial type load stays fail-closed (F342): the module is refused whole, below, before Init. What
                    // changed is the ORDER (N-audit-1106-025). GetTypes threw before the MinHostVersion gate could run, so a
                    // too-new module whose assembly holds any type implementing a contract interface this host lacks (the
                    // usual shape of "needs a newer host") was refused as a ReflectionTypeLoadException with
                    // NeedsNewerHost false, and the pane offered no "needs a newer app" answer. The IModule type is looked
                    // up in the types that DID load only to read its requirement; whatever the gate says, the module
                    // never runs.
                    Type[] types;
                    ReflectionTypeLoadException partialLoad = null;
                    try { types = asm.GetTypes(); }
                    catch (ReflectionTypeLoadException ex)
                    {
                        partialLoad = ex;
                        types = ex.Types ?? new Type[0];
                    }
                    Type moduleType = types.FirstOrDefault(t => t != null && !t.IsAbstract && typeof(IModule).IsAssignableFrom(t));
                    if (moduleType == null && partialLoad != null) throw partialLoad;
                    if (moduleType == null)
                    {
                        Fail(dir, "no type implementing IModule", log);
                        alc.Unload();
                        continue;
                    }
                    var module = (IModule)Activator.CreateInstance(moduleType);

                    // Check the module's declared MinHostVersion BEFORE Init: a module the host cannot
                    // satisfy must never touch it. Refusing is a log + unload, never a throw, so one
                    // too-new module cannot stop the others from loading.
                    ModuleInfo info = module.Info;
                    string requirement;
                    if (!ModuleHostRequirement.IsSatisfied(
                            host != null ? host.HostVersion : "",
                            info != null ? info.MinHostVersion : "",
                            out requirement))
                    {
                        // Not a defect: a module correctly refusing an older host. Recorded all the same, so
                        // the pane can say WHY rather than showing a module that silently never runs.
                        //
                        // Keyed by the FOLDER NAME like every other failure (F343). The pane matches failures
                        // to the folders it enumerates, so a refusal filed under Info.Id was invisible the
                        // moment the two differed and the row fell back to "restart to activate". The
                        // declared id still travels in the reason when it is not the folder's.
                        string folder = Path.GetFileName(dir);
                        string declaredId = info != null && !string.IsNullOrWhiteSpace(info.Id) ? info.Id.Trim() : "";
                        bool idDiffers = declaredId.Length > 0 && !string.Equals(declaredId, folder, StringComparison.OrdinalIgnoreCase);
                        _failures.Add(new ModuleLoadFailure
                        {
                            Id = folder,
                            Reason = requirement + (idDiffers ? " (module id '" + declaredId + "')" : ""),
                            NeedsNewerHost = true,
                        });
                        if (log != null)
                            log("module skipped: " + (declaredId.Length > 0 ? declaredId : folder) + " " + requirement);
                        alc.Unload();
                        continue;
                    }
                    // The gate is satisfied, so the partial load is the module's own fault: refused whole, as before, with
                    // the loader's reason (the catch below names the exception and unloads).
                    if (partialLoad != null) throw partialLoad;

                    // ONE MODULE PER ID (N-audit-1106-257, owner decision (b)). A second module declaring an id a loaded one
                    // already has is refused before Init, keyed by its folder like every refusal: two modules with one id
                    // share its data folder and its sign-in grant, and uninstalling either takes the other's. A module whose
                    // folder is not named after its id still loads, as it did, and the log says so; its row says it too.
                    string loadedFolder = Path.GetFileName(dir);
                    string ownId = info != null && !string.IsNullOrWhiteSpace(info.Id) ? info.Id.Trim() : "";
                    string holder = ownId.Length > 0 ? FolderHolding(ownId, admitted) : null;
                    if (holder != null)
                    {
                        // Says which folder WON (Codex review of lane bl/d, R6): the first one this launch's walk loaded.
                        Fail(dir, "another module already loaded declares the id '" + ownId + "': the folder '" + holder +
                            "' loaded first and keeps it; two modules with one id would share its data folder and its sign-in grant", log);
                        alc.Unload();
                        continue;
                    }
                    if (ownId.Length > 0 && !string.Equals(ownId, loadedFolder, StringComparison.OrdinalIgnoreCase) && log != null)
                        log("module '" + ownId + "' loads from the folder '" + loadedFolder + "', which is not named after its id; " +
                            "its data and sign-in grant are kept under the id");

                    admitted.Add(new Admitted { Module = module, Alc = alc, Dir = dir, Folder = loadedFolder, Id = ownId, Requirement = requirement });
                }
                catch (Exception ex)
                {
                    Fail(dir, ex.GetType().Name + ": " + ex.Message, log);
                    if (alc != null) { try { alc.Unload(); } catch { } }
                }
            }

            MoveLegacyDataFolders(admitted.ConvertAll(x => x.Id), DataRootForSelfTest ?? Path.Combine(AppPaths.DataRoot, "modules"), log);

            foreach (Admitted a in admitted)
            {
                IModule module = a.Module;
                ModuleLoadContext alc = a.Alc;
                string loadedFolder = a.Folder, ownId = a.Id, requirement = a.Requirement;
                try
                {
                    // Attribute everything registered inside Init to this module. The finally is the
                    // whole point: a module that throws from Init must not leave the next one's panes
                    // credited to it -- and, since F344, must not keep its OWN either: an Init that threw
                    // after contributing is rolled back (tray items, panes, responders, hotkeys, event
                    // subscriptions), so the module the pane reports as failed holds nothing in the host.
                    var attributing = host as CompanionHost;
                    if (attributing != null) attributing.BeginModuleInit(module.Info != null ? module.Info.Id : null);
                    bool initialised = false;
                    try { module.Init(host); initialised = true; }
                    finally
                    {
                        if (attributing != null)
                        {
                            if (initialised) attributing.EndModuleInit();
                            else attributing.RollBackModuleInit();
                        }
                    }
                    _loaded.Add(new Loaded { Module = module, Alc = alc, Folder = loadedFolder, Id = ownId });
                    PublishSnapshot();
                    count++;
                    // GUARDED, like the two reads of Info above it. This line dereferenced it bare,
                    // inside the same try that had already written `module.Info != null ? ... : null`
                    // twenty lines earlier -- and it runs AFTER _loaded.Add, so a null Info threw into
                    // the catch below and the module ended up in BOTH Modules and Failures, with
                    // alc.Unload() requested underneath a module whose Init had already registered
                    // panes and tray items. The class promises the opposite at the top of this file:
                    // "a module that fails to load or init is isolated ... so one bad module can never
                    // take the host down."
                    //
                    // Not reachable with any in-repo module -- all eight declare Info -- so this is the
                    // third-party path. Which is exactly the path the isolation promise is FOR.
                    ModuleInfo loadedInfo = module.Info;
                    if (log != null)
                        log("module loaded: " +
                            (loadedInfo != null ? loadedInfo.Id : "(no ModuleInfo)") + " " +
                            (loadedInfo != null ? loadedInfo.Version : "?") +
                            (requirement.Length > 0 ? " (" + requirement + ")" : ""));
                }
                catch (Exception ex)
                {
                    Fail(a.Dir, ex.GetType().Name + ": " + ex.Message, log);
                    try { a.Alc.Unload(); } catch { }
                }
            }
            return count;
        }

        /// <summary>The folder of the loaded module that declares <paramref name="id"/>, or null when none does. By the id each
        /// module declared when it was ADMITTED, never its Info getter asked again: a getter that later throws or changes
        /// must not let a second copy of the id in (Codex review of lane bl/d, R6).</summary>
        private string FolderHolding(string id, List<Admitted> admitted)
        {
            foreach (Loaded l in _loaded)
                if (!string.IsNullOrEmpty(l.Id) && string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase)) return l.Folder;
            if (admitted != null)
                foreach (Admitted a in admitted)
                    if (!string.IsNullOrEmpty(a.Id) && string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)) return a.Folder;
            return null;
        }

        /// <summary>A module the walk admitted, waiting for its Init.</summary>
        private sealed class Admitted
        {
            public IModule Module; public ModuleLoadContext Alc; public string Dir; public string Folder; public string Id; public string Requirement;
        }

        /// <summary>--module-host-selftest: the data root the legacy move works in; null for the app's own.</summary>
        internal string DataRootForSelfTest { get; set; }

        /// <summary>
        /// The one-time move of a module's data out of the folder ids used to share (N-audit-1106-233, owner decision (a)):
        /// an id with characters outside letters, digits, '-' and '_' now has a folder of its own (CompanionHost.SafeId), and
        /// its old one (LegacySafeId) moves there when exactly one admitted module maps to that old folder, no module owns it
        /// as its own folder, and the new folder does not exist yet. Anything else leaves both where they are, and says so.
        /// </summary>
        internal static void MoveLegacyDataFolders(IList<string> ids, string dataRoot, Action<string> log)
        {
            if (ids == null || string.IsNullOrEmpty(dataRoot)) return;
            var mapping = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string id in ids)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                owned.Add(CompanionHost.SafeId(id));
                string legacy = CompanionHost.LegacySafeId(id);
                if (string.Equals(legacy, CompanionHost.SafeId(id), StringComparison.OrdinalIgnoreCase)) continue;
                List<string> mapped;
                if (!mapping.TryGetValue(legacy, out mapped)) mapping[legacy] = mapped = new List<string>();
                mapped.Add(id);
            }
            foreach (KeyValuePair<string, List<string>> entry in mapping)
            {
                string from = Path.Combine(dataRoot, entry.Key);
                if (!Directory.Exists(from)) continue;
                if (entry.Value.Count != 1 || owned.Contains(entry.Key))
                {
                    if (log != null) log("module data: the folder '" + entry.Key + "' is shared by " + entry.Value.Count + " module id(s)" +
                        (owned.Contains(entry.Key) ? " and is a module's own" : "") + ", so it stays where it is and each id starts with a folder of its own");
                    continue;
                }
                string to = Path.Combine(dataRoot, CompanionHost.SafeId(entry.Value[0]));
                if (Directory.Exists(to)) continue;
                try
                {
                    Directory.Move(from, to);
                    if (log != null) log("module data: '" + entry.Value[0] + "' moved from the shared folder '" + entry.Key + "' to its own");
                }
                catch (Exception ex)
                {
                    if (log != null) log("module data: '" + entry.Value[0] + "' could not move from '" + entry.Key + "' (" + ex.GetType().Name + "); it starts with a folder of its own");
                }
            }
        }

        /// <summary>--module-host-selftest: admit <paramref name="module"/> as if it had loaded from <paramref name="folder"/>
        /// declaring <paramref name="id"/>, so the uniqueness check can be asked about a module whose getter has since failed.</summary>
        internal void AdmitForSelfTest(IModule module, string folder, string id)
        {
            // No PublishSnapshot: the uniqueness check reads the admitted ids, and Modules is the loader's own adds alone.
            _loaded.Add(new Loaded { Module = module, Folder = folder, Id = id });
        }

        private static bool IsPendingRemoval(string dir, IReadOnlyCollection<string> pendingRemoval)
        {
            if (pendingRemoval == null || pendingRemoval.Count == 0) return false;
            string folder = Path.GetFileName(dir);
            foreach (string id in pendingRemoval)
                if (string.Equals(id, folder, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// The module's own assembly in <paramref name="dir"/>: <c>&lt;folder&gt;.dll</c> when it exists; else
        /// the assembly the folder's single <c>*.deps.json</c> names (the anchor tests/Invoke-SelfTests.ps1
        /// already uses to tell a module DLL from its dependencies); else the first DLL that is not one of the
        /// host's own. The fallback excluded only Contracts.dll, and every module folder also ships
        /// DesktopAICompanion.ModuleKit.dll, so a sideloaded folder not named after its assembly could have
        /// ModuleKit chosen and be refused as "no type implementing IModule" (RA-291). Internal for
        /// --module-host-selftest, which drives it over fixture folders.
        /// </summary>
        internal static string FindModuleDll(string dir)
        {
            string preferred = Path.Combine(dir, Path.GetFileName(dir) + ".dll");
            if (File.Exists(preferred)) return preferred;
            string[] deps = Directory.GetFiles(dir, "*.deps.json");
            if (deps.Length == 1)
            {
                string assemblyName = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(deps[0]));
                string named = Path.Combine(dir, assemblyName + ".dll");
                if (File.Exists(named)) return named;
            }
            foreach (string f in Directory.GetFiles(dir, "*.dll"))
                if (!Path.GetFileName(f).StartsWith("DesktopAICompanion.", StringComparison.OrdinalIgnoreCase))
                    return f;
            return null;
        }

        public void ShutdownAll(Action<string> log)
        {
            foreach (Loaded l in _loaded)
            {
                try { l.Module.Shutdown(); }
                catch (Exception ex)
                {
                    // INSIDE A CATCH, which is why this one is worse than the load-time twin. It read
                    // `l.Module.Info.Id` bare, so a module with a null Info that ALSO threw from
                    // Shutdown raised an NRE from the handler itself -- escaping ShutdownAll entirely
                    // and skipping Alc.Unload() for this module AND every module after it in the list.
                    // A handler that can throw is not a handler.
                    if (log != null)
                    {
                        ModuleInfo info = null;
                        try { info = l.Module.Info; } catch { }
                        log("module shutdown error (" +
                            (info != null ? info.Id : "(no ModuleInfo)") + "): " + ex.Message);
                    }
                }
                try { l.Alc.Unload(); } catch { }
            }
            _loaded.Clear();
            PublishSnapshot();
        }

        public void Dispose() { ShutdownAll(null); }

        /// <summary>
        /// Per-module load context. The <c>Load</c> override returns null for DesktopAICompanion.Contracts so it
        /// resolves from the default context (a single shared contract assembly = unified IModule/IHost
        /// types); the module's own dependencies resolve from its folder via the dependency resolver.
        /// </summary>
        private sealed class ModuleLoadContext : AssemblyLoadContext
        {
            private readonly AssemblyDependencyResolver _resolver;
            private readonly string _moduleDir;
            public ModuleLoadContext(string moduleDll)
                : base("module:" + Path.GetFileNameWithoutExtension(moduleDll), true)
            { _resolver = new AssemblyDependencyResolver(moduleDll); _moduleDir = Path.GetDirectoryName(moduleDll); }

            protected override Assembly Load(AssemblyName name)
            {
                if (name.Name == "DesktopAICompanion.Contracts") return null;   // share from the default context
                string path = _resolver.ResolveAssemblyToPath(name);
                return path != null ? LoadFromAssemblyPath(path) : null;
            }

            protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
            {
                // A module can carry native dependencies (e.g. onnxruntime.dll for the Fortunes smart
                // engine). First try the module's deps.json (runtimes\<rid>\native\ or the NuGet cache) via
                // the dependency resolver.
                string path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
                if (path != null && File.Exists(path)) return LoadUnmanagedDllFromPath(path);
                // Some native-carrying packages (onnxruntime) flatten their native dll beside the module dll
                // rather than under runtimes\<rid>\native\; probe the module's own folder so it resolves on an
                // installed machine too (no NuGet cache). IntPtr.Zero falls back to default OS/host resolution.
                string file = Path.HasExtension(unmanagedDllName) ? unmanagedDllName : unmanagedDllName + ".dll";
                string local = _moduleDir != null ? Path.Combine(_moduleDir, file) : null;
                if (local != null && File.Exists(local)) return LoadUnmanagedDllFromPath(local);
                return IntPtr.Zero;
            }
        }
    }
}
