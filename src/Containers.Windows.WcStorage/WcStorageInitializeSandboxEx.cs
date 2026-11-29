using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;

namespace Containers.Windows.WcStorage;

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static partial class WcStorageInitializeSandboxEx
{
    private const int InvalidArgument = unchecked((int)0x80070057);

    /// <summary>Populates filesystem stubs and creates the offline delta hives of a Windows container sandbox.</summary>
    /// <param name="sandboxRoot">The existing caller-owned writable filesystem root.</param>
    /// <param name="registryRoot">The existing caller-owned registry state root, beneath which Hives is created.</param>
    /// <param name="layers">The ordered layer descriptors before filesystem path preparation.</param>
    /// <param name="nestingMode">Zero selects the inner WCIFS instance. One selects the outer instance.</param>
    /// <returns>Zero after dispatch completes, or a signed dispatch failure HRESULT.</returns>
    /// <remarks>Both workers finish before the call returns. Each callback logs operation failures.
    /// Keep the roots and layer paths stable during the call. Any stubs and hives already created
    /// remain in place. Workers use process identity when the caller has no thread token or Windows
    /// reports that the thread token is anonymous.</remarks>
    public static int Initialize(string? sandboxRoot, string? registryRoot, ReadOnlySpan<WcStorageLayerDescriptor> layers, uint nestingMode)
    {
        try
        {
            var layerSnapshot = layers.ToArray();

            // WcInitializeSandboxEx schedules filesystem first, then registry. Only the filesystem
            // worker uses the layer list and nesting mode.
            WcStorageWorkers.Invoke(() => RunInitialization("filesystem", () =>
            {
                ArgumentNullException.ThrowIfNull(sandboxRoot);
                if (sandboxRoot.Contains('\0'))
                    throw new ArgumentException("The sandbox root contains a NUL character.", nameof(sandboxRoot));

                InitializeFileSystem(sandboxRoot, layerSnapshot, nestingMode);
            }), () => RunInitialization("registry", () =>
            {
                ArgumentNullException.ThrowIfNull(registryRoot);
                WcStorageRegistrySandbox.Initialize(registryRoot);
            }));
            return 0;
        }
        catch (ArgumentException)
        {
            return InvalidArgument;
        }
        catch (TaskSchedulerException error) when (error.InnerException is OutOfMemoryException)
        {
            return error.InnerException.HResult;
        }
        catch (Exception error) when (IsOperationFailure(error))
        {
            return error.HResult;
        }
    }

    // Log callback failures here. The dispatcher handles token setup and teardown.
    private static void RunInitialization(string component, Action initialize)
    {
        try
        {
            initialize();
        }
        catch (Exception error) when (IsOperationFailure(error))
        {
            var hresult = error is ArgumentException ? InvalidArgument : error.HResult;
            SandboxInitializationEvents.Log.OperationFailed(component, hresult, error.Message);
        }
    }

    private static bool IsOperationFailure(Exception error) =>
        error is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or ExternalException or OutOfMemoryException or SecurityException;

    [EventSource(Name = "Containers-Windows-WcStorage-SandboxInitialization")]
    private sealed class SandboxInitializationEvents : EventSource
    {
        internal static readonly SandboxInitializationEvents Log = new SandboxInitializationEvents();

        [Event(1, Level = EventLevel.Warning)]
        public void OperationFailed(string component, int hresult, string detail) => WriteEvent(1, component, hresult, detail);
    }
}
