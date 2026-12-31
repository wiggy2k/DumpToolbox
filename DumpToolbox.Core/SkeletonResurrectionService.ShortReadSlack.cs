namespace DumpToolbox.Core;

public sealed partial class SkeletonResurrectionService
{
    // One bounded, hash-only model. The writer is not identified by publisher fields.
    // Complete 8 KiB writes bypass the staging buffer. Short initial files clear
    // their sector padding; later short reads retain earlier buffer bytes.
    internal static IReadOnlyList<ImageBytePatch> PreviewShortReadSlack(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string imagePath, CancellationToken token)
    {
        const int bufferSize = 8192;
        var files = GetReadHistoryFiles(inspection, matches, imagePath, token);
        if (files.Length == 0) return [];

        byte[] buffer = new byte[bufferSize];
        var patches = new List<ImageBytePatch>();
        using var image = File.OpenRead(imagePath);
        foreach (var entry in files)
        {
            token.ThrowIfCancellationRequested();
            int read = (int)(entry.DataLength % bufferSize);
            bool bypass = entry.DataLength >= bufferSize && read > bufferSize - 2048;
            if (read > 0 && !bypass)
            {
                using var source = File.OpenRead(matches[entry.Path].SourcePath);
                if (source.Length != entry.DataLength) return [];
                source.Position = entry.DataLength - read;
                source.ReadExactly(buffer, 0, read);
                if (entry.DataLength < bufferSize)
                    buffer.AsSpan(read, (read + 2047) / 2048 * 2048 - read).Clear();
            }
            int eof = (int)(entry.DataLength % 2048);
            if (eof == 0) continue;
            long lba = entry.ExtentLba + entry.DataLength / 2048;
            // Explicit captures and logged errors outrank any buffer inference.
            if (inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
                inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true) continue;
            if (DicRebuildDifferenceAssessment.GetFileEndSlackOffset(inspection, lba) != eof) return [];
            long offset = (lba - inspection.BaseLba) * 2352;
            var original = new byte[2352]; image.Position = offset; image.ReadExactly(original);
            // Only the unshifted Mode 1 layout has complete-disc evidence here.
            if (GetRawPayloadKind(original) != RawSectorPayloadKind.Mode1) return [];
            byte[] replacement = (byte[])original.Clone();
            if (bypass) replacement.AsSpan(16 + eof, 2048 - eof).Clear();
            else buffer.AsSpan(read, 2048 - eof).CopyTo(replacement.AsSpan(16 + eof));
            RebuildForm1ProtectionFields(replacement);
            ApplyDicFinalSectorRecipes(inspection, lba, replacement);
            if (!original.AsSpan(0, 16 + eof).SequenceEqual(replacement.AsSpan(0, 16 + eof)) ||
                !original.AsSpan(2068, 8).SequenceEqual(replacement.AsSpan(2068, 8))) return [];
            if (!original.AsSpan().SequenceEqual(replacement)) patches.Add(new(offset, original, replacement));
        }
        return patches;
    }

    private static SkeletonContentEntry[] GetReadHistoryFiles(SkeletonInspectionResult inspection,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string imagePath, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            inspection.ImageKind != SkeletonImageKind.Raw2352 || inspection.SectorSize != 2352 ||
            inspection.SectorCount is <= 0 or > 450_000 ||
            new FileInfo(imagePath).Length != inspection.SectorCount * 2352) return [];

        var files = inspection.Entries.Where(e => !e.IsSpecial && (e.IsoFileFlags & 2) == 0 && e.DataLength > 0)
            .OrderBy(e => e.ExtentLba).ToArray();
        if (files.Length == 0) return [];
        long previousEnd = inspection.BaseLba;
        foreach (var entry in files)
        {
            token.ThrowIfCancellationRequested();
            long count = (entry.DataLength + 2047) / 2048;
            // Incomplete source history, shared allocations and fragmented/XA
            // layouts do not establish this simple physical read sequence.
            if (!matches.TryGetValue(entry.Path, out var match) || match.IsXa ||
                match.SourceImageLba is not null || match.SourceImageExtents is { Count: > 0 } ||
                match.GeneratedPayload is not null || match.CatalogueSource is not null || match.SourceZeroPaddingBytes != 0 ||
                match.Entry.ExtentLba != entry.ExtentLba || match.Entry.DataLength != entry.DataLength ||
                entry.ContainsMode2Form2 || entry.Extents is { Count: > 1 } ||
                entry.PhysicalSectorCount > 0 && entry.PhysicalSectorCount != count ||
                entry.Extents is { Count: 1 } && (entry.Extents[0].ExtentLba != entry.ExtentLba ||
                    entry.Extents[0].DataLength != entry.DataLength || entry.Extents[0].ContainsMode2Form2 ||
                    entry.Extents[0].PhysicalSectorCount > 0 && entry.Extents[0].PhysicalSectorCount != count) ||
                entry.ExtentLba < previousEnd || entry.ExtentLba + count > inspection.BaseLba + inspection.SectorCount ||
                !File.Exists(match.SourcePath) || new FileInfo(match.SourcePath).Length != entry.DataLength) return [];
            previousEnd = entry.ExtentLba + count;
        }
        return files;
    }
}
