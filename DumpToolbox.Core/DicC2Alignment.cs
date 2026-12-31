using System.Globalization;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

internal sealed record DicC2Alignment(string Description, long ByteAdjustment, int FirstReadLba, int WindowRadius,
    int DriveByteAdjustment = 0);

internal sealed record DicC2Rewrite(long StartByte, long EndByte, long ByteAdjustment);

internal static class DicC2AlignmentRules
{
    internal static IReadOnlyList<DicC2Rewrite> ReadRewrites(string log, long imageLength)
    {
        var result = new List<DicC2Rewrite>();
        foreach (string line in File.ReadLines(log))
        {
            var match = Regex.Match(line, @"Rewrote\s+\.scm\[(\d+)-(\d+)[^\]]*\]\s+\.c2\[(\d+)-(\d+)", RegexOptions.IgnoreCase);
            if (!match.Success) continue;
            long main = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), mainEnd = long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            long start = long.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture), end = long.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
            if (mainEnd - main != 2351 || end - start != 293 || mainEnd >= imageLength || start > long.MaxValue / 8) continue;
            result.Add(new(start, end, main - start * 8));
            if (result.Count > 4096) throw new InvalidOperationException("Too many C2 rewrite regions for bounded recovery.");
        }
        return result;
    }

    private static IReadOnlyList<int> AutomaticWriterOffsets(string drive, int native)
    {
        if (native == 0) return [0];
        var revisions = new (string Model, string[] Revisions)[]
        {
            (@"\bPREMIUM ?2\b", ["1.03"]), (@"\bPREMIUM\b", ["1.07"]),
            (@"\bPX-712A\b", ["1.09"]), (@"\bPX-716AL\b", ["1.02"]),
            (@"\bPX-716A\b", ["1.11"]), (@"\bPX-755A\b", ["1.08"]), (@"\bPX-760A\b", ["1.07"]),
            (@"\bPX-708A\b", ["1.12", "1.04"]), (@"\bPX-W5224A\b", ["1.04"]),
            (@"\bPX-W4824A\b", ["1.07"]), (@"\bPX-W4012T?A\b", ["1.07"]), (@"\bPX-W4012T?S\b", ["1.06"])
        };
        var model = revisions.FirstOrDefault(r => Regex.IsMatch(drive, r.Model, RegexOptions.IgnoreCase));
        if (model.Revisions is null) return [native];
        var firmware = Regex.Match(drive, @"ProductRevisionLevel:\s*([^\s]+)", RegexOptions.IgnoreCase);
        if (!firmware.Success) return [native, 0]; // Missing firmware: both documented initialization paths.
        return model.Revisions.Contains(firmware.Groups[1].Value) ? [native] : [0];
    }

    // Raw-drive bitmap latency. One bitmap byte represents eight main-channel bytes.
    internal static int? DriveOffset(string drive)
    {
        string normalized = Regex.Replace(drive.ToUpperInvariant(), @"\s+", " ");
        if (Regex.IsMatch(normalized, @"\bASUS\b") && normalized.Contains("BW-16D1HT")) return 0;
        if (!normalized.Contains("PLEXTOR")) return null;
        if (Regex.IsMatch(normalized, @"\bPX-(712A|714A|716A|716AL|755A|760A)\b")) return 295;
        if (Regex.IsMatch(normalized, @"\b(PREMIUM(?: ?2)?|PX-(708A2?|704A|320A|W4012(T?[AS])|W4824A|W5224A))\b")) return 294;
        return null;
    }

    internal static IReadOnlyList<DicC2Alignment> Resolve(string stem, long sectors, long bitmapLength,
        string drive, int combined, out string reason)
    {
        reason = "";
        int? driveOffset = DriveOffset(drive);
        if (driveOffset is null) { reason = "Unknown drive C2 latency."; return []; }
        var commands = Directory.EnumerateFiles(Path.GetDirectoryName(stem)!)
            .Where(p => Path.GetFileName(p).StartsWith(Path.GetFileName(stem) + "_", StringComparison.OrdinalIgnoreCase))
            .Select(p => (Path: p, Match: Regex.Match(Path.GetFileName(p), @"_(\d{8})T\d{6}\.txt$", RegexOptions.IgnoreCase)))
            .Where(p => p.Match.Success).ToArray();
        var dates = commands.Select(p => p.Match.Groups[1].Value).Distinct().ToArray();
        if (dates.Length != 1 || !DateOnly.TryParseExact(dates[0], "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) || date < new DateOnly(2021, 1, 2) || date > new DateOnly(2026, 12, 7))
        { reason = "Missing, conflicting or untraced DIC build date."; return []; }
        // These options change stream origins or override the drive latency. Do not guess.
        if (commands.Any(p => Regex.IsMatch(File.ReadAllText(p.Path), @"(?:^|\s)/(?:be|pre|ms|reverse|r)(?:\s|$)", RegexOptions.IgnoreCase)))
        { reason = "Special read layout requires a separate C2 origin model."; return []; }
        if (Math.Abs((long)combined) > 16 * 2352 || sectors <= 0 || bitmapLength % 294 != 0)
        { reason = "Unsupported offset or incomplete C2 record."; return []; }
        int slide = ((combined % 2352) + 2352) % 2352;
        int extra = driveOffset == 295 ? 8 : 0;
        int overread = (int)((Math.Abs((long)combined) + 2351) / 2352);
        int firstRead = combined < 0 ? -overread : 0;
        var plans = new List<DicC2Alignment>();
        // ff8e775 (2022-11-01) stopped shifting the bitmap by the combined offset.
        long records = bitmapLength / 294;
        if (date <= new DateOnly(2022, 11, 1) && (records == sectors || records == sectors - 1))
            plans.Add(new("legacy byte-rounded bitmap", -(slide % 8) - extra, 0, overread + 2, -extra));
        // baa8b52 (2023-03-30) made WriteC2 apply the drive's 294/295-byte latency.
        if (date >= new DateOnly(2022, 11, 1) && bitmapLength / 294 == sectors + overread)
        {
            long origin = (long)firstRead * 2352 - combined;
            if (date <= new DateOnly(2023, 3, 30))
                plans.Add(new("unshifted bitmap, uncompensated drive latency", origin - extra, firstRead, overread + 2, -extra));
            if (date >= new DateOnly(2023, 3, 30))
            {
                var overrides = commands.Select(p => Regex.Match(File.ReadAllText(p.Path), @"(?:^|\s)/c2\s+\d+\s+\d+\s+(\d+)(?:\s|$)", RegexOptions.IgnoreCase))
                    .Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Distinct().ToArray();
                if (overrides.Length > 1 || overrides.Any(o => o >= 588))
                { reason = "Conflicting or invalid manual C2 offsets."; return []; }
                // DIC's writer can also be given an explicit bitmap-stream offset.
                var appliedOffsets = overrides.Length == 1 ? overrides : AutomaticWriterOffsets(drive, driveOffset.Value);
                foreach (int applied in appliedOffsets)
                    plans.Add(new($"unshifted bitmap, writer offset {applied} / native {driveOffset.Value}",
                        origin + (applied - driveOffset.Value) * 8L, firstRead, overread + 3, (applied - driveOffset.Value) * 8));
            }
        }
        if (plans.Count == 0) reason = "C2 length does not match the DIC version's stream layout.";
        return plans.DistinctBy(p => (p.ByteAdjustment, p.FirstReadLba)).ToArray();
    }
}
