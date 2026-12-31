using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    private static DicVolumeInfo TryUseLoggedJolietFiles(
        DicVolumeInfo volume,
        IReadOnlyDictionary<long, byte[]> metadata,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        foreach (byte[] descriptor in metadata.OrderBy(pair => pair.Key).Select(pair => pair.Value))
        {
            if (descriptor.Length != CookedSectorSize || descriptor[0] != 2 ||
                !descriptor.AsSpan(1, 5).SequenceEqual("CD001"u8) ||
                descriptor[88] != 0x25 || descriptor[89] != 0x2F ||
                descriptor[90] is not (0x40 or 0x43 or 0x45))
                continue;

            var files = new List<DicFileRecord>();
            var donorOnly = new List<DicFileRecord>();
            var directorySectors = new HashSet<long>();
            var visited = new HashSet<(uint Lba, uint Length)>();
            int sequence = 0;

            bool ReadDirectory(uint lba, uint length, string parent, int depth)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (depth > 256 || length == 0 || length > 64 * 1024 * 1024)
                    return false;
                if (!visited.Add((lba, length)))
                    return true;
                byte[] data = new byte[checked((int)length)];
                for (int offset = 0; offset < data.Length; offset += CookedSectorSize)
                {
                    long sectorLba = (long)lba + offset / CookedSectorSize;
                    if (!metadata.TryGetValue(sectorLba, out byte[]? sector))
                        return false;
                    sector.AsSpan(0, Math.Min(CookedSectorSize, data.Length - offset)).CopyTo(data.AsSpan(offset));
                    directorySectors.Add(sectorLba);
                }
                for (int offset = 0; offset < data.Length;)
                {
                    int recordLength = data[offset];
                    if (recordLength == 0)
                    {
                        offset = (offset / CookedSectorSize + 1) * CookedSectorSize;
                        continue;
                    }
                    if (recordLength < 34 || offset + recordLength > data.Length ||
                        offset % CookedSectorSize + recordLength > CookedSectorSize)
                        return false;
                    ReadOnlySpan<byte> record = data.AsSpan(offset, recordLength);
                    int identifierLength = record[32];
                    if (identifierLength == 0 || 33 + identifierLength > recordLength)
                        return false;
                    bool dot = identifierLength == 1 && record[33] is 0 or 1;
                    if (!dot)
                    {
                        if (identifierLength % 2 != 0)
                            return false;
                        string name = Encoding.BigEndianUnicode.GetString(record.Slice(33, identifierLength));
                        if (name.Contains('\0') || name.Contains('/') || name.Contains('\\'))
                            return false;
                        string path = NormalizeIsoPath(parent.TrimEnd('/') + "/" + name);
                        uint extent = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(2, 4));
                        uint size = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(10, 4));
                        byte xar = record[1];
                        var flags = (IsoDirectoryRecordFlags)record[25];
                        DateTimeOffset? time = null;
                        try
                        {
                            time = new DateTimeOffset(1900 + record[18], record[19], record[20],
                                record[21], record[22], record[23], TimeSpan.FromMinutes((sbyte)record[24] * 15));
                        }
                        catch (ArgumentException) { }
                        var file = new DicFileRecord(path, extent, size, xar, record[26], record[27],
                            RecordingTime: time, Flags: flags, Sequence: sequence++);
                        if ((flags & IsoDirectoryRecordFlags.Directory) != 0)
                        {
                            if (xar > 0) donorOnly.Add(file);
                            if (!ReadDirectory(checked(extent + xar), size, path, depth + 1))
                                return false;
                        }
                        else files.Add(file);
                    }
                    offset += recordLength;
                }
                return true;
            }

            uint root = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(158, 4));
            uint rootLength = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(166, 4));
            if (!ReadDirectory(checked(root + descriptor[157]), rootLength, "/", 0) || files.Count == 0)
                continue;

            warnings.Add($"No primary ISO9660 files were logged. Recovered {files.Count:N0} file record(s) " +
                "from the complete Joliet directory tree captured in mainInfo.txt; original primary root " +
                "and Joliet metadata are preserved without rewriting the filesystem.");
            return volume with
            {
                Files = files,
                DonorOnlyRecords = volume.DonorOnlyRecords.Concat(donorOnly).ToArray(),
                MetadataLbas = volume.MetadataLbas.Concat(directorySectors).ToHashSet()
            };
        }
        return volume;
    }
}
