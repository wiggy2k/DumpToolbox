using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One hash-gated PowerISO marker and unversioned Joliet candidate.</summary>
public sealed class DicPowerIsoRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default,
        bool forceMatchedJolietNames = false)
    {
        if (!current.Updated || !HasTargetEvidence(inspection) ||
            baseline.FileLength != inspection.SectorCount * inspection.SectorSize ||
            inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path))) return null;
        var marker = PreviewMarker(inspection, imagePath, cancellationToken);
        if (marker.Count == 0) return null;
        var variation = new JolietNamingVariation(current.RecordOrdering ?? JolietRecordOrdering.CaseSensitiveUcs2Identifier,
            current.PathTableOrdering ?? JolietPathTableOrdering.CaseSensitiveUcs2Identifier,
            false, JolietNameShortening.Preserve, false);
        DicJolietMetadataPreview names;
        try
        {
            names = await new DicLogImportService().PreviewMatchedJolietVariationAsync(inspection, matches,
                sourceDirectory, forceMatchedJolietNames, variation, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or InvalidDataException)
        {
            progress?.Report("POWERISO: Matched-name candidate unavailable: " + ex.Message);
            return null;
        }
        if (!names.Update.Updated || !DicCombinedMetadata.TryCombine(marker, names.Patches, out var patches)) return null;
        var recovered = await VerifyCandidateAsync(inspection, imagePath, baseline, names.Update, patches, cancellationToken);
        if (recovered is not null)
            progress?.Report("POWERISO: Logged application marker in the reserved post-terminator sector and unversioned matched Joliet names verify the original size and every supplied CRC32/MD5/SHA-1.");
        return recovered;
    }

    private static bool HasTargetEvidence(SkeletonInspectionResult inspection)
        => uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) &&
            (!string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) || !string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1));

    internal static IReadOnlyList<ImageBytePatch> PreviewMarker(SkeletonInspectionResult inspection, string imagePath,
        CancellationToken token = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.ImageKind != SkeletonImageKind.Raw2352 ||
            inspection.SectorSize != 2352 || inspection.BaseLba != 0) return [];
        using var stream = File.OpenRead(imagePath);
        if (stream.Length != inspection.SectorCount * 2352) return [];
        byte[]? Read(long lba)
        {
            if (lba < 0 || lba >= inspection.SectorCount) return null;
            var frame = new byte[2352]; stream.Position = lba * 2352; stream.ReadExactly(frame); return frame;
        }
        static int User(byte[] frame) => frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 &&
            frame.AsSpan(16, 4).SequenceEqual(frame.AsSpan(20, 4)) ? 24 : -1;
        string application = ""; bool primary = false, joliet = false; long terminator = -1;
        var declared = new HashSet<long>();
        for (long lba = 16; lba < Math.Min(80, inspection.SectorCount); lba++)
        {
            token.ThrowIfCancellationRequested(); var frame = Read(lba); if (frame is null) return [];
            int user = User(frame);
            if (user < 0 || !frame.AsSpan(user + 1, 5).SequenceEqual("CD001"u8) || frame[user + 6] != 1) return [];
            if (frame[user] == 255) { terminator = lba; break; }
            if (frame[user] is not (1 or 2)) continue;
            string app = (frame[user] == 1 ? Encoding.ASCII : Encoding.BigEndianUnicode)
                .GetString(frame, user + 574, 128).Trim('\0', ' ');
            if (frame[user] == 1) { primary = app.Equals("PowerISO", StringComparison.OrdinalIgnoreCase); application = app; }
            if (frame[user] == 2 && frame[user + 88] == '%' && frame[user + 89] == '/' &&
                frame[user + 90] is (byte)'@' or (byte)'C' or (byte)'E')
                joliet = app.Equals("PowerISO", StringComparison.OrdinalIgnoreCase);
            uint tableBytes = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 132, 4));
            if (tableBytes == 0 || tableBytes > 1024 * 1024) return [];
            foreach (int position in new[] { 140, 144, 148, 152 })
            {
                uint first = position < 148 ? BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + position, 4)) :
                    BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(user + position, 4));
                if (first == 0) continue;
                if (first + (tableBytes + 2047L) / 2048 > inspection.SectorCount) return [];
                for (long n = 0; n < (tableBytes + 2047L) / 2048; n++) declared.Add(first + n);
            }
            uint root = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 158, 4));
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 166, 4));
            if (root == 0 || length == 0 || length > 8 * 1024 * 1024 || root + (length + 2047L) / 2048 > inspection.SectorCount) return [];
            for (long n = 0; n < (length + 2047L) / 2048; n++) declared.Add(root + n);
        }
        long marker = terminator + 1;
        if (!primary || !joliet || terminator < 0 || marker >= inspection.SectorCount || declared.Count == 0 ||
            declared.Any(lba => lba <= marker)) return [];
        if (inspection.DicExactMainInfoLbas?.Contains(marker) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(marker) == true ||
            inspection.DicExactZeroSectorLbas?.Contains(marker) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(marker) == true) return [];
        if (inspection.Entries.Any(e => e.DataLength > 0 && (e.Extents is { Count: > 0 }
            ? e.Extents.Any(x => marker >= x.ExtentLba && marker < x.ExtentLba + (x.DataLength + 2047) / 2048)
            : marker >= e.ExtentLba && marker < e.ExtentLba + (e.DataLength + 2047) / 2048))) return [];
        if (DicLogImportService.ReadFilesystemProtection(inspection, token).Contains(marker)) return [];
        var original = Read(marker)!; int payload = User(original);
        if (payload < 0 || original.AsSpan(payload, 2048).ContainsAnyExcept((byte)0)) return [];
        var replacement = (byte[])original.Clone();
        // The signature is generated from the native application field, not a
        // reference sector, pathname, title or target hash.
        Encoding.ASCII.GetBytes(application.ToUpperInvariant() + " ").CopyTo(replacement, payload);
        var evidence = DicLogImportService.ReadFillEvidence(inspection, token);
        if (evidence.TryGetValue(marker, out var known) && Enumerable.Range(0, 2048)
            .Any(n => known.Known[n] && known.Data[n] != replacement[payload + n])) return [];
        SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement, inspection.DicMode2Form1QFaultLbas?.Contains(marker) == true);
        SkeletonResurrectionService.ApplyDicFinalSectorRecipes(inspection, marker, replacement);
        return [new(marker * 2352, original, replacement)];
    }

    internal static async Task<HashCalculationResult?> VerifyCandidateAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult baseline, DicJolietNameUpdateResult update, IReadOnlyList<ImageBytePatch> patches,
        CancellationToken token = default)
    {
        if (!HasTargetEvidence(inspection) || baseline.FileLength != inspection.SectorCount * inspection.SectorSize ||
            new FileInfo(imagePath).Length != baseline.FileLength) return null;
        uint wanted = Convert.ToUInt32(inspection.ExpectedImageCrc32, 16);
        var screen = new ImageCrc32Patches(baseline.FileLength, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
        if (screen.Calculate(patches) != wanted) return null;
        string candidate = imagePath + $".{Guid.NewGuid():N}.poweriso-candidate";
        try
        {
            await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                new(update with { Updated = true }, patches), cancellationToken: token);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: token);
            bool Match(string key, string? target) => string.IsNullOrWhiteSpace(target) || hashes.Hashes[key].Equals(target, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != inspection.SectorCount * inspection.SectorSize || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            token.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            return hashes with { FilePath = imagePath };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
