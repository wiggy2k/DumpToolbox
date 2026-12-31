using System.Globalization;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

/// <summary>One log-selected stale-body Mode 1 tail candidate, accepted only by complete target hashes.</summary>
public sealed class DicRepeatedAddressTailRecoveryService
{
    private sealed record Row(long Physical, long Logged, byte[] Address, int Mode, bool Error, bool Clean);
    private static readonly Regex SectorLine = new(
        @"^LBA\[(\d+),[^\]]{1,64}\],\s*MSF\[([0-9A-Fa-f]{2}):([0-9A-Fa-f]{2}):([0-9A-Fa-f]{2})\],\s*mode ([0-9])(.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            baseline.FileLength != inspection.SectorCount * 2352 || !baseline.Hashes.ContainsKey("CRC32")) return null;
        var patches = Preview(inspection, imagePath, cancellationToken);
        if (patches.Count == 0) return null;
        var verified = await DicPowerIsoRecoveryService.VerifyCandidateAsync(inspection, imagePath, baseline,
            new(true, 0, 0, 0, "native repeated-address Mode 1 tail with stale preceding protection fields", []),
            patches, cancellationToken);
        if (verified is not null)
            progress?.Report($"DIC REPEATED ADDRESS TAIL: Recreated {patches.Count} logged erroneous Mode 1 sector(s) from equal cooked payloads and the preceding computed sector body; size and every supplied target hash match.");
        return verified;
    }

    internal static IReadOnlyList<ImageBytePatch> Preview(SkeletonInspectionResult inspection, string imagePath,
        CancellationToken token = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize != 2352 || inspection.SectorCount < 3 || inspection.SectorCount > long.MaxValue / 2352 ||
            new FileInfo(imagePath).Length != inspection.SectorCount * 2352) return [];
        var logs = (inspection.CompanionPaths ?? []).Where(p => Path.GetExtension(p).Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(p).Contains("EccEdc", StringComparison.OrdinalIgnoreCase) && File.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (logs.Length != 1) return [];
        var rows = new Queue<Row>(); long count = 0;
        foreach (string input in File.ReadLines(logs[0]))
        {
            token.ThrowIfCancellationRequested(); string line = input.TrimStart();
            if (!line.StartsWith("LBA[", StringComparison.Ordinal)) continue;
            if (line.Length > 4096) return [];
            var match = SectorLine.Match(line);
            if (!match.Success || !long.TryParse(match.Groups[1].Value, out long logged)) return [];
            byte[] address = [Convert.ToByte(match.Groups[2].Value, 16), Convert.ToByte(match.Groups[3].Value, 16), Convert.ToByte(match.Groups[4].Value, 16)];
            if (!ValidAddress(address, logged)) return [];
            string suffix = match.Groups[6].Value.Trim();
            rows.Enqueue(new(count++, logged, address, match.Groups[5].Value[0] - '0',
                suffix.Contains("User data vs. ecc/edc doesn't match", StringComparison.OrdinalIgnoreCase), suffix.Length == 0));
            if (rows.Count > 34) rows.Dequeue();
            if (count > inspection.SectorCount) return [];
        }
        if (count != inspection.SectorCount || rows.Count < 3) return [];
        var last = rows.Last();
        var tail = rows.Reverse().TakeWhile(r => r.Mode == 1 && r.Error && r.Logged == last.Logged && r.Address.AsSpan().SequenceEqual(last.Address)).Reverse().ToArray();
        if (tail.Length is < 2 or > 32 || tail[0].Physical != tail[0].Logged || tail[^1].Physical != count - 1) return [];
        var anchor = rows.SingleOrDefault(r => r.Physical == tail[0].Physical - 1);
        if (anchor is null || anchor.Mode != 1 || !anchor.Clean || anchor.Logged != anchor.Physical) return [];

        using var stream = File.OpenRead(imagePath);
        byte[] Read(long lba) { var frame = new byte[2352]; stream.Position = lba * 2352; stream.ReadExactly(frame); return frame; }
        var beforeAnchor = Read(anchor.Physical);
        if (beforeAnchor[15] != 1) return [];
        var computed = new byte[2352]; CdRawSectorCodec.InitializeSector(computed, anchor.Physical, 1);
        beforeAnchor.AsSpan(16, 2048).CopyTo(computed.AsSpan(16));
        SkeletonResurrectionService.RebuildForm1ProtectionFields(computed);
        if (!computed.AsSpan().SequenceEqual(beforeAnchor)) return [];
        var patches = new List<ImageBytePatch>();
        foreach (var row in tail)
        {
            token.ThrowIfCancellationRequested(); var before = Read(row.Physical);
            if (before[15] != 1 || !before.AsSpan(0, 12).SequenceEqual(CdRawSectorCodec.SyncPattern) ||
                !before.AsSpan(16, 2048).SequenceEqual(computed.AsSpan(16, 2048))) return [];
            var replacement = computed.ToArray(); row.Address.CopyTo(replacement, 12);
            if (inspection.DicExactRawSectorOverrides?.TryGetValue(row.Physical, out var exact) == true && !exact.AsSpan().SequenceEqual(replacement)) return [];
            patches.Add(new(row.Physical * 2352, before, replacement));
        }
        return patches.Any(p => !p.Original.AsSpan().SequenceEqual(p.Replacement)) ? patches : [];
    }

    private static bool ValidAddress(byte[] address, long logged)
    {
        static int Bcd(byte value) => (value >> 4) <= 9 && (value & 15) <= 9 ? (value >> 4) * 10 + (value & 15) : -1;
        int minute = Bcd(address[0]), second = Bcd(address[1]), frame = Bcd(address[2]);
        return minute >= 0 && second is >= 0 and < 60 && frame is >= 0 and < 75 &&
            (minute * 60L + second) * 75 + frame - 150 == logged;
    }
}
