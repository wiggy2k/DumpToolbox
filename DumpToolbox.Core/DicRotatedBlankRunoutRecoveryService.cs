using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Recreates sample-shifted, scrambled blank Mode 1 run-out from an
/// embedded sector header in the supplied cooked payload and native MSF logs.</summary>
internal static class DicRotatedBlankRunoutRecoveryService
{
    internal static byte[] BuildFrame(long address, int shift, byte currentMode = 1, byte nextMode = 1)
    {
        var a = new byte[2352]; var b = new byte[2352]; var zero = new byte[2048];
        if (currentMode == 0) SkeletonResurrectionService.BuildMode0Sector(address, a);
        else SkeletonResurrectionService.BuildMode1Sector(address, zero, a);
        if (nextMode == 0) SkeletonResurrectionService.BuildMode0Sector(address + 1, b);
        else SkeletonResurrectionService.BuildMode1Sector(address + 1, zero, b);
        CdPregapScrambleService.ScrambleSectorInPlace(a); CdPregapScrambleService.ScrambleSectorInPlace(b);
        var frame = new byte[2352]; a.AsSpan(shift).CopyTo(frame); b.AsSpan(0, shift).CopyTo(frame.AsSpan(2352 - shift));
        return frame;
    }

    private static bool TryAddress(ReadOnlySpan<byte> header, out long address)
    {
        address = 0;
        static int Bcd(byte b) => (b & 15) < 10 && (b >> 4) < 10 ? (b >> 4) * 10 + (b & 15) : -1;
        int m = Bcd(header[0]), s = Bcd(header[1]), f = Bcd(header[2]);
        if (header[3] is not (0 or 1) || m < 0 || s is < 0 or > 59 || f is < 0 or > 74) return false;
        address = m * 4500L + s * 75 + f - 150; return address >= 0;
    }

    internal static async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult i, string image,
        HashCalculationResult baseline, IProgress<string>? progress, CancellationToken token)
    {
        if (i.SourceKind != SkeletonSourceKind.DiscImageCreator || i.SectorSize != 2352 || i.BaseLba != 0 || i.SectorCount < 20 ||
            baseline.FileLength != i.SectorCount * 2352 || !uint.TryParse(i.ExpectedImageCrc32, NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(i.ExpectedImageMd5) && string.IsNullOrWhiteSpace(i.ExpectedImageSha1)) return null;
        bool Eligible(long lba) => i.DicRawHeaderOverrides?.TryGetValue(lba, out var h) == true && h.Length == 3 &&
            i.DicXaSubheaderOverrides?.ContainsKey(lba) != true && !i.DicBlockIndicatorLbas.Contains(lba) &&
            i.DicExactRawSectorOverrides?.ContainsKey(lba) != true && i.DicExactMainInfoLbas?.Contains(lba) != true &&
            i.DicExactZeroSectorLbas?.Contains(lba) != true && i.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) != true;
        long first = i.SectorCount;
        while (first > 0 && i.SectorCount - first <= 512 && Eligible(first - 1)) first--;
        long count = i.SectorCount - first;
        if (first == 0 || count is < 2 or > 512) return null;
        var originals = new List<byte[]>(); byte[] prior;
        using (var input = File.OpenRead(image))
        {
            input.Position = first * 2352;
            for (int n = 0; n < count; n++) { token.ThrowIfCancellationRequested(); var b = new byte[2352]; input.ReadExactly(b); originals.Add(b); }
            prior = new byte[2352]; input.Position = (first - 1) * 2352; input.ReadExactly(prior);
        }
        static int User(byte[] frame) => (frame[15] & 0x1f) == 1 ? 16 : 24;
        var supplied = originals[0].AsSpan(User(originals[0]), 2048).ToArray();
        var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask);
        var screen = new ImageCrc32Patches(baseline.FileLength, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
        string candidate = image + "." + Guid.NewGuid().ToString("N") + ".rotated-runout-candidate";
        async Task<HashCalculationResult?> Accept(IReadOnlyList<ImageBytePatch> patches, int shift, int transition)
        {
            if (screen.Calculate(patches) != wanted) return null;
            await new DicLogImportService().MaterializeJolietPreviewAsync(image, candidate,
                new(new(true, 0, 0, 0, "source-derived shifted blank run-out", []), patches), cancellationToken: token);
            var h = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            bool Match(string key, string? expected) => string.IsNullOrWhiteSpace(expected) || h.Hashes[key].Equals(expected, StringComparison.OrdinalIgnoreCase);
            if (h.FileLength != baseline.FileLength || !Match("CRC32", i.ExpectedImageCrc32) || !Match("MD5", i.ExpectedImageMd5) || !Match("SHA-1", i.ExpectedImageSha1)) return null;
            token.ThrowIfCancellationRequested(); File.Move(candidate, image, true);
            progress?.Report($"RAW ROTATED RUN-OUT MATCHED: {count:N0} scrambled blank Mode 1 sector(s), {shift}-byte sample shift inferred from supplied payload, prior checksum transition at {transition}; every supplied target hash matches.");
            return h with { FilePath = image };
        }
        try
        {
            for (int sync = 0; sync + 16 <= supplied.Length; sync++)
            {
                token.ThrowIfCancellationRequested();
                if (!supplied.AsSpan(sync, 12).SequenceEqual(CdRawSectorCodec.SyncPattern)) continue;
                int shift = 2352 - (24 + sync);
                if (shift <= 0 || shift % 4 != 0) continue;
                var header = supplied.AsSpan(sync + 12, 4).ToArray();
                for (int p = 0; p < 4; p++) header[p] ^= mask[12 + p];
                if (!TryAddress(header, out long next) || next < 2) continue;
                var patches = new List<ImageBytePatch>(); bool compatible = true; byte currentMode = 1;
                for (int n = 0; n < count; n++)
                {
                    var before = originals[n]; var embedded = before.AsSpan(User(before) + sync + 12, 4).ToArray();
                    for (int p = 0; p < 4; p++) embedded[p] ^= mask[12 + p];
                    if (!TryAddress(embedded, out long address) || address != next + n) { compatible = false; break; }
                    var after = BuildFrame(next - 1 + n, shift, currentMode, embedded[3]); currentMode = embedded[3];
                    if (!after.AsSpan(24, 2048).SequenceEqual(before.AsSpan(User(before), 2048)) ||
                        !after.AsSpan(12, 3).SequenceEqual(i.DicRawHeaderOverrides![first + n])) { compatible = false; break; }
                    patches.Add(new((first + n) * 2352, before, after));
                }
                if (!compatible) continue;
                progress?.Report($"RAW ROTATED RUN-OUT: Supplied payload and native MSF agree with {count:N0} blank Mode 1 sectors shifted {shift} byte(s); checking the complete target.");
                if (await Accept(patches, shift, 2352) is { } direct) return direct;
                long previous = first - 1;
                if (i.DicUnresolvedEccEdcMismatchLbas?.Contains(previous) != true ||
                    i.DicExactRawSectorOverrides?.ContainsKey(previous) == true || i.DicExactMainInfoLbas?.Contains(previous) == true ||
                    (prior[15] & 0x1f) != 1) continue;
                var encoded = BuildFrame(next - 2, shift);
                for (int start = 2064; start < 2352; start++)
                {
                    token.ThrowIfCancellationRequested(); var after = prior.ToArray();
                    for (int p = start; p < 2352; p++) after[p] = (byte)(encoded[p] ^ mask[p]);
                    if (i.DicMode1ReservedOverrides.TryGetValue(previous, out var reserved) && !after.AsSpan(2068, 8).SequenceEqual(reserved)) continue;
                    var combined = patches.Append(new ImageBytePatch(previous * 2352, prior, after)).ToArray();
                    if (await Accept(combined, shift, start) is { } result) return result;
                }
            }
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
