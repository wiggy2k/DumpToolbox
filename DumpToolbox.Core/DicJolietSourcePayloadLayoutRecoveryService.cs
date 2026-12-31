using System.Buffers.Binary;
using System.Globalization;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One source-anchored directory-layout candidate when contiguous
/// reconstruction failed. Naming policies must already be selected by log evidence.</summary>
public sealed class DicJolietSourcePayloadLayoutRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory,
        DicJolietNameUpdateResult current, HashCalculationResult baseline, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (current.Updated || inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            inspection.ImageKind != SkeletonImageKind.Raw2352 || inspection.BaseLba != 0 ||
            inspection.SectorSize != 2352 || inspection.DicHfsPartitions is { Count: > 0 } ||
            !File.Exists(imagePath) || new FileInfo(imagePath).Length != baseline.FileLength ||
            baseline.FileLength != inspection.SectorCount * 2352 || !Directory.Exists(sourceDirectory) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            inspection.Entries.Any(e => e.RequiresSource && !e.IsSpecial && !e.IsEmpty && !matches.ContainsKey(e.Path))) return null;
        try
        {
            var profile = JolietNamingRuleService.ResolveForInspection(inspection, out _, out _);
            if (profile?.RecordOrdering is not { } records || profile.PathTableOrdering is not { } tables ||
                profile.FileVersioning is not (JolietFileVersioning.None or JolietFileVersioning.Version1)) return null;
            string root = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var stamps = new List<(string Path, long Length, DateTime Time)>();
            foreach (var match in matches.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (match.Entry.IsSpecial || match.Entry.IsEmpty) continue;
                if (match.IsXa || match.SourceImageLba is not null || match.SourceImageExtents is { Count: > 0 } ||
                    match.GeneratedPayload is not null || match.CatalogueSource is not null || match.SourceZeroPaddingBytes != 0 ||
                    !File.Exists(match.SourcePath) || string.IsNullOrWhiteSpace(match.SourceRelativePath) ||
                    !Path.GetFullPath(match.SourcePath).StartsWith(root, comparison)) return null;
                var file = new FileInfo(match.SourcePath);
                if (file.Length != match.Entry.DataLength) return null;
                for (FileSystemInfo? node = file; node is not null;
                     node = node is FileInfo f ? f.Directory : ((DirectoryInfo)node).Parent)
                    if ((node.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                stamps.Add((file.FullName, file.Length, file.LastWriteTimeUtc));
            }
            if (stamps.Count == 0) return null;
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var known = DicLogImportService.ReadFillEvidence(active, cancellationToken);
            using (var input = File.OpenRead(imagePath))
            {
                bool rootEvidence = false;
                for (int lba = 16; lba < Math.Min(64, inspection.SectorCount); lba++)
                {
                    var frame = new byte[2352]; input.Position = lba * 2352L; input.ReadExactly(frame);
                    int user = frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
                    if (user < 0 || !frame.AsSpan(user + 1, 5).SequenceEqual("CD001"u8)) break;
                    if (frame[user] == 255) break;
                    if (frame[user] != 2 || !frame.AsSpan(user + 88, 2).SequenceEqual("%/"u8)) continue;
                    if (!known.TryGetValue(lba, out var captured) || Enumerable.Range(158, 16).Any(n =>
                            n >= captured.Known.Length || n >= captured.Data.Length || !captured.Known[n] || captured.Data[n] != frame[user + n])) return null;
                    uint location = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 158, 4));
                    uint length = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 166, 4));
                    rootEvidence = location >= 16 && length > 0 && location + (length + 2047L) / 2048 <= inspection.SectorCount;
                    break;
                }
                if (!rootEvidence) return null;
            }
            var policy = new JolietNamingVariation(records, tables, profile.FileVersioning == JolietFileVersioning.Version1,
                JolietNameShortening.Preserve, false, DirectoryAllocation: JolietDirectoryAllocation.SourcePayloadMinimumTwo);
            var preview = await new DicLogImportService().PreviewMatchedJolietVariationAsync(active, matches,
                sourceDirectory, false, policy, cancellationToken);
            if (!preview.Update.Updated || preview.Patches.Count is 0 or > 4096) return null;
            var primary = DicLogImportService.ReadPrimaryFilesystemProtection(active, cancellationToken);
            var cells = preview.Patches.Select(p => p.Offset / 2352).ToHashSet();
            if (preview.Patches.Any(p => !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, cells, primary, known)) ||
                new ImageCrc32Patches(baseline.FileLength, initial).Calculate(preview.Patches) != wanted ||
                stamps.Any(s => !File.Exists(s.Path) || new FileInfo(s.Path) is var f && (f.Length != s.Length || f.LastWriteTimeUtc != s.Time))) return null;
            var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline, preview.Update,
                preview.Patches, cancellationToken);
            if (result is not null)
                progress?.Report("SOURCE-ANCHORED JOLIET: Kept log-selected naming, placed nonroot directories before their first source payload with a two-sector minimum reservation, and retained the logged SVD root. Size and every supplied target hash match; this is a verified layout candidate, not a writer default.");
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or OverflowException)
        { progress?.Report("SOURCE-ANCHORED JOLIET: Candidate declined: " + error.Message); return null; }
    }
}
