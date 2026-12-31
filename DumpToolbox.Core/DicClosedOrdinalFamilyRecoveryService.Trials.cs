namespace DumpToolbox.Core;

public sealed partial class DicClosedOrdinalFamilyRecoveryService
{
    internal const int MaxEofContexts = 128, MaxCrcTrials = 1280, MaxMaterialized = 8;
    internal const long MaxPatchBytes = 256L * 1024 * 1024;
    internal sealed record TrialContext(string Description, IReadOnlyList<ImageBytePatch> Patches);
    internal sealed class TrialBudget { public int CrcTrials, Materialized; }

    internal static async Task<string?> TryJointAsync(SkeletonInspectionResult inspection, string baseline,
        DicJolietMetadataPreview metadata, IReadOnlyList<TrialContext> footers, IReadOnlyList<TrialContext> eof,
        ImageCrc32Patches screen, string work, TrialBudget budget, CancellationToken token)
    {
        if (footers.Count is < 1 or > 5 || eof.Count is < 1 or > MaxEofContexts) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var footer in footers)
            foreach (var tail in eof)
            {
                token.ThrowIfCancellationRequested();
                if (!DicCombinedMetadata.TryCombine(metadata.Patches, footer.Patches, out var withFooter) ||
                    !DicCombinedMetadata.TryCombine(withFooter, tail.Patches, out var patches)) continue;
                if (patches.Sum(p => p.Original.LongLength + p.Replacement.LongLength) > MaxPatchBytes) return null;
                if (!PreservesCaptures(inspection, patches) || !seen.Add(DicCombinedMetadata.CandidateFingerprint(patches))) continue;
                if (budget.CrcTrials >= MaxCrcTrials) return null;
                budget.CrcTrials++;
                if (screen.Calculate(patches) != Convert.ToUInt32(inspection.ExpectedImageCrc32, 16)) continue;
                if (budget.Materialized >= MaxMaterialized) return null;
                budget.Materialized++;
                string candidate = Path.Combine(work, "candidate-" + Guid.NewGuid().ToString("N") + ".bin");
                await new DicLogImportService().MaterializeJolietPreviewAsync(baseline, candidate,
                    new(metadata.Update, patches), cancellationToken: token);
                var hashes = await new HashCalculationService().CalculateAsync(candidate,
                    new(Crc32: true, Md5: true, Sha1: true), cancellationToken: token);
                if (EveryTargetMatches(inspection, hashes)) return candidate;
            }
        return null;
    }

    internal static bool PreservesCaptures(SkeletonInspectionResult inspection, IReadOnlyList<ImageBytePatch> patches)
    {
        foreach (var patch in patches)
            for (long sector = patch.Offset / inspection.SectorSize;
                 sector <= (patch.Offset + patch.Replacement.LongLength - 1) / inspection.SectorSize; sector++)
            {
                long lba = inspection.BaseLba + sector;
                // A complete main-channel capture is immutable. A no-op patch
                // is harmless; inferred metadata may not replace captured bytes.
                if (inspection.DicExactMainInfoLbas?.Contains(lba) != true &&
                    inspection.DicExactRawSectorOverrides?.ContainsKey(lba) != true) continue;
                int start = checked((int)Math.Max(0, sector * inspection.SectorSize - patch.Offset));
                int end = checked((int)Math.Min(patch.Replacement.LongLength, (sector + 1) * inspection.SectorSize - patch.Offset));
                if (!patch.Original.AsSpan(start, end - start).SequenceEqual(patch.Replacement.AsSpan(start, end - start))) return false;
            }
        return true;
    }

    private static bool CapturedPayloadAgrees(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, CancellationToken token)
    {
        var captured = (inspection.DicExactRawSectorOverrides?.Keys ?? []).Concat(inspection.DicExactMainInfoLbas ?? new HashSet<long>()).ToHashSet();
        if (captured.Count == 0) return true;
        using var skeleton = File.OpenRead(inspection.EffectiveSkeletonPath);
        foreach (var match in matches.Values)
        {
            long first = match.Entry.ExtentLba, last = first + (match.Entry.DataLength + 2047) / 2048;
            var sectors = captured.Where(lba => lba >= first && lba < last).ToArray();
            if (sectors.Length == 0) continue;
            using var source = File.OpenRead(match.SourcePath);
            foreach (long lba in sectors)
            {
                token.ThrowIfCancellationRequested();
                byte[] frame;
                if (inspection.DicExactRawSectorOverrides?.TryGetValue(lba, out var exact) == true) frame = exact;
                else { frame = new byte[inspection.SectorSize]; skeleton.Position = (lba - inspection.BaseLba) * inspection.SectorSize; skeleton.ReadExactly(frame); }
                int user = inspection.SectorSize == 2048 ? 0 : frame.Length == 2352 && frame[15] == 1 ? 16 :
                    frame.Length == 2352 && frame[15] == 2 && (frame[18] & 32) == 0 && frame.AsSpan(16, 4).SequenceEqual(frame.AsSpan(20, 4)) ? 24 : -1;
                if (user < 0) return false;
                long offset = (lba - first) * 2048; int count = (int)Math.Min(2048, match.Entry.DataLength - offset);
                var payload = new byte[count]; source.Position = offset; source.ReadExactly(payload);
                if (!payload.AsSpan().SequenceEqual(frame.AsSpan(user, count))) return false;
            }
        }
        return true;
    }
}
