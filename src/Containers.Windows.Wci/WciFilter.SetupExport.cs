using System.Runtime.InteropServices;

namespace Containers.Windows.Wci;

public static partial class WciFilter
{
    private const int SetupInvalidArgument = unchecked((int)0x80070057);
    private const int SetupInvalidJob = unchecked((int)0x80070006);
    private const int SetupOutOfMemory = unchecked((int)0x8007000E);

    /// <summary>Registers an ordered WCIFS layer union.</summary>
    /// <param name="job">The caller-owned job handle to forward to WCIFS. Null forwards zero for volume registration.</param>
    /// <param name="mode">The setup mode, from zero through three.</param>
    /// <param name="rootPath">The existing root path whose identity WCIFS should resolve.</param>
    /// <param name="layers">Existing layer paths and their descriptors, in lookup order.</param>
    /// <param name="instance">The named WCIFS instance on each volume.</param>
    /// <returns>A signed HRESULT. Earlier volume attachments remain in place on failure.</returns>
    /// <remarks>Keep the job open and the root and layer paths stable through setup. Setup uses the calling thread's security context.</remarks>
    public static int SetupFilter(SafeHandle? job, uint mode, string? rootPath, ReadOnlySpan<WciSetupLayer> layers, WciFilterInstance instance)
    {
        WciSetupLayer[] descriptors;
        string?[] layerPaths;

        try
        {
            descriptors = layers.ToArray();
            layerPaths = new string?[descriptors.Length];
            for (var i = 0; i < descriptors.Length; i++)
                layerPaths[i] = descriptors[i].Path;
        }
        catch (OutOfMemoryException)
        {
            return SetupOutOfMemory;
        }

        var result = CollectSetupPaths(rootPath, layerPaths, instance, ReadSetupIdentityRecord, out var root, out byte[]?[]? tokens);
        if (result < 0)
            return result;
        if (mode > (uint)WciIsolationMode.SparseHard || root is null)
            return SetupInvalidArgument;

        var retained = false;
        try
        {
            job?.DangerousAddRef(ref retained);

            var handle = job?.DangerousGetHandle() ?? 0;

            // Setup already has the identities needed to build the registration message.
            uint size = 0;
            result = BuildFilterConfiguration(handle, mode, root, tokens, descriptors, instance, ref size, out var message);
            if (result != 0)
                return result;

            return SendFilterMessage(message!, checkReplyOperation: false);
        }
        catch (ObjectDisposedException)
        {
            return SetupInvalidJob;
        }
        finally
        {
            if (retained)
                job!.DangerousRelease();
        }
    }
}
