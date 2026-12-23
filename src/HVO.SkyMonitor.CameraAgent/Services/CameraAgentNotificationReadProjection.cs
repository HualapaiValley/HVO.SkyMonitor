using HVO.SkyMonitor.CameraAgent.Common.Notifications;

namespace HVO.SkyMonitor.CameraAgent.Services;

internal static class CameraAgentNotificationReadProjection
{
    internal static OperatorNotificationsConfigurationSnapshot ForReader(
        OperatorNotificationsConfigurationSnapshot configuration)
        => configuration with
        {
            Options = ConfigurationOperatorNotificationConfigProvider.CloneOptions(
                configuration.Options, includeSmtpAddresses: false),
            Secrets = configuration.Secrets with { WebhookEndpointHost = null }
        };
}
