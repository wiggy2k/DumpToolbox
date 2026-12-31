namespace DumpToolbox.Core;

public sealed record DicAmbiguousSourceRecoveryResult(
    string VerifiedImagePath, IReadOnlyDictionary<string, SkeletonSourceMatch> Matches,
    DicJolietNameUpdateResult JolietUpdate);

/// <summary>Resolves bounded source ambiguities using the original whole-image hashes.</summary>
public sealed partial class DicAmbiguousSourceRecoveryService
{
    private const int MaxOptionsPerDirectory = 4096;
    private sealed record Option(Dictionary<string, SkeletonSourceMatch> Matches, IReadOnlyList<ImageBytePatch> Patches, uint Delta);

    public Task<DicAmbiguousSourceRecoveryResult?> TryRecoverAsync(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, bool forceJolietNames = false, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() => RecoverAsync(inspection, matches, sourceDirectory, forceJolietNames, progress, cancellationToken), cancellationToken);

    private static async Task<DicAmbiguousSourceRecoveryResult?> RecoverAsync(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, bool forceJolietNames, IProgress<string>? progress, CancellationToken token)
    {
        var jolietOnly = await new DicCdImageJolietOnlyRecoveryService().TryRecoverAsync(
            inspection, sourceDirectory, progress, token);
        if (jolietOnly is not null) return jolietOnly;
        // Complete ordinal families can exceed the individual-file search cap,
        // including saved states whose earlier ordinal claims matched every file.
        var family = await new DicClosedOrdinalFamilyRecoveryService().TryRecoverAsync(
            inspection, sourceDirectory, progress, token);
        if (family is not null) return family;
        var forward = await new DicForwardIsoAliasRecoveryService().TryRecoverAsync(
            inspection, matches, sourceDirectory, progress, token);
        if (forward is not null) return forward;
        var originalMatches = matches;
        // Saved progress from older scans may omit identity-only zero-byte matches.
        // Recover those from the ordinary source tree before deciding whether a
        // Windows spelling search is needed; no candidate is saved until verified.
        var zeroEntries = inspection.Entries.Where(entry => entry.CanRestore && entry.IsEmpty &&
            entry.DataLength == 0 && entry.SpecialKind == SkeletonSpecialKind.None &&
            (entry.IsoFileFlags & 0x04) == 0 && !matches.ContainsKey(entry.Path)).ToArray();
        if (zeroEntries.Length > 0 && Directory.Exists(sourceDirectory))
        {
            var zeroFiles = Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories)
                .Where(path => new FileInfo(path).Length == 0)
                .Select(path => (Path: path, Relative: "/" + Normalize(Path.GetRelativePath(sourceDirectory, path)))).ToArray();
            var enriched = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zeroEntries)
            {
                string? relative = DicLogImportService.TryResolveZeroLengthJolietPath(entry.IsoOriginalPath ?? entry.Path,
                    inspection.Entries, enriched, zeroFiles.Select(file => file.Relative).ToArray());
                if (relative is null) continue;
                var file = zeroFiles.Single(file => file.Relative == relative);
                enriched[entry.Path] = new(entry, file.Path, string.Empty, false,
                    "Same-directory unique zero-byte source identity + proven Joliet parent", file.Relative.TrimStart('/'));
            }
            matches = enriched;
        }
        var equivalentIdentities = await new DicEquivalentSourceIdentityRecoveryService().TryRecoverAsync(
            inspection, matches, sourceDirectory, progress, token);
        if (equivalentIdentities is not null) return equivalentIdentities;
        var uncertain = matches.Values.Where(m => NeedsIdentitySearch(m, token))
            .Select(m => m.Entry.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A residual alias can consume the source of an earlier literal match.
        // Include competing owners in the same hash-verified assignment rather
        // than testing a change that leaves two entries claiming one payload.
        bool expanded;
        do
        {
            expanded = false;
            foreach (var match in matches.Values.Where(m => uncertain.Contains(m.Entry.Path)).ToArray())
            {
                string parent = Path.GetDirectoryName(match.SourcePath)!;
                string leaf = Leaf(Normalize(match.Entry.IsoOriginalPath ?? match.Entry.Path));
                foreach (var owner in matches.Values.Where(m => !uncertain.Contains(m.Entry.Path) &&
                             Path.GetDirectoryName(m.SourcePath)!.Equals(parent, StringComparison.OrdinalIgnoreCase) &&
                             m.Entry.DataLength == match.Entry.DataLength))
                    if (CompatibleLeaf(Path.GetFileName(owner.SourcePath), leaf))
                        expanded |= uncertain.Add(owner.Entry.Path);
            }
        } while (expanded);
        var missing = inspection.Entries.Where(e => e.RequiresSource && !matches.ContainsKey(e.Path) ||
            uncertain.Contains(e.Path)).ToArray();
        if (inspection.SourceKind == SkeletonSourceKind.DiscImageCreator)
        {
            var nero = await new DicNeroAliasRecoveryService().TryRecoverAsync(inspection, matches, sourceDirectory, progress, token);
            if (nero is not null) return nero;
        }
        bool primaryOnly = HasSupplementaryDescriptor(inspection) == false;
        // Filename spellings removed by Windows remain ambiguous even when every
        // payload is matched. Do not gate the metadata search on missing bytes.
        if (missing.Length == 0 && (primaryOnly ||
            !matches.Values.Any(m => (m.Entry.IsoOriginalPath ?? m.Entry.Path).EndsWith('.') &&
                !string.IsNullOrEmpty(m.SourceRelativePath) && !m.SourceRelativePath.EndsWith('.')) &&
            !Directory.EnumerateDirectories(sourceDirectory, "*", SearchOption.AllDirectories)
                .Any(path => Path.GetFileName(path).Length == 63))) return null;
        if (missing.Length > 32 || missing.Any(e => !e.CanRestore || e.SpecialKind != SkeletonSpecialKind.None ||
                e.DataLength <= 0 || (e.DataLength > 16L * 1024 * 1024 &&
                    (!matches.TryGetValue(e.Path, out var equivalent) ||
                     equivalent.MatchMethod != SkeletonResurrectionService.EquivalentDicPayloadMatchMethod)) || e.ContainsMode2Form2 ||
                e.Extents is { Count: > 1 } || (e.IsoFileFlags & 0x84) != 0) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint expectedCrc) ||
            (string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)))
        {
            progress?.Report("AMBIGUITY: This search requires CRC32 plus MD5/SHA-1 and at most 32 small ordinary Form-1 files. Unproven matches were left unresolved.");
            return null;
        }

        var parentEvidence = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in matches.Values.Where(m => !string.IsNullOrWhiteSpace(m.SourceRelativePath)))
        {
            string[] primary = Normalize(match.Entry.IsoOriginalPath ?? match.Entry.Path).Split('/');
            string[] source = Normalize(match.SourceRelativePath!).Split('/');
            if (primary.Length != source.Length) continue;
            for (int depth = 1; depth < primary.Length; depth++)
            {
                string parent = string.Join('/', primary.Take(depth));
                if (!parentEvidence.TryGetValue(parent, out var paths)) parentEvidence[parent] = paths = new(StringComparer.OrdinalIgnoreCase);
                paths.Add(string.Join('/', source.Take(depth)));
            }
        }
        var used = matches.Values.Where(m => !uncertain.Contains(m.Entry.Path))
            .Select(m => Path.GetFullPath(m.SourcePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories)
            .Where(p => !used.Contains(Path.GetFullPath(p))).Select(p => new FileInfo(p)).ToArray();
        var candidates = new Dictionary<string, SkeletonSourceMatch[]>();
        foreach (var entry in missing)
        {
            token.ThrowIfCancellationRequested();
            string primary = Normalize(entry.IsoOriginalPath ?? entry.Path), parent = Parent(primary);
            if (!parentEvidence.TryGetValue(parent, out var sourceParents))
            {
                sourceParents = files.Select(f => Parent(Normalize(Path.GetRelativePath(sourceDirectory, f.FullName))))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(p => SkeletonResurrectionService.DonorJolietPathProjectsToIsoPath(p + "/__proof__", parent + "/__proof__"))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            if (sourceParents.Count != 1)
            {
                progress?.Report($"AMBIGUITY: No unique source parent is proven for {entry.Path}."); return null;
            }
            string sourceParent = sourceParents.Single();
            var compatible = files.Where(f => f.Length == entry.DataLength).Select(f => (File: f,
                Relative: Normalize(Path.GetRelativePath(sourceDirectory, f.FullName))))
                .Where(f => Parent(f.Relative).Equals(sourceParent, StringComparison.OrdinalIgnoreCase) &&
                    (DicLogImportService.SourceJolietPathMatchesPrimaryEntry("/" + Leaf(f.Relative), "/" + Leaf(primary)) ||
                     SkeletonResurrectionService.DonorJolietPathMatchesIsoCollisionAlias(Leaf(f.Relative), Leaf(primary)) ||
                     SkeletonResurrectionService.HashTrialHexTildeLeafCompatible(Leaf(f.Relative), Leaf(primary)) ||
                     SkeletonResurrectionService.OpaqueHashedPayloadLeafCompatible(Leaf(f.Relative), Leaf(primary)) &&
                        matches.TryGetValue(entry.Path, out var equivalent) && equivalent.MatchMethod == SkeletonResurrectionService.EquivalentDicPayloadMatchMethod ||
                     ((entry.IsoFileFlags & 1) != 0 && Leaf(primary).Length == 4 && Leaf(primary).StartsWith('.') &&
                        Leaf(f.Relative).StartsWith(Leaf(primary), StringComparison.OrdinalIgnoreCase))))
                .Select(f => new SkeletonSourceMatch(entry, f.File.FullName, string.Empty, false,
                    "DIC whole-image hash ambiguity candidate", f.Relative)).ToArray();
            if (compatible.Length == 0) { progress?.Report($"AMBIGUITY: No compatible source is available for {entry.Path}."); return null; }
            candidates[entry.Path] = compatible;
        }

        var groups = new List<List<Dictionary<string, SkeletonSourceMatch>>>();
        foreach (var directory in missing.GroupBy(e => Parent(Normalize(e.IsoOriginalPath ?? e.Path))))
        {
            var choices = EnumerateAssignments(directory.Select(e => e.Path).ToArray(), candidates, MaxOptionsPerDirectory, token);
            if (choices is null || choices.Count == 0)
            {
                progress?.Report("AMBIGUITY: Source assignments exceed the bounded search or cannot form a one-to-one mapping."); return null;
            }
            groups.Add(choices);
        }
        progress?.Report(missing.Length == 0
            ? "AMBIGUITY: All payloads are matched; testing Windows-trimmed Joliet spellings against every original hash."
            : $"AMBIGUITY: Testing {missing.Length} files in {groups.Count} independent source directories; " +
            string.Join(" × ", groups.Select(g => g.Count)) + " possible assignments. No source match will be accepted without full hash verification.");

        string prefix = Path.Combine(Path.GetDirectoryName(inspection.SkeletonPath)!, ".dic-ambiguity-" + Guid.NewGuid().ToString("N"));
        string baseline = prefix + ".baseline", candidate = prefix + ".candidate";
        bool keepCandidate = false;
        try
        {
            var basis = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups) foreach (var pair in group[0]) basis[pair.Key] = pair.Value;
            var extractionNames = primaryOnly ? [new Dictionary<string, SkeletonSourceMatch>()] : ExtractionNameAlternatives(basis, sourceDirectory, token);
            if (extractionNames is null)
            {
                progress?.Report("AMBIGUITY: Windows-trimmed name alternatives exceed the bounded search."); return null;
            }
            var geometryNames = FilterNamesByLoggedPathTableSize(inspection, basis, extractionNames, sourceDirectory);
            if (geometryNames.Count > 0 && geometryNames.Count < extractionNames.Count)
            {
                var restored = geometryNames[0];
                // Each option must explicitly undo names restored in the baseline
                // when a different geometry-compatible spelling is selected.
                var changedKeys = geometryNames.SelectMany(choice => choice.Keys).Distinct().ToArray();
                foreach (var choice in geometryNames)
                    foreach (string key in changedKeys)
                        choice.TryAdd(key, basis[key]);
                foreach (var group in groups)
                    foreach (var assignment in group)
                        foreach (var key in assignment.Keys.ToArray())
                            if (restored.TryGetValue(key, out var name) && assignment[key].SourceRelativePath is string relative)
                                assignment[key] = assignment[key] with
                                { SourceRelativePath = Parent(Normalize(name.SourceRelativePath!)) + "/" + Leaf(Normalize(relative)) };
                foreach (var pair in restored) basis[pair.Key] = pair.Value;
                extractionNames = geometryNames.Count == 1 ? [new(StringComparer.OrdinalIgnoreCase)] : geometryNames;
                progress?.Report($"AMBIGUITY: The original SVD path-table byte length reduces Windows-trimmed name combinations to {geometryNames.Count}.");
            }
            if (extractionNames.Count > 1)
            {
                groups.Add(extractionNames);
                progress?.Report($"AMBIGUITY: Also testing {extractionNames.Count} combinations of Windows-trimmed trailing dots and 64-character directory spaces.");
            }
            var importer = new DicLogImportService();
            if (groups.All(g => g.Count == 1) && extractionNames.Count == 1 && extractionNames[0].Count == 0 &&
                IsUnchangedTrustedAssignment(originalMatches, basis, primaryOnly, forceJolietNames))
            {
                progress?.Report("AMBIGUITY: The sole assignment preserves the already trusted source/name mapping. Skipping a duplicate verification image; normal rebuild and final hash verification remain required.");
                return null;
            }
            progress?.Report("AMBIGUITY: Building one payload baseline; EOF recipes are deferred until assignment CRC screening.");
            using var jointLease = TryJointSourceLease(inspection, sourceDirectory, missing.Length,
                groups.Aggregate(1L, (n, g) => Math.Min(17, n * g.Count)), token);
            await new SkeletonResurrectionService().ResurrectAsync(inspection, basis, baseline, false,
                cancellationToken: token, deferEofRecovery: true);
            if (new FileInfo(baseline).Length != checked(inspection.SectorCount * inspection.SectorSize)) return null;
            var baselineInspection = inspection with { SkeletonPath = baseline, MaterializedSkeletonPath = null };
            // Speculative names are confined to the disposable baseline until every target hash matches.
            var update = primaryOnly
                ? new DicJolietNameUpdateResult(false, 0, 0, 0, "ISO9660-only payload assignments", [])
                : await importer.ApplyMatchedJolietNamesAsync(baselineInspection, basis, sourceDirectory, true, token);
            if (!primaryOnly && !update.Updated) { progress?.Report("AMBIGUITY: A complete Joliet tree could not be generated safely."); return null; }
            var hashes = await new HashCalculationService().CalculateAsync(baseline,
                new HashCalculationOptions(Crc32: true, Md5: false, Sha1: false), cancellationToken: token);
            uint baselineCrc = Convert.ToUInt32(hashes.Hashes["CRC32"], 16);
            var testedByteCandidates = new HashSet<string>(StringComparer.Ordinal);
            if (baselineCrc == expectedCrc)
            {
                testedByteCandidates.Add(DicCombinedMetadata.CandidateFingerprint([]));
                var strong = await new HashCalculationService().CalculateAsync(baseline,
                    new HashCalculationOptions(Crc32: false, Md5: !string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5),
                        Sha1: !string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)), cancellationToken: token);
                if (MatchesHash(strong, "MD5", inspection.ExpectedImageMd5) && MatchesHash(strong, "SHA-1", inspection.ExpectedImageSha1))
                {
                    foreach (string key in basis.Keys.ToArray())
                        if (missing.Any(e => e.Path == key) || !originalMatches.TryGetValue(key, out var old) ||
                            !string.Equals(old.SourceRelativePath, basis[key].SourceRelativePath, StringComparison.Ordinal))
                            basis[key] = basis[key] with { MatchMethod = "DIC whole-image hash-verified ambiguous source" };
                    File.Move(baseline, candidate, true); keepCandidate = true;
                    progress?.Report("AMBIGUITY: Initial assignment baseline matches every target hash; no additional candidate copies or assignment previews are needed.");
                    return new(candidate, basis, update);
                }
            }
            var crc = new ImageCrc32Patches(new FileInfo(baseline).Length, baselineCrc);
            var rawContexts = BuildRawContexts(
                DicRawErrorRecoveryService.PreviewCapturedSectorPatches(baselineInspection, baseline, token),
                DicRawErrorRecoveryService.PreviewLoggedZeroBodyPatches(baselineInspection, baseline, token));
            var rawDeltas = rawContexts.Select(raw =>
                (raw.Pattern, raw.Patches, Delta: baselineCrc ^ crc.Calculate(raw.Patches),
                    Inspection: ProtectRawContext(baselineInspection, raw.Patches))).ToArray();
            if (rawContexts.Count > 1)
                progress?.Report($"AMBIGUITY: Including {rawContexts.Count} bounded raw-sector contexts before assignment and metadata CRC screening; only every supplied image hash can accept one.");
            var footerPreviews = await new DicDonorImageService().PreviewCeQuadratFooterLayoutsAsync(baselineInspection, baseline, cancellationToken: token);
            if (footerPreviews.Eligible) progress?.Report("AMBIGUITY: CeQuadrat/WinOnCD detected; applicable footer layouts will be tested together with source assignments and Joliet names.");
            var optionGroups = new List<List<Option>>();
            var systemAreaPreviews = DicKnownSystemAreaRecoveryService.Preview(baselineInspection, baseline, token);
            var eofPreviews = SkeletonResurrectionService.PreviewEofSlackCandidates(baselineInspection, basis, baseline, token);
            systemAreaPreviews = systemAreaPreviews.SelectMany(system => eofPreviews.Select(eof =>
                DicCombinedMetadata.TryCombine(system.Patches, eof.Patches, out var combined)
                    ? (Pattern: system.Pattern + "; " + eof.Pattern, Patches: combined) : default))
                .Where(p => p.Patches is not null).ToArray();
            var occupied = new HashSet<long>();
            bool independentGeometry = true;
            long patchBytes = rawContexts.SelectMany(raw => raw.Patches).Distinct()
                .Sum(patch => patch.Original.LongLength + patch.Replacement.LongLength);
            var payloadCache = new Dictionary<(string Entry, string Source), IReadOnlyList<ImageBytePatch>>();
            foreach (var group in groups)
            {
                var options = new List<Option>();
                var groupSectors = new HashSet<long>();
                for (int index = 0; index < group.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var assigned = new Dictionary<string, SkeletonSourceMatch>(basis, StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in group[index]) assigned[pair.Key] = pair.Value;
                    var preview = primaryOnly ? new DicJolietMetadataPreview(update with { Updated = true }, [])
                        : await importer.PreviewMatchedJolietNamesAsync(baselineInspection, assigned, sourceDirectory, true, token);
                    if (!preview.Update.Updated) continue;
                    var payloadPatches = new List<ImageBytePatch>();
                    foreach (var match in group[index].Values)
                    {
                        if (basis.TryGetValue(match.Entry.Path, out var baselineMatch) &&
                            baselineMatch.SourcePath.Equals(match.SourcePath, StringComparison.OrdinalIgnoreCase)) continue;
                        var key = (match.Entry.Path, match.SourcePath);
                        if (!payloadCache.TryGetValue(key, out var cached))
                        {
                            cached = PayloadPatches(baselineInspection, [match], token);
                            payloadCache[key] = cached;
                            patchBytes += cached.Sum(p => p.Original.LongLength + p.Replacement.LongLength);
                        }
                        payloadPatches.AddRange(cached);
                    }
                    var patches = preview.Patches.Concat(payloadPatches).ToArray();
                    patchBytes += preview.Patches.Sum(p => p.Original.LongLength + p.Replacement.LongLength);
                    if (patchBytes > 256L * 1024 * 1024)
                    {
                        progress?.Report("AMBIGUITY: Metadata/payload variants exceed the memory limit. Sources remain unresolved."); return null;
                    }
                    uint delta = baselineCrc ^ crc.Calculate(patches);
                    foreach (var patch in patches) groupSectors.Add(patch.Offset);
                    options.Add(new(group[index], patches, delta));
                    if (index % 16 == 0) progress?.Report($"AMBIGUITY: Prepared {index + 1}/{group.Count} metadata and payload variants for directory {optionGroups.Count + 1}/{groups.Count}.");
                }
                if (options.Count == 0 || groupSectors.Overlaps(occupied))
                {
                    progress?.Report("AMBIGUITY: Assignments change shared filesystem geometry; trying bounded complete metadata candidates instead.");
                    independentGeometry = false; break;
                }
                occupied.UnionWith(groupSectors);
                optionGroups.Add(options);
            }
            if (independentGeometry)
            {
                if (footerPreviews.Eligible)
                {
                    var footerOptions = footerPreviews.Candidates.Where(f => !f.Patches.Any(p => occupied.Contains(p.Offset)))
                        .Select(f => new Option(new Dictionary<string, SkeletonSourceMatch>(), f.Patches,
                            baselineCrc ^ crc.Calculate(f.Patches))).ToList();
                    optionGroups.Add(footerOptions);
                }
                // Formatter sectors form another independent choice. Do not include
                // a template that overlaps any payload, filesystem or footer option.
                var systemOptions = systemAreaPreviews.Where(s => !s.Patches.Any(p => occupied.Contains(p.Offset) ||
                        footerPreviews.Candidates.Any(f => f.Patches.Any(fp => fp.Offset == p.Offset))))
                    .Select(s => new Option(new Dictionary<string, SkeletonSourceMatch>(), s.Patches,
                        baselineCrc ^ crc.Calculate(s.Patches))).ToList();
                optionGroups.Add(systemOptions);
                // Keep raw evidence separate from formatter choices. A precomputed
                // zero-body candidate cannot cross a changing live-payload extent.
                foreach (var raw in rawDeltas)
                {
                var contextGroups = optionGroups.Select(group => group.Where(option =>
                    PatchSetsAreDisjoint(raw.Patches, option.Patches)).ToList()).ToList();
                if (contextGroups.Any(group => group.Count == 0)) continue;
                contextGroups.Add([new Option(new Dictionary<string, SkeletonSourceMatch>(), raw.Patches, raw.Delta)]);
                // Meet in the middle: disjoint CRC deltas combine by XOR, avoiding
                // rebuilding the Cartesian product.
                int split = contextGroups.Count / 2;
                var left = Combinations(contextGroups.Take(split).ToArray(), token);
                var right = Combinations(contextGroups.Skip(split).ToArray(), token);
                if (left is null || right is null) { progress?.Report("AMBIGUITY: Combined search exceeds its bounded limit."); return null; }
                var byCrc = left.GroupBy(c => c.Delta).ToDictionary(g => g.Key, g => g.ToArray());
                foreach (var r in right)
                {
                    token.ThrowIfCancellationRequested();
                    if (!byCrc.TryGetValue(expectedCrc ^ baselineCrc ^ r.Delta, out var possible)) continue;
                    foreach (var l in possible)
                    {
                        var selected = l.Options.Concat(r.Options).ToArray();
                        if (!DicCombinedMetadata.TryCombine(selected.SelectMany(o => o.Patches).ToArray(), [], out var patches) ||
                            crc.Calculate(patches) != expectedCrc) continue;
                        if (!testedByteCandidates.Add(DicCombinedMetadata.CandidateFingerprint(patches))) continue;
                        progress?.Report("AMBIGUITY: Assignment CRC32 matches; verifying every expected whole-image hash.");
                        await importer.MaterializeJolietPreviewAsync(baseline, candidate, new(update with { Updated = true }, patches), cancellationToken: token);
                        var finalHashes = await new HashCalculationService().CalculateAsync(candidate,
                            new HashCalculationOptions(Crc32: true, Md5: !string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5),
                                Sha1: !string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)), cancellationToken: token);
                        if (Convert.ToUInt32(finalHashes.Hashes["CRC32"], 16) != expectedCrc ||
                            !MatchesHash(finalHashes, "MD5", inspection.ExpectedImageMd5) ||
                            !MatchesHash(finalHashes, "SHA-1", inspection.ExpectedImageSha1)) continue;
                        var resolved = new Dictionary<string, SkeletonSourceMatch>(basis, StringComparer.OrdinalIgnoreCase);
                        foreach (var option in selected) foreach (var pair in option.Matches)
                                resolved[pair.Key] = pair.Value with { MatchMethod = "DIC whole-image hash-verified ambiguous source" };
                        keepCandidate = true;
                        progress?.Report($"AMBIGUITY: Resolved all {missing.Length} ambiguous file assignments. Every expected whole-image hash matches.");
                        return new(candidate, resolved, update);
                    }
                }
                }
            }
            long completeCount = groups.Aggregate(1L, (count, group) => Math.Min(4097L, count * group.Count));
            if (completeCount <= 4096 && !primaryOnly)
            {
                DicSourceCandidateProtection? jointProtection = null;
                if (jointLease is not null)
                    try { jointProtection = DicSourceCandidateProtection.Create(inspection, baseline, token); }
                    catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException or OverflowException)
                    { progress?.Report("AMBIGUITY: Independent path-table context declined: " + e.Message); }
                int jointImages = 0, jointTrials = 0;
                // These independent choices repeat for every assignment/layout.
                // Cache their CRC deltas rather than rescanning the naming patches
                // once per formatter. Overlap checks still precede materialization.
                var footerDeltas = footerPreviews.Candidates.Select(f =>
                    (Preview: f, Delta: baselineCrc ^ crc.Calculate(f.Patches))).ToArray();
                var systemAreaDeltas = systemAreaPreviews.Select(s =>
                    (Preview: s, Delta: baselineCrc ^ crc.Calculate(s.Patches))).ToArray();
                var paddingSearches = rawDeltas.ToDictionary(raw => raw.Pattern,
                    raw => DicCeQuadratRootPaddingSearch.Create(raw.Inspection, baseline, crc, baselineCrc, token));
                var rootTableRecovery = new DicJolietRootPathTableRecoveryService();
                var parentTimeRecovery = new DicJolietParentTimeRecoveryService();
                var directoryVisibilityRecovery = new DicJolietDirectoryVisibilityRecoveryService();
                var zeroPaddingRecovery = new DicJolietRootPaddingRecoveryService();
                var identifierPaddingRecovery = new DicJolietIdentifierPaddingRecoveryService();
                var uniformXaRecovery = new DicUniformJolietXaRecoveryService();
                if (paddingSearches.Values.Any(search => search is not null))
                    progress?.Report("AMBIGUITY: Including bounded unlogged CeQuadrat root alignment-padding candidates; only full original-hash verification can accept them.");
                var completeAssignments = new List<Dictionary<string, SkeletonSourceMatch>> { new(StringComparer.OrdinalIgnoreCase) };
                foreach (var group in groups)
                    completeAssignments = completeAssignments.SelectMany(prefix => group.Select(choice =>
                    {
                        var combined = new Dictionary<string, SkeletonSourceMatch>(prefix, StringComparer.OrdinalIgnoreCase);
                        foreach (var pair in choice) combined[pair.Key] = pair.Value;
                        return combined;
                    })).ToList();
                var jointAssignments = UniformReciprocalPairAssignments(completeAssignments);
                var trialLedger = new DicCandidateTrialLedger();
                // File assignments retain the evidence-selected initial metadata policy.
                // Do not multiply them by Joliet formatting permutations.
                {
                    foreach (var assignment in completeAssignments)
                    {
                        token.ThrowIfCancellationRequested();
                        var assigned = new Dictionary<string, SkeletonSourceMatch>(basis, StringComparer.OrdinalIgnoreCase);
                        foreach (var pair in assignment) assigned[pair.Key] = pair.Value;
                        var control = await importer.PreviewMatchedJolietNamesAsync(baselineInspection, assigned, sourceDirectory, true, token);
                        foreach (var (preview, isJoint) in await JointTablePreviews(importer, baselineInspection,
                            assigned, sourceDirectory, control, jointProtection is null || !jointAssignments.Contains(AssignmentIdentity(assignment)) ? null : jointLease, token))
                        {
                        if (!preview.Update.Updated) continue;
                        if (isJoint) progress?.Report("AMBIGUITY: Testing one independent logged PRIMARY path-table policy jointly with this complete source assignment; all other metadata policies retained.");
                        var namingPatches = preview.Patches.Concat(assignment.Values.SelectMany(m =>
                        {
                            if (basis.TryGetValue(m.Entry.Path, out var baselineMatch) &&
                                baselineMatch.SourcePath.Equals(m.SourcePath, StringComparison.OrdinalIgnoreCase))
                                return Array.Empty<ImageBytePatch>();
                            var key = (m.Entry.Path, m.SourcePath);
                            if (!payloadCache.TryGetValue(key, out var cached))
                                payloadCache[key] = cached = PayloadPatches(baselineInspection, [m], token);
                            return cached;
                        })).ToArray();
                        if (!DicCombinedMetadata.TryCombine(namingPatches, [], out var validNamingPatches)) continue;
                        if (isJoint && validNamingPatches.Sum(p => p.Original.LongLength + p.Replacement.LongLength) + patchBytes > 256L * 1024 * 1024) continue;
                        uint namingCrc = crc.Calculate(validNamingPatches);
                        if (!isJoint && completeAssignments.Count <= 32 &&
                            DicContinuousReadSlackRecoveryService.IsApplicable(baselineInspection, baseline, token))
                        {
                            // Test each bounded source assignment with its evidence-
                            // selected metadata before unrelated supplementary trials.
                            await importer.MaterializeJolietPreviewAsync(baseline, candidate,
                                new(preview.Update, validNamingPatches), cancellationToken: token);
                            var readHistory = await new DicContinuousReadSlackRecoveryService().TryRecoverAsync(
                                baselineInspection, assigned, candidate, progress: progress, cancellationToken: token);
                            if (readHistory is not null)
                            {
                                foreach (var pair in assignment) assigned[pair.Key] = pair.Value with
                                    { MatchMethod = "DIC whole-image hash-verified ambiguous source" };
                                keepCandidate = true;
                                progress?.Report("AMBIGUITY: Source assignment and log-selected read history match every supplied target hash before supplementary variations.");
                                return new(candidate, assigned, preview.Update);
                            }
                            if (File.Exists(candidate)) File.Delete(candidate);
                        }
                        if (isJoint) progress?.Report($"AMBIGUITY: Joint PRIMARY-PT metadata CRC32={namingCrc:x8}; native protection={jointProtection!.Allows(validNamingPatches)}.");
                        foreach (var footer in footerDeltas)
                        foreach (var systemArea in systemAreaDeltas)
                        foreach (var raw in rawDeltas)
                        {
                            // The new joint policy retains the captured/default
                            // system area. Supported file EOF contexts remain.
                            if (isJoint && systemArea.Preview.Patches.Any(p => p.Offset < 16L * 2352)) continue;
                            var paddingSearch = paddingSearches[raw.Pattern];
                            if (!DicCombinedMetadata.TryCombine(validNamingPatches, footer.Preview.Patches, out var filesystem) ||
                                !DicCombinedMetadata.TryCombine(filesystem, systemArea.Preview.Patches, out var formatted) ||
                                !DicCombinedMetadata.TryCombine(formatted, raw.Patches, out var supplementaryPatches)) continue;
                            // All subsequent ordinary supplementary checks depend on
                            // these bytes and this protection context, not the source
                            // assignment spelling. Joint trials have separate budgets.
                            if (!isJoint && !trialLedger.TryEnter(raw.Pattern, supplementaryPatches))
                            {
                                if (trialLedger.Skipped == 1 || trialLedger.Skipped % 1000 == 0)
                                    progress?.Report($"AMBIGUITY: Skipped {trialLedger.Skipped} byte-identical supplementary contexts; distinct candidates still require every supplied hash.");
                                continue;
                            }
                            if (isJoint && (++jointTrials > 1280 ||
                                supplementaryPatches.Sum(p => p.Original.LongLength + p.Replacement.LongLength) + patchBytes > 256L * 1024 * 1024 ||
                                !jointProtection!.Allows(supplementaryPatches))) continue;
                            uint combinedCrc = namingCrc ^ footer.Delta ^ systemArea.Delta ^ raw.Delta;
                            // Small remaining identity sets can combine their naming
                            // candidates with bounded supplementary-field searches.
                            // The services promote only fully hash-verified images.
                            if (!isJoint && combinedCrc != expectedCrc && completeAssignments.Count <= 64 &&
                                systemArea.Preview.Patches.Count == 0)
                            {
                                var recovered = await new DicCeQuadratBridgeReplayRecoveryService().TryRecoverAsync(raw.Inspection, baseline, hashes,
                                    progress, token, supplementaryPatches, crc)
                                    ?? await new DicCeQuadratPaddingRecoveryService().TryRecoverAsync(raw.Inspection, baseline, hashes,
                                    progress, token, supplementaryPatches)
                                    ?? await directoryVisibilityRecovery.TryRecoverAsync(raw.Inspection, baseline, hashes,
                                    progress, token, supplementaryPatches, crc)
                                    ?? await identifierPaddingRecovery.TryRecoverAsync(raw.Inspection, baseline, hashes,
                                    progress, token, supplementaryPatches, crc)
                                    ?? await parentTimeRecovery.TryRecoverAsync(raw.Inspection, baseline, hashes,
                                    progress, token, supplementaryPatches, crc)
                                    ?? await zeroPaddingRecovery.TryRecoverAsync(raw.Inspection, baseline, hashes,
                                        progress, token, supplementaryPatches, crc)
                                    ?? await rootTableRecovery.TryRecoverAsync(raw.Inspection, baseline, hashes,
                                    progress, token, supplementaryPatches, crc)
                                    ?? await uniformXaRecovery.TryRecoverAsync(raw.Inspection, baseline, hashes,
                                        progress, token, supplementaryPatches, crc);
                                if (recovered is not null)
                                {
                                    File.Move(baseline, candidate, true);
                                    foreach (var pair in assignment) assigned[pair.Key] = pair.Value with
                                        { MatchMethod = "DIC whole-image hash-verified ambiguous source" };
                                    keepCandidate = true;
                                    progress?.Report("AMBIGUITY: Source identities and supplementary fields match every original image hash.");
                                    return new(candidate, assigned, preview.Update);
                                }
                            }
                            IEnumerable<IReadOnlyList<ImageBytePatch>> namingCandidates = combinedCrc == expectedCrc
                                ? [supplementaryPatches]
                                : !isJoint && systemArea.Preview.Patches.Count == 0 && paddingSearch is not null
                                    ? paddingSearch.Find(supplementaryPatches, combinedCrc ^ expectedCrc, token)
                                    : [];
                            foreach (var patches in namingCandidates)
                            {
                            if (crc.Calculate(patches) != expectedCrc) continue;
                            if (!testedByteCandidates.Add(DicCombinedMetadata.CandidateFingerprint(patches))) continue;
                            if (isJoint && ++jointImages > 2) continue;
                            progress?.Report("AMBIGUITY: Naming and assignment CRC32 matches; verifying every expected whole-image hash.");
                            await importer.MaterializeJolietPreviewAsync(baseline, candidate, new(preview.Update, patches), cancellationToken: token);
                            var finalHashes = await new HashCalculationService().CalculateAsync(candidate,
                                new HashCalculationOptions(Crc32: true, Md5: !string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5),
                                    Sha1: !string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)), cancellationToken: token);
                            if (Convert.ToUInt32(finalHashes.Hashes["CRC32"], 16) != expectedCrc ||
                                !MatchesHash(finalHashes, "MD5", inspection.ExpectedImageMd5) ||
                                !MatchesHash(finalHashes, "SHA-1", inspection.ExpectedImageSha1)) continue;
                            if (isJoint && !jointLease!.Unchanged(token)) continue;
                            foreach (var pair in assignment) assigned[pair.Key] = pair.Value with { MatchMethod = "DIC whole-image hash-verified ambiguous source" };
                            keepCandidate = true;
                            progress?.Report($"AMBIGUITY: Source assignments, recovered spellings and evidence-selected metadata are verified by every original hash.");
                            return new(candidate, assigned, preview.Update);
                            }
                        }
                        }
                    }
                }
            }
            progress?.Report("AMBIGUITY: No assignment matched all original hashes. No speculative source matches were saved.");
            return null;
        }
        finally
        {
            DeleteTemporary(baseline);
            if (!keepCandidate) DeleteTemporary(candidate);
        }
    }

    private static List<Dictionary<string, SkeletonSourceMatch>> FilterNamesByLoggedPathTableSize(
        SkeletonInspectionResult inspection, Dictionary<string, SkeletonSourceMatch> basis,
        List<Dictionary<string, SkeletonSourceMatch>> alternatives, string sourceDirectory)
    {
        // Retained empty source folders are ordinary pathname evidence. Multiple
        // supplementary trees cannot be constrained by one descriptor's size.
        var supplied = Directory.EnumerateDirectories(sourceDirectory, "*", SearchOption.AllDirectories)
            .Select(p => Normalize(Path.GetRelativePath(sourceDirectory, p))).ToHashSet(StringComparer.Ordinal);
        var declared = new List<uint>();
        using var image = File.OpenRead(inspection.SkeletonPath);
        var sector = new byte[inspection.SectorSize];
        for (int lba = 16; lba < 48 && (long)(lba + 1) * sector.Length <= image.Length; lba++)
        {
            image.Position = (long)lba * sector.Length; image.ReadExactly(sector);
            int offset = sector.Length == 2048 ? 0 : sector[15] == 1 ? 16 : 24;
            if (sector[offset] == 2 && sector.AsSpan(offset + 1, 5).SequenceEqual("CD001"u8))
                declared.Add(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(offset + 132, 4)));
        }
        if (declared.Count != 1 || declared[0] == 0) return alternatives;
        var filtered = new List<Dictionary<string, SkeletonSourceMatch>>();
        foreach (var alternative in alternatives)
        {
            var changes = alternative.Where(p => basis[p.Key].SourceRelativePath is not null)
                .Select(p => (Before: Parent(Normalize(basis[p.Key].SourceRelativePath!)),
                    After: Parent(Normalize(p.Value.SourceRelativePath!))))
                .Where(p => p.Before != p.After).Distinct().OrderByDescending(p => p.Before.Length).ToArray();
            var paths = supplied.Select(path =>
            {
                foreach (var change in changes)
                    if (path.Equals(change.Before, StringComparison.Ordinal) || path.StartsWith(change.Before + "/", StringComparison.Ordinal))
                        return change.After + path[change.Before.Length..];
                return path;
            }).ToHashSet(StringComparer.Ordinal);
            int length = 10 + paths.Sum(p => 8 + System.Text.Encoding.BigEndianUnicode.GetByteCount(
                DicLogImportService.NormalizeJolietName(Leaf(p), true)));
            if (length == declared[0]) filtered.Add(alternative);
        }
        return filtered;

    }

    internal static bool? HasSupplementaryDescriptor(SkeletonInspectionResult inspection)
    {
        using var image = File.OpenRead(inspection.SkeletonPath);
        var sector = new byte[inspection.SectorSize];
        bool primarySeen = false;
        for (int lba = 16; lba < 80 && (long)(lba + 1) * sector.Length <= image.Length; lba++)
        {
            image.Position = (long)lba * sector.Length; image.ReadExactly(sector);
            int offset = sector.Length == 2048 ? 0 : sector.Length == 2352 && sector[15] == 1 ? 16 :
                sector.Length == 2352 && sector[15] == 2 && (sector[18] & 0x20) == 0 ? 24 : -1;
            if (offset < 0 || !sector.AsSpan(offset + 1, 5).SequenceEqual("CD001"u8)) return null;
            if (sector[offset] == 2) return true;
            if (sector[offset] == 1) primarySeen = true;
            if (sector[offset] == 255) return primarySeen ? false : null;
        }
        return null;
    }

    public static bool NeedsIdentitySearch(SkeletonSourceMatch match, CancellationToken token = default)
    {
        if (DicClosedOrdinalFamilyRecoveryService.IsUnverifiedOrdinalMethod(match.MatchMethod)) return true;
        if (match.MatchMethod == SkeletonResurrectionService.EquivalentDicPayloadMatchMethod) return true;
        if (!(match.MatchMethod.StartsWith("Joliet collision alias", StringComparison.Ordinal) ||
              match.MatchMethod.Equals("DICSimulator PROVEN_PARENT_STRICT_ALIAS_SIZE_TIMESTAMP", StringComparison.Ordinal) ||
              match.MatchMethod.Equals("DICSimulator PROVEN_PARENT_RESCAN_SIZE_TIMESTAMP", StringComparison.Ordinal) ||
              match.MatchMethod.Equals("DICSimulator RESIDUAL_MUTUAL_UNIQUE_SIZE_TIMESTAMP", StringComparison.Ordinal) ||
              match.MatchMethod.Equals("DICSimulator WINDOWS_NT_HASHED_83_PATH_CHAIN_EXACT", StringComparison.Ordinal) ||
              match.MatchMethod.Equals("Same-directory exact size + DIC-proven local extent/name bracket", StringComparison.Ordinal)) ||
            match.SourceRelativePath is null) return false;
        string primaryLeaf = Leaf(Normalize(match.Entry.IsoOriginalPath ?? match.Entry.Path));
        if (primaryLeaf.Equals(Path.GetFileName(match.SourcePath), StringComparison.OrdinalIgnoreCase)) return false;
        string literal = Path.Combine(Path.GetDirectoryName(match.SourcePath)!, primaryLeaf);
        token.ThrowIfCancellationRequested();
        // A literal sibling competes with the weaker numeric collision mapping.
        // Revisit both assignments even when their bytes differ: only the full
        // original hashes may decide which payload belongs at each extent.
        if (File.Exists(literal) && new FileInfo(literal).Length == match.Entry.DataLength) return true;
        return Directory.EnumerateFiles(Path.GetDirectoryName(match.SourcePath)!)
            .Any(path => !Path.GetFullPath(path).Equals(Path.GetFullPath(match.SourcePath), StringComparison.OrdinalIgnoreCase) &&
                new FileInfo(path).Length == match.Entry.DataLength && CompatibleLeaf(Path.GetFileName(path), primaryLeaf));
    }

    internal static bool IsUnchangedTrustedAssignment(IReadOnlyDictionary<string, SkeletonSourceMatch> original,
        IReadOnlyDictionary<string, SkeletonSourceMatch> proposed, bool primaryOnly, bool forceJolietNames)
    {
        if (original.Count != proposed.Count) return false;
        foreach (var pair in proposed)
        {
            if (!original.TryGetValue(pair.Key, out var old) ||
                !old.SourcePath.Equals(pair.Value.SourcePath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(old.SourceRelativePath, pair.Value.SourceRelativePath, StringComparison.Ordinal)) return false;
            if (!primaryOnly && !pair.Value.Entry.IsSpecial &&
                (string.IsNullOrEmpty(old.SourceRelativePath) || !DicLogImportService.MatchedJolietPathCanBeUsed(
                    old.SourceRelativePath, old.Entry.IsoOriginalPath ?? old.Entry.Path, old.MatchMethod, forceJolietNames))) return false;
        }
        return true;
    }

    private static bool CompatibleLeaf(string source, string primary)
        => DicLogImportService.SourceJolietPathMatchesPrimaryEntry("/" + source, "/" + primary) ||
           SkeletonResurrectionService.DonorJolietPathMatchesIsoCollisionAlias(source, primary) ||
           SkeletonResurrectionService.HashTrialHexTildeLeafCompatible(source, primary) ||
           SkeletonResurrectionService.OpaqueHashedPayloadLeafCompatible(source, primary);

    internal static List<Dictionary<string, SkeletonSourceMatch>>? EnumerateAssignments(string[] entries,
        IReadOnlyDictionary<string, SkeletonSourceMatch[]> candidates, int limit, CancellationToken token)
    {
        var result = new List<Dictionary<string, SkeletonSourceMatch>>();
        var assignment = new Dictionary<string, SkeletonSourceMatch>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int visited = 0;
        bool Visit(int depth)
        {
            token.ThrowIfCancellationRequested();
            if (++visited > 100_000) return false;
            if (depth == entries.Length)
            {
                if (result.Count == limit) return false;
                result.Add(new(assignment)); return true;
            }
            string entry = entries[depth];
            foreach (var candidate in candidates[entry])
            {
                if (!used.Add(candidate.SourcePath)) continue;
                assignment[entry] = candidate;
                if (!Visit(depth + 1)) return false;
                used.Remove(candidate.SourcePath);
            }
            assignment.Remove(entry); return true;
        }
        return Visit(0) ? result : null;
    }

    internal static List<Dictionary<string, SkeletonSourceMatch>>? ExtractionNameAlternatives(
        IReadOnlyDictionary<string, SkeletonSourceMatch> basis, string sourceDirectory, CancellationToken token)
    {
        string[] directories = Directory.EnumerateDirectories(sourceDirectory, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path).Length == 63)
            .Select(path => Normalize(Path.GetRelativePath(sourceDirectory, path)))
            .OrderBy(path => path.Length).ToArray();
        var dots = basis.Where(pair => (pair.Value.Entry.IsoOriginalPath ?? pair.Key).EndsWith('.') &&
                !string.IsNullOrEmpty(pair.Value.SourceRelativePath) && !pair.Value.SourceRelativePath.EndsWith('.'))
            .Select(pair => pair.Key).ToArray();
        // Windows cannot represent these original suffixes through ordinary paths.
        // They are candidate spellings only: CRC32 and MD5/SHA-1 must prove them.
        if (directories.Length + dots.Length > 12) return null;
        var result = new List<Dictionary<string, SkeletonSourceMatch>>();
        for (int mask = 0; mask < 1 << (directories.Length + dots.Length); mask++)
        {
            token.ThrowIfCancellationRequested();
            var changes = new Dictionary<string, SkeletonSourceMatch>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in basis)
            {
                if (pair.Value.SourceRelativePath is not string relative) continue;
                string original = Normalize(relative), restored = original;
                // Work from deepest to shallowest so inserting a parent's space
                // does not invalidate an original descendant prefix.
                for (int index = directories.Length - 1; index >= 0; index--)
                {
                    string directory = directories[index];
                    if ((mask & (1 << index)) != 0 && original.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase))
                        restored = restored.Insert(directory.Length, " ");
                }
                int dotIndex = Array.IndexOf(dots, pair.Key);
                if (dotIndex >= 0 && (mask & (1 << (directories.Length + dotIndex))) != 0) restored += ".";
                if (restored != original) changes[pair.Key] = pair.Value with { SourceRelativePath = restored };
            }
            result.Add(changes);
        }
        return result;
    }

    private static List<(uint Delta, Option[] Options)>? Combinations(List<Option>[] groups, CancellationToken token)
    {
        var result = new List<(uint, Option[])>();
        var selected = new Option[groups.Length];
        bool Visit(int depth, uint delta)
        {
            token.ThrowIfCancellationRequested();
            if (depth == groups.Length)
            {
                if (result.Count >= 1_000_000) return false;
                result.Add((delta, (Option[])selected.Clone())); return true;
            }
            foreach (var option in groups[depth]) { selected[depth] = option; if (!Visit(depth + 1, delta ^ option.Delta)) return false; }
            return true;
        }
        return Visit(0, 0) ? result : null;
    }

    private static IReadOnlyList<ImageBytePatch> PayloadPatches(SkeletonInspectionResult inspection,
        IEnumerable<SkeletonSourceMatch> matches, CancellationToken token)
    {
        var patches = new List<ImageBytePatch>();
        using var image = File.OpenRead(inspection.SkeletonPath);
        foreach (var match in matches)
        {
            byte[] data = File.ReadAllBytes(match.SourcePath);
            if (data.LongLength != match.Entry.DataLength) throw new IOException("An ambiguous source changed size during recovery.");
            for (int position = 0; position < data.Length; position += 2048)
            {
                token.ThrowIfCancellationRequested();
                long lba = match.Entry.ExtentLba + position / 2048;
                int size = inspection.ImageKind == SkeletonImageKind.Raw2352 ? 2352 : 2048;
                long offset = checked((lba - inspection.BaseLba) * size);
                image.Position = offset;
                var original = new byte[size]; image.ReadExactly(original);
                byte[] replacement = (byte[])original.Clone();
                int logicalOffset = size == 2048 ? 0 : replacement[15] == 1 ? 16 : 24;
                if (size == 2352 && (replacement[15] != 1 && replacement[15] != 2 || replacement[15] == 2 && (replacement[18] & 0x20) != 0))
                    throw new InvalidOperationException("Ambiguous payloads must occupy ordinary Form-1 sectors.");
                var payload = replacement.AsSpan(logicalOffset, 2048).ToArray();
                data.AsSpan(position, Math.Min(2048, data.Length - position)).CopyTo(payload);
                if (size == 2048) payload.CopyTo(replacement, 0);
                else
                {
                    SkeletonResurrectionService.ReplacePayloadPreservingFraming(replacement, payload, false,
                        inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
                    SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, lba, replacement);
                }
                if (!original.AsSpan().SequenceEqual(replacement)) patches.Add(new(offset, original, replacement));
            }
        }
        return patches;
    }

    private static bool MatchesHash(HashCalculationResult hashes, string name, string? expected)
        => string.IsNullOrWhiteSpace(expected) || hashes.Hashes[name].Equals(expected, StringComparison.OrdinalIgnoreCase);
    private static string Normalize(string path) => path.Replace('\\', '/').Trim('/');
    private static string Parent(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : string.Empty;
    private static string Leaf(string path) => path[(path.LastIndexOf('/') + 1)..];
    private static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
