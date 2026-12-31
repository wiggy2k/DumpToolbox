namespace DumpToolbox.Core;

public sealed partial class Iso2BinService
{
 // No title selectors. Each observed reserved-byte policy remains a hypothesis
 // until every supplied full-image hash matches; ordinary Mode1 is always first.
 private static async Task TryMatchMode1ReservedTargetAsync(string partial,long sectors,HashTarget target,IProgress<string>? activity,CancellationToken ct)
 {
  if(target.Size!=sectors*2352||(target.NormalizedMd5 is null&&target.NormalizedSha1 is null))return;
  var baseline=await ReadXaTargetHashesAsync(partial,ct);if(MatchesXaTarget(baseline,target))return;
  if(await TryMatchMode1Fill55TargetAsync(partial,sectors,target,baseline.Crc,activity,ct))return;
  if(await TryMatchMode1RawProfilesAsync(partial,sectors,target,baseline.Crc,activity,ct))return;
  byte[] mask=new byte[2352];CdPregapScrambleService.ScrambleSectorInPlace(mask);
  byte[] reserved=mask.AsSpan(2068,8).ToArray();
  string candidate=partial+"."+Guid.NewGuid().ToString("N")+".mode1-reserved";
  try
  {
   foreach(int tail in new[]{0,2})
   foreach(int phase in new[]{0,98,-1})
   {
    ct.ThrowIfCancellationRequested();
    activity?.Report($"Mode1 target mismatch; testing reserved-byte {(phase<0?"uniform":"98-sector alternating phase "+phase)} policy, final {tail} sector(s) canonical.");
    using(var input=new FileStream(partial,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024))
    using(var output=new FileStream(candidate,FileMode.Create,FileAccess.Write,FileShare.None,1024*1024))
    {
     byte[] frame=new byte[2352];
     for(long l=0;l<sectors;l++)
     {
      if((l&255)==0)ct.ThrowIfCancellationRequested();input.ReadExactly(frame);
      if(frame[15]!=1)return;
      if(l<sectors-tail&&(phase<0||(l+phase)%196<98))SkeletonResurrectionService.ApplyMode1ReservedBytes(frame,reserved);
      output.Write(frame);
     }
    }
    var hashes=await ReadXaTargetHashesAsync(candidate,ct);
    if(!MatchesXaTarget(hashes,target))continue;
    ct.ThrowIfCancellationRequested();File.Move(candidate,partial,true);
    activity?.Report($"MODE1 TARGET MATCHED: reserved-byte {(phase<0?"uniform":"98-sector alternating phase "+phase)} policy, final {tail} canonical; every supplied hash matches.");return;
   }
  }
  finally{if(File.Exists(candidate))File.Delete(candidate);}
 }
}
