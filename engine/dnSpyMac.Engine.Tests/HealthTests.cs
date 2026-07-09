using Xunit;

namespace DnSpyMac.Engine.Tests;

public class HealthTests
{
    [Fact]
    public async Task Ping_returns_ok()
    {
        await using var client = StdioClient.Launch();
        var result = await client.Rpc.InvokeAsync<string>("health/ping");
        Assert.Equal("ok", result);
    }
}
