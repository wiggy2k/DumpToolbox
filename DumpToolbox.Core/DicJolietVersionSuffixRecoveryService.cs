using System.Globalization;
using System.Buffers.Binary;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>Bounded Joliet file-version candidates; normal profile defaults remain unchanged.</summary>
public sealed partial class DicJolietVersionSuffixRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,
        string imagePath, IReadOnlyDictionary<string, SkeletonSourceMatch> matches, string sources,
        DicJolietNameUpdateResult current, HashCalculationResult baseline,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default,
        bool forceMatchedJolietNames = false)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.BaseLba != 0 ||
            inspection.SectorSize is not (2048 or 2352) || !current.Updated ||
            current.RecordOrdering is null || current.PathTableOrdering is null ||
            !Directory.Exists(sources) || baseline.FileLength != inspection.SectorCount * inspection.SectorSize ||
            !uint.TryParse(inspection.ExpectedImageCrc32, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint expected) ||
            !uint.TryParse(baseline.Hashes.GetValueOrDefault("CRC32"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint actual) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1) ||
            inspection.Entries.Any(e => e.RequiresSource && !e.IsEmpty && !matches.ContainsKey(e.Path))) return null;

        // Original logs and matched ordinary names supply geometry/order. They need not
        // identify the publisher's formatter: the target hashes select this optional policy.
        var continuations = DicRockRidgeRecovery.Preview(inspection, imagePath, cancellationToken);
        var policies = new List<JolietNamingVariation>
        {
            new(current.RecordOrdering.Value, current.PathTableOrdering.Value, true, JolietNameShortening.Preserve, false)
        };
        if (continuations.Count > 0)
            policies.Add(new(current.RecordOrdering.Value, current.PathTableOrdering.Value, false, JolietNameShortening.Preserve, false));
        // Paired roots or a packed primary tree followed by supplementary tables are
        // native-log geometry, independent of the publisher or formatter strings.
        if (HasLoggedPairedRoots(inspection, cancellationToken))
            foreach (bool append in continuations.Count > 0 ? new[] { true, false } : new[] { true })
                policies.Add(new(JolietRecordOrdering.PreservePrimaryRecordOrder,
                    JolietPathTableOrdering.PreservePrimaryDirectoryOrder, append, JolietNameShortening.Preserve, false));
        foreach (var policy in policies.Distinct())
        {
            var preview = await new DicLogImportService().PreviewMatchedJolietVariationAsync(inspection,
                matches, sources, forceMatchedJolietNames, policy, cancellationToken);
            if (!preview.Update.Updated || preview.Patches.Count > 256) continue;
            var candidates = new List<(IReadOnlyList<ImageBytePatch> Patches, bool Continuation)>
            {
                (preview.Patches, false)
            };
            foreach (var continuation in continuations)
                if (continuation.Patches.All(extra => preview.Patches.All(p =>
                    extra.Offset + extra.Original.Length <= p.Offset || p.Offset + p.Original.Length <= extra.Offset)))
                    candidates.Add((preview.Patches.Concat(continuation.Patches).OrderBy(p => p.Offset).ToArray(), true));
            foreach (var candidate in candidates)
            {
                // Existing record-only/version-omission recovery owns standalone
                // unversioned layouts. Add only the missing atomic CE combination.
                if (!policy.AppendFileVersionSuffix && !candidate.Continuation) continue;
                if (candidate.Patches.Count == 0 ||
                    new ImageCrc32Patches(baseline.FileLength, actual).Calculate(candidate.Patches) != expected) continue;
                progress?.Report($"JOLIET FILE VERSIONS: Testing {(policy.AppendFileVersionSuffix ? ";1 suffixes" : "unversioned names")} with record order {policy.RecordOrdering} and path-table order {policy.PathTableOrdering}" +
                    (candidate.Continuation ? " and the logged Rock Ridge continuation." : "."));
                var verified = await DicPowerIsoRecoveryService.VerifyCandidateAsync(inspection, imagePath, baseline,
                    preview.Update, candidate.Patches, cancellationToken);
                if (verified is not null)
                {
                    progress?.Report("JOLIET FILE VERSIONS: The candidate matched the image size and every supplied target hash.");
                    return verified;
                }
            }
        }
        return null;
    }

    internal static bool HasLoggedPairedRoots(SkeletonInspectionResult inspection, CancellationToken token)
    {
        using var stream=File.OpenRead(inspection.EffectiveSkeletonPath);
        byte[] frame=new byte[inspection.SectorSize];uint primary=0, primaryBytes=0, supplementary=0;
        byte[]? pvd=null, svd=null;
        for(long lba=16;lba<Math.Min(64,inspection.SectorCount);lba++)
        {
            token.ThrowIfCancellationRequested();stream.Position=lba*frame.Length;
            if(stream.Position+frame.Length>stream.Length)return false;
            stream.ReadExactly(frame);
            int user=frame.Length==2048?0:frame[15]==1?16:frame[15]==2&&(frame[18]&32)==0?24:-1;
            if(user<0||!frame.AsSpan(user+1,5).SequenceEqual("CD001"u8)||frame[user+6]!=1)return false;
            if(frame[user]==255)break;
            if(frame[user]==1){primary=BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user+158));primaryBytes=BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user+166));pvd=frame.AsSpan(user,2048).ToArray();}
            if(frame[user]==2&&frame[user+88]=='%'&&frame[user+89]=='/'&&frame[user+90] is (byte)'@' or (byte)'C' or (byte)'E')
            { supplementary=BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user+158));svd=frame.AsSpan(user,2048).ToArray(); }
        }
        if(primary>0&&primaryBytes>=2048&&primaryBytes<=4*1024*1024&&
            supplementary==primary+(primaryBytes+2047L)/2048&&supplementary<inspection.SectorCount) return true;
        if(pvd is null || svd is null || string.IsNullOrWhiteSpace(inspection.HashPath) || !File.Exists(inspection.HashPath)) return false;
        var captured=DicLogImportService.ReadFillEvidence(inspection,token);
        byte[]? ReadLoggedSelf(uint lba)
        {
            token.ThrowIfCancellationRequested();
            if(lba>=inspection.SectorCount || !captured.TryGetValue(lba,out var evidence) ||
                evidence.Data.Length<34 || evidence.Known.Length<34 || evidence.Known.Take(34).Any(k=>!k)) return null;
            stream.Position=(long)lba*frame.Length;
            if(stream.Position+frame.Length>stream.Length)return null;
            stream.ReadExactly(frame);
            int user=frame.Length==2048?0:frame[15]==1?16:frame[15]==2&&(frame[18]&32)==0?24:-1;
            return user>=0 && frame.AsSpan(user,34).SequenceEqual(evidence.Data.AsSpan(0,34))
                ? evidence.Data.AsSpan(0,34).ToArray() : null;
        }
        return HasPackedNamespaceGeometry(pvd,svd,DicLogImportService.ReadLoggedPrimaryPathTable(inspection,token),
            inspection.SectorCount,ReadLoggedSelf);
    }
}
