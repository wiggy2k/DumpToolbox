using System.Security.Cryptography;

namespace DumpToolbox.Core.Tests;

public sealed class Iso2BinXaTargetTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "iso2bin-xa-" + Guid.NewGuid().ToString("N"));

    public Iso2BinXaTargetTests() => Directory.CreateDirectory(directory);
    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Theory]
    [InlineData(0x00, 0, 0x20, true)]
    [InlineData(0x00, 2, 0x20, true)]
    [InlineData(0x08, 1, 0x28, false)]
    [InlineData(0x89, 5, 0xe8, true)]
    [InlineData(0x49, 2, 0x31, true)]
    [InlineData(0xc9, 3, 0xb1, false)]
    [InlineData(0x11, 0, 0x20, true)]
    public async Task FindsUniformSubmodeAndBlankTail(int submode, int tail, int tailSubmode, bool edc)
    {
        byte[] cooked = Cooked();
        byte[] expected = Expected(cooked, (byte)submode, tail, (byte)tailSubmode, edc);
        string input = Path.Combine(directory, "input.iso"), output = Path.Combine(directory, "output.bin");
        await File.WriteAllBytesAsync(input, cooked);
        await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Mode2Form1, target: Target(expected));
        Assert.Equal(expected, await File.ReadAllBytesAsync(output));
        Assert.Equal(cooked, await File.ReadAllBytesAsync(input));
        Assert.Empty(Directory.GetFiles(directory, "*.partial*"));
    }

    [Fact]
    public async Task CrcHitWithWrongStrongHashKeepsStandardConversion()
    {
        byte[] cooked = Cooked();
        var target = Target(Expected(cooked, 0, 2, 0x20, true)) with { Md5 = new string('0', 32) };
        string input = Path.Combine(directory, "input.iso"), output = Path.Combine(directory, "output.bin");
        await File.WriteAllBytesAsync(input, cooked);
        await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Mode2Form1, target: target);
        Assert.Equal(Expected(cooked, 8, 0, 0x20, true), await File.ReadAllBytesAsync(output));
        Assert.Empty(Directory.GetFiles(directory, "*.partial*"));
    }

    [Fact]
    public async Task DoesNotReplaceNonblankPayloadWithForm2Zeros()
    {
        byte[] cooked = Cooked();
        cooked[^2048] = 42;
        byte[] altered = (byte[])cooked.Clone();
        Array.Clear(altered, altered.Length - 2048, 2048);
        string input = Path.Combine(directory, "input.iso"), output = Path.Combine(directory, "output.bin");
        await File.WriteAllBytesAsync(input, cooked);
        await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Mode2Form1,
            target: Target(Expected(altered, 0, 1, 0x20, true)));
        Assert.Equal(Expected(cooked, 8, 0, 0x20, true), await File.ReadAllBytesAsync(output));
    }

    [Fact]
    public async Task SearchesVirtualZeroPaddingUsingTargetGeometry()
    {
        byte[] cooked = Cooked()[..2048];
        byte[] padded = new byte[3 * 2048];
        cooked.CopyTo(padded, 0);
        byte[] expected = Expected(padded, 0, 2, 0x20, true);
        string input = Path.Combine(directory, "input.iso"), output = Path.Combine(directory, "output.bin");
        await File.WriteAllBytesAsync(input, cooked);
        await new Iso2BinService().ConvertAsync(input, output, Iso2BinModeSelection.Mode2Form1, target: Target(expected));
        Assert.Equal(expected, await File.ReadAllBytesAsync(output));
    }

    private static byte[] Cooked()
    {
        byte[] cooked = new byte[6 * 2048];
        for (int i = 0; i < 2048; i++) cooked[i] = (byte)(i * 37 + 11);
        return cooked;
    }

    [Fact]
    public async Task CancellationDuringSearchPreservesExistingDestinationAndCleansPartial()
    {
        byte[] cooked = Cooked();
        string input = Path.Combine(directory, "input.iso"), output = Path.Combine(directory, "output.bin");
        await File.WriteAllBytesAsync(input, cooked);
        byte[] originalOutput = [1, 2, 3];
        await File.WriteAllBytesAsync(output, originalOutput);
        using var cts = new CancellationTokenSource();
        var log = new CallbackProgress(message =>
        {
            if (message.Contains("searching XA submodes", StringComparison.Ordinal)) cts.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Iso2BinService().ConvertAsync(
            input, output, Iso2BinModeSelection.Mode2Form1,
            target: Target(Expected(cooked, 0, 2, 0x20, true)), activity: log, cancellationToken: cts.Token));
        Assert.Equal(originalOutput, await File.ReadAllBytesAsync(output));
        Assert.Empty(Directory.GetFiles(directory, "*.partial*"));
    }

    private sealed class CallbackProgress(Action<string> callback) : IProgress<string>
    {
        public void Report(string value) => callback(value);
    }

    private static HashTarget Target(byte[] expected) => new(expected.Length, Crc32.Compute(expected),
        Convert.ToHexString(MD5.HashData(expected)), Sha1: Convert.ToHexString(SHA1.HashData(expected)));

    private static byte[] Expected(byte[] cooked, byte submode, int tail, byte tailSubmode, bool edc)
    {
        int sectors = cooked.Length / 2048;
        byte[] expected = new byte[sectors * 2352];
        for (int lba = 0; lba < sectors; lba++)
        {
            byte[] sector = new byte[2352];
            if (lba >= sectors - tail)
                SkeletonResurrectionService.BuildMode2Form2Sector(lba, new byte[2324], 0, 0,
                    tailSubmode, 0, sector, generateEdc: edc);
            else
                SkeletonResurrectionService.BuildMode2Form1Sector(lba, cooked.AsSpan(lba * 2048, 2048),
                    0, 0, submode, 0, sector);
            sector.CopyTo(expected, lba * 2352);
        }
        return expected;
    }
}
