using System.Buffers.Binary;
using System.Text;
using DumpToolbox.Core;

namespace DumpToolbox.Core.Tests;

public sealed class CeQuadratLinkTableTests
{
    [Fact]
    public void BridgeNumberingCanFollowEitherProvenNamespaceOrder()
    {
        (uint JolietLba,uint PrimaryLba)[] jolietOrder=[(26,63),(37,161),(38,162),(36,160)];
        uint[] primaryOrder=[63,162,160,161];
        byte[] supplementary=DicLogImportService.BuildCeQuadratJolietLinkTablePayload(jolietOrder,1)!;
        byte[] primary=DicLogImportService.BuildCeQuadratJolietLinkTablePayload(jolietOrder,1,primaryOrder)!;
        Assert.Equal(37u,BinaryPrimitives.ReadUInt32LittleEndian(supplementary.AsSpan(56,4)));
        Assert.Equal(38u,BinaryPrimitives.ReadUInt32LittleEndian(primary.AsSpan(56,4)));
        Assert.Null(DicLogImportService.BuildCeQuadratJolietLinkTablePayload(jolietOrder,1,[63,162,160,999]));
    }

    [Theory]
    [InlineData(1, false, false, true)]
    [InlineData(2, false, false, true)]
    [InlineData(2, true, false, true)]
    [InlineData(2, false, true, false)]
    public void BridgeContextRecognizesMode2Form1ButRejectsForm2(int mode, bool existingBridge, bool form2, bool expected)
    {
        string path = Path.GetTempFileName();
        try
        {
            var image = new byte[64 * 2352];
            for (int n = 0; n < 64; n++) image[n * 2352 + 15] = (byte)mode;
            int user = mode == 1 ? 16 : 24;
            var pvd = image.AsSpan(16 * 2352 + user, 2048);
            pvd[0] = 1; "CD001"u8.CopyTo(pvd[1..]); pvd[6] = 1;
            "CeQuadrat 32bit ISO-9660 Formatter"u8.CopyTo(pvd[446..]);
            BinaryPrimitives.WriteUInt32LittleEndian(pvd[132..], 10);
            BinaryPrimitives.WriteUInt32LittleEndian(pvd[140..], 19);
            var end = image.AsSpan(17 * 2352 + user, 2048); end[0] = 255; "CD001"u8.CopyTo(end[1..]); end[6] = 1;
            var table = image.AsSpan(19 * 2352 + user, 2048); table[0] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(table[2..], 30); table[6] = 1;
            if (existingBridge) DicLogImportService.BuildCeQuadratJolietLinkTablePayload([(26u, 30u)], 1)!.CopyTo(image, 18 * 2352 + user);
            if (form2) { image[18 * 2352 + 18] = 32; image[18 * 2352 + 22] = 32; }
            File.WriteAllBytes(path, image);
            var inspection = new SkeletonInspectionResult(path, "", SkeletonImageKind.Raw2352, 2352, 0, 64, [], "", 0, 0, SkeletonSourceKind.DiscImageCreator);
            var reader = typeof(DicLogImportService).GetMethod("TryReadCeQuadratLinkTableContext", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            Assert.Equal(expected, reader.Invoke(null, [inspection, CancellationToken.None]) is not null);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LargeDirectoryBridgeUsesTheCompleteReservedSectorRange()
    {
        (uint JolietLba, uint PrimaryLba)[] pairs = Enumerable.Range(0, 402)
            .Select(index => (JolietLba: checked((uint)(10_000 + index)), PrimaryLba: checked((uint)(20_000 + index))))
            .ToArray();

        Assert.Null(DicLogImportService.BuildCeQuadratJolietLinkTablePayload(pairs, reservedSectorCount: 1));

        byte[] payload = Assert.IsType<byte[]>(
            DicLogImportService.BuildCeQuadratJolietLinkTablePayload(pairs, reservedSectorCount: 2));
        Assert.Equal(4096, payload.Length);
        Assert.Equal("CeQuadrat Joliet directory link table", Encoding.ASCII.GetString(payload, 0, 37));
        Assert.Equal(402u, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(44, 4)));
        int finalPairOffset = 48 + (pairs.Length - 1) * 8;
        Assert.Equal(pairs[^1].JolietLba, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(finalPairOffset, 4)));
        Assert.Equal(pairs[^1].PrimaryLba, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(finalPairOffset + 4, 4)));
        Assert.All(payload[(48 + pairs.Length * 8)..], value => Assert.Equal((byte)0, value));
    }
}
