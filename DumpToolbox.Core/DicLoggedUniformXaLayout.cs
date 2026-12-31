using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>Recognises a complete native primary XA suffix/zero-padding layout, without a Joliet donor.</summary>
internal static class DicLoggedUniformXaLayout
{
    internal static bool Matches(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> known, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator) return false;
        bool Complete(long lba, out byte[] data)
        {
            if (known.TryGetValue(lba, out var capture) && capture.Data.Length == 2048 &&
                capture.Known.Length == 2048 && capture.Known.All(b => b))
            { data = capture.Data; return true; }
            data = []; return false;
        }
        var descriptors = known.Where(p => p.Value.Data.Length == 2048 && p.Value.Data.AsSpan(1, 5).SequenceEqual("CD001"u8)).ToArray();
        var primary = descriptors.FirstOrDefault(p => p.Value.Data[0] == 1);
        var supplementary = descriptors.FirstOrDefault(p => p.Value.Data[0] == 2 && p.Value.Data.AsSpan(88, 2).SequenceEqual("%/"u8));
        if (!Complete(primary.Key, out var pvd) || !Complete(supplementary.Key, out var svd) ||
            pvd[0] != 1 || svd[0] != 2 ||
            Encoding.ASCII.GetString(pvd, 8, 32).Trim(' ', '\0') != "CD-RTOS CD-BRIDGE" ||
            pvd.AsSpan(574, 128).IndexOfAnyExcept((byte)' ', (byte)0) >= 0 ||
            !pvd.AsSpan(1024, 8).SequenceEqual("CD-XA001"u8) || !svd.AsSpan(1024, 8).SequenceEqual("CD-XA001"u8) ||
            pvd[156] != 48 || svd[156] != 48 || pvd[188] != 1 || svd[188] != 1 ||
            pvd[189] != 0 || svd[189] != 0 ||
            pvd.AsSpan(190, 14).IndexOfAnyExcept((byte)' ') >= 0 ||
            svd.AsSpan(190, 14).IndexOfAnyExcept((byte)0) >= 0) return false;
        foreach (byte[] descriptor in new[] { pvd, svd })
            if (BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(158)) != BinaryPrimitives.ReadUInt32BigEndian(descriptor.AsSpan(162)) ||
                BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(166)) != BinaryPrimitives.ReadUInt32BigEndian(descriptor.AsSpan(170))) return false;
        if (pvd.AsSpan(158, 4).SequenceEqual(svd.AsSpan(158, 4))) return false;
        var pending = new Queue<(uint Lba, uint Bytes)>();
        pending.Enqueue((BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(158)), BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(166))));
        var visited = new HashSet<uint>(); byte[]? directoryXa = null; int files = 0, directories = 0; long budget = 0;
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (lba, bytes) = pending.Dequeue();
            if (!visited.Add(lba)) return false;
            budget += bytes;
            if (visited.Count > 4096 || bytes < 34 || bytes > 8 * 1024 * 1024 || budget > 128 * 1024 * 1024 ||
                lba < inspection.BaseLba || (long)lba + (bytes + 2047L) / 2048 > inspection.BaseLba + inspection.SectorCount) return false;
            for (long page = 0; page < (bytes + 2047L) / 2048; page++)
            {
                if (!Complete(lba + page, out var data)) return false;
                if (page == 0 && (data[0] < 48 || data[32] != 1 || data[33] != 0 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(2)) != lba ||
                    BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(10)) != bytes)) return false;
                for (int at = 0; at < Math.Min(2048L, bytes - page * 2048);)
                {
                    int length = data[at]; if (length == 0) break;
                    if (length < 34 || at + length > 2048 || at + length > bytes - page * 2048 || data[at + 32] == 0) return false;
                    var record = data.AsSpan(at, length); int n = record[32], tail = 33 + n + (n % 2 == 0 ? 1 : 0);
                    if (tail + 14 > length || record[tail..(length - 14)].IndexOfAnyExcept((byte)0) >= 0 ||
                        record[1] != 0 || record[26] != 0 || record[27] != 0 ||
                        BinaryPrimitives.ReadUInt32LittleEndian(record[2..]) != BinaryPrimitives.ReadUInt32BigEndian(record[6..]) ||
                        BinaryPrimitives.ReadUInt32LittleEndian(record[10..]) != BinaryPrimitives.ReadUInt32BigEndian(record[14..])) return false;
                    bool directory = (record[25] & 2) != 0;
                    var xa = record[(length - 14)..];
                    if (xa[..4].IndexOfAnyExcept((byte)0) >= 0 || xa[6] != 'X' || xa[7] != 'A' ||
                        xa[4] != (directory ? 0x8D : 0x09) || xa[5] != (directory ? 0x55 : 0x11) ||
                        xa[9..].IndexOfAnyExcept((byte)0) >= 0) return false;
                    directoryXa ??= xa.ToArray();
                    if (xa[8] != directoryXa[8]) return false;
                    if (directory)
                    {
                        directories++;
                        if (!(n == 1 && record[33] is 0 or 1))
                            pending.Enqueue((BinaryPrimitives.ReadUInt32LittleEndian(record[2..]), BinaryPrimitives.ReadUInt32LittleEndian(record[10..])));
                    }
                    else
                    {
                        files++;
                    }
                    at += length;
                }
            }
        }
        return files > 0 && directories >= 4;
    }
}
