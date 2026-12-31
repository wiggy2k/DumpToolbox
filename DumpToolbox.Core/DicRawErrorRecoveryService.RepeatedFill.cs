namespace DumpToolbox.Core;

public sealed partial class DicRawErrorRecoveryService
{
    internal static IReadOnlyList<ImageBytePatch> PreviewFilledGapBeforeErrors(
        SkeletonInspectionResult inspection, string imagePath,
        IReadOnlyDictionary<string, SkeletonSourceMatch>? matches, CancellationToken token)
    {
        var result = new List<ImageBytePatch>(); var errors = inspection.DicUnresolvedEccEdcMismatchLbas;
        if (matches is null || errors is null || errors.Count is < 2 or > 4096 || inspection.SectorSize != 2352) return result;
        var allFiles=inspection.Entries.Where(e=>!e.IsSpecial&&e.DataLength>0).ToArray();
        var ordinary = allFiles.Where(e => e.Extents is not { Count: > 1 }).ToArray();
        bool Allocated(long lba)=>allFiles.Any(e=>e.Extents is { Count: > 0 }
            ? e.Extents.Any(x=>lba>=x.ExtentLba&&lba<x.ExtentLba+(x.DataLength+2047)/2048)
            : lba>=e.ExtentLba&&lba<e.ExtentLba+(e.DataLength+2047)/2048);
        var known = DicLogImportService.ReadFillEvidence(inspection, token);
        var primary = DicLogImportService.ReadPrimaryFilesystemProtection(inspection, token);
        using var input = File.OpenRead(imagePath);
        byte[]? Read(long lba)
        {
            long offset=(lba-inspection.BaseLba)*2352;
            if(offset<0||offset+2352>input.Length)return null;
            token.ThrowIfCancellationRequested();var frame=new byte[2352];input.Position=offset;input.ReadExactly(frame);return frame[15]==1?frame:null;
        }
        foreach(long start in errors.Where(lba=>!errors.Contains(lba-1)).Order())
        {
            long end=start;while(errors.Contains(end+1))end++;
            if(end-start+1 is < 2 or > 64)continue;
            var owners=matches.Values.Where(m=>!m.IsXa&&m.SourceImageLba is null&&m.SourceImageExtents is not {Count:>0}&&m.GeneratedPayload is null&&
                !m.Entry.IsSpecial&&m.Entry.Extents is not { Count: > 1 }&&m.Entry.ExtentLba==start&&
                m.Entry.DataLength>=(end-start+2)*2048&&File.Exists(m.SourcePath)).ToArray();
            if(owners.Length!=1)continue;
            var owner=owners[0];
            long priorEnd=ordinary.Where(e=>e.ExtentLba<start).Select(e=>e.ExtentLba+(e.DataLength+2047)/2048)
                .Where(lba=>lba<=start).DefaultIfEmpty(start).Max();
            long gap=start-priorEnd;if(gap is < 1 or > 16)continue;
            byte? fill=null;
            using(var source=File.OpenRead(owner.SourcePath))
            {
                if(source.Length!=owner.Entry.DataLength)continue;
                var bytes=new byte[2048];
                for(long lba=end+1;lba<=end+32&&(lba-start+1)*2048<=source.Length;lba++)
                {
                    source.Position=(lba-start)*2048;source.ReadExactly(bytes);
                    if(bytes[0]!=0&&bytes.AsSpan().IndexOfAnyExcept(bytes[0])<0){fill=bytes[0];break;}
                }
            }
            if(fill is null)continue;
            var group=new List<ImageBytePatch>();bool valid=true;
            for(long lba=priorEnd;lba<start;lba++)
            {
                if(primary.Contains(lba)||Allocated(lba)||
                    inspection.DicExactRawSectorOverrides?.ContainsKey(lba)==true||inspection.DicExactMainInfoLbas?.Contains(lba)==true||
                    inspection.DicExactZeroSectorLbas?.Contains(lba)==true||inspection.DicFill55ExceptHeaderLbas?.Contains(lba)==true)
                {valid=false;break;}
                var before=Read(lba);
                if(before is null||before.AsSpan(16,2048).IndexOfAnyExcept((byte)0)>=0||
                    known.TryGetValue(lba,out var evidence)&&Enumerable.Range(0,2048).Any(p=>evidence.Known[p]&&evidence.Data[p]!=fill))
                {valid=false;break;}
                var after=(byte[])before.Clone();var payload=Enumerable.Repeat(fill.Value,2048).ToArray();
                SkeletonResurrectionService.ReplacePayloadPreservingFraming(after,payload);
                SkeletonResurrectionService.ApplyMode1ReservedBytes(after,before.AsSpan(2068,8));
                group.Add(new((lba-inspection.BaseLba)*2352,before,after));
            }
            if(valid)result.AddRange(group);
        }
        return result;
    }

    // EccEdc labels may repeat when damaged frames retain a frozen MSF. The
    // importer already maps them by physical ordinal; preserve those headers.
    internal static IReadOnlyList<ImageBytePatch> PreviewLoggedFilledBodies(
        SkeletonInspectionResult inspection, string imagePath, CancellationToken token)
    {
        var patches = new List<ImageBytePatch>();
        var errors = inspection.DicUnresolvedEccEdcMismatchLbas;
        if (errors is null || errors.Count is < 2 or > 4096) return patches;
        var mask = new byte[2352]; CdPregapScrambleService.ScrambleSectorInPlace(mask);
        using var input = File.OpenRead(imagePath);
        var groups = new List<List<long>>();
        foreach (long lba in errors.Order())
        {
            if (groups.Count == 0 || groups[^1][^1] + 1 != lba) groups.Add(new());
            groups[^1].Add(lba);
        }
        foreach (var group in groups.Where(g => g.Count is >= 2 and <= 64))
        {
            var current = new List<ImageBytePatch>(); int? pattern = null; bool valid = true;
            foreach (long lba in group)
            {
                token.ThrowIfCancellationRequested();
                if (inspection.DicExactRawSectorOverrides?.ContainsKey(lba) == true ||
                    inspection.DicExactZeroSectorLbas?.Contains(lba) == true ||
                    inspection.DicFill55ExceptHeaderLbas?.Contains(lba) == true) { valid = false; break; }
                long offset = (lba - inspection.BaseLba) * 2352;
                if (offset < 0 || offset + 2352 > input.Length) { valid = false; break; }
                var before = new byte[2352]; input.Position = offset; input.ReadExactly(before);
                if (before[15] != 1) { valid = false; break; }
                int kind = before.AsSpan(16, 2048).IndexOfAnyExcept((byte)0) < 0 ? 0 :
                    before.AsSpan(16, 2048).IndexOfAnyExcept((byte)0x55) < 0 ? 1 : 2;
                if (kind == 2 && Enumerable.Range(16, 2048).Any(p => before[p] != (byte)(mask[p] ^ 0x55)) ||
                    pattern is not null && kind != pattern) { valid = false; break; }
                pattern = kind;
                var after = (byte[])before.Clone();
                for (int p = 16; p < 2352; p++) after[p] = kind switch { 0 => 0, 1 => 0x55, _ => (byte)(mask[p] ^ 0x55) };
                current.Add(new(offset, before, after));
            }
            if (valid) patches.AddRange(current);
        }
        return patches;
    }
}
