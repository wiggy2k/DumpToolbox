using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Tests native DIC payload captures and supported cooked-source recovery. The
/// source is never changed; only a whole-target-verified copy can become a donor.</summary>
public sealed partial class DicLoggedSourceImageRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(
        SkeletonInspectionResult inspection, string sourcePath, string cacheRoot,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            inspection.ImageKind != SkeletonImageKind.Raw2352 || inspection.SectorSize != 2352 ||
            inspection.BaseLba != 0 || inspection.SectorCount < 17 || inspection.SectorCount > long.MaxValue / 2352 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expectedCrc) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !File.Exists(sourcePath)) return null;

        long size = inspection.SectorCount * 2352;
        long sourceSize = new FileInfo(sourcePath).Length;
        if (sourceSize == inspection.SectorCount * 2048)
            return await TryRecoverCookedSourceAsync(inspection, sourcePath, cacheRoot, progress, cancellationToken).ConfigureAwait(false);
        if (sourceSize < size || sourceSize % 2352 != 0) return null;
        using (var input = File.OpenRead(sourcePath))
        {
            var pvd = new byte[2352]; input.Position = 16 * 2352; input.ReadExactly(pvd);
            int user = DicNativeSourceRepairService.PayloadOffset(pvd);
            if (user < 0 || pvd[user] != 1 || !pvd.AsSpan(user + 1, 5).SequenceEqual("CD001"u8)) return null;
        }
        // C2 recreation remains a separate, user-confirmed DIC action.
        var native = await DicNativeSourceRepairService.TryRecoverAsync(inspection, sourcePath, cacheRoot,
            progress, cancellationToken).ConfigureAwait(false);
        if (native is not null) return native;
        var dates = IsoPvdDateEvidence.FromCapturedDicPvd(inspection);
        if (dates is null) return null;
        var target = new HashTarget(size, expectedCrc, inspection.ExpectedImageMd5,
            Sha1: inspection.ExpectedImageSha1) { PvdDates = dates };
        return await new Iso2BinService().TryPvdDateSourceAsync(sourcePath, cacheRoot, target,
            progress, cancellationToken).ConfigureAwait(false);
    }
}
