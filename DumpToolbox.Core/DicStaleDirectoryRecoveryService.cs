using System.Buffers.Binary;
using System.Globalization;
using System.Text;
namespace DumpToolbox.Core;

/// <summary>Hash trials for compact directory snapshots retained by GEAR mastering.</summary>
public sealed class DicStaleDirectoryRecoveryService
{
    private sealed record Entry(int Offset, int Size, long Extent, long Length, byte Flags, string Name);
    private sealed record DirectoryNode(string Path, long Lba, byte[] Data, List<Entry> Entries);

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string path,
        HashCalculationResult? baseline = null, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[]? Read(long lba)
        {
            long offset = (lba - inspection.BaseLba) * inspection.SectorSize;
            if (offset < 0 || offset + inspection.SectorSize > stream.Length) return null;
            var frame = new byte[inspection.SectorSize]; stream.Position = offset; stream.ReadExactly(frame);
            int user = User(frame); return user < 0 ? null : frame.AsSpan(user, 2048).ToArray();
        }
        byte[]? pvd = null, svd = null;
        for (int n = 16; n < 64; n++)
        {
            var data = Read(inspection.BaseLba + n);
            if (data is null || !data.AsSpan(1, 5).SequenceEqual("CD001"u8)) continue;
            if (data[0] == 1) pvd = data;
            if (data[0] == 2 && data[88] == 37) svd = data;
            if (data[0] == 255) break;
        }
        if (pvd is null || svd is null || !(Encoding.ASCII.GetString(pvd, 8, 32).Contains("GEAR", StringComparison.OrdinalIgnoreCase) ||
            Encoding.ASCII.GetString(pvd, 574, 128).Contains("GEAR", StringComparison.OrdinalIgnoreCase))) return null;
        Dictionary<string, DirectoryNode>? Tree(long root, bool unicode)
        {
            var nodes = new Dictionary<string, DirectoryNode>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<(string Path, long Lba)>(); queue.Enqueue(("/", root)); var visited = new HashSet<long>();
            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested(); var next = queue.Dequeue();
                if (!visited.Add(next.Lba) || visited.Count > 4096) return null;
                var data = Read(next.Lba); if (data is null) return null; var records = Records(data, unicode);
                if (records.Count < 2 || data[32] != 1 || data[33] != 0 || data[records[1].Offset + 32] != 1 ||
                    data[records[1].Offset + 33] != 1 || (records[0].Flags & 2) == 0 || (records[1].Flags & 2) == 0 ||
                    records[0].Extent != next.Lba || records[0].Length != 2048) return null;
                nodes[next.Path] = new(next.Path, next.Lba, data, records);
                foreach (var record in records.Skip(2).Where(r => (r.Flags & 2) != 0 && r.Length > 0))
                {
                    if (record.Length != 2048) return null;
                    queue.Enqueue(((next.Path == "/" ? "/" : next.Path + "/") + record.Name, record.Extent));
                }
            }
            return nodes;
        }
        var primary = Tree(BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(158)), false);
        var joliet = Tree(BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(158)), true);
        if (primary is null || joliet is null || primary.Count != joliet.Count || primary.Count < 2) return null;
        var ordered = primary.Values.Where(d => d.Path != "/").OrderBy(d => d.Lba).ToArray();
        if (!joliet.TryGetValue(ordered[0].Path, out var firstJoliet)) return null;
        long start = primary["/"].Lba + 1, gap = firstJoliet.Lba - start;
        if (gap is < 2 or > 16 || gap % 2 != 0 || gap / 2 > ordered.Length) return null;
        var selected = ordered.Take((int)(gap / 2)).ToArray();
        var pMap = new Dictionary<long, long>(); var jMap = new Dictionary<long, long>();
        for (int n = 0; n < selected.Length; n++)
        {
            if (selected[n].Lba != firstJoliet.Lba + n * 2 + 1 || !joliet.TryGetValue(selected[n].Path, out var j) || j.Lba != selected[n].Lba - 1) return null;
            pMap[selected[n].Lba] = start + n * 2 + 1; jMap[j.Lba] = start + n * 2;
        }
        var evidence = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
        bool Free(long lba)
        {
            var data = Read(lba);
            return data is not null && data.All(b => b == 0) && inspection.DicExactMainInfoLbas?.Contains(lba) != true &&
                inspection.DicExactRawSectorOverrides?.ContainsKey(lba) != true && inspection.DicExactZeroSectorLbas?.Contains(lba) != true &&
                inspection.DicFill55ExceptHeaderLbas?.Contains(lba) != true && !inspection.Entries.Any(e => e.DataLength > 0 &&
                    (e.Extents is { Count: > 0 } ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
                        : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048));
        }
        if (Enumerable.Range(0, (int)gap).Any(n => !Free(start + n))) return null;
        var dates = selected.Select(d => d.Data.AsSpan(d.Entries[0].Offset + 18, 7).ToArray())
            .Append(primary["/"].Data.AsSpan(18, 7).ToArray()).GroupBy(Convert.ToHexString).Select(g => g.First()).ToArray();
        ImageBytePatch? Patch(long lba, byte[] data)
        {
            if (evidence.TryGetValue(lba, out var known) && Enumerable.Range(0, 2048).Any(k => known.Known[k] && known.Data[k] != data[k])) return null;
            long offset = (lba - inspection.BaseLba) * inspection.SectorSize;
            var original = new byte[inspection.SectorSize]; stream.Position = offset; stream.ReadExactly(original);
            int user = User(original); if (user < 0) return null; var replacement = (byte[])original.Clone(); data.CopyTo(replacement, user);
            if (original.Length == 2352)
            {
                SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement, inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
                SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, lba, replacement);
            }
            return new(offset, original, replacement);
        }
        byte[]? Snapshot(DirectoryNode node, Dictionary<long, long> map, byte[] date, int delta)
        {
            var data = (byte[])node.Data.Clone();
            foreach (var record in node.Entries)
            {
                if (map.TryGetValue(record.Extent, out long old)) SetExtent(data, record.Offset, old);
                if (record.Offset == node.Entries[0].Offset || record.Offset == node.Entries[1].Offset && map.ContainsKey(record.Extent))
                    date.CopyTo(data, record.Offset + 18);
                if ((record.Flags & 2) == 0 && record.Length > 0)
                {
                    long extent = record.Extent + delta;
                    if (extent < 0 || extent + (record.Length + 2047) / 2048 > inspection.BaseLba + inspection.SectorCount) return null;
                    SetExtent(data, record.Offset, extent);
                }
            }
            return data;
        }
        var lowerJoliet = joliet.ToDictionary(pair => pair.Key, pair =>
        {
            var node = pair.Value; var data = (byte[])node.Data.Clone(); int offset = node.Entries[0].Size + node.Entries[1].Size;
            foreach (var record in node.Entries.Skip(2).OrderBy(record => record.Name, Mastering.JolietNameComparers.LowercaseFoldedUcs2Identifier))
            {
                node.Data.AsSpan(record.Offset, record.Size).CopyTo(data.AsSpan(offset)); offset += record.Size;
            }
            return new DirectoryNode(node.Path, node.Lba, data, Records(data, true));
        }, StringComparer.OrdinalIgnoreCase);
        List<ImageBytePatch>? Build(byte[] date, int pDelta, int jDelta, bool lowercase = false)
        {
            var patches = new List<ImageBytePatch>();
            foreach (var node in selected)
                foreach (var (body, map, delta) in new[] { (node, pMap, pDelta), ((lowercase ? lowerJoliet : joliet)[node.Path], jMap, jDelta) })
                {
                    var data = Snapshot(body, map, date, delta); if (data is null) return null;
                    var patch = Patch(map[body.Lba], data); if (patch is null) return null; patches.Add(patch);
                }
            if (lowercase)
                foreach (var node in lowerJoliet.Values.Where(node => !node.Data.AsSpan().SequenceEqual(joliet[node.Path].Data)))
                {
                    var patch = Patch(node.Lba, node.Data); if (patch is null) return null; patches.Add(patch);
                }
            return patches;
        }
        baseline ??= await new HashCalculationService().CalculateAsync(path, new(), cancellationToken: cancellationToken);
        var crc = new ImageCrc32Patches(stream.Length, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
        var seed = Build(dates[0], 0, 0); if (seed is null) return null;
        uint seedCrc = crc.Calculate(seed); var timeVectors = new uint[24];
        for (int bit = 0; bit < 24; bit++)
        {
            var clock = (byte[])dates[0].Clone(); clock[3 + bit / 8] ^= (byte)(1 << (bit % 8));
            var changed = Build(clock, 0, 0); if (changed is null) return null;
            timeVectors[bit] = crc.Calculate(changed) ^ seedCrc;
        }
        string candidate = path + "." + Guid.NewGuid().ToString("N") + ".stale-directory-candidate";
        try
        {
            foreach (bool lowercase in new[] { false, true })
                foreach (var date in dates)
                    for (int pDelta = -8; pDelta <= 0; pDelta++)
                        for (int jDelta = -8; jDelta <= 0; jDelta++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var patches = Build(date, pDelta, jDelta, lowercase); if (patches is null) continue;
                            uint current = crc.Calculate(patches);
                            if (current != expected)
                            {
                                if (!DicRawErrorRecoveryService.Solve(timeVectors, current ^ expected, out uint mask)) continue;
                                var clock = (byte[])date.Clone();
                                for (int n = 0; n < 3; n++) clock[3 + n] ^= (byte)(mask >> (n * 8));
                                if (clock[3] > 23 || clock[4] > 59 || clock[5] > 59) continue;
                                patches = Build(clock, pDelta, jDelta, lowercase);
                                if (patches is null || crc.Calculate(patches) != expected) continue;
                            }
                            await new DicLogImportService().MaterializeJolietPreviewAsync(path, candidate,
                                new(new(true, 0, 0, 0, "GEAR compact directory snapshot", []), patches), cancellationToken: cancellationToken);
                            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                            bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
                            if (!Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) continue;
                            stream.Dispose();
                            File.Move(candidate, path, true);
                            progress?.Report($"STALE DIRECTORIES: Verified {gap} orphaned snapshot sectors, with primary/Joliet pointer shifts {pDelta}/{jDelta}. Every original hash matches.");
                            return hashes;
                        }
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
    private static int User(byte[] frame) => frame.Length == 2048 ? 0 : frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
    private static void SetExtent(byte[] data, int offset, long lba)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 2), checked((uint)lba));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset + 6), checked((uint)lba));
    }
    private static List<Entry> Records(byte[] data, bool unicode)
    {
        var result = new List<Entry>();
        for (int p = 0; p + 34 <= data.Length && data[p] >= 34; p += data[p])
        {
            int size = data[p], length = data[p + 32]; if (p + size > data.Length || length > size - 33) break;
            if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p + 2)) != BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p + 6)) ||
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p + 10)) != BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p + 14))) break;
            string name = length == 1 && data[p + 33] <= 1 ? data[p + 33].ToString() :
                unicode ? Encoding.BigEndianUnicode.GetString(data, p + 33, length) : Encoding.ASCII.GetString(data, p + 33, length).Split(';')[0];
            result.Add(new(p, size, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p + 2)),
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p + 10)), data[p + 25], name));
        }
        return result;
    }
}



