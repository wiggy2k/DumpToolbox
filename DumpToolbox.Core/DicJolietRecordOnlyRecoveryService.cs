using System.Globalization;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One captured PRIMARY record-order candidate, independently of table numbering and allocation.</summary>
public sealed class DicJolietRecordOnlyRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TryRecordOnlyAsync(inspection, imagePath, matches, sourceDirectory, current,
            baseline, progress, cancellationToken);
}

internal sealed partial class DicJolietNativeNamespace
{
    internal async Task<HashCalculationResult?> TryRecordOnlyAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); string? candidate = null;
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || current.RecordOrdering is not (JolietRecordOrdering.CaseSensitiveUcs2Identifier or JolietRecordOrdering.CaseInsensitiveUcs2Identifier or
                JolietRecordOrdering.CaseSensitiveFilenameStemIdentifier or JolietRecordOrdering.CompatibilityFilenameCaseInsensitiveIdentifier) ||
            current.PathTableOrdering is null || baseline.FileLength != inspection.SectorCount * 2352 ||
            !File.Exists(imagePath) || new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            JolietNamingRuleService.ResolveForInspection(inspection, out _, out _) is { } profile &&
                (profile.RecordOrdering is not null || profile.PathTableOrdering is not null)) return null;
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var native = ReadNative(active, token, message => progress?.Report("JOLIET RECORD ONLY: " + message), extended: true, allowReservedPrimaryCopies: true); if (native is null) return null;
            var source = await ObserveSources(active, native, matches, sources, token, extended: true);
            if (source is null) return null;
            var before = ReadNamespace(active, native, source, [], token, extended: true); if (before is null) return null;
            // Record-only recovery does not relocate either namespace. Complete
            // ordinary-source ownership proves the directory correspondence even
            // when primary and supplementary allocations are separated.
            var allowed = RecordOnlyCells(active, native, before); if (allowed is null) return null;
            var patches = new List<ImageBytePatch>(); var expectedBodies = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            using (var input = File.OpenRead(imagePath))
                foreach (var node in native.Directories)
                {
                    token.ThrowIfCancellationRequested(); string path = source.Parents[node.Path];
                    var body = NativeRecordBody(native, source, node, before.Records[path], before.Bodies[path], before.Versions,
                        JolietOrderingCandidates.GetIdentifierComparer(current.RecordOrdering.Value),
                        extended: true);
                    if (body is null) return null; expectedBodies[path] = body;
                    long extent = before.Nodes.Single(n => n.Path == path).Extent;
                    for (int at = 0; at < body.Length; at += 2048)
                    {
                        long lba = extent + at / 2048; var original = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(original);
                        int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(original); if (user < 0) return null;
                        if (original.AsSpan(user, 2048).SequenceEqual(body.AsSpan(at, 2048))) continue;
                        var replacement = (byte[])original.Clone(); body.AsSpan(at, 2048).CopyTo(replacement.AsSpan(user));
                        SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement); patches.Add(new(lba * 2352, original, replacement));
                    }
                }
            if (patches.Count is 0 or > SectorBudget || patches.Any(p => UnsupportedRawRecipes(active).Contains(p.Offset / 2352) ||
                !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, allowed, native.Primary, native.Known))) return null;
            if (new ImageCrc32Patches(baseline.FileLength, initial).Calculate(patches) != wanted) return null;
            var after = ReadNamespace(active, native, source, patches, token, extended: true);
            if (after is null || after.Versions != before.Versions || !after.Nodes.SequenceEqual(before.Nodes) ||
                !after.Cells.SetEquals(before.Cells) || after.Copies.Count != before.Copies.Count ||
                expectedBodies.Any(p => !after.Bodies[p.Key].AsSpan().SequenceEqual(p.Value))) return null;
            for (int n = 0; n < before.Copies.Count; n++)
                if (before.Copies[n].Lba != after.Copies[n].Lba || before.Copies[n].Big != after.Copies[n].Big ||
                    !before.Copies[n].Pages.SelectMany(p => p).SequenceEqual(after.Copies[n].Pages.SelectMany(p => p))) return null;
            progress?.Report($"JOLIET RECORD ONLY: Complete captured primary order and validated source ancestry select {patches.Count} directory frame(s); names, versions, locations and path tables are retained.");
            candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".record-only-candidate";
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                new(new(true, 0, 0, 0, "captured primary record order only", []), patches), cancellationToken: token);
            var actual = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            bool Match(string key, string? value) => string.IsNullOrWhiteSpace(value) || actual.Hashes[key].Equals(value, StringComparison.OrdinalIgnoreCase);
            if (actual.FileLength != baseline.FileLength || !Match("CRC32", active.ExpectedImageCrc32) ||
                !Match("MD5", active.ExpectedImageMd5) || !Match("SHA-1", active.ExpectedImageSha1)) return null;
            var freshNative = ReadNative(active, token, extended: true, allowReservedPrimaryCopies: true);
            var freshSource = freshNative is null ? null : await ObserveSources(active, freshNative, matches, sources, token, extended: true);
            var freshBefore = freshSource is null ? null : ReadNamespace(active, freshNative!, freshSource, [], token, extended: true);
            if (freshNative is null || freshSource is null || freshBefore is null || NativeStamp(native) != NativeStamp(freshNative) ||
                source.Stamp != freshSource.Stamp || NamespaceStamp(before) != NamespaceStamp(freshBefore)) return null;
            token.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET RECORD ONLY MATCHED: Captured primary record order alone matches size and every supplied target hash; names, versions, allocation and path tables are unchanged.");
            return actual with { FilePath = imagePath };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("JOLIET RECORD ONLY declined: " + e.Message); return null; }
        finally { if (candidate is not null && File.Exists(candidate)) File.Delete(candidate); }
    }

    private static HashSet<long>? RecordOnlyCells(SkeletonInspectionResult inspection, NativeEvidence native, NamespaceView view)
    {
        var cells = new HashSet<long>(view.Cells);
        if (cells.Count is 0 or > SectorBudget || cells.Overlaps(native.Primary) || cells.Overlaps(view.TableCells) ||
            cells.Any(lba => native.Files.Any(f => f.Length > 0 && lba >= f.Extent && lba < f.Extent + (f.Length + 2047) / 2048)) ||
            inspection.Entries.Any(e => e.IsSpecial && e.DataLength > 0 && cells.Any(lba =>
                e.Extents is { Count: > 0 } extents
                    ? extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
                    : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048))) return null;
        return cells;
    }
}
