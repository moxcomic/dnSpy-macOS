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

No file in the must-keep (attach + callstack) set was excluded or gutted; the escape-hatch trigger
was not hit. The stable public API contract (`VirtualMachineManager.Connect`, `VirtualMachine`
suspend/resume/detach/threads/event-set, `ThreadMirror`, `StackFrame`, `MethodMirror`, `TypeMirror`,
`AssemblyMirror`, the event types, `VMDisconnectedException`) is intact.
