using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One source/log-derived path-table and paired-directory permutation; all target hashes remain mandatory.</summary>
public sealed class DicJolietPairedLayoutRecoveryService
{
    private sealed record Node(ushort Parent, uint Extent, string Name, string Path);
    private sealed record Body(uint Length, byte[] Bytes);
    private sealed record Copy(uint Lba, bool Big, byte[] Bytes);
    private sealed record Evidence(bool Versions, List<Node> Nodes, List<Node> Folded, List<Copy> Copies,
        Dictionary<string, uint> NewExtents, Dictionary<string, Body> Bodies, HashSet<long> Allowed,
        IReadOnlySet<long> Primary, IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> Known);

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || current.RecordOrdering != JolietRecordOrdering.CaseSensitiveUcs2Identifier ||
            current.PathTableOrdering != JolietPathTableOrdering.CaseSensitiveUcs2Identifier ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            baseline.FileLength != inspection.SectorCount * 2352 || new FileInfo(imagePath).Length != baseline.FileLength ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            JolietNamingRuleService.ResolveForInspection(inspection, out _, out _) is not null ||
            !HasImageMarker(inspection, imagePath, cancellationToken) || !ValidateSources(inspection, matches, sourceDirectory)) return null;
        var view = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
        Evidence? evidence;
        try { evidence = Observe(view, matches, sourceDirectory, cancellationToken); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException)
        { progress?.Report("JOLIET PAIRED: Evidence declined: " + error.Message); return null; }
        if (evidence is null) return null;
        var importer = new DicLogImportService(); DicJolietMetadataPreview preview;
        try
        {
            preview = await importer.PreviewMatchedJolietVariationAsync(view, matches, sourceDirectory, false,
                new(current.RecordOrdering.Value, JolietPathTableOrdering.CaseInsensitiveUcs2Identifier, evidence.Versions,
                    JolietNameShortening.Preserve, false, ReserveDirectorySectorTerminator: false), cancellationToken);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or OverflowException)
        { progress?.Report("JOLIET PAIRED: Public source preview declined: " + error.Message); return null; }
        if (!preview.Update.Updated || preview.Patches.Count is 0 or > 16384 || !ValidatePreview(view, evidence, preview.Patches, cancellationToken) ||
            new ImageCrc32Patches(baseline.FileLength, initial).Calculate(preview.Patches) != expected) return null;
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".paired-layout-candidate";
        try
        {
            await importer.MaterializeJolietPreviewAsync(imagePath, candidate, preview, cancellationToken: cancellationToken);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            bool Match(string key, string? value) => string.IsNullOrWhiteSpace(value) || hashes.Hashes[key].Equals(value, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != inspection.SectorCount * 2352 || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            cancellationToken.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET PAIRED: Logged primary allocations and complete source ancestry verify a directory-range permutation with casefolded path tables; file records and packing are unchanged and every supplied hash and size matches.");
            return hashes with { FilePath = imagePath };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    private static uint Le(byte[] data, int p) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p));
    private static bool Both(byte[] data, int p) => Le(data, p) == BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p + 4));
    internal static bool HasMarker(ReadOnlySpan<byte> descriptor)
    {
        if (descriptor.Length != 2048 || descriptor[0] != 1 || !descriptor.Slice(1, 5).SequenceEqual("CD001"u8) || descriptor[6] != 1) return false;
        // An uninterpreted raw application-use build signature, not a software identity.
        string suffix = Encoding.ASCII.GetString(descriptor.Slice(883 + 480, 32)).Trim('\0', ' ');
        // Some SDK stamps append a parenthesized date which crosses the end
        // of Application Use. Its recognized version token remains evidence;
        // the date is not a naming policy and is never synthesized here.
        return Regex.IsMatch(suffix, @"(?:^|\x00)XCD32[0-9](?:\.[0-9]+){1,3}(?:$| \([0-9])", RegexOptions.CultureInvariant);
    }
    private static bool HasImageMarker(SkeletonInspectionResult inspection, string path, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        for (long lba = 16; lba < Math.Min(64, inspection.SectorCount); lba++)
        {
            var data = Read(input, inspection.SectorCount, lba, token); if (data is null) return false;
            if (!data.AsSpan(1, 5).SequenceEqual("CD001"u8) || data[6] != 1) continue;
            if (data[0] == 1) return HasMarker(data); if (data[0] == 255) return false;
        }
        return false;
    }

    private static bool Components(string? path, bool relative, out string[] parts)
    {
        parts = [];
        if (string.IsNullOrWhiteSpace(path)) return false;
        string p = path.Replace('\\', '/'); if (relative && p.StartsWith('/') || p.Contains("//", StringComparison.Ordinal)) return false;
        parts = p.TrimStart('/').Split('/');
        return parts.Length is > 0 and <= 128 && parts.All(x => x.Length > 0 && x is not ("." or "..") &&
            x[^1] is not ('.' or ' ') && !x.Any(c => c > 127 || char.IsControl(c) || c is ':' or '*' or '?' or '"' or '<' or '>' or '|'));
    }

    private static bool ValidateSources(SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources)
    {
        string root = Path.GetFullPath(sources).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (matches.Values.Any(m => !m.Entry.IsSpecial && !m.Entry.IsEmpty && !inspection.Entries.Any(e =>
                e.Path.Equals(m.Entry.Path, StringComparison.OrdinalIgnoreCase) && e.ExtentLba == m.Entry.ExtentLba && e.DataLength == m.Entry.DataLength))) return false;
        foreach (var entry in inspection.Entries.Where(e => !e.IsSpecial && !e.IsEmpty && e.DataLength > 0))
        {
            if (!matches.TryGetValue(entry.Path, out var m) || m.IsXa || m.SourceImageLba is not null ||
                m.SourceImageExtents is { Count: > 0 } || m.GeneratedPayload is not null ||
                m.Entry.ExtentLba != entry.ExtentLba || m.Entry.DataLength != entry.DataLength ||
                !string.Equals(m.Entry.IsoOriginalPath ?? m.Entry.Path, entry.IsoOriginalPath ?? entry.Path, StringComparison.OrdinalIgnoreCase) ||
                !Components(m.SourceRelativePath, true, out _) || !DicLogImportService.MatchedJolietPathCanBeUsed(m.SourceRelativePath!, entry.IsoOriginalPath ?? entry.Path, m.MatchMethod, false)) return false;
            var file = new FileInfo(m.SourcePath);
            if (!file.Exists || !file.FullName.StartsWith(root, StringComparison.OrdinalIgnoreCase) || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                file.Length != entry.DataLength || !used.Add(file.FullName) ||
                !DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sources, file.FullName)).Replace('\\', '/').Equals(m.SourceRelativePath!.Replace('\\', '/'), StringComparison.Ordinal)) return false;
            if (!string.IsNullOrWhiteSpace(entry.Sha1) && !entry.Sha1WasInferredFromZeroLength)
            { using var input = File.OpenRead(file.FullName); if (!Convert.ToHexString(SHA1.HashData(input)).Equals(entry.Sha1, StringComparison.OrdinalIgnoreCase)) return false; }
        }
        return used.Count > 0;
    }

    private static byte[]? Read(FileStream input, long count, long lba, CancellationToken token, IReadOnlyDictionary<long, ImageBytePatch>? patches = null)
    {
        token.ThrowIfCancellationRequested(); if (lba < 0 || lba >= count) return null;
        var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame);
        if (patches?.TryGetValue(lba * 2352, out var patch) == true)
        { if (!frame.AsSpan().SequenceEqual(patch.Original)) return null; frame = patch.Replacement; }
        int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame);
        return user < 0 ? null : frame.AsSpan(user, 2048).ToArray();
    }
    private static byte[]? Table(uint lba, uint length, Func<long, byte[]?> read)
    {
        if (lba == 0 || length is < 10 or > 1048576) return null;
        var data = new byte[length];
        for (int p = 0; p < data.Length; p += 2048)
        { var part = read(lba + p / 2048); if (part is null) return null; part.AsSpan(0, Math.Min(2048, data.Length - p)).CopyTo(data.AsSpan(p)); }
        return data;
    }
    private static List<Node>? Parse(byte[] bytes, bool big, bool unicode)
    {
        var result = new List<Node>(); var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int p = 0; p < bytes.Length;)
        {
            if (p + 8 > bytes.Length) return null; int n = bytes[p], length = 8 + n + (n & 1);
            if (n == 0 || p + length > bytes.Length || bytes[p + 1] != 0) return null;
            ushort parent = big ? BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(p + 6)) : BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(p + 6));
            uint extent = big ? BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(p + 2)) : Le(bytes, p + 2);
            string name, path;
            if (result.Count == 0) { if (n != 1 || bytes[p + 8] != 0 || parent != 1) return null; name = ""; path = "/"; }
            else
            {
                if (parent == 0 || parent > result.Count || unicode && (n & 1) != 0 || !unicode && bytes.Skip(p + 8).Take(n).Any(b => b > 127)) return null;
                name = (unicode ? Encoding.BigEndianUnicode : Encoding.ASCII).GetString(bytes, p + 8, n);
                if (!Components(name, true, out var parts) || parts.Length != 1) return null;
                path = result[parent - 1].Path.TrimEnd('/') + "/" + name;
            }
            if (!paths.Add(path)) return null; result.Add(new(parent, extent, name, path)); if (result.Count > 4096) return null; p += length;
        }
        return result;
    }

    private static Dictionary<string, string>? Ancestry(IReadOnlyList<Node> primary, IReadOnlyList<Node> nodes,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches)
    {
        var p = primary.ToDictionary(n => n.Path, StringComparer.OrdinalIgnoreCase); var s = nodes.ToDictionary(n => n.Path, StringComparer.OrdinalIgnoreCase);
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["/"] = "/" };
        var reverse = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["/"] = "/" };
        bool Bind(string from, string to)
        {
            if (!p.ContainsKey(from) || !s.TryGetValue(to, out var source) || map.TryGetValue(from, out var old) && old != source.Path ||
                reverse.TryGetValue(source.Path, out var owner) && !owner.Equals(from, StringComparison.OrdinalIgnoreCase)) return false;
            map[from] = source.Path; reverse[source.Path] = from; return true;
        }
        foreach (var m in matches.Values.Where(m => !m.Entry.IsSpecial && !m.Entry.IsEmpty && m.Entry.DataLength > 0))
        {
            if (!Components(m.Entry.IsoOriginalPath ?? m.Entry.Path, false, out var a) || !Components(m.SourceRelativePath, true, out var b) || a.Length != b.Length) return null;
            string from = "", to = "";
            for (int i = 0; i < a.Length - 1; i++) { from += "/" + a[i]; to += "/" + b[i]; if (!Bind(from, to)) return null; }
        }
        foreach (var n in primary)
            if (!map.ContainsKey(n.Path) && map.TryGetValue(primary[n.Parent - 1].Path, out var parent) &&
                s.TryGetValue(parent.TrimEnd('/') + "/" + n.Name, out var literal) && !Bind(n.Path, literal.Path)) return null;
        if (map.Count != primary.Count || reverse.Count != nodes.Count) return null;
        foreach (var n in primary)
            if (!s.TryGetValue(map[n.Path], out var paired) || map[primary[n.Parent - 1].Path] != nodes[paired.Parent - 1].Path) return null;
        return map;
    }

    private static Evidence? Observe(SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, CancellationToken token)
    {
        using var input = File.OpenRead(inspection.EffectiveSkeletonPath); byte[]? R(long lba) => Read(input, inspection.SectorCount, lba, token);
        var known = DicLogImportService.ReadFillEvidence(inspection, token); byte[]? pvd = null, svd = null; long pvdLba = -1;
        for (long lba = 16; lba < Math.Min(64, inspection.SectorCount); lba++)
        {
            var d = R(lba); if (d is null) return null; if (!d.AsSpan(1, 5).SequenceEqual("CD001"u8) || d[6] != 1) continue;
            if (d[0] == 1 && pvd is null) { pvd = d; pvdLba = lba; }
            if (d[0] == 2 && d[88] == '%' && d[89] == '/' && d[90] is 64 or 67 or 69) { if (svd is not null) return null; svd = d; }
            if (d[0] == 255) break;
        }
        if (pvd is null || svd is null || !HasMarker(pvd) || !known.TryGetValue(pvdLba, out var captured) ||
            Enumerable.Range(883 + 480, 32).Any(p => !captured.Known[p] || captured.Data[p] != pvd[p]) ||
            !Both(pvd, 132) || !Both(svd, 132) || !Both(svd, 158) || !Both(pvd, 80) || Le(pvd, 80) > inspection.SectorCount) return null;
        var primaryBytes = Table(Le(pvd, 140), Le(pvd, 132), R);
        if (primaryBytes is null || !primaryBytes.AsSpan().SequenceEqual(DicLogImportService.ReadLoggedPrimaryPathTable(inspection, token))) return null;
        var primary = Parse(primaryBytes, false, false); if (primary is null) return null;
        List<Node>? nodes = null; var copies = new List<Copy>(); var tableCells = new HashSet<long>();
        foreach ((int field, bool big) in new[] { (140, false), (144, false), (148, true), (152, true) })
        {
            uint lba = big ? BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(field)) : Le(svd, field); if (lba == 0) continue;
            var bytes = Table(lba, Le(svd, 132), R); if (bytes is null) return null;
            var copy = Parse(bytes, big, true); if (copy is null || nodes is not null && !nodes.SequenceEqual(copy)) return null;
            nodes ??= copy; copies.Add(new(lba, big, bytes)); for (long n = 0; n < (bytes.Length + 2047L) / 2048; n++) tableCells.Add(lba + n);
        }
        if (nodes is null || nodes.Count is < 3 or > 4096 || nodes.Count != primary.Count || nodes.Select(n => n.Extent).Distinct().Count() != nodes.Count || primary.Select(n => n.Extent).Distinct().Count() != primary.Count) return null;
        var map = Ancestry(primary, nodes, matches); if (map is null) return null;
        foreach (var n in nodes.Skip(1)) if (!Directory.Exists(Path.Combine(sources, n.Path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)))) return null;
        bool inversion = false;
        foreach (var siblings in nodes.Skip(1).GroupBy(n => n.Parent))
        { var names = siblings.Select(n => n.Name).ToArray(); if (!names.SequenceEqual(names.OrderBy(n => n, StringComparer.Ordinal))) return null; inversion |= !names.SequenceEqual(names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)); }
        if (!inversion) return null;
        var folded = new List<Node> { nodes[0] };
        for (int i = 0; i < folded.Count; i++) { int parent = nodes.IndexOf(folded[i]) + 1; folded.AddRange(nodes.Skip(1).Where(n => n.Parent == parent).OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)); }
        if (!folded.Select(n => n.Path).SequenceEqual(primary.Select(n => map[n.Path]), StringComparer.Ordinal)) return null;
        var extents = new Dictionary<string, uint>(StringComparer.Ordinal); var bodies = new Dictionary<string, Body>(StringComparer.Ordinal);
        var oldRanges = new HashSet<(long Start, long Count)>(); var newRanges = new HashSet<(long Start, long Count)>(); var oldCells = new HashSet<long>(); var newCells = new HashSet<long>();
        var policies = new HashSet<bool>(); int budget = 0; bool moved = false;
        foreach (var n in primary)
        {
            var first = R(n.Extent);
            if (first is null || first[0] < 34 || first[1] != 0 || first[25] != 2 || first[26] != 0 || first[27] != 0 || first[32] != 1 || first[33] != 0 ||
                !Both(first, 2) || !Both(first, 10) || Le(first, 2) != n.Extent || !known.TryGetValue(n.Extent, out var self) ||
                new[] { 0, 1, 25, 26, 27, 32, 33 }.Concat(Enumerable.Range(2, 16)).Any(p => !self.Known[p] || self.Data[p] != first[p])) return null;
            uint size = Le(first, 10); if (size is 0 or > 8388608) return null;
            long start = n.Extent + (size + 2047L) / 2048; if (start > uint.MaxValue) return null; extents[map[n.Path]] = (uint)start;
        }
        if (extents["/"] != Le(svd, 158)) return null;
        foreach (var n in nodes)
        {
            var body = ReadBody(n.Extent, R, ref budget); if (body is null || !ValidBody(n, body, nodes, n2 => n2.Extent, policies)) return null;
            bodies[n.Path] = body; long count = body.Bytes.Length / 2048; uint start = extents[n.Path]; moved |= start != n.Extent;
            if (start + count > Le(pvd, 80)) return null;
            oldRanges.Add((n.Extent, count)); newRanges.Add((start, count));
            for (long s = 0; s < count; s++) if (!oldCells.Add(n.Extent + s) || !newCells.Add(start + s)) return null;
        }
        var protectedPrimary = DicLogImportService.ReadPrimaryFilesystemProtection(inspection, token);
        if (!moved || policies.Count != 1 || !oldRanges.SetEquals(newRanges) || !oldCells.SetEquals(newCells) || oldCells.Overlaps(tableCells) || oldCells.Overlaps(protectedPrimary) || tableCells.Overlaps(protectedPrimary)) return null;
        oldCells.UnionWith(tableCells); return new(policies.Single(), nodes, folded, copies, extents, bodies, oldCells, protectedPrimary, known);
    }

    private static Body? ReadBody(uint lba, Func<long, byte[]?> read, ref int budget)
    {
        var first = read(lba); if (first is null || first[0] < 34 || (first[25] & 2) == 0 || first[32] != 1 || first[33] != 0 || !Both(first, 2) || Le(first, 2) != lba || !Both(first, 10)) return null;
        uint length = Le(first, 10); if (length is 0 or > 8388608) return null;
        int sectors = checked((int)((length + 2047L) / 2048)); budget += sectors; if (budget > 16384) return null;
        var bytes = new byte[sectors * 2048]; first.CopyTo(bytes, 0);
        for (int n = 1; n < sectors; n++) { var part = read(lba + n); if (part is null) return null; part.CopyTo(bytes, n * 2048); }
        return new(length, bytes);
    }
    private static bool ValidBody(Node node, Body body, IReadOnlyList<Node> nodes, Func<Node, uint> extent, HashSet<bool>? policies = null)
    {
        int specials = 0; var children = nodes.Skip(1).Where(n => nodes[n.Parent - 1].Path == node.Path).ToDictionary(n => n.Name, StringComparer.Ordinal);
        for (int sector = 0; sector < body.Bytes.Length; sector += 2048)
        for (int p = sector; p < sector + 2048 && body.Bytes[p] != 0;)
        {
            var b = body.Bytes; int length = b[p]; if (length < 34 || p + length > sector + 2048 || !Both(b, p + 2) || !Both(b, p + 10)) return false;
            int id = b[p + 32]; if (id == 0 || 33 + id > length) return false;
            if (id == 1 && b[p + 33] <= 1)
            { if (specials > 1 || (b[p + 25] & 2) == 0 || Le(b, p + 2) != extent(specials++ == 0 ? node : nodes[node.Parent - 1])) return false; }
            else
            {
                if ((id & 1) != 0) return false; string name = Encoding.BigEndianUnicode.GetString(b, p + 33, id);
                if ((b[p + 25] & 2) != 0)
                { if (!children.Remove(name, out var child) || Le(b, p + 2) != extent(child)) return false; }
                else { int suffix = name.LastIndexOf(';'); if (suffix >= 0 && !name.EndsWith(";1", StringComparison.Ordinal)) return false; policies?.Add(suffix >= 0); }
            }
            p += length;
        }
        return specials == 2 && children.Count == 0;
    }
    internal static byte[]? NormalizeDirectoryExtents(byte[] body)
    {
        if (body.Length == 0 || body.Length % 2048 != 0) return null;
        var result = (byte[])body.Clone();
        for (int sector = 0; sector < result.Length; sector += 2048)
        for (int p = sector; p < sector + 2048 && result[p] != 0;)
        { int n = result[p]; if (n < 34 || p + n > sector + 2048 || result[p + 32] + 33 > n) return null; if ((result[p + 25] & 2) != 0) result.AsSpan(p + 2, 8).Clear(); p += n; }
        return result;
    }
    private static bool ValidatePreview(SkeletonInspectionResult inspection, Evidence evidence, IReadOnlyList<ImageBytePatch> patches, CancellationToken token)
    {
        if (patches.Select(p => p.Offset).Distinct().Count() != patches.Count || patches.Any(p => !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(inspection, p, evidence.Allowed, evidence.Primary, evidence.Known))) return false;
        var overlay = patches.ToDictionary(p => p.Offset); using var input = File.OpenRead(inspection.EffectiveSkeletonPath);
        byte[]? R(long lba) => Read(input, inspection.SectorCount, lba, token, overlay);
        var numbering = evidence.Folded.Select((n, i) => (n.Path, Number: checked((ushort)(i + 1)))).ToDictionary(n => n.Path, n => n.Number, StringComparer.Ordinal);
        foreach (var copy in evidence.Copies)
        {
            var expected = new byte[copy.Bytes.Length]; copy.Bytes.AsSpan(0, 10).CopyTo(expected); int p = 10;
            foreach (var n in evidence.Folded.Skip(1))
            {
                byte[] name = Encoding.BigEndianUnicode.GetBytes(n.Name); if (p + 8 + name.Length > expected.Length) return false;
                expected[p] = checked((byte)name.Length); ushort parent = numbering[evidence.Nodes[n.Parent - 1].Path];
                if (copy.Big) { BinaryPrimitives.WriteUInt32BigEndian(expected.AsSpan(p + 2), evidence.NewExtents[n.Path]); BinaryPrimitives.WriteUInt16BigEndian(expected.AsSpan(p + 6), parent); }
                else { BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(p + 2), evidence.NewExtents[n.Path]); BinaryPrimitives.WriteUInt16LittleEndian(expected.AsSpan(p + 6), parent); }
                name.CopyTo(expected, p + 8); p += 8 + name.Length;
            }
            if (p != expected.Length) return false;
            for (int offset = 0; offset < expected.Length; offset += 2048)
            {
                long lba = copy.Lba + offset / 2048; var old = Read(input, inspection.SectorCount, lba, token); var after = R(lba); if (old is null || after is null) return false;
                expected.AsSpan(offset, Math.Min(2048, expected.Length - offset)).CopyTo(old); if (!old.AsSpan().SequenceEqual(after)) return false;
            }
        }
        int budget = 0;
        foreach (var node in evidence.Nodes)
        {
            var after = ReadBody(evidence.NewExtents[node.Path], R, ref budget); var before = evidence.Bodies[node.Path];
            if (after is null || after.Length != before.Length || !ValidBody(node, after, evidence.Nodes, n => evidence.NewExtents[n.Path])) return false;
            var a = NormalizeDirectoryExtents(before.Bytes); var b = NormalizeDirectoryExtents(after.Bytes);
            if (a is null || b is null || !a.AsSpan().SequenceEqual(b)) return false;
        }
        return true;
    }
}
