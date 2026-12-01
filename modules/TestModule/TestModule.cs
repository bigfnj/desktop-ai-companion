using System;
using System.Collections.Generic;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.TestModule
{
    /// <summary>Reference module for S1: subscribes to a lifecycle event and contributes UI, exercising
    /// the whole ABI (events + services + tray/options contributions) with no real behavior.
    ///
    /// It also carries the minimal exercise of the pet-manager ABI (Companion Studio drives SpawnPreview
    /// live; this is the smallest module that does). This module is never published (no modules-dist
    /// entry), so its tray items are a developer's way to drive ICompanionManager -- including the preview
    /// spawn -- through a real AssemblyLoadContext against the real host, which is the only way to eyeball
    /// that a preview pet stays out of settings.json and out of the tray's Remove submenu. Since F207 every
    /// read here goes through the ABI too, so building it is the compile-time proof that the ABI is
    /// sufficient to write a pet-authoring module against.
    /// </summary>
    public sealed class TestModule : IModule
    {
        private IHost _host;
        private ICompanionPreview _preview;

        public ModuleInfo Info
        {
            get
            {
                if (_host != null && Environment.GetEnvironmentVariable("DESKTOP_AI_COMPANION_TESTMODULE_INFO_AFTER_INIT_THROWS") == "1")
                    throw new InvalidOperationException("self-test: module Info stopped after Init");
                return _info;
            }
        }

        private readonly ModuleInfo _info = new ModuleInfo
        {
            Id = "testmodule",
            Name = "Test Module",
            Version = "1.0.0",
            MinHostVersion = "1.0.0",
            Permissions = ModulePermissions.Speech | ModulePermissions.Companions,
        };

        public void Init(IHost host)
        {
            _host = host;
            host.CompanionPoked += OnPoked;
            // The shared sign-in's change event (host 1.8.0), subscribed for the Init-rollback check alone: it is the
            // seventh ledgered event, and with no in-tree module subscribing before a throw, deleting its Ledger call
            // passed every rollback check (the 2026-10-29 audit, A-host-04). This module declares no ClaudeCodeSignIn
            // and reads nothing; the handler does nothing. Asked with `as`, as the ABI says, so a host without the
            // interface is simply not subscribed. Never published (no modules-dist entry), so no MinHostVersion moves.
            _credentials = host as IHostCredentials;
            if (_credentials != null) _credentials.CredentialChanged += OnCredentialChanged;
            host.AddTrayItems(new List<TrayItem>
            {
                new TrayItem { Label = "TestModule OK", Group = 9, Order = 0, Click = TrayClicked },
                new TrayItem
                {
                    Label = "Preview a companion from XML",
                    Group = 9,
                    Order = 1,
                    Visible = delegate { return _preview == null || !_preview.IsAlive; },
                    Click = PreviewClicked,
                },
                new TrayItem
                {
                    Label = "Remove the preview companion",
                    Group = 9,
                    Order = 2,
                    Visible = delegate { return _preview != null && _preview.IsAlive; },
                    Click = RemovePreviewClicked,
                },
            });
            host.AddOptionsPane(new OptionsPane
            {
                Title = "Test Module",
                Schema = new List<SettingField>
                {
                    new SettingField { Id = "greeting", Label = "Greeting", Kind = SettingKind.Text },
                },
            });

            // A switch for --module-host-selftest and nothing else: with this variable set, Init throws
            // AFTER every contribution above has landed, which is the shape no in-tree module has and the
            // host's isolation promise is written for -- a failed module must hold nothing in the host
            // (F344). The self-test sets it for one load and clears it again.
            if (Environment.GetEnvironmentVariable(ThrowInInitSwitch) == "1")
                throw new InvalidOperationException("self-test: Init threw after contributing");
        }

        /// <summary>Environment variable name the host self-test sets to make Init throw after contributing.</summary>
        public const string ThrowInInitSwitch = "DESKTOP_AI_COMPANION_TESTMODULE_THROW_IN_INIT";

        // Say(pet, ...), not SayAll: a poke is a reaction belonging to the pet that was poked. This is the
        // reference module, so it should demonstrate the policy rather than the bug it replaced.
        private void OnPoked(PokeInfo info)
        {
            if (_host == null || info == null) return;
            if (info.Pet != null) _host.Say(info.Pet, "poked!"); else _host.SayAll("poked!");
        }
        private void TrayClicked() { if (_host != null) _host.SayAll("test module tray click"); }

        private IHostCredentials _credentials;
        private void OnCredentialChanged(HostCredentialId credential, long revision) { }

        /// <summary>
        /// Spawn a preview from a pet the user already has installed, read back through the pet manager.
        /// A real authoring module would pass the XML its editor is holding; the point here is only to drive
        /// the SpawnPreview verb end to end.
        /// </summary>
        private void PreviewClicked()
        {
            if (_host == null) return;
            ICompanionManager pets = _host.GetCompanionManager(Info.Id);
            string error;

            // Any installed type will do as sample XML; prefer a non-built-in one so the preview is visibly
            // a different pet from the one already on screen. Read through the ABI verb the module already
            // has permission for (F207): the old hand-rolled read walked the INSTALLED layout's %LOCALAPPDATA%
            // library, so in the portable dev tree this module builds into it found nothing to preview.
            string xml = null;
            foreach (CompanionTypeInfo type in pets.InstalledTypes())
            {
                if (type == null || type.IsBuiltIn) continue;
                string readError;
                if (pets.TryReadTypeXml(type.TypeId, out xml, out readError)) break;
                xml = null;
            }
            if (xml == null)
            {
                _host.SayAll("No installed companion to preview. Download one from Options, Companions first" +
                             (string.IsNullOrEmpty(pets.CompanionsDirectory) ? "." : " (the library is " + pets.CompanionsDirectory + ")."));
                return;
            }

            if (!pets.ValidateXml(xml, out error))
            {
                _host.SayAll("Preview XML failed validation: " + error);
                return;
            }

            _preview = pets.SpawnPreview(xml, out error);
            _host.SayAll(_preview != null
                ? "Preview companion spawned. It is NOT in your saved companion mix."
                : "Preview refused: " + error);
        }

        private void RemovePreviewClicked()
        {
            ICompanionPreview preview = _preview;
            _preview = null;
            if (preview != null) preview.Remove();
            if (_host != null) _host.SayAll("Preview removed.");
        }

        public void Shutdown()
        {
            ICompanionPreview preview = _preview;
            _preview = null;
            if (preview != null) { try { preview.Remove(); } catch { } }
            if (_host != null) _host.CompanionPoked -= OnPoked;
            IHostCredentials credentials = _credentials;
            _credentials = null;
            if (credentials != null) credentials.CredentialChanged -= OnCredentialChanged;
        }
    }
}
