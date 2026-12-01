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
    /// started itself (docs/agentflow/agentflow_card_queue_check.py) has no in-process server to register, so it names the
    /// browser's listener in that variable: <c>port:pid:creation</c>, the pid of the process it launched and that
    /// process's creation time. A port number alone proves nothing about who listens on it (Codex B's review), so a named
    /// port is admitted, on 127.0.0.1 only, only while, at that very connection, the named process is alive with that
    /// creation time and is the only owner of the port's listener (<see cref="IListenerOwnership"/>; GetExtendedTcpTable and
    /// GetProcessTimes). Whatever is listed, VS Code's default port and every port a real argv.json names (each of
    /// <see cref="VsCodeSetup.CandidatePaths"/> that exists) are never admitted, because those are the owner's editor; a
    /// malformed record, or an argv.json that exists and cannot be read or told, admits nothing at all. Read once per
    /// process, only under the guard, and the module logs "CDP test-port allowance in effect: ..." at Init whenever the
    /// variable is set.
    /// </summary>
    internal static class CdpGuard
    {
        internal const string NoRealInputVariable = "DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT";
        internal const string TestPortsVariable = "DESKTOP_AI_COMPANION_AGENTFLOW_CDP_TEST_PORTS";
        internal const string WhatProbe = "a TCP probe";

        private static readonly object Gate = new object();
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

        internal static string Key(IPAddress address, int port)
        {
            return address + "|" + port.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// THE admission state every transport consults: CdpApprover.HttpGet, CdpSession and VsCodeSetup.Probe ask it
        /// through <see cref="Admits"/> and <see cref="AdmitsPort"/>, and nothing else does. Its registry holds only real
        /// in-process listeners (FakeCdpServer), and its allowance is read from the environment. The self-test's
        /// predicate-only cases never touch it: they build their own scope (<see cref="CdpAdmission.ForSelfTest"/>), so a
        /// synthetic endpoint or allowance they publish is invisible to every transport, before disposal as after.
        /// </summary>
        internal static readonly CdpAdmission Shared = new CdpAdmission(
            new Dictionary<string, int>(StringComparer.Ordinal), () => Active,
            () => Environment.GetEnvironmentVariable(TestPortsVariable), null, WindowsListenerOwnership.Instance);

        /// <summary>A real in-process test server is listening on <paramref name="address"/>:<paramref name="port"/>.</summary>
        internal static void Register(IPAddress address, int port) { Shared.Register(address, port); }

        /// <summary>The real server that registered <paramref name="address"/>:<paramref name="port"/> has stopped.</summary>
        internal static void Unregister(IPAddress address, int port) { Shared.Unregister(address, port); }

        /// <summary>The transports' own answer for <paramref name="url"/>, read with no side effect. The guard off, true.</summary>
        internal static bool WouldAdmit(string url) { return Shared.WouldAdmit(url); }

        /// <summary>The transports' own answer for 127.0.0.1:<paramref name="port"/>, read with no side effect.</summary>
        internal static bool WouldAdmitPort(int port) { return Shared.WouldAdmitPort(port); }

        /// <summary>The listeners the transports' allowance names, after the exclusions (ownership is checked per connection).</summary>
        internal static List<TestListener> AllowanceInEffect { get { return Shared.AllowanceInEffect; } }

        /// <summary>
        /// The listeners <paramref name="listed"/> names (comma, semicolon or space separated records
        /// <c>port:pid:creation</c>, the creation time a FILETIME in UTC, as the harness that launched the process reads
        /// it) that may be admitted: never VS Code's default port, never one of <paramref name="realArgvPorts"/>, and
        /// nothing at all when <paramref name="realArgvPorts"/> is null (an argv.json that exists and cannot be told) or
        /// when ANY record is malformed, because a list that is partly garbage was not written by the harness it claims.
        /// Being named here admits nothing by itself: <see cref="CdpAdmission.Decide"/> also requires, at every
        /// connection, that the named process is alive with that creation time and is the only owner of the listener.
        /// </summary>
        internal static List<TestListener> ParseTestListeners(string listed, ICollection<int> realArgvPorts)
        {
            var allowed = new List<TestListener>();
            if (string.IsNullOrWhiteSpace(listed) || realArgvPorts == null) return allowed;
            foreach (string entry in listed.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] fields = entry.Split(':');
                int port, pid;
                long created;
                if (fields.Length != 3
                    || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out port)
                    || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out pid)
                    || !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out created)
                    || port <= 0 || port > 65535 || pid <= 0 || created <= 0)
                    return new List<TestListener>();   // one malformed record refuses them all
                // The owner's editor, whatever a run lists.
                if (port == VsCodeSetup.DefaultPort) continue;
                if (realArgvPorts.Contains(port)) continue;
                if (allowed.Exists(listener => listener.Port == port)) return new List<TestListener>();   // one port, two claims
                allowed.Add(new TestListener(port, pid, created));
            }
            allowed.Sort((a, b) => a.Port.CompareTo(b.Port));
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
        internal static string AllowanceLine(string listed, List<TestListener> inEffect)
        {
            var parts = new List<string>();
            var owners = new List<string>();
            foreach (TestListener listener in inEffect)
            {
                parts.Add(listener.Port.ToString(CultureInfo.InvariantCulture));
                owners.Add(listener.Port.ToString(CultureInfo.InvariantCulture) + " by pid "
                           + listener.Pid.ToString(CultureInfo.InvariantCulture));
            }
            return "CDP test-port allowance in effect: " + (parts.Count > 0 ? string.Join(", ", parts.ToArray()) : "none")
                   + " (" + TestPortsVariable + " lists \"" + (listed ?? "").Trim() + "\"; each port is admitted only while "
                   + "the process named for it is alive with the creation time named and is the only owner of its listener"
                   + (owners.Count > 0 ? " (" + string.Join(", ", owners.ToArray()) + ")" : "")
                   + "; VS Code's default " + VsCodeSetup.DefaultPort.ToString(CultureInfo.InvariantCulture)
                   + " and every port a real argv.json names are never admitted, and a malformed record or an argv.json "
                   + "that cannot be told admits none)";
        }

        /// <summary>The line Init logs under the guard when a test-port allowance is listed, or null when none is.</summary>
        internal static string AllowanceReport() { return Shared.AllowanceReport(); }

        /// <summary>
        /// The wire's question, asked by CdpApprover.HttpGet and CdpSession before they open anything. True outside the
        /// guard, at once. Under it, true only for what <see cref="Shared"/> admits; anything else is refused, and the
        /// first refusal of each port is logged (<see cref="AttachLog"/>).
        /// </summary>
        internal static bool Admits(string url, string what)
        {
            if (!Active) return true;
            int port;
            IPAddress address;
            Parse(url, out port, out address);
            if (Shared.Decide(port, address)) return true;
            Refused(port, IPAddress.Loopback.Equals(address), what);
            return false;
        }

        /// <summary><see cref="Admits"/> for a connection to 127.0.0.1:<paramref name="port"/> (VsCodeSetup.Probe).</summary>
        internal static bool AdmitsPort(int port, string what)
        {
            if (!Active) return true;
            if (Shared.Decide(port, IPAddress.Loopback)) return true;
            Refused(port, true, what);
            return false;
        }

        /// <summary>The URL's port, and its host as an IP ADDRESS, or null when the host is a name or the URL does not
        /// parse.</summary>
        internal static void Parse(string url, out int port, out IPAddress address)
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

    /// <summary>One listener the test-port allowance names: its port, and the process the harness launched to own it,
    /// told apart from any later process with the same pid by its creation time (FILETIME, UTC).</summary>
    internal sealed class TestListener
    {
        internal readonly int Port;
        internal readonly int Pid;
        internal readonly long CreationFileTime;

        internal TestListener(int port, int pid, long creationFileTime)
        {
            Port = port;
            Pid = pid;
            CreationFileTime = creationFileTime;
        }
    }

    /// <summary>
    /// One admission scope: a registry of endpoints, an allowance, and whether the guard is on. <see cref="CdpGuard.Shared"/>
    /// is the one the transports consult. Every other instance is a self-test's own (<see cref="ForSelfTest"/>): it shares
    /// nothing with Shared, so a predicate case can publish a synthetic endpoint or allowance and assert on it while no
    /// transport can see either.
    /// </summary>
    internal sealed class CdpAdmission
    {
        private readonly object _gate = new object();
        // "address|port" -> how many live servers registered it. The ADDRESS is part of the key: a fake listens on one
        // loopback address (FakeCdpServer: 127.0.0.1), and the same port on another loopback address (::1, 127.0.0.2, a
        // host name) is a different listener nobody registered. Counted, so two registrations of one endpoint cannot
        // unregister each other.
        internal readonly Dictionary<string, int> Registry;
        private readonly Func<bool> _active;
        private readonly Func<string> _readListed;
        private readonly IListenerOwnership _ownership;
        private List<TestListener> _allowance;

        internal CdpAdmission(Dictionary<string, int> registry, Func<bool> active, Func<string> readListed,
                              List<TestListener> allowance, IListenerOwnership ownership)
        {
            Registry = registry;
            _active = active;
            _readListed = readListed;
            _allowance = allowance;
            _ownership = ownership;
        }

        /// <summary>A predicate-only self-test's own scope: a registry, an allowance and an ownership provider of its own, the
        /// guard always on. Nothing in it is visible to <see cref="CdpGuard.Shared"/>, which is all a transport ever asks.</summary>
        internal static CdpAdmission ForSelfTest(string listed, ICollection<int> realArgvPorts, IListenerOwnership ownership)
        {
            return new CdpAdmission(new Dictionary<string, int>(StringComparer.Ordinal), () => true, () => listed,
                CdpGuard.ParseTestListeners(listed, realArgvPorts), ownership);
        }

        internal void Register(IPAddress address, int port)
        {
            if (address == null) return;
            string key = CdpGuard.Key(address, port);
            lock (_gate)
            {
                int count;
                Registry.TryGetValue(key, out count);
                Registry[key] = count + 1;
            }
        }

        internal void Unregister(IPAddress address, int port)
        {
            if (address == null) return;
            string key = CdpGuard.Key(address, port);
            lock (_gate)
            {
                int count;
                if (!Registry.TryGetValue(key, out count)) return;
                if (count <= 1) Registry.Remove(key);
                else Registry[key] = count - 1;
            }
        }

        /// <summary>Whether a connection to <paramref name="url"/> may be opened, with no side effect at all: no refusal
        /// recorded, nothing logged, no socket. The guard off, always true.</summary>
        internal bool WouldAdmit(string url)
        {
            if (!_active()) return true;
            int port;
            IPAddress address;
            CdpGuard.Parse(url, out port, out address);
            return Decide(port, address);
        }

        /// <summary>The port-only form of <see cref="WouldAdmit"/>, for a connection to 127.0.0.1.</summary>
        internal bool WouldAdmitPort(int port)
        {
            if (!_active()) return true;
            return Decide(port, IPAddress.Loopback);
        }

        /// <summary>The decision under the guard: a registered endpoint, matched on its exact address; or 127.0.0.1 on a port
        /// the allowance names, while its listener is provably the named process's (<see cref="OwnedByNamedProcess"/>).
        /// Never a host NAME: what "localhost" resolves to is not this decision's to guess.</summary>
        internal bool Decide(int port, IPAddress address)
        {
            if (address == null || !IPAddress.IsLoopback(address)) return false;
            lock (_gate)
                if (Registry.ContainsKey(CdpGuard.Key(address, port))) return true;
            if (!address.Equals(IPAddress.Loopback)) return false;
            TestListener listener = AllowanceInEffect.Find(entry => entry.Port == port);
            return listener != null && OwnedByNamedProcess(listener);
        }

        /// <summary>
        /// Positive evidence, read at THIS connection, that the listener on the allowance's port belongs to the process the
        /// harness launched (Codex B's review): that process alive with the creation time the harness read when it launched
        /// it, so a pid reused after it exits is not it, and the only owner of every listener a connection to 127.0.0.1 on
        /// that port could reach. Missing, uncertain or expired evidence refuses before anything is opened.
        /// </summary>
        private bool OwnedByNamedProcess(TestListener listener)
        {
            if (_ownership == null) return false;
            List<int> owners;
            if (!_ownership.TryLoopbackListenerOwners(listener.Port, out owners) || owners == null) return false;
            if (owners.Count != 1 || owners[0] != listener.Pid) return false;   // nobody, another process, or shared
            long? created = _ownership.LiveCreationFileTime(listener.Pid);
            if (created == null || created.Value != listener.CreationFileTime) return false;   // gone, or the pid reused
            return true;
        }

        /// <summary>The listeners this scope's allowance names, after the exclusions. For Shared, read from the environment
        /// once, the first time the guard is asked about a port it has no registration for, or when Init reports it.</summary>
        internal List<TestListener> AllowanceInEffect
        {
            get
            {
                List<TestListener> chosen = Volatile.Read(ref _allowance);
                if (chosen != null) return chosen;
                string listed = _readListed();
                List<TestListener> decided = string.IsNullOrWhiteSpace(listed)
                    ? new List<TestListener>()
                    : CdpGuard.ParseTestListeners(listed, CdpGuard.RealArgvPorts(VsCodeSetup.CandidatePaths()));
                Interlocked.CompareExchange(ref _allowance, decided, null);
                return Volatile.Read(ref _allowance);
            }
        }

        /// <summary>The line Init logs under the guard when an allowance is listed, or null when none is.</summary>
        internal string AllowanceReport()
        {
            string listed = _readListed();
            if (string.IsNullOrWhiteSpace(listed)) return null;
            return CdpGuard.AllowanceLine(listed, AllowanceInEffect);
        }
    }
}
