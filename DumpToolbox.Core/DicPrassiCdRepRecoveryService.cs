using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>A finite, target-verified CD Rep metadata candidate; not a default mastering rule.</summary>
public sealed class DicPrassiCdRepRecoveryService
{
    internal static bool MatchesIdentity(string application, ReadOnlySpan<byte> supplementaryDescriptor)
        => Regex.IsMatch(application, @"\bPRASSI\s+CD[\s-]*REP\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
           supplementaryDescriptor.Length >= 2048 && supplementaryDescriptor[0] == 2 &&
           supplementaryDescriptor.Slice(1, 5).SequenceEqual("CD001"u8) && supplementaryDescriptor[6] == 1 &&
           supplementaryDescriptor.Slice(88, 3).SequenceEqual("%/@"u8);

    internal static IReadOnlyList<JolietNamingVariation> CandidateVariations() =>
        (from tables in new[] { JolietPathTableOrdering.PreservePrimaryDirectoryOrder, JolietPathTableOrdering.LowercaseFoldedUcs2Identifier }
         from versions in new[] { true, false }
         select new JolietNamingVariation(JolietRecordOrdering.LowercaseFoldedUcs2Identifier,
            tables, versions, JolietNameShortening.Preserve, false,
            DirectoryAllocation: JolietDirectoryAllocation.ContiguousDepthFirst)).ToArray();

    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, string imagePath,
        HashCalculationResult? baseline = null, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(async () =>
        {
            if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize is not (2048 or 2352) ||
                !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
                string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
                new FileInfo(imagePath).Length != inspection.SectorCount * inspection.SectorSize ||
                inspection.Entries.Any(entry => entry.RequiresSource && !matches.ContainsKey(entry.Path)) ||
                !SkeletonResurrectionService.TryReadPrimaryVolumeDescriptorIdentity(inspection, imagePath,
                    out _, out string application, out _, cancellationToken)) return null;
            bool eligible = false;
            using (var input = File.OpenRead(imagePath))
            {
                var frame = new byte[inspection.SectorSize];
                for (long sector = 16; sector < Math.Min(64, inspection.SectorCount); sector++)
                {
                    cancellationToken.ThrowIfCancellationRequested(); input.Position = sector * inspection.SectorSize; input.ReadExactly(frame);
                    int user = frame.Length == 2048 ? 0 : frame[15] == 1 ? 16 : -1;
                    if (user < 0 || !MatchesIdentity(application, frame.AsSpan(user, 2048))) continue;
                    uint volume = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 80));
                    if (volume <= 16 || volume > inspection.BaseLba + inspection.SectorCount ||
                        volume != BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(user + 84))) return null;
                    eligible = true; break;
                }
            }
            if (!eligible) return null;
            if (baseline is not null && baseline.FileLength != new FileInfo(imagePath).Length) return null;
            if (baseline?.Hashes.ContainsKey("CRC32") != true) baseline = await new HashCalculationService().CalculateAsync(imagePath,
                new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
            var known = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var screen = new ImageCrc32Patches(baseline.FileLength, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
            var importer = new DicLogImportService();
            string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".prassi-cdrep-candidate";
            try
            {
                foreach (var variation in CandidateVariations())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    DicJolietMetadataPreview preview;
                    try { preview = await importer.PreviewMatchedJolietVariationAsync(active, matches, sourceDirectory, false, variation, cancellationToken); }
                    catch (Exception error) when (error is InvalidOperationException or ArgumentException or OverflowException)
                    { progress?.Report("CD REP: Metadata candidate declined: " + error.Message); continue; }
                    if (!preview.Update.Updated || preview.Patches.Count is 0 or > 4096 || preview.Patches.Any(patch => Protected(inspection, patch, known))) continue;
                    progress?.Report($"CD REP: Testing lowercase-folded records, path tables={variation.PathTableOrdering}, depth-first allocation; versions={variation.AppendFileVersionSuffix}.");
                    if (screen.Calculate(preview.Patches) != expected) continue;
                    await importer.MaterializeJolietPreviewAsync(imagePath, candidate, preview, cancellationToken: cancellationToken);
                    var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                    bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
                    if (hashes.FileLength != inspection.SectorCount * inspection.SectorSize || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                        !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) continue;
                    cancellationToken.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
                    progress?.Report("CD REP: Finite metadata candidate matches every supplied target hash and size."); return hashes with { FilePath = imagePath };
                }
                return null;
            }
            finally { if (File.Exists(candidate)) File.Delete(candidate); }
        }, cancellationToken);

    internal static bool Protected(SkeletonInspectionResult inspection, ImageBytePatch patch,
        IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> known)
    {
        if (patch.Offset % inspection.SectorSize != 0 || patch.Original.Length != inspection.SectorSize || patch.Replacement.Length != inspection.SectorSize) return true;
        long lba = inspection.BaseLba + patch.Offset / inspection.SectorSize;
        if (inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true || inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
            inspection.DicExactZeroSectorLbas?.Contains(lba) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true) return true;
        int user = inspection.SectorSize == 2048 ? 0 : patch.Original[15] == 1 && patch.Replacement[15] == 1 ? 16 : -1;
        if (user < 0) return true;
        if (known.TryGetValue(lba, out var evidence))
            for (int index = 0; index < 2048; index++)
                if (evidence.Known[index] && patch.Replacement[user + index] != evidence.Data[index]) return true;
        return inspection.Entries.Any(entry => !entry.IsSpecial && entry.DataLength > 0 &&
            (entry.Extents is { Count: > 0 } ? entry.Extents.Any(extent => lba >= extent.ExtentLba && lba < extent.ExtentLba + (extent.DataLength + 2047) / 2048)
                : lba >= entry.ExtentLba && lba < entry.ExtentLba + (entry.DataLength + 2047) / 2048));
    }
}
