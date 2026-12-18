using System.IO;
using System.Reflection;

namespace FlexDecoder;

/// <summary>Where the app keeps its per-user files.</summary>
public static class AppPaths
{
    public static string Root { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FlexDecoder");

    public static string SettingsFile { get; } = Path.Combine(Root, "settings.json");

    public static string LogDirectory { get; } = Path.Combine(Root, "logs");

    public static string Version { get; } =
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";

    /// <summary><see cref="Version"/> without the "+commit" build metadata, for display.</summary>
    public static string DisplayVersion { get; } = Version.Split('+')[0];
}
