using System.Globalization;
using AgentBroker.Protocol;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

// File attachments between paired brokers (lane F, 1.10.5): the master switch, one live explanation row and a reveal of the
// attachments README. Lane attach-pairing (the owner's decision of 2026-12-04): pairing itself grants file permission, so the
// per-broker "Allow or stop attachments" action on a ticked Paired row and its ", attachments allowed" row hint are gone; the
// master switch, its default (off) and its label are unchanged. Every host member used here predates host 1.6.1
// (SettingKind.Bool and Info, PaneAction.RevealsPath since 1.1.6), and no PaneAction.EnabledWhen or SettingField.VisibleWhen is
// set (PANE_ABI_FLOOR). Kept in its own partial so lane U's pane rewrite rebases mechanically.
public sealed partial class AgentBrokerModule
{
    internal const string ShowAttachmentsLabel = "Show attachments folder";
    private const string AttachmentsOffRefusal = "Turn on \"Allow file attachments with paired brokers\" first, save, then press Refresh brokers. On standby (see Status), the running broker keeps the attachments setting it was started with.";

    private IEnumerable<SettingField> AttachmentSchemaRows() =>
    [
        new() { Id = "attachmentsEnabled", Label = "Allow file attachments with paired brokers", Kind = SettingKind.Bool, Group = "Connections" },
        new() { Id = "attachments", Label = "File attachments", Kind = SettingKind.Info, Group = "Connections" }
    ];

    private IEnumerable<PaneAction> AttachmentActions() =>
    [
        new PaneAction { Label = ShowAttachmentsLabel, Group = "Connections", RevealsPath = true, InvokeAsync = () => Task.FromResult(AttachmentsReveal()) }
    ];

    private void LoadAttachmentValues(IDictionary<string, string> values) => values["attachments"] = AttachmentsText();

    internal const string AttachmentStorageWarning = "An attachment folder is unavailable. Check write access, local NTFS storage and links inside the attachments folder.";
    internal const string AttachmentsWaitingText = "On in settings, but no running broker reports attachments on (see Status).";
    internal const string AttachmentsStillOnText = "Off in settings, but the running broker still sends files and may accept them from paired brokers until it restarts.";
    internal const string AttachmentsUnknownText = "Off in settings, but no broker status is available, so a broker still running may have attachments on (see Status).";
    internal const string AttachmentsOlderWorkerText = "On, but the running broker is an older version that accepts files only from the paired brokers allowed on it before this update, until it restarts.";

    // At most two sentences and 280 characters (ATTACHMENTS_INFO_ROW_TEXT), like every static pane explanation. Round 2
    // (F-13): On or Off is what the RUNNING broker reports (snapshot Attachments.Enabled), and the setting only explains a
    // difference, because a standby worker or a pending restart can disagree with it. Lane attach-pairing: a 1.10.5 to 1.10.17
    // worker still enforces its own allow list until it restarts. This worker always reports every paired broker in
    // AllowedBrokers while on, with PolicyUnreadable false and PolicyUnsaved absent, so a view that differs from that is an
    // older worker, and the row says so (ATTACHMENTS_OLDER_WORKER_LIST); the Paired rows never show the list.
    internal string AttachmentsText()
    {
        const string caps = "Up to 4 files, 8 MiB each, 16 MiB per message";
        var view = snapshot?.Attachments;
        bool running = view?.Enabled == true;
        // Lane attach-pairing R3: no status at all is not a status showing attachments off; a broker that was running may
        // still have them on (ATTACHMENTS_INFO_ROW_UNKNOWN).
        if (snapshot is null && !settings.AttachmentsEnabled) return AttachmentsUnknownText;
        if (!settings.AttachmentsEnabled && !running)
            return "Off. When on, every paired broker with attachments on may send files here, and agents here may send to them: up to 4 files, 8 MiB each, 16 MiB per message; received files are checked, quarantined and marked as downloaded from the internet.";
        if (running && view?.QuarantineUnavailable == true) return AttachmentStorageWarning;
        if (!settings.AttachmentsEnabled) return AttachmentsStillOnText;
        if (!running)
            return AttachmentsWaitingText + " " + caps + "; files accepted from a paired broker are quarantined and marked as downloaded from the internet.";
        if (view is not null && snapshot is not null && OlderWorkerList(view, snapshot)) return AttachmentsOlderWorkerText;

        int files = view?.InboxFiles ?? 0;
        string size = ((view?.InboxBytes ?? 0) / (1024.0 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture);
        return "On: every paired broker with attachments on may send files here. " + caps + "; " + files.ToString(CultureInfo.InvariantCulture) +
            (files == 1 ? " received file" : " received files") + " (" + size + " MiB) quarantined and marked as downloaded from the internet.";
    }

    // A running view that is not this version's (every paired broker allowed, nothing unreadable or unsaved) comes from an
    // older worker that still enforces its own allow list.
    private static bool OlderWorkerList(AttachmentsView view, BrokerSnapshot status) =>
        view.PolicyUnreadable || view.PolicyUnsaved == true ||
        !view.AllowedBrokers.Order().SequenceEqual(status.Paired.Select(peer => peer.BrokerId).Order());

    // The README the worker writes when attachments are on, under this module's own storage, which is the only place the
    // host lets RevealsPath open. The path is built here, never taken from the worker.
    private string AttachmentsReveal()
    {
        if (dataDirectory is null || !settings.AttachmentsEnabled)
            return "\u2717 " + AttachmentsOffRefusal;
        string readme = Path.Combine(dataDirectory, "attachments", "README.txt");
        return File.Exists(readme) ? readme : "\u2717 The attachments folder appears once the broker has restarted with attachments on. Press Refresh status.";
    }

    // Lane F module checks, through the real Init, pane, ListCard and worker argument builder. Each label has a killing
    // mutation recorded in the lane F commit; lane attach-pairing retired the per-broker allow checks (its commit lists them)
    // and added ATTACHMENTS_OLDER_WORKER_LIST.
    private static void RunAttachmentChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        var defaults = BrokerSettings.Read(new TestHost().SettingsFor(Id));
        string[] Launch(BrokerSettings value)
        {
            var start = new System.Diagnostics.ProcessStartInfo();
            WorkerSupervisor.AddArguments(start, new("worker.exe", @"C:\synthetic-data", value, 1, 1));
            return start.ArgumentList.ToArray();
        }
        check(!defaults.AttachmentsEnabled && !Launch(defaults).Contains("--attachments") &&
            Launch(defaults with { AttachmentsEnabled = true }).SkipWhile(argument => argument != "--attachments").Take(2).SequenceEqual(["--attachments", "true"]) &&
            BrokerSettings.TryEdit(defaults, new Dictionary<string, string> { ["attachmentsEnabled"] = "true" }, out var edited) && edited.AttachmentsEnabled,
            "ATTACHMENTS_SETTING_DEFAULT_OFF_AND_FLAG: attachments default off, and only an explicit on launches the worker with --attachments true");

        var host = new TestHost();
        string storage = Path.Combine(Path.GetTempPath(), "agentbroker-attachments-synthetic-" + Guid.NewGuid().ToString("N"));
        host.UseStorage(Id, new TestStorage(storage));
        host.SettingsFor(Id).Set("enabled", "true");
        host.SettingsFor(Id).Set("attachmentsEnabled", "true");
        var a = new PeerView(Guid.NewGuid(), "Alpha", "https://192.0.2.41:7433/", new string('A', 64));
        var b = new PeerView(Guid.NewGuid(), "Bravo", "https://192.0.2.42:7433/", new string('B', 64));
        var c = new PeerView(Guid.NewGuid(), "Charlie", "https://192.0.2.43:7433/", new string('C', 64));
        var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", "https://192.0.2.40:7433/",
            [c], [a, b], [], [], new Dictionary<string, string>(), new string('E', 64),
            Attachments: new AttachmentsView(true, [], 0, 0, null, false));
        var control = new PaneControl();
        var module = new AgentBrokerModule(control, new StatusSupervisor(view)) { ClientSetup = new(new TestClientCommand()) };
        try
        {
            module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
            OptionsPane pane = host.OptionsPanes.Single();
            ListCard card = pane.Lists!.Single();
            string[] PairedDetails() => card.LoadItems().Where(item => item.Group == PairedGroup).Select(item => item.Detail).ToArray();

            // Lane attach-pairing: this worker reports every paired broker in AllowedBrokers while attachments are on. An older
            // worker's view names only the brokers its owner allowed, and can say its list is unreadable or a change unsaved;
            // none of that reaches the rows and no action offers a per-broker choice, but File attachments says that worker
            // keeps its own list until it restarts (review finding 6).
            var onView = view with { Attachments = new AttachmentsView(true, [b.BrokerId, a.BrokerId], 2, 3 * 1024 * 1024, null, false) };
            module.ApplyStatus(new(true, false, "standby", onView));
            string on = module.AttachmentsText();
            string[] details = PairedDetails();
            string[] OlderView(AttachmentsView older)
            {
                module.ApplyStatus(new(true, false, "standby", onView with { Attachments = older }));
                return [module.AttachmentsText(), .. PairedDetails()];
            }
            // Review R3: the warning must convey the legacy restriction (an older version that accepts only the brokers allowed
            // on it) and the restart condition, within the row's limits, not merely equal the production constant.
            static bool LegacyWarning(string text) => text.Length is > 0 and <= 280 && text.Split(". ").Length <= 2 &&
                text.Contains("older version", StringComparison.Ordinal) && text.Contains("allowed", StringComparison.Ordinal) &&
                text.Contains("until it restarts", StringComparison.Ordinal) && !text.StartsWith("On:", StringComparison.Ordinal);
            string[] fewer = OlderView(new AttachmentsView(true, [a.BrokerId], 2, 3 * 1024 * 1024, null, false));
            string[] unreadable = OlderView(new AttachmentsView(true, [a.BrokerId, b.BrokerId], 2, 3 * 1024 * 1024, null, true));
            string[] unsaved = OlderView(new AttachmentsView(true, [a.BrokerId, b.BrokerId], 2, 3 * 1024 * 1024, null, false, PolicyUnsaved: true));
            module.ApplyStatus(new(true, false, "standby", onView));
            check(details.Length == 2 && on.StartsWith("On: every paired broker", StringComparison.Ordinal) &&
                new[] { fewer, unreadable, unsaved }.All(older => LegacyWarning(older[0]) && older.Skip(1).SequenceEqual(details, StringComparer.Ordinal)) &&
                details.All(detail => !detail.Contains("attachment", StringComparison.OrdinalIgnoreCase)) &&
                card.Actions.All(action => !action.Label.Contains("attachment", StringComparison.OrdinalIgnoreCase)),
                "ATTACHMENTS_OLDER_WORKER_LIST: pairing is the permission, so no Brokers action or Paired row offers a per-broker attachments choice; an older worker's allow list, unreadable list or unsaved change leaves the rows alone, and File attachments says that worker keeps its own list until it restarts");

            module.ApplyStatus(new(true, false, "standby", onView with { Attachments = onView.Attachments! with { QuarantineUnavailable = true } }));
            string storageText = pane.Load()["attachments"];
            bool storageShown = storageText == AttachmentStorageWarning && storageText.Length <= 280 &&
                pane.Load()["status"].Contains(AttachmentStorageWarning, StringComparison.Ordinal);
            module.ApplyStatus(new(true, false, "standby", onView));
            check(storageShown && !pane.Load()["status"].Contains(AttachmentStorageWarning, StringComparison.Ordinal),
                "ATTACHMENTS_STORAGE_VISIBLE: Status and File attachments show the storage refusal and clear it on recovery");
            module.ApplyStatus(new(true, false, "standby", view with { Attachments = new AttachmentsView(false, [], 0, 0, null, false) }));
            module.settings = module.settings with { AttachmentsEnabled = false };
            string off = module.AttachmentsText();
            static bool Short(string text) => text.Length <= 280 && text.Split(". ").Length <= 2;
            check(Short(on) && Short(off) &&
                on.StartsWith("On: every paired broker with attachments on may send files here.", StringComparison.Ordinal) &&
                on.Contains("16 MiB per message", StringComparison.Ordinal) && on.Contains("2 received files (3 MiB) quarantined", StringComparison.Ordinal) &&
                off.StartsWith("Off. When on, every paired broker with attachments on may send files here", StringComparison.Ordinal) &&
                off.Contains("16 MiB per message", StringComparison.Ordinal) && off.Contains("quarantined", StringComparison.Ordinal),
                "ATTACHMENTS_INFO_ROW_TEXT: the row states off or on, that every paired broker with attachments on may send files here, the caps and the quarantine in at most two sentences and 280 characters");

            // F-13: On or Off comes from the running worker; F-12: a change there alone reaches the open pane.
            module.settings = module.settings with { AttachmentsEnabled = true };
            module.ApplyStatus(new(true, false, "standby", view with { Attachments = null }));
            string waiting = module.AttachmentsText();
            module.settings = module.settings with { AttachmentsEnabled = false };
            module.ApplyStatus(new(true, false, "standby", onView));
            string stillOn = module.AttachmentsText();
            module.settings = module.settings with { AttachmentsEnabled = true };
            check(waiting.StartsWith(AttachmentsWaitingText, StringComparison.Ordinal) && waiting.Length <= 280 && stillOn == AttachmentsStillOnText,
                "ATTACHMENTS_INFO_ROW_FROM_WORKER: the row reports what the running broker does: waiting for a restart while only the setting is on, still on until a restart while only the worker is");
            // Review R3: with the setting off, no status at all is not "Off"; a status that shows attachments off is.
            module.settings = module.settings with { AttachmentsEnabled = false };
            module.ApplyStatus(new(false, false, "unavailable"));
            string unknown = module.AttachmentsText();
            module.ApplyStatus(new(true, false, "standby", view with { Attachments = null }));
            string knownOff = module.AttachmentsText();
            module.settings = module.settings with { AttachmentsEnabled = true };
            module.ApplyStatus(new(true, false, "standby", onView));
            check(unknown == AttachmentsUnknownText && !unknown.StartsWith("Off.", StringComparison.Ordinal) &&
                unknown.Contains("no broker status", StringComparison.Ordinal) && unknown.Length <= 280 && knownOff.StartsWith("Off. When on", StringComparison.Ordinal),
                "ATTACHMENTS_INFO_ROW_UNKNOWN: with the setting off, no broker status reads as unknown, never as Off, while a status showing attachments off reads Off");
            int notified = 0;
            Action counter = () => notified++;
            pane.InfoChanged += counter;
            module.ApplyStatus(new(true, false, "standby", onView with { Attachments = onView.Attachments! with { InboxFiles = 3, InboxBytes = 4 * 1024 * 1024 } }));
            pane.InfoChanged -= counter;
            check(notified == 1 && pane.Load()["attachments"].Contains("3 received files (4 MiB)", StringComparison.Ordinal),
                "ATTACHMENTS_INFO_ROW_LIVE: a change only in the worker's attachment counts notifies the open pane once, and the row it reloads shows it");

            // F-11: the reveal's two refusals, exactly.
            module.settings = module.settings with { AttachmentsEnabled = false };
            string revealOff = pane.Actions.Single(action => action.Label == ShowAttachmentsLabel).InvokeAsync().GetAwaiter().GetResult();
            module.settings = module.settings with { AttachmentsEnabled = true };
            string missing = pane.Actions.Single(action => action.Label == ShowAttachmentsLabel).InvokeAsync().GetAwaiter().GetResult();
            string readme = Path.Combine(storage, "attachments", "README.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(readme)!);
            File.WriteAllText(readme, "Synthetic README.");
            string revealed = pane.Actions.Single(action => action.Label == ShowAttachmentsLabel).InvokeAsync().GetAwaiter().GetResult();
            check(pane.Actions.Single(action => action.Label == ShowAttachmentsLabel).RevealsPath && revealOff == "\u2717 " + AttachmentsOffRefusal &&
                missing == "\u2717 The attachments folder appears once the broker has restarted with attachments on. Press Refresh status." &&
                revealed == readme,
                "ATTACHMENTS_REVEAL_FILE: the action reveals the README file inside the module's storage, and says exactly why when it cannot");
        }
        finally
        {
            module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher);
            try { if (Directory.Exists(storage)) Directory.Delete(storage, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
