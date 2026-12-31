using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

/// <summary>Bounded, hash-verified canonical terminators in unused descriptor padding.</summary>
public sealed class DicDescriptorPaddingRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested(); string? candidate = null;
        bool Valid(string? s, int n) => string.IsNullOrWhiteSpace(s) || Regex.IsMatch(s, "^[0-9A-Fa-f]{" + n + "}$");
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.ImageKind != SkeletonImageKind.Raw2352 ||
            inspection.BaseLba != 0 || inspection.SectorSize != 2352 || inspection.SectorCount is < 32 or > 450000 ||
            inspection.DicHfsPartitions is { Count: > 0 } || inspection.DonorRequirements?.Any(d => d.BlocksResurrection) == true ||
            !File.Exists(imagePath) || baseline.FileLength != inspection.SectorCount * 2352 || new FileInfo(imagePath).Length != baseline.FileLength ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            !Valid(inspection.ExpectedImageMd5, 32) || !Valid(inspection.ExpectedImageSha1, 40) ||
            !baseline.Hashes.TryGetValue("CRC32", out string? text) || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial)) return null;
        try
        {
            var active = inspection with { SkeletonPath = imagePath, MaterializedSkeletonPath = null };
            var known = DicLogImportService.ReadFillEvidence(active, cancellationToken);
            using var input = File.OpenRead(imagePath);
            byte[] Read(long lba) { var b = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(b); return b; }
            byte[] first = Read(16); int user = CanonicalUser(first, 16); if (user < 0) return null;
            byte[] pvd = first.AsSpan(user, 2048).ToArray();
            if (pvd[0] != 1 || !pvd.AsSpan(1, 5).SequenceEqual("CD001"u8) || pvd[6] != 1 ||
                BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(132)) != BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(136)) ||
                !known.TryGetValue(16, out var capture) || Enumerable.Range(0, 2048).Any(n => !capture.Known[n] || capture.Data[n] != pvd[n])) return null;
            long table = new[] { BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(140)), BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(144)),
                BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(148)), BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(152)) }
                .Where(l => l > 0).Select(l => (long)l).DefaultIfEmpty(-1).Min();
            if (table <= 17 || table >= inspection.SectorCount) return null;
            long terminal = -1;
            for (long lba = 16; lba < Math.Min(table, 80); lba++)
            {
                byte[] frame = Read(lba); int u = CanonicalUser(frame, lba);
                if (u < 0 || !frame.AsSpan(u + 1, 5).SequenceEqual("CD001"u8) || frame[u + 6] != 1) return null;
                if (frame[u] == 255) { terminal = lba; break; }
                if (frame[u] > 3) return null;
            }
            if (terminal < 0 || table - terminal is < 2 or > 9) return null;
            var payload = new byte[2048]; payload[0] = 255; "CD001"u8.CopyTo(payload.AsSpan(1)); payload[6] = 1;
            byte[] ending = Read(terminal); int eu = CanonicalUser(ending, terminal);
            if (eu < 0 || !ending.AsSpan(eu, 2048).SequenceEqual(payload)) return null;
            var primary = DicLogImportService.ReadFilesystemProtection(active, cancellationToken);
            var errorCaptures = (inspection.CompanionPaths ?? []).Where(p => p.EndsWith("_mainError.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
                .SelectMany(p => DicRawErrorRecoveryService.ReadCaptures(p, cancellationToken).Keys).ToHashSet();
            var cells = new HashSet<long>(); var single = new List<ImageBytePatch>();
            for (long lba = terminal + 1; lba < table; lba++)
            {
                cancellationToken.ThrowIfCancellationRequested(); byte[] before = Read(lba); int u = CanonicalUser(before, lba);
                if (u < 0 || before.AsSpan(u, 2048).IndexOfAnyExcept((byte)0) >= 0 || errorCaptures.Contains(lba) ||
                    inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true || inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true ||
                    inspection.NoEdcLbas?.Contains(lba) == true || inspection.DicBlockIndicatorLbas.Contains(lba) || inspection.DicMode1ReservedOverrides.ContainsKey(lba) ||
                    inspection.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) == true) continue;
                byte[] after = before.ToArray(); payload.CopyTo(after, u); SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
                var patch = new ImageBytePatch(lba * 2352, before, after); cells.Add(lba);
                if (DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active, patch, cells, primary, known)) single.Add(patch);
            }
            input.Dispose(); if (single.Count == 0) return null;
            var choices = Enumerable.Range(1, (1 << single.Count) - 1)
                .Select(mask => (IReadOnlyList<ImageBytePatch>)single.Where((_, n) => (mask & (1 << n)) != 0).ToArray());
            var screen = new ImageCrc32Patches(baseline.FileLength, initial); string nativeStamp = Stamp(known);
            foreach (var patches in choices)
            {
                cancellationToken.ThrowIfCancellationRequested(); if (screen.Calculate(patches) != wanted) continue;
                progress?.Report("DESCRIPTOR PADDING: Testing repeated canonical ISO terminators; captured metadata and file bytes are retained.");
                candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".descriptor-padding-candidate";
                await new DicLogImportService().MaterializeJolietPreviewAsync(imagePath, candidate,
                    new(new(true, 0, 0, 0, "Repeated canonical volume descriptor terminators", []), patches), cancellationToken: cancellationToken);
                var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
                bool Match(string name, string? value) => string.IsNullOrWhiteSpace(value) || hashes.Hashes[name].Equals(value, StringComparison.OrdinalIgnoreCase);
                if (hashes.FileLength != baseline.FileLength || !Match("CRC32", active.ExpectedImageCrc32) || !Match("MD5", active.ExpectedImageMd5) || !Match("SHA-1", active.ExpectedImageSha1))
                { File.Delete(candidate); candidate = null; continue; }
                if (nativeStamp != Stamp(DicLogImportService.ReadFillEvidence(active, cancellationToken))) return null;
                using (var check = File.OpenRead(imagePath)) foreach (var patch in patches)
                { var current = new byte[2352]; check.Position = patch.Offset; check.ReadExactly(current); if (!current.AsSpan().SequenceEqual(patch.Original)) return null; }
                cancellationToken.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true); candidate = null;
                progress?.Report("DESCRIPTOR PADDING MATCHED: repeated canonical ISO terminators; size and every supplied target hash match.");
                return hashes with { FilePath = imagePath };
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException or OverflowException)
        { progress?.Report("DESCRIPTOR PADDING declined: " + error.Message); return null; }
        finally { if (candidate is not null && File.Exists(candidate)) File.Delete(candidate); }
    }

    private static int CanonicalUser(byte[] frame, long lba)
    {
        int user = frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
        if (user < 0) return -1; var header = new byte[2352]; CdRawSectorCodec.InitializeSector(header, lba, frame[15]);
        if (!header.AsSpan(0, 16).SequenceEqual(frame.AsSpan(0, 16)) || user == 16 && frame.AsSpan(2068, 8).IndexOfAnyExcept((byte)0) >= 0 ||
            user == 24 && !frame.AsSpan(16, 4).SequenceEqual(frame.AsSpan(20, 4))) return -1;
        var check = frame.ToArray(); SkeletonResurrectionService.RebuildForm1ProtectionFields(check);
        return check.AsSpan().SequenceEqual(frame) ? user : -1;
    }
    private static string Stamp(IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> known)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var p in known.OrderBy(p => p.Key)) { hash.AppendData(BitConverter.GetBytes(p.Key)); hash.AppendData(p.Value.Data); hash.AppendData(p.Value.Known.Select(v => v ? (byte)1 : (byte)0).ToArray()); }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
