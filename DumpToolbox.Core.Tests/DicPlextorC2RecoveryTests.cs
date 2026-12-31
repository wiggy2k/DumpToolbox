using System.Buffers.Binary;

namespace DumpToolbox.Core.Tests;

public sealed class DicPlextorC2RecoveryTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task BothVersionsRequireSupportedAlignmentAndEveryHash(bool wrongHash, bool unsupported, bool alreadyCorrupt)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string image = Path.Combine(root, "rebuilt.bin"), stem = Path.Combine(root, "disc");
            var original = new byte[2352]; new Random(314).NextBytes(original);
            original[15] = 1; original.AsSpan(2068, 8).Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(original.AsSpan(2064), CdRawSectorCodec.ComputeEdc(original.AsSpan(0, 2064)));
            CdRawSectorCodec.GenerateEcc(original, false);
            var pointers = new byte[294];
            pointers[143] = pointers[144] = pointers[145] = 0xf0;
            pointers[149] = pointers[150] = pointers[151] = 0x0f;
            var flagged = new HashSet<int>();
            for (int p = 0; p < 294; p++) for (int b = 0; b < 8; b++) if ((pointers[p] & (128 >> b)) != 0) flagged.Add(p * 8 + b - 4);
            var corrupt = DicPlextorC2RecoveryService.Interpolate(original, flagged);
            Assert.Equal(original.AsSpan(2064).ToArray(), corrupt.AsSpan(2064).ToArray());
            File.WriteAllBytes(image, alreadyCorrupt ? corrupt : original);
            string target = Path.Combine(root, "target.bin"); File.WriteAllBytes(target, corrupt);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            File.WriteAllBytes(stem + ".c2", pointers);
            File.WriteAllText(stem + "_c2Error.txt", "LBA[000000, 0] Detected C2 error \"00 F0 F0 F0 00 00 00 0F 0F 0F 00\"\nNo C2 errors");
            File.WriteAllText(stem + "_disc.txt", "Combined Offset(Byte)   -492, (Samples) -123");
            File.WriteAllText(stem + "_drive.txt", "PLEXTOR CD-R PREMIUM");
            File.WriteAllText(stem + (unsupported ? "_20270101T000000.txt" : "_20210701T212154.txt"), "command");
            var inspection = new SkeletonInspectionResult(image, "", SkeletonImageKind.Raw2352, 2352, 0, 1, [], "", 0, 0,
                SkeletonSourceKind.DiscImageCreator, hashes.Hashes["CRC32"], wrongHash ? new string('0', 32) : hashes.Hashes["MD5"], hashes.Hashes["SHA-1"], [stem + "_disc.txt"]);
            Assert.Equal(new long[] { 0 }, DicPlextorC2RecoveryService.FindAffectedSectors(inspection));
            var result = await new DicPlextorC2RecoveryService().TryCreateVersionsAsync(inspection, image);
            bool accepted = !wrongHash && !unsupported && !alreadyCorrupt;
            Assert.Equal(accepted, result is not null);
            Assert.Equal(accepted || alreadyCorrupt ? corrupt : original, File.ReadAllBytes(image));
            var alternatives = Directory.GetFiles(root, "*.corrected-*.bin");
            if (accepted) Assert.Equal(original, File.ReadAllBytes(Assert.Single(alternatives)));
            else Assert.Empty(alternatives);
            Assert.Empty(Directory.GetFiles(root, "*.c2-candidate"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task MissingBitmapReportsExactRequiredFileWithoutChangingOutput()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string image = Path.Combine(root,"rebuilt.bin"), log = Path.Combine(root,"disc_c2Error.txt");
            var bytes = new byte[2352]; File.WriteAllBytes(image,bytes);
            File.WriteAllText(log,"LBA[000000, 0] Detected C2 error \"00 F0 F0 F0 00 00 00 0F 0F 0F 00\"");
            var inspection = new SkeletonInspectionResult(image,"",SkeletonImageKind.Raw2352,2352,0,1,[],"",0,0,
                SkeletonSourceKind.DiscImageCreator,CompanionPaths:[log]);
            string required = Path.Combine(root,"disc.c2");
            Assert.Equal(required,DicPlextorC2RecoveryService.GetMissingBitmapPath(inspection));
            var error=await Assert.ThrowsAsync<FileNotFoundException>(()=>new DicPlextorC2RecoveryService().TryCreateVersionsAsync(inspection,image));
            Assert.Equal(required,error.FileName); Assert.Contains("disc.c2",error.Message);
            Assert.Equal(bytes,File.ReadAllBytes(image));
            File.WriteAllText(log,"No C2 errors");
            Assert.Null(DicPlextorC2RecoveryService.GetMissingBitmapPath(inspection));
            Assert.Null(await new DicPlextorC2RecoveryService().TryCreateVersionsAsync(inspection,image));
        }
        finally { Directory.Delete(root,true); }
    }

    [Fact]
    public async Task CompleteCookedDonorRecoversOptionalBytesAndC2Together()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string iso = Path.Combine(root, "source.iso"), image = Path.Combine(root, "rebuilt.bin"), stem = Path.Combine(root, "disc");
            File.WriteAllBytes(iso, new byte[32 * 2048]);
            await new Iso2BinService().ConvertAsync(iso, image, Iso2BinModeSelection.Mode1);
            var clean = File.ReadAllBytes(image);
            var pointers = new byte[294]; pointers[143] = pointers[144] = pointers[145] = 0xf0;
            pointers[149] = pointers[150] = pointers[151] = 0x0f;
            var flags = new HashSet<int>();
            for (int p = 0; p < 294; p++) for (int bit = 0; bit < 8; bit++)
                if ((pointers[p] & (128 >> bit)) != 0) flags.Add(p * 8 + bit - 4);
            var targetBytes = (byte[])clean.Clone();
            DicPlextorC2RecoveryService.Interpolate(clean.AsSpan(0, 2352).ToArray(), flags).CopyTo(targetBytes, 0);
            var captured = clean.AsSpan(2 * 2352, 2352).ToArray(); captured[41] ^= 7;
            captured.CopyTo(targetBytes, 2 * 2352);
            string target = Path.Combine(root, "target.bin"); File.WriteAllBytes(target, targetBytes);
            var hashes = await new HashCalculationService().CalculateAsync(target, new());
            var wrong = (byte[])clean.Clone(); wrong[2352 + 40] ^= 99; File.WriteAllBytes(image, wrong);
            var bitmap = new byte[32 * 294]; pointers.CopyTo(bitmap, 0); File.WriteAllBytes(stem + ".c2", bitmap);
            File.WriteAllText(stem + "_c2Error.txt", "LBA[000000, 0] Detected C2 error \"00 F0 F0 F0 00 00 00 0F 0F 0F 00\"");
            File.WriteAllText(stem + "_disc.txt", "Combined Offset(Byte) -492");
            File.WriteAllText(stem + "_drive.txt", "PLEXTOR CD-R PREMIUM");
            File.WriteAllText(stem + "_20210701T212154.txt", "command");
            File.WriteAllLines(stem + "_EccEdc.txt", Enumerable.Range(0, 32).Select(i => $"LBA[{i}, 0], mode 1"));
            var inspection = new SkeletonInspectionResult(image, "", SkeletonImageKind.Raw2352, 2352, 0, 32, [], "", 0, 0,
                SkeletonSourceKind.DiscImageCreator, hashes.Hashes["CRC32"], hashes.Hashes["MD5"], hashes.Hashes["SHA-1"], [stem + "_disc.txt", stem + "_EccEdc.txt"])
                { DicExactRawSectorOverrides = new Dictionary<long, byte[]> { [2] = captured } };
            Assert.True(DicPlextorC2RecoveryService.HasUnreproducedFault(inspection, image));
            var service = new DicPlextorC2RecoveryService();
            Assert.Null(await service.TryCreateVersionsAsync(inspection with { ExpectedImageMd5 = new string('0', 32) }, image, cookedDonorPath: iso));
            Assert.Equal(wrong, File.ReadAllBytes(image));
            Assert.Empty(Directory.GetFiles(root, "*.iso-c2*"));
            Assert.NotNull(await service.TryCreateVersionsAsync(inspection, image, cookedDonorPath: iso));
            Assert.Equal(targetBytes, File.ReadAllBytes(image));
            Assert.False(DicPlextorC2RecoveryService.HasUnreproducedFault(inspection, image));
            var correctedBytes = (byte[])clean.Clone(); captured.CopyTo(correctedBytes, 2 * 2352);
            Assert.Equal(correctedBytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(root, "*.corrected-*.bin"))));
            Assert.Empty(Directory.GetFiles(root, "*.iso-c2*"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void InterpolationUsesSignedStereoFloorAndRetainsProtection()
    {
        var encoded = new byte[2352];
        BinaryPrimitives.WriteInt16LittleEndian(encoded.AsSpan(96), -3);
        BinaryPrimitives.WriteInt16LittleEndian(encoded.AsSpan(98), 3);
        var original = (byte[])encoded.Clone(); CdPregapScrambleService.ScrambleSectorInPlace(original);
        original[15] = 1;
        var actual = DicPlextorC2RecoveryService.Interpolate(original, Enumerable.Range(100, 24).ToHashSet());
        Assert.Equal(original.AsSpan(2064).ToArray(), actual.AsSpan(2064).ToArray());
        CdPregapScrambleService.ScrambleSectorInPlace(actual);
        Assert.Equal(-3, BinaryPrimitives.ReadInt16LittleEndian(actual.AsSpan(100)));
        Assert.Equal(2, BinaryPrimitives.ReadInt16LittleEndian(actual.AsSpan(102)));
        Assert.Equal(-1, BinaryPrimitives.ReadInt16LittleEndian(actual.AsSpan(120)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(actual.AsSpan(122)));
    }

    [Fact]
    public void PartialSampleIsRejected() => Assert.Throws<InvalidOperationException>(() =>
        DicPlextorC2RecoveryService.Interpolate(new byte[2352], new HashSet<int> { 100 }));
}
