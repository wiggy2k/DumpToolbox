using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Tests one common XOR byte used on encoder input at logged Mode 1
/// checksum faults. Only EDC/ECC changes; actual payload and framing stay intact.</summary>
public sealed class DicMode1PayloadXorOverheadRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult i, string imagePath,
        HashCalculationResult? baseline = null, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() => RecoverAsync(i, imagePath, baseline, progress, cancellationToken), cancellationToken);

    private static async Task<HashCalculationResult?> RecoverAsync(SkeletonInspectionResult i, string imagePath,
        HashCalculationResult? baseline, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var token = cancellationToken;
        if (i.SourceKind != SkeletonSourceKind.DiscImageCreator || i.SectorSize != 2352 || i.BaseLba != 0 ||
            i.SectorCount <= 0 || i.SectorCount > long.MaxValue / 2352 ||
            i.DicUnresolvedEccEdcMismatchLbas is not { Count: > 0 and <= 16384 } faults ||
            !uint.TryParse(i.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(i.ExpectedImageMd5) && string.IsNullOrWhiteSpace(i.ExpectedImageSha1) ||
            new FileInfo(imagePath).Length != i.SectorCount * 2352) return null;
        var originals = new List<(long Offset, byte[] Bytes)>();
        using (var image = File.OpenRead(imagePath))
        foreach (long lba in faults.Order())
        {
            token.ThrowIfCancellationRequested();
            if (lba < 0 || lba >= i.SectorCount) return null;
            if (i.DicRawHeaderOverrides?.TryGetValue(lba, out var header) == true && header.Length == 4 && header[3] != 1) return null;
            if (i.DicExactRawSectorOverrides?.ContainsKey(lba) == true || i.DicExactMainInfoLbas?.Contains(lba) == true ||
                i.DicExactZeroSectorLbas?.Contains(lba) == true || i.DicFill55ExceptHeaderLbas?.Contains(lba) == true) continue;
            var frame = new byte[2352]; image.Position = lba * 2352; image.ReadExactly(frame);
            if (frame[15] != 1 || !frame.AsSpan(0, 12).SequenceEqual(CdRawSectorCodec.SyncPattern) || frame.AsSpan(2068, 8).IndexOfAnyExcept((byte)0) >= 0) return null;
            var canonical = frame.ToArray(); SkeletonResurrectionService.RebuildForm1ProtectionFields(canonical);
            if (!canonical.AsSpan().SequenceEqual(frame)) return null;
            originals.Add((lba * 2352, frame));
        }
        if (originals.Count == 0) return null;
        // EDC and ECC are linear. These eight payload-independent differences
        // cover all 255 nonzero XOR bytes without rewriting 255 complete images.
        var empty = new byte[2352]; SkeletonResurrectionService.BuildMode1Sector(0, new byte[2048], empty);
        var masks = new byte[8][];
        for (int bit = 0; bit < 8; bit++)
        {
            var encoded = empty.ToArray(); encoded.AsSpan(16, 2048).Fill((byte)(1 << bit));
            SkeletonResurrectionService.RebuildForm1ProtectionFields(encoded);
            masks[bit] = new byte[288];
            for (int n = 0; n < 288; n++) masks[bit][n] = (byte)(encoded[2064 + n] ^ empty[2064 + n]);
        }
        baseline ??= await new HashCalculationService().CalculateAsync(imagePath, new(), cancellationToken: token);
        if (baseline.FileLength != i.SectorCount * 2352 || !baseline.Hashes.TryGetValue("CRC32", out var crc)) return null;
        uint initial = Convert.ToUInt32(crc, 16); var screen = new ImageCrc32Patches(baseline.FileLength, initial);
        var influences = new uint[8];
        for (int bit = 0; bit < 8; bit++)
        {
            token.ThrowIfCancellationRequested(); var edits = new List<ImageBytePatch>(originals.Count);
            foreach (var original in originals)
            {
                var frame = original.Bytes.ToArray();
                for (int n = 0; n < 288; n++) frame[2064 + n] ^= masks[bit][n];
                edits.Add(new(original.Offset, original.Bytes, frame));
            }
            influences[bit] = screen.Calculate(edits) ^ initial;
        }
        if (!DicRawErrorRecoveryService.Solve(influences, expected ^ initial, out uint value) || value is 0 or > 255) return null;
        var patches = new List<ImageBytePatch>(originals.Count);
        foreach (var original in originals)
        {
            token.ThrowIfCancellationRequested(); var frame = original.Bytes.ToArray();
            for (int bit = 0; bit < 8; bit++) if ((value & (1u << bit)) != 0)
                for (int n = 0; n < 288; n++) frame[2064 + n] ^= masks[bit][n];
            patches.Add(new(original.Offset, original.Bytes, frame));
        }
        if (screen.Calculate(patches) != expected) return null;
        string trial = imagePath + $".{Guid.NewGuid():N}.payload-xor-overhead";
        try
        {
            progress?.Report($"MODE1 ENCODER INPUT: Testing uniform XOR {value:X2} on checksum calculation only, across {originals.Count:N0} logged fault sector(s); payload bytes remain unchanged.");
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, trial,
                new(new(true, 0, 0, 0, "logged Mode 1 encoder-input XOR", []), patches), cancellationToken: token);
            var h = await new HashCalculationService().CalculateAsync(trial, new(), cancellationToken: token);
            bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || h.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
            if (h.FileLength != i.SectorCount * 2352 || !Match("CRC32", i.ExpectedImageCrc32) || !Match("MD5", i.ExpectedImageMd5) || !Match("SHA-1", i.ExpectedImageSha1)) return null;
            token.ThrowIfCancellationRequested(); File.Move(trial, imagePath, true);
            progress?.Report($"MODE1 ENCODER INPUT: XOR {value:X2} reproduces the logged EDC/ECC fault group; size and every supplied target hash match.");
            return h with { FilePath = imagePath };
        }
        finally { if (File.Exists(trial)) File.Delete(trial); }
    }
}
