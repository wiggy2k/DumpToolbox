namespace DumpToolbox.Core;

/// <summary>Applies logged framing to a speculative copy, preserving source user data.</summary>
internal static class DicNativeFramingRecovery
{
    internal static int Apply(SkeletonInspectionResult i, string image, CancellationToken token, bool probeOnly = false)
    {
        var lbas = (i.DicRawHeaderOverrides?.Keys ?? []).Concat(i.DicXaSubheaderOverrides?.Keys ?? [])
            .Concat(i.DicMode1ReservedOverrides.Keys).Concat(i.NoEdcLbas ?? new HashSet<long>())
            .Concat(i.DicMode2Form1QFaultLbas ?? new HashSet<long>())
            .Concat(i.DicExactZeroSectorLbas ?? new HashSet<long>())
            .Concat(i.DicLoggedFill55ExceptHeaderLbas ?? new HashSet<long>()).Distinct().Order();
        using var stream = new FileStream(image, FileMode.Open, probeOnly ? FileAccess.Read : FileAccess.ReadWrite, FileShare.Read);
        int changed = 0; var before = new byte[2352];
        foreach (long lba in lbas)
        {
            token.ThrowIfCancellationRequested();
            if (lba < i.BaseLba || lba >= i.BaseLba + i.SectorCount ||
                i.DicExactRawSectorOverrides?.ContainsKey(lba) == true) continue;
            long offset = checked((lba - i.BaseLba) * 2352);
            if (offset + 2352 > stream.Length) continue;
            stream.Position = offset; stream.ReadExactly(before);
            byte[]? after = i.DicExactZeroSectorLbas?.Contains(lba) == true ? new byte[2352] : Reframe(i, lba, before);
            if (after is null || after.AsSpan().SequenceEqual(before)) continue;
            if (probeOnly) return 1;
            stream.Position = offset; stream.Write(after); changed++;
        }
        return changed;
    }

    internal static byte[]? Reframe(SkeletonInspectionResult i, long lba, byte[] before)
    {
        if (before.Length != 2352 || !before.AsSpan(0, 12).SequenceEqual(CdRawSectorCodec.SyncPattern)) return null;
        int oldMode = before[15] & 0x03;
        if (oldMode is not (1 or 2)) return null;
        byte[]? header = null, xa = null;
        i.DicRawHeaderOverrides?.TryGetValue(lba, out header);
        i.DicXaSubheaderOverrides?.TryGetValue(lba, out xa);
        i.DicMode1ReservedOverrides.TryGetValue(lba, out var reserved);
        if (header is not null && header.Length is not (3 or 4) || xa is not null && xa.Length != 8 || reserved is not null && reserved.Length != 8) return null;
        int mode = header is { Length: 4 } ? header[3] & 0x03 : xa is not null ? 2 : oldMode;
        if (mode is not (0 or 1 or 2)) return null;
        bool oldForm2 = oldMode == 2 && (before[18] & 0x20) != 0;
        int oldUser = oldMode == 1 ? 16 : 24;
        bool fill55 = i.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) == true &&
            !before.AsSpan(oldUser, 2048).ContainsAnyExcept((byte)0x55);
        bool dirty = mode != oldMode || header is not null && !before.AsSpan(12, header.Length).SequenceEqual(header) ||
            xa is not null && !before.AsSpan(16, 8).SequenceEqual(xa) ||
            mode == 1 && reserved is not null && !before.AsSpan(2068, 8).SequenceEqual(reserved) ||
            oldForm2 && i.NoEdcLbas?.Contains(lba) == true && before.AsSpan(2348, 4).ContainsAnyExcept((byte)0) ||
            i.DicMode2Form1QFaultLbas?.Contains(lba) == true || fill55 && before.AsSpan(16).ContainsAnyExcept((byte)0x55);
        if (!dirty) return null;
        var effectiveHeader = header ?? before.AsSpan(12, 3).ToArray();
        if (fill55)
        {
            var filled = before.ToArray(); effectiveHeader.CopyTo(filled, 12);
            if (effectiveHeader.Length == 3 && mode != oldMode) filled[15] = (byte)mode;
            filled.AsSpan(16).Fill(0x55); return filled;
        }
        var payload = before.AsSpan(oldUser, 2048).ToArray();
        var output = new byte[2352];
        if (mode == 0)
        {
            if (payload.AsSpan().ContainsAnyExcept((byte)0)) return null;
            SkeletonResurrectionService.BuildMode0Sector(lba, output, effectiveHeader); return output;
        }
        if (mode == 1)
        {
            if (oldForm2 && before.AsSpan(2072, 276).ContainsAnyExcept((byte)0)) return null;
            SkeletonResurrectionService.BuildMode1Sector(lba, payload, output, effectiveHeader);
            byte[] kept = reserved ?? (oldMode == 1 ? before.AsSpan(2068, 8).ToArray() : new byte[8]);
            kept.CopyTo(output, 2068);
            SkeletonResurrectionService.RebuildForm1ProtectionFields(output); return output;
        }
        xa ??= oldMode == 2 ? before.AsSpan(16, 8).ToArray() : new byte[8];
        if ((xa[2] & 0x20) != 0)
        {
            var extended = new byte[2324];
            if (oldForm2) before.AsSpan(24, 2324).CopyTo(extended); else payload.CopyTo(extended, 0);
            // Missing Form 2 bytes are a zero-extension candidate, never evidence.
            SkeletonResurrectionService.BuildMode2Form2Sector(lba, extended, xa[0], xa[1], xa[2], xa[3], output,
                generateEdc: i.NoEdcLbas?.Contains(lba) != true, rawHeaderOverride: effectiveHeader, xaSubheaderOverride: xa);
        }
        else
        {
            if (oldForm2 && before.AsSpan(2072, 276).ContainsAnyExcept((byte)0)) return null;
            SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, xa[0], xa[1], xa[2], xa[3], output,
                i.DicMode2Form1QFaultLbas?.Contains(lba) == true, effectiveHeader, xa);
        }
        return output;
    }
}
