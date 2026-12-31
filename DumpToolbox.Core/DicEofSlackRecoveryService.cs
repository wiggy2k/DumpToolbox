using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Combines observed file-tail recipes with metadata candidates before full hash verification.</summary>
public sealed class DicEofSlackRecoveryService
{
    private SkeletonInspectionResult? _inspection;
    private string? _path;
    private DateTime _written;
    private bool _historyAttempted;
    private IReadOnlyList<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)> _previews = [];

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string imagePath,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default, IReadOnlyList<ImageBytePatch>? metadataPatches = null,
        ImageCrc32Patches? crcScreen = null)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        DateTime written = File.GetLastWriteTimeUtc(imagePath);
        if (!ReferenceEquals(_inspection, inspection) || _path != imagePath || _written != written)
        {
            var previews = SkeletonResurrectionService.PreviewEofSlackCandidates(inspection, matches, imagePath, cancellationToken).ToList();
            var shortReads = await Task.Run(() => SkeletonResurrectionService.PreviewShortReadSlack(
                inspection, matches, imagePath, cancellationToken), cancellationToken);
            if (shortReads.Count > 0) previews.Add(("8 KiB short-read buffer history", shortReads));
            _previews = previews;
            _inspection = inspection; _path = imagePath; _written = written;
            _historyAttempted = false;
        }
        if (_previews.Count <= 1) return null;
        if (crcScreen is null)
        {
            if (baselineHashes?.Hashes.ContainsKey("CRC32") != true)
                baselineHashes = await new HashCalculationService().CalculateAsync(imagePath,
                    new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
            crcScreen = new(new FileInfo(imagePath).Length, Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16));
        }
        string candidate = imagePath + $".{Guid.NewGuid():N}.combined-eof-candidate";
        try
        {
            var tried = new HashSet<string>(StringComparer.Ordinal);
            foreach (var preview in _previews.Skip(1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var selected in Layouts(preview.Patches))
                {
                    if (!DicCombinedMetadata.TryCombine(metadataPatches ?? [], selected, out var patches) ||
                        !tried.Add(DicCombinedMetadata.CandidateFingerprint(patches)) ||
                        crcScreen.Calculate(patches) != expected) continue;
                    await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                        new(new(true, 0, 0, 0, preview.Pattern, []), patches), cancellationToken: cancellationToken);
                    var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                    bool Match(string kind, string? wanted) => string.IsNullOrWhiteSpace(wanted) ||
                        hashes.Hashes[kind].Equals(wanted, StringComparison.OrdinalIgnoreCase);
                    if (hashes.FileLength != inspection.SectorCount * inspection.SectorSize || !Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) ||
                        !Match("SHA-1", inspection.ExpectedImageSha1)) continue;
                    File.Move(candidate, imagePath, true);
                    string policy = selected.Count < preview.Patches.Count ? " with unchanged padding retained in other files" : "";
                    progress?.Report($"EOF SLACK: Metadata and {preview.Pattern}{policy} jointly match size and every original image hash.");
                    return hashes with { FilePath = imagePath };
                }
            }
            if ((metadataPatches is null || metadataPatches.Count == 0) && !_historyAttempted)
            {
                _historyAttempted = true;
                return await new DicEofHistoryRecoveryService().TryRecoverAsync(inspection, matches, imagePath,
                    baselineHashes, progress, cancellationToken);
            }
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }

        IEnumerable<IReadOnlyList<ImageBytePatch>> Layouts(IReadOnlyList<ImageBytePatch> source)
        {
            yield return source;
            // Keep false CRC survivors rare when another metadata difference
            // remains. The existing all-file policy still supports larger sets.
            if (source.Count is < 2 or > 16) yield break;
            foreach (var patch in source)
            {
                long lba = patch.Offset / inspection.SectorSize + inspection.BaseLba;
                int? eof = DicRebuildDifferenceAssessment.GetFileEndSlackOffset(inspection, lba);
                int user = inspection.SectorSize == 2048 ? 0 :
                    DicJolietPathTableOrderingRecoveryService.PayloadOffset(patch.Original);
                if (eof is null || user < 0 || patch.Offset % inspection.SectorSize != 0 ||
                    patch.Original.Length != inspection.SectorSize || patch.Replacement.Length != inspection.SectorSize ||
                    !patch.Original.AsSpan(0, user + eof.Value).SequenceEqual(patch.Replacement.AsSpan(0, user + eof.Value)))
                    yield break;
                // Zero-XA retention has a separate native-header/canonical-frame
                // witness policy. Generic subset selection must not bypass it.
                if (user == 24 && !patch.Original.AsSpan(16, 8).ContainsAnyExcept((byte)0)) yield break;
            }
            var metadata = metadataPatches ?? [];
            if (!DicCombinedMetadata.TryCombine(metadata, source, out _)) yield break;
            uint baseline = crcScreen.Calculate(metadata), unchanged = crcScreen.Calculate([]);
            uint[] effects = source.Select(p => crcScreen.Calculate([p]) ^ unchanged).ToArray();
            // At most sixteen CRC-selected layouts; never enumerate all subsets.
            foreach (uint mask in Crc32PatchSolver.Solve(effects, baseline ^ expected))
            {
                if (mask == 0) continue;
                var selected = source.Where((_, n) => (mask & (1u << n)) != 0).ToArray();
                if (selected.Length < source.Count) yield return selected;
            }
        }
    }
}
