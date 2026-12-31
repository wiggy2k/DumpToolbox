using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Hash-only replay of complemented Mode 1 protection on native checker fault locations.</summary>
public sealed class DicMode1InvertedOverheadRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        string imagePath, HashCalculationResult? baseline = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default, IReadOnlyList<ImageBytePatch>? metadataPatches = null,
        IReadOnlySet<long>? protectedLbas = null)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            inspection.SectorCount <= 0 || inspection.DicUnresolvedEccEdcMismatchLbas is not { Count: > 0 and <= 100000 } ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        long length = checked(inspection.SectorCount * 2352);
        if (new FileInfo(imagePath).Length != length) return null;
        var contexts = metadataPatches ?? [];
        if (contexts.Any(p => p.Offset % 2352 != 0 || p.Original.Length != 2352 || p.Replacement.Length != 2352) ||
            !DicCombinedMetadata.TryCombine([], contexts, out _)) return null;
        var remaining = contexts.ToDictionary(p => p.Offset);
        var patches = new List<ImageBytePatch>(); int inverted = 0;
        using (var input = File.OpenRead(imagePath))
        foreach (long lba in inspection.DicUnresolvedEccEdcMismatchLbas.Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (lba < inspection.BaseLba || lba >= inspection.BaseLba + inspection.SectorCount) return null;
            if (protectedLbas?.Contains(lba) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true) continue;
            long offset = (lba - inspection.BaseLba) * 2352;
            var original = new byte[2352]; input.Position = offset; input.ReadExactly(original);
            byte[] replacement = (byte[])original.Clone();
            if (remaining.Remove(offset, out var context))
            {
                if (!original.AsSpan().SequenceEqual(context.Original)) return null;
                replacement = (byte[])context.Replacement.Clone();
            }
            // A confirmed Mode 1 fault must never trigger a Mode 2 framing trial.
            if (replacement[15] != 1) return null;
            replacement.AsSpan(2068, 8).Clear();
            SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement);
            for (int n = 2064; n < 2352; n++) replacement[n] ^= 0xff;
            if (inspection.DicMode1ReservedOverrides.TryGetValue(lba, out var reserved) &&
                !replacement.AsSpan(2068, 8).SequenceEqual(reserved)) return null;
            if (!replacement.AsSpan().SequenceEqual(original)) patches.Add(new(offset, original, replacement));
            inverted++;
        }
        if (inverted == 0) return null;
        patches.AddRange(remaining.Values);
        if (!DicCombinedMetadata.TryCombine([], patches, out var combined)) return null;
        baseline ??= await new HashCalculationService().CalculateAsync(imagePath,
            new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
        if (new ImageCrc32Patches(length, Convert.ToUInt32(baseline.Hashes["CRC32"], 16)).Calculate(combined) != expected) return null;
        string candidate = imagePath + $".{Guid.NewGuid():N}.inverted-mode1-overhead";
        try
        {
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                new(new(true, 0, 0, 0, "logged Mode 1 complemented EDC/reserved/ECC", []), combined), cancellationToken: cancellationToken);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            bool Match(string key, string? value) => string.IsNullOrWhiteSpace(value) ||
                hashes.Hashes.TryGetValue(key, out var actual) && actual.Equals(value, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != length || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            cancellationToken.ThrowIfCancellationRequested();File.Move(candidate, imagePath, true);
            progress?.Report($"RAW ERRORS: Complemented Mode 1 EDC/reserved/ECC on {inverted:N0} logged fault sector(s) matches every supplied target hash.");
            return hashes with { FilePath = imagePath };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
