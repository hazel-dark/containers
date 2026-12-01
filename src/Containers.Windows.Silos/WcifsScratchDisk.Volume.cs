using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Ioctl;

namespace Containers.Windows.Silos;

public sealed partial class WcifsScratchDisk
{
    private const FILE_SHARE_MODE DeviceShare = FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE;

    // FormatEx invokes its completion callback on the calling thread and has no context parameter.
    [ThreadStatic]
    private static (bool Success, uint LastMessage) _formatResult;

    private static unsafe string GetScratchVolume(SafeFileHandle disk, bool initialize)
    {
        Span<char> physicalPath = stackalloc char[260];

        var bytes = (uint)(physicalPath.Length * sizeof(char));
        Check(PInvoke.GetVirtualDiskPhysicalPath(disk, ref bytes, physicalPath), "GetVirtualDiskPhysicalPath");

        var path = physicalPath[..physicalPath.IndexOf('\0')].ToString();

        // A private writable copy may require a new disk signature when an identical
        // checkpoint is already online. The virtual disk handle anchors this device.
        const uint access = (uint)(GENERIC_ACCESS_RIGHTS.GENERIC_READ | GENERIC_ACCESS_RIGHTS.GENERIC_WRITE);

        using var physical = PInvoke.CreateFile(path, access, DeviceShare, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, default);
        if (physical.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Could not open the attached disk '{path}'.");

        STORAGE_DEVICE_NUMBER number = default;
        Control(physical, PInvoke.IOCTL_STORAGE_GET_DEVICE_NUMBER, [], MemoryMarshal.AsBytes(new Span<STORAGE_DEVICE_NUMBER>(ref number)));

        if (initialize)
            InitializeScratchLayout(physical);

        var layoutBuffer = ReadLayout(physical);
        ref var layout = ref MemoryMarshal.AsRef<DRIVE_LAYOUT_INFORMATION_EX>(layoutBuffer.AsSpan());
        long? dataOffset = null;
        foreach (var entry in layout.PartitionEntry.AsSpan(checked((int)layout.PartitionCount)))
        {
            if (entry.PartitionStyle == PARTITION_STYLE.PARTITION_STYLE_GPT && entry.Gpt.PartitionType == PInvoke.PARTITION_BASIC_DATA_GUID ||
                entry.PartitionStyle == PARTITION_STYLE.PARTITION_STYLE_MBR && entry.Mbr.PartitionType == 7)
            {
                if (dataOffset.HasValue)
                    throw new InvalidDataException($"Scratch disk '{path}' has multiple data partitions.");

                dataOffset = entry.StartingOffset;
            }
        }

        if (!dataOffset.HasValue)
            throw new InvalidDataException($"Scratch disk '{path}' has no data partition.");

        var volume = WaitForVolume(physical, number.DeviceNumber, dataOffset.Value, initialize ? null : layoutBuffer);
        if (initialize)
            FormatNtfs(volume);

        return volume;
    }

    private static void InitializeScratchLayout(SafeFileHandle physical)
    {
        var initialize = new CREATE_DISK { PartitionStyle = PARTITION_STYLE.PARTITION_STYLE_GPT };
        Control(physical, PInvoke.IOCTL_DISK_CREATE_DISK, MemoryMarshal.AsBytes(new Span<CREATE_DISK>(ref initialize)), []);

        var buffer = ReadLayout(physical);
        ref var layout = ref MemoryMarshal.AsRef<DRIVE_LAYOUT_INFORMATION_EX>(buffer.AsSpan());
        if (layout.PartitionStyle != (uint)PARTITION_STYLE.PARTITION_STYLE_GPT || layout.Gpt.DiskId == Guid.Empty)
            throw new IOException("The initialized VHDX did not return a GPT disk identifier.");

        const long alignment = 1L << 20;
        const long reservedSize = 128L << 20;

        var first = checked((layout.Gpt.StartingUsableOffset + alignment - 1) / alignment * alignment);
        var dataStart = checked(first + reservedSize);
        var end = checked(layout.Gpt.StartingUsableOffset + layout.Gpt.UsableLength);
        if (end <= dataStart)
            throw new ArgumentOutOfRangeException(null, "The scratch disk must fit a reserved partition and an NTFS data partition");

        layout.PartitionCount = 2;

        var entries = layout.PartitionEntry.AsSpan(2);
        entries[0] = Partition(1, first, reservedSize, PInvoke.PARTITION_MSFT_RESERVED_GUID);
        entries[1] = Partition(2, dataStart, end - dataStart, PInvoke.PARTITION_BASIC_DATA_GUID);
        entries[1].Gpt.Attributes = GPT_ATTRIBUTES.GPT_BASIC_DATA_ATTRIBUTE_NO_DRIVE_LETTER;
        Control(physical, PInvoke.IOCTL_DISK_SET_DRIVE_LAYOUT_EX, buffer.AsSpan(0, DRIVE_LAYOUT_INFORMATION_EX.SizeOf(2)), []);
    }

    private static PARTITION_INFORMATION_EX Partition(uint number, long start, long size, Guid type)
    {
        var entry = new PARTITION_INFORMATION_EX
        {
            PartitionStyle = PARTITION_STYLE.PARTITION_STYLE_GPT,
            PartitionNumber = number,
            StartingOffset = start,
            PartitionLength = size,
            RewritePartition = true,
        };
        entry.Gpt.PartitionType = type;
        entry.Gpt.PartitionId = Guid.NewGuid();
        return entry;
    }

    private static unsafe byte[] ReadLayout(SafeFileHandle physical)
    {
        var buffer = new byte[DRIVE_LAYOUT_INFORMATION_EX.SizeOf(4)];
        while (true)
        {
            if (PInvoke.DeviceIoControl(physical, PInvoke.IOCTL_DISK_GET_DRIVE_LAYOUT_EX, [], buffer, out var bytes, null))
            {
                var header = sizeof(DRIVE_LAYOUT_INFORMATION_EX) - sizeof(PARTITION_INFORMATION_EX);
                var count = MemoryMarshal.AsRef<DRIVE_LAYOUT_INFORMATION_EX>(buffer.AsSpan()).PartitionCount;
                if (bytes < header || count > (bytes - header) / sizeof(PARTITION_INFORMATION_EX))
                    throw new InvalidDataException("The disk returned an incomplete partition table.");

                return buffer;
            }

            var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
            if (error != WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER && error != WIN32_ERROR.ERROR_MORE_DATA)
                Check(error, "IOCTL_DISK_GET_DRIVE_LAYOUT_EX");

            buffer = new byte[checked(buffer.Length * 2)];
        }
    }

    private static unsafe void FormatNtfs(string volume)
    {
        const uint fixedMedia = 12;
        const uint volumeInUse = 8;
        const uint deviceNotReady = 24;

        var target = volume.TrimEnd('\\');
        for (var attempt = 1; ; attempt++)
        {
            _formatResult = default;
            FormatEx(target, fixedMedia, "NTFS", string.Empty, 1, 0, &FormatCallback);
            if (_formatResult.Success)
                return;

            var lastMessage = _formatResult.LastMessage;
            if (attempt == 3 || lastMessage is not (volumeInUse or deviceNotReady))
                throw new IOException($"The NTFS quick format failed for '{volume}' (FMIFS message {lastMessage}).");

            Thread.Sleep(100);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe byte FormatCallback(uint message, uint packetLength, void* data)
    {
        const uint finished = 11;
        if (message == finished)
            _formatResult.Success = data != null && packetLength >= 1 && *(byte*)data != 0;
        else
            _formatResult.LastMessage = message;

        return 1;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("fmifs.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial void FormatEx(string volume, uint mediaType, string fileSystem, string label, byte quickFormat, uint clusterSize, delegate* unmanaged[Stdcall]<uint, uint, void*, byte> callback);

    private static unsafe void Control(SafeFileHandle device, uint control, ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (!PInvoke.DeviceIoControl(device, control, input, output, out _, null))
            Check((WIN32_ERROR)Marshal.GetLastPInvokeError(), $"Scratch disk control 0x{control:X}");
    }

    private static string WaitForVolume(SafeFileHandle physical, uint diskNumber, long offset, byte[]? checkpointLayout)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            var volume = FindVolume(diskNumber, offset);
            if (volume != null)
                return volume;

            // If two copies attach together, the online peer's volume can arrive after
            // the duplicate is marked offline. Recheck until either volume becomes visible.
            if (checkpointLayout != null && TryResolveCloneCollision(physical, diskNumber, checkpointLayout, offset))
                checkpointLayout = null;

            Thread.Sleep(100);
        }
        while (elapsed.Elapsed < TimeSpan.FromSeconds(30));

        throw new IOException($"Mount Manager did not publish the volume for disk {diskNumber} at offset {offset}.");
    }

    private static string? FindVolume(uint diskNumber, long offset)
    {
        foreach (var path in VolumePaths())
        {
            if (TryReadExtent(path, out var extent) && extent.DiskNumber == diskNumber && extent.StartingOffset == offset)
                return path;
        }

        return null;
    }

    private static unsafe bool TryReadExtent(string path, out DISK_EXTENT extent)
    {
        extent = default;

        using var device = PInvoke.CreateFile(path.TrimEnd('\\'), (uint)GENERIC_ACCESS_RIGHTS.GENERIC_READ, DeviceShare, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, default);
        VOLUME_DISK_EXTENTS extents = default;
        if (device.IsInvalid || !PInvoke.DeviceIoControl(device, PInvoke.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, [], MemoryMarshal.AsBytes(new Span<VOLUME_DISK_EXTENTS>(ref extents)), out var bytes, null) ||
            bytes < sizeof(VOLUME_DISK_EXTENTS) || extents.NumberOfDiskExtents != 1)
        {
            return false;
        }

        extent = extents.Extents[0];
        return true;
    }

    private static IEnumerable<string> VolumePaths()
    {
        var name = new char[64]; // A volume GUID path, including the trailing backslash.
        using var search = PInvoke.FindFirstVolume(name);
        if (search.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "FindFirstVolume failed.");

        do
        {
            yield return new string(name, 0, Array.IndexOf(name, '\0'));
        }
        while (PInvoke.FindNextVolume(new HANDLE(search.DangerousGetHandle()), name));

        var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
        if (error != WIN32_ERROR.ERROR_NO_MORE_FILES)
            Check(error, "FindNextVolume");
    }

    private static bool IsDiskOffline(SafeFileHandle disk)
    {
        GET_DISK_ATTRIBUTES current = default;
        Control(disk, PInvoke.IOCTL_DISK_GET_DISK_ATTRIBUTES, [], MemoryMarshal.AsBytes(new Span<GET_DISK_ATTRIBUTES>(ref current)));
        return (current.Attributes & PInvoke.DISK_ATTRIBUTE_OFFLINE) != 0;
    }

    // Server 2019 can leave a second copy of the same image offline. Mount Manager
    // cannot publish that copy's volume until its disk and partition identities are unique.
    private static unsafe bool TryResolveCloneCollision(SafeFileHandle physical, uint number, byte[] buffer, long dataOffset)
    {
        if (!IsDiskOffline(physical))
            return false;

        ref var layout = ref MemoryMarshal.AsRef<DRIVE_LAYOUT_INFORMATION_EX>(buffer.AsSpan());
        if (!HasOnlineTwin(number, layout, dataOffset))
            return false;

        if (layout.PartitionStyle == (uint)PARTITION_STYLE.PARTITION_STYLE_GPT)
        {
            layout.Gpt.DiskId = Guid.NewGuid();
            foreach (ref var entry in layout.PartitionEntry.AsSpan(checked((int)layout.PartitionCount)))
            {
                if (entry.Gpt.PartitionType == Guid.Empty)
                    continue;

                entry.Gpt.PartitionId = Guid.NewGuid();
                entry.RewritePartition = true;
            }
        }
        else
        {
            layout.Mbr.Signature = (uint)Random.Shared.NextInt64(1, 1L << 32);
        }

        var length = DRIVE_LAYOUT_INFORMATION_EX.SizeOf(checked((int)layout.PartitionCount));
        Control(physical, PInvoke.IOCTL_DISK_SET_DRIVE_LAYOUT_EX, buffer.AsSpan(0, length), []);

        // The signature collision is specific to this attachment. If an operation below
        // fails, Mount releases the attachment; reopening now discovers unique disk IDs.
        var online = new SET_DISK_ATTRIBUTES { Version = (uint)sizeof(SET_DISK_ATTRIBUTES), AttributesMask = PInvoke.DISK_ATTRIBUTE_OFFLINE };
        Control(physical, PInvoke.IOCTL_DISK_SET_DISK_ATTRIBUTES, MemoryMarshal.AsBytes(new Span<SET_DISK_ATTRIBUTES>(ref online)), []);
        Control(physical, PInvoke.IOCTL_DISK_UPDATE_PROPERTIES, [], []);
        return true;
    }

    private static bool HasOnlineTwin(uint diskNumber, in DRIVE_LAYOUT_INFORMATION_EX layout, long dataOffset)
    {
        var gpt = layout.PartitionStyle == (uint)PARTITION_STYLE.PARTITION_STYLE_GPT;
        if (gpt ? layout.Gpt.DiskId == Guid.Empty : layout.Mbr.Signature == 0)
            return false;

        foreach (var volume in VolumePaths())
        {
            if (!TryReadExtent(volume, out var extent) || extent.DiskNumber == diskNumber || extent.StartingOffset != dataOffset)
                continue;

            // Hold a read-only handle. Only the VHDX-derived handle can be used for mutation.
            using var peer = PInvoke.CreateFile($@"\\.\PhysicalDrive{extent.DiskNumber}", (uint)GENERIC_ACCESS_RIGHTS.GENERIC_READ, DeviceShare, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, default);
            if (peer.IsInvalid)
                continue;

            byte[] peerLayout;
            try
            {
                if (IsDiskOffline(peer))
                    continue;

                peerLayout = ReadLayout(peer);
            }
            catch (Win32Exception)
            {
                // An unrelated device can disappear during enumeration.
                continue;
            }
            catch (InvalidDataException)
            {
                continue;
            }

            ref var identity = ref MemoryMarshal.AsRef<DRIVE_LAYOUT_INFORMATION_EX>(peerLayout.AsSpan());
            if (identity.PartitionStyle == layout.PartitionStyle && (gpt ? identity.Gpt.DiskId == layout.Gpt.DiskId : identity.Mbr.Signature == layout.Mbr.Signature))
                return true;
        }

        return false;
    }
}
