using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Tests the self-timestamp convention for supplementary parent links.</summary>
public sealed class DicJolietParentTimeRecoveryService
{
    private SkeletonInspectionResult? _evidenceInspection;
    private IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> _known = new Dictionary<long, (byte[], bool[])>();
    private IReadOnlySet<long> _primary = new HashSet<long>();
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null, CancellationToken token = default,
        IReadOnlyList<ImageBytePatch>? metadataPatches = null, ImageCrc32Patches? screen = null)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize is not (2048 or 2352) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        var supplied = (metadataPatches ?? []).ToDictionary(p => p.Offset);
        if (supplied.Values.Any(p => p.Offset % inspection.SectorSize != 0 || p.Original.Length != inspection.SectorSize || p.Replacement.Length != inspection.SectorSize)) return null;
        if (!ReferenceEquals(_evidenceInspection, inspection))
        {
            _known = DicLogImportService.ReadFillEvidence(inspection, token);
            _primary = DicLogImportService.ReadPrimaryFilesystemProtection(inspection, token);
            _evidenceInspection = inspection;
        }
        var known = _known; var primary = _primary;
        using var stream = File.OpenRead(imagePath);
        var original = new Dictionary<long, byte[]>(); var changed = new Dictionary<long, byte[]>();
        byte[]? Read(long lba)
        {
            if (changed.TryGetValue(lba, out var found)) return found;
            long offset = (lba - inspection.BaseLba) * inspection.SectorSize;
            if (offset < 0 || offset + inspection.SectorSize > stream.Length) return null;
            var frame = new byte[inspection.SectorSize]; stream.Position = offset; stream.ReadExactly(frame); original[lba] = frame;
            if (supplied.TryGetValue(offset, out var patch)) { if (!frame.AsSpan().SequenceEqual(patch.Original)) return null; frame = patch.Replacement; }
            changed[lba] = (byte[])frame.Clone(); return changed[lba];
        }
        int User(byte[] frame) => frame.Length == 2048 ? 0 : frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
        var queue = new Queue<(long Lba, long Length)>();
        for (long lba = 16; lba < 64; lba++)
        {
            var f = Read(lba); if (f is null) break; int u = User(f); if (u < 0) continue;
            if (f[u] == 2 && f.AsSpan(u + 1, 5).SequenceEqual("CD001"u8) && f[u + 88] == '%' && f[u + 89] == '/' && f[u + 90] is (byte)'@' or (byte)'C' or (byte)'E')
            { queue.Enqueue((BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(u + 158)), BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(u + 166)))); break; }
        }
        if (queue.Count == 0) return null;
        var visited = new HashSet<long>(); int fields = 0;
        while (queue.Count > 0)
        {
            token.ThrowIfCancellationRequested(); var directory = queue.Dequeue(); if (!visited.Add(directory.Lba)) continue;
            if (visited.Count > 4096 || directory.Length <= 0 || directory.Length > 8 * 1024 * 1024) return null;
            byte[]? selfTime = null;
            for (long sector = 0; sector < (directory.Length + 2047) / 2048; sector++)
            {
                long lba = directory.Lba + sector; var frame = Read(lba); if (frame is null || primary.Contains(lba)) return null;
                if (inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048)) return null;
                int u = User(frame); if (u < 0) return null;
                for (int p = 0; p < Math.Min(2048, directory.Length - sector * 2048);)
                {
                    int r = u + p, length = frame[r]; if (length == 0) break;
                    if (length < 34 || p + length > 2048 || 33 + frame[r + 32] > length) return null;
                    int idLength = frame[r + 32]; bool dot = idLength == 1 && frame[r + 33] == 0, parent = idLength == 1 && frame[r + 33] == 1;
                    if (dot) selfTime = frame.AsSpan(r + 18, 7).ToArray();
                    if (parent && selfTime is not null && !frame.AsSpan(r + 18, 7).SequenceEqual(selfTime))
                    {
                        if (known.TryGetValue(lba, out var evidence) && Enumerable.Range(p + 18, 7).Any(i => evidence.Known[i] && evidence.Data[i] != selfTime[i - p - 18])) return null;
                        selfTime.CopyTo(frame, r + 18); fields++;
                    }
                    if ((frame[r + 25] & 2) != 0 && !dot && !parent)
                        queue.Enqueue((BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(r + 2)), BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(r + 10))));
                    p += length;
                }
            }
        }
        if (fields == 0) return null;
        var patches = new List<ImageBytePatch>();
        foreach (var pair in changed)
        {
            if (original[pair.Key].AsSpan().SequenceEqual(pair.Value)) continue;
            if (inspection.SectorSize == 2352) SkeletonResurrectionService.RebuildForm1ProtectionFields(pair.Value, inspection.DicMode2Form1QFaultLbas?.Contains(pair.Key) == true);
            patches.Add(new((pair.Key - inspection.BaseLba) * inspection.SectorSize, original[pair.Key], pair.Value));
        }
        // Traversed replacements already contain supplied metadata changes. Include
        // supplied sectors outside the traversed tree without overlapping patches.
        patches.AddRange(supplied.Values.Where(p => !patches.Any(other => other.Offset == p.Offset)));
        if (screen is null)
        {
            baselineHashes ??= await new HashCalculationService().CalculateAsync(imagePath, new(), cancellationToken: token);
            screen = new(stream.Length, Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16));
        }
        if (screen.Calculate(patches) != expected) return null;
        stream.Dispose();
        string candidate = imagePath + $".{Guid.NewGuid():N}.parent-time-candidate";
        try
        {
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate, new(new(true, 0, 0, 0, "Joliet self parent-link timestamps", []), patches), cancellationToken: token);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
            if (!Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            File.Move(candidate, imagePath, true); progress?.Report($"JOLIET: {fields} parent links use their own directory timestamp; every original image hash verifies."); return hashes;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
