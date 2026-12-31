using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One fully logged PRIMARY Type-M root-padding and UCS-2 record-order candidate.</summary>
public sealed class DicJolietTypeMRootPaddingRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TryTypeMPaddingAsync(inspection, imagePath, matches, sourceDirectory, current, baseline, progress, cancellationToken);
}

internal sealed partial class DicJolietNativeNamespace
{
    private static byte? NativeTypeMRootPad(NativeEvidence native)
    {
        byte? selected = null; var copies = new HashSet<uint>();
        foreach (int field in new[] { 148, 152 })
        {
            uint lba = BinaryPrimitives.ReadUInt32BigEndian(native.Pvd.AsSpan(field));
            if (lba == 0 || !copies.Add(lba)) continue;
            if (!native.Known.TryGetValue(lba, out var captured) || captured.Data.Length != 2048 || captured.Known.Length != 2048 ||
                !captured.Known.Take(10).All(x => x)) return null;
            var p = captured.Data;
            if (p[0] != 1 || p[1] != 0 || p[6] != 0 || p[7] != 1 || p[8] != 0 || p[9] == 0 ||
                BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(2)) != Le(native.Pvd, 158) || selected is byte old && old != p[9]) return null;
            selected = p[9];
        }
        return selected;
    }

    private static byte[]? WholeIdentifierBody(List<byte[]> rows, byte[] original)
    {
        string Name(byte[] row) => Encoding.BigEndianUnicode.GetString(row, 33, row[32]);
        var sorted = rows.Take(2).Concat(rows.Skip(2).OrderBy(Name, StringComparer.Ordinal)).ToArray();
        byte[]? chosen = null;
        foreach (bool reserve in new[] { false, true })
        {
            var control = PackRecords(rows, original.Length, reserve);
            if (control is null || !control.AsSpan().SequenceEqual(original)) continue;
            var candidate = PackRecords(sorted, original.Length, reserve);
            if (candidate is null || chosen is not null && !chosen.AsSpan().SequenceEqual(candidate)) return null;
            chosen = candidate;
        }
        return chosen;
    }

    internal async Task<HashCalculationResult?> TryTypeMPaddingAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); string? candidate = null;
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || current.RecordOrdering is not (JolietRecordOrdering.PreservePrimaryRecordOrder or JolietRecordOrdering.CaseSensitiveUcs2Identifier or JolietRecordOrdering.CaseInsensitiveUcs2Identifier) || current.PathTableOrdering is null ||
            JolietNamingRuleService.ResolveForInspection(inspection, out _, out _)?.RecordOrdering is not null ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            !System.Text.RegularExpressions.Regex.IsMatch(inspection.ExpectedImageMd5 ?? "", "^[0-9a-fA-F]{32}$") ||
            !System.Text.RegularExpressions.Regex.IsMatch(inspection.ExpectedImageSha1 ?? "", "^[0-9a-fA-F]{40}$") ||
            baseline.FileLength != inspection.SectorCount * 2352 || !File.Exists(imagePath) || new FileInfo(imagePath).Length != baseline.FileLength ||
            !baseline.Hashes.TryGetValue("CRC32", out string? crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true) return null;
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var native = ReadNative(active, token); byte? pad = native is null ? null : NativeTypeMRootPad(native);
            if (native is null || pad is null) { progress?.Report("JOLIET TYPE-M declined: complete logged native root-padding witness unavailable."); return null; }
            var source = await ObserveSources(active, native, matches, sources, token); if (source is null) { progress?.Report("JOLIET TYPE-M declined: source/native closure unavailable."); return null; }
            var before = ReadNamespace(active, native, source, [], token); if (before is null) { progress?.Report("JOLIET TYPE-M declined: complete current namespace unavailable."); return null; }
            if (current.RecordOrdering == JolietRecordOrdering.PreservePrimaryRecordOrder)
                foreach (var node in native.Directories)
                {
                    string path = source.Parents[node.Path];
                    var control = NativeRecordBody(native, source, node, before.Records[path], before.Bodies[path], before.Versions);
                    if (control is null || !control.AsSpan().SequenceEqual(before.Bodies[path])) return null;
                }
            var allowed = AllowedCells(active, native, before); if (allowed is null) { progress?.Report("JOLIET TYPE-M declined: complete packed metadata window unavailable."); return null; }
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
            foreach (var node in before.Nodes)
            {
                token.ThrowIfCancellationRequested(); var body = WholeIdentifierBody(before.Records[node.Path], before.Bodies[node.Path]);
                if (body is null) return null; expectedBodies[node.Path] = body;
                for (int at = 0; at < body.Length; at += 2048) Patch(node.Extent + at / 2048, body.AsSpan(at, 2048).ToArray());
            }
            foreach (var table in before.Copies.Where(c => c.Big))
            {
                var page = table.Pages[0].ToArray();
                if (page[0] != 1 || page[1] != 0 || page[6] != 0 || page[7] != 1 || page[8] != 0 || page[9] != 0 ||
                    BinaryPrimitives.ReadUInt32BigEndian(page.AsSpan(2)) != Le(native.Svd, 158)) return null;
                page[9] = pad.Value; Patch(table.Lba, page);
            }
            raw.Dispose(); // Release the baseline before a verified candidate may replace it.
            if (patches.Count is 0 or > SectorBudget || patches.Any(p => UnsupportedRawRecipes(active).Contains(p.Offset / 2352) ||
                !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, allowed, native.Primary, native.Known))) return null;
            var after = ReadNamespace(active, native, source, patches, token, allowRootPadding: true);
            if (after is null || after.Versions != before.Versions || !after.Nodes.SequenceEqual(before.Nodes) || !after.Cells.SetEquals(before.Cells) ||
                after.Copies.Count != before.Copies.Count || expectedBodies.Any(p => !after.Bodies[p.Key].AsSpan().SequenceEqual(p.Value))) return null;
            for (int n = 0; n < before.Copies.Count; n++)
            {
                var old = before.Copies[n]; var next = after.Copies[n];
                if (old.Lba != next.Lba || old.Big != next.Big) return null;
                byte[] expected = old.Pages.SelectMany(p => p).ToArray(); if (old.Big) expected[9] = pad.Value;
                if (!expected.AsSpan().SequenceEqual(next.Pages.SelectMany(p => p).ToArray())) return null;
            }
            progress?.Report($"JOLIET TYPE-M: One fully logged PRIMARY root-padding/UCS-2 record candidate, {patches.Count} frames; versions, tables, allocations and every serialized record field retained.");
            if (new ImageCrc32Patches(baseline.FileLength, initial).Calculate(patches) != wanted) return null;
            candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".type-m-padding-candidate";
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate, new(current, patches), cancellationToken: token);
            var actual = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            if (actual.FileLength != baseline.FileLength || !actual.Hashes["CRC32"].Equals(active.ExpectedImageCrc32, StringComparison.OrdinalIgnoreCase) ||
                !actual.Hashes["MD5"].Equals(active.ExpectedImageMd5, StringComparison.OrdinalIgnoreCase) || !actual.Hashes["SHA-1"].Equals(active.ExpectedImageSha1, StringComparison.OrdinalIgnoreCase)) return null;
            var freshNative = ReadNative(active, token); var freshSource = freshNative is null ? null : await ObserveSources(active, freshNative, matches, sources, token);
            var freshBefore = freshSource is null ? null : ReadNamespace(active, freshNative!, freshSource, [], token);
            if (freshNative is null || freshSource is null || freshBefore is null || NativeStamp(native) != NativeStamp(freshNative) ||
                source.Stamp != freshSource.Stamp || NamespaceStamp(before) != NamespaceStamp(freshBefore)) return null;
            token.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET TYPE-M: Every actual target size/CRC32/MD5/SHA1 matches; native/source evidence and baseline namespace revalidated.");
            return actual with { FilePath = imagePath };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("JOLIET TYPE-M declined: " + e.Message); return null; }
        finally { if (candidate is not null && File.Exists(candidate)) File.Delete(candidate); }
    }
}
