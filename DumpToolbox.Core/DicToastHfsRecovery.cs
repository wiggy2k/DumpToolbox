using System.Buffers.Binary;

namespace DumpToolbox.Core;

/// <summary>Toast candidates derived from DIC partition geometry and logged bytes only.
/// The system-area recovery service verifies every candidate against original whole-image hashes.</summary>
internal static class DicToastHfsRecovery
{
    internal static IReadOnlyList<(string Pattern, IReadOnlyList<ImageBytePatch> Patches)> Preview(
        SkeletonInspectionResult inspection, string path, CancellationToken token,
        IReadOnlyDictionary<long, (byte[] Data, bool[] Known)>? loggedEvidence = null)
    {
        var result = new List<(string, IReadOnlyList<ImageBytePatch>)>();
        if (inspection.DicHfsPartitions is not { Count: > 0 }) return result;
        var evidence = loggedEvidence ?? DicLogImportService.ReadFillEvidence(inspection, token);
        using var stream = File.OpenRead(path);
        foreach (var partition in inspection.DicHfsPartitions)
        {
            token.ThrowIfCancellationRequested();
            // Only supported Toast partition-map families are eligible for templates.
            if (!partition.Name.Contains("Toast", StringComparison.OrdinalIgnoreCase) || partition.BlockCount < 4) continue;
            long end = ((long)partition.StartBlock + partition.BlockCount) * 512;
            long alternateByte = end - 1024;
            long alternateLba = alternateByte / 2048;
            int alternateOffset = (int)(alternateByte % 2048);
            var mdbPatches = new List<ImageBytePatch>();
            if (evidence.TryGetValue(alternateLba, out var alternate) &&
                alternateOffset + 512 <= alternate.Data.Length &&
                alternate.Known.Skip(alternateOffset).Take(512).Count(x => x) == 512 &&
                ValidMdb(alternate.Data.AsSpan(alternateOffset, 512), partition.BlockCount))
            {
                var patch = Patch(partition.MasterDirectoryBlockLba, partition.MasterDirectoryBlockByteOffset,
                    alternate.Data.AsSpan(alternateOffset, 512).ToArray(), partition.Phase1Synthesized);
                if (patch is not null) mdbPatches.Add(patch);
            }
            var tailPatches = new List<ImageBytePatch>();
            long imageEnd = (inspection.BaseLba + stream.Length / inspection.SectorSize) * 2048L;
            if (end % 2048 == 0 && imageEnd - end == 152L * 2048)
            {
                bool valid = true;
                for (long lba = end / 2048; lba < imageEnd / 2048; lba++)
                {
                    token.ThrowIfCancellationRequested();
                    if (Occupied(lba) || evidence.TryGetValue(lba, out var known) &&
                        known.Data.Where((b, n) => n < known.Known.Length && known.Known[n]).Any(b => b != 0))
                    { valid = false; break; }
                    var patch = Patch(lba, 0, new byte[2048], false);
                    if (patch is not null) tailPatches.Add(patch);
                }
                if (!valid) tailPatches.Clear();
            }
            Add("Toast alternate MDB", mdbPatches);
            Add("Toast 152-sector zero post-HFS tail", tailPatches);
            var combined = mdbPatches.Concat(tailPatches).ToList();
            Add(tailPatches.Count > 0 ? "Toast alternate MDB and 152-sector zero post-HFS tail" : "Toast alternate MDB", combined);
            var assessment = new ToastHybridRecoveryAssessment("", "", partition.PartitionStartLba,
                partition.PartitionStartByteOffset, partition.BlockCount, 0, 0, 0, 0, 0, 0, 0, 0, 0, false, 0, 0, false, "");
            foreach (var template in SkeletonResurrectionService.EnumerateToastHybridSystemAreas(assessment, inspection.BaseLba))
            {
                var originals = new List<byte[]>();
                for (int n = 0; n < 16; n++) { var frame = new byte[inspection.SectorSize]; stream.Position = (long)n * frame.Length; if (stream.Position + frame.Length > stream.Length) break; stream.ReadExactly(frame); originals.Add(frame); }
                if (originals.Count != 16) continue;
                var patches = DicKnownSystemAreaRecoveryService.BuildPatches(inspection, originals, template.Payload);
                if (patches is null) continue;
                // Partial logged system-area bytes are authoritative too.
                if (patches.Any(p => Conflicts(inspection.BaseLba + p.Offset / inspection.SectorSize,
                    PayloadOffset(p.Replacement), p.Replacement))) continue;
                Add(template.Pattern, patches);
                if (combined.Count > 0)
                    Add(template.Pattern + (tailPatches.Count > 0 ? "; alternate MDB and post-HFS tail" : "; alternate MDB"), patches.Concat(combined).ToList());
            }

            void Add(string pattern, IReadOnlyList<ImageBytePatch> patches)
            { if (patches.Count > 0 && patches.Select(p => p.Offset).Distinct().Count() == patches.Count) result.Add((pattern, patches)); }

            bool Occupied(long lba) => inspection.Entries.Any(entry => entry.DataLength > 0 &&
                (entry.Extents is { Count: > 0 } ? entry.Extents.Any(e => lba >= e.ExtentLba && lba < e.ExtentLba + (e.DataLength + 2047) / 2048)
                    : lba >= entry.ExtentLba && lba < entry.ExtentLba + (entry.DataLength + 2047) / 2048));

            bool Conflicts(long lba, int offset, byte[] frame) => offset < 0 || evidence.TryGetValue(lba, out var known) &&
                Enumerable.Range(0, Math.Min(2048, known.Data.Length)).Any(n => known.Known[n] && frame[offset + n] != known.Data[n]);

            ImageBytePatch? Patch(long lba, int byteOffset, byte[] bytes, bool provisional)
            {
                long frameOffset = (lba - inspection.BaseLba) * inspection.SectorSize;
                if (frameOffset < 0 || frameOffset + inspection.SectorSize > stream.Length || Occupied(lba)) return null;
                var frame = new byte[inspection.SectorSize]; stream.Position = frameOffset; stream.ReadExactly(frame);
                int payloadOffset = PayloadOffset(frame);
                if (payloadOffset < 0 || byteOffset + bytes.Length > 2048) return null;
                var current = frame.AsSpan(payloadOffset + byteOffset, bytes.Length);
                if (current.SequenceEqual(bytes)) return null;
                if (inspection.DicExactMainInfoLbas?.Contains(lba) == true || inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                    inspection.DicExactZeroSectorLbas?.Contains(lba) == true || inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true ||
                    !provisional && current.ContainsAnyExcept((byte)0)) return null;
                var replacement = (byte[])frame.Clone(); bytes.CopyTo(replacement, payloadOffset + byteOffset);
                if (Conflicts(lba, payloadOffset, replacement)) return null;
                if (inspection.SectorSize == 2352) SkeletonResurrectionService.RebuildForm1ProtectionFields(replacement,
                    inspection.DicMode2Form1QFaultLbas?.Contains(lba) == true);
                return new(frameOffset, frame, replacement);
            }

            int PayloadOffset(byte[] frame) => inspection.SectorSize == 2048 ? 0 : frame[15] == 1 ? 16 :
                frame[15] == 2 && (frame[18] & 0x20) == 0 ? 24 : -1;
        }
        return result;
    }

    internal static bool ValidMdb(ReadOnlySpan<byte> mdb, uint partitionBlocks)
    {
        if (partitionBlocks < 4 || mdb.Length < 512 || BinaryPrimitives.ReadUInt16BigEndian(mdb) != 0x4244 || mdb[36] is 0 or > 27) return false;
        uint size = BinaryPrimitives.ReadUInt32BigEndian(mdb.Slice(20));
        uint count = BinaryPrimitives.ReadUInt16BigEndian(mdb.Slice(18));
        uint first = BinaryPrimitives.ReadUInt16BigEndian(mdb.Slice(28));
        return size >= 512 && size % 512 == 0 && count > 0 && first >= 3 &&
            first + (ulong)count * (size / 512) <= partitionBlocks - 2 &&
            BinaryPrimitives.ReadUInt16BigEndian(mdb.Slice(34)) <= count;
    }
}
