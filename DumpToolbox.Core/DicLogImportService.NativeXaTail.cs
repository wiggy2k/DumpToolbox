namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    private static IReadOnlyDictionary<long, byte[]> BuildNativePostVolumeXaHeaders(
        DicEccEdcParseResult parsed, long volume, long sectors)
    {
        var headers = new Dictionary<long, byte[]>();
        if (volume < 32 || volume >= sectors || sectors - volume > 512 || parsed.Layouts.Count != sectors ||
            parsed.MalformedSectorRecordCount != 0 || parsed.StreamTruncatedAtPhysicalSector is not null) return headers;
        for (long lba = volume; lba < sectors; lba++)
        {
            if (!parsed.Layouts.TryGetValue(lba, out var e) || e.ReportedLba != lba || !e.HasExplicitNativeXaFields ||
                e.Mode != 2 || e.Form is not (1 or 2) || e.Form == 1 && !e.HasEdc || e.IsAudio || e.IsUnknown || e.IsDiscTrackFallback ||
                e.HasBlockIndicators || e.HasInvalidSync || e.HasZeroSync || e.HasBadMsf || e.HasMissingMsf ||
                e.HasInvalidMode || e.HasEccMismatch || e.HasExplicitFill55 || e.SummaryInvalidMode ||
                e.SummaryInvalidSync || e.SummaryZeroSync || e.SummaryBadMsf || e.SummarySubheaderMismatch ||
                e.SummaryExpectedZeroMismatch || e.RawHeaderOverride is not { Length: 4 } header || header[3] != 2 ||
                e.XaSubheaderCopiesDiffer) return new Dictionary<long, byte[]>();
            byte[] bytes = new byte[24]; bytes.AsSpan(1, 10).Fill(255); header.CopyTo(bytes, 12);
            byte[] xa = [e.FileNumber, e.ChannelNumber, e.Submode, e.CodingInfo];
            if (e.XaSubheaderOverride is { Length: 8 } exact &&
                (!exact.AsSpan(0, 4).SequenceEqual(xa) || !exact.AsSpan(4, 4).SequenceEqual(xa))) return new Dictionary<long, byte[]>();
            xa.CopyTo(bytes, 16); xa.CopyTo(bytes, 20); headers.Add(lba, bytes);
        }
        return headers;
    }
}
