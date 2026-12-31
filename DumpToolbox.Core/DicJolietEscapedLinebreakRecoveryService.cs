using System.Globalization;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>A single source/log-witnessed ordering candidate retaining an escaped terminal CR or LF.</summary>
public sealed class DicJolietEscapedLinebreakRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TryEscapedLinebreakAsync(inspection, imagePath, matches, sourceDirectory,
            current, baseline, progress, cancellationToken);
}

internal sealed partial class DicJolietNativeNamespace
{
    internal static int CompareStemThenIdentifier(string left, string right)
    {
        int stem = JolietNameComparers.CaseSensitiveFilenameStemIdentifier.Compare(left, right);
        return stem != 0 ? stem : StringComparer.Ordinal.Compare(left, right);
    }

    internal sealed record EscapedLinebreakPlan(Dictionary<string, SkeletonSourceMatch> Matches,
        string PhysicalPath, string Relative, string Proxy, string[] Files, string[] Directories);

    internal static EscapedLinebreakPlan? BuildEscapedLinebreakPlan(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || !Directory.Exists(sources) ||
            inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path))) return null;
        string root = Path.GetFullPath(sources).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        bool NoLinks(string path)
        {
            for (FileSystemInfo? node = File.Exists(path) ? new FileInfo(path) : new DirectoryInfo(path);
                 node is not null; node = node is FileInfo f ? f.Directory : ((DirectoryInfo)node).Parent)
                if ((node.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        if (!NoLinks(sources)) return null;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        string[] files = Directory.EnumerateFiles(sources, "*", options).Take(100001).ToArray();
        string[] directories = Directory.EnumerateDirectories(sources, "*", options).Take(4097).ToArray();
        if (files.Length > 100000 || directories.Length > 4096) return null;
        bool Eligible(string path)
        {
            string host = Path.GetFileName(path), name = DiscExtractionHostNames.Decode(host);
            return new FileInfo(path).Length == 0 && name != host && DiscExtractionHostNames.Encode(name) == host &&
                name.Length > 1 && name[^1] is '\r' or '\n' && !name[..^1].Any(char.IsControl);
        }
        var eligible = files.Where(Eligible).ToArray();
        if (eligible.Length != 1) return null;
        string physical = eligible[0], relative = DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sources, physical));
        if (relative[..^1].Any(char.IsControl) || relative.Split('/').Any(p => p.Length == 0 || p is "." or "..")) return null;
        var entries = inspection.Entries.Where(e => !e.IsSpecial && e.DataLength == 0 && (e.IsoFileFlags & 6) == 0 &&
            DicLogImportService.SourceJolietPathMatchesPrimaryEntry(relative[..^1], e.IsoOriginalPath ?? e.Path, true)).ToArray();
        if (entries.Length != 1) return null;
        foreach (var m in matches.Values.Where(m => !m.Entry.IsSpecial))
        {
            token.ThrowIfCancellationRequested();
            if (m.IsXa || m.SourceImageLba is not null || m.SourceImageExtents is { Count: > 0 } || m.GeneratedPayload is not null ||
                m.CatalogueSource is not null || m.SourceZeroPaddingBytes != 0 || m.Entry.Extents is { Count: > 1 } ||
                m.Entry.ContainsMode2Form2 || (m.Entry.IsoFileFlags & 0x86) != 0 || !File.Exists(m.SourcePath) ||
                !Path.GetFullPath(m.SourcePath).StartsWith(root, StringComparison.OrdinalIgnoreCase) || !NoLinks(m.SourcePath) ||
                new FileInfo(m.SourcePath).Length != m.Entry.DataLength) return null;
            string actual = DiscExtractionHostNames.DecodePath(Path.GetRelativePath(sources, m.SourcePath));
            if (actual != relative && actual.Any(char.IsControl)) return null;
            if (m.Entry.DataLength > 0 && (m.SourceRelativePath is null ||
                !m.SourceRelativePath.Replace('\\', '/').Equals(actual, StringComparison.Ordinal))) return null;
        }
        // Positive-file allocation is an independent native witness for this
        // complete comparator, including extension ties. No local permutations.
        bool distinguishes = false;
        foreach (var group in inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0 && (e.IsoFileFlags & 2) == 0)
                     .GroupBy(e => Parent(Normalize(e.IsoOriginalPath ?? e.Path)), StringComparer.Ordinal))
        {
            string? previous = null;
            foreach (var entry in group.OrderBy(e => e.ExtentLba))
            {
                if (!matches.TryGetValue(entry.Path, out var match) || match.SourceRelativePath is not string name) return null;
                name = Leaf(name.Replace('\\', '/'));
                if (previous is not null)
                {
                    if (CompareStemThenIdentifier(previous, name) > 0) return null;
                    distinguishes |= StringComparer.Ordinal.Compare(previous, name) > 0;
                }
                previous = name;
            }
        }
        if (!distinguishes) return null;
        string proxy = relative[..^1] + "\0";
        var plan = new Dictionary<string, SkeletonSourceMatch>(matches, StringComparer.OrdinalIgnoreCase);
        var zero = entries[0];
        if (matches.TryGetValue(zero.Path, out var owner) &&
            !Path.GetFullPath(owner.SourcePath).Equals(Path.GetFullPath(physical), StringComparison.OrdinalIgnoreCase)) return null;
        plan[zero.Path] = new(zero, physical, "", false, "Generic hash-trial naming candidate: escaped terminal line break", proxy);
        return new(plan, physical, relative, proxy, files, directories);
    }

    internal async Task<HashCalculationResult?> TryEscapedLinebreakAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool Valid(string? value, int length) => string.IsNullOrWhiteSpace(value) || value.Length == length && value.All(Uri.IsHexDigit);
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || current.RecordOrdering != JolietRecordOrdering.CaseSensitiveUcs2Identifier || current.PathTableOrdering is null ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !Valid(inspection.ExpectedImageMd5, 32) || !Valid(inspection.ExpectedImageSha1, 40) ||
            baseline.FileLength != inspection.SectorCount * 2352 || !File.Exists(imagePath) || new FileInfo(imagePath).Length != baseline.FileLength ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true) return null;
        var plan = BuildEscapedLinebreakPlan(inspection, matches, sources, token);
        if (plan is null) return null;
        var native = ReadNative(inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null }, token, message => progress?.Report(message), extended: true);
        if (native is null) return null;
        bool? versions = ExistingLinebreakVersionPolicy(inspection, native, imagePath, token);
        if (versions is null) return null;
        string work = imagePath + ".linebreak-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(work);
        try
        {
            string shadow = Path.Combine(work, "files"); Directory.CreateDirectory(shadow);
            foreach (string directory in plan.Directories) Directory.CreateDirectory(Path.Combine(shadow, Path.GetRelativePath(sources, directory)));
            foreach (string file in plan.Files.Where(f => !f.Equals(plan.PhysicalPath, StringComparison.OrdinalIgnoreCase)))
            {
                token.ThrowIfCancellationRequested(); string destination = Path.Combine(shadow, Path.GetRelativePath(sources, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.WriteAllBytes(destination, new FileInfo(file).Length > 0 ? [0] : []);
            }
            string seed = Path.Combine(work, "seed.bin"), candidate = Path.Combine(work, "candidate.bin");
            File.Copy(imagePath, seed); var trial = inspection with { SkeletonPath = seed, MaterializedSkeletonPath = null };
            var variation = new JolietNamingVariation(current.RecordOrdering.Value, current.PathTableOrdering.Value,
                versions.Value, JolietNameShortening.Preserve, false, PreserveSourceNullSuffix: true);
            var update = await new DicLogImportService().ApplyMatchedJolietNamesAsync(trial, plan.Matches, shadow, true, token,
                current.RecordOrdering, current.PathTableOrdering, variation);
            if (!update.Updated) return null;
            await new SkeletonResurrectionService().ResurrectAsync(trial, plan.Matches, candidate, false, cancellationToken: token);
            if (!RewriteEscapedLinebreakCandidate(inspection, native, plan, candidate, token)) return null;
            progress?.Report("JOLIET SOURCE LINE BREAK: Checking one source/log-derived candidate.");
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != baseline.FileLength || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            token.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET SOURCE LINE BREAK: Preserved the escaped source filename and used log-witnessed stem ordering with full-name ties; size and every supplied target hash match.");
            return hashes with { FilePath = imagePath };
        }
        finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
    }

    private static bool? ExistingLinebreakVersionPolicy(SkeletonInspectionResult inspection, NativeEvidence native,
        string imagePath, CancellationToken token)
    {
        using var input = File.OpenRead(imagePath);
        byte[]? R(long lba) => Payload(input, inspection.SectorCount, lba, token);
        var table = ReadTable(Le(native.Svd, 140), Le(native.Svd, 132), R);
        var nodes = table is null ? null : ParseTable(table, false, true, extended: true);
        if (nodes is null) return null;
        bool? result = null; int budget = 0;
        foreach (var node in nodes)
        {
            var body = ReadDirectory(node.Extent, R, ref budget); var rows = body is null ? null : Records(body);
            if (rows is null) return null;
            foreach (var row in rows.Skip(2).Where(r => (r[25] & 2) == 0))
            {
                bool version = Encoding.BigEndianUnicode.GetString(row, 33, row[32]).EndsWith(";1", StringComparison.Ordinal);
                if (result is not null && result != version) return null;
                result = version;
            }
        }
        return result;
    }

    private static bool RewriteEscapedLinebreakCandidate(SkeletonInspectionResult inspection, NativeEvidence native,
        EscapedLinebreakPlan plan, string candidate, CancellationToken token)
    {
        using var input = File.OpenRead(candidate);
        byte[]? R(long lba) => Payload(input, inspection.SectorCount, lba, token);
        var table = ReadTable(Le(native.Svd, 140), Le(native.Svd, 132), R);
        var nodes = table is null ? null : ParseTable(table, false, true, extended: true);
        if (nodes is null) return false;
        int budget = 0, restored = 0; var patches = new Dictionary<long, byte[]>();
        foreach (var node in nodes)
        {
            var body = ReadDirectory(node.Extent, R, ref budget); var rows = body is null ? null : Records(body);
            if (rows is null) return false;
            string Name(byte[] row) => Encoding.BigEndianUnicode.GetString(row, 33, row[32]);
            var sorted = rows.Take(2).Concat(rows.Skip(2).OrderBy(Name, Comparer<string>.Create(CompareStemThenIdentifier))).Select(r => r.ToArray()).ToArray();
            foreach (var row in sorted.Skip(2))
            {
                if ((row[25] & 2) != 0) continue;
                string name = Name(row), path = node.Path.Length == 0 ? name : node.Path + "/" + name;
                if (path != plan.Proxy && path != plan.Proxy + ";1") continue;
                int offset = 33 + (Leaf(plan.Proxy).Length - 1) * 2;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(offset, 2), plan.Relative[^1]); restored++;
            }
            byte[]? selected = null;
            foreach (bool reserve in new[] { false, true })
            {
                var control = PackRecords(rows, body!.Length, reserve);
                if (control is null || !control.AsSpan().SequenceEqual(body)) continue;
                var next = PackRecords(sorted, body.Length, reserve); if (next is null) return false;
                if (selected is not null && !selected.AsSpan().SequenceEqual(next)) return false;
                selected = next;
            }
            if (selected is null) return false;
            for (int at = 0; at < body!.Length; at += 2048)
            {
                if (body.AsSpan(at, 2048).SequenceEqual(selected.AsSpan(at, 2048))) continue;
                long lba = node.Extent + at / 2048;
                if (native.Primary.Contains(lba) || native.Descriptors.Contains(lba) || UnsupportedRawRecipes(inspection).Contains(lba) ||
                    inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                    inspection.Entries.Any(e => e.DataLength > 0 && lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048) ||
                    native.Known.TryGetValue(lba, out var known) && Enumerable.Range(0, 2048).Any(n => known.Known[n] && known.Data[n] != selected[at + n])) return false;
                var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame);
                int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame); if (user < 0) return false;
                selected.AsSpan(at, 2048).CopyTo(frame.AsSpan(user, 2048));
                SkeletonResurrectionService.RebuildForm1ProtectionFields(frame, inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
                if (!patches.TryAdd(lba, frame)) return false;
            }
        }
        if (restored != 1) return false;
        input.Dispose();
        using var output = new FileStream(candidate, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        foreach (var pair in patches) { token.ThrowIfCancellationRequested(); output.Position = pair.Key * 2352; output.Write(pair.Value); }
        return true;
    }
}
