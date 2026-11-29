using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Containers.Windows.Wci;

/// <summary>A WCIFS union root and the layer paths returned for it.</summary>
public sealed class WciUnion
{
    internal WciUnion(string rootPath, string[] layerPaths)
    {
        RootPath = rootPath;
        LayerPaths = Array.AsReadOnly(layerPaths);
    }

    public string RootPath { get; }
    public IReadOnlyList<string> LayerPaths { get; }
}

public static partial class WciUnionQuery
{
    private const int UnionTableStart = 12;
    private const int UnionEntrySize = 16;
    private const int LayerEntrySize = 8;

    /// <summary>Reads the union and layer paths from a successful <see cref="GetUnions"/> reply.</summary>
    /// <param name="response">The first <c>dataSize</c> bytes returned by the query.</param>
    /// <exception cref="InvalidDataException">The reply has inconsistent lengths, offsets, or status.</exception>
    public static IReadOnlyList<WciUnion> ParseResponse(ReadOnlySpan<byte> response)
    {
        if (response.IsEmpty)
            return Array.Empty<WciUnion>();
        if (response.Length < UnionTableStart || BinaryPrimitives.ReadUInt32LittleEndian(response) != response.Length || BinaryPrimitives.ReadInt32LittleEndian(response[4..]) < 0)
            throw new InvalidDataException("Invalid WCIFS union response header.");

        var count = BinaryPrimitives.ReadUInt32LittleEndian(response[8..]);
        if (count > (response.Length - UnionTableStart) / UnionEntrySize)
            throw new InvalidDataException("The WCIFS union table exceeds the response length.");

        if (count == 0)
        {
            if (response.Length != UnionTableStart)
                throw new InvalidDataException("Unexpected data after the empty WCIFS union table.");

            return Array.Empty<WciUnion>();
        }

        var layerTableOffset = UnionTableStart + (int)count * UnionEntrySize;
        var stringTableOffset = BinaryPrimitives.ReadUInt32LittleEndian(response[(UnionTableStart + 4)..]);
        if (stringTableOffset < layerTableOffset || stringTableOffset > response.Length)
            throw new InvalidDataException("Invalid WCIFS union string table offset.");

        var pathOffset = (int)stringTableOffset;
        var unions = new WciUnion[(int)count];
        for (var i = 0; i < unions.Length; i++)
        {
            var unionOffset = UnionTableStart + i * UnionEntrySize;
            var entry = response.Slice(unionOffset, UnionEntrySize);
            var layerCount = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]) != layerTableOffset || layerCount > ((int)stringTableOffset - layerTableOffset) / LayerEntrySize)
                throw new InvalidDataException("Invalid WCIFS union layer table bounds.");

            var rootPath = ReadPath(response, entry, ref pathOffset);
            var layers = new string[(int)layerCount];
            for (var j = 0; j < layers.Length; j++)
            {
                layers[j] = ReadPath(response, response.Slice(layerTableOffset, LayerEntrySize), ref pathOffset);
                layerTableOffset += LayerEntrySize;
            }

            unions[i] = new WciUnion(rootPath, layers);
        }

        if (layerTableOffset != stringTableOffset || pathOffset != response.Length)
            throw new InvalidDataException("The WCIFS union response has unreferenced data.");

        return Array.AsReadOnly(unions);
    }

    private static string ReadPath(ReadOnlySpan<byte> response, ReadOnlySpan<byte> entry, ref int pathOffset)
    {
        var length = BinaryPrimitives.ReadUInt32LittleEndian(entry);
        if ((length & 1) != 0 || length > ushort.MaxValue || length > response.Length - pathOffset || BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]) != pathOffset)
            throw new InvalidDataException("Invalid WCIFS union path bounds.");

        // WCIFS copies counted UTF-16 code units from x64 Windows, including any unpaired surrogate.
        var path = new string(MemoryMarshal.Cast<byte, char>(response.Slice(pathOffset, (int)length)));
        pathOffset += (int)length;
        return path;
    }
}
