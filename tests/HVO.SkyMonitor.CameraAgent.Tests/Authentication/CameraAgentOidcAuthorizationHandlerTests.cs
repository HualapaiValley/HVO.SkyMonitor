using System.Security.Claims;
using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Authentication;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Hosting")]
public sealed class CameraAgentOidcAuthorizationHandlerTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task PoliciesDistinguishRolesAndCredentialTypesAsync(bool viewer, bool admin)
    {
        var settings = new OidcSettings { Authority = "https://idp.invalid", ClientId = "browser" };
        var claims = new List<Claim> { new("iss", settings.Authority), new("sub", "user") };
        if (viewer) claims.Add(new(settings.RoleClaimType, settings.ViewerRole));
        if (admin) claims.Add(new(settings.RoleClaimType, settings.AdminRole));

        var services = new ServiceCollection().AddLogging().AddCameraAgentAuthorization()
            .AddSingleton<IAuthorizationHandler>(new CameraAgentOidcAuthorizationHandler(settings, TimeProvider.System));
        using var provider = services.BuildServiceProvider();
        var policies = provider.GetRequiredService<IAuthorizationPolicyProvider>();
        string[] policyNames =
        [
            CameraAgentAuthorizationPolicyNames.OperationsReadV1,
            CameraAgentAuthorizationPolicyNames.OperationsMutateV1,
            CameraAgentAuthorizationPolicyNames.ApiKeyManagementV1,
            CameraAgentAuthorizationPolicyNames.OwnerBootstrapReadV1
        ];

        foreach (var policyName in policyNames)
        {
            var policy = (await policies.GetPolicyAsync(policyName).ConfigureAwait(false))!;
            var machineRoute = policyName is CameraAgentAuthorizationPolicyNames.OperationsReadV1
                or CameraAgentAuthorizationPolicyNames.OperationsMutateV1;
            var resource = new DefaultHttpContext();
            resource.Request.Path = "/api/v1/operations/test";
            resource.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new AuthorizeAttribute(policyName)), "test"));
            foreach (var scheme in new[] { CameraAgentOidcAuthentication.CookieScheme, CameraAgentOidcAuthentication.ApiScheme })
            {
                var identity = new ClaimsIdentity(claims, scheme) { BootstrapContext = DateTimeOffset.UtcNow.AddMinutes(1) };
                var user = new ClaimsPrincipal(identity);
                var context = new AuthorizationHandlerContext(policy.Requirements, user, resource);
                await new CameraAgentOidcAuthorizationHandler(settings, TimeProvider.System).HandleAsync(context).ConfigureAwait(false);
                // The handler only satisfies credential and owner requirements. Authentication is a separate requirement.
                var canAuthorize = !context.PendingRequirements.Any(requirement =>
                    requirement is CredentialRequirement or SiteOwnerRequirement);
                var expected = scheme == CameraAgentOidcAuthentication.CookieScheme
                    ? admin || (viewer && policyName == CameraAgentAuthorizationPolicyNames.OperationsReadV1)
                    : admin && machineRoute;
                Assert.AreEqual(expected, canAuthorize, $"{policyName} / {scheme} / Viewer={viewer} / Admin={admin}");
            }
        }
    }

    [TestMethod]
    [DataRow("", 10, false)]
    [DataRow(" ", 10, false)]
    [DataRow("Observer", -1, false)]
    [DataRow("Observer", 10, true)]
    public async Task ViewerRequiresConfiguredRoleAndUnexpiredBrowserTicketAsync(string role, int seconds, bool expected)
    {
        var settings = new OidcSettings { Authority = "https://idp.invalid", ClientId = "browser", ViewerRole = role };
        var now = TimeProvider.System.GetUtcNow();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("iss", settings.Authority), new Claim(settings.RoleClaimType, role)],
            CameraAgentOidcAuthentication.CookieScheme)
        { BootstrapContext = now.AddSeconds(seconds) });
        var context = new AuthorizationHandlerContext([CredentialRequirement.ReadAccess], principal, null);
        await new CameraAgentOidcAuthorizationHandler(settings, TimeProvider.System).HandleAsync(context).ConfigureAwait(false);
        Assert.AreEqual(expected, context.HasSucceeded);
    }
}
