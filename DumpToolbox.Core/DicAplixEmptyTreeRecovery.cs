using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>Hash-only recovery of an Aplix formatter's unused initial empty tree.</summary>
internal static class DicAplixEmptyTreeRecovery
{
    internal static IReadOnlyList<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)> Preview(
        SkeletonInspectionResult inspection, string imagePath, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352) return [];
        using var stream = File.OpenRead(imagePath);
        byte[]? Read(long lba)
        {
            token.ThrowIfCancellationRequested();
            if (lba < 0 || (lba + 1) * 2352 > stream.Length) return null;
            var frame = new byte[2352]; stream.Position = lba * 2352; stream.ReadExactly(frame);
            return frame[15] == 1 ? frame : null;
        }
        var pvd = Read(16);
        if (pvd is null || pvd[16] != 1 || !pvd.AsSpan(17, 5).SequenceEqual("CD001"u8) || pvd[172] != 34 ||
            !Encoding.ASCII.GetString(pvd, 16 + 446, 128).Contains("APLIX", StringComparison.OrdinalIgnoreCase)) return [];
        long terminator = -1;
        for (long lba = 17; lba < 64; lba++)
        {
            var frame = Read(lba);
            if (frame is null || !frame.AsSpan(17, 5).SequenceEqual("CD001"u8)) return [];
            if (frame[16] == 255) { terminator = lba; break; }
        }
        if (terminator < 0) return [];
        long root = terminator + 3;
        var payloads = new[] { new byte[2048], new byte[2048], new byte[2048] };
        payloads[0][0] = payloads[1][0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(payloads[0].AsSpan(2), checked((uint)root)); payloads[0][6] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(payloads[1].AsSpan(2), checked((uint)root)); payloads[1][7] = 1;
        for (int link = 0; link < 2; link++)
        {
            var record = payloads[2].AsSpan(link * 34, 34);
            pvd.AsSpan(16 + 156, 34).CopyTo(record);
            BinaryPrimitives.WriteUInt32LittleEndian(record[2..], checked((uint)root));
            BinaryPrimitives.WriteUInt32BigEndian(record[6..], checked((uint)root));
            BinaryPrimitives.WriteUInt32LittleEndian(record[10..], 2048);
            BinaryPrimitives.WriteUInt32BigEndian(record[14..], 2048);
            record[33] = (byte)link;
        }
        var evidence = DicLogImportService.ReadFillEvidence(inspection, token);
        var patches = new List<ImageBytePatch>();
        for (int n = 0; n < 3; n++)
        {
            long lba = terminator + 1 + n;
            var before = Read(lba);
            if (before is null || before.AsSpan(16, 2048).ContainsAnyExcept((byte)0) ||
                inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true || inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
                inspection.DicExactZeroSectorLbas?.Contains(lba) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                inspection.Entries.Any(e => e.DataLength > 0 && (e.Extents is { Count: > 0 }
                    ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
                    : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048)) ||
                evidence.TryGetValue(lba, out var known) && Enumerable.Range(0, 2048).Any(i => known.Known[i] && known.Data[i] != payloads[n][i])) return [];
            var after = (byte[])before.Clone(); payloads[n].CopyTo(after, 16);
            SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
            patches.Add(new(lba * 2352, before, after));
        }
        return [("Aplix unused initial empty path tables and root after the descriptor terminator", patches)];
    }
}
