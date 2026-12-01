using System.Runtime.Versioning;
using System.Security.Cryptography;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.Silos;

/// <summary>The state of a mounted workspace's surviving output files before one job runs.</summary>
[SupportedOSPlatform(WcifsPlatform.WorkspaceSupportedVersion)]
public sealed class WcifsChangeBaseline
{
    internal string WorkspacePath { get; }
    internal WcifsWorkspace.WcifsWorkspaceEntryId ViewId { get; }
    internal Guid LayerId { get; }
    internal Dictionary<string, FileState> Files { get; } = new Dictionary<string, FileState>(StringComparer.Ordinal);

    internal WcifsChangeBaseline(WcifsWorkspace.MappedWorkspaceManifest manifest)
    {
        WorkspacePath = manifest.WorkspacePath;
        ViewId = manifest.ViewId;
        LayerId = manifest.Layers[0].LayerId;
    }

    internal readonly record struct FileState(string SourcePath, WcifsWorkspace.WcifsWorkspaceEntryId FileId, long Created, long Written, long Changed, uint Attributes, string? ContentHash);
}

public static partial class WcifsWorkspace
{
    /// <summary>Records the initial output state for a single job on this mounted workspace.
    /// Call after creation or restore, before starting workers.</summary>
    public static WcifsChangeBaseline CaptureChangeBaseline(string workspaceDirectory)
    {
        RequireWorkspacePlatform();

        var workspace = GetDirectory(workspaceDirectory);
        var manifest = ReadMappedWorkspace(workspace, Path.Combine(workspace, ViewName));
        var baseline = new WcifsChangeBaseline(manifest);
        VisitChangedFiles(manifest, (file, metadataPath) => baseline.Files.Add(file.MappedPath, ReadFileState(file, metadataPath)));
        return baseline;
    }

    /// <summary>Lists surviving files created or changed since the baseline, using silo-visible
    /// names and host-readable source paths. Call after closing the job on the same mount.</summary>
    public static IReadOnlyList<WcifsChangedFile> GetChangedFiles(string workspaceDirectory, WcifsChangeBaseline baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        RequireWorkspacePlatform();

        var workspace = GetDirectory(workspaceDirectory);
        var manifest = ReadMappedWorkspace(workspace, Path.Combine(workspace, ViewName));
        if (!PathEquals(workspace, baseline.WorkspacePath) || manifest.ViewId != baseline.ViewId || manifest.Layers[0].LayerId != baseline.LayerId)
            throw new ArgumentException("The baseline belongs to a different workspace.", nameof(baseline));

        var files = new List<WcifsChangedFile>();
        VisitChangedFiles(manifest, (file, metadataPath) =>
        {
            if (!baseline.Files.TryGetValue(file.MappedPath, out var before) || before != ReadFileState(file, metadataPath))
                files.Add(file);
        });
        return files;
    }

    private static WcifsChangeBaseline.FileState ReadFileState(WcifsChangedFile file, string? metadataPath)
    {
        // Data inherited through a renamed directory is immutable for this workspace.
        if (metadataPath is null)
            return new WcifsChangeBaseline.FileState(file.SourcePath, default, 0, 0, 0, 0, null);

        var privateData = metadataPath == file.SourcePath;
        var access = privateData ? FILE_ACCESS_RIGHTS.FILE_GENERIC_READ : FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES;
        using var handle = OpenWorkspaceEntry(metadataPath, (uint)access, followReparse: false);
        var raw = new HANDLE(handle.DangerousGetHandle());
        ThrowForFailure(ReadMarkerBasicInfo(raw, out var basic), $"Reading file metadata for '{metadataPath}'");

        var id = FileIdentity(handle, metadataPath);

        string? hash = null;
        if (privateData && (basic.FileAttributes & (uint)FileAttributes.ReparsePoint) == 0)
        {
            using var stream = new FileStream(handle, FileAccess.Read);
            hash = Convert.ToHexString(SHA256.HashData(stream));
        }

        return new WcifsChangeBaseline.FileState(file.SourcePath, id, basic.CreationTime, basic.LastWriteTime, basic.ChangeTime, basic.FileAttributes, hash);
    }
}
