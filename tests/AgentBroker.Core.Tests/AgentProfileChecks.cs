using System.Text.Json;
using AgentBroker.Core;

internal static class AgentProfileChecks
{
    public static int Run(string root)
    {
        string directory = Path.Combine(root, "agent-profile");
        string envelope = Path.Combine(directory, AgentProfile.FileName);
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            Console.WriteLine("PASS: " + label);
            passed++;
        }

        bool Unavailable()
        {
            var view = AgentProfile.Load(directory);
            return view is { Status: "unavailable", Reason: "profile_unreadable", Sha256: null, Markdown: "" };
        }

        void CheckInvalidContent(byte[] bytes, string label)
        {
            File.WriteAllBytes(envelope, bytes);
            bool recognized = false;
            try { AgentProfile.ReadApplied(directory); }
            catch (AgentProfileContentException) { recognized = true; }
            Check(recognized && Unavailable(), label);
        }

        Check(AgentProfile.Load(directory).Status == "off", "PROFILE_MISSING_DIRECTORY_IS_OFF");
        Directory.CreateDirectory(directory);
        Check(AgentProfile.Load(directory).Status == "off", "PROFILE_MISSING_ENVELOPE_IS_OFF");
        var profile = AppliedAgentProfile.Default with { Switches = ["readback"] };
        File.WriteAllBytes(envelope, JsonSerializer.SerializeToUtf8Bytes(profile, AgentProfile.Json));
        using (var held = new FileStream(envelope, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Check(Unavailable(), "PROFILE_UNAVAILABLE_IS_NOT_OFF: existing envelope held exclusively");
            bool storageFailure = false;
            try { AgentProfile.ReadApplied(directory); }
            catch (IOException e) when (e is not AgentProfileContentException) { storageFailure = true; }
            Check(storageFailure, "PROFILE_LOCK_IS_STORAGE_FAILURE");
        }
        Check(AgentProfile.Load(directory) is { Status: "active", Switches: ["readback"] }, "PROFILE_UNLOCK_RESTORES_PUBLICATION");
        CheckInvalidContent("{"u8.ToArray(), "PROFILE_INVALID_JSON_IS_CONTENT_FAILURE");
        CheckInvalidContent(JsonSerializer.SerializeToUtf8Bytes(profile with { Schema = 2 }, AgentProfile.Json),
            "PROFILE_NEW_SCHEMA_IS_CONTENT_FAILURE");
        CheckInvalidContent(JsonSerializer.SerializeToUtf8Bytes(profile with { HeartbeatMinutes = 0 }, AgentProfile.Json),
            "PROFILE_INVALID_VALUES_ARE_CONTENT_FAILURE");
        CheckInvalidContent(new byte[AgentProfile.MaximumEnvelopeBytes + 1], "PROFILE_OVERSIZE_IS_CONTENT_FAILURE");
        return passed;
    }
}
