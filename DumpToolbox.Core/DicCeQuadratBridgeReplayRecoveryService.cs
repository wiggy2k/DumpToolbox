using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>Hash-verified reuse of the final CeQuadrat bridge sector buffer.</summary>
public sealed class DicCeQuadratBridgeReplayRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult? baseline = null, IProgress<string>? progress = null, CancellationToken token = default,
        IReadOnlyList<ImageBytePatch>? metadataPatches = null, ImageCrc32Patches? screen = null)
    {
        if (!uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            new FileInfo(imagePath).Length != inspection.SectorCount * inspection.SectorSize) return null;
        var patches = Preview(inspection, imagePath, metadataPatches, token);
        if (patches.Count == 0) return null;
        baseline ??= await new HashCalculationService().CalculateAsync(imagePath, new(), cancellationToken: token);
        screen ??= new(baseline.FileLength, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
        if (screen.Calculate(patches) == expected)
        {
            string candidate = imagePath + $".{Guid.NewGuid():N}.cequadrat-bridge-candidate";
            try
            {
                await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                    new(new(true, 0, 0, 0, "CeQuadrat reused bridge sector buffer", []), patches), cancellationToken: token);
                var actual = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
                bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || actual.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
                if (actual.FileLength == inspection.SectorCount * inspection.SectorSize && Match("CRC32", inspection.ExpectedImageCrc32) &&
                    Match("MD5", inspection.ExpectedImageMd5) && Match("SHA-1", inspection.ExpectedImageSha1))
                {
                    File.Move(candidate, imagePath, true);
                    progress?.Report("CEQUADRAT: Final bridge sector retains the preceding generated sector buffer after its zero terminator; every original image hash verifies.");
                    return actual with { FilePath = imagePath };
                }
            }
            finally { if (File.Exists(candidate)) File.Delete(candidate); }
        }
        // The bridge and directory identifier buffers are independent writer
        // conventions. Existing bounded padding candidates retain the bridge and
        // supplied footer changes and still require every original image hash.
        var padded = await new DicCeQuadratPaddingRecoveryService().TryRecoverAsync(inspection, imagePath, baseline, progress, token, patches,
            finiteStartupWindows: true);
        if (padded is not null)
            progress?.Report("CEQUADRAT: Reused final bridge-sector buffer and directory alignment padding jointly verify every original image hash.");
        return padded;
    }

    internal static byte[]? BuildReusedFinalSector(byte[] generated)
    {
        if (generated.Length < 4096 || generated.Length % 2048 != 0 ||
            !generated.AsSpan().StartsWith("CeQuadrat Joliet directory link table"u8)) return null;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(generated.AsSpan(44, 4));
        long end64 = 48L + count * 8L;
        if (count == 0 || end64 > generated.Length - 8 || end64 <= generated.Length - 2048) return null;
        int end = checked((int)end64), inSector = end % 2048;
        if (inSector == 0 || inSector + 8 >= 2048 || generated.AsSpan(end).ContainsAnyExcept((byte)0)) return null;
        // One zero pair terminates the final partial buffer. Its remaining bytes
        // retain the previous fully generated sector at the same buffer offsets.
        var result = (byte[])generated.Clone();
        int start = end + 8;
        generated.AsSpan(start - 2048, generated.Length - start).CopyTo(result.AsSpan(start));
        return result.AsSpan().SequenceEqual(generated) ? null : result;
    }

    internal static IReadOnlyList<ImageBytePatch> Preview(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyList<ImageBytePatch>? supplied = null, CancellationToken token = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352) return [];
        var patches = (supplied ?? []).ToDictionary(p => p.Offset);
        if (patches.Values.Any(p => p.Offset % 2352 != 0 || p.Original.Length != 2352 || p.Replacement.Length != 2352)) return [];
        using var stream = File.OpenRead(imagePath);
        byte[]? Read(long lba)
        {
            long offset = (lba - inspection.BaseLba) * 2352;
            if (offset < 0 || offset + 2352 > stream.Length) return null;
            var original = new byte[2352]; stream.Position = offset; stream.ReadExactly(original);
            if (!patches.TryGetValue(offset, out var patch)) return original;
            return original.AsSpan().SequenceEqual(patch.Original) ? (byte[])patch.Replacement.Clone() : null;
        }
        int User(byte[] f) => f[15] == 1 ? 16 : f[15] == 2 && (f[18] & 32) == 0 && f.AsSpan(16, 4).SequenceEqual(f.AsSpan(20, 4)) ? 24 : -1;
        long terminator = -1, primaryTable = -1;
        bool ceQuadrat = false;
        for (long lba = inspection.BaseLba + 16; lba < Math.Min(inspection.BaseLba + 80, inspection.BaseLba + inspection.SectorCount); lba++)
        {
            token.ThrowIfCancellationRequested(); var f = Read(lba); if (f is null) return []; int u = User(f);
            if (u < 0 || !f.AsSpan(u + 1, 5).SequenceEqual("CD001"u8)) continue;
            if (f[u] == 1)
            {
                string preparer = Encoding.ASCII.GetString(f, u + 446, 128);
                ceQuadrat = preparer.Contains("CEQUADRAT", StringComparison.OrdinalIgnoreCase) || preparer.Contains("CEQUDRAT", StringComparison.OrdinalIgnoreCase) || preparer.Contains("WINONCD", StringComparison.OrdinalIgnoreCase);
                primaryTable = BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(u + 140, 4));
            }
            if (f[u] == 255) { terminator = lba; break; }
        }
        long first = terminator + 1, sectors = primaryTable - first;
        if (!ceQuadrat || terminator < 0 || sectors is < 2 or > 64) return [];
        var logical = new byte[checked((int)sectors * 2048)];
        for (int n = 0; n < sectors; n++)
        {
            var f = Read(first + n); if (f is null) return []; int u = User(f); if (u < 0) return [];
            f.AsSpan(u, 2048).CopyTo(logical.AsSpan(n * 2048));
        }
        var reused = BuildReusedFinalSector(logical); if (reused is null) return [];
        long last = primaryTable - 1;
        if (DicLogImportService.ReadPrimaryFilesystemProtection(inspection, token).Contains(last) ||
            inspection.DicExactMainInfoLbas?.Contains(last) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(last) == true ||
            inspection.DicExactZeroSectorLbas?.Contains(last) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(last) == true) return [];
        if (inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && (e.Extents is { Count: > 0 }
            ? e.Extents.Any(x => last >= x.ExtentLba && last < x.ExtentLba + (x.DataLength + 2047) / 2048)
            : last >= e.ExtentLba && last < e.ExtentLba + (e.DataLength + 2047) / 2048))) return [];
        var known = DicLogImportService.ReadFillEvidence(inspection, token);
        int tailStart = reused.Length - 2048;
        if (known.TryGetValue(last, out var evidence) && Enumerable.Range(0, 2048).Any(i => evidence.Known[i] && evidence.Data[i] != reused[tailStart + i])) return [];
        long position = (last - inspection.BaseLba) * 2352;
        var replacement = Read(last)!; int user = User(replacement);
        var original = new byte[2352]; stream.Position = position; stream.ReadExactly(original);
        reused.AsSpan(tailStart, 2048).CopyTo(replacement.AsSpan(user, 2048));
        SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement, inspection.DicMode2Form1QFaultLbas?.Contains(last) == true);
        SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, last, replacement);
        patches[position] = new(position, original, replacement);
        return patches.Values.ToArray();
    }
}
