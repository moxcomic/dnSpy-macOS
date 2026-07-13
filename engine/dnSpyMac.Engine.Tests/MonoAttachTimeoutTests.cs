using System.Net;
using System.Net.Sockets;
using System.Text;
using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

/// The Mono CONNECT-HANDSHAKE bound, proven deterministically — NO mono, NO LiveTarget guard. The wedge is a plain
/// loopback TcpListener that accepts the TCP connection but never completes the DWP handshake, so it drives the two
/// parking points inside VirtualMachineManager.Connect that used to block the RPC thread — and, with it, RpcApi's
/// process-wide semaphore — FOREVER, freezing the whole engine (tree, decompile, search), not just debugging:
///
///   1. Handshake_read_that_never_arrives_is_bounded — accept, then never write a byte. The client parks in the raw
///      handshake Receive (Connection.Connect, the upstream `// FIXME: Add a timeout` read) BEFORE its receiver
///      thread starts.
///   2. Handshake_then_silence_is_bounded — accept, write the 13-byte "DWP-Handshake", then go silent. The client's
///      handshake succeeds, its SDB receiver thread starts, VM_GetVersion is sent and never answered → it parks at
///      that reply wait, where the vendored ReplyTimeoutMs is still 0 (Attach's SetReplyTimeout is reached only AFTER
///      Connect returns) so the wait is untimed. Only the worker handshake bound saves it.
///
/// Both go through DebugService with an injected short-HANDSHAKE MonoDebugSession — the layer directly above
/// session.Attach, where DebugService.Attach's catch tears down and releases the semaphore. Each asserts
/// BOUNDED-AND-FAILED (Attach returns within a generous ceiling AND reports !Ok), never a specific exception type:
/// the worker-bound path surfaces TimeoutException, but the assertion is about "did not freeze the caller".
///
/// MUTATION-VERIFIED: with Attach reverted to the synchronous `_vm = VirtualMachineManager.Connect(ep)`, BOTH facts
/// go RED — the `attach.Wait(5_000)` fails with its diagnostic (the caller hung) rather than hanging the CI job.
public class MonoAttachTimeoutTests
{
    // Drive one wedge to completion. `serverBehavior` runs on a background thread with the freshly accepted socket;
    // it defines HOW the peer stalls the handshake (never write, or write-then-silence). The attach itself runs on a
    // worker with a BOUNDED Wait, so a regression returns RED with a diagnostic instead of hanging the test run.
    private static void AssertHandshakeWedgeIsBounded(Action<Socket> serverBehavior)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Socket? accepted = null;
        var serverDone = new ManualResetEventSlim(false);
        var server = new Thread(() =>
        {
            try { accepted = listener.AcceptSocket(); serverBehavior(accepted); }
            catch { /* listener/socket closed on teardown → the thread exits */ }
            finally { serverDone.Set(); }
        })
        { IsBackground = true, Name = "handshake-wedge-listener" };
        server.Start();

        try
        {
            var ws = new Workspace();
            // Inject a short HANDSHAKE bound (300 ms) via DebugService's factory seam; keep the reply bound at the
            // production 10 s so the ONLY thing under test is the connect-handshake bound this fix adds.
            var svc = new DebugService(ws, () => new MonoDebugSession(replyTimeoutMs: 10_000, handshakeTimeoutMs: 300));

            // Run the attach on a worker with a bounded Wait so a REGRESSION (the synchronous unbounded Connect) comes
            // back as a RED assertion with a diagnostic, NOT as a hung CI job — the exact failure mode this slice keeps
            // hitting. 5 s is a generous ceiling over the 300 ms handshake bound; the healthy path is far under it.
            var attach = Task.Run(() => svc.Attach("127.0.0.1", port));
            Assert.True(attach.Wait(5_000),
                "svc.Attach did not return within the bound — the handshake wedge froze the caller (and, in production, the whole-engine RPC semaphore with it)");
            Assert.False(attach.Result.Ok, "a wedged handshake must FAIL the attach, not succeed");
        }
        finally
        {
            // Close both ends: unblocks the server thread's Receive AND unparks the abandoned Connect worker's read so
            // nothing is left resident (the worker + its SDB receiver thread are IsBackground and would die with the
            // process regardless, but tear them down cleanly here).
            try { listener.Stop(); } catch { }
            try { accepted?.Close(); } catch { }
            serverDone.Wait(2_000);
        }
    }

    // Parking point 1: the raw DWP-handshake Receive, BEFORE the SDB receiver thread starts. Accept, then never send
    // a byte — the client's handshake read has nothing to receive. Read-and-discard whatever the client sends (it
    // sends nothing until it gets the handshake, so this simply blocks until teardown closes the socket) so this
    // thread exits cleanly; the load-bearing behaviour is that we NEVER write the handshake back.
    [Fact]
    public void Handshake_read_that_never_arrives_is_bounded()
        => AssertHandshakeWedgeIsBounded(sock =>
        {
            var scratch = new byte[256];
            while (sock.Receive(scratch) > 0) { }
        });

    // Parking point 2: the VM_GetVersion reply wait, AFTER the receiver thread starts. Complete the handshake (write
    // the 13-byte "DWP-Handshake"), then read-and-discard the client's echo + its VM_GetVersion command but NEVER
    // reply — so the client parks at that reply wait, which is still untimed here (SetReplyTimeout runs only after
    // Connect returns). Blocking on Receive also lets teardown's socket close unblock this thread.
    [Fact]
    public void Handshake_then_silence_is_bounded()
        => AssertHandshakeWedgeIsBounded(sock =>
        {
            var handshake = Encoding.ASCII.GetBytes("DWP-Handshake");
            for (int sent = 0; sent < handshake.Length; )
                sent += sock.Send(handshake, sent, handshake.Length - sent, SocketFlags.None);
            var scratch = new byte[256];
            while (sock.Receive(scratch) > 0) { }
        });

    // The REFUSED-connect contract, pinned deterministically (no mono, no listener). A refused connection must
    // surface the ORIGINAL SocketException — MonoAttachIntegrationTests retries the attach with `catch (SocketException)`
    // to tolerate mono's agent-port startup latency, so an AggregateException wrapper (what Task.Wait throws on a
    // faulted worker when the unwrap is removed) silently breaks that retry and fails the live test on the port-bind
    // race. Direct MonoDebugSession.Attach — DebugService would swallow the type into AttachResult, and the TYPE is
    // exactly what regressed. MUTATION-VERIFIED: revert Attach to `if (!connect.Wait(...))` (raw AggregateException,
    // no unwrap) and this fact goes RED — Assert.Throws<SocketException> gets an AggregateException instead.
    [Fact]
    public void Attach_to_a_refused_port_surfaces_SocketException_not_AggregateException()
    {
        int closedPort = FindClosedPort();   // a port nothing listens on → connect gets RST → SocketException, fast
        var session = new MonoDebugSession(replyTimeoutMs: 10_000, handshakeTimeoutMs: 10_000);
        try { Assert.Throws<System.Net.Sockets.SocketException>(() => session.Attach("127.0.0.1", closedPort)); }
        finally { session.Dispose(); }
    }

    // Standard "free port" trick: bind a listener to loopback :0 (the OS assigns a free port), read that port, then
    // Stop() the listener so the port is free again — a connect there now gets RST → SocketException. There is a tiny
    // window in which the OS could reassign the port before Attach connects; if that ever flakes, a hardcoded high
    // port with a short retry is an acceptable fallback, but the listener trick is preferred (it can't collide with a
    // port already in use).
    private static int FindClosedPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
