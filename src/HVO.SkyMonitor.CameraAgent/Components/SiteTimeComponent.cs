using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Components;

/// <summary>Site-clock presentation for components; unavailable deployment state uses a labeled UTC fallback.</summary>
public abstract class SiteTimeComponent : ComponentBase
{
    private IServiceProvider _siteServices = default!;
    private IObservingDayCalendarProvider? _observingDays;

    [Inject]
    protected IServiceProvider SiteServices
    {
        get => _siteServices;
        set
        {
            _siteServices = value;
            // Capture the provider while the circuit scope is live. Read Current on demand
            // so deployment changes still take effect on already rendered pages.
            _observingDays = value.GetService<IObservingDayCalendarProvider>();
        }
    }

    protected CameraAgentSiteTime SiteTime => new(_observingDays?.Current
        ?? ObservingDayCalendar.ForDeployment(null));
}
