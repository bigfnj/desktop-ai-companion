using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using DesktopAICompanion.ModuleKit;

namespace DesktopAICompanion.AgentFlow
{
    public sealed partial class AgentFlowModule
    {
        /// <summary>
        /// The no-real-input guard (<see cref="CdpGuard"/>), FIRST in the run and the one group that stops it: it returns
        /// false when any of its own checks failed, and the run's loop breaks on that, so a build whose guard does not hold
        /// runs no other group. Every other group reaches its fake servers through a cdpPort seed, and a seed that goes
        /// missing sends that group to VS Code's default port, the owner's real editor (2026-11-30). With the guard broken,
        /// nothing after this group is safe to run on the owner's box.
        ///
        /// Forced ON for its checks (CdpGuard.ForceForSelfTest), so they mean the same with
        /// DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT unset (CI) as with it set (an agent run). Forcing only ever turns
        /// the guard on.
        ///
        ///   (a) a fake CDP server that is LISTENING but not registered is never reached: not by the HTTP GET, not by a
        ///       WebSocket whose URL a registered server handed over, not by the setup probe; the refusal is logged once,
        ///       naming the port. The killing checks for "the guard removed".
        ///   (b) a registered fake server still works, over HTTP and WebSocket: the witness that (a) refuses a port and not
        ///       everything, and that every fake-server group after this one can still reach its server.
        ///   (c) an unseeded module resolves no connectable port, checked without a socket.
        ///   The test-port allowance (CdpGuard.TestPortsVariable) admits a listed port, never VS Code's default or a port a
        ///   real argv.json names, nothing when that file cannot be read, and is announced at Init.
        /// </summary>
        private static bool SelfCheckCdpGuard(SelfTestProbe probe)
        {
            bool sound = true;

            int headerReads = 0;
            Func<uint> emptyTable = () => { headerReads++; return 0; };
            sound &= probe.Check("listener table: a short header or a size above capacity is refused before the count is read",
                !WindowsListenerOwnership.TryGetRowCount(64, 3, 24, emptyTable, out _)
                && !WindowsListenerOwnership.TryGetRowCount(3, 4, 24, emptyTable, out _)
                && headerReads == 0);
            sound &= probe.Check("listener table: an empty header and complete IPv4 and IPv6 tables fit, including padding",
                WindowsListenerOwnership.TryGetRowCount(4, 4, 24, emptyTable, out int empty) && empty == 0
                && WindowsListenerOwnership.TryGetRowCount(52, 52, 24, () => 2, out int v4) && v4 == 2
                && WindowsListenerOwnership.TryGetRowCount(128, 117, 56, () => 2, out int v6) && v6 == 2);
            sound &= probe.Check("listener table: an incomplete last row or an oversized unsigned count is refused",
                !WindowsListenerOwnership.TryGetRowCount(52, 51, 24, () => 2, out _)
                && !WindowsListenerOwnership.TryGetRowCount(116, 115, 56, () => 2, out _)
                && !WindowsListenerOwnership.TryGetRowCount(52, 52, 24, () => 0x0AAAAAABu, out _)
                && !WindowsListenerOwnership.TryGetRowCount(116, 116, 56, () => 0x04924925u, out _)
                && !WindowsListenerOwnership.TryGetRowCount(int.MaxValue, int.MaxValue, 24, () => uint.MaxValue, out _));

            // ---- the variable, read as the host's runners read it --------------------------------------------------------
            // The fake answers for the variable's LITERAL name, not for CdpGuard.NoRealInputVariable, so a typo in the
            // constant fails here instead of reading an unset variable and leaving the guard off.
            Func<string, Func<string, string>> answering = value => name =>
                string.Equals(name, "DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT", StringComparison.Ordinal) ? value : null;
            sound &= probe.Check("cdp guard: DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1, with or without spaces around the 1, "
                                 + "asks for the guard",
                CdpGuard.FlagSet(answering("1")) && CdpGuard.FlagSet(answering(" 1 ")));
            sound &= probe.Check("WITNESS cdp guard: unset, 0, empty or true do not ask for it, so the shipped app connects as it "
                                 + "always did",
                !CdpGuard.FlagSet(answering(null)) && !CdpGuard.FlagSet(answering("0"))
                && !CdpGuard.FlagSet(answering("")) && !CdpGuard.FlagSet(answering("true")));
            bool environmentAsks = CdpGuard.FlagSet(Environment.GetEnvironmentVariable);
            sound &= probe.Check("WITNESS cdp guard: this process's own environment asking for the guard turns it on with no "
                                 + "self-test forcing it (" + (environmentAsks ? "asked" : "not asked here, so this holds trivially")
                                 + ")",
                !environmentAsks || CdpGuard.ActiveFromEnvironment);

            // ---- (c) the connection port, pure ------------------------------------------------------------------------
            sound &= probe.Check("WITNESS cdp guard: outside the guard the connection port is cdpPort exactly, VS Code's default "
                                 + "included, which is the shipped app's port unchanged",
                ResolveConnectPort(VsCodeSetup.DefaultPort, false, false) == VsCodeSetup.DefaultPort
                && ResolveConnectPort(4444, true, false) == 4444);
            sound &= probe.Check("WITNESS cdp guard: under the guard a SEEDED cdpPort is the connection port, so a test that seeds "
                                 + "its fake server's port still reaches it",
                ResolveConnectPort(4444, true, true) == 4444);

            // ---- the guarded transport, read in memory: no request is made ---------------------------------------------
            // The guard checks the address a connection STARTS at, so the transport must not go anywhere else on its own.
            System.Net.Http.SocketsHttpHandler guardedHandler = CdpApprover.GuardedHandlerForSelfTest;
            sound &= probe.Check("cdp guard (transport, redirect): the guard's own transport follows no redirect, so a reply "
                                 + "cannot send a checked request on to an address nobody checked",
                !guardedHandler.AllowAutoRedirect);
            sound &= probe.Check("cdp guard (transport, proxy): the guard's own transport uses no proxy, so a request reaches "
                                 + "the checked address itself",
                !guardedHandler.UseProxy);
            sound &= probe.Check("cdp guard (transport, select): under the guard the GETs and the WebSocket handshake both go "
                                 + "through that transport, and outside it through exactly what the shipped app uses",
                ReferenceEquals(CdpApprover.HttpFor(true), CdpApprover.GuardedClientForSelfTest)
                && ReferenceEquals(CdpApprover.WebSocketInvokerFor(true), CdpApprover.GuardedInvokerForSelfTest)
                && ReferenceEquals(CdpApprover.HttpFor(false), CdpApprover.ShippedClientForSelfTest)
                && CdpApprover.WebSocketInvokerFor(false) == null);

            using (CdpGuard.ForceForSelfTest())
            {
                // ---- the exact address, in memory, in a scope of its own: nothing listens, nothing connects, and no
                // transport can see the synthetic endpoint (CdpAdmission.ForSelfTest; Shared is the transports' only scope).
                const int Bound = 50997;
                CdpAdmission addressScope = CdpAdmission.ForSelfTest(null, new List<int>(), null);
                addressScope.Register(System.Net.IPAddress.Loopback, Bound);
                sound &= probe.Check("cdp guard (address): a registration admits the exact address it names, 127.0.0.1, "
                                     + "and not the same port on another loopback address or a host name",
                    addressScope.WouldAdmit("http://127.0.0.1:50997/json/list")
                    && !addressScope.WouldAdmit("ws://[::1]:50997/devtools/browser/x")
                    && !addressScope.WouldAdmit("http://127.0.0.2:50997/json/list")
                    && !addressScope.WouldAdmit("http://[::ffff:127.0.0.1]:50997/json/list")
                    && !addressScope.WouldAdmit("http://localhost:50997/json/list"));
                addressScope.Unregister(System.Net.IPAddress.Loopback, Bound);
                sound &= probe.Check("WITNESS cdp guard (address): unregistered again, the same address is refused",
                    !addressScope.WouldAdmit("http://127.0.0.1:50997/json/list"));

                // A module listening to the guard, Init'd under it, so the log half is asserted where a user reads it.
                // Seeded Off, so Init does not scan (F037), and NOTHING ELSE: its cdpPort is never set, which is the shape
                // a lost seed leaves.
                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                using (var storage = new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage("agentflow-cdpguard"))
                {
                    host.UseStorage("agentflow", storage);
                    host.SettingsFor("agentflow").Set(SettingMode, AgentMode.Off);
                    var module = new AgentFlowModule();
                    module.Init(host);
                    try
                    {
                        sound &= probe.Check("cdp guard: under the guard Init says so in the log, once",
                            CountLoggedContaining(host.LoggedLines,
                                "=1: AgentFlow connects only to ports an in-process test server registered") == 1);

                        // (c) Read twice: the second read must not say it again.
                        int shown = module.CdpPortForSelfTest;
                        int connect = module.ConnectPortForSelfTest;
                        int connectAgain = module.ConnectPortForSelfTest;
                        sound &= probe.Check("cdp guard (c): an unseeded module under the guard resolves no connectable port: "
                                             + "cdpPort still shows VS Code's default for the pane, the connection port is none, "
                                             + "the guard would not admit the default either, and the log says why once; checked "
                                             + "with no socket (shown " + shown.ToString(CultureInfo.InvariantCulture)
                                             + ", connect " + connect.ToString(CultureInfo.InvariantCulture) + ")",
                            shown == VsCodeSetup.DefaultPort && connect == 0 && connectAgain == 0
                            && !CdpGuard.WouldAdmitPort(VsCodeSetup.DefaultPort) && !CdpGuard.WouldAdmitPort(connect)
                            && CountLoggedContaining(host.LoggedLines, "cdpPort is not set, and with ") == 1);

                        PromptHandler handler = delegate (PromptView view, out bool pressed) { pressed = false; return null; };
                        var panel = new FakeCdpServer.Target
                        {
                            Id = "GUARD-B1", Url = "vscode-webview://g?" + CdpApprover.ClaudeTargetMarker, EvaluateResult = "none",
                        };
                        var hidden = new FakeCdpServer.Target
                        {
                            Id = "GUARD-A1", Url = "vscode-webview://h?" + CdpApprover.ClaudeTargetMarker, EvaluateResult = "none",
                        };
                        var pointed = new FakeCdpServer.Target
                        {
                            Id = "GUARD-A2", Url = "vscode-webview://p?" + CdpApprover.ClaudeTargetMarker, EvaluateResult = "none",
                        };
                        var pointedAgain = new FakeCdpServer.Target
                        {
                            Id = "GUARD-A3", Url = "vscode-webview://r?" + CdpApprover.ClaudeTargetMarker, EvaluateResult = "none",
                        };
                        using (var registered = new FakeCdpServer(new[] { panel }))
                        using (var unregistered = new FakeCdpServer(new[] { hidden }, false))
                        using (var pointer = new FakeCdpServer(new[] { pointed }))
                        {
                            // (b) first: the guard lets a registered server through, over both halves of the wire.
                            bool sawPanel, sawBlind;
                            CdpApprover.Sweep(registered.Port, handler, 2000, out sawPanel, out sawBlind);
                            bool registeredReached = sawPanel && registered.ListCount == 1 && registered.AttachCount >= 1
                                                     && registered.EvaluateCount >= 1;

                            // (a) over HTTP, twice: the same port refused twice is still one log line.
                            List<KeyValuePair<string, string>> listed = CdpApprover.AgentTargets(unregistered.Port, 1000);
                            CdpApprover.AgentTargets(unregistered.Port, 1000);
                            int afterHttp = unregistered.RequestCount;
                            sound &= probe.Check("cdp guard (a, http): under the guard an HTTP GET to a fake CDP server that is "
                                                 + "LISTENING but not registered is refused, and the server receives nothing "
                                                 + "(listed " + listed.Count.ToString(CultureInfo.InvariantCulture)
                                                 + ", requests " + afterHttp.ToString(CultureInfo.InvariantCulture) + ")",
                                listed.Count == 0 && afterHttp == 0);

                            // (a) over the WebSocket: a REGISTERED server's /json/version names the unregistered one's socket.
                            // The GETs are allowed; the connect is the guard's to refuse, on the URL it was handed.
                            pointer.VersionReplyOverride = "{\"webSocketDebuggerUrl\":\"ws://127.0.0.1:"
                                + unregistered.Port.ToString(CultureInfo.InvariantCulture) + "/devtools/browser/fake\"}";
                            bool pointerPanel, pointerBlind;
                            CdpApprover.Sweep(pointer.Port, handler, 1000, out pointerPanel, out pointerBlind);
                            int afterSocket = unregistered.RequestCount;
                            sound &= probe.Check("cdp guard (a, websocket): under the guard a WebSocket connect to a socket URL on "
                                                 + "an unregistered port is refused, though a registered server handed the URL "
                                                 + "over, and the server receives nothing (requests "
                                                 + (afterSocket - afterHttp).ToString(CultureInfo.InvariantCulture) + ")",
                                afterSocket == afterHttp && !pointerPanel);

                            // (a) a REDIRECT: a registered server answers 302 to the unregistered one, for a GET and for a
                            // WebSocket upgrade. The guard checked the first address; the transport must not go on.
                            int bouncerSockets;
                            using (var bouncer = new FakeCdpServer(new[] { pointedAgain }))
                            {
                                string elsewhere = "http://127.0.0.1:" + unregistered.Port.ToString(CultureInfo.InvariantCulture);
                                bouncer.RedirectGetsTo = elsewhere;
                                List<KeyValuePair<string, string>> bounced = CdpApprover.AgentTargets(bouncer.Port, 1000);
                                int afterBouncedGet = unregistered.RequestCount;
                                bouncer.RedirectGetsTo = null;
                                bouncer.RedirectSocketsTo = elsewhere;
                                bool bouncedPanel, bouncedBlind;
                                CdpApprover.Sweep(bouncer.Port, handler, 1000, out bouncedPanel, out bouncedBlind);
                                int afterBouncedSocket = unregistered.RequestCount;
                                bouncerSockets = bouncer.SocketRequestCount;
                                // That the upgrade reached the bouncer at all (so this is not vacuous) is the (b) witness's.
                                sound &= probe.Check("cdp guard (a, redirect): under the guard a registered server's redirect to an "
                                                     + "unregistered one is not followed, for a GET or a WebSocket upgrade, and the "
                                                     + "unregistered server receives nothing (requests "
                                                     + (afterBouncedSocket - afterSocket).ToString(CultureInfo.InvariantCulture)
                                                     + "; the upgrade reached the registered server "
                                                     + bouncerSockets.ToString(CultureInfo.InvariantCulture) + " time(s))",
                                    bounced.Count == 0 && afterBouncedGet == afterSocket && afterBouncedSocket == afterSocket
                                    && !bouncedPanel);
                            }

                            // (a) the setup check's TCP probe: no bytes, but a connect all the same.
                            bool probedHidden = VsCodeSetup.Probe(unregistered.Port, 250);
                            bool probedRegistered = VsCodeSetup.Probe(registered.Port, 1000);
                            sound &= probe.Check("cdp guard (a, probe): under the guard the setup check reads an unregistered "
                                                 + "LISTENING port as not listening",
                                !probedHidden);

                            // (a) said once, naming the port, in the module's own log and the guard's record alike.
                            string named = "refused a CDP connection to port "
                                           + unregistered.Port.ToString(CultureInfo.InvariantCulture) + " (";
                            int inLog = CountLoggedContaining(host.LoggedLines, named);
                            int inRecord = CountLoggedContaining(CdpGuard.SaidLinesForSelfTest, named);
                            sound &= probe.Check("cdp guard (a, log): four refusals of one port (two GETs, a socket, a probe) are "
                                                 + "logged once, naming the port (log " + inLog.ToString(CultureInfo.InvariantCulture)
                                                 + ", record " + inRecord.ToString(CultureInfo.InvariantCulture) + ")",
                                inLog == 1 && inRecord == 1);

                            sound &= probe.Check("WITNESS cdp guard (b): under the guard a REGISTERED fake server is still reached "
                                                 + "over HTTP and WebSocket (listed, attached, evaluated) and probes as listening, "
                                                 + "and the servers that named the unregistered socket or redirected to it were "
                                                 + "read up to that connect",
                                registeredReached && probedRegistered && pointer.ListCount == 1 && pointer.VersionCount >= 1
                                && bouncerSockets >= 1);

                            // ISOLATION (Codex B's review): a predicate case's own scope admits the LISTENING unregistered
                            // server, and a real transport, which consults Shared only, still cannot reach it. Last in this
                            // block, so a scope that leaked into Shared could not change a check above.
                            CdpAdmission isolated = CdpAdmission.ForSelfTest(null, new List<int>(), null);
                            isolated.Register(System.Net.IPAddress.Loopback, unregistered.Port);
                            string isolatedUrl = "http://127.0.0.1:" + unregistered.Port.ToString(CultureInfo.InvariantCulture) + "/json/list";
                            int beforeIsolation = unregistered.RequestCount;
                            bool scopeAdmits = isolated.WouldAdmit(isolatedUrl);
                            List<KeyValuePair<string, string>> throughTransport = CdpApprover.AgentTargets(unregistered.Port, 1000);
                            sound &= probe.Check("cdp guard (isolation): an endpoint a predicate case registers in its own scope "
                                                 + "is invisible to the real transport, which still refuses it and sends nothing "
                                                 + "(scope admits " + scopeAdmits + ", transport listed "
                                                 + throughTransport.Count.ToString(CultureInfo.InvariantCulture) + ", requests "
                                                 + (unregistered.RequestCount - beforeIsolation).ToString(CultureInfo.InvariantCulture) + ")",
                                scopeAdmits && !CdpGuard.WouldAdmit(isolatedUrl) && throughTransport.Count == 0
                                && unregistered.RequestCount == beforeIsolation);
                            isolated.Unregister(System.Net.IPAddress.Loopback, unregistered.Port);
                        }

                        // THE INCIDENT'S OWN PATH (2026-11-30): this module's cdpPort was never seeded, as the Status
                        // self-test's was lost, and its pause runs. It must go to the CONNECTION port, which (c) above shows
                        // is none, and not to cdpPort, whose fallback is VS Code's default. Asserted relative to the
                        // connection port, so this names the pause's wiring and (c) names the resolution.
                        int pauseShown = module.CdpPortForSelfTest;
                        int pauseConnect = module.ConnectPortForSelfTest;
                        Task<PauseResult> pausing = module.PauseNow("the cdp guard check");
                        bool paused = pausing.Wait(TimeSpan.FromSeconds(15));
                        List<string> record = CdpGuard.SaidLinesForSelfTest;
                        sound &= probe.Check("cdp guard (pause): the pause of a module whose cdpPort was never seeded connects "
                                             + "through the connection port, not cdpPort's fallback (connection port "
                                             + pauseConnect.ToString(CultureInfo.InvariantCulture) + ")",
                            paused
                            && CountLoggedContaining(record, "refused a CDP connection to port "
                                                     + pauseConnect.ToString(CultureInfo.InvariantCulture) + " (an HTTP GET)") == 1
                            && (pauseConnect == pauseShown
                                || CountLoggedContaining(record, "refused a CDP connection to port "
                                                         + pauseShown.ToString(CultureInfo.InvariantCulture) + " (an HTTP GET)") == 0));
                    }
                    finally
                    {
                        module.Shutdown();
                    }
                }

                // ---- the test-port allowance (docs/agentflow/agentflow_card_queue_check.py) ------------------------------
                // The real argv.json's ports AND who owns which listener are injected (FakeListenerOwnership), so these
                // checks mean the same on every machine and open no socket. A record names port:pid:creation time.
                const int ArgvNamed = 9333;
                const int Launched = 4242;
                const long Born = 133000000000000000;
                var ownership = new FakeListenerOwnership();
                ownership.Alive(Launched, Born);
                ownership.Listen(51001, Launched);                                  // the launched browser's own listener
                ownership.Listen(VsCodeSetup.DefaultPort, Launched);
                ownership.Listen(ArgvNamed, Launched);
                ownership.Listen(51003, 777);                                       // another process holds it
                ownership.Listen(51004, Launched); ownership.Listen(51004, 777);    // shared with another process
                ownership.Unreadable(51005);                                        // the table cannot be read
                ownership.Listen(51006, 4243);                                      // 4243 has exited
                ownership.Listen(51007, 4244); ownership.Alive(4244, Born + 1);     // the pid reused: another process
                Func<int, int, long, string> recordOf = (port, pid, born) => port.ToString(CultureInfo.InvariantCulture) + ":"
                    + pid.ToString(CultureInfo.InvariantCulture) + ":" + born.ToString(CultureInfo.InvariantCulture);
                string listedAll = string.Join(", ", new[]
                {
                    recordOf(VsCodeSetup.DefaultPort, Launched, Born), recordOf(ArgvNamed, Launched, Born),
                    recordOf(51001, Launched, Born), recordOf(51002, Launched, Born), recordOf(51003, Launched, Born),
                    recordOf(51004, Launched, Born), recordOf(51005, Launched, Born), recordOf(51006, 4243, Born),
                    recordOf(51007, 4244, Born),
                });
                // In a scope of its own (CdpAdmission.ForSelfTest): no transport can see this allowance.
                CdpAdmission allowanceScope = CdpAdmission.ForSelfTest(listedAll, new List<int> { ArgvNamed }, ownership);
                {
                    sound &= probe.Check("cdp guard (allowance, default): a test-port allowance that lists VS Code's default "
                                         + "port still refuses it",
                        !allowanceScope.WouldAdmitPort(VsCodeSetup.DefaultPort));
                    sound &= probe.Check("cdp guard (allowance, argv): a test-port allowance that lists a port the real "
                                         + "argv.json names still refuses it",
                        !allowanceScope.WouldAdmitPort(ArgvNamed));
                    sound &= probe.Check("WITNESS cdp guard (allowance): a listed port whose listener the named process owns, "
                                         + "alive with the creation time named, is admitted, so a harness driving a browser of "
                                         + "its own still reaches it",
                        allowanceScope.WouldAdmitPort(51001));
                    sound &= probe.Check("cdp guard (allowance, unowned): a listed port is refused when nobody listens on it, "
                                         + "when another process holds it, when it is shared with another process, or when the "
                                         + "listener table cannot be read",
                        !allowanceScope.WouldAdmitPort(51002) && !allowanceScope.WouldAdmitPort(51003)
                        && !allowanceScope.WouldAdmitPort(51004) && !allowanceScope.WouldAdmitPort(51005));
                    sound &= probe.Check("cdp guard (allowance, expired): a listed port is refused when the process named for it "
                                         + "has exited, or when its pid now belongs to another process (another creation time)",
                        !allowanceScope.WouldAdmitPort(51006) && !allowanceScope.WouldAdmitPort(51007));

                    var allowanceHost = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    using (var allowanceStorage = new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage("agentflow-cdpallow"))
                    {
                        allowanceHost.UseStorage("agentflow", allowanceStorage);
                        allowanceHost.SettingsFor("agentflow").Set(SettingMode, AgentMode.Off);   // no scan at Init (F037)
                        var allowanceModule = new AgentFlowModule();
                        allowanceModule.AdmissionForSelfTest = allowanceScope;
                        allowanceModule.Init(allowanceHost);
                        try
                        {
                            // Relative to what is in effect, so this names the log line and the two checks above name the
                            // exclusions.
                            var inEffect = new List<string>();
                            foreach (TestListener named in allowanceScope.AllowanceInEffect)
                                inEffect.Add(named.Port.ToString(CultureInfo.InvariantCulture));
                            sound &= probe.Check("cdp guard (allowance, log): a run with an allowance in effect logs \"CDP "
                                                 + "test-port allowance in effect: <ports>\" at Init, naming what it admits",
                                inEffect.Count > 0
                                && CountLoggedContaining(allowanceHost.LoggedLines, "CDP test-port allowance in effect: "
                                                         + string.Join(", ", inEffect.ToArray()) + " (") == 1);
                        }
                        finally { allowanceModule.Shutdown(); }
                    }
                }

                // A malformed record refuses the WHOLE allowance: a list that is partly garbage was not written by the
                // harness it claims, so the well-formed record beside the bad one is refused too.
                bool everyMalformedEmpty = true;
                foreach (string bad in new[] { "51001:4242", "51001:x:1", "garbage", "51001:4242:1:9", "0:4242:1", "51001:0:1",
                                               "51001:4242:0", "51001:4242:-1", "70000:4242:1" })
                    everyMalformedEmpty &= CdpGuard.ParseTestListeners(bad, new List<int>()).Count == 0;
                CdpAdmission mixedScope = CdpAdmission.ForSelfTest(recordOf(51001, Launched, Born) + ", 51009:oops:1",
                                                                   new List<int>(), ownership);
                sound &= probe.Check("cdp guard (allowance, malformed): a malformed record (a field missing or extra, not a "
                                     + "number, zero, negative, out of range) refuses the whole allowance, the well-formed "
                                     + "record beside it included",
                    everyMalformedEmpty && mixedScope.AllowanceInEffect.Count == 0 && !mixedScope.WouldAdmitPort(51001));

                // The Windows provider itself, read with no connection: a loopback listener this process opens is read
                // as this process's, alive, and an unused pid as no running process.
                var ownListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                ownListener.Start();
                try
                {
                    int ownPort = ((System.Net.IPEndPoint)ownListener.LocalEndpoint).Port;
                    int ownPid = Environment.ProcessId;
                    List<int> readOwners;
                    bool read = WindowsListenerOwnership.Instance.TryLoopbackListenerOwners(ownPort, out readOwners);
                    sound &= probe.Check("WITNESS cdp guard (ownership): the Windows provider reads this process as the only "
                                         + "owner of a loopback listener it opened, alive, and an unused pid as no running "
                                         + "process (owners " + (readOwners == null ? "unread" : string.Join(",", readOwners))
                                         + ")",
                        read && readOwners.Count == 1 && readOwners[0] == ownPid
                        && WindowsListenerOwnership.Instance.LiveCreationFileTime(ownPid).HasValue
                        && !WindowsListenerOwnership.Instance.LiveCreationFileTime(int.MaxValue).HasValue);
                }
                finally { ownListener.Stop(); }

                // The argv.json files are read for their ports through an INJECTED reader: every outcome is driven here
                // with no file, real or fixture, opened. Only a missing file or folder is absent; any other failure, and
                // any file whose port cannot be told, is unknown and admits nothing.
                Func<string, string> reads = path =>
                {
                    switch (path)
                    {
                        case "named": return "{\n\t// a line comment\n\t\"" + VsCodeSetup.PortKey + "\": \"9444\"\n}\n";
                        case "bare": return "{ \"" + VsCodeSetup.PortKey + "\": 9445 }";
                        case "no-port": return "{\n\t\"enable-crash-reporter\": false\n}\n";
                        case "missing-file": throw new System.IO.FileNotFoundException("absent", path);
                        case "missing-folder": throw new System.IO.DirectoryNotFoundException("absent");
                        case "denied": throw new UnauthorizedAccessException("denied");
                        case "locked": throw new System.IO.IOException("in use");
                        case "not-an-object": return "remote-debugging-port 9446";
                        case "not-a-port": return "{ \"" + VsCodeSetup.PortKey + "\": true }";
                        case "out-of-range": return "{ \"" + VsCodeSetup.PortKey + "\": \"70000\" }";
                        case "twice": return "{ \"" + VsCodeSetup.PortKey + "\": \"9447\", \"" + VsCodeSetup.PortKey + "\": \"9448\" }";
                        // A complete JSONC document: a block comment is read past, not taken for the setting.
                        case "block-comment": return "{ /* \"" + VsCodeSetup.PortKey + "\": \"1\" */ \"" + VsCodeSetup.PortKey + "\": \"9449\" }";
                        // The key spelled with an escape: decoded, it is the setting.
                        case "escaped-key": return "{ \"remote" + (char)92 + "u002ddebugging-port\": \"9450\" }";
                        // A nested object's key is not the top-level setting.
                        case "nested-key": return "{ \"x\": { \"" + VsCodeSetup.PortKey + "\": \"9451\" } }";
                        // Interrupted saves and broken documents (Codex B's review): each is UNKNOWN, never "names no port".
                        case "truncated-object": return "{\n\t\"enable-crash-reporter\": false,\n";
                        case "truncated-string": return "{ \"" + VsCodeSetup.PortKey + "\": \"93";
                        case "truncated-nested": return "{ \"x\": { \"y\": 1 }";
                        case "truncated-empty": return "";
                        case "comment-unterminated": return "{ \"enable-crash-reporter\": false }\n/* never closed";
                        case "after-root": return "{ \"enable-crash-reporter\": false }}";
                        default: throw new InvalidOperationException("no such fixture: " + path);
                    }
                };
                List<int> readPorts = CdpGuard.RealArgvPorts(
                    new[] { "named", "bare", "block-comment", "escaped-key", "missing-file", "missing-folder" }, reads);
                sound &= probe.Check("WITNESS cdp guard (allowance): the argv.json files are read for the ports they name, quoted "
                                     + "or bare, past comments, the key decoded, a missing file or folder skipped",
                    readPorts != null && readPorts.Count == 4 && readPorts.Contains(9444) && readPorts.Contains(9445)
                    && readPorts.Contains(9449) && readPorts.Contains(9450));
                List<int> noPort = CdpGuard.RealArgvPorts(new[] { "no-port", "nested-key" }, reads);
                sound &= probe.Check("WITNESS cdp guard (allowance, jsonc): a complete file that names no port at the top level is "
                                     + "known to name none, so the allowance can still hold",
                    noPort != null && noPort.Count == 0 && CdpGuard.ParseTestListeners("50999:4242:133000000000000000", noPort).Count == 1);
                bool truncatedUnknown = true;
                foreach (string shape in new[] { "truncated-object", "truncated-string", "truncated-nested", "truncated-empty" })
                    truncatedUnknown &= CdpGuard.RealArgvPorts(new[] { shape }, reads) == null;
                sound &= probe.Check("cdp guard (jsonc, truncated): an interrupted save (the root object never closed, a string "
                                     + "cut off, a nested object left open, an empty file) is unknown, never \"names no port\"",
                    truncatedUnknown);
                sound &= probe.Check("cdp guard (jsonc, comment): a block comment that never closes is unknown, even after a "
                                     + "complete root object",
                    CdpGuard.RealArgvPorts(new[] { "comment-unterminated" }, reads) == null);
                sound &= probe.Check("cdp guard (jsonc, trailing): anything after the root object (an extra brace) is unknown",
                    CdpGuard.RealArgvPorts(new[] { "after-root" }, reads) == null);

                // A // comment ends at CR or LF (Codex B's review of 6d6dd9cb), checked in two places for each line ending:
                // before the port, which must then be read, and after the root object, where the extra brace on the next
                // line must still be found. One label per ending, so a reader that ends comments at LF alone fails CR only.
                foreach (KeyValuePair<string, string> ending in new[]
                {
                    new KeyValuePair<string, string>("LF", "\n"), new KeyValuePair<string, string>("CRLF", "\r\n"),
                    new KeyValuePair<string, string>("CR", "\r"),
                })
                {
                    string nl = ending.Value;
                    string commentBefore = "{" + nl + "\t// a note" + nl + "\t\"" + VsCodeSetup.PortKey + "\": \"27\"" + nl + "}" + nl;
                    string commentAfter = "{ \"" + VsCodeSetup.PortKey + "\": \"27\" }" + nl + "// a note" + nl + "}" + nl;
                    int beforePort, afterPort;
                    bool beforeKnown = VsCodeSetup.TryReadPortStrict(commentBefore, out beforePort);
                    bool afterKnown = VsCodeSetup.TryReadPortStrict(commentAfter, out afterPort);
                    sound &= probe.Check("cdp guard (jsonc, " + ending.Key + " line ends): a // comment ends at the line end, so "
                                         + "the port after one is read (" + (beforeKnown ? beforePort.ToString(CultureInfo.InvariantCulture) : "unknown")
                                         + ") and text after the root object past one is still validated ("
                                         + (afterKnown ? "known" : "unknown") + ")",
                        beforeKnown && beforePort == 27 && !afterKnown);
                }
                List<int> denied = CdpGuard.RealArgvPorts(new[] { "named", "denied" }, reads);
                List<int> locked = CdpGuard.RealArgvPorts(new[] { "locked" }, reads);
                sound &= probe.Check("cdp guard (allowance, unreadable): an argv.json that exists and cannot be read (access "
                                     + "denied, in use) admits nothing, its port being unknown",
                    denied == null && locked == null && CdpGuard.ParseTestListeners("50999:4242:133000000000000000", denied).Count == 0);
                bool everyUnknown = true;
                foreach (string shape in new[] { "not-an-object", "not-a-port", "out-of-range", "twice" })
                    everyUnknown &= CdpGuard.RealArgvPorts(new[] { shape }, reads) == null;
                sound &= probe.Check("cdp guard (allowance, jsonc): an argv.json whose port cannot be told (not an object, a "
                                     + "value that is not a port, out of range, the key twice) is unknown, not absent, and admits "
                                     + "nothing",
                    everyUnknown);
            }
            return sound;
        }

        /// <summary>Who owns which listener and which process is alive, as the self-test declares it: every ownership
        /// state the allowance must refuse (nobody, another process, shared, unreadable, exited, a reused pid) without a
        /// socket or a real process.</summary>
        private sealed class FakeListenerOwnership : IListenerOwnership
        {
            private readonly Dictionary<int, List<int>> _owners = new Dictionary<int, List<int>>();
            private readonly HashSet<int> _unreadable = new HashSet<int>();
            private readonly Dictionary<int, long> _alive = new Dictionary<int, long>();

            internal void Listen(int port, int pid)
            {
                List<int> owners;
                if (!_owners.TryGetValue(port, out owners)) _owners[port] = owners = new List<int>();
                owners.Add(pid);
            }

            internal void Unreadable(int port) { _unreadable.Add(port); }

            internal void Alive(int pid, long created) { _alive[pid] = created; }

            public bool TryLoopbackListenerOwners(int port, out List<int> owners)
            {
                owners = null;
                if (_unreadable.Contains(port)) return false;
                List<int> listed;
                owners = _owners.TryGetValue(port, out listed) ? new List<int>(listed) : new List<int>();
                return true;
            }

            public long? LiveCreationFileTime(int pid)
            {
                long created;
                return _alive.TryGetValue(pid, out created) ? created : (long?)null;
            }
        }
    }
}
