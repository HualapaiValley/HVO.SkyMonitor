using HVO.SkyMonitor.CameraAgent.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components;

namespace HVO.SkyMonitor.CameraAgent.Components.Operations;

public sealed partial class OperationsEdit
{
    [Parameter, EditorRequired] public RenderFragment ChildContent { get; set; } = default!;
    [Parameter] public RenderFragment? ReadOnly { get; set; }

    internal static async Task<bool> CanEditAsync(IServiceProvider services)
    {
        var authentication = services.GetRequiredService<AuthenticationStateProvider>();
        var state = await authentication.GetAuthenticationStateAsync().ConfigureAwait(false);
        var authorization = services.GetRequiredService<IAuthorizationService>();
        return (await authorization.AuthorizeAsync(state.User, resource: null,
            CameraAgentAuthorizationPolicyNames.OperationsMutateV1).ConfigureAwait(false)).Succeeded;
    }
}
