using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>Canonical RRIP extension-reference candidates at a DIC-proven root CE link.</summary>
internal static class DicRockRidgeRecovery
{
    internal static byte[] ExtensionReference(bool descriptionPeriod = false)
    {
        var id = Encoding.ASCII.GetBytes("RRIP_1991A");
        var description = Encoding.ASCII.GetBytes("THE ROCK RIDGE INTERCHANGE PROTOCOL PROVIDES SUPPORT FOR POSIX FILE SYSTEM SEMANTICS" + (descriptionPeriod ? "." : ""));
        var source = Encoding.ASCII.GetBytes("PLEASE CONTACT DISC PUBLISHER FOR SPECIFICATION SOURCE.  SEE PUBLISHER IDENTIFIER IN PRIMARY VOLUME DESCRIPTOR FOR CONTACT INFORMATION.");
        var bytes = new byte[8 + id.Length + description.Length + source.Length];
        bytes[0] = (byte)'E'; bytes[1] = (byte)'R'; bytes[2] = checked((byte)bytes.Length); bytes[3] = 1;
        bytes[4] = (byte)id.Length; bytes[5] = (byte)description.Length; bytes[6] = (byte)source.Length; bytes[7] = 1;
        id.CopyTo(bytes, 8); description.CopyTo(bytes, 8 + id.Length); source.CopyTo(bytes, 8 + id.Length + description.Length);
        return bytes;
    }

    internal static IReadOnlyList<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)> Preview(SkeletonInspectionResult inspection, string imagePath, CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352)) return [];
        using var stream = File.OpenRead(imagePath);
        byte[]? Read(long lba)
        {
            token.ThrowIfCancellationRequested(); long offset = (lba - inspection.BaseLba) * inspection.SectorSize;
            if (offset < 0 || offset + inspection.SectorSize > stream.Length) return null;
            var frame = new byte[inspection.SectorSize]; stream.Position = offset; stream.ReadExactly(frame); return frame;
        }
        byte[]? root = null; long rootLba = -1;
        for (long lba = 16; lba < 64; lba++)
        {
            var frame = Read(lba); if (frame is null) break; int u = User(frame); if (u < 0) continue;
            if (frame[u] != 1 || !frame.AsSpan(u + 1, 5).SequenceEqual("CD001"u8)) continue;
            if (!Both(frame.AsSpan(u + 158, 8), out uint extent)) return [];
            rootLba = extent; root = Read(rootLba); break;
        }
        if (root is null || inspection.DicExactMainInfoLbas?.Contains(rootLba) != true && inspection.DicExactRawSectorOverrides?.ContainsKey(rootLba) != true) return [];
        int user = User(root); if (user < 0) return [];
        int recordLength = root[user]; if (recordLength < 34 || recordLength > 255 || root[user + 32] != 1 || root[user + 33] != 0) return [];
        bool susp = false; var links = new List<(uint Extent, uint Offset, uint Length)>();
        for (int p = user + 34; p + 4 <= user + recordLength;)
        {
            int length = root[p + 2]; if (length < 4 || p + length > user + recordLength || root[p + 3] != 1) return [];
            if (root[p] == 'S' && root[p + 1] == 'P' && length == 7 && root[p + 4] == 0xBE && root[p + 5] == 0xEF) susp = true;
            if (root[p] == 'C' && root[p + 1] == 'E' && length == 28 && Both(root.AsSpan(p + 4, 8), out uint extent) &&
                Both(root.AsSpan(p + 12, 8), out uint offset) && Both(root.AsSpan(p + 20, 8), out uint bytes)) links.Add((extent, offset, bytes));
            p += length;
        }
        if (!susp || links.Count != 1) return [];
        var link = links[0];
        var reference = link.Length == ExtensionReference(descriptionPeriod: true).Length
            ? ExtensionReference(descriptionPeriod: true) : ExtensionReference();
        if (link.Length != reference.Length || (ulong)link.Offset + link.Length > 2048 || link.Extent >= inspection.SectorCount) return [];
        var primary = DicLogImportService.ReadPrimaryFilesystemProtection(inspection, token);
        if (primary.Contains(link.Extent) || inspection.DicExactMainInfoLbas?.Contains(link.Extent) == true ||
            inspection.DicExactRawSectorOverrides?.ContainsKey(link.Extent) == true || inspection.DicExactZeroSectorLbas?.Contains(link.Extent) == true ||
            inspection.DicFill55ExceptHeaderLbas?.Contains(link.Extent) == true || inspection.Entries.Any(e => e.DataLength > 0 &&
                (e.Extents is { Count: > 0 } ? e.Extents.Any(x => link.Extent >= x.ExtentLba && link.Extent < x.ExtentLba + (x.DataLength + 2047) / 2048)
                    : link.Extent >= e.ExtentLba && link.Extent < e.ExtentLba + (e.DataLength + 2047) / 2048))) return [];
        var original = Read(link.Extent); if (original is null) return []; int payload = User(original); if (payload < 0 || original.AsSpan(payload, 2048).ContainsAnyExcept((byte)0)) return [];
        var replacement = original.ToArray(); reference.CopyTo(replacement, payload + (int)link.Offset);
        var evidence = DicLogImportService.ReadFillEvidence(inspection, token);
        if (evidence.TryGetValue(link.Extent, out var known))
            for (int p = 0; p < 2048; p++) if (known.Known[p] && known.Data[p] != replacement[payload + p]) return [];
        if (inspection.SectorSize == 2352) SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement, inspection.DicMode2Form1QFaultLbas?.Contains(link.Extent) == true);
        return [("Rock Ridge RRIP_1991A extension reference at the logged SUSP continuation link", [new((link.Extent - inspection.BaseLba) * inspection.SectorSize, original, replacement)])];
    }
    static bool Both(ReadOnlySpan<byte> bytes, out uint value) { value = BinaryPrimitives.ReadUInt32LittleEndian(bytes); return value == BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]); }
    static int User(byte[] frame) => frame.Length == 2048 ? 0 : frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
}
