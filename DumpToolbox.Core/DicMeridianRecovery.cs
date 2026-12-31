using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

internal static class DicMeridianRecovery
{
    internal static IReadOnlyList<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)> Preview(
        SkeletonInspectionResult inspection, string imagePath, CancellationToken token)
    {
        if (inspection.BaseLba != 0 || inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352) return [];
        using var stream = File.OpenRead(imagePath);
        byte[]? Read(long lba)
        {
            if (lba < 0 || (lba + 1) * 2352 > stream.Length) return null;
            var frame = new byte[2352]; stream.Position = lba * 2352; stream.ReadExactly(frame); return frame[15] == 1 ? frame : null;
        }
        var descriptor = Read(16); if (descriptor is null || !descriptor.AsSpan(17, 5).SequenceEqual("CD001"u8)) return [];
        string preparer = Encoding.ASCII.GetString(descriptor, 16 + 446, 128).Trim(' ', '\0');
        if (!preparer.Contains("MERIDIAN_DATA_CD_PUBLISHER", StringComparison.OrdinalIgnoreCase)) return [];
        uint volume = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(16 + 80));
        if (volume < 8 || volume != BinaryPrimitives.ReadUInt32BigEndian(descriptor.AsSpan(16 + 84))) return [];
        var ordinary = inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0 && e.Extents is not { Count: > 1 }).ToArray();
        if (ordinary.Length == 0) return [];
        long End(SkeletonContentEntry e) => e.ExtentLba + (e.DataLength + 2047) / 2048;
        var last = ordinary.OrderBy(End).Last(); long leadout = inspection.SectorCount - 150;
        // This mastering family leaves a 26-sector post-file area before the selected data track's stored
        // 150-sector tail. Its last two sectors retain the previous contents of a 28-sector buffer.
        if (End(last) + 26 != leadout) return [];
        var evidence = DicLogImportService.ReadFillEvidence(inspection, token);
        var patches = new List<ImageBytePatch>();
        bool Add(long lba, byte[] payload)
        {
            var before = Read(lba); if (before is null || before.AsSpan(16, 2048).ContainsAnyExcept((byte)0) ||
                inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                evidence.TryGetValue(lba, out var known) && Enumerable.Range(0, 2048).Any(i => known.Known[i] && known.Data[i] != payload[i])) return false;
            var after = (byte[])before.Clone(); payload.CopyTo(after, 16); SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
            patches.Add(new(lba * 2352, before, after)); return true;
        }
        var md = new byte[2048]; "MD20"u8.CopyTo(md);
        static void Both(byte[] data, int offset, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value); BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset + 4), value); }
        Both(md, 4, volume - 8); Both(md, 12, (volume + 7) / 8 + 2); Both(md, 20, 16384); Both(md, 28, 16384);
        BinaryPrimitives.WriteUInt32LittleEndian(md.AsSpan(36), 1);
        if (!Add(15, md)) return [];
        for (long target = leadout - 2; target < leadout; target++)
        {
            long donor = target - 28;
            if (donor < last.ExtentLba || donor + 1 > last.ExtentLba + last.DataLength / 2048) return [];
            var frame = Read(donor); if (frame is null || !Add(target, frame.AsSpan(16, 2048).ToArray())) return [];
        }
        return [("Meridian MD20 volume header and geometry-proven 28-sector buffer tail", patches)];
    }
}
