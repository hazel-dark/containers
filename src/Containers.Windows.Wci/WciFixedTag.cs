using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.Wci;

// Save and restore basic metadata around the tag update.
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
internal static class WciFixedTag
{
    private const int InvalidArgument = unchecked((int)0x80070057);
    private const int OutOfMemory = unchecked((int)0x8007000E);
    private const int ErrorAccessDenied = 5;

    internal static int Remove(string? path, uint tag) => Update(path, tag, remove: true);

    internal static int SetTombstone(string? path) => Update(path, WciSdk.IO_REPARSE_TAG_WCI_TOMBSTONE, remove: false);

    private static unsafe int Update(string? path, uint tag, bool remove)
    {
        if (path is null)
            return InvalidArgument;

        string nativePath;
        try
        {
            nativePath = WciReparsePoint.GetNativePath(path);
        }
        catch (OutOfMemoryException)
        {
            return OutOfMemory;
        }

        HANDLE file;
        fixed (char* name = nativePath)
        {
            file = WciSdk.CreateFile(new PCWSTR(name), (uint)FILE_ACCESS_RIGHTS.FILE_WRITE_ATTRIBUTES,
                FILE_SHARE_MODE.FILE_SHARE_READ, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS,
                default);
        }

        if ((nint)file == -1)
        {
            var error = Marshal.GetLastPInvokeError();
            if (remove || error != ErrorAccessDenied)
                return FromSystemError(error);

            try
            {
                return WciLayerEntryRecovery.SetTombstone(nativePath);
            }
            catch (OutOfMemoryException)
            {
                return OutOfMemory;
            }
        }

        try
        {
            FILE_BASIC_INFO basicInfo = default;

            var basicInfoSize = (uint)sizeof(FILE_BASIC_INFO);
            if (!WciSdk.GetFileInformationByHandleEx(file, FILE_INFO_BY_HANDLE_CLASS.FileBasicInfo, &basicInfo, basicInfoSize))
                return FromSystemError(Marshal.GetLastPInvokeError());

            // The x64 input is a tag followed by a zero data length and reserved field.
            ulong header = tag;
            if (remove)
            {
                uint bytesReturned;
                if (!WciSdk.DeviceIoControl(file, WciSdk.FSCTL_DELETE_REPARSE_POINT, &header, sizeof(ulong), null, 0, &bytesReturned, null))
                    return FromSystemError(Marshal.GetLastPInvokeError());

                basicInfo.FileAttributes &= ~(uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_REPARSE_POINT;
            }
            else
            {
                var hr = WciReparsePointWriter.SetMarkerData(file, [], tag);
                if (hr < 0)
                    return hr;
            }

            if (!WciSdk.SetFileInformationByHandle(file, FILE_INFO_BY_HANDLE_CLASS.FileBasicInfo, &basicInfo, basicInfoSize))
                return FromSystemError(Marshal.GetLastPInvokeError());

            return 0;
        }
        finally
        {
            WciSdk.CloseHandle(file);
        }
    }

    private static int FromSystemError(int error) => error <= 0 ? error : unchecked((int)0x80070000) | (error & 0xffff);
}
