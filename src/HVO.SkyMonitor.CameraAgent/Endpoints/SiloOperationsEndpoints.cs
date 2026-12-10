using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.AspNetCore.Antiforgery;

namespace HVO.SkyMonitor.CameraAgent.Endpoints;

internal static class SiloOperationsEndpoints
{
    internal static void MapSiloOperationsEndpoints(this RouteGroupBuilder operations)
    {
        operations.MapSiloStatusEndpoint();
        operations.MapSiloRetentionEndpoints();
        operations.MapSiloRestoreEndpoints();
    }

    internal static void MapSiloStatusEndpoint(this RouteGroupBuilder parent, Func<HttpContext, IConfiguration, bool>? authorize = null)
    {
        parent.MapGet("/silo/status", (HttpContext context, IConfiguration configuration) =>
        {
            if (Refuse(context, configuration, authorize, mutation: false) is { } refused) return refused;
            var silo = context.RequestServices.GetService<ICameraAgentSiloOperations>();
            if (silo is null) return Results.NotFound();
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(silo.ReadStatus());
        }).WithSiloAccess(authorize);
    }

    internal static RouteHandlerBuilder WithSiloAccess(this RouteHandlerBuilder route,
        Func<HttpContext, IConfiguration, bool>? authorize = null, bool mutation = false)
    {
        if (authorize is not null) return route;
        if (mutation) route.WithMetadata(SiloAntiforgeryMetadata.Instance);
        return route.RequireAuthorization(mutation
            ? CameraAgentAuthorizationPolicyNames.OperationsMutateV1
            : CameraAgentAuthorizationPolicyNames.OperationsReadV1);
    }

    internal static IResult? Refuse(HttpContext context, IConfiguration configuration,
        Func<HttpContext, IConfiguration, bool>? authorize, bool mutation)
    {
        if (authorize is not null) return authorize(context, configuration) ? null : Results.Unauthorized();
        return mutation && !CameraAgentCredentialAccess.IsForgeryProtected(context)
            ? Results.BadRequest() : null;
    }

    private sealed class SiloAntiforgeryMetadata : IAntiforgeryMetadata
    {
        internal static SiloAntiforgeryMetadata Instance { get; } = new();

        public bool RequiresValidation => true;
    }
}
