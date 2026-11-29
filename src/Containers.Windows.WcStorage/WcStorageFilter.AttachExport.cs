using System.Runtime.InteropServices;
using Containers.Windows.Wci;

namespace Containers.Windows.WcStorage;

public static partial class WcStorageFilter
{
    /// <summary>Attaches the selected WCIFS instance and registers a filesystem layer union for a container job.</summary>
    /// <param name="job">The caller's existing container job, borrowed for the operation.</param>
    /// <param name="isolationMode">The native WCIFS isolation mode (0 through 3).</param>
    /// <param name="scratchRoot">The existing writable root for the union.</param>
    /// <param name="parentLayers">Image layer descriptors in precedence order. Ordinary paths are resolved to their Files roots.</param>
    /// <param name="instance">The inner or outer WCIFS instance.</param>
    /// <returns>Zero on success, or the signed HRESULT from descriptor preparation or setup.</returns>
    /// <remarks>Volume instances acquired during setup remain attached if a later stage fails.</remarks>
    public static int Attach(SafeHandle? job, uint isolationMode, string? scratchRoot, ReadOnlySpan<WcStorageLayerDescriptor> parentLayers, WcStorageFilterInstance instance)
    {
        WciSetupLayer[] layers;
        try
        {
            var descriptors = WcStorageFileLayers.CreateFileSystemDescriptors(parentLayers);
            layers = new WciSetupLayer[descriptors.Length];
            for (var i = 0; i < descriptors.Length; i++)
            {
                var descriptor = descriptors[i];
                layers[i] = new WciSetupLayer(descriptor.Id, (WciSetupLayerFlags)descriptor.Flags, descriptor.Path);
            }
        }
        catch (ArgumentException)
        {
            return unchecked((int)0x80070057); // E_INVALIDARG
        }
        catch (IOException error)
        {
            return error.HResult;
        }
        catch (OutOfMemoryException)
        {
            return unchecked((int)0x8007000E); // E_OUTOFMEMORY
        }

        var result = WciFilter.SetupFilter(job, isolationMode, scratchRoot, layers, (WciFilterInstance)instance);
        return result < 0 ? result : 0;
    }
}
