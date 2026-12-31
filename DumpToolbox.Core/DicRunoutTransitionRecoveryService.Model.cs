using System.Buffers.Binary;

namespace DumpToolbox.Core;
internal static class CdRunoutTwoBurstModel
{
    internal const int First = 816, Second = 1320;
    internal static readonly byte[] Mask = MakeMask();
    static byte[] MakeMask()
    {
        var mask = new byte[2352];
        CdPregapScrambleService.ScrambleSectorInPlace(mask);
        return mask;
    }

    public static byte[] Generate(byte[] basis, int start, int groups, int firstHigh, int heldWord, int secondLow, int finalHigh, bool fade, bool sparsePrefix = false)
    {
        var initial = DicScrambledRunoutRecoveryService.BuildTerminal(basis, start, groups, false);
        var r = initial.Select((b, p) => (byte)(b ^ Mask[p])).ToArray();
        int S(int p, int c) => BinaryPrimitives.ReadInt16LittleEndian(Mask.AsSpan(p + c * 2));
        int V(int p, int c) => BinaryPrimitives.ReadInt16LittleEndian(r.AsSpan(p + c * 2));
        void Put(int p, int c, int value) => BinaryPrimitives.WriteInt16LittleEndian(r.AsSpan(p + c * 2), (short)value);
        if (sparsePrefix)
        {
            // Three isolated errors in each early span, six in the final span.
            for (int p = 16; p < start + groups * 48; p++)
                r[p] = Mask[p];
            for (int group = 0; group < groups; group++)
            for (int sample = 0; sample < (group == groups - 1 ? 6 : 3); sample++)
            for (int channel = 0; channel < 2; channel++)
            {
                int p = start + group * 48 + (group % 2) * 4 + sample * 8;
                Put(p, channel, (S(p - 4, channel) + S(p + 4, channel)) >> 1);
            }
        }
        else
        {
            for (int group = 1; group + 1 < groups; group += 2)
            {
                int p = start + (group + 1) * 48 - 4;
                for (int channel = 0; channel < 2; channel++)
                {
                    int a = S(p - 4, channel), b = S(p + 8, channel), first = (3 * a + b) >> 2;
                    Put(p, channel, first);
                    Put(p + 4, channel, (first + b) >> 1);
                }
            }
        }

        void Anchor(int p, int left, int right)
        {
            Put(p, 0, left);
            Put(p, 1, right);
        }

        void Ramp(int a, int b)
        {
            for (int c = 0; c < 2; c++)
            {
                int x = V(a, c), y = V(b, c), steps = (b - a) / 4;
                for (int step = 1; step < steps; step++)
                    Put(a + 4 * step, c, (x * (steps - step) + y * step) / steps - (x * (steps - step) + y * step < 0 && (x * (steps - step) + y * step) % steps != 0 ? 1 : 0));
            }
        }

        Anchor(First, S(First, 0), S(First, 1));
        Ramp(First - 16, First);
        Anchor(First + 8, (short)(firstHigh << 8 | (S(First + 8, 0) & 255)), S(First + 8, 1));
        Ramp(First, First + 8);
        Anchor(First + 16, S(First + 16, 0), S(First + 16, 1));
        Ramp(First + 8, First + 16);
        for (int p = First + 20; p <= First + 36; p += 4)
            r.AsSpan(First + 16, 4).CopyTo(r.AsSpan(p, 4));
        Anchor(First + 52, S(First + 52, 0), 0);
        Ramp(First + 36, First + 52);
        Anchor(First + 60, S(First + 60, 0), 0);
        Ramp(First + 52, First + 60);
        Anchor(First + 68, (short)heldWord, 0);
        Ramp(First + 60, First + 68);
        for (int p = First + 72; p <= Second - 16; p += 4)
            r.AsSpan(First + 68, 4).CopyTo(r.AsSpan(p, 4));
        Anchor(Second, (short)((S(Second, 0) & 0xFF00) | secondLow), S(Second, 1));
        Ramp(Second - 16, Second);
        Anchor(Second + 8, S(Second + 8, 0), S(Second + 8, 1));
        Ramp(Second, Second + 8);
        Anchor(Second + 16, S(Second + 16, 0), S(Second + 16, 1));
        Ramp(Second + 8, Second + 16);
        for (int p = Second + 20; p <= Second + 36; p += 4)
            r.AsSpan(Second + 16, 4).CopyTo(r.AsSpan(p, 4));
        Anchor(Second + 52, (short)(finalHigh << 8), 0);
        Ramp(Second + 36, Second + 52);
        Anchor(Second + 60, 0, 0);
        Ramp(Second + 52, Second + 60);
        r.AsSpan(Second + 60).Clear();
        if (fade)
            for (int step = 1; step <= 3; step++)
            {
                Put(2336 + step * 4, 0, -256 * step >> 2);
                Put(2336 + step * 4, 1, -step >> 2);
            }

        var result = (byte[])basis.Clone();
        result[15] = (byte)((basis[15] & 31) | 0xC0);
        for (int p = 16; p < 2352; p++)
            result[p] = (byte)(r[p] ^ Mask[p]);
        return result;
    }
}
