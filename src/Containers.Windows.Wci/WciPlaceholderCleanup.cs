using System.Runtime.Versioning;
using Windows.Win32;

namespace Containers.Windows.Wci;

/// <summary>Removes WCIFS placeholder metadata from caller-controlled layer entries.</summary>
/// <remarks>Use an ordinary caller token for layer entries the caller has permission to modify.</remarks>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static class WciPlaceholderCleanup
{
    private const int InvalidArgument = unchecked((int)0x80070057);

    /// <summary>Removes an ordinary WCI reparse point from the supplied layer entry.</summary>
    /// <param name="path">The path of an existing file or directory in a caller-controlled layer. The first NUL ends the path.</param>
    /// <param name="formatVersion">Zero selects WCI. One selects WCI_1.</param>
    /// <returns>The signed HRESULT. An error restoring metadata may follow successful tag removal.</returns>
    public static int WcRemoveReparseData(string? path, uint formatVersion) => formatVersion switch
    {
        0 => WciFixedTag.Remove(path, WciSdk.IO_REPARSE_TAG_WCI),
        1 => WciFixedTag.Remove(path, WciSdk.IO_REPARSE_TAG_WCI_1),
        _ => InvalidArgument,
    };

    /// <summary>Removes a WCI tombstone from the supplied layer entry.</summary>
    /// <param name="path">The path of an existing file or directory in a caller-controlled layer. The first NUL ends the path.</param>
    /// <returns>The signed HRESULT. An error restoring metadata may follow successful tag removal.</returns>
    public static int WcRemoveTombstoneReparseData(string? path) => WciFixedTag.Remove(path, WciSdk.IO_REPARSE_TAG_WCI_TOMBSTONE);
}
