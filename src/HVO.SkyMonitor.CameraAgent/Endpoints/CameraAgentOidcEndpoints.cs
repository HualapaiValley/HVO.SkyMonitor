using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Authorization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.WebUtilities;

namespace HVO.SkyMonitor.CameraAgent.Endpoints;

internal static class CameraAgentOidcEndpoints
{
    internal static void MapCameraAgentOidcEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/auth/login", async (HttpContext context, string? returnUrl) =>
        {
            if (!IsLocalReturnUrl(returnUrl))
                return Results.BadRequest("returnUrl must be a local URL.");
            if (!context.Request.IsHttps)
                return Results.BadRequest("HVO sign-in requires HTTPS.");

            try
            {
                await context.ChallengeAsync(CameraAgentOidcAuthentication.OidcScheme,
                    new AuthenticationProperties { RedirectUri = Destination(context, returnUrl) });
                return Results.Empty;
            }
            catch (InvalidOperationException) when (!context.Response.HasStarted)
            {
                return Results.Problem("HVO sign-in is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).AllowAnonymous();

        endpoints.MapPost("/auth/logout", async (HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
                return Results.BadRequest("A valid antiforgery token is required.");

            var form = context.Request.HasFormContentType ? await context.Request.ReadFormAsync() : null;
            var returnUrl = form?["returnUrl"].FirstOrDefault();
            if (!IsLocalReturnUrl(returnUrl))
                return Results.BadRequest("returnUrl must be a local URL.");

            var destination = Destination(context, returnUrl);
            if (!CameraAgentOidcAuthentication.IsBrowser(context.User))
                return Results.LocalRedirect(destination);

            await context.SignOutAsync(CameraAgentOidcAuthentication.CookieScheme);
            try
            {
                await context.SignOutAsync(CameraAgentOidcAuthentication.OidcScheme,
                    new AuthenticationProperties { RedirectUri = destination });
                return Results.Empty;
            }
            catch (InvalidOperationException) when (!context.Response.HasStarted)
            {
                // The local session is already closed if discovery is unavailable.
                return Results.LocalRedirect(destination);
            }
        }).AllowAnonymous();
    }

    internal static void UseOidcBrowserAntiforgery(this IApplicationBuilder app)
    {
        app.Use(async (context, next) =>
        {
            var method = context.Request.Method;
            if (CameraAgentOidcAuthentication.IsBrowser(context.User)
                && !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method)
                && context.GetEndpoint()?.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(data => data.Policy is
                    CameraAgentAuthorizationPolicyNames.OperationsMutateV1 or CameraAgentAuthorizationPolicyNames.ApiKeyManagementV1) == true
                && !(context.Features.Get<IAntiforgeryValidationFeature>()?.IsValid
                    ?? await context.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context)))
            {
                await Results.BadRequest("A valid antiforgery token is required.").ExecuteAsync(context);
                return;
            }

            await next(context);
        });
    }

    internal static string LoginUrl(string? returnUrl)
        => IsLocalReturnUrl(returnUrl) && returnUrl is not null
            ? QueryHelpers.AddQueryString("auth/login", "returnUrl", returnUrl)
            : "auth/login";

    internal static bool IsLocalReturnUrl(string? value)
    {
        if (value is null)
            return true;
        if (value.Length == 0 || value[0] != '/' || value.Any(char.IsControl) || value.Contains('\\'))
            return false;

        var decoded = Uri.UnescapeDataString(value);
        return !decoded.StartsWith("//", StringComparison.Ordinal) && !decoded.Contains('\\') && !decoded.Any(char.IsControl);
    }

    private static string Destination(HttpContext context, string? returnUrl) => returnUrl ?? context.Request.PathBase + "/";
}
