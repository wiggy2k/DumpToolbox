using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class JolietBeforePrimaryTests
{
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public async Task LoggedPrimaryPairsSupplyIndependentDotFlagsAndBeforePrimaryGeometry(bool separateRoot, bool childrenAfter, bool paddedPathTable, bool repeatedPaddedPrimary)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var pvd = new byte[2048]; pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Both(pvd.AsSpan(80), 60); Both(pvd.AsSpan(132), repeatedPaddedPrimary ? 28u : 24u); BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), 21);
            BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148), 22); Record(pvd, 156, 24, 2048, 2, [0]);
            var svd = (byte[])pvd.Clone(); svd[0] = 2; "%/E"u8.CopyTo(svd.AsSpan(88)); Both(svd.AsSpan(132), paddedPathTable ? 38u : 28u);
            BinaryPrimitives.WriteUInt32LittleEndian(svd.AsSpan(140), separateRoot ? 20u : 19u); BinaryPrimitives.WriteUInt32BigEndian(svd.AsSpan(148), separateRoot ? 23u : 20u);
            Record(svd, 156, separateRoot ? 19u : 23u, 2048, 2, [0]);
            var parent = new byte[2048]; int p = Record(parent, 0, 24, 2048, 2, [0]); p += Record(parent, p, 24, 2048, 2, [1]);
            Record(parent, p, 26, 2048, 2, "CHILD"u8.ToArray());
            var child = new byte[2048]; p = Record(child, 0, 26, 2048, 3, [0]); p += Record(child, p, 24, 2048, 2, [1]);
            Record(child, p, childrenAfter ? 25u : 30u, 4, 0, "PAYLOAD.DAT;1"u8.ToArray());
            var table = new byte[2048]; table[0] = 1; BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(2), 24); table[6] = 1;
            table[10] = 5; BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(12), 26); table[16] = 1; "CHILD"u8.CopyTo(table.AsSpan(18));
            var text = new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach (var (lba, data) in new[] { (16, pvd), (17, svd), (21, table), (24, parent), (26, child) })
            {
                text.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Main Channel ==========");
                for (int offset = 0; offset < 2048; offset += 16)
                    text.AppendLine($"{offset:X4} : " + string.Join(" ", data.AsSpan(offset, 16).ToArray().Select(b => b.ToString("X2"))));
            }
            File.WriteAllText(Path.Combine(root, "disc_mainInfo.txt"), text.ToString());
            File.WriteAllText(Path.Combine(root, "disc_volDesc.txt"), """
                ========== LBA[000016, 0x00010]: Volume Descriptor ==========
                Volume Descriptor Type: 1
                Volume Identifier: TEST
                Volume Space Size: 60
                Path Table Size: 24
                Location of Occurrence of Path Table: 21
                ========== LBA[000021, 0x00015]: Path Table Record ==========
                Length of Directory Identifier: 1
                Position of Extent: 24
                Number of Upper Directory: 1
                Directory Identifier: 0
                Length of Directory Identifier: 5
                Position of Extent: 26
                Number of Upper Directory: 1
                Directory Identifier: CHILD
                ========== LBA[000026, 0x0001a]: Directory Record ==========
                Length of Directory Record: 46
                Location of Extent: 30
                Data Length: 4
                File Flags: 0
                File Identifier: PAYLOAD.DAT;1
                FullPath: /CHILD/PAYLOAD.DAT
                """.Replace("Location of Extent: 30", "Location of Extent: " + (childrenAfter ? "25" : "30")));
            if (repeatedPaddedPrimary)
            {
                string path = Path.Combine(root, "disc_volDesc.txt");
                string volumeLog = File.ReadAllText(path).Replace("Path Table Size: 24", "Path Table Size: 28")
                    .Replace("Directory Identifier: 0", "Directory Identifier: \0");
                string duplicate = "========== LBA[000021, 0x00015]: Path Table Record ==========\nLength of Directory Identifier: 1\nPosition of Extent: 24\nNumber of Upper Directory: 1\nDirectory Identifier: \0\nLength of Directory Identifier: 5\nPosition of Extent: 26\nNumber of Upper Directory: 1\nDirectory Identifier: CHILD\n";
                File.WriteAllText(path, volumeLog.Replace("========== LBA[000026", "Length of Directory Identifier: 0\n" + duplicate + "Length of Directory Identifier: 0\n========== LBA[000026"));
            }
            string files = Path.Combine(root, "files"); Directory.CreateDirectory(Path.Combine(files, "Child"));
            File.WriteAllBytes(Path.Combine(files, "Child", "PAYLOAD.DAT"), [1, 2, 3, 4]);
            var importer = new DicLogImportService(); var imported = await importer.ImportAsync(root);
            var matches = await new SkeletonResurrectionService().MatchSourcesAsync(imported.Inspection, files, true, false, false);
            var update = await importer.ApplyMatchedJolietNamesAsync(imported.Inspection, matches, files, true);
            Assert.True(update.Updated, string.Join("\n", update.Warnings));
            // An SVD-proven negative fixed offset proves the same before-primary
            // placement. The byte/geometry assertions below remain authoritative.
            Assert.Contains(update.Warnings, w => separateRoot
                ? w.Contains("independently logged SVD root")
                : w.Contains("precede their corresponding primary") || w.Contains("SVD-proven fixed-offset primary/supplementary layout"));
            var image = File.ReadAllBytes(imported.Inspection.SkeletonPath);
            int svdUser = image[17 * 2352 + 15] == 1 ? 16 : 24;
            Assert.Equal(paddedPathTable ? 38u : 28u,
                BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(17 * 2352 + svdUser + 132, 4)));
            int user = image[(childrenAfter ? 27 : 25) * 2352 + 15] == 1 ? 16 : 24;
            Assert.Equal(3, image[(childrenAfter ? 27 : 25) * 2352 + user + 25]);
            Assert.Equal(2, image[(childrenAfter ? 27 : 25) * 2352 + user + 34 + 25]);
            Assert.Equal(child, image.AsSpan(26 * 2352 + user, 2048).ToArray());
        }
        finally { Directory.Delete(root, true); }
    }
    private static void Both(Span<byte> bytes, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value); }
    private static int Record(byte[] bytes, int offset, uint lba, uint length, byte flags, byte[] name)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); var r = bytes.AsSpan(offset, size); r.Clear(); r[0] = (byte)size;
        Both(r[2..], lba); Both(r[10..], length); r[18] = 101; r[19] = 6; r[20] = 16; r[25] = flags; r[28] = 1; r[31] = 1;
        r[32] = (byte)name.Length; name.CopyTo(r[33..]); return size;
    }
}



