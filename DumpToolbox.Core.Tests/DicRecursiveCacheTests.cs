using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class DicRecursiveCacheTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void PrefixCanCrossTwoEarlierPayloadGenerations(bool missingSource, bool captured)
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] image = new byte[500 * 2352]; var random = new Random(872);
            for (int lba = 0; lba < 500; lba++)
            {
                byte[] payload = new byte[2048]; random.NextBytes(payload);
                SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 8, 0, image.AsSpan(lba * 2352, 2352));
            }
            File.WriteAllBytes(path, image);
            var entry = new SkeletonContentEntry("/file.dat", 100, 300L * 2048 + 4, null, null, RequiresSource: true);
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 500,
                [entry], "", 0, 0, SkeletonSourceKind.DiscImageCreator)
            { DicExactMainInfoLbas = captured ? new HashSet<long> { 400 } : null };
            var matches = new Dictionary<string, SkeletonSourceMatch>();
            if (!missingSource) matches[entry.Path] = new(entry, "file.dat", "", false);
            var rule = new EofSlackRule("fixture", "fixture", "EASY CD CREATOR", "", "", 27, "test",
                BufferSectorCount: 27, BufferSectorOffsetStep: -4);
            var patches = SkeletonResurrectionService.PreviewMasteringEofResidueRule(inspection, matches, path, rule,
                default, out _, recursivePrefix: true);
            if (missingSource || captured) { Assert.Empty(patches); return; }
            byte[] expected = image.AsSpan(400 * 2352, 2352).ToArray();
            SkeletonResurrectionService.CopyBufferedEofResidue(image.AsSpan(373 * 2352, 2352), expected, 24, 24, 4, -84);
            // Independently calculated split: generation 4 ends at byte 2047;
            // the remaining 24 bytes come from generation 5, offset 1964.
            image.AsSpan(291 * 2352 + 24 + 2000, 48).CopyTo(expected.AsSpan(28));
            image.AsSpan(264 * 2352 + 24 + 1964, 24).CopyTo(expected.AsSpan(76));
            SkeletonResurrectionService.RebuildForm1ProtectionFields(expected);
            Assert.Equal(expected, Assert.Single(patches).Replacement);
            Assert.Equal(image, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EncodedAliasNeedsMatchingSourceBytes(bool correct)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string alias = Encoding.Latin1.GetString(Encoding.GetEncoding(932).GetBytes("プレイ")) + "~1.HTM";
        Assert.Equal(correct, DicMultibyteAliasOrderRecoveryService.IsEncodedAlias(alias,
            correct ? "プレイングマニュアル.html" : "別の文書.html"));
        Assert.False(DicMultibyteAliasOrderRecoveryService.IsEncodedAlias("PLAIN~1.HTM", "プレイングマニュアル.html"));
    }

    [Fact]
    public void LocalOrderingCandidateCannotChangeRecordContentsOrUnrelatedDirectories()
    {
        static byte[] Record(string name, uint lba, uint size)
        {
            byte[] id = Encoding.BigEndianUnicode.GetBytes(name);
            var r = new byte[(33 + id.Length + 1) & ~1]; r[0] = (byte)r.Length;
            BitConverter.GetBytes(lba).CopyTo(r, 2); BitConverter.GetBytes(size).CopyTo(r, 10);
            r[32] = (byte)id.Length; id.CopyTo(r, 33); return r;
        }
        byte[] self = new byte[34]; self[0] = 34; self[32] = 1; BitConverter.GetBytes(2048u).CopyTo(self, 10);
        byte[] a = Record("A;1", 100, 55), alias = Record("プレイ;1", 200, 66);
        byte[] Frame(params byte[][] records)
        {
            byte[] f = new byte[2352]; f[15] = 2; int pos = 24;
            foreach (var r in records) { r.CopyTo(f, pos); pos += r.Length; }
            return f;
        }
        byte[] before = Frame(self, alias, a), after = Frame(self, a, alias);
        var selected = new HashSet<(uint, long)> { (200, 66) };
        Assert.True(DicMultibyteAliasOrderRecoveryService.IsLocalOrderOnlyPatch(new(2352, before, after), selected));
        Assert.False(DicMultibyteAliasOrderRecoveryService.IsLocalOrderOnlyPatch(new(2352, before, after), new HashSet<(uint, long)>()));
        after[24 + self.Length + 18] ^= 1;
        Assert.False(DicMultibyteAliasOrderRecoveryService.IsLocalOrderOnlyPatch(new(2352, before, after), selected));
    }
}
