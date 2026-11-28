using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Adapters;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;

// N-broker-native-eligibility-reason-01 (lane 1108-n). Label 1: the real Codex adapter's catch turns an observer that fails as
// WindowsDesktopConnection fails it for an absent router into the codex_router_absent pass failure, with its own description.
// Labels 2 to 4: the runtime keeps each adapter's latest pass failure, and a refusal about a local native address of that
// adapter carries it as nativeDiscoveryFailure on the recovery guidance, through the production capture (BrokerTools) and
// AppendError; a completed pass clears it. Synthetic addresses only. Every runtime is disposed before the checks that follow
// it, and this file stops at its first failure, one label per check in this order. Timing as the discovery-trace checks:
// pass deadline 300 ms, interval 100 ms.
internal static partial class RuntimeLifecycleChecks
{
    private const string RouterAbsentDescribed = "CODEX_ROUTER_ABSENT_DESCRIBED: an absent router fails the Codex pass as codex_router_absent, described as no router rather than a failed discovery";
    private const string FailureOnRefusal = "NATIVE_DISCOVERY_FAILURE_ON_REFUSAL: a refusal for a codex: address while the Codex adapter's latest pass failed names that failure code";
    private const string FailureOwnAdapter = "NATIVE_DISCOVERY_FAILURE_OWN_ADAPTER: a refusal for a claude: address names no failure of the Codex adapter";
    private const string FailureCleared = "NATIVE_DISCOVERY_FAILURE_CLEARED: after a completed Codex pass the same refusal names no failure";

    internal static async Task NativeEligibilityAsync(Action<bool, string> check)
    {
        Console.WriteLine("WITNESS: NATIVE_ELIGIBILITY_EXECUTED");
        var provider = new TraceRowProvider { ObserveFailure = "codex_router_absent" };
        AdapterDiscoveryDiagnostic? described = null;
        await using (var codex = new CodexNativeAdapter(provider))
        {
            try { await codex.DiscoverAsync(Guid.NewGuid(), default); }
            catch (AdapterDiscoveryException error) { described = error.Diagnostic; }
        }
        check(described is { Code: "codex_router_absent" } diagnostic && diagnostic.Description.Contains("codex-ipc", StringComparison.Ordinal),
            RouterAbsentDescribed);

        using var scratchOwner = OwnedScratch.Create("native-eligibility");
        bool failed = false, cleared = false;
        (bool Refused, string? Failure) codexFailing = (false, "unset"), claudeFailing = (false, "unset"), codexCleared = (false, "unset");
        using (var store = new BrokerStore(Path.Combine(scratchOwner.Root, "store")))
        {
            await using var federation = new SlowDirectoryFederation(Guid.Empty);
            var adapter = new TraceAdapter("codex-native");
            adapter.FailWith(new AdapterDiscoveryDiagnostic("codex_router_absent", "Synthetic router absent description"));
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
        check(failed && codexFailing is (true, "codex_router_absent"), FailureOnRefusal);
        check(claudeFailing is (true, null), FailureOwnAdapter);
        check(cleared && codexCleared is (true, null), FailureCleared);
    }

    // One send through the production tool class, then the production error-result helper. Refused is whether the send was
    // refused recipient_unavailable; Failure is the guidance's nativeDiscoveryFailure, null when the member is absent.
    private static (bool Refused, string? Failure) EligibilityRefusal(BrokerRuntime runtime, Guid brokerId, SessionAddress sender, SessionAddress recipient)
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
        if (response["content"]!.AsArray().Count != 2) return (refused, "no guidance");
        using var hint = JsonDocument.Parse(response["content"]![1]!["text"]!.GetValue<string>());
        return (refused, hint.RootElement.GetProperty("guidance").TryGetProperty("nativeDiscoveryFailure", out var value) ? value.GetString() : null);
    }

    private sealed class EligibilityHttpContext : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }
}
