using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.Wci;

public static class WciReparsePoint
{
    private const int InvalidArgument = unchecked((int)0x80070057);
    private const int GeneralFailure = unchecked((int)0x80004005);
    private const int OutOfMemory = unchecked((int)0x8007000E);
    private const int BadPathname = unchecked((int)0x800700A1);
    private const int KeyDeleted = unchecked((int)0x800703FA);
    private const int FileCorrupt = unchecked((int)0x80070570);
    private const int InsufficientBuffer = unchecked((int)0x8007007A);

    private const int ReparseHeaderSize = 8;
    private const int FormatVersionSize = sizeof(uint);
    private const int NameCountOffset = sizeof(uint) + 16;
    private const int PackedHeaderSize = NameCountOffset + sizeof(ushort);
    private const int ReparsePayloadHeaderSize = FormatVersionSize + PackedHeaderSize;

    /// <summary>Reads a file or directory's WCI reparse data through the filesystem.</summary>
    /// <param name="path">The UTF-16 path to the reparse point. The first NUL ends the path.</param>
    /// <param name="data">The destination for the packed flags, layer ID, UTF-16 count, and UTF-16 name.</param>
    /// <param name="dataSize">The input capacity in bytes. Receives the required size on success or insufficient capacity.</param>
    /// <returns>The HRESULT for the operation.</returns>
    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    public static unsafe int WciReadReparsePointData(string? path, Span<byte> data, ref ushort dataSize)
    {
        if (path is null || dataSize > data.Length)
            return InvalidArgument;

        byte[] record;
        string nativePath;

        try
        {
            record = new byte[WciSdk.MAXIMUM_REPARSE_DATA_BUFFER_SIZE];
            nativePath = GetNativePath(path);
        }
        catch (OutOfMemoryException)
        {
            return OutOfMemory;
        }

        uint bytesReturned;
        fixed (char* name = nativePath)
        fixed (byte* buffer = record)
        {
            var file = WciSdk.CreateFile(new PCWSTR(name), (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES,
                FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE, null,
                FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT,
                default);
            if ((nint)file == -1)
                return LastError();

            try
            {
                if (!WciSdk.DeviceIoControl(file, WciSdk.FSCTL_GET_REPARSE_POINT, null, 0, buffer, (uint)record.Length, &bytesReturned, null))
                    return LastError();
            }
            finally
            {
                WciSdk.CloseHandle(file);
            }
        }

        if (bytesReturned > record.Length)
            return FileCorrupt;

        return CopyData(record.AsSpan(0, (int)bytesReturned), data, ref dataSize);
    }

    internal static string GetNativePath(string path)
    {
        const string extendedPrefix = @"\\?\";

        var terminator = path.IndexOf('\0');
        if (terminator >= 0)
            path = path[..terminator];

        return path.Length >= 248 && !path.StartsWith(extendedPrefix, StringComparison.Ordinal) ? string.Concat(extendedPrefix, path) : path;
    }

    internal static int CopyData(ReadOnlySpan<byte> record, Span<byte> data, ref ushort dataSize)
    {
        if (record.Length < sizeof(uint))
            return FileCorrupt;

        var tag = BinaryPrimitives.ReadUInt32LittleEndian(record);
        if (tag == WciSdk.IO_REPARSE_TAG_WCI_TOMBSTONE)
            return KeyDeleted;
        if (tag is not (WciSdk.IO_REPARSE_TAG_WCI or WciSdk.IO_REPARSE_TAG_WCI_1 or WciSdk.IO_REPARSE_TAG_WCI_LINK or WciSdk.IO_REPARSE_TAG_WCI_LINK_1))
            return BadPathname;

        if (record.Length < ReparseHeaderSize + ReparsePayloadHeaderSize)
            return FileCorrupt;

        int payloadSize = BinaryPrimitives.ReadUInt16LittleEndian(record[sizeof(uint)..]);
        if (payloadSize < ReparsePayloadHeaderSize || payloadSize > record.Length - ReparseHeaderSize)
            return FileCorrupt;

        var payload = record.Slice(ReparseHeaderSize, payloadSize);
        if (BinaryPrimitives.ReadUInt32LittleEndian(payload) > 1)
            return FileCorrupt;

        var packedData = payload[FormatVersionSize..];
        int nameSize = BinaryPrimitives.ReadUInt16LittleEndian(packedData[NameCountOffset..]);
        if ((nameSize & 1) != 0 || nameSize > packedData.Length - PackedHeaderSize)
            return FileCorrupt;

        var requiredSize = (ushort)(PackedHeaderSize + nameSize);
        if (dataSize < requiredSize)
        {
            dataSize = requiredSize;
            return InsufficientBuffer;
        }

        packedData[..requiredSize].CopyTo(data);
        BinaryPrimitives.WriteUInt16LittleEndian(data[NameCountOffset..], (ushort)(nameSize / sizeof(char)));
        dataSize = requiredSize;
        return 0;
    }

    private static int LastError()
    {
        var error = Marshal.GetLastPInvokeError();

        // A failed open or read supplies no record for the export to decode, even when last error is zero.
        if (error == 0)
            return GeneralFailure;

        return error < 0 ? error : unchecked((int)0x80070000) | (error & 0xFFFF);
    }
}
