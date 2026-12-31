using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>A bounded, optional PPS read-history and unused-prefix recovery. Every target hash is required.</summary>
public sealed class DicPpsReadHistoryRecoveryService
{
    private const int BufferBytes = 60 * 1024;

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string imagePath,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.ImageKind != SkeletonImageKind.Raw2352 ||
            inspection.BaseLba != 0 || inspection.SectorSize != 2352 || inspection.SectorCount is <= 16 or > 450_000 ||
            inspection.DicHfsPartitions is { Count: > 0 } || baseline.FileLength != inspection.SectorCount * 2352 ||
            !File.Exists(imagePath) || new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !baseline.Hashes.TryGetValue("CRC32", out var crc) ||
            !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            !SkeletonResurrectionService.TryReadPrimaryVolumeDescriptorIdentity(inspection, imagePath,
                out _, out _, out var preparer, cancellationToken) ||
            !preparer.Contains("P(ERSONAL) P(REMASTERING) S(YSTEM)", StringComparison.OrdinalIgnoreCase) ||
            !preparer.Contains("ALEA SISTEMI", StringComparison.OrdinalIgnoreCase)) return null;

        var history = PreviewHistory(inspection, matches, imagePath, cancellationToken);
        if (history is null || history.Count == 0) return null;
        var screen = new ImageCrc32Patches(baseline.FileLength, initial);
        if (screen.Calculate(history) == wanted)
        {
            var result = await Verify(history);
            if (result is not null) return result;
        }

        var cells = ReadPrefixCells(inspection, imagePath, cancellationToken);
        if (cells.Count == 0) return null;
        uint historyCrc = screen.Calculate(history);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Only a suffix of the 16-sector system area and unused pre-file gaps.
        // Captured bytes, descriptors, tables and file allocations are excluded.
        for (int start = 0; start <= 16; start++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selected = cells.Where(c => c.Lba >= 16 || c.Lba >= start).ToArray();
            if (selected.Length == 0 || !seen.Add(string.Join(',', selected.Select(c => c.Lba)))) continue;
            var effects = new uint[16];
            for (int bit = 0; bit < effects.Length; bit++)
                effects[bit] = screen.Calculate(Fill(selected, (ushort)(1 << bit))) ^ initial;
            // CRC32 selects a repeated 16-bit word; it never authorizes acceptance.
            // The shared solver declines more than four free bits (16 survivors).
            foreach (uint value in Crc32PatchSolver.Solve(effects, wanted ^ historyCrc))
            {
                if (value == 0) continue;
                var patches = history.Concat(Fill(selected, (ushort)value)).OrderBy(p => p.Offset).ToArray();
                if (screen.Calculate(patches) != wanted) continue;
                var result = await Verify(patches);
                if (result is not null) return result;
            }
        }
        return null;

        async Task<HashCalculationResult?> Verify(IReadOnlyList<ImageBytePatch> patches)
        {
            var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(inspection, imagePath, baseline,
                new(true, 0, 0, 0, "PPS 60 KiB file-read history and bounded unused-prefix word fill", []), patches, cancellationToken);
            if (result is not null)
                progress?.Report("PPS RECOVERY: 60 KiB ordinary-file read history and any required unused-prefix word fill match the size and every supplied target hash.");
            return result;
        }
    }

    private static bool HasNativeRecipe(SkeletonInspectionResult i, long lba)
        => i.DicExactMainInfoLbas?.Contains(lba) == true || i.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
            i.DicExactZeroSectorLbas?.Contains(lba) == true || i.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
            i.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true;

    private static IReadOnlyList<ImageBytePatch>? PreviewHistory(SkeletonInspectionResult i,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string imagePath, CancellationToken token)
    {
        var files = i.Entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 2) == 0 && e.DataLength > 0)
            .OrderBy(e => e.ExtentLba).ToArray();
        if (files.Length == 0) return null;
        long previousEnd = i.BaseLba;
        foreach (var e in files)
        {
            token.ThrowIfCancellationRequested();
            long count = (e.DataLength + 2047) / 2048;
            if (!matches.TryGetValue(e.Path, out var m) || m.IsXa || m.SourceImageLba is not null ||
                m.SourceImageExtents is { Count: > 0 } || m.GeneratedPayload is not null || m.CatalogueSource is not null ||
                m.SourceZeroPaddingBytes != 0 || m.Entry.ExtentLba != e.ExtentLba || m.Entry.DataLength != e.DataLength ||
                e.ContainsMode2Form2 || e.Extents is { Count: > 1 } ||
                e.PhysicalSectorCount > 0 && e.PhysicalSectorCount != count ||
                e.Extents is { Count: 1 } && (e.Extents[0].ExtentLba != e.ExtentLba || e.Extents[0].DataLength != e.DataLength ||
                    e.Extents[0].ContainsMode2Form2 || e.Extents[0].PhysicalSectorCount > 0 && e.Extents[0].PhysicalSectorCount != count) ||
                e.ExtentLba < previousEnd || e.ExtentLba + count > i.SectorCount ||
                !File.Exists(m.SourcePath) || new FileInfo(m.SourcePath).Length != e.DataLength) return null;
            previousEnd = e.ExtentLba + count;
        }

        var known = DicLogImportService.ReadFillEvidence(i, token);
        var buffer = new byte[BufferBytes];
        var patches = new List<ImageBytePatch>();
        using var image = File.OpenRead(imagePath);
        foreach (var e in files)
        {
            token.ThrowIfCancellationRequested();
            using (var file = File.OpenRead(matches[e.Path].SourcePath))
            {
                if (file.Length != e.DataLength) return null;
                long full = file.Length / BufferBytes;
                int remainder = (int)(file.Length % BufferBytes);
                if (full > 0) { file.Position = (full - 1) * BufferBytes; file.ReadExactly(buffer); }
                if (remainder > 0) { file.Position = full * BufferBytes; file.ReadExactly(buffer, 0, remainder); }
            }
            int eof = (int)(e.DataLength % 2048);
            if (eof == 0) continue;
            long lba = e.ExtentLba + e.DataLength / 2048;
            if (HasNativeRecipe(i, lba)) continue;
            if (DicRebuildDifferenceAssessment.GetFileEndSlackOffset(i, lba) != eof) return null;
            var original = new byte[2352]; image.Position = lba * 2352; image.ReadExactly(original);
            if (original[15] != 1) return null; // No inferred XA state or Mode 2 expansion.
            var next = original.ToArray();
            buffer.AsSpan((int)(e.DataLength % BufferBytes), 2048 - eof).CopyTo(next.AsSpan(16 + eof));
            if (known.TryGetValue(lba, out var capture))
                for (int n = eof; n < 2048; n++)
                    if (capture.Known[n] && capture.Data[n] != next[16 + n]) return null;
            SkeletonResurrectionService.RebuildForm1ProtectionFields(next);
            SkeletonResurrectionService.ApplyDicFinalSectorRecipes(i, lba, next);
            if (!original.AsSpan(0, 16 + eof).SequenceEqual(next.AsSpan(0, 16 + eof)) ||
                !original.AsSpan(2068, 8).SequenceEqual(next.AsSpan(2068, 8))) return null;
            if (!original.AsSpan().SequenceEqual(next)) patches.Add(new(lba * 2352, original, next));
        }
        return patches;
    }

    private sealed record Cell(long Lba, byte[] Frame);

    private static IReadOnlyList<Cell> ReadPrefixCells(SkeletonInspectionResult i, string imagePath, CancellationToken token)
    {
        long firstFile = i.Entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 2) == 0 && e.DataLength > 0)
            .Min(e => (long)e.ExtentLba);
        if (firstFile is <= 16 or > 128) return [];
        var known = DicLogImportService.ReadFillEvidence(i, token);
        var protectedLbas = DicLogImportService.ReadFilesystemProtection(i, token);
        var cells = new List<Cell>();
        using var input = File.OpenRead(imagePath);
        for (long lba = 0; lba < firstFile; lba++)
        {
            token.ThrowIfCancellationRequested();
            if (protectedLbas.Contains(lba) || HasNativeRecipe(i, lba) ||
                known.TryGetValue(lba, out var capture) && capture.Known.Any(v => v) ||
                i.Entries.Any(e => e.DataLength > 0 && lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048)) continue;
            var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame);
            if (frame[15] != 1 || frame.AsSpan(16, 2048).ContainsAnyExcept((byte)0)) continue;
            var canonical = frame.ToArray(); SkeletonResurrectionService.RebuildForm1ProtectionFields(canonical);
            if (canonical.AsSpan().SequenceEqual(frame)) cells.Add(new(lba, frame));
        }
        return cells;
    }

    private static ImageBytePatch[] Fill(IEnumerable<Cell> cells, ushort value)
        => cells.Select(cell =>
        {
            var next = cell.Frame.ToArray();
            for (int n = 0; n < 2048; n += 2) { next[16 + n] = (byte)(value >> 8); next[17 + n] = (byte)value; }
            SkeletonResurrectionService.RebuildForm1ProtectionFields(next);
            return new ImageBytePatch(cell.Lba * 2352, cell.Frame, next);
        }).ToArray();
}
