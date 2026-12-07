using FrogPlug.Agent.Services;

namespace FrogPlug.Agent.Endpoints;

public static class LogEndpoints
{
    public static void MapLogEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/logs", (int? lines, NodeLogService logs) =>
            Results.Ok(logs.Read(lines ?? 120)));
    }
}
