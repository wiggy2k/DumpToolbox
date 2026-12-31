using System.Security.Cryptography;
namespace DumpToolbox.Core.Tests;

public sealed class Mode1Fill55Tests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FilledBodyRequiresEveryTargetHashAndDoesNotChangeSource(bool wrongStrongHash, bool mixedCanonical)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            byte[] cooked = new byte[20 * 2048], baseline = new byte[20 * 2352];
            foreach (int lba in new[] { 3, 9 }) cooked.AsSpan(lba * 2048, 2048).Fill(0x55);
            cooked.AsSpan(7 * 2048, 1000).Fill(0x55); // A partial fill must stay ordinary data.
            if (mixedCanonical) cooked.AsSpan(10 * 2048, 2048).Fill(0x55);
            for (int lba = 0; lba < 20; lba++)
                SkeletonResurrectionService.BuildMode1Sector(lba, cooked.AsSpan(lba * 2048, 2048), baseline.AsSpan(lba * 2352, 2352));
            byte[] expected = (byte[])baseline.Clone();
            foreach (int lba in new[] { 3, 9 }) expected.AsSpan(lba * 2352 + 16, 2336).Fill(0x55);
            var target = new HashTarget(expected.Length, Crc32.Compute(expected),
                wrongStrongHash ? new string('0', 32) : Convert.ToHexString(MD5.HashData(expected)), Sha1: Convert.ToHexString(SHA1.HashData(expected)));
            string input = Path.Combine(root,"source.iso"), output = Path.Combine(root,"output.bin");
            await File.WriteAllBytesAsync(input,cooked);
            await new Iso2BinService().ConvertAsync(input,output,Iso2BinModeSelection.Mode1,target:target);
            Assert.Equal(wrongStrongHash || mixedCanonical ? baseline : expected, await File.ReadAllBytesAsync(output));
            Assert.Equal(cooked,await File.ReadAllBytesAsync(input));
        }
        finally { Directory.Delete(root,true); }
    }
}
