using System.Security.Cryptography;
using System.Text.Json;
using AgentBroker.Core;

namespace DesktopAICompanion.AgentBroker;

public sealed partial class AgentBrokerModule
{
    private static void RunProfileChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        string directory = Path.Combine(Path.GetTempPath(), "agentbroker-profile-" + Guid.NewGuid().ToString("N"));
        string envelope = Path.Combine(directory, AgentProfile.FileName);
        string draft = Path.Combine(directory, DraftName);
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(directory));
        string? opened = null;
        var module = new AgentBrokerModule(new StatusControl(), new TestSupervisor()) { profileDraftEditor = path => opened = path };
        try
        {
            module.Init(host);
            var pane = host.OptionsPanes.Single();
            var initial = pane.Load();
            int generation = module.generation;
            var publishAction = pane.Actions.Single(a => a.Label == PublishProfileLabel);
            var editAction = pane.Actions.Single(a => a.Label == EditDraftLabel);
            string Publish(IReadOnlyDictionary<string, string> form) =>
                publishAction.InvokeWithPendingAsync(form).GetAwaiter().GetResult();
            AgentProfileView Read() => AgentProfile.Load(directory);
            static Dictionary<string, string> Form(params string[] ids) =>
                AgentProfile.Preferences.ToDictionary(p => SwitchKey(p.Id), p => ids.Contains(p.Id) ? "true" : "false");

            bool fresh = Read() is { Status: "off", Markdown: "", Sha256: null, Switches.Length: 0 } &&
                AgentProfile.Preferences.All(p => initial[SwitchKey(p.Id)] == "false") && !File.Exists(envelope) && !File.Exists(draft);
            editAction.InvokeAsync().GetAwaiter().GetResult();
            bool editorOpened = opened == Path.GetFullPath(draft) && File.ReadAllText(draft) == "";
            const string marker = "fixture-only instructions\r\nwith trailing spaces  \n";
            File.WriteAllText(draft, marker, AgentProfile.Utf8);
            editAction.InvokeAsync().GetAwaiter().GetResult();
            bool privateDraft = File.ReadAllText(draft) == marker && Read().Status == "off" && !File.Exists(envelope);
            bool enabled = pane.Save(Form("workingStyle")) && Read().Status == "active" && File.Exists(envelope) &&
                !File.ReadAllText(envelope).Contains("fixture-only", StringComparison.Ordinal);
            bool disabled = pane.Save(Form()) && File.Exists(envelope) && Read() is { Status: "off", Sha256: null, Markdown: "" } &&
                File.ReadAllText(draft) == marker && module.generation == generation;
            check(fresh && editorOpened && privateDraft && enabled && disabled,
                "PROFILE_OFF_BY_DEFAULT: fresh controls are off, editing alone is private, and Apply activates and disables without restarting");

            string[] expectedSwitches = ["approvedScope", "twoWayReview", "workingStyle", "approvals", "housekeeping",
                "decisionLog", "readback", "heartbeat", "extraInstructions"];
            bool labelled = AgentProfile.Preferences.Select(p => p.Id).SequenceEqual(expectedSwitches);
            foreach (var preference in AgentProfile.Preferences)
            {
                var form = Form(preference.Id);
                form[MinutesKey] = "7"; form[DaysKey] = "11";
                Publish(form);
                var view = Read();
                string text = preference.Id switch
                {
                    "heartbeat" => preference.Text.Replace("{minutes}", "7").Replace("{days}", "11"),
                    "extraInstructions" => "## Extra instructions from the user\n\n" + marker,
                    _ => preference.Text
                };
                labelled &= view.Status == "active" && view.Markdown == AgentProfile.Frame + "\n\n" + text &&
                    view.Switches.SequenceEqual([preference.Id]) && view.HeartbeatMinutes == (preference.Id == "heartbeat" ? 7 : null) &&
                    view.HeartbeatExpiryDays == (preference.Id == "heartbeat" ? 11 : null) && view.ExtraInstructions == (preference.Id == "extraInstructions");
            }
            var combined = Form("readback", "approvedScope");
            Publish(combined);
            var first = Read();
            combined[MinutesKey] = "60"; combined[DaysKey] = "30";
            Publish(combined);
            byte[] expected = JsonSerializer.SerializeToUtf8Bytes(new object?[] { 1, new[] { "approvedScope", "readback" }, null, null, first.Markdown });
            labelled &= first.Switches.SequenceEqual(["approvedScope", "readback"]) && first.Sha256 == Convert.ToHexString(SHA256.HashData(expected)) &&
                Read().Sha256 == first.Sha256;
            var extra = Form("extraInstructions");
            foreach (string content in new[] { new string('a', 8192), new string('<', 8192), string.Concat(Enumerable.Repeat("🙂", 2048)), "" })
            {
                File.WriteAllText(draft, content, AgentProfile.Utf8);
                string reply = Publish(extra);
                labelled &= reply.StartsWith("Published profile ", StringComparison.Ordinal) &&
                    Read().Markdown.EndsWith("## Extra instructions from the user\n\n" + content, StringComparison.Ordinal);
            }
            string? validDigest = Read().Sha256;
            foreach (byte[] invalid in new[] { new byte[8193], new byte[] { 0xff }, new byte[] { 0xef, 0xbb, 0xbf, 65 } })
            {
                File.WriteAllBytes(draft, invalid);
                labelled &= !Publish(extra).StartsWith("Published profile ", StringComparison.Ordinal) && Read().Sha256 == validDigest;
            }
            check(labelled, "PROFILE_LABELLED: single-switch wording, effective hash, order and enabled text agree through the bounded UTF-8 publication");

            File.WriteAllText(draft, marker, AgentProfile.Utf8);
            Publish(extra);
            DateTime sameTime = File.GetLastWriteTimeUtc(envelope);
            var active = Read();
            bool failurePreserves;
            using (new FileStream(envelope, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var mixed = Form();
                mixed["name"] = "Synthetic profile test";
                failurePreserves = !pane.Save(mixed) && module.settings.Name == mixed["name"] && Read().Sha256 == active.Sha256 &&
                    pane.Load()["publishedProfile"].Contains(active.Sha256![..12], StringComparison.Ordinal) &&
                    pane.Load()["publishedProfile"].Contains("Broker settings were saved.", StringComparison.Ordinal);
            }
            const string later = "owner-edited draft!";
            File.WriteAllText(draft, later, AgentProfile.Utf8);
            bool externalEdit = Read().Sha256 == active.Sha256;
            Publish(extra);
            File.SetLastWriteTimeUtc(envelope, sameTime);
            externalEdit &= Read().Markdown.EndsWith(later, StringComparison.Ordinal) && Read().Sha256 != active.Sha256;
            Parallel.Invoke(
                () => PublishProfile(directory, new Dictionary<string, string> { [SwitchKey("readback")] = "true" }, false),
                () => PublishProfile(directory, new Dictionary<string, string> { [SwitchKey("housekeeping")] = "true" }, false));
            bool concurrent = Read().Switches.SequenceEqual(["housekeeping", "readback", "extraInstructions"]);
            var secondMixed = Form("readback");
            secondMixed["name"] = "Synthetic failed save";
            host.SettingsFor(Id).FailSaves = true;
            bool partial = !pane.Save(secondMixed) && module.settings.Name != secondMixed["name"] &&
                Read().Switches.SequenceEqual(["readback"]) && pane.Load()["publishedProfile"].Contains("Broker settings could not be saved.", StringComparison.Ordinal);
            host.SettingsFor(Id).FailSaves = false;
            bool invalidStates = true;
            string unsupported = JsonSerializer.Serialize(AppliedAgentProfile.Default with { Schema = 2 }, AgentProfile.Json);
            foreach (string invalid in new[] { "broken", unsupported, new string(' ', AgentProfile.MaximumEnvelopeBytes + 1) })
            {
                File.WriteAllText(envelope, invalid, AgentProfile.Utf8);
                File.SetLastWriteTimeUtc(envelope, sameTime);
                invalidStates &= Read() is { Status: "unavailable", Sha256: null, Reason: "profile_unreadable", Markdown: "" };
            }
            check(failurePreserves && partial && externalEdit && concurrent && invalidStates,
                "PROFILE_UNAVAILABLE_IS_NOT_OFF: invalid publication is unavailable, failed disable retains the old digest, and atomic publishes read current bytes");
        }
        finally
        {
            module.Shutdown();
            Pump(() => module.pending.IsCompleted, dispatcher);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
