using FrogPlug.Agent.Services;
using FrogPlug.Core;
using Microsoft.Extensions.Options;
using System.Runtime.InteropServices;

namespace FrogPlug.Agent.Endpoints;

public static class StatusEndpoints
{
    public static void MapStatusEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/resources", (ResourceSampler sampler) => Results.Ok(sampler.Latest));
        app.MapGet("/status", async (
            ResourceSampler sampler,
            SystemInfo info,
            IFileSystem files,
            ICommandRunner runner,
            IServiceController services,
            OpenFluxManager openFlux,
            MtgManager mtg,
            IOptions<AgentOptions> options,
            CancellationToken token) =>
        {
            var system = await info.ReadAsync(files, token);
            var sample = sampler.Latest;
            var xray = await runner.RunAsync(options.Value.XrayBinary, ["version"], TimeSpan.FromSeconds(10), token);
            var active = await services.IsActiveAsync("xray", token);
            return Results.Ok(new AgentStatus(
                typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown",
                system.Hostname,
                system.UptimeSeconds,
                system.LoadAverage,
                system.MemoryBytes,
                system.DiskFreeBytes,
                new ComponentStatus(xray.ExitCode == 0, active.ExitCode == 0, xray.StandardOutput.Split('\n').FirstOrDefault()),
                new ComponentStatus(false, false),
                await mtg.GetStatusAsync(token),
                await openFlux.GetStatusAsync(token),
                CpuPercent: sample?.Cpu ?? 0,
                MemoryUsedPercent: sample?.Ram ?? 0,
                Architecture: RuntimeInformation.ProcessArchitecture.ToString()));
        });
    }
}
