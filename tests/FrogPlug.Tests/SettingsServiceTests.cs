using System.ComponentModel.DataAnnotations;

namespace FrogPlug.Tests;

public sealed class SettingsServiceTests
{
    [Fact]
    public async Task Cascade_mux_is_scoped_and_removable()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await fixture.Settings.SetCascadeMuxConcurrency(1, 3, 1);
        Assert.Equal(1, (await fixture.Settings.GetCascadeMuxConcurrency(1))[3]);
        Assert.Empty(await fixture.Settings.GetCascadeMuxConcurrency(2));
        await fixture.Settings.SetCascadeMuxConcurrency(1, 3, null);
        Assert.Empty(await fixture.Settings.GetCascadeMuxConcurrency(1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(129)]
    public async Task Invalid_cascade_mux_is_rejected(int concurrency)
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await Assert.ThrowsAsync<ValidationException>(() => fixture.Settings.SetCascadeMuxConcurrency(1, 3, concurrency));
    }

    [Fact]
    public async Task Cascade_endpoints_are_source_specific_and_can_be_removed()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await fixture.Settings.SetCascadeEndpoint(1, 3, "127.0.0.1:31343");
        Assert.Equal(31343, (await fixture.Settings.GetCascadeEndpoints(1))[3].Port);
        Assert.Empty(await fixture.Settings.GetCascadeEndpoints(2));
        await fixture.Settings.SetCascadeEndpoint(1, 3, null);
        Assert.Empty(await fixture.Settings.GetCascadeEndpoints(1));
    }

    [Theory]
    [InlineData("example.com:443")]
    [InlineData("198.51.100.1:443")]
    [InlineData("127.0.0.1:0")]
    [InlineData("127.0.0.1:65536")]
    public async Task Invalid_carrier_endpoints_are_rejected(string endpoint)
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await Assert.ThrowsAsync<ValidationException>(() => fixture.Settings.SetCascadeEndpoint(1, 3, endpoint));
    }

    [Fact]
    public async Task Defaults_are_returned()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        Assert.Equal("Личное подключение", await fixture.Settings.GetProfileTitle());
        Assert.Equal(12, await fixture.Settings.GetSubscriptionUpdateHours());
        Assert.Equal("leastLoad", await fixture.Settings.GetExitBalanceStrategy());
    }

    [Theory]
    [InlineData("leastLoad", "leastLoad")]
    [InlineData("leastPing", "leastPing")]
    [InlineData("roundRobin", "roundRobin")]
    [InlineData("invalid", "leastLoad")]
    public async Task Exit_strategy_roundtrips_with_safe_default(string input, string expected)
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await fixture.Settings.SetExitBalanceStrategy(input);
        Assert.Equal(expected, await fixture.Settings.GetExitBalanceStrategy());
    }

    [Fact]
    public async Task Values_can_be_saved_and_read()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await fixture.Settings.SetProfileTitle("Панель");
        await fixture.Settings.SetPublicBaseUrl("https://example.com");
        Assert.Equal("Панель", await fixture.Settings.GetProfileTitle());
        Assert.Equal("https://example.com", await fixture.Settings.GetPublicBaseUrl());
    }

    [Fact]
    public async Task Legacy_default_title_is_replaced()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await fixture.Settings.SetProfileTitle("VPN");

        Assert.Equal("Личное подключение", await fixture.Settings.GetProfileTitle());
    }

    [Fact]
    public async Task Subscription_hours_range_is_validated()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        await Assert.ThrowsAsync<ValidationException>(() => fixture.Settings.SetSubscriptionUpdateHours(0));
        await Assert.ThrowsAsync<ValidationException>(() => fixture.Settings.SetSubscriptionUpdateHours(169));
    }

    [Fact]
    public async Task Optional_settings_default_to_null()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        Assert.Null(await fixture.Settings.GetSupportUrl());
        Assert.Null(await fixture.Settings.GetTelegramBotToken());
        Assert.Null(await fixture.Settings.GetTelegramChatId());
    }
}
