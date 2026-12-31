using System.Buffers.Binary;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One hash-only terminator-policy candidate when rebuilt records exactly fill sectors.</summary>
public sealed partial class DicJolietExactFitRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!current.Updated || current.RecordOrdering is not { } records || current.PathTableOrdering is not { } tables ||
            inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint expectedCrc) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        bool exactFit = false; var versions = new HashSet<bool>();
        using (var stream = File.OpenRead(imagePath))
        {
            byte[]? Read(long lba)
            {
                cancellationToken.ThrowIfCancellationRequested(); long offset = (lba - inspection.BaseLba) * 2352;
                if (offset < 0 || offset + 2352 > stream.Length) return null;
                var frame = new byte[2352]; stream.Position = offset; stream.ReadExactly(frame); return frame;
            }
            static int User(byte[] frame) => frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
            var pending = new Queue<(long Lba, uint Length)>();
            for (long lba = 16; lba < 64; lba++)
            {
                var frame = Read(lba); if (frame is null) return null; int u = User(frame);
                if (u >= 0 && frame[u] == 2 && frame.AsSpan(u + 1, 5).SequenceEqual("CD001"u8))
                { pending.Enqueue((BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(u + 158)), BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(u + 166)))); break; }
            }
            var seen = new HashSet<long>();
            while (pending.TryDequeue(out var directory))
            {
                if (!seen.Add(directory.Lba)) continue;
                if (seen.Count > 100000 || directory.Length is 0 or > 8 * 1024 * 1024) return null;
                for (int sector = 0; sector < (directory.Length + 2047L) / 2048; sector++)
                {
                    var frame = Read(directory.Lba + sector); if (frame is null) return null; int u = User(frame); if (u < 0) return null;
                    for (int p = 0; p < 2048 && frame[u + p] != 0;)
                    {
                        int length = frame[u + p], r = u + p;
                        if (length < 34 || p + length > 2048 || frame[r + 32] + 33 > length) return null;
                        int n = frame[r + 32]; bool special = n == 1 && frame[r + 33] <= 1;
                        if (!special)
                        {
                            if ((frame[r + 25] & 2) != 0)
                                pending.Enqueue((BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(r + 2)), BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(r + 10))));
                            else
                            {
                                if ((n & 1) != 0) return null;
                                versions.Add(System.Text.Encoding.BigEndianUnicode.GetString(frame, r + 33, n).EndsWith(";1", StringComparison.Ordinal));
                            }
                        }
                        exactFit |= p + length == 2048; p += length;
                    }
                }
            }
        }
        if (!exactFit || versions.Count != 1) return null;
        var variation = new JolietNamingVariation(records, tables, versions.Single(),
            JolietNameShortening.Preserve, false, ReserveDirectorySectorTerminator: true);
        var importer = new DicLogImportService();
        var preview = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sourceDirectory, false, variation, cancellationToken);
        if (!preview.Update.Updated || preview.Patches.Count == 0) return null;
        var screen = new ImageCrc32Patches(new FileInfo(imagePath).Length, Convert.ToUInt32(baseline.Hashes["CRC32"], 16));
        if (screen.Calculate(preview.Patches) != expectedCrc)
            return await TryNativeTableCompositionAsync(inspection, imagePath, matches, sourceDirectory, current,
                baseline, versions.Single(), progress, cancellationToken);
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".exact-fit-candidate";
        try
        {
            await importer.MaterializeJolietPreviewAsync(imagePath, candidate, preview, cancellationToken: cancellationToken);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            bool Match(string algorithm, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[algorithm].Equals(wanted, StringComparison.OrdinalIgnoreCase);
            if (!Match("CRC32", inspection.ExpectedImageCrc32) || !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET: Reserved a sector terminator at exact-fit record boundaries; every supplied target hash matches.");
            return hashes;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}
