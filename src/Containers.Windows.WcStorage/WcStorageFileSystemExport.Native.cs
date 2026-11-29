using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Wdk.Foundation;
using Windows.Wdk.Storage.FileSystem;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.IO;
using Nt = Windows.Wdk.WcStorageSdk;

namespace Containers.Windows.WcStorage;

public static partial class WcStorageFileSystemExport
{
    private const int NoMoreFiles = unchecked((int)0x80000006);
    private const int InvalidData = unchecked((int)0x8007000d);
    private const int CorruptFile = unchecked((int)0x80070570);
    private const int UnexpectedFailure = unchecked((int)0x80004005);
    private const int NotAReparsePoint = 4390;

    private static unsafe SafeFileHandle OpenRead(string path, uint access, FILE_SHARE_MODE share, bool noFollow = true, SafeFileHandle? parent = null)
    {
        if (parent is not null)
            return OpenRelativeRead(parent, path, access, share);

        var nativePath = ToOpenPath(path);
        var flags = FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS;
        if (noFollow)
            flags |= FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT;

        fixed (char* name = nativePath)
        {
            var file = WcStorageSdk.CreateFile(new PCWSTR(name), access, share, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, flags, default);
            if ((nint)file is -1 or 0)
                throw FileError("Could not open the layer entry", Marshal.GetLastPInvokeError());

            try
            {
                return new SafeFileHandle((nint)file, ownsHandle: true);
            }
            catch
            {
                WcStorageSdk.CloseHandle(file);
                throw;
            }
        }
    }

    private static unsafe SafeFileHandle OpenRelativeRead(SafeFileHandle parent, string path, uint access, FILE_SHARE_MODE share)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path.AsSpan()));
        if (!IsOrdinaryComponent(name))
            throw FileError("The layer entry has an invalid Windows path component", (int)WIN32_ERROR.ERROR_INVALID_NAME);

        HANDLE file = default;
        IO_STATUS_BLOCK io = default;
        int status;
        fixed (char* characters = name)
        {
            var byteCount = checked((ushort)(name.Length * sizeof(char)));
            var text = new UNICODE_STRING { Length = byteCount, MaximumLength = byteCount, Buffer = new PWSTR(characters) };
            var attributes = new OBJECT_ATTRIBUTES
            {
                Length = (uint)sizeof(OBJECT_ATTRIBUTES),
                RootDirectory = new HANDLE(parent.DangerousGetHandle()),
                ObjectName = &text,
                Attributes = OBJECT_ATTRIBUTE_FLAGS.OBJ_CASE_INSENSITIVE | OBJECT_ATTRIBUTE_FLAGS.OBJ_DONT_REPARSE,
            };
            var options = NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_FOR_BACKUP_INTENT | NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_REPARSE_POINT | NTCREATEFILE_CREATE_OPTIONS.FILE_SYNCHRONOUS_IO_NONALERT;
            if (path.EndsWith('\\'))
                options |= NTCREATEFILE_CREATE_OPTIONS.FILE_DIRECTORY_FILE;

            status = Nt.NtCreateFile(&file, (FILE_ACCESS_RIGHTS)access | FILE_ACCESS_RIGHTS.SYNCHRONIZE, &attributes, &io, null, default, share, NTCREATEFILE_CREATE_DISPOSITION.FILE_OPEN, options, null, 0).Value;
        }

        GC.KeepAlive(parent);
        if (status < 0)
            throw FileError("Could not open the layer entry", (int)WcStorageSdk.RtlNtStatusToDosError(new NTSTATUS(status)));

        try
        {
            return new SafeFileHandle((nint)file, ownsHandle: true);
        }
        catch
        {
            _ = WcStorageSdk.CloseHandle(file);
            throw;
        }
    }

    private static IEnumerable<NativeDirectoryEntry> EnumerateContents(SafeFileHandle directory)
    {
        var buffer = new byte[0x10000];
        var restart = true;
        while (true)
        {
            var status = ReadDirectoryBatch(directory, buffer, restart, out var bytes);
            if (status == NoMoreFiles)
                yield break;
            if (status < 0)
                throw DirectoryStatusError(status);
            if (bytes == 0 || bytes > (uint)buffer.Length)
                throw new IOException("Unexpected Windows directory buffer length.", InvalidData);

            var offset = 0;
            do
            {
                var entry = ReadDirectoryEntry(buffer, (int)bytes, ref offset);
                if (entry.Name is not ("." or ".."))
                    yield return entry;
            } while (offset != 0);

            restart = false;
        }
    }

    private static unsafe int ReadDirectoryBatch(SafeFileHandle file, byte[] buffer, bool restart, out nuint bytes)
    {
        IO_STATUS_BLOCK io = default;
        int status;
        fixed (byte* output = buffer)
            status = Nt.NtQueryDirectoryFile(new HANDLE(file.DangerousGetHandle()), default, null, null, &io, output, (uint)buffer.Length, (FILE_INFORMATION_CLASS)2, false, null, restart).Value;
        bytes = io.Information;
        return status;
    }

    private static NativeDirectoryEntry ReadDirectoryEntry(byte[] buffer, int bytes, ref int offset)
    {
        // FILE_FULL_DIR_INFORMATION places the tag or EA size at 64 and the counted name at 68.
        const int nameOffset = 68;
        ReadOnlySpan<byte> entry = buffer.AsSpan(offset, bytes - offset);
        if (entry.Length < nameOffset)
            throw new IOException("Incomplete Windows directory entry.", InvalidData);

        var next = BinaryPrimitives.ReadUInt32LittleEndian(entry);
        var nameBytes = BinaryPrimitives.ReadUInt32LittleEndian(entry[60..]);
        if (nameBytes == 0 || (nameBytes & 1) != 0 || nameBytes > entry.Length - nameOffset || (next != 0 && ((next & 7) != 0 || next < nameOffset + nameBytes || next > entry.Length - nameOffset)))
            throw new IOException("Invalid Windows directory entry offsets.", InvalidData);

        var name = new string(MemoryMarshal.Cast<byte, char>(entry.Slice(nameOffset, (int)nameBytes)));

        var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(entry[56..]);
        var tag = BinaryPrimitives.ReadUInt32LittleEndian(entry[64..]);
        offset = next == 0 ? 0 : offset + (int)next;
        return new NativeDirectoryEntry(name, attributes, tag);
    }

    private static unsafe string? FindLowerEntry(string lowerDirectory, string name, Dictionary<Guid, string> layerRoots)
    {
        var path = Join(lowerDirectory, name);
        var nativePath = ToOpenPath(path);
        WIN32_FIND_DATAW data;
        HANDLE search;
        fixed (char* argument = nativePath)
            search = WcStorageSdk.FindFirstFileEx(new PCWSTR(argument), FINDEX_INFO_LEVELS.FindExInfoStandard, &data, FINDEX_SEARCH_OPS.FindExSearchNameMatch, null, default);
        if ((nint)search is -1 or 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) // ERROR_FILE_NOT_FOUND
                return null;

            throw FileError("Could not find the corresponding layer entry", error);
        }

        try
        {
            return ((FileAttributes)data.dwFileAttributes & FileAttributes.ReparsePoint) != 0 && IsWciStub(data.dwReserved0) ? ResolveStub(ReadStub(path, allowRemovedTag: false)!.Value, layerRoots) : path;
        }
        finally
        {
            WcStorageSdk.FindClose(search);
        }
    }

    private static unsafe Stub? ReadStub(string path, bool allowRemovedTag, SafeFileHandle? parent = null)
    {
        using var file = OpenRead(path, 0x80, FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE, parent: parent);
        var data = new byte[0x4000];
        uint returned;
        fixed (byte* buffer = data)
        {
            if (!WcStorageSdk.DeviceIoControl(new HANDLE(file.DangerousGetHandle()), WcStorageSdk.FSCTL_GET_REPARSE_POINT, null, 0, buffer, (uint)data.Length, &returned, null))
            {
                var error = Marshal.GetLastPInvokeError();
                if (allowRemovedTag && error == NotAReparsePoint)
                    return null;

                throw FileError("Could not read the WCI reparse point", error);
            }
        }

        const int headerLength = 8;
        const int stubHeaderLength = 26;
        if (returned < headerLength || returned > data.Length)
            throw new IOException("Invalid WCI reparse buffer size.", CorruptFile);

        var tag = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (tag == TombstoneTag)
            throw FileError("The WCI entry is a tombstone", 1018); // ERROR_KEY_DELETED
        if (!IsWciStub(tag))
            throw FileError("The WCI entry is no longer a stub", 161); // ERROR_BAD_PATHNAME

        int length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
        if (length < stubHeaderLength || length > returned - headerLength)
            throw new IOException("Invalid WCI reparse record size.", CorruptFile);

        ReadOnlySpan<byte> stub = data.AsSpan(headerLength, length);
        int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(stub[24..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(stub) > 1 || (nameLength & 1) != 0 || nameLength > length - stubHeaderLength)
            throw new IOException("Invalid WCI reparse path length or version.", CorruptFile);

        var name = new string(MemoryMarshal.Cast<byte, char>(stub.Slice(stubHeaderLength, nameLength)));
        return new Stub(BinaryPrimitives.ReadUInt32LittleEndian(stub[4..]), new Guid(stub.Slice(8, 16)), name);
    }

    private static string ResolveStub(Stub stub, Dictionary<Guid, string> layerRoots)
    {
        if (!layerRoots.TryGetValue(stub.Layer, out var root))
            throw new IOException("The WCI stub references a layer outside the supplied layer list.", UnexpectedFailure);

        // Counted stub names are relative to their selected layer root.
        var relative = stub.Name.AsSpan().TrimStart('\\');
        foreach (var range in relative.Split('\\'))
        {
            var component = relative[range];
            if (!component.IsEmpty && !IsOrdinaryComponent(component))
                throw new IOException("The WCI stub contains an invalid layer-relative path.", CorruptFile);
        }

        return Join(root, relative.ToString());
    }

    private static string ToOpenPath(string path) => path.Length < 248 ? path : ToSearchPath(path);

    private static string ToSearchPath(string path) => path switch
    {
        _ when path.StartsWith(@"\\?\", StringComparison.Ordinal) => path,
        _ when path.StartsWith(@"\\", StringComparison.Ordinal) => @"\\?\UNC\" + path[2..],
        _ => @"\\?\" + path,
    };

    private static IOException FileError(string operation, int error) => new IOException(operation + ".", error > 0 ? unchecked((int)0x80070000) | (error & 0xffff) : error == 0 ? UnexpectedFailure : error);

    private static IOException DirectoryStatusError(int status)
    {
        var error = status == unchecked((int)0xc0000017) ? 14 : (int)WcStorageSdk.RtlNtStatusToDosError(new NTSTATUS(status));
        if (error is 0 or 317) // ERROR_SUCCESS, ERROR_MR_MID_NOT_FOUND
            return new IOException("Could not query Windows layer directory entries.", status | 0x10000000);

        return FileError("Could not query Windows layer directory entries", error);
    }

}
