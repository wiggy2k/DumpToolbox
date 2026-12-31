namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    private static IReadOnlyDictionary<long, byte[]> BuildNativeZeroXaEofHeaders(
        DicEccEdcParseResult parsed, IReadOnlyList<SkeletonContentEntry> entries, long sectors)
    {
        var result = new Dictionary<long, byte[]>();
        if (parsed.Layouts.Count != sectors || parsed.MalformedSectorRecordCount != 0 ||
            parsed.StreamTruncatedAtPhysicalSector is not null) return result;
        var ends = new HashSet<long>();
        foreach (var e in entries)
        {
            if (e.IsSpecial || (e.IsoFileFlags & 2) != 0 || !e.CanRestore || e.DataLength <= 0 ||
                e.DataLength % 2048 == 0 || e.ContainsMode2Form2 || e.Extents is { Count: > 1 } ||
                e.PhysicalSectorCount > 0 && e.PhysicalSectorCount != (e.DataLength + 2047) / 2048 ||
                e.Extents is { Count: 1 } xs && (xs[0].DataLength != e.DataLength || xs[0].ContainsMode2Form2 ||
                    xs[0].PhysicalSectorCount > 0 && xs[0].PhysicalSectorCount != (e.DataLength + 2047) / 2048)) continue;
            long start = e.Extents is { Count: 1 } extents ? extents[0].ExtentLba : e.ExtentLba;
            long lba = start + e.DataLength / 2048;
            if (lba < 0 || lba >= sectors) continue;
            ends.Add(lba);
            if (ends.Count > 4096) return new Dictionary<long, byte[]>();
        }
        foreach (long lba in ends)
        {
            if (!parsed.Layouts.TryGetValue(lba, out var e) || !e.HasExplicitNativeXaFields ||
                e.Mode != 2 || e.Form != 1 || !e.HasEdc || e.FileNumber != 0 || e.ChannelNumber != 0 ||
                e.Submode != 0 || e.CodingInfo != 0 || e.IsAudio || e.IsUnknown || e.IsDiscTrackFallback ||
                e.HasBlockIndicators || e.HasInvalidSync || e.HasZeroSync || e.HasBadMsf || e.HasMissingMsf ||
                e.HasInvalidMode || e.HasEccMismatch || e.HasExplicitFill55 || e.SummaryInvalidMode ||
                e.SummaryInvalidSync || e.SummaryZeroSync || e.SummaryBadMsf || e.SummarySubheaderMismatch ||
                e.SummaryExpectedZeroMismatch || e.XaSubheaderCopiesDiffer ||
                e.RawHeaderOverride is not { Length: 4 } header || header[3] != 2 ||
                e.XaSubheaderOverride is { Length: 8 } xa && xa.AsSpan().IndexOfAnyExcept((byte)0) >= 0) continue;
            static int Bcd(byte n) => (n >> 4) <= 9 && (n & 15) <= 9 ? (n >> 4) * 10 + (n & 15) : -1;
            int minute = Bcd(header[0]), second = Bcd(header[1]), frame = Bcd(header[2]);
            if (minute < 0 || second is < 0 or >= 60 || frame is < 0 or >= 75) continue;
            long address = (minute * 60L + second) * 75 + frame - 150;
            // EccEdc can print the header-derived address, independently of the
            // physical record position. Never infer a displacement constant.
            if (address < 0 || e.ReportedLba != lba && e.ReportedLba != address) continue;
            var bytes = new byte[24]; bytes.AsSpan(1, 10).Fill(255); header.CopyTo(bytes, 12);
            result.Add(lba, bytes);
        }
        return result;
    }
}
