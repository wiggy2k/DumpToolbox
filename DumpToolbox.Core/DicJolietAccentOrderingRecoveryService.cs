using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One source-supported accent-folded record permutation, never a writer default.</summary>
public sealed class DicJolietAccentOrderingRecoveryService
{
    private const int SectorBudget = 4096;
    private sealed record DirectoryBody(long Lba, uint Length, byte[][] Frames);

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            !current.Updated || current.RecordOrdering != JolietRecordOrdering.CaseSensitiveUcs2Identifier || current.PathTableOrdering is not { } tables ||
            inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path)) ||
            matches.Values.Any(m => !m.Entry.IsSpecial && !m.Entry.IsEmpty &&
                (string.IsNullOrWhiteSpace(m.SourceRelativePath) || !DicLogImportService.MatchedJolietPathCanBeUsed(m.SourceRelativePath,
                    m.Entry.IsoOriginalPath ?? m.Entry.Path, m.MatchMethod, false) ||
                 !OrdinaryPath(sourceDirectory, m) || m.SourceImageLba is not null || m.SourceImageExtents is { Count: > 0 } || m.GeneratedPayload is not null ||
                 !inspection.Entries.Any(e => !e.IsSpecial && e.Path.Equals(m.Entry.Path, StringComparison.OrdinalIgnoreCase) &&
                     e.ExtentLba == m.Entry.ExtentLba && e.DataLength == m.Entry.DataLength))) ||
            JolietNamingRuleService.ResolveForInspection(inspection, out _, out _) is not null ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            baseline.FileLength != inspection.SectorCount * 2352 || new FileInfo(imagePath).Length != baseline.FileLength ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial)) return null;
        List<DirectoryBody>? bodies;
        bool versions;
        try { bodies = Observe(inspection, imagePath, matches, cancellationToken, out versions); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException)
        { progress?.Report("JOLIET ACCENT: Directory evidence declined: " + error.Message); return null; }
        if (bodies is null) return null;
        var importer = new DicLogImportService();
        DicJolietMetadataPreview preview;
        try
        {
            preview = await importer.PreviewMatchedJolietVariationAsync(inspection with { SkeletonPath = imagePath }, matches, sourceDirectory, false,
                new(JolietRecordOrdering.AccentFoldedCaseSensitiveIdentifier, tables, versions, JolietNameShortening.Preserve, false,
                    ReserveDirectorySectorTerminator: false), cancellationToken);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or OverflowException)
        { progress?.Report("JOLIET ACCENT: Source-backed preview declined: " + error.Message); return null; }
        if (!preview.Update.Updated || preview.Patches.Count is 0 or > SectorBudget) return null;
        var directorySectors = bodies.SelectMany(b => Enumerable.Range(0, b.Frames.Length).Select(n => b.Lba + n)).ToHashSet();
        var primary = DicLogImportService.ReadPrimaryFilesystemProtection(inspection with { SkeletonPath = imagePath }, cancellationToken);
        var known = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
        if (preview.Patches.Select(p => p.Offset).Distinct().Count() != preview.Patches.Count || preview.Patches.Any(p =>
                !DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(inspection, p, directorySectors, primary, known))) return null;
        var byOffset = preview.Patches.ToDictionary(p => p.Offset);
        foreach (var body in bodies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var replacement = new byte[body.Frames.Length][];
            for (int n = 0; n < body.Frames.Length; n++)
            {
                var original = body.Frames[n];
                if (byOffset.TryGetValue((body.Lba + n) * 2352, out var patch))
                { if (!patch.Original.AsSpan().SequenceEqual(original)) return null; replacement[n] = patch.Replacement; }
                else replacement[n] = original;
            }
            if (!SameRecords(body.Frames, replacement)) return null;
        }
        if (new ImageCrc32Patches(baseline.FileLength, initial).Calculate(preview.Patches) != expected) return null;
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".accent-order-candidate";
        try
        {
            await importer.MaterializeJolietPreviewAsync(imagePath, candidate, preview, cancellationToken: cancellationToken);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != baseline.FileLength || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            cancellationToken.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET ACCENT: Ordinary Latin-accented source names support one accent-folded ordering candidate; only byte-identical supplementary directory records were permuted and every supplied target hash and size matches.");
            return hashes with { FilePath = imagePath };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    private static List<DirectoryBody>? Observe(SkeletonInspectionResult inspection, string path,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, CancellationToken token, out bool versions)
    {
        versions = false;
        using var stream = File.OpenRead(path);
        byte[]? Read(long lba)
        {
            token.ThrowIfCancellationRequested(); if (lba < 0 || lba >= inspection.SectorCount) return null;
            var frame = new byte[2352]; stream.Position = lba * 2352; stream.ReadExactly(frame);
            return DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame) < 0 ? null : frame;
        }
        byte[]? svd = null;
        for (long lba = 16; lba < Math.Min(64, inspection.SectorCount); lba++)
        {
            var frame = Read(lba); if (frame is null) return null;
            int u = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame);
            if (!frame.AsSpan(u + 1, 5).SequenceEqual("CD001"u8) || frame[u + 6] != 1) continue;
            if (frame[u] == 2 && frame[u + 88] == '%' && frame[u + 89] == '/' && frame[u + 90] is 64 or 67 or 69)
            { if (svd is not null) return null; svd = frame.AsSpan(u, 2048).ToArray(); }
            if (frame[u] == 255) break;
        }
        if (svd is null || !Both(svd, 158) || !Both(svd, 166)) return null;
        var pending = new Queue<(long Lba, uint Length)>(); pending.Enqueue((Le(svd, 158), Le(svd, 166)));
        var result = new List<DirectoryBody>(); var seen = new HashSet<long>(); var policies = new HashSet<bool>();
        var sourceNames = matches.Values.Where(m => !m.Entry.IsSpecial && !m.Entry.IsEmpty).SelectMany(m =>
            m.SourceRelativePath!.Replace('\\', '/').Split('/')).ToHashSet(StringComparer.Ordinal);
        bool inversion = false; int count = 0;
        while (pending.TryDequeue(out var directory))
        {
            if (result.Count >= 4096 || directory.Length is 0 or > 8388608) return null;
            int sectors = checked((int)((directory.Length + 2047L) / 2048));
            if (count + sectors > SectorBudget) return null; count += sectors;
            var frames = new byte[sectors][]; var names = new List<string>();
            for (int n = 0; n < sectors; n++)
            {
                if (!seen.Add(directory.Lba + n)) return null;
                var frame = Read(directory.Lba + n); if (frame is null) return null; frames[n] = frame;
                int u = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame);
                var canonical = frame.ToArray(); SkeletonResurrectionService.RebuildForm1ProtectionFields(canonical);
                if (!canonical.AsSpan().SequenceEqual(frame)) return null;
                int p = 0;
                while (p < 2048 && frame[u + p] != 0)
                {
                    int r = u + p, length = frame[r], id = length >= 34 ? frame[r + 32] : 0;
                    if (length < 34 || p + length > 2048 || id == 0 || 33 + id > length || !Both(frame, r + 2) || !Both(frame, r + 10)) return null;
                    bool special = id == 1 && frame[r + 33] <= 1;
                    if (n == 0 && p == 0 && (!special || frame[r + 33] != 0 || Le(frame, r + 2) != directory.Lba || Le(frame, r + 10) != directory.Length || frame[r + 25] != 2)) return null;
                    if (!special)
                    {
                        if ((id & 1) != 0) return null;
                        string name = Encoding.BigEndianUnicode.GetString(frame, r + 33, id);
                        if (name.Any(c => char.IsControl(c) || c is '/' or '\\')) return null;
                        names.Add(name);
                        if ((frame[r + 25] & 2) != 0) pending.Enqueue((Le(frame, r + 2), Le(frame, r + 10)));
                        else
                        {
                            int suffix = name.LastIndexOf(';'); if (suffix >= 0 && !name.EndsWith(";1", StringComparison.Ordinal)) return null;
                            policies.Add(suffix >= 0);
                        }
                    }
                    p += length;
                }
                if (frame.AsSpan(u + p, 2048 - p).ContainsAnyExcept((byte)0)) return null;
            }
            if (!names.SequenceEqual(names.Order(StringComparer.Ordinal))) return null;
            bool hasAccent = names.Any(name => sourceNames.Contains(name.EndsWith(";1", StringComparison.Ordinal) ? name[..^2] : name) &&
                name.Any(c => c is >= '\u00c0' and <= '\u024f' && c.ToString().Normalize(NormalizationForm.FormD).Any(x => CharUnicodeInfo.GetUnicodeCategory(x) == UnicodeCategory.NonSpacingMark)));
            inversion |= hasAccent && !names.SequenceEqual(names.Order(JolietNameComparers.AccentFoldedCaseSensitive));
            result.Add(new(directory.Lba, directory.Length, frames));
        }
        if (!inversion || policies.Count != 1) return null;
        versions = policies.Single(); return result;
    }

    // Full serialized records (including system-use/XA/padding) must be identical.
    // Sector terminators and dot records retain their exact positions and bytes.
    private static bool SameRecords(byte[][] original, byte[][] replacement)
    {
        var oldRecords = new Dictionary<string, int>(StringComparer.Ordinal);
        var newRecords = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int n = 0; n < original.Length; n++)
        {
            int u = DicJolietPathTableOrderingRecoveryService.PayloadOffset(original[n]);
            if (DicJolietPathTableOrderingRecoveryService.PayloadOffset(replacement[n]) != u) return false;
            int Read(byte[] frame, Dictionary<string, int> records, List<(int Offset, string Bytes)> special)
            {
                int p = 0;
                while (p < 2048 && frame[u + p] != 0)
                {
                    int r = u + p, length = frame[r];
                    if (length < 34 || p + length > 2048 || frame[r + 32] == 0 || 33 + frame[r + 32] > length) return -1;
                    string bytes = Convert.ToHexString(frame.AsSpan(r, length));
                    if (frame[r + 32] == 1 && frame[r + 33] <= 1) special.Add((p, bytes));
                    else records[bytes] = records.GetValueOrDefault(bytes) + 1;
                    p += length;
                }
                return frame.AsSpan(u + p, 2048 - p).ContainsAnyExcept((byte)0) ? -1 : p;
            }
            var a = new List<(int, string)>(); var b = new List<(int, string)>();
            int oldEnd = Read(original[n], oldRecords, a), newEnd = Read(replacement[n], newRecords, b);
            if (oldEnd < 0 || oldEnd != newEnd || !a.SequenceEqual(b)) return false;
        }
        return oldRecords.Count == newRecords.Count && oldRecords.All(p => newRecords.GetValueOrDefault(p.Key) == p.Value);
    }
    private static uint Le(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
    private static bool Both(byte[] bytes, int offset) => Le(bytes, offset) == BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset + 4));
    private static bool OrdinaryPath(string root, SkeletonSourceMatch match)
    {
        string relative = match.SourceRelativePath!.Replace('\\', '/');
        string[] parts = relative.Split('/');
        if (parts.Length is 0 or > 128 || parts.Any(p => p.Length == 0 || p is "." or ".." || p.Any(c => char.IsControl(c) || c is ':' or '*' or '?' or '"' or '<' or '>' or '|'))) return false;
        try { return File.Exists(match.SourcePath) && Path.GetFullPath(match.SourcePath).Equals(Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar))),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}
