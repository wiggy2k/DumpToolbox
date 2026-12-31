using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Tests padded XA System Use removal only when native Mode 1 captures
/// prove that transformation on otherwise byte-identical directory records.</summary>
public sealed class DicMode1XaMetadataRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        string sourcePath, HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 || inspection.SectorSize != 2352 ||
            (inspection.DicUnresolvedEccEdcMismatchLbas?.Count ?? 0) != 0 || inspection.SectorCount < 18 ||
            inspection.SectorCount > long.MaxValue / 2352 || inspection.DicRawHeaderOverrides is not { } headers ||
            headers.Count != inspection.SectorCount || headers.Any(p => p.Key < 0 || p.Key >= inspection.SectorCount || p.Value.Length != 4 || p.Value[3] != 1) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        using var source = File.OpenRead(sourcePath); using var image = File.OpenRead(imagePath);
        int sourceSize = source.Length == inspection.SectorCount * 2048 ? 2048 : source.Length == inspection.SectorCount * 2352 ? 2352 : 0;
        if (sourceSize == 0 || image.Length != inspection.SectorCount * 2352) return null;
        var evidence = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
        byte[]? Source(long lba)
        {
            cancellationToken.ThrowIfCancellationRequested(); var b = new byte[sourceSize]; source.Position = lba * sourceSize; source.ReadExactly(b);
            if (sourceSize == 2352 && b[15] != 1) return null;
            return sourceSize == 2048 ? b : b.AsSpan(16, 2048).ToArray();
        }
        uint Le(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
        bool Both(byte[] b, int at) => Le(b, at) == BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at + 4));
        var pending = new Queue<(long Start, long Bytes)>(); bool xaMarker = false;
        for (long l = 16; l < Math.Min(64, inspection.SectorCount); l++)
        {
            var descriptor = Source(l); if (descriptor is null || !descriptor.AsSpan(1, 5).SequenceEqual("CD001"u8)) return null;
            if (descriptor[0] == 255) break;
            if (descriptor[0] is not (1 or 2)) continue;
            if (!Both(descriptor, 158) || !Both(descriptor, 166)) return null;
            pending.Enqueue((Le(descriptor, 158), Le(descriptor, 166)));
            if (descriptor.AsSpan(1024, 8).SequenceEqual("CD-XA001"u8) && evidence.TryGetValue(l, out var capture) &&
                Enumerable.Range(1024, 8).All(n => capture.Known[n] && capture.Data[n] == 0)) xaMarker = true;
        }
        if (!xaMarker) return null;
        var visited = new HashSet<long>(); var fields = new List<(long Lba, int Offset, byte[] Xa)>();
        int proven = 0; var proofPages = new HashSet<long>();
        while (pending.TryDequeue(out var directory))
        {
            if (directory.Start < 0 || directory.Bytes <= 0 || directory.Bytes > 1024 * 1024 || directory.Start + (directory.Bytes + 2047) / 2048 > inspection.SectorCount) return null;
            for (long n = 0; n < (directory.Bytes + 2047) / 2048; n++)
            {
                long lba = directory.Start + n; if (!visited.Add(lba)) continue; if (visited.Count > 4096) return null;
                var payload = Source(lba); if (payload is null) return null;
                int limit = (int)Math.Min(2048, directory.Bytes - n * 2048);
                for (int at = 0; at + 34 <= limit && payload[at] != 0;)
                {
                    int size = payload[at]; if (size < 34 || at + size > limit) return null;
                    var row = payload.AsSpan(at, size).ToArray(); int tail = 33 + row[32] + (row[32] % 2 == 0 ? 1 : 0);
                    if (tail > size || !Both(row, 2) || !Both(row, 10)) return null;
                    if ((row[25] & 2) != 0 && row[32] > 1) pending.Enqueue((Le(row, 2), Le(row, 10)));
                    if (size - tail == 14 && row[tail + 6] == 'X' && row[tail + 7] == 'A')
                    {
                        var xa = row.AsSpan(tail, 14).ToArray(); fields.Add((lba, at + tail, xa));
                        if (evidence.TryGetValue(lba, out var capture))
                        {
                            bool complete = true, prefixMatches = true;
                            for (int p = 0; p < tail; p++) if (!capture.Known[at + p] || capture.Data[at + p] != row[p]) prefixMatches = false;
                            for (int p = 0; p < 14; p++)
                            {
                                if (!capture.Known[at + tail + p]) complete = false;
                                else if (capture.Data[at + tail + p] != 0) return null;
                            }
                            if (complete && prefixMatches) { proven++; proofPages.Add(lba); }
                        }
                    }
                    at += size;
                }
            }
        }
        if (proven < 4 || proofPages.Count < 2) return null;
        var originals = new Dictionary<long, byte[]>(); var replacements = new Dictionary<long, byte[]>();
        byte[] Frame(long lba)
        {
            if (replacements.TryGetValue(lba, out var existing)) return existing;
            var frame = new byte[2352]; image.Position = lba * 2352; image.ReadExactly(frame);
            originals[lba] = frame.ToArray(); replacements[lba] = frame; return frame;
        }
        foreach (var pair in evidence)
        {
            if (pair.Key < 0 || pair.Key >= inspection.SectorCount) continue;
            var frame = Frame(pair.Key); if (frame[15] != 1) return null;
            for (int n = 0; n < 2048; n++) if (pair.Value.Known[n]) frame[16 + n] = pair.Value.Data[n];
        }
        foreach (var field in fields)
        {
            var frame = Frame(field.Lba); if (frame[15] != 1) return null;
            if (!frame.AsSpan(16 + field.Offset, 14).SequenceEqual(field.Xa) && frame.AsSpan(16 + field.Offset, 14).IndexOfAnyExcept((byte)0) >= 0) return null;
            frame.AsSpan(16 + field.Offset, 14).Clear();
        }
        var patches = new List<ImageBytePatch>();
        foreach (var pair in replacements)
        {
            SkeletonResurrectionService.ApplyDicLoggedFramingOverrides(inspection, pair.Key, pair.Value);
            SkeletonResurrectionService.RebuildForm1ProtectionFields(pair.Value);
            if (inspection.DicExactRawSectorOverrides?.TryGetValue(pair.Key, out var exact) == true && !pair.Value.AsSpan().SequenceEqual(exact)) return null;
            if (!pair.Value.AsSpan().SequenceEqual(originals[pair.Key])) patches.Add(new(pair.Key * 2352, originals[pair.Key], pair.Value));
        }
        if (patches.Count == 0) return null;
        baselineHashes ??= await new HashCalculationService().CalculateAsync(imagePath, new(), cancellationToken: cancellationToken);
        var screen = new ImageCrc32Patches(image.Length, Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16));
        progress?.Report($"DIC MODE1/XA: {proven} native records across {proofPages.Count} pages prove zero XA padding; testing {patches.Count} source-metadata/capture patches.");
        if (screen.Calculate(patches) != expected) return null;
        string candidate = imagePath + $".{Guid.NewGuid():N}.mode1-xa-metadata";
        try
        {
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                new(new(true, 0, 0, 0, "native Mode 1 zero XA padding", []), patches), cancellationToken: cancellationToken);
            var actual = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            bool Match(string key, string? value) => string.IsNullOrWhiteSpace(value) || actual.Hashes[key].Equals(value, StringComparison.OrdinalIgnoreCase);
            if (actual.FileLength != inspection.SectorCount * 2352 || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            cancellationToken.ThrowIfCancellationRequested(); source.Dispose(); image.Dispose(); File.Move(candidate, imagePath, true);
            progress?.Report("DIC MODE1/XA MATCHED: Native-proven XA metadata removal matches size and every supplied target hash.");
            return actual with { FilePath = imagePath };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
