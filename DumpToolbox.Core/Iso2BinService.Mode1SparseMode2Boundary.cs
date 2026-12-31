using System.Buffers.Binary;

namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    // A finite target-driven raw-frame hypothesis, not a mastering/protection
    // classification. A cooked zero cannot distinguish these canonical modes.
    // Explicit captured metadata bypasses Mode1 raw-profile searching entirely.
    internal static async Task<bool> TryMatchMode1SparseMode2BoundaryAsync(string path, long sectors,
        HashTarget target, ImageCrc32Patches screen, IProgress<string>? activity, CancellationToken ct)
    {
        if (sectors is < 20 or > 449850 || target.Size != sectors * RawSectorSize ||
            target.NormalizedMd5 is null && target.NormalizedSha1 is null) return false;
        long marker = sectors - 4;
        byte[] before = [];
        await using (var input = OpenRead(path, FileOptions.Asynchronous | FileOptions.SequentialScan, 1024 * 1024))
        {
            if (input.Length != target.Size) return false;
            byte[] frame = new byte[RawSectorSize], canonical = new byte[RawSectorSize];
            long volumeSectors = 0;
            for (long lba = 0; lba < sectors; lba++)
            {
                ct.ThrowIfCancellationRequested();
                await ReadExactlyAsync(input, frame, ct);
                if (frame[15] != 1) return false;
                SkeletonResurrectionService.BuildMode1Sector(lba, frame.AsSpan(16, CookedSectorSize), canonical);
                if (!frame.AsSpan().SequenceEqual(canonical)) return false;
                if (lba == 16)
                {
                    if (frame[16] != 1 || !frame.AsSpan(17, 5).SequenceEqual(Cd001) || frame[22] != 1) return false;
                    volumeSectors = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(96, 4));
                    if (volumeSectors < 17 || volumeSectors > sectors ||
                        volumeSectors != BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(100, 4))) return false;
                }
                if (lba == marker)
                {
                    if (lba < volumeSectors || frame.AsSpan(16, CookedSectorSize).IndexOfAnyExcept((byte)0) >= 0) return false;
                    before = (byte[])frame.Clone();
                }
            }
        }
        if (before.Length != RawSectorSize) return false;
        foreach (byte submode in new byte[] { 0x00, 0x09, 0x08 })
        {
            ct.ThrowIfCancellationRequested();
            byte[] after = new byte[RawSectorSize];
            SkeletonResurrectionService.BuildMode2Form1Sector(marker, new byte[CookedSectorSize], 0, 0, submode, 0, after);
            var patches = new[] { new ImageBytePatch(marker * RawSectorSize, before, after) };
            if (screen.Calculate(patches) == target.Crc32 &&
                await AcceptMode1RawPatchesAsync(path, target, patches,
                    $"fourth-last post-volume zero frame: canonical Mode 2 Form 1, submode {submode:X2}", activity, ct)) return true;
        }
        return false;
    }
}
