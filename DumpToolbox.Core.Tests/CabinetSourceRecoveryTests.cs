using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DumpToolbox.Core;

namespace DumpToolbox.Core.Tests;

public sealed class CabinetSourceRecoveryTests
{
    [Fact]
    public void DirectoryParserRejectsSplitAndTruncatedCabinets()
    {
        byte[] cab = BuildCabinet(("member", "payload"u8.ToArray()));
        Assert.Equal("member", Assert.Single(CabinetSourceRecovery.ReadDirectory(new MemoryStream(cab))).Name);
        byte[] split = (byte[])cab.Clone(); split[30] = 1;
        Assert.Throws<InvalidDataException>(() => CabinetSourceRecovery.ReadDirectory(new MemoryStream(split)));
        Assert.Throws<InvalidDataException>(() => CabinetSourceRecovery.ReadDirectory(new MemoryStream(cab[..^1])));
        byte[] badTable = (byte[])cab.Clone(); BinaryPrimitives.WriteUInt32LittleEndian(badTable.AsSpan(16), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => CabinetSourceRecovery.ReadDirectory(new MemoryStream(badTable)));
    }

    [Fact]
    public void DirectoryParserDoesNotSelectContinuationOrOversizedMembers()
    {
        byte[] cab = BuildCabinet(("member", "payload"u8.ToArray()));
        BinaryPrimitives.WriteUInt16LittleEndian(cab.AsSpan(44 + 8), 0xfffd);
        Assert.Empty(CabinetSourceRecovery.ReadDirectory(new MemoryStream(cab)));
        BinaryPrimitives.WriteUInt16LittleEndian(cab.AsSpan(44 + 8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(cab.AsSpan(44), (uint)CabinetSourceRecovery.MaximumRecoveredFileLength + 1);
        Assert.Empty(CabinetSourceRecovery.ReadDirectory(new MemoryStream(cab)));
    }

    // These decoder integration cases run where the optional 7-Zip dependency is available.
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task ImageRecoveryUsesMemberHashRatherThanNameOrLength(bool raw, bool wrongHash, bool wholeTargetHash)
    {
        if (CabinetSourceRecovery.FindDecoder() is null) return;
        byte[] payload = "exact member payload"u8.ToArray();
        byte[] wrong = Enumerable.Repeat((byte)0xa5, payload.Length).ToArray();
        byte[] cabinet = BuildCabinet(("target.bin", wrong), ("installer_internal_key", payload));
        byte[] source = MinimalIso(cabinet);
        byte[] target = (byte[])source.Clone(); payload.CopyTo(target, 25 * 2048);
        string root = Path.Combine(Path.GetTempPath(), "cabinet-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string image = Path.Combine(root, raw ? "source.bin" : "source.iso");
            string skeleton = Path.Combine(root, "disc.skeleton");
            await File.WriteAllBytesAsync(image, raw ? ToRaw(source) : source);
            await File.WriteAllBytesAsync(skeleton, source);
            var entry = new SkeletonContentEntry("/different-name.dat", 25, payload.Length,
                wrongHash ? new string('1', 40) : Sha1(payload), null);
            var inspection = new SkeletonInspectionResult(skeleton, Path.Combine(root, "disc.hash"),
                SkeletonImageKind.Cooked2048, 2048, 0, 30, [entry], "CAB_TEST", 1, 0,
                ExpectedImageSha1: wholeTargetHash ? Sha1(target) : null);
            var service = new SkeletonResurrectionService();
            var matches = await service.MatchSourceImageAsync(inspection, image, false);
            if (wrongHash) { Assert.Empty(matches); return; }
            var match = Assert.Single(matches).Value;
            Assert.Equal(payload, match.GeneratedPayload);
            Assert.Contains("installer_internal_key", match.SourceRelativePath);
            Assert.Contains("cabinet", match.MatchMethod);
            string output = Path.Combine(root, "output.bin");
            await service.ResurrectAsync(inspection, matches, output, false);
            Assert.Equal(target, await File.ReadAllBytesAsync(output));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsupportedOrDamagedCabinetDoesNotAbortSourceMatching(bool damaged)
    {
        if (CabinetSourceRecovery.FindDecoder() is null) return;
        byte[] payload = "required payload"u8.ToArray();
        byte[] cabinet = BuildCabinet(("member", payload));
        if (damaged) BinaryPrimitives.WriteUInt32LittleEndian(cabinet.AsSpan(16), uint.MaxValue);
        else "ISc("u8.CopyTo(cabinet); // InstallShield also uses the .CAB extension.
        string root = Path.Combine(Path.GetTempPath(), "unsupported-cab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string source = Path.Combine(root, "source.iso");
            await File.WriteAllBytesAsync(source, MinimalIso(cabinet));
            var entry = new SkeletonContentEntry("/target.dat", 25, payload.Length, Sha1(payload), null);
            var inspection = new SkeletonInspectionResult(source, "unused.hash", SkeletonImageKind.Cooked2048,
                2048, 0, 30, [entry], "CAB_TEST", 1, 0);
            var matches = await new SkeletonResurrectionService().MatchSourceImageAsync(inspection, source, false);
            Assert.Empty(matches);
        }
        finally { Directory.Delete(root, true); }
    }

    private static byte[] BuildCabinet(params (string Name, byte[] Data)[] files)
    {
        int tableLength = files.Sum(f => 16 + Encoding.UTF8.GetByteCount(f.Name) + 1);
        int dataOffset = 44 + tableLength;
        int payloadLength = files.Sum(f => f.Data.Length);
        byte[] cab = new byte[dataOffset + 8 + payloadLength];
        "MSCF"u8.CopyTo(cab);
        BinaryPrimitives.WriteUInt32LittleEndian(cab.AsSpan(8), (uint)cab.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(cab.AsSpan(16), 44);
        cab[24] = 3; cab[25] = 1; cab[26] = 1; cab[28] = (byte)files.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(cab.AsSpan(36), (uint)dataOffset);
        cab[40] = 1; // One CFDATA block, uncompressed CFFOLDER.
        int offset = 44, payloadOffset = 0;
        foreach (var file in files)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(cab.AsSpan(offset), (uint)file.Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(cab.AsSpan(offset + 4), (uint)payloadOffset);
            cab[offset + 14] = 0x80;
            int nameLength = Encoding.UTF8.GetBytes(file.Name, cab.AsSpan(offset + 16));
            offset += 17 + nameLength;
            file.Data.CopyTo(cab, dataOffset + 8 + payloadOffset);
            payloadOffset += file.Data.Length;
        }
        BinaryPrimitives.WriteUInt16LittleEndian(cab.AsSpan(dataOffset + 4), (ushort)payloadLength);
        BinaryPrimitives.WriteUInt16LittleEndian(cab.AsSpan(dataOffset + 6), (ushort)payloadLength);
        return cab;
    }

    private static byte[] MinimalIso(byte[] cabinet)
    {
        byte[] image = new byte[30 * 2048];
        Span<byte> pvd = image.AsSpan(16 * 2048, 2048);
        pvd[0] = 1; "CD001"u8.CopyTo(pvd[1..]); pvd[6] = 1;
        Both(pvd, 80, 30); Record(pvd, 156, 20, 2048, 2, [0]);
        Span<byte> end = image.AsSpan(17 * 2048, 2048);
        end[0] = 255; "CD001"u8.CopyTo(end[1..]); end[6] = 1;
        Span<byte> directory = image.AsSpan(20 * 2048, 2048);
        Record(directory, 0, 20, 2048, 2, [0]); Record(directory, 34, 20, 2048, 2, [1]);
        Record(directory, 68, 22, (uint)cabinet.Length, 0, "INSTALL.CAB;1"u8);
        cabinet.CopyTo(image, 22 * 2048);
        return image;
    }

    private static void Record(Span<byte> target, int offset, uint lba, uint length, byte flags, ReadOnlySpan<byte> name)
    {
        Span<byte> record = target[offset..];
        record[0] = (byte)(33 + name.Length + (name.Length % 2 == 0 ? 1 : 0));
        Both(record, 2, lba); Both(record, 10, length); record[25] = flags; record[28] = record[31] = 1;
        record[32] = (byte)name.Length; name.CopyTo(record[33..]);
    }
    private static void Both(Span<byte> target, int offset, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(target[offset..], value);
        BinaryPrimitives.WriteUInt32BigEndian(target[(offset + 4)..], value);
    }
    private static byte[] ToRaw(byte[] cooked)
    {
        byte[] raw = new byte[cooked.Length / 2048 * 2352];
        for (int i = 0; i < cooked.Length / 2048; i++)
            Iso2BinService.BuildRawSectorFromCooked(cooked.AsSpan(i * 2048, 2048), raw.AsSpan(i * 2352, 2352), i, CdSectorMode.Mode1);
        return raw;
    }
    private static string Sha1(byte[] payload) => Convert.ToHexString(SHA1.HashData(payload)).ToLowerInvariant();
}
