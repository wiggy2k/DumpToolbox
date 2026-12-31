using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Recovers a partial primary tree from original captured supplementary records.
/// Captured primary sectors select the layout; every target hash must accept the result.</summary>
public sealed class DicPartialPrimaryRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, string imagePath,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.ImageKind != SkeletonImageKind.Raw2352 ||
            inspection.SectorSize != 2352 || inspection.BaseLba != 0 || inspection.SectorCount is <= 0 or > 450_000 ||
            inspection.DicHfsPartitions is { Count: > 0 } || !Directory.Exists(sourceDirectory) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            (inspection.DonorRequirements ?? []).Any(d => d.BlocksResurrection) ||
            baseline.FileLength != inspection.SectorCount * 2352 || !File.Exists(imagePath) ||
            new FileInfo(imagePath).Length != baseline.FileLength || !File.Exists(inspection.EffectiveSkeletonPath) ||
            new FileInfo(inspection.EffectiveSkeletonPath).Length != baseline.FileLength ||
            inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path))) return null;

        string sourceRoot = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        bool Ordinary(SkeletonSourceMatch match)
        {
            if (match.Entry.IsSpecial || match.Entry.IsEmpty) return true;
            if (match.IsXa || match.SourceImageLba is not null || match.SourceImageExtents is { Count: > 0 } ||
                match.GeneratedPayload is not null || match.CatalogueSource is not null || match.SourceZeroPaddingBytes != 0 ||
                !File.Exists(match.SourcePath) || !Path.GetFullPath(match.SourcePath).StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(match.SourcePath).Length != match.Entry.DataLength) return false;
            for (FileSystemInfo? node = new FileInfo(match.SourcePath); node is not null;
                node = node is FileInfo file ? file.Directory : ((DirectoryInfo)node).Parent)
                if ((node.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        if (matches.Values.Any(m => !Ordinary(m))) return null;

        string parent = Path.GetDirectoryName(Path.GetFullPath(imagePath))!;
        string scratch = Path.Combine(parent, ".dic-partial-primary-" + Guid.NewGuid().ToString("N"));
        try
        {
            var evidence = DicLogImportService.ReadPartialPrimaryEvidence(inspection, cancellationToken);
            if (evidence is null) return null;
            var entries = inspection.Entries.ToList();
            var names = entries.Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int added = 0;
            foreach (var file in evidence.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.Length <= 0 || entries.Any(e => !e.IsSpecial && e.ExtentLba == file.Extent && e.DataLength == file.Length)) continue;
                long count = (file.Length + 2047) / 2048;
                if (file.Xar != 0 || file.Unit != 0 || file.Gap != 0 || file.Flags != 0 ||
                    file.Length < 0 || (long)file.Extent + count > inspection.SectorCount || !names.Add(file.Path) ||
                    entries.Any(e => !e.IsSpecial && e.DataLength > 0 && e.ExtentLba < file.Extent + count &&
                        e.ExtentLba + (e.DataLength + 2047) / 2048 > file.Extent)) return null;
                entries.Add(new(file.Path, file.Extent, file.Length, null, null, RequiresSource: true,
                    PhysicalSectorCount: count, RecordingTime: file.Time, IsoOriginalPath: file.Path));
                added++;
            }
            if (added == 0) return null;
            var plans = DicPartialPrimaryModel.BuildPlans(evidence, inspection.SectorCount, cancellationToken);
            if (plans.Count == 0) return null;
            if (plans.Any(plan => plan.Missing.Keys.Any(lba => entries.Any(e => !e.IsSpecial && e.DataLength > 0 &&
                e.ExtentLba <= lba && e.ExtentLba + (e.DataLength + 2047) / 2048 > lba)))) return null;

            Directory.CreateDirectory(scratch);
            string skeleton = Path.Combine(scratch, "native.skeleton"), candidatePath = Path.Combine(scratch, "candidate.bin");
            File.Copy(inspection.EffectiveSkeletonPath, skeleton);
            // Earlier namespace recovery may have rewritten metadata. Native captures
            // are authoritative, including the complete supplementary directory tree.
            WriteMetadata(skeleton, evidence.Captures, cancellationToken);
            var candidate = inspection with { SkeletonPath = skeleton, MaterializedSkeletonPath = null, Entries = entries };
            var service = new SkeletonResurrectionService();
            // These identifiers are already present in the original supplementary
            // captures. Match ordinary paths directly: extraction manifests, image
            // projections and history databases must not supply names or extents.
            var paths = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            int scanned = 0;
            foreach (string path in Directory.EnumerateFiles(sourceDirectory, "*", new EnumerationOptions
                { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++scanned > 100_000) return null;
                string relative = DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sourceDirectory, path)).Replace('\\', '/');
                string key = "/" + System.Text.RegularExpressions.Regex.Replace(relative, @";\d+$", "");
                if (!paths.TryGetValue(key, out var options)) paths[key] = options = [];
                options.Add(path);
            }
            var sources = new Dictionary<string, SkeletonSourceMatch>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries.Where(e => e.RequiresSource && !e.IsEmpty && !e.IsSpecial))
            {
                if (!paths.TryGetValue(entry.Path, out var options) || options.Count != 1) return null;
                var match = new SkeletonSourceMatch(entry, options[0], "", false,
                    "ISO9660 exact relative path+filename+size", Path.GetRelativePath(sourceDirectory, options[0]));
                if (!Ordinary(match)) return null;
                sources.Add(entry.Path, match);
            }

            foreach (var plan in plans)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report($"DIC: Recovered {added:N0} ordinary file allocation(s) from original Joliet captures; " +
                    $"{plan.CapturedWitnesses:N0} captured primary sectors confirm the directory layout. Checking every target hash.");
                await service.ResurrectAsync(candidate, sources, candidatePath, false, cancellationToken: cancellationToken);
                WriteMetadata(candidatePath, plan.Missing, cancellationToken);
                var actual = await new HashCalculationService().CalculateAsync(candidatePath, new(), cancellationToken: cancellationToken);
                bool Hash(string name, string? expected) => string.IsNullOrWhiteSpace(expected) ||
                    actual.Hashes[name].Equals(expected, StringComparison.OrdinalIgnoreCase);
                if (actual.FileLength == baseline.FileLength && Hash("CRC32", inspection.ExpectedImageCrc32) &&
                    Hash("MD5", inspection.ExpectedImageMd5) && Hash("SHA-1", inspection.ExpectedImageSha1))
                {
                    File.Move(candidatePath, imagePath, true);
                    progress?.Report("DIC: Recovered the partial primary filesystem from original logs and ordinary files; every supplied target hash matches.");
                    return actual with { FilePath = imagePath };
                }
                progress?.Report("DIC: Original-log partial primary candidate did not match every target hash; existing output retained.");
            }
            return null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or OverflowException or FormatException)
        {
            progress?.Report("DIC: Partial primary recovery declined: " + error.Message);
            return null;
        }
        finally
        {
            string owned = Path.GetFullPath(scratch), boundary = Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar;
            if (!owned.StartsWith(boundary, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(owned).StartsWith(".dic-partial-primary-", StringComparison.Ordinal))
                throw new InvalidDataException("Partial primary cleanup escaped its output folder");
            if (Directory.Exists(owned)) Directory.Delete(owned, true);
        }
    }

    private static void WriteMetadata(string path, IReadOnlyDictionary<long, byte[]> patches, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        byte[] frame = new byte[2352];
        foreach (var patch in patches.OrderBy(p => p.Key))
        {
            token.ThrowIfCancellationRequested();
            if (patch.Key < 0 || patch.Value.Length != 2048 || (patch.Key + 1) * 2352 > stream.Length)
                throw new InvalidDataException("Original metadata exceeds the image");
            stream.Position = patch.Key * 2352; stream.ReadExactly(frame);
            if (frame[15] != 1) throw new InvalidDataException("Partial primary recovery requires Mode 1 metadata sectors");
            patch.Value.CopyTo(frame, 16); SkeletonResurrectionService.RebuildForm1ProtectionFields(frame);
            stream.Position = patch.Key * 2352; stream.Write(frame);
        }
    }
}
