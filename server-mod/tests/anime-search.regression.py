"""Build actual production search/GetJson blocks; run with a fake curl on Linux.
The slow malformed alias must not serialize successful aliases or lose results.
"""
import pathlib,json,subprocess,shlex,base64
ROOT=pathlib.Path(__file__).resolve().parents[2]
OUT=ROOT/'release/post-update-audit-20261101/anime-search-check';OUT.mkdir(exist_ok=True)
source=(ROOT/'server-mod/HomeMedia/Anime.cs').read_text(encoding='utf-8')
get=source[source.index('    static async Task<JToken> GetJson('):source.index('    // ---- состояние источников')]
search=source[source.index('        var searchResults = await Task.WhenAll('):source.index('        Step($"поиск: найдено релизов')]
program='''using System;using System.Linq;using System.Collections.Generic;using System.Threading.Tasks;using System.Text;using System.Diagnostics;using Newtonsoft.Json.Linq;
class Program {
const string AlHost="https://fixture.invalid";
const string UA="fixture";
static string Norm(string s)=>s;
static bool Relevant(string s,string[] bases)=>bases.Contains(s);
'''+get+'''
static async Task<int> Main(){
var queries=new List<string>{"one","bad","two"};var bases=new[]{"one","two"};var found=new Dictionary<int,JObject>();var clock=Stopwatch.StartNew();
'''+search+'''
if(found.Count!=2||!found.ContainsKey(1)||!found.ContainsKey(2))throw new Exception("Successful aliases were lost");
if(clock.ElapsedMilliseconds>=3500)throw new Exception("Search aliases ran serially");
Console.WriteLine("PASS production search keeps two successes beside malformed JSON; parallel time "+clock.ElapsedMilliseconds+" ms");return 0;
}}
'''
(OUT/'Program.cs').write_text(program,encoding='utf-8')
reference=(ROOT/'release/post-update-audit-20261101/proxy-check/refs/Newtonsoft.Json.dll').resolve()
(OUT/'AnimeSearch.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><Reference Include="Newtonsoft.Json"><HintPath>'+str(reference)+'</HintPath></Reference></ItemGroup></Project>',encoding='utf-8')
sdk=pathlib.Path('D:/tmp/lampac-profiles-implementation-20261029/dotnet/dotnet.exe')
subprocess.run([str(sdk),'build',str(OUT/'AnimeSearch.csproj'),'--nologo','-v:q'],check=True)
build=OUT/'bin/Debug/net10.0'
files={n:base64.b64encode((build/n).read_bytes()).decode() for n in ['AnimeSearch.dll','AnimeSearch.deps.json','Newtonsoft.Json.dll']}
code=r'''import tempfile,pathlib,json,sys,base64,subprocess,os,resource
resource.setrlimit(resource.RLIMIT_CORE,(0,0))
files=json.load(sys.stdin)
with tempfile.TemporaryDirectory(prefix='lmpc-anime-search-') as tmp:
 root=pathlib.Path(tmp)
 for n,b in files.items():(root/n).write_bytes(base64.b64decode(b))
 curl=root/'curl';curl.write_text('''+'"""'+'''#!/usr/bin/python3
import json,sys,time,urllib.parse
q=urllib.parse.parse_qs(urllib.parse.urlsplit(sys.argv[-1]).query)['query'][0]
time.sleep(2 if q=='bad' else 1)
print('not JSON' if q=='bad' else json.dumps([{'id':1 if q=='one' else 2,'name':{'main':q,'english':q}}]))
print('200',end='')
'''+ '"""'+''');curl.chmod(0o700)
 env=dict(os.environ,PATH=str(root)+':'+os.environ['PATH'])
 p=subprocess.run(['unshare','--net','/usr/share/dotnet/dotnet','exec','--runtimeconfig','/opt/lampac/Core.runtimeconfig.json',str(root/'AnimeSearch.dll')],env=env,cwd=root,capture_output=True,text=True,timeout=15)
 print(json.dumps({'exit':p.returncode,'stdout':p.stdout,'stderr':p.stderr}))
'''
p=subprocess.run(['ssh','proxmox','pct exec 116 -- python3 -c '+shlex.quote(code)],input=json.dumps(files),capture_output=True,text=True,encoding='utf-8',timeout=25)
assert p.returncode==0,p.stderr
result=json.loads(p.stdout);(OUT.parent/'anime-search-regression.json').write_text(json.dumps(result,indent=2),encoding='utf-8');print(result['stdout']);assert result['exit']==0,result['stderr']
