using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Containers.Windows.WcStorage;

public static partial class WcStorageRegistryLayer
{
    /// <summary>Determines whether importing a layer with parents builds a merged base hive for each delta.</summary>
    /// <param name="baseLayerDirectory">The last directory in the native ordered parent list.</param>
    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    public static bool ShouldMaterializeParentHives(string baseLayerDirectory) => !ShouldProbeBaseLayer() || !WcStorageLayerCompatibility.SupportsDeltaHives(baseLayerDirectory);

    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    private static unsafe bool ShouldProbeBaseLayer()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            return false;

        uint policy = 1;
        const uint rtlRegistryControl = 2;
        const uint rtlQueryRegistryDirect = 0x20, rtlQueryRegistryTypeCheck = 0x100;
        const uint regDword = 4;

        var table = stackalloc RegistryQueryEntry[2];
        new Span<RegistryQueryEntry>(table, 2).Clear();
        fixed (char* name = "DeltaHivePolicy")
        {
            table[0].Flags = rtlQueryRegistryDirect | rtlQueryRegistryTypeCheck;
            table[0].Name = name;
            table[0].EntryContext = &policy;
            table[0].DefaultType = (regDword << 24) | regDword;
            table[0].DefaultData = &policy;
            table[0].DefaultLength = sizeof(uint);

            // Use the initialized value if the key or value cannot be read.
            _ = RtlQueryRegistryValuesEx(rtlRegistryControl, "Windows Containers", table, 0, 0);
        }

        return policy >= 2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct RegistryQueryEntry
    {
        internal nint QueryRoutine;
        internal uint Flags;
        internal char* Name;
        internal uint* EntryContext;
        internal uint DefaultType;
        internal uint* DefaultData;
        internal uint DefaultLength;
    }

    [LibraryImport("ntdll.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int RtlQueryRegistryValuesEx(uint relativeTo, string path, RegistryQueryEntry* entries, nint context, nint environment);
}
