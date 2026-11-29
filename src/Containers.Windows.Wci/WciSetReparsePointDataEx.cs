using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Wdk.Foundation;
using Windows.Wdk.Storage.FileSystem;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.IO;
using Nt = Windows.Wdk.WciSdk;

namespace Containers.Windows.Wci;

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static partial class WciReparsePointWriter
{
    private const int InvalidArgument = unchecked((int)0x80070057);
    private const int OutOfMemory = unchecked((int)0x8007000E);
    private const int GeneralFailure = unchecked((int)0x80004005);
    private const int NameTooLong = unchecked((int)0x800700CE);
    internal const FILE_ACCESS_RIGHTS TypedWriteAccess = FILE_ACCESS_RIGHTS.FILE_WRITE_ATTRIBUTES;
    private const int ReparseHeaderSize = 8;
    private const int FlagsOffset = sizeof(uint);
    private const int LayerIdOffset = FlagsOffset + sizeof(uint);
    private const int NameSizeOffset = LayerIdOffset + 16;
    private const int PayloadHeaderSize = NameSizeOffset + sizeof(ushort);

    private static readonly Guid HostLayerId = new Guid("8264f677-40b0-4ca5-bf9a-944ac2da8087");
    private static readonly Guid LiteralPathLayerId = new Guid("428e9592-c2cd-49d9-9da3-54e0b3f65777");

    /// <summary>Sets an ordinary WCI or WCI link marker on an existing layer entry.</summary>
    /// <param name="path">The fully qualified drive or volume GUID path of the local layer entry to update.</param>
    /// <param name="flags">The WCI placeholder flags.</param>
    /// <param name="layerId">The ID of the referenced caller-owned image layer.</param>
    /// <param name="name">The name relative to the referenced layer, or empty for its root.</param>
    /// <param name="tagKind">Zero selects WCI. One selects WCI_LINK.</param>
    /// <param name="tagVersion">Zero selects the original tag. One selects the corresponding _1 tag.</param>
    /// <returns>The signed HRESULT. Restoring basic information can fail after a successful marker write.</returns>
    /// <remarks>Access-denied recovery can enable assigned process-token privileges and temporarily
    /// change the entry's security and read-only attribute. File operations use the effective caller.</remarks>
    public static int WciSetReparsePointDataEx(string? path, uint flags, Guid layerId, string? name, uint tagKind, uint tagVersion)
    {
        try
        {
            var payload = PreparePayload(flags, layerId, name, tagKind);
            if (payload is null)
                return InvalidArgument;

            // NtCreateFile requires explicit attribute-read and synchronize rights for the metadata snapshot and
            // synchronous I/O.
            const FILE_ACCESS_RIGHTS initialAccess = TypedWriteAccess | FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES | FILE_ACCESS_RIGHTS.SYNCHRONIZE;

            var hr = OpenLayerEntry(path, initialAccess, out var file);
            if (hr == WciLayerEntryRecovery.AccessDenied)
            {
                var tag = SelectTag(tagKind, tagVersion);
                if (IsValidRecord(tag, payload.Length))
                    return WciLayerEntryRecovery.SetTyped(path, tag, payload);
            }

            if (hr < 0)
                return hr;

            try
            {
                return WriteReparsePoint(file, payload, tagKind, tagVersion);
            }
            finally
            {
                WciSdk.CloseHandle(file);
            }
        }
        catch (OutOfMemoryException)
        {
            return OutOfMemory;
        }
    }

    // The caller holds a synchronous handle opened to the layer entry itself, with attribute access.
    internal static int SetOnOpenLayerEntry(HANDLE file, uint flags, Guid layerId, string? name, uint tagKind, uint tagVersion)
    {
        try
        {
            var payload = PreparePayload(flags, layerId, name, tagKind);
            return payload is null ? InvalidArgument : WriteReparsePoint(file, payload, tagKind, tagVersion);
        }
        catch (OutOfMemoryException)
        {
            return OutOfMemory;
        }
    }

    private static byte[]? PreparePayload(uint flags, Guid layerId, string? name, uint tagKind)
    {
        if (name is null || name.Length > (ushort.MaxValue - PayloadHeaderSize) / sizeof(char) || tagKind > 1 || layerId == HostLayerId || layerId == LiteralPathLayerId)
            return null;

        ReadOnlySpan<char> relative = name;
        if (!relative.IsEmpty && relative[0] == '\\')
            relative = relative[1..];
        if (!relative.IsEmpty && !IsOrdinaryRelativePath(relative))
            return null;

        var nameBytes = MemoryMarshal.AsBytes(name.AsSpan());
        var payload = new byte[PayloadHeaderSize + nameBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(FlagsOffset), flags);
        layerId.TryWriteBytes(payload.AsSpan(LayerIdOffset, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(NameSizeOffset), (ushort)nameBytes.Length);
        nameBytes.CopyTo(payload.AsSpan(PayloadHeaderSize));
        return payload;
    }

    internal static unsafe int OpenLayerEntry(string? path, FILE_ACCESS_RIGHTS access, out HANDLE file)
    {
        file = default;
        if (!TrySplitLayerEntryPath(path, out var device, out var suffix, out var directoryRequired))
            return InvalidArgument;

        var hr = GetDirectVolumePath(device, suffix, out var nativePath);
        if (hr < 0)
            return hr;

        var options = NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_REPARSE_POINT;
        if ((access & FILE_ACCESS_RIGHTS.FILE_WRITE_ATTRIBUTES) != 0)
            options |= NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_FOR_BACKUP_INTENT;
        if ((access & FILE_ACCESS_RIGHTS.SYNCHRONIZE) != 0)
            options |= NTCREATEFILE_CREATE_OPTIONS.FILE_SYNCHRONOUS_IO_NONALERT;
        if (directoryRequired)
            options |= NTCREATEFILE_CREATE_OPTIONS.FILE_DIRECTORY_FILE;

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
            var attributes = new OBJECT_ATTRIBUTES
            {
                Length = (uint)sizeof(OBJECT_ATTRIBUTES),
                ObjectName = &name,
                Attributes = OBJECT_ATTRIBUTE_FLAGS.OBJ_CASE_INSENSITIVE | OBJECT_ATTRIBUTE_FLAGS.OBJ_DONT_REPARSE,
            };
            var status = Nt.NtCreateFile(&entry, access, &attributes, &io, null, default, FILE_SHARE_MODE.FILE_SHARE_READ, NTCREATEFILE_CREATE_DISPOSITION.FILE_OPEN, options, null, 0).Value;
            if (status < 0)
                return FromSystemError((int)WciSdk.RtlNtStatusToDosError(new NTSTATUS(status)));
        }

        file = entry;
        return 0;
    }

    internal static bool TrySplitLayerEntryPath(ReadOnlySpan<char> path, out ReadOnlySpan<char> device, out ReadOnlySpan<char> suffix, out bool directoryRequired)
    {
        device = default;
        suffix = default;
        directoryRequired = false;

        var nul = path.IndexOf('\0');
        if (nul >= 0)
            path = path[..nul];

        var extended = path.StartsWith(@"\\?\", StringComparison.Ordinal);
        if (extended)
            path = path[4..];

        var separator = path.IndexOf('\\');
        if (separator < 0)
            return false;

        var name = path[..separator];
        var drive = name.Length == 2 && char.IsAsciiLetter(name[0]) && name[1] == ':';
        if (!drive && !(extended && name.Length == 44 && name.StartsWith("Volume", StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(name[6..], "B", out _)))
            return false;

        var rest = path[separator..];
        directoryRequired = rest.Length > 1 && rest[^1] == '\\';
        if (directoryRequired)
            rest = rest[..^1];
        if (!IsOrdinaryRelativePath(rest[1..]))
            return false;

        device = name;
        suffix = rest;
        return true;
    }

    private static unsafe int GetDirectVolumePath(ReadOnlySpan<char> device, ReadOnlySpan<char> suffix, out string nativePath)
    {
        const string diskDevicePrefix = @"\Device\HarddiskVolume";
        const int insufficientBuffer = 122;
        nativePath = string.Empty;

        // QueryDosDeviceW takes "C:" or "Volume{GUID}" without the namespace prefix or trailing slash.
        Span<char> deviceName = stackalloc char[device.Length + 1];
        device.CopyTo(deviceName);
        deviceName[^1] = '\0';

        Span<char> mappings = stackalloc char[512];
        uint length;
        while (true)
        {
            fixed (char* name = deviceName)
            fixed (char* mapping = mappings)
                length = WciSdk.QueryDosDevice(new PCWSTR(name), new PWSTR(mapping), (uint)mappings.Length);

            if (length != 0)
                break;

            var error = Marshal.GetLastPInvokeError();
            if (error != insufficientBuffer || mappings.Length == Array.MaxLength)
                return FromSystemError(error);

            mappings = new char[(int)Math.Min(2L * mappings.Length, Array.MaxLength)];
        }

        // Resolve only the current mapping and pin the open to the local volume device.
        var end = mappings[..(int)length].IndexOf('\0');
        if (end <= diskDevicePrefix.Length || !mappings[..end].StartsWith(diskDevicePrefix, StringComparison.OrdinalIgnoreCase))
            return InvalidArgument;

        foreach (var digit in mappings[diskDevicePrefix.Length..end])
        {
            if (!char.IsAsciiDigit(digit))
                return InvalidArgument;
        }

        if (suffix.Length > ushort.MaxValue / sizeof(char) - end)
            return NameTooLong;

        nativePath = string.Concat(mappings[..end], suffix);
        return 0;
    }

    private static bool IsOrdinaryRelativePath(ReadOnlySpan<char> path)
    {
        if (path.IsEmpty)
            return false;

        foreach (var range in path.Split('\\'))
        {
            var component = path[range];
            if (component.IsEmpty || component[^1] is '.' or ' ' || component.IndexOfAny("/:*?\"<>|") >= 0)
                return false;

            foreach (var ch in component)
            {
                if (ch < ' ')
                    return false;
            }
        }

        return true;
    }

    private static int WriteReparsePoint(HANDLE file, ReadOnlySpan<byte> payload, uint tagKind, uint tagVersion)
    {
        var hr = WriteMarker(file, payload, SelectTag(tagKind, tagVersion), out var original);
        return hr < 0 ? hr : RestoreBasicInfo(file, original);
    }

    private static uint SelectTag(uint kind, uint version) => (kind, version) switch
    {
        (0, 0) => WciSdk.IO_REPARSE_TAG_WCI,
        (0, 1) => WciSdk.IO_REPARSE_TAG_WCI_1,
        (1, 0) => WciSdk.IO_REPARSE_TAG_WCI_LINK,
        (1, 1) => WciSdk.IO_REPARSE_TAG_WCI_LINK_1,
        _ => 0,
    };

    private static bool IsValidRecord(uint tag, int payloadSize) => tag != 0 && ReparseHeaderSize + payloadSize <= WciSdk.MAXIMUM_REPARSE_DATA_BUFFER_SIZE;

    internal static unsafe int WriteMarker(HANDLE file, ReadOnlySpan<byte> payload, uint tag, out FILE_BASIC_INFO original)
    {
        var hr = ReadBasicInfo(file, out original);
        if (hr < 0)
            return hr;

        return SetMarkerData(file, payload, tag);
    }

    internal static unsafe int SetMarkerData(HANDLE file, ReadOnlySpan<byte> payload, uint tag)
    {
        if (!IsValidRecord(tag, payload.Length))
            return InvalidArgument;

        scoped Span<byte> record;
        try
        {
            if (ReparseHeaderSize + payload.Length <= 256)
                record = stackalloc byte[ReparseHeaderSize + payload.Length];
            else
                record = new byte[ReparseHeaderSize + payload.Length];
        }
        catch (OutOfMemoryException)
        {
            return OutOfMemory;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(record, tag);
        BinaryPrimitives.WriteUInt16LittleEndian(record[sizeof(uint)..], (ushort)payload.Length);
        payload.CopyTo(record[ReparseHeaderSize..]);
        fixed (byte* buffer = record)
        {
            if (!WciSdk.DeviceIoControl(file, WciSdk.FSCTL_SET_REPARSE_POINT, buffer, (uint)record.Length, null, 0, null, null))
            {
                var error = Marshal.GetLastPInvokeError();
                return error <= 0 ? error : unchecked((int)0x80070000) | (error & 0xffff);
            }
        }

        return 0;
    }

    internal static unsafe int ReadBasicInfo(HANDLE file, out FILE_BASIC_INFO info)
    {
        info = default;
        fixed (FILE_BASIC_INFO* basic = &info)
            return WciSdk.GetFileInformationByHandleEx(file, FILE_INFO_BY_HANDLE_CLASS.FileBasicInfo, basic, (uint)sizeof(FILE_BASIC_INFO)) ? 0 : FromSystemError(Marshal.GetLastPInvokeError());
    }

    internal static unsafe int RestoreBasicInfo(HANDLE file, FILE_BASIC_INFO info) =>
        WciSdk.SetFileInformationByHandle(file, FILE_INFO_BY_HANDLE_CLASS.FileBasicInfo, &info, (uint)sizeof(FILE_BASIC_INFO)) ? 0 : FromSystemError(Marshal.GetLastPInvokeError());

    internal static int FromSystemError(int error) => error switch
    {
        0 => GeneralFailure,
        < 0 => error,
        _ => unchecked((int)0x80070000) | (error & 0xffff),
    };
}
