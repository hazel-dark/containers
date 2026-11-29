using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.WcStorage;

/// <summary>File metadata from a staged layer transport entry. Times are signed 100-nanosecond intervals since 1601 UTC.</summary>
public readonly record struct WcStorageTransportEntryInfo(long CreationTime, long LastAccessTime, long LastWriteTime,
    long ChangeTime, FileAttributes Attributes, bool UsesBackupRead);

/// <summary>Receives a leading-backslash transport path. A tombstone has null metadata.</summary>
public delegate void WcStorageTransportEntryHandler(string relativeName, WcStorageTransportEntryInfo? info);

/// <summary>Receives a data chunk for the last entry. The span is borrowed for the duration of the call.</summary>
public delegate void WcStorageTransportDataHandler(ReadOnlySpan<byte> data);

/// <summary>Reads the input side of a WC Storage layer transport.</summary>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static class WcStorageLayerTransportReader
{
    private const string DirectoryMetadataSuffix = ".$wcidirs$";
    private const FILE_FLAGS_AND_ATTRIBUTES TransportReadFlags = FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT;

    /// <summary>Walks a caller-owned extracted transport at a full Windows path and emits each entry and its data.</summary>
    /// <remarks>Keep the transport directory and its contents stable throughout the walk, including in callbacks.
    /// The reader rejects a reparse-point transport root and reports reparse-point directories at descent.</remarks>
    public static unsafe void Read(string transportDirectory, WcStorageTransportEntryHandler onEntry, WcStorageTransportDataHandler onData)
    {
        ArgumentException.ThrowIfNullOrEmpty(transportDirectory);
        ArgumentNullException.ThrowIfNull(onEntry);
        ArgumentNullException.ThrowIfNull(onData);
        if (transportDirectory.Contains('\0'))
            throw new ArgumentException("The transport directory contains a NUL character.", nameof(transportDirectory));

        var extended = transportDirectory.StartsWith(@"\\?\", StringComparison.Ordinal);
        if (extended && (transportDirectory.Length < 7 || !char.IsAsciiLetter(transportDirectory[4]) || transportDirectory[5] != ':' || transportDirectory[6] != '\\'))
            throw new ArgumentException("An extended transport path must name a local drive.", nameof(transportDirectory));

        var root = extended ? transportDirectory : @"\\?\" + transportDirectory;
        var rootAttributes = ReadPathAttributes(Path.TrimEndingDirectorySeparator(root));
        if (rootAttributes == uint.MaxValue)
            return;
        if (((FileAttributes)rootAttributes & FileAttributes.ReparsePoint) != 0)
            throw ReparsePointError(transportDirectory);

        var pending = new Queue<(string RelativePath, WcStorageDirectoryEntries Entries)>();
        try
        {
            QueueDirectory(pending, "", root);

            var buffer = new byte[0x10000];
            while (pending.TryPeek(out var directory))
            {
                var usesBackupRead = directory.RelativePath == @"\Hives";
                while (directory.Entries.TryTake(out var entry))
                {
                    if (entry.Name.Length > DirectoryMetadataSuffix.Length && entry.Name.EndsWith(DirectoryMetadataSuffix, StringComparison.Ordinal))
                        continue;

                    var relativePath = directory.RelativePath + "\\" + entry.Name;
                    var fullPath = root + relativePath;
                    var isDirectory = (entry.Attributes & FileAttributes.Directory) != 0;
                    var sourcePath = isDirectory ? fullPath + DirectoryMetadataSuffix : fullPath;
                    if (relativePath == @"\tombstones.txt")
                    {
                        ReadTombstones(sourcePath, onEntry);
                        continue;
                    }

                    ReadEntry(relativePath, fullPath, sourcePath, usesBackupRead, entry.Attributes, buffer, pending, onEntry, onData);
                }

                pending.Dequeue().Entries.Dispose();
            }
        }
        finally
        {
            while (pending.TryDequeue(out var directory))
                directory.Entries.Dispose();
        }
    }

    private static unsafe void ReadEntry(
        string relativePath,
        string fullPath,
        string sourcePath,
        bool usesBackupRead,
        FileAttributes transportAttributes,
        byte[] buffer,
        Queue<(string RelativePath, WcStorageDirectoryEntries Entries)> pending,
        WcStorageTransportEntryHandler onEntry,
        WcStorageTransportDataHandler onData)
    {
        var file = OpenRead(sourcePath, FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE, TransportReadFlags);
        void* backupContext = null;

        try
        {
            var basic = stackalloc long[5];
            new Span<long>(basic, 5).Clear();
            if (!WcStorageSdk.GetFileInformationByHandleEx(file, FILE_INFO_BY_HANDLE_CLASS.FileBasicInfo, basic, 40))
                throw LastError("GetFileInformationByHandleEx", sourcePath);

            var attributes = (uint*)(basic + 4);
            if (!usesBackupRead)
            {
                uint prefixBytes;

                // A short successful prefix read leaves the unfilled bytes from FILE_BASIC_INFO intact.
                if (!WcStorageSdk.ReadFile(file, (byte*)attributes, sizeof(uint), &prefixBytes, null))
                    throw LastError("ReadFile", sourcePath);
            }

            onEntry(relativePath, new WcStorageTransportEntryInfo(basic[0], basic[1], basic[2], basic[3], (FileAttributes)(*attributes), usesBackupRead));
            fixed (byte* bytes = buffer)
            {
                while (true)
                {
                    uint count;
                    if (usesBackupRead)
                    {
                        if (!WcStorageSdk.BackupRead(file, bytes, (uint)buffer.Length, &count, false, true, &backupContext))
                            throw LastError("BackupRead", sourcePath);
                    }
                    else if (!WcStorageSdk.ReadFile(file, bytes, (uint)buffer.Length, &count, null))
                    {
                        throw LastError("ReadFile", sourcePath);
                    }

                    if (count == 0)
                        break;

                    onData(buffer.AsSpan(0, (int)count));
                }
            }

            // The directory cursor is opened after the entry stream, before the input handle is closed.
            // Use the enumerated attributes for the stable tree so the cursor handles initial search failures.
            if ((transportAttributes & FileAttributes.Directory) != 0)
            {
                if ((transportAttributes & FileAttributes.ReparsePoint) != 0)
                    throw ReparsePointError(fullPath);

                QueueDirectory(pending, relativePath, fullPath);
            }
        }
        finally
        {
            if (backupContext != null)
                _ = WcStorageSdk.BackupRead(file, null, 0, null, true, true, &backupContext);

            _ = WcStorageSdk.CloseHandle(file);
        }
    }

    private static unsafe void ReadTombstones(string sourcePath, WcStorageTransportEntryHandler onEntry)
    {
        var file = OpenRead(sourcePath, FILE_SHARE_MODE.FILE_SHARE_READ, FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT);
        byte[] bytes;

        try
        {
            var tagInfo = stackalloc uint[2];
            if (!WcStorageSdk.GetFileInformationByHandleEx(file, FILE_INFO_BY_HANDLE_CLASS.FileAttributeTagInfo, tagInfo, 8))
                throw LastError("GetFileInformationByHandleEx", sourcePath);
            if (((FileAttributes)tagInfo[0] & FileAttributes.ReparsePoint) != 0)
                throw ReparsePointError(sourcePath);

            using var borrowed = new SafeFileHandle((nint)file, ownsHandle: false);
            using var manifest = new FileStream(borrowed, FileAccess.Read);
            bytes = WcStorageLayerTombstones.ReadManifestBytes(manifest);
        }
        finally
        {
            _ = WcStorageSdk.CloseHandle(file);
        }

        foreach (var entry in WcStorageLayerTombstones.Parse(bytes))
            onEntry(@"\Files" + entry, null);
    }

    private static void QueueDirectory(Queue<(string RelativePath, WcStorageDirectoryEntries Entries)> pending, string relativePath, string fullPath)
    {
        // Allocate queue capacity before opening a search handle.
        pending.EnsureCapacity(checked(pending.Count + 1));
        pending.Enqueue((relativePath, new WcStorageDirectoryEntries(fullPath)));
    }

    private static unsafe HANDLE OpenRead(string path, FILE_SHARE_MODE share, FILE_FLAGS_AND_ATTRIBUTES flags)
    {
        fixed (char* name = path)
        {
            const uint genericRead = 0x80000000;

            var file = WcStorageSdk.CreateFile(new PCWSTR(name), genericRead, share, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, flags, default);
            if ((nint)file == -1)
                throw LastError("CreateFileW", path);

            return file;
        }
    }

    private static unsafe uint ReadPathAttributes(string path)
    {
        fixed (char* name = path)
            return (uint)WcStorageSdk.GetFileAttributes(new PCWSTR(name));
    }

    private static IOException LastError(string operation, string path)
    {
        var hr = Marshal.GetHRForLastWin32Error();
        return new IOException($"{operation} failed while reading '{path}'.", hr != 0 ? hr : unchecked((int)0x80004005));
    }

    private static IOException ReparsePointError(string path) => new IOException($"The layer transport path '{path}' is a reparse point.", unchecked((int)0x80070780)); // ERROR_CANT_ACCESS_FILE
}
