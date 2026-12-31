using System.Security.Cryptography;
namespace DumpToolbox.Core.Tests;

public sealed class Mode1RawProfileTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SparseBlankRawFramesRequireFullHashesAndBoundedLocations(bool wrongHash, bool outsideWindow)
    {
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var iso=new byte[240*2048];new Random(81).NextBytes(iso);
            int[] erased=outsideWindow?[5,10,67]:[5,10,89];
            foreach(int lba in erased)iso.AsSpan(lba*2048,2048).Clear();
            var baseline=new byte[240*2352];
            for(int lba=0;lba<240;lba++)SkeletonResurrectionService.BuildMode1Sector(lba,iso.AsSpan(lba*2048,2048),baseline.AsSpan(lba*2352,2352));
            var expected=(byte[])baseline.Clone();foreach(int lba in erased)expected.AsSpan(lba*2352,2352).Clear();
            string input=Path.Combine(root,"input.iso"),output=Path.Combine(root,"output.bin");File.WriteAllBytes(input,iso);
            await new Iso2BinService().ConvertAsync(input,output,Iso2BinModeSelection.Mode1,target:Target(expected,wrongHash));
            Assert.Equal(wrongHash||outsideWindow?baseline:expected,File.ReadAllBytes(output));
        }
        finally{Directory.Delete(root,true);}
    }
    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(1, true, false)]
    [InlineData(0, false, true)]
    [InlineData(1, false, true)]
    public async Task RepeatedFillHeaderIsSolvedWithoutChangingPayload(int pattern, bool wrongHash, bool canonicalClosingFrame)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var random = new Random(183); var iso = new byte[32 * 2048]; random.NextBytes(iso);
            var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask);
            for (int lba = 7; lba < 17; lba++)
                for (int p = 0; p < 2048; p++) iso[lba * 2048 + p] = pattern switch { 0 => 0, 1 => 85, _ => (byte)(85 ^ mask[16 + p]) };
            if (canonicalClosingFrame) iso.AsSpan(17 * 2048, 2048).Fill(pattern == 0 ? (byte)0 : (byte)85);
            var baseline = new byte[32 * 2352];
            for (int lba = 0; lba < 32; lba++) SkeletonResurrectionService.BuildMode1Sector(lba, iso.AsSpan(lba * 2048, 2048), baseline.AsSpan(lba * 2352, 2352));
            var expected = (byte[])baseline.Clone();
            for (int lba = 7; lba < 17; lba++)
            {
                int offset = lba * 2352; expected[offset + 12] = 0xA8; expected[offset + 13] = 0xB8; expected[offset + 14] = 0x37;
                for (int p = 16; p < 2352; p++) expected[offset + p] = pattern switch { 0 => 0, 1 => 85, _ => (byte)(85 ^ mask[p]) };
            }
            var target = Target(expected, wrongHash);
            string input = Path.Combine(root, "input.iso"), output = Path.Combine(root, "output.bin"); await File.WriteAllBytesAsync(input, iso);
            await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Mode1, target: target);
            Assert.Equal(wrongHash ? baseline : expected, await File.ReadAllBytesAsync(output)); Assert.Equal(iso, await File.ReadAllBytesAsync(input));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalFlagsRegenerateProtectionAndRequireEveryHash(bool wrongHash)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var iso = new byte[32 * 2048]; new Random(54).NextBytes(iso); var baseline = new byte[32 * 2352];
            for (int lba = 0; lba < 32; lba++) SkeletonResurrectionService.BuildMode1Sector(lba, iso.AsSpan(lba * 2048, 2048), baseline.AsSpan(lba * 2352, 2352));
            var expected = (byte[])baseline.Clone(); expected[30 * 2352 + 15] = 0xE1;
            SkeletonResurrectionService.RebuildForm1ProtectionFields(expected.AsSpan(30 * 2352, 2352));
            string input = Path.Combine(root, "input.iso"), output = Path.Combine(root, "output.bin"); await File.WriteAllBytesAsync(input, iso);
            await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Mode1, target: Target(expected, wrongHash));
            Assert.Equal(wrongHash ? baseline : expected, await File.ReadAllBytesAsync(output));
        }
        finally { Directory.Delete(root, true); }
    }

    private static HashTarget Target(byte[] bytes, bool wrongHash) => new(bytes.Length, Crc32.Compute(bytes),
        wrongHash ? new string('0', 32) : Convert.ToHexString(MD5.HashData(bytes)), Sha1: Convert.ToHexString(SHA1.HashData(bytes)));
}
