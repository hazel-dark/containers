using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Containers.Windows.WcStorage;

/// <summary>Imports ordinary WC Storage layers into a caller-owned layer tree.</summary>
/// <remarks>Supply a trusted transport, trusted parent layers and an existing destination below a directly
/// mapped local drive root. Keep those paths, their drive mappings, and their contents stable throughout
/// import. Backup streams can set file security using the caller's existing access and privileges.
/// A failure can leave a partially imported layer and attached WCIFS volume instances.</remarks>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static partial class WcStorageLayerImport
{
    private const int InvalidArgument = unchecked((int)0x80070057);

    /// <summary>Imports a parentless layer and restores its cached directory times after the last entry closes.</summary>
    public static void ImportBaseLayer(string transportDirectory, string layerRoot) => ImportLayer(transportDirectory, layerRoot, []);

    /// <summary>Imports entries and finalizes the offline registry using native layer format 1.</summary>
    /// <param name="transportDirectory">An existing, fully qualified local transport directory.</param>
    /// <param name="layerRoot">An existing local destination directory under the caller's exclusive control.</param>
    /// <param name="parentDirectories">The immediate parent first and the base image last, or an empty list for a base image.</param>
    /// <remarks>Format 1 still extracts file and directory entries; only the finalization worker selection changes.</remarks>
    public static void ImportWithRegistryFinalization(string transportDirectory, string layerRoot, ReadOnlySpan<string> parentDirectories)
    {
        var parents = new WcStorageLayerDescriptor[parentDirectories.Length];
        for (var index = 0; index < parents.Length; index++)
            parents[index] = new WcStorageLayerDescriptor(Guid.Empty, 0, parentDirectories[index]);

        ImportLayer(transportDirectory, layerRoot, parents, layerFormat: 1);
    }

    /// <summary>Restores a WC Storage transport and finalizes its filesystem and offline registry.</summary>
    /// <param name="transportDirectory">An existing, fully qualified local transport directory.</param>
    /// <param name="layerRoot">An existing local destination directory under the caller's exclusive control.</param>
    /// <param name="parentLayers">Image-layer descriptors in native order, the immediate parent first and the base image last.</param>
    /// <param name="layerFormat">Zero runs both workers. One runs registry finalization only, after the same extraction.</param>
    /// <param name="nestingMode">Inner instance (zero) or outer instance (one), used by parented format zero.</param>
    public static void ImportLayer(string transportDirectory, string layerRoot, ReadOnlySpan<WcStorageLayerDescriptor> parentLayers, uint layerFormat = 0, uint nestingMode = 0)
    {
        if (layerFormat > 1)
            throw new IOException("The WC Storage layer format must be zero or one.", InvalidArgument);

        var source = LocalPath(transportDirectory);
        var destination = LocalPath(layerRoot);
        if (WithoutExtendedPrefix(destination).Length == 3)
            throw new ArgumentException("The layer directory must be below the drive root.", nameof(layerRoot));
        if (IsWithin(destination, source) || IsWithin(source, destination))
            throw new ArgumentException("The transport and layer destination require separate directory trees.", nameof(layerRoot));

        var parents = parentLayers.ToArray();

        var cachedDirectories = new List<(string RelativePath, WcStorageTransportEntryInfo Info)>();
        var deletionEntries = new List<string>();
        SafeFileHandle? file = null;
        WcStorageImportRecords? records = null;

        var createdHives = false;
        using var directory = new WcStorageImportDirectory(destination);

        try
        {
            WcStorageLayerTransportReader.Read(source, StartEntry, WriteEntry);
        }
        finally
        {
            CloseEntry();
        }

        WcStorageBaseLayer.FinalizeImport(FinishRegistry, layerFormat == 0 ? FinishFileSystem : null);

        string ResolveParent(string? path)
        {
            var parent = LocalPath(path);
            if (IsWithin(destination, parent) || IsWithin(parent, destination))
                throw new ArgumentException("The destination overlaps a parent layer.", nameof(layerRoot));

            return parent;
        }

        void FinishRegistry()
        {
            var existingDestination = createdHives ? null : directory;
            if (parents.Length == 0)
                WcStorageRegistryLayer.Import(destination, [], existingDestination);
            else
                WcStorageRegistryLayer.Import(destination, parents[0].Path, parents[^1].Path, existingDestination, ResolveParent);
        }

        void FinishFileSystem()
        {
            if (parents.Length != 0)
            {
                var fileSystemLayers = WcStorageFileLayers.CreateFileSystemDescriptors(parents);
                for (var index = 0; index < fileSystemLayers.Length; index++)
                {
                    var parent = fileSystemLayers[index];

                    // The host descriptor uses the system volume root.
                    if (parent.Id != WcStorageFileLayers.HostId)
                        fileSystemLayers[index] = parent with { Path = ResolveParent(parent.Path) };
                }

                ImportParentFiles(destination + @"\Files", fileSystemLayers, nestingMode);
                if (deletionEntries.Count != 0)
                    WcStorageImportedFiles.RemoveEntries(directory.Root, destination, CollectionsMarshal.AsSpan(deletionEntries));
            }

            WcStorageBaseLayer.RestoreDirectories(directory, CollectionsMarshal.AsSpan(cachedDirectories));
        }

        void StartEntry(string relativeName, WcStorageTransportEntryInfo? info)
        {
            CloseEntry();
            if (info is not { } entry)
            {
                deletionEntries.Add(relativeName);
                return;
            }

            file = directory.CreateEntry(relativeName, entry);
            if (relativeName == @"\Hives" && (entry.Attributes & FileAttributes.Directory) != 0)
                createdHives = true;

            records = new WcStorageImportRecords(file);
            if ((entry.Attributes & FileAttributes.Directory) != 0)
                cachedDirectories.Add((relativeName, entry));
        }

        void WriteEntry(ReadOnlySpan<byte> data)
        {
            if (records is null)
                throw new InvalidDataException("The transport supplied data without an open layer entry.");

            records.Write(data);
        }

        void CloseEntry()
        {
            try
            {
                // Release the backup context even if the final record is incomplete.
                records?.Dispose();
            }
            finally
            {
                records = null;
                file?.Dispose();
                file = null;
            }
        }
    }

    private static string LocalPath(string? directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);

        var path = WithoutExtendedPrefix(directory);
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' || path.Contains('\0'))
            throw new ArgumentException("A fully qualified local drive path is required.", nameof(directory));

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var components = WithoutExtendedPrefix(fullPath)[3..];
        if (!components.IsEmpty)
        {
            foreach (var range in components.Split('\\'))
                WcStorageImportDirectory.ValidateComponent(components[range], directory);
        }

        return fullPath;
    }

    private static ReadOnlySpan<char> WithoutExtendedPrefix(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path.AsSpan(4) : path;

    private static bool IsWithin(string candidate, string root)
    {
        var path = WithoutExtendedPrefix(candidate);
        var prefix = WithoutExtendedPrefix(root).TrimEnd('\\');
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && (path.Length == prefix.Length || path[prefix.Length] == '\\');
    }
}
