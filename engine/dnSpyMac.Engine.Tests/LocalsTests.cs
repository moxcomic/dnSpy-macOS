using DnSpyMac.Engine;
using DnSpyMac.Engine.Protocol;
using Xunit;

namespace DnSpyMac.Engine.Tests;

public class LocalsTests
{
    [Fact]
    public void FakeSession_Locals_returns_the_canned_tree()
    {
        var fake = new FakeDebugSession();
        var roots = fake.Locals(1, 0);
        Assert.Equal(3, roots.Count);
        Assert.Equal("x", roots[0].Name); Assert.Equal("5", roots[0].Value); Assert.False(roots[0].HasChildren);
        Assert.Equal("s", roots[1].Name); Assert.Equal("\"hi\"", roots[1].Value);
        Assert.Equal("o", roots[2].Name); Assert.True(roots[2].HasChildren);

        var kids = fake.ExpandValue(roots[2].Handle);       // "1/0/R2"
        Assert.Single(kids);
        Assert.Equal("bar", kids[0].Name); Assert.Equal("7", kids[0].Value);

        Assert.Empty(fake.ExpandValue("nope"));
        Assert.Empty(fake.Locals(9, 9));
    }

    [Fact]
    public void DebugService_Locals_delegates_and_wraps()
    {
        var ws = new Workspace();
        var fake = new FakeDebugSession();
        var svc = new DebugService(ws, () => fake);
        svc.Attach("dummy", 0);                                   // host != "fake" → factory → _session = fake

        var result = svc.Locals(1, 0);
        Assert.Equal(3, result.Locals.Length);
        Assert.Equal("x", result.Locals[0].Name);
        Assert.Equal("5", result.Locals[0].Value);

        var kids = svc.ExpandValue("1/0/R2");
        Assert.Single(kids.Locals);
        Assert.Equal("bar", kids.Locals[0].Name);
    }
}
