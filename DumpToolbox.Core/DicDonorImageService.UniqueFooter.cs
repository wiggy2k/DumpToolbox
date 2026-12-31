using System.Globalization;

namespace DumpToolbox.Core;

public sealed partial class DicDonorImageService
{
    internal async Task<HashCalculationResult?> TryRecoverUniqueFooterBeforeEofAsync(
        SkeletonInspectionResult inspection, string imagePath, IProgress<string>? progress,
        CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize is not (2048 or 2352) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        long length = new FileInfo(imagePath).Length;
        if (length != checked(inspection.SectorCount * inspection.SectorSize)) return null;
        if (!inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0)) return null;
        DicCeQuadratFooterPreviews previews;
        try { previews = await PreviewCeQuadratFooterLayoutsAsync(inspection, imagePath, cancellationToken: token); }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or EndOfStreamException or ArgumentOutOfRangeException)
        { return null; }
        var feasible = previews.Candidates.Where(p => p.Layout is not null).ToArray();
        if (!previews.Eligible || feasible.Length != 1 || feasible[0].Layout != DicCeQuadratFooterLayout.TextAtFinalVolumeSector ||
            feasible[0].Patches.Count != 1) return null;
        var patch = feasible[0].Patches[0];
        if (patch.Offset < 0 || patch.Offset % inspection.SectorSize != 0 || patch.Original.Length != inspection.SectorSize ||
            patch.Replacement.Length != inspection.SectorSize) return null;
        long footerLba = patch.Offset / inspection.SectorSize;
        bool EndsAtFooter(uint lba, long bytes, bool form2) => !form2 && bytes > 0 &&
            lba + (bytes + 2047) / 2048 == footerLba;
        if (!inspection.Entries.Any(e => !e.IsSpecial &&
            (e.Extents is { Count: > 0 }
                ? e.Extents.Any(s => EndsAtFooter(s.ExtentLba, s.DataLength, s.ContainsMode2Form2))
                : EndsAtFooter(e.ExtentLba, e.DataLength, e.ContainsMode2Form2)))) return null;
        var known = DicLogImportService.ReadFillEvidence(inspection, token);
        int user = inspection.SectorSize == 2048 ? 0 : patch.Original[15] == 1 ? 16 :
            patch.Original[15] == 2 && (patch.Original[18] & 32) == 0 ? 24 : -1;
        if (user < 0 || inspection.DicFill55ExceptHeaderLbas?.Contains(footerLba) == true) return null;
        if (known.TryGetValue(footerLba, out var capture))
            for (int n = 0; n < 2048; n++)
                if (capture.Known[n] && capture.Data[n] != patch.Replacement[user + n]) return null;
        progress?.Report("DIC FOOTER: Logged file allocation leaves one free final volume sector and excludes the two-sector layouts; checking the sole feasible CeQuadrat text-footer layout.");
        var hashService = new HashCalculationService();
        var baseline = await hashService.CalculateAsync(imagePath, new(Crc32: true, Md5: false, Sha1: false), cancellationToken: token);
        var crc = new ImageCrc32Patches(length, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
        if (crc.Calculate(feasible[0].Patches) != expected) return null;
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".unique-footer-candidate";
        try
        {
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                new(new(true, 0, 0, 0, "log-selected sole footer layout", []), feasible[0].Patches), cancellationToken: token);
            var hashes = await hashService.CalculateAsync(candidate, new(), cancellationToken: token);
            if (hashes.FileLength != length || !DicTargetVerification.MatchesHashes(inspection, hashes)) return null;
            token.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report("DIC FOOTER: The log-selected layout matches size and every supplied target hash; unrelated recovery trials are unnecessary.");
            return hashes;
        }
        finally { TryDeleteCandidate(candidate); }
    }
}
