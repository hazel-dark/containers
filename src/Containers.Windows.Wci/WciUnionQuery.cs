using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.Wci;

/// <summary>Selects the scope of a WCIFS union query.</summary>
[Flags]
public enum WciUnionQueryFlags : uint
{
    /// <summary>Queries the union stored directly on the volume instance.</summary>
    Volume = 1,
    /// <summary>Queries a silo job's unions or the direct union of the supplied volume from inside a silo.</summary>
    Silo = 2,
    /// <summary>Enumerates the unions in the volume instance's union table.</summary>
    VolumeUnions = 4,
}

/// <summary>Reads union information from the installed WCIFS filter.</summary>
public static partial class WciUnionQuery
{
    private const int InvalidArgument = unchecked((int)0x80070057);
    private const int InvalidHandle = unchecked((int)0x80070006);
    private const int InvalidData = unchecked((int)0x8007000D);
    private const int RequestSize = 28;
    private const int ResponseHeaderSize = 8;
    private const uint GetUnionsControlCode = 0x90C23;
    private static readonly HANDLE NoHandle = new HANDLE(-1);

    /// <summary>Queries the WCIFS unions associated with a volume or silo.</summary>
    /// <param name="flags">Volume modes take precedence over <see cref="WciUnionQueryFlags.Silo"/>. Mode 4 takes precedence over mode 1.</param>
    /// <param name="job">The borrowed silo job handle. A silo query without a job uses the supplied volume path.</param>
    /// <param name="volumePath">An existing path on the target volume, passed directly to CreateFileW. The first NUL ends the path. A volume query requires this path.</param>
    /// <param name="data">The destination for the native reply, including its header. Use <see cref="ParseResponse"/> to read the returned records.</param>
    /// <param name="dataSize">The input byte capacity. Receives the native byte count after a successful transport call and zero on a failed HRESULT. Use only a complete reply within the supplied span for parsing.</param>
    /// <returns>The signed HRESULT for the query.</returns>
    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    public static unsafe int GetUnions(WciUnionQueryFlags flags, SafeHandle? job, string? volumePath, Span<byte> data, ref uint dataSize)
    {
        var capacity = dataSize;
        var file = NoHandle;
        var port = NoHandle;
        var jobRetained = false;
        var succeeded = false;

        try
        {
            if (capacity > data.Length)
                return InvalidArgument;

            if (volumePath is not null)
            {
                fixed (char* path = volumePath)
                {
                    file = WciSdk.CreateFile(new PCWSTR(path), (uint)GENERIC_ACCESS_RIGHTS.GENERIC_READ,
                        FILE_SHARE_MODE.FILE_SHARE_READ, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                        FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT,
                        default);
                }

                if (file == NoHandle)
                {
                    var status = FromWin32(Marshal.GetLastPInvokeError());
                    succeeded = status == 0;
                    return status;
                }
            }

            var mode = flags & (WciUnionQueryFlags.Volume | WciUnionQueryFlags.VolumeUnions);
            nint target;
            bool usePort;
            if (mode != 0)
            {
                if (volumePath is null)
                    return InvalidArgument;

                mode = (mode & WciUnionQueryFlags.VolumeUnions) != 0 ? WciUnionQueryFlags.VolumeUnions : WciUnionQueryFlags.Volume;
                target = (nint)file;
                usePort = true;
            }
            else
            {
                if ((flags & WciUnionQueryFlags.Silo) == 0)
                    return InvalidArgument;

                target = 0;
                if (job is not null)
                {
                    try
                    {
                        job.DangerousAddRef(ref jobRetained);
                    }
                    catch (ObjectDisposedException)
                    {
                        return InvalidHandle;
                    }

                    target = job.DangerousGetHandle();
                }

                usePort = target != 0;
                mode = WciUnionQueryFlags.Silo;
                if (!usePort)
                {
                    if (volumePath is null)
                        return InvalidArgument;

                    mode = WciUnionQueryFlags.Volume;
                    target = (nint)file;
                }
            }

            // The 28-byte union query ends with four reserved bytes.
            var message = stackalloc byte[RequestSize];
            var request = new Span<byte>(message, RequestSize);
            BinaryPrimitives.WriteUInt32LittleEndian(request, 12);
            BinaryPrimitives.WriteUInt32LittleEndian(request[4..], RequestSize);
            BinaryPrimitives.WriteUInt32LittleEndian(request[8..], ResponseHeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(request[12..], (uint)mode);
            BinaryPrimitives.WriteInt64LittleEndian(request[16..], target);
            request[24..].Clear();

            uint returned = 0;
            fixed (byte* output = data)
            {
                if (usePort)
                {
                    fixed (char* portName = @"\WcifsPort")
                    {
                        var result = WciSdk.FilterConnectCommunicationPort(new PCWSTR(portName), 0, null, 0, null, &port).Value;
                        if (result != 0)
                            return result;
                    }

                    var status = WciSdk.FilterSendMessage(port, message, RequestSize, output, capacity, &returned).Value;
                    if (status != 0)
                        return status;
                }
                else if (!WciSdk.DeviceIoControl(file, GetUnionsControlCode, message, RequestSize, output, capacity, &returned, null))
                {
                    var status = FromWin32(Marshal.GetLastPInvokeError());
                    succeeded = status == 0;
                    return status;
                }
            }

            // Return the transport byte count even if the reply reports an error.
            dataSize = returned;
            if (data.Length < ResponseHeaderSize)
                return InvalidData;

            var replyStatus = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
            if (replyStatus < 0)
            {
                var result = FromWin32((int)WciSdk.RtlNtStatusToDosError(new NTSTATUS(replyStatus)));
                if (result != 0)
                    return result;
            }

            succeeded = true;
            return 0;
        }
        finally
        {
            if (!succeeded)
                dataSize = 0;
            if (port != NoHandle)
                WciSdk.CloseHandle(port);
            if (file != NoHandle)
                WciSdk.CloseHandle(file);
            if (jobRetained)
                job!.DangerousRelease();
        }
    }

    private static int FromWin32(int error) => error <= 0 ? error : unchecked((int)0x80070000) | (error & 0xffff);
}
