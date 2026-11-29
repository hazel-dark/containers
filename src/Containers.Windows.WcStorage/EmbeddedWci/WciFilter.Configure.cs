using System.Buffers.Binary;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Containers.Windows.Wci;

internal static partial class WciFilter
{
    private const int ConfigureFilterMinimumSize = 0xb0;
    private const int ConfigureFilterReplyStatusOffset = 8;
    private const uint RegisterUnionOperation = 0;
    private const uint RegisterAlternateUnionOperation = 10;

    /// <summary>Submits a generated union configuration to WCIFS under the calling thread's current security context.</summary>
    /// <param name="configuration">A configuration produced by the WCI configuration generator. Any borrowed job handle must remain open.</param>
    /// <returns>A signed HRESULT. Server 2022 returns the HRESULT for ERROR_PROC_NOT_FOUND.</returns>
    /// <remarks>WCIFS updates the owned message in place. A repeat submission uses the updated message.</remarks>
    public static int ConfigureFilter(WciGeneratedConfiguration? configuration)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            return unchecked((int)0x8007007F); // ERROR_PROC_NOT_FOUND
        if (configuration is null)
            return unchecked((int)0x80070057); // E_INVALIDARG

        var message = configuration.Message;
        lock (message)
        {
            configuration.ReplyNtStatus = null;
            if (message.Length < ConfigureFilterMinimumSize || !IsConfigureFilterOperation(message))
                return unchecked((int)0x80070057); // E_INVALIDARG

            var job = configuration.Job;
            var retained = false;

            try
            {
                job?.DangerousAddRef(ref retained);

                var result = SendFilterMessage(message, checkReplyOperation: true, out var status);
                configuration.ReplyNtStatus = status;
                return result;
            }
            catch (ObjectDisposedException)
            {
                return unchecked((int)0x80070006); // ERROR_INVALID_HANDLE
            }
            finally
            {
                if (retained)
                    job!.DangerousRelease();
            }
        }
    }

    private static int SendFilterMessage(byte[] message, bool checkReplyOperation) => SendFilterMessage(message, checkReplyOperation, out _);

    private static unsafe int SendFilterMessage(byte[] message, bool checkReplyOperation, out int? replyStatus)
    {
        replyStatus = null;

        var port = InvalidHandle;
        try
        {
            fixed (char* portName = @"\WcifsPort")
            {
                var result = WcStorageSdk.FilterConnectCommunicationPort(new PCWSTR(portName), 0, null, 0, null, &port).Value;
                if (result != 0)
                    return result;
            }

            uint returned = 0;
            fixed (byte* buffer = message)
            {
                var size = (uint)message.Length;
                var result = WcStorageSdk.FilterSendMessage(port, buffer, size, buffer, size, &returned).Value;
                if (result != 0)
                    return result;
            }

            // Use the reply operation to locate its status field.
            if (checkReplyOperation && !IsConfigureFilterOperation(message))
                return 0;

            var status = BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(ConfigureFilterReplyStatusOffset));
            replyStatus = status;
            return status < 0 ? FromWin32((int)WcStorageSdk.RtlNtStatusToDosError(new NTSTATUS(status))) : 0;
        }
        finally
        {
            if (port != InvalidHandle)
                WcStorageSdk.CloseHandle(port);
        }
    }

    private static bool IsConfigureFilterOperation(ReadOnlySpan<byte> message) => BinaryPrimitives.ReadUInt32LittleEndian(message) is RegisterUnionOperation or RegisterAlternateUnionOperation;
}
