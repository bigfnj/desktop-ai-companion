using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBroker.Core;
using DesktopAICompanion.ModuleKit;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

public sealed partial class AgentBrokerModule
{
    private const string ProfileGroup = "Agent profile", PublishProfileLabel = "Publish profile", EditDraftLabel = "Edit extra instructions";
    private const string MinutesKey = "profileHeartbeatMinutes", DaysKey = "profileHeartbeatExpiryDays";
    private const string DraftName = "agent-profile/extra-instructions.md";
    private string profileSaveNotice = "";
    private Action<string> profileDraftEditor = OpenProfileEditor;
    private static string SwitchKey(string id) => "profile" + char.ToUpperInvariant(id[0]) + id[1..];

    private static IEnumerable<SettingField> ProfileFields()
    {
        yield return new() { Id = "profileAudience", Label = "Who can read this profile", Kind = SettingKind.Info, Group = ProfileGroup };
        foreach (var preference in AgentProfile.Preferences)
            yield return new() { Id = SwitchKey(preference.Id), Label = preference.Label, Kind = SettingKind.Bool, Group = ProfileGroup };
        yield return new() { Id = MinutesKey, Label = "Heartbeat interval (minutes)", Kind = SettingKind.Int, Min = 1, Max = 60,
            Group = ProfileGroup, EnabledWhen = "profileHeartbeat=true" };
        yield return new() { Id = DaysKey, Label = "Heartbeat expiry (days)", Kind = SettingKind.Int, Min = 1, Max = 30,
            Group = ProfileGroup, EnabledWhen = "profileHeartbeat=true" };
        yield return new() { Id = "publishedProfile", Label = "Published profile", Kind = SettingKind.Info, Group = ProfileGroup };
    }

    private PaneAction[] ProfileActions() =>
    [
        new() { Label = EditDraftLabel, Group = ProfileGroup, InvokeAsync = EditProfileDraftAsync },
        new() { Label = PublishProfileLabel, Group = ProfileGroup, InvokeWithPendingAsync = values =>
        {
            ApplyProfile(values, publishDraft: true, out string result);
            return Task.FromResult(result);
        } }
    ];

    private void LoadProfileFields(Dictionary<string, string> values)
    {
        var applied = AppliedAgentProfile.Default;
        string summary;
        try
        {
            if (dataDirectory is null) throw new IOException();
            applied = AgentProfile.ReadApplied(dataDirectory);
            summary = PublishedSummary(AgentProfile.Render(applied));
        }
        catch (Exception e) when (AgentProfile.IsProfileError(e)) { summary = "Published profile unavailable."; }
        foreach (var preference in AgentProfile.Preferences)
            values[SwitchKey(preference.Id)] = applied.Switches.Contains(preference.Id, StringComparer.Ordinal) ? "true" : "false";
        values[MinutesKey] = applied.HeartbeatMinutes.ToString(CultureInfo.InvariantCulture);
        values[DaysKey] = applied.HeartbeatExpiryDays.ToString(CultureInfo.InvariantCulture);
        values["profileAudience"] = "Local clients admitted by this PC's MCP setting can read enabled preferences, including extra instructions. Save the draft in your editor, then press Publish profile to publish its text.";
        values["publishedProfile"] = profileSaveNotice.Length == 0 ? summary : profileSaveNotice + " " + summary;
    }

    private static string PublishedSummary(AgentProfileView view) =>
        view.Status == "active" ? "Published profile " + view.Sha256![..12] + "." : "Published profile off.";

    private Task<string> EditProfileDraftAsync()
    {
        if (shutDown || dataDirectory is null) return Task.FromResult("Module storage is unavailable.");
        try
        {
            string target = AgentProfile.CheckedPath(dataDirectory, DraftName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            target = AgentProfile.CheckedPath(dataDirectory, DraftName);
            using (new FileStream(target, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) { }
            profileDraftEditor(target);
            return Task.FromResult("Opened the local draft. Save your edits, then press Publish profile.");
        }
        catch (Exception e) when (AgentProfile.IsProfileError(e) || e is System.ComponentModel.Win32Exception)
        { return Task.FromResult("The extra-instructions draft could not be opened."); }
    }

    private static void OpenProfileEditor(string target)
    {
        using var editor = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe"),
            UseShellExecute = false, ArgumentList = { target }
        });
    }

    // Apply receives every field on the screen. Only a changed profile form or its explicit Publish button
    // may publish the external draft. A tray call that changes another setting doesn't carry profile fields.
    private bool ApplyProfile(IReadOnlyDictionary<string, string> values, bool publishDraft, out string result)
    {
        result = "";
        if (!publishDraft && !values.ContainsKey(MinutesKey) && !values.ContainsKey(DaysKey) &&
            !AgentProfile.Preferences.Any(p => values.ContainsKey(SwitchKey(p.Id)))) return true;
        bool previousNotice = profileSaveNotice.Length != 0;
        try
        {
            if (shutDown || dataDirectory is null) throw new IOException("Module storage is unavailable.");
            var applied = PublishProfile(dataDirectory, values, publishDraft);
            result = PublishedSummary(AgentProfile.Render(applied));
            profileSaveNotice = "";
        }
        catch (Exception e) when (AgentProfile.IsProfileError(e) || e is WaitHandleCannotBeOpenedException)
        {
            profileSaveNotice = e is ProfileInputException ? e.Message : "Could not publish the profile. Check module storage and save the draft as UTF-8 without a BOM, up to 8,192 bytes.";
            result = profileSaveNotice;
            optionsPane?.NotifyInfoChanged();
            return false;
        }
        if (publishDraft || previousNotice) optionsPane?.NotifyInfoChanged();
        return true;
    }

    // A named mutex serializes this data directory's publishers across processes. An abandoned owner
    // held either the previous complete envelope or the replacement, since the actual write is atomic.
    private static AppliedAgentProfile PublishProfile(string directory, IReadOnlyDictionary<string, string> values, bool publishDraft)
    {
        string target = AgentProfile.CheckedPath(directory, AgentProfile.FileName);
        string lockId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Global\DesktopAICompanion.AgentBroker.Profile." + lockId);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(3))) throw new ProfileInputException("Another profile publication is in progress. Try again."); }
        catch (AbandonedMutexException) { /* This process now owns the mutex. */ }
        try
        {
            var previous = AgentProfile.ReadApplied(directory);
            var enabled = new List<string>();
            foreach (var preference in AgentProfile.Preferences)
            {
                bool selected = previous.Switches.Contains(preference.Id, StringComparer.Ordinal);
                if (values.TryGetValue(SwitchKey(preference.Id), out string? raw) && !bool.TryParse(raw, out selected))
                    throw new ProfileInputException("Invalid profile switch.");
                if (selected) enabled.Add(preference.Id);
            }
            int minutes = ReadNumber(MinutesKey, previous.HeartbeatMinutes, 60);
            int days = ReadNumber(DaysKey, previous.HeartbeatExpiryDays, 30);
            bool sameForm = enabled.SequenceEqual(previous.Switches, StringComparer.Ordinal) &&
                minutes == previous.HeartbeatMinutes && days == previous.HeartbeatExpiryDays;
            if (!publishDraft && sameForm) return previous;

            string extra = "";
            if (enabled.Contains("extraInstructions"))
            {
                byte[] draft = AgentProfile.ReadOptional(directory, DraftName, AgentProfile.MaximumExtraBytes) ?? [];
                try { extra = AgentProfile.Utf8.GetString(draft); }
                catch (DecoderFallbackException) { throw new ProfileInputException("Save the draft as UTF-8 without a BOM before publishing."); }
                if (extra.StartsWith('\uFEFF')) throw new ProfileInputException("Save the draft as UTF-8 without a BOM before publishing.");
            }
            if (sameForm && string.Equals(previous.Extra, extra, StringComparison.Ordinal)) return previous;
            var next = new AppliedAgentProfile(1, enabled.ToArray(), minutes, days, extra);
            string json = JsonSerializer.Serialize(next, AgentProfile.Json);
            if (AgentProfile.Utf8.GetByteCount(json) > AgentProfile.MaximumEnvelopeBytes) throw new ProfileInputException("The published profile is too large.");
            Directory.CreateDirectory(directory);
            target = AgentProfile.CheckedPath(directory, AgentProfile.FileName);
            if (!AtomicFile.TryWriteAllText(target, json, null)) throw new IOException("Could not write the profile.");
            return next;
        }
        finally { mutex.ReleaseMutex(); }

        int ReadNumber(string key, int fallback, int max)
        {
            if (!values.TryGetValue(key, out string? value)) return fallback;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1 || n > max)
                throw new ProfileInputException("Heartbeat values must be 1 to 60 minutes and 1 to 30 days.");
            return n;
        }
    }

    private sealed class ProfileInputException(string message) : IOException(message);
}
