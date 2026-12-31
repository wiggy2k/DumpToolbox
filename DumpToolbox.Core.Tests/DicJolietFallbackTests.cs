using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core;

namespace DumpToolbox.Core.Tests;

public sealed class DicJolietFallbackTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportsExactJolietFilesAndPreservesEmptyPrimaryRoot(bool omitChildSector)
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-joliet-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const int sectors = 40;
            byte[] pvd = new byte[2048];
            pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(80), sectors);
            Record(pvd, 156, 39, 2048, 2, [0]);
            byte[] svd = (byte[])pvd.Clone(); svd[0] = 2;
            "%/@"u8.CopyTo(svd.AsSpan(88));
            Record(svd, 156, 21, 2048, 2, [0]);
            byte[] directory = new byte[2048];
            int offset = Record(directory, 0, 21, 2048, 2, [0]);
            offset += Record(directory, offset, 21, 2048, 2, [1]);
            Record(directory, offset, 22, 2048, 2, Encoding.BigEndianUnicode.GetBytes("Données"));
            byte[] child = new byte[2048];
            offset = Record(child, 0, 22, 2048, 2, [0]);
            offset += Record(child, offset, 21, 2048, 2, [1]);
            Record(child, offset, 24, 4, 0, Encoding.BigEndianUnicode.GetBytes("été.bin;1"));
            await File.WriteAllTextAsync(Path.Combine(root, "disc_volDesc.txt"),
                "========== LBA[000016, 0x00010]: Volume Descriptor ==========\n" +
                "Volume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 40\n");
            var main = new StringBuilder();
            main.AppendLine("========== OpCode[0xd8]: SubCode[8]: Check Drive + CD offset ==========");
            // Named headings, rather than another OpCode, end older offset sections.
            main.AppendLine("========== Check Volume Descriptor ==========");
            Dump(main, 16, pvd); Dump(main, 18, svd); Dump(main, 21, directory);
            if (!omitChildSector) Dump(main, 22, child);
            Dump(main, 39, new byte[2048]);
            await File.WriteAllTextAsync(Path.Combine(root, "disc_mainInfo.txt"), main.ToString());
            var service = new DicLogImportService();
            if (omitChildSector)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.ImportAsync(root));
                return;
            }
            var imported = await service.ImportAsync(root);
            var entry = Assert.Single(imported.Inspection.Entries);
            Assert.Equal("/Données/été.bin", entry.Path);
            Assert.Equal(24u, entry.ExtentLba);
            Assert.Equal(4, entry.DataLength);
            Assert.Contains(imported.Warnings, w => w.Contains("complete Joliet directory tree"));
            byte[] image = await File.ReadAllBytesAsync(imported.Inspection.SkeletonPath);
            Assert.Equal(pvd, image.AsSpan(16 * 2352 + 16, 2048).ToArray());
            Assert.Equal(svd, image.AsSpan(18 * 2352 + 16, 2048).ToArray());
            Assert.Equal(directory, image.AsSpan(21 * 2352 + 16, 2048).ToArray());
            Assert.Equal(child, image.AsSpan(22 * 2352 + 16, 2048).ToArray());
            Assert.All(image.AsSpan(39 * 2352 + 16, 2048).ToArray(), b => Assert.Equal(0, b));
            string sources = Path.Combine(root, "sources");
            Directory.CreateDirectory(Path.Combine(sources, "Données"));
            await File.WriteAllBytesAsync(Path.Combine(sources, "Données", "été.bin"), [1, 2, 3, 4]);
            var matches = await new SkeletonResurrectionService().MatchSourcesAsync(imported.Inspection, sources, true);
            Assert.Contains(entry.Path, matches.Keys);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Dump(StringBuilder text, int lba, byte[] data)
    {
        text.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Main Channel ==========");
        for (int offset = 0; offset < data.Length; offset += 16)
            text.AppendLine($"{offset:X4} : " + string.Join(" ", data.AsSpan(offset, 16).ToArray().Select(b => b.ToString("X2"))));
    }

    private static int Record(byte[] data, int offset, uint lba, uint length, byte flags, byte[] name)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0);
        var record = data.AsSpan(offset, size); record.Clear(); record[0] = (byte)size;
        BinaryPrimitives.WriteUInt32LittleEndian(record[2..], lba);
        BinaryPrimitives.WriteUInt32BigEndian(record[6..], lba);
        BinaryPrimitives.WriteUInt32LittleEndian(record[10..], length);
        BinaryPrimitives.WriteUInt32BigEndian(record[14..], length);
        record[18] = 103; record[19] = 8; record[20] = 26;
        record[25] = flags; record[28] = 1; record[31] = 1;
        record[32] = (byte)name.Length; name.CopyTo(record[33..]); return size;
    }
}