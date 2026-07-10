using DnSpyMac.Engine;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class StepTests
{
    [Fact]
    public void FakeSession_Step_advances_the_top_frame_and_pauses()
    {
        var fake = new FakeDebugSession();
        fake.Frames = new[] { new RawFrame(0, "Work", "SampleLib", 100, 10) };
        DebugState? fired = null;
        long? firedTid = null;
        fake.StateChanged += (s, t) => { fired = s; firedTid = t; };

        fake.Step(7, StepKind.Over);

        Assert.Equal(DebugState.Paused, fake.State);
        Assert.Equal(DebugState.Paused, fired);          // StateChanged fired Paused
        Assert.Equal(7, firedTid);                       // with the stepped thread id
        Assert.Single(fake.Frames);
        Assert.Equal(11, fake.Frames[0].ILOffset);       // ILOffset 10 -> 11 (one "line" on)
        Assert.Equal("Work", fake.Frames[0].Method);     // frame identity preserved
    }
}
