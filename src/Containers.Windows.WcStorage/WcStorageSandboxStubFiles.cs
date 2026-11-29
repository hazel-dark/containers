using System.Diagnostics;
using System.Runtime.Versioning;

namespace Containers.Windows.WcStorage;

/// <summary>Materializes WCIFS sandbox placeholders from existing prepared layer trees.</summary>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public sealed partial class WcStorageSandboxStubFiles : IDisposable
{
    private const int InvalidArgument = unchecked((int)0x80070057);
    private const int InvalidData = unchecked((int)0x8007000d);
    private const int OutOfMemory = unchecked((int)0x8007000e);
    private const int FileCorrupt = unchecked((int)0x80070570);
    private const int CantAccessFile = unchecked((int)0x80070780);
    private const int UnexpectedFailure = unchecked((int)0x80004005);
    private const string ExtendedPathPrefix = @"\\?\";
    private const uint OuterTag = 0x90001018;
    private const uint InnerTag = 0x80000018;
    private const uint InnerLinkTag = 0xa0000027;
    private const uint OuterLinkTag = 0xa0001027;

    private sealed record LayerRoot(string Path, string Volume, byte[] Token);

    private readonly Dictionary<Guid, LayerRoot> layers;
    private readonly LayerRoot target;
    private readonly string detachPath;
    private readonly uint nestingMode;
    private readonly bool ownsAttachment;

    internal Guid TargetLayerId { get; }

    private WcStorageSandboxStubFiles(Dictionary<Guid, LayerRoot> layers, LayerRoot target, string detachPath, Guid targetLayerId, uint nestingMode, bool ownsAttachment)
    {
        this.layers = layers;
        this.target = target;
        this.detachPath = detachPath;
        this.nestingMode = nestingMode;
        this.ownsAttachment = ownsAttachment;
        TargetLayerId = targetLayerId;
        port = Connect();
    }

    /// <summary>Populates an existing target stub directory and marks it populated on success.</summary>
    /// <remarks>
    /// Supply stable, caller-owned local roots. The source directory must be in the first prepared
    /// layer and the target stub directory must be beneath the sandbox root. Windows authorizes
    /// each operation with the calling identity. Recovery after a denied final marker write-open
    /// can enable the primary process token's assigned take-ownership and restore privileges.
    /// A failure can leave entries already created.
    /// </remarks>
    /// <returns>A signed HRESULT, or zero on success.</returns>
    public static int Create(string? sandboxRoot, ReadOnlySpan<WcStorageLayerDescriptor> parentLayers, string? sourceDirectory, string? targetDirectory, bool expandDirectories, uint nestingMode)
    {
        if (parentLayers.IsEmpty || sandboxRoot is null || sourceDirectory is null || targetDirectory is null)
            return InvalidArgument;

        try
        {
            var prepared = WcStorageFileLayers.CreateFileSystemDescriptors(parentLayers);
            using var package = AttachCore(sandboxRoot, sandboxRoot + '\\', prepared, nestingMode, targetIsLayer: false, detachTargetOnDispose: true);
            package.PopulateDirectory(sourceDirectory, targetDirectory, prepared[0].Id, expandDirectories, (prepared[0].Flags & WcStorageFileLayers.ExcludeRecycleBin) != 0, allowUnresolvedTargetLeaf: true);
            package.MarkPopulated(targetDirectory);
            return 0;
        }
        catch (IOException error)
        {
            return error.HResult;
        }
        catch (ArgumentException)
        {
            return InvalidArgument;
        }
        catch (OutOfMemoryException)
        {
            return OutOfMemory;
        }
    }

    internal static WcStorageSandboxStubFiles Attach(string targetRoot, ReadOnlySpan<WcStorageLayerDescriptor> preparedLayers, uint nestingMode, bool detachTargetOnDispose = true) =>
        // Use the Files root for the imported layer's identity.
        AttachCore(targetRoot, targetRoot, preparedLayers, nestingMode, targetIsLayer: !detachTargetOnDispose, detachTargetOnDispose);

    private static WcStorageSandboxStubFiles AttachCore(string targetRoot, string tokenPath, ReadOnlySpan<WcStorageLayerDescriptor> preparedLayers, uint nestingMode, bool targetIsLayer, bool detachTargetOnDispose)
    {
        if (nestingMode > 1)
            throw new IOException("Invalid WCIFS nesting mode.", InvalidArgument);

        var root = NormalizePath(targetRoot);
        var targetVolume = WcStorageLocalDrive.GetDeviceName(root.AsSpan(0, 2));
        var layers = new Dictionary<Guid, LayerRoot>(preparedLayers.Length);
        RequireDirectoryPath(root);

        var targetToken = WcStorageFilter.AcquireSandboxRootToken(tokenPath, nestingMode, isLayer: targetIsLayer, out var created);

        foreach (var descriptor in preparedLayers)
        {
            var path = descriptor.Path ?? throw new IOException("Missing WCIFS layer path.", InvalidArgument);
            var normalized = NormalizePath(path);
            var sourceVolume = WcStorageLocalDrive.GetDeviceName(normalized.AsSpan(0, 2));
            RequireDirectoryPath(normalized);
            if (sourceVolume.Equals(targetVolume, StringComparison.OrdinalIgnoreCase) &&
                (IsWithin(root[2..], normalized[2..], StringComparison.OrdinalIgnoreCase) || (descriptor.Id != WcStorageFileLayers.HostId && IsWithin(normalized[2..], root[2..], StringComparison.OrdinalIgnoreCase))))
            {
                throw new IOException("WCIFS input layers must be separate from the sandbox target.", InvalidArgument);
            }

            var token = WcStorageFilter.AcquireSandboxRootToken(path, nestingMode, isLayer: true, out _);
            layers.TryAdd(descriptor.Id, new LayerRoot(normalized, sourceVolume, token));
        }

        // Begin detach cleanup after acquiring all root tokens.
        var ownsAttachment = detachTargetOnDispose && created;
        try
        {
            return new WcStorageSandboxStubFiles(layers, new LayerRoot(root, targetVolume, targetToken), targetRoot, CreateLayerId(), nestingMode, ownsAttachment);
        }
        catch
        {
            if (ownsAttachment)
                Detach(targetRoot, nestingMode);

            throw;
        }
    }

    internal void PopulateDirectory(string sourceDirectory, string targetDirectory, Guid sourceLayerId, bool expandDirectories, bool excludeRecycleBin, bool allowUnresolvedTargetLeaf = false)
    {
        sourceDirectory = NormalizePath(sourceDirectory);
        targetDirectory = NormalizePath(targetDirectory);
        _ = GetSourceRelativePath(sourceDirectory, GetLayer(sourceLayerId), allowRoot: true);
        _ = RelativePath(target.Path, targetDirectory, allowRoot: true);
        RequireDirectoryPath(sourceDirectory, ValidateStubReference);

        var targetTag = RequireDirectoryPath(targetDirectory, ValidateStubReference, allowUnresolvedTargetLeaf);

        // A terminal marker can be read and updated without resolving its backing. A Win32 probe
        // below that marker moves it into the ancestry, where the normal traversal guard applies.
        Action? beforeTargetProbe = allowUnresolvedTargetLeaf && IsWciStub(targetTag) ? ValidateTargetTraversal : null;
        WcStorageSandboxStubSelection.VisitDirectory(sourceDirectory, targetDirectory, expandDirectories,
            excludeRecycleBin, (entry, tag) => PopulateEntry(entry, tag, sourceLayerId, expandDirectories, excludeRecycleBin),
            beforeTargetProbe);

        void ValidateTargetTraversal() => RequireDirectoryPath(targetDirectory, ValidateStubReference);
    }

    private void PopulateEntry(WcStorageSandboxStubCandidate entry, uint tag, Guid sourceLayerId, bool expandDirectories, bool excludeRecycleBin)
    {
        var isReparse = (entry.SourceAttributes & FileAttributes.ReparsePoint) != 0;
        var isWci = isReparse && IsWciStub(tag);
        if (isReparse && !isWci)
        {
            // Pass other reparse tags to the WCIFS copy operation.
            CopyFile(entry.SourcePath, entry.TargetPath, sourceLayerId, tag);
            return;
        }

        var expand = expandDirectories && (entry.SourceAttributes & FileAttributes.Directory) != 0;
        if (expand)
        {
            var source = entry.SourcePath;
            if (isWci && excludeRecycleBin)
            {
                CreatePlaceholder(source, entry.TargetPath, sourceLayerId);
            }
            else
            {
                if (isWci)
                    (source, sourceLayerId) = FindOriginalFileFromStubFile(source, GetLayer(sourceLayerId));

                // An empty stored name selects the backing root itself.
                CopyFile(source, entry.TargetPath, sourceLayerId, allowSourceRoot: isWci);
            }

            WithExpansionDacl(entry.TargetPath, () => PopulateDirectory(source, entry.TargetPath, sourceLayerId, expandDirectories, excludeRecycleBin));
            return;
        }

        if (isWci && tag is InnerLinkTag or OuterLinkTag)
        {
            var link = ReadStub(entry.SourcePath);
            var original = GetLayer(link.LayerId, invalidLink: true);
            ValidateReference(original, link.RelativeName);
            PlacePlaceholder(original, link.RelativeName, entry.TargetPath, link with { LayerId = sourceLayerId });
        }
        else if (isWci && !excludeRecycleBin)
        {
            var stub = ReadStub(entry.SourcePath);

            // Copy the typed record from the source entry without opening its backing file.
            _ = GetBackingPath(GetLayer(stub.LayerId), stub.RelativeName);

            var source = GetLayer(sourceLayerId);
            var name = GetSourceRelativePath(entry.SourcePath, source);
            PlacePlaceholder(source, name, entry.TargetPath, stub with { Flags = stub.Flags & ~0xEu });
        }
        else
        {
            CreatePlaceholder(entry.SourcePath, entry.TargetPath, sourceLayerId);
        }
    }

    private void CopyFile(string sourcePath, string targetPath, Guid sourceLayerId, uint expectedTag = 0, bool allowSourceRoot = false)
    {
        sourcePath = NormalizePath(sourcePath);
        targetPath = NormalizePath(targetPath);

        var source = GetLayer(sourceLayerId);
        var sourceName = GetSourceRelativePath(sourcePath, source, allowRoot: allowSourceRoot);
        var targetName = PrepareTarget(targetPath);
        RequireDirectoryPath(ParentDirectory(sourcePath));

        using var file = OpenPath(sourcePath, FileReadAttributes, ReadWrite);
        RequireSourceTag(file, sourcePath, expectedTag);
        CopyLayerEntry(source.Token, sourceName, target.Token, targetName);
    }

    private void CreatePlaceholder(string sourcePath, string targetPath, Guid sourceLayerId)
    {
        var source = GetLayer(sourceLayerId);
        var name = GetSourceRelativePath(sourcePath, source);
        RequireSourceEntry(sourcePath, ValidateStubReference);
        PlacePlaceholder(source, name, targetPath, new WcStorageSandboxStub(0, 1, 0, sourceLayerId, name));
    }

    private void PlacePlaceholder(LayerRoot source, string sourceName, string targetPath, WcStorageSandboxStub stub)
    {
        var targetName = PrepareTarget(targetPath);
        CopyLayerPlaceholder(source.Token, sourceName, target.Token, targetName, stub);
    }

    private string PrepareTarget(string path)
    {
        var relative = RelativePath(target.Path, path);
        RequireDirectoryPath(ParentDirectory(path), ValidateStubReference);
        RequireDestinationIfPresent(path);
        return relative;
    }

    internal (string OriginalPath, Guid LayerId) FindOriginalFileFromStubFile(string sourcePath)
    {
        sourcePath = NormalizePath(sourcePath);

        var layer = layers.Values.FirstOrDefault(layer => IsWithin(layer.Path, sourcePath));
        if (layer is null)
            throw new IOException("The WCIFS stub is outside the supplied input layers.", InvalidArgument);

        return FindOriginalFileFromStubFile(sourcePath, layer);
    }

    private (string OriginalPath, Guid LayerId) FindOriginalFileFromStubFile(string sourcePath, LayerRoot layer)
    {
        _ = GetSourceRelativePath(sourcePath, layer);
        RequireDirectoryPath(ParentDirectory(sourcePath), ValidateStubReference);

        var stub = ReadStub(sourcePath);
        var original = GetLayer(stub.LayerId);
        return (ValidateReference(original, stub.RelativeName), stub.LayerId);
    }

    private LayerRoot GetLayer(Guid id, bool invalidLink = false) => layers.TryGetValue(id, out var layer)
        ? layer : throw new IOException($"WCIFS layer '{id}' was not supplied.", invalidLink ? unchecked((int)0x80070490) : UnexpectedFailure);

    private string ValidateReference(LayerRoot layer, string name)
    {
        var path = GetBackingPath(layer, name);
        RequireSourceEntry(path);
        return path;
    }

    private string GetBackingPath(LayerRoot layer, string name)
    {
        var relative = ValidateLayerRelativeName(name);
        var path = relative.Length == 0 ? layer.Path : WcStorageSandboxStubSelection.AppendName(layer.Path, relative);
        _ = GetSourceRelativePath(path, layer, allowRoot: true);
        return path;
    }

    private static string ValidateLayerRelativeName(string name)
    {
        // WCI records can carry a single separator before a layer-relative name.
        var relative = name.StartsWith('\\') ? name[1..] : name;
        foreach (var component in relative.AsSpan().Split('\\'))
        {
            if (relative.Length != 0 && !WcStorageSandboxStubSelection.IsOrdinaryName(relative.AsSpan(component)))
                throw new IOException("Invalid WCIFS layer-relative name.", FileCorrupt);
        }

        return relative;
    }

    private string GetSourceRelativePath(string path, LayerRoot root, bool allowRoot = false)
    {
        var relative = RelativePath(root.Path, path, allowRoot);
        if (target.Volume.Equals(root.Volume, StringComparison.OrdinalIgnoreCase) && IsWithin(target.Path[2..], path[2..], StringComparison.OrdinalIgnoreCase))
            throw new IOException("A WCIFS source entry cannot be inside the sandbox target.", InvalidArgument);

        return relative;
    }

    private static string NormalizePath(string path)
    {
        WcStorageSandboxStubSelection.ValidateDirectoryPath(path, nameof(path));
        if (path.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal))
            path = path[ExtendedPathPrefix.Length..];

        return char.ToUpperInvariant(path[0]) + path[1..Math.Max(3, path.AsSpan().TrimEnd('\\').Length)];
    }

    private static bool IsWithin(string root, string path, StringComparison comparison = StringComparison.Ordinal) => path.Equals(root, comparison) || path.StartsWith(root.EndsWith('\\') ? root : root + '\\', comparison);

    private static string RelativePath(string root, string path, bool allowRoot = false)
    {
        if (!IsWithin(root, path) || (!allowRoot && root.Length == path.Length))
            throw new IOException($"'{path}' is outside the supplied WCIFS root '{root}'.", InvalidArgument);

        return path.Length == root.Length ? string.Empty : path[(root.EndsWith('\\') ? root.Length : root.Length + 1)..];
    }

    private static string ParentDirectory(string path) => path[..Math.Max(3, path.LastIndexOf('\\'))];

    internal static bool IsWciStub(uint tag) => tag is InnerTag or OuterTag or InnerLinkTag or OuterLinkTag;

    // Report detach failures through diagnostics.
    private static void Detach(string path, uint nestingMode)
    {
        var result = WcStorageFilter.Detach(path, nestingMode);
        if (result < 0)
            Trace.TraceWarning("Could not detach the temporary WCIFS instance for '{0}' (0x{1:x8}).", path, result);
    }
}

internal readonly record struct WcStorageSandboxStub(uint Tag, uint Version, uint Flags, Guid LayerId, string RelativeName);
