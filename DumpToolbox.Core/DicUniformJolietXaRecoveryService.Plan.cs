using System.Buffers.Binary;

namespace DumpToolbox.Core;

public sealed partial class DicUniformJolietXaRecoveryService
{
    /// <summary>The existing shared directory-record XA-number model, prepared once
    /// for composition with a disjoint tail patch. It changes no names or ordering.</summary>
    internal sealed class MetadataPlan
    {
        private readonly Dictionary<long, byte[]> _frames;
        private readonly Dictionary<long, List<int>> _fields;
        private readonly Dictionary<uint, List<byte>> _numbers = new();
        internal int FieldCount { get; }
        internal int SectorCount => _frames.Count;
        internal IReadOnlyList<byte> NumbersForDelta(uint delta) => _numbers.TryGetValue(delta, out var values) ? values : [];
        internal MetadataPlan(Dictionary<long, byte[]> frames, Dictionary<long, List<int>> fields,
            Func<byte, bool> allowed, ImageCrc32Patches screen, uint initial)
        {
            _frames = frames; _fields = fields; FieldCount = fields.Values.Sum(f => f.Count);
            uint zero = screen.Calculate(Build(0));
            uint[] basis = Enumerable.Range(0, 8).Select(bit => screen.Calculate(Build((byte)(1 << bit))) ^ zero).ToArray();
            for (int n = 0; n < 256; n++)
            {
                if (!allowed((byte)n)) continue;
                uint value = zero; for (int bit = 0; bit < 8; bit++) if ((n & (1 << bit)) != 0) value ^= basis[bit];
                uint delta = value ^ initial;
                if (!_numbers.TryGetValue(delta, out var numbers)) _numbers[delta] = numbers = [];
                numbers.Add((byte)n);
            }
        }
        internal IReadOnlyList<ImageBytePatch> Build(byte number)
        {
            var patches = new List<ImageBytePatch>();
            foreach (var p in _fields)
            {
                byte[] original = _frames[p.Key]; if (p.Value.All(n => original[n] == number)) continue;
                byte[] after = original.ToArray(); foreach (int at in p.Value) after[at] = number;
                SkeletonResurrectionService.RebuildForm1ProtectionFields(after);
                patches.Add(new(p.Key * 2352, original, after));
            }
            return patches;
        }
    }

    internal static MetadataPlan? PrepareNativeTailMetadata(SkeletonInspectionResult inspection, string imagePath,
        long volume, IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> known, ImageCrc32Patches screen, uint initial,
        CancellationToken token, bool rootPrefixOnly = false)
    {
        if (inspection.BaseLba != 0 || inspection.SectorSize != 2352) return null;
        using var input = File.OpenRead(imagePath);
        byte[]? Read(long lba)
        {
            if (lba < 16 || lba >= volume) return null;
            var frame = new byte[2352]; input.Position = lba * 2352; input.ReadExactly(frame); return frame;
        }
        var pending = new Queue<(long Lba, long Bytes)>();
        long supplementaryRoot = -1;
        for (long lba = 16; lba < Math.Min(64, volume); lba++)
        {
            var frame = Read(lba); if (frame is null) return null; int user = User(frame);
            if (user < 0 || !frame.AsSpan(user + 1, 5).SequenceEqual("CD001"u8)) break;
            if (frame[user] != 2 || !frame.AsSpan(user + 88, 2).SequenceEqual("%/"u8)) continue;
            uint root = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 158));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user + 166));
            if (root != BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(user + 162)) ||
                size != BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(user + 170))) return null;
            supplementaryRoot = root; pending.Enqueue((root, size)); break;
        }
        if (pending.Count == 0) return null;
        var primary = DicLogImportService.ReadPrimaryFilesystemProtection(inspection, token);
        var visited = new HashSet<long>(); var frames = new Dictionary<long, byte[]>();
        var fields = new Dictionary<long, List<int>>(); int fieldCount = 0; long budget = 0;
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested(); var node = pending.Dequeue();
            if (!visited.Add(node.Lba)) continue;
            budget += node.Bytes;
            if (visited.Count > 4096 || node.Bytes < 34 || node.Bytes > 8 * 1024 * 1024 || budget > 128 * 1024 * 1024) return null;
            for (long page = 0; page < (node.Bytes + 2047) / 2048; page++)
            {
                long lba = node.Lba + page;
                if (primary.Contains(lba) || inspection.Entries.Any(e => !e.IsSpecial && e.DataLength > 0 &&
                    (e.Extents is { Count: > 0 } ? e.Extents.Any(x => lba >= x.ExtentLba && (lba - x.ExtentLba) * 2048 < x.DataLength) :
                        lba >= e.ExtentLba && (lba - e.ExtentLba) * 2048 < e.DataLength))) return null;
                byte[]? frame = Read(lba); if (frame is null || frames.ContainsKey(lba) || frames.Count >= 1024) return null;
                int user = User(frame); if (user < 0) return null;
                var check = frame.ToArray(); SkeletonResurrectionService.RebuildForm1ProtectionFields(check);
                if (!check.AsSpan().SequenceEqual(frame)) return null;
                frames.Add(lba, frame);
                for (int at = 0; at < Math.Min(2048L, node.Bytes - page * 2048);)
                {
                    int record = user + at, length = frame[record]; if (length == 0) break;
                    if (length < 34 || at + length > 2048 || at + length > node.Bytes - page * 2048 || frame[record + 32] == 0) return null;
                    int id = frame[record + 32], tail = 33 + id + (id % 2 == 0 ? 1 : 0), suffix = length - 14;
                    if (!rootPrefixOnly || node.Lba == supplementaryRoot && id == 1 && frame[record + 33] is 0 or 1)
                    {
                        if (suffix < tail || frame[record + suffix + 6] != 'X' || frame[record + suffix + 7] != 'A' ||
                            frame.AsSpan(record + tail, suffix - tail).IndexOfAnyExcept((byte)0) >= 0) return null;
                        if (!fields.TryGetValue(lba, out var positions)) fields[lba] = positions = [];
                        positions.Add(record + suffix + 8); if (++fieldCount > 16384) return null;
                    }
                    if (!rootPrefixOnly && (frame[record + 25] & 2) != 0 && !(id == 1 && frame[record + 33] is 0 or 1))
                    {
                        uint child = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(record + 2));
                        uint size = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(record + 10));
                        if (child != BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(record + 6)) ||
                            size != BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(record + 14))) return null;
                        pending.Enqueue((child, size));
                    }
                    at += length;
                }
            }
        }
        if (rootPrefixOnly ? fieldCount != 2 || fields.SelectMany(p => p.Value.Select(at => frames[p.Key][at])).Distinct().Count() != 1 : fieldCount < 3) return null;
        bool Allowed(byte number) => fields.All(p => p.Value.All(at => frames[p.Key][at] == number) ||
            inspection.DicExactMainInfoLbas?.Contains(p.Key) != true && inspection.DicExactRawSectorOverrides?.ContainsKey(p.Key) != true &&
            inspection.DicExactZeroSectorLbas?.Contains(p.Key) != true && inspection.DicFill55ExceptHeaderLbas?.Contains(p.Key) != true &&
            inspection.DicLoggedFill55ExceptHeaderLbas?.Contains(p.Key) != true &&
            (!known.TryGetValue(p.Key, out var k) || p.Value.All(at => !k.Known[at - User(frames[p.Key])] || k.Data[at - User(frames[p.Key])] == number)));
        return new(frames, fields, Allowed, screen, initial);
    }
}
