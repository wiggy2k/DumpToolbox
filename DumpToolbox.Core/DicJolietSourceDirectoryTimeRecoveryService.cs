using System.Globalization;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>One directory-write clock candidate from native clocks and preserved ordinary folder times.</summary>
public sealed class DicJolietSourceDirectoryTimeRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        string sourceDirectory, DicJolietNameUpdateResult current, HashCalculationResult baseline,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TrySourceDirectoryTimesAsync(inspection, imagePath, sourceDirectory,
            current, baseline, progress, cancellationToken);
}

internal sealed partial class DicJolietNativeNamespace
{
    internal async Task<HashCalculationResult?> TrySourceDirectoryTimesAsync(SkeletonInspectionResult inspection, string imagePath,
        string sources, DicJolietNameUpdateResult current, HashCalculationResult baseline, IProgress<string>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || !Directory.Exists(sources) || !File.Exists(imagePath) ||
            baseline.FileLength != inspection.SectorCount * 2352 || new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true) return null;

        // Avoid parsing all captured directories for the usual single-clock case.
        using (var fast = File.OpenRead(imagePath))
        {
            var pvd = Payload(fast, inspection.SectorCount, 16, token);
            if (pvd is null || pvd[0] != 1) return null;
            byte[]? svd = null;
            for (long lba = 17; lba < Math.Min(80, inspection.SectorCount); lba++)
            {
                var d = Payload(fast, inspection.SectorCount, lba, token); if (d is null) return null;
                if (d[0] == 2 && d[88] == '%' && d[89] == '/') { svd = d; break; }
                if (d[0] == 255) break;
            }
            var self = Payload(fast, inspection.SectorCount, Le(pvd, 158), token);
            if (svd is null || self is null || svd.AsSpan(174, 7).SequenceEqual(self.AsSpan(18, 7))) return null;
        }
        var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
        var native = ReadNative(active, token, extended: true); if (native is null) return null;
        byte[] supplementary = native.Svd.AsSpan(174, 7).ToArray();
        byte[] primarySelf = native.PrimaryRecords[""][0].AsSpan(18, 7).ToArray();
        if (!DicLogImportService.TryReadIsoDirectoryTimestamp(supplementary, out var earlier) ||
            !DicLogImportService.TryReadIsoDirectoryTimestamp(primarySelf, out var later) || earlier == later) return null;

        string root = Path.GetFullPath(sources).TrimEnd(Path.DirectorySeparatorChar);
        bool NoLinks(string path)
        {
            for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        if (!NoLinks(root)) return null;
        var patches = new List<ImageBytePatch>(); int fields = 0, folders = 0;
        using (var input = File.OpenRead(imagePath))
        {
            byte[]? R(long lba) => Payload(input, inspection.SectorCount, lba, token);
            var table = ReadTable(Le(native.Svd, 140), Le(native.Svd, 132), R);
            var nodes = table is null ? null : ParseTable(table, false, true, extended: true);
            if (nodes is null) return null;
            int budget = 0;
            foreach (var node in nodes)
            {
                token.ThrowIfCancellationRequested();
                if (node.Path.Split('/').Any(p => p is "." or ".." || p.Any(char.IsControl))) return null;
                string folder = node.Path.Length == 0 ? root : Path.GetFullPath(Path.Combine(root,
                    Path.Combine(node.Path.Split('/').Select(DiscExtractionHostNames.Encode).ToArray())));
                if (node.Path.Length > 0 && !folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    !Directory.Exists(folder) || !NoLinks(folder)) return null;
                DateTime time = Directory.GetLastWriteTimeUtc(folder);
                byte[]? clock = time == earlier.UtcDateTime ? supplementary : time == later.UtcDateTime ? primarySelf : null;
                // A newly extracted/current-time root is not a mastering witness.
                if (clock is null || node.Path.Length == 0 && !clock.AsSpan().SequenceEqual(supplementary)) return null;
                var body = ReadDirectory(node.Extent, R, ref budget); var records = body is null ? null : Records(body);
                if (body is null || records is null) return null;
                byte[] changed = body!.ToArray(); int offset = 0;
                foreach (var row in records)
                {
                    while (offset < body.Length && body[offset] == 0) offset = (offset / 2048 + 1) * 2048;
                    if (offset + row.Length > body.Length || !body.AsSpan(offset, row.Length).SequenceEqual(row)) return null;
                    if ((row[25] & 2) != 0)
                    {
                        if (!row.AsSpan(18, 7).SequenceEqual(primarySelf)) return null;
                        if (!clock.AsSpan().SequenceEqual(primarySelf)) { clock.CopyTo(changed, offset + 18); fields++; }
                    }
                    offset += row.Length;
                }
                for (int at = 0; at < body.Length; at += 2048)
                {
                    if (body.AsSpan(at, 2048).SequenceEqual(changed.AsSpan(at, 2048))) continue;
                    long lba = node.Extent + at / 2048;
                    if (native.Primary.Contains(lba) || native.Descriptors.Contains(lba) || UnsupportedRawRecipes(inspection).Contains(lba) ||
                        inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                        native.Files.Any(f => f.Length > 0 && lba >= f.Extent && lba < f.Extent + (f.Length + 2047) / 2048) ||
                        native.Known.TryGetValue(lba, out var known) && Enumerable.Range(0, 2048).Any(n => known.Known[n] && known.Data[n] != changed[at + n])) return null;
                    var original = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(original); var next = original.ToArray();
                    int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(next); if (user < 0) return null;
                    changed.AsSpan(at, 2048).CopyTo(next.AsSpan(user, 2048));
                    SkeletonResurrectionService.RebuildForm1ProtectionFields(next, inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
                    patches.Add(new(lba * 2352, original, next));
                }
                folders++;
            }
        }
        if (fields == 0 || patches.Count == 0 || patches.Select(p => p.Offset).Distinct().Count() != patches.Count) return null;
        var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline, current, patches, token);
        if (result is not null)
            progress?.Report($"JOLIET DIRECTORY CLOCKS: Preserved source times for {folders:N0} folders using the two captured native clocks; directory records use their containing folder's clock. Size and every supplied target hash match.");
        return result;
    }
}
