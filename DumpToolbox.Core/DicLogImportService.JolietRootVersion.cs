using System.Buffers.Binary;

namespace DumpToolbox.Core;

public sealed partial class DicLogImportService
{
    internal static bool? SelectVersioningFromExactRootLength(long logged, long versioned, long unversioned, bool captured)
    {
        if (!captured || logged <= 0 || logged % 2048 == 0 || versioned <= 0 || unversioned <= 0) return null;
        bool with = logged == versioned, without = logged == unversioned;
        return with == without ? null : with;
    }

    private static IReadOnlyDictionary<long, uint> ReadCapturedExactJolietRootLengths(
        SkeletonInspectionResult inspection, CancellationToken token)
    {
        var result = new Dictionary<long, uint>();
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return result;
        foreach (var (lba, capture) in ReadFillEvidence(inspection, token))
        {
            token.ThrowIfCancellationRequested();
            if (capture.Data.Length < 2048 || capture.Known.Length < 2048 ||
                !Enumerable.Range(0, 7).All(n => capture.Known[n]) ||
                !Enumerable.Range(156, 34).All(n => capture.Known[n]) ||
                capture.Data[0] != 2 || !capture.Data.AsSpan(1, 5).SequenceEqual("CD001"u8)) continue;
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(capture.Data.AsSpan(166, 4));
            if (length > 0 && length <= 8 * 1024 * 1024 && length % 2048 != 0 &&
                length == BinaryPrimitives.ReadUInt32BigEndian(capture.Data.AsSpan(170, 4))) result[lba] = length;
        }
        return result;
    }
}
