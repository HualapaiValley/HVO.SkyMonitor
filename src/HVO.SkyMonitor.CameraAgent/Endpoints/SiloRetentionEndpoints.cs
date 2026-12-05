using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Data.Sqlite;

namespace HVO.SkyMonitor.CameraAgent.Endpoints;

internal static class SiloRetentionEndpoints
{
    internal static void MapSiloRetentionEndpoints(this RouteGroupBuilder parent, Func<HttpContext, IConfiguration, bool>? authorize = null)
    {
        var routes = parent.MapGroup("/silo/retention");
        routes.MapGet("/", (string? afterPin, HttpContext context, IConfiguration configuration, CancellationToken cancellationToken) =>
            ExecuteAsync(context, configuration, authorize, async retention =>
                Results.Ok(await retention.ReadSettingsAsync(afterPin, cancellationToken).ConfigureAwait(false))))
            .WithSiloAccess(authorize);
        routes.MapPost("/preview", (CameraAgentSiloRetentionPreview request, HttpContext context, IConfiguration configuration,
            CancellationToken cancellationToken) =>
            ExecuteAsync(context, configuration, authorize, async retention =>
                Results.Ok(await retention.PreviewAsync(request, cancellationToken).ConfigureAwait(false))))
            .WithSiloAccess(authorize);
        routes.MapPut("/policy", (CameraAgentSiloRetentionPolicy policy, HttpContext context, IConfiguration configuration,
            CancellationToken cancellationToken) =>
            ExecuteAsync(context, configuration, authorize, async retention =>
            {
                await retention.SetPolicyAsync(policy, cancellationToken).ConfigureAwait(false);
                return Results.NoContent();
            }, mutation: true)).WithSiloAccess(authorize, mutation: true);
        routes.MapPut("/pin", (CameraAgentSiloPin pin, HttpContext context, IConfiguration configuration, CancellationToken cancellationToken) =>
            ExecuteAsync(context, configuration, authorize, async retention =>
            {
                await retention.SetPinAsync(pin, cancellationToken).ConfigureAwait(false);
                return Results.NoContent();
            }, mutation: true)).WithSiloAccess(authorize, mutation: true);
        routes.MapGet("/dry-run", (DateTimeOffset asOfUtc, bool underPressure, HttpContext context, IConfiguration configuration,
            CancellationToken cancellationToken) =>
            ExecuteAsync(context, configuration, authorize, async retention =>
                Results.Ok(await retention.DryRunAsync(asOfUtc, underPressure, cancellationToken).ConfigureAwait(false))))
            .WithSiloAccess(authorize);
    }

    private static async Task<IResult> ExecuteAsync(HttpContext context, IConfiguration configuration,
        Func<HttpContext, IConfiguration, bool>? authorize, Func<ICameraAgentSiloRetention, ValueTask<IResult>> action,
        bool mutation = false)
    {
        if (SiloOperationsEndpoints.Refuse(context, configuration, authorize, mutation) is { } refused) return refused;
        context.Response.Headers.CacheControl = "no-store";
        var retention = context.RequestServices.GetService<ICameraAgentSiloRetention>();
        if (retention is null) return Results.NotFound();
        if (!retention.Ready) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        try
        {
            return await action(retention).ConfigureAwait(false);
        }
        catch (ArgumentException exception) when (exception.ParamName == nameof(CameraAgentSiloRetentionPolicy.CaptureProfiles))
        {
            return Results.Problem(detail: exception.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (ArgumentException)
        {
            return Results.BadRequest();
        }
        catch (InvalidOperationException)
        {
            return Results.Conflict();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or SiloDataException or SqliteException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
}
