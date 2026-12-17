namespace HVO.SkyMonitor.CameraAgent.Common.Automation;

internal static class AutomationIdentifier
{
    internal static bool IsValid(string? value, int maximumLength)
        => !string.IsNullOrEmpty(value)
           && value.Length <= maximumLength
           && char.IsAsciiLetterLower(value[0])
           && char.IsAsciiLetterOrDigit(value[^1])
           && value.All(static character =>
               char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character is '-' or '.');
}
