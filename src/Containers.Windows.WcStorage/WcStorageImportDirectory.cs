using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Containers.Windows.WcStorage;

// The caller owns the destination on a directly mounted local drive and keeps
// the drive mapping, the path to the root, and the tree stable for this lifetime.
// Entries arrive in transport order and their returned handles are closed before
// the next entry.
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
internal sealed partial class WcStorageImportDirectory : IDisposable
{
    private readonly Lazy<SafeFileHandle> root;
    private bool disposed;

    internal WcStorageImportDirectory(string existingOwnedRoot)
    {
        root = new Lazy<SafeFileHandle>(() => OpenRoot(existingOwnedRoot));
    }

    internal SafeFileHandle Root
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return root.Value;
        }
    }

    internal static SafeFileHandle OpenRoot(string directoryPath, bool permitVolumeRoot = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(directoryPath);
        ReadOnlySpan<char> path = directoryPath;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw new ArgumentException("The restore destination must be a full path below a local drive root.", nameof(directoryPath));

        var components = path[3..].TrimEnd('\\');
        if (components.IsEmpty)
        {
            if (!permitVolumeRoot)
                throw new ArgumentException("A layer directory must be below the drive root.", nameof(directoryPath));
        }
        else
        {
            ValidateComponents(components, directoryPath);
        }

        var directory = OpenDirectory(null, WcStorageLocalDrive.GetDeviceName(path[..2]) + "\\", directoryPath);
        if (components.IsEmpty)
            return directory;

        try
        {
            foreach (var range in components.Split('\\'))
            {
                var child = OpenDirectory(directory, components[range], directoryPath);
                directory.Dispose();
                directory = child;
            }

            return directory;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    internal SafeFileHandle CreateEntry(string nativeRelativeName, WcStorageTransportEntryInfo info)
    {
        ValidateEntryName(nativeRelativeName);

        var parent = OpenEntryParent(nativeRelativeName, out var leafOffset);
        try
        {
            var leaf = nativeRelativeName.AsSpan(leafOffset);
            ValidateComponent(leaf, nativeRelativeName);

            var isDirectory = (info.Attributes & FileAttributes.Directory) != 0;
            var entry = CreateFileOrDirectory(parent, leaf, nativeRelativeName, isDirectory);

            try
            {
                // Check encryption after creating and opening the entry.
                if ((info.Attributes & FileAttributes.Encrypted) != 0)
                    throw new IOException($"Cannot restore the encrypted entry '{nativeRelativeName}'.", NotImplemented);

                ApplyBasicInfo(entry, nativeRelativeName, info);
                return entry;
            }
            catch
            {
                entry.Dispose();
                throw;
            }
        }
        finally
        {
            if (parent != Root)
                parent.Dispose();
        }
    }

    internal static SafeFileHandle OpenChildDirectory(SafeFileHandle parent, string name, string path)
    {
        ValidateComponent(name, path);
        return OpenDirectory(parent, name, path);
    }

    internal void RestoreDirectory(string nativeRelativeName, WcStorageTransportEntryInfo info)
    {
        ValidateEntryName(nativeRelativeName);

        var parent = OpenEntryParent(nativeRelativeName, out var leafOffset);
        try
        {
            var leaf = nativeRelativeName.AsSpan(leafOffset);
            ValidateComponent(leaf, nativeRelativeName);
            RestoreDirectoryTimes(parent, leaf, nativeRelativeName, info);
        }
        finally
        {
            if (parent != Root)
                parent.Dispose();
        }
    }

    private static void ValidateEntryName(string nativeRelativeName)
    {
        ArgumentException.ThrowIfNullOrEmpty(nativeRelativeName);
        if (nativeRelativeName[0] != '\\')
            throw new ArgumentException("The transport entry name must start with a backslash.", nameof(nativeRelativeName));
    }

    private SafeFileHandle OpenEntryParent(string nativeRelativeName, out int leafOffset)
    {
        var layer = Root;
        var parent = layer;
        leafOffset = 1;

        try
        {
            int separator;
            while ((separator = nativeRelativeName.IndexOf('\\', leafOffset)) >= 0)
            {
                var component = nativeRelativeName.AsSpan(leafOffset, separator - leafOffset);
                var componentPath = nativeRelativeName[..separator];
                ValidateComponent(component, componentPath);

                var child = OpenDirectory(parent, component, componentPath);
                if (parent != layer)
                    parent.Dispose();

                parent = child;
                leafOffset = separator + 1;
            }

            return parent;
        }
        catch
        {
            if (parent != layer)
                parent.Dispose();

            throw;
        }
    }

    private static void ValidateComponents(ReadOnlySpan<char> path, string displayPath)
    {
        foreach (var range in path.Split('\\'))
            ValidateComponent(path[range], displayPath);
    }

    internal static void ValidateComponent(ReadOnlySpan<char> component, string path)
    {
        // The object name is relative to a directory handle. Let the filesystem
        // decide which literal names it accepts, excluding path and stream syntax.
        if (component.IsEmpty || component is "." or ".." || component.IndexOfAny("\0\\/:") >= 0)
            throw Win32Error("Validating a layer path component", path, 123); // ERROR_INVALID_NAME
        if (component.Length >= ushort.MaxValue / sizeof(char))
            throw new PathTooLongException("A Windows path component exceeds the native counted-name limit.");
    }

    public void Dispose()
    {
        disposed = true;
        if (root.IsValueCreated)
            root.Value.Dispose();
    }
}
