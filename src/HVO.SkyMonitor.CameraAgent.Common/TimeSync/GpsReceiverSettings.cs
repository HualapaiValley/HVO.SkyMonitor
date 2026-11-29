using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace HVO.SkyMonitor.CameraAgent.Common.TimeSync;

public sealed partial record GpsReceiverSettings(bool Enabled, string Device, int BaudRate, bool UsePps)
{
    public const string SectionKey = TimeSyncSettings.SectionKey + ":Gps";
    public static GpsReceiverSettings Default { get; } = new(false, string.Empty, 9600, false);

    private string? MalformedBooleanKey { get; init; }

    public string? Validate()
    {
        if (MalformedBooleanKey is { } key)
            return $"Set {SectionKey}:{key} to true or false.";
        if (Device is null || Device.Length > 255 || ((Enabled || Device.Length > 0) && !DevicePath().IsMatch(Device)))
            return "Enter a numbered serial device such as /dev/ttyUSB0 or /dev/pts/0.";
        return BaudRate is 4800 or 9600 or 38400 or 115200 ? null : "Choose a supported baud rate.";
    }

    internal static GpsReceiverSettings Read(IConfigurationSection section)
    {
        var enabled = section["Enabled"];
        var pps = section["UsePps"];
        var baud = section["BaudRate"];
        // A malformed option disables device access until corrected. Keep it visible as invalid configuration.
        bool usePps = false;
        int rate = Default.BaudRate;
        bool active = false;
        var validEnabled = enabled is null || bool.TryParse(enabled, out active);
        var validPps = pps is null || bool.TryParse(pps, out usePps);
        var validBaud = baud is null || int.TryParse(baud, NumberStyles.None, CultureInfo.InvariantCulture, out rate);
        var malformedBooleanKey = !validEnabled ? "Enabled" : !validPps ? "UsePps" : null;
        return new(active || malformedBooleanKey is not null || !validBaud, section["Device"] ?? string.Empty, rate, usePps)
        {
            MalformedBooleanKey = malformedBooleanKey,
        };
    }

    [GeneratedRegex(@"\A/dev/(?:tty(?:S|USB|ACM|AMA)|pts/)[0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex DevicePath();
}
