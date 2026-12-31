using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One closed CP932 source/native namespace with CP932 ordering and depth-first allocation.</summary>
public sealed class DicJolietCp932AliasRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TryCp932AliasesAsync(inspection, imagePath, matches, sourceDirectory,
            current, baseline, progress, cancellationToken);
}

internal sealed partial class DicJolietNativeNamespace
{
    private static Encoding StrictCp932()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    internal static bool Cp932AliasPathCloses(string source, string native, out bool byteWitness)
    {
        byteWitness = false;
        string[] a = Normalize(source).Split('/'), b = Normalize(native).Split('/');
        if (a.Length != b.Length || a.Any(p => !SafeComponent(p, true)) || b.Any(p => !SafePrimaryBytes(p))) return false;
        var cp = StrictCp932();
        try
        {
            for (int part = 0; part < a.Length; part++)
            {
                byte[] s = cp.GetBytes(a[part]);
                if (cp.GetString(s) != a[part]) return false;
                // Text folding is not evidence for native multibyte identifiers:
                // unrelated CP932 spellings can both fold to the same ASCII alias.
                if (b[part].All(c => c <= 127) &&
                    DicLogImportService.SourceJolietPathMatchesPrimaryEntry(a[part], b[part], part == a.Length - 1)) continue;
                byte[] n = Encoding.Latin1.GetBytes(b[part]); s = FoldCp932(s); n = FoldCp932(n);
                int sd = Array.LastIndexOf(s, (byte)'.'), nd = Array.LastIndexOf(n, (byte)'.');
                byte[] ss = sd >= 0 ? s[..sd] : s, ns = nd >= 0 ? n[..nd] : n;
                byte[] se = sd >= 0 ? s[(sd + 1)..] : [], ne = nd >= 0 ? n[(nd + 1)..] : [];
                if (ne.Length > 3 || !se.AsSpan().StartsWith(ne) || ne.Length < 3 && ne.Length != se.Length) return false;
                int tilde = -1;
                for (int at = 0; at < ns.Length; at++)
                {
                    // A CP932 trail byte can itself be 0x7e. It is part of a
                    // character, not the DOS collision-counter delimiter.
                    if (ns[at] is >= 0x81 and <= 0x9f or >= 0xe0 and <= 0xfc) { at++; continue; }
                    if (ns[at] == (byte)'~') tilde = at;
                }
                bool collision = tilde > 0 && tilde < ns.Length - 1 && ns[(tilde + 1)..].All(v => v is >= (byte)'0' and <= (byte)'9');
                if (collision ? ns.Length != 8 || !ss.AsSpan().StartsWith(ns.AsSpan(0, tilde)) :
                    !ns.AsSpan().SequenceEqual(ss) && !(ns.Length == 8 && ss.Length > 8 && ss.AsSpan().StartsWith(ns))) return false;
                byteWitness |= n.Any(v => v >= 128);
            }
        }
        catch (ArgumentException) { return false; }
        return true;
    }

    private static byte[] FoldCp932(byte[] value)
    {
        var copy = value.ToArray();
        for (int n = 0; n < copy.Length; n++)
        {
            if (copy[n] is >= 0x81 and <= 0x9f or >= 0xe0 and <= 0xfc) { n++; continue; }
            if (copy[n] is >= (byte)'a' and <= (byte)'z') copy[n] -= 32;
        }
        return copy;
    }

    private static bool JapanesePadus(byte[] pvd)
    {
        try
        {
            string app = StrictCp932().GetString(pvd, 574, 128).TrimEnd(' ', '\0');
            return app.Any(c => c > 127) && Regex.IsMatch(app, @"^Padus PFC[^\r\n]*\b\d+\.\d+\.\d+\.\d+$", RegexOptions.CultureInvariant);
        }
        catch (ArgumentException) { return false; }
    }

    internal async Task<HashCalculationResult?> TryCp932AliasesAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool Valid(string? s, int n) => string.IsNullOrWhiteSpace(s) || Regex.IsMatch(s, "^[0-9A-Fa-f]{" + n + "}$");
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || !Directory.Exists(sources) || !File.Exists(imagePath) ||
            baseline.FileLength != inspection.SectorCount * 2352 || new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !Valid(inspection.ExpectedImageMd5, 32) || !Valid(inspection.ExpectedImageSha1, 40) ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true) return null;
        try
        {
            // Most images decline after one descriptor read, before source enumeration.
            using (var input = File.OpenRead(imagePath))
            { var pvd = Payload(input, inspection.SectorCount, 16, token); if (pvd is null || pvd[0] != 1 || !JapanesePadus(pvd)) return null; }
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var native = ReadNative(active, token, message => progress?.Report(message), extended: true);
            if (native is null || !JapanesePadus(native.Pvd)) return null;
            string root = Path.GetFullPath(sources).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var plan = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
            bool witness = false;
            foreach (var file in native.Files)
            {
                if (!matches.TryGetValue(file.Entry.Path, out var m) || m.IsXa || m.SourceImageLba is not null ||
                    m.SourceImageExtents is { Count: > 0 } || m.GeneratedPayload is not null || m.CatalogueSource is not null ||
                    m.SourceZeroPaddingBytes != 0 || !File.Exists(m.SourcePath) || !Path.GetFullPath(m.SourcePath).StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
                string relative = DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sources, m.SourcePath)).Replace('\\', '/');
                if (!Cp932AliasPathCloses(relative, file.Path, out bool provesBytes)) return null;
                witness |= provesBytes;
                plan[file.Entry.Path] = m with { SourceRelativePath = relative };
            }
            if (!witness) return null;
            var observed = await ObserveSources(active, native, plan, sources, token, extended: true, nativeCp932Aliases: true);
            if (observed is null || !observed.Directories.Concat(observed.Files.Keys).GroupBy(Parent, StringComparer.Ordinal).Any(g =>
                !g.Select(Leaf).Order(StringComparer.Ordinal).SequenceEqual(g.Select(Leaf).Order(JolietNameComparers.ShiftJisByteOrder), StringComparer.Ordinal))) return null;
            var before = ReadNamespace(active, native, observed, [], token, extended: true);
            var allowed = before is null ? null : AllowedCells(active, native, before);
            if (before is null || allowed is null) return null;
            var variation = new JolietNamingVariation(JolietRecordOrdering.ShiftJisByteOrder, JolietPathTableOrdering.ShiftJisByteOrder,
                before.Versions, JolietNameShortening.Preserve, false, DirectoryAllocation: JolietDirectoryAllocation.ContiguousDepthFirst);
            var preview = await new DicLogImportService().PreviewMatchedJolietVariationAsync(active, plan, sources, true, variation, token);
            if (!preview.Update.Updated || preview.Patches.Count is 0 or > SectorBudget || preview.Patches.Any(p =>
                UnsupportedRawRecipes(active).Contains(p.Offset / 2352) ||
                !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, allowed, native.Primary, native.Known))) return null;
            var after = ReadNamespace(active, native, observed, preview.Patches, token, extended: true);
            if (after is null || before.Versions != after.Versions || !SameCp932LogicalRecords(before, after) || !Cp932DepthFirst(after)) return null;
            var fresh = ReadNative(active, token, extended: true);
            var freshSources = fresh is null ? null : await ObserveSources(active, fresh, plan, sources, token, extended: true, nativeCp932Aliases: true);
            if (fresh is null || freshSources is null || NativeStamp(native) != NativeStamp(fresh) || observed.Stamp != freshSources.Stamp) return null;
            var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline, preview.Update, preview.Patches, token);
            if (result is not null) progress?.Report("JOLIET CP932 ALIASES: Closed native byte aliases and unchanged ordinary payloads select CP932 record/path-table ordering with depth-first directories; size and every supplied target hash match.");
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("JOLIET CP932 ALIASES: Candidate declined: " + error.Message); return null; }
    }

    private static bool SameCp932LogicalRecords(NamespaceView before, NamespaceView after)
    {
        if (!before.Cells.SetEquals(after.Cells) || !before.TableCells.SetEquals(after.TableCells) || before.Records.Count != after.Records.Count) return false;
        foreach (var pair in before.Records)
        {
            if (!after.Records.TryGetValue(pair.Key, out var rows)) return false;
            string[] NormalizeRows(List<byte[]> records) => records.Select(r => DicJolietPadusOrderingRecoveryService.NormalizeRecord(r))
                .Select(r => r is null ? "INVALID" : Convert.ToHexString(r)).Order(StringComparer.Ordinal).ToArray();
            if (!NormalizeRows(pair.Value).SequenceEqual(NormalizeRows(rows), StringComparer.Ordinal)) return false;
        }
        return true;
    }

    private static bool Cp932DepthFirst(NamespaceView view)
    {
        foreach (var rows in view.Records.Values)
        {
            var names = rows.Skip(2).Select(r => { string name = Encoding.BigEndianUnicode.GetString(r, 33, r[32]); return view.Versions && (r[25] & 2) == 0 ? name[..^2] : name; }).ToArray();
            if (!names.SequenceEqual(names.Order(JolietNameComparers.ShiftJisByteOrder), StringComparer.Ordinal)) return false;
        }
        long cursor = view.Nodes[0].Extent; bool okay = true;
        var byPath = view.Nodes.ToDictionary(n => n.Path, StringComparer.Ordinal);
        void Visit(string path)
        {
            if (byPath[path].Extent != cursor) { okay = false; return; }
            cursor += view.Bodies[path].Length / 2048;
            foreach (var row in view.Records[path].Skip(2).Where(r => (r[25] & 2) != 0))
            { string name = Encoding.BigEndianUnicode.GetString(row, 33, row[32]); Visit(path.Length == 0 ? name : path + "/" + name); }
        }
        Visit(""); return okay && cursor == view.Cells.Max() + 1;
    }
}
