using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Adapters;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;

// N-broker-native-eligibility-reason-01 (lane 1108-n). Label 1: the real Codex adapter's catch turns an observer that fails as
// WindowsDesktopConnection fails it when the configured endpoint is not in the pipe listing into the codex_endpoint_not_listed
// pass failure, with its own description (exact text). Labels 2 to 4: the runtime keeps each adapter's latest pass failure, and
// a refusal about a local native address of that adapter carries it as nativeDiscoveryFailure on the recovery guidance, through
// the production capture (BrokerTools) and AppendError; a completed pass clears it. Omission is the wire contract when there is
// nothing to say (earlier readers see no new member), so presence is asserted apart from the value: a JSON null would fail.
// Synthetic addresses only. Every runtime is disposed before the checks that follow it, and this file stops at its first
// failure, one label per check in this order. Timing as the discovery-trace checks: pass deadline 300 ms, interval 100 ms.
internal static partial class RuntimeLifecycleChecks
{
    private const string EndpointNotListedDescribed = "CODEX_ENDPOINT_NOT_LISTED_DESCRIBED: an endpoint missing from the listing fails the Codex pass as codex_endpoint_not_listed with its own text, not the generic failure";
    private const string FailureOnRefusal = "NATIVE_DISCOVERY_FAILURE_ON_REFUSAL: a refusal for a codex: address while the Codex adapter's latest pass failed names that failure code";
    private const string FailureOwnAdapter = "NATIVE_DISCOVERY_FAILURE_OWN_ADAPTER: a refusal for a claude: address carries no nativeDiscoveryFailure member while only the Codex adapter failed";
    private const string FailureCleared = "NATIVE_DISCOVERY_FAILURE_CLEARED: after a completed Codex pass the same refusal carries no nativeDiscoveryFailure member";

    private const string EndpointNotListedText = "AgentBroker did not find the Codex connection it needs. Native discovery and wake are " +
        "unavailable for this pass. Use the chat's mailbox if it registered one.";

    internal static async Task NativeEligibilityAsync(Action<bool, string> check)
    {
        Console.WriteLine("WITNESS: NATIVE_ELIGIBILITY_EXECUTED");
        var provider = new TraceRowProvider { ObserveFailure = "codex_endpoint_not_listed" };
        AdapterDiscoveryDiagnostic? described = null;
        await using (var codex = new CodexNativeAdapter(provider))
        {
            try { await codex.DiscoverAsync(Guid.NewGuid(), default); }
            catch (AdapterDiscoveryException error) { described = error.Diagnostic; }
        }
        check(described is { Code: "codex_endpoint_not_listed" } diagnostic && diagnostic.Description == EndpointNotListedText,
            EndpointNotListedDescribed);

        using var scratchOwner = OwnedScratch.Create("native-eligibility");
        bool failed = false, cleared = false;
        EligibilityHint codexFailing = default, claudeFailing = default, codexCleared = default;
        using (var store = new BrokerStore(Path.Combine(scratchOwner.Root, "store")))
        {
            await using var federation = new SlowDirectoryFederation(Guid.Empty);
            var adapter = new TraceAdapter("codex-native");
            adapter.FailWith(new AdapterDiscoveryDiagnostic("codex_endpoint_not_listed", "Synthetic endpoint description"));
            var runtime = TraceRuntime(store, federation, adapter);
            runtime.Start(default);
            try
            {
                var sender = runtime.RegisterPollingAgent(Guid.NewGuid(), Guid.NewGuid(), "Synthetic eligibility sender", false);
                var codexRecipient = new SessionAddress(store.BrokerId, "codex:" + Guid.NewGuid().ToString("D"), Guid.NewGuid());
                var claudeRecipient = new SessionAddress(store.BrokerId, "claude:" + Guid.NewGuid().ToString("D"), Guid.NewGuid());
                failed = await TraceUntilAsync(() => Volatile.Read(ref adapter.Passes) >= 2);
                codexFailing = EligibilityRefusal(runtime, store.BrokerId, sender.Address, codexRecipient);
                claudeFailing = EligibilityRefusal(runtime, store.BrokerId, sender.Address, claudeRecipient);
                adapter.FailWith(null);
                int passes = Volatile.Read(ref adapter.Passes);
                cleared = await TraceUntilAsync(() => Volatile.Read(ref adapter.Passes) >= passes + 2);
                codexCleared = EligibilityRefusal(runtime, store.BrokerId, sender.Address, codexRecipient);
            }
            finally { await TraceDisposeAsync(runtime); }
        }
        check(failed && codexFailing is { Refused: true, Guidance: true, Present: true, Value: "codex_endpoint_not_listed" }, FailureOnRefusal);
        check(claudeFailing is { Refused: true, Guidance: true, Present: false }, FailureOwnAdapter);
        check(cleared && codexCleared is { Refused: true, Guidance: true, Present: false }, FailureCleared);
    }

    // Refused: the send was refused recipient_unavailable. Guidance: AppendError added the guidance block. Present: the guidance
    // object has a nativeDiscoveryFailure property at all (a JSON null counts as present). Value: its string value.
    private readonly record struct EligibilityHint(bool Refused, bool Guidance, bool Present, string? Value);

    // One send through the production tool class, then the production error-result helper.
    private static EligibilityHint EligibilityRefusal(BrokerRuntime runtime, Guid brokerId, SessionAddress sender, SessionAddress recipient)
    {
        var context = new DefaultHttpContext();
        context.Items["agentbroker.identity"] = brokerId;
        var tools = new BrokerTools(runtime, new EligibilityHttpContext { HttpContext = context });
        bool refused = false;
        try { tools.Send(sender, recipient, Guid.NewGuid(), "Synthetic eligibility probe."); }
        catch (McpException error) { refused = error.Message == "recipient_unavailable"; }
        var response = new JsonObject
        {
            ["isError"] = true,
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Synthetic refusal." })
        };
        BrokerRecoveryGuidance.AppendError(response, context);
        if (response["content"]!.AsArray().Count != 2) return new(refused, false, false, null);
        using var hint = JsonDocument.Parse(response["content"]![1]!["text"]!.GetValue<string>());
        bool present = hint.RootElement.GetProperty("guidance").TryGetProperty("nativeDiscoveryFailure", out var value);
        return new(refused, true, present, present && value.ValueKind == JsonValueKind.String ? value.GetString() : null);
    }

    private sealed class EligibilityHttpContext : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }
}
