using System.Reflection;
using System.Runtime.InteropServices;

namespace FlexDecoder.Signal;

/// <summary>
/// The one DLL import resolver of this assembly (.NET allows only one per assembly): each SDR
/// driver registers where else its library may be installed, and the resolver tries the normal
/// search path first, then those folders.
/// </summary>
internal static class NativeLibraries
{
    private static readonly Lock RegisterLock = new();
    private static readonly Dictionary<string, (string FileName, Func<IEnumerable<string>> Folders)> Libraries = new(StringComparer.OrdinalIgnoreCase);
    private static bool _installed;

    /// <summary>Registers <paramref name="name"/> (as in LibraryImport) with its DLL file name and the folders to try after the normal search.</summary>
    public static void Register(string name, string fileName, Func<IEnumerable<string>> folders)
    {
        lock (RegisterLock)
        {
            Libraries[name] = (fileName, folders);
            if (!_installed)
            {
                NativeLibrary.SetDllImportResolver(typeof(NativeLibraries).Assembly, Resolve);
                _installed = true;
            }
        }
    }

    /// <summary>Where SDR bundles put their DLLs on Windows: PothosSDR, then radioconda (per-user or all users).</summary>
    public static IEnumerable<string> SdrBundleFolders()
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PothosSDR", "bin");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "radioconda", "Library", "bin");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "radioconda", "Library", "bin");
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        (string FileName, Func<IEnumerable<string>> Folders) entry;
        lock (RegisterLock)
        {
            if (!Libraries.TryGetValue(name, out entry))
            {
                return 0;
            }
        }

        if (NativeLibrary.TryLoad(name, assembly, path, out var handle))
        {
            return handle;
        }

        foreach (var folder in entry.Folders())
        {
            if (NativeLibrary.TryLoad(Path.Combine(folder, entry.FileName), out handle))
            {
                return handle;
            }
        }

        return 0;
    }
}
