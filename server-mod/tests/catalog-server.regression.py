"""Run actual C# pool, strip and YouTube pagination code with isolated source fixtures."""
import argparse
import pathlib
import subprocess
import tempfile

ROOT=pathlib.Path(__file__).resolve().parents[2]
def between(source,start,end):
    a=source.index(start)
    return source[a:source.index(end,a)]

def main(dotnet,reference):
    yt=(ROOT/'server-mod/HomeMedia/Youtube.cs').read_text(encoding='utf-8')
    kp=(ROOT/'server-mod/HomeMedia/KpMap.cs').read_text(encoding='utf-8')
    with tempfile.TemporaryDirectory(prefix='lmpc-server-regression-') as folder:
        folder=pathlib.Path(folder)
        project=f'''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/><Reference Include="Newtonsoft.Json"><HintPath>{reference}</HintPath></Reference></ItemGroup></Project>'''
        (folder/'Test.csproj').write_text(project,encoding='utf-8')
        (folder/'Pool.cs').write_text((ROOT/'server-mod/HomeMedia/ProfileCatalogPages.cs').read_text(encoding='utf-8'),encoding='utf-8')
        header='using Newtonsoft.Json.Linq;using System.Collections.Concurrent;using Microsoft.AspNetCore.Mvc;using Microsoft.AspNetCore.Http;using HomeMedia;\n'
        stubs='''namespace HomeMedia {
public static class DLogStore{public static void Server(params string[] p){}}
public static class CardKind{public static string Media(JObject j)=>(string)j["media_type"]??"movie";}
public static class Profiles{public class Scope{public int PolicyRev=1;}public static Scope Current=new();public static string CurrentId="fixture";}}
'''
        strips='''class Strip : ControllerBase {
static readonly ConcurrentDictionary<string,(DateTime at,JArray cards,bool more)> stripCache=new();
public Func<int,Task<(JArray,bool)>> Load;string Prof()=>"main";
Task<(JArray,bool)> FetchPage(string mode,int page)=>Load(page);
static ActionResult Json(object o,int status=200)=>new ContentResult{Content=Newtonsoft.Json.JsonConvert.SerializeObject(o),StatusCode=status};
public Task<ActionResult> Run(string mode)=>HomeStrip(mode,12);
'''+between(kp,'    async Task<ActionResult> HomeStrip(','    async Task<ActionResult> CardsCore(')+'}\n'
        youtube='''class YouTube {
public static string Output;public static string[] Args;static Dictionary<string,JToken> cache=new();
static JToken Cached(string k,int seconds)=>cache.GetValueOrDefault(k);static void Put(string k,JToken v)=>cache[k]=v;
static Task<string> Run(int seconds,params string[] args){Args=args;return Task.FromResult(Output);}
static JObject Card(JObject v)=>(JObject)v.DeepClone();
static JArray Subs(string p)=>new JArray(Enumerable.Range(1,9).Select(i=>new JObject{["id"]=i.ToString()}));
static Task<JArray> ChannelRss(string ch)=>Task.FromResult(new JArray(Enumerable.Range(1,15).Select(i=>new JObject{["id"]=ch+"-"+i,["published"]=ch=="9"?"2030":"2020"})));
'''+between(yt,'    public static async Task<JObject> SearchPage(','    // ролики канала')+between(yt,'    sealed class FeedBuf','    // страница канала: описание')+'}\n'
        program='''class Program {
static void Check(string name,bool ok){if(!ok)throw new Exception(name);Console.WriteLine("PASS "+name);}
static JArray Cards(params int[] ids)=>new JArray(ids.Select(id=>new JObject{["id"]=id,["media_type"]="movie"}));
static JObject Body(ActionResult r)=>JObject.Parse(((ContentResult)r).Content);
static async Task Main(){
int sourceCalls=0;
var sourceKey=Guid.NewGuid().ToString();
var releaseSource=new TaskCompletionSource<(JArray,int)>();
Task<(JArray,int)> SharedSource(){sourceCalls++;return releaseSource.Task;}
var sa=ProfileCatalogPages.Source(sourceKey,SharedSource);var sb=ProfileCatalogPages.Source(sourceKey,SharedSource);
releaseSource.SetResult((Cards(1,2),3));var av=await sa;var bv=await sb;
av.results[0]["id"]=99;
Check("source cache coalesces requests and clones arrays",sourceCalls==1&&(int)bv.results[0]["id"]==1);
var cv=await ProfileCatalogPages.Source(sourceKey,SharedSource);Check("source cache survives a new grid without leaking mutations",sourceCalls==1&&(int)cv.results[0]["id"]==1&&cv.pages==3);
sourceKey=Guid.NewGuid().ToString();try{await ProfileCatalogPages.Source(sourceKey,()=>throw new HttpRequestException());}catch(HttpRequestException){}
var retrySource=await ProfileCatalogPages.Source(sourceKey,()=>Task.FromResult((Cards(7),1)));Check("source failures are retried instead of cached",(int)retrySource.results[0]["id"]==7);
var sparseKey=Guid.NewGuid().ToString();
async Task<(JArray,int)> SparseSource(int p){await Task.Delay(1050);return(Cards(p*20),4);}
Task SparseVerify(JArray a){foreach(var c in a.Children<JObject>().Where(c=>(int)c["id"]%20!=0).ToArray())c.Remove();return Task.CompletedTask;}
var sparse=await ProfileCatalogPages.Get(sparseKey,1,SparseSource,SparseVerify);
Check("sparse catalog publishes allowed cards before full scan",sparse.results.Count==2&&sparse.more&&(int)sparse.results[0]["id"]==20);
var sparseNext=await ProfileCatalogPages.Get(sparseKey,2,SparseSource,SparseVerify);
var sparseAgain=await ProfileCatalogPages.Get(sparseKey,1,SparseSource,SparseVerify);
Check("short pages retain cursor and immutable prefix",sparseNext.results.Select(c=>(int)c["id"]).SequenceEqual(new[]{60,80})&&!sparseNext.more&&sparseAgain.results.ToString()==sparse.results.ToString());
int reads=0;Task<(JArray,int)> Source(int p){reads++;return Task.FromResult((Cards(p*2-1,p*2),2));}
Task Verify(JArray a)=>Task.CompletedTask;
var key=Guid.NewGuid().ToString();var first=await ProfileCatalogPages.Get(key,1,Source,Verify);
Check("pool fills source pages with stable ordering",first.results.Select(x=>(int)x["id"]).SequenceEqual(new[]{1,2,3,4})&&!first.more);
await ProfileCatalogPages.Get(key,1,Source,Verify);Check("cached pool does not rescan",reads==2);
bool fail=true;key=Guid.NewGuid().ToString();
Task BrokenVerify(JArray a){a.First.Remove();if(fail){fail=false;throw new Exception("fixture");}return Task.CompletedTask;}
try{await ProfileCatalogPages.Get(key,1,p=>Task.FromResult((Cards(1,2),1)),BrokenVerify);}catch{}
var recovered=await ProfileCatalogPages.Get(key,1,p=>Task.FromResult((Cards(1,2),1)),BrokenVerify);
Check("failed final verification retains unmodified candidates for retry",recovered.results.Count==1&&(int)recovered.results[0]["id"]==2);
key=Guid.NewGuid().ToString();using var cancel=new CancellationTokenSource();
var wait=new TaskCompletionSource<(JArray,int)>();var owner=ProfileCatalogPages.Get(key,1,p=>wait.Task,Verify,cancel.Token);
using var waiting=new CancellationTokenSource(30);bool gateCancelled=false;
try{await ProfileCatalogPages.Get(key,1,Source,Verify,waiting.Token);}catch(OperationCanceledException){gateCancelled=true;}
cancel.Cancel();try{await owner;}catch(OperationCanceledException){}
Check("request cancellation interrupts gate wait",gateCancelled);
int personalCalls=0;var strip=new Strip{ControllerContext=new ControllerContext{HttpContext=new DefaultHttpContext()},Load=p=>Task.FromResult((Cards(++personalCalls),false))};
await strip.Run("continue");var updated=Body(await strip.Run("continue"));Check("personal strips do not replay stale cached cards",personalCalls==2&&(int)updated["results"][0]["id"]==2);
strip.Load=p=>Task.FromResult((Cards(1),false));await strip.Run("new_movie");strip.Request.QueryString=new QueryString("?fresh=1");strip.Load=p=>throw new HttpRequestException("fixture");
Check("fresh request does not mask source failure with stale cards",((ContentResult)await strip.Run("new_movie")).StatusCode==502);
strip.Request.QueryString=QueryString.Empty;int emptyCalls=0;strip.Load=p=>Task.FromResult((++emptyCalls==1?new JArray():Cards(99),emptyCalls==1));
await strip.Run("anime");var afterEmpty=Body(await strip.Run("anime"));Check("temporary empty strip is not cached for ten minutes",emptyCalls==2&&(int)afterEmpty["results"][0]["id"]==99);
YouTube.Output=new JObject{["entries"]=Cards(Enumerable.Range(41,41).ToArray())}.ToString();
var search=await YouTube.SearchPage("fixture",40,2);
Check("search uses actual playlist range and one lookahead",YouTube.Args.Contains("41-81")&&YouTube.Args.Contains("ytsearch81:fixture")&&search["results"].Count()==40&&(bool)search["has_more"]);
YouTube.Output=null;bool failed=false;try{await YouTube.SearchPage("network failure",40,1);}catch(HttpRequestException){failed=true;}Check("search failure is not represented as end of catalog",failed);
var feed=await YouTube.FeedPage("fixture",1,24);Check("feed includes late channels before publishing its first page",((string)feed.results[0]["id"]).StartsWith("9-"));
var all=new List<string>();for(int p=1;p<=6;p++){var page=await YouTube.FeedPage("fixture",p,24);all.AddRange(page.results.Select(x=>(string)x["id"]));}
Check("subscription pages contain all 135 videos once",all.Count==135&&all.Distinct().Count()==135);
}}
'''
        (folder/'Program.cs').write_text(header+stubs+strips+youtube+program,encoding='utf-8')
        subprocess.run([dotnet,'run','--project',str(folder/'Test.csproj'),'--nologo'],cwd=folder,check=True,timeout=90)

if __name__=='__main__':
    p=argparse.ArgumentParser();p.add_argument('--dotnet',default='dotnet');p.add_argument('--reference',required=True);a=p.parse_args();main(a.dotnet,a.reference)
