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
    /// What the loader ADMITTED a running module as: the id and the permissions its Info declared when the loader read it,
    /// once, before Init (N-audit-1201-F-C01). The permission gate (CompanionHost.ModuleDeclares) answers from these and
    /// never asks the module's Info getter again: a third-party getter that throws once Init is done, or answers another
    /// module's id or a wider set, used to end the app on a speech check or take the gated verbs from every module after it.
    /// </summary>
    internal sealed class ModuleAdmission
    {
        public IModule Module;
        public string Id;
        public ModulePermissions Permissions;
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
        private sealed class Loaded
        {
            public IModule Module; public ModuleLoadContext Alc; public string Folder; public string Id; public Action RetireCatalog;
            /// <summary>The permissions the module declared at admission (F-C01), beside the id the loader already kept.</summary>
            public ModulePermissions Permissions;
        }
        private readonly List<Loaded> _loaded = new List<Loaded>();
        private readonly List<ModuleLoadFailure> _failures = new List<ModuleLoadFailure>();

        // Published as an immutable array, replaced whole after every Add and on ShutdownAll (RA-276). Modules
        // is read off the UI thread: CompanionHost.PlaySound's permission lookup runs on the caller's thread,
        // and a Reminder chime due at launch plays from a pool thread while LoadFrom is still adding modules.
        // A LINQ projection over the mutable _loaded list could see a growth mid-enumeration; a reader of the
        // array sees the set as it was at the last publish, which is what a permission lookup wants.
        private volatile IModule[] _snapshot = new IModule[0];
        public IReadOnlyList<IModule> Modules { get { return _snapshot; } }
        // The admissions, published beside Modules and at the same moments, so the permission gate sees exactly the set
        // Modules shows (a module joins both once its Init returns, and leaves both at ShutdownAll).
        private volatile ModuleAdmission[] _admissions = new ModuleAdmission[0];
        internal IReadOnlyList<ModuleAdmission> Admissions { get { return _admissions; } }
        private void PublishSnapshot()
        {
            _snapshot = _loaded.Select(l => l.Module).ToArray();
            _admissions = _loaded.Select(l => new ModuleAdmission { Module = l.Module, Id = l.Id, Permissions = l.Permissions }).ToArray();
        }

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
                    Fail(dir, "still being removed. See the startup log for the reason the uninstall could not finish.", log);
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

                    // Third-party metadata can change or throw after Init. Keep the values this launch admitted: the id, and
                    // the permissions the gate answers from (F-C01).
                    admitted.Add(new Admitted {
                        Module = module, Alc = alc, Dir = dir, Folder = loadedFolder, Id = ownId, InitOwner = info?.Id,
                        Permissions = info != null ? info.Permissions : ModulePermissions.None,
                        LoadSummary = (info == null ? "(no ModuleInfo) ?" : info.Id + " " + info.Version) +
                            (requirement.Length > 0 ? " (" + requirement + ")" : ""),
                    });
                }
                catch (Exception ex)
                {
                    Fail(dir, ex.GetType().Name + ": " + ex.Message, log);
                    if (alc != null) { try { alc.Unload(); } catch { } }
                }
            }

            NoteLegacyDataFolders(admitted.ConvertAll(x => x.Id), DataRootForSelfTest ?? Path.Combine(AppPaths.DataRoot, "modules"), log);

            foreach (Admitted a in admitted)
            {
                IModule module = a.Module;
                ModuleLoadContext alc = a.Alc;
                string loadedFolder = a.Folder, ownId = a.Id;
                try
                {
                    // Attribute everything registered inside Init to this module. The finally is the
                    // whole point: a module that throws from Init must not leave the next one's panes
                    // credited to it -- and, since F344, must not keep its OWN either: an Init that threw
                    // after contributing is rolled back (tray items, panes, responders, hotkeys, event
                    // subscriptions), so the module the pane reports as failed holds nothing in the host.
                    var attributing = host as CompanionHost;
                    if (attributing != null) attributing.BeginModuleInit(a.InitOwner);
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
                    _loaded.Add(new Loaded { Module = module, Alc = alc, Folder = loadedFolder, Id = ownId, Permissions = a.Permissions,
                        RetireCatalog = attributing == null ? (Action)null : () => attributing.RetireCatalogOwner(a.InitOwner) });
                    PublishSnapshot();
                    count++;
                    if (log != null) log("module loaded: " + a.LoadSummary);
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
            public IModule Module; public ModuleLoadContext Alc; public string Dir; public string Folder; public string Id;
            public string InitOwner; public string LoadSummary; public ModulePermissions Permissions;
        }

        /// <summary>--module-host-selftest: the data root the legacy note looks in; null for the app's own.</summary>
        internal string DataRootForSelfTest { get; set; }

        /// <summary>
        /// The folder ids used to share, NAMED and never moved (N-audit-1106-233, revised 2026-11-28). An id with characters
        /// outside letters, digits, '-' and '_' has a folder of its own (CompanionHost.SafeId) and starts with a fresh one;
        /// its old folder (LegacySafeId) may hold its data from before, or another module's, and who owns it cannot be proved
        /// from one launch's admitted modules (a module skipped this launch, for its MinHostVersion say, may own it). So it
        /// stays where it is, nothing reads it, and the log says where it is. Pure but for the existence probes and the log.
        /// </summary>
        internal static void NoteLegacyDataFolders(IList<string> ids, string dataRoot, Action<string> log)
        {
            if (ids == null || string.IsNullOrEmpty(dataRoot) || log == null) return;
            foreach (string id in ids)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                string legacy = CompanionHost.LegacySafeId(id), own = CompanionHost.SafeId(id);
                if (string.Equals(legacy, own, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Directory.Exists(Path.Combine(dataRoot, legacy))) continue;
                log("module data: '" + id + "' keeps its data in a folder of its own, '" + own + "'; the folder '" + legacy +
                    "' that ids like it shared before is left where it is and is not read (move what is yours from it by hand)");
            }
        }

        /// <summary>The id the module loaded from <paramref name="folder"/> was ADMITTED under, captured by the loader at
        /// admission (Codex ff5c1ae9, point 3b), or null when no module was loaded from it.</summary>
        internal string AdmittedIdOf(string folder)
        {
            foreach (Loaded l in _loaded)
                if (l != null && string.Equals(l.Folder, folder, StringComparison.OrdinalIgnoreCase))
                    return l.Id;
            return null;
        }

        /// <summary>The permissions the module loaded from <paramref name="folder"/> was ADMITTED with, the set the permission
        /// gate enforces (F-C01), or null when no module was loaded from it: the Modules pane's update question compares an
        /// offered build with these, never with the module's Info read again (N-audit-1201-F-C01, the review's second point).</summary>
        internal ModulePermissions? AdmittedPermissionsOf(string folder)
        {
            foreach (Loaded l in _loaded)
                if (l != null && string.Equals(l.Folder, folder, StringComparison.OrdinalIgnoreCase))
                    return l.Permissions;
            return null;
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
            return FindModuleDll(dir, Path.GetFileName(dir));
        }

        /// <summary>As above, for a folder that will be named <paramref name="folderName"/> once it is in place: the launch-time
        /// update swap asks it of a staged payload ("&lt;id&gt;.staged") about the folder it becomes, "&lt;id&gt;" (F-C03).</summary>
        internal static string FindModuleDll(string dir, string folderName)
        {
            string preferred = Path.Combine(dir, folderName + ".dll");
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
                l.RetireCatalog?.Invoke();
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
