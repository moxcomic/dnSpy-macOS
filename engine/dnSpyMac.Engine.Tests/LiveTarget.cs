namespace DnSpyMac.Engine.Tests;

/// The live-target prerequisite gate for tests that need a real debuggee (netcoredbg + the built fixture, or
/// mono + mcs on PATH).
///
/// WHY THIS EXISTS: those tests guard themselves with an early `return`, and xunit 2.9.2 has no Assert.Skip — so
/// a skipped live test is reported as a PASS. With no CI that fools nobody, but the day CI is added, an image
/// without netcoredbg would report the ENTIRE CoreCLR backend as passing while never executing a line of it.
/// `DNSPY_REQUIRE_LIVE=1 dotnet test engine/dnSpyMac.Engine.Tests` makes "the live tests really ran" an
/// assertion instead of a hope; without it the quiet skip is preserved, so a dev box without mono stays green.
public static class LiveTarget
{
    /// True when any prerequisite is absent (the caller should `return` — a quiet skip). Under DNSPY_REQUIRE_LIVE=1
    /// it throws instead, naming every missing one. A null/empty path means "the tool was not found on PATH".
    public static bool Missing(params (string name, string? path)[] required)
        => Missing(RequireLive(Environment.GetEnvironmentVariable("DNSPY_REQUIRE_LIVE")), required);

    // Fail-SAFE parsing, deliberately not `== "1"`. A CI author who writes `DNSPY_REQUIRE_LIVE: true` in YAML
    // (a YAML boolean, delivered as the string "true") must not silently get the un-armed gate — that is exactly
    // the untested-backend-reports-green failure this class exists to prevent. So anything SET and not explicitly
    // off arms the gate: an unrecognised value fails loudly (obvious, recoverable) rather than quietly (invisible).
    // The off-list stays SHORT and literal on purpose — it is every spelling a human plausibly means as "off", and
    // `off` itself is on it because it is the natural antonym of `on` (which, being unrecognised, ARMS the gate).
    internal static bool RequireLive(string? raw)
        => !string.IsNullOrWhiteSpace(raw)
           && !raw.Trim().Equals("0", StringComparison.OrdinalIgnoreCase)
           && !raw.Trim().Equals("false", StringComparison.OrdinalIgnoreCase)
           && !raw.Trim().Equals("no", StringComparison.OrdinalIgnoreCase)
           && !raw.Trim().Equals("off", StringComparison.OrdinalIgnoreCase);

    // Test seam: the flag is injected rather than read from the environment, so LiveTargetTests can pin both
    // branches WITHOUT mutating a process-wide env var that xUnit's parallel test classes would also observe.
    internal static bool Missing(bool requireLive, params (string name, string? path)[] required)
    {
        var missing = required
            .Where(r => string.IsNullOrEmpty(r.path) || !File.Exists(r.path))
            .Select(r => string.IsNullOrEmpty(r.path) ? $"{r.name} (not found on PATH)" : $"{r.name} ({r.path})")
            .ToArray();
        if (missing.Length == 0) return false;
        if (requireLive)
            throw new InvalidOperationException(
                // Says "is set", not "=1": ANY value but 0/false/no/off arms the gate (see RequireLive), so naming a
                // value the caller may not have used would send them hunting for a variable they set correctly.
                "DNSPY_REQUIRE_LIVE is set, but this live test's prerequisites are missing: " + string.Join(", ", missing) +
                ". Run scripts/get-netcoredbg.sh and scripts/build-fixtures.sh, and ensure mono/mcs are on PATH.");
        return true;   // quiet skip
    }
}
