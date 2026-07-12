using dnlib.DotNet;
using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace DnSpyMac.Engine.Tests;

/// The FIRST live execution of ExpandValue / HasChildren / the child-handle round-trip against netcoredbg.
/// Every earlier CoreCLR fixture local was an `int` leaf (variablesReference: 0), so HasChildren was always false
/// and ExpandValue never ran once — the whole child path was unproven code.
///
/// Breakpoints Probe.Inspect(Thing thing, int[] arr): DAP only gives method-ENTRY breakpoints for source-less
/// code, and the structured values are PARAMETERS, so they are fully constructed and in scope the instant it hits.
/// Self-skips without netcoredbg / the built fixture.
///
/// ══ MEASURED — netcoredbg 3.2.0-1 / net10.0 / arm64, THROUGH THE ENGINE (not a raw DAP probe), 3/3 identical runs.
///    This is what DebugService actually returned; re-print it any time with
///    `dotnet test --filter FullyQualifiedName~CoreClrExpandValue --logger "console;verbosity=detailed"`.
///
///   Locals(tid, 0)          Name           Value      Type    HasChildren  Handle
///                           thing          {Thing}    Thing   true         2
///                           arr            {int[3]}   int[]   true         3
///                           sum            0          int     false        0     ← Inspect's own local, in scope at entry
///   ExpandValue("2")        Bar            7          int     false        0
///   [thing]                 Label          "thing"    string  false        0     ← a string renders WITH its quotes
///                           Static members (empty)    (empty) true         4
///   ExpandValue("4")        Count          3          int     false        0     ← Thing.Count, via TWO chained handles
///   ExpandValue("3")        [0]            1          int     false        0     ← value is a RACE (see below)
///   [arr]                   [1]            2          int     false        0
///                           [2]            3          int     false        0
///
/// The two findings the M3b-3 review asked this test to settle:
///   • "Static members" IS REAL, and it arrives as a CHILD of an expanded object — NEVER as a scope. It carries an
///     EMPTY type and an EMPTY value, and hangs behind its own handle, so it costs nothing until the user expands it.
///     ReadVariables therefore keeps it (the M3b-3 decision), and it is now a measured fact rather than an inference.
///   • The Statics/Globals/"Static members" SCOPE-name skip in CoreClrDebugSession.Locals is CONFIRMED DEAD CODE for
///     netcoredbg: `scopes` returns exactly one scope, "Locals", with params AND locals already flattened into it.
///     It is kept as a cheap defence for a HYPOTHETICAL adapter — a future netcoredbg, or a second DAP backend — that
///     DOES emit such a scope, which DAP permits. We have never observed one: this is insurance, not a live path.
///   • Array elements are named "[0]"/"[1]"/"[2]" — no synthetic "Length" child.
///
/// Values are asserted where they are STABLE (Bar=7, Label="thing", Count=3, arr[1]=2, arr[2]=3) and NOT where they
/// race: arr[0] is `t` from Main's loop, which turns every 50 ms while the function breakpoint binds ASYNCHRONOUSLY,
/// so a slow bind lands on a later call with a larger `t`. Counts are never asserted either — only CONTAINMENT: both
/// surprises above ("sum" among the locals, "Static members" among the children) would have broken an exact count.
public class CoreClrExpandValueTests
{
    private readonly ITestOutputHelper _out;
    public CoreClrExpandValueTests(ITestOutputHelper output) => _out = output;

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !(Directory.Exists(Path.Combine(d.FullName, "engine")) && Directory.Exists(Path.Combine(d.FullName, "fixtures"))))
            d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
    private static bool Spin(Func<bool> cond, int iters = 300)
    {
        for (int i = 0; i < iters; i++) { if (cond()) return true; Thread.Sleep(50); }
        return cond();
    }
    private static string Dump(IEnumerable<LocalInfo> xs)
        => string.Join(", ", xs.Select(x => $"{{Name={x.Name}, Value={x.Value}, Type={x.Type}, HasChildren={x.HasChildren}, Handle={x.Handle}}}"));

    [Fact]
    public void Expanding_an_object_and_an_array_at_a_coreclr_breakpoint()
    {
        string root = RepoRoot();
        string netcoredbg = Path.Combine(root, "engine/vendor/netcoredbg/netcoredbg");
        string dll = Path.Combine(root, "fixtures/CoreDebuggee/bin/Debug/net10.0/CoreDebuggee.dll");
        if (LiveTarget.Missing(("netcoredbg", netcoredbg), ("CoreDebuggee.dll", dll))) return;

        var ws = new Workspace();
        var module = ModuleDefMD.Load(dll);
        var i = ws.Add(module);
        var decompile = new DecompileService(ws);
        var svc = new DebugService(ws, decompile: decompile);

        // Probe.Inspect's declaring-type nodeId + a body line (via the decompiled source map) — the same seam the
        // other CoreCLR live tests use. The line only identifies the METHOD; the breakpoint itself is a DAP
        // function breakpoint ("Probe.Inspect") and binds at method entry.
        var inspect = module.GetTypes().SelectMany(t => t.Methods).First(m => m.Name == "Inspect");
        var typeNodeId = NodeId.Type(i, inspect.DeclaringType.MDToken.Raw);
        int inspectLine = decompile.Decompile(typeNodeId, "csharp").Members
            .First(m => m.Id == NodeId.Member(i, inspect.MDToken.Raw)).Line;

        object gate = new();                  // the lock for the WHOLE notify payload — `pausedTid` is its only field
        long? pausedTid = null;               // the DAP thread id is a large opaque long — do NOT narrow it
        // `pausedTid` is written on the DAP read-pump thread (Notify fires synchronously out of SetState) and read
        // here on the test thread, so EVERY touch of it goes through `gate`: a `long?` is a 16-byte struct — two
        // stores, not one atomic word — so an unsynchronized read on arm64 can see HasValue:true beside a torn/stale
        // 0, and svc.Locals(tid, 0) would then answer empty and fail this test spuriously. These two helpers are the
        // ONLY way the test thread touches the field. A plain gate, not the List<string> that CoreClrStepLocalsTests
        // locks: that test ASSERTS on its list of states, this one never reads one, so a list here would be write-only.
        long? Paused() { lock (gate) return pausedTid; }
        void ClearPaused() { lock (gate) pausedTid = null; }
        svc.Notify = (method, payload) =>
        {
            lock (gate)
            {
                if (method == "debug/state" && payload is DebugStateEvent se && se.State == "paused") pausedTid = se.ThreadId;
            }
            return Task.CompletedTask;
        };
        try
        {
            var bp = svc.SetBreakpoint(typeNodeId, inspectLine + 1);
            Assert.True(bp.ResolvedLine > 0, "the breakpoint did not resolve a line in Probe.Inspect");
            var attach = svc.Launch(dll, "coreclr");
            Assert.True(attach.Ok, attach.Error);
            Assert.True(Spin(() => Paused() != null), "target never paused (stop-at-entry)");

            ClearPaused();                             // consume the entry stop; the next Paused is the BP hit
            svc.Resume();
            Assert.True(Spin(() => Paused() != null), "the Probe.Inspect breakpoint never hit within ~15s");
            long tid = Paused()!.Value;

            // (a) HasChildren — never once observed true before this test.
            var locals = svc.Locals(tid, 0).Locals;
            _out.WriteLine("Locals(tid, 0)        → " + Dump(locals));
            var thing = locals.FirstOrDefault(l => l.Name == "thing");
            var arr = locals.FirstOrDefault(l => l.Name == "arr");
            var sum = locals.FirstOrDefault(l => l.Name == "sum");
            Assert.NotNull(thing);
            Assert.NotNull(arr);
            Assert.True(thing!.HasChildren, $"`thing` reported no children (value={thing.Value}, handle={thing.Handle})");
            Assert.True(arr!.HasChildren, $"`arr` reported no children (value={arr.Value}, handle={arr.Handle})");
            Assert.Equal("Thing", thing.Type);
            Assert.Equal("int[]", arr.Type);
            // NEGATIVE CONTROL: HasChildren must still DISCRIMINATE. `sum` is Inspect's own int local (already in
            // scope at method entry, value 0) — it is a leaf, so HasChildren:false / Handle:"0". Without this, a
            // ReadVariables that reported HasChildren:true unconditionally would pass every assertion above.
            Assert.NotNull(sum);
            Assert.False(sum!.HasChildren, $"`sum` (an int leaf) claimed children (handle={sum.Handle})");
            Assert.Equal("0", sum.Handle);

            // (b) ExpandValue on an OBJECT → its instance fields (the child-handle round-trip: the handle IS the
            //     DAP variablesReference).
            var fields = svc.ExpandValue(thing.Handle).Locals;
            _out.WriteLine("ExpandValue(thing)    → " + Dump(fields));
            var bar = fields.FirstOrDefault(f => f.Name == "Bar");
            var label = fields.FirstOrDefault(f => f.Name == "Label");
            var statics = fields.FirstOrDefault(f => f.Name == "Static members");
            Assert.NotNull(bar);
            Assert.NotNull(label);
            Assert.Equal("7", bar!.Value);
            Assert.Equal("int", bar.Type);
            Assert.False(bar.HasChildren);
            Assert.Equal("\"thing\"", label!.Value);   // netcoredbg renders a string WITH its quotes
            Assert.Equal("string", label.Type);

            // (c) The "Static members" node. MEASURED, not inferred: netcoredbg DOES synthesize it — as a CHILD of
            //     the expanded object, never as a scope — with an EMPTY type and an EMPTY value, behind its own
            //     handle. We deliberately KEEP it (M3b-3 decision: dnSpy shows static members, and it costs nothing
            //     until the user expands it). Expanding it is also the SECOND-level handle round-trip.
            Assert.NotNull(statics);
            Assert.Equal("", statics!.Type);
            Assert.Equal("", statics.Value);
            Assert.True(statics.HasChildren, $"the \"Static members\" node carried no handle (handle={statics.Handle})");
            var staticFields = svc.ExpandValue(statics.Handle).Locals;
            _out.WriteLine("ExpandValue(statics)  → " + Dump(staticFields));
            var count = staticFields.FirstOrDefault(s => s.Name == "Count");
            Assert.NotNull(count);
            Assert.Equal("3", count!.Value);           // Thing.Count — the static field, reached through TWO handles

            // (d) ExpandValue on an ARRAY → its elements.
            var elements = svc.ExpandValue(arr.Handle).Locals;
            _out.WriteLine("ExpandValue(arr)      → " + Dump(elements));
            Assert.Contains(elements, e => e.Name == "[0]");
            var e1 = elements.FirstOrDefault(e => e.Name == "[1]");
            var e2 = elements.FirstOrDefault(e => e.Name == "[2]");
            Assert.NotNull(e1);
            Assert.NotNull(e2);
            Assert.Equal("2", e1!.Value);
            Assert.Equal("3", e2!.Value);
            // Deliberately NOT asserted: arr[0]'s VALUE. It is `t` from Main's loop, and the function breakpoint
            // binds ASYNCHRONOUSLY while that loop turns every 50 ms — a slow bind catches a later call, where
            // t > 1. Its NAME is what this test is about; its value is a race.
            Assert.DoesNotContain(elements, e => e.Name == "Length");   // no synthetic length child, unlike some adapters
        }
        finally { svc.Detach(); }
    }
}
