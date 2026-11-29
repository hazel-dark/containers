using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.Silos;

public static unsafe partial class WcifsWorkspace
{
    private const string SetupInstance = "wcifs Instance";
    private const int InvalidSetupData = unchecked((int)0x8007000D);

    private static int SetupFilter2019(JobSafeHandle job, string view, string lowerPath, Guid lowerId)
    {
        var retained = false;
        try
        {
            var result = ReadSetupIdentity2019(view, 1, out var root);
            if (result < 0)
                return result;

            result = ReadSetupIdentity2019(lowerPath, 2, out var lower);
            if (result < 0)
                return result;

            job.DangerousAddRef(ref retained);

            var message = BuildSetupMessage2019(job.DangerousGetHandle(), root, lower, lowerId);
            return SendSetupMessage2019(message);
        }
        catch (ObjectDisposedException)
        {
            return unchecked((int)0x80070006); // ERROR_INVALID_HANDLE
        }
        catch (OutOfMemoryException)
        {
            return unchecked((int)0x8007000E);
        }
        finally
        {
            if (retained)
                job.DangerousRelease();
        }
    }

    // The volume attach and token query use the same open file. After a failure
    // on a later path, the earlier volume instance remains attached.
    private static int ReadSetupIdentity2019(string path, uint selector, out byte[] token)
    {
        token = [];
        HANDLE file;
        fixed (char* name = path)
        {
            file = PInvoke.CreateFile(new PCWSTR(name), (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES,
                FILE_SHARE_MODE.FILE_SHARE_READ, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT);
        }

        if ((nint)file == -1)
            return FailedSetupWin32Error(Marshal.GetLastPInvokeError());

        try
        {
            var result = AcquireSetupVolume2019(file);
            if (result < 0)
                return result;

            Span<byte> first = stackalloc byte[4];
            first.Clear();
            if (QuerySetupIdentity2019(file, selector, first, out var returned, out var error))
                return CopySetupIdentity2019(first, returned, out token);
            if (error != (int)WIN32_ERROR.ERROR_MORE_DATA)
                return FailedSetupWin32Error(error);
            if (returned < sizeof(ushort) || returned > first.Length)
                return InvalidSetupData;

            var buffer = new byte[sizeof(ushort) + BinaryPrimitives.ReadUInt16LittleEndian(first)];
            if (!QuerySetupIdentity2019(file, selector, buffer, out returned, out error))
                return FailedSetupWin32Error(error);

            return CopySetupIdentity2019(buffer, returned, out token);
        }
        finally
        {
            PInvoke.CloseHandle(file);
        }
    }

    private static bool QuerySetupIdentity2019(HANDLE file, uint selector, Span<byte> output, out uint returned, out int error)
    {
        const uint setupIdentityControl = 0x90394;
        uint bytes = 0;
        fixed (byte* buffer = output)
        {
            bool success = PInvoke.DeviceIoControl(file, setupIdentityControl, &selector, sizeof(uint), buffer, (uint)output.Length, &bytes, null);
            error = success ? 0 : Marshal.GetLastPInvokeError();
            returned = bytes;
            return success;
        }
    }

    private static int CopySetupIdentity2019(ReadOnlySpan<byte> record, uint returned, out byte[] token)
    {
        token = [];
        if (returned < sizeof(ushort) || returned > record.Length)
            return InvalidSetupData;

        var length = BinaryPrimitives.ReadUInt16LittleEndian(record);
        if (length > returned - sizeof(ushort))
            return InvalidSetupData;

        // Only bytes following the outer count belong in the union registration.
        token = record.Slice(sizeof(ushort), length).ToArray();
        return 0;
    }

    internal static byte[] BuildSetupMessage2019(nint job, byte[] root, byte[] lower, Guid lowerId)
    {
        const int portHeaderSize = 8;
        const int rootReference = 0xa4;
        const int layerDescriptor = 0xac;
        const int layerReference = layerDescriptor + 20;
        const int tokenStart = layerDescriptor + 28;

        var message = new byte[tokenStart + root.Length + lower.Length];
        Span<byte> request = message;

        // Operation 0 (register union), mode 0 on the wire (SparseHard).
        BinaryPrimitives.WriteInt32LittleEndian(request[4..], message.Length);
        BinaryPrimitives.WriteInt32LittleEndian(request[8..], 0xa8);
        BinaryPrimitives.WriteInt32LittleEndian(request[0x0c..], message.Length - portHeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(request[0x10..], 2); // Root plus one lower.

        var name = MemoryMarshal.AsBytes(SetupInstance.AsSpan());
        name.CopyTo(request[0x14..0x78]);
        BinaryPrimitives.WriteUInt16LittleEndian(request[0x78..], (ushort)name.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(request[0x7c..], PInvoke.IO_REPARSE_TAG_WCI);
        BinaryPrimitives.WriteInt64LittleEndian(request[0x88..], job);
        BinaryPrimitives.WriteInt32LittleEndian(request[0xa0..], 1);

        BinaryPrimitives.WriteInt32LittleEndian(request[rootReference..], tokenStart - portHeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(request[(rootReference + 4)..], (ushort)root.Length);
        lowerId.TryWriteBytes(request.Slice(layerDescriptor, 16));
        BinaryPrimitives.WriteInt32LittleEndian(request[layerReference..], tokenStart + root.Length - portHeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(request[(layerReference + 4)..], (ushort)lower.Length);

        // InheritSecurity, with the Sparse bit cleared on the terminal layer.
        BinaryPrimitives.WriteUInt16LittleEndian(request[(layerReference + 6)..], 4);
        root.CopyTo(request[tokenStart..]);
        lower.CopyTo(request[(tokenStart + root.Length)..]);
        return message;
    }

    private static int SendSetupMessage2019(byte[] message)
    {
        var port = new HANDLE(-1);
        try
        {
            fixed (char* name = @"\WcifsPort")
            {
                var result = PInvoke.FilterConnectCommunicationPort(new PCWSTR(name), 0, null, 0, null, &port).Value;
                if (result != 0)
                    return result;
            }

            fixed (byte* buffer = message)
            {
                var size = (uint)message.Length;
                uint returned;

                var result = PInvoke.FilterSendMessage(port, buffer, size, buffer, size, &returned).Value;
                if (result != 0)
                    return result;
            }

            var status = BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(8));
            return status < 0 ? SiloException.FromWin32((int)PInvoke.RtlNtStatusToDosError(new NTSTATUS(status))) : 0;
        }
        finally
        {
            if ((nint)port != -1)
                PInvoke.CloseHandle(port);
        }
    }

    private static int FailedSetupWin32Error(int error) => error == 0 ? unchecked((int)0x80004005) : SiloException.FromWin32(error);
}
