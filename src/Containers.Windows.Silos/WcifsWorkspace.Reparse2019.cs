using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Windows.Wdk.Storage.FileSystem;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.IO;
using Wdk = Windows.Wdk.PInvoke;

namespace Containers.Windows.Silos;

public static unsafe partial class WcifsWorkspace
{
    private const int MarkerInvalidArgument = unchecked((int)0x80070057);
    private const int MarkerGeneralFailure = unchecked((int)0x80004005);
    private const int MarkerOutOfMemory = unchecked((int)0x8007000E);
    private const int ReparseHeaderSize = 8;
    private const int MarkerFormatSize = sizeof(uint);
    private const int MarkerNameCountOffset = sizeof(uint) + 16;
    private const int MarkerPackedHeaderSize = MarkerNameCountOffset + sizeof(ushort);
    private const int MarkerPayloadHeaderSize = MarkerFormatSize + MarkerPackedHeaderSize;
    private const FILE_ACCESS_RIGHTS MarkerWriteAccess = FILE_ACCESS_RIGHTS.FILE_WRITE_ATTRIBUTES;
    private static readonly Guid HostMarkerLayerId = new Guid("8264f677-40b0-4ca5-bf9a-944ac2da8087");
    private static readonly Guid LiteralPathMarkerLayerId = new Guid("428e9592-c2cd-49d9-9da3-54e0b3f65777");

    // Workspace specialization of Containers.Windows.Wci's WciSetReparsePointDataEx.
    private static int SetRootMarker2019(string view, Guid layerId)
    {
        if (layerId == HostMarkerLayerId || layerId == LiteralPathMarkerLayerId)
            return MarkerInvalidArgument;

        Span<byte> record = stackalloc byte[ReparseHeaderSize + MarkerPayloadHeaderSize];
        record.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(record, PInvoke.IO_REPARSE_TAG_WCI);
        BinaryPrimitives.WriteUInt16LittleEndian(record[sizeof(uint)..], MarkerPayloadHeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(record[ReparseHeaderSize..], 1);

        // Flags and name count are zero for a new workspace root.
        layerId.TryWriteBytes(record.Slice(ReparseHeaderSize + MarkerFormatSize + sizeof(uint), 16));

        try
        {
            const FILE_ACCESS_RIGHTS access = MarkerWriteAccess | FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES | FILE_ACCESS_RIGHTS.SYNCHRONIZE;

            var hr = OpenMarkerEntry(view, access, out var file);
            if (hr == RootMarkerRecovery.AccessDenied)
                return RootMarkerRecovery.SetAfterDenied(view, record);
            if (hr < 0)
                return hr;

            try
            {
                hr = WriteMarkerRecord(file, record, out var original);
                return hr < 0 ? hr : RestoreMarkerBasicInfo(file, original);
            }
            finally
            {
                PInvoke.CloseHandle(file);
            }
        }
        catch (OutOfMemoryException)
        {
            return MarkerOutOfMemory;
        }
    }

    private static int OpenMarkerEntry(string view, FILE_ACCESS_RIGHTS access, out HANDLE file)
    {
        file = default;

        // Resolve the ordinary scratch parent before opening the marker without following
        // reparse points. The host may have mounted its volume at a directory.
        const string prefix = @"\\?\Volume";

        var path = view.AsSpan();
        var separator = prefix.Length + 38; // braced volume GUID
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || path.Length <= separator + 1 || path[separator] != '\\' || !Guid.TryParseExact(path[prefix.Length..separator], "B", out _))
            return MarkerInvalidArgument;

        var relative = path[(separator + 1)..];
        foreach (var range in relative.Split('\\'))
        {
            var component = relative[range];
            if (component.IsEmpty || component[^1] is '.' or ' ' || component.IndexOfAny("/:*?\"<>|") >= 0)
                return MarkerInvalidArgument;

            foreach (var character in component)
            {
                if (character < ' ')
                    return MarkerInvalidArgument;
            }
        }

        var hr = GetMarkerDevicePath(path[4..separator], path[separator..], out var nativePath);
        if (hr < 0)
            return hr;

        var options = NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_REPARSE_POINT;
        if ((access & MarkerWriteAccess) != 0)
            options |= NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_FOR_BACKUP_INTENT;
        if ((access & FILE_ACCESS_RIGHTS.SYNCHRONIZE) != 0)
            options |= NTCREATEFILE_CREATE_OPTIONS.FILE_SYNCHRONOUS_IO_NONALERT;

        HANDLE entry = default;
        IO_STATUS_BLOCK io = default;
        fixed (char* chars = nativePath)
        {
            var name = new UNICODE_STRING
            {
                Length = (ushort)(nativePath.Length * sizeof(char)),
                MaximumLength = (ushort)(nativePath.Length * sizeof(char)),
                Buffer = new PWSTR(chars),
            };
            var attributes = NativeBuffer.ObjectAttributes(&name, attributes: OBJECT_ATTRIBUTE_FLAGS.OBJ_CASE_INSENSITIVE | OBJECT_ATTRIBUTE_FLAGS.OBJ_DONT_REPARSE);
            var status = Wdk.NtCreateFile(&entry, access, &attributes, &io, null, default, FILE_SHARE_MODE.FILE_SHARE_READ, NTCREATEFILE_CREATE_DISPOSITION.FILE_OPEN, options, null, 0).Value;
            if (status < 0)
                return MarkerHResult((int)PInvoke.RtlNtStatusToDosError(new NTSTATUS(status)));
        }

        file = entry;
        return 0;
    }

    private static int GetMarkerDevicePath(ReadOnlySpan<char> device, ReadOnlySpan<char> suffix, out string nativePath)
    {
        const string diskDevicePrefix = @"\Device\HarddiskVolume";
        const int insufficientBuffer = 122;
        const int nameTooLong = unchecked((int)0x800700CE);
        nativePath = string.Empty;

        Span<char> deviceName = stackalloc char[device.Length + 1];
        device.CopyTo(deviceName);
        deviceName[^1] = '\0';

        Span<char> mappings = stackalloc char[512];
        uint length;
        while (true)
        {
            fixed (char* name = deviceName)
            fixed (char* mapping = mappings)
                length = PInvoke.QueryDosDevice(new PCWSTR(name), new PWSTR(mapping), (uint)mappings.Length);

            if (length != 0)
                break;

            var error = Marshal.GetLastPInvokeError();
            if (error != insufficientBuffer || mappings.Length == Array.MaxLength)
                return MarkerHResult(error);

            mappings = new char[(int)Math.Min(2L * mappings.Length, Array.MaxLength)];
        }

        var end = mappings[..(int)length].IndexOf('\0');
        if (end <= diskDevicePrefix.Length || !mappings[..end].StartsWith(diskDevicePrefix, StringComparison.OrdinalIgnoreCase))
            return MarkerInvalidArgument;

        foreach (var digit in mappings[diskDevicePrefix.Length..end])
        {
            if (!char.IsAsciiDigit(digit))
                return MarkerInvalidArgument;
        }

        if (suffix.Length > ushort.MaxValue / sizeof(char) - end)
            return nameTooLong;

        nativePath = string.Concat(mappings[..end], suffix);
        return 0;
    }

    private static int WriteMarkerRecord(HANDLE file, ReadOnlySpan<byte> record, out FILE_BASIC_INFO original)
    {
        var hr = ReadMarkerBasicInfo(file, out original);
        if (hr < 0)
            return hr;

        fixed (byte* buffer = record)
        {
            if (!PInvoke.DeviceIoControl(file, PInvoke.FSCTL_SET_REPARSE_POINT, buffer, (uint)record.Length, null, 0, null, null))
                return SiloException.FromWin32(Marshal.GetLastPInvokeError());
        }

        return 0;
    }

    private static int ReadMarkerBasicInfo(HANDLE file, out FILE_BASIC_INFO info)
    {
        info = default;
        fixed (FILE_BASIC_INFO* basic = &info)
            return PInvoke.GetFileInformationByHandleEx(file, FILE_INFO_BY_HANDLE_CLASS.FileBasicInfo, basic, (uint)sizeof(FILE_BASIC_INFO)) ? 0 : MarkerLastError();
    }

    private static int RestoreMarkerBasicInfo(HANDLE file, FILE_BASIC_INFO info) =>
        PInvoke.SetFileInformationByHandle(file, FILE_INFO_BY_HANDLE_CLASS.FileBasicInfo, &info, (uint)sizeof(FILE_BASIC_INFO)) ? 0 : MarkerLastError();

    // Workspace specialization of Containers.Windows.Wci's WciReadReparsePointData.
    private static int ReadRootMarker2019(string? view, Span<byte> data, ref ushort size)
    {
        if (view is null || size > data.Length)
            return MarkerInvalidArgument;

        byte[] record;
        string nativePath;

        try
        {
            record = new byte[PInvoke.MAXIMUM_REPARSE_DATA_BUFFER_SIZE];
            nativePath = view.Length >= 248 ? @"\\?\" + view : view;
        }
        catch (OutOfMemoryException)
        {
            return MarkerOutOfMemory;
        }

        uint bytesReturned;
        fixed (char* name = nativePath)
        fixed (byte* buffer = record)
        {
            var file = PInvoke.CreateFile(new PCWSTR(name), (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES,
                FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE, null,
                FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT);
            if ((nint)file == -1)
                return MarkerLastError();

            try
            {
                if (!PInvoke.DeviceIoControl(file, PInvoke.FSCTL_GET_REPARSE_POINT, null, 0, buffer, (uint)record.Length, &bytesReturned, null))
                    return MarkerLastError();
            }
            finally
            {
                PInvoke.CloseHandle(file);
            }
        }

        const int fileCorrupt = unchecked((int)0x80070570);
        return bytesReturned > record.Length ? fileCorrupt : CopyMarkerData(record.AsSpan(0, (int)bytesReturned), data, ref size);
    }

    private static bool IsWciPlaceholderTag(uint tag) => tag is PInvoke.IO_REPARSE_TAG_WCI or PInvoke.IO_REPARSE_TAG_WCI_1 or PInvoke.IO_REPARSE_TAG_WCI_LINK or PInvoke.IO_REPARSE_TAG_WCI_LINK_1;

    private static int CopyMarkerData(ReadOnlySpan<byte> record, Span<byte> data, ref ushort size)
    {
        const int invalidTag = unchecked((int)0x800700A1);
        const int keyDeleted = unchecked((int)0x800703FA);
        const int fileCorrupt = unchecked((int)0x80070570);
        const int insufficientBuffer = unchecked((int)0x8007007A);

        if (record.Length < sizeof(uint))
            return fileCorrupt;

        var tag = BinaryPrimitives.ReadUInt32LittleEndian(record);
        if (tag == PInvoke.IO_REPARSE_TAG_WCI_TOMBSTONE)
            return keyDeleted;
        if (!IsWciPlaceholderTag(tag))
            return invalidTag;

        if (record.Length < ReparseHeaderSize + MarkerPayloadHeaderSize)
            return fileCorrupt;

        int payloadSize = BinaryPrimitives.ReadUInt16LittleEndian(record[sizeof(uint)..]);
        if (payloadSize < MarkerPayloadHeaderSize || payloadSize > record.Length - ReparseHeaderSize)
            return fileCorrupt;

        var payload = record.Slice(ReparseHeaderSize, payloadSize);
        if (BinaryPrimitives.ReadUInt32LittleEndian(payload) > 1)
            return fileCorrupt;

        var packedData = payload[MarkerFormatSize..];
        int nameSize = BinaryPrimitives.ReadUInt16LittleEndian(packedData[MarkerNameCountOffset..]);
        if ((nameSize & 1) != 0 || nameSize > packedData.Length - MarkerPackedHeaderSize)
            return fileCorrupt;

        var requiredSize = (ushort)(MarkerPackedHeaderSize + nameSize);
        if (size < requiredSize)
        {
            size = requiredSize;
            return insufficientBuffer;
        }

        packedData[..requiredSize].CopyTo(data);
        BinaryPrimitives.WriteUInt16LittleEndian(data[MarkerNameCountOffset..], (ushort)(nameSize / sizeof(char)));
        size = requiredSize;
        return 0;
    }

    private static int MarkerLastError() => MarkerHResult(Marshal.GetLastPInvokeError());

    private static int MarkerHResult(int error) => error == 0 ? MarkerGeneralFailure : SiloException.FromWin32(error);
}
