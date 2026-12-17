using HVO.SkyMonitor.CameraAgent.Authentication;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace HVO.SkyMonitor.CameraAgent.Components.Account.IdentityShared;

public partial class ManageNavMenu
{
    [CascadingParameter]
    private Task<AuthenticationState>? AuthenticationStateTask { get; set; }

    private bool IsOidcSession { get; set; }

    protected override async Task OnParametersSetAsync()
    {
        IsOidcSession = AuthenticationStateTask is not null
            && CameraAgentOidcAuthentication.IsBrowser((await AuthenticationStateTask).User);
    }
}
