namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    // Easy CD Creator's 24-sector buffer retains earlier read bytes for sub-sector files. Medium files
    // have initialized sector padding; full-sized reads still update the history consumed by subsequent
    // small files.
    internal static IReadOnlyList<ImageBytePatch> PreviewContinuousReadSlack(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string imagePath, CancellationToken token, int smallFileThreshold = 2048)
    {
        const int bufferSize = 24 * 2048;
        if (smallFileThreshold is not (64 or 2048)) return [];
        var files = GetReadHistoryFiles(inspection, matches, imagePath, token);
        if (files.Length == 0) return [];
        var known = DicLogImportService.ReadFillEvidence(inspection, token);
        var buffer = new byte[bufferSize];
        var patches = new List<ImageBytePatch>();
        using var image = File.OpenRead(imagePath);
        foreach (var entry in files)
        {
            token.ThrowIfCancellationRequested();
            using (var source = File.OpenRead(matches[entry.Path].SourcePath))
            {
                if (source.Length != entry.DataLength) return [];
                long full = source.Length / bufferSize;
                int remainder = (int)(source.Length % bufferSize);
                if (full > 0) { source.Position = (full - 1) * bufferSize; source.ReadExactly(buffer); }
                if (remainder > 0) { source.Position = full * bufferSize; source.ReadExactly(buffer, 0, remainder); }
            }
            int eof = (int)(entry.DataLength % 2048);
            if (eof == 0) continue;
            long lba = entry.ExtentLba + entry.DataLength / 2048;
            if (inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
                inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true) continue;
            if (DicRebuildDifferenceAssessment.GetFileEndSlackOffset(inspection, lba) != eof) return [];
            long offset = (lba - inspection.BaseLba) * 2352;
            var original = new byte[2352]; image.Position = offset; image.ReadExactly(original);
            if (GetRawPayloadKind(original) != RawSectorPayloadKind.Mode2Form1) return [];
            var replacement = (byte[])original.Clone();
            if (entry.DataLength >= smallFileThreshold && entry.DataLength < bufferSize) replacement.AsSpan(24 + eof, 2048 - eof).Clear();
            else buffer.AsSpan((int)(entry.DataLength % bufferSize), 2048 - eof).CopyTo(replacement.AsSpan(24 + eof));
            if (known.TryGetValue(lba, out var capture))
                for (int n = eof; n < 2048; n++)
                    if (capture.Known[n] && capture.Data[n] != replacement[24 + n]) return [];
            RebuildForm1ProtectionFields(replacement, inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
            ApplyDicFinalSectorRecipes(inspection, lba, replacement);
            if (!original.AsSpan(0, 24 + eof).SequenceEqual(replacement.AsSpan(0, 24 + eof))) return [];
            if (!original.AsSpan().SequenceEqual(replacement)) patches.Add(new(offset, original, replacement));
        }
        return patches;
    }
}
