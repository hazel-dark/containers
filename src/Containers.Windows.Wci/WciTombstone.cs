using System.Runtime.Versioning;

namespace Containers.Windows.Wci;

/// <summary>Sets the WCI deletion marker on a caller-controlled layer entry.</summary>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static class WciTombstone
{
    /// <summary>Sets a WCI tombstone on an existing file or directory.</summary>
    /// <param name="path">The path of an existing file or directory in a caller-controlled local layer.</param>
    /// <returns>The signed HRESULT. A missing assigned privilege returns <c>0xD0070514</c>.</returns>
    /// <remarks>
    /// On a denied open of a directly mounted local layer entry, recovery may enable
    /// take-ownership and restore privileges already assigned to the process token.
    /// The process retains each enabled privilege. File operations use the effective caller.
    /// Recovery can temporarily change the entry's owner, DACL and read-only attribute.
    /// A failure restoring the saved file basic information is returned after the marker is written.
    /// </remarks>
    public static int WciSetTombstone(string? path) => WciFixedTag.SetTombstone(path);
}
