using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

public sealed record DicCompanionStampRecoveryResult(string CompanionPath, int ChangedSectors, HashCalculationResult Hashes);

/// <summary>Explicit companion evidence, never an inferred per-title mastering default.</summary>
public sealed class DicCompanionStampRecoveryService
{
    public async Task<DicCompanionStampRecoveryResult?> TryRecoverAsync(
        SkeletonInspectionResult inspection, string rebuiltImagePath, IReadOnlyList<string> companionPaths,
        HashCalculationResult? baselineHashes = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (companionPaths.Count == 0 || inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            inspection.BaseLba != 0 || inspection.SectorSize is not (2048 or 2352)) return null;
        if (string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1))
        {
            progress?.Report("COMPANION MKISOFS: Supply MD5 or SHA-1 to verify companion-stamp recovery.");
            return null;
        }
        ValidateHash(inspection.ExpectedImageCrc32, 8); ValidateHash(inspection.ExpectedImageMd5, 32); ValidateHash(inspection.ExpectedImageSha1, 40);
        long expectedLength = checked(inspection.SectorCount * inspection.SectorSize);
        if (new FileInfo(rebuiltImagePath).Length != expectedLength) return null;
        var geometry = ReadDescriptorSet(rebuiltImagePath, inspection.SectorSize, cancellationToken);
        bool Exact(long sector) => inspection.DicExactMainInfoLbas?.Contains(sector) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(sector) == true;
        if (geometry is null || !Encoding.ASCII.GetString(geometry.Value.Primary, 574, 128).Contains("MKISOFS", StringComparison.OrdinalIgnoreCase) ||
            !Exact(geometry.Value.PrimaryLba) || !Exact(geometry.Value.StampLba - 1)) return null;
        long lba = geometry.Value.StampLba;
        if (lba >= inspection.SectorCount || inspection.DicExactMainInfoLbas?.Contains(lba) == true ||
            inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true || inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
            inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
            DicLogImportService.ReadPrimaryFilesystemProtection(inspection, cancellationToken).Contains(lba) ||
            inspection.Entries.Any(e => e.DataLength > 0 && (e.Extents is { Count: > 0 }
                ? e.Extents.Any(x => lba >= x.ExtentLba && lba < x.ExtentLba + (x.PhysicalSectorCount > 0 ? x.PhysicalSectorCount : (x.DataLength + 2047) / 2048))
                : lba >= e.ExtentLba && lba < e.ExtentLba + (e.PhysicalSectorCount > 0 ? e.PhysicalSectorCount : (e.DataLength + 2047) / 2048)))) return null;
        byte[] original = ReadFrame(rebuiltImagePath, inspection.SectorSize, lba);
        int user = User(original); if (user < 0 || original.AsSpan(user, 2048).IndexOfAnyExcept((byte)0) >= 0) return null;
        var fill = DicLogImportService.ReadFillEvidence(inspection, cancellationToken);
        var rockRidge = DicRockRidgeRecovery.Preview(inspection, rebuiltImagePath, cancellationToken);
        var hasher = new HashCalculationService();
        if (baselineHashes is null || baselineHashes.FileLength != expectedLength ||
            !Path.GetFullPath(baselineHashes.FilePath).Equals(Path.GetFullPath(rebuiltImagePath), StringComparison.OrdinalIgnoreCase) ||
            !baselineHashes.Hashes.ContainsKey("CRC32"))
            baselineHashes = await hasher.CalculateAsync(rebuiltImagePath, new(Crc32: true, Md5: false, Sha1: false), cancellationToken: cancellationToken);
        var screen = new ImageCrc32Patches(expectedLength, Convert.ToUInt32(baselineHashes.Hashes["CRC32"], 16));
        uint? expectedCrc = string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32) ? null : Convert.ToUInt32(inspection.ExpectedImageCrc32, 16);
        string candidate = rebuiltImagePath + "." + Guid.NewGuid().ToString("N") + ".companion-stamp-candidate";
        var tried = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (string source in companionPaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string stamp;
                try
                {
                    if (Path.GetFullPath(source).Equals(Path.GetFullPath(rebuiltImagePath), StringComparison.OrdinalIgnoreCase)) continue;
                    stamp = await ReadStampAsync(source, cancellationToken);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    progress?.Report($"COMPANION MKISOFS: Skipped '{Path.GetFileName(source)}': {e.Message}"); continue;
                }
                byte[]? payload = CreatePayload(stamp, geometry.Value.Primary);
                if (payload is null || !tried.Add(Convert.ToHexString(payload))) continue;
                if (fill.TryGetValue(lba, out var known) && Enumerable.Range(0, 2048).Any(p => known.Known[p] && known.Data[p] != payload[p])) continue;
                byte[] replacement = original.ToArray(); payload.CopyTo(replacement, user);
                if (inspection.SectorSize == 2352) SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement,
                    inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
                var stampPatch = new ImageBytePatch(lba * inspection.SectorSize, original, replacement);
                var combinations = new List<IReadOnlyList<ImageBytePatch>> { new[] { stampPatch } };
                combinations.AddRange(rockRidge.Where(r => r.Patches.All(p => p.Offset != stampPatch.Offset))
                    .Select(r => (IReadOnlyList<ImageBytePatch>)r.Patches.Append(stampPatch).OrderBy(p => p.Offset).ToArray()));
                foreach (var patches in combinations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (expectedCrc is uint crc && screen.Calculate(patches) != crc) continue;
                    progress?.Report($"COMPANION MKISOFS: Testing '{Path.GetFileName(source)}' with the logged volume/time" +
                        (patches.Count > 1 ? " and Rock Ridge continuation." : "."));
                    var update = new DicJolietNameUpdateResult(true, 0, 0, 0, "explicit companion mkisofs stamp", []);
                    await new DicLogImportService().MaterializeJolietPreviewAsync(rebuiltImagePath, candidate, new(update, patches), cancellationToken: cancellationToken);
                    var hashes = await hasher.CalculateAsync(candidate, new(Crc32: true,
                        Md5: !string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5), Sha1: !string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)), cancellationToken: cancellationToken);
                    if (hashes.FileLength != expectedLength || !Matches(hashes, "CRC32", inspection.ExpectedImageCrc32) ||
                        !Matches(hashes, "MD5", inspection.ExpectedImageMd5) || !Matches(hashes, "SHA-1", inspection.ExpectedImageSha1)) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(candidate, rebuiltImagePath, true);
                    hashes = hashes with { FilePath = rebuiltImagePath };
                    progress?.Report("COMPANION MKISOFS: Recovered the build stamp using explicit companion evidence. Size and every supplied target hash match.");
                    return new(source, patches.Count, hashes);
                }
            }
            progress?.Report("COMPANION MKISOFS: No candidate matched every supplied target hash; rebuilt output unchanged.");
            return null;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }

    public static async Task<string> ReadStampAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        var first = new byte[(int)Math.Min(4096, stream.Length)]; await stream.ReadExactlyAsync(first, cancellationToken);
        int bom = first.AsSpan().StartsWith(new byte[] { 239, 187, 191 }) ? 3 : 0;
        if (first.AsSpan(bom).StartsWith("MKI "u8))
        {
            if (stream.Length > 4096 || first.AsSpan(bom).ContainsAnyInRange((byte)128, byte.MaxValue)) throw new InvalidDataException("Invalid ASCII MKI stamp text.");
            return Encoding.ASCII.GetString(first, bom, first.Length - bom).TrimEnd('\0');
        }
        int size = 0;
        foreach (int option in new[] { 2048, 2352 })
        {
            if (stream.Length % option != 0 || stream.Length < 20L * option) continue;
            stream.Position = 16L * option; var frame = new byte[option]; await stream.ReadExactlyAsync(frame, cancellationToken);
            int user = User(frame); if (user >= 0 && frame[user] == 1 && frame.AsSpan(user + 1, 5).SequenceEqual("CD001"u8)) { size = option; break; }
        }
        if (size == 0) throw new InvalidDataException("Choose a 2048-byte ISO, 2352-byte BIN/IMG, or an extracted MKI stamp text file.");
        var geometry = ReadDescriptorSet(path, size, cancellationToken) ?? throw new InvalidDataException("No complete ISO9660 descriptor set.");
        if (geometry.StampLba >= stream.Length / size) throw new InvalidDataException("Companion stamp sector is truncated.");
        byte[] raw = ReadFrame(path, size, geometry.StampLba); int u = User(raw);
        if (u < 0 || !raw.AsSpan(u, 4).SequenceEqual("MKI "u8)) throw new InvalidDataException("No MKI build stamp follows the companion's descriptor set.");
        var payload = raw.AsSpan(u, 2048).ToArray(); int end = Array.IndexOf(payload, (byte)0); if (end < 0) end = payload.Length;
        if (payload.AsSpan(0, end).ContainsAnyInRange((byte)128, byte.MaxValue)) throw new InvalidDataException("Non-ASCII companion command line is not supported.");
        return Encoding.ASCII.GetString(payload, 0, end);
    }

    internal static byte[]? CreatePayload(string stamp, byte[] primary)
    {
        if (primary.Length != 2048 || !stamp.StartsWith("MKI ", StringComparison.Ordinal) || stamp.Length > 4096 || stamp.Any(c => c > 127)) return null;
        int newline = stamp.IndexOf('\n'); if (newline < 0) return null;
        string separator = newline > 0 && stamp[newline - 1] == '\r' ? "\r\n" : "\n";
        string command = stamp[(newline + 1)..].TrimEnd('\0');
        string ending = command.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : command.EndsWith('\n') ? "\n" : "";
        command = command[..(command.Length - ending.Length)];
        var match = Regex.Match(command, @"^(?<prefix>mkisofs [^\r\n]*? -V ?)(?<volume>\S+)(?<middle>[^\r\n]*? -o ?)(?<output>[^\r\n]+?\.iso) (?<input>[^\r\n]+)$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (!match.Success) return null;
        string sourceLabel = match.Groups["volume"].Value, label = Encoding.ASCII.GetString(primary, 40, 32).TrimEnd(' ', '\0');
        if (label.Length == 0 || label.Any(c => c < 33 || c > 126 || c is '/' or '\\' or '"')) return null;
        string? Rebase(string path, string extension)
        {
            foreach (char slash in new[] { '\\', '/' })
            {
                string suffix = slash + sourceLabel + extension;
                if (path.EndsWith(suffix, StringComparison.Ordinal)) return path[..^suffix.Length] + slash + label + extension;
            }
            return null;
        }
        string? output = Rebase(match.Groups["output"].Value, ".iso"), input = Rebase(match.Groups["input"].Value, "");
        if (output is null || input is null || !DateTime.TryParseExact(Encoding.ASCII.GetString(primary, 813, 14), "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return null;
        string time = date.ToString("ddd MMM", CultureInfo.InvariantCulture) + " " + date.Day.ToString(CultureInfo.InvariantCulture).PadLeft(2) + " " + date.ToString("HH:mm:ss yyyy", CultureInfo.InvariantCulture);
        byte[] text = Encoding.ASCII.GetBytes("MKI " + time + separator + match.Groups["prefix"].Value + label + match.Groups["middle"].Value + output + " " + input + ending);
        if (text.Length > 2048) return null; var result = new byte[2048]; text.CopyTo(result, 0); return result;
    }

    private static (byte[] Primary, long PrimaryLba, long StampLba)? ReadDescriptorSet(string path, int size, CancellationToken token)
    {
        byte[]? primary = null; long primaryLba = -1;
        for (long lba = 16; lba < 80; lba++)
        {
            token.ThrowIfCancellationRequested(); if ((lba + 1) * size > new FileInfo(path).Length) return null;
            byte[] frame = ReadFrame(path, size, lba); int user = User(frame);
            if (user < 0 || !frame.AsSpan(user + 1, 5).SequenceEqual("CD001"u8) || frame[user + 6] != 1) return null;
            if (frame[user] == 1 && primary is null) { primary = frame.AsSpan(user, 2048).ToArray(); primaryLba = lba; }
            if (frame[user] == 255) return primary is null ? null : (primary, primaryLba, lba + 1);
        }
        return null;
    }
    private static byte[] ReadFrame(string path, int size, long lba)
    { using var stream = File.OpenRead(path); stream.Position = checked(lba * size); var frame = new byte[size]; stream.ReadExactly(frame); return frame; }
    private static int User(byte[] frame) => frame.Length == 2048 ? 0 : frame.Length == 2352 && (frame[15] & 31) == 1 ? 16 :
        frame.Length == 2352 && (frame[15] & 31) == 2 && (frame[18] & 32) == 0 ? 24 : -1;
    private static bool Matches(HashCalculationResult hash, string name, string? expected) => string.IsNullOrWhiteSpace(expected) || hash.Hashes.TryGetValue(name, out var actual) && actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
    private static void ValidateHash(string? text, int length)
    { if (!string.IsNullOrWhiteSpace(text) && (text.Length != length || !text.All(char.IsAsciiHexDigit))) throw new ArgumentException("Malformed target hash."); }
}
