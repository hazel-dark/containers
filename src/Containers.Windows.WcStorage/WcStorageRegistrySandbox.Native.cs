using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Wdk.System.OfflineRegistry;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using OfflineRegistrySdk = Windows.Wdk.WcStorageSdk;

namespace Containers.Windows.WcStorage;

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
internal static partial class WcStorageOfflineRegistry
{
    internal const uint DeltaHiveFormat = 1;

    [LibraryImport("offreg.dll", EntryPoint = "ORCreateHiveEx")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial uint CreateHive(out nint hive, uint options);

    [LibraryImport("offreg.dll", EntryPoint = "ORSaveHiveToHandle")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial uint SaveHiveToHandle(nint hive, nint file, uint major, uint minor, uint options);

    [LibraryImport("offreg.dll", EntryPoint = "OROpenHiveByHandle")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial uint OpenHiveByHandle(nint file, out nint hive);

    internal static void CloseHive(nint hive)
    {
        if (hive == 0)
            return;

        var status = (uint)OfflineRegistrySdk.ORCloseHive((ORHKEY)hive);
        if (status == 0)
            return;

        Exception? diagnostic = null;
        try
        {
            diagnostic = RegistryError(status, "ORCloseHive");
        }
        finally
        {
            Debug.Fail("Could not close the offline registry hive.", diagnostic?.ToString());
        }
    }

    internal static unsafe HANDLE OpenRegistryFile(string path, uint access, FILE_CREATION_DISPOSITION disposition, FILE_FLAGS_AND_ATTRIBUTES flags)
    {
        // Use the extended path for the file open only.
        const string extendedPrefix = @"\\?\";

        var nativePath = path.Length >= 248 && !path.StartsWith(extendedPrefix, StringComparison.Ordinal) ? extendedPrefix + path : path;

        fixed (char* name = nativePath)
        {
            var file = WcStorageSdk.CreateFile(new PCWSTR(name), access, FILE_SHARE_MODE.FILE_SHARE_READ, null, disposition, flags, default);
            if ((nint)file == -1)
                throw RegistryError((uint)Marshal.GetLastPInvokeError(), "CreateFileW", path);

            return file;
        }
    }

    internal static void CheckOfflineStatus(uint status, string operation)
    {
        if (status != 0)
            throw RegistryError(status, operation);
    }

    internal static IOException RegistryError(uint status, string operation, string? path = null)
    {
        var error = unchecked((int)status);
        var hresult = error switch
        {
            0 => unchecked((int)0x80004005),
            > 0 => unchecked((int)0x80070000) | (error & 0xffff),
            _ => error,
        };
        var subject = path is null ? operation : $"{operation} for '{path}'";
        return new IOException($"{subject} failed (0x{hresult:X8}).", hresult);
    }
}
