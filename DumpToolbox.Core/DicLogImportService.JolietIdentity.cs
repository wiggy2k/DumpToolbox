using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    public Task<DicJolietNameUpdateResult> ApplyMatchedJolietNamesAsync(
        SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory,
        bool forceMatchedJolietNames = false,
        CancellationToken cancellationToken = default,
        JolietRecordOrdering? recordOrderingOverride = null,
        JolietPathTableOrdering? pathTableOrderingOverride = null,
        JolietNamingVariation? namingVariation = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(
            () =>
            {
                if (!forceMatchedJolietNames && recordOrderingOverride is null && pathTableOrderingOverride is null && namingVariation is null &&
                    DicVerifiedDonorMetadata.StillMatches(inspection, cancellationToken))
                    return new DicJolietNameUpdateResult(false, 0, 0, 0, "target-verified donor metadata",
                        ["Preserved filesystem metadata from the complete hash-verified raw reconstruction; Joliet synthesis is unnecessary."]);
                // Resumed working BINs may contain metadata copied by an older
                // donor pass. Restore primary evidence before deriving Joliet dates.
                int restored = RestoreLoggedPrimaryMetadata(inspection, cancellationToken);
                var update = ApplyMatchedJolietNamesCore(
                inspection,
                matches,
                sourceDirectory,
                forceMatchedJolietNames,
                recordOrderingOverride,
                pathTableOrderingOverride,
                namingVariation,
                cancellationToken);
                return restored == 0 ? update : update with
                {
                    Warnings = update.Warnings.Append($"Restored {restored:N0} primary metadata sector(s) from DIC log evidence before Joliet synthesis.").ToArray()
                };
            },
            cancellationToken);
    }

    public async Task<DicJolietNameUpdateResult> CreateMatchedJolietOrderingCandidateAsync(
        SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory,
        bool forceMatchedJolietNames,
        string rebuiltImagePath,
        string candidatePath,
        JolietRecordOrdering recordOrdering,
        JolietPathTableOrdering pathTableOrdering,
        IProgress<DicDonorProgress>? progress = null,
        CancellationToken cancellationToken = default,
        JolietNamingVariation? namingVariation = null)
    {
        ArgumentNullException.ThrowIfNull(inspection);
        ArgumentNullException.ThrowIfNull(matches);

        string sourcePath = Path.GetFullPath(rebuiltImagePath);
        string destinationPath = Path.GetFullPath(candidatePath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("The rebuilt image was not found.", sourcePath);
        if (sourcePath.Equals(destinationPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The Joliet-ordering candidate must use a separate path.", nameof(candidatePath));

        try
        {
            await CopyJolietOrderingCandidateAsync(
                sourcePath,
                destinationPath,
                progress,
                cancellationToken).ConfigureAwait(false);

            SkeletonInspectionResult candidateInspection = inspection with
            {
                SkeletonPath = destinationPath
            };
            DicJolietNameUpdateResult update = await ApplyMatchedJolietNamesAsync(
                candidateInspection,
                matches,
                sourceDirectory,
                forceMatchedJolietNames,
                cancellationToken,
                recordOrdering,
                pathTableOrdering, namingVariation).ConfigureAwait(false);

            if (!update.Updated)
                TryDeleteJolietOrderingCandidate(destinationPath);
            return update;
        }
        catch
        {
            TryDeleteJolietOrderingCandidate(destinationPath);
            throw;
        }
    }

    internal static async Task CopyJolietOrderingCandidateAsync(
        string sourcePath,
        string destinationPath,
        IProgress<DicDonorProgress>? progress,
        CancellationToken cancellationToken)
    {
        const int bufferSize = 4 * 1024 * 1024;
        long total = new FileInfo(sourcePath).Length;
        long copied = 0;
        byte[] buffer = new byte[bufferSize];

        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destination = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            copied += read;
            progress?.Report(new DicDonorProgress(copied, total, "Creating temporary Joliet-ordering candidate"));
        }
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void TryDeleteJolietOrderingCandidate(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Candidate cleanup must not hide the rebuild or verification result.
        }
    }


    private static DicJolietNameUpdateResult ApplyMatchedJolietNamesCore(
        SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory,
        bool forceMatchedJolietNames,
        JolietRecordOrdering? recordOrderingOverride,
        JolietPathTableOrdering? pathTableOrderingOverride,
        JolietNamingVariation? namingVariation,
        CancellationToken cancellationToken,
        List<ImageBytePatch>? previewPatches = null)
    {
        var warnings = new List<string>();
        bool usePrimaryNames = namingVariation?.UsePrimaryIsoNames == true;
        if (usePrimaryNames && previewPatches is null)
            throw new InvalidOperationException("ISO9660-name Joliet hypotheses must be previewed and hash-verified before acceptance.");
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            (inspection.ImageKind != SkeletonImageKind.Raw2352 &&
             inspection.ImageKind != SkeletonImageKind.Cooked2048))
        {
            return new DicJolietNameUpdateResult(false, 0, 0, 0, "not-DIC", warnings);
        }

        // An ISO9660-only disc must not be rejected for lacking Joliet pathname evidence. Establish that a
        // real Joliet SVD exists before inspecting source names; otherwise there is no supplementary
        // namespace to reconstruct.
        if (!TryReadJolietSvdFromSkeleton(inspection, out long svdLba, out byte[]? svdPayload, cancellationToken))
            return new DicJolietNameUpdateResult(false, 0, 0, 0, "ISO9660-only", warnings);

        SkeletonContentEntry[] ordinaryEntries = inspection.Entries
            .Where(entry => entry.SpecialKind == SkeletonSpecialKind.None)
            .Where(entry => (entry.IsoFileFlags & (byte)IsoDirectoryRecordFlags.Associated) == 0)
            .OrderBy(entry => entry.ExtentLba)
            .ThenBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ordinaryEntries.Length == 0)
            return new DicJolietNameUpdateResult(false, 0, 0, 0, "no ordinary files", warnings);

        JolietNamingRuleService.ResolveForInspection(inspection, out var ordinalWriterIdentity, out _);
        var ordinalPolicy = SkeletonResurrectionService.HexOrdinalWriterPolicy(ordinalWriterIdentity);

        bool matchesAlreadyContainMountedDiscNames = matches.Values.Any(match =>
            match.MatchMethod.Equals(MountedDiscJolietPathService.MatchMethod, StringComparison.Ordinal));
        IReadOnlyDictionary<string, string> mountedDiscJolietPaths = matchesAlreadyContainMountedDiscNames
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : MountedDiscJolietPathService.TryRead(sourceDirectory, cancellationToken);

        // Supplementary directory sectors are not present in DIC's usual log set.
        // Rebuild them only when every ordinary file has a trustworthy path identity:
        // either DIC logged a distinct long-name alias itself or a source match carries
        // a relative path that was validated against the primary ISO9660 record.
        var files = new List<DicFileRecord>(ordinaryEntries.Length);
        var directoryMetadata = ReadPrimaryDirectoryMetadata(inspection, cancellationToken);
        int matchedUsed = 0;
        int sourcePathsUsed = 0;
        int forcedSourcePathsUsed = 0;
        int dicAliasesUsed = 0;
        int zeroLengthPrimaryNameFallbacks = 0;
        int supplementaryOnlyZeroLengthAliases = 0;
        var zeroLengthPrimaryAnchors = new List<(string PrimaryPath, DicFileRecord Record)>();
        var missingNameEvidence = new List<string>();
        string[] zeroSourcePaths = Directory.Exists(sourceDirectory)
            ? Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories)
                .Where(path => new FileInfo(path).Length == 0)
                .Select(path => NormalizeIsoPath(DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sourceDirectory, path)))).ToArray()
            : [];

        foreach (SkeletonContentEntry entry in ordinaryEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string isoPath = SelectDicIsoPath(entry);
            string dicJolietPath = SelectDicJolietPath(entry);
            string candidatePath = dicJolietPath;
            bool hasDicLongAlias = !NormalizeIsoPath(dicJolietPath)
                .Equals(NormalizeIsoPath(isoPath), StringComparison.OrdinalIgnoreCase) &&
                GetDicLoggedAliases(entry).Length > 1;

            if (usePrimaryNames)
            {
                candidatePath = NormalizeIsoPath(isoPath);
            }
            else if (hasDicLongAlias)
            {
                dicAliasesUsed++;
            }
            else if (matches.TryGetValue(entry.Path, out SkeletonSourceMatch? match) && match is not null)
            {
                matchedUsed++;
                string? relative = match.SourceRelativePath;
                string mountedDiscJolietPath = string.Empty;
                bool matchComesFromSelectedSource = SourcePathIsInsideDirectory(match.SourcePath, sourceDirectory);
                bool mountedDiscPathResolved = matchComesFromSelectedSource &&
                    !string.IsNullOrWhiteSpace(relative) &&
                    MountedDiscJolietPathService.TryResolveJolietPath(
                        relative,
                        mountedDiscJolietPaths,
                        out mountedDiscJolietPath);
                if (mountedDiscPathResolved)
                {
                    candidatePath = mountedDiscJolietPath;
                    sourcePathsUsed++;
                }
                else if (!string.IsNullOrWhiteSpace(relative))
                {
                    string normalizedRelative = NormalizeIsoPath(relative, namingVariation?.PreserveSourceNullSuffix == true);
                    // Older saved matches may predate the ordinal identity tag.
                    // Revalidate against the actual supplied tree, not just the
                    // alias shape, so a rescan is unnecessary when files remain.
                    bool provenHexOrdinalPath = matchComesFromSelectedSource &&
                        isoPath.Split('/').Any(component => Regex.IsMatch(component,
                            @"^[A-Z0-9_]{0,3}_[0-9A-F]{4}(?:\.[^.]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) &&
                        NormalizeIsoPath(DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sourceDirectory, match.SourcePath)))
                            .Equals(normalizedRelative, StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(match.SourcePath) && new FileInfo(match.SourcePath).Length == entry.DataLength &&
                        SkeletonResurrectionService.Prefix3HexOrdinalPathProjectsToTarget(sourceDirectory, relative, isoPath,
                            primoLiteralPrefix: ordinalPolicy.LiteralSpacePrefix, allowShortPrefix: ordinalPolicy.AllowShortPrefix);
                    // Later-stage matchers can prove source identity even when the long Joliet
                    // name cannot project back to an unrelated primary ISO9660 short alias.
                    // Once that identity has been proven, preserve the recovered source-relative
                    // pathname as authoritative Joliet evidence instead of rejecting it again.
                    bool relativePathMatches = provenHexOrdinalPath || MatchedJolietPathCanBeUsed(
                        normalizedRelative,
                        isoPath,
                        match.MatchMethod,
                        forceMatchedJolietNames: false);

                    // The collision-alias matcher is deliberately stricter than the ordinary Joliet projection matcher:
                    // it requires parent-path compatibility, a recognised ISO9660 collision family, exact file size, and
                    // bidirectional uniqueness. Once that stronger matcher has accepted a source file, its long relative
                    // pathname can supply the Joliet spelling even if ordinary projection cannot
                    // recover the long name from the numeric alias.
                    if (provenHexOrdinalPath || MatchedJolietPathCanBeUsed(
                            normalizedRelative,
                            isoPath,
                            match.MatchMethod,
                            forceMatchedJolietNames))
                    {
                        candidatePath = normalizedRelative;
                        sourcePathsUsed++;
                        if (!relativePathMatches)
                            forcedSourcePathsUsed++;
                    }
                    else
                    {
                        missingNameEvidence.Add(entry.Path);
                    }
                }
                else
                {
                    missingNameEvidence.Add(entry.Path);
                }
            }
            else if (entry.DataLength == 0 && TryResolveZeroLengthJolietPath(isoPath, ordinaryEntries, matches, zeroSourcePaths) is string zeroPath)
            {
                candidatePath = zeroPath;
                sourcePathsUsed++;
            }
            else if (entry.DataLength == 0 && IsSafeZeroLengthPrimaryJolietFallback(isoPath))
            {
                // A genuine zero-byte file has no payload to match, so an extracted
                // source tree may legitimately have no counterpart from which to learn
                // a Joliet spelling.  When the primary path is already a clean name
                // (no ISO short-name '~' aliases), use it as a conservative Joliet
                // fallback rather than blocking reconstruction of the entire tree.
                candidatePath = NormalizeIsoPath(isoPath);
                zeroLengthPrimaryNameFallbacks++;
            }
            else
            {
                missingNameEvidence.Add(entry.Path);
            }

            // Windows removes terminal dots when extracting a file. Restore only
            // dots explicitly present in the logged literal primary basename;
            // the matched long-name spelling and parent identity stay intact.
            if (namingVariation?.RestorePrimaryTrailingDots == true)
                candidatePath = RestoreLoggedLiteralTrailingDots(candidatePath, isoPath);

            PrimaryDirectoryMetadata? primaryRecordMetadata = directoryMetadata.TryGetValue(NormalizeIsoPath(isoPath), out PrimaryDirectoryMetadata? foundPrimaryRecord)
                ? foundPrimaryRecord
                : null;
            if (directoryMetadata is PrimaryDirectoryMetadataIndex physicalIndex &&
                physicalIndex.TryFile(entry.IsoRecordExtentLba ?? entry.ExtentLba, entry.DataLength, isoPath,
                    out _, out var physicalFileMetadata))
                primaryRecordMetadata = physicalFileMetadata;
            byte[]? primarySystemUse = primaryRecordMetadata?.SystemUse;
            byte[]? primaryRawRecordingTime = primaryRecordMetadata?.RawRecordingTime;
            var reconstructedFile = new DicFileRecord(
                candidatePath,
                entry.DataLength == 0 && primaryRecordMetadata is { PrimaryDataLength: 0, PrimaryExtentLba: long rawEmptyExtent }
                    ? rawEmptyExtent : entry.IsoRecordExtentLba ?? entry.ExtentLba,
                entry.DataLength,
                0,
                0,
                0,
                entry.PathAliases,
                entry.RecordingTime,
                (IsoDirectoryRecordFlags)entry.IsoFileFlags,
                Sequence: primaryRecordMetadata?.PrimaryRecordOrder ?? int.MaxValue,
                OriginalPath: NormalizeIsoPath(isoPath),
                SystemUse: primarySystemUse,
                RawRecordingTime: primaryRawRecordingTime,
                IdentifierPadding: primaryRecordMetadata?.IdentifierPadding ?? 0)
            { RawFileIdentifier = primaryRecordMetadata?.RawFileIdentifier };
            files.Add(reconstructedFile);
            if (entry.DataLength == 0)
                zeroLengthPrimaryAnchors.Add((NormalizeIsoPath(isoPath), reconstructedFile));
        }

        foreach (var associated in inspection.Entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 4) != 0))
        {
            string primaryPath = NormalizeIsoPath(associated.IsoOriginalPath ?? associated.Path);
            var owners = files.Where(f => (f.Flags & IsoDirectoryRecordFlags.Associated) == 0 &&
                NormalizeIsoPath(f.OriginalPath ?? f.Path).Equals(primaryPath, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (owners.Length != 1) continue;
            directoryMetadata.TryGetValue(associated.Path, out var ownMetadata);
            files.Add(new DicFileRecord(owners[0].Path, associated.IsoRecordExtentLba ?? associated.ExtentLba,
                associated.DataLength, 0, 0, 0, associated.PathAliases, associated.RecordingTime,
                (IsoDirectoryRecordFlags)associated.IsoFileFlags,
                Sequence: ownMetadata?.PrimaryRecordOrder ?? owners[0].Sequence,
                OriginalPath: primaryPath, SystemUse: ownMetadata?.SystemUse,
                RawRecordingTime: ownMetadata?.RawRecordingTime,
                IdentifierPadding: ownMetadata?.IdentifierPadding ?? 0));
        }

        if (forcedSourcePathsUsed > 0)
        {
            warnings.Add(
                $"FORCED JOLIET NAMES: accepted {forcedSourcePathsUsed:N0} matched source-relative pathname(s) without ISO9660 projection/collision revalidation. " +
                "Payload matching, file sizes, extents, and donor identity checks were not bypassed.");
        }

        if (missingNameEvidence.Count > 0)
        {
            string sample = string.Join(", ", missingNameEvidence.Take(8));
            warnings.Add(
                $"Joliet metadata was not synthesized because {missingNameEvidence.Count:N0} ordinary file(s) do not yet have a trustworthy Joliet pathname. " +
                "Supply/match the files using the Joliet filesystem names and directory layout; primary ISO9660 short names remain authoritative for extents and payload placement." +
                (sample.Length > 0 ? $" First unresolved Joliet identities: {sample}." : string.Empty));
            return new DicJolietNameUpdateResult(false, matchedUsed, dicAliasesUsed, sourcePathsUsed, "incomplete Joliet names", warnings);
        }

        // A supplementary/Joliet tree can legitimately contain more zero-byte file names than the primary
        // ISO9660 tree. A zero-byte file has no payload/hash with which DIC can distinguish aliases, so the
        // primary import may collapse several Joliet-only names onto one zero-length primary record. Preserve
        // additional zero-byte names from the supplied source tree only when their parent directory maps
        // uniquely to DIC primary metadata and that primary directory has exactly one proven zero-length
        // extent. The extra names then safely share that same zero-length extent; no payload bytes move.
        if (!usePrimaryNames && Directory.Exists(sourceDirectory) && zeroLengthPrimaryAnchors.Count > 0)
        {
            static string ParentIsoPath(string value)
            {
                string normalized = NormalizeIsoPath(value);
                int slash = normalized.LastIndexOf('/');
                return slash <= 0 ? "/" : normalized[..slash];
            }

            string[] sourceZeroFiles;
            try
            {
                sourceZeroFiles = Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories)
                    .Where(path => new FileInfo(path).Length == 0)
                    .Select(path => NormalizeIsoPath(DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sourceDirectory, path))))
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToArray();
            }
            catch
            {
                sourceZeroFiles = Array.Empty<string>();
            }

            foreach (string sourceZeroPath in sourceZeroFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // If the logical record already exists, retain the exact source/Joliet
                // casing rather than creating a second case-only duplicate.
                // A supplied Windows filename may also be the physical counterpart
                // of a restored trailing-dot spelling. It is one identity, not an
                // additional supplementary-only zero-byte alias.
                if (matches.Values.Any(match => match.Entry.DataLength == 0 &&
                    !string.IsNullOrWhiteSpace(match.SourceRelativePath) &&
                    NormalizeIsoPath(match.SourceRelativePath).EndsWith('.') &&
                    NormalizeIsoPath(match.SourceRelativePath).TrimEnd('.').Equals(sourceZeroPath, StringComparison.OrdinalIgnoreCase) &&
                    SourcePathIsInsideDirectory(match.SourcePath, sourceDirectory) &&
                    NormalizeIsoPath(DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sourceDirectory, match.SourcePath))).Equals(sourceZeroPath, StringComparison.OrdinalIgnoreCase)))
                    continue;
                int existingIndex = files.FindIndex(file =>
                    file.DataLength == 0 && file.Path.Equals(sourceZeroPath, StringComparison.OrdinalIgnoreCase));
                if (existingIndex >= 0)
                {
                    if (!files[existingIndex].Path.Equals(sourceZeroPath, StringComparison.Ordinal))
                        files[existingIndex] = files[existingIndex] with { Path = sourceZeroPath };
                    continue;
                }

                string sourceParent = ParentIsoPath(sourceZeroPath);
                var parentAnchors = zeroLengthPrimaryAnchors
                    .Where(anchor => SourceJolietPathMatchesPrimaryEntry(sourceParent, ParentIsoPath(anchor.PrimaryPath), leafIsFile: false))
                    .ToArray();
                if (parentAnchors.Length == 0)
                    continue;

                long[] extents = parentAnchors.Select(anchor => anchor.Record.ExtentLba).Distinct().ToArray();
                if (extents.Length != 1)
                    continue;

                DicFileRecord template = parentAnchors
                    .Select(anchor => anchor.Record)
                    .OrderBy(record => record.Sequence)
                    .First();

                files.Add(template with
                {
                    Path = sourceZeroPath,
                    OriginalPath = template.OriginalPath ?? template.Path,
                    Sequence = int.MaxValue,
                    SupplementaryOnlyZeroLengthAlias = true
                });
                supplementaryOnlyZeroLengthAliases++;
            }
        }

        if (supplementaryOnlyZeroLengthAliases > 0)
        {
            warnings.Add(
                $"Recovered {supplementaryOnlyZeroLengthAliases:N0} supplementary-only zero-length file name(s) from the supplied Joliet source tree by mapping them to a unique DIC-proven zero-length primary extent in the same directory; v0.1.30 inserts only those aliases into Joliet identifier position while preserving all pre-existing directory-record order.");
        }

        long volumeSpaceSize = inspection.SectorCount;
        HashSet<long> existingJolietMetadata = DiscoverJolietMetadataLbas(inspection, cancellationToken);
        var metadata = new Dictionary<long, byte[]> { [svdLba] = (byte[])svdPayload!.Clone() };
        byte[]? primaryDescriptorEvidence = null;
        using (var descriptorStream = File.OpenRead(inspection.SkeletonPath))
        {
            var frame = new byte[RawSectorSize]; var payload = new byte[CookedSectorSize];
            for (long index = 16; index < Math.Min(64, inspection.SectorCount); index++)
                if (TryReadLogical2048(descriptorStream, inspection, inspection.BaseLba + index, frame, payload, cancellationToken) && IsPrimaryVolumeDescriptor(payload))
                { primaryDescriptorEvidence = (byte[])payload.Clone(); break; }
        }
        var attemptWarnings = new List<string>();
        DateTimeOffset defaultRecordingTime = TryReadIsoDirectoryTimestamp(svdPayload!.AsSpan(174, 7), out DateTimeOffset rootTime)
            ? rootTime
            : TryReadVolumeDescriptorTimestamp(svdPayload!, out DateTimeOffset svdTime)
              ? svdTime
              : files.Select(file => file.RecordingTime).FirstOrDefault(value => value is not null)
                ?? new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Preserve the original volDesc primary path-table evidence for the Joliet
        // allocator.  Earlier versions created this temporary volume with an empty
        // PrimaryPathTableRecords collection, which made the path-table-paired
        // allocator impossible to prove even though the import stage had already
        // parsed and used those exact records to synthesize the primary path table.
        // HashPath is the DIC volDesc path for DIC inspections.
        DicVolumeInfo originalVolumeEvidence = ParseVolumeDescription(inspection.HashPath, cancellationToken);
        var volume = new DicVolumeInfo(
            inspection.VolumeIdentifier,
            volumeSpaceSize,
            files,
            Array.Empty<DicFileRecord>(),
            new HashSet<long>(),
            defaultRecordingTime,
            originalVolumeEvidence.PrimaryPathTableLba,
            originalVolumeEvidence.PrimaryPathTableSize,
            originalVolumeEvidence.PrimaryPathTableRecords,
            originalVolumeEvidence.PathsReconstructedFromIdentifiers,
            inspection.DicSupplementaryDirectoryHints ?? originalVolumeEvidence.SupplementaryDirectoryHints,
            originalVolumeEvidence.PrimaryDescriptorVolumeSpaceSizes,
            originalVolumeEvidence.SupplementaryDescriptorVolumeSpaceSizes);

        if (usePrimaryNames)
            warnings.Add("JOLIET HYPOTHESIS: Using logged primary ISO9660 names and directory layout. This does not establish Joliet identities; every original whole-image hash must verify before acceptance.");
        string description = usePrimaryNames ? "unverified primary ISO9660 pathname hypothesis; whole-image hash verification required" : sourcePathsUsed > 0
            ? "validated matched Joliet source paths, with DIC primary ISO9660 extents/sizes/timestamps/flags and fresh supplementary records"
            : "DIC-supplied long-name aliases";
        CeQuadratLinkTableContext? ceQuadratLinkTable = TryReadCeQuadratLinkTableContext(inspection, cancellationToken);
        bool nativeUniformXaLayout = !usePrimaryNames && namingVariation is null &&
            recordOrderingOverride is null && pathTableOrderingOverride is null &&
            files.Count == ordinaryEntries.Length && sourcePathsUsed == ordinaryEntries.Length &&
            primaryDescriptorEvidence is { Length: >= 2048 } &&
            ReadPrimaryIdentifierForMastering(primaryDescriptorEvidence, 8, 32).Equals("CD-RTOS CD-BRIDGE", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(ReadPrimaryIdentifierForMastering(primaryDescriptorEvidence, 574, 128)) &&
            DicLoggedUniformXaLayout.Matches(inspection, ReadFillEvidence(inspection, cancellationToken), cancellationToken);
        if (!TrySynthesizeJolietMetadata(
                volume,
                metadata,
                attemptWarnings,
                out JolietRecordOrdering selectedRecordOrdering,
                out JolietPathTableOrdering selectedPathTableOrdering,
                description,
                directoryMetadata,
                ceQuadratLinkTable,
                recordOrderingOverride,
                pathTableOrderingOverride,
                !usePrimaryNames && Directory.Exists(sourceDirectory)
                    ? ReadRetainedEmptyDirectoryPaths(sourceDirectory, cancellationToken)
                    : Array.Empty<string>(), namingVariation, inspection.DicNeroProjects, primaryDescriptorEvidence,
                ReadCapturedExactJolietRootLengths(inspection, cancellationToken), nativeUniformXaLayout))
        {
            warnings.AddRange(attemptWarnings);
            warnings.Add("The reconstructed Joliet names would not fit safely in the original supplementary metadata area, so it was left unchanged.");
            return new DicJolietNameUpdateResult(false, matchedUsed, dicAliasesUsed, sourcePathsUsed, "kept existing tree", warnings);
        }

        // Exact complete Main Channel sectors recovered from the original DIC mainInfo
        // are stronger evidence than any synthesized supplementary metadata. Never allow
        // a later source tree (which may come from another pressing) to overwrite them.
        HashSet<long> exactMainInfo = inspection.DicExactMainInfoLbas?.ToHashSet() ?? new HashSet<long>();

        // A mainInfo placeholder can overlap a nonempty Joliet path table declared by the SVD. Preserve the
        // captured sector only if it has nonzero logical data. Otherwise use the validated source tree to
        // reconstruct the table.
        var zeroExactMainInfoOverrides = new List<long>();
        var nonZeroExactMainInfoOverlaps = new List<long>();
        if (exactMainInfo.Count > 0)
        {
            using var exactStream = new FileStream(
                inspection.SkeletonPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                1024 * 1024,
                FileOptions.RandomAccess);
            var rawSector = new byte[RawSectorSize];
            var logicalPayload = new byte[CookedSectorSize];

            foreach (long lba in metadata.Keys.Where(lba => lba != svdLba && exactMainInfo.Contains(lba)).OrderBy(lba => lba))
            {
                Array.Clear(logicalPayload);
                bool readable = TryReadLogical2048(exactStream, inspection, lba, rawSector, logicalPayload, cancellationToken);
                bool hasNonZeroPayload = readable && logicalPayload.Any(value => value != 0);
                if (hasNonZeroPayload)
                    nonZeroExactMainInfoOverlaps.Add(lba);
                else
                    zeroExactMainInfoOverrides.Add(lba);
            }
        }

        if (nonZeroExactMainInfoOverlaps.Count > 0)
        {
            foreach (long lba in nonZeroExactMainInfoOverlaps)
                metadata.Remove(lba);

            warnings.Add(
                $"JOLIET: Preserved {nonZeroExactMainInfoOverlaps.Count:N0} exact original mainInfo sector(s) that overlap the generated supplementary tree " +
                $"(first LBA {nonZeroExactMainInfoOverlaps[0]:N0}); synthesized Joliet was not allowed to overwrite non-zero original-pressing DIC evidence.");
        }

        if (zeroExactMainInfoOverrides.Count > 0)
        {
            warnings.Add(
                $"JOLIET: Ignored {zeroExactMainInfoOverrides.Count:N0} zero/placeholder mainInfo overlap(s) because the preserved SVD and validated Joliet tree require generated supplementary metadata there " +
                $"(first LBA {zeroExactMainInfoOverrides[0]:N0}).");
        }

        // Keep the primary ISO9660 filesystem completely isolated from the
        // supplementary Joliet rewrite. Discover the primary metadata directly
        // from the current raw image, snapshot it byte-for-byte, and reject any
        // generated Joliet layout that would overlap it.
        HashSet<long> primaryIsoMetadata = DiscoverPrimaryIsoMetadataLbas(inspection, cancellationToken);
        long[] overlap = metadata.Keys
            .Where(lba => lba != svdLba && primaryIsoMetadata.Contains(lba))
            .OrderBy(lba => lba)
            .ToArray();
        if (overlap.Length > 0)
        {
            warnings.Add(
                $"The generated Joliet tree would overlap {overlap.Length:N0} primary ISO9660 metadata sector(s) " +
                $"(first overlap LBA {overlap[0]:N0}); the update was rejected so the primary ISO tree remains untouched.");
            return new DicJolietNameUpdateResult(false, matchedUsed, dicAliasesUsed, sourcePathsUsed, "overlap rejected", warnings);
        }

        Dictionary<long, byte[]>? primarySnapshot = previewPatches is null
            ? SnapshotRawSectors(inspection, primaryIsoMetadata, cancellationToken) : null;

        // A different record ordering can change directory-sector packing and, in
        // turn, the set of supplementary sectors used by the generated tree. The
        // candidate starts as a copy of the default rebuild, so explicitly clear any
        // old generated Joliet metadata sector which the alternative layout no longer
        // uses. Otherwise stale default-order records could survive outside the new
        // tree and make an otherwise correct candidate fail its whole-image hashes.
        long[] staleJolietMetadata = existingJolietMetadata
            .Where(lba => !metadata.ContainsKey(lba))
            .Where(lba => !primaryIsoMetadata.Contains(lba))
            .Where(lba => !exactMainInfo.Contains(lba))
            .Where(lba => inspection.DicExactRawSectorOverrides?.ContainsKey(lba) != true)
            .OrderBy(lba => lba)
            .ToArray();
        foreach (long lba in staleJolietMetadata)
            metadata[lba] = new byte[CookedSectorSize];
        if (staleJolietMetadata.Length > 0)
        {
            warnings.Add(
                $"JOLIET: Cleared {staleJolietMetadata.Length:N0} stale supplementary metadata sector(s) left by the prior generated layout before installing this candidate.");
        }

        PatchRawMetadataSectors(inspection, metadata, cancellationToken, previewPatches);
        if (primarySnapshot is not null) RestoreRawSectors(inspection, primarySnapshot, cancellationToken);

        warnings.Add(
            $"Primary ISO9660 metadata was preserved byte-for-byte while Joliet metadata was reconstructed ({primaryIsoMetadata.Count:N0} protected filesystem-metadata sector(s)).");
        if (sourcePathsUsed > 0)
            warnings.Add($"Used {sourcePathsUsed:N0} validated Joliet source pathname(s) to recover supplementary names/casing while retaining DIC primary extents and sizes.");
        if (dicAliasesUsed > 0)
            warnings.Add($"Used DIC-supplied long-name aliases for {dicAliasesUsed:N0} file pathname(s).");
        if (zeroLengthPrimaryNameFallbacks > 0)
            warnings.Add(
                $"Used the primary ISO9660 pathname as a conservative Joliet-name fallback for {zeroLengthPrimaryNameFallbacks:N0} zero-length file(s) that had no source payload/pathname. " +
                "This fallback is used only when the primary pathname contains no '~' short-name alias.");
        warnings.AddRange(attemptWarnings);

        return new DicJolietNameUpdateResult(
            true,
            matchedUsed,
            dicAliasesUsed,
            sourcePathsUsed,
            usePrimaryNames ? "primary ISO9660 pathname hypothesis" : "validated Joliet source paths -> DIC primary ISO records",
            warnings)
        {
            RecordOrdering = selectedRecordOrdering,
            PathTableOrdering = selectedPathTableOrdering
        };
    }

    private static bool SourcePathIsInsideDirectory(string sourcePath, string sourceDirectory)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(sourceDirectory))
            return false;

        try
        {
            string relative = Path.GetRelativePath(Path.GetFullPath(sourceDirectory), Path.GetFullPath(sourcePath));
            return !Path.IsPathRooted(relative) &&
                   !relative.Equals("..", StringComparison.Ordinal) &&
                   !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                   !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSafeZeroLengthPrimaryJolietFallback(string isoPath)
    {
        string normalized = NormalizeIsoPath(isoPath);
        string[] components = normalized.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (components.Length == 0)
            return false;

        // A '~' component is explicit evidence that the primary name may be a
        // generated short alias, so it is not trustworthy enough to stand in for
        // an unknown Joliet name.  Unaliased primary names are
        // safe conservative fallbacks for zero-byte entries with no source payload.
        return components.All(component => !component.Contains('~'));
    }

    internal static bool SourceJolietPathMatchesPrimaryEntry(string sourcePath, string isoPath, bool leafIsFile = true)
    {
        string[] source = NormalizeIsoPath(sourcePath).Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] target = NormalizeIsoPath(isoPath).Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (source.Length != target.Length || source.Length == 0)
            return false;

        for (int i = 0; i < source.Length; i++)
        {
            bool isFile = leafIsFile && i == source.Length - 1;
            string sourceComponent = Regex.Replace(source[i], @";\d+$", string.Empty);
            string targetComponent = Regex.Replace(target[i], @";\d+$", string.Empty);
            if (!JolietComponentMatchesPrimaryComponent(sourceComponent, targetComponent, isFile))
                return false;
        }
        return true;
    }


    private static bool SourceJolietPathMatchesPrimaryCollisionAlias(string sourcePath, string isoPath)
    {
        string[] source = NormalizeIsoPath(sourcePath).Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] target = NormalizeIsoPath(isoPath).Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (source.Length != target.Length || source.Length == 0)
            return false;

        // Parent directories must still project normally. Only the file leaf is allowed
        // to use the numbered ISO9660 collision discriminator.
        for (int i = 0; i < source.Length - 1; i++)
        {
            string sourceComponent = Regex.Replace(source[i], @";\d+$", string.Empty);
            string targetComponent = Regex.Replace(target[i], @";\d+$", string.Empty);
            if (!JolietComponentMatchesPrimaryComponent(sourceComponent, targetComponent, isFile: false))
                return false;
        }

        string sourceLeaf = Regex.Replace(source[^1].Normalize(NormalizationForm.FormC), @";\d+$", string.Empty);
        string targetLeaf = Regex.Replace(target[^1].Normalize(NormalizationForm.FormC), @";\d+$", string.Empty);
        string projected = JolietNameProjection.ToIsoLevel1(sourceLeaf, isFile: true);

        static (string Stem, string Extension) SplitFileComponent(string value)
        {
            int dot = value.LastIndexOf('.');
            return dot > 0 && dot < value.Length - 1
                ? (value[..dot], value[(dot + 1)..])
                : (value, string.Empty);
        }

        (string projectedStem, string projectedExtension) = SplitFileComponent(projected);
        (string targetStem, string targetExtension) = SplitFileComponent(targetLeaf.ToUpperInvariant());
        if (!projectedExtension.Equals(targetExtension, StringComparison.OrdinalIgnoreCase))
            return false;
        if (projectedStem.Equals(targetStem, StringComparison.OrdinalIgnoreCase))
            return false;

        int commonPrefixLength = 0;
        int comparableLength = Math.Min(projectedStem.Length, targetStem.Length);
        while (commonPrefixLength < comparableLength &&
               char.ToUpperInvariant(projectedStem[commonPrefixLength]) == char.ToUpperInvariant(targetStem[commonPrefixLength]))
        {
            commonPrefixLength++;
        }

        if (commonPrefixLength == 0 ||
            commonPrefixLength >= projectedStem.Length ||
            commonPrefixLength >= targetStem.Length)
        {
            return false;
        }

        string displacedProjection = projectedStem[commonPrefixLength..];
        string discriminator = targetStem[commonPrefixLength..];
        return displacedProjection.Length == discriminator.Length &&
               displacedProjection.All(ch => ch == '_') &&
               discriminator.All(char.IsDigit) &&
               discriminator[0] >= '2';
    }

    private static bool JolietComponentMatchesPrimaryComponent(string sourceComponent, string targetComponent, bool isFile)
    {
        if (isFile && SkeletonResurrectionService.DotFileProjectsToPrimary(sourceComponent, targetComponent)) return true;
        string source = sourceComponent.Normalize(NormalizationForm.FormC);
        string target = targetComponent.Normalize(NormalizationForm.FormC);
        if (isFile && target.Length > 1 && target[^1] == '.')
            target = target[..^1];

        if (source.Equals(target, StringComparison.OrdinalIgnoreCase))
            return true;
        if (JolietNameProjection.ToIsoLevel1(source, isFile).Equals(target, StringComparison.OrdinalIgnoreCase))
            return true;
        if (isFile)
        {
            int extensionDot = source.LastIndexOf('.');
            if (extensionDot > 0 && source[..extensionDot].Contains('.'))
            {
                string withoutStemDots = source[..extensionDot].Replace(".", string.Empty, StringComparison.Ordinal)
                    + source[extensionDot..];
                if (JolietNameProjection.ToIsoLevel1(withoutStemDots, true).Equals(target, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        if (JolietNameProjection.ToIsoLevel2(source, isFile).Equals(target, StringComparison.OrdinalIgnoreCase))
            return true;
        if (JolietNameProjection.ElidePunctuation(source, isFile).Equals(target, StringComparison.OrdinalIgnoreCase))
            return true;
        if (JolietNameProjection.ToIsoLevel1(JolietNameProjection.ElidePunctuation(source, isFile), isFile)
            .Equals(target, StringComparison.OrdinalIgnoreCase))
            return true;
        if (JolietNameProjection.RemoveSeparators(source, isFile)
            .Equals(JolietNameProjection.RemoveSeparators(target, isFile), StringComparison.OrdinalIgnoreCase))
            return true;
        return JolietNameProjection.MatchesNumericShortAlias(source, target, isFile);
    }

    private static bool TryResolvePrimaryDirectoryMetadata(
        string jolietPath,
        IReadOnlyDictionary<string, PrimaryDirectoryMetadata> primaryDirectoryMetadata,
        out PrimaryDirectoryMetadata metadata)
    {
        string normalized = NormalizeIsoPath(jolietPath);
        if (primaryDirectoryMetadata.TryGetValue(normalized, out metadata!))
            return true;

        var matches = primaryDirectoryMetadata
            .Where(pair => SourceJolietPathMatchesPrimaryEntry(normalized, pair.Key, leafIsFile: false))
            .Take(2)
            .ToArray();
        if (matches.Length == 1)
        {
            metadata = matches[0].Value;
            return true;
        }

        metadata = default!;
        return false;
    }

    private static string SelectDicIsoPath(SkeletonContentEntry entry)
    {
        string[] aliases = GetDicLoggedAliases(entry);
        // Prefer the shortest/most DOS-like path for the primary ISO identity.
        return aliases
            .OrderBy(DicIsoPathScore)
            .ThenBy(path => path.Length)
            .FirstOrDefault() ?? NormalizeIsoPath(entry.Path);
    }

    private static string SelectDicJolietPath(SkeletonContentEntry entry)
    {
        string[] aliases = GetDicLoggedAliases(entry);
        // Prefer a non-8.3, mixed/lower-case, longer pathname when DIC logged one.
        return aliases
            .OrderByDescending(PathQuality)
            .ThenByDescending(path => path.Length)
            .FirstOrDefault() ?? NormalizeIsoPath(entry.Path);
    }

    private static string[] GetDicLoggedAliases(SkeletonContentEntry entry)
    {
        return new[] { entry.Path }
            .Concat(entry.PathAliases ?? Array.Empty<string>())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizeIsoPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static int DicIsoPathScore(string path)
    {
        string[] components = NormalizeIsoPath(path)
            .Trim('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        int score = 0;
        foreach (string component in components)
        {
            string clean = Regex.Replace(component, @";\d+$", string.Empty);
            if (!LooksLikeIso83Name(clean)) score += 100;
            if (clean.Any(char.IsLower)) score += 10;
            score += clean.Length;
        }
        return score;
    }

    private static bool LooksLikeIso83Name(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        string name = value;
        int dot = name.LastIndexOf('.');
        string stem = dot >= 0 ? name[..dot] : name;
        string ext = dot >= 0 ? name[(dot + 1)..] : string.Empty;
        if (stem.Length > 8 || ext.Length > 3) return false;
        return stem.All(IsIso83Character) && ext.All(IsIso83Character);
    }

    private static bool IsIso83Character(char ch)
    {
        if (char.IsLetterOrDigit(ch)) return true;
        return ch is '_' or '~' or '$' or '%' or '-' or '@' or '!' or '#' or '&' or '(' or ')' or '{' or '}' or '^' or '`' or '\'';
    }
    private static string GetIsoFilename(string path)
    {
        string normalized = NormalizeIsoPath(path);
        int slash = normalized.LastIndexOf('/');
        return slash < 0 ? normalized.TrimStart('/') : normalized[(slash + 1)..];
    }
    internal static bool MatchMethodTrustsRelativePath(string method)
        => method.Contains("Joliet", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("ISO9660 exact relative path+filename+size", StringComparison.OrdinalIgnoreCase) ||
           MatchMethodProvesJolietIdentity(method);

    internal static string? TryResolveZeroLengthJolietPath(string primaryPath,
        IReadOnlyList<SkeletonContentEntry> entries, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        IReadOnlyList<string> sourceZeroPaths)
    {
        static string Parent(string path)
        {
            string normalized = NormalizeIsoPath(path);
            int slash = normalized.LastIndexOf('/');
            return slash <= 0 ? "/" : normalized[..slash];
        }
        string parent = Parent(primaryPath);
        int zeroRecords = entries.Count(entry => entry.DataLength == 0 &&
            Parent(SelectDicIsoPath(entry)).Equals(parent, StringComparison.OrdinalIgnoreCase));
        // The selected source root already identifies the disc root. It does
        // not need a nonempty sibling file to establish that parent identity.
        string[] sourceParents = parent == "/" ? ["/"] : matches.Values.Where(match => match.Entry.DataLength > 0 &&
                Parent(SelectDicIsoPath(match.Entry)).Equals(parent, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(match.SourceRelativePath) && MatchMethodTrustsRelativePath(match.MatchMethod))
            .Select(match => Parent(match.SourceRelativePath!)).Distinct(StringComparer.Ordinal).ToArray();
        if (sourceParents.Length != 1)
        {
            // A directory containing only empty files has no payload anchor.
            // Walk up to a proven ancestor, then require a unique compatible
            // retained source suffix; keep its actual names and casing.
            string[] components = parent.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int depth = components.Length - 1; depth >= 0; depth--)
            {
                string ancestor = "/" + string.Join('/', components.Take(depth));
                var evidence = matches.Values.Where(m => m.Entry.DataLength > 0 &&
                    !string.IsNullOrWhiteSpace(m.SourceRelativePath) && MatchMethodTrustsRelativePath(m.MatchMethod))
                    .Select(m => (Primary: SelectDicIsoPath(m.Entry).Trim('/').Split('/'),
                        Source: NormalizeIsoPath(m.SourceRelativePath!).Trim('/').Split('/')))
                    .Where(m => m.Primary.Length == m.Source.Length && m.Primary.Length > depth &&
                        ("/" + string.Join('/', m.Primary.Take(depth))).Equals(ancestor, StringComparison.OrdinalIgnoreCase))
                    .Select(m => "/" + string.Join('/', m.Source.Take(depth))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (evidence.Length != 1) continue;
                string suffix = string.Join('/', components.Skip(depth));
                var sameParent = sourceZeroPaths.Where(path =>
                {
                    string sourceParent = Parent(path);
                    if (depth > 0 && !sourceParent.StartsWith(evidence[0] + "/", StringComparison.OrdinalIgnoreCase)) return false;
                    string remainder = sourceParent[evidence[0].Length..].Trim('/');
                    return SourceJolietPathMatchesPrimaryEntry("/" + remainder, "/" + suffix, leafIsFile: false);
                }).Distinct(StringComparer.Ordinal).ToArray();
                var retained = sameParent.Where(path => SourceJolietPathMatchesPrimaryEntry(
                    "/" + path[(path.LastIndexOf('/') + 1)..],
                    "/" + primaryPath[(primaryPath.LastIndexOf('/') + 1)..])).ToArray();
                if (retained.Length == 1) return retained[0];
                // Apply the existing unique residual identity rule to an
                // empty-only child too, after its ancestor/suffix was proven.
                if (zeroRecords == 1 && sameParent.Length == 1) return sameParent[0];
            }
            return null;
        }
        string[] candidates = sourceZeroPaths.Where(path => Parent(path).Equals(sourceParents[0], StringComparison.Ordinal)).ToArray();
        string[] projected = candidates.Where(path => SourceJolietPathMatchesPrimaryEntry(path, primaryPath)).ToArray();
        if (projected.Length == 1) return projected[0];
        // A zero-byte file has no payload identity. A unique residual zero-byte
        // record in a proven parent can still supply its source-relative name.
        return zeroRecords == 1 && candidates.Length == 1 ? candidates[0] : null;
    }

    internal static bool MatchedJolietPathCanBeUsed(
        string sourcePath,
        string isoPath,
        string matchMethod,
        bool forceMatchedJolietNames)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;
        if (forceMatchedJolietNames)
            return true;
        if (!MatchMethodTrustsRelativePath(matchMethod))
            return false;

        string normalized = NormalizeIsoPath(sourcePath);
        if (MatchMethodProvesJolietIdentity(matchMethod) ||
            SourceJolietPathMatchesPrimaryEntry(normalized, isoPath))
        {
            return true;
        }

        return MatchMethodTrustsCollisionAliasPath(matchMethod) &&
               SourceJolietPathMatchesPrimaryCollisionAlias(normalized, isoPath);
    }

    // These matchers only succeed after they have uniquely established a source-file
    // identity in the correct parent directory. They therefore also prove the recovered
    // source-relative pathname for Joliet synthesis, even when the primary ISO9660 short
    // alias bears no reversible textual relationship to the long filename.
    internal static string RestoreLoggedLiteralTrailingDots(string candidatePath, string primaryPath)
    {
        string primaryLeaf = primaryPath.Replace('\\', '/').Split('/').Last();
        string candidateLeaf = candidatePath.Replace('\\', '/').Split('/').Last();
        return primaryLeaf.EndsWith('.') && !primaryLeaf.Contains('~') &&
            candidateLeaf.Equals(primaryLeaf.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            ? candidatePath + primaryLeaf[primaryLeaf.TrimEnd('.').Length..] : candidatePath;
    }

    internal static IReadOnlySet<long> ReadZeroPrimaryIdentifierPaddingExtents(SkeletonInspectionResult inspection, CancellationToken token)
    {
        var metadata = ReadPrimaryDirectoryMetadata(inspection, token);
        return inspection.Entries.Where(e => !e.IsSpecial && metadata.TryGetValue(e.Path, out var record) && record.IdentifierPadding == 0)
            .Select(e => (long)e.ExtentLba).ToHashSet();
    }

    internal static int ReadUniformPrimaryZeroPadding(SkeletonInspectionResult inspection, CancellationToken token)
    {
        var metadata = ReadPrimaryDirectoryMetadata(inspection, token);
        var tails = metadata.Values.SelectMany(m => new[] { m.SystemUse, m.SelfSystemUse, m.ParentLinkSystemUse })
            .Where(bytes => bytes is { Length: > 0 }).Select(bytes => bytes!).ToArray();
        if (tails.Length < 3 || tails.Any(bytes => bytes.Length > 32 || bytes.Any(b => b != 0)) ||
            tails.Select(bytes => bytes.Length).Distinct().Count() != 1) return 0;
        return tails[0].Length;
    }

    internal static bool MatchMethodProvesJolietIdentity(string method)
        => method.Equals(SkeletonResurrectionService.CompleteOpaqueParentMatchMethod, StringComparison.OrdinalIgnoreCase) ||
           method.Equals(SkeletonResurrectionService.ProvenParentLiteralMatchMethod, StringComparison.OrdinalIgnoreCase) ||
           method.Equals("DIC whole-image hash-verified ambiguous source", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("Joliet collision alias -> DIC primary ISO9660 record + exact unique size", StringComparison.OrdinalIgnoreCase) ||
           method.EndsWith(" + mapped Joliet pathname", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("Donor Joliet pathname -> DIC primary ISO9660 record + exact path+size", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("Same-directory exact size + unique DIC recording timestamp", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("Same-directory exact size + DIC-proven ordinal Joliet extent order", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("Same-directory exact size + DIC-proven local extent/name bracket", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("Same-directory exact size + DIC-proven numeric alias name rank", StringComparison.OrdinalIgnoreCase) ||
           method.Equals(SkeletonResurrectionService.ClosedLiteralAliasMatchMethod, StringComparison.OrdinalIgnoreCase) ||
           method.Equals(SkeletonResurrectionService.CompleteTruncatedLiteralMatchMethod, StringComparison.OrdinalIgnoreCase) ||
           method.Equals("DIC-proven compacted collision family + exact sizes and timestamps", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("Same-directory unique zero-byte source identity + proven Joliet parent", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("Joliet Level-1 collision directory: source lexical rank -> DIC extent rank + exact per-pair size", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("Same-directory exact size + proven numeric alias identity across sibling extensions", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("DICSimulator WINDOWS_NT_HASHED_83_EXACT", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("DICSimulator WINDOWS_NT_HASHED_83_PATH_CHAIN_EXACT", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("DICSimulator PREFIX3_HEX_ORDINAL_PATH_CHAIN", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("DICSimulator NATIVE_WIDTH_HEX_ORDINAL_PATH_CHAIN", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("DICSimulator WINDOWS_NT_HASHED_83_FROM_PROVEN_DISC_PROFILE", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("DICSimulator PROVEN_PARENT_RESCAN_SIZE_TIMESTAMP", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("DICSimulator PROVEN_PARENT_STRICT_ALIAS_SIZE_TIMESTAMP", StringComparison.OrdinalIgnoreCase) ||
           method.Equals("DICSimulator RESIDUAL_MUTUAL_UNIQUE_SIZE_TIMESTAMP", StringComparison.OrdinalIgnoreCase);

    private static bool MatchMethodTrustsCollisionAliasPath(string method)
        => method.Equals(
               "Joliet collision alias -> DIC primary ISO9660 record + exact unique size",
               StringComparison.OrdinalIgnoreCase) ||
           MatchMethodProvesJolietIdentity(method);
    private static bool TryReadJolietSvdFromSkeleton(
        SkeletonInspectionResult inspection,
        out long svdLba,
        out byte[]? payload,
        CancellationToken cancellationToken)
    {
        svdLba = -1;
        payload = null;
        long scanEnd = Math.Min(inspection.SectorCount, 64);
        byte[] sector = new byte[RawSectorSize];
        byte[] candidate = new byte[CookedSectorSize];

        using var stream = new FileStream(
            inspection.SkeletonPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.SequentialScan);

        for (long sectorIndex = 0; sectorIndex < scanEnd; sectorIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long lba = inspection.BaseLba + sectorIndex;
            if (!TryReadLogical2048(stream, inspection, lba, sector, candidate, cancellationToken))
                continue;

            if (!IsJolietSupplementaryDescriptor(candidate))
                continue;

            svdLba = lba;
            payload = (byte[])candidate.Clone();
            return true;
        }

        return false;
    }

    internal static int CeQuadratBridgePayloadOffset(ReadOnlySpan<byte> sector)
        => sector.Length < RawSectorSize ? -1 : sector[15] == 1 ? 16 :
            sector[15] == 2 && (sector[18] & 0x20) == 0 && sector.Slice(16, 4).SequenceEqual(sector.Slice(20, 4)) ? 24 : -1;

    private static CeQuadratLinkTableContext? TryReadCeQuadratLinkTableContext(
        SkeletonInspectionResult inspection,
        CancellationToken cancellationToken)
    {
        // CeQuadrat's private bridge has only been characterized on raw CD images.
        // Cooked DVD recovery does not need it and must not interpret 2048-byte sectors
        // using raw-sector offsets.
        if (inspection.ImageKind != SkeletonImageKind.Raw2352)
            return null;

        byte[] sector = new byte[RawSectorSize];
        byte[]? pvd = null;
        long pvdLba = -1;
        long terminatorLba = -1;

        using var stream = new FileStream(
            inspection.SkeletonPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            256 * 1024,
            FileOptions.RandomAccess);

        long scanEnd = Math.Min(inspection.SectorCount, 64);
        for (long sectorIndex = 0; sectorIndex < scanEnd; sectorIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            stream.Position = sectorIndex * RawSectorSize;
            ReadExactly(stream, sector, cancellationToken);
            int userOffset = sector[15] == 1 ? 16 : sector[15] == 2 ? 24 : -1;
            if (userOffset < 0)
                continue;

            ReadOnlySpan<byte> payload = sector.AsSpan(userOffset, CookedSectorSize);
            long absoluteLba = inspection.BaseLba + sectorIndex;
            if (pvd is null && IsPrimaryVolumeDescriptor(payload))
            {
                pvd = payload.ToArray();
                pvdLba = absoluteLba;
            }
            if (IsVolumeDescriptorTerminator(payload))
                terminatorLba = absoluteLba;
        }

        if (pvd is null || pvdLba < 0 || terminatorLba < 0)
            return null;

        string preparer = ReadIsoAsciiField(pvd, 446, 128);
        if (!IsCeQuadratPreparer(preparer))
            return null;

        uint pathTableSize = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(132, 4));
        uint primaryTypeLPathTableLba = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(140, 4));
        if (pathTableSize == 0 || primaryTypeLPathTableLba == 0 || pathTableSize > 1024 * 1024)
            return null;

        // The private bridge can span multiple sectors between the descriptor terminator and primary Type-L
        // path table.
        long linkTableLba = terminatorLba + 1;
        long linkTableEndLba = primaryTypeLPathTableLba;
        long reservedSectorCount64 = linkTableEndLba - linkTableLba;
        if (reservedSectorCount64 <= 0 || reservedSectorCount64 > 64)
            return null;
        int reservedSectorCount = checked((int)reservedSectorCount64);

        long relativeLinkTableLba = checked(linkTableLba - inspection.BaseLba);
        if (relativeLinkTableLba < 0 || relativeLinkTableLba >= inspection.SectorCount)
            return null;

        // The ordinary synthetic skeleton has all-zero Mode 1 payloads here on
        // the first Joliet preparation pass.  A later pass may encounter the exact
        // CeQuadrat bridge that *we just synthesized*.  Parse and retain that table
        // instead of disabling the CeQuadrat allocator on the rebuild pass.  An
        // original/donor-supplied bridge is even stronger evidence and is handled the
        // same way.
        byte[] existingLinkBytes = new byte[checked(reservedSectorCount * CookedSectorSize)];
        bool mode2Bridge = false;
        for (int sectorIndex = 0; sectorIndex < reservedSectorCount; sectorIndex++)
        {
            long relativeLba = relativeLinkTableLba + sectorIndex;
            if (relativeLba < 0 || relativeLba >= inspection.SectorCount)
                return null;
            stream.Position = relativeLba * RawSectorSize;
            ReadExactly(stream, sector, cancellationToken);
            int userOffset = CeQuadratBridgePayloadOffset(sector);
            if (userOffset < 0) return null;
            mode2Bridge |= sector[15] == 2;
            sector.AsSpan(userOffset, CookedSectorSize).CopyTo(existingLinkBytes.AsSpan(sectorIndex * CookedSectorSize));
        }

        ReadOnlySpan<byte> existingLinkPayload = existingLinkBytes;
        bool linkPayloadIsZero = true;
        for (int i = 0; i < existingLinkPayload.Length; i++)
        {
            if (existingLinkPayload[i] != 0x00)
            {
                linkPayloadIsZero = false;
                break;
            }
        }

        IReadOnlyDictionary<uint, uint>? existingJolietByPrimary = null;
        if (!linkPayloadIsZero)
        {
            ReadOnlySpan<byte> signature = "CeQuadrat Joliet directory link table"u8;
            if (!existingLinkPayload.StartsWith(signature) || existingLinkPayload.Length < 48)
                return null;

            uint pairCount = BinaryPrimitives.ReadUInt32LittleEndian(existingLinkPayload.Slice(44, 4));
            if (pairCount == 0 || 48L + pairCount * 8L > existingLinkPayload.Length)
                return null;

            var parsedPairs = new Dictionary<uint, uint>();
            int pairOffset = 48;
            for (uint i = 0; i < pairCount; i++)
            {
                uint jolietLba = BinaryPrimitives.ReadUInt32LittleEndian(existingLinkPayload.Slice(pairOffset, 4));
                uint primaryLba = BinaryPrimitives.ReadUInt32LittleEndian(existingLinkPayload.Slice(pairOffset + 4, 4));
                if (jolietLba == 0 || primaryLba == 0 || !parsedPairs.TryAdd(primaryLba, jolietLba))
                    return null;
                pairOffset += 8;
            }
            existingJolietByPrimary = parsedPairs;
        }

        long relativePathTableLba = checked((long)primaryTypeLPathTableLba - inspection.BaseLba);
        if (relativePathTableLba < 0 || relativePathTableLba >= inspection.SectorCount)
            return null;

        int tableBytes = checked((int)pathTableSize);
        byte[] pathTable = new byte[tableBytes];
        int copied = 0;
        long tableSector = relativePathTableLba;
        while (copied < tableBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tableSector >= inspection.SectorCount)
                return null;

            stream.Position = tableSector * RawSectorSize;
            ReadExactly(stream, sector, cancellationToken);
            int userOffset = sector[15] == 1 ? 16 : sector[15] == 2 ? 24 : -1;
            if (userOffset < 0)
                return null;

            int count = Math.Min(CookedSectorSize, tableBytes - copied);
            sector.AsSpan(userOffset, count).CopyTo(pathTable.AsSpan(copied, count));
            copied += count;
            tableSector++;
        }

        var extents = new List<uint>();
        int offset = 0;
        while (offset < pathTable.Length)
        {
            if (pathTable.Length - offset < 8)
                return null;

            int identifierLength = pathTable[offset];
            if (identifierLength <= 0)
                return null;

            int recordLength = 8 + identifierLength + (identifierLength & 1);
            if (offset + recordLength > pathTable.Length)
                return null;

            uint extent = BinaryPrimitives.ReadUInt32LittleEndian(pathTable.AsSpan(offset + 2, 4));
            if (extent == 0)
                return null;
            extents.Add(extent);
            offset += recordLength;
        }

        if (extents.Count == 0 || extents.Distinct().Count() != extents.Count)
            return null;

        if (existingJolietByPrimary is not null &&
            !existingJolietByPrimary.Keys.ToHashSet().SetEquals(extents))
            return null;

        return new CeQuadratLinkTableContext(linkTableLba, reservedSectorCount, extents, existingJolietByPrimary, mode2Bridge);
    }

    private static bool IsCeQuadratPreparer(string value)
        => value.Contains("CEQUADRAT", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("CEQUDRAT", StringComparison.OrdinalIgnoreCase) ||
           value.Contains("WINONCD", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyDictionary<string, PrimaryDirectoryMetadata> ReadPrimaryDirectoryMetadata(
        SkeletonInspectionResult inspection,
        CancellationToken cancellationToken)
    {
        var result = new PrimaryDirectoryMetadataIndex();

        static byte[]? ReadSystemUse(ReadOnlySpan<byte> record, int identifierLength)
        {
            int start = 33 + identifierLength + ((identifierLength & 1) == 0 ? 1 : 0);
            if (start >= record.Length)
                return null;
            return record.Slice(start).ToArray();
        }

        byte[] sector = new byte[RawSectorSize];
        byte[] payload = new byte[CookedSectorSize];
        byte[]? pvd = null;

        using var stream = new FileStream(
            inspection.SkeletonPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            1024 * 1024,
            FileOptions.RandomAccess);

        long scanEnd = Math.Min(inspection.SectorCount, 64);
        for (long sectorIndex = 0; sectorIndex < scanEnd; sectorIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long lba = inspection.BaseLba + sectorIndex;
            if (!TryReadLogical2048(stream, inspection, lba, sector, payload, cancellationToken))
                continue;
            if (payload[0] == 1 && payload[1] == (byte)'C' && payload[2] == (byte)'D' &&
                payload[3] == (byte)'0' && payload[4] == (byte)'0' && payload[5] == (byte)'1' && payload[6] == 1)
            {
                pvd = (byte[])payload.Clone();
                break;
            }
        }

        if (pvd is null || pvd.Length < 190)
            return result;

        uint rootLba = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(158, 4));
        uint rootLength = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(166, 4));
        byte rootFlags = pvd[181];
        byte[] rootRawTime = pvd.AsSpan(174, 7).ToArray();
        DateTimeOffset rootTime = TryReadIsoDirectoryTimestamp(rootRawTime, out DateTimeOffset parsedRootTime)
            ? parsedRootTime
            : new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Extent/length/flags are independent structural evidence.  A malformed
        // ISO9660 recording timestamp (for example 1900-00-00 00:00:00) must not
        // discard the root geometry needed to reconstruct supplementary metadata.
        result["/"] = new PrimaryDirectoryMetadata(
            rootTime,
            rootFlags,
            RawRecordingTime: rootRawTime,
            PrimaryExtentLba: rootLba,
            PrimaryDataLength: rootLength,
            PrimaryPath: "/");
        result.AddDirectory(rootLba, rootLba, result["/"]);

        var queue = new Queue<(string Path, long Lba, long Length)>();
        var seen = new HashSet<long>();
        if (rootLba > 0 && rootLength > 0)
            queue.Enqueue(("/", rootLba, rootLength));

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string path, long dirLba, long dirLength) = queue.Dequeue();
            if (!seen.Add(dirLba))
                continue;

            long sectors = Math.Max(1, DivideRoundUp(dirLength, CookedSectorSize));
            byte[] bytes = new byte[checked((int)(sectors * CookedSectorSize))];
            bool complete = true;
            for (long i = 0; i < sectors; i++)
            {
                if (!TryReadLogical2048(stream, inspection, dirLba + i, sector, payload, cancellationToken))
                {
                    complete = false;
                    break;
                }
                Buffer.BlockCopy(payload, 0, bytes, checked((int)(i * CookedSectorSize)), CookedSectorSize);
            }
            if (!complete)
                continue;

            int limit = checked((int)Math.Min((long)bytes.Length, dirLength));
            int position = 0;
            bool validSelf = false, validParent = false, validRecords = true;
            while (position < limit)
            {
                int withinSector = position % CookedSectorSize;
                int recordLength = bytes[position];
                if (recordLength == 0)
                {
                    position += CookedSectorSize - withinSector;
                    continue;
                }
                if (recordLength < 34 || withinSector + recordLength > CookedSectorSize || position + recordLength > limit)
                {
                    validRecords = false;
                    break;
                }

                ReadOnlySpan<byte> record = bytes.AsSpan(position, recordLength);
                byte flags = record[25];
                int identifierLength = record[32];
                uint recordExtent = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(2, 4));
                uint recordBytes = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(10, 4));
                bool consistentGeometry = recordExtent == BinaryPrimitives.ReadUInt32BigEndian(record.Slice(6, 4)) &&
                    recordBytes == BinaryPrimitives.ReadUInt32BigEndian(record.Slice(14, 4));
                validRecords &= consistentGeometry && identifierLength > 0 && 33 + identifierLength <= recordLength;
                if (identifierLength > 0 && 33 + identifierLength <= recordLength)
                {
                    ReadOnlySpan<byte> identifier = record.Slice(33, identifierLength);
                    bool dot = identifierLength == 1 && identifier[0] == 0;
                    bool dotdot = identifierLength == 1 && identifier[0] == 1;

                    if (dot)
                    {
                        validSelf = consistentGeometry && recordExtent == dirLba && recordBytes == dirLength &&
                            (flags & (byte)IsoDirectoryRecordFlags.Directory) != 0;
                        // The parent entry and internal dot record can carry different timestamps. Preserve both, including a
                        // zero timestamp.
                        DateTimeOffset ownTime = TryReadIsoDirectoryTimestamp(record.Slice(18, 7), out DateTimeOffset parsedOwnTime)
                            ? parsedOwnTime
                            : result.Directories.TryGetValue(dirLba, out PrimaryDirectoryMetadata? prior)
                                ? prior.RecordingTime
                                : new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);
                        byte[]? ownSystemUse = ReadSystemUse(record, identifierLength);
                        byte[] ownRawTime = record.Slice(18, 7).ToArray();

                        if (result.Directories.TryGetValue(dirLba, out PrimaryDirectoryMetadata? existing))
                        {
                            PrimaryDirectoryMetadata updated = existing with
                            {
                                SelfRecordingTime = ownTime,
                                SelfSystemUse = ownSystemUse,
                                SelfRawRecordingTime = ownRawTime,
                                SelfFlags = flags
                            };
                            result.Directories[dirLba] = updated;
                            if (result.TryGetValue(path, out var visible) && visible.PrimaryExtentLba == dirLba)
                                result[path] = updated;
                        }
                        else
                        {
                            // Root has no parent-visible entry, so its "." record is also the
                            // best available visible metadata.
                            result[path] = new PrimaryDirectoryMetadata(
                                ownTime, flags, ownSystemUse, ownRawTime,
                                ownTime, ownSystemUse, ownRawTime,
                                PrimaryExtentLba: dirLba,
                                PrimaryDataLength: dirLength,
                                PrimaryPath: path,
                                SelfFlags: flags);
                        }
                    }
                    else if (dotdot)
                    {
                        validParent = consistentGeometry && result.Parents.TryGetValue(dirLba, out long nativeParent) &&
                            recordExtent == nativeParent && (flags & (byte)IsoDirectoryRecordFlags.Directory) != 0;
                        DateTimeOffset parentLinkTime = TryReadIsoDirectoryTimestamp(record.Slice(18, 7), out DateTimeOffset parsedParentLinkTime)
                            ? parsedParentLinkTime
                            : result.Directories.TryGetValue(dirLba, out PrimaryDirectoryMetadata? prior)
                                ? prior.RecordingTime
                                : new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);
                        byte[]? parentLinkSystemUse = ReadSystemUse(record, identifierLength);
                        byte[] parentLinkRawTime = record.Slice(18, 7).ToArray();
                        uint parentLinkLength = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(10, 4));
                        long? loggedParentLength = parentLinkLength > 0 &&
                            parentLinkLength == BinaryPrimitives.ReadUInt32BigEndian(record.Slice(14, 4)) ? parentLinkLength : null;

                        if (result.Directories.TryGetValue(dirLba, out PrimaryDirectoryMetadata? existing))
                        {
                            PrimaryDirectoryMetadata updated = existing with
                            {
                                ParentLinkRecordingTime = parentLinkTime,
                                ParentLinkSystemUse = parentLinkSystemUse,
                                ParentLinkRawRecordingTime = parentLinkRawTime,
                                ParentLinkFlags = flags,
                                ParentLinkDataLength = loggedParentLength
                            };
                            result.Directories[dirLba] = updated;
                            if (result.TryGetValue(path, out var visible) && visible.PrimaryExtentLba == dirLba)
                                result[path] = updated;
                        }
                    }

                    if ((flags & (byte)IsoDirectoryRecordFlags.Directory) != 0 && !dot && !dotdot)
                    {
                        string name = Encoding.Latin1.GetString(identifier);
                        name = Regex.Replace(name, @";\d+$", string.Empty);
                        string childPath = path == "/" ? "/" + name : path.TrimEnd('/') + "/" + name;
                        DateTimeOffset childTime = TryReadIsoDirectoryTimestamp(record.Slice(18, 7), out DateTimeOffset parsedChildTime)
                            ? parsedChildTime
                            : new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);
                        uint childLba = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(2, 4));
                        uint childLength = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(10, 4));
                        result[childPath] = new PrimaryDirectoryMetadata(
                            childTime, flags, ReadSystemUse(record, identifierLength), record.Slice(18, 7).ToArray(),
                            PrimaryExtentLba: childLba, PrimaryDataLength: childLength, PrimaryPath: childPath,
                            PrimaryRecordOrder: position,
                            IdentifierPadding: identifierLength % 2 == 0 && 33 + identifierLength < record.Length ? record[33 + identifierLength] : null);
                        if (consistentGeometry)
                            result.AddDirectory(childLba, dirLba, result[childPath]);
                        if (childLba > 0 && childLength > 0 && !seen.Contains(childLba))
                            queue.Enqueue((childPath, childLba, childLength));
                    }
                    else if (!dot && !dotdot)
                    {
                        string name = Encoding.Latin1.GetString(identifier);
                        name = Regex.Replace(name, @";\d+$", string.Empty);
                        string childPath = path == "/" ? "/" + name : path.TrimEnd('/') + "/" + name;
                        if ((flags & (byte)IsoDirectoryRecordFlags.Associated) != 0)
                            childPath = $"[Associated ISO records]/{childPath.TrimStart('/')} @LBA {BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(2, 4))}";
                        DateTimeOffset childTime = TryReadIsoDirectoryTimestamp(record.Slice(18, 7), out DateTimeOffset parsedChildTime)
                            ? parsedChildTime
                            : new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);
                        result[childPath] = new PrimaryDirectoryMetadata(
                            childTime, flags, ReadSystemUse(record, identifierLength), record.Slice(18, 7).ToArray(),
                            PrimaryExtentLba: BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(2, 4)),
                            PrimaryDataLength: BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(10, 4)),
                            PrimaryPath: childPath, PrimaryRecordOrder: position,
                            IdentifierPadding: identifierLength % 2 == 0 && 33 + identifierLength < record.Length ? record[33 + identifierLength] : null,
                            RawFileIdentifier: Encoding.Latin1.GetString(identifier));
                        if (consistentGeometry && (flags & (byte)IsoDirectoryRecordFlags.Associated) == 0)
                            result.AddFile(dirLba, name, result[childPath]);
                    }
                }

                position += recordLength;
            }
            if (validSelf && validParent && validRecords)
                result.CompleteDirectories.Add(dirLba);
        }

        return result;
    }

    internal static bool TryReadIsoDirectoryTimestamp(ReadOnlySpan<byte> source, out DateTimeOffset value)
    {
        value = default;
        if (source.Length < 7)
            return false;

        int year = 1900 + source[0];
        int month = source[1];
        int day = source[2];
        int hour = source[3];
        int minute = source[4];
        int second = source[5];
        int offsetQuarters = unchecked((sbyte)source[6]);
        if (year < 1900 || year > 2155 || month < 1 || month > 12 || day < 1 ||
            day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59 ||
            offsetQuarters < -48 || offsetQuarters > 52)
            return false;

        try
        {
            value = new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.FromMinutes(offsetQuarters * 15));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static HashSet<long> DiscoverPrimaryIsoMetadataLbas(
        SkeletonInspectionResult inspection,
        CancellationToken cancellationToken)
    {
        var protectedLbas = new HashSet<long>();
        byte[] sector = new byte[RawSectorSize];
        byte[] payload = new byte[CookedSectorSize];
        long pvdLba = -1;
        byte[]? pvd = null;

        using (var stream = new FileStream(
            inspection.SkeletonPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            1024 * 1024,
            FileOptions.RandomAccess))
        {
            long scanEnd = Math.Min(inspection.SectorCount, 64);
            for (long sectorIndex = 0; sectorIndex < scanEnd; sectorIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long lba = inspection.BaseLba + sectorIndex;
                if (!TryReadLogical2048(stream, inspection, lba, sector, payload, cancellationToken))
                    continue;

                if (payload[1] != (byte)'C' || payload[2] != (byte)'D' || payload[3] != (byte)'0' ||
                    payload[4] != (byte)'0' || payload[5] != (byte)'1' || payload[6] != 1)
                    continue;

                byte descriptorType = payload[0];
                // Volume descriptors belong to the ISO metadata region.  Preserve
                // the primary descriptor and terminator; the supplementary type-2
                // descriptor is intentionally allowed to change later.
                if (descriptorType != 2)
                    protectedLbas.Add(lba);

                if (descriptorType == 1 && pvd is null)
                {
                    pvdLba = lba;
                    pvd = (byte[])payload.Clone();
                }

                if (descriptorType == 255)
                    break;
            }

            if (pvd is null)
                return protectedLbas;

            uint pathTableSize = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(132, 4));
            uint typeLPathTable = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(140, 4));
            uint optionalTypeL = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(144, 4));
            uint typeMPathTable = BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(148, 4));
            uint optionalTypeM = BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(152, 4));
            long pathTableSectors = DivideRoundUp(pathTableSize, CookedSectorSize);

            foreach (uint start in new[] { typeLPathTable, optionalTypeL, typeMPathTable, optionalTypeM })
            {
                if (start == 0) continue;
                for (long i = 0; i < pathTableSectors; i++)
                    protectedLbas.Add(start + i);
            }

            uint rootLba = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(158, 4));
            uint rootLength = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(166, 4));
            var queue = new Queue<(long Lba, long Length)>();
            var seenDirectories = new HashSet<long>();
            if (rootLba > 0 && rootLength > 0)
                queue.Enqueue((rootLba, rootLength));

            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (long dirLba, long dirLength) = queue.Dequeue();
                if (!seenDirectories.Add(dirLba))
                    continue;

                long sectorCount = Math.Max(1, DivideRoundUp(dirLength, CookedSectorSize));
                byte[] directoryBytes = new byte[checked((int)(sectorCount * CookedSectorSize))];
                bool complete = true;
                for (long i = 0; i < sectorCount; i++)
                {
                    long lba = dirLba + i;
                    protectedLbas.Add(lba);
                    if (!TryReadLogical2048(stream, inspection, lba, sector, payload, cancellationToken))
                    {
                        complete = false;
                        break;
                    }
                    Buffer.BlockCopy(payload, 0, directoryBytes, checked((int)(i * CookedSectorSize)), CookedSectorSize);
                }
                if (!complete)
                    continue;

                int limit = checked((int)Math.Min((long)directoryBytes.Length, dirLength));
                int position = 0;
                while (position < limit)
                {
                    int withinSector = position % CookedSectorSize;
                    int recordLength = directoryBytes[position];
                    if (recordLength == 0)
                    {
                        position += CookedSectorSize - withinSector;
                        continue;
                    }
                    if (recordLength < 34 || position + recordLength > limit)
                        break;

                    ReadOnlySpan<byte> record = directoryBytes.AsSpan(position, recordLength);
                    byte flags = record[25];
                    int identifierLength = record[32];
                    if ((flags & 0x02) != 0 && identifierLength > 0 && 33 + identifierLength <= recordLength)
                    {
                        ReadOnlySpan<byte> identifier = record.Slice(33, identifierLength);
                        bool dotEntry = identifierLength == 1 && (identifier[0] == 0 || identifier[0] == 1);
                        if (!dotEntry)
                        {
                            uint childLba = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(2, 4));
                            uint childLength = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(10, 4));
                            if (childLba > 0 && childLength > 0 && !seenDirectories.Contains(childLba))
                                queue.Enqueue((childLba, childLength));
                        }
                    }

                    position += recordLength;
                }
            }
        }

        return protectedLbas;
    }

    private static HashSet<long> DiscoverJolietMetadataLbas(
        SkeletonInspectionResult inspection,
        CancellationToken cancellationToken)
    {
        var metadataLbas = new HashSet<long>();
        byte[] sector = new byte[RawSectorSize];
        byte[] payload = new byte[CookedSectorSize];
        byte[]? svd = null;

        using var stream = new FileStream(
            inspection.SkeletonPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            1024 * 1024,
            FileOptions.RandomAccess);

        long scanEnd = Math.Min(inspection.SectorCount, 64);
        for (long sectorIndex = 0; sectorIndex < scanEnd; sectorIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long lba = inspection.BaseLba + sectorIndex;
            if (!TryReadLogical2048(stream, inspection, lba, sector, payload, cancellationToken))
                continue;
            if (!IsJolietSupplementaryDescriptor(payload))
                continue;

            svd = (byte[])payload.Clone();
            metadataLbas.Add(lba);
            break;
        }

        if (svd is null)
            return metadataLbas;

        uint pathTableSize = BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(132, 4));
        long pathTableSectors = DivideRoundUp(pathTableSize, CookedSectorSize);
        foreach (uint start in new[]
                 {
                     BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(140, 4)),
                     BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(144, 4)),
                     BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(148, 4)),
                     BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(152, 4))
                 })
        {
            if (start == 0)
                continue;
            for (long i = 0; i < pathTableSectors; i++)
                metadataLbas.Add(start + i);
        }

        uint rootLba = BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(158, 4));
        uint rootLength = BinaryPrimitives.ReadUInt32LittleEndian(svd.AsSpan(166, 4));
        var queue = new Queue<(long Lba, long Length)>();
        var seenDirectories = new HashSet<long>();
        if (rootLba > 0 && rootLength > 0)
            queue.Enqueue((rootLba, rootLength));

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (long directoryLba, long directoryLength) = queue.Dequeue();
            if (!seenDirectories.Add(directoryLba))
                continue;

            long directorySectors = Math.Max(1, DivideRoundUp(directoryLength, CookedSectorSize));
            byte[] directoryBytes = new byte[checked((int)(directorySectors * CookedSectorSize))];
            bool complete = true;
            for (long i = 0; i < directorySectors; i++)
            {
                long lba = directoryLba + i;
                metadataLbas.Add(lba);
                if (!TryReadLogical2048(stream, inspection, lba, sector, payload, cancellationToken))
                {
                    complete = false;
                    break;
                }
                Buffer.BlockCopy(payload, 0, directoryBytes, checked((int)(i * CookedSectorSize)), CookedSectorSize);
            }
            if (!complete)
                continue;

            int limit = checked((int)Math.Min((long)directoryBytes.Length, directoryLength));
            int position = 0;
            while (position < limit)
            {
                int withinSector = position % CookedSectorSize;
                int recordLength = directoryBytes[position];
                if (recordLength == 0)
                {
                    position += CookedSectorSize - withinSector;
                    continue;
                }
                if (recordLength < 34 || position + recordLength > limit)
                    break;

                ReadOnlySpan<byte> record = directoryBytes.AsSpan(position, recordLength);
                int identifierLength = record[32];
                if ((record[25] & (byte)IsoDirectoryRecordFlags.Directory) != 0 &&
                    identifierLength > 0 &&
                    33 + identifierLength <= recordLength)
                {
                    ReadOnlySpan<byte> identifier = record.Slice(33, identifierLength);
                    bool specialEntry = identifierLength == 1 && (identifier[0] == 0 || identifier[0] == 1);
                    if (!specialEntry)
                    {
                        uint childLba = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(2, 4));
                        uint childLength = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(10, 4));
                        if (childLba > 0 && childLength > 0 && !seenDirectories.Contains(childLba))
                            queue.Enqueue((childLba, childLength));
                    }
                }

                position += recordLength;
            }
        }

        return metadataLbas;
    }

    private static bool TryReadLogical2048(
        FileStream stream,
        SkeletonInspectionResult inspection,
        long lba,
        byte[] sector,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        long sectorIndex = lba - inspection.BaseLba;
        if (sectorIndex < 0 || sectorIndex >= inspection.SectorCount)
            return false;

        if (inspection.ImageKind == SkeletonImageKind.Cooked2048)
        {
            stream.Position = sectorIndex * CookedSectorSize;
            ReadExactly(stream, payload, cancellationToken);
            return true;
        }

        if (inspection.ImageKind != SkeletonImageKind.Raw2352)
            return false;

        stream.Position = sectorIndex * RawSectorSize;
        ReadExactly(stream, sector, cancellationToken);
        byte mode = sector[15];
        int userOffset;
        if (mode == 1)
        {
            userOffset = 16;
        }
        else if (mode == 2 && (sector[18] & 0x20) == 0)
        {
            userOffset = 24;
        }
        else
        {
            return false;
        }

        Buffer.BlockCopy(sector, userOffset, payload, 0, CookedSectorSize);
        return true;
    }


    private static Dictionary<long, byte[]> SnapshotRawSectors(
        SkeletonInspectionResult inspection,
        IEnumerable<long> lbas,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<long, byte[]>();
        int physicalSectorSize = inspection.ImageKind == SkeletonImageKind.Cooked2048
            ? CookedSectorSize
            : RawSectorSize;

        using var stream = new FileStream(
            inspection.SkeletonPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            1024 * 1024,
            FileOptions.RandomAccess);

        foreach (long lba in lbas.Distinct().OrderBy(value => value))
        {
            cancellationToken.ThrowIfCancellationRequested();
            long sectorIndex = lba - inspection.BaseLba;
            if (sectorIndex < 0 || sectorIndex >= inspection.SectorCount)
                continue;
            byte[] physical = new byte[physicalSectorSize];
            stream.Position = sectorIndex * physicalSectorSize;
            ReadExactly(stream, physical, cancellationToken);
            result[lba] = physical;
        }

        return result;
    }

    private static void RestoreRawSectors(
        SkeletonInspectionResult inspection,
        IReadOnlyDictionary<long, byte[]> snapshot,
        CancellationToken cancellationToken)
    {
        if (snapshot.Count == 0)
            return;

        int physicalSectorSize = inspection.ImageKind == SkeletonImageKind.Cooked2048
            ? CookedSectorSize
            : RawSectorSize;

        using var stream = new FileStream(
            inspection.SkeletonPath,
            FileMode.Open,
            FileAccess.Write,
            FileShare.None,
            1024 * 1024,
            FileOptions.RandomAccess);

        foreach (KeyValuePair<long, byte[]> pair in snapshot.OrderBy(pair => pair.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            long sectorIndex = pair.Key - inspection.BaseLba;
            if (sectorIndex < 0 || sectorIndex >= inspection.SectorCount)
                continue;
            if (pair.Value.Length != physicalSectorSize)
                throw new InvalidOperationException($"Saved metadata sector LBA {pair.Key:N0} has unexpected length {pair.Value.Length:N0}.");
            stream.Position = sectorIndex * physicalSectorSize;
            stream.Write(pair.Value, 0, pair.Value.Length);
        }
        stream.Flush(true);
    }

    private static void PatchRawMetadataSectors(
        SkeletonInspectionResult inspection,
        IReadOnlyDictionary<long, byte[]> metadata,
        CancellationToken cancellationToken,
        List<ImageBytePatch>? previewPatches = null)
    {
        byte[] sector = new byte[RawSectorSize];
        using var stream = new FileStream(
            inspection.SkeletonPath,
            FileMode.Open,
            previewPatches is null ? FileAccess.ReadWrite : FileAccess.Read,
            previewPatches is null ? FileShare.None : FileShare.Read,
            1024 * 1024,
            FileOptions.RandomAccess);

        foreach (KeyValuePair<long, byte[]> pair in metadata.OrderBy(pair => pair.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            long sectorIndex = pair.Key - inspection.BaseLba;
            if (sectorIndex < 0 || sectorIndex >= inspection.SectorCount)
                throw new InvalidOperationException($"Generated Joliet metadata LBA {pair.Key:N0} lies outside the synthetic skeleton.");
            if (pair.Value.Length != CookedSectorSize)
                throw new InvalidOperationException($"Generated Joliet metadata LBA {pair.Key:N0} is {pair.Value.Length:N0} bytes; expected {CookedSectorSize:N0}.");

            if (inspection.ImageKind == SkeletonImageKind.Cooked2048)
            {
                stream.Position = sectorIndex * CookedSectorSize;
                if (previewPatches is null) stream.Write(pair.Value, 0, pair.Value.Length);
                else
                {
                    var original = new byte[CookedSectorSize];
                    ReadExactly(stream, original, cancellationToken);
                    if (!original.AsSpan().SequenceEqual(pair.Value))
                        previewPatches.Add(new ImageBytePatch(sectorIndex * CookedSectorSize, original, (byte[])pair.Value.Clone()));
                }
                continue;
            }

            if (inspection.ImageKind != SkeletonImageKind.Raw2352)
                throw new InvalidOperationException($"Joliet metadata patching is unsupported for image kind {inspection.ImageKind}.");

            stream.Position = sectorIndex * RawSectorSize;
            ReadExactly(stream, sector, cancellationToken);
            byte[]? originalSector = previewPatches is null ? null : (byte[])sector.Clone();
            byte logicalMode = (byte)(sector[15] & 0x03);
            if (logicalMode == 1)
            {
                SkeletonResurrectionService.ReplacePayloadPreservingFraming(
                    sector,
                    pair.Value,
                    mode2Form2NoEdc: false,
                    dicLoggedMode2Form1EccError: false);
            }
            else if (logicalMode == 2)
            {
                if ((sector[18] & 0x20) != 0)
                    throw new InvalidOperationException($"Joliet metadata LBA {pair.Key:N0} is mapped as Mode 2 Form 2 and cannot hold a 2048-byte filesystem sector.");

                SkeletonResurrectionService.ReplacePayloadPreservingFraming(
                    sector,
                    pair.Value,
                    mode2Form2NoEdc: false,
                    dicLoggedMode2Form1EccError: inspection.DicMode2Form1QFaultLbas?.Contains(pair.Key) == true);
            }
            else
            {
                throw new InvalidOperationException($"Joliet metadata LBA {pair.Key:N0} has unsupported raw sector mode 0x{sector[15]:x2}.");
            }

            SkeletonResurrectionService.ApplyDicFinalSectorRecipes(
                inspection,
                pair.Key,
                sector.AsSpan(0, sector.Length));

            stream.Position = sectorIndex * RawSectorSize;
            if (previewPatches is null) stream.Write(sector, 0, sector.Length);
            else if (!originalSector!.AsSpan().SequenceEqual(sector))
                previewPatches.Add(new ImageBytePatch(sectorIndex * RawSectorSize, originalSector!, (byte[])sector.Clone()));
        }

        if (previewPatches is null) stream.Flush(true);
    }


}


