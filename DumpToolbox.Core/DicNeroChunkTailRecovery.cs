using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>A hash-only legacy Nero chunk trailer derived from single-data-track geometry.</summary>
internal static class DicNeroChunkTailRecovery
{
    internal static byte[] BuildPayload(long sectors)
    {
        if (sectors < 151 || sectors + 150 >= 100 * 60 * 75) throw new ArgumentOutOfRangeException(nameof(sectors));
        var p = new byte[2048];
        void Be32(int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(offset), value);
        static byte Bcd(long value) => (byte)((value / 10 << 4) | value % 10);
        "CUES"u8.CopyTo(p); Be32(4, 32);
        for (int entry = 0; entry < 4; entry++) p[8 + entry * 8] = 0x41;
        p[17] = 1; p[25] = 1; p[26] = 1; p[30] = 2;
        p[33] = 0xaa; p[34] = 1;
        long end = sectors + 150; p[37] = Bcd(end / 4500); p[38] = Bcd(end / 75 % 60); p[39] = Bcd(end % 75);
        "DAOI"u8.CopyTo(p.AsSpan(40)); Be32(44, 52); Be32(48, 52);
        p[67] = p[68] = p[69] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(82), 2048); p[87] = 1;
        // Legacy offsets include the 150 stored pregap frames even though the
        // rebuilt data-track view starts at INDEX 01.
        Be32(92, 150 * 2048); Be32(96, checked((uint)((sectors + 150) * 2048)));
        "SINF"u8.CopyTo(p.AsSpan(100)); Be32(104, 4); Be32(108, 1);
        "END!"u8.CopyTo(p.AsSpan(112)); "NERO"u8.CopyTo(p.AsSpan(120));
        Be32(124, checked((uint)((sectors + 149) * 2048)));
        return p;
    }

    internal static IReadOnlyList<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)> Preview(
        SkeletonInspectionResult inspection, string imagePath, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            inspection.BaseLba != 0 || inspection.SectorCount < 151 || inspection.SectorCount + 150 >= 450000) return [];
        using var stream = File.OpenRead(imagePath);
        if (stream.Length != inspection.SectorCount * 2352) return [];
        byte[] Read(long lba)
        { token.ThrowIfCancellationRequested(); var frame = new byte[2352]; stream.Position = lba * 2352; stream.ReadExactly(frame); return frame; }
        var pvd = Read(16);
        if (pvd[15] != 1 || pvd[16] != 1 || !pvd.AsSpan(17, 5).SequenceEqual("CD001"u8) ||
            !Encoding.ASCII.GetString(pvd, 16 + 574, 128).Contains("NERO", StringComparison.OrdinalIgnoreCase)) return [];
        long volume = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(16 + 80));
        if (volume != inspection.SectorCount - 2 || volume != BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(16 + 84))) return [];
        var ends = inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0)
            .SelectMany(e => e.Extents is { Count: > 0 }
                ? e.Extents.Select(x => x.ExtentLba + (x.DataLength + 2047) / 2048)
                : new[] { e.ExtentLba + (e.DataLength + 2047) / 2048 }).ToArray();
        if (ends.Length == 0 || volume - ends.Max() != 155) return [];
        long last = inspection.SectorCount - 1;
        if (inspection.DicExactRawSectorOverrides?.ContainsKey(last) == true ||
            inspection.DicExactZeroSectorLbas?.Contains(last) == true ||
            inspection.DicExactMainInfoLbas?.Contains(last) == true ||
            inspection.DicFill55ExceptHeaderLbas?.Contains(last) == true) return [];
        var before = Read(last); var preceding = Read(last - 1);
        if (before[15] != 1 || preceding[15] != 1 || before.AsSpan(16, 2048).IndexOfAnyExcept((byte)0) >= 0 ||
            preceding.AsSpan(16, 2048).IndexOfAnyExcept((byte)0) >= 0) return [];
        var payload = BuildPayload(inspection.SectorCount);
        var evidence = DicLogImportService.ReadFillEvidence(inspection, token);
        if (evidence.TryGetValue(last, out var known) && Enumerable.Range(0, 2048).Any(p => known.Known[p] && known.Data[p] != payload[p])) return [];
        var after = (byte[])before.Clone(); SkeletonResurrectionService.ReplacePayloadPreservingFraming(after, payload);
        SkeletonResurrectionService.ApplyMode1ReservedBytes(after, before.AsSpan(2068, 8));
        return [("Nero legacy CUES/DAOI/SINF chunk trailer in final unallocated sector", new[] { new ImageBytePatch(last * 2352, before, after) })];
    }
}
