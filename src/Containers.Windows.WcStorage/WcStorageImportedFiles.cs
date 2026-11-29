using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Containers.Windows.WcStorage;

/// <summary>Finishes the filesystem worker for a staged parented WC Storage layer.</summary>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static class WcStorageImportedFiles
{
    private const string DeletionPrefix = @"\Files\";
    private const int FileNotFound = unchecked((int)0x80070002);

    /// <summary>Applies staged removals in encounter order, then restores cached directory times in reverse import order.</summary>
    /// <param name="ownedLayerRoot">The exact full path of the caller-owned layer directory on a directly mapped local NTFS drive.</param>
    /// <param name="deletionEntries">The leading-backslash transport paths beginning with <c>\Files\</c> that arrived with null metadata.</param>
    /// <param name="importedDirectories">Directory entries in import order, with leading-backslash paths relative to the layer.</param>
    /// <remarks>
    /// Call after the last input entry closes and the filesystem parent-import phase succeeds. Keep the drive
    /// mapping, directory ancestry, destination tree and staged lists stable. Ancestors of each cached directory
    /// must be ordinary directories. A missing deletion leaf is tolerated. Other deletion failures stop before
    /// timestamp restoration and leave completed removals in place.
    /// </remarks>
    public static void FinalizeAfterParentImport(string ownedLayerRoot, ReadOnlySpan<string> deletionEntries, ReadOnlySpan<(string RelativePath, WcStorageTransportEntryInfo Info)> importedDirectories)
    {
        ArgumentException.ThrowIfNullOrEmpty(ownedLayerRoot);

        var root = ownedLayerRoot.TrimEnd('\\');
        using var directory = new WcStorageImportDirectory(root);
        if (!deletionEntries.IsEmpty)
            RemoveEntries(directory.Root, root, deletionEntries);

        WcStorageBaseLayer.RestoreDirectories(directory, importedDirectories);
    }

    internal static void RemoveEntries(SafeFileHandle layer, string root, ReadOnlySpan<string> deletionEntries)
    {
        using var files = WcStorageLayerCleanup.OpenImportedEntryParent(layer, "Files", root + @"\Files");
        foreach (var stagedName in deletionEntries)
        {
            ReadOnlySpan<char> path = stagedName;

            // Transport tombstone names start with the Files directory relative to the destination root.
            if (!path.StartsWith(DeletionPrefix, StringComparison.Ordinal) || path.Length == DeletionPrefix.Length)
                throw new ArgumentException("A deletion entry must name a child of the layer's Files directory.", nameof(deletionEntries));

            try
            {
                RemoveEntry(files, path[DeletionPrefix.Length..], root + stagedName);
            }
            catch (IOException error) when (error.HResult == FileNotFound)
            {
                // A missing file already satisfies the deletion request.
                continue;
            }
        }
    }

    private static void RemoveEntry(SafeFileHandle files, ReadOnlySpan<char> relativeName, string path)
    {
        var ancestors = new List<SafeFileHandle>();
        var parent = files;

        try
        {
            int separator;
            while ((separator = relativeName.IndexOf('\\')) >= 0)
            {
                ancestors.EnsureCapacity(ancestors.Count + 1);
                parent = WcStorageLayerCleanup.OpenImportedEntryParent(parent, relativeName[..separator], path);
                ancestors.Add(parent);
                relativeName = relativeName[(separator + 1)..];
            }

            WcStorageLayerCleanup.RemoveImportedEntry(parent, relativeName, path);
        }
        finally
        {
            for (var index = ancestors.Count - 1; index >= 0; index--)
                ancestors[index].Dispose();
        }
    }
}
