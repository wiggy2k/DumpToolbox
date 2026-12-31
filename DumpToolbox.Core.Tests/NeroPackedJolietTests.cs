using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class NeroPackedJolietTests
{
    [Theory]
    [InlineData("TOAST ISO9660 BUILDER", 0, true, false)]
    [InlineData("OTHER", 0, false, true)]
    [InlineData("NERO___BURNING_ROM", 0, true, false)]
    [InlineData("OTHER", 0, false, false)]
    [InlineData("NERO___BURNING_ROM", 1, false, false)]
    [InlineData("", 0, true, false)]
    [InlineData("", 1, false, false)]
    [InlineData("STOMP RECORDNOW MAX - BUILD 4.5.000", 0, false, false)]
    [InlineData("SONIC RECORDNOW MAX - BUILD 4.60.000", 0, false, false)]
    [InlineData("PRASSI PRIMODVD 2.0 - BUILD 2.0.745", 0, false, false)]
    public async Task PackedDirectoryOrderUsesJolietNamesInsteadOfTranslatedPrimaryAliases(string application, int gap, bool packed, bool recordAllocation)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sectors = new Dictionary<int, byte[]>();
            byte[] Sector(int lba) => sectors[lba] = new byte[2048];
            var pvd = Sector(16); pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Both(pvd.AsSpan(80), 40); Both(pvd.AsSpan(132), 44);
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), 19);
            Encoding.ASCII.GetBytes(application).CopyTo(pvd, 574);
            Record(pvd, 156, 20, 2048, 2, [0]);
            var svd = Sector(17); pvd.CopyTo(svd, 0); svd[0] = 2; "%/E"u8.CopyTo(svd.AsSpan(88));
            Both(svd.AsSpan(132), 60); BinaryPrimitives.WriteUInt32LittleEndian(svd.AsSpan(140), (uint)(29 + gap));
            BinaryPrimitives.WriteUInt32BigEndian(svd.AsSpan(148), (uint)(30 + gap)); Record(svd, 156, 25, 2048, 2, [0]);
            var table = Sector(19); int position = 0;
            foreach (var (lba, name) in new[] { (20u, new byte[] { 0 }), (21u, "A"u8.ToArray()), (22u, "B"u8.ToArray()), (23u, "CHILD"u8.ToArray()) })
            {
                table[position] = (byte)name.Length; BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(position + 2), lba);
                table[position + 6] = lba == 23 ? (byte)3 : (byte)1; name.CopyTo(table, position + 8); position += 8 + name.Length + name.Length % 2;
            }
            var parent = Sector(20); position = Record(parent, 0, 20, 2048, 2, [0]);
            position += Record(parent, position, 20, 2048, 2, [1]);
            position += Record(parent, position, 21, 2048, 2, "A"u8.ToArray());
            Record(parent, position, 22, 2048, 2, "B"u8.ToArray());
            var intermediate = Sector(22); position = Record(intermediate, 0, 22, 2048, 2, [0]);
            position += Record(intermediate, position, 20, 2048, 2, [1]);
            Record(intermediate, position, 23, 2048, 2, "CHILD"u8.ToArray());
            foreach (var (lba, file, bytes) in new[] { (21, 35u, 3u), (23, 36u, 4u) })
            {
                var child = Sector(lba); position = Record(child, 0, (uint)lba, 2048, 2, [0]);
                position += Record(child, position, lba == 23 ? 22u : 20u, 2048, 2, [1]);
                Record(child, position, file, bytes, 0, "FILE.BIN;1"u8.ToArray());
            }
            sectors[21][20]=17; // Own date differs from the logged parent-link date.
            if (application.Length == 0)
            {
                "CD-XA001"u8.CopyTo(pvd.AsSpan(1024));
                foreach (int lba in new[] { 20, 21, 22, 23 })
                {
                    var original=sectors[lba];var extended=new byte[2048];int source=0,destination=0;
                    while(original[source]!=0)
                    {
                        int length=original[source];Array.Copy(original,source,extended,destination,length);
                        extended[destination]=(byte)(length+14);extended[destination+length+4]=(byte)((original[source+25]&2)!=0?0x8d:0x0d);
                        extended[destination+length+5]=0x55;extended[destination+length+6]=(byte)'X';extended[destination+length+7]=(byte)'A';
                        source+=length;destination+=length+14;
                    }
                    sectors[lba]=extended;
                }
            }
            var log = new StringBuilder("========== Check Volume Descriptor ==========\n");
            foreach (var pair in sectors)
            {
                log.AppendLine($"========== LBA[{pair.Key:D6}, 0x{pair.Key:x5}]: Main Channel ==========");
                for (int offset = 0; offset < 2048; offset += 16)
                    log.AppendLine($"{offset:X4} : " + Convert.ToHexString(pair.Value.AsSpan(offset, 16)).Chunk(2).Select(x => new string(x)).Aggregate((a, b) => a + " " + b));
            }
            File.WriteAllText(Path.Combine(root, "disc_mainInfo.txt"), log.ToString());
            File.WriteAllText(Path.Combine(root, "disc_volDesc.txt"), "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 40\nPath Table Size: 44\nLocation of Occurrence of Path Table: 19\n");
            var records = new StringBuilder("========== LBA[000019, 0x00013]: Path Table Record ==========\n");
            foreach (var (extent, name) in new[] { (20, "0"), (21, "A"), (22, "B"), (23, "CHILD") })
                records.AppendLine($"Length of Directory Identifier: {name.Length}\nPosition of Extent: {extent}\nNumber of Upper Directory: {(extent == 23 ? 3 : 1)}\nDirectory Identifier: {name}");
            foreach (var (lba, extent, bytes, name) in new[] { (21, 35, 3, "A"), (23, 36, 4, "B/CHILD") })
                records.AppendLine($"========== LBA[{lba:D6}, 0x{lba:x5}]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: {extent}\nData Length: {bytes}\nFile Flags: 0\nFile Identifier: FILE.BIN;1\nFullPath: /{name}/FILE.BIN");
            File.AppendAllText(Path.Combine(root, "disc_volDesc.txt"), records.ToString());
            string files = Path.Combine(root, "files"); string alpha = recordAllocation ? "alpha" : "Alpha", zoo = recordAllocation ? "Zebra" : "zoo";
            Directory.CreateDirectory(Path.Combine(files, zoo)); Directory.CreateDirectory(Path.Combine(files, alpha, "Child"));
            File.WriteAllBytes(Path.Combine(files, zoo, "FILE.BIN"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(files, alpha, "Child", "FILE.BIN"), [4, 5, 6, 7]);
            var importer = new DicLogImportService(); var imported = await importer.ImportAsync(root);
            // Use validated file identities to isolate namespace placement from source matching.
            var matches = imported.Inspection.Entries.Where(entry => entry.RequiresSource && entry.SpecialKind == SkeletonSpecialKind.None)
                .ToDictionary(entry => entry.Path, entry =>
                {
                    string relative = entry.ExtentLba == 35 ? Path.Combine(zoo, "FILE.BIN") : Path.Combine(alpha, "Child", "FILE.BIN");
                    string source = Path.Combine(files, relative);
                    return new SkeletonSourceMatch(entry, source,
                        Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(source))), false,
                        SourceRelativePath: relative);
                });
                        var variation = recordAllocation ? new DumpToolbox.Core.Mastering.JolietNamingVariation(
                DumpToolbox.Core.Mastering.JolietRecordOrdering.CaseSensitiveUcs2Identifier,
                DumpToolbox.Core.Mastering.JolietPathTableOrdering.CaseInsensitiveUcs2Identifier, true,
                DumpToolbox.Core.Mastering.JolietNameShortening.Preserve, false,
                DirectoryAllocation: DumpToolbox.Core.Mastering.JolietDirectoryAllocation.ContiguousDepthFirst,
                AllocateDirectoriesInRecordOrder: true) : null;
            var update = await importer.ApplyMatchedJolietNamesAsync(imported.Inspection, matches, files, true,
                recordOrderingOverride: variation?.RecordOrdering, pathTableOrderingOverride: variation?.PathTableOrdering, namingVariation: variation);
            Assert.True(update.Updated, string.Join("\n", update.Warnings));
            Assert.Equal(packed, update.Warnings.Any(w => w.Contains("Nero formatter fingerprint") || w.Contains("anonymous XA formatter") || w.Contains("Toast formatter fingerprint")));
            byte[] image = File.ReadAllBytes(imported.Inspection.SkeletonPath);
            int user = image[26 * 2352 + 15] == 1 ? 16 : 24;
            uint FirstChildExtent(int lba)
            {
                int start=lba*2352+user,offset=image[start];offset+=image[start+offset];
                return BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(start+offset+2));
            }
            Assert.Equal(recordAllocation ? 35u : packed ? 27u : 35u, FirstChildExtent(26));
            Assert.Equal(recordAllocation ? 28u : packed ? 36u : 28u, FirstChildExtent(27));
            Assert.Equal(recordAllocation ? 36u : packed ? 35u : 36u, FirstChildExtent(28));
            if (recordAllocation)
            {
                int tableCursor = (29 + gap) * 2352 + user + 10;
                Assert.Equal("alpha", Encoding.BigEndianUnicode.GetString(image, tableCursor + 8, image[tableCursor]));
                Assert.Equal(27u, BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(tableCursor + 2)));
                // The tableCursor lists alpha first, while record-order DFS allocated Zebra first.
                tableCursor += 8 + image[tableCursor] + image[tableCursor] % 2;
                Assert.Equal("Zebra", Encoding.BigEndianUnicode.GetString(image, tableCursor + 8, image[tableCursor]));
                Assert.Equal(26u, BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(tableCursor + 2)));
            }
            if(application.Contains("RECORDNOW") || application.Contains("PRIMODVD"))
            {
                int start=26*2352+user;
                Assert.Equal(17,image[start+20]);
                Assert.Equal(application.StartsWith("SONIC")?16:17,image[start+image[start]+20]);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task EasyCdPackedWindowPreservesVersionsWhenSupplementaryDirectoryGrows(int gap, bool packed)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sectors = new Dictionary<int, byte[]>();
            var pvd = sectors[16] = new byte[2048];
            pvd[0] = 1; "CD001"u8.CopyTo(pvd.AsSpan(1)); pvd[6] = 1;
            Both(pvd.AsSpan(80), 100); Both(pvd.AsSpan(132), 30);
            BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140), 19);
            Encoding.ASCII.GetBytes("EASY CD CREATOR 5.0 (314)").CopyTo(pvd, 574);
            Record(pvd, 156, 20, 2048, 2, [0]);
            var svd = sectors[17] = (byte[])pvd.Clone(); svd[0] = 2;
            "%/E"u8.CopyTo(svd.AsSpan(88));
            BinaryPrimitives.WriteUInt32LittleEndian(svd.AsSpan(140), (uint)(29 + gap));
            Record(svd, 156, 25, 2048, 2, [0]);
            var parent = sectors[20] = new byte[2048];
            int pos = Record(parent, 0, 20, 2048, 2, [0]);
            pos += Record(parent, pos, 20, 2048, 2, [1]);
            pos += Record(parent, pos, 21, 2048, 2, "A"u8.ToArray());
            Record(parent, pos, 22, 2048, 2, "B"u8.ToArray());
            foreach (int lba in new[] { 21, 22 })
            {
                var data = sectors[lba] = new byte[2048];
                pos = Record(data, 0, (uint)lba, 2048, 2, [0]);
                pos += Record(data, pos, 20, 2048, 2, [1]);
                if (lba == 21)
                    for (int i = 0; i < 25; i++)
                        pos += Record(data, pos, (uint)(40 + i), 1, 0, Encoding.ASCII.GetBytes($"F{i:D2}.BIN;1"));
            }
            var log = new StringBuilder();
            foreach (var pair in sectors)
            {
                log.AppendLine($"========== LBA[{pair.Key:D6}, 0x{pair.Key:x5}]: Main Channel ==========");
                for (int offset = 0; offset < 2048; offset += 16)
                    log.AppendLine($"{offset:X4} : " + string.Join(" ", pair.Value.AsSpan(offset, 16).ToArray().Select(b => b.ToString("X2"))));
            }
            File.WriteAllText(Path.Combine(root, "disc_mainInfo.txt"), log.ToString());
            var records = new StringBuilder("========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Identifier: TEST\nVolume Space Size: 100\nPath Table Size: 30\nLocation of Occurrence of Path Table: 19\n========== LBA[000019, 0x00013]: Path Table Record ==========\n");
            foreach (var (lba, name) in new[] { (20, "0"), (21, "A"), (22, "B") })
                records.AppendLine($"Length of Directory Identifier: 1\nPosition of Extent: {lba}\nNumber of Upper Directory: 1\nDirectory Identifier: {name}");
            for (int i = 0; i < 25; i++)
                records.AppendLine($"========== LBA[000021, 0x00015]: Directory Record ==========\nLength of Directory Record: 44\nLocation of Extent: {40 + i}\nData Length: 1\nFile Flags: 0\nFile Identifier: F{i:D2}.BIN;1\nFullPath: /A/F{i:D2}.BIN");
            File.WriteAllText(Path.Combine(root, "disc_volDesc.txt"), records.ToString());
            string files = Path.Combine(root, "files");
            Directory.CreateDirectory(Path.Combine(files, "A"));
            Directory.CreateDirectory(Path.Combine(files, "B"));
            var importer = new DicLogImportService();
            var imported = await importer.ImportAsync(root);
            var matches = imported.Inspection.Entries.Where(e => e.RequiresSource && e.SpecialKind == SkeletonSpecialKind.None)
                .ToDictionary(e => e.Path, e =>
                {
                    string relative = Path.Combine("A", $"Long supplementary filename {e.ExtentLba:D2}.bin");
                    string source = Path.Combine(files, relative); File.WriteAllBytes(source, [1]);
                    return new SkeletonSourceMatch(e, source, "", false, SourceRelativePath: relative);
                });
            var update = await importer.ApplyMatchedJolietNamesAsync(imported.Inspection, matches, files, true);
            Assert.True(update.Updated, string.Join("\n", update.Warnings));
            Assert.Equal(packed, update.Warnings.Any(w => w.Contains("Easy CD Creator formatter fingerprint")));
            if (packed)
            {
                byte[] image = File.ReadAllBytes(imported.Inspection.SkeletonPath);
                int user = image[25 * 2352 + 15] == 1 ? 16 : 24;
                int start = 25 * 2352 + user;
                int offset = image[start]; offset += image[start + offset];
                offset += image[start + offset];
                Assert.Equal(28u, BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(start + offset + 2)));
                start = 26 * 2352 + user; offset = image[start]; offset += image[start + offset];
                Assert.EndsWith(";1", Encoding.BigEndianUnicode.GetString(image, start + offset + 33, image[start + offset + 32]));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Both(Span<byte> bytes, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); BinaryPrimitives.WriteUInt32BigEndian(bytes[4..], value); }
    private static int Record(byte[] data, int offset, uint extent, uint length, byte flags, byte[] name)
    {
        int size = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); var record = data.AsSpan(offset, size); record.Clear();
        record[0] = (byte)size; Both(record[2..], extent); Both(record[10..], length);
        record[18] = 101; record[19] = 6; record[20] = 16; record[25] = flags; record[28] = record[31] = 1;
        record[32] = (byte)name.Length; name.CopyTo(record[33..]); return size;
    }
}


