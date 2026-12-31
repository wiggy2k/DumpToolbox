using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class Iso2BinXaEmptyExtentTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "xa-empty-extent-" + Guid.NewGuid().ToString("N"));
    public Iso2BinXaEmptyExtentTests() => Directory.CreateDirectory(directory);
    public void Dispose() => Directory.Delete(directory, true);

    [Theory]
    [InlineData(41u)]
    [InlineData(1768515945u)]
    [InlineData(uint.MaxValue)]
    public async Task DummyEmptyFileAddressDoesNotDiscardLegacyXaProfile(uint address)
    {
        byte[] cooked = Fixture(address), expected = Raw(cooked, legacy: true);
        await ConvertAndCheck(cooked, expected, Target(expected), expected);
    }

    [Fact]
    public async Task IndependentInRangeEmptyAllocationStillHasXaMarkerCandidates()
    {
        byte[] cooked = Fixture(35), expected = Raw(cooked, legacy: true, emptyMarker: 0x89);
        await ConvertAndCheck(cooked, expected, Target(expected), expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonemptyOutOfRangeExtentAndOutOfRangeDirectoryStillRejectProfiles(bool isDirectory)
    {
        byte[] cooked = Fixture(uint.MaxValue, isDirectory ? 0 : 1, isDirectory);
        byte[] expected = Raw(cooked, legacy: true);
        await ConvertAndCheck(cooked, expected, Target(expected), Raw(cooked, legacy: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WrongStrongHashLeavesCanonicalOutputAndCookedMetadataUnchanged(bool sha1)
    {
        byte[] cooked = Fixture(uint.MaxValue), expected = Raw(cooked, legacy: true);
        HashTarget target = Target(expected);
        target = sha1 ? target with { Sha1 = new string('0', 40) } : target with { Md5 = new string('0', 32) };
        await ConvertAndCheck(cooked, expected, target, Raw(cooked, legacy: false));
    }

    private async Task ConvertAndCheck(byte[] cooked, byte[] expected, HashTarget target, byte[] actualExpected)
    {
        string input = Path.Combine(directory, "input.iso"), output = Path.Combine(directory, "output.bin");
        await File.WriteAllBytesAsync(input, cooked);
        await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Mode2Form1, target: target);
        byte[] actual = await File.ReadAllBytesAsync(output);
        Assert.Equal(actualExpected, actual);
        Assert.Equal(cooked, await File.ReadAllBytesAsync(input));
        for (int lba = 0; lba < 40; lba++)
            Assert.True(cooked.AsSpan(lba * 2048, 2048).SequenceEqual(actual.AsSpan(lba * 2352 + 24, 2048)), $"Payload at {lba}");
        Assert.Equal(2, Directory.GetFiles(directory).Length);
    }

    private static byte[] Fixture(uint emptyAddress, int emptyBytes = 0, bool emptyDirectory = false)
    {
        byte[] cooked = new byte[40 * 2048];
        for (int i = 30 * 2048; i < 31 * 2048 + 1; i++) cooked[i] = (byte)(i * 23 + 7);
        foreach (int lba in new[] { 16, 17, 18 })
        {
            int p = lba * 2048;
            cooked[p] = (byte)(lba == 18 ? 255 : lba - 15);
            "CD001"u8.CopyTo(cooked.AsSpan(p + 1)); cooked[p + 6] = 1;
            if (lba == 18) continue;
            Both(cooked.AsSpan(p + 80), 40);
            Record((uint)(lba + 4), 2048, true, [0]).CopyTo(cooked, p + 156);
            "CD-XA001"u8.CopyTo(cooked.AsSpan(p + 1024));
            int r = (lba + 4) * 2048;
            foreach (byte[] record in new[] {
                Record((uint)(lba + 4), 2048, true, [0]), Record((uint)(lba + 4), 2048, true, [1]),
                Record(30, 2049, false, "LIVE.BIN;1"u8.ToArray()),
                Record(emptyAddress, (uint)emptyBytes, emptyDirectory, "EMPTY.ID;1"u8.ToArray()) })
            { record.CopyTo(cooked, r); r += record.Length; }
        }
        return cooked;
    }

    private static byte[] Record(uint address, uint bytes, bool directory, byte[] name)
    {
        byte[] record = new byte[(33 + name.Length + 1) & ~1];
        record[0] = (byte)record.Length; Both(record.AsSpan(2), address); Both(record.AsSpan(10), bytes);
        record[25] = directory ? (byte)2 : (byte)0; record[28] = record[31] = 1;
        record[32] = (byte)name.Length; name.CopyTo(record, 33); return record;
    }

    private static void Both(Span<byte> data, uint value)
    { BinaryPrimitives.WriteUInt32LittleEndian(data, value); BinaryPrimitives.WriteUInt32BigEndian(data[4..], value); }

    private static byte[] Raw(byte[] cooked, bool legacy, byte emptyMarker = 0)
    {
        byte[] raw = new byte[40 * 2352];
        for (int lba = 0; lba < 40; lba++)
        {
            byte mode = !legacy ? (byte)8 : lba is 16 or 17 or 18 ? (byte)9 : lba is 20 or 21 or 31 ? (byte)0x89 : lba == 30 ? (byte)8 : lba == 35 ? emptyMarker : (byte)0;
            SkeletonResurrectionService.BuildMode2Form1Sector(lba, cooked.AsSpan(lba * 2048, 2048), 0, 0, mode, 0, raw.AsSpan(lba * 2352, 2352));
        }
        return raw;
    }

    private static HashTarget Target(byte[] raw) => new(raw.Length, Crc32.Compute(raw), Convert.ToHexString(MD5.HashData(raw)), Sha1: Convert.ToHexString(SHA1.HashData(raw)));
}
