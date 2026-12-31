using System.Buffers.Binary;

namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
    // Later-session data tracks can retain absolute filesystem LBAs. Require
    // agreement between the root directory's self record and the Type-L root
    // path-table entry before translating addresses for profile analysis.
    internal static async Task<int> InferXaAddressBiasAsync(string path, int sectors, CancellationToken ct)
    {
        if (sectors < 19) return 0;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        byte[] Read(int lba)
        {
            ct.ThrowIfCancellationRequested(); input.Position=(long)lba*2352;
            var frame=new byte[2352];input.ReadExactly(frame);return frame;
        }
        var pvd=Read(16);
        if(pvd[15]!=2||pvd[24]!=1||!pvd.AsSpan(25,5).SequenceEqual("CD001"u8))return 0;
        uint root=BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(24+158));
        uint rootBytes=BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(24+166));
        uint table=BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(24+140));
        if(root!=BinaryPrimitives.ReadUInt32BigEndian(pvd.AsSpan(24+162))||rootBytes==0||table==0)return 0;
        if(root<(uint)sectors)
        {
            var direct=Read((int)root);
            if(direct[15]==2&&direct[24]>=34&&direct[56]==1&&direct[57]==0&&(direct[49]&2)!=0&&
                BinaryPrimitives.ReadUInt32LittleEndian(direct.AsSpan(26))==root)return 0;
        }
        var found=new HashSet<int>();
        for(int physical=18;physical<Math.Min(256,sectors);physical++)
        {
            long bias=(long)root-physical;if(bias<=0||bias>int.MaxValue)continue;
            long tablePhysical=(long)table-bias;if(tablePhysical<18||tablePhysical>=sectors)continue;
            var d=Read(physical);int u=24;
            if(d[15]!=2||d[u]<34||d[u+32]!=1||d[u+33]!=0||(d[u+25]&2)==0||
                BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(u+2))!=root||
                BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(u+6))!=root||
                BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(u+10))!=rootBytes)continue;
            var t=Read((int)tablePhysical);
            if(t[15]==2&&t[24]==1&&t[32]==0&&BinaryPrimitives.ReadUInt16LittleEndian(t.AsSpan(30))==1&&
                BinaryPrimitives.ReadUInt32LittleEndian(t.AsSpan(26))==root)found.Add((int)bias);
        }
        await Task.CompletedTask;
        return found.Count==1?found.Single():0;
    }

    private static async Task<bool> TryMatchXaAddressBiasAsync(string path,int sectors,HashTarget target,
        IProgress<string>? activity,CancellationToken ct)
    {
        if(target.Size!=(long)sectors*2352||target.NormalizedMd5 is null&&target.NormalizedSha1 is null)return false;
        int bias=await InferXaAddressBiasAsync(path,sectors,ct);if(bias==0||bias+(long)sectors+150>=450000)return false;
        string baseline=path+"."+Guid.NewGuid().ToString("N")+".address-baseline",candidate=baseline+".candidate";
        activity?.Report($"XA filesystem root and path table agree on address base {bias:N0}; testing translated XA profiles without changing payloads.");
        try
        {
            uint crc=0;int blankPayloadTail=0;
            using(var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024))
            using(var output=new FileStream(baseline,FileMode.CreateNew,FileAccess.Write,FileShare.None,1024*1024))
            {
                var frame=new byte[2352];
                for(int lba=0;lba<sectors;lba++)
                {
                    ct.ThrowIfCancellationRequested();input.ReadExactly(frame);if(frame[15]!=2||(frame[18]&32)!=0)return false;
                    blankPayloadTail=frame.AsSpan(24,2048).IndexOfAnyExcept((byte)0)<0?blankPayloadTail+1:0;
                    SetAddress(frame,lba+bias);output.Write(frame);crc=Crc32.Compute(frame,crc);
                }
            }
            var plain=new XaSubmodeProfile("Uniform DATA with absolute address base",Enumerable.Repeat((byte)8,sectors).ToArray());
            var profiles=new[]{plain}.Concat(await ReadXaFilesystemProfilesAsync(path,sectors,activity,ct));
            byte[] generic=BuildXaCandidateSector(0,new byte[2048],8,false,true);
            uint zeroEffect=Crc32.Compute(generic)^Crc32.Compute(BuildXaCandidateSector(0,new byte[2048],0,false,true));
            var shift=Crc32.CreateShiftOperator(2352).CreateByteTables();
            foreach(var profile in profiles)
            {
                ct.ThrowIfCancellationRequested();var modes=profile.Submodes.Distinct().ToArray();if(modes.Any(m=>(m&32)!=0))continue;
                var weights=new uint[256];foreach(byte m in modes)weights[m]=Crc32.Compute(generic)^Crc32.Compute(BuildXaCandidateSector(0,new byte[2048],m,false,true));
                uint delta=0,zeroTail=0,profileTail=0,shiftedZero=zeroEffect;var tailEffects=new uint[blankPayloadTail+1];
                for(int lba=sectors-1;lba>=0;lba--)
                {
                    if((lba&4095)==0)ct.ThrowIfCancellationRequested();uint contribution=weights[profile.Submodes[lba]];delta^=contribution;
                    int length=sectors-lba;if(length<=blankPayloadTail){zeroTail^=shiftedZero;profileTail^=contribution;tailEffects[length]=zeroTail^profileTail;shiftedZero=Crc32.ShiftOperator.ApplyByteTables(shift,shiftedZero);}
                    foreach(byte m in modes)weights[m]=Crc32.ShiftOperator.ApplyByteTables(shift,weights[m]);
                }
                for(int blankTail=0;blankTail<=blankPayloadTail;blankTail++)
                {
                if((crc^delta^tailEffects[blankTail])!=target.Crc32)continue;
                using(var input=new FileStream(baseline,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024))
                using(var output=new FileStream(candidate,FileMode.Create,FileAccess.Write,FileShare.None,1024*1024))
                {
                    var frame=new byte[2352];for(int lba=0;lba<sectors;lba++)
                    {ct.ThrowIfCancellationRequested();input.ReadExactly(frame);byte submode=lba>=sectors-blankTail?(byte)0:profile.Submodes[lba];output.Write(BuildXaCandidateSector(lba+bias,frame.AsSpan(24,2048),submode,false,true));}
                }
                if(!MatchesXaTarget(await ReadXaTargetHashesAsync(candidate,ct),target))continue;
                File.Move(candidate,path,true);activity?.Report($"XA address base {bias:N0} and {profile.Name} match every supplied target hash.");return true;
                }
            }
            return false;
        }
        finally{if(File.Exists(candidate))File.Delete(candidate);if(File.Exists(baseline))File.Delete(baseline);}
    }

    private static void SetAddress(Span<byte> frame,int lba)
    {
        int msf=lba+150;static byte Bcd(int n)=>(byte)((n/10<<4)|(n%10));
        frame[12]=Bcd(msf/4500);frame[13]=Bcd(msf/75%60);frame[14]=Bcd(msf%75);
    }
}
