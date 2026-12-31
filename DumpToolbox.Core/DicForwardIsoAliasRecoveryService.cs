using static DumpToolbox.Core.DicJolietNativeNamespace;
using System.Globalization;
using System.Security.Cryptography;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One complete forward alias model with two bounded metadata policies; no default identity inference.</summary>
public sealed partial class DicForwardIsoAliasRecoveryService
{
    public Task<DicAmbiguousSourceRecoveryResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> baselineMatches, string sourceDirectory,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() => RecoverAsync(inspection, baselineMatches, sourceDirectory, progress, cancellationToken), cancellationToken);

    private static async Task<DicAmbiguousSourceRecoveryResult?> RecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> baselineMatches, string sourceDirectory, IProgress<string>? progress, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            inspection.SectorCount <= 19 || !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true || !Directory.Exists(sourceDirectory) ||
            !File.Exists(inspection.HashPath) || !File.Exists(inspection.EffectiveSkeletonPath)) return null;
        var ordinary = inspection.Entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 2) == 0).ToArray();
        // An unchanged complete literal namespace belongs to ordinary metadata
        // recovery. This cheap gate avoids reading unrelated source payloads.
        if (ordinary.Length < 2 || ordinary.All(e => baselineMatches.TryGetValue(e.Path, out var m) && IsActualLiteral(e, m, sourceDirectory))) return null;
        string? work = null;
        try
        {
            var native = ReadNative(inspection, token); if (native is null) { progress?.Report("FORWARD ALIAS: Complete logged primary/descriptor evidence did not validate."); return null; }
            var tree = EnumerateSource(sourceDirectory, token); if (tree is null) { progress?.Report("FORWARD ALIAS: Complete ordinary source namespace is unsupported."); return null; }
            var plan = BuildRecoveryPlan(native, tree, baselineMatches); if (plan is null) { progress?.Report("FORWARD ALIAS: No complete reciprocal forward candidate differs from current assignments."); return null; }
            var stamped = await ValidateAndStampSources(inspection, native, plan, token); if (stamped is null) { progress?.Report("FORWARD ALIAS: Ordinary source data disagrees with native hashes or captured bytes."); return null; }
            plan = plan with { Tree = stamped };
            string parent = Path.GetDirectoryName(Path.GetFullPath(inspection.EffectiveSkeletonPath))!;
            work = Path.Combine(parent, ".dic-forward-alias-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(work);
            string baseline = Path.Combine(work, "source-baseline.bin");
            progress?.Report($"FORWARD ALIAS: Complete native/ordinary namespace closes {plan.Matches.Count} files through {plan.Parents.Count} reciprocal folders; testing one unverified source model (metadata-role candidate: {plan.MetadataRoleCandidate}).");
            var restored = await new SkeletonResurrectionService().ResurrectAsync(inspection, plan.Matches, baseline, false,
                cancellationToken: token, deferEofRecovery: true);
            if (restored.MissingEntries != 0 || !BaselinePreservesKnown(native, baseline, token)) { progress?.Report("FORWARD ALIAS: Source baseline could not preserve all logged payload evidence."); return null; }
            var current = inspection with { SkeletonPath = baseline, MaterializedSkeletonPath = null };
            var importer = new DicLogImportService();
            var control = await importer.PreviewMatchedJolietNamesAsync(current, plan.Matches, sourceDirectory, true, token);
            if (!control.Update.Updated) { progress?.Report("FORWARD ALIAS: Public control metadata preview declined."); return null; }
            var observed = ReadNamespace(current, native, plan, control.Patches, token); if (observed is null) { progress?.Report("FORWARD ALIAS: Control metadata does not close native file records and source ancestry."); return null; }
            var allowed = AllowedMetadata(current, native, observed); if (allowed is null || !ValidateMetadataPatches(current, native, allowed, control.Patches)) { progress?.Report("FORWARD ALIAS: Descriptor-bounded metadata cells or protected byte guards declined."); return null; }
            var metadata = new List<DicJolietMetadataPreview> { control };
            if (JolietNamingRuleService.ResolveForInspection(current, out _, out _) is null)
            {
                var variation = new JolietNamingVariation(JolietRecordOrdering.CaseSensitiveUcs2Identifier,
                    JolietPathTableOrdering.CaseSensitiveUcs2Identifier, observed.Versions, JolietNameShortening.Preserve, false,
                    ReserveDirectorySectorTerminator: false, DirectoryAllocation: JolietDirectoryAllocation.ContiguousDepthFirst,
                    AllocateDirectoriesInRecordOrder: true);
                var candidate = await importer.PreviewMatchedJolietVariationAsync(current, plan.Matches, sourceDirectory, true, variation, token);
                if (candidate.Update.Updated && ValidateMetadataPatches(current, native, allowed, candidate.Patches) &&
                    DicCombinedMetadata.CandidateFingerprint(candidate.Patches) != DicCombinedMetadata.CandidateFingerprint(control.Patches))
                {
                    var after = ReadNamespace(current, native, plan, candidate.Patches, token);
                    if (after is not null && PreservesLogicalRecords(observed, after) && IsSensitiveDepthFirst(plan, observed, after)) metadata.Add(candidate);
                }
            }
            var crc = await new HashCalculationService().CalculateAsync(baseline, new(Crc32: true, Md5: false, Sha1: false), cancellationToken: token);
            var screen = new ImageCrc32Patches(crc.FileLength, Convert.ToUInt32(crc.Hashes["CRC32"], 16));
            var footer = await new DicDonorImageService().PreviewCeQuadratFooterLayoutsAsync(current, baseline, cancellationToken: token);
            if (footer.Candidates.Count > 4) return null;
            var footers = new[] { new DicClosedOrdinalFamilyRecoveryService.TrialContext("unchanged footer", []) }
                .Concat(footer.Candidates.Where(f => f.Patches.Count > 0).Select(f => new DicClosedOrdinalFamilyRecoveryService.TrialContext(f.Description, f.Patches)))
                .DistinctBy(f => DicCombinedMetadata.CandidateFingerprint(f.Patches)).ToArray();
            long retained = metadata.SelectMany(m => m.Patches).Concat(footers.SelectMany(f => f.Patches)).Distinct().Sum(p => p.Original.LongLength + p.Replacement.LongLength);
            string Field(int start, int length) => System.Text.Encoding.ASCII.GetString(native.Pvd, start, length).TrimEnd(' ', '\0');
            string system = Field(8, 32), app = Field(574, 128), preparer = Field(446, 128); var ruleSet = EofSlackRuleService.Load();
            var rules = EofSlackRuleService.FindMatches(ruleSet, system, app, preparer).Concat(EofSlackRuleService.FindFamilyHashTrialFallbacks(ruleSet, system, app, preparer))
                .DistinctBy(r => (r.DeltaSectors, r.BufferSectorCount, r.BufferSectorOffsetStep, r.TailBlockSize, r.MinimumFileLengthBytes, r.RequireSameFileSource)).ToArray();
            bool easyCreator = app.Contains("EASY CD CREATOR", StringComparison.OrdinalIgnoreCase) || preparer.Contains("EASY CD CREATOR", StringComparison.OrdinalIgnoreCase);
            if (retained + MaximumEofPatchBytes(rules, current.Entries.Where(e => !e.IsSpecial).ToArray(), easyCreator) > DicClosedOrdinalFamilyRecoveryService.MaxPatchBytes) return null;
            var eof = SkeletonResurrectionService.PreviewEofSlackCandidates(current, plan.Matches, baseline, token);
            if (eof.Count > 128) return null;
            var tails = eof.Select(e => new DicClosedOrdinalFamilyRecoveryService.TrialContext(e.Pattern, e.Patches))
                .DistinctBy(e => DicCombinedMetadata.CandidateFingerprint(e.Patches)).ToArray();
            var budget = new DicClosedOrdinalFamilyRecoveryService.TrialBudget();
            if (metadata.SelectMany(m => m.Patches).Concat(footers.SelectMany(f => f.Patches)).Concat(tails.SelectMany(t => t.Patches))
                .Distinct().Sum(p => p.Original.LongLength + p.Replacement.LongLength) > DicClosedOrdinalFamilyRecoveryService.MaxPatchBytes) return null;
            var screened = new HashSet<string>(StringComparer.Ordinal);
            progress?.Report($"FORWARD ALIAS: One source model; {metadata.Count} metadata contexts; {footers.Length} footer contexts; {tails.Length} existing EOF contexts. CRC screening precedes materialization.");
            foreach (var preview in metadata)
            {
                string? accepted = await TryMetadataContext(current, native, allowed, baseline, preview, footers, tails, screen, work, budget, screened, token);
                if (accepted is null) continue;
                // Reclose all fresh directories, files, payload digests and native
                // logged evidence before promoting a single candidate identity.
                progress?.Report("FORWARD ALIAS: Revalidating the complete ordinary source tree before acceptance.");
                var freshNative = ReadNative(inspection, token); var freshTree = EnumerateSource(sourceDirectory, token);
                var fresh = freshNative is null || freshTree is null ? null : BuildRecoveryPlan(freshNative, freshTree, baselineMatches);
                if (fresh is null || !SameNative(native, freshNative!) || await ValidateAndStampSources(inspection, freshNative!, fresh, token) is not SourceTree finalTree || !SamePlan(plan, fresh with { Tree = finalTree })) return null;
                token.ThrowIfCancellationRequested(); string output = Path.Combine(parent, ".dic-forward-verified-" + Guid.NewGuid().ToString("N") + ".bin"); File.Move(accepted, output);
                progress?.Report($"FORWARD ALIAS: Complete source model and bounded metadata/EOF policy match every supplied image size/hash ({budget.CrcTrials} CRC trials; {budget.Materialized} materialized candidate(s)); candidate identities verified.");
                return new(output, plan.Matches.ToDictionary(p => p.Key, p => p.Value with { MatchMethod = "DIC whole-image hash-verified ambiguous source" }, StringComparer.OrdinalIgnoreCase), preview.Update);
            }
            progress?.Report($"FORWARD ALIAS: No complete source/metadata policy matched every target hash ({budget.CrcTrials} CRC trials; {budget.Materialized} materialized candidate(s)); original identities remain unchanged.");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("FORWARD ALIAS: Candidate declined: " + e.Message); return null; }
        finally { if (work is not null && Directory.Exists(work)) Directory.Delete(work, true); }
    }

    private static bool SameNative(NativeEvidence a, NativeEvidence b) => a.Pvd.AsSpan().SequenceEqual(b.Pvd) && a.Svd.AsSpan().SequenceEqual(b.Svd) &&
        a.Directories.SequenceEqual(b.Directories) && a.Files.Count == b.Files.Count && a.Files.Zip(b.Files).All(p => p.First.Path == p.Second.Path && p.First.Record.AsSpan().SequenceEqual(p.Second.Record)) &&
        a.Known.Count == b.Known.Count && a.Known.All(p => b.Known.TryGetValue(p.Key, out var value) && p.Value.Data.AsSpan().SequenceEqual(value.Data) && p.Value.Known.AsSpan().SequenceEqual(value.Known));

    private static bool IsActualLiteral(SkeletonContentEntry entry, SkeletonSourceMatch match, string sourceDirectory)
    {
        if (match.IsXa || match.SourceImageLba is not null || match.SourceImageExtents is { Count: > 0 } || match.GeneratedPayload is not null ||
            match.SourceRelativePath is null || entry.RecordingTime is null || match.Entry.ExtentLba != entry.ExtentLba || match.Entry.DataLength != entry.DataLength) return false;
        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory)) + Path.DirectorySeparatorChar;
            var file = new FileInfo(match.SourcePath);
            if (!file.Exists || !file.FullName.StartsWith(root, StringComparison.OrdinalIgnoreCase) || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                file.Length != entry.DataLength || file.LastWriteTimeUtc != entry.RecordingTime.Value.UtcDateTime) return false;
            string actual = DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sourceDirectory, file.FullName)).Replace('\\', '/');
            return actual.Equals(match.SourceRelativePath, StringComparison.Ordinal) && actual.Equals(Normalize(entry.IsoOriginalPath ?? entry.Path), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static bool BaselinePreservesKnown(NativeEvidence native, string path, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        foreach (var evidence in native.Known)
        {
            token.ThrowIfCancellationRequested(); if (evidence.Key < 0 || evidence.Key * 2352 + 2352 > input.Length) return false;
            var frame = new byte[2352]; input.Position = evidence.Key * 2352; input.ReadExactly(frame);
            int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame); if (user < 0) return false;
            for (int n = 0; n < 2048; n++) if (evidence.Value.Known[n] && evidence.Value.Data[n] != frame[user + n]) return false;
        }
        return true;
    }

    private static async Task<SourceTree?> ValidateAndStampSources(SkeletonInspectionResult inspection, NativeEvidence native, SourcePlan plan, CancellationToken token)
    {
        var stamped = new List<SourceFile>(); var byActual = plan.Tree.Files.ToDictionary(f => f.Actual, StringComparer.OrdinalIgnoreCase);
        foreach (var match in plan.Matches.Values)
        {
            token.ThrowIfCancellationRequested(); var source = byActual[match.SourcePath];
            int sourceBufferSize = (int)Math.Min(1024 * 1024L, Math.Max(4096L, source.Length));
            using var input = new FileStream(source.Actual, FileMode.Open, FileAccess.Read,
                FileShare.Read, sourceBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            string digest = Convert.ToHexString(await SHA256.HashDataAsync(input, token));
            if (!string.IsNullOrWhiteSpace(match.Entry.Sha1) && !match.Entry.Sha1WasInferredFromZeroLength)
            { input.Position = 0; if (!Convert.ToHexString(await SHA1.HashDataAsync(input, token)).Equals(match.Entry.Sha1, StringComparison.OrdinalIgnoreCase)) return null; }
            foreach (var evidence in native.Known.Where(k => k.Key >= match.Entry.ExtentLba && k.Key < match.Entry.ExtentLba + (match.Entry.DataLength + 2047) / 2048))
            {
                long offset = (evidence.Key - match.Entry.ExtentLba) * 2048; int count = (int)Math.Min(2048, match.Entry.DataLength - offset);
                var bytes = new byte[count]; input.Position = offset; input.ReadExactly(bytes);
                for (int n = 0; n < count; n++) if (evidence.Value.Known[n] && bytes[n] != evidence.Value.Data[n]) return null;
            }
            foreach (var capture in inspection.DicExactRawSectorOverrides ?? new Dictionary<long, byte[]>())
            {
                long offset = (capture.Key - match.Entry.ExtentLba) * 2048; if (offset < 0 || offset >= match.Entry.DataLength) continue;
                int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(capture.Value); if (user < 0) return null;
                int count = (int)Math.Min(2048, match.Entry.DataLength - offset); var bytes = new byte[count]; input.Position = offset; input.ReadExactly(bytes);
                if (!bytes.AsSpan().SequenceEqual(capture.Value.AsSpan(user, count))) return null;
            }
            foreach (long lba in inspection.DicExactMainInfoLbas ?? new HashSet<long>())
            {
                long offset = (lba - match.Entry.ExtentLba) * 2048; if (offset < 0 || offset >= match.Entry.DataLength) continue;
                using var captured = File.OpenRead(inspection.EffectiveSkeletonPath); var frame = new byte[2352]; captured.Position = lba * 2352; captured.ReadExactly(frame);
                int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame); if (user < 0) return null;
                int count = (int)Math.Min(2048, match.Entry.DataLength - offset); var bytes = new byte[count]; input.Position = offset; input.ReadExactly(bytes);
                if (!bytes.AsSpan().SequenceEqual(frame.AsSpan(user, count))) return null;
            }
            var now = new FileInfo(source.Actual); if (!now.Exists || now.Length != source.Length || now.LastWriteTimeUtc != source.Time.UtcDateTime || (now.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            stamped.Add(source with { Digest = digest });
        }
        return plan.Tree with { Files = stamped.OrderBy(f => f.Relative, StringComparer.Ordinal).ToArray() };
    }

    private static async Task<string?> TryMetadataContext(SkeletonInspectionResult inspection, NativeEvidence native, IReadOnlySet<long> metadataCells, string baseline, DicJolietMetadataPreview metadata,
        IReadOnlyList<DicClosedOrdinalFamilyRecoveryService.TrialContext> footers, IReadOnlyList<DicClosedOrdinalFamilyRecoveryService.TrialContext> eof,
        ImageCrc32Patches screen, string work, DicClosedOrdinalFamilyRecoveryService.TrialBudget budget, HashSet<string> screened, CancellationToken token)
    {
        // The shared bounded composer retains all supplied target hash gates. The
        // forward route has its stricter two-materialization invocation ceiling.
        foreach (var footer in footers)
            foreach (var tail in eof)
            {
                if (budget.Materialized >= 2 || budget.CrcTrials >= 1280) return null;
                if (!ContextsAvoidMetadata(footer.Patches.Concat(tail.Patches).ToArray(), metadataCells, native.Primary, native.Descriptors)) continue;
                if (!DicCombinedMetadata.TryCombine(metadata.Patches, footer.Patches, out var withFooter) ||
                    !DicCombinedMetadata.TryCombine(withFooter, tail.Patches, out var combined) || !PreservesKnown(native, combined) ||
                    combined.Any(p => UnsupportedRawRecipes(inspection).Contains(p.Offset / 2352) && !p.Original.AsSpan().SequenceEqual(p.Replacement)) ||
                    !screened.Add(DicCombinedMetadata.CandidateFingerprint(combined))) continue;
                var empty = new DicClosedOrdinalFamilyRecoveryService.TrialContext("combined context", []);
                var result = await DicClosedOrdinalFamilyRecoveryService.TryJointAsync(inspection, baseline, new(metadata.Update, combined), [empty], [empty], screen, work, budget, token);
                if (result is not null) return result;
            }
        return null;
    }

    private static bool PreservesKnown(NativeEvidence native, IReadOnlyList<ImageBytePatch> patches) =>
        PreservesContextBytes(patches, native.Known, native.Files.Select(f => (f.Extent, f.Length)).ToArray());
}
