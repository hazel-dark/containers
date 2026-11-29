using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.WcStorage;

/// <summary>Writes WC Storage export entries to an existing, empty caller-owned directory.</summary>
/// <remarks>Keep exclusive control of the destination and call the writer in export order.
/// A failed write can leave partial output and ends the export. Input streams remain caller-owned.</remarks>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public sealed class WcStorageLayerTransportWriter
{
    private enum WriterState { Open, Writing, Closed }

    private const string Files = @"\Files";
    private const string FilesPrefix = @"\Files\";
    private const string Hives = @"\Hives";
    private const string HivesPrefix = @"\Hives\";
    private const string DirectorySuffix = ".$wcidirs$";
    private const int Unsupported = unchecked((int)0x80004001);

    private readonly string transportDirectory;
    private readonly List<string> tombstones = [];
    private readonly byte[] buffer = new byte[64 * 1024];
    private WriterState state;

    public WcStorageLayerTransportWriter(string transportDirectory)
        : this(transportDirectory, requireEmpty: true)
    {
    }

    // WcExportLayerEx drives this writer with a directory entry before that
    // directory's children. CreateDirectoryW and CREATE_NEW detect collisions
    // as each entry arrives. There is no initial enumeration of the transport.
    internal WcStorageLayerTransportWriter(string transportDirectory, bool requireEmpty)
    {
        ArgumentException.ThrowIfNullOrEmpty(transportDirectory);
        if (!requireEmpty)
        {
            WcStorageFileSystemExport.RejectRedirectedPath(transportDirectory);
            this.transportDirectory = transportDirectory;
            return;
        }

        var directory = new DirectoryInfo(transportDirectory);
        if (!directory.Exists)
            throw new DirectoryNotFoundException(directory.FullName);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The export destination must be an ordinary directory.");
        if (directory.EnumerateFileSystemInfos().Any())
            throw new IOException("An empty ordinary directory is required for the export.");

        this.transportDirectory = directory.FullName;
    }

    /// <summary>Writes one file or directory and its backup bytes using a native export name.</summary>
    /// <remarks>The callback's name includes the leading backslash and Files or Hives prefix.
    /// The Hives directory does not consume its input stream.</remarks>
    public void WriteEntry(string nativeName, WcStorageExportFileInfo info, Stream backupData)
    {
        CheckOpen();
        ArgumentException.ThrowIfNullOrEmpty(nativeName);
        ArgumentNullException.ThrowIfNull(backupData);
        state = WriterState.Writing;

        try
        {
            var hiveDirectory = nativeName == Hives;
            var hiveData = nativeName.StartsWith(HivesPrefix, StringComparison.Ordinal);
            if (!hiveDirectory && !hiveData)
                ValidateFilesName(nativeName);

            var directory = (info.Attributes & FileAttributes.Directory) != 0;
            if ((hiveDirectory || nativeName == Files) && !directory)
                throw new ArgumentException("An export root entry must be a directory.", nameof(info));
            if (hiveData)
                ValidateHive(nativeName, info.Attributes);

            var outputPath = transportDirectory + nativeName;
            if (directory)
            {
                CreateDirectory(outputPath);
                outputPath += DirectorySuffix;
            }

            WriteOutput(outputPath, info, backupData, hiveDirectory, hiveData);
            state = WriterState.Open;
        }
        catch
        {
            state = WriterState.Closed;
            throw;
        }
    }

    /// <summary>Records an ordered tombstone entry from the native Files namespace.</summary>
    public void AddTombstone(string nativeName)
    {
        CheckOpen();
        ArgumentException.ThrowIfNullOrEmpty(nativeName);
        ValidateFilesName(nativeName);
        tombstones.Add(nativeName[Files.Length..]);
    }

    /// <summary>Finishes the export by writing tombstones.txt.</summary>
    public unsafe void Complete()
    {
        CheckOpen();
        state = WriterState.Closed;

        // Only the manifest replaces an existing output file. The caller keeps the destination stable throughout
        // export.
        var manifest = Path.Combine(transportDirectory, WcStorageLayerTombstones.ManifestFileName);
        fixed (char* path = manifest)
        {
            var attributes = (uint)WcStorageSdk.GetFileAttributes(new PCWSTR(path));
            if (attributes == uint.MaxValue)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error != (int)WIN32_ERROR.ERROR_FILE_NOT_FOUND)
                    throw WcStorageOfflineRegistry.RegistryError((uint)error, "GetFileAttributesW", manifest);
            }
            else if ((attributes & (uint)FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"The export manifest '{manifest}' is a reparse point.");
            }
        }

        WcStorageLayerTombstones.Write(transportDirectory, tombstones);
    }

    private void CheckOpen()
    {
        if (state != WriterState.Open)
            throw new InvalidOperationException("The export writer is busy or has ended.");
    }

    private static void ValidateFilesName(string nativeName)
    {
        if (nativeName == Files)
            return;
        if (!nativeName.StartsWith(FilesPrefix, StringComparison.Ordinal))
            throw new ArgumentException("The export name must start with \\Files.", nameof(nativeName));

        ReadOnlySpan<char> invalid = Path.GetInvalidFileNameChars();

        var relativePart = nativeName.AsSpan(FilesPrefix.Length);
        foreach (var range in relativePart.Split('\\'))
        {
            var component = relativePart[range];
            if (component.IsEmpty || component[^1] is ' ' or '.' || component.IndexOfAny(invalid) >= 0 || IsDeviceName(component))
                throw new ArgumentException("The export name contains an invalid Windows path component.", nameof(nativeName));
        }
    }

    internal static bool IsDeviceName(ReadOnlySpan<char> component)
    {
        var dot = component.IndexOf('.');
        var stem = (dot < 0 ? component : component[..dot]).TrimEnd(' ');
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return stem.Length == 4 && (stem[^1] is >= '1' and <= '9' or '¹' or '²' or '³') && (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) || stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase));
    }

    private static void ValidateHive(string nativeName, FileAttributes attributes)
    {
        var expected = false;
        foreach (var hive in WcStorageRegistryLayer.HiveNames)
        {
            if (nativeName == HivesPrefix + hive + "_Delta")
            {
                expected = true;
                break;
            }
        }

        const FileAttributes nonFile = FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint;
        if (!expected || (attributes & nonFile) != 0)
            throw new IOException("The export supports ordinary files for the five prepared offline delta hives.", Unsupported);
    }

    private static unsafe void CreateDirectory(string path)
    {
        fixed (char* text = path)
        {
            if (!WcStorageSdk.CreateDirectory(new PCWSTR(text), null))
                throw LastError("CreateDirectoryW", path);
        }
    }

    private unsafe void WriteOutput(string path, WcStorageExportFileInfo info, Stream source, bool hiveDirectory, bool hiveData)
    {
        const uint genericWrite = 0x40000000;

        var nativePath = hiveData && path.Length >= 248 && !path.StartsWith(@"\\?\", StringComparison.Ordinal) ? @"\\?\" + path : path;
        HANDLE file;
        fixed (char* text = nativePath)
        {
            file = WcStorageSdk.CreateFile(new PCWSTR(text), hiveData ? (uint)WcStorageImportDirectory.RestoreAccess : genericWrite,
                hiveData ? 0 : FILE_SHARE_MODE.FILE_SHARE_READ, null, FILE_CREATION_DISPOSITION.CREATE_NEW,
                hiveData ? FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS : 0, default);
            if ((nint)file == -1)
                throw LastError("CreateFileW", path);
        }

        try
        {
            if (hiveData)
            {
                // Check encryption after creating the file.
                if ((info.Attributes & FileAttributes.Encrypted) != 0)
                    throw new IOException($"WC Storage cannot restore the encrypted hive '{path}'.", Unsupported);

                SetBasicInfo(file, path, info, (uint)info.Attributes);
                WriteHiveData(file, path, source, info);
            }
            else
            {
                Span<byte> attributes = stackalloc byte[sizeof(uint)];
                BinaryPrimitives.WriteUInt32LittleEndian(attributes, (uint)info.Attributes);
                WriteBytes(file, path, attributes);
                if (!hiveDirectory)
                {
                    int read;
                    while ((read = source.Read(buffer)) != 0)
                        WriteBytes(file, path, buffer.AsSpan(0, read));
                }

                SetBasicInfo(file, path, info, 0);
            }
        }
        finally
        {
            _ = WcStorageSdk.CloseHandle(file);
        }
    }

    private void WriteHiveData(HANDLE file, string path, Stream source, WcStorageExportFileInfo info)
    {
        using var borrowed = new SafeFileHandle((nint)file, ownsHandle: false);
        using var records = new WcStorageImportRecords(borrowed, processSecurity: false);
        int read;
        while ((read = source.Read(buffer)) != 0)
            records.Write(buffer.AsSpan(0, read));

        // The pipe can end partway through a record. Apply final metadata and close the backup context before the
        // next request reports the producer's status.
        if (source is not WcStorageExportPipeReader)
            records.CompleteData();

        SetBasicInfo(file, path, info, (uint)info.Attributes);
    }

    private static unsafe void WriteBytes(HANDLE file, string path, ReadOnlySpan<byte> data)
    {
        uint written;
        fixed (byte* bytes = data)
        {
            // The ordinary transport branch tests only WriteFile's Boolean result.
            if (!WcStorageSdk.WriteFile(file, bytes, (uint)data.Length, &written, null))
                throw LastError("WriteFile", path);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        internal long CreationTime;
        internal long LastAccessTime;
        internal long LastWriteTime;
        internal long ChangeTime;
        internal uint FileAttributes;
    }

    private static unsafe void SetBasicInfo(HANDLE file, string path, WcStorageExportFileInfo info, uint attributes)
    {
        var native = new FileBasicInfo
        {
            CreationTime = info.CreationTime,
            LastAccessTime = info.LastAccessTime,
            LastWriteTime = info.LastWriteTime,
            ChangeTime = info.ChangeTime,
            FileAttributes = attributes,
        };
        if (!WcStorageSdk.SetFileInformationByHandle(file, FILE_INFO_BY_HANDLE_CLASS.FileBasicInfo, &native, (uint)sizeof(FileBasicInfo)))
            throw LastError("SetFileInformationByHandle", path);
    }

    private static IOException LastError(string operation, string path)
    {
        var hr = Marshal.GetHRForLastWin32Error();
        return new IOException($"{operation} failed for '{path}'.", hr != 0 ? hr : unchecked((int)0x80004005));
    }
}
