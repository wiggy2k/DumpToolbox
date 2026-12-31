using static DumpToolbox.Core.DicJolietNativeNamespace;
namespace DumpToolbox.Core;

public sealed partial class DicForwardIsoAliasRecoveryService
{
    private static IEnumerable<long> UnsupportedRawRecipes(SkeletonInspectionResult inspection) =>
        (inspection.DicExactZeroSectorLbas ?? new HashSet<long>()).Concat(inspection.DicFill55ExceptHeaderLbas ?? new HashSet<long>())
        .Concat(inspection.DicLoggedFill55ExceptHeaderLbas ?? new HashSet<long>()).Concat(inspection.DicUnresolvedEccEdcMismatchLbas ?? new HashSet<long>())
        .Concat(inspection.DicMode2Form1QFaultLbas ?? new HashSet<long>()).Concat(inspection.NoEdcLbas ?? new HashSet<long>()).Concat(inspection.DicBlockIndicatorLbas)
        .Concat(inspection.DicMode1ReservedOverrides.Keys);

    internal static long MaximumEofPatchBytes(IReadOnlyList<EofSlackRule> rules, IReadOnlyList<SkeletonContentEntry> entries, bool easyCreator)
    {
        long bytes = 0;
        foreach (var rule in rules)
        {
            long count = entries.Count(e => e.DataLength >= rule.MinimumFileLengthBytes && e.DataLength > 0 && e.DataLength % 2048 is > 0 and < 2048 &&
                e.DataLength % 2048 % rule.TailBlockSize != 0 && e.ExtentLba + (e.DataLength - 1) / 2048 - rule.DeltaSectors >= 0 &&
                (!rule.RequireSameFileSource || (e.DataLength - 1) / 2048 >= rule.DeltaSectors));
            bool recursive = easyCreator && rule.BufferSectorCount > 0 && rule.BufferSectorOffsetStep == -4;
            // Base, recursive and generic-XA copies plus the base+empty suffix
            // context. This is an upper bound before any preview allocation.
            bytes = checked(bytes + ((recursive ? 4 : 1) * count + (recursive ? entries.Count(e => e.DataLength == 0) : 0)) * 2352 * 2);
        }
        return bytes;
    }

    internal static bool ContextsAvoidMetadata(IReadOnlyList<ImageBytePatch> patches, IReadOnlySet<long> metadata,
        IReadOnlySet<long> primary, IReadOnlySet<long> descriptors)
        => patches.All(p => p.Offset >= 0 && p.Offset % 2352 == 0 && p.Original.Length == 2352 && p.Replacement.Length == 2352 &&
            !metadata.Contains(p.Offset / 2352) && !primary.Contains(p.Offset / 2352) && !descriptors.Contains(p.Offset / 2352));

    internal static bool PreservesContextBytes(IReadOnlyList<ImageBytePatch> patches,
        IReadOnlyDictionary<long, (byte[] Data, bool[] Known)> evidence, IReadOnlyList<(uint Extent, long Length)> live)
    {
        foreach (var patch in patches)
        {
            if (patch.Offset < 0 || patch.Offset % 2352 != 0 || patch.Original.Length != 2352 || patch.Replacement.Length != 2352) return false;
            int user = DicJolietPathTableOrderingRecoveryService.PayloadOffset(patch.Replacement);
            if (user < 0 || DicJolietPathTableOrderingRecoveryService.PayloadOffset(patch.Original) != user ||
                !patch.Original.AsSpan(0, user).SequenceEqual(patch.Replacement.AsSpan(0, user))) return false;
            long lba = patch.Offset / 2352;
            foreach (var file in live.Where(f => f.Length > 0 && lba >= f.Extent && lba < f.Extent + (f.Length + 2047) / 2048))
            {
                int count = (int)Math.Min(2048, file.Length - (lba - file.Extent) * 2048);
                if (!patch.Original.AsSpan(user, count).SequenceEqual(patch.Replacement.AsSpan(user, count))) return false;
            }
            if (evidence.TryGetValue(lba, out var known))
                for (int n = 0; n < 2048; n++) if (known.Known[n] && patch.Replacement[user + n] != known.Data[n]) return false;
        }
        return true;
    }

    internal static bool SameLogicalRecordBody(byte[] before, byte[] after)
    {
        var a = Records(before); var b = Records(after);
        return a is not null && b is not null && Le(a[0], 10) == Le(b[0], 10) &&
            a.Select(RecordIdentity).Order(StringComparer.Ordinal).SequenceEqual(b.Select(RecordIdentity).Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }
}
