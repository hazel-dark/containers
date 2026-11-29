using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Containers.Windows.WcStorage;

public static partial class WcStorageRegistryLayer
{
    private static readonly string[] OrderedHiveNames = ["Software", "System", "DefaultUser", "Sam", "Security"];
    internal static ReadOnlySpan<string> HiveNames => OrderedHiveNames;

    /// <summary>Imports the five offline registry hives of a parentless layer into its Hives directory.</summary>
    /// <remarks>The delta files must already exist. A failure leaves earlier copies in place.</remarks>
    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    public static void ImportBaseHives(string layerRoot) => ImportBaseHives(layerRoot, existingDestination: null);

    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    private static unsafe void ImportBaseHives(string layerRoot, WcStorageImportDirectory? existingDestination)
    {
        ArgumentException.ThrowIfNullOrEmpty(layerRoot);
        if (layerRoot.Contains('\0'))
            throw new ArgumentException("The layer directory contains a NUL character.", nameof(layerRoot));

        var prefix = layerRoot + @"\Hives\";
        foreach (var name in HiveNames)
        {
            var source = prefix + name + "_Delta";
            var destination = prefix + name + "_Base";
            existingDestination?.ValidateExistingHive(layerRoot, name + "_Delta");
            existingDestination?.ValidateExistingHive(layerRoot, name + "_Base");
            fixed (char* from = source, to = destination)
            {
                if (WcStorageSdk.CopyFile(new PCWSTR(from), new PCWSTR(to), true))
                    continue;

                var hr = Marshal.GetHRForLastWin32Error();
                throw new IOException($"Could not copy the layer hive from '{source}' to '{destination}'.", hr != 0 ? hr : unchecked((int)0x80004005));
            }
        }
    }
}
