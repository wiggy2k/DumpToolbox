using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

public sealed record DicJolietMetadataPreview(DicJolietNameUpdateResult Update, IReadOnlyList<ImageBytePatch> Patches);

public sealed partial class DicLogImportService
{
    // Preserve every default synthesis choice except the independently logged
    // PRIMARY path-table order. This remains an unverified joint candidate.
    internal Task<DicJolietMetadataPreview> PreviewMatchedPrimaryPathTableAsync(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, JolietRecordOrdering records, CancellationToken token)
        => Task.Run(() =>
        {
            var patches = new List<ImageBytePatch>();
            var update = ApplyMatchedJolietNamesCore(inspection, matches, sourceDirectory, true,
                records, JolietPathTableOrdering.PreservePrimaryDirectoryOrder, null, token, patches);
            return new DicJolietMetadataPreview(update, patches);
        }, token);

    public Task<DicJolietMetadataPreview> PreviewMatchedJolietNamesAsync(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, bool forceMatchedJolietNames, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            var patches = new List<ImageBytePatch>();
            var update = ApplyMatchedJolietNamesCore(inspection, matches, sourceDirectory,
                forceMatchedJolietNames, null, null, null, cancellationToken, patches);
            return new DicJolietMetadataPreview(update, patches);
        }, cancellationToken);

    public Task<DicJolietMetadataPreview> PreviewMatchedJolietVariationAsync(
        SkeletonInspectionResult inspection, IReadOnlyDictionary<string, SkeletonSourceMatch> matches,
        string sourceDirectory, bool forceMatchedJolietNames, JolietNamingVariation variation,
        CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            var patches = new List<ImageBytePatch>();
            var update = ApplyMatchedJolietNamesCore(inspection, matches, sourceDirectory,
                forceMatchedJolietNames, variation.RecordOrdering, variation.PathTableOrdering,
                variation, cancellationToken, patches);
            return new DicJolietMetadataPreview(update, patches);
        }, cancellationToken);

    public async Task MaterializeJolietPreviewAsync(string rebuiltImagePath, string candidatePath,
        DicJolietMetadataPreview preview, IProgress<DicDonorProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!preview.Update.Updated) throw new InvalidOperationException("The Joliet preview was not generated safely.");
        if (Path.GetFullPath(rebuiltImagePath).Equals(Path.GetFullPath(candidatePath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A candidate must use a separate path.", nameof(candidatePath));
        try
        {
            await CopyJolietOrderingCandidateAsync(rebuiltImagePath, candidatePath, progress, cancellationToken).ConfigureAwait(false);
            using var stream = new FileStream(candidatePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            foreach (var patch in preview.Patches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var original = new byte[patch.Original.Length];
                stream.Position = patch.Offset;
                ReadExactly(stream, original, cancellationToken);
                if (!original.AsSpan().SequenceEqual(patch.Original))
                    throw new InvalidOperationException("The rebuilt image changed after its Joliet preview was calculated.");
                stream.Position = patch.Offset;
                stream.Write(patch.Replacement);
            }
            stream.Flush(true);
        }
        catch
        {
            TryDeleteJolietOrderingCandidate(candidatePath);
            throw;
        }
    }
}
