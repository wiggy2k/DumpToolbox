using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Checks one root-parent length supplied by captured primary metadata.</summary>
public sealed class DicJolietRootParentLengthRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        string imagePath, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize is not (2048 or 2352) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        long length = checked(inspection.SectorCount * inspection.SectorSize);
        if (new FileInfo(imagePath).Length != length) return null;
        int User(byte[] b) => inspection.SectorSize == 2048 ? 0 : b[15] == 1 ? 16 : b[15] == 2 && (b[18] & 32) == 0 ? 24 : -1;
        static uint Le(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
        static bool Both(byte[] b, int at) => Le(b, at) == BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at + 4));
        byte[] Read(FileStream file, long lba)
        {
            cancellationToken.ThrowIfCancellationRequested(); var b = new byte[inspection.SectorSize];
            file.Position = lba * inspection.SectorSize; file.ReadExactly(b); return b;
        }
        long primaryRoot = -1, root = -1; byte[] before;
        using (var file = File.OpenRead(imagePath))
        {
            for (long lba = 16; lba < Math.Min(80, inspection.SectorCount); lba++)
            {
                var b = Read(file, lba); int u = User(b);
                if (u < 0 || !b.AsSpan(u + 1, 5).SequenceEqual("CD001"u8)) break;
                if (b[u] == 1 && Both(b, u + 158)) primaryRoot = Le(b, u + 158);
                if (b[u] == 2 && b[u + 88] == '%' && b[u + 89] == '/' && b[u + 90] is (byte)'@' or (byte)'C' or (byte)'E' && Both(b, u + 158))
                { if (root >= 0) return null; root = Le(b, u + 158); }
                if (b[u] == 255) break;
            }
            if (primaryRoot < 0 || root < 0 || root == primaryRoot || root >= inspection.SectorCount) return null;
            before = Read(file, root);
        }
        var known = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
        if (!known.TryGetValue(primaryRoot, out var source) || source.Data.Length != 2048 || source.Known.Length != 2048) return null;
        int nativeParent = source.Data[0];
        if (nativeParent < 34 || nativeParent + 34 > 2048 || source.Data[32] != 1 || source.Data[33] != 0 ||
            source.Data[nativeParent] < 34 || source.Data[nativeParent + 32] != 1 || source.Data[nativeParent + 33] != 1 ||
            (source.Data[nativeParent + 25] & 2) == 0 || !Both(source.Data, nativeParent + 2) ||
            Le(source.Data, nativeParent + 2) != primaryRoot || !Both(source.Data, nativeParent + 10) ||
            source.Known.Take(nativeParent + 34).Any(value => !value)) return null;
        uint expected = Le(source.Data, nativeParent + 10);
        if (expected == 0 || expected % 2048 != 0 || expected > 16 * 1024 * 1024 || primaryRoot + expected / 2048 > inspection.SectorCount) return null;
        int user = User(before); if (user < 0) return null;
        int at = user + before[user];
        if (before[user] < 34 || at + 34 > user + 2048 || before[user + 32] != 1 || before[user + 33] != 0 ||
            !Both(before, user + 2) || Le(before, user + 2) != root ||
            before[at] < 34 || at + before[at] > user + 2048 || before[at + 32] != 1 || before[at + 33] != 1 ||
            (before[at + 25] & 2) == 0 || !Both(before, at + 2) || Le(before, at + 2) != root ||
            !Both(before, at + 10) || Le(before, at + 10) == expected) return null;
        if (inspection.DicExactMainInfoLbas?.Contains(root) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(root) == true ||
            inspection.DicExactZeroSectorLbas?.Contains(root) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(root) == true ||
            inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(root) == true ||
            DicLogImportService.ReadPrimaryFilesystemProtection(inspection with { SkeletonPath = imagePath }, cancellationToken).Contains(root) ||
            inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && (e.Extents is { Count: > 0 }
                ? e.Extents.Any(x => root >= x.ExtentLba && root < x.ExtentLba + (x.DataLength + 2047) / 2048)
                : root >= e.ExtentLba && root < e.ExtentLba + (e.DataLength + 2047) / 2048))) return null;
        var after = before.ToArray(); BinaryPrimitives.WriteUInt32LittleEndian(after.AsSpan(at + 10), expected);
        BinaryPrimitives.WriteUInt32BigEndian(after.AsSpan(at + 14), expected);
        if (known.TryGetValue(root, out var capture) && Enumerable.Range(0, 2048).Any(n => capture.Known[n] && capture.Data[n] != after[user + n])) return null;
        if (inspection.SectorSize == 2352)
        {
            SkeletonResurrectionService.RebuildForm1ProtectionFields(after, inspection.DicMode2Form1QFaultLbas?.Contains(root) == true);
            SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, root, after);
        }
        progress?.Report($"DIC ROOT PARENT: Checking the primary log's {expected:N0}-byte parent-link length without changing supplementary allocation or ordering.");
        var service = new HashCalculationService();
        var crc = await service.CalculateAsync(imagePath, new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
        var patches = new[] { new ImageBytePatch(root * inspection.SectorSize, before, after) };
        if (new ImageCrc32Patches(length, Convert.ToUInt32(crc.Hashes["CRC32"], 16)).Calculate(patches) != wanted) return null;
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".root-parent-candidate";
        try
        {
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                new(new(true, 0, 0, 0, "captured primary root-parent length", []), patches), cancellationToken: cancellationToken);
            var hashes = await service.CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            bool Match(string name, string? expectedHash) => string.IsNullOrWhiteSpace(expectedHash) || hashes.Hashes[name].Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != length || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            cancellationToken.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report("DIC ROOT PARENT: The logged length matches size and every supplied target hash; EOF trials skipped."); return hashes;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
