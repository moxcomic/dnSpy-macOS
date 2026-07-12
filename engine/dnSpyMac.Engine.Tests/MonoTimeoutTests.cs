using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using dnlib.DotNet;
using Mono.Debugger.Soft;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// The Mono half of the deadlock fix, proven against a real target. Two wedges, because ONE CANNOT MODEL THE OTHER:
///
/// 1. SIGSTOP (A_wedged_target_times_out_instead_of_blocking_forever) freezes the debuggee: the process stays
///    resident and its socket stays open, but the SDB agent never answers again. That is exactly the case
///    `disconnected_check()` CANNOT catch — and the case that used to block an SDB read forever inside RpcApi's
///    process-wide semaphore, freezing the whole engine rather than just the debugger. It drives the vendored patch
///    (VirtualMachine.SetReplyTimeout) DIRECTLY, so two of the three patched waits are executed: ThreadMirror.GetFrames
///    (the async-callback WaitAny) and Connection.SendReceive (the monitor wait). VirtualMachine.GetThreads' WaitAny is
///    the same shape as GetFrames' and is patched identically, but cannot be forced to time out here: it is served from
///    `threadCache` after the first (healthy) call.
///
/// 2. A one-directional TCP PROXY (A_wedged_connection_does_not_kill_the_event_pump) wedges the CONNECTION instead of
///    the process, so the target stays ALIVE and keeps firing events at us while our requests reach nobody. That is the
///    only way to reach the event pump: the pump only makes wire calls while HANDLING an event, and a SIGSTOPped
///    process can never hit a breakpoint. It exercises MonoDebugSession.SafeThreadId — the guard that keeps a
///    TimeoutException on the pump thread from killing the pump silently and leaving the session permanently deaf.
public class MonoTimeoutTests
{
    private static string? Which(string tool)
        => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
           .Select(d => string.IsNullOrEmpty(d) ? null : Path.Combine(d, tool))
           .FirstOrDefault(p => p != null && File.Exists(p));

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start(); int port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return port;
    }

    // Poll a condition, sleeping 50ms between tries. Ceilings are deliberately generous: every wait below is on a
    // real mono target, and the claim under test is always BOUNDED/ALIVE, never FAST.
    private static bool Spin(Func<bool> cond, int iters = 100)
    {
        for (int i = 0; i < iters; i++) { if (cond()) return true; Thread.Sleep(50); }
        return cond();
    }

    // macOS/BSD signal numbers. This repo is macOS-only; Linux differs (SIGSTOP=19, SIGCONT=18), so if this test
    // is ever ported, these must be conditioned on the platform.
    private const int SIGSTOP = 17;
    private const int SIGCONT = 19;

    // Signal the target with kill(2) DIRECTLY — deliberately NOT `Process.Start("/bin/kill", …) + WaitForExit()`.
    // That spawns a CHILD process, and .NET's Unix child-reaping then makes WaitForExit() on that child block
    // INDEFINITELY as soon as a SIBLING child (our mono target) is stopped: the SIGSTOP itself lands (the target
    // really does go to state T), but the helper never returns, so the test hangs BEFORE it reaches a single
    // assertion below — a wedge test that wedges the test runner instead of the target. Measured twice while
    // developing this: 656 s and 176 s inside that helper, released only when the stopped child was resumed.
    // kill(2) spawns nothing and returns in ~1 ms.
    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    // Send `sig` and ASSERT it landed. BOTH signals are checked, not just the STOP: an ignored SIGCONT failure (e.g.
    // ESRCH, because the target already exited) would leave the target frozen, and the healed-connection assertion
    // after it would then fail with a message about a TIMEOUT — sending the next reader after the wrong bug entirely.
    private static void Signal(Process target, int sig, string what)
    {
        int rc = kill(target.Id, sig);
        // errno is read IMMEDIATELY after the P/Invoke — that is what SetLastError=true on the declaration captures,
        // and any intervening call could overwrite it.
        Assert.True(rc == 0, $"{what}: kill(pid={target.Id}, sig={sig}) returned {rc}, errno={Marshal.GetLastPInvokeError()}");
    }

    [Fact]
    public void A_wedged_target_times_out_instead_of_blocking_forever()
    {
        var mono = Which("mono"); var mcs = Which("mcs");
        if (LiveTarget.Missing(("mono", mono), ("mcs", mcs))) return;

        var dir = Path.Combine(Path.GetTempPath(), "dnspy-wedge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var src = Path.Combine(dir, "Debuggee.cs");
        var exe = Path.Combine(dir, "Debuggee.exe");
        File.WriteAllText(src, """
            using System.Threading;
            static class Debuggee {
                static void Main() {
                    while (true) { Thread.Sleep(50); }
                }
            }
            """);

        Process? target = null;
        VirtualMachine? vm = null;
        try
        {
            var compile = Process.Start(new ProcessStartInfo(mcs!, $"-debug -out:\"{exe}\" \"{src}\"") { UseShellExecute = false })!;
            Assert.True(compile.WaitForExit(60_000) && compile.ExitCode == 0, "mcs failed");

            int port = FreePort();
            target = Process.Start(new ProcessStartInfo(mono!,
                $"--debugger-agent=transport=dt_socket,server=y,suspend=y,address=127.0.0.1:{port} \"{exe}\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;

            for (int k = 0; k < 60 && vm == null; k++)
            {
                try { vm = VirtualMachineManager.Connect(new IPEndPoint(IPAddress.Loopback, port)); }
                catch { Thread.Sleep(100); }
            }
            Assert.NotNull(vm);

            // Healthy round-trip FIRST, still at the library's default (infinite) bound — so a slow first command
            // on a cold VM can never make this test flake. That the bound is invisible when healthy is proven at
            // the production 10 s by the live Mono suite, not by racing a 700 ms clock here.
            var threads = vm!.GetThreads();
            Assert.NotEmpty(threads);

            vm.SetReplyTimeout(700);   // production is 10_000 (MonoDebugSession's ctor); short here to stay quick

            // WEDGE IT: alive, socket open, never answers again.
            Signal(target, SIGSTOP, "wedge the target");

            var sw = Stopwatch.StartNew();
            // ThreadMirror.GetFrames — the async-callback WaitAny. First fetch for this ThreadMirror, so it really
            // does go to the wire (a cached fetch would return instantly and prove nothing).
            Assert.Throws<TimeoutException>(() => threads[0].GetFrames());
            // Connection.SendReceive — the monitor wait. An empty result would be fine; we assert on the throw.
            Assert.Throws<TimeoutException>(() => vm.GetTypes("Debuggee", false));
            sw.Stop();

            // Two bounded waits at 700 ms each. Generous ceiling: the claim is BOUNDED, not fast. Before the patch
            // the first line above never returned — and it would have been holding the engine's RPC semaphore.
            Assert.True(sw.ElapsedMilliseconds < 5_000,
                $"the wedged reads took {sw.ElapsedMilliseconds} ms — a bound is not holding");

            // UN-WEDGE: the connection heals — a timeout must not corrupt it (the only residue is one stale entry
            // in reply_packets, which is the documented accepted minor). A generous bound for the healed call, so
            // this assertion is about CORRECTNESS, not about winning a race with a just-resumed process.
            Signal(target, SIGCONT, "un-wedge the target");
            vm.SetReplyTimeout(5_000);
            vm.GetTypes("Debuggee", false);   // must not throw
        }
        finally
        {
            if (target is { HasExited: false })
            {
                // Best-effort, and deliberately NOT asserted like the two above: by here the target may legitimately
                // be gone, and a throwing cleanup would mask the real failure.
                try { kill(target.Id, SIGCONT); } catch { }   // never leave a STOPPED process behind
                try { target.Kill(true); } catch { }
            }
            try { vm?.Detach(); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// The SDB EVENT PUMP against a wedged connection: it must SURVIVE, and degrade honestly.
    ///
    /// The pump makes WIRE CALLS while handling a breakpoint/step event — `Event.Thread` issues Object_GetInfo on a
    /// cache miss, and `ThreadMirror.ThreadId` issues Thread_GetId. Now that Attach bounds every reply, a target that
    /// is alive but silent makes those throw TimeoutException ON THE PUMP THREAD. Reaching the pump's outer `catch { }`
    /// would kill the pump SILENTLY — no state transition at all — leaving the session permanently deaf: never Paused,
    /// Running or Exited again, even after the target recovers. MonoDebugSession.SafeThreadId is the guard; this is the
    /// test that makes deleting it go red.
    ///
    /// WHY A PROXY AND NOT SIGSTOP: a SIGSTOPped process can never HIT A BREAKPOINT, and without an event the pump
    /// never makes a wire call — so the sibling test above cannot reach this code path at all. Wedging the CONNECTION
    /// in ONE DIRECTION keeps the target running and firing events while our requests reach nobody.
    ///
    /// WHY THE WEDGED HIT MUST BE THE VM'S FIRST-EVER THREAD RESOLUTION — the subtlety that decides whether this test
    /// is real or decorative: BOTH halves of `e.Thread.ThreadId` CACHE. `Event.Thread` → VirtualMachine.GetThread →
    /// GetObject, which only issues Object_GetInfo on a MISS of the `objects` dictionary (never evicted —
    /// InvalidateThreadCache only drops `threadCache`), and ThreadMirror.ThreadId memoises `thread_id` after its first
    /// Thread_GetId. A breakpoint hit on a thread the debugger has ALREADY resolved therefore makes NO WIRE CALL AT
    /// ALL, throws nothing, and would pass with the guard deleted. Hence: no Threads() call and no earlier breakpoint
    /// hit before the wedge — the target is held at a file gate until the wedge is armed.
    [Fact]
    public void A_wedged_connection_does_not_kill_the_event_pump()
    {
        var mono = Which("mono"); var mcs = Which("mcs");
        if (LiveTarget.Missing(("mono", mono), ("mcs", mcs))) return;

        var dir = Path.Combine(Path.GetTempPath(), "dnspy-pump-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var src = Path.Combine(dir, "Debuggee.cs");
        var exe = Path.Combine(dir, "Debuggee.exe");
        var gate = Path.Combine(dir, "go");   // created by the test to release the target into Work()
        File.WriteAllText(src, """
            using System.Threading;
            static class Debuggee {
                static int Work(int a) {
                    int x = a;
                    x = x + 1;
                    return x;
                }
                static void Main(string[] args) {
                    string gate = args[0];
                    // Warm EVERY type the code after the announcement will touch (Thread, Console, File). Once the
                    // proxy is wedged, a TypeLoadEvent would park the pump's auto-resume and freeze the target — and
                    // the test would then hang for a reason that has nothing to do with the guard under test.
                    Thread.Sleep(1);
                    System.IO.File.Exists(gate);
                    System.Console.Out.WriteLine("WARMUP");
                    System.Console.Out.Flush();
                    // Attached, type loaded, pump idle. Announce that, then HOLD here until the test has bound the
                    // breakpoint and wedged the proxy: a gate, not a sleep, so nothing below is a race.
                    System.Console.Out.WriteLine("RUNNING");
                    System.Console.Out.Flush();
                    while (!System.IO.File.Exists(gate)) Thread.Sleep(20);
                    int t = 0;
                    while (true) { t = Work(t); Thread.Sleep(200); }
                }
            }
            """);

        Process? target = null;
        MonoDebugSession? session = null;
        WedgeProxy? proxy = null;
        var stdout = new StringBuilder();
        var states = new List<(DebugState state, long? tid)>();   // every transition the pump published, in order
        string Out() { lock (stdout) return stdout.ToString(); }
        (DebugState state, long? tid)[] Paused()
        {
            lock (states) return states.Where(s => s.state == DebugState.Paused).ToArray();
        }

        try
        {
            var compile = Process.Start(new ProcessStartInfo(mcs!, $"-debug -out:\"{exe}\" \"{src}\"") { UseShellExecute = false })!;
            Assert.True(compile.WaitForExit(60_000) && compile.ExitCode == 0, "mcs failed");

            var ws = new Workspace();
            var module = ModuleDefMD.Load(exe);
            var i = ws.Add(module);
            var decompile = new DecompileService(ws);
            var work = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Work");
            var typeNodeId = NodeId.Type(i, work.DeclaringType.MDToken.Raw);
            int workLine = decompile.Decompile(typeNodeId, "csharp").Members
                .First(m => m.Id == NodeId.Member(i, work.MDToken.Raw)).Line;
            Assert.True(workLine > 0, "Work() did not decompile to a line");
            int bpLine = 0;
            for (int line = workLine + 1; line < workLine + 8; line++)
                if (decompile.LineToLocation(typeNodeId, line) is not null) { bpLine = line; break; }
            Assert.True(bpLine > 0, "no mappable line found in Work()");

            int agentPort = FreePort();
            var psi = new ProcessStartInfo(mono!,
                $"--debugger-agent=transport=dt_socket,server=y,suspend=y,address=127.0.0.1:{agentPort} \"{exe}\" \"{gate}\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            target = Process.Start(psi)!;
            void Sink(object _, DataReceivedEventArgs e) { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); }
            target.OutputDataReceived += Sink; target.ErrorDataReceived += Sink;
            target.BeginOutputReadLine(); target.BeginErrorReadLine();

            // The engine talks to the PROXY, the proxy talks to the agent.
            proxy = new WedgeProxy(agentPort);

            // 700 ms, not the production 10 s — the whole reason the ctor seam exists: the wedged wire read below would
            // otherwise idle for 10 s (and the pump would be handling a stale event by the time this test moved on).
            session = new MonoDebugSession(700);
            session.StateChanged += (s, tid) => { lock (states) states.Add((s, tid)); };
            var svc = new DebugService(ws, () => session, decompile);
            AttachResult attach = new(false, "not attempted");
            for (int k = 0; k < 60; k++) { attach = svc.Attach("127.0.0.1", proxy.Port); if (attach.Ok) break; Thread.Sleep(100); }
            Assert.True(attach.Ok, $"attach failed: {attach.Error}\n--- mono ---\n{Out()}");

            // Wait for the target to ANNOUNCE that it is past its type load and executing Main. That one line makes
            // everything below deterministic: the breakpoint will bind SYNCHRONOUSLY (its type is loaded), and the pump
            // is idle in GetNextEventSet() with no wire call in flight — so arming the wedge cannot park the pump's own
            // post-TypeLoad vm.Resume() and freeze the target before it ever reaches Work().
            Assert.True(Spin(() => Out().Contains("RUNNING"), 300), $"target never reached Main\n--- mono ---\n{Out()}");

            var bp = svc.SetBreakpoint(typeNodeId, bpLine);
            Assert.True(bp.ResolvedLine > 0, $"breakpoint did not resolve a line (bpLine={bpLine})");
            Assert.True(bp.Bound, $"breakpoint did not bind\n--- mono ---\n{Out()}");
            // Nothing has hit yet, and nothing has enumerated the threads: the ThreadMirror cache is COLD, which is the
            // only condition under which the pump's Event.Thread actually goes to the wire. See the class remarks.
            Assert.Empty(Paused());

            // WEDGE THE CONNECTION: from here our requests reach nobody, while the agent's events still reach us.
            proxy.Wedged = true;
            File.WriteAllText(gate, "go");   // ...and release the target into Work(), so the breakpoint hits WEDGED

            // THE ASSERTION THIS TEST EXISTS FOR. The BreakpointEvent still arrives (agent → client is never wedged), the
            // pump wakes, and its Event.Thread → Object_GetInfo goes out and is never answered → TimeoutException ON THE
            // PUMP THREAD → SafeThreadId swallows it and the pump publishes Paused anyway. DELETE THAT GUARD and the
            // exception reaches the pump's outer `catch { }`: the pump thread dies silently, no state is ever published
            // again, and this Spin times out — as does every assertion below it.
            Assert.True(Spin(() => Paused().Length > 0, 400),
                $"the pump published no Paused for the wedged breakpoint hit — it died silently (state={session.State})\n--- mono ---\n{Out()}");
            // Degraded HONESTLY: the event is TRUE (the agent really has suspended the target for this breakpoint), only
            // the thread's identity is unknown — so a null id, never a fabricated one, and never the raw SDB object id.
            Assert.Null(Paused()[0].tid);
            Assert.Equal(DebugState.Paused, session.State);

            // UN-WEDGE: the parked requests flush, the agent answers, the connection heals.
            proxy.Wedged = false;

            // ...and the session is STILL FULLY ALIVE — which is the entire point of keeping the pump breathing. Real
            // wire reads, real data: a dead pump would have left these empty (Threads/CallStack catch → return empty).
            var threads = svc.Threads().Threads;
            Assert.NotEmpty(threads);
            var hits = threads.SelectMany(t => svc.CallStack(t.Id).Frames.Where(f => f.Method == "Work")).ToArray();
            Assert.True(hits.Length > 0, $"healed, but no Work() frame in any call stack\n--- mono ---\n{Out()}");
            Assert.Equal(bp.ResolvedLine, hits[0].Line);   // stopped exactly where the breakpoint was set

            // AND STILL PUMPING. Resume, and the NEXT hit is published with a REAL thread id. A dead pump publishes
            // nothing at all, so this is the proof that the swallowed TimeoutException cost us the id and nothing else.
            session.Resume();
            Assert.True(Spin(() => Paused().Length > 1, 400),
                $"the pump did not publish the next breakpoint hit — it is no longer pumping\n--- mono ---\n{Out()}");
            long? healedTid = Paused()[1].tid;
            Assert.NotNull(healedTid);
            Assert.Contains(threads, t => t.Id == healedTid);

            session.Detach();
        }
        finally
        {
            if (proxy is not null) proxy.Wedged = false;   // never tear down THROUGH a wedged connection
            try { session?.Dispose(); } catch { }
            try { proxy?.Dispose(); } catch { }
            try { target?.Kill(true); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// A TCP man-in-the-middle between the engine's SDB client and the mono agent, wedgeable in ONE DIRECTION:
    ///
    ///   agent → client   ALWAYS forwarded   → the target keeps running and its BreakpointEvent still reaches the pump.
    ///   client → agent   forwarded until Wedged, then PARKED → the pump's requests reach nobody, so no reply can ever
    ///                    come back and the vendored bound fires TimeoutException on the pump thread. "Alive but silent".
    ///
    /// PARKED, NOT DROPPED: the bytes are held IN ORDER and flushed on un-wedge, so the SDB framing stays intact and the
    /// connection heals — exactly what SIGCONT does for the sibling test, where the requests simply sit unread in the
    /// stopped target's socket buffer. Dropping them mid-packet would desync the agent's framing forever.
    private sealed class WedgeProxy : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly int _agentPort;
        private readonly List<Thread> _threads = new();
        private readonly List<Socket> _sockets = new();   // everything we open; all closed in Dispose
        private volatile bool _stop;
        private volatile bool _wedged;

        public int Port { get; }
        public bool Wedged { get => _wedged; set => _wedged = value; }

        public WedgeProxy(int agentPort)
        {
            _agentPort = agentPort;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Spawn(Accept);
        }

        private void Spawn(Action body)
        {
            var t = new Thread(() => { try { body(); } catch { /* sockets closed on teardown */ } })
            { IsBackground = true, Name = "wedge-proxy" };
            lock (_threads) _threads.Add(t);
            t.Start();
        }

        private void Accept()
        {
            while (!_stop)
            {
                var client = _listener.AcceptSocket();   // throws on Dispose's Stop() → the thread exits
                lock (_sockets) _sockets.Add(client);
                // Dial the agent only once a client is actually here, and retry: mono binds its agent port a moment
                // after the process starts. If the dial fails outright, CLOSE this client so its connect fails cleanly
                // and DebugService.Attach's own retry brings it back — never half-open a pipe to nowhere.
                Socket? agent = null;
                for (int k = 0; k < 60 && agent is null && !_stop; k++)
                {
                    var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    try { s.Connect(IPAddress.Loopback, _agentPort); agent = s; }
                    catch { s.Dispose(); Thread.Sleep(50); }
                }
                if (agent is null) { try { client.Close(); } catch { } continue; }
                lock (_sockets) _sockets.Add(agent);
                Spawn(() => Forward(agent, client, wedgeable: false));   // agent → client: events ALWAYS get through
                Spawn(() => Forward(client, agent, wedgeable: true));    // client → agent: parked while wedged
            }
        }

        private void Forward(Socket from, Socket to, bool wedgeable)
        {
            var buf = new byte[16 * 1024];
            while (!_stop)
            {
                int n = from.Receive(buf);
                if (n <= 0) break;   // peer closed
                while (wedgeable && _wedged && !_stop) Thread.Sleep(5);   // PARK (see the class remarks)
                if (_stop) break;
                // Loop the send: a partial Send would silently truncate an SDB packet and desync the framing — a
                // failure that would look like anything BUT the proxy.
                for (int sent = 0; sent < n; ) sent += to.Send(buf, sent, n - sent, SocketFlags.None);
            }
        }

        public void Dispose()
        {
            _stop = true;
            _wedged = false;             // release a parked forwarder so its thread can see _stop and exit
            try { _listener.Stop(); } catch { }
            lock (_sockets) foreach (var s in _sockets) { try { s.Close(); } catch { } }   // unblocks every Receive
            Thread[] ts; lock (_threads) ts = _threads.ToArray();
            foreach (var t in ts) t.Join(2_000);   // no orphan threads, no orphan sockets
        }
    }
}
