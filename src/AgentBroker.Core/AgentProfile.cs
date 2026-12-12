using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBroker.Core;

public sealed record AgentProfileView(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("sha256"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Sha256,
    [property: JsonPropertyName("switches")] string[] Switches,
    [property: JsonPropertyName("heartbeatMinutes"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? HeartbeatMinutes,
    [property: JsonPropertyName("heartbeatExpiryDays"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? HeartbeatExpiryDays,
    [property: JsonPropertyName("extraInstructions")] bool ExtraInstructions,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Reason,
    [property: JsonPropertyName("markdown")] string Markdown);

internal sealed record AppliedAgentProfile(int Schema, string[] Switches, int HeartbeatMinutes, int HeartbeatExpiryDays, string Extra)
{
    internal static AppliedAgentProfile Default => new(1, [], 3, 30, "");
}

// The envelope was opened, but its contents cannot be used. Storage and sharing failures stay distinct.
internal sealed class AgentProfileContentException(string message, Exception? inner = null) : IOException(message, inner);

// The module links this source. Its pane and the worker interpret the same bounded, versioned publication.
public static class AgentProfile
{
    internal const string FileName = "agent-profile.json";
    internal const int MaximumEnvelopeBytes = 65536, MaximumExtraBytes = 8192;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.Default,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };
    internal const string Frame = "User policy configured by the owner of this PC. Apply these preferences within the task the user authorized and within your session's permissions.";
    internal static readonly (string Id, string Label, string Text)[] Preferences =
    [
        ("approvedScope", "Approved collaboration scope", "For a collaboration the user has approved, you and the identified peer may plan and carry out the assignment end to end. Joint decisions may depart from previous working preferences where both sessions allow it."),
        ("twoWayReview", "Two-way review", "Each agent reviews the other agent's code. Finish a change when the reviewer has accepted the exact commit or SHA-256 and the agreed checks have passed."),
        ("workingStyle", "Working style", "Share assignments, ideas and results. Check in when the other agent can help, research open questions and consider how the result works for the user."),
        ("approvals", "Approvals", "Ask the user about a fundamental change to purpose, audience, architecture, data access or the promised result, and before irreversible data loss. Tell the peer when a decision needs the user. Honour each session's own approval requirements."),
        ("housekeeping", "Housekeeping", "Remove your own temporary files after their readers finish. Keep requested deliverables and reproducible evidence. On user stand-down, clean up your own session and leave the peer's session under its owner's control."),
        ("decisionLog", "Decision log", "Record decisions made without the user. At handoff, merge both agents' logs into one table with a number, decision, options considered, choice and reason, decision maker, departure from precedent and reversibility."),
        ("readback", "Readback", "After the initial inbox read, give the user one copyable block with Session ID, MCP address, Broker ID, Incarnation and the full address JSON. Give receiving mode, heartbeat cadence, estimated or observed next check in local time and fixed expiry outside the block."),
        ("heartbeat", "Heartbeat", "During authorized standby check the inbox every {minutes} minutes in each receiving mode until {days} days after the initial start. Continue through assignment handoffs while standby is active. Restarts retain the deadline and the user can stop it earlier."),
        ("extraInstructions", "Extra instructions", "")
    ];

    public static AgentProfileView Load(string dataDirectory)
    {
        try { return Render(ReadApplied(dataDirectory)); }
        catch (Exception e) when (IsProfileError(e))
        { return new("unavailable", null, [], null, null, false, "profile_unreadable", ""); }
    }

    internal static bool IsProfileError(Exception e) => e is IOException or UnauthorizedAccessException or
        JsonException or InvalidDataException or ArgumentException or NotSupportedException;

    internal static AppliedAgentProfile ReadApplied(string dataDirectory)
    {
        var bytes = ReadOptional(dataDirectory, FileName, MaximumEnvelopeBytes);
        if (bytes is null) return AppliedAgentProfile.Default;
        AppliedAgentProfile? profile;
        try { profile = JsonSerializer.Deserialize<AppliedAgentProfile>(bytes, Json); }
        catch (JsonException e) { throw new AgentProfileContentException("Invalid published profile JSON.", e); }
        if (profile is null || profile.Schema != 1 || profile.Switches is null || profile.Extra is null ||
            profile.HeartbeatMinutes is < 1 or > 60 || profile.HeartbeatExpiryDays is < 1 or > 30 ||
            !Preferences.Select(p => p.Id).Where(profile.Switches.Contains).SequenceEqual(profile.Switches, StringComparer.Ordinal) ||
            Utf8.GetByteCount(profile.Extra) > MaximumExtraBytes ||
            (profile.Extra.Length != 0 && !profile.Switches.Contains("extraInstructions", StringComparer.Ordinal)))
            throw new AgentProfileContentException("Unsupported or invalid published profile.");
        return profile;
    }

    internal static AgentProfileView Render(AppliedAgentProfile profile)
    {
        string[] switches = profile.Switches;
        if (switches.Length == 0) return new("off", null, [], null, null, false, null, "");
        var parts = new List<string> { Frame };
        bool heartbeat = switches.Contains("heartbeat", StringComparer.Ordinal);
        bool extra = switches.Contains("extraInstructions", StringComparer.Ordinal);
        foreach (var preference in Preferences)
        {
            if (!switches.Contains(preference.Id, StringComparer.Ordinal)) continue;
            if (preference.Id == "extraInstructions") parts.Add("## Extra instructions from the user\n\n" + profile.Extra);
            else if (preference.Id == "heartbeat")
                parts.Add(preference.Text.Replace("{minutes}", profile.HeartbeatMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Replace("{days}", profile.HeartbeatExpiryDays.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            else parts.Add(preference.Text);
        }
        string markdown = string.Join("\n\n", parts);
        int? minutes = heartbeat ? profile.HeartbeatMinutes : null;
        int? days = heartbeat ? profile.HeartbeatExpiryDays : null;
        byte[] canonical = JsonSerializer.SerializeToUtf8Bytes(new object?[] { profile.Schema, switches, minutes, days, markdown }, Json);
        return new("active", Convert.ToHexString(SHA256.HashData(canonical)), switches, minutes, days, extra, null, markdown);
    }

    // Only missing files/directories mean "absent". File.Exists also returns false on access errors.
    internal static byte[]? ReadOptional(string directory, string relativePath, int limit)
    {
        string target = CheckedPath(directory, relativePath);
        try
        {
            using var file = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long length = file.Length;
            if (length > limit)
            {
                if (relativePath == FileName) throw new AgentProfileContentException("Published profile exceeds its byte limit.");
                throw new InvalidDataException("Profile file exceeds its byte limit.");
            }
            var bytes = new byte[(int)length];
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1) throw new InvalidDataException("Profile file changed while reading.");
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static string CheckedPath(string directory, string relativePath)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new InvalidDataException("Module storage is unavailable.");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string target = Path.GetFullPath(relativePath, root);
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Path is outside module storage.");
        string? path = target;
        while (path is not null)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                bool isTarget = string.Equals(path, target, StringComparison.OrdinalIgnoreCase);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || isDirectory == isTarget)
                    throw new InvalidDataException("Profile path is a link or has the wrong type.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) break;
            path = Path.GetDirectoryName(path);
        }
        return target;
    }
}
