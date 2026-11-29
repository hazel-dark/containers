using System.Runtime.Versioning;

namespace Containers.Windows.WcStorage;

/// <summary>Finalizes the imported directory metadata and offline hives of a prepared parentless layer.</summary>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static class WcStorageBaseLayer
{
    /// <summary>Finalizes a parentless layer after the caller has finished writing and closed its staged entries.</summary>
    /// <param name="layerRoot">The full path of the caller-owned layer below a directly mapped local drive, with its five staged hive deltas.</param>
    /// <param name="importedDirectories">Directory entries in the order they were imported, with leading-backslash paths relative to the layer.</param>
    /// <param name="registryOnly">Skips the filesystem finalization when true, matching import mode 1.</param>
    /// <remarks>Keep the layer tree and metadata stable for the duration of the call. The staged hives and
    /// listed directories must stay within the layer, with ordinary directories in their parent paths. Both
    /// workers finish before the call returns. A failure leaves completed hive copies and metadata writes in place.
    /// A registry worker failure takes precedence over a filesystem worker failure.</remarks>
    public static void FinalizePreparedBase(string layerRoot, ReadOnlyMemory<(string RelativePath, WcStorageTransportEntryInfo Info)> importedDirectories, bool registryOnly = false)
    {
        var root = NormalizeRoot(layerRoot);
        using var directory = new WcStorageImportDirectory(root);
        FinalizeImport(() => WcStorageRegistryLayer.Import(root, [], directory), registryOnly ? null : Restore);

        void Restore() => RestoreDirectories(directory, importedDirectories.Span);
    }

    internal static void FinalizeImport(Action finishRegistry, Action? finishFileSystem) => WcStorageWorkers.Invoke(finishRegistry, finishFileSystem);

    /// <summary>Restores the four cached file times of imported directories in reverse import order.</summary>
    /// <remarks>Pass directory entries with leading-backslash paths relative to the layer. Keep the caller-owned
    /// layer tree and metadata stable beneath a directly mapped local drive. A failure leaves earlier
    /// updates in place. Ancestors are opened relative to the layer without crossing reparse points.</remarks>
    public static void RestoreDirectoryMetadata(string layerRoot, ReadOnlySpan<(string RelativePath, WcStorageTransportEntryInfo Info)> importedDirectories)
    {
        var root = NormalizeRoot(layerRoot);
        if (importedDirectories.IsEmpty)
            return;

        using var directory = new WcStorageImportDirectory(root);
        RestoreDirectories(directory, importedDirectories);
    }

    internal static void RestoreDirectories(WcStorageImportDirectory directory, ReadOnlySpan<(string RelativePath, WcStorageTransportEntryInfo Info)> importedDirectories)
    {
        // Restore cached directory attributes in reverse import order.
        for (var index = importedDirectories.Length - 1; index >= 0; index--)
        {
            var (relativePath, info) = importedDirectories[index];
            if ((info.Attributes & FileAttributes.Directory) == 0)
                throw new ArgumentException("The imported entry must describe a directory.", nameof(importedDirectories));

            directory.RestoreDirectory(relativePath, info);
        }
    }

    private static string NormalizeRoot(string layerRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(layerRoot);
        if (layerRoot.Contains('\0') || !Path.IsPathFullyQualified(layerRoot) || layerRoot.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("A full Windows layer path is required.", nameof(layerRoot));

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(layerRoot));
    }
}
