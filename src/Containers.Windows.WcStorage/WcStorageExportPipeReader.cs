using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Containers.Windows.WcStorage;

/// <summary>Stream view of the current export entry's borrowed, synchronous read pipe.</summary>
[SupportedOSPlatform(WciPlatform.SupportedVersion)]
internal sealed class WcStorageExportPipeReader(SafeFileHandle input) : Stream
{
    private const int ChunkSize = 64 * 1024;
    private byte[]? chunk;
    private int offset;
    private int available;
    private bool disposed;

    public override bool CanRead => !disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (buffer.IsEmpty)
            return 0;

        if (available == 0)
        {
            if (buffer.Length >= ChunkSize)
                return ReadChunk(buffer[..ChunkSize]);

            // A Stream caller may request fewer bytes than the native read size.
            // Preserve the remainder until the next read.
            chunk ??= new byte[ChunkSize];
            available = ReadChunk(chunk);
            offset = 0;
        }

        var count = Math.Min(available, buffer.Length);
        chunk.AsSpan(offset, count).CopyTo(buffer);
        offset += count;
        available -= count;
        return count;
    }

    private unsafe int ReadChunk(Span<byte> bytes)
    {
        // The export consumer owns input until after this stream is disposed.
        if (input.IsInvalid)
            throw new IOException("No export entry pipe is available.", unchecked((int)0x8007139f));

        uint read = 0;
        bool success;
        fixed (byte* data = bytes)
            success = WcStorageSdk.ReadFile(new HANDLE(input.DangerousGetHandle()), data, ChunkSize, &read, null);

        var error = success ? 0 : Marshal.GetLastPInvokeError();
        GC.KeepAlive(input);
        if (success)
            return checked((int)read);
        if (error == (int)WIN32_ERROR.ERROR_BROKEN_PIPE)
            return 0;

        throw WcStorageOfflineRegistry.RegistryError((uint)error, "ReadFile on the layer export pipe");
    }

    protected override void Dispose(bool disposing)
    {
        disposed = true;
        chunk = null;
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
