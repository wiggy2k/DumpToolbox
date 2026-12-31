using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

/// <summary>A bounded, hash-selected source-prefix fallback for a logged Primo EOF gap.</summary>
public sealed class DicPrimoEofGapRecoveryService
{
    internal int DistinctCrcCandidates { get; private set; }
    internal int MaterializationsAttempted { get; private set; }

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, HashCalculationResult baseline,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DistinctCrcCandidates = MaterializationsAttempted = 0;
        bool Valid(string? value, int count) => string.IsNullOrWhiteSpace(value) || Regex.IsMatch(value, "^[0-9A-Fa-f]{" + count + "}$");
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.ImageKind != SkeletonImageKind.Raw2352 ||
            inspection.BaseLba != 0 || inspection.SectorSize != 2352 || inspection.SectorCount < 4096 ||
            inspection.DicHfsPartitions is { Count: > 0 } || inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            !Directory.Exists(sourceDirectory) || !File.Exists(imagePath) || baseline.FileLength != inspection.SectorCount * 2352 ||
            new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !Valid(inspection.ExpectedImageMd5, 32) || !Valid(inspection.ExpectedImageSha1, 40) ||
            !baseline.Hashes.TryGetValue("CRC32", out string? crc) ||
            !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial)) return null;
        try
        {
            string root = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            using var input = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] Read(long lba) { var b = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(b); return b; }
            byte[] descriptor = Read(16); int pvdUser = CanonicalUserOffset(descriptor, 16);
            if (pvdUser < 0) return null;
            byte[] pvd = descriptor.AsSpan(pvdUser, 2048).ToArray();
            // Enable this rule only for the supported native formatter build.
            if (pvd[0] != 1 || !pvd.AsSpan(1, 5).SequenceEqual("CD001"u8) || pvd[6] != 1 ||
                Encoding.ASCII.GetString(pvd, 574, 128).TrimEnd(' ', '\0') != "PRIMOSDK 1.1.338") return null;
            uint volume = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(80));
            if (volume != BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(84)) || volume > inspection.SectorCount) return null;
            var known = DicLogImportService.ReadFillEvidence(active, cancellationToken);
            if (!known.TryGetValue(16, out var logged) || logged.Data.Length < 2048 || logged.Known.Length < 2048 ||
                Enumerable.Range(0, 2048).Any(n => !logged.Known[n] || logged.Data[n] != pvd[n])) return null;

            var files = inspection.Entries.Where(e => !e.IsSpecial && e.DataLength > 0).ToArray();
            if (files.Length == 0 || files.Any(e => e.Extents is { Count: > 1 } || e.ContainsMode2Form2 ||
                e.Extents is { Count: 1 } extents && (extents[0].ExtentLba != e.ExtentLba || extents[0].DataLength != e.DataLength) ||
                e.PhysicalSectorCount > 0 && e.PhysicalSectorCount != (e.DataLength + 2047L) / 2048)) return null;
            long destination = files.Max(e => (long)e.ExtentLba + (e.DataLength + 2047L) / 2048);
            long source = destination - 4096;
            if (destination != volume - 256L || destination >= inspection.SectorCount || source < 16 ||
                ProtectedRecipe(active, destination)) return null;
            var protection = DicLogImportService.ReadFilesystemProtection(active, cancellationToken);
            if (protection.Contains(destination)) return null;
            var owners = files.Where(e => source >= e.ExtentLba && (source - e.ExtentLba) * 2048 + 2048 <= e.DataLength).ToArray();
            if (owners.Length != 1 || !matches.TryGetValue(owners[0].Path, out var match) || !owners[0].CanRestore ||
                match.Entry.ExtentLba != owners[0].ExtentLba || match.Entry.DataLength != owners[0].DataLength ||
                match.IsXa || match.SourceImageLba is not null || match.SourceImageExtents is { Count: > 0 } ||
                match.GeneratedPayload is not null || match.CatalogueSource is not null || match.SourceZeroPaddingBytes != 0 ||
                !File.Exists(match.SourcePath) || !Path.GetFullPath(match.SourcePath).StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                !NoLinks(match.SourcePath) || !NoLinks(sourceDirectory)) return null;
            using var sourceFile = new FileStream(match.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (sourceFile.Length != owners[0].DataLength) return null;
            sourceFile.Position = (source - owners[0].ExtentLba) * 2048;
            byte[] bytes = new byte[2048]; sourceFile.ReadExactly(bytes);
            byte[] sourceFrame = Read(source); int sourceUser = DicJolietPathTableOrderingRecoveryService.PayloadOffset(sourceFrame);
            byte[] original = Read(destination); int user = CanonicalUserOffset(original, destination);
            if (sourceUser < 0 || user < 0 || !sourceFrame.AsSpan(sourceUser, 2048).SequenceEqual(bytes) ||
                bytes.AsSpan().IndexOfAnyExcept((byte)0) < 0 || original.AsSpan(user, 2048).IndexOfAnyExcept((byte)0) >= 0) return null;

            var screen = new ImageCrc32Patches(baseline.FileLength, initial);
            var candidates = new List<(int Count, ImageBytePatch Patch)>();
            var unique = new HashSet<string>(StringComparer.Ordinal);
            var window = new HashSet<long> { destination };
            for (int count = 1; count <= 2048; count++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] replacement = original.ToArray(); bytes.AsSpan(0, count).CopyTo(replacement.AsSpan(user));
                SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement);
                var patch = new ImageBytePatch(destination * 2352, original, replacement);
                if (!DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, patch, window, protection, known) ||
                    screen.Calculate([patch]) != wanted || !unique.Add(Convert.ToHexString(replacement))) continue;
                candidates.Add((count, patch));
                if (candidates.Count > 4) return null;
            }
            DistinctCrcCandidates = candidates.Count;
            if (candidates.Count == 0) return null;
            // Close the image reader before the verifier's atomic replacement on Windows.
            input.Dispose();
            progress?.Report($"PRIMO EOF GAP: One log-selected 8 MiB source block; 2,048 prefix CRC screens yielded {candidates.Count} distinct candidate(s). Prefix length still requires every supplied target hash.");
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                MaterializationsAttempted++;
                var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline,
                    new(true, 0, 0, 0, "Bounded Primo EOF-gap source-prefix fallback", []), [candidate.Patch], cancellationToken);
                if (result is null) continue;
                progress?.Report($"PRIMO EOF GAP: Recovered a {candidate.Count:N0}-byte source prefix 8 MiB earlier; size and every supplied target hash match. Prefix length was selected by hashes.");
                return result;
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("PRIMO EOF GAP: Candidate declined: " + error.Message); return null; }
    }

    private static bool NoLinks(string path)
    {
        for (FileSystemInfo? node = File.Exists(path) ? new FileInfo(path) : new DirectoryInfo(path); node is not null;
             node = node is FileInfo file ? file.Directory : ((DirectoryInfo)node).Parent)
            if ((node.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private static bool ProtectedRecipe(SkeletonInspectionResult i, long lba) =>
        i.DicExactMainInfoLbas?.Contains(lba) == true || i.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
        i.DicExactZeroSectorLbas?.Contains(lba) == true || i.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
        i.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) == true || i.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true ||
        i.DicMode2Form1QFaultLbas?.Contains(lba) == true || i.NoEdcLbas?.Contains(lba) == true ||
        i.DicBlockIndicatorLbas.Contains(lba) || i.DicMode1ReservedOverrides.ContainsKey(lba);

    private static int CanonicalUserOffset(byte[] frame, long lba)
    {
        int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame);
        if (user < 0 || frame[0] != 0 || frame[11] != 0 || frame.AsSpan(1, 10).IndexOfAnyExcept((byte)255) >= 0 ||
            user == 16 && frame.AsSpan(2068, 8).IndexOfAnyExcept((byte)0) >= 0 ||
            user == 24 && !frame.AsSpan(16, 4).SequenceEqual(frame.AsSpan(20, 4))) return -1;
        long address = lba + 150; byte Bcd(long n) => (byte)((n / 10 << 4) | n % 10);
        if (frame[12] != Bcd(address / 4500) || frame[13] != Bcd(address / 75 % 60) || frame[14] != Bcd(address % 75)) return -1;
        byte[] canonical = frame.ToArray(); SkeletonResurrectionService.RebuildForm1ProtectionFields(canonical);
        return canonical.AsSpan().SequenceEqual(frame) ? user : -1;
    }
}
