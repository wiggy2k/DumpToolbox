using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One complete paired-tree PRIMARY record and path-table ordering candidate.</summary>
public sealed class DicJolietNativeOrderRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TryNativeOrderAsync(inspection, imagePath, matches, sourceDirectory, current, baseline, progress, cancellationToken);
}

internal sealed partial class DicJolietNativeNamespace
{
    internal async Task<HashCalculationResult?> TryNativeOrderAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress, CancellationToken token, bool bridgeXa = false)
    {
        token.ThrowIfCancellationRequested(); string? candidate = null;
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || current.RecordOrdering != (bridgeXa ? JolietRecordOrdering.CaseSensitiveUcs2Identifier : JolietRecordOrdering.CaseInsensitiveUcs2Identifier) ||
            current.PathTableOrdering != (bridgeXa ? JolietPathTableOrdering.CaseSensitiveUcs2Identifier : JolietPathTableOrdering.CaseInsensitiveUcs2Identifier) ||
            JolietNamingRuleService.ResolveForInspection(inspection, out _, out _) is { } profile && (profile.RecordOrdering is not null || profile.PathTableOrdering is not null) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            !System.Text.RegularExpressions.Regex.IsMatch(inspection.ExpectedImageMd5 ?? "", "^[0-9a-fA-F]{32}$") ||
            !System.Text.RegularExpressions.Regex.IsMatch(inspection.ExpectedImageSha1 ?? "", "^[0-9a-fA-F]{40}$") ||
            baseline.FileLength != inspection.SectorCount * 2352 || !File.Exists(imagePath) || new FileInfo(imagePath).Length != baseline.FileLength ||
            !baseline.Hashes.TryGetValue("CRC32", out string? crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true) return null;
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var native = ReadNative(active, token); var projection = native is null ? null : PairedNativeOrder(active, native, token, requireOrderInversion: !bridgeXa);
            if (native is null || projection is null || native.Files.Any(f => !Encoding.ASCII.GetString(f.Record, 33, f.Record[32]).EndsWith(";1", StringComparison.Ordinal))) return null;
            if (bridgeXa && Encoding.ASCII.GetString(native.Pvd, 8, 32).Trim(' ', '\0') != "CD-RTOS CD-BRIDGE") return null;
            var source = await ObserveSources(active, native, matches, sources, token); if (source is null) { progress?.Report("JOLIET NATIVE ORDER declined: source/native closure unavailable."); return null; }
            var before = ReadNamespace(active, native, source, [], token); if (before is null) { progress?.Report("JOLIET NATIVE ORDER declined: complete current namespace unavailable."); return null; }
            if (!before.Versions || projection.Any(p => source.Parents[p.Key] != p.Value)) return null;
            var allowed = bridgeXa ? DeclaredBridgeCells(active, native, before) : AllowedCells(active, native, before);
            if (allowed is null) { progress?.Report("JOLIET NATIVE ORDER declined: protected metadata domain unavailable."); return null; }
            var patches = new List<ImageBytePatch>(); var expectedBodies = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            using var raw = File.OpenRead(imagePath);
            void Patch(long lba, byte[] payload)
            {
                var old = new byte[2352]; raw.Position = lba * 2352; raw.ReadExactly(old);
                int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(old);
                if (user < 0) throw new InvalidDataException("Metadata framing");
                if (old.AsSpan(user, 2048).SequenceEqual(payload)) return;
                var next = old.ToArray(); payload.CopyTo(next, user); SkeletonResurrectionService.RebuildForm1ProtectionFields(next);
                patches.Add(new(lba * 2352, old, next));
            }
            bool recordInversion = false;
            foreach (var node in native.Directories)
            {
                token.ThrowIfCancellationRequested(); string path = source.Parents[node.Path];
                var body = NativeRecordBody(native, source, node, before.Records[path], before.Bodies[path], controlComparer: bridgeXa ? StringComparer.Ordinal : null);
                if (body is null) return null; expectedBodies[path] = body;
                recordInversion |= !body.AsSpan().SequenceEqual(before.Bodies[path]);
                long extent = before.Nodes.Single(n => n.Path == path).Extent;
                for (int at = 0; at < body.Length; at += 2048) Patch(extent + at / 2048, body.AsSpan(at, 2048).ToArray());
            }
            if (!bridgeXa && !recordInversion) return null;
            var sequence = native.Directories.Select(d => before.Nodes.Single(n => n.Path == source.Parents[d.Path])).ToArray();
            var expectedTables = new Dictionary<uint, byte[]>();
            foreach (var table in before.Copies)
            {
                byte[]? bytes = NativeSequenceTable(table, sequence); if (bytes is null) return null;
                byte[] pages = table.Pages.SelectMany(p => p).ToArray(); bytes.CopyTo(pages, 0); expectedTables.Add(table.Lba, pages);
                for (int at = 0; at < pages.Length; at += 2048) Patch(table.Lba + at / 2048, pages.AsSpan(at, 2048).ToArray());
            }
            raw.Dispose(); // Release the baseline before a verified candidate may replace it.
            if (patches.Count is 0 or > SectorBudget || patches.Any(p => UnsupportedRawRecipes(active).Contains(p.Offset / 2352) ||
                !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, allowed, native.Primary, native.Known))) return null;
            var after = ReadNamespace(active, native, source, patches, token);
            if (after is null || after.Versions != before.Versions || !after.Nodes.SequenceEqual(sequence) || !after.Cells.SetEquals(before.Cells) ||
                after.Copies.Count != before.Copies.Count || expectedBodies.Any(p => !after.Bodies[p.Key].AsSpan().SequenceEqual(p.Value))) return null;
            foreach (var copy in after.Copies)
                if (!expectedTables.TryGetValue(copy.Lba, out var expected) || !expected.AsSpan().SequenceEqual(copy.Pages.SelectMany(p => p).ToArray())) return null;
            if (bridgeXa)
            {
                var selected = FindBridgeXaPatches(active, imagePath, native, after, patches, allowed, new ImageCrc32Patches(baseline.FileLength, initial), wanted, token);
                if (selected is null) return null;
                patches = selected;
                progress?.Report($"JOLIET BRIDGE XA: One complete PRIMARY record/table model plus an injective uniform-XA-byte CRC family selected {patches.Count} metadata frames; at most 256 byte values and one image.");
            }
            else progress?.Report($"JOLIET NATIVE ORDER: One complete paired-tree candidate follows logged PRIMARY record and table order in {patches.Count} frames; versions, directory extents and every serialized record field retained.");
            if (new ImageCrc32Patches(baseline.FileLength, initial).Calculate(patches) != wanted) return null;
            candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".native-order-candidate";
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate, new(current, patches), cancellationToken: token);
            var actual = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            if (actual.FileLength != baseline.FileLength || !actual.Hashes["CRC32"].Equals(active.ExpectedImageCrc32, StringComparison.OrdinalIgnoreCase) ||
                !actual.Hashes["MD5"].Equals(active.ExpectedImageMd5, StringComparison.OrdinalIgnoreCase) || !actual.Hashes["SHA-1"].Equals(active.ExpectedImageSha1, StringComparison.OrdinalIgnoreCase)) return null;
            var freshNative = ReadNative(active, token); var freshSource = freshNative is null ? null : await ObserveSources(active, freshNative, matches, sources, token);
            var freshBefore = freshSource is null ? null : ReadNamespace(active, freshNative!, freshSource, [], token);
            if (freshNative is null || freshSource is null || freshBefore is null || NativeStamp(native) != NativeStamp(freshNative) ||
                source.Stamp != freshSource.Stamp || NamespaceStamp(before) != NamespaceStamp(freshBefore)) return null;
            token.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report($"{(bridgeXa ? "JOLIET BRIDGE XA" : "JOLIET NATIVE ORDER")}: Every actual target size/CRC32/MD5/SHA1 matches; native/source evidence and baseline namespace revalidated.");
            return actual with { FilePath = imagePath };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("JOLIET NATIVE ORDER declined: " + e.Message); return null; }
        finally { if (candidate is not null && File.Exists(candidate)) File.Delete(candidate); }
    }
}


