using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DumpToolbox.Core.Tests;

public sealed class Iso2BinXaFilesystemTests : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OffsetEofFlagsMoveIndependentlyOfPayloadAndRequireStrongHash(bool wrongHash)
    {
        byte[] original = Fixture(false), cooked = new byte[240 * 2048];
        original.CopyTo(cooked, 0);
        original.AsSpan(30 * 2048, 5000).CopyTo(cooked.AsSpan(210 * 2048));
        Array.Clear(cooked, 30 * 2048, 5000);
        foreach (int descriptor in new[] { 16, 17 }) WriteBoth32(cooked, descriptor * 2048 + 80, 240);
        foreach (int directoryLba in new[] { 20, 25 })
        {
            int record = directoryLba * 2048;
            record += cooked[record]; record += cooked[record];
            WriteBoth32(cooked, record + 2, 210);
        }
        byte[] modes = Enumerable.Repeat((byte)8, 240).ToArray();
        Array.Clear(modes, 213, 27);
        modes[62] = 0x88; // Payload still ends at 212; only EOF is offset.
        byte[] expected = Raw(cooked, modes);
        var target = Target(expected);
        if (wrongHash) target = target with { Md5 = new string('0', 32) };
        string input = Path.Combine(directory, "offset.iso"), output = Path.Combine(directory, "offset.bin");
        await File.WriteAllBytesAsync(input, cooked);
        await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Mode2Form1, target: target);
        Assert.Equal(wrongHash ? Standard(cooked) : expected, await File.ReadAllBytesAsync(output));
        Assert.Equal(cooked, await File.ReadAllBytesAsync(input));
    }

    [Theory]
    [InlineData(0, false, 0)]
    [InlineData(0x20, false, 0)]
    [InlineData(0x20, true, 0)]
    [InlineData(0, false, 0x81)]
    [InlineData(0, true, 0x81)]
    public async Task FilesystemXaCombinesWithPayloadDerivedRunout(int terminalSubmode, bool wrongStrongHash, int flagCorrection)
    {
        byte[] cooked = Fixture(true), mask = new byte[2352];
        CdPregapScrambleService.ScrambleSectorInPlace(mask);
        int word = 0x24681357;
        byte[] repeated = BitConverter.GetBytes(word);
        for (int p = 0; p < 2048; p++)
            cooked[39 * 2048 + p] = (byte)(repeated[p % 4] ^ mask[24 + p]);
        cooked[39 * 2048 + 1948] ^= 0x5a; // Earlier data is not part of the 64-byte suffix.
        byte[] expected = Expected(cooked, true, 0, true);
        if (flagCorrection != 0)
            SkeletonResurrectionService.BuildMode2Form1Sector(26, cooked.AsSpan(26 * 2048, 2048), 0, 0, (byte)(0x89 ^ flagCorrection), 0, expected.AsSpan(26 * 2352, 2352));
        var first = expected[(38 * 2352)..(39 * 2352)];
        first[15] = 0xe2;
        Array.Clear(first, 16, 2352 - 16);
        first[18] = first[22] = (byte)terminalSubmode;
        if ((terminalSubmode & 0x20) != 0)
            BinaryPrimitives.WriteUInt32LittleEndian(first.AsSpan(2348), CdRawSectorCodec.ComputeEdc(first.AsSpan(16, 2332)));
        var last = expected[(39 * 2352)..];
        last[15] = 0xc2;
        last[18] = last[22] = (byte)terminalSubmode;
        for (int p = 2072; p < 2352; p++) last[p] = (byte)(repeated[p % 4] ^ mask[p]);
        for (int step = 1; step <= 3; step++)
        {
            int value = (int)(((long)word * (4 - step) - 256L * step) >> 2);
            var bytes = BitConverter.GetBytes(value);
            for (int j = 0; j < 4; j++) last[2336 + step * 4 + j] = (byte)(bytes[j] ^ mask[2336 + step * 4 + j]);
        }
        first.CopyTo(expected, 38 * 2352); last.CopyTo(expected, 39 * 2352);
        string path = Path.Combine(directory, "runout.bin");
        byte[] baseline = Standard(cooked);
        await File.WriteAllBytesAsync(path, baseline);
        var target = Target(expected);
        if (wrongStrongHash) target = target with { Md5 = new string('0', 32) };
        bool matched = await Iso2BinService.TryMatchScrambledRunoutAsync(path, 40, CdSectorMode.Mode2Form1, target, null, default);
        Assert.Equal(!wrongStrongHash, matched);
        Assert.Equal(wrongStrongHash ? baseline : expected, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(directory));
    }

    private readonly string directory = Path.Combine(Path.GetTempPath(), "xa-filesystem-" + Guid.NewGuid().ToString("N"));
    public Iso2BinXaFilesystemTests() => Directory.CreateDirectory(directory);
    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Theory]
    [InlineData(1, 2, false)]
    [InlineData(2, 0, true)]
    public async Task BlankRawTerminalFramesCombineWithFilesystemXaAndForm2(int rawCount, int form2Count, bool edc)
    {
        byte[] cooked = Fixture(false), expected = Expected(cooked, false, 0, true);
        for (int lba = 40 - rawCount - form2Count; lba < 40 - rawCount; lba++)
            SkeletonResurrectionService.BuildMode2Form2Sector(lba, new byte[2324], 0, 0, 0x20, 0, expected.AsSpan(lba * 2352, 2352), generateEdc: edc);
        Array.Clear(expected, (40 - rawCount) * 2352, rawCount * 2352);
        string iso = Path.Combine(directory, "silent.iso"), output = Path.Combine(directory, "silent.bin");
        await File.WriteAllBytesAsync(iso, cooked);
        await new Iso2BinService().ConvertAsync(iso, output, Iso2BinModeSelection.Mode2Form1, target: Target(expected));
        Assert.Equal(expected, await File.ReadAllBytesAsync(output));
        Assert.Equal(cooked, await File.ReadAllBytesAsync(iso));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlankRawTailRejectsWrongStrongHashAndNonblankPayload(bool nonblank)
    {
        byte[] cooked = Fixture(false);
        if (nonblank) cooked[39 * 2048] = 0x71;
        byte[] source = Standard(cooked), expected = Expected(cooked, false, 0, true);
        Array.Clear(expected, 39 * 2352, 2352);
        string path = Path.Combine(directory, "guard.bin");
        await File.WriteAllBytesAsync(path, source);
        var target = Target(expected);
        if (!nonblank) target = target with { Md5 = new string('0', 32) };
        Assert.False(await Iso2BinService.TryMatchBlankRawTailAsync(path, 40, 7, target, null, default));
        Assert.Equal(source, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(directory));
    }

    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(true, 2, false)]
    [InlineData(false, 0, true)]
    [InlineData(false, 2, true)]
    public async Task ReconstructsFilesystemMarkersAndOptionalForm2Tail(bool roxio5, int tail, bool edc)
    {
        byte[] cooked = Fixture(roxiov5: roxio5);
        byte[] expected = Expected(cooked, roxio5, tail, edc);
        string input = Path.Combine(directory, "disc.iso"), output = Path.Combine(directory, "disc.bin");
        await File.WriteAllBytesAsync(input, cooked);
        await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Auto, target: Target(expected));
        Assert.Equal(expected, await File.ReadAllBytesAsync(output));
        Assert.Equal(cooked, await File.ReadAllBytesAsync(input));
        // The Joliet directory occupies three sectors, but the matching primary
        // directory occupies two: Roxio puts its second 89 marker at LBA 26.
        if (roxio5)
        {
            Assert.Equal(0x89, expected[26 * 2352 + 18]);
            Assert.Equal(0x08, expected[27 * 2352 + 18]);
        }
        Assert.Empty(Directory.GetFiles(directory, "*.partial*"));
    }

    [Fact]
    public async Task CyclicDirectoryGraphSkipsProfileAndRetainsStandardConversion()
    {
        byte[] cooked = Fixture(roxiov5: true);
        // Replace the child directory's file with a named link back to root.
        int record = 20 * 2048 + 68;
        WriteBoth32(cooked, record + 2, 19);
        WriteBoth32(cooked, record + 10, 2048);
        cooked[record + 25] = 2;
        string input = Path.Combine(directory, "cycle.iso"), output = Path.Combine(directory, "cycle.bin");
        await File.WriteAllBytesAsync(input, cooked);
        await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Mode2Form1,
            target: Target(Expected(cooked, true, 0, true)));
        Assert.Equal(Standard(cooked), await File.ReadAllBytesAsync(output));
    }

    [Fact]
    public async Task ExplicitXaMetadataIsNotReplacedByFilesystemProfile()
    {
        byte[] cooked = Fixture(roxiov5: true);
        string input = Path.Combine(directory, "disc.iso"), output = Path.Combine(directory, "disc.bin");
        string metadata = Path.Combine(directory, "disc_EccEdc.txt");
        await File.WriteAllBytesAsync(input, cooked);
        await File.WriteAllTextAsync(metadata,
            "LBA[000000, 0000000], mode 2 form 1, FileNum[00], ChannelNum[00], Submode[08], CodingInfo[00]");
        await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Mode2Form1, metadata,
            target: Target(Expected(cooked, true, 0, true)));
        Assert.Equal(Standard(cooked), await File.ReadAllBytesAsync(output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrimoPostVolumeTailSupportsReferenceAndThreePartLayouts(bool threePart)
    {
        byte[] cooked = Fixture(false);
        SetApplication(cooked, "PRIMOSDK 1.0.281");
        byte[] modes = new byte[192];
        PrimoModes().CopyTo(modes, 0);
        if (threePart)
        {
            modes[40] = 0x20;
            Array.Fill(modes, (byte)8, 41, 150);
        }
        else modes[40] = 8; // followed by 151 zero-submode Form 1 sectors
        byte[] padded = new byte[192 * 2048];
        cooked.CopyTo(padded, 0);
        await ConvertAndAssert(cooked, Raw(padded, modes));
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(1, 9)]
    [InlineData(2, 0x40)]
    [InlineData(3, 0x80)]
    public async Task FindsSingleSectorFileChannelSubmodeOrCodingChange(int field, int xor)
    {
        byte[] cooked = Fixture(false);
        SetApplication(cooked, "PRIMOSDK 1.0.281");
        await ConvertAndAssert(cooked, Raw(cooked, PrimoModes(), (31, (uint)xor << (field * 8))));
    }

    [Fact]
    public async Task IndependentRecordAndFileFlagsCombineWithSplitPostVolumeTail()
    {
        byte[] cooked = Fixture(false);
        SetApplication(cooked, "PRIMOSDK 1.0.281");
        byte[] padded = new byte[192 * 2048];
        cooked.CopyTo(padded, 0);
        byte[] modes = Enumerable.Repeat((byte)8, 192).ToArray();
        PrimoModes().CopyTo(modes, 0);
        Array.Clear(modes, 40, 5);
        modes[16] ^= 1;
        modes[17] ^= 1;
        modes[19] ^= 1;
        modes[32] ^= 0x80;
        await ConvertAndAssert(cooked, Raw(padded, modes));
    }

    [Fact]
    public async Task CrossesRoxioPoliciesEvenWithBlankApplicationId()
    {
        byte[] cooked = Fixture(true);
        SetApplication(cooked, "");
        byte[] modes = new byte[40];
        Array.Fill(modes, (byte)8, 0, 16);
        foreach (int i in new[] { 16, 17, 18, 19, 21, 24, 27 }) modes[i] = 0x89;
        foreach (int i in new[] { 20, 25, 26, 30, 31 }) modes[i] = 8;
        foreach (int i in new[] { 22, 23, 28, 29 }) modes[i] = 9;
        modes[32] = 0x88;
        await ConvertAndAssert(cooked, Raw(cooked, modes));
    }

    [Theory]
    [InlineData(7, 1)]
    [InlineData(13, 17)]
    [InlineData(29, 151)]
    public async Task PrimoProfileDerivesExtentAndTailPositionsFromEachImage(int shift, int tail)
    {
        byte[] original = Fixture(false);
        SetApplication(original, "PRIMOSDK 9.9.123");
        int volume = 40 + shift;
        byte[] cooked = new byte[volume * 2048];
        original.AsSpan(0, 19 * 2048).CopyTo(cooked);
        original.AsSpan(19 * 2048).CopyTo(cooked.AsSpan((19 + shift) * 2048));
        foreach (int descriptor in new[] { 16, 17 })
        {
            int p = descriptor * 2048;
            WriteBoth32(cooked, p + 80, volume);
            WriteBoth32(cooked, p + 158, (int)BinaryPrimitives.ReadUInt32LittleEndian(cooked.AsSpan(p + 158)) + shift);
            BinaryPrimitives.WriteUInt32LittleEndian(cooked.AsSpan(p + 140),
                BinaryPrimitives.ReadUInt32LittleEndian(cooked.AsSpan(p + 140)) + (uint)shift);
            BinaryPrimitives.WriteUInt32BigEndian(cooked.AsSpan(p + 148),
                BinaryPrimitives.ReadUInt32BigEndian(cooked.AsSpan(p + 148)) + (uint)shift);
        }
        foreach (var (start, bytes) in new[] { (19, 2048), (20, 4096), (24, 2048), (25, 6144) })
        {
            int p = (start + shift) * 2048, end = p + bytes;
            while (p < end)
            {
                int length = cooked[p];
                if (length == 0) { p = (p / 2048 + 1) * 2048; continue; }
                int extent = (int)BinaryPrimitives.ReadUInt32LittleEndian(cooked.AsSpan(p + 2));
                WriteBoth32(cooked, p + 2, extent + shift);
                p += length;
            }
        }
        byte[] modes = new byte[volume + tail];
        Array.Fill(modes, (byte)8, 0, volume + 1);
        byte[] originalModes = PrimoModes();
        for (int i = 0; i < originalModes.Length; i++) modes[i < 19 ? i : i + shift] = originalModes[i];
        byte[] padded = new byte[(volume + tail) * 2048];
        cooked.CopyTo(padded, 0);
        await ConvertAndAssert(cooked, Raw(padded, modes));
    }

    private async Task ConvertAndAssert(byte[] cooked, byte[] expected)
    {
        string input = Path.Combine(directory, "variation.iso"), output = Path.Combine(directory, "variation.bin");
        await File.WriteAllBytesAsync(input, cooked);
        await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Mode2Form1, target: Target(expected));
        Assert.Equal(expected, await File.ReadAllBytesAsync(output));
        Assert.Equal(cooked, await File.ReadAllBytesAsync(input));
        Assert.Empty(Directory.GetFiles(directory, "*.partial*"));
    }

    private static byte[] PrimoModes()
    {
        byte[] modes = Enumerable.Repeat((byte)8, 40).ToArray();
        foreach (int i in new[] { 16, 17, 18, 19, 21, 22, 23, 24, 27, 28, 29 }) modes[i] = 9;
        modes[32] = 0x89;
        return modes;
    }

    private static void SetApplication(byte[] cooked, string text)
    {
        cooked.AsSpan(16 * 2048 + 574, 128).Fill((byte)' ');
        Encoding.ASCII.GetBytes(text).CopyTo(cooked, 16 * 2048 + 574);
    }

    private static byte[] Raw(byte[] cooked, byte[] modes, (int Lba, uint Xor)? edit = null)
    {
        byte[] raw = new byte[modes.Length * 2352];
        for (int i = 0; i < modes.Length; i++)
        {
            uint h = (uint)modes[i] << 16;
            if (edit is { } e && e.Lba == i) h ^= e.Xor;
            if ((modes[i] & 32) == 0)
                SkeletonResurrectionService.BuildMode2Form1Sector(i, cooked.AsSpan(i * 2048, 2048),
                    (byte)h, (byte)(h >> 8), (byte)(h >> 16), (byte)(h >> 24), raw.AsSpan(i * 2352, 2352));
            else
                SkeletonResurrectionService.BuildMode2Form2Sector(i, new byte[2324],
                    (byte)h, (byte)(h >> 8), (byte)(h >> 16), (byte)(h >> 24), raw.AsSpan(i * 2352, 2352), generateEdc: true);
        }
        return raw;
    }

    private static byte[] Fixture(bool roxiov5)
    {
        byte[] iso = new byte[40 * 2048];
        for (int i = 30 * 2048; i < 30 * 2048 + 5000; i++) iso[i] = (byte)(i * 37 + 11);
        Descriptor(16, 1, 19, 22, 23);
        Descriptor(17, 2, 24, 28, 29);
        iso[18 * 2048] = 255;
        "CD001"u8.CopyTo(iso.AsSpan(18 * 2048 + 1));
        iso[18 * 2048 + 6] = 1;
        DirectoryData(19, 2048, 19, 2048, [(20, 4096, true, Encoding.ASCII.GetBytes("SHORT~1"))]);
        DirectoryData(20, 4096, 19, 2048, [(30, 5000, false, Encoding.ASCII.GetBytes("FILE.BIN;1"))]);
        DirectoryData(24, 2048, 24, 2048, [(25, 6144, true, Encoding.BigEndianUnicode.GetBytes("Unrelated long folder name"))]);
        DirectoryData(25, 6144, 24, 2048, [(30, 5000, false, Encoding.BigEndianUnicode.GetBytes("File.bin;1"))]);
        return iso;

        void Descriptor(int lba, byte type, int root, int leTable, int beTable)
        {
            int p = lba * 2048;
            iso[p] = type;
            "CD001"u8.CopyTo(iso.AsSpan(p + 1));
            iso[p + 6] = 1;
            WriteBoth32(iso, p + 80, 40);
            WriteBoth32(iso, p + 132, 10);
            BinaryPrimitives.WriteUInt32LittleEndian(iso.AsSpan(p + 140), (uint)leTable);
            BinaryPrimitives.WriteUInt32BigEndian(iso.AsSpan(p + 148), (uint)beTable);
            Record(root, 2048, true, [0]).CopyTo(iso, p + 156);
            Encoding.ASCII.GetBytes(roxiov5 ? "EASY CD CREATOR 5.3 (060)" : "EASY CD CREATOR 4.2 (292)").CopyTo(iso, p + 574);
            "CD-XA001"u8.CopyTo(iso.AsSpan(p + 1024));
        }

        void DirectoryData(int start, int bytes, int parent, int parentBytes,
            (int Lba, int Bytes, bool Directory, byte[] Name)[] children)
        {
            int p = start * 2048;
            foreach (byte[] record in new[] { Record(start, bytes, true, [0]), Record(parent, parentBytes, true, [1]) }
                         .Concat(children.Select(c => Record(c.Lba, c.Bytes, c.Directory, c.Name))))
            {
                record.CopyTo(iso, p);
                p += record.Length;
            }
        }
    }

    private static byte[] Record(int start, int bytes, bool directory, byte[] name)
    {
        byte[] record = new byte[(33 + name.Length + 1) & ~1];
        record[0] = (byte)record.Length;
        WriteBoth32(record, 2, start);
        WriteBoth32(record, 10, bytes);
        record[25] = directory ? (byte)2 : (byte)0;
        record[28] = record[31] = 1;
        record[32] = (byte)name.Length;
        name.CopyTo(record, 33);
        return record;
    }

    private static void WriteBoth32(byte[] data, int offset, int value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), (uint)value);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset + 4), (uint)value);
    }

    private static byte[] Expected(byte[] cooked, bool roxiov5, int tail, bool edc)
    {
        byte[] modes = new byte[40];
        modes[16] = modes[17] = modes[18] = 9;
        foreach (int i in new[] { 22, 23, 28, 29 }) modes[i] = roxiov5 ? (byte)8 : (byte)0x89;
        foreach (int i in new[] { 19, 20, 21, 24, 25, 26, 27, 30, 31 }) modes[i] = 8;
        modes[32] = roxiov5 ? (byte)0x88 : (byte)0x89;
        if (roxiov5) modes[20] = modes[21] = modes[25] = modes[26] = 0x89;
        else modes[19] = modes[24] = 0x89;
        byte[] raw = new byte[40 * 2352];
        for (int lba = 0; lba < 40; lba++)
        {
            if (lba >= 40 - tail)
                SkeletonResurrectionService.BuildMode2Form2Sector(lba, new byte[2324], 0, 0, 0x20, 0,
                    raw.AsSpan(lba * 2352, 2352), generateEdc: edc);
            else
                SkeletonResurrectionService.BuildMode2Form1Sector(lba, cooked.AsSpan(lba * 2048, 2048),
                    0, 0, modes[lba], 0, raw.AsSpan(lba * 2352, 2352));
        }
        return raw;
    }

    private static byte[] Standard(byte[] cooked)
    {
        byte[] raw = new byte[cooked.Length / 2048 * 2352];
        for (int i = 0; i < cooked.Length / 2048; i++)
            Iso2BinService.BuildRawSectorFromCooked(cooked.AsSpan(i * 2048, 2048), raw.AsSpan(i * 2352, 2352), i, CdSectorMode.Mode2Form1);
        return raw;
    }

    private static HashTarget Target(byte[] raw) => new(raw.Length, Crc32.Compute(raw),
        Convert.ToHexString(MD5.HashData(raw)), Sha1: Convert.ToHexString(SHA1.HashData(raw)));
}



