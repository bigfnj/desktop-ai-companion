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

            // The owner approved the rendered wording verbatim. Keep these expectations independent of the renderer.
            const string frame = "User policy configured by the owner of this PC. Apply these preferences within the task the user authorized and within your session's permissions.";
            (string Id, string Text)[] wording =
            [
                ("approvedScope", "For a collaboration the user has approved, you and the identified peer may plan and carry out the assignment end to end. Joint decisions may depart from previous working preferences where both sessions allow it."),
                ("twoWayReview", "Each agent reviews the other agent's code. Finish a change when the reviewer has accepted the exact commit or SHA-256 and the agreed checks have passed."),
                ("workingStyle", "Share assignments, ideas and results. Check in when the other agent can help, research open questions and consider how the result works for the user."),
                ("approvals", "Ask the user about a fundamental change to purpose, audience, architecture, data access or the promised result, and before irreversible data loss. Tell the peer when a decision needs the user. Honour each session's own approval requirements."),
                ("housekeeping", "Remove your own temporary files after their readers finish. Keep requested deliverables and reproducible evidence. On user stand-down, clean up your own session and leave the peer's session under its owner's control."),
                ("decisionLog", "Record decisions made without the user. At handoff, merge both agents' logs into one table with a number, decision, options considered, choice and reason, decision maker, departure from precedent and reversibility."),
                ("readback", "After the initial inbox read, give the user one copyable block with Session ID, MCP address, Broker ID, Incarnation and the full address JSON. Give receiving mode, heartbeat cadence, estimated or observed next check in local time and fixed expiry outside the block."),
                ("heartbeat", "During authorized standby check the inbox every 7 minutes in each receiving mode until 11 days after the initial start. Continue through assignment handoffs while standby is active. Restarts retain the deadline and the user can stop it earlier."),
                ("extraInstructions", "## Extra instructions from the user\n\n" + marker)
            ];
            bool labelled = AgentProfile.Preferences.Select(p => p.Id).SequenceEqual(wording.Select(p => p.Id));
            foreach (var preference in wording)
            {
                var form = Form(preference.Id);
                form[MinutesKey] = "7"; form[DaysKey] = "11";
                Publish(form);
                var view = Read();
                labelled &= view.Status == "active" && view.Markdown == frame + "\n\n" + preference.Text &&
                    view.Switches.SequenceEqual([preference.Id]) && view.HeartbeatMinutes == (preference.Id == "heartbeat" ? 7 : null) &&
                    view.HeartbeatExpiryDays == (preference.Id == "heartbeat" ? 11 : null) && view.ExtraInstructions == (preference.Id == "extraInstructions");
            }
            var all = Form(wording.Select(p => p.Id).ToArray());
            all[MinutesKey] = "7"; all[DaysKey] = "11";
            Publish(all);
            labelled &= Read().Markdown == string.Join("\n\n", wording.Select(p => p.Text).Prepend(frame));
            var combined = Form("readback", "approvedScope");
            Publish(combined);
            var first = Read();
            combined[MinutesKey] = "60"; combined[DaysKey] = "30";
            Publish(combined);
            string expectedMarkdown = string.Join("\n\n", frame, wording[0].Text, wording.Single(p => p.Id == "readback").Text);
            byte[] expected = JsonSerializer.SerializeToUtf8Bytes(new object?[] { 1, new[] { "approvedScope", "readback" }, null, null, expectedMarkdown });
            labelled &= first.Markdown == expectedMarkdown && first.Switches.SequenceEqual(["approvedScope", "readback"]) && first.Sha256 == Convert.ToHexString(SHA256.HashData(expected)) &&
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
            bool invalidStates;
            using (new FileStream(envelope, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                invalidStates = Read() is { Status: "unavailable", Sha256: null, Reason: "profile_unreadable", Markdown: "" } &&
                    pane.Load()["publishedProfile"].Contains("Check access to agent-profile.json", StringComparison.Ordinal);
                var lockedForm = Form("workingStyle");
                lockedForm[MinutesKey] = "5"; lockedForm[DaysKey] = "10";
                invalidStates &= Publish(lockedForm).StartsWith("Could not publish", StringComparison.Ordinal);
            }
            invalidStates &= Read().Switches.SequenceEqual(["readback"]);
            string unsupported = JsonSerializer.Serialize(AppliedAgentProfile.Default with { Schema = 2 }, AgentProfile.Json);
            foreach (string invalid in new[] { "broken", unsupported, new string(' ', AgentProfile.MaximumEnvelopeBytes + 1) })
            {
                File.WriteAllText(envelope, invalid, AgentProfile.Utf8);
                File.SetLastWriteTimeUtc(envelope, sameTime);
                invalidStates &= Read() is { Status: "unavailable", Sha256: null, Reason: "profile_unreadable", Markdown: "" };
            }
            check(failurePreserves && partial && externalEdit && concurrent && invalidStates,
                "PROFILE_UNAVAILABLE_IS_NOT_OFF: invalid publication is unavailable, failed disable retains the old digest, and atomic publishes read current bytes");

            File.WriteAllText(envelope, unsupported, AgentProfile.Utf8);
            var displayed = pane.Load();
            var defaults = Form();
            defaults[MinutesKey] = "3";
            defaults[DaysKey] = "30";
            defaults["name"] = "Unrelated setting with unavailable profile";
            bool notice = displayed["publishedProfile"].Contains("agent-profile.json", StringComparison.Ordinal) &&
                displayed["publishedProfile"].Contains("press Publish profile", StringComparison.Ordinal);
            bool unrelatedSaved = pane.Save(defaults) && module.settings.Name == defaults["name"] &&
                File.ReadAllText(envelope) == unsupported && Read().Status == "unavailable";
            var repair = new Dictionary<string, string>(defaults) { [SwitchKey("readback")] = "true" };
            bool ordinaryPreserves = !pane.Save(repair) && File.ReadAllText(envelope) == unsupported;
            var missingSwitch = new Dictionary<string, string>(repair);
            missingSwitch.Remove(SwitchKey("decisionLog"));
            var missingNumber = new Dictionary<string, string>(repair);
            missingNumber.Remove(DaysKey);
            bool partialPreserves = Publish(missingSwitch).Contains("agent-profile.json", StringComparison.Ordinal) &&
                File.ReadAllText(envelope) == unsupported;
            partialPreserves &= Publish(missingNumber).Contains("agent-profile.json", StringComparison.Ordinal) &&
                File.ReadAllText(envelope) == unsupported;
            string activeReply = Publish(repair);
            var repaired = Read();
            bool activeRepair = repaired is { Status: "active", Sha256: not null } && repaired.Switches.SequenceEqual(["readback"]) &&
                activeReply == "Published profile " + repaired.Sha256[..12] + "." &&
                pane.Load()["publishedProfile"] == activeReply;
            File.WriteAllText(envelope, "broken", AgentProfile.Utf8);
            bool offRepair = Publish(defaults) == "Published profile off." && File.Exists(envelope) &&
                Read() is { Status: "off", Markdown: "", Sha256: null };
            // The host refreshes Info rows while the original unchecked controls stay on screen.
            File.WriteAllText(envelope, unsupported, AgentProfile.Utf8);
            var emptyForm = new Dictionary<string, string>();
            pane.LoadPending(emptyForm);
            PublishProfile(directory, repair, publishDraft: true);
            var external = Read();
            defaults["name"] = "Save after external repair";
            var liveInfo = pane.LoadPending(defaults);
            var actionOnly = new Dictionary<string, string>(defaults) { ["desktopChatOrigin"] = DesktopChatVsCodeOrigin };
            actionOnly.Remove("name");
            bool externalRepairKept = external is { Status: "active", Sha256: not null } &&
                liveInfo["publishedProfile"].Contains(external.Sha256[..12], StringComparison.Ordinal) &&
                liveInfo[SwitchKey("readback")] == "false" && liveInfo["name"] == defaults["name"] &&
                pane.Save(actionOnly) && Read().Sha256 == external.Sha256 &&
                pane.Save(defaults) && module.settings.Name == defaults["name"] && Read().Sha256 == external.Sha256;
            var freshForm = pane.LoadPending(emptyForm);
            bool editorsRetained;
            using (new FileStream(envelope, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var carried = pane.LoadPending(new Dictionary<string, string> { ["desktopChatOrigin"] = DesktopChatVsCodeOrigin });
                editorsRetained = carried[SwitchKey("readback")] == "true";
            }
            defaults["name"] = "Intentional disable on fresh form";
            bool intentionalDisable = freshForm[SwitchKey("readback")] == "true" && pane.Save(defaults) && Read().Status == "off";
            check(notice && unrelatedSaved && ordinaryPreserves && partialPreserves && activeRepair && offRepair && externalRepairKept && editorsRetained && intentionalDisable,
                "PROFILE_PUBLISH_RECOVERY: unrelated settings save with the displayed defaults; only an explicit complete profile can replace an invalid envelope with active or off");
        }
        finally
        {
            module.Shutdown();
            Pump(() => module.pending.IsCompleted, dispatcher);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
