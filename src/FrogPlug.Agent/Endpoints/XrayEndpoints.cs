using FrogPlug.Agent.Services;
using FrogPlug.Core;

namespace FrogPlug.Agent.Endpoints;

public static class XrayEndpoints
{
    public static void MapXrayEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/xray/config", ApplyConfigAsync);
        app.MapGet("/xray/stats", GetStatsAsync);
        app.MapPost("/xray/restart", RestartAsync);
        app.MapPost("/xray/update", UpdateAsync);
    }

    private static async Task<IResult> ApplyConfigAsync(
        XrayConfigRequest request,
        XrayManager manager,
        GeoUpdater geoUpdater,
        CancellationToken token)
    {
        if (!await geoUpdater.EnsureAvailableAsync(token))
        {
            return Results.BadRequest(new { error = "Не удалось подготовить geo-файлы" });
        }

        var result = await manager.ApplyAsync(request.ConfigJson, token);
        return result.Success ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = result.Error });
    }

    private static async Task<IResult> GetStatsAsync(bool? reset, XrayManager manager, CancellationToken token)
    {
        var stats = await manager.GetStatsAsync(reset == true, token);
        return Results.Ok(stats with {Telegram=await TelegramFiles.Read(token)});
    }

    private static async Task<IResult> RestartAsync(
        XrayManager manager,
        IServiceController services,
        ICommandRunner runner,
        AgentOptions options,
        CancellationToken token)
    {
        var restart = await manager.RestartAsync(token);
        if (restart.ExitCode != 0)
        {
            var error = string.Concat(restart.StandardOutput, restart.StandardError).Trim();
            return Results.BadRequest(new { error = string.IsNullOrWhiteSpace(error) ? "Не удалось перезапустить Xray" : error });
        }

        var active = await services.IsActiveAsync("xray", token);
        var version = await runner.RunAsync(options.XrayBinary, ["version"], TimeSpan.FromSeconds(10), token);
        return Results.Ok(new ComponentStatus(
            version.ExitCode == 0,
            active.ExitCode == 0,
            version.StandardOutput.Split('\n').FirstOrDefault()));
    }

    private static async Task<IResult> UpdateAsync(XrayUpdateRequest request, XrayUpdater updater, CancellationToken token)
    {
        var result = await updater.UpdateAsync(
            request.Version,
            request.Arch,
            request.DownloadUrl,
            request.Sha256,
            token);
        return result.Success
            ? Results.Ok(new { oldVersion = result.OldVersion, newVersion = result.NewVersion })
            : Results.BadRequest(new { error = result.Error });
    }
}
