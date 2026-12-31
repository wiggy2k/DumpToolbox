using System.Globalization;

namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    internal static byte[]? ReadLastSectorCapture(string path, long expectedLba, CancellationToken token = default)
    {
        bool section = false, reading = false;
        var bytes = new byte[2352]; var known = new bool[2352];
        byte[]? result = null;
        foreach (string text in File.ReadLines(path))
        {
            token.ThrowIfCancellationRequested(); string line = text.TrimEnd();
            var heading = LbaHeadingRegex.Match(line);
            if (heading.Success)
            {
                reading = section && heading.Groups["kind"].Value.Contains("Main Channel", StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(heading.Groups["lba"].Value, out long lba) && lba == expectedLba;
                bytes = new byte[2352]; known = new bool[2352]; continue;
            }
            if (line.StartsWith("==========", StringComparison.Ordinal))
            {
                section = line.Contains("Last Sector", StringComparison.OrdinalIgnoreCase);
                reading = false; continue;
            }
            if (!reading) continue;
            var row = MainHexLineRegex.Match(line); if (!row.Success) continue;
            int offset = int.Parse(row.Groups["ofs"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            int n = 0;
            foreach (string value in row.Groups["bytes"].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (n >= 16 || value.Length != 2 || !byte.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b)) break;
                int at = offset + n++; if ((uint)at >= 2352) continue;
                if (known[at] && bytes[at] != b) return null;
                bytes[at] = b; known[at] = true;
            }
            if (!known.All(b => b)) continue;
            var frame = (byte[])bytes.Clone();
            bool HeaderMatches(byte[] a) => a.AsSpan(0, 12).SequenceEqual(CdRawSync) &&
                TryBuildCanonicalMsf(expectedLba) is byte[] msf && a.AsSpan(12, 3).SequenceEqual(msf) && (a[15] & 0x1f) is 1 or 2;
            if (!HeaderMatches(frame)) { CdPregapScrambleService.ScrambleSectorInPlace(frame); if (!HeaderMatches(frame)) return null; }
            if (result is not null && !result.AsSpan().SequenceEqual(frame)) return null;
            result = frame; reading = false;
        }
        return result;
    }
}
