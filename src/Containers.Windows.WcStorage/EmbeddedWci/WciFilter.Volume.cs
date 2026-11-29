using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Containers.Windows.WcStorage;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.Wci;

internal enum WciFilterInstance : uint
{
    Inner = 0,
    Outer = 1,
}

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
internal static partial class WciFilter
{
    private const int InvalidData = unchecked((int)0x8007000D);
    private static readonly HANDLE InvalidHandle = new HANDLE(-1);

    private static string? InstanceName(uint mode) => mode switch
    {
        (uint)WciFilterInstance.Inner => "wcifs Instance",
        (uint)WciFilterInstance.Outer => "wcifs Outer Instance",
        _ => null,
    };

    private static int FromWin32(int error) => error <= 0 ? error : unchecked((int)0x80070000) | (error & 0xffff);

    private static int FromFailedWin32(int error) => error == 0 ? unchecked((int)0x80004005) : FromWin32(error);

    private static unsafe int OpenExistingPath(string? path, uint access, out HANDLE file)
    {
        file = InvalidHandle;

        fixed (char* name = path)
        {
            file = WcStorageSdk.CreateFile(new PCWSTR(name), access, FILE_SHARE_MODE.FILE_SHARE_READ, null,
                FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT,
                default);
            return file == InvalidHandle ? FromFailedWin32(Marshal.GetLastPInvokeError()) : 0;
        }
    }

    private static unsafe int AttachFileVolume(HANDLE file, string instance, bool useNtFacility, out bool created)
    {
        fixed (char* instanceName = instance)
            return WcStorageFilter.AttachInstanceFromFile(file, new PCWSTR(instanceName), !useNtFacility, out created);
    }
}
