using System.Threading;
static class Program {
    static int Work(int a) {
        int x = a;
        x = x + 1;
        return x;
    }
    static void Main() {
        int t = 0;
        while (true) { t = Work(t); Probe.Run(t); Thread.Sleep(50); }
    }
}
// Structured values for the CoreCLR ExpandValue coverage (CoreClrExpandValueTests): an object with instance fields
// AND a static field, plus an array. Every local in this fixture used to be an `int` leaf (variablesReference: 0),
// so HasChildren was always false and the child-handle round-trip had never executed against netcoredbg.
//
// They are PARAMETERS of Inspect on purpose: DAP gives us only METHOD-ENTRY breakpoints for source-less code, and a
// parameter is fully constructed and in scope the instant that breakpoint hits — no stepping required.
//
// APPENDED below, and line 10 rewritten IN PLACE, on purpose: CoreClrDapSpikeTests pins a source breakpoint at
// Program.cs:5 (`x = x + 1;`), so lines 1-9 must not shift by even one line.
sealed class Thing {
    public int Bar = 7;
    public string Label = "thing";
    public static int Count = 3;      // Task 6 ANSWER: yes — as a "Static members" CHILD of the object (never a scope), empty type/value, lazy behind its own handle
}
static class Probe {
    public static int Run(int n) => Inspect(new Thing(), new[] { n, 2, 3 });
    static int Inspect(Thing thing, int[] arr) {
        int sum = thing.Bar + arr.Length;
        return sum;
    }
}
