using System.Buffers.Binary;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    internal static bool IsClassicResourceFork(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length < 46 || stream.Length > 64 * 1024 * 1024) return false;
        Span<byte> header = stackalloc byte[16]; stream.ReadExactly(header);
        uint data = BinaryPrimitives.ReadUInt32BigEndian(header), map = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        uint dataLength = BinaryPrimitives.ReadUInt32BigEndian(header[8..]), mapLength = BinaryPrimitives.ReadUInt32BigEndian(header[12..]);
        if (data < 16 || map < data + (ulong)dataLength || mapLength < 30 || map + (ulong)mapLength != (ulong)stream.Length) return false;
        Span<byte> mapHeader = stackalloc byte[30]; stream.Position = map; stream.ReadExactly(mapHeader);
        if (!header.SequenceEqual(mapHeader[..16]) && mapHeader[..16].IndexOfAnyExcept((byte)0) >= 0) return false;
        ushort types = BinaryPrimitives.ReadUInt16BigEndian(mapHeader[24..]), names = BinaryPrimitives.ReadUInt16BigEndian(mapHeader[26..]);
        if (types < 28 || types + 2 > mapLength || names < types || names > mapLength) return false;
        Span<byte> count = stackalloc byte[2]; stream.Position = map + types; stream.ReadExactly(count);
        ushort storedCount = BinaryPrimitives.ReadUInt16BigEndian(count);
        int typeCount = storedCount == ushort.MaxValue ? 0 : storedCount + 1;
        if (types + 2L + typeCount * 8L > mapLength) return false;
        var mapping = new byte[mapLength]; stream.Position = map; stream.ReadExactly(mapping);
        Span<byte> size = stackalloc byte[4];
        for (int n = 0; n < typeCount; n++)
        {
            int type = types + 2 + n * 8;
            ushort storedResources = BinaryPrimitives.ReadUInt16BigEndian(mapping.AsSpan(type + 4));
            int resources = storedResources == ushort.MaxValue ? 0 : storedResources + 1;
            int reference = types + BinaryPrimitives.ReadUInt16BigEndian(mapping.AsSpan(type + 6));
            if (reference < types + 2 + typeCount * 8 || reference + resources * 12L > names) return false;
            for (int r = 0; r < resources; r++)
            {
                int at = reference + r * 12;
                int offset = mapping[at + 5] << 16 | mapping[at + 6] << 8 | mapping[at + 7];
                if (offset + 4L > dataLength) return false;
                stream.Position = data + (long)offset; stream.ReadExactly(size);
                if (offset + 4L + BinaryPrimitives.ReadUInt32BigEndian(size) > dataLength) return false;
            }
        }
        return true;
    }
}
