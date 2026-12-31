using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

public sealed partial class DicPostVolumeReplayRecoveryService
{
    internal int PhysicalWindowScreens { get; private set; }
    internal int PhysicalWindowDistinctCrcCandidates { get; private set; }
    internal int PhysicalWindowMaterializations { get; private set; }

    /// <summary>Bounded whole-file-block fallback selected by physical proximity,
    /// rather than the number of files following a source block.</summary>
    public async Task<HashCalculationResult?> TryRecoverPhysicalWindowAsync(SkeletonInspectionResult inspection,
        string imagePath, IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PhysicalWindowScreens = PhysicalWindowDistinctCrcCandidates = PhysicalWindowMaterializations = 0;
        bool Valid(string? s, int n) => string.IsNullOrWhiteSpace(s) || Regex.IsMatch(s, "^[0-9A-Fa-f]{" + n + "}$");
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.ImageKind != SkeletonImageKind.Raw2352 ||
            inspection.BaseLba != 0 || inspection.SectorSize != 2352 || inspection.SectorCount < 34 ||
            inspection.DicHfsPartitions is { Count: > 0 } || inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            !Directory.Exists(sourceDirectory) || !File.Exists(imagePath) || baseline.FileLength != inspection.SectorCount * 2352 ||
            new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !Valid(inspection.ExpectedImageMd5, 32) || !Valid(inspection.ExpectedImageSha1, 40) ||
            !baseline.Hashes.TryGetValue("CRC32", out string? crc) ||
            !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial)) return null;
        var heldSources = new List<FileStream>();
        try
        {
            string root = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!WindowPathHasNoLinks(sourceDirectory)) return null;
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            using var input = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] Read(long lba) { var b = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(b); return b; }
            byte[] descriptor = Read(16); int pvdUser = WindowCanonicalUser(descriptor, 16);
            if (pvdUser < 0) return null;
            byte[] pvd = descriptor.AsSpan(pvdUser, 2048).ToArray();
            if (pvd[0] != 1 || !pvd.AsSpan(1, 5).SequenceEqual("CD001"u8) || pvd[6] != 1) return null;
            uint volume = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(80));
            // One ordinary replay block followed by 150 canonical empty Mode 1
            // sectors is a separate bounded layout, not a writer/buffer prediction.
            bool mode1Boundary = descriptor[15] == 1 && volume + 151L == inspection.SectorCount;
            bool bridgePair = volume + 2L == inspection.SectorCount &&
                Encoding.ASCII.GetString(pvd, 8, 32).TrimEnd(' ', '\0') == "CD-RTOS CD-BRIDGE";
            if (volume < 32 || volume != BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(84)) || !mode1Boundary && !bridgePair) return null;
            var known = DicLogImportService.ReadFillEvidence(active, cancellationToken);
            if (!known.TryGetValue(16, out var logged) || logged.Data.Length < 2048 || logged.Known.Length < 2048 ||
                Enumerable.Range(0, 2048).Any(n => !logged.Known[n] || logged.Data[n] != pvd[n])) return null;
            var protection = DicLogImportService.ReadFilesystemProtection(active, cancellationToken);
            var files = active.Entries.Where(e => !e.IsSpecial && e.DataLength > 0).ToArray();
            if (files.Length == 0 || WindowRecipeConflict(active, volume)) return null;
            if (mode1Boundary)
                for (long lba = volume; lba < active.SectorCount; lba++)
                {
                    cancellationToken.ThrowIfCancellationRequested(); byte[] tail = Read(lba);
                    if (WindowCanonicalUser(tail, lba) != 16 || tail.AsSpan(16, 2048).IndexOfAnyExcept((byte)0) >= 0 ||
                        WindowRecipeConflict(active, lba) || protection.Contains(lba) || files.Any(e => WindowOccupies(e, lba))) return null;
                }
            byte[] original = Read(volume); int user = WindowCanonicalUser(original, volume);
            if (user < 0 || original.AsSpan(user, 2048).IndexOfAnyExcept((byte)0) >= 0) return null;
            var screen = new ImageCrc32Patches(baseline.FileLength, initial);
            var candidates = new List<(long Source, string Name, int RunLength, IReadOnlyList<ImageBytePatch> Patches)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // A locality budget of 512 source sectors per output block, not a
            // claimed mastering buffer size. Pairs are contiguous in ONE file.
            for (int runLength = 1; runLength <= (mode1Boundary ? 1 : 2); runLength++)
            {
                var originals = new byte[runLength][]; var users = new int[runLength];
                var window = new HashSet<long>(); bool eligible = true;
                for (int n = 0; n < runLength; n++)
                {
                    long lba = volume + n; originals[n] = Read(lba); users[n] = WindowCanonicalUser(originals[n], lba);
                    if (users[n] < 0 || WindowRecipeConflict(active, lba) || protection.Contains(lba) || files.Any(e => WindowOccupies(e, lba)) ||
                        originals[n].AsSpan(users[n], 2048).IndexOfAnyExcept((byte)0) >= 0)
                    { eligible = false; break; }
                    window.Add(lba);
                }
                if (!eligible) continue;
                for (long source = Math.Max(16, volume - 512L * runLength); source + runLength <= volume; source++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Enumerable.Range(0, runLength).Any(n => protection.Contains(source + n))) continue;
                    var owners = files.Where(e => Enumerable.Range(0, runLength).Any(n => WindowOccupies(e, source + n))).ToArray();
                    if (owners.Length != 1) continue;
                    var e = owners[0];
                    if (!e.CanRestore || e.ContainsMode2Form2 || e.Extents is { Count: > 1 } ||
                        e.Extents is { Count: 1 } xs && (xs[0].ExtentLba != e.ExtentLba || xs[0].DataLength != e.DataLength) ||
                        e.PhysicalSectorCount > 0 && e.PhysicalSectorCount != (e.DataLength + 2047L) / 2048 ||
                        source < e.ExtentLba || (source - e.ExtentLba) * 2048 + 2048 * runLength > e.DataLength ||
                        e.ExtentLba + (e.DataLength + 2047L) / 2048 > volume ||
                        !matches.TryGetValue(e.Path, out var m) || m.Entry.ExtentLba != e.ExtentLba || m.Entry.DataLength != e.DataLength ||
                        m.IsXa || m.GeneratedPayload is not null || m.SourceImageLba is not null || m.SourceImageExtents is { Count: > 0 } ||
                        m.CatalogueSource is not null || m.SourceZeroPaddingBytes != 0 || !File.Exists(m.SourcePath) ||
                        !Path.GetFullPath(m.SourcePath).StartsWith(root, StringComparison.OrdinalIgnoreCase) || !WindowPathHasNoLinks(m.SourcePath)) continue;
                    var sourceFile = new FileStream(m.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    bool retain = false;
                    try
                    {
                        if (sourceFile.Length != e.DataLength) continue;
                        sourceFile.Position = (source - e.ExtentLba) * 2048;
                        byte[] bytes = new byte[2048 * runLength]; sourceFile.ReadExactly(bytes);
                        if (bytes.AsSpan().IndexOfAnyExcept((byte)0) < 0) continue;
                        var patches = new List<ImageBytePatch>(); bool safe = true;
                        for (int n = 0; n < runLength; n++)
                        {
                            byte[] sourceFrame = Read(source + n); int sourceUser = DicJolietPathTableOrderingRecoveryService.PayloadOffset(sourceFrame);
                            if (sourceUser < 0 || !sourceFrame.AsSpan(sourceUser, 2048).SequenceEqual(bytes.AsSpan(n * 2048, 2048)))
                            { safe = false; break; }
                            byte[] after = originals[n].ToArray(); bytes.AsSpan(n * 2048, 2048).CopyTo(after.AsSpan(users[n]));
                            SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
                            var patch = new ImageBytePatch((volume + n) * 2352L, originals[n], after);
                            if (!DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, patch, window, protection, known))
                            { safe = false; break; }
                            if (!after.AsSpan().SequenceEqual(originals[n])) patches.Add(patch);
                        }
                        if (!safe || patches.Count == 0 || !seen.Add(DicCombinedMetadata.CandidateFingerprint(patches))) continue;
                        PhysicalWindowScreens++;
                        if (screen.Calculate(patches) != wanted) continue;
                        candidates.Add((source, m.SourceRelativePath ?? e.Path, runLength, patches));
                        heldSources.Add(sourceFile); retain = true;
                        if (candidates.Count > 4) return null;
                    }
                    finally { if (!retain) sourceFile.Dispose(); }
                }
            }
            PhysicalWindowDistinctCrcCandidates = candidates.Count;
            if (candidates.Count == 0) return null;
            input.Dispose();
            progress?.Report($"POST-VOLUME WINDOW: {PhysicalWindowScreens} distinct ordinary block runs in bounded 512/1,024-sector source windows yielded {candidates.Count} CRC candidate(s); checking every supplied target hash.");
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested(); PhysicalWindowMaterializations++;
                var result = await DicPowerIsoRecoveryService.VerifyCandidateAsync(active, imagePath, baseline,
                    new(true, 0, 0, 0, "Bounded physical-window ordinary-block post-volume replay", []), candidate.Patches, cancellationToken);
                if (result is null) continue;
                progress?.Report($"POST-VOLUME WINDOW: Restored {candidate.RunLength} contiguous post-volume block(s) from ordinary source {candidate.Name}, LBA {candidate.Source}; size and every supplied target hash match. Source position was selected by hashes, not predicted as a mastering offset.");
                return result;
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("POST-VOLUME WINDOW: Candidate declined: " + error.Message); return null; }
        finally { foreach (var source in heldSources) source.Dispose(); }
    }

    private static bool WindowOccupies(SkeletonContentEntry e, long lba) => e.Extents is { Count: > 0 }
        ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047L) / 2048)
        : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047L) / 2048;

    private static bool WindowRecipeConflict(SkeletonInspectionResult i, long lba) =>
        i.DicExactMainInfoLbas?.Contains(lba) == true || i.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
        i.DicExactZeroSectorLbas?.Contains(lba) == true || i.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
        i.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) == true || i.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true ||
        i.DicMode2Form1QFaultLbas?.Contains(lba) == true || i.NoEdcLbas?.Contains(lba) == true ||
        i.DicBlockIndicatorLbas.Contains(lba) || i.DicMode1ReservedOverrides.ContainsKey(lba);

    private static bool WindowPathHasNoLinks(string path)
    {
        for (FileSystemInfo? n = File.Exists(path) ? new FileInfo(path) : new DirectoryInfo(path); n is not null;
             n = n is FileInfo f ? f.Directory : ((DirectoryInfo)n).Parent)
            if ((n.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private static int WindowCanonicalUser(byte[] frame, long lba)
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
