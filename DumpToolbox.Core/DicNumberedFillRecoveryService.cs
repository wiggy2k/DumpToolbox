using System.Text;

namespace DumpToolbox.Core;

public sealed class DicNumberedFillRecoveryService
{
    internal static byte[] Payload(long lba)
    {
        var payload = Enumerable.Repeat((byte)(lba % 2 == 0 ? 0xAA : 0x55), 2048).ToArray();
        byte[] prefix = Encoding.ASCII.GetBytes(lba.ToString(System.Globalization.CultureInfo.InvariantCulture));
        prefix.CopyTo(payload, 0); payload[prefix.Length] = 0; return payload;
    }

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        var evidence = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
        var anchors = evidence.Where(pair => pair.Value.Known.All(known => known) && pair.Value.Data.AsSpan().SequenceEqual(Payload(pair.Key))).Select(pair => pair.Key).ToArray();
        if (anchors.Length < 3 || !anchors.Any(lba => lba % 2 == 0) || !anchors.Any(lba => lba % 2 != 0)) return null;
        return await DicFillRecovery.TryApplyAsync(inspection, imagePath, evidence, anchors, null, progress, cancellationToken);
    }
}
