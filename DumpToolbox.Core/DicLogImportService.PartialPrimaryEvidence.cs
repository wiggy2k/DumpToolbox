namespace DumpToolbox.Core;

internal sealed record DicPartialPrimaryFile(string Path, uint Extent, long Length,
    byte Xar, byte Unit, byte Gap, byte Flags, DateTimeOffset? Time);
internal sealed record DicPartialPrimaryPath(string Path, uint Extent);
internal sealed record DicPartialPrimaryEvidence(Dictionary<long, byte[]> Captures,
    IReadOnlyList<DicPartialPrimaryFile> Files, IReadOnlyList<DicPartialPrimaryPath> Paths);

public sealed partial class DicLogImportService
{
    internal static DicPartialPrimaryEvidence? ReadPartialPrimaryEvidence(
        SkeletonInspectionResult inspection, CancellationToken token)
    {
        string[] volumes = (inspection.CompanionPaths ?? []).Where(p =>
            p.EndsWith("_volDesc.txt", StringComparison.OrdinalIgnoreCase)).ToArray();
        string[] mains = (inspection.CompanionPaths ?? []).Where(p =>
            p.EndsWith("_mainInfo.txt", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (volumes.Length != 1 || mains.Length != 1 ||
            !File.Exists(volumes[0]) || !File.Exists(mains[0]) ||
            new FileInfo(volumes[0]).Length > 64L * 1024 * 1024 ||
            new FileInfo(mains[0]).Length > 128L * 1024 * 1024 ||
            !string.Equals(Path.GetFullPath(volumes[0])[..^"_volDesc.txt".Length],
                Path.GetFullPath(mains[0])[..^"_mainInfo.txt".Length], StringComparison.OrdinalIgnoreCase))
            return null;
        var volume = ParseVolumeDescription(volumes[0], token);
        if (volume.Files.Count == 0 || volume.PrimaryPathTableRecords.Count is < 2 or > 4096)
            return null;
        var captures = ParseMainInfoMetadata(mains[0], token);
        if (captures.Any(p => p.Key < 0 || p.Key >= inspection.SectorCount || p.Value.Length != 2048))
            return null;
        var warnings = new List<string>();
        var supplementary = TryUseLoggedJolietFiles(volume, captures, warnings, token);
        if (ReferenceEquals(volume, supplementary) || supplementary.Files.Count <= volume.Files.Count ||
            supplementary.Files.Count > 100_000)
            return null;

        var paths = new List<DicPartialPrimaryPath>();
        foreach (var row in volume.PrimaryPathTableRecords)
        {
            token.ThrowIfCancellationRequested();
            int index = paths.Count;
            if (row.ExtendedAttributeLength != 0 || row.ExtentLba >= inspection.SectorCount ||
                row.Identifier.Length != row.IdentifierLength || row.ParentDirectoryNumber < 1 ||
                (index == 0 ? row.ParentDirectoryNumber != 1 || row.Identifier is not [0] :
                    row.ParentDirectoryNumber > index || row.Identifier.Any(b => b < 0x21 || b > 0x7e || b is (byte)'/' or (byte)'\\')))
                return null;
            string path = index == 0 ? "/" : paths[row.ParentDirectoryNumber - 1].Path.TrimEnd('/') + "/" +
                System.Text.Encoding.ASCII.GetString(row.Identifier);
            if (paths.Any(p => p.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) return null;
            paths.Add(new(path, row.ExtentLba));
        }
        return new(captures, supplementary.Files.Select(f => new DicPartialPrimaryFile(f.Path,
            checked((uint)f.ExtentLba), f.DataLength, checked((byte)f.ExtendedAttributeRecordLength),
            checked((byte)f.FileUnitSize), checked((byte)f.InterleaveGapSize), (byte)f.Flags,
            f.RecordingTime)).ToArray(), paths);
    }
}
