using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Containers.Windows.WcStorage;

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static class WcStorageInitializeSandbox
{
    private const int InvalidArgument = unchecked((int)0x80070057);

    /// <summary>Populates filesystem stubs in an existing Windows container sandbox root.</summary>
    /// <param name="sandboxRoot">The caller-owned writable directory.</param>
    /// <param name="layers">The ordered layer descriptors before filesystem path preparation.</param>
    /// <param name="nestingMode">Zero selects the inner WCIFS instance. One selects the outer instance.</param>
    /// <returns>Zero on success or a signed failure HRESULT.</returns>
    /// <remarks>The operation is synchronous and borrows the input descriptors for the duration of the call.</remarks>
    public static int Initialize(string? sandboxRoot, ReadOnlySpan<WcStorageLayerDescriptor> layers, uint nestingMode)
    {
        if (sandboxRoot is null || sandboxRoot.Contains('\0'))
            return InvalidArgument;

        try
        {
            // Run initialization on the calling thread.
            WcStorageInitializeSandboxEx.InitializeFileSystem(sandboxRoot, layers, nestingMode);
            return 0;
        }
        catch (ArgumentException)
        {
            return InvalidArgument;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExternalException or OutOfMemoryException)
        {
            return error.HResult;
        }
    }
}
