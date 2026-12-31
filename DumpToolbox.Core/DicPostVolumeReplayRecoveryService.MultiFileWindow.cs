using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

public sealed partial class DicPostVolumeReplayRecoveryService
{
    internal int MultiFileWindowScreens { get; private set; }
    internal int MultiFileWindowCrcCandidates { get; private set; }

    /// <summary>Tests a bounded physical runout window spanning ordinary files
    /// and their zero EOF padding. Source position and length are hash-selected,
    /// not inferred from a disc title or asserted as a mastering buffer size.</summary>
    public async Task<HashCalculationResult?> TryRecoverMultiFileWindowAsync(SkeletonInspectionResult inspection,
        string imagePath, IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => await TryRecoverMultiFileWindowCoreAsync(inspection, imagePath, matches, sourceDirectory, baseline,
            progress, cancellationToken, [], false);

    private async Task<HashCalculationResult?> TryRecoverMultiFileWindowCoreAsync(SkeletonInspectionResult inspection,
        string imagePath, IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory,
        HashCalculationResult baseline, IProgress<string>? progress, CancellationToken cancellationToken,
        IReadOnlyList<ImageBytePatch> metadataPatches, bool capturedPrimaryComposition)
    {
        cancellationToken.ThrowIfCancellationRequested(); MultiFileWindowScreens = MultiFileWindowCrcCandidates = 0;
        bool Valid(string? value, int length) => string.IsNullOrWhiteSpace(value) || Regex.IsMatch(value, "^[0-9A-Fa-f]{" + length + "}$");
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.ImageKind != SkeletonImageKind.Raw2352 ||
            inspection.SectorSize != 2352 || inspection.BaseLba != 0 || inspection.SectorCount < 182 ||
            inspection.DicHfsPartitions is { Count: > 0 } || inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            !File.Exists(imagePath) || !Directory.Exists(sourceDirectory) || baseline.FileLength != inspection.SectorCount * 2352 ||
            new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            !baseline.Hashes.TryGetValue("CRC32", out string? crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !Valid(inspection.ExpectedImageMd5, 32) || !Valid(inspection.ExpectedImageSha1, 40)) return null;
        var held = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!WindowPathHasNoLinks(sourceDirectory)) return null;
            string root = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            using var input = File.OpenRead(imagePath);
            byte[] Read(long lba) { cancellationToken.ThrowIfCancellationRequested(); var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame); return frame; }
            byte[] descriptor = Read(16);
            if (WindowCanonicalUser(descriptor, 16) != 16 || descriptor[16] != 1 || descriptor[22] != 1 || !descriptor.AsSpan(17, 5).SequenceEqual("CD001"u8)) return null;
            var pvd = descriptor.AsSpan(16, 2048).ToArray();
            long volume = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(80));
            if (volume < 32 || volume != BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(84)) || inspection.SectorCount - volume is < 150 or > 512) return null;
            var known = DicLogImportService.ReadFillEvidence(active, cancellationToken);
            if (!known.TryGetValue(16, out var logged) || logged.Data.Length < 2048 || logged.Known.Length < 2048 ||
                Enumerable.Range(0, 2048).Any(n => !logged.Known[n] || logged.Data[n] != pvd[n])) return null;
            var protection = DicLogImportService.ReadFilesystemProtection(active, cancellationToken);
            var errorCaptures = (inspection.CompanionPaths ?? []).Where(path =>
                    path.EndsWith("_mainError.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                .SelectMany(path => DicRawErrorRecoveryService.ReadCaptures(path, cancellationToken).Keys).ToHashSet();
            var files = inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0 && (e.IsoFileFlags & 2) == 0).ToArray();
            if (files.Length == 0) return null;
            var destination = new List<byte[]>();
            for (long lba = volume; lba < inspection.SectorCount; lba++)
            {
                var frame = Read(lba);
                if (WindowCanonicalUser(frame, lba) != 16 || frame.AsSpan(16, 2048).ContainsAnyExcept((byte)0) ||
                    WindowRecipeConflict(active, lba) || protection.Contains(lba) || errorCaptures.Contains(lba) || files.Any(e => WindowOccupies(e, lba))) return null;
                if (destination.Count < (capturedPrimaryComposition ? 150 : 32)) destination.Add(frame);
            }
            // Bound the search window and length. Each byte must come from a matched file or explicit zero
            // padding.
            long first = Math.Max(16, volume - (capturedPrimaryComposition ? 1024 : 512)); var source = new Dictionary<long, byte[]>();
            for (long lba = first; lba < volume; lba++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (protection.Contains(lba) || errorCaptures.Contains(lba) || WindowRecipeConflict(active, lba)) continue;
                var owners = files.Where(e => WindowOccupies(e, lba)).ToArray(); if (owners.Length != 1) continue; var entry = owners[0];
                if (!entry.CanRestore || entry.ContainsMode2Form2 || entry.Extents is { Count: > 1 } ||
                    entry.Extents is { Count: 1 } xs && (xs[0].ExtentLba != entry.ExtentLba || xs[0].DataLength != entry.DataLength) ||
                    entry.PhysicalSectorCount > 0 && entry.PhysicalSectorCount != (entry.DataLength + 2047) / 2048 ||
                    entry.ExtentLba + (entry.DataLength + 2047) / 2048 > volume ||
                    !matches.TryGetValue(entry.Path, out var match) || match.Entry.ExtentLba != entry.ExtentLba || match.Entry.DataLength != entry.DataLength ||
                    match.IsXa || match.SourceImageLba is not null || match.SourceImageExtents is { Count: > 0 } ||
                    match.GeneratedPayload is not null || match.CatalogueSource is not null || match.SourceZeroPaddingBytes != 0 ||
                    !File.Exists(match.SourcePath) || !Path.GetFullPath(match.SourcePath).StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                    !WindowPathHasNoLinks(match.SourcePath)) continue;
                if (!held.TryGetValue(match.SourcePath, out var stream)) { stream = File.OpenRead(match.SourcePath); held[match.SourcePath] = stream; }
                if (stream.Length != entry.DataLength) continue;
                long offset = (lba - entry.ExtentLba) * 2048; int count = (int)Math.Min(2048, entry.DataLength - offset); if (count <= 0) continue;
                var bytes = new byte[2048]; stream.Position = offset; stream.ReadExactly(bytes, 0, count);
                var restored = Read(lba);
                if (WindowCanonicalUser(restored, lba) != 16 ||
                    !restored.AsSpan(16, capturedPrimaryComposition ? count : 2048)
                        .SequenceEqual(bytes.AsSpan(0, capturedPrimaryComposition ? count : 2048))) continue;
                source[lba] = capturedPrimaryComposition && count < 2048 ? restored.AsSpan(16, 2048).ToArray() : bytes;
            }
            var screen = new ImageCrc32Patches(baseline.FileLength, initial);
            var candidates = new List<(long Source, int Count, IReadOnlyList<ImageBytePatch> Patches)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var window = Enumerable.Range(0, destination.Count).Select(n => volume + n).ToHashSet();
            for (long start = first; start < volume; start++)
            {
                var patches = new List<ImageBytePatch>();
                for (int count = 1; count <= destination.Count && start + count <= volume; count++)
                {
                    cancellationToken.ThrowIfCancellationRequested(); if (!source.TryGetValue(start + count - 1, out var bytes)) break;
                    var before = destination[count - 1]; var after = before.ToArray(); bytes.CopyTo(after, 16); SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
                    if (!after.AsSpan().SequenceEqual(before))
                    {
                        var patch = new ImageBytePatch((volume + count - 1) * 2352, before, after);
                        if (!DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, patch, window, protection, known)) break;
                        patches.Add(patch);
                    }
                    if (patches.Count == 0) continue; MultiFileWindowScreens++;
                    if (!DicCombinedMetadata.TryCombine(metadataPatches, patches, out var combined) ||
                        screen.Calculate(combined) != wanted || !seen.Add(DicCombinedMetadata.CandidateFingerprint(combined))) continue;
                    candidates.Add((start, count, combined)); if (candidates.Count > 4) return null;
                }
            }
            MultiFileWindowCrcCandidates = candidates.Count; if (candidates.Count == 0) return null;
            input.Dispose();
            progress?.Report($"POST-VOLUME MULTI-FILE WINDOW: {MultiFileWindowScreens} bounded CRC screens yielded {candidates.Count} candidate(s); checking every supplied target hash.");
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline,
                    new(true, 0, 0, 0, "ordinary multi-file runout replay", []), candidate.Patches, cancellationToken);
                if (result is null) continue;
                progress?.Report($"POST-VOLUME MULTI-FILE WINDOW MATCHED: Replayed {candidate.Count} block(s) from LBA {candidate.Source} to {volume}, spanning ordinary files and {(capturedPrimaryComposition ? "independently reconstructed EOF slack, combined with captured primary directory lengths" : "zero EOF padding")}; size and every supplied target hash match. This is a hash-selected recovery, not a mastering default.");
                return result;
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("POST-VOLUME MULTI-FILE WINDOW: Candidate declined: " + error.Message); return null; }
        finally { foreach (var stream in held.Values) stream.Dispose(); }
    }
}
