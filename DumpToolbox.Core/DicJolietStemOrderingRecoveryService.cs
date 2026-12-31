using System.Globalization;
using System.Text;
using DumpToolbox.Core.Mastering;
namespace DumpToolbox.Core;

/// <summary>One complete source/log-witnessed filename-stem ordering candidate.</summary>
public sealed class DicJolietStemOrderingRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TryStemAsync(inspection, imagePath, matches, sourceDirectory, current, baseline, progress, cancellationToken);
}

internal sealed partial class DicJolietNativeNamespace
{
    private static bool HasCompleteStemAllocationWitness(NativeEvidence native, IReadOnlyDictionary<string, SkeletonSourceMatch> matches)
    {
        bool distinguishes = false;
        foreach (var parent in native.Files.Where(f => f.Length > 0).GroupBy(f => Parent(f.Path), StringComparer.Ordinal))
        {
            string? previous = null;
            foreach (var file in parent.OrderBy(f => f.Extent))
            {
                if (!matches.TryGetValue(file.Entry.Path, out var match) || match.SourceRelativePath is not { } relative) return false;
                string name = Leaf(relative.Replace('\\', '/'));
                if (!SafeComponent(name)) return false;
                if (previous is not null)
                {
                    if (JolietNameComparers.CaseSensitiveFilenameStemIdentifier.Compare(previous, name) > 0) return false;
                    distinguishes |= StringComparer.Ordinal.Compare(previous, name) > 0;
                }
                previous = name;
            }
        }
        return distinguishes;
    }

    // Recover the current sector-terminator policy from its serialized bytes.
    // If two indistinguishable controls would yield different sorted bytes,
    // this single-candidate route declines rather than guessing a policy.
    private static byte[]? PackRecords(IReadOnlyList<byte[]> rows, int bytes, bool reserveTerminator)
    {
        var body = new byte[bytes]; int at = 0;
        foreach (var row in rows)
        {
            if (at % 2048 + row.Length > (reserveTerminator ? 2047 : 2048)) at = (at / 2048 + 1) * 2048;
            if (at + row.Length > body.Length) return null;
            row.CopyTo(body, at); at += row.Length;
        }
        return body;
    }

    private static byte[]? StemBody(NativeEvidence native, SourceEvidence source, DirectoryNode node,
        IReadOnlyList<byte[]> rows, byte[] original, bool stableCurrentTies)
    {
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal); int rank = 0;
        foreach (var row in native.PrimaryRecords[node.Path].Skip(2))
        {
            string name = Encoding.ASCII.GetString(row, 33, row[32]); string path = Normalize(node.Path == "" ? name : node.Path + "/" + name);
            string? relative = (row[25] & 2) != 0 ? source.Parents.GetValueOrDefault(path) : source.NativeFiles.GetValueOrDefault(path);
            if (relative is null || !ranks.TryAdd(Leaf(relative), rank++)) return null;
        }
        string Name(byte[] row) => Encoding.BigEndianUnicode.GetString(row, 33, row[32]);
        string Key(byte[] row) { string name = Name(row); return (row[25] & 2) == 0 && name.EndsWith(";1", StringComparison.Ordinal) ? name[..^2] : name; }
        if (rows.Skip(2).Any(r => !ranks.ContainsKey(Key(r))) || ranks.Count != rows.Count - 2) return null;
        var ordered = rows.Skip(2).OrderBy(Name, JolietNameComparers.CaseSensitiveFilenameStemIdentifier);
        // Equal stems provide no strict ordering witness. Keep the bounded
        // original PRIMARY tie policy and one stable-current alternative.
        var sorted = rows.Take(2).Concat(stableCurrentTies ? ordered : ordered.ThenBy(r => ranks[Key(r)])).ToArray();
        byte[]? chosen = null;
        foreach (bool reserve in new[] { false, true })
        {
            var control = PackRecords(rows, original.Length, reserve);
            if (control is null || !control.AsSpan().SequenceEqual(original)) continue;
            var candidate = PackRecords(sorted, original.Length, reserve); if (candidate is null) return null;
            if (chosen is not null && !chosen.AsSpan().SequenceEqual(candidate)) return null;
            chosen = candidate;
        }
        return chosen;
    }

    internal async Task<HashCalculationResult?> TryStemAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); string? candidate = null;
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || current.RecordOrdering != JolietRecordOrdering.CaseSensitiveUcs2Identifier || current.PathTableOrdering is null ||
            // Version-only or table-only profiles do not lock record ordering.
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
            var native = ReadNative(active, token); if (native is null || !HasCompleteStemAllocationWitness(native, matches)) return null;
            var source = await ObserveSources(active, native, matches, sources, token); if (source is null) return null;
            var before = ReadNamespace(active, native, source, [], token); if (before is null) return null;
            var importer = new DicLogImportService();
            if (before.Records.Values.Any(rows => !rows.Skip(2).Select(r => Encoding.BigEndianUnicode.GetString(r, 33, r[32]))
                .SequenceEqual(rows.Skip(2).Select(r => Encoding.BigEndianUnicode.GetString(r, 33, r[32])).Order(StringComparer.Ordinal)))) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (bool stableCurrentTies in new[] { false, true })
            {
            var patches = new List<ImageBytePatch>(); var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            using (var raw = File.OpenRead(imagePath)) foreach (var node in native.Directories)
                {
                    token.ThrowIfCancellationRequested(); string path = source.Parents[node.Path];
                    byte[]? body = StemBody(native, source, node, before.Records[path], before.Bodies[path], stableCurrentTies); if (body is null) return null;
                    expected[path] = body; long extent = before.Nodes.Single(n => n.Path == path).Extent;
                    for (int p = 0; p < body.Length; p += 2048)
                    {
                        if (body.AsSpan(p, 2048).SequenceEqual(before.Bodies[path].AsSpan(p, 2048))) continue;
                        var old = new byte[2352]; raw.Position = (extent + p / 2048) * 2352; raw.ReadExactly(old); var next = old.ToArray();
                        int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(old); body.AsSpan(p, 2048).CopyTo(next.AsSpan(user, 2048));
                        SkeletonResurrectionService.RebuildForm1ProtectionFields(next); patches.Add(new((extent + p / 2048) * 2352, old, next));
                    }
                }
            if (patches.Count == 0) continue;
            if (patches.Count > SectorBudget || patches.Any(p => UnsupportedRawRecipes(active).Contains(p.Offset / 2352) ||
                !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, before.Cells, native.Primary, native.Known))) return null;
            string signature = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(patches.OrderBy(p => p.Offset).SelectMany(p => BitConverter.GetBytes(p.Offset).Concat(p.Replacement)).ToArray()));
            if (!seen.Add(signature)) continue;
            var after = ReadNamespace(active, native, source, patches, token);
            if (after is null || after.Versions != before.Versions || !after.Nodes.SequenceEqual(before.Nodes) || !after.Cells.SetEquals(before.Cells) ||
                !SameTablesExceptExtents(before, after) || expected.Any(p => !after.Bodies[p.Key].AsSpan().SequenceEqual(p.Value))) return null;
            progress?.Report($"JOLIET STEM: Complete live-file allocation agrees with filename stems and distinguishes whole identifiers; bounded {(stableCurrentTies ? "stable-current" : "PRIMARY-order")} ties permute existing record bytes in {patches.Count} frames. Versions, tables and allocations retained.");
            if (new ImageCrc32Patches(baseline.FileLength, initial).Calculate(patches) != wanted) continue;
            candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".stem-record-candidate";
            await importer.MaterializeJolietPreviewAsync(imagePath, candidate, new(current, patches), cancellationToken: token);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            if (hashes.FileLength != baseline.FileLength || !hashes.Hashes["CRC32"].Equals(active.ExpectedImageCrc32, StringComparison.OrdinalIgnoreCase) ||
                !hashes.Hashes["MD5"].Equals(active.ExpectedImageMd5, StringComparison.OrdinalIgnoreCase) || !hashes.Hashes["SHA-1"].Equals(active.ExpectedImageSha1, StringComparison.OrdinalIgnoreCase))
            { File.Delete(candidate); candidate = null; continue; }
            var freshNative = ReadNative(active, token); var freshSource = freshNative is null ? null : await ObserveSources(active, freshNative, matches, sources, token);
            var freshBefore = freshSource is null ? null : ReadNamespace(active, freshNative!, freshSource, [], token);
            if (freshNative is null || freshSource is null || freshBefore is null || NativeStamp(native) != NativeStamp(freshNative) ||
                source.Stamp != freshSource.Stamp || NamespaceStamp(before) != NamespaceStamp(freshBefore)) return null;
            token.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET STEM: Every actual target size/CRC32/MD5/SHA1 matches; native evidence, source payloads and baseline namespace revalidated.");
            return hashes with { FilePath = imagePath };
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("JOLIET STEM declined: " + e.Message); return null; }
        finally { if (candidate is not null && File.Exists(candidate)) File.Delete(candidate); }
    }
}
