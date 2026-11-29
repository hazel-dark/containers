using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.WcStorage;

/// <summary>Exports the filesystem portion of a Windows layer through backup-stream callbacks.</summary>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static partial class WcStorageFileSystemExport
{
    private const uint GenericRead = 0x80000000;
    private const uint AccessSystemSecurity = 0x01000000;
    private const uint TombstoneTag = 0xa000001f;
    private const uint IncludeEntry = 2;
    private const uint OmitOriginalDirectory = 4;
    private const uint IncludeOriginalChildren = 8;
    private const int InvalidArgument = unchecked((int)0x80070057);

    /// <summary>Exports filesystem entries and writes their completed tombstone manifest.</summary>
    /// <param name="layerRoot">The caller-owned layer directory containing Files.</param>
    /// <param name="scratchRoot">The caller-owned scratch tree to export, when supplied.</param>
    /// <param name="fileSystemLayers">Caller-owned layer file roots in native lookup order. The first is the comparison layer.</param>
    /// <param name="nestingMode">The WCIFS nesting mode, zero or one.</param>
    /// <param name="transportDirectory">The existing caller-owned transport directory that will receive tombstones.txt.</param>
    /// <param name="openTarget">Receives each file's transport path beginning with \Files and returns an owned writable backup-stream handle.</param>
    /// <remarks>Use stable caller-owned trees on directly mapped drives. Windows applies the caller's
    /// current access and privilege checks to source backup-stream reads.</remarks>
    public static void Export(string layerRoot, string? scratchRoot, ReadOnlySpan<WcStorageLayerDescriptor> fileSystemLayers, uint nestingMode, string transportDirectory, WcStorageExportTarget openTarget)
    {
        ValidatePath(transportDirectory);

        var tombstones = new List<string>();
        ExportLayerStream(layerRoot, scratchRoot, fileSystemLayers, nestingMode, openTarget, tombstones.Add);
        RejectRedirectedPath(Join(transportDirectory, WcStorageLayerTombstones.ManifestFileName));
        WcStorageLayerTombstones.Write(transportDirectory, tombstones);
    }

    internal static void ExportLayerStream(
        string layerRoot,
        string? scratchRoot,
        ReadOnlySpan<WcStorageLayerDescriptor> fileSystemLayers,
        uint nestingMode,
        WcStorageExportTarget openTarget,
        Action<string> onTombstone,
        bool prepareDescriptors = false)
    {
        ValidatePath(layerRoot);
        if (scratchRoot is not null)
            ValidatePath(scratchRoot);

        ArgumentNullException.ThrowIfNull(openTarget);
        ArgumentNullException.ThrowIfNull(onTombstone);

        var source = scratchRoot ?? layerRoot + @"\Files";
        RejectRedirectedPath(source);

        using (var root = OpenRead(source + '\\', GenericRead, FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE))
            WcStorageExportFile.Write(@"\Files", root.DangerousGetHandle(), 0, openTarget);

        // Emit the root entry before constructing the layer descriptor array.
        if (prepareDescriptors)
            fileSystemLayers = WcStorageFileLayers.CreateFileSystemDescriptors(fileSystemLayers);

        // Filesystem export recognizes the same four stub tags for inner and outer instances.
        if (fileSystemLayers.IsEmpty || nestingMode > 1)
            throw new IOException("The filesystem layer list or nesting mode is invalid.", InvalidArgument);

        var layerRoots = new Dictionary<Guid, string>(fileSystemLayers.Length);
        foreach (var layer in fileSystemLayers)
        {
            ValidatePath(layer.Path);

            // On this high-level image export, a supplied layer can provide file data. The host
            // descriptor participates in directory comparison only, including for parentless export.
            if (prepareDescriptors && layer.Id == WcStorageFileLayers.HostId)
                continue;

            layerRoots.TryAdd(layer.Id, Path.TrimEndingDirectorySeparator(layer.Path!));
        }

        var pending = new List<PendingDirectory>();
        ExportDirectory(source, "", fileSystemLayers[0].Path, emitAll: false, readOriginal: false, layerRoots, pending, openTarget, onTombstone);
    }

    private static void ExportDirectory(
        string directory,
        string relativeName,
        string? lowerDirectory,
        bool emitAll,
        bool readOriginal,
        Dictionary<Guid, string> layerRoots,
        List<PendingDirectory> pending,
        WcStorageExportTarget openTarget,
        Action<string> onTombstone,
        SafeFileHandle? parent = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tombstones = new List<string>();
        var checkedLowerDirectory = false;

        do
        {
            var directoryPath = directory.EndsWith('\\') ? directory : directory + '\\';
            using (var handle = OpenRead(directoryPath, GenericRead, FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE, noFollow: relativeName.Length != 0, parent: parent))
            {
                foreach (var entry in EnumerateContents(handle))
                {
                    if (!seen.Add(ToLowerName(entry.Name)))
                        continue;

                    var childRelativePath = Join(relativeName, entry.Name);
                    var isDirectory = (entry.Attributes & FileAttributes.Directory) != 0;
                    if (isDirectory && childRelativePath is (@"\System Volume Information" or @"\ProgramData\Microsoft\Diagnosis" or @"\WcSandboxState"))
                        continue;

                    var isReparse = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                    if (isReparse && entry.ReparseTag == TombstoneTag)
                    {
                        tombstones.Add(childRelativePath);
                        continue;
                    }

                    var child = Join(directoryPath, entry.Name);
                    var stub = isReparse && IsWciStub(entry.ReparseTag) ? ReadStub(child, allowRemovedTag: true, parent: handle) : null;
                    if (IsWciStub(entry.ReparseTag) && stub is null)
                        isReparse = false;

                    var emit = emitAll || stub is null || (stub.Value.Flags & IncludeEntry) != 0;
                    if (emit)
                    {
                        FlushPending(pending, openTarget);
                        ExportEntry(handle, child, childRelativePath, isDirectory, stub, layerRoots, openTarget);
                    }

                    if (isDirectory && (!isReparse || stub is not null))
                    {
                        CheckComparisonDirectory();

                        var lowerChild = lowerDirectory is null ? null : FindLowerEntry(lowerDirectory, entry.Name, layerRoots);
                        if (!emit)
                            pending.Add(new PendingDirectory(handle, child, childRelativePath, stub is not null));

                        var flags = stub?.Flags ?? 0;
                        ExportDirectory(child, childRelativePath, lowerChild, emitAll || (flags & IncludeOriginalChildren) != 0,
                            stub is not null && (flags & OmitOriginalDirectory) == 0, layerRoots, pending, openTarget, onTombstone, handle);

                        if (pending.Count != 0)
                            pending.RemoveAt(pending.Count - 1);
                    }
                }
            }

            if (!readOriginal || !emitAll)
                break;

            directory = ResolveStub(ReadStub(directory, allowRemovedTag: false, parent: parent)!.Value, layerRoots);
            RejectRedirectedPath(directory);
            parent = null;
            readOriginal = false;
        } while (true);

        if (!readOriginal && lowerDirectory is not null)
        {
            CheckComparisonDirectory();
            WcStorageDirectoryEntries.VisitStandard(lowerDirectory, entry =>
            {
                if (!seen.Contains(ToLowerName(entry.Name)))
                    tombstones.Add(Join(relativeName, entry.Name));
            });
        }

        if (tombstones.Count != 0)
            FlushPending(pending, openTarget);

        foreach (var tombstone in tombstones)
            onTombstone(tombstone);

        void CheckComparisonDirectory()
        {
            if (lowerDirectory is null || checkedLowerDirectory)
                return;

            RejectRedirectedPath(lowerDirectory);
            checkedLowerDirectory = true;
        }
    }

    private static void ExportEntry(SafeFileHandle parent, string path, string relativeName, bool isDirectory, Stub? stub, Dictionary<Guid, string> layerRoots, WcStorageExportTarget openTarget)
    {
        using var original = OpenRead(path, GenericRead | AccessSystemSecurity, FILE_SHARE_MODE.FILE_SHARE_READ, parent: parent);

        using var alternate = !isDirectory && stub is not null ? OpenOriginalData(path, parent, layerRoots) : null;
        WcStorageExportFile.Write(@"\Files" + relativeName, original.DangerousGetHandle(), alternate?.DangerousGetHandle() ?? 0, openTarget, omitReparse: stub is not null);
    }

    private static SafeFileHandle OpenOriginalData(string path, SafeFileHandle parent, Dictionary<Guid, string> layerRoots)
    {
        var originalPath = ResolveStub(ReadStub(path, allowRemovedTag: false, parent: parent)!.Value, layerRoots);
        RejectRedirectedPath(originalPath, includeLeaf: false);
        return OpenRead(originalPath, GenericRead, FILE_SHARE_MODE.FILE_SHARE_READ);
    }

    private static void FlushPending(List<PendingDirectory> pending, WcStorageExportTarget openTarget)
    {
        foreach (var entry in pending)
        {
            using var original = OpenRead(entry.Path, GenericRead | AccessSystemSecurity, FILE_SHARE_MODE.FILE_SHARE_READ, parent: entry.Parent);
            WcStorageExportFile.Write(@"\Files" + entry.RelativeName, original.DangerousGetHandle(), 0, openTarget, omitReparse: entry.IsStub);
        }

        pending.Clear();
    }

    private static void ValidatePath(string? path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (path.Contains('\0') || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("A fully qualified layer or transport path is required.", nameof(path));
    }

    private static bool IsWciStub(uint tag) => tag is 0x80000018 or 0x90001018 or 0xa0000027 or 0xa0001027;

    private static string Join(string directory, string name) => directory.EndsWith('\\') ? directory + name : directory + '\\' + name;

    private static string ToLowerName(string name) => string.Create(name.Length, name, static (output, value) =>
    {
        for (var i = 0; i < value.Length; i++)
            output[i] = (char)ToLowerCodeUnit(value[i]);
    });

    // MSVC wint_t is an unsigned short.
    [LibraryImport("api-ms-win-crt-private-l1-1-0.dll", EntryPoint = "_o_towlower")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial ushort ToLowerCodeUnit(ushort codeUnit);

    private readonly record struct PendingDirectory(SafeFileHandle Parent, string Path, string RelativeName, bool IsStub);
    private readonly record struct Stub(uint Flags, Guid Layer, string Name);
}
