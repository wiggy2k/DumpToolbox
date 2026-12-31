using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Tests primary-log-proven uniform zero System Use padding in a supplementary root.</summary>
public sealed class DicJolietRootPaddingRecoveryService
{
    private SkeletonInspectionResult? _evidenceInspection;
    private int _padding;
    private IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> _known = new Dictionary<long, (byte[], bool[])>();
    private IReadOnlySet<long> _primary = new HashSet<long>();
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult? hashes = null, IProgress<string>? progress = null, CancellationToken token = default,
        IReadOnlyList<ImageBytePatch>? metadataPatches = null, ImageCrc32Patches? screen = null)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        if (!ReferenceEquals(_evidenceInspection, inspection))
        {
            _padding = DicLogImportService.ReadUniformPrimaryZeroPadding(inspection, token);
            _known = DicLogImportService.ReadFillEvidence(inspection, token);
            _primary = DicLogImportService.ReadPrimaryFilesystemProtection(inspection, token);
            _evidenceInspection = inspection;
        }
        int padding = _padding;
        if (padding == 0) return null;
        var supplied = (metadataPatches ?? []).ToDictionary(p => p.Offset);
        if (supplied.Values.Any(p => p.Offset % inspection.SectorSize != 0 || p.Original.Length != inspection.SectorSize || p.Replacement.Length != inspection.SectorSize)) return null;
        var frames = new Dictionary<long, byte[]>(); var original = new Dictionary<long, byte[]>();
        using var stream = File.OpenRead(imagePath);
        int User(byte[] f) => f.Length == 2048 ? 0 : f[15] == 1 ? 16 : f[15] == 2 && (f[18] & 32) == 0 ? 24 : -1;
        byte[]? Read(long lba)
        {
            long off = (lba - inspection.BaseLba) * inspection.SectorSize;
            if (off < 0 || off + inspection.SectorSize > stream.Length) return null;
            var f = new byte[inspection.SectorSize]; stream.Position = off; stream.ReadExactly(f); original[lba] = f;
            if (supplied.TryGetValue(off, out var p)) { if (!f.AsSpan().SequenceEqual(p.Original)) return null; f = p.Replacement; }
            return frames[lba] = (byte[])f.Clone();
        }
        long root = -1, length = 0;
        for (long lba = 16; lba < 64; lba++)
        {
            var f = Read(lba); if (f is null) break; int u = User(f); if (u < 0) continue;
            if (f[u] == 2 && f.AsSpan(u + 1, 5).SequenceEqual("CD001"u8) && f[u + 88] == '%' && f[u + 89] == '/' && f[u + 90] is (byte)'@' or (byte)'C' or (byte)'E')
            { root = BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(u + 158)); length = BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(u + 166)); break; }
        }
        if (root < 0 || length <= 0 || length > 1024 * 1024) return null;
        int count = checked((int)((length + 2047) / 2048)); var body = new byte[count * 2048];
        var primary = _primary;
        for (int n = 0; n < count; n++)
        {
            long lba = root + n; if (primary.Contains(lba) || inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048)) return null;
            var f = Read(lba); if (f is null) return null; int u = User(f); if (u < 0) return null; f.AsSpan(u, 2048).CopyTo(body.AsSpan(n * 2048));
        }
        var records = new List<byte[]>(); bool padded = false;
        for (int n = 0; n < count; n++)
        for (int p = n * 2048; p < Math.Min((n + 1) * 2048, length);)
        {
            int size = body[p]; if (size == 0) break;
            if (size < 34 || p % 2048 + size > 2048 || 33 + body[p + 32] > size) return null;
            var record = body.AsSpan(p, size).ToArray();
            if (records.Count < 2)
            {
                if (record[32] != 1 || record[33] != records.Count || (record[25] & 2) == 0) return null;
            }
            int paddedSize = size + padding; if (paddedSize > 255) return null;
            Array.Resize(ref record, paddedSize); record[0] = (byte)paddedSize; padded = true;
            records.Add(record); p += size;
        }
        if (!padded || records.Count < 2) return null;
        var replacement = new byte[body.Length]; int pos = 0;
        foreach (var record in records)
        {
            if (pos % 2048 + record.Length > 2048) pos = (pos + 2047) / 2048 * 2048;
            if (pos + record.Length > length) return null; record.CopyTo(replacement, pos); pos += record.Length;
        }
        var known = _known; var patches = new List<ImageBytePatch>();
        for (int n = 0; n < count; n++)
        {
            long lba = root + n; var f = frames[lba]; int u = User(f);
            if (known.TryGetValue(lba, out var evidence) && Enumerable.Range(0, 2048).Any(i => evidence.Known[i] && evidence.Data[i] != replacement[n * 2048 + i])) return null;
            replacement.AsSpan(n * 2048, 2048).CopyTo(f.AsSpan(u, 2048)); if (inspection.SectorSize == 2352) SkeletonResurrectionService.RebuildForm1ProtectionFields(f);
            if (!original[lba].AsSpan().SequenceEqual(f)) patches.Add(new((lba - inspection.BaseLba) * inspection.SectorSize, original[lba], f));
        }
        patches.AddRange(supplied.Values.Where(p => !patches.Any(other => other.Offset == p.Offset)));
        hashes ??= await new HashCalculationService().CalculateAsync(imagePath, new(), cancellationToken: token);
        screen ??= new(stream.Length, Convert.ToUInt32(hashes.Hashes["CRC32"], 16));
        if (screen.Calculate(patches) != expected) return null; stream.Dispose();
        string candidate = imagePath + $".{Guid.NewGuid():N}.root-padding-candidate";
        try
        {
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate, new(new(true, 0, 0, 0, "aligned internal root records", []), patches), cancellationToken: token);
            var actual = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || actual.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
            if (!Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            File.Move(candidate, imagePath, true); progress?.Report($"JOLIET: Log-proven {padding}-byte zero System Use padding verifies every original image hash."); return actual;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
