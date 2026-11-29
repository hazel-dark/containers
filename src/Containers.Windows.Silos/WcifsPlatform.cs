namespace Containers.Windows.Silos;

internal static class WcifsPlatform
{
    internal const string WorkspaceSupportedVersion = "windows10.0.17763";
    internal const string WorkspaceBuilds = "Windows build 17763 or build 20348 and later";
    internal static bool UseManagedWorkspaceWci => OperatingSystem.IsWindows() && Environment.OSVersion.Version.Build == 17763;
}