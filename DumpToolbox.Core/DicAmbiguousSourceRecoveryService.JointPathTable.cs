using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

public sealed partial class DicAmbiguousSourceRecoveryService
{
    private static string AssignmentIdentity(IReadOnlyDictionary<string, SkeletonSourceMatch> assignment)
        => string.Join('\n', assignment.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "\0" + p.Value.SourcePath));

    private static HashSet<string> UniformReciprocalPairAssignments(IReadOnlyList<Dictionary<string, SkeletonSourceMatch>> assignments)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (assignments.Count is < 2 or > 16) return result;
        var alternatives = assignments.SelectMany(a => a).GroupBy(p => p.Key)
            .Select(g => (Entry: g.First().Value.Entry, Sources: g.Select(p => p.Value.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => DiscExtractionHostNames.DecodePath(Path.GetFileName(p)), StringComparer.Ordinal).ThenBy(p => p, StringComparer.Ordinal).ToArray())).ToArray();
        if (alternatives.Length is < 2 or > 8 || alternatives.Any(a => a.Sources.Length != 2)) return result;
        var pairs = alternatives.GroupBy(a => string.Join('\0', a.Sources), StringComparer.OrdinalIgnoreCase).ToArray();
        if (pairs.Length > 4 || pairs.Any(p => p.Count() != 2)) return result;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expected = new[] { new Dictionary<string, string>(), new Dictionary<string, string>() };
        foreach (var family in pairs)
        {
            var ranked = family.Select(a => (Alternative: a, Rank: System.Text.RegularExpressions.Regex.Match(
                Leaf(a.Entry.IsoOriginalPath ?? a.Entry.Path), @"[~_]([0-9A-Fa-f]{1,6})(?:\.[^.;]+)?(?:;\d+)?$")))
                .ToArray();
            if (ranked.Any(a => !a.Rank.Success)) return result;
            var ordered = ranked.OrderBy(a => Convert.ToInt32(a.Rank.Groups[1].Value, 16)).ToArray();
            if (Convert.ToInt32(ordered[0].Rank.Groups[1].Value, 16) == Convert.ToInt32(ordered[1].Rank.Groups[1].Value, 16)) return result;
            var sources = ordered[0].Alternative.Sources;
            if (!sources.All(used.Add)) return result;
            for (int i = 0; i < 2; i++) for (int policy = 0; policy < 2; policy++)
                    expected[policy][ordered[i].Alternative.Entry.Path] = sources[policy == 0 ? i : 1 - i];
        }
        foreach (var assignment in assignments)
            if (expected.Any(e => e.Count == assignment.Count && assignment.All(p => e.TryGetValue(p.Key, out string? source) &&
                source.Equals(p.Value.SourcePath, StringComparison.OrdinalIgnoreCase)))) result.Add(AssignmentIdentity(assignment));
        return result.Count == 2 ? result : new(StringComparer.Ordinal);
    }
    private static JointSourceLease? TryJointSourceLease(SkeletonInspectionResult inspection, string source,
        int missing, long choices, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            inspection.BaseLba != 0 || missing is not (2 or 4 or 6 or 8) || choices is < 2 or > 16) return null;
        try { return new JointSourceLease(source, inspection, token); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return null; }
    }
    private sealed record JointTableNode(string Path, string Parent, uint Extent);

    // Exactly one independent policy, combined with at most sixteen complete small
    // assignments. No alternate file versions, record ordering or allocation flags.
    private static async Task<IReadOnlyList<(DicJolietMetadataPreview Preview, bool Joint)>> JointTablePreviews(
        DicLogImportService importer, SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources,
        DicJolietMetadataPreview current, JointSourceLease? lease, CancellationToken token)
    {
        var result = new List<(DicJolietMetadataPreview, bool)> { (current, false) };
        if (lease is null || !current.Update.Updated || current.Update.RecordOrdering is not { } records ||
            current.Update.PathTableOrdering == JolietPathTableOrdering.PreservePrimaryDirectoryOrder ||
            JolietNamingRuleService.ResolveForInspection(inspection, out _, out _) is not null) return result;
        try
        {
            if (!HasIndependentPrimaryTableInversion(inspection, matches, sources, current, token)) return result;
            var alternative = await importer.PreviewMatchedPrimaryPathTableAsync(inspection, matches, sources, records, token);
            if (alternative.Update.Updated && alternative.Patches.Count <= 2048 &&
                alternative.Patches.Sum(p => p.Original.LongLength + p.Replacement.LongLength) <= 256L * 1024 * 1024 &&
                DicCombinedMetadata.CandidateFingerprint(alternative.Patches) != DicCombinedMetadata.CandidateFingerprint(current.Patches))
                result.Add((alternative, true));
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException or IOException) { }
        return result;
    }

    private static bool HasIndependentPrimaryTableInversion(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietMetadataPreview preview, CancellationToken token)
    {
        if (inspection.SectorSize != 2352 || inspection.BaseLba != 0) return false;
        byte[] logged = DicLogImportService.ReadLoggedPrimaryPathTable(inspection, token);
        var native = ReadJointTable(logged, false, false);
        if (native is null || native.Count is < 3 or > 4096) return false;
        var patches = preview.Patches.ToDictionary(p => p.Offset);
        using var stream = File.OpenRead(inspection.EffectiveSkeletonPath);
        byte[] Read(long lba)
        {
            token.ThrowIfCancellationRequested();
            if (lba < 0 || lba >= inspection.SectorCount) throw new InvalidDataException("PT bounds");
            var frame = new byte[2352]; stream.Position = lba * 2352; stream.ReadExactly(frame);
            if (patches.TryGetValue(lba * 2352, out var patch))
            { if (!frame.AsSpan().SequenceEqual(patch.Original)) throw new InvalidDataException("PT original bytes"); frame = patch.Replacement; }
            int u = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame);
            if (u < 0) throw new InvalidDataException("PT frame"); return frame.AsSpan(u, 2048).ToArray();
        }
        byte[] Table(uint lba, uint size)
        {
            if (lba == 0 || size is < 10 or > 1048576) throw new InvalidDataException("PT size");
            var bytes = new byte[size];
            for (int n = 0; n < bytes.Length; n += 2048) Read(lba + n / 2048).AsSpan(0, Math.Min(2048, bytes.Length - n)).CopyTo(bytes.AsSpan(n));
            return bytes;
        }
        byte[]? pvd = null, svd = null;
        for (int lba = 16; lba < 80 && lba < inspection.SectorCount; lba++)
        {
            var d = Read(lba); if (!d.AsSpan(1, 5).SequenceEqual("CD001"u8) || d[6] != 1) return false;
            if (d[0] == 1) pvd ??= d;
            if (d[0] == 2) { if (svd is not null || !d.AsSpan(88, 2).SequenceEqual("%/"u8)) return false; svd = d; }
            if (d[0] == 255) break;
        }
        uint Le(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
        if (pvd is null || svd is null || !Table(Le(pvd, 140), Le(pvd, 132)).AsSpan().SequenceEqual(logged)) return false;
        List<JointTableNode>? current = null;
        foreach (var (field, big) in new[] { (140, false), (144, false), (148, true), (152, true) })
        {
            uint lba = big ? BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(field)) : Le(svd, field); if (lba == 0) continue;
            var copy = ReadJointTable(Table(lba, Le(svd, 132)), big, true);
            if (copy is null || current is not null && !current.SequenceEqual(copy)) return false;
            current ??= copy;
        }
        if (current is null || current.Count != native.Count) return false;
        var mapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [""] = "" };
        foreach (var match in matches.Values.Where(m => !m.Entry.IsSpecial))
        {
            if (match.SourceRelativePath is null) return false;
            string[] a = Normalize(match.Entry.IsoOriginalPath ?? match.Entry.Path).Split('/');
            string[] b = Normalize(match.SourceRelativePath).Split('/');
            if (a.Length != b.Length) return false;
            for (int depth = 1; depth < a.Length; depth++)
            {
                string primary = string.Join('/', a.Take(depth)), source = string.Join('/', b.Take(depth));
                if (mapping.TryGetValue(primary, out string? old) && old != source) return false;
                mapping[primary] = source;
            }
        }
        // Empty folders need their own reciprocal literal/projection evidence.
        foreach (var node in native.Skip(1).Where(n => !mapping.ContainsKey(n.Path)))
        {
            if (!mapping.TryGetValue(node.Parent, out string? parent)) return false;
            var candidates = current.Where(n => n.Path != "" && n.Parent == parent &&
                (Leaf(n.Path).Equals(Leaf(node.Path), StringComparison.OrdinalIgnoreCase) ||
                 DicForwardIsoAliasRecoveryService.ProjectComponent(Leaf(n.Path), 8).Equals(Leaf(node.Path), StringComparison.OrdinalIgnoreCase)))
                .Select(n => n.Path).ToArray();
            if (candidates.Length != 1 || mapping.Values.Contains(candidates[0], StringComparer.OrdinalIgnoreCase)) return false;
            mapping[node.Path] = candidates[0];
        }
        var ordinary = Directory.EnumerateDirectories(sources, "*", SearchOption.AllDirectories)
            .Select(p => Normalize(DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sources, p)))).Prepend("").ToHashSet(StringComparer.Ordinal);
        return mapping.Count == native.Count && mapping.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() == native.Count &&
            ordinary.SetEquals(current.Select(n => n.Path)) && ordinary.SetEquals(mapping.Values) &&
            !native.Select(n => mapping[n.Path]).SequenceEqual(current.Select(n => n.Path), StringComparer.Ordinal);
    }

    private static List<JointTableNode>? ReadJointTable(byte[] bytes, bool big, bool unicode)
    {
        var nodes = new List<JointTableNode>(); var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int p = 0; p < bytes.Length;)
        {
            if (p + 8 > bytes.Length || nodes.Count >= 4096) return null;
            int n = bytes[p], length = 8 + n + (n & 1);
            if (n == 0 || p + length > bytes.Length || bytes[p + 1] != 0 || (n & 1) != 0 && bytes[p + 8 + n] != 0) return null;
            ushort parent = big ? BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(p + 6)) : BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(p + 6));
            uint extent = big ? BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(p + 2)) : BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p + 2));
            string path = "", ancestor = "";
            if (nodes.Count == 0) { if (n != 1 || bytes[p + 8] != 0 || parent != 1) return null; }
            else
            {
                if (parent == 0 || parent > nodes.Count || unicode && n % 2 != 0 || !unicode && bytes.AsSpan(p + 8, n).ContainsAnyInRange((byte)128, (byte)255)) return null;
                string name = (unicode ? Encoding.BigEndianUnicode : Encoding.ASCII).GetString(bytes, p + 8, n);
                if (name is "" or "." or ".." || name.Any(c => c is '/' or '\\' or ':' || char.IsControl(c) || char.IsSurrogate(c))) return null;
                ancestor = nodes[parent - 1].Path; path = ancestor == "" ? name : ancestor + "/" + name;
            }
            if (!paths.Add(path)) return null; nodes.Add(new(path, ancestor, extent)); p += length;
        }
        return nodes.Count == 0 ? null : nodes;
    }

    private sealed class JointSourceLease : IDisposable
    {
        private readonly List<FileStream> holds = [];
        private readonly string root;
        private readonly string[] namespaceBefore;
        private readonly List<(string Path, string Hash)> facts = [];
        internal JointSourceLease(string source, SkeletonInspectionResult inspection, CancellationToken token)
        {
            root = Path.GetFullPath(source);
            try
            {
                for (var p = new DirectoryInfo(root); p is not null; p = p.Parent)
                    if ((p.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Source ancestor link");
                namespaceBefore = Namespace(root);
                if (namespaceBefore.Length > 100000) throw new InvalidDataException("Source namespace bound");
                var paths = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
                if (paths.Length > 8192 || paths.Sum(p => new FileInfo(p).Length) > inspection.SectorCount * 2352 * 2) throw new InvalidDataException("Source byte bound");
                foreach (string path in paths.Concat(new[] { inspection.EffectiveSkeletonPath, inspection.HashPath }).Concat(inspection.CompanionPaths ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested(); if (!File.Exists(path)) continue;
                    var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
                    holds.Add(stream); facts.Add((path, Digest(stream, token)));
                }
            }
            catch { Dispose(); throw; }
        }
        private static string[] Namespace(string source) => Directory.EnumerateFileSystemEntries(source, "*", SearchOption.AllDirectories)
            .Select(p => { if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Source link"); return DiscExtractionHostNames.DecodePath(Path.GetRelativePath(source, p)) + (Directory.Exists(p) ? "/" : ":" + new FileInfo(p).Length + ":" + File.GetLastWriteTimeUtc(p).Ticks); })
            .Order(StringComparer.Ordinal).ToArray();
        private static string Digest(FileStream stream, CancellationToken token)
        {
            stream.Position = 0; using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); var buffer = new byte[1024 * 1024]; int read;
            while ((read = stream.Read(buffer)) != 0) { token.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, read); }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        internal bool Unchanged(CancellationToken token) => namespaceBefore.SequenceEqual(Namespace(root)) &&
            facts.Select((f, n) => Digest(holds[n], token) == f.Hash).All(x => x);
        public void Dispose() { foreach (var stream in holds) stream.Dispose(); }
    }
}
