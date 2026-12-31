using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace DumpToolbox.Core;
/// <summary>Target-verified shared two-burst decoder-error template with 40 bits of partial samples.</summary>
public sealed class DicRunoutTransitionRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() => SearchCoreAsync(inspection, imagePath, progress, cancellationToken), cancellationToken);

    private async Task<HashCalculationResult?> SearchCoreAsync(SkeletonInspectionResult inspection, string imagePath, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 || inspection.SectorCount < 19 || inspection.SectorCount > 128L * 1024 * 1024 / 2352 || !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint crc) || string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1))
            return null;
        long last = inspection.BaseLba + inspection.SectorCount - 1, penultimate = last - 1;
        bool Captured(long lba) => inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true || inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactZeroSectorLbas?.Contains(lba) == true || inspection.DicMode1ReservedOverrides.ContainsKey(lba);
        if (Captured(last) || Captured(penultimate) || !inspection.DicBlockIndicatorLbas.Contains(penultimate) || (!inspection.DicBlockIndicatorLbas.Contains(last) && inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(last) != true) || inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && (e.Extents is { Count: > 0 } ? e.Extents.Any(x => x.ExtentLba <= last && x.ExtentLba + (x.DataLength + 2047) / 2048 > penultimate) : e.ExtentLba <= last && e.ExtentLba + (e.DataLength + 2047) / 2048 > penultimate)))
            return null;
        if (new FileInfo(imagePath).Length != inspection.SectorCount * 2352)
            return null;
        var target = new HashTarget(inspection.SectorCount * 2352, crc, inspection.ExpectedImageMd5, Sha1: inspection.ExpectedImageSha1);
        return await SearchAsync(inspection, imagePath, target, progress ?? new NullProgress(), cancellationToken) ? await new HashCalculationService().CalculateAsync(imagePath, new(), cancellationToken: cancellationToken) : null;
    }

    private sealed class NullProgress : IProgress<string>
    {
        public void Report(string value)
        {
        }
    }

    private static async Task<bool> SearchAsync(SkeletonInspectionResult i, string path, HashTarget target, IProgress<string> log, CancellationToken ct)
    {
        if (i.SectorSize != 2352 || i.SectorCount < 19 || target.Size > 128L * 1024 * 1024 || target.Size != i.SectorCount * 2352 || target.NormalizedMd5 is null && target.NormalizedSha1 is null)
            return false;
        long lastLba = i.BaseLba + i.SectorCount - 1;
        if (!i.DicBlockIndicatorLbas.Contains(lastLba - 1) || (!i.DicBlockIndicatorLbas.Contains(lastLba) && i.DicUnresolvedEccEdcMismatchLbas?.Contains(lastLba) != true))
            return false;
        var image = await File.ReadAllBytesAsync(path, ct);
        int end = image.Length - 2352, pen = end - 2352;
        byte[] last = image.AsSpan(end, 2352).ToArray(), first = image.AsSpan(pen, 2352).ToArray();
        int mode = last[15] & 31, user = mode == 1 ? 16 : 24;
        if (mode is not (1 or 2) || last[15] != mode || first[15] != mode || last.AsSpan(user, 2048).IndexOfAnyExcept((byte)0) >= 0 || first.AsSpan(user, 2048).IndexOfAnyExcept((byte)0) >= 0 || mode == 2 && (first.AsSpan(16, 8).IndexOfAnyExcept((byte)0) >= 0 || last.AsSpan(16, 8).IndexOfAnyExcept((byte)0) >= 0))
            return false;
        var penFrame = (byte[])first.Clone();
        penFrame[15] = (byte)(mode | 0xE0);
        if (mode == 1)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(penFrame.AsSpan(2064), CdRawSectorCodec.ComputeEdc(penFrame.AsSpan(0, 2064)));
            CdRawSectorCodec.GenerateEcc(penFrame, false);
        }
        else
            penFrame.AsSpan(16).Clear();
        uint before = Crc32.Compute(image), lastCrc = Crc32.Compute(last), penDelta = Crc32.CreateShiftOperator(2352).Apply(Crc32.Compute(first) ^ Crc32.Compute(penFrame));
        var baseFrame = CdRunoutTwoBurstModel.Generate(last, 288, 3, 0, 0, 0, 0, true);
        uint baseFrameCrc = Crc32.Compute(baseFrame);
        var high0 = new uint[256];
        var high3 = new uint[256];
        for (int b = 0; b < 256; b++)
        {
            high0[b] = Crc32.Compute(CdRunoutTwoBurstModel.Generate(last, 288, 3, b, 0, 0, 0, true)) ^ baseFrameCrc;
            high3[b] = Crc32.Compute(CdRunoutTwoBurstModel.Generate(last, 288, 3, 0, 0, 0, b, true)) ^ baseFrameCrc;
        }

        var lookup = new Dictionary<uint, List<ushort>>();
        for (int a = 0; a < 256; a++)
            for (int b = 0; b < 256; b++)
            {
                uint d = high0[a] ^ high3[b];
                if (!lookup.TryGetValue(d, out var list))
                    lookup[d] = list = [];
                list.Add((ushort)(a | (b << 8)));
            }

        int x = CdRunoutTwoBurstModel.First, y = CdRunoutTwoBurstModel.Second;
        int S(int p) => BinaryPrimitives.ReadInt16LittleEndian(CdRunoutTwoBurstModel.Mask.AsSpan(p));
        int longStart = x + 64, longEnd = y - 12, longLength = longEnd - longStart;
        var longBase = new byte[longLength];
        BinaryPrimitives.WriteInt16LittleEndian(longBase, (short)(S(x + 60) >> 1));
        uint longBaseCrc = Crc32.Compute(longBase);
        var longShift = Crc32.CreateShiftOperator(2352 - longEnd);
        var longDelta = new uint[65536];
        var buf = (byte[])longBase.Clone();
        for (int a = 0; a < 65536; a++)
        {
            int word = (short)a;
            BinaryPrimitives.WriteInt16LittleEndian(buf, (short)((S(x + 60) + word) >> 1));
            for (int p = 4; p < buf.Length; p += 4)
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(p), (short)word);
            longDelta[a] = longShift.Apply(Crc32.Compute(buf) ^ longBaseCrc);
        }

        int anchorHigh = (short)(S(y) & 0xFF00);
        var loBase = new byte[8];
        BinaryPrimitives.WriteInt16LittleEndian(loBase, (short)anchorHigh);
        BinaryPrimitives.WriteInt16LittleEndian(loBase.AsSpan(4), (short)((anchorHigh + S(y + 8)) >> 1));
        uint loBaseCrc = Crc32.Compute(loBase);
        var loShift = Crc32.CreateShiftOperator(2352 - y - 8);
        var lowDelta = new uint[256];
        var lo = new byte[8];
        for (int b = 0; b < 256; b++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(lo, (short)(anchorHigh | b));
            BinaryPrimitives.WriteInt16LittleEndian(lo.AsSpan(4), (short)(((anchorHigh | b) + S(y + 8)) >> 1));
            lowDelta[b] = loShift.Apply(Crc32.Compute(lo) ^ loBaseCrc);
        }

        var rampBase = new byte[12];
        for (int step = 1; step <= 3; step++)
            BinaryPrimitives.WriteInt16LittleEndian(rampBase.AsSpan((step - 1) * 4), (short)(anchorHigh * step >> 2));
        uint rampBaseCrc = Crc32.Compute(rampBase);
        var rampShift = Crc32.CreateShiftOperator(2352 - y).CreateByteTables();
        var ramp = new byte[12];
        long pairs = 0, hits = 0;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        log.Report("RAW RUN-OUT TWO-BURST: Target-blind 40-bit partial-sample search by disjoint CRC contributions and meet-in-the-middle. Values are not taken from reference sectors.");
        foreach (var profile in new[]
        {
            (Start: 288, Groups: 3),
            (Start: 408, Groups: 1),
            (Start: 312, Groups: 3),
            (Start: 384, Groups: 1),
            (Start: 432, Groups: 3)
        }

        )
            // Mode changes priority only; both applicable prefix variants remain hash gated.
            foreach (bool sparsePrefix in profile.Groups > 1 ? (mode == 1 ? new[] { true, false } : new[] { false, true }) : new[] { false })
            foreach (bool fade in new[]
            {
                true,
                false
            }

            )
            {
                uint wanted = target.Crc32 ^ before ^ penDelta ^ lastCrc ^ Crc32.Compute(CdRunoutTwoBurstModel.Generate(last, profile.Start, profile.Groups, 0, 0, 0, 0, fade, sparsePrefix));
                for (int a = 0; a < 65536; a++)
                {
                    if ((a & 255) == 0)
                        ct.ThrowIfCancellationRequested();
                    int word = (short)a;
                    for (int b = 0; b < 256; b++)
                    {
                        pairs++;
                        int next = anchorHigh | b;
                        for (int step = 1; step <= 3; step++)
                            BinaryPrimitives.WriteInt16LittleEndian(ramp.AsSpan((step - 1) * 4), (short)((word * (4 - step) + next * step) >> 2));
                        uint contribution = longDelta[a] ^ lowDelta[b] ^ Crc32.ShiftOperator.ApplyByteTables(rampShift, Crc32.Compute(ramp) ^ rampBaseCrc);
                        if (!lookup.TryGetValue(wanted ^ contribution, out var highPairs))
                            continue;
                        foreach (ushort highPair in highPairs)
                        {
                            hits++;
                            int h0 = highPair & 255, h3 = highPair >> 8;
                            var terminal = CdRunoutTwoBurstModel.Generate(last, profile.Start, profile.Groups, h0, a, b, h3, fade, sparsePrefix);
                            terminal.CopyTo(image, end);
                            penFrame.CopyTo(image, pen);
                            // The patch algebra already screened CRC32. Reject
                            // wrong strong hashes before another full-image CRC
                            // pass, and never compute the same MD5 twice.
                            bool md5Matches = target.NormalizedMd5 is null || Convert.ToHexString(MD5.HashData(image)).Equals(target.NormalizedMd5, StringComparison.OrdinalIgnoreCase);
                            bool sha1Matches = md5Matches && (target.NormalizedSha1 is null || Convert.ToHexString(SHA1.HashData(image)).Equals(target.NormalizedSha1, StringComparison.OrdinalIgnoreCase));
                            bool crcMatches = md5Matches && (sha1Matches || target.NormalizedMd5 is not null) && Crc32.Compute(image) == target.Crc32;
                            bool exact = md5Matches && sha1Matches && crcMatches;
                            last.CopyTo(image, end);
                            first.CopyTo(image, pen);
                            if (!exact)
                            {
                                if (target.NormalizedMd5 is not null && target.NormalizedSha1 is not null && md5Matches && crcMatches && !sha1Matches)
                                    log.Report("RAW RUN-OUT TWO-BURST: CRC32 and MD5 match but supplied SHA-1 differs; candidate rejected.");
                                continue;
                            }

                            string candidate = path + "." + Guid.NewGuid().ToString("N") + ".runout-transition-candidate";
                            try
                            {
                                File.Copy(path, candidate, true);
                                using (var output = File.OpenWrite(candidate))
                                {
                                    output.Position = pen;
                                    output.Write(penFrame);
                                    output.Position = end;
                                    output.Write(terminal);
                                }

                                var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: ct);
                                bool Match(string key, string? wantedHash) => string.IsNullOrWhiteSpace(wantedHash) || hashes.Hashes[key].Equals(wantedHash, StringComparison.OrdinalIgnoreCase);
                                if (hashes.FileLength != target.Size || !Match("CRC32", target.Crc32Hex) || !Match("MD5", target.NormalizedMd5) || !Match("SHA-1", target.NormalizedSha1))
                                    throw new Exception("Final file hashes disagree");
                                File.Move(candidate, path, true);
                                log.Report($"RAW RUN-OUT TWO-BURST ALL-HASH MATCH: start {profile.Start}, groups {profile.Groups}, sparse prefix {sparsePrefix}, fade {fade}, parameters {h0:X2}/{a:X4}/{b:X2}/{h3:X2}; {pairs} pairs, {hits} CRC survivors, {watch.Elapsed}. No tail capture or reference bytes used.");
                                return true;
                            }
                            finally
                            {
                                if (File.Exists(candidate))
                                    File.Delete(candidate);
                            }
                        }
                    }
                }
            }

        log.Report($"RAW RUN-OUT TWO-BURST: No complete match after {pairs} parameter pairs and {hits} CRC survivors, {watch.Elapsed}");
        return false;
    }
}
