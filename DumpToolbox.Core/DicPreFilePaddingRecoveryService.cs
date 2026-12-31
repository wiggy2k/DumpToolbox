namespace DumpToolbox.Core;

/// <summary>Bounded uniform-fill candidates in logged allocation gaps immediately before ordinary files.</summary>
public sealed class DicPreFilePaddingRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize != 2352 || inspection.SectorCount is < 32 or > 450000 ||
            baseline.FileLength != inspection.SectorCount * 2352 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint wanted) ||
            !uint.TryParse(baseline.Hashes.GetValueOrDefault("CRC32"), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint current) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            inspection.DonorRequirements?.Any(r => r.BlocksResurrection) == true) return null;
        var files = inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0).ToArray();
        if (files.Length == 0 || files.Any(e => e.ContainsMode2Form2 || e.Extents is { Count: > 1 } ||
            e.ExtentLba + (e.DataLength + 2047) / 2048 > inspection.SectorCount)) return null;
        var protection = DicLogImportService.ReadFilesystemProtection(inspection, token);
        var starts = files.Select(e => (long)e.ExtentLba).ToHashSet();
        var allocations = files.Select(e => (First: (long)e.ExtentLba,
                End: e.ExtentLba + Math.Max(e.PhysicalSectorCount, (e.DataLength + 2047) / 2048)))
            .Concat(protection.Select(lba => (First: lba, End: lba + 1))).OrderBy(r => r.First).ThenBy(r => r.End);
        var gaps = new List<(long First, long End)>(); long cursor = 16;
        foreach (var allocation in allocations)
        {
            if (allocation.First > cursor && cursor >= 19 && starts.Contains(allocation.First) && allocation.First - cursor <= 256)
                gaps.Add((cursor, allocation.First));
            cursor = Math.Max(cursor, allocation.End);
        }
        if (gaps.Count == 0 || gaps.Count > 64 || gaps.Sum(g => g.End - g.First) > 1024) return null;
        var evidence = DicLogImportService.ReadFillEvidence(inspection, token);
        var errors = (inspection.CompanionPaths ?? []).Where(p => p.EndsWith("_mainError.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
            .SelectMany(p => DicRawErrorRecoveryService.ReadCaptures(p, token).Keys).ToHashSet();
        using (var input = File.OpenRead(imagePath))
        {
            if (input.Length != baseline.FileLength) return null;
            if (!evidence.TryGetValue(16, out var descriptor) || descriptor.Data.Length < 2048 || descriptor.Known.Length < 2048 ||
                descriptor.Known.Take(2048).Any(k => !k)) return null;
            var pvd = new byte[2352]; input.Position = 16 * 2352; input.ReadExactly(pvd);
            if (pvd[15] != 1 || pvd[16] != 1 || !pvd.AsSpan(17, 5).SequenceEqual("CD001"u8) ||
                !pvd.AsSpan(16, 2048).SequenceEqual(descriptor.Data.AsSpan(0, 2048))) return null;
        }
        foreach (var (first, end) in gaps)
        {
            var original = new List<byte[]>();
            using (var input = File.OpenRead(imagePath))
            {
                for (long lba = first; lba < end; lba++)
                {
                    token.ThrowIfCancellationRequested();
                    if (protection.Contains(lba) || errors.Contains(lba) ||
                    inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                    inspection.DicExactZeroSectorLbas?.Contains(lba) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                    inspection.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) == true || inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true ||
                    inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true || inspection.NoEdcLbas?.Contains(lba) == true ||
                    inspection.DicBlockIndicatorLbas.Contains(lba) || inspection.DicMode1ReservedOverrides.ContainsKey(lba) ||
                    evidence.TryGetValue(lba, out var known) && known.Known.Any(k => k)) break;
                    var before = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(before);
                    var canonical = new byte[2352]; SkeletonResurrectionService.BuildMode1Sector(lba, new byte[2048], canonical);
                    if (!before.AsSpan().SequenceEqual(canonical)) break;
                    original.Add(before);
                }
            }
            if (original.Count != end - first) continue;
            // Release cached patch payloads between gaps, retaining a bounded
            // per-gap CRC screen rather than all 255 variants for every gap.
            var screen = new ImageCrc32Patches(baseline.FileLength, current);
            for (int fill = 1; fill <= 255; fill++)
            {
            token.ThrowIfCancellationRequested(); var payload = new byte[2048]; Array.Fill(payload, (byte)fill);
            var patches = original.Select((before, n) =>
            {
                var replacement = new byte[2352]; SkeletonResurrectionService.BuildMode1Sector(first + n, payload, replacement);
                return new ImageBytePatch((first + n) * 2352, before, replacement);
            }).ToArray();
            if (screen.Calculate(patches) != wanted) continue;
            progress?.Report($"PRE-FILE PADDING: Testing uniform byte {fill:X2} across {end - first} unused Mode 1 sector(s), LBA {first}–{end - 1}, before a logged file allocation; checking every supplied hash.");
            var update = new DicJolietNameUpdateResult(true, 0, 0, 0, "logged pre-file alignment gap", []);
            var accepted = await DicPowerIsoRecoveryService.VerifyCandidateAsync(inspection, imagePath, baseline, update, patches, token);
            if (accepted is not null)
            {
                progress?.Report("PRE-FILE PADDING MATCHED: Size and every supplied target hash match; the byte value was hash-selected, not inferred from the writer version.");
                return accepted;
            }
            }
        }
        return null;
    }
}
