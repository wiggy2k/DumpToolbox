using System.Globalization;
using System.Security.Cryptography;
using DumpToolbox.Core;
namespace DumpToolbox.Core;

/// <summary>Complete native/source namespace evidence and bounded metadata candidates.</summary>
internal sealed partial class DicJolietNativeNamespace
{
    private const int SectorBudget = 4096;
    public sealed record CandidateEvidence(int OrdinaryFiles, int LogicalDirectories, int ChangedFrames, int CorrectedDotRoles, string PatchSha256, int MaterializedAttempts);
    public CandidateEvidence? Evidence { get; private set; }
    private static IEnumerable<long> UnsupportedRawRecipes(SkeletonInspectionResult i) =>
        (i.DicExactZeroSectorLbas ?? new HashSet<long>()).Concat(i.DicFill55ExceptHeaderLbas ?? new HashSet<long>()).Concat(i.DicLoggedFill55ExceptHeaderLbas ?? new HashSet<long>())
        .Concat(i.DicUnresolvedEccEdcMismatchLbas ?? new HashSet<long>()).Concat(i.DicMode2Form1QFaultLbas ?? new HashSet<long>()).Concat(i.NoEdcLbas ?? new HashSet<long>())
        .Concat(i.DicBlockIndicatorLbas).Concat(i.DicMode1ReservedOverrides.Keys);

    // Absence is a native evidence state, not null metadata or a timestamp hint.
    internal static bool IsKnownEmptyDot(byte[] record, byte identifier, byte[] captured, bool[] known, int offset)
        => record.Length == 34 && record[0] == 34 && record[1] == 0 && record[25] == 2 && record[26] == 0 && record[27] == 0 &&
           record[32] == 1 && record[33] == identifier && offset >= 0 && offset + 34 <= captured.Length && offset + 34 <= known.Length &&
           Enumerable.Range(0, 34).All(p => known[offset + p] && captured[offset + p] == record[p]);
    private static bool Apple14(ReadOnlySpan<byte> tail) => tail.Length == 14 && tail[0] == 'A' && tail[1] == 'A' && tail[2] == 14 && tail[3] == 2;

    private static (byte[] Body, List<byte[]> Rows)? CorrectDirectory(NativeEvidence native, DirectoryNode directory,
        List<byte[]> generated, byte[] original)
    {
        var rows = generated.Select(r => r.ToArray()).ToList(); var primary = native.PrimaryRecords[directory.Path];
        // Parent-visible tails are only corroboration of an inherited AA tail.
        // They never replace the native per-role absence witness.
        var visibleTails = new List<byte[]>();
        foreach (string path in new[] { directory.Path, directory.Parent }.Where(p => p != "").Distinct())
        {
            var parent = Parent(path); var leaf = Leaf(path);
            var visible = native.PrimaryRecords[parent].Skip(2).Single(r => (r[25] & 2) != 0 && System.Text.Encoding.ASCII.GetString(r, 33, r[32]) == leaf);
            int start = 33 + visible[32] + (visible[32] % 2 == 0 ? 1 : 0);
            if (Apple14(visible.AsSpan(start))) visibleTails.Add(visible.AsSpan(start).ToArray());
        }
        int nativeOffset = 0;
        for (int role = 0; role < 2; role++)
        {
            var record = primary[role]; long lba = directory.Extent + nativeOffset / 2048;
            if (!native.Known.TryGetValue(lba, out var capture)) return null;
            bool absent = IsKnownEmptyDot(record, (byte)role, capture.Data, capture.Known, nativeOffset % 2048);
            nativeOffset += record.Length;
            var candidate = rows[role];
            if (absent && candidate.Length > 34)
            {
                if (candidate.Length != 48 || candidate[32] != 1 || candidate[33] != role || !Apple14(candidate.AsSpan(34)) ||
                    !visibleTails.Any(t => candidate.AsSpan(34).SequenceEqual(t))) return null;
                rows[role] = candidate[..34]; rows[role][0] = 34;
            }
            // Known nonempty and unknown roles retain their complete generated record.
        }
        var body = new byte[original.Length]; int at = 0;
        foreach (var row in rows)
        {
            if (at % 2048 + row.Length > 2048) at += 2048 - at % 2048;
            if (at + row.Length > body.Length) return null;
            row.CopyTo(body, at); at += row.Length;
        }
        return (body, rows);
    }

    public async Task<HashCalculationResult?> TryKnownEmptyAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested(); string? candidate = null; Evidence = null;
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 || !current.Updated ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            !System.Text.RegularExpressions.Regex.IsMatch(inspection.ExpectedImageMd5 ?? "", "^[0-9a-fA-F]{32}$") ||
            !System.Text.RegularExpressions.Regex.IsMatch(inspection.ExpectedImageSha1 ?? "", "^[0-9a-fA-F]{40}$") ||
            baseline.FileLength != inspection.SectorCount * 2352 || !File.Exists(imagePath) || new FileInfo(imagePath).Length != baseline.FileLength ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true) return null;
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var native = ReadNative(active, token); if (native is null) return null;
            if (!native.PrimaryRecords.Values.Any(rows => rows.Take(2).Any(r => r.Length == 34)) ||
                !native.PrimaryRecords.Values.SelectMany(rows => rows.Skip(2)).Any(r => (r[25] & 2) != 0 &&
                    Apple14(r.AsSpan(33 + r[32] + (r[32] % 2 == 0 ? 1 : 0))))) return null;
            var source = await ObserveSources(active, native, matches, sources, token); if (source is null) return null;
            var before = ReadNamespace(active, native, source, [], token); if (before is null || AllowedCells(active, native, before) is null) return null;
            var importer = new DicLogImportService(); var control = await importer.PreviewMatchedJolietNamesAsync(active, matches, sources, false, token);
            if (!control.Update.Updated || control.Patches.Count != 0) return null;
            var patches = new List<ImageBytePatch>(); var expected = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal);
            using (var raw = File.OpenRead(imagePath)) foreach (var node in native.Directories)
                {
                    token.ThrowIfCancellationRequested(); string path = source.Parents[node.Path];
                    var fix = CorrectDirectory(native, node, before.Records[path], before.Bodies[path]); if (fix is null) return null; expected[path] = fix.Value.Rows;
                    long extent = before.Nodes.Single(n => n.Path == path).Extent;
                    for (int p = 0; p < fix.Value.Body.Length; p += 2048)
                    {
                        if (fix.Value.Body.AsSpan(p, 2048).SequenceEqual(before.Bodies[path].AsSpan(p, 2048))) continue;
                        var old = new byte[2352]; raw.Position = (extent + p / 2048) * 2352; raw.ReadExactly(old); var next = old.ToArray();
                        int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(old); fix.Value.Body.AsSpan(p, 2048).CopyTo(next.AsSpan(user, 2048)); SkeletonResurrectionService.RebuildForm1ProtectionFields(next);
                        patches.Add(new((extent + p / 2048) * 2352, old, next));
                    }
                }
            if (patches.Count is 0 or > SectorBudget || patches.Any(p => UnsupportedRawRecipes(active).Contains(p.Offset / 2352) || !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, before.Cells, native.Primary, native.Known))) return null;
            var after = ReadNamespace(active, native, source, patches, token);
            if (after is null || after.Versions != before.Versions || !after.Nodes.SequenceEqual(before.Nodes) || !after.Cells.SetEquals(before.Cells) || !SameTablesExceptExtents(before, after) ||
                expected.Any(p => !after.Records.TryGetValue(p.Key, out var rows) || !rows.Select(Convert.ToHexString).SequenceEqual(p.Value.Select(Convert.ToHexString)))) return null;
            using (var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                foreach (var p in patches.OrderBy(p => p.Offset)) { digest.AppendData(BitConverter.GetBytes(p.Offset)); digest.AppendData(p.Original); digest.AppendData(p.Replacement); }
                int corrected = expected.Sum(p => p.Value.Take(2).Zip(before.Records[p.Key].Take(2)).Count(pair => pair.First.Length != pair.Second.Length));
                Evidence = new(source.Files.Count, source.Directories.Length, patches.Count, corrected, Convert.ToHexString(digest.GetHashAndReset()), 0);
            }
            progress?.Report($"KNOWN EMPTY AA: one source/native-derived candidate, {patches.Count} metadata frames, {Evidence.CorrectedDotRoles} fully known empty dot roles; no reference input.");
            if (new ImageCrc32Patches(baseline.FileLength, initial).Calculate(patches) != wanted) return null;
            candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".known-empty-candidate";
            Evidence = Evidence with { MaterializedAttempts = 1 };
            await importer.MaterializeJolietPreviewAsync(imagePath, candidate, new(current, patches), cancellationToken: token);
            var actual = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            if (actual.FileLength != baseline.FileLength || !actual.Hashes["CRC32"].Equals(active.ExpectedImageCrc32, StringComparison.OrdinalIgnoreCase) ||
                !actual.Hashes["MD5"].Equals(active.ExpectedImageMd5, StringComparison.OrdinalIgnoreCase) || !actual.Hashes["SHA-1"].Equals(active.ExpectedImageSha1, StringComparison.OrdinalIgnoreCase)) return null;
            var freshNative = ReadNative(active, token); var freshSource = freshNative is null ? null : await ObserveSources(active, freshNative, matches, sources, token);
            var freshBefore = freshSource is null ? null : ReadNamespace(active, freshNative!, freshSource, [], token);
            if (freshNative is null || freshSource is null || freshBefore is null || NativeStamp(native) != NativeStamp(freshNative) || source.Stamp != freshSource.Stamp || NamespaceStamp(before) != NamespaceStamp(freshBefore)) return null;
            token.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true); progress?.Report("KNOWN EMPTY AA: actual size/CRC32/MD5/SHA1 matched; complete native/source evidence revalidated; no identity or writer-default override."); return actual with { FilePath = imagePath };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("KNOWN EMPTY AA declined: " + e.Message); return null; }
        finally { if (candidate is not null && File.Exists(candidate)) File.Delete(candidate); }
    }
    private static string NativeStamp(NativeEvidence n)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); h.AppendData(n.Pvd); h.AppendData(n.Svd);
        foreach (var k in n.Known.OrderBy(p => p.Key)) { h.AppendData(BitConverter.GetBytes(k.Key)); h.AppendData(k.Value.Data); h.AppendData(k.Value.Known.Select(v => (byte)(v ? 1 : 0)).ToArray()); }
        return Convert.ToHexString(h.GetHashAndReset());
    }
}


