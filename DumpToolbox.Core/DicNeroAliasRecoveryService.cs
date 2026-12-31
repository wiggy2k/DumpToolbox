using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>Tests bounded Nero and generic naming models, never factorial file assignments.</summary>
public sealed class DicNeroAliasRecoveryService
{
    public async Task<DicAmbiguousSourceRecoveryResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory,
        IProgress<string>? progress = null, CancellationToken token = default, bool allowClosedUnanchoredFamilies = true)
    {
        if (string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        var neroPlans = SkeletonResurrectionService.BuildNeroAliasPlans(inspection, matches, sourceDirectory, token);
        var plans = neroPlans
            .Concat(SkeletonResurrectionService.BuildNeroPunctuationAliasPlans(inspection, matches, sourceDirectory, token, neroPlans))
            .Concat(SkeletonResurrectionService.BuildGenericNamingPlans(inspection, matches, sourceDirectory, token))
            .Concat(SkeletonResurrectionService.BuildPlainNumericAliasPlans(inspection, matches, sourceDirectory, token,
                allowClosedUnanchoredFamilies, allowClosedUnanchoredFamilies ? progress : null, includeEmptyFiles: true))
            // A closed alias family does not establish that unrelated required
            // files are present. An incomplete plan cannot pass whole-image
            // verification; leave it to the remaining source recovery stages.
            .Where(plan => SkeletonResurrectionService.CountMissingRequired(inspection, plan) == 0).ToArray();
        if (plans.Length == 0) return null;
        progress?.Report($"NAMING CANDIDATES: Testing {plans.Length} complete allocator model(s), retaining Nero and generic encoded-prefix, directory-offset and IMAPI alternatives; no source identities are saved without every original image hash matching.");
        string parent = Path.GetDirectoryName(Path.GetFullPath(inspection.EffectiveSkeletonPath))!;
        string work = Path.Combine(parent, ".dic-naming-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(work);
        var importer = new DicLogImportService(); var rebuilder = new SkeletonResurrectionService();
        try
        {
            int attempt = 0;
            foreach (var plan in plans)
            {
                token.ThrowIfCancellationRequested();
                string skeleton = Path.Combine(work, "skeleton.bin"), output = Path.Combine(work, "candidate.bin");
                File.Copy(inspection.SkeletonPath, skeleton, true); var trial = inspection with { SkeletonPath = skeleton, MaterializedSkeletonPath = null };
                var update = await importer.ApplyMatchedJolietNamesAsync(trial, plan, sourceDirectory, true, cancellationToken: token);
                await rebuilder.ResurrectAsync(trial, plan, output, false, cancellationToken: token);
                if (++attempt % 4 == 0) progress?.Report($"NAMING CANDIDATES: Tested {attempt} bounded allocator/metadata candidates.");
                var hashes = await new HashCalculationService().CalculateAsync(output, new(), cancellationToken: token);
                bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
                bool FullMatch() => hashes.FileLength == inspection.SectorCount * inspection.SectorSize &&
                    Match("CRC32", inspection.ExpectedImageCrc32) && Match("MD5", inspection.ExpectedImageMd5) && Match("SHA-1", inspection.ExpectedImageSha1);
                if (!FullMatch() && plan.Values.Any(m => m.MatchMethod == SkeletonResurrectionService.GenericNamingCandidate + ": complete plain numeric collision rank"))
                {
                    // Source identity and supplementary placement can both be
                    // ambiguous. Keep the entire plan isolated while the app's
                    // existing bounded recovery stages test the combination.
                    progress?.Report("NAMING COMBINATION: Testing supported app recovery with the complete plain-number allocator; source identities remain unverified.");
                    var combined = await new DicRebuildRecoveryService().TryRecoverAsync(trial,
                        new(output, plan.Count, 0, hashes.FileLength), plan, sourceDirectory, update, true, hashes, progress, cancellationToken: token);
                    if (combined == true) hashes = await new HashCalculationService().CalculateAsync(output, new(), cancellationToken: token);
                }
                if (!FullMatch()) continue;
                foreach (string key in plan.Keys.ToArray())
                    if (plan[key].MatchMethod is "Nero primary-name allocator candidate" or "Nero required NRI file-reference candidate" or SkeletonResurrectionService.NeroTargetExtentAliasCandidate ||
                        plan[key].MatchMethod.StartsWith(SkeletonResurrectionService.GenericNamingCandidate, StringComparison.Ordinal))
                        plan[key] = plan[key] with { MatchMethod = "DIC whole-image hash-verified ambiguous source" };
                string verified = Path.Combine(parent, ".dic-naming-" + Guid.NewGuid().ToString("N") + ".verified.bin");
                token.ThrowIfCancellationRequested();
                File.Move(output, verified); progress?.Report("NAMING CANDIDATES: Complete filename allocator and payload placement match every supplied original image hash.");
                return new(verified, plan, update);
            }
            return null;
        }
        finally
        {
            // This directory is freshly created above and contains only our candidates.
            foreach (string file in Directory.GetFiles(work)) File.Delete(file);
            Directory.Delete(work);
        }
    }
}
