using System.Buffers.Binary;
using System.Globalization;
using DumpToolbox.Core.Mastering;

namespace DumpToolbox.Core;

/// <summary>One punctuation-evidenced lowercase sort and native-directory placement candidate.</summary>
public sealed class DicJolietLowercaseNativeLayoutRecoveryService
{
    public Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,string imagePath,
        IReadOnlyDictionary<string,SkeletonSourceMatch> matches,string sourceDirectory,
        DicJolietNameUpdateResult current,HashCalculationResult baseline,IProgress<string>? progress=null,
        CancellationToken cancellationToken=default)
        => TryRecoverLayoutAsync(inspection,imagePath,matches,sourceDirectory,current,baseline,true,progress,cancellationToken);

    internal async Task<HashCalculationResult?> TryRecoverLayoutAsync(SkeletonInspectionResult inspection,string imagePath,
        IReadOnlyDictionary<string,SkeletonSourceMatch> matches,string sourceDirectory,
        DicJolietNameUpdateResult current,HashCalculationResult baseline,bool lowercase,IProgress<string>? progress=null,
        CancellationToken cancellationToken=default,bool recordNowCompound=false,bool aplixInitializer=false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if(!current.Updated||current.RecordOrdering is null||current.PathTableOrdering is null||
            inspection.SourceKind!=SkeletonSourceKind.DiscImageCreator||inspection.ImageKind!=SkeletonImageKind.Raw2352||
            inspection.BaseLba!=0||inspection.SectorSize!=2352||inspection.DicHfsPartitions is {Count:>0}||
            !File.Exists(imagePath)||new FileInfo(imagePath).Length!=baseline.FileLength||baseline.FileLength!=inspection.SectorCount*2352||
            !Directory.Exists(sourceDirectory)||inspection.DonorRequirements?.Any(d=>d.BlocksResurrection)==true||
            !uint.TryParse(inspection.ExpectedImageCrc32,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out uint wanted)||
            !baseline.Hashes.TryGetValue("CRC32",out var crc)||!uint.TryParse(crc,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out uint initial)||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5)&&string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)||
            inspection.Entries.Any(e=>e.RequiresSource&&!e.IsSpecial&&!e.IsEmpty&&!matches.ContainsKey(e.Path)))return null;
        try
        {
            if(recordNowCompound)
            {
                var profile=JolietNamingRuleService.ResolveForInspection(inspection,out var identity,out _);
                if(profile?.FileVersioning!=JolietFileVersioning.Version1||
                    !SkeletonResurrectionService.RecordNowBuildMatches(identity,"4.60.000"))return null;
            }
            string root=Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
            var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
            var stamps=new List<(string Path,long Length,DateTime Time)>();var paths=new List<string>();
            foreach(var match in matches.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();if(match.Entry.IsSpecial||match.Entry.IsEmpty)continue;
                if(match.IsXa||match.SourceImageLba is not null||match.SourceImageExtents is {Count:>0}||match.GeneratedPayload is not null||
                    match.CatalogueSource is not null||match.SourceZeroPaddingBytes!=0||string.IsNullOrWhiteSpace(match.SourceRelativePath)||
                    !File.Exists(match.SourcePath)||!Path.GetFullPath(match.SourcePath).StartsWith(root,comparison))return null;
                var file=new FileInfo(match.SourcePath);if(file.Length!=match.Entry.DataLength)return null;
                for(FileSystemInfo? node=file;node is not null;node=node is FileInfo f?f.Directory:((DirectoryInfo)node).Parent)
                    if((node.Attributes&FileAttributes.ReparsePoint)!=0)return null;
                stamps.Add((file.FullName,file.Length,file.LastWriteTimeUtc));paths.Add(match.SourceRelativePath!);
            }
            if(stamps.Count==0||lowercase&&!HasLowercaseOrderingInversion(paths))return null;
            var active=inspection with{SkeletonPath=imagePath,MaterializedSkeletonPath=null};
            var known=DicLogImportService.ReadFillEvidence(active,cancellationToken);
            if(!HasCapturedRoots(active,known,cancellationToken))return null;
            var primary=DicLogImportService.ReadPrimaryFilesystemProtection(active,cancellationToken);
            var importer=new DicLogImportService();
            var screen=new ImageCrc32Patches(baseline.FileLength,initial);
            bool SourceChanged()=>stamps.Any(s=>!File.Exists(s.Path)||new FileInfo(s.Path) is var f&&(f.Length!=s.Length||f.LastWriteTimeUtc!=s.Time));
            IReadOnlyList<ImageBytePatch>? initializer=null;
            if(aplixInitializer)
            {
                initializer=DicAplixEmptyInitializerRecoveryService.BuildPatches(active,known,cancellationToken);
                if(initializer is null)return null;
                var initializerCells=initializer.Select(p=>p.Offset/2352).ToHashSet();
                if(initializer.Any(p=>!DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active,p,initializerCells,primary,known))||SourceChanged())return null;
                if(screen.Calculate(initializer)==wanted)
                {
                    var direct=await DicPowerIsoRecoveryService.VerifyCandidateAsync(active,imagePath,baseline,
                        new(true,0,0,0,"APLIX logged empty initializer",[]),initializer,cancellationToken);
                    if(direct is not null){progress?.Report("APLIX INITIALIZER: Standard empty path tables/root use the captured PVD root timestamp; size and every supplied target hash match.");return direct;}
                }
            }
            foreach(bool versions in new[]{false,true})
            {
                // Establish the baseline policy without changing it. Only the
                // exact APLIX initializer candidate may then try the other
                // supported suffix policy as one bounded joint fallback.
                var control=await importer.PreviewMatchedJolietVariationAsync(active,matches,sourceDirectory,false,
                    new(current.RecordOrdering.Value,current.PathTableOrdering.Value,versions,JolietNameShortening.Preserve,false),cancellationToken);
                if(!control.Update.Updated||control.Patches.Count!=0)continue;
                foreach(bool candidateVersions in aplixInitializer?new[]{versions,!versions}:new[]{recordNowCompound||versions})
                {
                var variation=new JolietNamingVariation(lowercase?JolietRecordOrdering.LowercaseFoldedUcs2Identifier:current.RecordOrdering.Value,
                    lowercase?JolietPathTableOrdering.LowercaseFoldedUcs2Identifier:current.PathTableOrdering.Value,candidateVersions,JolietNameShortening.Preserve,false,
                    DirectoryAllocation:JolietDirectoryAllocation.ContiguousPrimaryExtentOrder);
                var preview=await importer.PreviewMatchedJolietVariationAsync(active,matches,sourceDirectory,false,variation,cancellationToken);
                if(!preview.Update.Updated||preview.Patches.Count>4096)return null;
                // Initializer-only was already checked above. A no-op physical
                // preview must not suppress the remaining suffix alternative.
                if(preview.Patches.Count==0){if(aplixInitializer)continue;return null;}
                IReadOnlyList<ImageBytePatch> patches=preview.Patches;
                if(initializer is not null)
                {
                    if(initializer.Any(p=>patches.Any(other=>other.Offset==p.Offset)))return null;
                    patches=initializer.Concat(patches).ToArray();if(patches.Count>4096)return null;
                }
                var cells=patches.Select(p=>p.Offset/2352).ToHashSet();
                if(patches.Any(p=>!DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(active,p,cells,primary,known))||SourceChanged())return null;
                HashCalculationResult? verified=null;
                if(screen.Calculate(patches)==wanted)
                    verified=await DicPowerIsoRecoveryService.VerifyCandidateAsync(active,imagePath,baseline,preview.Update,patches,cancellationToken);
                if(verified is null&&recordNowCompound)
                    verified=await new DicJolietParentTimeRecoveryService().TryRecoverAsync(active,imagePath,baseline,progress,
                        cancellationToken,preview.Patches,screen);
                if(verified is not null)progress?.Report(aplixInitializer
                    ? candidateVersions==versions
                    ? "APLIX INITIALIZER: Logged empty initializer and native physical directory placement jointly match size and every supplied target hash; existing names and version policy are retained."
                    : "APLIX INITIALIZER: Logged empty initializer and native physical directory placement with the alternate Joliet file-version policy jointly match size and every supplied target hash; source names and current sorting are retained."
                    : recordNowCompound
                    ? "JOLIET RECORDNOW COMPOUND: Logged build and profile select versioned names with native primary placement; existing parent-time recovery is combined when needed. Size and every supplied target hash match."
                    : lowercase
                    ? "JOLIET LOWERCASE NATIVE LAYOUT: Ordinary-name punctuation supports lowercase ordinal sorting; logged primary directory extents select physical order. Names and file versions are retained, and size plus every supplied target hash match."
                    : "JOLIET NATIVE PLACEMENT: Logged primary directory extents select physical order. Names, record sorting, path-table numbering and file versions are retained, and size plus every supplied target hash match.");
                if(verified is not null||!aplixInitializer)return verified;
                }
                return null;
            }
            return null;
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or OverflowException)
        {progress?.Report((aplixInitializer?"APLIX INITIALIZER: ":recordNowCompound?"JOLIET RECORDNOW COMPOUND: ":lowercase?"JOLIET LOWERCASE NATIVE LAYOUT: ":"JOLIET NATIVE PLACEMENT: ")+"Candidate declined: "+error.Message);return null;}
    }

    internal static bool HasLowercaseOrderingInversion(IEnumerable<string> paths)
    {
        var groups=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
        foreach(string path in paths)
        {
            var parts=path.Replace('\\','/').Trim('/').Split('/');string parent="";
            if(parts.Any(p=>p.Length==0||p is "." or ".."))return false;
            foreach(string part in parts)
            {
                if(!groups.TryGetValue(parent,out var names))groups[parent]=names=new(StringComparer.Ordinal);
                names.Add(part);parent+="/"+part;
            }
        }
        foreach(var group in groups.Values)
        {
            var names=group.OrderBy(s=>s,StringComparer.OrdinalIgnoreCase).ThenBy(s=>s,StringComparer.Ordinal).ToArray();
            for(int n=1;n<names.Length;n++)
                if(StringComparer.OrdinalIgnoreCase.Compare(names[n-1],names[n])<0&&
                    StringComparer.Ordinal.Compare(names[n-1].ToLowerInvariant(),names[n].ToLowerInvariant())>0)return true;
        }
        return false;
    }

    private static bool HasCapturedRoots(SkeletonInspectionResult inspection,IReadOnlyDictionary<long,(byte[] Data,bool[] Known)> known,CancellationToken token)
    {
        using var input=File.OpenRead(inspection.EffectiveSkeletonPath);int roots=0;
        bool primaryTable=DicLogImportService.ReadLoggedPrimaryPathTable(inspection,token).Length>10;
        for(int lba=16;lba<Math.Min(64,inspection.SectorCount);lba++)
        {
            token.ThrowIfCancellationRequested();var frame=new byte[2352];input.Position=lba*2352L;input.ReadExactly(frame);
            int user=DicJolietPathTableOrderingRecoveryService.PayloadOffset(frame);
            if(user<0||!frame.AsSpan(user+1,5).SequenceEqual("CD001"u8))return false;
            if(frame[user]==255)break;
            if(frame[user]!=1&&!(frame[user]==2&&frame.AsSpan(user+88,2).SequenceEqual("%/"u8)))continue;
            if(!known.TryGetValue(lba,out var capture)||Enumerable.Range(156,34).Any(n=>!capture.Known[n]||capture.Data[n]!=frame[user+n]))return false;
            uint extent=BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user+158)),length=BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user+166));
            if(extent<16||length==0||extent+(length+2047L)/2048>inspection.SectorCount)return false;
            if(frame[user]==1&&!primaryTable)
            {
                uint bytes=BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user+132)),table=BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(user+140));
                if(bytes is <=10 or >1048576||table<16||table+(bytes+2047L)/2048>inspection.SectorCount)return false;
                for(long page=0;page<(bytes+2047L)/2048;page++)
                {
                    if(!known.TryGetValue(table+page,out var evidence))return false;
                    var native=new byte[2352];input.Position=(table+page)*2352;input.ReadExactly(native);
                    int offset=DicJolietPathTableOrderingRecoveryService.PayloadOffset(native);if(offset<0)return false;
                    int count=(int)Math.Min(2048,bytes-page*2048);
                    if(Enumerable.Range(0,count).Any(n=>!evidence.Known[n]||evidence.Data[n]!=native[offset+n]))return false;
                }
                primaryTable=true;
            }
            roots++;
        }
        return roots==2&&primaryTable;
    }
}
