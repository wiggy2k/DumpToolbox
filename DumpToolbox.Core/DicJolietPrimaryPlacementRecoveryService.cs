using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>Bounded UltraISO placement candidates selected by native mastering evidence.</summary>
public sealed class DicJolietPrimaryPlacementRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        string imagePath, IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources,
        DicJolietNameUpdateResult current, HashCalculationResult baseline,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize is not (2048 or 2352) || !current.Updated ||
            current.RecordOrdering is null || current.PathTableOrdering is null ||
            baseline.FileLength != inspection.SectorCount * inspection.SectorSize ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !HasUltraIsoMarker(inspection, cancellationToken)) return null;

        var importer = new DicLogImportService();
        var screen = new ImageCrc32Patches(baseline.FileLength, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
        uint expected = Convert.ToUInt32(inspection.ExpectedImageCrc32, 16);
        foreach (bool versions in new[] { false, true })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var policy = new JolietNamingVariation(current.RecordOrdering.Value, current.PathTableOrdering.Value,
                versions, JolietNameShortening.Preserve, false,
                DirectoryAllocation: JolietDirectoryAllocation.ContiguousPrimaryExtentOrder);
            var preview = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sources,
                false, policy, cancellationToken);
            if (!preview.Update.Updated || preview.Patches.Count is 0 or > 256 || screen.Calculate(preview.Patches) != expected)
                continue;
            progress?.Report("JOLIET PRIMARY PLACEMENT: Testing logged primary-extent placement independently of Joliet sorting and path-table numbering.");
            var verified = await DicPowerIsoRecoveryService.VerifyCandidateAsync(inspection, imagePath, baseline,
                preview.Update, preview.Patches, cancellationToken);
            if (verified is not null)
            {
                progress?.Report("JOLIET PRIMARY PLACEMENT: Candidate matches size and every supplied target hash.");
                return verified;
            }
        }
        return null;
    }

    private static bool HasUltraIsoMarker(SkeletonInspectionResult inspection, CancellationToken token)
    {
        using var stream = File.OpenRead(inspection.EffectiveSkeletonPath);
        var sector = new byte[inspection.SectorSize];
        for (long lba = 16; lba < 64 && (lba + 1) * sector.Length <= stream.Length; lba++)
        {
            token.ThrowIfCancellationRequested(); stream.Position = lba * sector.Length; stream.ReadExactly(sector);
            int user = sector.Length == 2048 ? 0 : (sector[15] & 3) == 2 ? 24 : 16;
            if (sector[user] == 1 && sector.AsSpan(user + 1, 5).SequenceEqual("CD001"u8))
                return Encoding.ASCII.GetString(sector, user + 574, 128).Contains("ULTRAISO", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }
}
