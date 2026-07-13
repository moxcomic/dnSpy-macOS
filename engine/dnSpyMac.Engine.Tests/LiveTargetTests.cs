using Xunit;

namespace DnSpyMac.Engine.Tests;

/// Pins BOTH branches of the live-prereq gate. Uses the internal (bool requireLive, …) overload rather than
/// setting DNSPY_REQUIRE_LIVE in-process: xUnit runs test classes in parallel, so mutating a process-wide env
/// var could make a *concurrent* live test fail spuriously.
public class LiveTargetTests
{
    private static string SelfPath => typeof(LiveTargetTests).Assembly.Location;   // a file that certainly exists

    [Fact]
    public void Present_prerequisites_are_not_missing()
    {
        Assert.False(LiveTarget.Missing(requireLive: false, ("self", SelfPath)));
        Assert.False(LiveTarget.Missing(requireLive: true, ("self", SelfPath)));   // present ⇒ the gate never fires
    }

    [Fact]
    public void Absent_prerequisite_skips_quietly_by_default()
    {
        Assert.True(LiveTarget.Missing(requireLive: false, ("netcoredbg", "/no/such/netcoredbg")));
        Assert.True(LiveTarget.Missing(requireLive: false, ("mono", null)));   // null = tool not found on PATH
    }

    /// The env-var parse is fail-SAFE: anything SET and not explicitly off ARMS the gate. Pinned here because the
    /// obvious `== "1"` fails OPEN on a plausible spelling — `env: { DNSPY_REQUIRE_LIVE: true }` is the most natural
    /// GitHub Actions YAML, and YAML hands the process the string "true", which would leave the gate un-armed and
    /// hand back the very untested-backend-reports-green bug LiveTarget exists to prevent. RequireLive is a PURE
    /// function, so this pins the parse with no env mutation and thus no hazard for a concurrent live test class.
    [Theory]
    [InlineData(null, false)]      // unset ⇒ off (the dev-box default: a quiet skip without mono/netcoredbg)
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("0", false)]       // …and the four explicit spellings of "off"
    [InlineData("false", false)]
    [InlineData("no", false)]
    [InlineData("off", false)]     // the natural antonym of the "on" pinned below — it must MEAN off, not arm the gate
    [InlineData("FALSE", false)]   // off is case-insensitive and trimmed…
    [InlineData(" 0 ", false)]
    [InlineData("1", true)]
    [InlineData("true", true)]     // …and everything else arms it — THIS is the YAML-boolean regression
    [InlineData("True", true)]
    [InlineData("yes", true)]
    [InlineData("on", true)]
    public void RequireLive_is_fail_safe(string? raw, bool expected)
        => Assert.Equal(expected, LiveTarget.RequireLive(raw));

    [Fact]
    public void Absent_prerequisite_fails_loudly_when_live_is_required()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => LiveTarget.Missing(requireLive: true, ("self", SelfPath), ("mono", null), ("dll", "/no/such.dll")));
        Assert.Contains("DNSPY_REQUIRE_LIVE", ex.Message);
        // Match the RENDERED entry, not the bare word: the message's closing hint ("ensure mono/mcs are on PATH")
        // contains "mono" unconditionally, so Assert.Contains("mono", …) would pass even with a broken list.
        Assert.Contains("mono (not found on PATH)", ex.Message);   // names EVERY missing prerequisite…
        Assert.Contains("/no/such.dll", ex.Message);
        Assert.DoesNotContain("self", ex.Message);                 // …and only the missing ones
    }
}
