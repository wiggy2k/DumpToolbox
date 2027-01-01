using System.Buffers.Binary;

namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    private static IEnumerable<XaSubmodeProfile> DirectoryMarkerCandidates(XaSubmodeProfile profile,
        uint crc, uint[] deltas, uint target, CancellationToken ct)
    {
        var directories = profile.MarkerDirectories!;
        var groups = directories.Where(d => d.OccupiedCount > 0 && d.Count == d.OccupiedCount + 1)
            .GroupBy(d => d.Count).OrderBy(g => g.Key);
        var sites = directories.Where(d => d.Count == 2 && d.OccupiedCount == 2)
            .SelectMany(d => new[] { d.Start, d.Start + 1 }).Distinct().Take(1024).ToArray();
        byte[] map = profile.Submodes;
        // Include one more directory size at each step. The CRC delta for 08 <-> 89
        // includes the corresponding change in both subheader copies, EDC and ECC.
        foreach (var group in groups.Take(64))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var directory in group)
            {
                int end = directory.Start + directory.Count - 1;
                if (map[end] != 8) continue;
                map[end] = 0x89;
                crc ^= deltas[end];
            }
            if (crc == target) yield return profile with { Submodes = (byte[])map.Clone() };
            foreach (int site in sites)
            {
                if ((crc ^ deltas[site]) != target || map[site] is not (8 or 0x89)) continue;
                var variant = (byte[])map.Clone();
                variant[site] ^= 0x81;
                yield return profile with { Submodes = variant };
            }
        }
    }

    // These volumes may omit CD-XA001. In Auto mode the source frames can
    // therefore be Mode 1 even though the target uses XA throughout.
    internal static async Task<bool> TryMatchCeQuadratAsync(string path, long sectors, CdSectorMode mode,
        HashTarget target, IProgress<string>? activity, CancellationToken ct)
    {
        if (sectors < 320 || target.Size != sectors * RawSectorSize ||
            target.NormalizedMd5 is null && target.NormalizedSha1 is null) return false;
        int offset = mode == CdSectorMode.Mode1 ? 16 : 24;
        string candidate = path + ".xa-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var input = OpenRead(path, FileOptions.Asynchronous | FileOptions.SequentialScan, RawSectorSize * BatchSectors))
            {
                byte[] descriptor = new byte[RawSectorSize];
                input.Position = 16 * RawSectorSize;
                await ReadExactlyAsync(input, descriptor, ct);
                if (descriptor[offset] != 1 || !descriptor.AsSpan(offset + 1, 5).SequenceEqual(Cd001) ||
                    !descriptor.AsSpan(offset + 446, 128).StartsWith("CeQuadrat"u8)) return false;
                long volume = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(offset + 80));
                if (volume < 18 || sectors - volume is not (302 or 452)) return false;

                input.Position = 0;
                await using var output = OpenNewOutput(candidate, RawSectorSize * BatchSectors);
                byte[] buffer = new byte[RawSectorSize * BatchSectors];
                for (long start = 0; start < sectors; start += BatchSectors)
                {
                    ct.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(BatchSectors, sectors - start);
                    await ReadExactlyAsync(input, buffer.AsMemory(0, count * RawSectorSize), ct);
                    for (int i = 0; i < count; i++)
                    {
                        long lba = start + i;
                        int user = i * RawSectorSize + offset;
                        if (lba >= volume && buffer.AsSpan(user, CookedSectorSize).IndexOfAnyExcept((byte)0) >= 0)
                            return false;
                        uint header = lba < volume + 300 ? 0x03030200u : sectors - volume == 452 ? 0x00200000u : 0u;
                        BuildXaHeaderSector(lba, buffer.AsSpan(user, CookedSectorSize), header, true)
                            .CopyTo(buffer, i * RawSectorSize);
                    }
                    await output.WriteAsync(buffer.AsMemory(0, count * RawSectorSize), ct);
                }
            }
            if (!MatchesXaTarget(await ReadXaTargetHashesAsync(candidate, ct), target)) return false;
            ct.ThrowIfCancellationRequested();
            File.Move(candidate, path, true);
            activity?.Report("CeQuadrat XA headers and post-volume sectors match all supplied target hashes.");
            return true;
        }
        finally { DeleteQuietly(candidate); }
    }
}
