using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Checks one log-selected continuous read buffer together with root XA state.</summary>
public sealed class DicContinuousReadSlackRecoveryService
{
    internal static bool IsApplicable(SkeletonInspectionResult inspection, string imagePath, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.ImageKind != SkeletonImageKind.Raw2352 ||
            inspection.SectorSize != 2352 ||
            !SkeletonResurrectionService.TryReadPrimaryVolumeDescriptorIdentity(inspection, imagePath,
                out var system, out var application, out var preparer, token) ||
            !application.Contains("EASY CD CREATOR", StringComparison.OrdinalIgnoreCase)) return false;
        return EofSlackRuleService.FindMatches(EofSlackRuleService.Load(), system, application, preparer)
            .Any(r => r.DeltaSectors == 24 && r.BufferSectorCount == 0 && r.TailBlockSize == 2048);
    }

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string imagePath,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !IsApplicable(inspection, imagePath, cancellationToken)) return null;
        baselineHashes ??= await new HashCalculationService().CalculateAsync(imagePath,
            new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
        var screen = new ImageCrc32Patches(new FileInfo(imagePath).Length, Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (int threshold in new[] { 2048, 64 })
        {
        var patches = SkeletonResurrectionService.PreviewContinuousReadSlack(inspection, matches, imagePath, cancellationToken, threshold);
        if (patches.Count == 0 || !seen.Add(DicCombinedMetadata.CandidateFingerprint(patches))) continue;
        if (screen.Calculate(patches) != expected)
        {
            var coupled = await new DicUniformJolietXaRecoveryService().TryRecoverRootPrefixAsync(inspection,
                imagePath, baselineHashes, progress, cancellationToken, patches, screen);
            if (coupled is null) continue;
            progress?.Report($"EOF SLACK: 48 KiB file-read history with initialized padding from {threshold} bytes and root XA state matches size and every supplied target hash.");
            return coupled;
        }
        string candidate = imagePath + $".{Guid.NewGuid():N}.continuous-read-candidate";
        try
        {
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                new(new(true, 0, 0, 0, "48 KiB continuous file-read history", []), patches), cancellationToken: cancellationToken);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            bool Match(string key, string? target) => string.IsNullOrWhiteSpace(target) || hashes.Hashes[key].Equals(target, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != checked(inspection.SectorCount * inspection.SectorSize) ||
                !Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) continue;
            File.Move(candidate, imagePath, true);
            progress?.Report("EOF SLACK: Log-selected 48 KiB file-read history matches size and every supplied target hash.");
            return hashes with { FilePath = imagePath };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
        }
        return null;
    }
}
