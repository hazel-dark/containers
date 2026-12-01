using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.Silos;

/// <summary>A surviving file in a mapped workspace's writable layer.</summary>
/// <param name="MappedPath">The final absolute filename as seen by the silo.</param>
/// <param name="SourcePath">The host path of the entry supplying its data. A WCIFS placeholder
/// can still use a lower file's data after a rename or metadata-only change.</param>
public sealed record WcifsChangedFile(string MappedPath, string SourcePath);

public static partial class WcifsWorkspace
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
    private const uint Modified = 2;
    private const uint DirectoryPopulated = 4;
    private const uint Renamed = 8;

    /// <summary>Lists created and modified files by their final mapped names after silo teardown.</summary>
    /// <remarks>Pass the directory returned by CreateMapped. Keep the workspace and its lowers stable
    /// while collecting and reading the files. Changes accumulate across OpenMapped calls. Directory
    /// links are never traversed. File links are returned as entries.</remarks>
    public static IReadOnlyList<WcifsChangedFile> GetChangedFiles(string workspaceDirectory)
    {
        RequireWorkspacePlatform();

        var workspace = GetDirectory(workspaceDirectory);
        var manifest = ReadMappedWorkspace(workspace, Path.Combine(workspace, ViewName));
        var files = new List<WcifsChangedFile>();
        VisitChangedFiles(manifest, (file, _) => files.Add(file));
        return files;
    }

    // metadataPath is the physical private entry when it supplies file metadata. An
    // untouched lower child of a renamed directory can have just a clean read placeholder.
    private static void VisitChangedFiles(MappedWorkspaceManifest manifest, Action<WcifsChangedFile, string?> visit)
    {
        var view = Path.Combine(manifest.WorkspacePath, ViewName);
        var pending = new Stack<ChangeDirectory>();
        pending.Push(new ChangeDirectory(new DirectoryInfo(@"\\?\" + view), manifest.Layers[0].Path, false, []));

        var buffer = new byte[PInvoke.MAXIMUM_REPARSE_DATA_BUFFER_SIZE];

        while (pending.TryPop(out var directory))
        {
            var hidden = directory.Lowers.Count == 0 ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (directory.Upper is not null)
            {
                foreach (var entry in directory.Upper.EnumerateFileSystemInfos())
                {
                    hidden?.Add(entry.Name); // A tombstone also masks its lower name.

                    var mapped = Path.Join(directory.MappedPath, entry.Name);
                    var marker = ReadChangeMarker(entry, buffer);
                    if (marker.Tag == PInvoke.IO_REPARSE_TAG_WCI_TOMBSTONE)
                        continue;

                    if (entry is DirectoryInfo child)
                    {
                        if (marker.Tag != 0 && !marker.IsPlaceholder)
                            continue;

                        var includeAll = directory.IncludeAll || (marker.Flags & Renamed) != 0;
                        var lowers = includeAll && marker.IsPlaceholder && (marker.Flags & DirectoryPopulated) == 0 ? FindLowerDirectories(manifest.Layers, marker) : [];
                        pending.Push(new ChangeDirectory(child, mapped, includeAll, lowers));
                    }
                    else if (directory.IncludeAll || !marker.IsPlaceholder || (marker.Flags & Modified) != 0)
                    {
                        var source = marker.IsPlaceholder ? GetLowerFile(manifest.Layers, marker) : entry.FullName;
                        var privateMetadata = !marker.IsPlaceholder || (marker.Flags & Modified) != 0;
                        visit(new WcifsChangedFile(mapped, source), privateMetadata ? entry.FullName : null);
                    }
                }
            }

            if (hidden is null)
                continue;

            // A directory rename creates new mapped paths even for children never opened
            // by the worker. Merge its original directories in lower lookup order.
            var inherited = directory.Lowers.SelectMany(lower => lower.EnumerateFileSystemInfos()).Where(entry => !hidden.Contains(entry.Name)).GroupBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var group in inherited)
            {
                var winner = group.First();
                var mapped = Path.Join(directory.MappedPath, winner.Name);
                if (winner is FileInfo)
                    visit(new WcifsChangedFile(mapped, winner.FullName), null);
                else if ((winner.Attributes & FileAttributes.ReparsePoint) == 0)
                    pending.Push(new ChangeDirectory(null, mapped, true, group.OfType<DirectoryInfo>().Where(child => (child.Attributes & FileAttributes.ReparsePoint) == 0).ToList()));
            }
        }
    }

    private sealed record ChangeDirectory(DirectoryInfo? Upper, string MappedPath, bool IncludeAll, IReadOnlyList<DirectoryInfo> Lowers);

    private readonly record struct ChangeMarker(uint Tag, uint Flags, Guid LayerId, string? RelativeName)
    {
        internal bool IsPlaceholder => RelativeName is not null;
    }

    private static unsafe ChangeMarker ReadChangeMarker(FileSystemInfo entry, byte[] buffer)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
            return default;

        using var file = OpenWorkspaceEntry(entry.FullName, (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES, followReparse: false);
        var tag = GetAttributes(file, entry.FullName).ReparseTag;
        if (!IsWciPlaceholderTag(tag))
            return new ChangeMarker(tag, 0, Guid.Empty, null);

        uint bytes;
        fixed (byte* data = buffer)
        {
            if (!PInvoke.DeviceIoControl(new HANDLE(file.DangerousGetHandle()), PInvoke.FSCTL_GET_REPARSE_POINT, null, 0, data, (uint)buffer.Length, &bytes, null))
                throw WorkspaceWin32Error("Reading WCIFS placeholder", entry.FullName);
        }

        // The workspace reader validates the record and packs flags, GUID and counted UTF-16 name.
        var length = checked((ushort)buffer.Length);
        ThrowForFailure(CopyMarkerData(buffer.AsSpan(0, checked((int)bytes)), buffer, ref length), $"Reading WCIFS marker '{entry.FullName}'");

        var name = new string(MemoryMarshal.Cast<byte, char>(buffer.AsSpan(MarkerPackedHeaderSize, length - MarkerPackedHeaderSize)));
        return new ChangeMarker(tag, BinaryPrimitives.ReadUInt32LittleEndian(buffer), new Guid(buffer.AsSpan(4, 16)), name);
    }

    private static string GetLowerFile(WcifsMappedWorkspaceLayer[] layers, ChangeMarker marker)
    {
        var layer = Array.Find(layers, layer => layer.LayerId == marker.LayerId) ?? throw new InvalidDataException("A WCIFS placeholder references an unknown layer.");
        return GetLowerPath(layer.Path, marker.RelativeName!, directory: false) ?? throw new FileNotFoundException("The WCIFS placeholder's backing file is missing.", Path.Join(layer.Path, marker.RelativeName));
    }

    private static IReadOnlyList<DirectoryInfo> FindLowerDirectories(WcifsMappedWorkspaceLayer[] layers, ChangeMarker marker)
    {
        if (!Array.Exists(layers, layer => layer.LayerId == marker.LayerId))
            throw new InvalidDataException("A WCIFS placeholder references an unknown layer.");

        // The last descriptor in a multi-lower workspace is our generated directory skeleton.
        var physicalLayers = layers.AsSpan(0, layers.Length == 1 ? 1 : layers.Length - 1);
        var sources = new List<DirectoryInfo>();
        foreach (var layer in physicalLayers)
        {
            if (GetLowerPath(layer.Path, marker.RelativeName!, directory: true) is string path)
                sources.Add(new DirectoryInfo(path));
        }

        return sources;
    }

    private static string? GetLowerPath(string root, string relative, bool directory)
    {
        var path = @"\\?\" + root;
        var name = relative.AsSpan();
        foreach (var range in name.Split('\\'))
        {
            var part = name[range];
            if (part.IsEmpty || part is "." or ".." || part.IndexOfAny(InvalidFileNameChars) >= 0)
                throw new InvalidDataException($"Invalid WCIFS layer-relative path '{relative}'.");

            path = Path.Join(path, part);
            FileAttributes attributes;

            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }

            if (directory || range.End.Value < name.Length)
            {
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    return null;
            }
            else if ((attributes & FileAttributes.Directory) != 0)
            {
                return null;
            }
        }

        return path;
    }
}
