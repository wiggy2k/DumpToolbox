namespace DumpToolbox.Core.Tests;

public sealed class DicPayloadRuleTests
{
    [Fact]
    public void AppleFinderTailSurvivesWithXaAndZeroPadding()
    {
        byte[] xa = [0, 0, 0, 0, 9, 17, (byte)'X', (byte)'A', 0, 0, 0, 0, 0, 0];
        byte[] apple = [(byte)'A', (byte)'A', 14, 2, (byte)'T', (byte)'E', (byte)'X', (byte)'T', (byte)'d', (byte)'o', (byte)'s', (byte)'a', 1, 0];
        var semantic = xa.Concat(apple).ToArray(); var padded = new byte[4].Concat(semantic).ToArray();
        Assert.Equal(semantic, DicLogImportService.GetSemanticJolietSystemUse(padded));
        Assert.Equal(apple, DicLogImportService.GetSemanticJolietSystemUse(apple));
        padded[0] = 42; Assert.Null(DicLogImportService.GetSemanticJolietSystemUse(padded));
        apple[3] = 9; Assert.Null(DicLogImportService.GetSemanticJolietSystemUse(apple));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmbeddedNriUsesLoggedFieldsAndRequiresMatchingRequirement(bool xa)
    {
        byte[] name = System.Text.Encoding.ASCII.GetBytes("!!MS1234.NRI;1"); var record = new byte[48];
        record[0] = 48; record[32] = (byte)name.Length; name.CopyTo(record, 33); record[25] = 1;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(2), 77);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(record.AsSpan(6), 77);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(10), 1234);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(record.AsSpan(14), 1234);
        record[18] = 109; record[24] = 240;
        if (xa)
        {
            byte[] attributes = [0, 0, 0, 0, 13, 85, (byte)'X', (byte)'A', 0, 0, 0, 0, 0, 0];
            record = record.Concat(attributes).ToArray();
            record[0] = (byte)record.Length;
            record = attributes.Concat(record).ToArray();
        }
        var result = DicLogImportService.BuildJolietEmbeddedNriRecord(record, [new("!!MS1234.NRI", 77, 1234, "test")]);
        Assert.NotNull(result); Assert.Equal(xa ? 76 : 62, result.Length); Assert.Equal(109, result[18]); Assert.Equal(240, result[24]);
        if (xa) Assert.Equal(record[^14..], result[^14..]);
        Assert.Equal("!!MS1234.NRI;1", System.Text.Encoding.BigEndianUnicode.GetString(result, 33, result[32]));
        Assert.Null(DicLogImportService.BuildJolietEmbeddedNriRecord(record, [new("!!MS1234.NRI", 78, 1234, "test")]));
    }
    [Theory]
    [InlineData(3, false, true)]
    [InlineData(2, false, false)]
    [InlineData(3, true, false)]
    public void CompactedFamiliesNeedConsistentDirectoryAnchorsAndCompleteSizes(int anchorCount, bool wrongSize, bool expected)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string[] names = ["ab_one.bin", "ab_two.bin", "ab_three.bin", "gamma_extra.bin", "gamma_extra_de.bin", "gamma_extra_en.bin"];
            string[] aliases = ["ABONE.BIN", "ABTWO.BIN", "ABTHREE.BIN", "GAMMAEXT.BIN", "GAMMAEX1.BIN", "GAMMAEX2.BIN"];
            var files = names.Select((name, index) => { string path = Path.Combine(root, name); File.WriteAllBytes(path, new byte[index < 3 ? index + 1 : 4]); return new FileInfo(path); }).ToArray();
            var entries = aliases.Select((name, index) => new SkeletonContentEntry("/" + name, (uint)(30 + index), index < 3 ? index + 1 : wrongSize && index == 5 ? 5 : 4, null, null, RequiresSource: true)).ToArray();
            var inspection = new SkeletonInspectionResult("unused", "", SkeletonImageKind.Cooked2048, 2048, 0, 40, entries, "", 6, 0, SkeletonSourceKind.DiscImageCreator);
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            for (int index = 0; index < anchorCount; index++) matches[entries[index].Path] = new(entries[index], files[index].FullName, "", false, "exact", names[index]);
            SkeletonResurrectionService.MatchCompactedCollisionFamilies(inspection, matches, files, files.ToDictionary(file => file.FullName, file => file.Name), default);
            Assert.Equal(expected, matches.ContainsKey(entries[3].Path));
            if (expected) Assert.Equal(files[5].FullName, matches[entries[5].Path].SourcePath);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task RenamedNriRequiresValidSignatureAndUniqueSize(bool competing, int expected)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string files = Path.Combine(root, "files"); Directory.CreateDirectory(files);
            byte[] payload = new byte[64]; var signature = System.Text.Encoding.ASCII.GetBytes("NeroISO9.0"); payload[0] = (byte)signature.Length; signature.CopyTo(payload, 1);
            File.WriteAllBytes(Path.Combine(files, "exported.payload"), payload);
            File.WriteAllBytes(Path.Combine(files, "ordinary.bin"), new byte[64]);
            if (competing) File.WriteAllBytes(Path.Combine(files, "other.payload"), payload);
            string image = Path.Combine(root, "image.iso"); File.WriteAllBytes(image, new byte[40 * 2048]);
            var entry = new SkeletonContentEntry("/!!MS1234.NRI", 25, 64, null, null, SkeletonSpecialKind.NeroProject, RequiresSource: true);
            var inspection = new SkeletonInspectionResult(image, "", SkeletonImageKind.Cooked2048, 2048, 0, 40, [entry], "", 1, 0, SkeletonSourceKind.DiscImageCreator);
            var matches = await new SkeletonResurrectionService().MatchSourcesAsync(inspection, files, true);
            Assert.Equal(expected, matches.Count);
        }
        finally { Directory.Delete(root, true); }
    }
}
