namespace Containers.Windows.Silos;

public static partial class WcifsWorkspace
{
    /// <summary>Prepares a workspace on a privately mounted copy of a checkpoint VHDX
    /// for OpenMapped or GetChangedFiles on this host.</summary>
    /// <remarks>Use an offline workspace on its original NTFS filesystem. Supply equivalent,
    /// immutable lower directories at the same absolute paths and in their original order.
    /// The caller owns disk attachment, exclusive access during restore, and base version selection.
    /// The workspace directory itself can have a different drive letter or path.</remarks>
    public static void RestoreMapped(string workspaceDirectory, string mappedDirectory, params ReadOnlySpan<string> additionalLowerDirectories)
    {
        RequireWorkspacePlatform();
        RequireSupportedLayers(1 + additionalLowerDirectories.Length);

        var workspace = GetDirectory(workspaceDirectory);
        var lowers = new string[1 + additionalLowerDirectories.Length];
        lowers[0] = GetDirectory(mappedDirectory);
        for (var i = 0; i < additionalLowerDirectories.Length; i++)
            lowers[i + 1] = GetDirectory(additionalLowerDirectories[i]);

        CheckScratchParent(workspace, lowers);

        var manifest = ReadMappedWorkspace(workspace, Path.Combine(workspace, ViewName), lowers);

        if (manifest.Layers.Length > 1 && !PathEquals(manifest.WorkspacePath, workspace))
        {
            var supplemental = manifest.Layers[^1];
            var package = PackagePath(workspace, manifest.Layers.Length - 1, supplemental.LayerId);
            var alias = Path.Combine(package, "Files");
            supplemental.Path = Path.Combine(workspace, SupplementalName);
            SetLayerJunction(alias, supplemental.Path, create: false);
            CheckIdentity(alias, supplemental.LowerId, followReparse: true);
        }

        manifest.WorkspacePath = workspace;

        // Publish only after flushing the destination identities. A failed or interrupted
        // restore leaves the old manifest available for another attempt.
        var pending = Path.Combine(workspace, "workspace-" + Guid.NewGuid().ToString("N") + ".tmp");
        var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);

        try
        {
            using (file)
                WriteManifest(file, manifest);

            File.Move(pending, Path.Combine(workspace, ManifestName), overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }
}
