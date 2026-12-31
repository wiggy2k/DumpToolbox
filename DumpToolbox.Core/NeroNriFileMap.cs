using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

internal sealed record NeroNriFileReference(string Name, uint ExtentLba, long Length);

/// <summary>Reads file references from the NeroISO 0.02.03 required project payload.
/// The stored address is a record trailer, not a prefix of the following filename.</summary>
internal static class NeroNriFileMap
{
    internal static IReadOnlyList<NeroNriFileReference> Read(ReadOnlySpan<byte> bytes, uint? projectExtent = null)
    {
        if (bytes.Length >= 32 && bytes.Length <= 128 * 1024 * 1024 && bytes[0] == 14 &&
            bytes.Slice(1, 14).SequenceEqual("NeroISO0.02.05"u8)) return ReadDualNameRecords(bytes, projectExtent);
        if (bytes.Length < 32 || bytes.Length > 128 * 1024 * 1024 || bytes[0] != 14 ||
            !bytes.Slice(1, 14).SequenceEqual("NeroISO0.02.03"u8)) return [];
        var result = new List<NeroNriFileReference>();
        ReadOnlySpan<byte> sizeTag = [70, 83, 73, 90, 10, 0, 1, 0, 0, 0, 8, 0];
        ReadOnlySpan<byte> endTag = [69, 78, 68, 33, 2, 0, 0, 0, 0, 0];
        for (int p = 16; p + 32 < bytes.Length; p++)
        {
            if (bytes[p] != 0) continue;
            int length = bytes[p + 1], name = p + 2, info = name + length;
            if (length == 0 || info + 12 >= bytes.Length) continue;
            bool validName = true;
            foreach (byte c in bytes.Slice(name, length)) if (c is < 32 or > 126 or (byte)'/' or (byte)'\\') { validName = false; break; }
            if (!validName) continue;
            uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(bytes[info..]);
            if ((attributes & 16) != 0 || (attributes & ~0xFFFFu) != 0) continue;
            uint fileLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(info + 4)..]);
            var body = bytes.Slice(info + 12, Math.Min(8192, bytes.Length - info - 12));
            int end = body.IndexOf(endTag), size = body.IndexOf(sizeTag);
            if (end < 0 || size < 0 || size + 20 > end || end + 18 > body.Length ||
                BinaryPrimitives.ReadUInt64LittleEndian(body[(size + 12)..]) != fileLength) continue;
            uint owner = BinaryPrimitives.ReadUInt32LittleEndian(body[(end + 10)..]);
            if (owner is 0 or uint.MaxValue || projectExtent is uint expectedOwner && owner != expectedOwner) continue;
            projectExtent ??= owner;
            uint extent = BinaryPrimitives.ReadUInt32LittleEndian(body[(end + 14)..]);
            result.Add(new(Encoding.ASCII.GetString(bytes.Slice(name, length)), extent, fileLength));
            p = info + 12 + end + 17;
        }
        return result.Distinct().ToArray();
    }

    private static IReadOnlyList<NeroNriFileReference> ReadDualNameRecords(ReadOnlySpan<byte> bytes, uint? projectExtent)
    {
        var result = new List<NeroNriFileReference>();
        ReadOnlySpan<byte> sizeTag = [70,83,73,90,10,0,1,0,0,0,8,0];
        ReadOnlySpan<byte> endTag = [69,78,68,33,2,0,0,0,0,0];
        for (int p = 16; p + 32 < bytes.Length; p++)
        {
            int shortLength = bytes[p], longLengthOffset = p + 1 + shortLength;
            if (shortLength == 0 || longLengthOffset >= bytes.Length || !ValidLeaf(bytes.Slice(p + 1, shortLength))) continue;
            int longLength = bytes[longLengthOffset], name = longLengthOffset + 1, info = name + longLength;
            if (longLength == 0 || info + 12 >= bytes.Length || !ValidLeaf(bytes.Slice(name, longLength))) continue;
            uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(bytes[info..]);
            if ((attributes & 16) != 0 || (attributes & ~0xFFFFu) != 0) continue;
            uint fileLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(info + 4)..]);
            var body = bytes.Slice(info + 12, Math.Min(8192, bytes.Length - info - 12));
            int end = body.IndexOf(endTag), size = body.IndexOf(sizeTag);
            if (end < 0 || size < 0 || size + 20 > end || end + 18 > body.Length ||
                BinaryPrimitives.ReadUInt64LittleEndian(body[(size + 12)..]) != fileLength) continue;
            // The first trailer address identifies the owning NRI, rather than a
            // fixed format tag. Validate it against the logged required project.
            uint owner = BinaryPrimitives.ReadUInt32LittleEndian(body[(end + 10)..]);
            if (owner is 0 or uint.MaxValue || projectExtent is uint expectedOwner && owner != expectedOwner) continue;
            projectExtent ??= owner;
            uint extent = BinaryPrimitives.ReadUInt32LittleEndian(body[(end + 14)..]);
            if (extent == uint.MaxValue) continue;
            result.Add(new(Encoding.ASCII.GetString(bytes.Slice(name, longLength)), extent, fileLength));
            p = info + 12 + end + 17;
        }
        return result.Distinct().ToArray();
        static bool ValidLeaf(ReadOnlySpan<byte> name)
        {
            foreach (byte c in name) if (c is < 32 or > 126 or (byte)'/' or (byte)'\\') return false;
            return true;
        }
    }
}
