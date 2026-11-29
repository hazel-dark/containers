using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Containers.Windows.WcStorage;

public static partial class WcStorageLayerTombstones
{
    /// <summary>Serializes the ordered entries of a Windows layer's tombstones.txt transport manifest.</summary>
    public static byte[] Serialize(IReadOnlyList<string> tombstones) => EncodeManifest(FormatManifest(tombstones));

    /// <summary>Creates or replaces tombstones.txt in an existing caller-owned transport directory.</summary>
    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    public static unsafe void Write(string transportDirectory, IReadOnlyList<string> tombstones)
    {
        ArgumentException.ThrowIfNullOrEmpty(transportDirectory);
        if (transportDirectory.Contains('\0'))
            throw new ArgumentException("The transport directory contains a NUL character.", nameof(transportDirectory));

        var manifestPath = Path.Combine(transportDirectory, ManifestFileName);
        var text = FormatManifest(tombstones);
        fixed (char* path = manifestPath)
        {
            const uint genericWrite = 0x40000000;

            var file = WcStorageSdk.CreateFile(new PCWSTR(path), genericWrite, FILE_SHARE_MODE.FILE_SHARE_WRITE, null, FILE_CREATION_DISPOSITION.CREATE_ALWAYS, 0, default);
            if ((nint)file is -1 or 0)
                ThrowWriteError();

            try
            {
                var bytes = EncodeManifest(text);
                var preambleLength = Encoding.UTF8.Preamble.Length;
                fixed (byte* buffer = bytes)
                {
                    WriteManifestBytes(file, buffer, (uint)preambleLength);
                    WriteManifestBytes(file, buffer + preambleLength, (uint)(bytes.Length - preambleLength));
                }
            }
            catch
            {
                // Complete cleanup before a caller's exception filter can observe the failed write.
                WcStorageSdk.CloseHandle(file);
                WcStorageSdk.DeleteFile(new PCWSTR(path));
                throw;
            }

            WcStorageSdk.CloseHandle(file);
        }
    }

    [SupportedOSPlatform(WciPlatform.SupportedVersion)]
    private static unsafe void WriteManifestBytes(HANDLE file, byte* data, uint length)
    {
        uint written;
        if (!WcStorageSdk.WriteFile(file, data, length, &written, null))
            ThrowWriteError();
    }

    private static string FormatManifest(IReadOnlyList<string> tombstones)
    {
        ArgumentNullException.ThrowIfNull(tombstones);

        var text = new StringBuilder(ManifestHeader).Append('\n');
        foreach (var entry in tombstones)
        {
            ArgumentNullException.ThrowIfNull(entry);
            text.Append(entry).Append('\n');
        }

        return text.ToString();
    }

    private static byte[] EncodeManifest(string text)
    {
        // The first NUL terminates the input and is excluded from the UTF-8 output.
        var terminator = text.IndexOf('\0');
        var content = terminator >= 0 ? text.AsSpan(0, terminator) : text.AsSpan();
        var preamble = Encoding.UTF8.Preamble;
        var bytes = new byte[checked(preamble.Length + Encoding.UTF8.GetByteCount(content))];
        preamble.CopyTo(bytes);
        Encoding.UTF8.GetBytes(content, bytes.AsSpan(preamble.Length));
        return bytes;
    }

    private static void ThrowWriteError()
    {
        var error = Marshal.GetLastPInvokeError();
        var hr = error switch
        {
            0 => unchecked((int)0x80004005),
            > 0 => unchecked((int)0x80070000) | (error & 0xffff),
            _ => error
        };
        Marshal.ThrowExceptionForHR(hr, -1);
    }
}
