using System.Globalization;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    internal static void ReportProtectedFileCoverage(string? discPath,
        IReadOnlyList<SkeletonContentEntry> entries, IReadOnlyList<DicRecoveryCoverageItem> coverage,
        ICollection<string> warnings, CancellationToken token)
    {
        if (discPath is null || !File.Exists(discPath)) return;
        var reported = new HashSet<(long Start, long End)>();
        foreach (string line in File.ReadLines(discPath))
        {
            token.ThrowIfCancellationRequested();
            var match = Regex.Match(line,
                @"Detected a protected file \[(?<name>[^\]]+)\]\.\s*LBA\s+(?<start>\d+)\s+to\s+(?<end>\d+)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success || !long.TryParse(match.Groups["start"].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out long start) ||
                !long.TryParse(match.Groups["end"].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out long end) || end <= start) continue;
            string name = match.Groups["name"].Value;
            var files = entries.Where(entry => entry.SpecialKind == SkeletonSpecialKind.None &&
                entry.ExtentLba >= 0 && entry.ExtentLba <= start &&
                start - entry.ExtentLba <= Math.Max(1, (entry.DataLength - 1) / 2048 + 1) &&
                !entry.ContainsMode2Form2 && entry.Extents is not { Count: > 1 } &&
                Regex.Replace((entry.IsoOriginalPath ?? entry.Path).Replace('\\', '/').Split('/').Last(),
                    @";\d+$", "").Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (files.Length != 1 || files[0].DataLength <= 0 ||
                (files[0].DataLength - 1) / 2048 >= end - files[0].ExtentLba ||
                !coverage.Any(item => item.Kind == DicRecoveryCoverageKind.AssumedZero &&
                    item.ByteCount > 0 && item.StartLba is long first && item.EndLba is long last &&
                    first <= end && last >= start) || !reported.Add((start, end))) continue;
            warnings.Add($"DIC identifies a protected range for '{name}' at LBA {start:N0}-{end:N0}, " +
                $"beyond its {files[0].DataLength:N0}-byte logical file. Ordinary source files cannot supply " +
                "that extended protection data; some bytes are absent from the logs and remain zero-assumed. " +
                "Matching every file does not establish an exact image for this range.");
        }
    }
}
