using System.Buffers.Binary;
using System.Globalization;

namespace DumpToolbox.Core;

/// <summary>Hash-selected reproduction of a sector-crossing path-table writer error.</summary>
public sealed class DicPathTableOverflowRecoveryService
{
    internal static IReadOnlyList<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)> Preview(
        SkeletonInspectionResult inspection, string imagePath, CancellationToken token = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize is not (2048 or 2352) || inspection.DicHfsPartitions is { Count: > 0 }) return [];
        using var input = File.OpenRead(imagePath);
        if (input.Length != inspection.SectorCount * inspection.SectorSize) return [];
        byte[]? Read(long lba)
        {
            token.ThrowIfCancellationRequested();
            if (lba < 0 || lba >= inspection.SectorCount) return null;
            var frame = new byte[inspection.SectorSize]; input.Position = lba * frame.Length; input.ReadExactly(frame); return frame;
        }
        var native = Read(16); if (native is null) return [];
        int user = User(native);
        if (user < 0 || native[user] != 1 || native[user + 6] != 1 || !native.AsSpan(user + 1, 5).SequenceEqual("CD001"u8)) return [];
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(native.AsSpan(user + 132));
        if (size < 10 || size > 1024 * 1024 || size != BinaryPrimitives.ReadUInt32BigEndian(native.AsSpan(user + 136))) return [];
        var copies = new[]
        {
            (Lba: BinaryPrimitives.ReadUInt32LittleEndian(native.AsSpan(user + 140)), Big: false),
            (Lba: BinaryPrimitives.ReadUInt32LittleEndian(native.AsSpan(user + 144)), Big: false),
            (Lba: BinaryPrimitives.ReadUInt32BigEndian(native.AsSpan(user + 148)), Big: true),
            (Lba: BinaryPrimitives.ReadUInt32BigEndian(native.AsSpan(user + 152)), Big: true)
        }.Where(c => c.Lba > 0).Distinct().ToArray();
        if (!copies.Any(c => c.Big) || !copies.Any(c => !c.Big)) return [];
        var evidence = DicLogImportService.ReadFillEvidence(inspection, token);
        var errors = (inspection.CompanionPaths ?? []).Where(p => p.EndsWith("_mainError.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
            .SelectMany(p => DicRawErrorRecoveryService.ReadCaptures(p, token).Keys).ToHashSet();
        var byCopy = new List<(bool Big, IReadOnlyList<ImageBytePatch> Patches)>();
        List<(uint Extent, ushort Parent, string Name)>? semantic = null;
        foreach (var copy in copies)
        {
            int sectors = checked((int)((size + 2047) / 2048));
            if (copy.Lba + sectors > inspection.SectorCount) return [];
            var bytes = new byte[sectors * 2048]; var frames = new List<byte[]>();
            for (int n = 0; n < sectors; n++)
            {
                var frame = Read(copy.Lba + n); if (frame is null || User(frame) < 0) return [];
                frames.Add(frame); frame.AsSpan(User(frame), 2048).CopyTo(bytes.AsSpan(n * 2048));
            }
            var records = new List<(uint Extent, ushort Parent, string Name)>();
            var changed = bytes.ToArray();
            for (int at = 0; at < size;)
            {
                token.ThrowIfCancellationRequested(); int names = bytes[at], length = 8 + names + (names & 1);
                if (names == 0 || at + length > size || bytes[at + 1] != 0 || records.Count >= 32768) return [];
                uint extent = copy.Big ? BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at + 2)) : BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 2));
                ushort parent = copy.Big ? BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 6)) : BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 6));
                if (extent >= inspection.SectorCount || parent == 0) return [];
                records.Add((extent, parent, Convert.ToHexString(bytes.AsSpan(at + 8, names))));
                int written = 2048 - at % 2048;
                if (length > written)
                {
                    int remaining = length - written; var record = bytes.AsSpan(at, length).ToArray();
                    // The candidate writer confused bytes remaining with bytes
                    // already written. Unused record-buffer bytes were spaces.
                    for (int n = 0; n < remaining; n++)
                        changed[at + written + n] = remaining + n < record.Length ? record[remaining + n] : (byte)0x20;
                }
                at += length;
            }
            if (records.Any(r => r.Parent > records.Count)) return [];
            if (semantic is not null && !semantic.SequenceEqual(records)) return [];
            semantic ??= records;
            var patches = new List<ImageBytePatch>();
            for (int n = 0; n < sectors; n++)
            {
                if (bytes.AsSpan(n * 2048, 2048).SequenceEqual(changed.AsSpan(n * 2048, 2048))) continue;
                long lba = copy.Lba + n;
                if (inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                    inspection.DicExactZeroSectorLbas?.Contains(lba) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                    inspection.DicLoggedFill55ExceptHeaderLbas?.Contains(lba) == true || inspection.DicUnresolvedEccEdcMismatchLbas?.Contains(lba) == true ||
                    inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true || inspection.NoEdcLbas?.Contains(lba) == true ||
                    inspection.DicBlockIndicatorLbas.Contains(lba) || inspection.DicMode1ReservedOverrides.ContainsKey(lba) || errors.Contains(lba)) { patches.Clear(); break; }
                if (inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 && (e.Extents is { Count: > 0 }
                    ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.DataLength + 2047) / 2048)
                    : lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048))) { patches.Clear(); break; }
                var before = frames[n]; var after = before.ToArray(); int offset = User(after);
                changed.AsSpan(n * 2048, 2048).CopyTo(after.AsSpan(offset));
                if (evidence.TryGetValue(lba, out var known) && Enumerable.Range(0, 2048).Any(p => known.Known[p] && known.Data[p] != after[offset + p])) { patches.Clear(); break; }
                if (after.Length == 2352) SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
                patches.Add(new(lba * inspection.SectorSize, before, after));
            }
            if (patches.Count is > 0 and <= 32) byCopy.Add((copy.Big, patches));
        }
        return new[] { ("big-endian", (bool?)true), ("little-endian", (bool?)false), ("both", (bool?)null) }
            .Select(model => (Pattern: "remaining-count path-table overflow, " + model.Item1 + " copies",
                Patches: (IReadOnlyList<ImageBytePatch>)byCopy.Where(c => model.Item2 is null || c.Big == model.Item2).SelectMany(c => c.Patches).OrderBy(p => p.Offset).ToArray()))
            .Where(model => model.Patches.Count is > 0 and <= 32).ToArray();
    }

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (baseline.FileLength != inspection.SectorCount * inspection.SectorSize ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint wanted) ||
            !uint.TryParse(baseline.Hashes.GetValueOrDefault("CRC32"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint current) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        var screen = new ImageCrc32Patches(baseline.FileLength, current);
        foreach (var model in Preview(inspection, imagePath, token))
        {
            if (screen.Calculate(model.Patches) != wanted) continue;
            progress?.Report("PATH TABLE OVERFLOW: Testing " + model.Pattern + "; checking every supplied target hash.");
            var update = new DicJolietNameUpdateResult(true, 0, 0, 0, model.Pattern, []);
            var verified = await DicPowerIsoRecoveryService.VerifyCandidateAsync(inspection, imagePath, baseline, update, model.Patches, token);
            if (verified is not null)
            {
                progress?.Report("PATH TABLE OVERFLOW MATCHED: Size and every supplied target hash match. This reproduces a writer error, not a valid path-table default.");
                return verified;
            }
        }
        return null;
    }
    static int User(byte[] frame) => frame.Length == 2048 ? 0 : frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
}
