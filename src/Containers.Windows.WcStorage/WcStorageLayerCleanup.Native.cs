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

public static unsafe partial class WcStorageLayerCleanup
{
    private const int StatusNoMoreFiles = unchecked((int)0x80000006);
    private const int StatusNoSuchFile = unchecked((int)0xc000000f);
    private const int StatusCannotDelete = unchecked((int)0xc0000121);
    private const int FileNotFoundHResult = unchecked((int)0x80070002);
    private const int DirectoryHResult = unchecked((int)0x8007010b);
    private const int DirectoryNotEmpty = (int)WIN32_ERROR.ERROR_DIR_NOT_EMPTY;
    private const int SharingViolation = (int)WIN32_ERROR.ERROR_SHARING_VIOLATION;
    private const int DirectoryNotEmptyHResult = unchecked((int)(0x80070000u | (uint)DirectoryNotEmpty));
    private const int SharingViolationHResult = unchecked((int)(0x80070000u | (uint)SharingViolation));
    private const int AccessDeniedHResult = unchecked((int)0x80070005);
    private const int FinalPathMismatchHResult = unchecked((int)0x800702a9);
    private const uint Delete = 1;
    private const uint IgnoreReadOnly = 0x10;
    private const int DirectoryEntryNameOffset = 88; // FILE_ID_EXTD_DIR_INFORMATION.FileName
    private const FILE_ACCESS_RIGHTS ReadDirectory = FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES | FILE_ACCESS_RIGHTS.FILE_TRAVERSE;
    private const FILE_ACCESS_RIGHTS EnumerateDirectory = ReadDirectory | FILE_ACCESS_RIGHTS.FILE_LIST_DIRECTORY;

    private sealed class OpenDirectory(SafeFileHandle handle, string name, string path, FileAttributes attributes,
        SafeFileHandle? recoveryHandle) : IDisposable
    {
        internal readonly SafeFileHandle Handle = handle;
        internal readonly string Name = name;
        internal readonly string Path = path;
        internal readonly FileAttributes Attributes = attributes;
        internal readonly SafeFileHandle? RecoveryHandle = recoveryHandle;
        internal readonly byte[] Entries = new byte[64 * 1024];
        internal int Offset;
        internal int Length;

        public void Dispose()
        {
            Handle.Dispose();
            RecoveryHandle?.Dispose();
        }
    }

    private enum RemovalKind
    {
        ImportedEntry,
        LegacyDirectory,
        Extended2022,
        Extended2025,
    }

    private sealed class FinalPathException(string path, int hresult)
        : IOException($"GetFinalPathNameByHandleW failed for '{path}'.", hresult)
    {
    }

    internal static SafeFileHandle OpenOwnedImportLayer(string ownedLayerRoot)
    {
        ReadOnlySpan<char> path = ownedLayerRoot;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw new ArgumentException("The layer directory must be below a local drive root.", nameof(ownedLayerRoot));

        var components = path[3..].TrimEnd('\\');
        foreach (var range in components.Split('\\'))
            ValidatePathComponent(components[range], nameof(ownedLayerRoot));

        try
        {
            return OpenImageDirectory(path[..2], components, ownedLayerRoot);
        }
        catch (IOException error) when (error.HResult == FileNotFoundHResult)
        {
            throw Win32Error("Opening the layer directory", ownedLayerRoot, (int)WIN32_ERROR.ERROR_PATH_NOT_FOUND);
        }
    }

    internal static SafeFileHandle OpenImportedEntryParent(SafeFileHandle parent, ReadOnlySpan<char> name, string path)
    {
        WcStorageImportDirectory.ValidateComponent(name, path);
        try
        {
            return OpenCheckedDirectory(parent, name, path, ReadDirectory, out _, caseInsensitive: true);
        }
        catch (IOException error) when (error.HResult == FileNotFoundHResult)
        {
            // This relative lookup opened an ancestor of the deletion target.
            throw Win32Error("Opening a deletion entry parent", path, (int)WIN32_ERROR.ERROR_PATH_NOT_FOUND);
        }
    }

    internal static void RemoveImportedEntry(SafeFileHandle parent, ReadOnlySpan<char> name, string path)
    {
        WcStorageImportDirectory.ValidateComponent(name, path);
        RemoveEntry(parent, name, path, RemovalKind.ImportedEntry, allowReadOnly: true);
    }

    private static SafeFileHandle OpenImageDirectory(ReadOnlySpan<char> drive, ReadOnlySpan<char> components, string path)
    {
        const string diskDevicePrefix = @"\Device\HarddiskVolume";

        var device = WcStorageLocalDrive.GetDeviceName(drive);
        if (device.Length <= diskDevicePrefix.Length || !device.StartsWith(diskDevicePrefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The image directory must be on a directly mapped local disk volume.", "ownedImageDirectory");

        foreach (var digit in device.AsSpan(diskDevicePrefix.Length))
        {
            if (!char.IsAsciiDigit(digit))
                throw new ArgumentException("The image directory must be on a directly mapped local disk volume.", "ownedImageDirectory");
        }

        var directory = OpenCheckedDirectory(null, device + "\\", path, ReadDirectory, out _);
        try
        {
            RequireNtfs(directory, path);
            if (components.IsEmpty)
                return directory;

            foreach (var range in components.Split('\\'))
            {
                var child = OpenCheckedDirectory(directory, components[range], path, ReadDirectory, out _);
                directory.Dispose();
                directory = child;
            }

            return directory;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    private static void RequireNtfs(SafeFileHandle volumeRoot, string path)
    {
        Span<char> fileSystem = stackalloc char[32];
        bool ok;
        fixed (char* name = fileSystem)
            ok = WcStorageSdk.GetVolumeInformationByHandle(Raw(volumeRoot), default, 0, null, null, null, new PWSTR(name), (uint)fileSystem.Length);
        GC.KeepAlive(volumeRoot);
        if (!ok)
            throw Win32Error("GetVolumeInformationByHandleW", path, Marshal.GetLastPInvokeError());
        if (fileSystem.IndexOf('\0') != 4 || !fileSystem[..4].SequenceEqual("NTFS"))
            throw Win32Error("Selecting a local NTFS volume", path, (int)WIN32_ERROR.ERROR_NOT_SUPPORTED);
    }

    private static SafeFileHandle OpenCheckedDirectory(
        SafeFileHandle? parent,
        ReadOnlySpan<char> name,
        string path,
        FILE_ACCESS_RIGHTS access,
        out FileAttributes attributes,
        bool caseInsensitive = false,
        bool shareDelete = false)
    {
        var handle = Open(parent, name, path, access, caseInsensitive, shareDelete);
        try
        {
            attributes = ReadUnredirectedAttributes(handle, path);
            if ((attributes & FileAttributes.Directory) == 0)
                throw Win32Error("Opening an ordinary directory", path, (int)WIN32_ERROR.ERROR_DIRECTORY);

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static FILE_ATTRIBUTE_TAG_INFO ReadAttributeTag(SafeFileHandle handle, string path)
    {
        FILE_ATTRIBUTE_TAG_INFO information;
        bool ok = WcStorageSdk.GetFileInformationByHandleEx(Raw(handle), FILE_INFO_BY_HANDLE_CLASS.FileAttributeTagInfo, &information, (uint)sizeof(FILE_ATTRIBUTE_TAG_INFO));
        GC.KeepAlive(handle);
        if (!ok)
            throw Win32Error("GetFileInformationByHandleEx", path, Marshal.GetLastPInvokeError());

        return information;
    }

    private static FileAttributes ReadUnredirectedAttributes(SafeFileHandle handle, string path)
    {
        var information = ReadAttributeTag(handle, path);
        var attributes = (FileAttributes)information.FileAttributes;
        if (information.ReparseTag != 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw Win32Error("Opening an ordinary directory", path, (int)WIN32_ERROR.ERROR_CANT_ACCESS_FILE);

        return attributes;
    }

    private static SafeFileHandle Open(SafeFileHandle? parent, ReadOnlySpan<char> name, string path, FILE_ACCESS_RIGHTS access, bool caseInsensitive = false, bool shareDelete = false, bool backupIntent = false)
    {
        HANDLE handle = default;
        int status;
        IO_STATUS_BLOCK io = default;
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
                RootDirectory = parent is null ? default : Raw(parent),
                ObjectName = &text,
                Attributes = OBJECT_ATTRIBUTE_FLAGS.OBJ_DONT_REPARSE | (caseInsensitive ? OBJECT_ATTRIBUTE_FLAGS.OBJ_CASE_INSENSITIVE : 0),
            };

            // Resolve one component relative to its parent and open any final reparse point itself.
            var share = FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE;
            if (shareDelete)
                share |= FILE_SHARE_MODE.FILE_SHARE_DELETE;

            var options = NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_REPARSE_POINT | NTCREATEFILE_CREATE_OPTIONS.FILE_SYNCHRONOUS_IO_NONALERT;
            if (backupIntent)
                options |= NTCREATEFILE_CREATE_OPTIONS.FILE_OPEN_FOR_BACKUP_INTENT;

            status = Nt.NtCreateFile(&handle, access | FILE_ACCESS_RIGHTS.SYNCHRONIZE, &attributes, &io, null, default, share, NTCREATEFILE_CREATE_DISPOSITION.FILE_OPEN, options, null, 0).Value;
        }

        GC.KeepAlive(parent);
        if (status < 0)
            throw NtError("NtCreateFile", path, status);

        try
        {
            return new SafeFileHandle((nint)handle, ownsHandle: true);
        }
        catch
        {
            _ = WcStorageSdk.CloseHandle(handle);
            throw;
        }
    }

    private static void DestroyDirectoryTree(SafeFileHandle image, string layerName, string layerPath, bool recursive)
    {
        var removal = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) ? RemovalKind.Extended2025 : RemovalKind.Extended2022;

        // Hold the initial read handle through traversal and final disposition.
        using var root = removal == RemovalKind.Extended2025 ? Open(image, layerName, layerPath, FILE_ACCESS_RIGHTS.FILE_GENERIC_READ, shareDelete: true) : null;
        if (root is not null)
        {
            _ = ReadUnredirectedAttributes(root, layerPath);
            layerPath = GetFinalPath(root, layerPath);
        }

        var pending = new Stack<OpenDirectory>();
        try
        {
            PushDirectory(pending, image, layerName, layerPath, removal);
            while (pending.TryPeek(out var directory))
            {
                if (!ReadEntry(directory, out var entry))
                {
                    pending.Pop();

                    using var completed = directory;

                    // Close the search handle before attempting to remove the directory.
                    directory.Handle.Dispose();

                    var parent = pending.TryPeek(out var ancestor) ? ancestor.Handle : image;
                    if (removal == RemovalKind.Extended2022 && TryRemoveLegacyDirectory(parent, directory))
                        continue;

                    if (directory.RecoveryHandle is { } pinned)
                        RemoveRecoveredEntry(pinned, directory.Path, directory.Attributes, retry: 0);
                    else
                        RemoveEntry(parent, directory.Name, directory.Path, removal, (directory.Attributes & FileAttributes.ReadOnly) != 0, ordinaryDirectory: true);

                    continue;
                }

                var path = Path.Join(directory.Path, entry.Name);
                var isDirectory = (entry.Attributes & FileAttributes.Directory) != 0;
                var isReparsePoint = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                var isWciDirectory = isDirectory && isReparsePoint && entry.ReparseTag is 0x80000018 or 0x90001018 or 0xa0000027 or 0xa0001027;
                if (isDirectory && (!isReparsePoint || isWciDirectory))
                {
                    if (!recursive)
                        continue;
                    if (isWciDirectory)
                        throw Win32Error("Traversing a WCI reparse directory", path, (int)WIN32_ERROR.ERROR_CANT_ACCESS_FILE);

                    PushDirectory(pending, directory.Handle, entry.Name, path, removal);
                    continue;
                }

                RemoveEntry(directory.Handle, entry.Name, path, removal, (entry.Attributes & FileAttributes.ReadOnly) != 0);
            }
        }
        finally
        {
            while (pending.TryPop(out var directory))
                directory.Dispose();
        }
    }

    private static void PushDirectory(Stack<OpenDirectory> pending, SafeFileHandle parent, string name, string path, RemovalKind removal)
    {
        OpenDirectory? directory = null;
        try
        {
            try
            {
                directory = StartDirectorySearch(parent, name, path, pin: null);
            }
            catch (IOException error) when (error.HResult == AccessDeniedHResult)
            {
                var pin = OpenRecoveryEntry(parent, name, path, removal, ordinaryDirectory: true, out _);

                // The DELETE handle denies moves or replacement while reopening the pinned entry for search.
                try
                {
                    directory = StartDirectorySearch(parent, name, path, pin);
                }
                catch
                {
                    pin.Dispose();
                    throw;
                }
            }

            pending.Push(directory);
            directory = null;
        }
        finally
        {
            directory?.Dispose();
        }
    }

    private static OpenDirectory StartDirectorySearch(SafeFileHandle parent, string name, string path, SafeFileHandle? pin)
    {
        SafeFileHandle handle;
        FileAttributes attributes;

        try
        {
            handle = OpenCheckedDirectory(parent, name, path, EnumerateDirectory, out attributes, shareDelete: pin is not null);
        }
        catch (IOException error) when (error.HResult is FileNotFoundHResult or DirectoryHResult)
        {
            // The search appends a wildcard, making this name a path component.
            throw Win32Error("Starting a directory search", path, (int)WIN32_ERROR.ERROR_PATH_NOT_FOUND);
        }

        try
        {
            var directory = new OpenDirectory(handle, name, path, attributes, pin);
            _ = ReadDirectoryBatch(directory);
            return directory;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static bool ReadDirectoryBatch(OpenDirectory directory)
    {
        const int fileIdExtdDirectoryInformation = 60;
        IO_STATUS_BLOCK io = default;
        int status;
        fixed (byte* buffer = directory.Entries)
            status = Nt.NtQueryDirectoryFile(Raw(directory.Handle), default, null, null, &io, buffer, (uint)directory.Entries.Length, (FILE_INFORMATION_CLASS)fileIdExtdDirectoryInformation, false, null, false).Value;
        GC.KeepAlive(directory.Handle);
        if (status < 0 || io.Information == 0)
        {
            // Both walks attempt final directory removal after any failed FindNextFileW.
            if (directory.Length != 0)
                return false;
            if (status is StatusNoSuchFile or StatusNoMoreFiles || status >= 0)
                throw Win32Error("Starting a directory search", directory.Path, (int)WIN32_ERROR.ERROR_FILE_NOT_FOUND);

            throw NtError("NtQueryDirectoryFile", directory.Path, status);
        }

        if (io.Information < DirectoryEntryNameOffset || io.Information > (nuint)directory.Entries.Length)
            throw Win32Error("Reading a directory entry", directory.Path, (int)WIN32_ERROR.ERROR_INVALID_DATA);

        directory.Offset = 0;
        directory.Length = (int)io.Information;
        return true;
    }

    private static bool ReadEntry(OpenDirectory directory, out NativeDirectoryEntry entry)
    {
        const int nameOffset = DirectoryEntryNameOffset;
        fixed (byte* buffer = directory.Entries)
        {
            while (true)
            {
                if (directory.Offset == directory.Length && !ReadDirectoryBatch(directory))
                {
                    entry = default;
                    return false;
                }

                var current = buffer + directory.Offset;
                var remaining = directory.Length - directory.Offset;
                if (remaining < nameOffset)
                    throw Win32Error("Reading a directory entry", directory.Path, (int)WIN32_ERROR.ERROR_INVALID_DATA);

                var next = *(uint*)current;
                if (next != 0 && (next < nameOffset || (next & 7) != 0 || next > remaining - nameOffset))
                    throw Win32Error("Reading a directory entry", directory.Path, (int)WIN32_ERROR.ERROR_INVALID_DATA);

                var recordLength = next == 0 ? remaining : (int)next;
                var nameLength = *(uint*)(current + 60);
                if (nameLength == 0 || (nameLength & 1) != 0 || nameLength > 255 * sizeof(char) || nameLength > recordLength - nameOffset)
                    throw Win32Error("Reading a directory entry name", directory.Path, (int)WIN32_ERROR.ERROR_INVALID_DATA);

                directory.Offset += recordLength;

                var name = new ReadOnlySpan<char>(current + nameOffset, (int)(nameLength / sizeof(char)));
                if (name.SequenceEqual(".") || name.SequenceEqual(".."))
                    continue;
                if (name.IndexOfAny("\0\\/:") >= 0)
                    throw Win32Error("Reading a directory entry name", directory.Path, (int)WIN32_ERROR.ERROR_INVALID_DATA);

                entry = new NativeDirectoryEntry(name.ToString(), (FileAttributes)(*(uint*)(current + 56)), *(uint*)(current + 68));
                return true;
            }
        }
    }

    private static bool TryRemoveLegacyDirectory(SafeFileHandle parent, OpenDirectory directory)
    {
        try
        {
            RemoveOnce();
            return true;
        }
        catch (IOException error) when (error.HResult == AccessDeniedHResult)
        {
            return false;
        }
        catch (IOException error) when (error.HResult == DirectoryNotEmptyHResult)
        {
            for (var retry = 0; ; retry++)
            {
                Thread.Sleep(10);
                try
                {
                    RemoveOnce();
                    return true;
                }
                catch (IOException) when (retry < 99)
                {
                    continue;
                }
            }
        }

        void RemoveOnce()
        {
            if (directory.RecoveryHandle is { } pinned)
                CheckDisposition(SetDisposition(pinned, Delete, legacy: true), directory.Path, legacy: true);
            else
                RemoveEntryOnce(parent, directory.Name, directory.Path, RemovalKind.LegacyDirectory, allowReadOnly: false);
        }
    }

    private static void RemoveEntry(SafeFileHandle parent, ReadOnlySpan<char> name, string path, RemovalKind kind, bool allowReadOnly, bool ordinaryDirectory = false)
    {
        // Share one retry budget across the open and disposition operations.
        for (var retry = 0; ; retry++)
        {
            try
            {
                RemoveEntryOnce(parent, name, path, kind, allowReadOnly);
                return;
            }
            catch (IOException error) when (retry < 25 && error is not FinalPathException && error.HResult is SharingViolationHResult or DirectoryNotEmptyHResult)
            {
                Thread.Sleep(Math.Min(retry * 5, 50));
            }
            catch (IOException error) when (kind is RemovalKind.Extended2022 or RemovalKind.Extended2025 && error is not FinalPathException && error.HResult == AccessDeniedHResult)
            {
                using var entry = OpenRecoveryEntry(parent, name, path, kind, ordinaryDirectory, out var attributes);
                RemoveRecoveredEntry(entry, path, attributes, retry);
                return;
            }
        }
    }

    private static void RemoveEntryOnce(SafeFileHandle parent, ReadOnlySpan<char> name, string path, RemovalKind kind, bool allowReadOnly)
    {
        var legacy = kind == RemovalKind.LegacyDirectory;
        var import = kind == RemovalKind.ImportedEntry;
        int status;
        using (var entry = Open(parent, name, path, FILE_ACCESS_RIGHTS.DELETE, caseInsensitive: import, shareDelete: !import, backupIntent: !import && !legacy))
        {
            RequireFinalPath(entry, path, kind);
            status = SetDisposition(entry, Delete, legacy);
            if (allowReadOnly && IsReadOnlyDispositionFailure(status))
                status = SetDisposition(entry, Delete | IgnoreReadOnly, legacy: false);
        }

        if (!import && allowReadOnly && IsReadOnlyDispositionFailure(status))
        {
            // Some filesystems require write-attributes access to ignore the read-only bit.
            // Keep the actual attribute intact for other links to the same file.
            using var entry = Open(parent, name, path, FILE_ACCESS_RIGHTS.DELETE | FILE_ACCESS_RIGHTS.FILE_WRITE_ATTRIBUTES, shareDelete: true, backupIntent: !legacy);
            RequireFinalPath(entry, path, kind);
            status = SetDisposition(entry, Delete | IgnoreReadOnly, legacy: false);
        }

        CheckDisposition(status, path, legacy);
    }

    private static void CheckDisposition(int status, string path, bool legacy)
    {
        if (status >= 0)
            return;

        // RemoveDirectoryW reports ERROR_ACCESS_DENIED on the equivalent legacy disposition failure.
        if (legacy && status == StatusCannotDelete)
            throw Win32Error("Removing a directory", path, (int)WIN32_ERROR.ERROR_ACCESS_DENIED);

        throw NtError("NtSetInformationFile", path, status);
    }

    private static bool IsReadOnlyDispositionFailure(int status) => status < 0 && (status == StatusCannotDelete || DosError(status) == (int)WIN32_ERROR.ERROR_ACCESS_DENIED);

    private static void RequireFinalPath(SafeFileHandle handle, string path, RemovalKind kind)
    {
        if (kind == RemovalKind.Extended2025 && !string.Equals(path, GetFinalPath(handle, path), StringComparison.OrdinalIgnoreCase))
            throw new IOException($"The opened path differs from '{path}'.", FinalPathMismatchHResult);
    }

    private static string GetFinalPath(SafeFileHandle handle, string path)
    {
        Span<char> buffer = stackalloc char[260];
        while (true)
        {
            uint length;
            fixed (char* characters = buffer)
                length = GetFinalPathNameByHandle(handle, characters, (uint)buffer.Length, 0);
            if (length == 0)
                throw new FinalPathException(path, Win32HResult(Marshal.GetLastPInvokeError()));
            if (length < buffer.Length)
                return new string(buffer[..(int)length]);

            buffer = new char[checked((int)length)];
        }
    }

    // VOLUME_NAME_DOS | FILE_NAME_NORMALIZED is zero for this Windows SDK call.
    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* path, uint capacity, uint flags);

    private static int SetDisposition(SafeFileHandle handle, uint flags, bool legacy)
    {
        const int fileDispositionInformation = 13;
        const int fileDispositionInformationEx = 64;
        IO_STATUS_BLOCK io = default;
        byte deleteFile = 1;

        var status = legacy
            ? Nt.NtSetInformationFile(Raw(handle), &io, &deleteFile, sizeof(byte), (FILE_INFORMATION_CLASS)fileDispositionInformation).Value
            : Nt.NtSetInformationFile(Raw(handle), &io, &flags, sizeof(uint), (FILE_INFORMATION_CLASS)fileDispositionInformationEx).Value;
        GC.KeepAlive(handle);
        return status;
    }

    private static HANDLE Raw(SafeFileHandle handle) => new HANDLE(handle.DangerousGetHandle());

    private static int DosError(int status) => unchecked((int)WcStorageSdk.RtlNtStatusToDosError(new NTSTATUS(status)));

    private static IOException NtError(string operation, string path, int status)
    {
        var error = DosError(status);
        return error is 0 or 317 ? new IOException($"{operation} failed for '{path}'.", status | 0x10000000) : Win32Error(operation, path, error);
    }

    private static IOException Win32Error(string operation, string path, int error) => new IOException($"{operation} failed for '{path}'.", Win32HResult(error));

    private static int Win32HResult(int error) => error > 0 ? unchecked((int)0x80070000) | (error & 0xffff) : error == 0 ? unchecked((int)0x80004005) : error;
}
