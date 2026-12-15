"""Actual availability and list-budget code with controlled provider latency."""
import pathlib, subprocess, tempfile
ROOT=pathlib.Path(__file__).resolve().parents[2]
DOTNET='D:/tmp/lampac-profiles-implementation-20261029/dotnet/dotnet.exe'
REF='D:/tmp/lampac-profiles-implementation-20261029/compile-refs/Newtonsoft.Json.dll'
kp=(ROOT/'server-mod/HomeMedia/KpMap.cs').read_text(encoding='utf-8')
budget=kp[kp.index('internal static class KinoListWork<T>'):kp.index('// END KINO_LIST_BUDGET')]
code='''using Newtonsoft.Json.Linq;using System;using System.Linq;using System.Collections.Generic;using System.Threading;using System.Threading.Tasks;
namespace HomeMedia {
static class Profiles{public static bool Enabled=true;}
static class HomeDb{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,string> Values=new();
    public static string Get(string key)=>Values.TryGetValue(key,out var value)?value:null;
    public static void Set(string key,string value)=>Values[key]=value;
}
static class KpBridge{public static void TouchLists(){}}
static class CardKind{public static string Media(JObject c)=>"tv";}
static class KpMap{public static long CachedKp(string m,long id)=>id;}
static class KpUnified{public static HashSet<(int,int)> Seen=new();public static Task<Dictionary<long,HashSet<(int,int)>>> WatchedSets()=>Task.FromResult(new Dictionary<long,HashSet<(int,int)>>{{1,new HashSet<(int,int)>(Seen)}});}
static class ReleasePolicy{public static bool AllowSubtitlesOnly=>false;public static bool TrustKinopubAudio=>true;public static bool? EpisodeRu(string m,long id,int s,int e)=>true;}
static class ReleaseIndexer{public static System.Threading.Tasks.Task Ensure(string m,long id,string t)=>System.Threading.Tasks.Task.CompletedTask;}
static class KpStore{public const string Api="https://example.invalid";public static int Calls;
public static async Task<(int,string)> Send(System.Net.Http.HttpMethod m,string url,string token){Interlocked.Increment(ref Calls);await Task.Delay(350);if(url.Contains("watching/serials"))return(200,"{\\"items\\":[{\\"id\\":1,\\"seasons\\":[{\\"number\\":1,\\"episodes\\":[{\\"number\\":1,\\"files\\":[{}]}]}]}],\\"pagination\\":{\\"total\\":1,\\"current\\":1}}");return(200,"{\\"item\\":{\\"seasons\\":[{\\"number\\":1,\\"episodes\\":[{\\"number\\":1,\\"files\\":[{}]}]}]}}");}}
'''+budget+'''
class Program{
static void Check(string name,bool ok){if(!ok)throw new Exception(name);Console.WriteLine("PASS "+name);}
static async Task Main(){
var original=new JArray(new JObject{["id"]=1,["kp_id"]=1});var copy=(JArray)original.DeepClone();
var budget=new KinoListBudget(TimeSpan.FromMilliseconds(60),CancellationToken.None);var timer=System.Diagnostics.Stopwatch.StartNew();
var result=await budget.Read("fixture",async()=>{await ProfileAvailability.Enrich(copy,"t","acct");return copy;},()=> (JArray)null);
Check("slow availability respects remaining list budget",result==null&&budget.Unavailable&&timer.ElapsedMilliseconds<300);
await Task.Delay(900);Check("late enrichment does not mutate response",original[0]["kp_new"]==null&&(int)copy[0]["kp_new"]==1);
KpUnified.Seen.Add((1,1));await ProfileAvailability.EnrichCached(original,"acct");Check("cached files use current local watched set",(int)original[0]["kp_new"]==0);
var unknown=new JArray(new JObject{["id"]=1,["kp_id"]=1,["kp_new"]=100});await ProfileAvailability.EnrichCached(unknown,"other-account");Check("another account cannot reuse cache or shared cloud counters",unknown[0]["kp_new"]==null);
int before=KpStore.Calls;await Task.WhenAll(Enumerable.Range(1,8).Select(_=>ProfileAvailability.Available(2,"t","same")));Check("concurrent provider requests coalesce",KpStore.Calls==before+1);
}}
}
'''
with tempfile.TemporaryDirectory(prefix='availability-regression-') as tmp:
    p=pathlib.Path(tmp)
    (p/'Test.csproj').write_text(f'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><Reference Include="Newtonsoft.Json"><HintPath>{REF}</HintPath></Reference></ItemGroup></Project>',encoding='utf-8')
    (p/'Program.cs').write_text(code,encoding='utf-8')
    (p/'Availability.cs').write_text((ROOT/'server-mod/HomeMedia/ProfileAvailability.cs').read_text(encoding='utf-8'),encoding='utf-8')
    subprocess.run([DOTNET,'run','--project',str(p/'Test.csproj'),'--nologo'],check=True,timeout=60)
