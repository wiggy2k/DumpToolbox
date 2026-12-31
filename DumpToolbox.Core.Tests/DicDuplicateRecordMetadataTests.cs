using System.Buffers.Binary;
using System.Text;

namespace DumpToolbox.Core.Tests;

[Collection("Default rule files")]
public sealed class DicDuplicateRecordMetadataTests
{
    [Fact]
    public async Task SamePrimaryFilenameRetainsEachPhysicalRecordsNativeTimestamp()
    {
        string root = Path.Combine(Path.GetTempPath(), "dic-record-metadata-" + Guid.NewGuid().ToString("N"));
        string files = Path.Combine(root, "files"); Directory.CreateDirectory(files);
        try
        {
            var pages = Enumerable.Range(0, 64).Select(_ => new byte[2048]).ToArray();
            byte[][] times = [[99, 4, 2, 13, 14, 15, 4], [104, 9, 5, 6, 7, 8, 0]];
            for (int n = 16; n <= 17; n++)
            {
                var d = pages[n]; d[0] = (byte)(n == 16 ? 1 : 2); d[6] = 1; "CD001"u8.CopyTo(d.AsSpan(1));
                Both(d.AsSpan(80), 64); Both(d.AsSpan(132), 10); d[120] = d[123] = d[124] = d[127] = 1;
                d[129] = d[130] = 8;
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(140), n == 16 ? 20u : 22u);
                BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(148), n == 16 ? 21u : 23u);
                Record(d.AsSpan(156), n == 16 ? 24u : 25u, 2048, 2, [0], times[0]);
                if (n == 17) "%/E"u8.CopyTo(d.AsSpan(88));
            }
            pages[18][0] = 255; pages[18][6] = 1; "CD001"u8.CopyTo(pages[18].AsSpan(1));
            for (int n = 20; n <= 23; n++)
            {
                var table = pages[n]; table[0] = 1; uint extent = n < 22 ? 24u : 25u;
                if (n % 2 == 0) { BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(2), extent); BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(6), 1); }
                else { BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(2), extent); BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(6), 1); }
            }
            int pos = Record(pages[24], 24, 2048, 2, [0], times[0]);
            pos += Record(pages[24].AsSpan(pos), 24, 2048, 2, [1], times[0]);
            pos += Record(pages[24].AsSpan(pos), 30, 31, 0, "ALPHA~1.EXE;1"u8.ToArray(), times[0]);
            Record(pages[24].AsSpan(pos), 31, 47, 0, "ALPHA~1.EXE;1"u8.ToArray(), times[1]);
            string image = Path.Combine(root, "native.skeleton");
            var raw = new byte[64 * 2352];
            for (int n = 0; n < pages.Length; n++) SkeletonResurrectionService.BuildMode1Sector(n, pages[n], raw.AsSpan(n * 2352, 2352));
            File.WriteAllBytes(image, raw);
            var entries = new[] {
                new SkeletonContentEntry("/ALPHA~1.EXE", 30, 31, null, null, RequiresSource:true, PathAliases:["/ALPHA~1.EXE"], IsoOriginalPath:"/ALPHA~1.EXE"),
                new SkeletonContentEntry("/ALPHA~1.EXE;31", 31, 47, null, null, RequiresSource:true, PathAliases:["/ALPHA~1.EXE"], IsoOriginalPath:"/ALPHA~1.EXE") };
            var matches = new Dictionary<string, SkeletonSourceMatch>(); string[] names = ["alpha-first.exe", "alpha-second.exe"];
            for (int n = 0; n < entries.Length; n++)
            {
                string path = Path.Combine(files, names[n]); File.WriteAllBytes(path, new byte[entries[n].DataLength]);
                File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                matches[entries[n].Path] = new(entries[n], path, "", false, "Joliet path -> DIC primary ISO9660 record + exact size", names[n]);
            }
            string log = Path.Combine(root, "disc_volDesc.txt");
            File.WriteAllText(log, "========== LBA[000016, 0x00010]: Volume Descriptor ==========\nVolume Descriptor Type: 1\nVolume Space Size: 64\n");
            var i = new SkeletonInspectionResult(image, log, SkeletonImageKind.Raw2352, 2352, 0, 64, entries, "", 2, 0, SkeletonSourceKind.DiscImageCreator);
            var result = await new DicLogImportService().ApplyMatchedJolietNamesAsync(i, matches, files, false);
            Assert.True(result.Updated, string.Join(" | ", result.Warnings));
            Assert.Equal(0, result.DicLongAliasesUsed); // Internal qualifiers are not native long-name evidence.
            var payload = File.ReadAllBytes(image).AsSpan(25 * 2352 + 16, 2048).ToArray();
            var found = new Dictionary<string, byte[]>();
            for (int n = 0; n < payload.Length && payload[n] > 0; n += payload[n])
                if (payload[n + 32] > 1)
                    found[Encoding.BigEndianUnicode.GetString(payload, n + 33, payload[n + 32]).Replace(";1", "")] = payload.AsSpan(n + 18, 7).ToArray();
            Assert.Equal(times[0], found[names[0]]);
            Assert.Equal(times[1], found[names[1]]);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Both(Span<byte> data, uint value)
    { BinaryPrimitives.WriteUInt32LittleEndian(data, value); BinaryPrimitives.WriteUInt32BigEndian(data[4..], value); }
    private static int Record(Span<byte> data, uint extent, uint bytes, byte flags, byte[] name, byte[] time)
    {
        int length = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0); data = data[..length]; data.Clear();
        data[0] = (byte)length; Both(data[2..], extent); Both(data[10..], bytes); time.CopyTo(data[18..]);
        data[25] = flags; data[28] = data[31] = 1; data[32] = (byte)name.Length; name.CopyTo(data[33..]); return length;
    }
}
