using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Silo;

namespace HVO.SkyMonitor.CameraAgent.Endpoints;

internal static class SiloRestoreEndpoints
{
    internal static void MapSiloRestoreEndpoints(this RouteGroupBuilder lifecycle, Func<HttpContext, IConfiguration, bool> authorize)
    {
        var routes = lifecycle.MapGroup("/silo/restore");
        routes.MapPost("/plan", (CameraAgentSiloRestoreRequest request, HttpContext context, IConfiguration configuration,
            CancellationToken cancellationToken) => ExecuteAsync(context, configuration, authorize,
                async restore => Results.Ok(await restore.PlanAsync(request, cancellationToken).ConfigureAwait(false))));
        routes.MapPost("/batch", (CameraAgentSiloRestoreBatch batch, HttpContext context, IConfiguration configuration,
            CancellationToken cancellationToken) => ExecuteAsync(context, configuration, authorize,
                async restore => Results.Ok(await restore.ExecuteAsync(batch, cancellationToken).ConfigureAwait(false))));
        routes.MapPost("/file", (CameraAgentSiloRestoreFile file, HttpContext context, IConfiguration configuration,
            CancellationToken cancellationToken) => ExecuteAsync(context, configuration, authorize, async restore =>
            {
                var restored = await restore.OpenAsync(file, cancellationToken).ConfigureAwait(false);
                if (restored.Content is { } content)
                {
                    context.Response.RegisterForDispose(content);
                    context.Response.Headers["X-HVO-Content-Sha256"] = file.Input.Sha256;
                    return Results.Stream(content, "application/octet-stream");
                }
                var status = restored.State switch
                {
                    "missing" => StatusCodes.Status404NotFound,
                    "policy-expired" => StatusCodes.Status410Gone,
                    "conflict" or "integrity-failed" or "retrieval-required" => StatusCodes.Status409Conflict,
                    _ => StatusCodes.Status503ServiceUnavailable
                };
                return Results.Json(new { restored.State }, statusCode: status);
            }));
    }

    private static async Task<IResult> ExecuteAsync(HttpContext context, IConfiguration configuration,
        Func<HttpContext, IConfiguration, bool> authorize, Func<ICameraAgentSiloRestore, ValueTask<IResult>> action)
    {
        if (!authorize(context, configuration)) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var restore = context.RequestServices.GetService<ICameraAgentSiloRestore>();
        if (restore is null) return Results.NotFound();
        try
        {
            return await action(restore).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { exception.Message });
        }
        catch (ReportingPeriodUnavailableException exception)
        {
            return Results.Conflict(new { state = "observing-day-unavailable", exception.ReasonCode });
        }
        catch (InvalidOperationException)
        {
            return Results.Conflict();
        }
        catch (Exception exception) when (exception is IOException or System.Data.Common.DbException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
}
