using System.Buffers.Binary;

namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    // A mismatching data-track source may have undecodable terminal frames.
    // Test only one/two canonical blank Mode 1 frames beyond a consistent ISO
    // allocation boundary. Other raw frames remain byte-for-byte unchanged.
    private static async Task<Iso2BinTargetVerification?> TryRawTerminalBlankMode1Async(
        string path, HashTarget target, Iso2BinTargetVerification baseline,
        IProgress<string>? activity, CancellationToken ct)
    {
        if (baseline.Bytes != target.Size || target.Size % RawSectorSize != 0 ||
            target.NormalizedMd5 is null && target.NormalizedSha1 is null) return null;
        long sectors = target.Size / RawSectorSize;
        if (sectors < 23 || sectors - 1 > MaxCdLba) return null;
        long volume;
        var candidates = new List<ImageBytePatch[]>();
        var screen = new ImageCrc32Patches(target.Size, Convert.ToUInt32(baseline.Crc32, 16));
        try
        {
            using var input = File.OpenRead(path);
            byte[] Payload(long lba)
            {
                ct.ThrowIfCancellationRequested();
                if (lba < 0 || lba >= sectors) throw new InvalidDataException("Metadata outside source");
                var raw = new byte[RawSectorSize]; input.Position = lba * RawSectorSize; input.ReadExactly(raw);
                if (raw[15] != 1 || !raw.AsSpan(0, 12).SequenceEqual(SyncPattern))
                    throw new InvalidDataException("Unsupported metadata framing");
                return raw.AsSpan(16, CookedSectorSize).ToArray();
            }
            uint Le(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
            uint Be(byte[] b, int at) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));
            var primary = Payload(16);
            if (primary[0] != 1 || primary[6] != 1 || !primary.AsSpan(1, 5).SequenceEqual(Cd001) ||
                BinaryPrimitives.ReadUInt16LittleEndian(primary.AsSpan(128)) != CookedSectorSize ||
                BinaryPrimitives.ReadUInt16BigEndian(primary.AsSpan(130)) != CookedSectorSize) return null;
            volume = Le(primary, 80);
            if (volume != Be(primary, 84) || volume < 22 || volume >= sectors) return null;
            // Screen the two fixed recipes before walking a potentially large
            // directory tree. Only a CRC survivor needs allocation validation.
            var terminal = new List<ImageBytePatch>();
            for (int n = 1; n <= Math.Min(2, sectors - volume); n++)
            {
                long lba = sectors - n; var before = new byte[RawSectorSize];
                input.Position = lba * RawSectorSize; input.ReadExactly(before);
                var after = new byte[RawSectorSize];
                SkeletonResurrectionService.BuildMode1Sector(lba, new byte[CookedSectorSize], after);
                terminal.Insert(0, new(lba * RawSectorSize, before, after));
                if (screen.Calculate(terminal) == target.Crc32) candidates.Add(terminal.ToArray());
            }
            if (candidates.Count == 0) return null;
            void Extent(long lba, long bytes)
            {
                if (bytes < 0 || lba < 0 || bytes > 0 &&
                    (lba >= volume || (bytes + 2047) / 2048 > volume - lba))
                    throw new InvalidDataException("Allocation crosses declared volume");
            }
            var visited = new HashSet<(long Lba, long Bytes)>();
            void Directory(long lba, long bytes, int depth)
            {
                Extent(lba, bytes);
                if (bytes <= 0 || bytes > 16 * 1024 * 1024 || depth > 64 || visited.Count > 65536)
                    throw new InvalidDataException("Unsupported directory geometry");
                if (!visited.Add((lba, bytes))) return;
                for (long page = 0; page < (bytes + 2047) / 2048; page++)
                {
                    var data = Payload(lba + page);
                    for (int at = 0; at < CookedSectorSize;)
                    {
                        int length = data[at]; if (length == 0) break;
                        if (length < 34 || at + length > CookedSectorSize || data[at + 32] > length - 33 ||
                            data[at + 26] != 0 || data[at + 27] != 0)
                            throw new InvalidDataException("Unsupported directory record");
                        long location = Le(data, at + 2), size = Le(data, at + 10);
                        if (location != Be(data, at + 6) || size != Be(data, at + 14))
                            throw new InvalidDataException("Conflicting extent byte orders");
                        bool link = data[at + 32] == 1 && data[at + 33] < 2;
                        if (!link)
                        {
                            Extent(location, size);
                            if ((data[at + 25] & 2) != 0) Directory(location, size, depth + 1);
                        }
                        at += length;
                    }
                }
            }
            bool terminated = false;
            for (long lba = 16; lba < Math.Min(volume, 64); lba++)
            {
                var descriptor = Payload(lba);
                if (!descriptor.AsSpan(1, 5).SequenceEqual(Cd001) || descriptor[6] != 1) return null;
                if (descriptor[0] == 255) { terminated = true; break; }
                if (descriptor[0] is not (1 or 2)) continue;
                if (Le(descriptor, 80) != volume || Be(descriptor, 84) != volume) return null;
                uint tableSize = Le(descriptor, 132);
                if (tableSize != Be(descriptor, 136)) return null;
                foreach (long table in new long[] { Le(descriptor, 140), Le(descriptor, 144), Be(descriptor, 148), Be(descriptor, 152) })
                    if (table != 0) Extent(table, tableSize);
                if (Le(descriptor, 158) != Be(descriptor, 162) || Le(descriptor, 166) != Be(descriptor, 170)) return null;
                Directory(Le(descriptor, 158), Le(descriptor, 166), 0);
            }
            if (!terminated) return null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or OverflowException) { return null; }

        string candidate = path + ".terminal-blank-" + Guid.NewGuid().ToString("N");
        try
        {
            foreach (var patches in candidates)
            {
                    ct.ThrowIfCancellationRequested();
                    activity?.Report($"Raw terminal recovery: testing {patches.Length} canonical blank Mode 1 sector(s) beyond the declared volume; other raw frames are preserved and every supplied hash is required.");
                    File.Copy(path, candidate, true);
                    await using (var output = new FileStream(candidate, FileMode.Open, FileAccess.Write, FileShare.None, 65536, true))
                        foreach (var p in patches) { output.Position = p.Offset; await output.WriteAsync(p.Replacement, ct); }
                    var result = await VerifyRawTargetAsync(candidate, 0, target, ct);
                    if (!result.Matched) continue;
                    ct.ThrowIfCancellationRequested(); File.Move(candidate, path, true);
                    activity?.Report("Raw terminal recovery matched size and every supplied target hash.");
                    return result;
            }
            return null;
        }
        finally { DeleteQuietly(candidate); }
    }
}
