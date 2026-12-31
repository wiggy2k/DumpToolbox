using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace DumpToolbox.Core;

/// <summary>
/// Tests a bounded run-out resumption/partial-sample template jointly with
/// supplementary-root XA and logged terminal Mode-byte variations.
/// </summary>
public sealed class DicRunoutIslandRecoveryService
{
    // Verify CRC candidates in memory to avoid copying the full image for each check.
    private const long MaximumBufferedImageBytes = 128L * 1024 * 1024;

    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        string imagePath, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() => SearchCoreAsync(inspection, imagePath, progress, cancellationToken), cancellationToken);

    private async Task<HashCalculationResult?> SearchCoreAsync(SkeletonInspectionResult inspection,
        string imagePath, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            inspection.SectorCount < 19 || inspection.SectorCount > MaximumBufferedImageBytes / 2352 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expectedCrc) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1))
            return null;
        long length = inspection.SectorCount * 2352;
        if (new FileInfo(imagePath).Length != length) return null;
        long lastLba = inspection.BaseLba + inspection.SectorCount - 1, penultimateLba = lastLba - 1;
        bool Captured(long lba) => inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
            inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactZeroSectorLbas?.Contains(lba) == true;
        if (Captured(lastLba) || Captured(penultimateLba) ||
            !inspection.DicBlockIndicatorLbas.Contains(penultimateLba) || !inspection.DicBlockIndicatorLbas.Contains(lastLba) ||
            inspection.Entries.Any(entry => !entry.IsSpecial && entry.DataLength > 0 &&
                (entry.Extents is { Count: > 0 }
                    ? entry.Extents.Any(extent => extent.ExtentLba <= lastLba && extent.ExtentLba + (extent.DataLength + 2047) / 2048 > penultimateLba)
                    : entry.ExtentLba <= lastLba && entry.ExtentLba + (entry.DataLength + 2047) / 2048 > penultimateLba)))
            return null;

        var target = new HashTarget(length, expectedCrc, inspection.ExpectedImageMd5, Sha1: inspection.ExpectedImageSha1);
        byte[] image = await File.ReadAllBytesAsync(imagePath, cancellationToken);
        int tailOffset = image.Length - 2352, penultimateOffset = image.Length - 4704;
        byte[] last = image.AsSpan(tailOffset, 2352).ToArray(), first = image.AsSpan(penultimateOffset, 2352).ToArray();
        if (first[15] != 2 || last[15] != 2 || first.AsSpan(16, 2056).ContainsAnyExcept((byte)0) ||
            last.AsSpan(16, 2056).ContainsAnyExcept((byte)0)) return null;

        // Only an unproven supplementary root's two XA object numbers vary.
        // Primary metadata, supplied payloads and captured sectors are protected.
        int rootOffset = FindRoot(inspection, image);
        if (rootOffset < 0) return null;
        byte[] rootBefore = image.AsSpan(rootOffset, 2352).ToArray();
        byte[] RootVariant(int mask)
        {
            var frame = (byte[])rootBefore.Clone();
            frame[66] ^= (byte)mask;
            frame[114] ^= (byte)mask;
            SkeletonResurrectionService.RebuildForm1ProtectionFields(frame,
                inspection.DicMode2Form1QFaultLbas?.Contains(inspection.BaseLba + rootOffset / 2352) == true);
            return frame;
        }

        uint beforeCrc = Crc32.Compute(image), lastBeforeCrc = Crc32.Compute(last);
        var shiftPenultimate = Crc32.CreateShiftOperator(2352);
        var shiftRoot = Crc32.CreateShiftOperator(image.Length - rootOffset - 2352);
        var vectors = new uint[22];
        for (int bit = 0; bit < 3; bit++)
        {
            var frame = (byte[])first.Clone(); frame[15] ^= (byte)(32 << bit);
            vectors[bit] = shiftPenultimate.Apply(Crc32.Compute(frame) ^ Crc32.Compute(first));
            frame = (byte[])last.Clone(); frame[15] ^= (byte)(32 << bit);
            vectors[3 + bit] = Crc32.Compute(frame) ^ lastBeforeCrc;
        }
        for (int bit = 0; bit < 8; bit++)
            vectors[6 + bit] = shiftRoot.Apply(Crc32.Compute(RootVariant(1 << bit)) ^ Crc32.Compute(rootBefore));

        var initialFrames = new Dictionary<int, byte[]>();
        for (int start = 24; start <= 2208; start += 4)
            initialFrames[start] = DicScrambledRunoutRecoveryService.BuildTerminal(last, start, 1, false);
        long shapes = 0, crcSurvivors = 0;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        progress?.Report("RAW RUN-OUT ISLAND: Searching one sample-resumption burst, a partial high-byte sample, root XA number and logged Mode bits. CRC only filters candidates; every supplied strong hash is required. No captured tail bytes are inputs.");

        for (int island = 88; island <= 2272; island += 4)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var zero = CdRunoutIslandModel.WithIsland(initialFrames[24], island, 0);
            for (int bit = 0; bit < 8; bit++)
            {
                var changed = CdRunoutIslandModel.WithIsland(initialFrames[24], island, 1 << bit);
                vectors[14 + bit] = Crc32.Compute(changed) ^ Crc32.Compute(zero);
            }
            var solver = new CrcBasis(vectors);
            if (solver.Rank != 22) return null; // Do not expand an underdetermined parameter space.
            for (int start = 24; start + 64 <= island; start += 4)
            {
                cancellationToken.ThrowIfCancellationRequested();
                shapes++;
                var terminal = CdRunoutIslandModel.WithIsland(initialFrames[start], island, 0);
                terminal[15] = 2;
                uint baseCrc = beforeCrc ^ lastBeforeCrc ^ Crc32.Compute(terminal);
                if (!solver.Solve(baseCrc ^ expectedCrc, out uint solution)) continue;
                int penultimateBits = (int)(solution & 7), lastBits = (int)((solution >> 3) & 7);
                int rootMask = (int)((solution >> 6) & 255), peak = (int)((solution >> 14) & 255);
                if (penultimateBits == 0 || lastBits == 0) continue;
                crcSurvivors++;
                terminal = CdRunoutIslandModel.WithIsland(initialFrames[start], island, peak);
                terminal[15] = (byte)(2 | lastBits << 5);
                var penultimate = (byte[])first.Clone(); penultimate[15] = (byte)(2 | penultimateBits << 5);
                byte[] root = RootVariant(rootMask);
                terminal.CopyTo(image, tailOffset); penultimate.CopyTo(image, penultimateOffset); root.CopyTo(image, rootOffset);
                bool exact = (target.NormalizedMd5 is null || Convert.ToHexString(MD5.HashData(image)).Equals(target.NormalizedMd5, StringComparison.OrdinalIgnoreCase)) &&
                    (target.NormalizedSha1 is null || Convert.ToHexString(SHA1.HashData(image)).Equals(target.NormalizedSha1, StringComparison.OrdinalIgnoreCase)) &&
                    Crc32.Compute(image) == expectedCrc;
                last.CopyTo(image, tailOffset); first.CopyTo(image, penultimateOffset); rootBefore.CopyTo(image, rootOffset);
                if (!exact) continue;

                string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".runout-island-candidate";
                try
                {
                    File.Copy(imagePath, candidate, true);
                    using (var output = File.OpenWrite(candidate))
                    {
                        output.Position = tailOffset; output.Write(terminal);
                        output.Position = penultimateOffset; output.Write(penultimate);
                        output.Position = rootOffset; output.Write(root);
                    }
                    var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                    bool Match(string key, string? expected) => string.IsNullOrWhiteSpace(expected) || hashes.Hashes[key].Equals(expected, StringComparison.OrdinalIgnoreCase);
                    if (hashes.FileLength != target.Size || !Match("CRC32", target.Crc32Hex) ||
                        !Match("MD5", target.NormalizedMd5) || !Match("SHA-1", target.NormalizedSha1))
                        throw new IOException("Run-out candidate failed final file-hash verification.");
                    File.Move(candidate, imagePath, true);
                    progress?.Report($"RAW RUN-OUT ISLAND MATCHED: start {start}, resumption {island}, partial high byte {peak:X2}, root XA {root[66]:X2}, Mode {penultimate[15]:X2}/{terminal[15]:X2}; {shapes:N0} shapes, {crcSurvivors} CRC survivors, {watch.Elapsed}. Every supplied hash matches; no tail capture was used.");
                    return hashes;
                }
                finally { if (File.Exists(candidate)) File.Delete(candidate); }
            }
        }
        progress?.Report($"RAW RUN-OUT ISLAND: No match among {shapes:N0} shapes and {crcSurvivors} CRC survivors. Unverified data was not applied.");
        return null;
    }

    private static int FindRoot(SkeletonInspectionResult inspection, byte[] image)
    {
        for (int sector = 16; sector < Math.Min(64, inspection.SectorCount); sector++)
        {
            int descriptor = sector * 2352 + 24;
            if (image[descriptor] != 2 || !image.AsSpan(descriptor + 1, 5).SequenceEqual("CD001"u8)) continue;
            long lba = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(descriptor + 158));
            if (lba < inspection.BaseLba || lba >= inspection.BaseLba + inspection.SectorCount ||
                inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true || inspection.DicExactMainInfoLbas?.Contains(lba) == true) return -1;
            int offset = checked((int)(lba - inspection.BaseLba) * 2352);
            var frame = image.AsSpan(offset, 2352);
            if (frame[15] != 2 || frame[24] != 48 || frame[72] != 48 || (frame[49] & frame[97] & 2) == 0 ||
                frame[64] != 'X' || frame[65] != 'A' || frame[112] != 'X' || frame[113] != 'A' ||
                frame[57] != 0 || frame[105] != 1 || frame[66] != frame[114]) return -1;
            return offset;
        }
        return -1;
    }

    private sealed class CrcBasis
    {
        private readonly uint[] _basis = new uint[32], _masks = new uint[32];
        public int Rank { get; private set; }
        public CrcBasis(uint[] vectors)
        {
            for (int column = 0; column < vectors.Length; column++)
            {
                uint value = vectors[column], mask = 1u << column;
                for (int bit = 31; bit >= 0; bit--)
                {
                    if ((value & (1u << bit)) == 0) continue;
                    if (_basis[bit] != 0) { value ^= _basis[bit]; mask ^= _masks[bit]; }
                    else { _basis[bit] = value; _masks[bit] = mask; Rank++; break; }
                }
            }
        }
        public bool Solve(uint value, out uint result)
        {
            result = 0;
            for (int bit = 31; bit >= 0; bit--)
            {
                if ((value & (1u << bit)) == 0) continue;
                if (_basis[bit] == 0) return false;
                value ^= _basis[bit]; result ^= _masks[bit];
            }
            return value == 0;
        }
    }
}
