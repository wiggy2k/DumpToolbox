using System.Globalization;

namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    /// <summary>Test native logged sector repairs, then shared DIC source-file rebuilding, accepting only complete hash matches.</summary>
    public async Task<Iso2BinResult> ConvertWithDicLogsAsync(string inputPath, string outputPath,
        string logPath, Iso2BinModeSelection modeSelection = Iso2BinModeSelection.Auto,
        HashTarget? target = null, string? xaMetadataPath = null, bool ignoreAudio = false,
        IProgress<Iso2BinProgress>? progress = null, IProgress<string>? activity = null,
        CancellationToken cancellationToken = default)
    {
        string source=Path.GetFullPath(inputPath), destination=Path.GetFullPath(outputPath);
        ValidateDifferentPaths(source,destination);
        string logs=Directory.Exists(logPath)?Path.GetFullPath(logPath):Path.GetDirectoryName(Path.GetFullPath(logPath))!;
        if(!Directory.Exists(logs)) throw new DirectoryNotFoundException(logs);
        bool cue=Path.GetExtension(source).Equals(".cue",StringComparison.OrdinalIgnoreCase);
        if(cue){var layout=await InspectCueAsync(source,cancellationToken,ignoreAudio);
            if(layout.Tracks.Count!=1) throw new InvalidOperationException("DIC logs require one data track. Select Ignore audio tracks for a mixed-mode CUE.");
            foreach(var file in layout.SourceFiles) ValidateDifferentPaths(file,destination);
            ValidateDifferentPaths(source,Path.ChangeExtension(destination,".cue"));}
        EnsureDestinationDirectory(destination);
        string scratch=destination+".dic-"+Guid.NewGuid().ToString("N");Directory.CreateDirectory(scratch);
        try{
            string copy=Path.Combine(scratch,"logs");Directory.CreateDirectory(copy);
            foreach(string file in Directory.EnumerateFiles(logs))
                if(new[]{".txt",".dat",".c2",".ccd",".cue"}.Contains(Path.GetExtension(file).ToLowerInvariant()))
                    File.Copy(file,Path.Combine(copy,Path.GetFileName(file)));
            activity?.Report("DIC LOGS: Reading native captures and target hashes; testing source-sector repairs before shared file-based rebuilding.");
            var imported=await new DicLogImportService().ImportAsync(copy,cancellationToken:cancellationToken,allowSectorOnly:true);
            var i=imported.Inspection;
            if(i.SectorSize!=2352) throw new InvalidOperationException("ISO2BIN requires raw CD DIC logs.");
            static string? Merge(string? supplied,string? logged,string name){
                if(!string.IsNullOrWhiteSpace(supplied)&&!string.IsNullOrWhiteSpace(logged)&&!supplied.Equals(logged,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"DIC logs and supplied target disagree on {name}.");
                return string.IsNullOrWhiteSpace(supplied)?logged:supplied;}
            long size=checked(i.SectorCount*2352);
            bool geometryMismatch=target is not null&&target.Size!=size;
            if(geometryMismatch)size=target!.Size;
            string? crc=Merge(target?.Crc32Hex,i.ExpectedImageCrc32,"CRC32");
            string? md5=Merge(target?.NormalizedMd5,i.ExpectedImageMd5,"MD5"),sha=Merge(target?.NormalizedSha1,i.ExpectedImageSha1,"SHA-1");
            if(geometryMismatch)
                foreach(string dat in Directory.EnumerateFiles(copy,"*.dat"))
                    if(DicLogImportService.ReadRawDatHashesForLength(dat,size,cancellationToken) is { } logged){
                        crc=Merge(crc,logged.Crc32,"CRC32");md5=Merge(md5,logged.Md5,"MD5");sha=Merge(sha,logged.Sha1,"SHA-1");
                    }
            if(!uint.TryParse(crc,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out uint checksum)||string.IsNullOrWhiteSpace(md5)&&string.IsNullOrWhiteSpace(sha))
                throw new InvalidOperationException("DIC-assisted repair needs a target CRC32 and MD5 or SHA-1 from the logs or supplied target.");
            var pvdDates=target?.PvdDates??IsoPvdDateEvidence.FromCapturedDicPvd(i);
            target=new(size,checksum,md5,Sha1:sha){PvdDates=pvdDates};
            if(i.BaseLba!=0)
                return await ConvertWithNonzeroDicOriginAsync(source,destination,copy,scratch,i.BaseLba,
                    cue,modeSelection,target,xaMetadataPath,ignoreAudio,progress,activity,cancellationToken);
            if(geometryMismatch)
                activity?.Report("DIC LOGS: The inferred log length differs from the supplied target. Checking the ordinary source conversion and any complete native track address sequence against every target hash; filesystem rebuilding and other logged repairs are disabled for this candidate.");
            i=i with{ExpectedImageCrc32=target.Crc32Hex,ExpectedImageMd5=md5,ExpectedImageSha1=sha};
            string? eccLog=Directory.GetFiles(copy,"*EccEdc*.txt").FirstOrDefault();
            if(modeSelection==Iso2BinModeSelection.Auto){
                int mode=0;
                if(i.DicExactRawSectorOverrides?.TryGetValue(16,out var captured)==true&&captured.Length==2352)mode=captured[15];
                else if(eccLog is not null){var map=await LoadXaMetadataAsync(eccLog,cancellationToken);
                    if(map.TryGet(16,out var descriptor))mode=descriptor.Mode;}
                if(mode is 1 or 2){modeSelection=mode==1?Iso2BinModeSelection.Mode1:Iso2BinModeSelection.Mode2Form1;activity?.Report($"DIC LOGS: Native sector evidence selects Mode {mode}.");}
            }
            string baseline=Path.Combine(scratch,"source.bin");
            Iso2BinResult result;
            bool ordinaryProfilesAlreadyTried=false;
            if(cue)result=await ConvertCueAsync(source,baseline,xaMetadataPath,progress,activity,cancellationToken,ignoreAudio:ignoreAudio);
            else{
                var inspected=await InspectAsync(source,cancellationToken);
                string? metadata=xaMetadataPath;
                if(!inspected.IsRaw2352&&metadata is null&&!geometryMismatch)metadata=eccLog;
                bool tryForm2Profiles=false;
                if(!inspected.IsRaw2352&&metadata is not null){
                    var map=await LoadXaMetadataAsync(metadata,cancellationToken);
                    if(map.Inspection.Mode2Form2Entries>0){
                        activity?.Report("DIC LOGS: The map includes Form 2 sectors. Trying logged raw framing with hash-verified zero extension; missing Form 2 bytes are not assumed to be known.");
                        metadata=null;
                        // Native fields precede ordinary profile searches. Retain
                        // the existing explicit-sidecar profile path separately.
                        tryForm2Profiles=xaMetadataPath is not null;
                    }
                    else if(xaMetadataPath is null&&modeSelection==Iso2BinModeSelection.Mode2Form1&&map.HasNonMode2Sectors){
                        activity?.Report("DIC LOGS: The native map has mixed sector modes. Preserving cooked payloads first, then testing logged per-sector framing against every target hash.");
                        metadata=null;
                    }
                }
                result=await ConvertAsync(source,baseline,modeSelection,metadata,inspected.IsRaw2352?null:target,progress,activity,cancellationToken,tryTargetProfiles:tryForm2Profiles);
                ordinaryProfilesAlreadyTried=!inspected.IsRaw2352&&metadata is null&&tryForm2Profiles;
            }
            bool Match(HashCalculationResult h)=>h.FileLength==size&&h.Hashes["CRC32"].Equals(target.Crc32Hex,StringComparison.OrdinalIgnoreCase)&&
                (string.IsNullOrWhiteSpace(md5)||h.Hashes["MD5"].Equals(md5,StringComparison.OrdinalIgnoreCase))&&
                (string.IsNullOrWhiteSpace(sha)||h.Hashes["SHA-1"].Equals(sha,StringComparison.OrdinalIgnoreCase));
            var hashes=await new HashCalculationService().CalculateAsync(baseline,new(),cancellationToken:cancellationToken);
            bool ordinaryProfilesMatched=false;
            bool nativeOriginMatched=false;
            if(!geometryMismatch&&!Match(hashes))
                hashes=await new DicRepeatedAddressTailRecoveryService().TryRecoverAsync(i,baseline,hashes,activity,cancellationToken)??hashes;
            if(geometryMismatch&&!Match(hashes)&&eccLog is not null){
                var origin=await new DicNativeTrackOriginRecoveryService().TryRecoverAsync(baseline,eccLog,target,activity,cancellationToken);
                if(origin is not null&&Match(origin)){hashes=origin;nativeOriginMatched=true;}
            }
            if(!geometryMismatch&&!Match(hashes)&&hashes.FileLength>=size&&hashes.FileLength%2352==0){
                var candidate = await DicNativeSourceRepairService.TryRecoverAsync(i, baseline, scratch,
                    activity, cancellationToken, recreateC2: true);
                if (candidate is not null && Match(candidate))
                {
                    File.Move(candidate.FilePath, baseline, true);
                    hashes = candidate with { FilePath = baseline };
                }
            }
            // Keep proven logged XA/file rebuilding ahead of an exhaustive XA
            // profile search. Mode 1's bounded framing profiles remain earlier.
            bool fileRecoveryAttempted=false;
            if(!geometryMismatch&&!Match(hashes)&&!i.DicSectorOnlyImport&&modeSelection!=Iso2BinModeSelection.Mode1){
                fileRecoveryAttempted=true;
                var rebuilt=await TryDicSourceFileRecoveryAsync(i,cue?baseline:source,baseline,scratch,activity,cancellationToken);
                if(rebuilt is not null&&Match(rebuilt))hashes=rebuilt;
            }
            if(!Match(hashes)&&xaMetadataPath is null&&!ordinaryProfilesAlreadyTried){
                // An implicit log map constrains framing and suppresses ordinary
                // target profiles. Preserve that logged candidate, but give the
                // source the same complete profile path as plain ISO2BIN before
                // attempting a more expensive filesystem reconstruction.
                string ordinaryDirectory=Path.Combine(scratch,"ordinary-profiles");Directory.CreateDirectory(ordinaryDirectory);
                string ordinary=Path.Combine(ordinaryDirectory,"source.bin");
                activity?.Report("DIC LOGS: The mapped conversion did not match. Trying ordinary source profiles without the implicit EccEdc map; size and every supplied target hash must match.");
                Iso2BinResult ordinaryResult;
                if(cue)ordinaryResult=await ConvertCueAsync(source,ordinary,progress:progress,activity:activity,
                    cancellationToken:cancellationToken,target:target,ignoreAudio:ignoreAudio);
                else ordinaryResult=await ConvertAsync(source,ordinary,modeSelection,target:target,
                    progress:progress,activity:activity,cancellationToken:cancellationToken);
                var ordinaryHashes=await new HashCalculationService().CalculateAsync(ordinary,new(),cancellationToken:cancellationToken);
                if(Match(ordinaryHashes)){
                    cancellationToken.ThrowIfCancellationRequested();File.Move(ordinary,baseline,true);
                    result=ordinaryResult;hashes=ordinaryHashes with{FilePath=baseline};ordinaryProfilesMatched=true;
                }
            }
            if(!geometryMismatch&&!Match(hashes)&&!i.DicSectorOnlyImport&&!fileRecoveryAttempted){
                var rebuilt=await TryDicSourceFileRecoveryAsync(i,cue?baseline:source,baseline,scratch,activity,cancellationToken);
                if(rebuilt is not null&&Match(rebuilt))hashes=rebuilt;
            }
            bool matched=Match(hashes);
            if(geometryMismatch&&!matched)
                throw new InvalidOperationException("DIC logs and supplied target sizes differ, and the ordinary source conversion or supported native address candidate did not match every supplied target hash. No filesystem reconstruction was attempted.");
            activity?.Report(ordinaryProfilesMatched?"DIC LOGS: Ordinary source profiles match size and every supplied target hash; no logged reconstruction was needed.":nativeOriginMatched?"DIC LOGS: The native track address sequence matches size and every supplied target hash; filesystem reconstruction was unnecessary.":geometryMismatch?"DIC LOGS: The ordinary source conversion matches size and every supplied target hash; no logged reconstruction was needed.":matched?"DIC LOGS: Every supplied target hash matches; accepted logged reconstruction.":"DIC LOGS: No logged reconstruction matched every target hash; keeping the ordinary source conversion.");
            cancellationToken.ThrowIfCancellationRequested();File.Move(baseline,destination,true);
            string? outputCue=null;
            if(result.OutputCuePath is not null){outputCue=Path.ChangeExtension(destination,".cue");string text=await File.ReadAllTextAsync(result.OutputCuePath,cancellationToken);await File.WriteAllTextAsync(outputCue,text.Replace(Path.GetFileName(baseline),Path.GetFileName(destination)),cancellationToken);}
            return result with{OutputPath=destination,OutputCuePath=outputCue,SectorCount=hashes.FileLength/2352,OutputBytes=hashes.FileLength,TargetVerification=new(0,hashes.FileLength,hashes.Hashes["CRC32"],hashes.Hashes["MD5"],hashes.Hashes["SHA-1"],matched)};
        }
        finally{if(Directory.Exists(scratch))Directory.Delete(scratch,true);}
    }

    private async Task<Iso2BinResult> ConvertWithNonzeroDicOriginAsync(string source,string destination,
        string logs,string scratch,long logBase,bool cue,Iso2BinModeSelection mode,HashTarget target,
        string? xaMetadataPath,bool ignoreAudio,IProgress<Iso2BinProgress>? progress,IProgress<string>? activity,
        CancellationToken token)
    {
        activity?.Report($"DIC LOGS: The native log starts at LBA {logBase:N0}. Testing ordinary conversion against every target hash; filesystem reconstruction from these logs is disabled.");
        string candidate=Path.Combine(scratch,"ordinary-nonzero-origin.bin");
        Iso2BinResult converted=cue
            ?await ConvertCueAsync(source,candidate,xaMetadataPath,progress,activity,token,target:target,ignoreAudio:ignoreAudio)
            :await ConvertAsync(source,candidate,mode,xaMetadataPath,target,progress,activity,token);
        bool Match(HashCalculationResult hashes)=>hashes.FileLength==target.Size&&
            hashes.Hashes["CRC32"].Equals(target.Crc32Hex,StringComparison.OrdinalIgnoreCase)&&
            (string.IsNullOrWhiteSpace(target.NormalizedMd5)||hashes.Hashes["MD5"].Equals(target.NormalizedMd5,StringComparison.OrdinalIgnoreCase))&&
            (string.IsNullOrWhiteSpace(target.NormalizedSha1)||hashes.Hashes["SHA-1"].Equals(target.NormalizedSha1,StringComparison.OrdinalIgnoreCase));
        var hasher=new HashCalculationService();var actual=await hasher.CalculateAsync(candidate,new(),cancellationToken:token);
        bool nativeOriginMatched=false;
        if(!Match(actual))
        {
            string? ecc=Directory.GetFiles(logs,"*EccEdc*.txt").FirstOrDefault();
            if(ecc is not null)
            {
                var origin=await new DicNativeTrackOriginRecoveryService().TryRecoverAsync(candidate,ecc,target,activity,token);
                if(origin is not null&&Match(origin)){actual=origin;nativeOriginMatched=true;}
            }
        }
        if(!Match(actual))
            throw new InvalidOperationException($"DIC logs start at nonzero LBA {logBase:N0}, and the ordinary conversion or supported complete native address sequence did not match every supplied target hash. No logged filesystem reconstruction was attempted.");
        string? outputCue=null;
        if(converted.OutputCuePath is not null)
        {
            outputCue=Path.ChangeExtension(destination,".cue");
            string text=await File.ReadAllTextAsync(converted.OutputCuePath,token);
            await File.WriteAllTextAsync(converted.OutputCuePath,text.Replace(Path.GetFileName(candidate),Path.GetFileName(destination)),token);
        }
        token.ThrowIfCancellationRequested();File.Move(candidate,destination,true);
        if(outputCue is not null)File.Move(converted.OutputCuePath!,outputCue,true);
        activity?.Report(nativeOriginMatched
            ?"DIC LOGS: The complete native address sequence matches size and every supplied target hash; no filesystem reconstruction was used."
            :"DIC LOGS: Ordinary conversion matches size and every supplied target hash; the nonzero-origin logs were used only for target verification.");
        return converted with{OutputPath=destination,OutputCuePath=outputCue,SectorCount=actual.FileLength/2352,
            OutputBytes=actual.FileLength,TargetVerification=new(0,actual.FileLength,actual.Hashes["CRC32"],actual.Hashes["MD5"],actual.Hashes["SHA-1"],true)};
    }
}

