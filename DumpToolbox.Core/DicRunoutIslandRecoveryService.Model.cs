using System.Buffers.Binary;

namespace DumpToolbox.Core;

internal static class CdRunoutIslandModel
{
    private static readonly byte[] Mask = CreateMask();

    // Three briefly readable stereo samples separated by interpolated samples,
    // a hold, a four-step fade to zero and one partial left-channel sample.
    // Offsets and the partial high byte are bounded hypothesis parameters; they
    // are not asserted to be recoverable directly from a volume descriptor.
    internal static byte[] WithIsland(byte[] terminal, int firstGood, int partialHighByte)
    {
        if (terminal.Length != 2352 || firstGood < 88 || firstGood > 2272 || firstGood % 4 != 0 ||
            partialHighByte is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(firstGood));
        var encoded = new byte[2352];
        for (int p = 16; p < 2352; p++) encoded[p] = (byte)(terminal[p] ^ Mask[p]);
        for (int channel = 0; channel < 2; channel++)
        {
            int before = Sample(encoded, firstGood - 16, channel), after = Sample(Mask, firstGood, channel);
            for (int step = 1; step <= 4; step++)
                Put(encoded, firstGood - 16 + step * 4, channel, (before * (4 - step) + after * step) >> 2);
        }
        for (int p = firstGood + 4; p <= firstGood + 16; p += 4)
        for (int channel = 0; channel < 2; channel++)
            Put(encoded, p, channel, p % 8 == firstGood % 8 ? Sample(Mask, p, channel)
                : (Sample(Mask, p - 4, channel) + Sample(Mask, p + 4, channel)) >> 1);
        for (int p = firstGood + 20; p <= firstGood + 36; p += 4)
            encoded.AsSpan(firstGood + 16, 4).CopyTo(encoded.AsSpan(p, 4));
        for (int channel = 0; channel < 2; channel++)
        {
            int before = Sample(encoded, firstGood + 36, channel);
            for (int step = 1; step <= 4; step++)
                Put(encoded, firstGood + 36 + step * 4, channel, before * (4 - step) >> 2);
        }
        encoded.AsSpan(firstGood + 52).Clear();
        short peak = (short)(partialHighByte << 8);
        Put(encoded, firstGood + 56, 0, peak >> 1);
        Put(encoded, firstGood + 60, 0, peak);
        Put(encoded, firstGood + 64, 0, peak >> 1);
        var result = (byte[])terminal.Clone();
        for (int p = 16; p < 2352; p++) result[p] = (byte)(encoded[p] ^ Mask[p]);
        return result;
    }

    private static int Sample(byte[] bytes, int p, int channel) => BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(p + channel * 2));
    private static void Put(byte[] bytes, int p, int channel, int value) => BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(p + channel * 2), (short)value);
    private static byte[] CreateMask()
    {
        var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask); return mask;
    }
}
