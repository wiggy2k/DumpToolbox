using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Tests a bounded sample-interpolation/hold hypothesis for logged terminal run-out blocks.</summary>
public sealed class DicScrambledRunoutRecoveryService
{
    internal bool PreserveSourcePayload { get; init; }
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() => SearchCoreAsync(inspection, imagePath, baselineHashes, progress, cancellationToken), cancellationToken);

    private async Task<HashCalculationResult?> SearchCoreAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            inspection.SectorCount < 19 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint target) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        long lastLba = inspection.BaseLba + inspection.SectorCount - 1, penultimateLba = lastLba - 1;
        bool Protected(long lba) => inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
            inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
            inspection.DicMode1ReservedOverrides.ContainsKey(lba);
        // EccEdc can report only the ECC/EDC mismatch on the final frame: that
        // branch does not also print its upper Mode-byte Block Indicators.
        if ((!inspection.DicBlockIndicatorLbas.Contains(lastLba) && inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(lastLba) != true) ||
            !inspection.DicBlockIndicatorLbas.Contains(penultimateLba) ||
            Protected(lastLba) || Protected(penultimateLba) || inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 &&
                (e.Extents is { Count: > 0 } ? e.Extents.Any(x => x.ExtentLba <= lastLba && x.ExtentLba + (x.DataLength + 2047) / 2048 > penultimateLba)
                    : e.ExtentLba <= lastLba && e.ExtentLba + (e.DataLength + 2047) / 2048 > penultimateLba))) return null;
        long length = checked(inspection.SectorCount * 2352), offset = length - 4704;
        byte[] first = new byte[2352], last = new byte[2352];
        using (var input = File.OpenRead(imagePath))
        {
            if (input.Length != length) return null;
            input.Position = offset; input.ReadExactly(first); input.ReadExactly(last);
        }
        int mode = last[15] & 31, user = mode == 1 ? 16 : 24;
        if (mode is not (1 or 2) || (first[15] & 31) != mode ||
            first.AsSpan(user, 2048).ContainsAnyExcept((byte)0) || !PreserveSourcePayload && last.AsSpan(user, 2048).ContainsAnyExcept((byte)0) ||
            mode == 2 && (first.AsSpan(16, 8).ContainsAnyExcept((byte)0) || last.AsSpan(16, 8).ContainsAnyExcept((byte)0))) return null;
        baselineHashes ??= await new HashCalculationService().CalculateAsync(imagePath, new(), cancellationToken: cancellationToken);
        uint baseline = Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16), lastCrc = Crc32.Compute(last);
        var shift = Crc32.CreateShiftOperator(2352);
        var required = new Dictionary<uint, List<byte[]>>();
        for (int bits = 1; bits < 8; bits++)
        {
            var frame = (byte[])first.Clone(); frame[15] = (byte)(mode | bits << 5);
            if (mode == 1) SkeletonResurrectionService.RebuildForm1ProtectionFields(frame);
            else frame.AsSpan(16).Clear();
            uint wanted = target ^ baseline ^ shift.Apply(Crc32.Compute(first) ^ Crc32.Compute(frame)) ^ lastCrc;
            if (!required.TryGetValue(wanted, out var frames)) required[wanted] = frames = [];
            frames.Add(frame);
        }
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".runout-interpolation-candidate";
        progress?.Report("RAW RUN-OUT: Testing CD scrambling, isolated stereo interpolation, sample hold and optional terminal fade on two logged, unallocated tail blocks. Every supplied target hash must match.");
        try
        {
            for (int start = user; start <= 2292; start += 4)
            for (int groups = 1; groups <= 9; groups += 2)
            {
                if (start + groups * 48 > 2340) continue;
                cancellationToken.ThrowIfCancellationRequested();
                foreach (bool fade in new[] { false, true })
                {
                    var terminal = BuildTerminal(last, start, groups, fade);
                    if (PreserveSourcePayload && !terminal.AsSpan(user, 2048).SequenceEqual(last.AsSpan(user, 2048))) continue;
                    for (int bits = inspection.DicBlockIndicatorLbas.Contains(lastLba) ? 1 : 0; bits < 8; bits++)
                    {
                        terminal[15] = (byte)(mode | bits << 5);
                        if (!required.TryGetValue(Crc32.Compute(terminal), out var frames)) continue;
                        foreach (var frame in frames)
                        {
                            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                                new(new(true, 0, 0, 0, "scrambled run-out interpolation and hold", []),
                                    [new(offset, first, frame), new(offset + 2352, last, terminal)]), cancellationToken: cancellationToken);
                            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                            bool Matches(string key, string? expected) => string.IsNullOrWhiteSpace(expected) || hashes.Hashes[key].Equals(expected, StringComparison.OrdinalIgnoreCase);
                            if (!Matches("CRC32", inspection.ExpectedImageCrc32) || !Matches("MD5", inspection.ExpectedImageMd5) || !Matches("SHA-1", inspection.ExpectedImageSha1)) continue;
                            File.Move(candidate, imagePath, true);
                            progress?.Report($"RAW RUN-OUT MATCHED: interpolation begins at raw offset {start}, {groups} alternating 48-byte group(s), hold, terminal fade {fade}, Mode bytes {frame[15]:X2}/{terminal[15]:X2}; every supplied hash matches. No reference tail bytes or capture were used.");
                            return hashes;
                        }
                    }
                }
            }
            progress?.Report("RAW RUN-OUT: No complete target match for the bounded interpolation/hold model. Unverified tail data was not applied.");
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    internal static byte[] BuildTerminal(byte[] baseline, int start, int groups, bool terminalFade)
    {
        if (baseline.Length != 2352 || start < 16 || start % 4 != 0 || groups < 1 || groups % 2 == 0 || start + groups * 48 > 2340)
            throw new ArgumentOutOfRangeException(nameof(start));
        var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask);
        var encoded = (byte[])mask.Clone(); int stop = start + groups * 48;
        for (int group = 0; group < groups; group++)
        for (int p = start + group * 48 + (group % 2) * 4; p < start + (group + 1) * 48; p += 8)
        for (int channel = 0; channel < 2; channel++)
            Put(p, channel, (Sample(mask, p - 4, channel) + Sample(mask, p + 4, channel)) >> 1);
        for (int p = stop; p < 2352; p += 4) encoded.AsSpan(stop - 4, 4).CopyTo(encoded.AsSpan(p, 4));
        if (terminalFade)
            for (int step = 1; step <= 3; step++)
            for (int channel = 0; channel < 2; channel++)
                Put(2336 + step * 4, channel, (Sample(encoded, 2336, channel) * (4 - step) + (channel == 0 ? -256 : -1) * step) >> 2);
        var result = (byte[])baseline.Clone();
        for (int p = 16; p < 2352; p++) result[p] = (byte)(encoded[p] ^ mask[p]);
        return result;
        void Put(int p, int channel, int value) => BinaryPrimitives.WriteInt16LittleEndian(encoded.AsSpan(p + channel * 2), (short)value);
        static int Sample(byte[] bytes, int p, int channel) => BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(p + channel * 2));
    }
}
