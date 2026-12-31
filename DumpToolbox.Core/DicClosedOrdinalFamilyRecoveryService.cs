using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Tests two complete source-order policies; only whole-image hashes prove a result.</summary>
public sealed partial class DicClosedOrdinalFamilyRecoveryService
{
    public Task<DicAmbiguousSourceRecoveryResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        string sourceDirectory, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() => RecoverAsync(inspection, sourceDirectory, progress, cancellationToken), cancellationToken);

    private static async Task<DicAmbiguousSourceRecoveryResult?> RecoverAsync(SkeletonInspectionResult inspection,
        string sourceDirectory, IProgress<string>? progress, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize is not (2048 or 2352) || inspection.SectorCount <= 0 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            !Directory.Exists(sourceDirectory) || !File.Exists(inspection.EffectiveSkeletonPath)) return null;

        string? work = null;
        try
        {
            var plans = BuildPlans(inspection, sourceDirectory, token);
            if (plans.Count is < 1 or > 2) return null;
            var importer = new DicLogImportService();
            bool primaryOnly = DicAmbiguousSourceRecoveryService.HasSupplementaryDescriptor(inspection) == false;
            var viable = new List<SourcePlan>();
            foreach (var plan in plans)
            {
                if (!CapturedPayloadAgrees(inspection, plan.Matches, token)) continue;
                var preview = await Preview(inspection, plan, primaryOnly, sourceDirectory, importer, token);
                if (preview.Update.Updated) viable.Add(plan);
            }
            if (viable.Count == 0) return null;
            progress?.Report($"ORDINAL FAMILY: Testing {viable.Count} complete reciprocal source-order policies before individual ambiguity limits; candidate names remain unverified.");
            string parent = Path.GetDirectoryName(Path.GetFullPath(inspection.EffectiveSkeletonPath))!;
            work = Path.Combine(parent, ".dic-closed-ordinal-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            var budget = new TrialBudget(); int index = 0;
            foreach (var plan in viable)
            {
                token.ThrowIfCancellationRequested();
                if (plan.Matches.Values.Any(m => !File.Exists(m.SourcePath) || new FileInfo(m.SourcePath).Length != m.Entry.DataLength) ||
                    !CapturedPayloadAgrees(inspection, plan.Matches, token)) return null;
                string baseline = Path.Combine(work, $"payload-{index++}.bin");
                var restored = await new SkeletonResurrectionService().ResurrectAsync(inspection, plan.Matches,
                    baseline, false, cancellationToken: token, deferEofRecovery: true);
                if (restored.MissingEntries != 0) return null;
                var current = inspection with { SkeletonPath = baseline, MaterializedSkeletonPath = null };
                var metadata = await Preview(current, plan, primaryOnly, sourceDirectory, importer, token);
                if (!metadata.Update.Updated) continue;
                var hashes = await new HashCalculationService().CalculateAsync(baseline,
                    new(Crc32: true, Md5: false, Sha1: false), cancellationToken: token);
                var screen = new ImageCrc32Patches(hashes.FileLength, Convert.ToUInt32(hashes.Hashes["CRC32"], 16));
                var footer = await new DicDonorImageService().PreviewCeQuadratFooterLayoutsAsync(current, baseline, cancellationToken: token);
                if (footer.Candidates.Count > 4) return null;
                var footers = new[] { new TrialContext("unchanged footer", []) }.Concat(footer.Candidates
                    .Where(f => f.Patches.Count > 0).Select(f => new TrialContext(f.Description, f.Patches)))
                    .DistinctBy(f => DicCombinedMetadata.CandidateFingerprint(f.Patches)).ToArray();
                var observed = SkeletonResurrectionService.PreviewEofSlackCandidates(current, plan.Matches, baseline, token);
                if (observed.Count > MaxEofContexts) return null;
                var eof = observed.Select(e => new TrialContext(e.Pattern, e.Patches))
                    .DistinctBy(e => DicCombinedMetadata.CandidateFingerprint(e.Patches)).ToArray();
                string? candidate = await TryJointAsync(current, baseline, metadata, footers, eof, screen, work, budget, token);
                if (candidate is null) continue;
                string accepted = Path.Combine(parent, ".dic-closed-family-verified-" + Guid.NewGuid().ToString("N") + ".bin");
                File.Move(candidate, accepted);
                progress?.Report($"ORDINAL FAMILY: {plan.Policy}, supported EOF/footer metadata and every supplied image hash verify ({budget.CrcTrials} CRC trials; {budget.Materialized} materialized candidate(s)).");
                return new(accepted, plan.Matches.ToDictionary(p => p.Key, p => p.Value with
                    { MatchMethod = "DIC whole-image hash-verified ambiguous source" }, StringComparer.OrdinalIgnoreCase), metadata.Update);
            }
            progress?.Report("ORDINAL FAMILY: No complete source-order/metadata/EOF policy matched every target hash; no identity was promoted.");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            progress?.Report("ORDINAL FAMILY: Candidate search declined: " + e.Message);
            return null;
        }
        finally
        {
            if (work is not null && Directory.Exists(work)) Directory.Delete(work, true);
        }
    }

    private static Task<DicJolietMetadataPreview> Preview(SkeletonInspectionResult inspection, SourcePlan plan,
        bool primaryOnly, string sourceDirectory, DicLogImportService importer, CancellationToken token)
        => primaryOnly ? Task.FromResult(new DicJolietMetadataPreview(new(true, plan.Matches.Count, 0, 0,
            "primary-only closed source-order candidate", []), [])) :
            importer.PreviewMatchedJolietNamesAsync(inspection, plan.Matches, sourceDirectory, true, token);

    internal static bool EveryTargetMatches(SkeletonInspectionResult inspection, HashCalculationResult hashes)
    {
        return hashes.FileLength == inspection.SectorCount * inspection.SectorSize &&
            !string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32) &&
            (!string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) || !string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) &&
            DicTargetVerification.MatchesHashes(inspection, hashes);
    }
}
