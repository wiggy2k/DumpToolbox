using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One source-backed joint metadata candidate, accepted only by all supplied image hashes.</summary>
public sealed class DicJolietPathTableTerminatorRecoveryService
{
    internal static bool MatchesIdentity(string system, string application) =>
        system.Trim().Equals("AL-MPS-A", StringComparison.OrdinalIgnoreCase) &&
        Regex.IsMatch(application.Trim(), @"^v\d+(?:\.\d+)+\s*/\s*\d{6}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sourceDirectory, DicJolietNameUpdateResult current,
        HashCalculationResult baseline, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.SectorSize != 2352 || inspection.BaseLba != 0 ||
            !current.Updated || current.RecordOrdering != JolietRecordOrdering.CaseSensitiveUcs2Identifier ||
            current.PathTableOrdering != JolietPathTableOrdering.CaseSensitiveUcs2Identifier ||
            inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path)) ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            baseline.FileLength != inspection.SectorCount * inspection.SectorSize || new FileInfo(imagePath).Length != baseline.FileLength ||
            !baseline.Hashes.TryGetValue("CRC32", out string? crc) || !uint.TryParse(crc, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint initial) ||
            !SkeletonResurrectionService.TryReadPrimaryVolumeDescriptorIdentity(inspection, imagePath, out string system, out string app, out _, cancellationToken) ||
            !MatchesIdentity(system, app) || !TryObserve(imagePath, inspection.SectorCount, out bool versions, cancellationToken)) return null;

        var variation = new JolietNamingVariation(current.RecordOrdering.Value, JolietPathTableOrdering.CaseInsensitiveUcs2Identifier,
            versions, JolietNameShortening.Preserve, false, ReserveDirectorySectorTerminator: true);
        var importer = new DicLogImportService();
        DicJolietMetadataPreview preview;
        try { preview = await importer.PreviewMatchedJolietVariationAsync(inspection, matches, sourceDirectory, false, variation, cancellationToken); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or OverflowException)
        { progress?.Report("JOLIET: Joint path-table/terminator candidate declined: " + error.Message); return null; }
        var known = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
        if (!preview.Update.Updated || preview.Patches.Count is 0 or > 4096 ||
            preview.Patches.Any(p => DicPrassiCdRepRecoveryService.Protected(inspection, p, known)) ||
            new ImageCrc32Patches(baseline.FileLength, initial).Calculate(preview.Patches) != expected) return null;
        string candidate = imagePath + "." + Guid.NewGuid().ToString("N") + ".joint-joliet-candidate";
        try
        {
            await importer.MaterializeJolietPreviewAsync(imagePath, candidate, preview, cancellationToken: cancellationToken);
            var hashes = await new HashCalculationService().CalculateAsync(candidate, new(), cancellationToken: cancellationToken);
            bool Match(string key, string? wanted) => string.IsNullOrWhiteSpace(wanted) || hashes.Hashes[key].Equals(wanted, StringComparison.OrdinalIgnoreCase);
            if (hashes.FileLength != inspection.SectorCount * inspection.SectorSize || !Match("CRC32", inspection.ExpectedImageCrc32) ||
                !Match("MD5", inspection.ExpectedImageMd5) || !Match("SHA-1", inspection.ExpectedImageSha1)) return null;
            cancellationToken.ThrowIfCancellationRequested(); File.Move(candidate, imagePath, true);
            progress?.Report("JOLIET: Source-backed casefolded path tables and reserved directory terminators match every supplied target hash and size.");
            return hashes with { FilePath = imagePath };
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    // Require both independently observable causes; do not enumerate unrelated metadata policies.
    internal static bool TryObserve(string path, long sectorCount, out bool versions, CancellationToken token = default)
    {
        versions = false;
        using var input = File.OpenRead(path);
        byte[]? Read(long lba)
        {
            token.ThrowIfCancellationRequested();
            if (lba < 0 || lba >= sectorCount) return null;
            byte[] frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame);
            int user = frame[15] == 1 ? 16 : frame[15] == 2 && (frame[18] & 32) == 0 ? 24 : -1;
            return user < 0 ? null : frame.AsSpan(user, 2048).ToArray();
        }
        static uint Le(byte[] b, int p) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p));
        static bool Both(byte[] b, int p) => Le(b, p) == BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p + 4));
        byte[]? svd = null;
        for (long lba = 16; lba < Math.Min(64, sectorCount); lba++)
        {
            var data = Read(lba); if (data is null) return false;
            if (data[0] == 2 && data.AsSpan(1, 5).SequenceEqual("CD001"u8) && data[6] == 1 &&
                data[88] == 37 && data[89] == 47 && data[90] is 64 or 67 or 69) { svd = data; break; }
        }
        if (svd is null || !Both(svd, 132) || !Both(svd, 158) || !Both(svd, 166)) return false;
        uint tableLength = Le(svd, 132), tableLba = Le(svd, 140);
        if (tableLength is < 10 or > 1048576 || tableLba == 0) return false;
        var table = new byte[tableLength];
        for (int offset = 0; offset < table.Length; offset += 2048)
        { var data = Read(tableLba + offset / 2048); if (data is null) return false; data.AsSpan(0, Math.Min(2048, table.Length - offset)).CopyTo(table.AsSpan(offset)); }
        var previous = new Dictionary<ushort, string>(); bool inversion = false; int number = 0;
        for (int p = 0; p < table.Length;)
        {
            if (p + 8 > table.Length) return false;
            int n = table[p], length = 8 + n + (n & 1); number++;
            if (n == 0 || p + length > table.Length || Le(table, p + 2) >= sectorCount) return false;
            ushort parent = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(p + 6));
            if (number == 1) { if (n != 1 || table[p + 8] != 0 || parent != 1) return false; }
            else
            {
                if ((n & 1) != 0 || parent == 0 || parent >= number) return false;
                string name = Encoding.BigEndianUnicode.GetString(table, p + 8, n);
                if (previous.TryGetValue(parent, out var last))
                {
                    if (StringComparer.Ordinal.Compare(last, name) > 0) return false;
                    inversion |= StringComparer.OrdinalIgnoreCase.Compare(last, name) > 0;
                }
                previous[parent] = name;
            }
            p += length;
        }
        if (!inversion) return false;
        var pending = new Queue<(uint Lba, uint Length)>(); pending.Enqueue((Le(svd, 158), Le(svd, 166)));
        var seen = new HashSet<uint>(); var policies = new HashSet<bool>(); bool exact = false; int sectors = 0;
        while (pending.TryDequeue(out var directory))
        {
            if (!seen.Add(directory.Lba)) continue;
            if (seen.Count > 4096 || directory.Length is 0 or > 8388608) return false;
            for (uint sector = 0; sector < (directory.Length + 2047L) / 2048; sector++)
            {
                if (++sectors > 16384) return false;
                var data = Read(directory.Lba + sector); if (data is null) return false;
                for (int p = 0; p < 2048 && data[p] != 0;)
                {
                    int length = data[p];
                    if (length < 34 || p + length > 2048 || !Both(data, p + 2) || !Both(data, p + 10)) return false;
                    int n = data[p + 32]; if (n == 0 || 33 + n > length) return false;
                    if (!(n == 1 && data[p + 33] <= 1))
                    {
                        if ((n & 1) != 0) return false;
                        if ((data[p + 25] & 2) != 0) pending.Enqueue((Le(data, p + 2), Le(data, p + 10)));
                        else
                        {
                            string name = Encoding.BigEndianUnicode.GetString(data, p + 33, n);
                            int semicolon = name.LastIndexOf(';');
                            if (semicolon >= 0 && !name.EndsWith(";1", StringComparison.Ordinal)) return false;
                            policies.Add(semicolon >= 0);
                        }
                    }
                    exact |= p + length == 2048; p += length;
                }
            }
        }
        if (!exact || policies.Count != 1) return false;
        versions = policies.Single(); return true;
    }
}
