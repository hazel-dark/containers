using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Containers.Windows.WcStorage;

/// <summary>Reads and writes the deletion manifest of an exported WC Storage layer.</summary>
public static partial class WcStorageLayerTombstones
{
    internal const string ManifestFileName = "tombstones.txt";
    private const string ManifestHeader = "Version 1.0";
    private const int Failure = unchecked((int)0x80004005);
    private const int InvalidArgument = unchecked((int)0x80070057);
    private const int NotEnoughMemory = unchecked((int)0x8007000e);
    private const int ArithmeticOverflow = unchecked((int)0x80070216);
    private const int NoUnicodeTranslation = unchecked((int)0x80070459);
    private const int Unexpected = unchecked((int)0x8000ffff);
    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private enum ManifestEncoding
    {
        Utf8,
        Utf8WithBom,
        Utf16LittleEndian,
        Utf16BigEndian
    }

    /// <summary>Reads <c>tombstones.txt</c> from an exported WC Storage layer's transport directory.</summary>
    /// <exception cref="IOException">The file could not be read or its format was invalid.</exception>
    public static IReadOnlyList<string> Read(string transportDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(transportDirectory);

        var manifestPath = Path.Combine(transportDirectory, ManifestFileName);
        byte[] contents;

        try
        {
            using (var manifest = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                contents = ReadManifestBytes(manifest);
        }
        catch
        {
            // Dispose the read handle before the caller's exception filters can reopen the file.
            throw;
        }

        return Parse(contents);
    }

    internal static byte[] ReadManifestBytes(FileStream manifest)
    {
        var length = manifest.Length;

        if (unchecked((uint)length) == uint.MaxValue)
            throw new IOException("The layer manifest size is indistinguishable from the WC Storage file-size error sentinel.", Failure);
        if (length > uint.MaxValue)
            throw new IOException("The layer manifest exceeds the WC Storage file size limit.", InvalidArgument);

        try
        {
            if (length > Array.MaxLength)
            {
                Span<byte> prefix = stackalloc byte[3];
                manifest.ReadExactly(prefix);

                var encoding = DetectEncoding(prefix);
                if ((encoding is ManifestEncoding.Utf16LittleEndian or ManifestEncoding.Utf16BigEndian) && (length & 1) != 0)
                    throw new IOException("The UTF-16 layer manifest has an odd byte count.", InvalidArgument);
                if (length == uint.MaxValue - 1 && encoding == ManifestEncoding.Utf8)
                    throw new IOException("The layer manifest size overflows after adding the WC Storage terminator.", ArithmeticOverflow);

                throw new IOException("The layer manifest exceeds the managed array size limit.", NotEnoughMemory);
            }

            var contents = new byte[(int)length];
            manifest.ReadExactly(contents);
            return contents;
        }
        catch (EndOfStreamException)
        {
            throw new IOException("The layer manifest was truncated during the read.", Unexpected);
        }
    }

    /// <summary>Returns the manifest entries in order, preserving their UTF-16 code units.</summary>
    /// <remarks>Entries are raw path text and are suitable for inspection. The caller must validate any path before using it in a filesystem operation.</remarks>
    /// <exception cref="IOException">The manifest's encoding or version header was invalid.</exception>
    public static IReadOnlyList<string> Parse(ReadOnlySpan<byte> contents)
    {
        string text;

        var encoding = DetectEncoding(contents);
        if (encoding is ManifestEncoding.Utf16LittleEndian or ManifestEncoding.Utf16BigEndian)
        {
            text = DecodeUtf16(contents[2..], bigEndian: encoding == ManifestEncoding.Utf16BigEndian);
        }
        else
        {
            if (encoding == ManifestEncoding.Utf8WithBom)
                contents = contents[3..];

            var zero = contents.IndexOf((byte)0);
            if (zero >= 0)
                contents = contents[..zero];
            if (contents.IsEmpty)
                throw new IOException("The layer manifest has no text.", Unexpected);

            try
            {
                text = StrictUtf8.GetString(contents);
            }
            catch (DecoderFallbackException)
            {
                throw new IOException("The layer manifest contains invalid UTF-8.", NoUnicodeTranslation);
            }
        }

        ReadOnlySpan<char> remaining = text;

        var terminator = remaining.IndexOf('\0');
        if (terminator >= 0)
            remaining = remaining[..terminator];

        // Only LF-terminated lines are processed, including the header.
        var lineEnd = remaining.IndexOf('\n');
        if (lineEnd < 0)
            return [];
        if (!remaining[..lineEnd].SequenceEqual(ManifestHeader))
            throw new IOException("The layer manifest has an invalid version header.", Failure);

        var entries = new List<string>();
        remaining = remaining[(lineEnd + 1)..];
        while ((lineEnd = remaining.IndexOf('\n')) >= 0)
        {
            entries.Add(remaining[..lineEnd].ToString());
            remaining = remaining[(lineEnd + 1)..];
        }

        return entries;
    }

    private static ManifestEncoding DetectEncoding(ReadOnlySpan<byte> contents)
    {
        if (contents.StartsWith<byte>([0xff, 0xfe]))
            return ManifestEncoding.Utf16LittleEndian;
        if (contents.StartsWith<byte>([0xfe, 0xff]))
            return ManifestEncoding.Utf16BigEndian;
        if (contents.StartsWith<byte>([0xef, 0xbb, 0xbf]))
            return ManifestEncoding.Utf8WithBom;

        return ManifestEncoding.Utf8;
    }

    private static string DecodeUtf16(ReadOnlySpan<byte> contents, bool bigEndian)
    {
        if (contents.IsEmpty)
            throw new IOException("The layer manifest has no text.", Unexpected);
        if ((contents.Length & 1) != 0)
            throw new IOException("The UTF-16 layer manifest has an odd byte count.", InvalidArgument);

        // Preserve individual UTF-16 code units.
        if (bigEndian != BitConverter.IsLittleEndian)
            return MemoryMarshal.Cast<byte, char>(contents).ToString();

        return string.Create(contents.Length / 2, contents, static (characters, bytes) => BinaryPrimitives.ReverseEndianness(MemoryMarshal.Cast<byte, ushort>(bytes), MemoryMarshal.Cast<char, ushort>(characters)));
    }
}
