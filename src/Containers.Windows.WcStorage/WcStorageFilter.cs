using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Containers.Windows.WcStorage;

/// <summary>Manages named WCIFS instances on mounted volumes.</summary>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static partial class WcStorageFilter
{
    /// <summary>Detaches a WCIFS instance from a caller-controlled mounted volume.</summary>
    /// <param name="volumeMountPoint">The drive root, mounted folder, or volume GUID path with a trailing backslash. The first NUL ends the path.</param>
    /// <param name="mode">Zero selects the inner WCIFS instance. One selects the outer instance.</param>
    /// <returns>A signed HRESULT from volume resolution or filter detach. Success returns zero.</returns>
    public static unsafe int Detach(string? volumeMountPoint, uint mode)
    {
        const int invalidArgument = unchecked((int)0x80070057);

        var instanceName = mode switch
        {
            0 => "wcifs Instance",
            1 => "wcifs Outer Instance",
            _ => null,
        };
        if (instanceName is null || volumeMountPoint is null)
            return invalidArgument;

        // Room for a volume GUID path and its terminating NUL.
        const int volumeNameCapacity = 50;
        Span<char> volumeName = stackalloc char[volumeNameCapacity];
        volumeName.Clear();
        fixed (char* mount = volumeMountPoint, volume = volumeName)
        {
            if (!WcStorageSdk.GetVolumeNameForVolumeMountPoint(new PCWSTR(mount), new PWSTR(volume), volumeNameCapacity))
            {
                // Resolve failure leaves the volume name unspecified. Never submit it to FltLib.
                var error = Marshal.GetLastPInvokeError();
                return error == 0 ? unchecked((int)0x80004005) : FromWin32(error);
            }

            var length = volumeName.IndexOf('\0');
            if (length <= 0)
                return unchecked((int)0x8007000d); // ERROR_INVALID_DATA
            if (length == volumeNameCapacity - 1 && volumeName[1] == '\\')
                volumeName[1] = '?';

            fixed (char* filter = "wcifs", instance = instanceName)
            {
                var result = WcStorageSdk.FilterDetach(new PCWSTR(filter), new PCWSTR(volume), new PCWSTR(instance)).Value;
                return result < 0 ? result : 0;
            }
        }
    }
}
