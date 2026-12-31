using System.Buffers.Binary;

namespace DumpToolbox.Core;

public sealed partial class DicPostVolumeReplayRecoveryService
{
    /// <summary>Composes captured primary directory lengths with an ordinary-file
    /// runout window. The big-endian length can retain its primary value when a
    /// supplementary directory grows. This is a target-verified fallback.</summary>
    public async Task<HashCalculationResult?> TryRecoverCapturedPrimaryWindowAsync(SkeletonInspectionResult inspection,
        string imagePath, IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
            inspection.BaseLba != 0 || inspection.SectorCount < 182 || inspection.DicHfsPartitions is { Count: > 0 } ||
            !File.Exists(imagePath) || new FileInfo(imagePath).Length != inspection.SectorCount * 2352) return null;
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var known = DicLogImportService.ReadFillEvidence(active, cancellationToken);
            var primary = DicLogImportService.ReadPrimaryFilesystemProtection(active, cancellationToken);
            using var input = File.OpenRead(imagePath);
            byte[] Read(long lba)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (lba < 0 || lba >= inspection.SectorCount) throw new InvalidDataException("Directory outside image.");
                var bytes = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(bytes); return bytes;
            }
            bool Exact(long lba, byte[] frame, int count)
            {
                if (count is < 0 or > 2048 || !known.TryGetValue(lba, out var captured) ||
                    captured.Known.Length < count || captured.Data.Length < count) return false;
                for (int n = 0; n < count; n++)
                    if (!captured.Known[n] || captured.Data[n] != frame[16 + n]) return false;
                return true;
            }
            static uint Le(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at, 4));
            static bool Descriptor(byte[] frame, byte type) => frame[16] == type &&
                frame.AsSpan(17, 5).SequenceEqual("CD001"u8) && frame[22] == 1;
            var pvd = Read(16); var svd = Read(17);
            if (WindowCanonicalUser(pvd, 16) != 16 || WindowCanonicalUser(svd, 17) != 16 ||
                !Descriptor(pvd, 1) || !Descriptor(svd, 2) || !Exact(16, pvd, 2048) || !Exact(17, svd, 2048)) return null;
            long root = Le(pvd, 174), translatedRoot = Le(svd, 174), delta = translatedRoot - root;
            uint tableLba = Le(pvd, 156), size = Le(pvd, 148);
            if (delta is <= 0 or > 256 || size is < 10 or > 2048) return null;
            var table = Read(tableLba);
            if (WindowCanonicalUser(table, tableLba) != 16 || !Exact(tableLba, table, (int)size)) return null;
            var directories = new List<long>();
            for (int p = 0; p < size;)
            {
                int n = table[16 + p], length = 8 + n + (n & 1);
                if (n == 0 || p + length > size) return null;
                directories.Add(Le(table, 18 + p)); p += length;
            }
            if (directories.Count is 0 or > 256 || directories.Distinct().Count() != directories.Count) return null;
            var plans = new List<IReadOnlyList<ImageBytePatch>>(); var seen = new HashSet<string>();
            foreach (int policy in new[] { 1, 2, 3 })
            {
                var patches = new List<ImageBytePatch>();
                foreach (long directory in directories)
                {
                    long mapped = directory + delta; var native = Read(directory); var before = Read(mapped);
                    if (WindowCanonicalUser(native, directory) != 16 || WindowCanonicalUser(before, mapped) != 16 ||
                        native[16] < 34 || before[16] < 34 || !Exact(directory, native, native[16] + 34) ||
                        Le(native, 18) != directory || Le(before, 18) != mapped) return null;
                    var after = before.ToArray(); int np = 0, sp = 0;
                    for (int record = 0; record < 2; record++)
                    {
                        int nl = native[16 + np], sl = before[16 + sp];
                        if (nl < 34 || sl < 34 || np + nl > 2048 || sp + sl > 2048 ||
                            native[48 + np] != 1 || before[48 + sp] != 1 ||
                            native[49 + np] != record || before[49 + sp] != record ||
                            Le(before, 18 + sp) != Le(native, 18 + np) + delta) return null;
                        if ((policy & (1 << record)) != 0)
                        {
                            uint oldLength = Le(native, 26 + np), newLength = Le(before, 26 + sp);
                            if (oldLength > 0 && oldLength % 2048 == 0 && newLength > oldLength &&
                                newLength <= 524288 && newLength % 2048 == 0 &&
                                BinaryPrimitives.ReadUInt32BigEndian(native.AsSpan(30 + np, 4)) == oldLength &&
                                BinaryPrimitives.ReadUInt32BigEndian(before.AsSpan(30 + sp, 4)) == newLength)
                                BinaryPrimitives.WriteUInt32BigEndian(after.AsSpan(30 + sp, 4), oldLength);
                        }
                        np += nl; sp += sl;
                    }
                    if (after.AsSpan().SequenceEqual(before)) continue;
                    SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
                    var patch = new ImageBytePatch(mapped * 2352, before, after);
                    if (!DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, patch,
                            new HashSet<long> { mapped }, primary, known)) return null;
                    patches.Add(patch);
                }
                if (patches.Count > 0 && seen.Add(DicCombinedMetadata.CandidateFingerprint(patches))) plans.Add(patches);
            }
            input.Dispose();
            foreach (var plan in plans)
            {
                var result = await TryRecoverMultiFileWindowCoreAsync(inspection, imagePath, matches, sourceDirectory,
                    baseline, progress, cancellationToken, plan, true);
                if (result is not null) return result;
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or OverflowException or InvalidOperationException)
        { progress?.Report("CAPTURED PRIMARY/RUNOUT: Candidate declined: " + error.Message); return null; }
    }
}
