using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One logged-alias-supported path-table-only candidate; never a default writer policy.</summary>
public sealed partial class DicJolietPathTableOrderingRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || current.RecordOrdering is not (JolietRecordOrdering.CaseSensitiveUcs2Identifier or JolietRecordOrdering.ShiftJisByteOrder) ||
            current.PathTableOrdering is not (JolietPathTableOrdering.CaseSensitiveUcs2Identifier or JolietPathTableOrdering.ShiftJisByteOrder) ||
            inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path)) ||
            matches.Values.Any(m => !m.Entry.IsSpecial && !m.Entry.IsEmpty &&
                (string.IsNullOrWhiteSpace(m.SourceRelativePath) || !DicLogImportService.MatchedJolietPathCanBeUsed(m.SourceRelativePath,
                    m.Entry.IsoOriginalPath ?? m.Entry.Path, m.MatchMethod, false))) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            baseline.FileLength != inspection.SectorCount * inspection.SectorSize || new FileInfo(imagePath).Length != baseline.FileLength ||
            !baseline.Hashes.TryGetValue("CRC32", out string? crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            JolietNamingRuleService.ResolveForInspection(inspection, out _, out _) is not null)
        { if(current.RecordOrdering==JolietRecordOrdering.ShiftJisByteOrder)progress?.Report("JOLIET PT: Shift-JIS path-table recovery declined the initial evidence checks.");return null; }

        Evidence? evidence;
        bool shiftJisAliases = current.RecordOrdering == JolietRecordOrdering.ShiftJisByteOrder;
        try { evidence = Observe(inspection, imagePath, matches, sourceDirectory, cancellationToken, shiftJisAliases,
            current.PathTableOrdering == JolietPathTableOrdering.ShiftJisByteOrder); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException)
        { progress?.Report("JOLIET PT: Logged path-table evidence declined: " + error.Message); return null; }
        if (evidence is null) {if(shiftJisAliases)progress?.Report("JOLIET PT: Shift-JIS directory correspondence did not close.");return null;}
        var importer = new DicLogImportService();
        DicJolietMetadataPreview preview;
        try
        {
            preview = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sourceDirectory, false,
                new(current.RecordOrdering.Value, JolietPathTableOrdering.CaseInsensitiveUcs2Identifier, evidence.Versions,
                    JolietNameShortening.Preserve, false, ReserveDirectorySectorTerminator: false), cancellationToken);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or OverflowException)
        { progress?.Report("JOLIET PT: Source-backed path-table candidate declined: " + error.Message); return null; }
        var known = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
        if (!preview.Update.Updated || preview.Patches.Count is 0 or > 2048 ||
            preview.Patches.Any(p => !IsSafeTablePatch(inspection, p, evidence.TableSectors, evidence.PrimarySectors, known) ||
                !evidence.ExpectedPayloads[p.Offset / 2352].AsSpan().SequenceEqual(p.Replacement.AsSpan(PayloadOffset(p.Replacement), 2048))) ||
            new ImageCrc32Patches(baseline.FileLength, initial).Calculate(preview.Patches) != expected)
        {if(shiftJisAliases)progress?.Report($"JOLIET PT: Shift-JIS table-only candidate rejected; {preview.Patches.Count} changed sector(s), CRC32 {new ImageCrc32Patches(baseline.FileLength, initial).Calculate(preview.Patches):x8}.");return null;}
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".path-table-order-candidate";
        try
        {
            await importer.MaterializeJolietPreviewAsync(imagePath, candidate, preview, cancellationToken: cancellationToken);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != inspection.SectorCount * inspection.SectorSize || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            cancellationToken.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report(evidence.PairedRenames
                ? "JOLIET PT: Complete reciprocal source ancestry and logged paired-directory geometry support independent casefolded path-table order; only supplementary tables changed and every supplied target hash and size matches."
                : "JOLIET PT: Complete logged stable aliases support independent casefolded path-table order; only supplementary tables changed and every supplied target hash and size matches.");
            return hashes with { FilePath = imagePath };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    private sealed record Node(ushort Parent, uint Extent, string Name, string Path);
    private sealed record Evidence(bool Versions, HashSet<long> TableSectors, IReadOnlySet<long> PrimarySectors,
        Dictionary<long, byte[]> ExpectedPayloads, bool PairedRenames);
    private static uint Le(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
    private static bool Both(byte[] bytes, int offset) => Le(bytes, offset) == BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset + 4));
    internal static int PayloadOffset(ReadOnlySpan<byte> frame) => frame.Length != 2352 ? -1 : frame[15] == 1 ? 16 :
        frame[15] == 2 && (frame[18] & 32) == 0 && frame.Slice(16, 4).SequenceEqual(frame.Slice(20, 4)) ? 24 : -1;

    private static Evidence? Observe(SkeletonInspectionResult inspection, string path,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, CancellationToken token,
        bool shiftJisAliases, bool shiftJisTable)
    {
        using var stream = File.OpenRead(path);
        byte[]? Read(long lba)
        {
            token.ThrowIfCancellationRequested(); if (lba < 0 || lba >= inspection.SectorCount) return null;
            var frame = new byte[2352]; stream.Position = lba * 2352; stream.ReadExactly(frame); int u = PayloadOffset(frame);
            return u < 0 ? null : frame.AsSpan(u, 2048).ToArray();
        }
        byte[]? pvd = null, svd = null;
        for (long lba = 16; lba < Math.Min(64, inspection.SectorCount); lba++)
        {
            var data = Read(lba); if (data is null) return null;
            if (!data.AsSpan(1, 5).SequenceEqual("CD001"u8) || data[6] != 1) continue;
            if (data[0] == 1) pvd ??= data;
            if (data[0] == 2 && data[88] == '%' && data[89] == '/' && data[90] is 64 or 67 or 69)
            { if (svd is not null) return null; svd = data; }
            if (data[0] == 255) break;
        }
        if (pvd is null || svd is null || !Both(pvd, 132) || !Both(svd, 132)) return null;
        byte[]? Table(uint lba, uint length)
        {
            if (lba == 0 || length is < 10 or > 1048576) return null;
            var result = new byte[length];
            for (int p = 0; p < result.Length; p += 2048)
            { var data = Read(lba + p / 2048); if (data is null) return null; data.AsSpan(0, Math.Min(2048, result.Length - p)).CopyTo(result.AsSpan(p)); }
            return result;
        }
        uint primaryLength = Le(pvd, 132), length = Le(svd, 132);
        var logged = DicLogImportService.ReadLoggedPrimaryPathTable(inspection, token);
        var primary = Table(Le(pvd, 140), primaryLength);
        if (primary is null || !primary.AsSpan().SequenceEqual(logged)) {if(shiftJisAliases)throw new InvalidDataException("Native primary path table differs from serialized logs");return null;}
        var original = Parse(primary, false, false, shiftJisAliases); if (original is null) {if(shiftJisAliases)throw new InvalidDataException("Native Shift-JIS path table did not parse");return null;}
        var tableSectors = new HashSet<long>(); var copies = new List<(uint Lba, bool Big, byte[] Bytes)>(); List<Node>? nodes = null;
        foreach ((int field, bool big) in new[] { (140, false), (144, false), (148, true), (152, true) })
        {
            uint lba = big ? BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(field)) : Le(svd, field); if (lba == 0) continue;
            var bytes = Table(lba, length); if (bytes is null) return null;
            var copy = Parse(bytes, big, true, shiftJisAliases); if (copy is null || nodes is not null && !nodes.SequenceEqual(copy)) return null;
            nodes ??= copy;
            copies.Add((lba, big, bytes));
            for (long n = 0; n < (length + 2047L) / 2048; n++) tableSectors.Add(lba + n);
        }
        if (nodes is null || nodes.Count != original.Count || nodes.Count is < 3 or > 4096) return null;
        var byPath = nodes.ToDictionary(n => n.Path, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? paired = null;
        if (original.Any(n => !byPath.ContainsKey(n.Path)))
        {
            paired = MapPairedSourceAncestry(inspection, original, nodes, matches, Read, token);
            if (paired is null) return null;
        }
        // Every current alias must be unchanged modulo ASCII case and backed by an ordinary retained folder.
        foreach (var node in nodes.Skip(1))
            if (!Directory.Exists(Path.Combine(sources, node.Path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)))) return null;
        bool inversion = false;
        foreach (var siblings in nodes.Skip(1).GroupBy(n => n.Parent))
        {
            var names = siblings.Select(n => n.Name).ToArray();
            if (!names.SequenceEqual(names.OrderBy(n => n, shiftJisTable ? JolietNameComparers.ShiftJisByteOrder : StringComparer.Ordinal))) return null;
            inversion |= !names.SequenceEqual(names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        }
        if (!inversion) return null;
        var folded = new List<Node> { nodes[0] };
        for (int index = 0; index < folded.Count; index++)
        {
            int old = nodes.IndexOf(folded[index]) + 1;
            folded.AddRange(nodes.Skip(1).Where(n => n.Parent == old).OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase));
        }
        if (folded.Count != original.Count || !folded.Select(n => n.Path).SequenceEqual(
                original.Select(n => paired is null ? n.Path : paired[n.Path]), StringComparer.OrdinalIgnoreCase))
        {if(shiftJisAliases)throw new InvalidDataException("Casefolded supplementary order does not agree with complete native path numbering");return null;}
        // Public synthesis must produce exactly this baseline-derived permutation,
        // including unchanged extents, root entry and bytes outside the used table.
        var numbering = folded.Select((n, index) => (n.Path, Number: checked((ushort)(index + 1))))
            .ToDictionary(n => n.Path, n => n.Number, StringComparer.Ordinal);
        var expectedPayloads = new Dictionary<long, byte[]>();
        foreach (var copy in copies)
        {
            var reordered = new byte[copy.Bytes.Length]; copy.Bytes.AsSpan(0, 10).CopyTo(reordered); int p = 10;
            foreach (var node in folded.Skip(1))
            {
                byte[] name = Encoding.BigEndianUnicode.GetBytes(node.Name); int count = 8 + name.Length;
                if (p + count > reordered.Length) return null;
                reordered[p] = checked((byte)name.Length);
                ushort parent = numbering[nodes[node.Parent - 1].Path];
                if (copy.Big)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(reordered.AsSpan(p + 2), node.Extent);
                    BinaryPrimitives.WriteUInt16BigEndian(reordered.AsSpan(p + 6), parent);
                }
                else
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(reordered.AsSpan(p + 2), node.Extent);
                    BinaryPrimitives.WriteUInt16LittleEndian(reordered.AsSpan(p + 6), parent);
                }
                name.CopyTo(reordered, p + 8); p += count;
            }
            if (p != reordered.Length) return null;
            for (int offset = 0; offset < reordered.Length; offset += 2048)
            {
                long lba = copy.Lba + offset / 2048; var payload = Read(lba); if (payload is null) return null;
                reordered.AsSpan(offset, Math.Min(2048, reordered.Length - offset)).CopyTo(payload);
                if (expectedPayloads.TryGetValue(lba, out var existing) && !payload.AsSpan().SequenceEqual(existing)) return null;
                expectedPayloads[lba] = payload;
            }
        }
        var policies = new HashSet<bool>(); int sectorBudget = 0;
        foreach (var node in nodes)
        {
            var first = Read(node.Extent);
            if (first is null || first[0] < 34 || !Both(first, 2) || !Both(first, 10) || Le(first, 2) != node.Extent) return null;
            uint size = Le(first, 10); if (size is 0 or > 8388608) return null;
            for (long n = 0; n < (size + 2047L) / 2048; n++)
            {
                if (++sectorBudget > 16384) return null;
                var data = Read(node.Extent + n); if (data is null) return null;
                for (int p = 0; p < 2048 && data[p] != 0;)
                {
                    int count = data[p]; if (count < 34 || p + count > 2048) return null;
                    int id = data[p + 32]; if (id == 0 || 33 + id > count) return null;
                    if (!(id == 1 && data[p + 33] <= 1) && (data[p + 25] & 2) == 0)
                    {
                        if ((id & 1) != 0) return null;
                        string name = Encoding.BigEndianUnicode.GetString(data, p + 33, id);
                        int suffix = name.LastIndexOf(';'); if (suffix >= 0 && !name.EndsWith(";1", StringComparison.Ordinal)) return null;
                        policies.Add(suffix >= 0);
                    }
                    p += count;
                }
            }
        }
        var primarySectors = DicLogImportService.ReadPrimaryFilesystemProtection(inspection with { SkeletonPath = path }, token);
        if (policies.Count != 1 || tableSectors.Overlaps(primarySectors)) return null;
        return new(policies.Single(), tableSectors, primarySectors, expectedPayloads, paired is not null);
    }

    private static List<Node>? Parse(byte[] data, bool big, bool unicode, bool shiftJisAliases)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sjis = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        var nodes = new List<Node>(); var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int p = 0; p < data.Length;)
        {
            if (p + 8 > data.Length) return null; int n = data[p], count = 8 + n + (n & 1);
            if (n == 0 || p + count > data.Length || data[p + 1] != 0) return null;
            ushort parent = big ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p + 6)) : BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p + 6));
            uint extent = big ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p + 2)) : Le(data, p + 2);
            string name, path;
            if (nodes.Count == 0) { if (n != 1 || data[p + 8] != 0 || parent != 1) return null; name = ""; path = "/"; }
            else
            {
                if (parent == 0 || parent > nodes.Count || unicode && (n & 1) != 0) return null;
                if (!unicode && !shiftJisAliases && data.Skip(p + 8).Take(n).Any(b => b > 127)) return null;
                name = (unicode ? Encoding.BigEndianUnicode : shiftJisAliases ? sjis : Encoding.ASCII).GetString(data, p + 8, n);
                if (name.Length == 0 || name is "." or ".." || name.Any(c => !shiftJisAliases && c > 127 || c is '/' or '\\' or '\0' or ':')) return null;
                if (shiftJisAliases && (sjis.GetString(sjis.GetBytes(name)) != name ||
                    !unicode && !sjis.GetBytes(name).AsSpan().SequenceEqual(data.AsSpan(p + 8, n)))) return null;
                path = nodes[parent - 1].Path.TrimEnd('/') + "/" + name;
            }
            if (!paths.Add(path)) return null;
            nodes.Add(new(parent, extent, name, path)); if (nodes.Count > 4096) return null; p += count;
        }
        return nodes;
    }

    internal static bool IsSafeTablePatch(SkeletonInspectionResult inspection, ImageBytePatch patch, IReadOnlySet<long> tables,
        IReadOnlySet<long> primary, IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> known)
    {
        if (patch.Offset < 0 || patch.Offset % 2352 != 0 || patch.Original.Length != 2352 || patch.Replacement.Length != 2352) return false;
        long lba = patch.Offset / 2352;
        int user = PayloadOffset(patch.Original);
        if (!tables.Contains(lba) || primary.Contains(lba) || user < 0 || PayloadOffset(patch.Replacement) != user ||
            !patch.Original.AsSpan(0, user).SequenceEqual(patch.Replacement.AsSpan(0, user)) ||
            inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true || inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
            inspection.DicExactZeroSectorLbas?.Contains(lba) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true) return false;
        if (known.TryGetValue(lba, out var evidence))
            for (int n = 0; n < 2048; n++) if (evidence.Known[n] && patch.Replacement[user + n] != evidence.Data[n]) return false;
        return !inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 &&
            (e.Extents is { Count: > 0 } ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048) :
                lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048));
    }
}
