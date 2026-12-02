namespace HVO.SkyMonitor.Deployment.Contracts;

/// <summary>Identity of the Linux x64 custom-script prerequisites shipped in the CameraAgent image.</summary>
public static class CameraAgentCustomScriptPackage
{
    public const string ImageLabel = "io.hvo.skymonitor.custom-script-package";
    public const string EnvironmentVariable = "HVO_CUSTOM_SCRIPT_PACKAGE";
    public const string X64Policy = "hvo-custom-script-linux-x64-v4";
}
