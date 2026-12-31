using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace DumpToolbox.Core;

/// <summary>One log-derived supplementary-width candidate. Native short records
/// may retain zero space sized for the corresponding ordinary long filename.</summary>
public sealed class DicJolietRetainedRecordWidthRecoveryService
{
    public async Task<HashCalculationResult?> TryRecoverAsync(SkeletonInspectionResult inspection,string imagePath,
        IReadOnlyDictionary<string,SkeletonSourceMatch> matches,string sourceDirectory,
        DicJolietNameUpdateResult current,HashCalculationResult baseline,IProgress<string>? progress=null,
        CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if(!current.Updated||inspection.SourceKind!=SkeletonSourceKind.DiscImageCreator||inspection.ImageKind!=SkeletonImageKind.Raw2352||
            inspection.BaseLba!=0||inspection.SectorSize!=2352||inspection.DicHfsPartitions is {Count:>0}||
            !File.Exists(imagePath)||new FileInfo(imagePath).Length!=baseline.FileLength||baseline.FileLength!=inspection.SectorCount*2352||
            !Directory.Exists(sourceDirectory)||inspection.DonorRequirements?.Any(d=>d.BlocksResurrection)==true||
            !uint.TryParse(inspection.ExpectedImageCrc32,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out _)||
            string.IsNullOrWhiteSpace(inspection.ExpectedImageMd5)&&string.IsNullOrWhiteSpace(inspection.ExpectedImageSha1)||
            inspection.Entries.Any(e=>e.RequiresSource&&!e.IsSpecial&&!e.IsEmpty&&!matches.ContainsKey(e.Path)))return null;
        try
        {
            string root=Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
            var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
            var stamps=new List<(string Path,long Length,DateTime Time)>();
            foreach(var match in matches.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();if(match.Entry.IsSpecial||match.Entry.IsEmpty)continue;
                if(match.IsXa||match.SourceImageLba is not null||match.SourceImageExtents is {Count:>0}||match.GeneratedPayload is not null||
                    match.CatalogueSource is not null||match.SourceZeroPaddingBytes!=0||string.IsNullOrWhiteSpace(match.SourceRelativePath)||
                    !File.Exists(match.SourcePath)||!Path.GetFullPath(match.SourcePath).StartsWith(root,comparison))return null;
                var file=new FileInfo(match.SourcePath);if(file.Length!=match.Entry.DataLength)return null;
                for(FileSystemInfo? node=file;node is not null;node=node is FileInfo f?f.Directory:((DirectoryInfo)node).Parent)
                    if((node.Attributes&FileAttributes.ReparsePoint)!=0)return null;
                stamps.Add((file.FullName,file.Length,file.LastWriteTimeUtc));
            }
            if(stamps.Count==0)return null;
            var active=inspection with{SkeletonPath=imagePath,MaterializedSkeletonPath=null};
            // Construction and CRC screening happen before the verifier creates a temporary candidate.
            return await RecoverAsync(active,imagePath,current,stamps,progress,cancellationToken);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or OverflowException)
        {progress?.Report("JOLIET RECORD WIDTHS: Candidate declined: "+error.Message);return null;}
    }
    sealed record Entry(string Name,uint Extent,uint Length,byte Flags,int RecordLength,string Time,string SystemUse,byte? Xa,int Offset);
    sealed record Dir(string Path,uint Extent,uint Length,List<Entry> Entries);
    sealed record Tree(string Namespace,List<Dir> Directories,List<string> Warnings);
    static List<Tree> Read(string path,CancellationToken ct)
    {
        using var input=File.OpenRead(path);var result=new List<Tree>();
        byte[]? Page(long lba)
        {
            ct.ThrowIfCancellationRequested();if(lba<0||lba>=input.Length/2352)return null;
            var raw=new byte[2352];input.Position=lba*2352;input.ReadExactly(raw);int user=(raw[15]&3)==1?16:(raw[15]&3)==2&&(raw[18]&32)==0?24:-1;
            return user<0?null:raw.AsSpan(user,2048).ToArray();
        }
        for(int lba=16;lba<64;lba++)
        {
            var p=Page(lba);if(p is null||!p.AsSpan(1,5).SequenceEqual("CD001"u8))break;
            if(p[0]==255)break;if(p[0]!=1&&!(p[0]==2&&p.AsSpan(88,2).SequenceEqual("%/"u8)))continue;
            bool joliet=p[0]==2;var dirs=new List<Dir>();var warnings=new List<string>();
            var pending=new Queue<(string Path,uint Lba,uint Length)>();var visited=new HashSet<uint>();long budget=0;
            pending.Enqueue(("/",BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(158)),BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(166))));
            while(pending.Count>0&&dirs.Count<4096)
            {
                var item=pending.Dequeue();if(!visited.Add(item.Lba))continue;budget+=item.Length;
                if(item.Length<34||item.Length>8*1024*1024||budget>96*1024*1024){warnings.Add("Directory length/metadata budget rejected");break;}
                var entries=new List<Entry>();bool bad=false;
                for(long page=0;page<(item.Length+2047L)/2048;page++)
                {
                    var data=Page(item.Lba+page);if(data is null){warnings.Add("Unreadable directory framing");bad=true;break;}
                    for(int at=0;at<Math.Min(2048,item.Length-page*2048);)
                    {
                        int length=data[at];if(length==0)break;
                        if(length<34||at+length>2048){warnings.Add("Invalid record boundary");bad=true;break;}
                        var r=data.AsSpan(at,length);int id=r[32];
                        if(id==0||33+id>length){warnings.Add("Invalid identifier length");bad=true;break;}
                        uint extent=BinaryPrimitives.ReadUInt32LittleEndian(r.Slice(2));uint size=BinaryPrimitives.ReadUInt32LittleEndian(r.Slice(10));
                        if(extent!=BinaryPrimitives.ReadUInt32BigEndian(r.Slice(6))||size!=BinaryPrimitives.ReadUInt32BigEndian(r.Slice(14))){warnings.Add("Endian field disagreement");bad=true;break;}
                        if(joliet && id%2!=0 && !(id==1&&r[33] is 0 or 1))throw new InvalidDataException("Invalid UCS-2 identifier");
                        bool special=id==1&&r[33] is 0 or 1;
                        string name=special?r[33]==0?".":"..":joliet?new UnicodeEncoding(true,false,true).GetString(r.Slice(33,id)):Encoding.Latin1.GetString(r.Slice(33,id));
                        int tail=Math.Min(length,33+id+((id&1)==0?1:0));var use=r.Slice(tail).ToArray();
                        byte? xa=use.Length>=14&&use[^8]=='X'&&use[^7]=='A'?use[^6]:null;
                        entries.Add(new(name,extent,size,r[25],length,Convert.ToHexString(r.Slice(18,7)),Convert.ToHexString(use),xa,checked((int)(page*2048+at))));
                        if(!special&&(r[25]&2)!=0)pending.Enqueue((item.Path.TrimEnd('/')+"/"+name,extent,size));
                        at+=length;
                    }
                    if(bad)break;
                }
                dirs.Add(new(item.Path,item.Lba,item.Length,entries));
            }
            result.Add(new(joliet?"Joliet":"Primary",dirs,warnings));
        }
        return result;
    }
    private static async Task<HashCalculationResult?> RecoverAsync(SkeletonInspectionResult inspection,string baseline,DicJolietNameUpdateResult current,IReadOnlyList<(string Path,long Length,DateTime Time)> stamps,IProgress<string>? progress,CancellationToken token)
    {
        var trees=Read(baseline,token);var primary=trees.FirstOrDefault(t=>t.Namespace=="Primary");var joliet=trees.FirstOrDefault(t=>t.Namespace=="Joliet");
        if(primary is null||joliet is null||primary.Warnings.Count>0||joliet.Warnings.Count>0)return null;
        
        var known=DicLogImportService.ReadFillEvidence(inspection,token);
        using(var descriptors=File.OpenRead(baseline))
        {
            int roots=0;var frame=new byte[2352];
            for(int lba=16;lba<Math.Min(64,inspection.SectorCount);lba++)
            {
                token.ThrowIfCancellationRequested();descriptors.Position=lba*2352L;descriptors.ReadExactly(frame);
                int user=frame[15]==1?16:frame[15]==2&&(frame[18]&32)==0?24:-1;
                if(user<0||!frame.AsSpan(user+1,5).SequenceEqual("CD001"u8))return null;
                if(frame[user]==255)break;
                if(frame[user] is not(1 or 2))continue;
                if(!known.TryGetValue(lba,out var witness)||Enumerable.Range(156,34).Any(n=>!witness.Known[n]||witness.Data[n]!=frame[user+n]))return null;
                roots++;
            }
            if(roots!=2)return null;
        }
        var pRoot=primary.Directories.Single(d=>d.Path=="/");var jRoot=joliet.Directories.Single(d=>d.Path=="/");
        long delta=(long)jRoot.Extent-pRoot.Extent;if(delta<=0)return null;
        var plans=new List<(Dir Directory,List<byte[]> Records)>();var widths=new HashSet<int>();int counted=0;
        using var input=File.OpenRead(baseline);
        foreach(var node in joliet.Directories)
        {
            var native=primary.Directories.Where(d=>(long)d.Extent+delta==node.Extent).ToArray();
            if(native.Length!=1)return null;
            var rows=new List<byte[]>();
            foreach(var entry in node.Entries)
            {
                token.ThrowIfCancellationRequested();long lba=node.Extent+entry.Offset/2048;var frame=new byte[2352];input.Position=lba*2352;input.ReadExactly(frame);
                int user=frame[15]==1?16:frame[15]==2&&(frame[18]&32)==0?24:-1;if(user<0)return null;
                var old=frame.AsSpan(user+entry.Offset%2048,entry.RecordLength).ToArray();
                if(entry.Name is "." or ".."){rows.Add(old);continue;}
                bool directory=(entry.Flags&2)!=0;
                var peers=native[0].Entries.Where(e=>e.Name is not("." or "..")&&e.Flags==entry.Flags&&e.Length==entry.Length&&
                    (directory?(long)e.Extent+delta==entry.Extent:e.Extent==entry.Extent)).ToArray();
                if(peers.Length!=1)return null;
                var witness=peers[0];long nativeLba=native[0].Extent+witness.Offset/2048;int at=witness.Offset%2048;
                if(!known.TryGetValue(nativeLba,out var evidence)||at+witness.RecordLength>2048||Enumerable.Range(at,witness.RecordLength).Any(n=>!evidence.Known[n]))return null;
                var nativeFrame=new byte[2352];input.Position=nativeLba*2352;input.ReadExactly(nativeFrame);
                int nativeUser=nativeFrame[15]==1?16:nativeFrame[15]==2&&(nativeFrame[18]&32)==0?24:-1;
                if(nativeUser<0||!nativeFrame.AsSpan(nativeUser+at,witness.RecordLength).SequenceEqual(evidence.Data.AsSpan(at,witness.RecordLength)))return null;
                var tail=Convert.FromHexString(witness.SystemUse);
                if(tail.Length==0||tail.AsSpan().IndexOfAnyExcept((byte)0)>=0)return null;
                string name=!directory&&entry.Name.EndsWith(";1",StringComparison.Ordinal)?entry.Name[..^2]:entry.Name;
                byte[] id=Encoding.BigEndianUnicode.GetBytes(name);int used=33+id.Length+((id.Length&1)==0?1:0);int padding=witness.RecordLength-used;
                if(padding is <1 or >32||id.Length>222)return null;
                widths.Add(padding);var row=new byte[witness.RecordLength];old.AsSpan(0,33).CopyTo(row);row[0]=(byte)row.Length;row[32]=(byte)id.Length;id.CopyTo(row,33);rows.Add(row);counted++;
            }
            plans.Add((node,rows));
        }
        if(widths.Count!=1||counted<4)return null;
        var patches=new List<ImageBytePatch>();
        foreach(var plan in plans)
        {
            var body=new byte[checked((int)((plan.Directory.Length+2047L)/2048*2048))];int at=0;
            foreach(var row in plan.Records){if(at%2048+row.Length>2048)at=(at/2048+1)*2048;if(at+row.Length>plan.Directory.Length)return null;row.CopyTo(body,at);at+=row.Length;}
            for(int page=0;page<body.Length/2048;page++)
            {
                long lba=plan.Directory.Extent+page;var before=new byte[2352];input.Position=lba*2352;input.ReadExactly(before);var after=before.ToArray();int user=before[15]==1?16:before[15]==2&&(before[18]&32)==0?24:-1;
                if(user<0)return null;body.AsSpan(page*2048,2048).CopyTo(after.AsSpan(user,2048));
                SkeletonResurrectionService.RebuildForm1ProtectionFields(after,inspection.DicMode2Form1QFaultLbas?.Contains(lba)==true);
                if(!before.AsSpan().SequenceEqual(after))patches.Add(new(lba*2352,before,after));
            }
        }
        input.Dispose();var protectedPrimary=DicLogImportService.ReadPrimaryFilesystemProtection(inspection,token);var cells=patches.Select(p=>p.Offset/2352).ToHashSet();
        bool safe=patches.All(p=>DicJolietPathTableOrderingRecoveryService.IsSafeTablePatch(inspection,p,cells,protectedPrimary,known));
        var hash=await new HashCalculationService().CalculateAsync(baseline,new(),cancellationToken:token);uint crc=new ImageCrc32Patches(hash.FileLength,Convert.ToUInt32(hash.Hashes["CRC32"],16)).Calculate(patches);HashCalculationResult? verified=null;
        if(stamps.Any(s=>!File.Exists(s.Path)||new FileInfo(s.Path) is var f&&(f.Length!=s.Length||f.LastWriteTimeUtc!=s.Time)))return null;
        if(safe&&crc==Convert.ToUInt32(inspection.ExpectedImageCrc32,16))verified=await DicPowerIsoRecoveryService.VerifyCandidateAsync(inspection,baseline,hash,current,patches,token);
        if(verified is not null)progress?.Report($"JOLIET RECORD WIDTHS: Logged primary record lengths and ordinary filenames imply {widths.Single()} zero system-use bytes in {counted:N0} unversioned supplementary records. Size and every supplied target hash match.");
        return verified;
    }
}
