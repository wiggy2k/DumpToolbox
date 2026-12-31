using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace DumpToolbox.Core;

// Two unverified whole-family policies. No existing assignments, claims,
// reference names, payload hashes, title selectors or file bytes are inputs.
internal static class DicClosedOrdinalFamilyModel
{
 public sealed record Target(string Path,long Extent,long Bytes,DateTimeOffset? Time=null);
 public sealed record Source(string Relative,long Bytes,DateTimeOffset? ModifiedUtc=null);
 public sealed record Pair(string Target,string Source,long Extent,long Bytes);
 public sealed record Family(string Parent,string SourceParent,string Body,string Extension,int Members,IReadOnlyList<Target> Targets,IReadOnlyList<Source> Sources);
 public sealed record Plan(string Policy,IReadOnlyList<Pair> Pairs);
 public sealed record Analysis(string? Rejection,IReadOnlyList<Family> Families,IReadOnlyList<Plan> Plans)
 {public bool Trusted=>false;public bool RepairAccepted=>false;}
 sealed record Alias(Target Target,string Prefix,int Index,string Extension);
 sealed record Numbered(Source Source,string Body,int Number,string Extension);

 public static Analysis Evaluate(IReadOnlyList<Target> targets,IReadOnlyList<Source> sources)
 {
  Analysis Reject(string reason)=>new(reason,Array.Empty<Family>(),Array.Empty<Plan>());
  bool Valid(string path)=>path.Length is >0 and <=4096&&!path.Contains('\\')&&!path.StartsWith('/')&&!path.EndsWith('/')&&
   path.Split('/').All(p=>p is not ("" or "." or "..")&&!p.Any(char.IsControl));
  if(targets.Count is <1 or >20000||sources.Count!=targets.Count||targets.Any(t=>!Valid(t.Path)||t.Bytes<0||t.Extent<0)||sources.Any(s=>!Valid(s.Relative)||s.Bytes<0)||
   targets.Select(t=>t.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=targets.Count||sources.Select(s=>s.Relative).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=sources.Count)
   return Reject("Bounded complete ordinary native/source files with unique decoded paths required.");
  var sourceParents=sources.Select(s=>Parent(s.Relative)).Distinct(StringComparer.Ordinal).ToArray();
  var families=new List<Family>();
  foreach(var parentGroup in targets.GroupBy(t=>Parent(t.Path),StringComparer.OrdinalIgnoreCase))
  {
   // Literal full parent spelling supplies independent parent evidence. This
   // initial model deliberately does not borrow weak source-match parent maps.
   string[] parentCandidates=sourceParents.Where(p=>p.Equals(parentGroup.Key,StringComparison.OrdinalIgnoreCase)).ToArray();
   if(parentCandidates.Length!=1)continue;string parent=parentCandidates[0];
   var aliases=parentGroup.Select(ParseAlias).Where(a=>a is not null).Select(a=>a!).ToArray();
   var siblings=sources.Where(s=>Parent(s.Relative)==parent).ToArray();
   if(aliases.Length>512||siblings.Length>512)continue;
   var edges=aliases.Select(alias=>siblings.Select((source,index)=>(source,index)).Where(s=>Compatible(s.source,alias)).Select(s=>s.index).ToArray()).ToArray();
   var seen=new HashSet<int>();
   for(int start=0;start<aliases.Length;start++)
   {
    if(seen.Contains(start)||edges[start].Length==0)continue;
    var componentTargets=new HashSet<int>{start};var componentSources=new HashSet<int>();bool expanded;
    do{expanded=false;foreach(int t in componentTargets.ToArray())foreach(int s in edges[t])expanded|=componentSources.Add(s);
     for(int t=0;t<aliases.Length;t++)if(edges[t].Any(componentSources.Contains))expanded|=componentTargets.Add(t);
    }while(expanded);
    foreach(int t in componentTargets)seen.Add(t);
    var rows=componentTargets.Select(t=>aliases[t]).OrderBy(a=>a.Index).ToArray();var files=componentSources.Select(i=>siblings[i]).ToArray();
    if(rows.Length is <2 or >128||files.Length!=rows.Length||rows.Select(a=>a.Index).Where((index,position)=>index!=position+1).Any()||
       rows.Select(a=>a.Target.Extent).Distinct().Count()!=rows.Length)continue;
    var numbered=files.Select(ParseNumber).ToArray();if(numbered.Any(n=>n is null))continue;
    var numbers=numbered.Select(n=>n!).OrderBy(n=>n.Number).ToArray();
    int first=numbers[0].Number;
    if(first is not (0 or 1)||numbers.Select(n=>n.Number).Where((number,position)=>number!=position+first).Any()||numbers.Select(n=>n.Body).Distinct(StringComparer.Ordinal).Count()!=1)continue;
    // Every full variable-width DOS prefix must agree, including legal '_'. A
    // common first-five-character key cannot combine SWINGC/SWINGP/SWING_.
    if(rows.Any(a=>files.Any(s=>!Compatible(s,a))))continue;
    var literalRows=parentGroup.Where(t=>ParseAlias(t)is null).ToArray();
    if(files.Any(source=>literalRows.Any(target=>LiteralOrTruncated(source,target))))continue;
    families.Add(new(parentGroup.Key,parent,numbers[0].Body,rows[0].Extension,rows.Length,rows.Select(a=>a.Target).ToArray(),files));
   }
  }
  if(families.Count==0)return Reject("No complete reciprocal contiguous terminal family with literal parent evidence.");
  if(families.Sum(f=>f.Members)>128||families.Sum(f=>f.Sources.Sum(s=>s.Bytes))>8L*1024*1024||families.SelectMany(f=>f.Sources).Any(s=>s.Bytes is <=0 or >16L*1024*1024))
   return Reject("Closed family proof exceeds128files/8MiB bounded payload scope.");
  if(families.SelectMany(f=>f.Sources.Select(s=>s.Relative)).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=families.Sum(f=>f.Members))return Reject("Source ownership overlaps complete family components.");
  var plans=new List<Plan>();
  foreach(string policy in new[]{"natural terminal ordinal","lexical ordinary filename"})
  {
   var pairs=new List<Pair>();bool compatible=true;
   foreach(var family in families)
   {
    var files=policy.StartsWith("natural",StringComparison.Ordinal)?family.Sources.OrderBy(s=>ParseNumber(s)!.Number).ToArray():family.Sources.OrderBy(s=>Leaf(s.Relative),StringComparer.OrdinalIgnoreCase).ThenBy(s=>Leaf(s.Relative),StringComparer.Ordinal).ToArray();
    for(int index=0;index<family.Members;index++)
    {
     var target=family.Targets[index];var source=files[index];
     if(source.Bytes!=target.Bytes||(target.Time is DateTimeOffset time&&source.ModifiedUtc is DateTimeOffset modified&&Math.Abs((time.ToUniversalTime()-modified.ToUniversalTime()).TotalSeconds)>=1)){compatible=false;break;}
     pairs.Add(new(target.Path,source.Relative,target.Extent,target.Bytes));
    }
    if(!compatible)break;
   }
   if(compatible&&pairs.Select(p=>p.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count()==pairs.Count)plans.Add(new(policy,pairs));
  }
  plans=plans.DistinctBy(p=>string.Join("|",p.Pairs.OrderBy(p=>p.Target,StringComparer.Ordinal).Select(p=>p.Target+"="+p.Source))).ToList();
  return new(plans.Count==0?"Every fixed whole-family policy conflicts with intrinsic size/time evidence.":null,families,plans);
 }
 static Alias? ParseAlias(Target target)
 {
  var match=Regex.Match(Leaf(target.Path),@"^(?<prefix>[A-Za-z0-9_]{1,6})~(?<index>[1-9][0-9]{0,5})(?:\.(?<ext>[A-Za-z0-9_]{1,3}))?$",RegexOptions.CultureInvariant);
  if(!match.Success||match.Groups["prefix"].Length+1+match.Groups["index"].Length!=8||!int.TryParse(match.Groups["index"].Value,NumberStyles.None,CultureInfo.InvariantCulture,out int index))return null;
  return new(target,match.Groups["prefix"].Value.ToUpperInvariant(),index,match.Groups["ext"].Value.ToUpperInvariant());
 }
 static Numbered? ParseNumber(Source source)
 {
  var (stem,extension)=Parts(Leaf(source.Relative));var match=Regex.Match(stem,@"^(?<body>[A-Za-z0-9_ ]+?)(?<number>[0-9]+)$",RegexOptions.CultureInvariant);
  if(!match.Success||!int.TryParse(match.Groups["number"].Value,NumberStyles.None,CultureInfo.InvariantCulture,out int number))return null;
  return new(source,Clean(match.Groups["body"].Value),number,Clean(extension));
 }
 static bool Compatible(Source source,Alias target)
 {
  var (stem,extension)=Parts(Leaf(source.Relative));if(stem.Any(c=>c>127)||extension.Any(c=>c>127))return false;
  string clean=Clean(stem),ext=Clean(extension);return clean.Length>8&&clean.StartsWith(target.Prefix,StringComparison.Ordinal)&&ext[..Math.Min(3,ext.Length)]==target.Extension;
 }
 static bool LiteralOrTruncated(Source source,Target target)
 {
  var (stem,extension)=Parts(Leaf(source.Relative));string clean=Clean(stem),ext=Clean(extension);string projected=clean[..Math.Min(8,clean.Length)]+(ext.Length==0?"":"."+ext[..Math.Min(3,ext.Length)]);
  return Leaf(source.Relative).Equals(Leaf(target.Path),StringComparison.OrdinalIgnoreCase)||projected.Equals(Leaf(target.Path),StringComparison.OrdinalIgnoreCase);
 }
 static string Clean(string text)=>new(text.ToUpperInvariant().Where(c=>char.IsAsciiLetterOrDigit(c)||c=='_').ToArray());
 static (string Stem,string Extension) Parts(string leaf){int dot=leaf.LastIndexOf('.');return dot>0?(leaf[..dot],leaf[(dot+1)..]):(leaf,"");}
 static string Parent(string path){int slash=path.LastIndexOf('/');return slash<0?"":path[..slash];}
 static string Leaf(string path)=>path.Split('/')[^1];
}

