using System.Buffers.Binary;

namespace DumpToolbox.Core;

/// <summary>Operation-local candidate policy; ordinary synthesis keeps its existing defaults.</summary>
internal sealed class DicJolietZeroSystemUseScope : IDisposable
{
    private static readonly AsyncLocal<int?> SelectedLength = new();
    private readonly int? previous;
    internal static bool IsActive => SelectedLength.Value is not null;
    internal DicJolietZeroSystemUseScope(int length)
    {
        if (length is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(length));
        previous = SelectedLength.Value; SelectedLength.Value = length;
    }
    internal static bool Retains(byte[]? bytes) => SelectedLength.Value is int length &&
        bytes is not null && bytes.Length == length && bytes.AsSpan().IndexOfAnyExcept((byte)0) < 0;
    public void Dispose() => SelectedLength.Value = previous;
}

/// <summary>One native-geometry-selected padding candidate, accepted only by complete target hashes.</summary>
public sealed class DicJolietZeroSystemUseRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        string imagePath, IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources,
        DicJolietNameUpdateResult current, HashCalculationResult baseline,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (DicJolietZeroSystemUseScope.IsActive || inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            inspection.BaseLba != 0 || inspection.SectorSize is not (2048 or 2352) || !current.Updated ||
            !Directory.Exists(sources) || baseline.FileLength != inspection.SectorCount * inspection.SectorSize ||
            !uint.TryParse(inspection.ExpectedImageCrc32, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !HasUniformSixByteRootPadding(inspection, cancellationToken)) return null;

        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".zero-system-use-candidate";
        try
        {
            using var policy = new DicJolietZeroSystemUseScope(6);
            var importer = new DicLogImportService();
            var preview = await importer.PreviewMatchedJolietNamesAsync(inspection, matches, sources, false, cancellationToken);
            if (!preview.Update.Updated || preview.Patches.Count is 0 or > 256) return null;
            progress?.Report("JOLIET ZERO SYSTEM USE: Native primary record geometry supports six zero padding bytes; testing one temporary supplementary-padding candidate.");
            await importer.MaterializeJolietPreviewAsync(imagePath, candidate, preview, cancellationToken: cancellationToken);
            var hasher = new HashCalculationService();
            var actual = await hasher.CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            if (!Matches(actual, inspection))
            {
                // Scope flows through the existing bounded namespace stages. Its active
                // guard prevents this padding stage from recursively creating candidates.
                await new DicRebuildRecoveryService().TryRecoverAsync(inspection,
                    new(candidate, matches.Count, 0, actual.FileLength), matches, sources,
                    preview.Update, false, actual, progress, cancellationToken: cancellationToken);
                actual = await hasher.CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            }
            if (!Matches(actual, inspection)) return null;
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET ZERO SYSTEM USE: Padding and bounded namespace recovery match size and every supplied target hash.");
            return actual with { FilePath = Path.GetFullPath(imagePath) };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    private static bool Matches(HashCalculationResult hash, SkeletonInspectionResult inspection) =>
        hash.FileLength == inspection.SectorCount * inspection.SectorSize &&
        DicTargetVerification.MatchesHashes(inspection, hash);

    internal static bool HasUniformSixByteRootPadding(SkeletonInspectionResult inspection, CancellationToken token)
    {
        using var input = File.OpenRead(inspection.EffectiveSkeletonPath);
        byte[]? Read(long lba)
        {
            token.ThrowIfCancellationRequested(); long offset = lba * inspection.SectorSize;
            if (lba < 0 || offset + inspection.SectorSize > input.Length) return null;
            var sector = new byte[inspection.SectorSize]; input.Position = offset; input.ReadExactly(sector);
            int user = sector.Length == 2048 ? 0 : (sector[15] & 3) == 2 ? 24 : 16;
            return sector.AsSpan(user, 2048).ToArray();
        }
        byte[]? primary = null;
        for (long lba = 16; lba < 64; lba++)
        {
            var b = Read(lba); if (b is null) break;
            if (b[0] == 1 && b.AsSpan(1, 5).SequenceEqual("CD001"u8)) { primary = b; break; }
        }
        if (primary is null) return false;
        long root = BinaryPrimitives.ReadUInt32LittleEndian(primary.AsSpan(158));
        long bytes = BinaryPrimitives.ReadUInt32LittleEndian(primary.AsSpan(166));
        if (bytes is <= 0 or > 8 * 1024 * 1024 || root + (bytes + 2047) / 2048 > inspection.SectorCount) return false;
        int records = 0;
        for (long sector = 0; sector < (bytes + 2047) / 2048; sector++)
        {
            var b = Read(root + sector); if (b is null) return false;
            for (int p = 0; p < Math.Min(2048, bytes - sector * 2048);)
            {
                int length = b[p]; if (length == 0) break;
                if (length < 34 || p + length > 2048) return false;
                int name = b[p + 32], used = 33 + name + (name % 2 == 0 ? 1 : 0);
                if (name == 0 || length - used != 6 || b.AsSpan(p + used, 6).IndexOfAnyExcept((byte)0) >= 0) return false;
                records++; p += length;
            }
        }
        return records >= 4;
    }
}
