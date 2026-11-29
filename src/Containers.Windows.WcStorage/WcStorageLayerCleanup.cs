using System.Runtime.Versioning;

namespace Containers.Windows.WcStorage;

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static partial class WcStorageLayerCleanup
{
    /// <summary>Runs WcDestroyLayer on the supplied path beneath a caller-owned image directory.</summary>
    /// <remarks>The same directory ownership and lifetime requirements as <see cref="DestroyOwnedLayer"/> apply.</remarks>
    public static void DestroyLayer(string layerPath, bool recursive)
    {
        ArgumentException.ThrowIfNullOrEmpty(layerPath);

        var terminator = layerPath.IndexOf('\0');
        if (terminator >= 0)
            layerPath = layerPath[..terminator];

        var path = Path.TrimEndingDirectorySeparator(layerPath);
        var imageDirectory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(imageDirectory))
            throw new ArgumentException("A layer path beneath an image directory is required.", nameof(layerPath));

        DestroyOwnedLayer(imageDirectory, Path.GetFileName(path), recursive);
    }

    /// <summary>Removes one named layer directory beneath a caller-owned image directory.</summary>
    /// <remarks>
    /// Supply an existing image directory on a directly mapped local NTFS drive or volume GUID path,
    /// and one layer name. The caller must control the image directory and keep its drive mapping,
    /// ancestry and layer contents stable during teardown. Windows checks the caller's access on every
    /// open. Recovery after access denied enables the process token's assigned take-ownership and restore
    /// privileges and leaves them enabled. The file operations retain the effective caller's identity.
    /// A recovered ordinary directory retains a noninheriting Administrators grant if it survives teardown. Ordinary subdirectories and WCI-backed directories are skipped when
    /// <paramref name="recursive"/> is false and can cause the final removal to fail.
    /// Recursive cleanup stops at a WCI-backed directory. Other reparse entries can be unlinked
    /// through their layer names. A failure can leave a partially removed layer.
    /// </remarks>
    public static void DestroyOwnedLayer(string ownedImageDirectory, string layerName, bool recursive)
    {
        ArgumentException.ThrowIfNullOrEmpty(ownedImageDirectory);
        ArgumentException.ThrowIfNullOrEmpty(layerName);
        ValidatePathComponent(layerName, nameof(layerName));

        ReadOnlySpan<char> path = ownedImageDirectory;

        var extended = path.StartsWith(@"\\?\", StringComparison.Ordinal);
        if (extended)
            path = path[4..];

        var separator = path.IndexOf('\\');
        if (separator < 0)
            throw new ArgumentException("The image directory must be a fully qualified local path.", nameof(ownedImageDirectory));

        var device = path[..separator];
        var drive = device.Length == 2 && char.IsAsciiLetter(device[0]) && device[1] == ':';
        var volume = extended && device.Length == 44 && device.StartsWith("Volume", StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(device[6..], "B", out _);
        if (!drive && !volume)
            throw new ArgumentException("The image directory requires a drive or volume GUID path.", nameof(ownedImageDirectory));

        var components = path[(separator + 1)..].TrimEnd('\\');
        if (!components.IsEmpty)
        {
            foreach (var range in components.Split('\\'))
                ValidatePathComponent(components[range], nameof(ownedImageDirectory));
        }

        try
        {
            using var image = OpenImageDirectory(device, components, ownedImageDirectory);
            DestroyDirectoryTree(image, layerName, Path.Join(ownedImageDirectory, layerName), recursive);
        }
        catch
        {
            // Release owned handles before a caller's exception filter sees a teardown failure.
            throw;
        }
    }

    private static void ValidatePathComponent(ReadOnlySpan<char> component, string argument)
    {
        if (component.Length > 255)
            throw new PathTooLongException("An image directory component exceeds the NTFS name limit.");
        if (component.IsEmpty || component[^1] is ' ' or '.' || component.IndexOfAny("\\/:*?\"<>|") >= 0 || WcStorageLayerTransportWriter.IsDeviceName(component))
            throw new ArgumentException("The path must contain ordinary Windows components.", argument);

        foreach (var character in component)
        {
            if (character < ' ')
                throw new ArgumentException("The path contains a Windows control character.", argument);
        }
    }
}
