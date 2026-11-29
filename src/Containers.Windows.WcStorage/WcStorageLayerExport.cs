using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;

namespace Containers.Windows.WcStorage;

[SupportedOSPlatform(WciPlatform.SupportedVersion)]
public static class WcStorageLayerExport
{
    /// <summary>Exports a layer using WC Storage image-layer descriptors in native parent order.</summary>
    /// <remarks>Use stable caller-owned trees on directly mapped drives and a separate transport tree.
    /// Placeholder data comes from the supplied parents. A parentless export compares against the Windows
    /// volume. An empty scratch path selects the layer's Files directory.</remarks>
    public static void ExportLayer(string layerRoot, string? scratchRoot, string transportDirectory, ReadOnlySpan<WcStorageLayerDescriptor> parentLayers, uint nestingMode = 0) =>
        Export(layerRoot, scratchRoot, parentLayers, nestingMode, transportDirectory, prepareDescriptors: true);

    /// <summary>Exports the filesystem and offline registry of a prepared layer to a caller-owned transport directory.</summary>
    /// <param name="fileSystemLayers">Caller-owned Files roots in native lookup order, with stable layer IDs.</param>
    public static void ExportPreparedLayer(string layerRoot, string? scratchRoot, ReadOnlySpan<WcStorageLayerDescriptor> fileSystemLayers, uint nestingMode, string transportDirectory) =>
        Export(layerRoot, scratchRoot, fileSystemLayers, nestingMode, transportDirectory, prepareDescriptors: false);

    private static void Export(string layerRoot, string? scratchRoot, ReadOnlySpan<WcStorageLayerDescriptor> descriptors, uint nestingMode, string transportDirectory, bool prepareDescriptors)
    {
        if (scratchRoot is { Length: 0 })
            scratchRoot = null;

        var layers = descriptors.ToArray();
        var output = Path.GetFullPath(transportDirectory);
        RequireSeparateTree(output, scratchRoot ?? layerRoot + @"\Files");
        RequireSeparateTree(output, layerRoot + @"\Hives");
        foreach (var layer in layers)
        {
            if (prepareDescriptors && layer.Id == WcStorageFileLayers.HostId)
                continue;

            string source;
            try
            {
                var path = prepareDescriptors ? WcStorageFileLayers.GetExplicitFileSystemPath(layer) : layer.Path;
                if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
                    continue;

                source = ComparablePath(path);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Descriptor validation runs in the producer after the Files root entry.
                continue;
            }

            RequireSeparateTree(output, source);
        }

        var handoff = new object();
        Entry? current = null;

        var entryRequested = false;
        var ending = false;
        var workerCompleted = false;
        Exception? workerError = null;

        using var workerToken = CaptureExportToken();

        // The worker applies the native duplicate explicitly, without flowing a managed execution context.
        var worker = new Thread(Produce) { IsBackground = true };
        worker.UnsafeStart();

        try
        {
            // Wait for the producer's first result so a source open failure is reported before opening transport
            // entries.
            var entry = RequestEntry();
            var destination = new WcStorageLayerTransportWriter(output, requireEmpty: false);
            while (entry is not null)
            {
                if (entry.Input is null)
                {
                    destination.AddTombstone(entry.Name);
                }
                else
                {
                    using var stream = new WcStorageExportPipeReader(entry.Input);
                    destination.WriteEntry(entry.Name, entry.Info, stream);
                }

                entry = RequestEntry();
            }

            destination.Complete();
        }
        catch (Exception error)
        {
            End();
            if (workerError is not null && !ReferenceEquals(workerError, error))
                error.Data["LayerExportWorkerError"] = workerError;

            throw;
        }

        End();

        Entry? RequestEntry()
        {
            lock (handoff)
            {
                current?.Input?.Dispose();
                current = null;
                entryRequested = true;
                Monitor.Pulse(handoff);
                while (entryRequested && !workerCompleted)
                    Monitor.Wait(handoff);

                if (workerError is not null)
                    ExceptionDispatchInfo.Throw(workerError);

                return workerCompleted ? null : current;
            }
        }

        void Publish(Entry entry)
        {
            lock (handoff)
            {
                while (!entryRequested && !ending)
                    Monitor.Wait(handoff);

                if (ending)
                    throw WcStorageOfflineRegistry.RegistryError((uint)WIN32_ERROR.ERROR_CANCELLED, "ExportCallback");

                current = entry;
                entryRequested = false;
                Monitor.Pulse(handoff);
            }
        }

        void End()
        {
            lock (handoff)
            {
                ending = true;

                // Close the reader before joining a producer that may be in WriteFile.
                current?.Input?.Dispose();
                current = null;
                Monitor.Pulse(handoff);
            }

            worker.Join();
        }

        void Produce()
        {
            Exception? failure = null;
            try
            {
                ApplyWorkerToken(workerToken);
                try
                {
                    WcStorageFileSystemExport.ExportLayerStream(layerRoot, scratchRoot, layers, nestingMode, OpenTarget, name => Publish(new Entry(@"\Files" + name, default, null)), prepareDescriptors);
                    WcStorageRegistryExport.ExportLayerStream(layerRoot, (name, info) => OpenTarget(@"\Hives" + name, info), requireOrdinarySource: true);
                }
                finally
                {
                    // The worker thread terminates after publishing its result.
                    _ = WcStorageSdk.RevertToSelf();
                }
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                lock (handoff)
                {
                    workerError = failure;
                    workerCompleted = true;
                    Monitor.PulseAll(handoff);
                }

                workerToken.Dispose();
            }
        }

        unsafe SafeFileHandle OpenTarget(string name, WcStorageExportFileInfo info)
        {
            // Allocate the owners before CreatePipe transfers two kernel handles.
            var input = new SafeFileHandle();
            var output = new SafeFileHandle();

            try
            {
                HANDLE reader, writer;
                if (!WcStorageSdk.CreatePipe(&reader, &writer, null, 0))
                    throw WcStorageOfflineRegistry.RegistryError((uint)Marshal.GetLastPInvokeError(), "CreatePipe");

                Marshal.InitHandle(input, (nint)reader);
                Marshal.InitHandle(output, (nint)writer);
                Publish(new Entry(name, info, input));
                return output;
            }
            catch
            {
                input.Dispose();
                output.Dispose();
                throw;
            }
        }
    }

    private static unsafe void ApplyWorkerToken(SafeAccessTokenHandle token)
    {
        if (!WcStorageSdk.SetThreadToken(null, new HANDLE(token.DangerousGetHandle())))
            throw WcStorageOfflineRegistry.RegistryError((uint)Marshal.GetLastPInvokeError(), "SetThreadToken");
    }

    private static unsafe SafeAccessTokenHandle CaptureExportToken()
    {
        HANDLE original;
        if (!WcStorageSdk.OpenThreadToken(WcStorageSdk.GetCurrentThread(), TOKEN_ACCESS_MASK.TOKEN_DUPLICATE, false, &original))
        {
            var error = (uint)Marshal.GetLastPInvokeError();
            if (error == (uint)WIN32_ERROR.ERROR_NO_TOKEN)
                return SafeAccessTokenHandle.InvalidHandle;

            throw WcStorageOfflineRegistry.RegistryError(error, "OpenThreadToken");
        }

        try
        {
            HANDLE duplicate;
            if (!WcStorageSdk.DuplicateToken(original, SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation, &duplicate))
                throw WcStorageOfflineRegistry.RegistryError((uint)Marshal.GetLastPInvokeError(), "DuplicateToken");

            try
            {
                return new SafeAccessTokenHandle((nint)duplicate);
            }
            catch
            {
                WcStorageSdk.CloseHandle(duplicate);
                throw;
            }
        }
        finally
        {
            WcStorageSdk.CloseHandle(original);
        }
    }

    private static void RequireSeparateTree(string output, string source)
    {
        var relative = Path.GetRelativePath(ComparablePath(source), ComparablePath(output));
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(@"..\", StringComparison.Ordinal))
            throw new ArgumentException("The export directory must be outside the source directories.", nameof(output));
    }

    private static string ComparablePath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length >= 7 && char.IsAsciiLetter(path[4]) && path[5] == ':' && path[6] == '\\')
            path = path[4..];

        return Path.GetFullPath(path);
    }

    private sealed record Entry(string Name, WcStorageExportFileInfo Info, SafeFileHandle? Input);
}
