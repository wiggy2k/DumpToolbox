using System.Globalization;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

/// <summary>Tests one complete native EccEdc address sequence against an explicit track target.</summary>
public sealed class DicNativeTrackOriginRecoveryService
{
    private static readonly Regex Row = new(@"^LBA\[(?<lba>\d+),[^\]]+\], MSF\[(?<m>\d{2}):(?<s>\d{2}):(?<f>\d{2})\], mode (?<mode>1|2 form 1)(?:,|$)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public Task<HashCalculationResult?> TryRecoverAsync(string image, string eccLog, HashTarget target,
        IProgress<string>? activity = null, CancellationToken cancellationToken = default)
        => Task.Run(() => RecoverAsync(image, eccLog, target, activity, cancellationToken), cancellationToken);

    private static async Task<HashCalculationResult?> RecoverAsync(string image, string eccLog, HashTarget target,
        IProgress<string>? activity, CancellationToken token)
    {
        if (target.Size <= 0 || target.Size % 2352 != 0 || target.Size / 2352 > 450000 ||
            new FileInfo(image).Length != target.Size || !File.Exists(eccLog) ||
            string.IsNullOrWhiteSpace(target.NormalizedMd5) && string.IsNullOrWhiteSpace(target.NormalizedSha1)) return null;
        long count = target.Size / 2352, origin = -1;
        var modes = new List<int>();
        foreach (string line in File.ReadLines(eccLog))
        {
            token.ThrowIfCancellationRequested();
            if (!line.StartsWith("LBA[", StringComparison.Ordinal)) continue;
            var match = Row.Match(line);
            if (!match.Success || modes.Count >= count) return null;
            long lba = long.Parse(match.Groups["lba"].Value, CultureInfo.InvariantCulture);
            int minute = int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture),
                second = int.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture),
                frame = int.Parse(match.Groups["f"].Value, CultureInfo.InvariantCulture);
            if (second >= 60 || frame >= 75 || (minute * 60L + second) * 75 + frame != lba + 150) return null;
            if (origin < 0) origin = lba;
            if (lba != origin + modes.Count) return null;
            modes.Add(match.Groups["mode"].Value == "1" ? 1 : 2);
        }
        if (origin <= 0 || origin + count + 150 > 450000 || modes.Count != count) return null;
        string trial = image + "." + Guid.NewGuid().ToString("N") + ".native-origin";
        try
        {
            activity?.Report($"DIC TRACK ORIGIN: Testing the complete native address sequence starting at LBA {origin:N0}; file payloads and XA fields remain unchanged.");
            using (var source = File.OpenRead(image))
            await using (var output = new FileStream(trial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024))
            {
                var bytes = new byte[2352];
                for (int n = 0; n < modes.Count; n++)
                {
                    token.ThrowIfCancellationRequested(); source.ReadExactly(bytes);
                    if (!bytes.AsSpan(0, 12).SequenceEqual(CdRawSectorCodec.SyncPattern) || bytes[15] != modes[n] ||
                        bytes[15] == 2 && ((bytes[18] & 32) != 0 || !bytes.AsSpan(16, 4).SequenceEqual(bytes.AsSpan(20, 4))) ||
                        bytes[15] == 1 && bytes.AsSpan(2068, 8).IndexOfAnyExcept((byte)0) >= 0) return null;
                    var canonical = bytes.ToArray();
                    CdRawSectorCodec.WriteSectorAddress(n, canonical);
                    SkeletonResurrectionService.RebuildForm1ProtectionFields(canonical);
                    if (!canonical.AsSpan().SequenceEqual(bytes)) return null;
                    CdRawSectorCodec.WriteSectorAddress(checked((int)(origin + n)), bytes);
                    SkeletonResurrectionService.RebuildForm1ProtectionFields(bytes);
                    await output.WriteAsync(bytes, token);
                }
            }
            var hashes = await new HashCalculationService().CalculateAsync(trial, new(), cancellationToken: token);
            bool Match(string key, string? value) => string.IsNullOrWhiteSpace(value) || hashes.Hashes[key].Equals(value, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != target.Size || !Match("CRC32", target.Crc32Hex) ||
                !Match("MD5", target.NormalizedMd5) || !Match("SHA-1", target.NormalizedSha1)) return null;
            token.ThrowIfCancellationRequested(); File.Move(trial, image, true);
            activity?.Report("DIC TRACK ORIGIN: Size and every supplied target hash match the native address sequence.");
            return hashes with { FilePath = image };
        }
        finally { if (File.Exists(trial)) File.Delete(trial); }
    }
}
