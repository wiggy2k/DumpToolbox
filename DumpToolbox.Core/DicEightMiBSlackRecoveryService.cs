using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Hash-authorized fallback for zero-assumed EOF slack, never a direct mastering rule.</summary>
public sealed class DicEightMiBSlackRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string imagePath,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default, IReadOnlyList<ImageBytePatch>? metadataPatches = null,
        ImageCrc32Patches? crcScreen = null)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        if (DicPlextorC2RecoveryService.FindAffectedSectors(inspection).Count > 0 &&
            DicPlextorC2RecoveryService.HasUnreproducedFault(inspection, imagePath))
        {
            progress?.Report("8 MiB EOF SLACK SKIPPED: The logged Plextor C2 fault is still canonical. File-end slack trials cannot reproduce that live-data error.");
            return null;
        }
        var slack = SkeletonResurrectionService.PreviewEightMiBSlack(inspection, matches, imagePath, cancellationToken);
        if (slack.Count == 0) return null;
        if (crcScreen is null)
        {
            if (baselineHashes?.Hashes.ContainsKey("CRC32") != true)
                baselineHashes = await new HashCalculationService().CalculateAsync(imagePath,
                    new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
            crcScreen = new(new FileInfo(imagePath).Length, Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16));
        }
        var metadata = metadataPatches ?? [];
        // Conflicting metadata is not silently overwritten by a slack hypothesis.
        var eligible = slack.Where(p => DicCombinedMetadata.TryCombine(metadata, [p], out _)).ToArray();
        progress?.Report($"8 MiB EOF SLACK: Screening {eligible.Length:N0} restored-file candidates; acceptance requires every supplied original hash.");
        string candidate = imagePath + $".{Guid.NewGuid():N}.8mib-slack";
        HashCalculationResult? accepted = null;
        try
        {
            // Try the shared policy and isolated occurrences for any file count.
            if (eligible.Length > 0 && await Try(eligible)) return accepted;
            foreach (var patch in eligible)
                if (await Try([patch])) return accepted;
            // Mixed per-file policies: exact CRC subset solving, with at most 16
            // survivors. Large/underdetermined systems are explicitly bounded.
            if (eligible.Length is > 1 and <= 32)
            {
                uint baseline = crcScreen.Calculate(metadata);
                uint[] effects = eligible.Select(p => crcScreen.Calculate([p]) ^ crcScreen.Calculate([])).ToArray();
                foreach (uint mask in Crc32PatchSolver.Solve(effects, baseline ^ expected))
                {
                    var selected = eligible.Where((_, n) => (mask & (1u << n)) != 0).ToArray();
                    if (selected.Length > 1 && selected.Length < eligible.Length && await Try(selected)) return accepted;
                }
            }
            else if (eligible.Length > 32)
                progress?.Report("8 MiB EOF SLACK: More than 32 candidates; tested all-file and individual layouts, not arbitrary subsets.");
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }

        async Task<bool> Try(IReadOnlyList<ImageBytePatch> selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!DicCombinedMetadata.TryCombine(metadata, selected, out var patches) || crcScreen.Calculate(patches) != expected) return false;
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                new(new(true, 0, 0, 0, "8 MiB EOF-slack repetition hypothesis", []), patches), cancellationToken: cancellationToken);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            if (!DicTargetVerification.MatchesHashes(inspection, hashes)) return false;
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(candidate, imagePath, true);
            progress?.Report($"8 MiB EOF SLACK: Accepted {selected.Count:N0} file-end copies; every supplied original image hash matches.");
            accepted = hashes with { FilePath = imagePath }; return true;
        }
    }
}
