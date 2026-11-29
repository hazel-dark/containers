using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Containers.Windows.WcStorage;

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
internal static class WcStorageLocalDrive
{
    // Only the first entry in the MULTI_SZ is the current mapping. A SUBST mapping
    // includes another DOS path, while a network mapping has a suffix below the device.
    internal static unsafe string GetDeviceName(ReadOnlySpan<char> drive)
    {
        const string device = @"\Device\";

        var name = drive.ToString();
        Span<char> targets = stackalloc char[512];
        while (true)
        {
            uint length;
            fixed (char* driveName = name)
            fixed (char* buffer = targets)
                length = WcStorageSdk.QueryDosDevice(new PCWSTR(driveName), new PWSTR(buffer), (uint)targets.Length);
            if (length != 0)
            {
                var end = targets[..(int)length].IndexOf('\0');
                if (end <= device.Length || !targets[..end].StartsWith(device, StringComparison.OrdinalIgnoreCase) || targets[device.Length..end].Contains('\\'))
                    throw new ArgumentException($"Drive '{name}' needs a direct local device mapping.", nameof(drive));

                return targets[..end].ToString();
            }

            var error = Marshal.GetLastPInvokeError();
            if (error != (int)WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER || targets.Length == Array.MaxLength)
                throw WcStorageOfflineRegistry.RegistryError((uint)error, "QueryDosDeviceW", name);

            targets = new char[(int)Math.Min(2L * targets.Length, Array.MaxLength)];
        }
    }
}
