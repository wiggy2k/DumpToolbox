namespace DumpToolbox.Core;

internal static class DicSourceFileRecoveryService
{
    // Share the DIC application's evidence contracts and bounded recovery stages.
    // Source records can identify payloads and their visible names, never target sectors.
    internal static async Task<HashCalculationResult?> TryRecoverAsync(
        SkeletonInspectionResult inspection,string fileSource,string baseline,string scratch,IProgress<string>? progress,CancellationToken token)
    {
        if (inspection.SourceKind != SkeletonSourceKind.DiscImageCreator || inspection.DicSectorOnlyImport || inspection.SectorSize != 2352 || inspection.BaseLba != 0 ||
            !uint.TryParse(inspection.ExpectedImageCrc32, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5) && string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)) return null;
        bool Match(HashCalculationResult h)=>h.FileLength==inspection.SectorCount*2352&&
            (string.IsNullOrWhiteSpace(inspection.ExpectedImageCrc32)||h.Hashes["CRC32"].Equals(inspection.ExpectedImageCrc32,StringComparison.OrdinalIgnoreCase))&&
            (string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5)||h.Hashes["MD5"].Equals(inspection.ExpectedImageMd5,StringComparison.OrdinalIgnoreCase))&&
            (string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)||h.Hashes["SHA-1"].Equals(inspection.ExpectedImageSha1,StringComparison.OrdinalIgnoreCase));
        string files=Path.Combine(scratch,"ordinary-files"),output=Path.Combine(scratch,"file-rebuilt.bin");
        try{
            progress?.Report("DIC LOGS: Testing shared DIC rebuilding rules using native logs and ordinary source files; source metadata is not copied into the target.");
            // Cumulative GUI rebuilding can use its output as the working
            // skeleton. Speculative name/layout changes must use a separate copy.
            string skeleton=Path.Combine(scratch,"file-rebuild-skeleton.bin");
            File.Copy(inspection.EffectiveSkeletonPath,skeleton);
            inspection=inspection with{SkeletonPath=skeleton,MaterializedSkeletonPath=null};
            // Target-length conversion may trim sectors containing source files.
            // File evidence must come from the complete original image instead.
            await new DicDonorImageService().ExtractAllAsync(fileSource,files,cancellationToken:token);
            string manifest=Path.Combine(files,IsoExtractionManifestService.ManifestFileName);
            if(File.Exists(manifest))File.Move(manifest,Path.Combine(scratch,"excluded-source-manifest.json"));
            string privateRecords=Path.GetFullPath(Path.Combine(files,IsoExtractionManifestService.PrivateDirectoryName));
            if(Directory.Exists(privateRecords))
            {
                string excluded=Path.GetFullPath(Path.Combine(scratch,"excluded-source-private-records"));
                string root=Path.GetFullPath(scratch).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
                if(!privateRecords.StartsWith(root,StringComparison.OrdinalIgnoreCase)||!excluded.StartsWith(root,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Private source records escaped recovery scratch");
                Directory.Move(privateRecords,excluded);
            }
            var service=new SkeletonResurrectionService();
            var matches=await service.MatchSourcesAsync(inspection,files,true,true,false,cancellationToken:token);
            if(inspection.Entries.Any(e=>e.RequiresSource&&!e.IsEmpty&&!matches.ContainsKey(e.Path)))
            {
                // Extracted names alone can leave numbered aliases ambiguous.
                // Reuse the DIC donor's stronger file correspondence, while
                // disabling every source-metadata/raw-region copy operation.
                var scan=await new DicDonorImageService().MatchFileSourcesAsync(inspection,fileSource,
                    Path.Combine(scratch,"source-file-identities"),token);
                var combined=new Dictionary<string,SkeletonSourceMatch>(matches,StringComparer.OrdinalIgnoreCase);
                int added=0;
                foreach(var pair in scan.Matches)
                    if(combined.TryAdd(pair.Key,pair.Value))added++;
                matches=combined;
                progress?.Report($"DIC LOGS: Source ISO9660/Joliet correspondence resolved {added:N0} additional file assignment(s); source metadata and raw/exactness bytes were not copied.");
            }
            var ambiguous=await new DicAmbiguousSourceRecoveryService().TryRecoverAsync(inspection,matches,files,false,progress,cancellationToken:token);
            if(ambiguous is not null)matches=ambiguous.Matches;
            if(inspection.Entries.Any(e=>e.RequiresSource&&!e.IsEmpty&&!matches.ContainsKey(e.Path))||
                inspection.DonorRequirements?.Any(r=>r.BlocksResurrection)==true){
                progress?.Report("DIC LOGS: Shared rebuilding declined: required source payload evidence is missing.");return null;
            }
            var importer=new DicLogImportService();
            var names=ambiguous?.JolietUpdate??await importer.ApplyMatchedJolietNamesAsync(inspection,matches,files,false,cancellationToken:token);
            SkeletonResurrectionResult result;
            if(ambiguous is not null){File.Move(ambiguous.VerifiedImagePath,output);result=new(output,matches.Count,0,new FileInfo(output).Length);}
            else result=await service.ResurrectAsync(inspection,matches,output,false,activity:progress,cancellationToken:token,
                eofSlackAmbiguityResolver:(request,ct)=>Task.FromResult(new EofSlackAmbiguityDecision(TryAllAndVerify:request.CanTryAllAndVerify)));
            if(result.MissingEntries!=0)return null;
            var hashes=await new HashCalculationService().CalculateAsync(output,new(),cancellationToken:token);
            if(!Match(hashes)){
                await new DicRebuildRecoveryService().TryRecoverAsync(inspection,result,matches,files,names,false,hashes,progress,cancellationToken:token);
                hashes=await new HashCalculationService().CalculateAsync(output,new(),cancellationToken:token);
            }
            if(!Match(hashes)){progress?.Report("DIC LOGS: Shared DIC rebuilding rules did not match every supplied target hash.");return null;}
            token.ThrowIfCancellationRequested();File.Move(output,baseline,true);
            progress?.Report("DIC LOGS: Shared DIC rebuilding matched every supplied target hash; accepted the verified file-based reconstruction.");
            return hashes with{FilePath=baseline};
        }
        catch(Exception ex)when(ex is IOException or InvalidDataException or InvalidOperationException or NotSupportedException){
            progress?.Report("DIC LOGS: Shared source-file rebuilding declined: "+ex.Message);return null;
        }
    }
}
