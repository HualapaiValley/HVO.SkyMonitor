using System.Net;
using HVO.SkyMonitor.Common.Configuration;
using Microsoft.AspNetCore.HttpOverrides;

namespace HVO.SkyMonitor.CameraAgent.Configuration;

internal static class CameraAgentForwardedHeaders
{
    internal static bool Configure(IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("ForwardedHeaders");
        var legacy = configuration.GetSection(DeploymentReverseProxyOptions.SectionName)
            .Get<DeploymentReverseProxyOptions>() ?? new();
        var hosts = ReadList(section, "AllowedHosts");
        var proxies = ReadList(section, "KnownProxies").Select(ParseProxy).ToArray();
        var networks = ReadList(section, "KnownNetworks").Select(ParseNetwork).ToArray();
        if (hosts.Any(host => Uri.CheckHostName(host) == UriHostNameType.Unknown || host.Contains('*')
            || (IPAddress.TryParse(host, out var address) && IsUnspecified(address))))
            throw new InvalidOperationException("ForwardedHeaders:AllowedHosts must contain explicit host names or addresses without ports.");

        if (legacy.Enabled)
        {
            if (legacy.TrustedProxies.Count == 0)
                throw new InvalidOperationException("ReverseProxy:TrustedProxies requires explicit proxy IP addresses.");
            var legacyProxies = legacy.TrustedProxies.Select(ParseProxy).ToArray();
            if (proxies.Length + networks.Length == 0)
                proxies = legacyProxies;
        }

        // Keep legacy opt-in and validate configuration before the host starts.
        var enabled = section.GetValue<bool?>("Enabled")
            ?? (section.Exists() || legacy.Enabled || configuration.GetValue<bool>("FORWARDEDHEADERS_ENABLED"));
        services.PostConfigure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = enabled
                ? ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost
                : ForwardedHeaders.None;
            options.ForwardLimit = 1;
            options.AllowedHosts = hosts.Length > 0 ? hosts : ["localhost", "127.0.0.1", "[::1]"];
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
#pragma warning disable ASPDEPR005
            options.KnownNetworks.Clear();
#pragma warning restore ASPDEPR005
            if (proxies.Length + networks.Length == 0)
            {
                options.KnownProxies.Add(IPAddress.IPv6Loopback);
                options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Loopback, 8));
            }
            else
            {
                foreach (var proxy in proxies)
                    options.KnownProxies.Add(proxy);
                foreach (var network in networks)
                    options.KnownIPNetworks.Add(network);
            }
        });

        // The environment switch inserts its own middleware through a startup filter.
        return enabled && !configuration.GetValue<bool>("FORWARDEDHEADERS_ENABLED");
    }

    private static string[] ReadList(IConfigurationSection section, string key)
    {
        var values = section.GetSection(key);
        if (!string.IsNullOrWhiteSpace(values.Value))
            throw new InvalidOperationException($"ForwardedHeaders:{key} requires indexed entries.");
        return (values.Get<string[]>() ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
    }

    private static IPAddress ParseProxy(string value)
        => IPAddress.TryParse(value, out var address) && !IsUnspecified(address)
            ? address : throw new InvalidOperationException("ForwardedHeaders proxy entries must be explicit IP addresses.");

    private static System.Net.IPNetwork ParseNetwork(string value)
        => System.Net.IPNetwork.TryParse(value, out var network) && network.PrefixLength > 0 && !IsUnspecified(network.BaseAddress)
            ? network : throw new InvalidOperationException("ForwardedHeaders:KnownNetworks requires explicit CIDR networks with nonzero prefixes.");

    private static bool IsUnspecified(IPAddress address)
        => address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || (address.IsIPv4MappedToIPv6 && address.MapToIPv4().Equals(IPAddress.Any));
}
