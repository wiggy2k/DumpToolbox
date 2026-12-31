using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    private static async Task<SkeletoolCatalogueImageContent> ScanHighSierraContentsAsync(
        SkeletonImageReader reader, byte[] descriptor, CancellationToken ct)
    {
        var files = new List<SkeletoolCatalogueImageFile>();
        var visited = new HashSet<uint>();
        await ReadDirectory(descriptor, 180, "", 0).ConfigureAwait(false);
        return new SkeletoolCatalogueImageContent(
            Encoding.ASCII.GetString(descriptor, 48, 32).TrimEnd(' ', '\0'), reader.Kind, files, "HighSierra");

        async Task ReadDirectory(byte[] recordData, int recordOffset, string parent, int depth)
        {
            ct.ThrowIfCancellationRequested();
            if (depth > 256) throw new InvalidDataException("High Sierra directory nesting exceeds the supported limit.");
            uint lba = ReadBoth(recordData, recordOffset + 2);
            uint length = ReadBoth(recordData, recordOffset + 10);
            if (!visited.Add(lba)) return;
            if (length > 64 * 1024 * 1024) throw new InvalidDataException("High Sierra directory is too large.");
            byte[] data = await reader.ReadForm1BytesAsync(lba, length, ct).ConfigureAwait(false);
            for (int offset = 0; offset < data.Length;)
            {
                ct.ThrowIfCancellationRequested();
                int size = data[offset];
                if (size == 0) { offset = (offset / 2048 + 1) * 2048; continue; }
                if (size < 34 || offset + size > data.Length || offset % 2048 + size > 2048 || data[offset + 32] > size - 33)
                    throw new InvalidDataException("Invalid High Sierra directory record.");
                int current = offset;
                offset += size;
                int nameLength = data[current + 32];
                if (nameLength == 1 && data[current + 33] <= 1) continue;
                string name = StripIsoVersion(Encoding.Latin1.GetString(data, current + 33, nameLength));
                string path = parent + "/" + name;
                // High Sierra has a six-byte date; flags occupy byte 24, not ISO9660 byte 25.
                if ((data[current + 24] & 2) != 0)
                    await ReadDirectory(data, current, path, depth + 1).ConfigureAwait(false);
                else
                {
                    uint fileLba = ReadBoth(data, current + 2);
                    uint fileLength = ReadBoth(data, current + 10);
                    var extents = new[] { new SkeletonSourceImageExtent(fileLba, fileLength) };
                    string sha1 = await reader.CalculateForm1ExtentsSha1Async(extents, ct).ConfigureAwait(false);
                    files.Add(new SkeletoolCatalogueImageFile(path, fileLength, sha1, fileLba, extents));
                }
            }
        }

        static uint ReadBoth(byte[] data, int offset)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
            if (value != BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset + 4, 4)))
                throw new InvalidDataException("High Sierra duplicated extent/length fields disagree.");
            return value;
        }
    }
}
