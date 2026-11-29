using System.Runtime.Versioning;

namespace Containers.Windows.Wci;

public static partial class WciReparsePointWriter
{
    /// <summary>Sets WCI placeholder data on an existing entry in a caller-owned image layer.</summary>
    /// <param name="path">The path of the layer entry to update.</param>
    /// <param name="flags">The WCI placeholder flags.</param>
    /// <param name="layerId">The ID of the referenced image layer.</param>
    /// <param name="name">The name relative to that layer, or an empty string for its root.</param>
    /// <returns>The HRESULT for the operation.</returns>
    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    public static int WciSetReparsePointData(string? path, uint flags, Guid layerId, string? name) => WciSetReparsePointDataEx(path, flags, layerId, name, tagKind: 0, tagVersion: 0);
}
