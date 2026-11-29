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

internal sealed unsafe partial class WcStorageImportDirectory
{
    private const int NotImplemented = unchecked((int)0x80004001);
    private const int FileNotFound = unchecked((int)0x80070002);
    private const int PathNotFound = unchecked((int)0x80070003);
    private const int CantAccessFile = unchecked((int)0x80070780);
    private const int ObjectNameCollision = unchecked((int)0xc0000035);

    private const FILE_ACCESS_RIGHTS DirectoryAccess = FILE_ACCESS_RIGHTS.FILE_TRAVERSE | FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES;
    internal const FILE_ACCESS_RIGHTS RestoreAccess = (FILE_ACCESS_RIGHTS)0x410c0000;
    private const FILE_SHARE_MODE DirectoryShare = FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE;
    private const NTCREATEFILE_CREATE_OPTIONS OpenWithoutFollowing = NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_FOR_BACKUP_INTENT | NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_REPARSE_POINT;

    private static SafeFileHandle OpenDirectory(SafeFileHandle? parent, ReadOnlySpan<char> name, string path)
    {
        SafeFileHandle directory;
        try
        {
            directory = OpenNative(parent, name, path, DirectoryAccess, DirectoryShare, NTCREATEFILE_CREATE_DISPOSITION.FILE_OPEN, OpenWithoutFollowing);
        }
        catch (IOException error) when (error.HResult == FileNotFound)
        {
            throw new IOException($"Restore directory '{path}' was not found.", PathNotFound);
        }

        try
        {
            RequireOrdinaryDirectory(directory, path);
            return directory;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    // Create directories before opening them for exclusive backup access. The exclusive backup open creates files.
    private static SafeFileHandle CreateFileOrDirectory(SafeFileHandle parent, ReadOnlySpan<char> name, string path, bool isDirectory)
    {
        if (isDirectory)
        {
            using (OpenNative(parent, name, path, FILE_ACCESS_RIGHTS.FILE_LIST_DIRECTORY, DirectoryShare,
                NTCREATEFILE_CREATE_DISPOSITION.FILE_CREATE, NTCREATEFILE_CREATE_OPTIONS.FILE_DIRECTORY_FILE,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL))
            {
                // Close the creation handle before the exclusive restore open.
            }
        }

        // A directory also needs read attributes for the tag check on the exclusive handle.
        var access = isDirectory ? RestoreAccess | FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES : RestoreAccess;
        var entry = OpenNative(parent, name, path, access, default, isDirectory ? NTCREATEFILE_CREATE_DISPOSITION.FILE_OPEN : NTCREATEFILE_CREATE_DISPOSITION.FILE_CREATE, OpenWithoutFollowing);
        if (!isDirectory)
            return entry;

        try
        {
            RequireOrdinaryDirectory(entry, path);
            return entry;
        }
        catch
        {
            entry.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenNative(
        SafeFileHandle? parent,
        ReadOnlySpan<char> name,
        string path,
        FILE_ACCESS_RIGHTS access,
        FILE_SHARE_MODE share,
        NTCREATEFILE_CREATE_DISPOSITION disposition,
        NTCREATEFILE_CREATE_OPTIONS options,
        FILE_FLAGS_AND_ATTRIBUTES fileAttributes = default)
    {
        HANDLE file = default;
        IO_STATUS_BLOCK io = default;
        int status;
        fixed (char* characters = name)
        {
            var text = new UNICODE_STRING
            {
                Length = checked((ushort)(name.Length * sizeof(char))),
                MaximumLength = checked((ushort)(name.Length * sizeof(char))),
                Buffer = new PWSTR(characters),
            };
            var attributes = new OBJECT_ATTRIBUTES
            {
                Length = (uint)sizeof(OBJECT_ATTRIBUTES),
                RootDirectory = parent is null ? default : new HANDLE(parent.DangerousGetHandle()),
                ObjectName = &text,
                Attributes = OBJECT_ATTRIBUTE_FLAGS.OBJ_CASE_INSENSITIVE | OBJECT_ATTRIBUTE_FLAGS.OBJ_DONT_REPARSE,
            };
            status = Nt.NtCreateFile(&file, access | FILE_ACCESS_RIGHTS.SYNCHRONIZE, &attributes, &io, null,
                fileAttributes, share, disposition, options | NTCREATEFILE_CREATE_OPTIONS.FILE_SYNCHRONOUS_IO_NONALERT,
                null, 0).Value;
        }

        GC.KeepAlive(parent);
        if (status < 0)
        {
            if (status == ObjectNameCollision && disposition == NTCREATEFILE_CREATE_DISPOSITION.FILE_CREATE)
            {
                // Match the Win32 callers' different collision codes for CreateDirectoryW and CREATE_NEW.
                var directory = (options & NTCREATEFILE_CREATE_OPTIONS.FILE_DIRECTORY_FILE) != 0;
                var error = (int)(directory ? WIN32_ERROR.ERROR_ALREADY_EXISTS : WIN32_ERROR.ERROR_FILE_EXISTS);
                throw Win32Error(directory ? "CreateDirectoryW" : "CreateFileW", path, error);
            }

            throw NtError("NtCreateFile", path, status);
        }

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

    private static void RequireOrdinaryDirectory(SafeFileHandle directory, string path)
    {
        var attributes = ReadUnredirectedAttributes(directory, path);
        if ((attributes & FileAttributes.Directory) == 0)
            throw new IOException($"Restore path '{path}' is not a directory.", PathNotFound);
    }

    private static FILE_ATTRIBUTE_TAG_INFO ReadAttributeTag(SafeFileHandle file, string path)
    {
        FILE_ATTRIBUTE_TAG_INFO info;
        bool ok = WcStorageSdk.GetFileInformationByHandleEx(new HANDLE(file.DangerousGetHandle()), FILE_INFO_BY_HANDLE_CLASS.FileAttributeTagInfo, &info, (uint)sizeof(FILE_ATTRIBUTE_TAG_INFO));
        GC.KeepAlive(file);
        if (!ok)
            throw Win32Error("GetFileInformationByHandleEx", path, Marshal.GetLastPInvokeError());

        return info;
    }

    private static FileAttributes ReadUnredirectedAttributes(SafeFileHandle file, string path)
    {
        var info = ReadAttributeTag(file, path);
        var attributes = (FileAttributes)info.FileAttributes;
        if (info.ReparseTag != 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Restore path '{path}' is a reparse point.", CantAccessFile);

        return attributes;
    }

    private static void RestoreDirectoryTimes(SafeFileHandle parent, ReadOnlySpan<char> name, string path, WcStorageTransportEntryInfo info)
    {
        const FILE_ACCESS_RIGHTS genericReadWrite = (FILE_ACCESS_RIGHTS)0xc0000000;

        using var entry = OpenNative(parent, name, path, genericReadWrite, DirectoryShare, NTCREATEFILE_CREATE_DISPOSITION.FILE_OPEN, OpenWithoutFollowing);

        // Only the entry's own basic metadata is changed, including for a terminal directory stub.
        if ((ReadAttributeTag(entry, path).FileAttributes & (uint)FileAttributes.Directory) == 0)
            throw Win32Error("Directory check", path, (int)WIN32_ERROR.ERROR_DIRECTORY);

        ApplyBasicInfo(entry, path, info with { Attributes = 0 });
    }

    private static bool IsMissing(IOException error) => error.HResult is FileNotFound or PathNotFound;

    // The registry APIs take paths. Inspect only the leaf about to be used;
    // missing hives have operation-specific behavior in the registry worker.
    internal void ValidateExistingHive(string rootPath, string leafName)
    {
        var hivePath = rootPath + @"\Hives";
        using var hives = OpenOptionalRegistryPath(Root, "Hives", hivePath);
        if (hives is null || (ReadUnredirectedAttributes(hives, hivePath) & FileAttributes.Directory) == 0)
            return;

        var leafPath = hivePath + "\\" + leafName;
        using var file = OpenOptionalRegistryPath(hives, leafName, leafPath);
        if (file is not null)
            _ = ReadUnredirectedAttributes(file, leafPath);
    }

    private static SafeFileHandle? OpenOptionalRegistryPath(SafeFileHandle parent, string name, string path)
    {
        try
        {
            return OpenNative(parent, name, path, FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES, DirectoryShare | FILE_SHARE_MODE.FILE_SHARE_DELETE, NTCREATEFILE_CREATE_DISPOSITION.FILE_OPEN, OpenWithoutFollowing);
        }
        catch (IOException error) when (IsMissing(error))
        {
            return null;
        }
    }

    private static void ApplyBasicInfo(SafeFileHandle entry, string path, WcStorageTransportEntryInfo info)
    {
        var basic = new FILE_BASIC_INFO
        {
            CreationTime = info.CreationTime,
            LastAccessTime = info.LastAccessTime,
            LastWriteTime = info.LastWriteTime,
            ChangeTime = info.ChangeTime,
            FileAttributes = (uint)info.Attributes,
        };
        bool ok = WcStorageSdk.SetFileInformationByHandle(new HANDLE(entry.DangerousGetHandle()), FILE_INFO_BY_HANDLE_CLASS.FileBasicInfo, &basic, (uint)sizeof(FILE_BASIC_INFO));
        GC.KeepAlive(entry);
        if (!ok)
            throw Win32Error("SetFileInformationByHandle", path, Marshal.GetLastPInvokeError());
    }

    private static IOException NtError(string operation, string path, int status)
    {
        var error = unchecked((int)WcStorageSdk.RtlNtStatusToDosError(new NTSTATUS(status)));
        return error is 0 or 317 ? new IOException($"{operation} failed for '{path}'.", status | 0x10000000) : Win32Error(operation, path, error);
    }

    private static IOException Win32Error(string operation, string path, int error) => new IOException($"{operation} failed for '{path}'.", error > 0 ? unchecked((int)0x80070000) | (error & 0xffff) : error == 0 ? unchecked((int)0x80004005) : error);
}
