using System.Globalization;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One joint case-folded record/table candidate for an unprofiled namespace.</summary>
public sealed class DicJolietCaseFoldRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => new DicJolietNativeNamespace().TryCaseFoldAsync(inspection, imagePath, matches, sourceDirectory, current, baseline, progress, cancellationToken);
}

internal sealed partial class DicJolietNativeNamespace
{
    private sealed record FoldView(HashSet<long> Cells, Dictionary<string, byte[]> Files, HashSet<string> Directories, bool Versions, bool Inversion, string BodyStamp);

    internal async Task<HashCalculationResult?> TryCaseFoldAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress, CancellationToken token, bool loggedParentCaseSensitive = false)
    {
        token.ThrowIfCancellationRequested(); string? candidate = null;
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || current.RecordOrdering != (loggedParentCaseSensitive ? JolietRecordOrdering.CaseInsensitiveUcs2Identifier : JolietRecordOrdering.CaseSensitiveUcs2Identifier) ||
            current.PathTableOrdering != (loggedParentCaseSensitive ? JolietPathTableOrdering.CaseInsensitiveUcs2Identifier : JolietPathTableOrdering.CaseSensitiveUcs2Identifier) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            baseline.FileLength != inspection.SectorCount * 2352 || !File.Exists(imagePath) || new FileInfo(imagePath).Length != baseline.FileLength ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            JolietNamingRuleService.ResolveForInspection(inspection, out _, out _) is { } profile &&
                (profile.RecordOrdering is not null || profile.PathTableOrdering is not null)) return null;
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var before = ReadFoldView(active, [], token, loggedParentCaseSensitive); if (before is null || !before.Inversion) { progress?.Report("JOLIET CASE FOLD declined: no complete namespace with a case-order inversion."); return null; }
            var sourceStamp = FoldSourceStamp(active, matches, sources, before, token); if (sourceStamp is null) { progress?.Report("JOLIET CASE FOLD declined: ordinary-source namespace does not close."); return null; }
            var preview = await new DicLogImportService().PreviewMatchedJolietVariationAsync(active, matches, sources, false,
                new(loggedParentCaseSensitive ? JolietRecordOrdering.CaseSensitiveUcs2Identifier : JolietRecordOrdering.CaseInsensitiveUcs2Identifier,
                    loggedParentCaseSensitive ? JolietPathTableOrdering.CaseSensitiveUcs2Identifier : JolietPathTableOrdering.CaseInsensitiveUcs2Identifier,
                    before.Versions, JolietNameShortening.Preserve, false, UseLoggedRootParentLength: loggedParentCaseSensitive), token);
            if (!preview.Update.Updated || preview.Patches.Count is 0 or > SectorBudget) { progress?.Report("JOLIET CASE FOLD declined: no bounded metadata preview."); return null; }
            uint screened = new ImageCrc32Patches(baseline.FileLength, initial).Calculate(preview.Patches);
            if (screened != wanted) { progress?.Report($"JOLIET CASE FOLD: Single-policy CRC32 {screened:x8} differs from target."); return null; }
            var after = ReadFoldView(active, preview.Patches, token, loggedParentCaseSensitive);
            if (after is null || after.Versions != before.Versions || !after.Directories.SetEquals(before.Directories) ||
                after.Files.Count != before.Files.Count || before.Files.Any(p => !after.Files.TryGetValue(p.Key, out var row) || !p.Value.AsSpan().SequenceEqual(row))) { progress?.Report("JOLIET CASE FOLD declined: file records or namespace identities would change."); return null; }
            var allowed = before.Cells.Concat(after.Cells).ToHashSet();
            var primary = DicLogImportService.ReadPrimaryFilesystemProtection(active, token);
            var known = DicLogImportService.ReadFillEvidence(active, token); var faults = UnsupportedRawRecipes(active);
            if (preview.Patches.Any(p => faults.Contains(p.Offset / 2352) ||
                !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, p, allowed, primary, known))) { progress?.Report("JOLIET CASE FOLD declined: protected metadata or raw framing would change."); return null; }
            var contents = FoldSourceContents(active, matches, token); if (contents is null) { progress?.Report("JOLIET CASE FOLD declined: ordinary payload bytes disagree with the rebuilt baseline."); return null; }
            string policy = loggedParentCaseSensitive ? "case-sensitive records/tables and the logged primary root-parent length" : "case-insensitive records/tables";
            progress?.Report($"JOLIET CASE FOLD: Testing one joint policy: {policy}; complete ordinary-source identities and every file record are retained.");
            candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".case-fold-candidate";
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate, preview, cancellationToken: token);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            bool Match(string key, string? value) => string.IsNullOrWhiteSpace(value) || hashes.Hashes[key].Equals(value, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != baseline.FileLength || !Match("CRC32", active.ExpectedImageCrc32) ||
                !Match("MD5", active.ExpectedImageMd5) || !Match("SHA-1", active.ExpectedImageSha1)) return null;
            var fresh = ReadFoldView(active, [], token, loggedParentCaseSensitive);
            if (fresh is null || FoldViewStamp(before) != FoldViewStamp(fresh) || sourceStamp != FoldSourceStamp(active, matches, sources, fresh, token)) return null;
            if (contents != FoldSourceContents(active, matches, token)) return null;
            // Recheck every patch original immediately before replacing output.
            using (var input = File.OpenRead(imagePath)) foreach (var patch in preview.Patches)
            { var bytes = new byte[2352]; input.Position = patch.Offset; input.ReadExactly(bytes); if (!bytes.AsSpan().SequenceEqual(patch.Original)) return null; }
            token.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report($"JOLIET CASE FOLD MATCHED: {policy} match size and every supplied target hash; file identifiers, payload extents and file-record bytes are unchanged.");
            return hashes with { FilePath = imagePath };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("JOLIET CASE FOLD declined: " + e.Message); return null; }
        finally { if (candidate is not null && File.Exists(candidate)) File.Delete(candidate); }
    }

    private static string FoldViewStamp(FoldView view)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', view.Files.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "\t" + Convert.ToHexString(p.Value))) +
            "\n" + string.Join('\n', view.Directories.Order(StringComparer.Ordinal)) + "\n" + string.Join(',', view.Cells.Order()) + "\n" + view.BodyStamp)));

    private static string? FoldSourceContents(SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches, CancellationToken token)
    {
        using var raw = new FileStream(inspection.EffectiveSkeletonPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024);
        using var digest = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var cooked = new byte[64 * 2048]; var frames = new byte[64 * 2352];
        foreach (var entry in inspection.Entries.Where(e => !e.IsSpecial).OrderBy(e => e.Path, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested(); if (!matches.TryGetValue(entry.Path, out var match)) return null;
            using var file = new FileStream(match.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024);
            if (file.Length != entry.DataLength) return null;
            raw.Position = entry.ExtentLba * 2352L;
            for (long at = 0; at < entry.DataLength;)
            {
                token.ThrowIfCancellationRequested(); int bytes = (int)Math.Min(cooked.Length, entry.DataLength - at), count = (bytes + 2047) / 2048;
                file.ReadExactly(cooked.AsSpan(0, bytes)); raw.ReadExactly(frames.AsSpan(0, count * 2352));
                for (int n = 0; n < count; n++)
                {
                    int start = n * 2352, user = frames[start + 15] == 1 ? 16 : frames[start + 15] == 2 && (frames[start + 18] & 32) == 0 ? 24 : -1;
                    if (user < 0 || !cooked.AsSpan(n * 2048, Math.Min(2048, bytes - n * 2048)).SequenceEqual(frames.AsSpan(start + user, Math.Min(2048, bytes - n * 2048)))) return null;
                }
                digest.AppendData(cooked, 0, bytes); at += bytes;
            }
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }

    private static string? FoldSourceStamp(SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sources, FoldView view, CancellationToken token)
    {
        string root = Path.GetFullPath(sources); if (!NoLinks(root)) return null;
        var files = new Dictionary<string, FileInfo>(StringComparer.Ordinal); var dirs = new HashSet<string>(StringComparer.Ordinal) { "" };
        var pending = new Stack<string>(); pending.Push(root); int count = 0;
        while (pending.TryPop(out var parent)) foreach (var info in new DirectoryInfo(parent).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested(); string path = info.FullName;
            string relative = DiscExtractionHostNames.DecodePath(Path.GetRelativePath(root, path)).Replace('\\', '/');
            var attrs = info.Attributes;
            if (++count > 100000 || relative.Split('/').Length > 64 || !relative.Split('/').All(p => SafeComponent(p, true) && !p.Contains(';')) ||
                (attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return null;
            if ((attrs & FileAttributes.Directory) != 0) { if (!dirs.Add(relative)) return null; pending.Push(path); }
            else if (!files.TryAdd(relative, (FileInfo)info)) return null;
        }
        if (!view.Directories.SetEquals(dirs) || files.Count != view.Files.Count) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal); var stamps = new List<string>();
        foreach (var entry in inspection.Entries.Where(e => !e.IsSpecial))
        {
            token.ThrowIfCancellationRequested();
            if (!matches.TryGetValue(entry.Path, out var match) || match.IsXa || match.GeneratedPayload is not null || match.SourceImageLba is not null ||
                match.SourceImageExtents is { Count: > 0 } || entry.Extents is { Count: > 1 } || string.IsNullOrWhiteSpace(match.SourceRelativePath) ||
                !DicLogImportService.MatchedJolietPathCanBeUsed(match.SourceRelativePath, entry.IsoOriginalPath ?? entry.Path, match.MatchMethod, false)) return null;
            string relative = match.SourceRelativePath.Replace('\\', '/').TrimStart('/');
            if (!seen.Add(relative) || !files.TryGetValue(relative, out var file) || file.Length != entry.DataLength ||
                !file.FullName.Equals(Path.GetFullPath(match.SourcePath), StringComparison.OrdinalIgnoreCase) || !view.Files.TryGetValue(relative, out var record) ||
                Le(record, 2) != (entry.IsoRecordExtentLba ?? entry.ExtentLba) || Le(record, 10) != entry.DataLength) return null;
            stamps.Add(relative + "\t" + file.Length + "\t" + file.LastWriteTimeUtc.Ticks);
        }
        if (seen.Count != files.Count) return null;
        return string.Join('\n', stamps.Order(StringComparer.Ordinal));
    }

    private static FoldView? ReadFoldView(SkeletonInspectionResult inspection, IReadOnlyList<ImageBytePatch> patches, CancellationToken token, bool caseSensitive = false, bool allowSingleTable = false)
    {
        if (patches.Count > SectorBudget || patches.Any(p => p.Offset < 0 || p.Offset % 2352 != 0) || patches.Select(p => p.Offset).Distinct().Count() != patches.Count) return null;
        using var input = File.OpenRead(inspection.EffectiveSkeletonPath); var overlay = patches.ToDictionary(p => p.Offset);
        byte[]? R(long lba) => Payload(input, inspection.SectorCount, lba, token, overlay);
        byte[]? svd = null;
        for (long lba = 16; lba < Math.Min(80, inspection.SectorCount); lba++)
        { var d = R(lba); if (d is null || !d.AsSpan(1, 5).SequenceEqual("CD001"u8) || d[6] != 1) return null; if (d[0] == 2) { if (svd is not null) return null; svd = d; } if (d[0] == 255) break; }
        if (svd is null || !Both(svd, 158) || !Both(svd, 166) || !Both(svd, 132)) return null;
        var cells = new HashSet<long>(); int tableCopies = 0;
        foreach ((int at, bool big) in new[] { (140, false), (144, false), (148, true), (152, true) })
        {
            uint first = big ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(svd.AsSpan(at)) : Le(svd, at);
            if (first == 0) continue; tableCopies++;
            uint length = Le(svd, 132); if (length is 0 or > 1048576) return null;
            for (long l = first; l < first + (length + 2047L) / 2048; l++) { if (R(l) is null) return null; cells.Add(l); }
        }
        if (tableCopies < (allowSingleTable ? 1 : 2)) return null;
        var todo = new Queue<(string Path, long Extent, uint Length)>(); todo.Enqueue(("", Le(svd, 158), Le(svd, 166)));
        var dirs = new HashSet<string>(StringComparer.Ordinal); var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var versions = new HashSet<bool>(); bool inversion = false;
        while (todo.TryDequeue(out var node))
        {
            if (!dirs.Add(node.Path) || node.Length is 0 or > 8388608 || cells.Count > SectorBudget) return null;
            var names = new List<string>();
            for (long n = 0; n < (node.Length + 2047L) / 2048; n++)
            {
                if (!cells.Add(node.Extent + n) || R(node.Extent + n) is not byte[] page) return null;
                for (int p = 0; p < 2048;)
                {
                    int length = page[p]; if (length == 0) { if (page.AsSpan(p).ContainsAnyExcept((byte)0)) return null; break; }
                    int id = length >= 34 ? page[p + 32] : 0;
                    if (length < 34 || p + length > 2048 || id == 0 || 33 + id > length || !Both(page, p + 2) || !Both(page, p + 10)) return null;
                    var record = page.AsSpan(p, length).ToArray(); bool special = id == 1 && record[33] <= 1;
                    if (n == 0 && p == 0 && (!special || record[33] != 0 || Le(record, 2) != node.Extent || Le(record, 10) != node.Length)) return null;
                    if (!special)
                    {
                        if ((id & 1) != 0 || (record[25] & 0x84) != 0) return null;
                        string name = Encoding.BigEndianUnicode.GetString(record, 33, id); if (!SafeComponent(name, true)) return null; names.Add(name);
                        string path = node.Path == "" ? name : node.Path + "/" + name;
                        if ((record[25] & 2) != 0) todo.Enqueue((path, Le(record, 2), Le(record, 10)));
                        else
                        {
                            bool version = name.EndsWith(";1", StringComparison.Ordinal); if (name.Contains(';') && !version) return null;
                            versions.Add(version); if (version) path = path[..^2]; if (!files.TryAdd(path, record)) return null;
                        }
                    }
                    p += length;
                }
            }
            inversion |= !names.SequenceEqual(names.Order(caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal);
        }
        if (versions.Count != 1 || cells.Count > SectorBudget) return null;
        using var stamp = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (long lba in cells.Order()) { var body = R(lba); if (body is null) return null; stamp.AppendData(body); }
        return new(cells, files, dirs, versions.Single(), inversion, Convert.ToHexString(stamp.GetHashAndReset()));
    }
}
