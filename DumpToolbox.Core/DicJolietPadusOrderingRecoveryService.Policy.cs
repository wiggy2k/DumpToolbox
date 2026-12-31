using static DumpToolbox.Core.DicJolietNativeNamespace;
using System.Text;
using System.Text.RegularExpressions;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

public sealed partial class DicJolietPadusOrderingRecoveryService
{
    private static bool HasLoggedPadusEvidence(SkeletonInspectionResult inspection, NativeEvidence native)
    {
        string application = Encoding.Latin1.GetString(native.Pvd, 574, 128).TrimEnd(' ', '\0');
        if (!Regex.IsMatch(application, @"^Padus PFC[^\r\n]*\b5\.00\.07\.1180$", RegexOptions.CultureInvariant)) return false;
        var applications = new HashSet<string>(StringComparer.Ordinal); bool descriptor = false; int type = -1;
        foreach (string line in DicLogImportService.ReadVolumeDescriptionLines(inspection.HashPath))
        {
            if (line.StartsWith("==========", StringComparison.Ordinal))
            { descriptor = line.Contains(": Volume Descriptor", StringComparison.Ordinal); type = -1; }
            if (!descriptor) continue;
            var kind = Regex.Match(line, @"^\s*Volume Descriptor Type:\s*(\d+)\s*$", RegexOptions.CultureInvariant);
            if (kind.Success) type = int.Parse(kind.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (type != 1) continue;
            var marker = Regex.Match(line, @"^\s*Application Identifier:\s*(.*?)\s*$", RegexOptions.CultureInvariant);
            if (marker.Success) applications.Add(marker.Groups[1].Value.TrimEnd(' ', '\0'));
        }
        return applications.Count == 1 && applications.Contains(application);
    }

    internal static bool HasLosslessCp932Inversion(IReadOnlyList<string> paths, IReadOnlyList<string> directories)
    {
        if (paths.Count < 2 || paths.Count > 100000 || directories.Any(d => d.Any(c => c > 127))) return false;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp932 = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        try
        {
            foreach (string path in paths.Concat(directories)) foreach (string component in path.Split('/'))
                if (cp932.GetString(cp932.GetBytes(component)) != component) return false;
        }
        catch (ArgumentException) { return false; }
        return paths.Concat(directories.Where(d => d.Length > 0)).GroupBy(Parent, StringComparer.Ordinal).Any(group =>
        {
            var names = group.Select(Leaf).ToArray();
            return names.Any(n => n.Any(c => c > 127)) &&
                !names.Order(StringComparer.Ordinal).SequenceEqual(names.Order(JolietNameComparers.ShiftJisByteOrder), StringComparer.Ordinal);
        });
    }

    private static bool HasSourceOrderingEvidence(SourceEvidence sources)
        => HasLosslessCp932Inversion(sources.Files.Keys.ToArray(), sources.Directories);
}
