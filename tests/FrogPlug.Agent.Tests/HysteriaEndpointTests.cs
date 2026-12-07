using System.Net.Http.Json;
using FrogPlug.Agent;
using FrogPlug.Agent.Endpoints;
using FrogPlug.Agent.Services;
using FrogPlug.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FrogPlug.Agent.Tests;

public sealed class HysteriaEndpointTests
{
    [Fact]
    public async Task Apply_returns_certificate_pin_to_panel()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.Configure<AgentOptions>(options => options.ServiceMode = "docker");
        builder.Services.AddSingleton<IFileSystem>(new HaproxyManagerTests.MemoryFiles());
        builder.Services.AddSingleton<ICommandRunner, SuccessfulRunner>();
        builder.Services.AddSingleton<IServiceController>(new HaproxyManagerTests.RecordingServices());
        builder.Services.AddSingleton<HysteriaManager>();
        await using var app = builder.Build();
        app.MapHysteriaEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync("/hysteria/apply",
            new HysteriaApplyRequest(true, string.Empty, 443, [new HysteriaUser("1", "password")],
                RealitySni: "example.test"));
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<HysteriaApplyResult>();

        Assert.NotNull(result);
        Assert.True(result.Success);
        Assert.Matches("^([0-9A-F]{2}:){31}[0-9A-F]{2}$", result.PinSha256!);
    }

    [Fact]
    public async Task Missing_certificate_does_not_replace_a_working_config()
    {
        var files = new HaproxyManagerTests.MemoryFiles();
        files.Text["/etc/hysteria/config.yaml"] = "existing-config";
        var services = new HaproxyManagerTests.RecordingServices();
        var manager = new HysteriaManager(files, new SuccessfulRunner(), services,
            Microsoft.Extensions.Options.Options.Create(new AgentOptions { ServiceMode = "docker" }));

        var result = await manager.ApplyAsync(
            new HysteriaApplyRequest(true, "missing.example", 443, []), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("сертификат", result.Error);
        Assert.Equal("existing-config", files.Text["/etc/hysteria/config.yaml"]);
        Assert.Empty(services.Calls);
    }

    private sealed class SuccessfulRunner : ICommandRunner
    {
        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CommandResult(0, string.Empty, string.Empty));
    }
}
