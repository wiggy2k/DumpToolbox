using System.Buffers.Binary;

namespace DumpToolbox.Core;

internal static class DicFillRecovery
{
    internal static async Task<HashCalculationResult?> TryApplyAsync(
        SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> evidence,
        long[] anchors, byte[]? periodicPayload, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        string label = periodicPayload is null ? "NUMBERED FILL" : "PERIODIC FILL";
        var protectedMetadata = DicLogImportService.ReadFilesystemProtection(inspection with { SkeletonPath = imagePath }, cancellationToken);
        long volumeEnd = inspection.BaseLba + inspection.SectorCount;
        using (var stream = File.OpenRead(imagePath))
            for (int index = 16; index < Math.Min(64, inspection.SectorCount); index++)
            {
                stream.Position = (long)index * inspection.SectorSize;
                var frame = new byte[inspection.SectorSize]; stream.ReadExactly(frame);
                int user = frame.Length == 2048 ? 0 : frame[15] == 1 ? 16 : frame[15] == 2 ? 24 : -1;
                if (user < 0 || frame[user] != 1 || !frame.AsSpan(user + 1, 5).SequenceEqual("CD001"u8)) continue;
                uint count = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 80));
                if (count == BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(user + 84))) volumeEnd = Math.Min(volumeEnd, count);
                break;
            }
        var occupied = new Dictionary<long, int>();
        foreach (var entry in inspection.Entries.Where(entry => entry.DataLength > 0))
        {
            var extents = entry.Extents is { Count: > 0 } ? entry.Extents : [new SkeletonExtentSegment(entry.ExtentLba, entry.DataLength, (entry.DataLength + 2047) / 2048, entry.ContainsMode2Form2)];
            foreach (var extent in extents)
                for (long offset = 0; offset < (extent.DataLength + 2047) / 2048; offset++)
                {
                    long lba = extent.ExtentLba + offset;
                    int used = entry.ContainsMode2Form2 ? 2048 : (int)Math.Min(2048, extent.DataLength - offset * 2048);
                    occupied[lba] = Math.Max(occupied.GetValueOrDefault(lba), used);
                }
        }
        var patches = new List<ImageBytePatch>();
        using (var stream = File.OpenRead(imagePath))
        {
            for (long index = 0; index < inspection.SectorCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var frame = new byte[inspection.SectorSize]; stream.ReadExactly(frame); long lba = inspection.BaseLba + index;
                int user = frame.Length == 2048 ? 0 : frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 0x20) == 0 ? 24 : -1;
                int start = occupied.GetValueOrDefault(lba);
                if (user < 0 || lba >= volumeEnd || start >= 2048 || protectedMetadata.Contains(lba) ||
                    inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                    inspection.DicExactZeroSectorLbas?.Contains(lba) == true) continue;
                if (periodicPayload is null)
                {
                    if (frame.AsSpan(user + start, 2048 - start).ContainsAnyExcept((byte)0)) continue;
                }
                else if (inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                    Enumerable.Range(start, 2048 - start).Any(k => frame[user + k] != 0 && frame[user + k] != periodicPayload[k])) continue;
                byte[] payload = periodicPayload ?? DicNumberedFillRecoveryService.Payload(lba);
                if (evidence.TryGetValue(lba, out var known) && Enumerable.Range(start, 2048 - start).Any(k => known.Known[k] && known.Data[k] != payload[k])) continue;
                byte[] replacement = (byte[])frame.Clone(); payload.AsSpan(start).CopyTo(replacement.AsSpan(user + start));
                if (frame.Length == 2352)
                {
                    SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement, inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
                    SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, lba, replacement);
                }
                if (periodicPayload is null || !replacement.AsSpan().SequenceEqual(frame)) patches.Add(new(index * inspection.SectorSize, frame, replacement));
            }
        }
        if (patches.Count == 0) return null;
        if (periodicPayload is not null && anchors.Count(lba => !occupied.ContainsKey(lba) && !protectedMetadata.Contains(lba) && lba < volumeEnd) < 3) return null;
        var hashes = await new HashCalculationService().CalculateAsync(imagePath, new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
        var crc = new ImageCrc32Patches(new FileInfo(imagePath).Length, Convert.ToUInt32(hashes.Hashes["CRC32"], 16));
        uint expectedCrc = Convert.ToUInt32(inspection.ExpectedImageCrc32, 16);
        if (crc.Calculate(patches) != expectedCrc)
        {
            // Some writers stop preformatting at the final partial file block.
            // Test its retained zero tail as a separate hash-verified convention.
            long finalOffset = (volumeEnd - 1 - inspection.BaseLba) * inspection.SectorSize;
            var withoutFinalTail = patches.Where(patch => patch.Offset != finalOffset).ToList();
            if (crc.Calculate(withoutFinalTail) == expectedCrc) patches = withoutFinalTail;
            else
            {
                // File tails can use a different read buffer from the preformatted gaps.
                var gapsOnly = periodicPayload is null ? null : patches.Where(patch => !occupied.ContainsKey(inspection.BaseLba + patch.Offset / inspection.SectorSize)).ToList();
                if (gapsOnly is not null && crc.Calculate(gapsOnly) == expectedCrc) patches = gapsOnly;
                else { progress?.Report($"{label}: {anchors.Length} logged anchors prove the pattern; {patches.Count} gap/slack sectors were tested, but the whole-image CRC32 did not match. No changes saved."); return null; }
            }
        }
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + (periodicPayload is null ? ".numbered-fill-candidate" : ".periodic-fill-candidate");
        try
        {
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate, new(new(true, 0, 0, 0, label.ToLowerInvariant(), []), patches), cancellationToken: cancellationToken);
            hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            if (!DicTargetVerification.MatchesHashes(inspection, hashes)) return null;
            File.Move(candidate, imagePath, true); progress?.Report($"{label}: recovered {patches.Count} gap/slack sectors; every original hash matches."); return hashes;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
