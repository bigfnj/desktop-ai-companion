using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Threading;

namespace DesktopAICompanion.AgentFlow
{
    /// <summary>
    /// The one question every connection AgentFlow opens asks first: may this process open it at all?
    ///
    /// WHY IT EXISTS. On 2026-11-30 at 7:19 PM a self-test reached the owner's REAL editor. AgentFlow's self-tests reach
    /// their fake CDP servers only by seeding the cdpPort setting, and an unset cdpPort falls back to
    /// <see cref="VsCodeSetup.DefaultPort"/>, which is the port the owner's own VS Code listens on. A test host that dropped
    /// one post-Init seed sent the Status card's tray pause, through PauseNow, to that default port, and a working Claude
    /// Code session received a pause-and-schedule-a-resume message. Nothing in this module honoured
    /// DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT, the variable every agent run on that box sets so that no test
    /// touches the owner's session.
    ///
    /// WHAT IT DOES. With that variable reading 1 (read as <see cref="FlagSet"/> says), a connection goes only to a
    /// loopback ENDPOINT, address and port, an IN-PROCESS test server registered (<see cref="Register"/>; FakeCdpServer does it for every fake it
    /// starts). Every other port is refused before a socket exists: the HTTP GET answers nothing, the WebSocket connect
    /// throws as a connect to a closed editor does, the TCP probe reads "not listening". Each caller already treats those
    /// as "VS Code is not there", so a refusal fails closed through paths that exist. The first refusal of each port is
    /// logged, naming the port, once per process.
    ///
    /// WHERE IT SITS. In the three primitives every AgentFlow connection goes through, and nowhere else:
    /// CdpApprover.HttpGet (every /json/list and /json/version read), CdpApprover.CdpSession's constructor (every
    /// WebSocket, whatever URL /json/version handed back) and VsCodeSetup.Probe (the setup check's TCP connect). Scan,
    /// approve and press, pause, the session-limit watch, the focus guard and the status probe all reach the wire only
    /// through those, so a consumer added later is covered without knowing this class exists.
    ///
    /// OUTSIDE THE VARIABLE NOTHING CHANGES. <see cref="Admits"/> and <see cref="AdmitsPort"/> return true at once, before
    /// they parse or lock anything, so the shipped app opens the same connections it always did.
    ///
    /// The variable is read here and not through a host helper because there is none a module can reach: the host's own
    /// readers are scripts (tests\Test-ModuleSelfTests.ps1 and tests\run-gate.ps1, ".Trim() -ceq '1'") and Blinking LED's
    /// copy (BlinkingLedModule.RealInputDisabled) lives in another module's assembly, which a module may not reference. This
    /// reads it the same way: the value trimmed, then compared ordinally with "1".
    ///
    /// THE TEST-PORT ALLOWANCE (<see cref="TestPortsVariable"/>). A harness that drives the real host against a browser it
    /// started itself (docs/agentflow/agentflow_card_queue_check.py) has no in-process server to register, so it lists the
    /// browser's port in that variable. A listed port is admitted like a registered one, with two exceptions that hold
    /// whatever is listed: VS Code's default port, and every port a real argv.json names (each of
    /// <see cref="VsCodeSetup.CandidatePaths"/> that exists), are never admitted, because those are the owner's editor. An
    /// argv.json that exists and cannot be read, or whose port cannot be told, admits nothing at all: its port is unknown,
    /// so no listed port can be shown not to be it. A listed port is admitted on 127.0.0.1 only. Read once per process, only under the guard, and the module logs
    /// "CDP test-port allowance in effect: ..." at Init whenever the variable is set.
    /// </summary>
    internal static class CdpGuard
    {
        internal const string NoRealInputVariable = "DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT";
        internal const string TestPortsVariable = "DESKTOP_AI_COMPANION_AGENTFLOW_CDP_TEST_PORTS";
        internal const string WhatProbe = "a TCP probe";

        private static readonly object Gate = new object();
        // "address|port" -> how many live test servers registered it. The ADDRESS is part of the key: a fake listens on
        // one loopback address (FakeCdpServer: 127.0.0.1), and the same port on another loopback address (::1, 127.0.0.2,
        // a host name) is a different listener this process never started. Counted, so two fakes that somehow shared an
        // endpoint could not unregister each other.
        private static readonly Dictionary<string, int> Registered = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly HashSet<int> RefusalSaid = new HashSet<int>();
        private static readonly List<Action<string>> Sinks = new List<Action<string>>();
        private static readonly List<string> SaidLines = new List<string>();
        private const int SaidLinesKept = 64;

        // 0 undecided, 1 on, 2 off. Decided on first use and then kept: the environment does not change under a running
        // process, and two connections of one run must not get two answers (the same rule as Blinking LED's engine).
        private static int _environmentDecision;
        private static int _forced;

        /// <summary>Whether <paramref name="readVariable"/> asks for the guard: <see cref="NoRealInputVariable"/> trimmed
        /// equals "1". Injected so the self-test drives every answer on fakes.</summary>
        internal static bool FlagSet(Func<string, string> readVariable)
        {
            if (readVariable == null) return false;
            string value = readVariable(NoRealInputVariable);
            return value != null && value.Trim() == "1";
        }

        /// <summary>The process's own environment asked for the guard.</summary>
        internal static bool ActiveFromEnvironment
        {
            get
            {
                int decided = Volatile.Read(ref _environmentDecision);
                if (decided == 0)
                {
                    decided = FlagSet(Environment.GetEnvironmentVariable) ? 1 : 2;
                    Volatile.Write(ref _environmentDecision, decided);
                }
                return decided == 1;
            }
        }

        /// <summary>The guard is on: the environment asked for it, or a self-test forced it on to check it.</summary>
        internal static bool Active
        {
            get { return Volatile.Read(ref _forced) > 0 || ActiveFromEnvironment; }
        }

        /// <summary>Turn the guard ON for as long as the returned object is not disposed. Only ever on: nothing can turn
        /// the environment's answer off. The self-test forces it so its checks mean the same with the variable unset (CI)
        /// as with it set (an agent run).</summary>
        internal static IDisposable ForceForSelfTest()
        {
            Interlocked.Increment(ref _forced);
            return new ForceRelease();
        }

        private sealed class ForceRelease : IDisposable
        {
            private int _released;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0) Interlocked.Decrement(ref _forced);
            }
        }

        private static string Key(IPAddress address, int port)
        {
            return address + "|" + port.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>An in-process test server is listening on <paramref name="address"/>:<paramref name="port"/>, and
        /// connections to exactly that endpoint may go.</summary>
        internal static void Register(IPAddress address, int port)
        {
            if (address == null) return;
            string key = Key(address, port);
            lock (Gate)
            {
                int count;
                Registered.TryGetValue(key, out count);
                Registered[key] = count + 1;
            }
        }

        /// <summary>The server that registered <paramref name="address"/>:<paramref name="port"/> has stopped.</summary>
        internal static void Unregister(IPAddress address, int port)
        {
            if (address == null) return;
            string key = Key(address, port);
            lock (Gate)
            {
                int count;
                if (!Registered.TryGetValue(key, out count)) return;
                if (count <= 1) Registered.Remove(key);
                else Registered[key] = count - 1;
            }
        }

        /// <summary>Whether a connection to <paramref name="url"/> may be opened, answered with no side effect at all: no
        /// refusal recorded, nothing logged, no socket. The guard off, always true.</summary>
        internal static bool WouldAdmit(string url)
        {
            if (!Active) return true;
            int port;
            IPAddress address;
            Parse(url, out port, out address);
            return WouldAdmit(port, address);
        }

        /// <summary>The port-only form of <see cref="WouldAdmit(string)"/>, for a connection to 127.0.0.1.</summary>
        internal static bool WouldAdmitPort(int port)
        {
            if (!Active) return true;
            return WouldAdmit(port, IPAddress.Loopback);
        }

        /// <summary>A registered endpoint, matched on its exact address; or 127.0.0.1 on a port the allowance admits (the
        /// browsers the allowance exists for listen there). Never a host NAME: what "localhost" resolves to is not this
        /// decision's to guess.</summary>
        private static bool WouldAdmit(int port, IPAddress address)
        {
            if (address == null || !IPAddress.IsLoopback(address)) return false;
            lock (Gate)
                if (Registered.ContainsKey(Key(address, port))) return true;
            return address.Equals(IPAddress.Loopback) && AllowanceInEffect.Contains(port);
        }

        // ---- the test-port allowance ----------------------------------------------------------------------------------

        // Null until first asked, under the guard only. The self-test's override wins while it is set.
        private static List<int> _allowance;
        private static List<int> _allowanceOverride;

        /// <summary>The ports <see cref="TestPortsVariable"/> admits in this process, after the exclusions. Read once, the
        /// first time the guard is asked about a port it has no registration for, or when Init reports it.</summary>
        internal static List<int> AllowanceInEffect
        {
            get
            {
                List<int> chosen = Volatile.Read(ref _allowanceOverride);
                if (chosen != null) return chosen;
                chosen = Volatile.Read(ref _allowance);
                if (chosen != null) return chosen;
                string listed = Environment.GetEnvironmentVariable(TestPortsVariable);
                List<int> decided = string.IsNullOrWhiteSpace(listed)
                    ? new List<int>()
                    : AllowedTestPorts(listed, RealArgvPorts(VsCodeSetup.CandidatePaths()));
                Interlocked.CompareExchange(ref _allowance, decided, null);
                return Volatile.Read(ref _allowance);
            }
        }

        /// <summary>
        /// The ports <paramref name="listed"/> names (comma, semicolon or space separated) that may be admitted: never
        /// VS Code's default, never one of <paramref name="realArgvPorts"/>, and nothing at all when
        /// <paramref name="realArgvPorts"/> is null (an argv.json that exists and could not be read). Sorted, no repeats.
        /// </summary>
        internal static List<int> AllowedTestPorts(string listed, ICollection<int> realArgvPorts)
        {
            var allowed = new List<int>();
            if (string.IsNullOrWhiteSpace(listed) || realArgvPorts == null) return allowed;
            foreach (string part in listed.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int port;
                if (!int.TryParse(part.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port)) continue;
                if (port <= 0 || port > 65535) continue;
                // The owner's editor, whatever a run lists.
                if (port == VsCodeSetup.DefaultPort) continue;
                if (realArgvPorts.Contains(port)) continue;
                if (!allowed.Contains(port)) allowed.Add(port);
            }
            allowed.Sort();
            return allowed;
        }

        /// <summary>Every port the argv.json files at <paramref name="candidates"/> name, read-only.</summary>
        internal static List<int> RealArgvPorts(IEnumerable<string> candidates)
        {
            return RealArgvPorts(candidates, File.ReadAllText);
        }

        /// <summary>
        /// Every port the files at <paramref name="candidates"/> name, read through <paramref name="read"/> (injected, so the
        /// self-test drives every outcome with no real file); null when any one of them cannot be told, which
        /// <see cref="AllowedTestPorts"/> takes as "admit nothing".
        ///
        /// OPENED, NOT ASKED ABOUT. File.Exists answers false for a file that exists and cannot be read, which would make an
        /// editor configuration nobody may read look absent, and its port not excluded. Only a missing file or a missing
        /// folder is absent; every other failure leaves the port unknown. A file that reads but whose port cannot be told
        /// (<see cref="VsCodeSetup.TryReadPortStrict"/>) is unknown too; one that names no port at all is not.
        /// </summary>
        internal static List<int> RealArgvPorts(IEnumerable<string> candidates, Func<string, string> read)
        {
            var ports = new List<int>();
            if (candidates == null) return ports;
            if (read == null) return null;
            foreach (string candidate in candidates)
            {
                string text;
                try { text = read(candidate); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                catch (Exception) { return null; }
                int port;
                if (!VsCodeSetup.TryReadPortStrict(text, out port)) return null;
                if (port > 0 && !ports.Contains(port)) ports.Add(port);
            }
            return ports;
        }

        /// <summary>The line Init logs when <see cref="TestPortsVariable"/> is set under the guard: what is in effect, and
        /// what was listed and not taken.</summary>
        internal static string AllowanceLine(string listed, List<int> inEffect)
        {
            var parts = new List<string>();
            foreach (int port in inEffect) parts.Add(port.ToString(CultureInfo.InvariantCulture));
            return "CDP test-port allowance in effect: " + (parts.Count > 0 ? string.Join(", ", parts.ToArray()) : "none")
                   + " (" + TestPortsVariable + " lists \"" + (listed ?? "").Trim() + "\"; VS Code's default "
                   + VsCodeSetup.DefaultPort.ToString(CultureInfo.InvariantCulture)
                   + " and every port a real argv.json names are never admitted, and an unreadable argv.json admits none)";
        }

        /// <summary>Self-test: the allowance <paramref name="listed"/> would give against <paramref name="realArgvPorts"/>,
        /// in effect until disposed, in place of the environment's.</summary>
        internal static IDisposable AllowForSelfTest(string listed, ICollection<int> realArgvPorts)
        {
            Volatile.Write(ref _allowanceOverrideListed, listed);
            Volatile.Write(ref _allowanceOverride, AllowedTestPorts(listed, realArgvPorts));
            return new AllowanceRelease();
        }

        private static string _allowanceOverrideListed;

        private sealed class AllowanceRelease : IDisposable
        {
            public void Dispose()
            {
                Volatile.Write(ref _allowanceOverride, null);
                Volatile.Write(ref _allowanceOverrideListed, null);
            }
        }

        /// <summary>The line Init logs under the guard when a test-port allowance is listed, or null when none is.</summary>
        internal static string AllowanceReport()
        {
            string listed = Volatile.Read(ref _allowanceOverride) != null
                ? Volatile.Read(ref _allowanceOverrideListed)
                : Environment.GetEnvironmentVariable(TestPortsVariable);
            if (string.IsNullOrWhiteSpace(listed)) return null;
            return AllowanceLine(listed, AllowanceInEffect);
        }

        /// <summary>
        /// The wire's question, asked by CdpApprover.HttpGet and CdpSession before they open anything. True outside the
        /// guard, at once. Under it, true only for a loopback port an in-process test server registered; anything else is
        /// refused, and the first refusal of each port is logged (<see cref="AttachLog"/>).
        /// </summary>
        internal static bool Admits(string url, string what)
        {
            if (!Active) return true;
            int port;
            IPAddress address;
            Parse(url, out port, out address);
            if (WouldAdmit(port, address)) return true;
            Refused(port, IPAddress.Loopback.Equals(address), what);
            return false;
        }

        /// <summary><see cref="Admits"/> for a connection to 127.0.0.1:<paramref name="port"/> (VsCodeSetup.Probe).</summary>
        internal static bool AdmitsPort(int port, string what)
        {
            if (!Active) return true;
            if (WouldAdmit(port, IPAddress.Loopback)) return true;
            Refused(port, true, what);
            return false;
        }

        /// <summary>The URL's port, and its host as an IP ADDRESS, or null when the host is a name or the URL does not
        /// parse.</summary>
        private static void Parse(string url, out int port, out IPAddress address)
        {
            port = -1;
            address = null;
            Uri uri;
            if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out uri)) return;
            port = uri.Port;
            IPAddress parsed;
            if ((uri.HostNameType == UriHostNameType.IPv4 || uri.HostNameType == UriHostNameType.IPv6)
                && IPAddress.TryParse(uri.DnsSafeHost, out parsed))
                address = parsed;
        }

        /// <summary>The line a refusal of <paramref name="port"/> logs. Names the port, and says what an unset cdpPort became
        /// when that is what the port is.</summary>
        internal static string RefusalLine(int port, bool atLoopbackAddress, string what)
        {
            string at = port.ToString(CultureInfo.InvariantCulture);
            string line = "refused a CDP connection to port " + at + " (" + (what ?? "a connection") + "): "
                          + NoRealInputVariable + "=1 allows only endpoints an in-process test server registered or the "
                          + "test-port allowance admits"
                          + (atLoopbackAddress ? "" : ", and this address is not the 127.0.0.1 they listen on")
                          + ", so nothing was sent";
            if (Volatile.Read(ref _forced) > 0 && !ActiveFromEnvironment) line += " (the guard is forced on by a self-test)";
            if (port == VsCodeSetup.DefaultPort && string.Equals(what, WhatProbe, StringComparison.Ordinal))
                line += ". " + at + " is VS Code's default debugging port: the setup check probes the port argv.json names "
                        + "(or the default), and under this guard reads it as not listening";
            else if (port == VsCodeSetup.DefaultPort)
                line += ". " + at + " is VS Code's default debugging port, the one an unset cdpPort falls back to, so a test "
                        + "that meant its own fake server lost its cdpPort seed";
            else if (port == 0)
                line += ". Port 0 is no port: under this guard an unset cdpPort connects to nothing instead of falling back "
                        + "to VS Code's default " + VsCodeSetup.DefaultPort.ToString(CultureInfo.InvariantCulture);
            return line + ". Said once per port.";
        }

        private static void Refused(int port, bool atLoopbackAddress, string what)
        {
            string line;
            Action<string>[] sinks;
            lock (Gate)
            {
                if (!RefusalSaid.Add(port)) return;
                line = RefusalLine(port, atLoopbackAddress, what);
                if (SaidLines.Count < SaidLinesKept) SaidLines.Add(line);
                sinks = Sinks.ToArray();
            }
            foreach (Action<string> sink in sinks)
            {
                try { sink(line); }
                catch (Exception) { }
            }
        }

        /// <summary>Send refusal lines to <paramref name="sink"/> (a module instance's log) until <see cref="DetachLog"/>.</summary>
        internal static void AttachLog(Action<string> sink)
        {
            if (sink == null) return;
            lock (Gate) Sinks.Add(sink);
        }

        internal static void DetachLog(Action<string> sink)
        {
            if (sink == null) return;
            lock (Gate) Sinks.Remove(sink);
        }

        /// <summary>Every refusal line said so far in this process (the first <see cref="SaidLinesKept"/>), for the
        /// self-test.</summary>
        internal static List<string> SaidLinesForSelfTest
        {
            get { lock (Gate) return new List<string>(SaidLines); }
        }
    }
}
