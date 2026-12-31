using System.Buffers.Binary;

namespace DumpToolbox.Core;

public sealed record RawCdValidation(long Sectors, long Mode1, long Mode2Form1, long Mode2Form2,
    long Unclassified, long BadSync, long BadAddress, long DuplicateXaMismatch, long BadEdc,
    long NoncanonicalEcc, long NonzeroMode1Reserved, long AddressBase)
{
    public string Summary => $"Raw 2352: {Sectors:N0} sectors; Mode 1 {Mode1:N0}, Mode 2 Form 1 {Mode2Form1:N0}, Form 2 {Mode2Form2:N0}, unclassified {Unclassified:N0}. " +
        $"Sync faults {BadSync:N0}; address faults {BadAddress:N0}; XA copy conflicts {DuplicateXaMismatch:N0}; EDC faults {BadEdc:N0}; noncanonical ECC {NoncanonicalEcc:N0}; nonzero Mode 1 reserved fields {NonzeroMode1Reserved:N0}. Observations may include intentional mastering/protection bytes.";
}
public sealed record Iso2BinTargetVerification(long OutputOffset, long Bytes, string Crc32, string Md5, string Sha1, bool Matched);

public sealed partial class Iso2BinService
{
    private static CueLayout SelectDataTracks(CueLayout layout)
    {
        var tracks=layout.Tracks.Where(t=>t.SourceType!="AUDIO").ToArray();
        if(tracks.Length==0)throw new InvalidOperationException("Ignoring audio leaves no data tracks to process.");
        return new(tracks,tracks.Sum(t=>t.SourceBytes),tracks.Sum(t=>t.SectorCount));
    }
    private static long CueDiscStart(CueSheet sheet,CueTrack model,CueTrackInspection track)
    {
        long gaps=0;foreach(var t in sheet.Tracks){if(t!=sheet.Tracks[0])gaps+=t.PregapFrames;if(t==model)break;gaps+=t.PostgapFrames;}
        return checked(track.StartFrame+gaps-sheet.Tracks[0].Indexes.Single(i=>i.Number==1).Frame);
    }
    private async Task<Iso2BinTargetVerification> RepairCueDataTargetAsync(string output,long offset,long sectors,HashTarget target,bool allowProfiles,IProgress<string>? activity,CancellationToken ct)
    {
        string range=output+".data-target-"+Guid.NewGuid().ToString("N");
        try
        {
            await using(var src=OpenRead(output,FileOptions.Asynchronous|FileOptions.SequentialScan,65536))
            await using(var dst=OpenNewOutput(range,65536))
            {src.Position=offset;long left=sectors*RawSectorSize;var b=new byte[RawSectorSize*BatchSectors];while(left>0){int n=(int)Math.Min(left,b.Length);await ReadExactlyAsync(src,b.AsMemory(0,n),ct);await dst.WriteAsync(b.AsMemory(0,n),ct);left-=n;}}
            bool isolated=offset==0&&sectors*RawSectorSize==new FileInfo(output).Length;
            var result=await RepairRawTrackAsync(range,target,activity,ct,allowProfiles,allowLengthChange:isolated);
            if(result.Matched){await using var src=OpenRead(range,FileOptions.Asynchronous|FileOptions.SequentialScan,65536);await using var dst=new FileStream(output,FileMode.Open,FileAccess.Write,FileShare.None,65536,true);dst.Position=offset;await src.CopyToAsync(dst,65536,ct);if(isolated)dst.SetLength(src.Length);}
            activity?.Report($"Data-track target verification: {(result.Matched?"MATCH":"MISMATCH")}; audio excluded from target hashes.");
            return result with{OutputOffset=offset};
        }
        finally{DeleteQuietly(range);}
    }
    private static long? DecodeRawAddress(byte[] b)
    {
        int Read(int p) => (b[p] >> 4) <= 9 && (b[p] & 15) <= 9 ? (b[p] >> 4) * 10 + (b[p] & 15) : -1;
        int m = Read(12), s = Read(13), f = Read(14);
        return m < 0 || s < 0 || s >= 60 || f < 0 || f >= 75 ? null : (m * 60L + s) * 75 + f - 150;
    }
    private static async Task<bool> LooksLikeRaw2352Async(string path, CancellationToken ct,long offset=0,long? sourceBytes=null)
    {
        long length = Math.Min(sourceBytes??long.MaxValue,new FileInfo(path).Length-offset);
        if (length < RawSectorSize) return false;
        await using var input = OpenRead(path, FileOptions.Asynchronous | FileOptions.SequentialScan, 65536);
        input.Position=offset;
        var b = new byte[RawSectorSize]; int plausible = 0;
        for (int i = 0; i < Math.Min(64, length / RawSectorSize); i++)
        {
            await ReadExactlyAsync(input, b, ct);
            if (b.AsSpan(0, 12).SequenceEqual(SyncPattern) && b[15] is 1 or 2 && DecodeRawAddress(b) is not null)
                if (++plausible >= 2 || length == RawSectorSize) return true;
        }
        return false;
    }
    private static async Task<IsoInspectionResult> InspectRaw2352Async(string path, CancellationToken ct)
    {
        long bytes = new FileInfo(path).Length;
        if(bytes%RawSectorSize!=0)throw new InvalidOperationException("Raw BIN size is not an exact multiple of 2352 bytes; the last sector is incomplete.");
        var validation = await ValidateRawRangeAsync(path, 0, bytes / RawSectorSize, ct);
        bool descriptor = false, xa = false;
        await using var input = OpenRead(path, FileOptions.Asynchronous | FileOptions.RandomAccess, 65536);
        var b = new byte[RawSectorSize];
        for (long l = 16; l < Math.Min(64, validation.Sectors); l++)
        {
            input.Position = l * RawSectorSize; await ReadExactlyAsync(input, b, ct);
            int u = b[15] == 1 ? 16 : b[15] == 2 ? 24 : -1;
            if (u < 0 || !b.AsSpan(u + 1, 5).SequenceEqual(Cd001)) continue;
            descriptor = true; xa |= b.AsSpan(u + 1024, 8).SequenceEqual(XaMarker);
        }
        // Actual raw mode bytes outrank XA markers in cooked filesystem descriptors.
        var mode = validation.Mode1 == validation.Sectors ? CdSectorMode.Mode1 : validation.Mode2Form1 + validation.Mode2Form2 > 0 ? CdSectorMode.Mode2Form1 : CdSectorMode.Mode1;
        return new(bytes, validation.Sectors, false, descriptor, xa, mode, validation.Summary)
        { InputSectorSize = RawSectorSize, RawValidation = validation };
    }
    private static async Task<RawCdValidation> ValidateRawRangeAsync(string path, long offset, long sectors, CancellationToken ct)
    {
        long m1=0,f1=0,f2=0,other=0,sync=0,dup=0,edc=0,ecc=0,reserved=0;
        var addresses = new Dictionary<long,long>();
        await using var input = OpenRead(path, FileOptions.Asynchronous | FileOptions.SequentialScan, RawSectorSize * BatchSectors);
        input.Position = offset; var batch = new byte[RawSectorSize * BatchSectors]; var b = new byte[RawSectorSize]; var expected = new byte[RawSectorSize];
        for (long done=0;done<sectors;)
        {
            int n=(int)Math.Min(BatchSectors,sectors-done); await ReadExactlyAsync(input,batch.AsMemory(0,n*RawSectorSize),ct);
            for(int i=0;i<n;i++)
            {
                batch.AsSpan(i*RawSectorSize,RawSectorSize).CopyTo(b);
                if(!b.AsSpan(0,12).SequenceEqual(SyncPattern))sync++;
                if(b[15] is not (1 or 2)){other++;continue;}
                if(DecodeRawAddress(b) is long address){long basis=address-(done+i);addresses[basis]=addresses.GetValueOrDefault(basis)+1;}
                bool form2=b[15]==2&&(b[18]&32)!=0;
                if(b[15]==1){m1++;if(b.AsSpan(2068,8).ContainsAnyExcept((byte)0))reserved++;}
                else {if(form2)f2++;else f1++;if(!b.AsSpan(16,4).SequenceEqual(b.AsSpan(20,4)))dup++;}
                int e=b[15]==1?2064:form2?2348:2072;
                uint calculated=b[15]==1?CdRawSectorCodec.ComputeEdc(b.AsSpan(0,2064)):CdRawSectorCodec.ComputeEdc(b.AsSpan(16,form2?2332:2056));
                // Zero Form 2 EDC is a supported layout, not automatically a fault.
                if(!(form2&&BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(e))==0)&&BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(e))!=calculated)edc++;
                if(!form2){b.AsSpan(0,RawSectorSize).CopyTo(expected);CdRawSectorCodec.GenerateEcc(expected,b[15]==2);if(!b.AsSpan(2076,276).SequenceEqual(expected.AsSpan(2076,276)))ecc++;}
            }
            done+=n;
        }
        var best=addresses.OrderByDescending(p=>p.Value).FirstOrDefault();
        return new(sectors,m1,f1,f2,other,sync,m1+f1+f2-best.Value,dup,edc,ecc,reserved,best.Key);
    }
    private static void RebuildRawProtection(byte[] b, bool zeroForm2Edc, bool zeroReserved)
    {
        if(b[15]==1){if(zeroReserved)b.AsSpan(2068,8).Clear();BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(2064),CdRawSectorCodec.ComputeEdc(b.AsSpan(0,2064)));CdRawSectorCodec.GenerateEcc(b,false);}
        else if(b[15]==2&&(b[18]&32)==0){BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(2072),CdRawSectorCodec.ComputeEdc(b.AsSpan(16,2056)));CdRawSectorCodec.GenerateEcc(b,true);}
        else if(b[15]==2)BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(2348),zeroForm2Edc?0:CdRawSectorCodec.ComputeEdc(b.AsSpan(16,2332)));
    }
    private static async Task<Iso2BinTargetVerification> VerifyRawTargetAsync(string path, long outputOffset, HashTarget target, CancellationToken ct)
    {
        var h=await ReadXaTargetHashesAsync(path,ct);
        return new(outputOffset,new FileInfo(path).Length,h.Crc.ToString("x8"),h.Md5,h.Sha1,new FileInfo(path).Length==target.Size&&MatchesXaTarget(h,target));
    }
    private async Task<Iso2BinResult> ConvertRaw2352Async(string sourcePath,string destinationPath,IsoInspectionResult inspection,
        string? metadata,HashTarget? target,IProgress<Iso2BinProgress>? progress,IProgress<string>? activity,CancellationToken ct)
    {
        if(!string.IsNullOrWhiteSpace(metadata))throw new InvalidOperationException("XA sidecars apply to cooked inputs. Raw BIN repair uses its existing payloads and XA fields plus the target hashes.");
        string source=Path.GetFullPath(sourcePath),destination=Path.GetFullPath(destinationPath);ValidateDifferentPaths(source,destination);EnsureDestinationDirectory(destination);
        string partial=destination+".partial";PreparePartial(source,partial);
        try
        {
            activity?.Report(inspection.DetectionMessage);
            await using(var input=OpenRead(source,FileOptions.Asynchronous|FileOptions.SequentialScan,RawSectorSize*BatchSectors))
            await using(var output=OpenNewOutput(partial,RawSectorSize*BatchSectors)){await input.CopyToAsync(output,RawSectorSize*BatchSectors,ct);}
            Iso2BinTargetVerification? verify=null;
            if(target is not null)verify=await RepairRawTrackAsync(partial,target,activity,ct,allowLengthChange:true);
            long bytes=new FileInfo(partial).Length;var mode=inspection.SuggestedMode;
            if(bytes!=inspection.InputBytes){var actual=await ValidateRawRangeAsync(partial,0,bytes/RawSectorSize,ct);mode=actual.Mode1==actual.Sectors?CdSectorMode.Mode1:actual.Mode2Form1+actual.Mode2Form2>0?CdSectorMode.Mode2Form1:mode;}
            ct.ThrowIfCancellationRequested();File.Move(partial,destination,true);
            progress?.Report(new(inspection.SectorCount,inspection.SectorCount,inspection.InputBytes,inspection.InputBytes));
            return new(destination,bytes/RawSectorSize,inspection.InputBytes,bytes,mode,false,inspection.DetectionMessage){TargetVerification=verify};
        }
        catch{DeleteQuietly(partial);throw;}
    }
    private async Task<Iso2BinTargetVerification> RepairRawTrackAsync(string baseline,HashTarget target,IProgress<string>? activity,CancellationToken ct,bool allowProfiles=true,bool allowLengthChange=false)
    {
        if(target.Size<=0||target.Size%RawSectorSize!=0)throw new InvalidOperationException("The target must describe whole 2352-byte sectors.");
        var verify=await VerifyRawTargetAsync(baseline,0,target,ct);
        if(verify.Matched){activity?.Report("Raw source matches every supplied target hash; copying unchanged.");return verify;}
        if(target.PvdDates is not null&&await TryRawPvdDatesAsync(baseline,target,allowProfiles,allowLengthChange,activity,ct) is { } dated)return dated;
        if(verify.Bytes!=target.Size){
            if(allowLengthChange&&await TryRawTargetLengthAsync(baseline,target,allowProfiles,activity,ct) is { } matched)return matched;
            activity?.Report("Raw target length differs; no permitted candidate matched every supplied hash. Original raw bytes retained.");return verify;
        }
        if(target.NormalizedMd5 is null&&target.NormalizedSha1 is null){activity?.Report("Raw repairs require at least one strong target hash; keeping the original bytes.");return verify;}
        long count=verify.Bytes/RawSectorSize;
        var v=await ValidateRawRangeAsync(baseline,0,count,ct);activity?.Report(v.Summary);
        if(allowProfiles&&v.Mode1>0&&await TryRawTerminalBlankMode1Async(baseline,target,verify,activity,ct) is { } terminal)return terminal;
        if(v.Unclassified>0){activity?.Report("Unclassified raw frames prevent repair of this data range. Supply a CUE to separate audio; original bytes retained.");return verify;}
        if (allowProfiles && v.Mode1 == count && v.BadEdc == 0 && v.NoncanonicalEcc == 0 &&
            await new Mode1PageCounterTailRecoveryService().TryRecoverAsync(baseline, target,
                Convert.ToUInt32(verify.Crc32, 16), activity, ct) is { } counters)
            return new(0, counters.FileLength, counters.Hashes["CRC32"], counters.Hashes["MD5"], counters.Hashes["SHA-1"], true);
        string candidate=baseline+".raw-repair-"+Guid.NewGuid().ToString("N"),cooked=candidate+".iso";
        try
        {
            if(allowProfiles&&v.Mode2Form1>0&&v.BadEdc==0&&v.NoncanonicalEcc==0&&v.DuplicateXaMismatch==0&&
                await TryRawUniformXaAsync(baseline,count,target,verify,activity,ct))return await VerifyRawTargetAsync(baseline,0,target,ct);
            foreach(bool address in v.BadAddress>0?new[]{false,true}:new[]{false})
            foreach(bool secondXa in v.DuplicateXaMismatch>0?new[]{false,true}:new[]{false})
            foreach(bool clearReserved in v.NonzeroMode1Reserved>0?new[]{false,true}:new[]{false})
            foreach(int edcPolicy in v.Mode2Form2>0?new[]{0,1,2,3}:new[]{0})
            {
                if(address&&(v.AddressBase< -150||v.AddressBase+count-1>MaxCdLba))continue;
                activity?.Report($"Raw framing trial: address {(address?"sequence":"preserved")}, XA copy {(secondXa?2:1)}, reserved {(clearReserved?"zero":"preserved")}, Form 2 EDC policy {edcPolicy} (preserve/computed/zero/complement).");
                await using(var input=OpenRead(baseline,FileOptions.Asynchronous|FileOptions.SequentialScan,65536))
                await using(var output=new FileStream(candidate,FileMode.Create,FileAccess.Write,FileShare.None,RawSectorSize*BatchSectors,true))
                {
                    var b=new byte[RawSectorSize];
                    for(long l=0;l<count;l++){await ReadExactlyAsync(input,b,ct);SyncPattern.CopyTo(b);if(address)CdRawSectorCodec.WriteSectorAddress(l+v.AddressBase,b);
                        if(b[15]==2){byte form=(byte)(b[18]&32);if(secondXa)b.AsSpan(20,4).CopyTo(b.AsSpan(16,4));b[18]=(byte)((b[18]&~32)|form);b.AsSpan(16,4).CopyTo(b.AsSpan(20,4));}
                        bool zero=b[15]==2&&BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(2348))==0;
                        RebuildRawProtection(b,edcPolicy switch{1=>false,2=>true,3=>!zero,_=>zero},clearReserved);await output.WriteAsync(b,ct);}
                }
                var hit=await VerifyRawTargetAsync(candidate,0,target,ct);if(hit.Matched){File.Move(candidate,baseline,true);activity?.Report("Raw framing repair matched every supplied target hash.");return hit;}
                if(allowProfiles&&v.Mode2Form1>0&&await TryRawUniformXaAsync(candidate,count,target,hit,activity,ct))
                {var matched=await VerifyRawTargetAsync(candidate,0,target,ct);File.Move(candidate,baseline,true);return matched;}
            }
            // Existing XA profiles can be reused only when projection loses no
            // nonzero Form 2 bytes and the original sector addressing starts at 0.
            bool uniform=v.Mode1==count||v.Mode2Form1+v.Mode2Form2==count;
            if(!allowProfiles||!uniform||v.AddressBase!=0)return verify;
            bool safe=true;
            await using(var input=OpenRead(baseline,FileOptions.Asynchronous|FileOptions.SequentialScan,65536))
            await using(var output=new FileStream(cooked,FileMode.Create,FileAccess.Write,FileShare.None,65536,true))
            {var b=new byte[RawSectorSize];for(long l=0;l<count;l++){await ReadExactlyAsync(input,b,ct);if(b[15]==2&&(b[18]&32)!=0&&b.AsSpan(24,2324).ContainsAnyExcept((byte)0)){safe=false;break;}await output.WriteAsync(b.AsMemory(b[15]==1?16:24,CookedSectorSize),ct);}}
            if(safe){activity?.Report("Trying existing target-verified profiles on a lossless cooked projection; raw source remains unchanged.");await ConvertAsync(cooked,candidate,v.Mode1==count?Iso2BinModeSelection.Mode1:Iso2BinModeSelection.Mode2Form1,target:target,activity:activity,cancellationToken:ct);var hit=await VerifyRawTargetAsync(candidate,0,target,ct);if(hit.Matched){File.Move(candidate,baseline,true);return hit;}}
            else activity?.Report("Nonblank Form 2 payload prevents cooked-profile projection; full 2324-byte payloads retained.");
            return verify;
        }
        finally{DeleteQuietly(candidate);DeleteQuietly(cooked);}
    }

    private static async Task<bool> TryRawUniformXaAsync(string baseline,long sectors,HashTarget target,Iso2BinTargetVerification hashes,IProgress<string>? activity,CancellationToken ct)
    {
        // EDC/ECC and CRC are linear: submode effects do not depend on the
        // payload, address, or existing file/channel/coding fields. Index seven
        // Form-1 submode bits once rather than rewriting 128 complete images.
        int[] bits=[0,1,2,3,4,6,7];var effects=new uint[256];var weights=new uint[7];
        var zero=BuildXaCandidateSector(0,new byte[2048],0,false,true);uint zeroCrc=Crc32.Compute(zero);
        foreach(int bit in bits)effects[1<<bit]=Crc32.Compute(BuildXaCandidateSector(0,new byte[2048],(byte)(1<<bit),false,true))^zeroCrc;
        for(int mode=0;mode<256;mode++)foreach(int bit in bits)if((mode&(1<<bit))!=0&&mode!=(1<<bit))effects[mode]^=effects[1<<bit];
        var tables=Crc32.CreateShiftOperator(RawSectorSize).CreateByteTables();uint Shift(uint v)=>Crc32.ShiftOperator.ApplyByteTables(tables,v);
        uint zeroDelta=0;
        await using(var input=OpenRead(baseline,FileOptions.Asynchronous|FileOptions.SequentialScan,RawSectorSize*BatchSectors))
        {var b=new byte[RawSectorSize];for(long l=0;l<sectors;l++){await ReadExactlyAsync(input,b,ct);bool f1=b[15]==2&&(b[18]&32)==0;zeroDelta=Shift(zeroDelta)^(f1?effects[b[18]]:0);for(int i=0;i<bits.Length;i++)weights[i]=Shift(weights[i])^(f1?effects[1<<bits[i]]:0);}}
        uint baselineCrc=Convert.ToUInt32(hashes.Crc32,16);string trial=baseline+".uniform-"+Guid.NewGuid().ToString("N");
        try
        {
            foreach(int mode in new[]{8,0,9,0x89,0x88,1,0x80,0x81}.Concat(Enumerable.Range(0,256).Where(n=>(n&32)==0)).Distinct())
            {
                ct.ThrowIfCancellationRequested();uint crc=baselineCrc^zeroDelta;for(int i=0;i<bits.Length;i++)if((mode&(1<<bits[i]))!=0)crc^=weights[i];if(crc!=target.Crc32)continue;
                await using(var input=OpenRead(baseline,FileOptions.Asynchronous|FileOptions.SequentialScan,65536))
                await using(var output=new FileStream(trial,FileMode.Create,FileAccess.Write,FileShare.None,RawSectorSize*BatchSectors,true))
                {var b=new byte[RawSectorSize];for(long l=0;l<sectors;l++){await ReadExactlyAsync(input,b,ct);if(b[15]==2&&(b[18]&32)==0){b[18]=b[22]=(byte)mode;RebuildRawProtection(b,false,false);}await output.WriteAsync(b,ct);}}
                var check=await VerifyRawTargetAsync(trial,0,target,ct);if(!check.Matched)continue;
                File.Move(trial,baseline,true);activity?.Report($"Raw XA submode {mode:X2} matched every target hash; existing file/channel/coding fields and Form 2 payloads preserved.");return true;
            }
            return false;
        }
        finally{DeleteQuietly(trial);}
    }
}
