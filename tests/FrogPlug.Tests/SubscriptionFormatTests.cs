using FrogPlug.Server.Services;

namespace FrogPlug.Tests;

public class SubscriptionFormatTests
{
    [Theory]
    [InlineData("Hiddify/2.5")]
    [InlineData("Happ/3")]
    [InlineData("NekoBox")]
    public void FullSubscriptionNeverSelectsSingleJsonProfile(string agent)
    {
        Assert.Null(SubscriptionService.SelectJsonFormat("links", agent));
    }

    [Theory]
    [InlineData("", "Hiddify/2.5", "singbox")]
    [InlineData("xray", "Hiddify/2.5", "xray")]
    [InlineData("singbox", "NekoBox", "singbox")]
    [InlineData("", "Happ/3", null)]
    public void PreservesLegacyAndExplicitFormats(string format, string agent, string? expected)
    {
        Assert.Equal(expected, SubscriptionService.SelectJsonFormat(format, agent));
    }
}
