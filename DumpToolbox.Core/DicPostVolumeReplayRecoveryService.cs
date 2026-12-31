using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Tests one stale file-sector payload in zero-assumed trailing unallocated space.
/// Payloads come exclusively from restored ordinary files; all original hashes must verify.</summary>
public sealed partial class DicPostVolumeReplayRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null, CancellationToken cancellationToken = default,
        IReadOnlyList<ImageBytePatch>? metadataPatches = null)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize is not (2048 or 2352) || inspection.DicHfsPartitions is { Count: > 0 } ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        using var stream = File.OpenRead(imagePath);
        byte[] Read(long lba) { var b = new byte[inspection.SectorSize]; stream.Position = lba * inspection.SectorSize; stream.ReadExactly(b); return b; }
        int User(byte[] b) => b.Length == 2048 ? 0 : b[15] == 1 ? 16 : b[15] == 2 && (b[18] & 32) == 0 ? 24 : -1;
        long end = 0;
        for (int lba = 16; lba < 64 && (lba + 1L) * inspection.SectorSize <= stream.Length; lba++)
        {
            var b = Read(lba); int user = User(b); if (user < 0) continue;
            if (b[user] != 1 || !b.AsSpan(user + 1, 5).SequenceEqual("CD001"u8)) continue;
            uint little = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(user + 80, 4));
            if (little == BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(user + 84, 4))) end = little;
            break;
        }
        long sectors = stream.Length / inspection.SectorSize;
        if (end < 16 || end > sectors) return null;
        // Some formatters include the entire trailing buffer in the declared volume.
        // The alternative starts only after every file allocation and remains bounded;
        // filesystem metadata and all exact log evidence are protected below.
        if (end == sectors)
        {
            long allocatedEnd = inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0)
                .SelectMany(e => e.Extents is { Count: > 0 }
                    ? e.Extents.Select(x => x.ExtentLba + (x.PhysicalSectorCount > 0 ? x.PhysicalSectorCount : (x.DataLength + 2047) / 2048))
                    : new[] { e.ExtentLba + (e.PhysicalSectorCount > 0 ? e.PhysicalSectorCount : (e.DataLength + 2047) / 2048) })
                .DefaultIfEmpty(sectors).Max();
            if (allocatedEnd < 16 || allocatedEnd >= sectors || sectors - allocatedEnd > 512) return null;
            end = allocatedEnd;
        }
        if (sectors - end > 512) return null;
        var ordinary = inspection.Entries.Where(e => !e.IsSpecial && e.DataLength >= 2048 && !e.ContainsMode2Form2 && e.Extents is not { Count: > 1 })
            .OrderByDescending(e => e.ExtentLba + (e.DataLength + 2047) / 2048).Take(4).ToArray();
        var payloads = new Dictionary<string, byte[]>();
        foreach (var e in ordinary)
        {
            long full = e.DataLength / 2048;
            for (long n = Math.Max(0, full - 256); n < full; n++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long lba = e.ExtentLba + n; if (lba >= end || (lba + 1) * inspection.SectorSize > stream.Length) continue;
                var b = Read(lba); int user = User(b); if (user < 0) continue;
                byte[] data = b.AsSpan(user, 2048).ToArray(); if (data.AsSpan().ContainsAnyExcept((byte)0))
                    payloads.TryAdd(Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(data)), data);
            }
        }
        if (payloads.Count == 0) return null;
        var protection = DicLogImportService.ReadFilesystemProtection(inspection with { SkeletonPath = imagePath }, cancellationToken);
        var destinations = new List<(long Lba, byte[] Frame, int User)>();
        for (long lba = end; lba < sectors; lba++)
        {
            if (protection.Contains(lba) || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true || inspection.Entries.Any(e => e.DataLength > 0 &&
                    (e.Extents is { Count: > 0 } ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048) :
                    lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048))) continue;
            var b = Read(lba); int user = User(b);
            if (user >= 0 && !b.AsSpan(user, 2048).ContainsAnyExcept((byte)0)) destinations.Add((lba, b, user));
        }
        if (baselineHashes?.Hashes.ContainsKey("CRC32") != true)
            baselineHashes = await new HashCalculationService().CalculateAsync(imagePath, new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
        var screen = new ImageCrc32Patches(stream.Length, Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16));
        string candidate = imagePath + $".{Guid.NewGuid():N}.post-volume-replay";
        try
        {
            foreach (var destination in destinations)
            foreach (var payload in payloads.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var replacement = (byte[])destination.Frame.Clone(); payload.CopyTo(replacement, destination.User);
                if (replacement.Length == 2352) SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement,
                    inspection.DicMode2Form1QFaultLbas?.Contains(destination.Lba) == true);
                var patch = new ImageBytePatch(destination.Lba * inspection.SectorSize, destination.Frame, replacement);
                if (!DicCombinedMetadata.TryCombine(metadataPatches ?? [], [patch], out var combined) || screen.Calculate(combined) != expected) continue;
                await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                    new(new(true, 0, 0, 0, "post-volume file-sector replay hypothesis", []), combined), cancellationToken: cancellationToken);
                var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                bool Matches(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
                if (!Matches("CRC32", inspection.ExpectedImageCrc32) || !Matches("MD5", inspection.ExpectedImageMd5) || !Matches("SHA-1", inspection.ExpectedImageSha1)) continue;
                stream.Dispose(); File.Move(candidate, imagePath, true);
                progress?.Report($"TRAILING ALLOCATION REPLAY: Restored one file-sector payload at LBA {destination.Lba}; every original image hash matches.");
                return hashes;
            }
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
