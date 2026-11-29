using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Containers.Windows.WcStorage;

/// <summary>A managed WC_LAYER_DESCRIPTOR. The path is borrowed only by the native operation.</summary>
public readonly record struct WcStorageLayerDescriptor(Guid Id, uint Flags, string? Path);

public static class WcStorageFileLayers
{
    internal const uint ExcludeRecycleBin = 4;
    internal static readonly Guid HostId = new Guid("8264f677-40b0-4ca5-bf9a-944ac2da8087");
    private static readonly Guid LiteralPathId = new Guid("428e9592-c2cd-49d9-9da3-54e0b3f65777");
    private static volatile char hostDrive = '?';

    /// <summary>Prepares the ordered filesystem descriptors used by the WC Storage attach and sandbox routines.</summary>
    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    public static unsafe WcStorageLayerDescriptor[] CreateFileSystemDescriptors(ReadOnlySpan<WcStorageLayerDescriptor> layers)
    {
        var drive = hostDrive;
        if (drive == '?')
        {
            const int maxPath = 260;

            var windows = stackalloc char[maxPath];
            new Span<char>(windows, maxPath).Clear();
            if (WcStorageSdk.GetSystemWindowsDirectory(new PWSTR(windows), maxPath) == 0)
            {
                var hr = Marshal.GetHRForLastWin32Error();
                throw new IOException("Could not resolve the Windows system directory.", hr != 0 ? hr : unchecked((int)0x80004005));
            }

            hostDrive = drive = windows[0];
        }

        // The reserved literal-path descriptor retains its flags and path.
        var host = new WcStorageLayerDescriptor(HostId, ExcludeRecycleBin, drive + @":\");

        var result = new List<WcStorageLayerDescriptor>(layers.Length);
        var includesHost = false;
        foreach (var layer in layers)
        {
            if (layer.Id == HostId)
            {
                result.Add(host);
                includesHost = true;
            }
            else if (layer.Id == LiteralPathId)
            {
                result.Add(layer);
            }
            else
            {
                result.Add(layer with { Path = GetExplicitFileSystemPath(layer) });
            }
        }

        if (!includesHost)
            result.Add(host);

        return result.ToArray();
    }

    // The host descriptor requires system-drive discovery and is handled by the caller.
    internal static string GetExplicitFileSystemPath(WcStorageLayerDescriptor layer)
    {
        var path = layer.Path;
        if (layer.Id == LiteralPathId && path is not null)
            return path;

        if (string.IsNullOrEmpty(path) || path == @"\" || path.Contains('\0'))
            throw new ArgumentException("A filesystem layer requires a directory path.", nameof(layer));

        // Include any trailing backslash when comparing the suffix.
        var length = path.Length - (path[^1] == '\\' ? 1 : 0);
        return path.EndsWith(@"\Files", StringComparison.Ordinal) ? path : path[..length] + @"\Files";
    }
}
