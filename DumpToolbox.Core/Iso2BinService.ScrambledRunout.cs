using System.Buffers.Binary;
namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    // A run-out hypothesis derived from the baked payload, not a reference-sector template.
    // The final two frames carry the run-out hypothesis; one independent XA
    // flag correction may join it. Every supplied hash must verify.
    internal static async Task<bool> TryMatchScrambledRunoutAsync(string partial, long sectors, CdSectorMode mode,
        HashTarget target, IProgress<string>? activity, CancellationToken ct, bool retainedLoggedFraming = false)
    {
        if (sectors < 19 || target.Size != sectors * 2352 || target.NormalizedMd5 is null && target.NormalizedSha1 is null) return false;
        int user = mode == CdSectorMode.Mode1 ? 16 : 24;
        byte[] first = new byte[2352], last = new byte[2352], vd = new byte[2352], mask = new byte[2352];
        using (var input = File.OpenRead(partial))
        {
            input.Position = 16L * 2352; input.ReadExactly(vd);
            long volume = BinaryPrimitives.ReadUInt32LittleEndian(vd.AsSpan(user + 80));
            if (vd[user] != 1 || !vd.AsSpan(user + 1, 5).SequenceEqual("CD001"u8) ||
                volume < 17 || volume > sectors || sectors - volume > 512) return false;
            input.Position = (sectors - 2) * 2352; input.ReadExactly(first); input.ReadExactly(last);
        }
        if (first.AsSpan(user, 2048).ContainsAnyExcept((byte)0)) return false;
        CdPregapScrambleService.ScrambleSectorInPlace(mask);
        int end = user + 2048;
        byte[] word = Enumerable.Range(0, 4).Select(i => (byte)(last[end - 64 + i] ^ mask[end - 64 + i])).ToArray();
        for (int i = end - 64; i < end; i++)
            if ((last[i] ^ mask[i]) != word[(i - end + 64) % 4]) return false;
        int repeat = BinaryPrimitives.ReadInt32LittleEndian(word);
        activity?.Report("Target mismatch: testing payload-derived scrambled run-out, block indicators and terminal interpolation; all supplied hashes required.");
        string candidate = partial + "." + Guid.NewGuid().ToString("N") + ".runout-candidate";
        Dictionary<uint, (int Lba, byte Xor)>? xaCorrections = null;
        Dictionary<uint, List<(int Lba, byte Xor)>>? xaCollisions = null;
        IEnumerable<(int Lba, byte Xor)> FindXaCorrections(uint wanted)
        {
            // Joint recovery is bounded to CD-sized inputs and one EOR/DATA/EOF
            // flag correction outside the two run-out frames. No payload guesses.
            if (retainedLoggedFraming || mode != CdSectorMode.Mode2Form1 || sectors > 450_000) yield break;
            if (xaCorrections is null)
            {
                xaCorrections = new(checked((int)sectors * 7));
                xaCollisions = new();
                byte[] flags = [1, 8, 0x80, 0x81, 0x88, 0x89, 9];
                uint original = Crc32.Compute(BuildXaCandidateSector(0, new byte[2048], 0, false, true));
                uint[] weights = flags.Select(f => original ^ Crc32.Compute(BuildXaCandidateSector(0, new byte[2048], f, false, true))).ToArray();
                var shift = Crc32.CreateShiftOperator(2352).CreateByteTables();
                for (int lba = checked((int)sectors) - 1; lba >= 0; lba--)
                {
                    if ((lba & 4095) == 0) ct.ThrowIfCancellationRequested();
                    for (int i = 0; i < flags.Length; i++)
                    {
                        if (lba < sectors - 2 && !xaCorrections.TryAdd(weights[i], (lba, flags[i])))
                        {
                            if (!xaCollisions.TryGetValue(weights[i], out var duplicates))
                                xaCollisions[weights[i]] = duplicates = new();
                            duplicates.Add((lba, flags[i]));
                        }
                        weights[i] = Crc32.ShiftOperator.ApplyByteTables(shift, weights[i]);
                    }
                }
            }
            if (xaCorrections.TryGetValue(wanted, out var firstEdit)) yield return firstEdit;
            if (xaCollisions!.TryGetValue(wanted, out var others))
                foreach (var edit in others) yield return edit;
        }
        try
        {
            IEnumerable<(string Name, int Uniform, byte[]? Map)> policies = [("preserved XA", -1, null)];
            if (mode == CdSectorMode.Mode2Form1 && !retainedLoggedFraming)
            {
                var profiles = await ReadXaFilesystemProfilesAsync(partial, checked((int)sectors), activity, ct);
                // Bound the joint search to the leading mastering policies, rather
                // than multiplying run-out trials by thousands of flag variations.
                policies = policies.Append(("zero XA", 0, null)).Concat(
                    profiles.Take(3).Select(p => (p.Name, 0, (byte[]?)p.Submodes)));
            }
            foreach (var policy in policies)
            {
                if (policy.Uniform >= 0)
                {
                    using var input = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024);
                    using var rewrite = new FileStream(candidate, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024);
                    var frame = new byte[2352];
                    for (long lba = 0; lba < sectors; lba++)
                    {
                        if ((lba & 255) == 0) ct.ThrowIfCancellationRequested();
                        input.ReadExactly(frame);
                        if (frame[15] != 2 || (frame[18] & 32) != 0) return false;
                        byte submode = policy.Map?[(int)lba] ?? (byte)policy.Uniform;
                        if ((submode & 0x20) != 0 && frame.AsSpan(24, 2048).ContainsAnyExcept((byte)0))
                            break; // This profile cannot represent the retained payload.
                        frame = BuildXaCandidateSector(lba, frame.AsSpan(24, 2048), submode, (submode & 0x20) != 0, true);
                        rewrite.Write(frame);
                    }
                }
                else File.Copy(partial, candidate, true);
                if (new FileInfo(candidate).Length != sectors * 2352) continue;
                var baseline = await ReadXaTargetHashesAsync(candidate, ct);
                if (MatchesXaTarget(baseline, target))
                {
                    if (policy.Uniform < 0) return false; // Original output already matches.
                    ct.ThrowIfCancellationRequested();
                    File.Move(candidate, partial, true);
                    activity?.Report($"RUN-OUT XA TARGET MATCHED: {policy.Name}; every supplied target hash matches.");
                    return true;
                }
                var screen = new ImageCrc32Patches(sectors * 2352, baseline.Crc);
                using (var input = File.OpenRead(candidate))
                { input.Position = (sectors - 2) * 2352; input.ReadExactly(first); input.ReadExactly(last); }
                for (int a = 0; a < 8; a++)
                for (int b = 0; b < 8; b++)
                foreach (bool interpolate in new[] { false, true })
                foreach (int terminalSubmode in mode == CdSectorMode.Mode1 ? new[] { -1 } : new[] { -1, 0, 8, 0x20, 0x28 })
                foreach (int penultimateSubmode in mode == CdSectorMode.Mode1 ? new[] { -1 } : new[] { 0, 8, 0x20, 0x28 })
                foreach (bool penultimateEdc in penultimateSubmode >= 0 && (penultimateSubmode & 0x20) != 0 ? new[] { false, true } : new[] { false })
                {
                    ct.ThrowIfCancellationRequested();
                    byte[] one = (byte[])first.Clone(), two = (byte[])last.Clone();
                    one[15] = (byte)((mode == CdSectorMode.Mode1 ? 1 : 2) + (a << 5)); two[15] = (byte)((mode == CdSectorMode.Mode1 ? 1 : 2) + (b << 5));
                    if (mode == CdSectorMode.Mode1)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(one.AsSpan(2064), CdRawSectorCodec.ComputeEdc(one.AsSpan(0, 2064)));
                        CdRawSectorCodec.GenerateEcc(one, false);
                    }
                    else one.AsSpan(16).Clear(); // Zero Mode 2 run-out, without EDC/ECC.
                    if (penultimateSubmode >= 0) one[18] = one[22] = (byte)penultimateSubmode;
                    if (penultimateEdc)
                        BinaryPrimitives.WriteUInt32LittleEndian(one.AsSpan(2348), CdRawSectorCodec.ComputeEdc(one.AsSpan(16, 2332)));
                    if (terminalSubmode >= 0) two[18] = two[22] = (byte)terminalSubmode;
                    for (int i = end; i < 2352; i++) two[i] = (byte)(word[(i - end) % 4] ^ mask[i]);
                    if (interpolate)
                        for (int step = 1; step <= 3; step++)
                        {
                            // Four-sample linear transition from the observed signed word to -256.
                            int value = (int)(((long)repeat * (4 - step) - 256L * step) >> 2);
                            BinaryPrimitives.WriteInt32LittleEndian(two.AsSpan(2336 + step * 4), value);
                            for (int j = 0; j < 4; j++) two[2336 + step * 4 + j] ^= mask[2336 + step * 4 + j];
                        }
                    ImageBytePatch[] patches = [new((sectors - 2) * 2352, first, one), new((sectors - 1) * 2352, last, two)];
                    uint crc = screen.Calculate(patches);
                    var edits = new List<ImageBytePatch?>();
                    if (crc == target.Crc32) edits.Add(null);
                    else foreach (var edit in FindXaCorrections(crc ^ target.Crc32))
                    {
                        byte[] before = new byte[2352];
                        using (var read = File.OpenRead(candidate))
                        { read.Position = (long)edit.Lba * 2352; read.ReadExactly(before); }
                        if (before[15] != 2 || (before[18] & 0x20) != 0) continue;
                        byte[] after = (byte[])before.Clone();
                        after[18] ^= edit.Xor; after[22] ^= edit.Xor;
                        SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
                        var patch = new ImageBytePatch((long)edit.Lba * 2352, before, after);
                        if (screen.Calculate(patches.Append(patch).ToArray()) == target.Crc32) edits.Add(patch);
                    }
                    foreach (var edit in edits)
                    {
                    using (var write = new FileStream(candidate, FileMode.Open, FileAccess.Write, FileShare.None))
                    {
                        write.Position = (sectors - 2) * 2352; write.Write(one); write.Write(two);
                        if (edit is not null) { write.Position = edit.Offset; write.Write(edit.Replacement); }
                    }
                    var hashes = await ReadXaTargetHashesAsync(candidate, ct);
                    if (MatchesXaTarget(hashes, target))
                    {
                        ct.ThrowIfCancellationRequested(); File.Move(candidate, partial, true);
                        activity?.Report($"RUN-OUT TARGET MATCHED: {policy.Name}, payload-derived repeating word, Mode bytes {one[15]:X2}/{two[15]:X2}, run-out XA {one[18]:X2}/{two[18]:X2}, penultimate Form 2 EDC {penultimateEdc}, terminal interpolation {interpolate}, XA flag correction {(edit is null ? "none" : "LBA " + edit.Offset / 2352)}; every supplied target hash matches.");
                        return true;
                    }
                    using var restore = new FileStream(candidate, FileMode.Open, FileAccess.Write, FileShare.None);
                    restore.Position = (sectors - 2) * 2352; restore.Write(first); restore.Write(last);
                    if (edit is not null) { restore.Position = edit.Offset; restore.Write(edit.Original); }
                    }
                }
            }
            return false;
        }
        finally { if (File.Exists(candidate)) File.Delete(candidate); }
    }
}

