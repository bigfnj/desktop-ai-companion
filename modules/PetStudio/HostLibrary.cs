using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.PetStudioModule
{
    /// <summary>
    /// The host's create-new install and whole listing (ICompanionInstallNew, added after host 1.12.0), reached only
    /// through here (Codex's third look at N-audit-1106-309, P1 3). Companion Studio names no MinHostVersion for it, so it
    /// runs on an older host as before: there the interface is missing from the host's Contracts.dll, compiling
    /// <see cref="Bind"/> throws TypeLoadException at its call, <see cref="Of"/> answers null, and Install pack keeps
    /// InstalledTypes and InstallType, whose write replaces what an id holds (N-studio-pack-conditional-write-01). No type
    /// in this assembly implements the interface, because one that did would fail
    /// the whole assembly's load on an older host, which ModuleHost refuses; the self-check reaches <see cref="Bind"/>
    /// through a DispatchProxy built at run time instead.
    /// </summary>
    internal sealed class HostLibrary
    {
        internal delegate bool ListTypes(out IReadOnlyList<CompanionTypeInfo> types, out string error);
        internal delegate bool CreateType(string typeId, string animationsXml, out string error);

        /// <summary>The whole listing: false when a pet root that exists could not be listed.</summary>
        public ListTypes List;
        /// <summary>The create-new install: refuses an id installed in any form, and never replaces a file.</summary>
        public CreateType InstallNew;

        /// <summary>What <paramref name="pets"/> offers, or null: no service, a host without the interface, or a host whose
        /// Contracts.dll does not have it.</summary>
        internal static HostLibrary Of(object pets)
        {
            if (pets == null) return null;
            try { return Bind(pets); }
            catch (TypeLoadException) { return null; }
            catch (MissingMethodException) { return null; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static HostLibrary Bind(object pets)
        {
            var offered = pets as ICompanionInstallNew;
            if (offered == null) return null;
            return new HostLibrary { List = offered.TryInstalledTypes, InstallNew = offered.InstallNewType };
        }
    }
}
