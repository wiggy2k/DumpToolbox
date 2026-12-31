namespace DumpToolbox.Core;

public sealed class DicPeriodicFillRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        var evidence = DicLogImportService.ReadFillEvidence(inspection, cancellationToken).ToDictionary(pair => pair.Key, pair => pair.Value);
        foreach (string log in (inspection.CompanionPaths ?? []).Where(p => p.EndsWith("_mainInfo.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(p)))
            foreach (var capture in DicRawErrorRecoveryService.ReadCaptures(log, cancellationToken))
            {
                int user = capture.Value[15] == 1 ? 16 : capture.Value[15] == 2 && (capture.Value[18] & 32) == 0 ? 24 : -1;
                if (user < 0) continue;
                var data = capture.Value.AsSpan(user, 2048).ToArray();
                // Complete raw captures identify the payload offset unambiguously;
                // prefer them over the older metadata-only dump interpretation.
                evidence[capture.Key] = (data, Enumerable.Repeat(true, 2048).ToArray());
            }
        var motifs = evidence.Where(pair => pair.Value.Known.Length == 2048 && pair.Value.Known.All(k => k) &&
                pair.Value.Data.Length == 2048 && pair.Value.Data[0] != pair.Value.Data[1] &&
                Enumerable.Range(0, 2048).All(k => pair.Value.Data[k] == pair.Value.Data[k % 2]))
            .GroupBy(pair => (pair.Value.Data[0], pair.Value.Data[1]))
            .Where(group => group.Count() >= 3).ToArray();
        if (motifs.Length != 1) return null;
        byte[] motif = [motifs[0].Key.Item1, motifs[0].Key.Item2];
        var anchors = motifs[0].Select(pair => pair.Key).ToArray();
        byte[] payload = Enumerable.Range(0, 2048).Select(k => motif[k % 2]).ToArray();
        return await DicFillRecovery.TryApplyAsync(inspection, imagePath, evidence, anchors, payload, progress, cancellationToken);
    }
}
