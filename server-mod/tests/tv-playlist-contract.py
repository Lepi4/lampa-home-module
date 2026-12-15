"""Offline contract check: CM numbers survive M3U generation and Lampac parsing."""
import argparse
import ast
import pathlib
import sqlite3
import subprocess
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[2]

def playlist():
    source = (ROOT/'channel-manager/channel_manager.py').read_text(encoding='utf-8')
    tree = ast.parse(source)
    function = next(n for n in tree.body if isinstance(n, ast.FunctionDef) and n.name == 'generate_m3u')
    with tempfile.TemporaryDirectory(prefix='lmpc-cm-order-') as directory:
        dbpath = pathlib.Path(directory)/'fixture.db'
        db = sqlite3.connect(dbpath)
        db.executescript('''
          CREATE TABLE channels(id TEXT,name TEXT,epg_id TEXT,group_name TEXT,icon_url TEXT,sort_order INTEGER,enabled INTEGER);
          CREATE TABLE tracks(channel_id TEXT,source_id INTEGER,enabled INTEGER);
          CREATE TABLE sources(id INTEGER,enabled INTEGER);
          INSERT INTO sources VALUES(1,1);
          INSERT INTO channels VALUES('a','First','','','',13,1),('b','Second','','','',14,1),
            ('c','Later','','','',130,1),('d','Disabled','','','',2,0),('e','Unnumbered','','','',0,1);
          INSERT INTO tracks VALUES('a',1,1),('b',1,1),('c',1,1),('d',1,1),('e',1,1);
        ''')
        db.commit()
        db.close()
        def open_db(_):
            connection = sqlite3.connect(dbpath)
            connection.row_factory = sqlite3.Row
            return connection
        context = {'open_db': open_db, 'CONFIG': {'port': 3002}}
        exec(compile(ast.Module(body=[function], type_ignores=[]), '<actual generate_m3u>', 'exec'), context)
        text = context['generate_m3u'](base_url='http://fixture:3002')
        assert [line.rsplit('/', 1)[1] for line in text.splitlines() if '/stream/' in line] == ['a','b','c']
        assert all(f'tvg-chno="{n}"' in text for n in (13,14,130))
        return text

def parse(dotnet, generated):
    source = (ROOT/'server-mod/HomeMedia/TvGuide.cs').read_text(encoding='utf-8')
    method = source[source.index('    public static List<Chan> ParsePlaylist('):source.index('    static long ParseDt(')]
    attribute = next(line for line in source.splitlines() if 'Regex attr' in line)
    with tempfile.TemporaryDirectory(prefix='lmpc-tv-order-') as directory:
        directory = pathlib.Path(directory)
        (directory/'Check.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>', encoding='utf-8')
        (directory/'generated.m3u').write_text(generated, encoding='utf-8')
        code = '''using System;using System.Linq;using System.Collections.Generic;using System.Text.RegularExpressions;using System.IO;
class TvStore {
 public class Chan {public string Id,Name,Logo,Epg,Url;public int Num;}
''' + attribute + '\n' + method + '''}
class Program {static void Main(){
 var list=TvStore.ParsePlaylist(File.ReadAllText("generated.m3u"));
 if(!list.Select(c=>c.Num).SequenceEqual(new[]{13,14,130}))throw new Exception("Original channel numbers lost");
 if(!list.Where(c=>c.Id!="b").Select(c=>c.Num).SequenceEqual(new[]{13,130}))throw new Exception("Child selection changed numbering");
 var old="#EXTM3U\\n#EXTINF:-1 tvg-name=\\"Old\\",Old\\nhttp://fixture/stream/old\\n";
 if(TvStore.ParsePlaylist(old).Single().Num!=1)throw new Exception("Legacy playlist unsupported");
 var invalid=old.Replace("tvg-name=", "tvg-chno=\\"bad\\" tvg-name=");
 if(TvStore.ParsePlaylist(invalid).Single().Num!=1)throw new Exception("Invalid number fallback broken");
 Console.WriteLine("PASS: original numbering, child filtering, service exclusion, legacy and invalid-number fallback");
}}
'''
        (directory/'Program.cs').write_text(code, encoding='utf-8')
        subprocess.run([dotnet,'run','--project',str(directory/'Check.csproj'),'--nologo'],cwd=directory,check=True,timeout=90)

if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--dotnet', default='dotnet')
    args = parser.parse_args()
    parse(args.dotnet, playlist())
