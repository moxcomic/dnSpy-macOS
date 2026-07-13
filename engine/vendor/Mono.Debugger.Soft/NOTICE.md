# Vendored: Mono.Debugger.Soft

- **Source:** https://github.com/mono/mono — `mcs/class/Mono.Debugger.Soft/Mono.Debugger.Soft/`
- **Upstream commit:** 0f53e9e151d92944cacab3e24ac359410c606df6  (fetched 2026-07-10)
- **License:** MIT — see `LICENSE`.

Vendored for dnSpy-macOS to provide the Mono Soft-Debugger (SDB) client used by
`DnSpyMac.Engine.Debug.MonoDebugSession`. Client directory only; no Mono runtime code.

75 `.cs` files were fetched verbatim; all 75 are compiled (none removed from the build).

## Local changes

- **Excluded** (not on the attach+callstack path / unavailable API): **none** — all 75 files compile.

- **Patched in place:**
  - **`Mono.Debugger.Soft.csproj`** — added `<DefineConstants>$(DefineConstants);MONO_DATACONVERTER_STATIC_METHODS</DefineConstants>`.
    `DataConverter.cs` gates its static big-/little-endian helpers (`FloatFromBE`, `DoubleFromBE`,
    `GetBytesBE`, …) behind `#if MONO_DATACONVERTER_STATIC_METHODS`; `Connection.cs` (must-keep, on the
    wire path) calls them. This is the same symbol mono/mono defines when building this shared file, so
    no source edit to `DataConverter.cs` was needed. Also appended `CS9258;SYSLIB0001;SYSLIB0050` to
    `<NoWarn>` (the only other warning codes this source emits — obsolete formatter-serialization
    attributes / UTF-7 / the C# 14 `field` keyword) so the vendored lib compiles with 0 warnings.
  - **`ObjectMirror.cs`** — removed the unused `using System.Runtime.Remoting.Messaging;`
    (`System.Runtime.Remoting.*` does not exist on .NET Core+; no type from it was referenced here).
  - **`VirtualMachineManager.cs`** — the namespace and the delegate-APM async model it powered are
    unavailable on .NET (`System.Runtime.Remoting.Messaging.AsyncResult` is removed; delegate
    `BeginInvoke`/`EndInvoke` throw `PlatformNotSupportedException` at runtime). Changes:
    - removed `using System.Runtime.Remoting.Messaging;`;
    - rewired the synchronous `Connect (IPEndPoint[, IPEndPoint])` overloads (the attach entry point
      Task 2 uses) to construct the sockets and call the existing synchronous `ConnectInternal(...)`
      directly, instead of routing through `EndConnect(BeginConnect(...))`. Behavior is identical
      (same socket setup as `BeginConnect`) minus the thread-pool hop; the attach path stays fully live.
    - replaced the bodies of `EndLaunch` / `EndListen` / `EndConnect` (which cast to the removed
      `AsyncResult` and read `AsyncDelegate`) with `throw new PlatformNotSupportedException(...)`.
      These delegate-APM End-methods are off the attach+callstack path. Consequence: the
      `Launch(...)` and `Listen(...)` convenience overloads (which routed through these End-methods)
      now throw if called; they are not used for attach — `Connect` is the supported entry point.
  - **`StringMirror.cs`** — replaced the Mono-internal `Locale.GetText(msg)` (an i18n passthrough
    absent on .NET) in `GetChars(...)` with the literal English message.
  - **`Connection.cs`** (the `Send(...)` reply-callback dispatch) — replaced
    `cb.BeginInvoke(r, null, null)` (delegate-APM, throws `PlatformNotSupportedException` on .NET
    Core+; runs on the receiver thread for every async reply — otherwise kills `GetThreads`/`GetFrames`,
    i.e. the whole call-stack path) with `ThreadPool.QueueUserWorkItem(_ => { try { cb(r); } catch { } })`.
    Same off-thread fire-and-forget semantics via a supported API; same class of fix as the
    `VirtualMachineManager` Begin/EndConnect patch.
  - **`Connection.cs` / `VirtualMachine.cs` / `ThreadMirror.cs`** (patch #3 — the bounded reply wait) — added
    `Connection.ReplyTimeoutMs` (**default 0 = infinite = upstream behaviour**, so the patch is inert until a
    caller opts in via the new `VirtualMachine.SetReplyTimeout (int)`) and bounded the **three** places a caller
    blocks for an answer:
    - `Connection.SendReceive` — its `Monitor.Wait (reply_packets_monitor)` is now **deadline**-bounded (not a
      per-iteration timeout: `ReceivePacket` does `Monitor.PulseAll`, so another packet's reply must not restart
      the clock) and throws `TimeoutException` on expiry. **Only the deadline decides**: the timed `Monitor.Wait`'s
      return value is deliberately ignored, because `false` means merely "re-acquired the lock after the timeout",
      not "no reply arrived" — `ReceivePacket` publishes the reply *under this same monitor*, so acting on that
      `false` would discard an answer that had in fact already landed. See the comment at the wait;
    - `VirtualMachine.GetThreads` and `ThreadMirror.GetFrames` — these do NOT use `SendReceive`; each fires an
      async reply callback and blocked on an **untimed `WaitHandle.WaitAny`**. Both now use the timed overload
      and throw `TimeoutException` on `WaitHandle.WaitTimeout`.

    **Why:** a target that is *dead* was already handled (the receive thread sets `disconnected` and
    `disconnected_check()` throws `VMDisconnectedException`), but one that is *alive and silent* blocked the
    calling thread forever — and in dnSpy-macOS that thread holds the engine's process-wide RPC semaphore, so the
    entire engine (assembly tree, decompilation, search) froze with it, not just the debugger.

    **Deliberately NOT changed:** the socket timeouts (`SetSocketTimeouts` / `TransportSetTimeouts`). The receive
    thread must keep waiting on the socket indefinitely — SDB events arrive at arbitrary intervals — so a socket
    receive timeout would tear down idle connections and break the event pump. Also untouched: the event-queue
    waits (`VirtualMachine.GetNextEventSet`, `EventQueueImpl`) and the invoke path's
    `AsyncWaitHandle.WaitOne()` in `ObjectMirror`, none of which sit on the engine's RPC read path.

    *Accepted minor — the leak shape, in full* (a timed-out wait strands more than one dictionary entry, and the
    two paths leak differently):
    - **`SendReceive` (sync path):** a reply that arrives *strictly after* we gave up leaves one stale entry in
      `reply_packets`. A reply that has *already landed* when the deadline expires is **not** lost — the loop
      re-checks `reply_packets` before re-reading the clock, so it is returned, not discarded.
    - **`VirtualMachine.GetThreads` / `ThreadMirror.GetFrames` (async path, `Connection.Send (…, cb, count)`):** a
      reply that never arrives strands `reply_cbs [id]`, `reply_cb_counts [id]` and the captured closure; for
      `GetThreads` that closure also pins a per-call `ManualResetEvent` which is never disposed (being reachable,
      it is not finalized either).
    - **`GetThreads` accumulates; `GetFrames` does not.** `ThreadMirror.FetchFrames` has a `fetching` latch
      (`if (fetching || !cacheInvalid) return;`), so a wedged target strands at most **one** request per thread and
      later `GetFrames` calls simply re-wait on the same `fetchingEvent` — self-healing if the target un-wedges.
      `GetThreads` has **no such latch** and assigns `threadCache` only *after* a successful wait, so against a
      wedged target **every** read fires **another** duplicate `VM_GetThreads` and strands another set.

    Accepted anyway: a few hundred bytes per call, capped by the `Connection`'s lifetime (the dictionaries die with
    it), and a target this wedged is already a terminal state for the session — not worth a larger patch surface in
    foreign source. Recorded here so a future re-vendorer is not misled about the magnitude.

    *Why there is no unit test for the bound:* `Connection` is `public abstract` (this file, `class Connection`) —
    but `SendReceive` is **private**, the new `ReplyTimeoutMs` is **internal**, and driving either needs a live
    socket peer, so the test assembly cannot reach this loop directly. The bound is proved against a real
    (SIGSTOP-able) mono target instead. Those live Mono tests run THROUGH `MonoDebugSession`, whose `Attach` opts in
    at 10 s (`SetReplyTimeout(10_000)`) — so they exercise the **10 s bound, not `ReplyTimeoutMs = 0`**, and what they
    prove is that the bound is **invisible in normal operation** (a healthy target answers long before it expires).
    Inertness at the default is still true, but BY CONSTRUCTION — the `ReplyTimeoutMs == 0` branch is byte-identical
    to upstream (the `default 0 = infinite = upstream behaviour` noted above) — not because any test runs at 0.

No file in the must-keep (attach + callstack) set was excluded or gutted; the escape-hatch trigger
was not hit. The stable public API contract (`VirtualMachineManager.Connect`, `VirtualMachine`
suspend/resume/detach/threads/event-set, `ThreadMirror`, `StackFrame`, `MethodMirror`, `TypeMirror`,
`AssemblyMirror`, the event types, `VMDisconnectedException`) is intact.
