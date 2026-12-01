using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.Vhd;

namespace Containers.Windows.Silos;

/// <summary>A private writable VHDX mounted at a unique directory for one job.</summary>
[SupportedOSPlatform(WcifsPlatform.WorkspaceSupportedVersion)]
public sealed partial class WcifsScratchDisk : IDisposable
{
    private static readonly VIRTUAL_STORAGE_TYPE Vhdx = new VIRTUAL_STORAGE_TYPE
    {
        DeviceId = PInvoke.VIRTUAL_STORAGE_TYPE_DEVICE_VHDX,
        VendorId = PInvoke.VIRTUAL_STORAGE_TYPE_VENDOR_MICROSOFT,
    };

    private readonly SafeFileHandle _disk;
    private readonly Lock _gate = new Lock();
    private bool _mounted;
    private bool _removed;

    /// <summary>Mounted NTFS directory to pass as the scratch parent to WcifsWorkspace.CreateMapped.</summary>
    public string MountPath { get; }

    private WcifsScratchDisk(SafeFileHandle disk, string mountPath)
    {
        _disk = disk;
        MountPath = mountPath;
    }

    /// <summary>Removes the directory mount and releases the temporary attachment. Close the silo
    /// and output streams first. The VHDX file stays available for checkpoint storage.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_mounted)
            {
                if (!PInvoke.DeleteVolumeMountPoint(MountPath + '\\'))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), $"DeleteVolumeMountPoint failed for '{MountPath}'.");

                _mounted = false;
            }

            _disk.Dispose();
            if (!_removed)
            {
                Directory.Delete(MountPath);
                _removed = true;
            }
        }
    }

    /// <summary>Creates a dynamically expanding VHDX, formats it and mounts it under mountParent.</summary>
    public static WcifsScratchDisk Create(string imagePath, string mountParent, long maximumSizeBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSizeBytes);
        return Mount(imagePath, mountParent, maximumSizeBytes);
    }

    /// <summary>Mounts an existing writable checkpoint copy under mountParent.</summary>
    public static WcifsScratchDisk Open(string imagePath, string mountParent) => Mount(imagePath, mountParent, null);

    private static unsafe WcifsScratchDisk Mount(string imagePath, string mountParent, long? maximumSizeBytes)
    {
        WcifsWorkspace.RequireWorkspacePlatform();
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);
        if (!Path.IsPathFullyQualified(imagePath) || !Path.GetExtension(imagePath).Equals(".vhdx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Supply an absolute VHDX file path.", nameof(imagePath));

        imagePath = Path.GetFullPath(imagePath);

        var parent = WcifsWorkspace.GetDirectory(mountParent);
        var path = Path.Join(parent, "vhdx-" + Guid.NewGuid().ToString("N"));
        WcifsWorkspace.CreateDirectoryExclusive(path);
        SafeFileHandle? disk = null;

        var created = false;
        try
        {
            if (maximumSizeBytes is long size)
            {
                var parameters = new CREATE_VIRTUAL_DISK_PARAMETERS { Version = CREATE_VIRTUAL_DISK_VERSION.CREATE_VIRTUAL_DISK_VERSION_2 };
                parameters.Version2.MaximumSize = (ulong)size;
                Check(PInvoke.CreateVirtualDisk(Vhdx, imagePath, default, default, default, 0, parameters, null, out disk), "CreateVirtualDisk");
                created = true;
            }
            else
            {
                var parameters = new OPEN_VIRTUAL_DISK_PARAMETERS { Version = OPEN_VIRTUAL_DISK_VERSION.OPEN_VIRTUAL_DISK_VERSION_2 };
                Check(PInvoke.OpenVirtualDisk(Vhdx, imagePath, default, default, parameters, out disk), "OpenVirtualDisk");
            }

            var lease = new WcifsScratchDisk(disk, path);
            Check(PInvoke.AttachVirtualDisk(disk, default, ATTACH_VIRTUAL_DISK_FLAG.ATTACH_VIRTUAL_DISK_FLAG_NO_DRIVE_LETTER, 0, null, null), "AttachVirtualDisk");

            var volume = GetScratchVolume(disk, created);
            if (!PInvoke.SetVolumeMountPoint(path + '\\', volume))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), $"SetVolumeMountPoint failed for '{volume}' at '{path}'.");

            lease._mounted = true;
            return lease;
        }
        catch (Exception error)
        {
            disk?.Dispose();
            try
            {
                Directory.Delete(path);
            }
            catch (Exception cleanup)
            {
                error.Data["WcifsMountCleanup"] = cleanup;
            }

            if (created)
            {
                try
                {
                    File.Delete(imagePath);
                }
                catch (Exception cleanup)
                {
                    error.Data["WcifsDiskCleanup"] = cleanup;
                }
            }

            throw;
        }
    }

    private static void Check(WIN32_ERROR code, string operation)
    {
        if (code != WIN32_ERROR.ERROR_SUCCESS)
            throw new Win32Exception((int)code, $"{operation} failed with {code}.");
    }
}
