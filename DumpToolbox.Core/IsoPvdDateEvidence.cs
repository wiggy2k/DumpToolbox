using System.Net;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

/// <summary>Exact published ISO9660 date bytes; not dates regenerated from display strings.</summary>
public sealed record IsoPvdDateEvidence(IReadOnlyDictionary<int, string> Fields, string? Source = null)
{
    private static readonly IReadOnlyDictionary<string, int> Offsets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    { ["Creation"] = 813, ["Modification"] = 830, ["Expiration"] = 847, ["Effective"] = 864 };

    public static IsoPvdDateEvidence? FromRedumpHtml(string html, string? source = null)
    {
        var section = Regex.Match(html, @"<h3\b[^>]*>\s*(?:PVD|Primary Volume Descriptor)\s*</h3>(?<body>.*?)(?=</section>|<h3|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!section.Success) return null;
        var fields = new Dictionary<int, string>();
        foreach (Match row in Regex.Matches(section.Groups["body"].Value, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var cells = Regex.Matches(row.Groups[1].Value, @"<td\b[^>]*>(.*?)</td>", RegexOptions.IgnoreCase | RegexOptions.Singleline)
                .Select(m => WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, "<[^>]*>", "")).Trim()).ToArray();
            if (cells.Length < 2 || !Offsets.TryGetValue(cells[0], out int offset)) continue;
            string hex = Regex.Replace(cells[1], @"\s+", "");
            if (!Regex.IsMatch(hex, @"\A[0-9a-fA-F]{34}\z")) continue;
            hex = hex.ToUpperInvariant();
            if (fields.TryGetValue(offset, out string? prior) && prior != hex) return null;
            fields[offset] = hex;
        }
        return fields.Count == 0 ? null : new(fields, source);
    }

    internal Dictionary<int, byte[]>? Snapshot()
    {
        if (Fields.Count is < 1 or > 4) return null;
        var result = new Dictionary<int, byte[]>();
        foreach (var pair in Fields)
        {
            if (!Offsets.Values.Contains(pair.Key) || !Regex.IsMatch(pair.Value, @"\A[0-9a-fA-F]{34}\z")) return null;
            result.Add(pair.Key, Convert.FromHexString(pair.Value));
        }
        return result;
    }

    internal static IsoPvdDateEvidence? FromCapturedDicPvd(SkeletonInspectionResult inspection)
    {
        if (inspection.DicExactRawSectorOverrides is not { Count: > 0 } captures) return null;
        var primary = captures
            .Where(p => p.Key is >= 16 and < 64 && p.Value.Length == 2352)
            .Select(p => (p.Key, Raw: p.Value, User: (p.Value[15] & 3) == 1 ? 16 : (p.Value[15] & 3) == 2 ? 24 : -1))
            .Where(p => p.User >= 0 && p.Raw[p.User] == 1 && p.Raw[p.User + 6] == 1 &&
                p.Raw.AsSpan(p.User + 1, 5).SequenceEqual("CD001"u8)).ToArray();
        if (primary.Length != 1) return null;
        var pvd = primary[0];
        return new(Offsets.Values.ToDictionary(offset => offset,
            offset => Convert.ToHexString(pvd.Raw.AsSpan(pvd.User + offset, 17))), "Complete DIC PVD capture");
    }
}
