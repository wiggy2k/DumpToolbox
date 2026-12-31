using System.Numerics;

namespace DumpToolbox.Core;

internal static class Crc32PatchSolver
{
    internal static IEnumerable<uint> Solve(uint[] effects, uint target)
    {
        var basis = new uint[32]; var masks = new uint[32]; var nullspace = new List<uint>();
        for (int n = 0; n < effects.Length; n++)
        {
            uint vector = effects[n], mask = 1u << n;
            while (vector != 0)
            {
                int pivot = BitOperations.Log2(vector);
                if (basis[pivot] == 0) { basis[pivot] = vector; masks[pivot] = mask; break; }
                vector ^= basis[pivot]; mask ^= masks[pivot];
            }
            if (vector == 0 && mask != 0) nullspace.Add(mask);
        }
        uint solution = 0;
        while (target != 0)
        {
            int pivot = BitOperations.Log2(target); if (basis[pivot] == 0) yield break;
            target ^= basis[pivot]; solution ^= masks[pivot];
        }
        if (nullspace.Count > 4) yield break;
        for (int n = 0; n < 1 << nullspace.Count; n++)
        {
            uint value = solution;
            for (int bit = 0; bit < nullspace.Count; bit++) if ((n & 1 << bit) != 0) value ^= nullspace[bit];
            yield return value;
        }
    }
}
