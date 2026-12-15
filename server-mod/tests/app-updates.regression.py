"""Actual release storage/retention code in an isolated temporary folder."""
import pathlib,tempfile,subprocess
ROOT=pathlib.Path(__file__).resolve().parents[2]
with tempfile.TemporaryDirectory(prefix='app-updates-test-') as temp:
 p=pathlib.Path(temp)
 (p/'Test.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/><Reference Include="Newtonsoft.Json"><HintPath>D:/tmp/lampac-profiles-implementation-20261029/compile-refs/Newtonsoft.Json.dll</HintPath></Reference></ItemGroup></Project>',encoding='utf-8')
 (p/'AppUpdates.cs').write_text((ROOT/'server-mod/HomeMedia/AppUpdates.cs').read_text(encoding='utf-8'),encoding='utf-8')
 (p/'Program.cs').write_text('''using System;using System.IO;using Newtonsoft.Json.Linq;using HomeMedia;
class Program{static void Check(string name,bool ok){if(!ok)throw new Exception(name);Console.WriteLine("PASS "+name);}static void Main(){
Directory.CreateDirectory(AppUpdates.DirectoryPath);var root=AppUpdates.DirectoryPath;
Check("no published release is a normal empty state",AppUpdates.Latest()==null);
string latest="LMPC-1.16.9-1116.apk",old="LMPC-1.16.8-1113.apk",recent="LMPC-1.16.8-1115.apk";
foreach(var f in new[]{latest,old,recent})File.WriteAllText(Path.Combine(root,f),"bytes");
var j=new JObject{["version_code"]=1116,["package"]="app.lampac.home.mc",["file"]=latest,["sha256"]=new string('a',64),["bytes"]=5};
File.WriteAllText(Path.Combine(root,"latest.json"),j.ToString());Check("valid published release is available",AppUpdates.Latest()!=null);
Check("path traversal is rejected",!AppUpdates.ValidName("../"+latest));
File.SetLastWriteTimeUtc(Path.Combine(root,latest),DateTime.UtcNow.AddDays(-30));File.SetLastWriteTimeUtc(Path.Combine(root,old),DateTime.UtcNow.AddDays(-15));File.SetLastWriteTimeUtc(Path.Combine(root,recent),DateTime.UtcNow.AddDays(-10));
AppUpdates.Cleanup();Check("latest is retained even after fourteen days",File.Exists(Path.Combine(root,latest)));Check("old releases expire after fourteen days",!File.Exists(Path.Combine(root,old)));Check("recent previous release remains",File.Exists(Path.Combine(root,recent)));
j["bytes"]=999;File.WriteAllText(Path.Combine(root,"latest.json"),j.ToString());Check("incomplete APK is not advertised",AppUpdates.Latest()==null);
}}''',encoding='utf-8')
 subprocess.run(['D:/tmp/lampac-profiles-implementation-20261029/dotnet/dotnet.exe','run','--project',str(p/'Test.csproj'),'--nologo'],cwd=p,check=True,timeout=60)
