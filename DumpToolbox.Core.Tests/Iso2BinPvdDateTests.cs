using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class Iso2BinPvdDateTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "iso-pvd-dates-" + Guid.NewGuid().ToString("N"));
    public Iso2BinPvdDateTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, true);
    private string P(string name) => Path.Combine(root, name);
    private static byte[] Date(string text) => Encoding.ASCII.GetBytes(text).Concat(new byte[] { 36 }).ToArray();
    private static readonly byte[] Old = Date("2000010203040500"), New = Date("2001020304050600"), Other = Date("1999120100000000");
    private static IsoPvdDateEvidence Evidence() => new(new Dictionary<int, string>
    { [813] = Convert.ToHexString(New), [830] = Convert.ToHexString(New) }, "native fixture");
    private static HashTarget Target(byte[] data) => new(data.Length, Crc32.Compute(data),
        Convert.ToHexString(MD5.HashData(data)), Sha1: Convert.ToHexString(SHA1.HashData(data))) { PvdDates = Evidence() };
    private static byte[] Image(byte[] pvdDate, byte[] svdDate, int mode = 1, int extra = 0)
    {
        var image = new byte[(24 + extra) * 2352];
        for (int lba = 0; lba < 24 + extra; lba++)
        {
            var payload = new byte[2048]; new Random(24 + lba).NextBytes(payload);
            if (lba is 16 or 17 or 18)
            {
                Array.Clear(payload); payload[0] = lba == 16 ? (byte)1 : lba == 17 ? (byte)2 : (byte)255;
                "CD001"u8.CopyTo(payload.AsSpan(1)); payload[6] = 1;
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(80), 24); BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(84), 24);
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(128), 2048); BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(130), 2048);
                if (lba != 18) { (lba == 16 ? pvdDate : svdDate).CopyTo(payload, 813); (lba == 16 ? pvdDate : svdDate).CopyTo(payload, 830); }
                if (lba == 17) "%/E"u8.CopyTo(payload.AsSpan(88));
            }
            if (mode == 1) SkeletonResurrectionService.BuildMode1Sector(lba, payload, image.AsSpan(lba * 2352, 2352));
            else SkeletonResurrectionService.BuildMode2Form1Sector(lba, payload, 0, 0, 8, 0, image.AsSpan(lba * 2352, 2352));
        }
        return image;
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 2)]
    [InlineData(2, 0)]
    public async Task PublishedDatesComposeWithMirroredSupplementaryDatesAndTargetLength(int mode, int extra)
    {
        byte[] source = Image(Old, Old, mode, extra), expected = Image(New, New, mode);
        File.WriteAllBytes(P("source.bin"), source);
        var result = await new Iso2BinService().ConvertAsync(P("source.bin"), P("out.bin"), Iso2BinModeSelection.Auto, target: Target(expected));
        Assert.True(result.TargetVerification!.Matched); Assert.Equal(expected, File.ReadAllBytes(result.OutputPath));
        Assert.Equal(source, File.ReadAllBytes(P("source.bin"))); Assert.Equal(24, result.SectorCount);
        Assert.Empty(Directory.GetFiles(root, "*.pvd-dates-*"));
    }

    [Fact]
    public async Task PvdOnlyFallbackDoesNotForceSupplementaryDates()
    {
        byte[] source = Image(Old, Old), expected = Image(New, Old); File.WriteAllBytes(P("source.bin"), source);
        var result = await new Iso2BinService().ConvertAsync(P("source.bin"), P("out.bin"), Iso2BinModeSelection.Auto, target: Target(expected));
        Assert.True(result.TargetVerification!.Matched); Assert.Equal(expected, File.ReadAllBytes(result.OutputPath));
    }

    [Fact]
    public async Task IndependentSupplementaryDatesAreNotAssumedToFollowPrimary()
    {
        byte[] source = Image(Old, Other), expected = Image(New, Other); File.WriteAllBytes(P("source.bin"), source);
        var result = await new Iso2BinService().ConvertAsync(P("source.bin"), P("out.bin"), Iso2BinModeSelection.Auto, target: Target(expected));
        Assert.True(result.TargetVerification!.Matched); Assert.Equal(expected, File.ReadAllBytes(result.OutputPath));
    }

    [Fact]
    public async Task ExistingProtectionFieldFaultDeltaIsPreserved()
    {
        byte[] source = Image(Old, Old), expected = Image(New, New);
        foreach (var image in new[] { source, expected }) { image[16 * 2352 + 2064] ^= 0x40; image[16 * 2352 + 2350] ^= 7; }
        File.WriteAllBytes(P("source.bin"), source);
        var result = await new Iso2BinService().ConvertAsync(P("source.bin"), P("out.bin"), Iso2BinModeSelection.Auto, target: Target(expected));
        Assert.True(result.TargetVerification!.Matched); Assert.Equal(expected, File.ReadAllBytes(result.OutputPath));
    }

    [Theory]
    [InlineData("md5")]
    [InlineData("sha1")]
    [InlineData("crc-only")]
    public async Task EverySuppliedHashIsRequiredAndFailureKeepsOriginalBytes(string fault)
    {
        byte[] source = Image(Old, Old), expected = Image(New, New); var t = Target(expected);
        t = fault switch { "md5" => t with { Md5 = new string('0', 32) }, "sha1" => t with { Sha1 = new string('0', 40) }, _ => t with { Md5 = null, Sha1 = null } };
        File.WriteAllBytes(P("source.bin"), source);
        var result = await new Iso2BinService().ConvertAsync(P("source.bin"), P("out.bin"), Iso2BinModeSelection.Auto, target: t);
        Assert.False(result.TargetVerification!.Matched); Assert.Equal(source, File.ReadAllBytes(result.OutputPath));
        Assert.Equal(source, File.ReadAllBytes(P("source.bin"))); Assert.Empty(Directory.GetFiles(root, "*.pvd-dates-*"));
    }

    [Fact]
    public async Task IncorrectPublishedDatesDoNotBlockAValidOrdinaryRawRepair()
    {
        byte[] expected = Image(Old, Old), source = expected.ToArray(); source[3 * 2352 + 2064] ^= 1;
        File.WriteAllBytes(P("source.bin"), source);
        var result = await new Iso2BinService().ConvertAsync(P("source.bin"), P("out.bin"), Iso2BinModeSelection.Auto, target: Target(expected));
        Assert.True(result.TargetVerification!.Matched); Assert.Equal(expected, File.ReadAllBytes(result.OutputPath));
    }

    [Fact]
    public async Task CookedConversionCanUseTheSameEvidenceWithoutBroadProfiles()
    {
        byte[] original = Image(Old, Old), expected = Image(New, New), cooked = new byte[24 * 2048];
        for (int lba = 0; lba < 24; lba++) original.AsSpan(lba * 2352 + 16, 2048).CopyTo(cooked.AsSpan(lba * 2048));
        File.WriteAllBytes(P("source.iso"), cooked);
        var result = await new Iso2BinService().ConvertAsync(P("source.iso"), P("out.bin"), Iso2BinModeSelection.Mode1, target: Target(expected), tryTargetProfiles: false);
        Assert.Equal(expected, File.ReadAllBytes(result.OutputPath)); Assert.Equal(cooked, File.ReadAllBytes(P("source.iso")));
    }

    [Fact]
    public async Task DicImageDonorCanSelectDatesFromItsCompleteNativePvdCapture()
    {
        byte[] source = Image(Old, Old), expected = Image(New, New); var target = Target(expected);
        File.WriteAllBytes(P("source.bin"), source); File.WriteAllBytes(P("skeleton.bin"), new byte[expected.Length]);
        var i = new SkeletonInspectionResult(P("skeleton.bin"), "", SkeletonImageKind.Raw2352, 2352, 0, 24, Array.Empty<SkeletonContentEntry>(), "", 0, 0)
        { SourceKind = SkeletonSourceKind.DiscImageCreator, ExpectedImageCrc32 = target.Crc32Hex, ExpectedImageMd5 = target.Md5, ExpectedImageSha1 = target.Sha1,
          DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [16] = expected.AsSpan(16 * 2352, 2352).ToArray() } };
        var result = await new DicLoggedSourceImageRecoveryService().TryRecoverAsync(i, P("source.bin"), P("cache"));
        Assert.NotNull(result); Assert.Equal(expected, File.ReadAllBytes(result.FilePath)); Assert.Equal(source, File.ReadAllBytes(P("source.bin")));
    }

    [Fact]
    public void HtmlParserUsesExactBytesAndIgnoresDisplayDateAndOtherTables()
    {
        string bytes = string.Join(" ", New.Select(b => b.ToString("x2")));
        string html = $"<table><tr><td>Creation</td><td>00</td></tr></table><h3 title=\"Primary Volume Descriptor\">PVD</h3><table><tr><td>Creation</td><td><code>{bytes}</code></td><td>wrong display date</td></tr></table></section>";
        var parsed = IsoPvdDateEvidence.FromRedumpHtml(html, "fixture"); Assert.NotNull(parsed); Assert.Single(parsed.Fields);
        Assert.Equal(Convert.ToHexString(New), parsed.Fields[813]); Assert.Equal("fixture", parsed.Source);
        Assert.Null(IsoPvdDateEvidence.FromRedumpHtml(html.Replace(bytes, "00 01")));
    }
}
