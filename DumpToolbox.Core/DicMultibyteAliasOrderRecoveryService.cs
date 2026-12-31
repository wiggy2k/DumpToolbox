using System.Text;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>A local ordering candidate supported by a logged multibyte DOS alias.</summary>
public sealed class DicMultibyteAliasOrderRecoveryService
{
    internal static bool IsEncodedAlias(string primary, string source)
    {
        static string Leaf(string p) => p.Replace('\\', '/').Split('/').Last().Split(';')[0];
        string alias = Leaf(primary), name = Leaf(source);
        int tilde = alias.LastIndexOf('~');
        if (tilde < 1 || !alias[..tilde].Any(c => c is >= (char)128 and <= (char)255) || !name.Any(c => c > 255)) return false;
        string number = alias[(tilde + 1)..].Split('.')[0];
        if (number.Length == 0 || number[0] == '0' || !number.All(char.IsAsciiDigit)) return false;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            return Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                .GetBytes(name).AsSpan().StartsWith(Encoding.Latin1.GetBytes(alias[..tilde]));
        }
        catch (EncoderFallbackException) { return false; }
    }

    internal static bool IsLocalOrderOnlyPatch(ImageBytePatch patch, ISet<(uint Lba, long Length)> encoded)
    {
        if (patch.Offset % 2352 != 0 || patch.Original.Length != 2352 || patch.Replacement.Length != 2352) return false;
        static List<byte[]>? Records(byte[] frame)
        {
            int u = frame[15] == 1 ? 16 : frame[15] == 2 ? 24 : -1;
            if (u < 0 || frame[u] < 34 || frame[u + 32] != 1 || frame[u + 33] != 0 || BitConverter.ToUInt32(frame, u + 10) > 2048) return null;
            var records = new List<byte[]>();
            for (int pos = 0; pos < 2048;)
            {
                int length = frame[u + pos];
                if (length == 0) return frame.AsSpan(u + pos, 2048 - pos).ContainsAnyExcept((byte)0) ? null : records;
                if (length < 34 || pos + length > 2048 || frame[u + pos + 32] + 33 > length) return null;
                records.Add(frame.AsSpan(u + pos, length).ToArray()); pos += length;
            }
            return records;
        }
        var before = Records(patch.Original); var after = Records(patch.Replacement);
        if (before is null || after is null || !before.Select(Convert.ToHexString).Order().SequenceEqual(after.Select(Convert.ToHexString).Order())) return false;
        bool found = false; var stable = new List<string>();
        foreach (byte[] r in before)
        {
            int n = r[32];
            if (n == 1 && r[33] < 2) continue;
            if (encoded.Contains((BitConverter.ToUInt32(r, 2), BitConverter.ToUInt32(r, 10)))) found = true;
            else
            {
                if (n % 2 != 0) return false;
                stable.Add(Encoding.BigEndianUnicode.GetString(r, 33, n));
            }
        }
        return found && stable.All(s => s.All(c => c < 128)) && stable.SequenceEqual(stable.Order(StringComparer.OrdinalIgnoreCase));
    }

    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        IProgress<string>? progress = null, CancellationToken token = default)
        => Task.Run(async () =>
        {
            if (!current.Updated || current.RecordOrdering != JolietRecordOrdering.PrimaryOrderWithSortedExtensions ||
                inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 ||
                string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32) ||
                string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
                !SkeletonResurrectionService.TryReadPrimaryVolumeDescriptorIdentity(inspection, imagePath, out _, out var application, out _, token) ||
                !application.Contains("EASY CD CREATOR", StringComparison.OrdinalIgnoreCase)) return null;
            var encoded = matches.Values.Where(m => !m.Entry.IsSpecial && m.SourceRelativePath is not null &&
                DicLogImportService.MatchedJolietPathCanBeUsed(m.SourceRelativePath, m.Entry.IsoOriginalPath ?? m.Entry.Path, m.MatchMethod, false) &&
                IsEncodedAlias(m.Entry.IsoOriginalPath ?? m.Entry.Path, m.SourceRelativePath))
                .Select(m => (m.Entry.ExtentLba, m.Entry.DataLength)).ToHashSet();
            if (encoded.Count == 0) return null;
            progress?.Report($"JOLIET: {encoded.Count:N0} matched multibyte DOS alias(es) justify checking local directory order.");
            var importer = new DicLogImportService();
            var proposal = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sourceDirectory, false,
                new(JolietRecordOrdering.CaseInsensitiveUcs2Identifier, current.PathTableOrdering ?? JolietPathTableOrdering.PreservePrimaryDirectoryOrder,
                    true, JolietNameShortening.Preserve, false), token);
            var selected = proposal.Patches.Where(p =>
                inspection.DicExactRawSectorOverrides?.ContainsKey(inspection.BaseLba + p.Offset / 2352) != true &&
                inspection.DicExactMainInfoLbas?.Contains(inspection.BaseLba + p.Offset / 2352) != true &&
                IsLocalOrderOnlyPatch(p, encoded)).ToArray();
            progress?.Report($"JOLIET: Selected {selected.Length:N0} directory sector(s) containing only a justified record-order change.");
            if (selected.Length == 0) return null;
            var result = await new DicEofSlackRecoveryService().TryRecoverAsync(inspection, matches, imagePath,
                progress: progress, cancellationToken: token, metadataPatches: selected);
            if (result is not null) progress?.Report("JOLIET: Logged multibyte aliases justify local directory ordering; combined EOF candidate matches every supplied target hash.");
            return result;
        }, token);
}
