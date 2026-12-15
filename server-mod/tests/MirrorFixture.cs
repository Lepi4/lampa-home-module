// Test-only controller. Loaded ONLY into the isolated runtime by the test runner;
// never included in the production HomeMedia manifest.
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace HomeMedia;
public class MirrorFixture : ControllerBase
{
    sealed class Cloud
    {
        public Dictionary<string,HashSet<long>> Items=new() { ["watching"]=new(),["bookmark:my"]=new(),["bookmark:favorite"]=new(),["bookmark:later"]=new() };
        public string Account="fixture";
        public bool Fail,Unmapped,Partial,LostReply,ZeroEmpty,UnknownSubscription;
        public HashSet<long> Omitted=new();
        public Action OnRead;
        public List<string> Commands=new();
        public ProfileMirror.Transport Transport;
        public Cloud(){
            Transport=new ProfileMirror.Transport {
                Token=()=>Task.FromResult("fake-token"),Account=()=>Account,
                Selected=()=>new HashSet<string>{"21"},Select=ids=>{},
                Read=Read,Lookup=(media,id)=>Task.FromResult(id),
                Map=(item,token)=>Task.FromResult(Unmapped?null:Card((long)item["id"],(string)item["media"])),
                Form=(route,body,token)=>{
                    long id=long.Parse(body["item"]);string dest=Dest(long.Parse(body["folder"]));Items[dest].Add(id);Commands.Add("add:"+dest+":"+id);if(LostReply){LostReply=false;throw new Exception("lost_reply_after_success");}return Task.FromResult((200,"{}"));},
                Json=(route,body,token)=>{
                    var value=JObject.FromObject(body);long id=(long)value["item"];string dest=Dest((long)value["folder"]);Items[dest].Remove(id);Commands.Add("remove:"+dest+":"+id);return Task.FromResult((200,"{}"));}
            };
        }
        static string Dest(long folder)=>folder==21?"bookmark:my":folder==22?"bookmark:favorite":"bookmark:later";
        Task<JObject> Read(string token,string route){
            if(Fail)throw new InvalidOperationException("fixture_network_failure");
            var action=OnRead;OnRead=null;action?.Invoke();
            if(route.StartsWith("bookmarks?"))return Task.FromResult(new JObject { ["items"]=new JArray(new JObject{["id"]=21,["title"]="Мои фильмы (Lampa)"},new JObject{["id"]=22,["title"]="Избранное (Lampa)"},new JObject{["id"]=23,["title"]="Позже (Lampa)"}) });
            if(route.StartsWith("items/"))return Task.FromResult(new JObject{["item"]=UnknownSubscription?new JObject():new JObject{["subscribed"]=Items["watching"].Contains(long.Parse(route.Split('/')[1]))}});
            if(route.StartsWith("watching/togglewatchlist")){
                long id=long.Parse(route.Split("id=")[1]);if(!Items["watching"].Add(id))Items["watching"].Remove(id);Commands.Add("toggle:"+id);return Task.FromResult(new JObject{["status"]=200});
            }
            string dest=route.StartsWith("watching/")?"watching":Dest(long.Parse(route.Split('/')[1].Split('?')[0]));
            if(ZeroEmpty&&Items[dest].Count==0)return Task.FromResult(new JObject{["items"]=new JArray(),["pagination"]=new JObject{["current"]=0,["total"]=0}});
            if(Partial&&route.Contains("page=2"))throw new InvalidOperationException("fixture_missing_page");
            return Task.FromResult(new JObject{["items"]=new JArray(Items[dest].Where(id=>dest!="watching"||!Omitted.Contains(id)).Select(id=>new JObject{["id"]=id,["media"]=dest=="watching"?"tv":"movie"})),["pagination"]=new JObject{["current"]=1,["total"]=Partial?2:1}});
        }
    }
    static JObject Card(long id,string media)=>new(){["id"]=id,["media_type"]=media,[media=="tv"?"name":"title"]="Fixture "+id};
    static void Set(string owner,string media,long id,bool on,string collection="my")=>HomeDb.With(c=>{using var tx=c.BeginTransaction();ProfileLibrary.SetInTransaction(c,owner,media,id,on,collection);tx.Commit();});
    static bool Has(string owner,string media,long id,string collection="my")=>HomeDb.With(c=>Profiles.Rows(c,"SELECT 1 FROM memberships WHERE profile_id=@p AND content_id=@k AND collection=@c AND active=1",("@p",owner),("@k",ProfileLibrary.Key(media,id)),("@c",collection)).Count>0);
    static void Due()=>HomeDb.With(c=>Profiles.Exec(c,"UPDATE kp_mirror_state SET retry_at=0"));
    static Task<string> Run(Cloud cloud){Due();return ProfileMirror.RunCore(cloud.Transport);}

    [HttpGet,AllowAnonymous,Route("home/ops/mirror-fixture")]
    public async Task<ActionResult> Check()
    {
        if(!Profiles.IsTest||Profiles.Current?.Admin!=true)return StatusCode(404);
        var tests=new List<object>();
        void Check(string name,bool ok){tests.Add(new{name,passed=ok});if(!ok)throw new Exception(name);}
        const string a="u_mirror_fixture_a",b="u_mirror_fixture_b";
        HomeDb.With(c=>{
            foreach(string id in new[]{a,b})Profiles.Exec(c,"INSERT OR IGNORE INTO user_profiles(id,name,is_child,max_age) VALUES(@id,@id,1,12)",("@id",id));
            // This endpoint is run on a disposable database after the other test suites.
            foreach(string t in new[]{"memberships","kp_mirror_state","bookmarks","hidden","tracked"})Profiles.Exec(c,"DELETE FROM "+t);
            Profiles.Exec(c,"DELETE FROM kv WHERE k LIKE 'mirror_scope_v2:%' OR k LIKE 'mirror_missing:%'");
        });
        try {
            var cloud=new Cloud();await Run(cloud);
            Set(a,"tv",81001,true);await Run(cloud);await Run(cloud);
            Check("first child owner adds shared cloud item once",cloud.Items["watching"].Contains(81001)&&cloud.Commands.Count==1);
            Check("own mirror does not create a primary membership",!Has(Profiles.MainId,"tv",81001));
            Set(b,"tv",81001,true);await Run(cloud);
            Check("second local owner sends no cloud command",cloud.Commands.Count==1&&Has(a,"tv",81001)&&Has(b,"tv",81001));
            Set(a,"tv",81001,false);await Run(cloud);
            Check("removing one of two owners keeps cloud item",cloud.Items["watching"].Contains(81001)&&cloud.Commands.Count==1);
            Set(b,"tv",81001,false);await Run(cloud);await Run(cloud);
            Check("last owner removes cloud item once",!cloud.Items["watching"].Contains(81001)&&cloud.Commands.Count==2);
            cloud.Items["watching"].Add(81002);await Run(cloud);
            Check("external add imports only into primary",Has(Profiles.MainId,"tv",81002)&&!Has(a,"tv",81002)&&!Has(b,"tv",81002));
            cloud.Items["watching"].Add(81001);await Run(cloud);
            Check("external readd of previously removed item imports primary",Has(Profiles.MainId,"tv",81001)&&!Has(a,"tv",81001));
            Set(a,"tv",81002,true);Set(b,"tv",81002,true);await Run(cloud);
            string progress=HomeDb.With(c=>string.Join("|",Profiles.Rows(c,"SELECT profile_id,h,t,d,p,u FROM timeline ORDER BY profile_id,h").Select(r=>string.Join(",",r))));
            cloud.Items["watching"].Remove(81002);await Run(cloud);
            Check("first complete absence preserves local owners",Has(a,"tv",81002)&&Has(b,"tv",81002));
            Check("absence is not overwritten by an automatic readd",!cloud.Items["watching"].Contains(81002));
            cloud.Fail=true;bool failed=false;try{await Run(cloud);}catch{failed=true;}cloud.Fail=false;
            Check("network failure does not delete owners",failed&&Has(a,"tv",81002)&&Has(b,"tv",81002));
            await Run(cloud);
            Check("second complete absence deletes all local owners",!Has(a,"tv",81002)&&!Has(b,"tv",81002)&&!Has(Profiles.MainId,"tv",81002));
            Check("external list removal leaves progress untouched",progress==HomeDb.With(c=>string.Join("|",Profiles.Rows(c,"SELECT profile_id,h,t,d,p,u FROM timeline ORDER BY profile_id,h").Select(r=>string.Join(",",r)))));
            Check("removed series cannot return from old tracked history",HomeDb.With(c=>Profiles.Rows(c,"SELECT 1 FROM hidden WHERE profile_id=@p AND k='w_81002_tv'",("@p",a)).Count>0));
            Set(a,"movie",82001,true);await Run(cloud);await Run(cloud);
            Check("movie owner mirrors to selected bookmark folder",cloud.Items["bookmark:my"].Contains(82001)&&!Has(Profiles.MainId,"movie",82001));
            foreach(string collection in new[]{"favorite","later"}){
                long id=collection=="favorite"?82002:82003;string dest="bookmark:"+collection;
                Set(a,"movie",id,true,collection);Set(b,"movie",id,true,collection);await Run(cloud);await Run(cloud);
                cloud.Items[dest].Remove(id);await Run(cloud);await Run(cloud);
                Check("external "+collection+" removal clears every owner and emits bookmark tombstones",!Has(a,"movie",id,collection)&&!Has(b,"movie",id,collection)&&HomeDb.With(c=>Profiles.Rows(c,"SELECT 1 FROM bookmarks WHERE profile_id=@p AND k=@k AND deleted=1",("@p",a),("@k","movie:"+id)).Count>0));
                cloud.Items[dest].Add(id);await Run(cloud);
                Check("external "+collection+" readd restores primary bookmark only",Has(Profiles.MainId,"movie",id,collection)&&!Has(a,"movie",id,collection)&&HomeDb.With(c=>Profiles.Rows(c,"SELECT 1 FROM bookmarks WHERE profile_id=@p AND k=@k AND deleted=0",("@p",Profiles.MainId),("@k","movie:"+id)).Count>0));
            }
            Set(a,"tv",83001,true);await Run(cloud);await Run(cloud);cloud.Items["watching"].Remove(83001);
            await Run(cloud);cloud.Items["watching"].Add(83001);await Run(cloud);cloud.Items["watching"].Remove(83001);await Run(cloud);
            Check("returning remote presence cancels the first absence probe",Has(a,"tv",83001));
            cloud.Account="new-account";await Run(cloud);await Run(cloud);
            Check("new account establishes baseline without deleting local owners",Has(a,"tv",83001)&&cloud.Items["watching"].Contains(83001));
            Set(a,"tv",83002,true);await Run(cloud);await Run(cloud);cloud.Items["watching"].Remove(83002);cloud.Unmapped=true;await Run(cloud);await Run(cloud);cloud.Unmapped=false;
            Check("unmapped remote items prevent destructive reconciliation",Has(a,"tv",83002));
            Set(a,"tv",83003,true);await Run(cloud);await Run(cloud);cloud.Items["watching"].Remove(83003);await Run(cloud);
            cloud.OnRead=()=>Set(b,"tv",83003,true);await Run(cloud);
            Check("new local owner during snapshot invalidates external delete",Has(a,"tv",83003)&&Has(b,"tv",83003));
            cloud.Partial=true;failed=false;try{await Run(cloud);}catch{failed=true;}cloud.Partial=false;
            Check("incomplete pagination causes no global deletion",failed&&Has(a,"tv",83003));
            Set(a,"movie",84001,true);cloud.LostReply=true;int sends=cloud.Commands.Count;await Run(cloud);await Run(cloud);
            Check("lost success reply is reconciled without duplicate add or primary echo",cloud.Commands.Count==sends+1&&cloud.Items["bookmark:my"].Contains(84001)&&!Has(Profiles.MainId,"movie",84001));
            Set(a,"tv",84002,true);cloud.UnknownSubscription=true;sends=cloud.Commands.Count;failed=false;try{await Run(cloud);}catch{failed=true;}cloud.UnknownSubscription=false;
            Check("missing subscription metadata is not interpreted as false",failed&&cloud.Commands.Count==sends&&!cloud.Items["watching"].Contains(84002));
            await Run(cloud);await Run(cloud);
            cloud.Omitted.Add(84002);sends=cloud.Commands.Count;await Run(cloud);await Run(cloud);
            Check("omitted but still subscribed series is not deleted or retoggled",Has(a,"tv",84002)&&cloud.Commands.Count==sends);
            Set(a,"tv",84002,false);await Run(cloud);await Run(cloud);
            Check("last owner can unsubscribe a series absent from the list",!cloud.Items["watching"].Contains(84002));
            cloud.Items["watching"].Add(84002);await Run(cloud);
            Check("external readd of an omitted series imports primary",Has(Profiles.MainId,"tv",84002));
            Set(Profiles.MainId,"tv",84002,false);Set(a,"tv",84002,true);await Run(cloud);await Run(cloud);
            HomeDb.With(c=>{Profiles.Exec(c,"UPDATE user_profiles SET archived=1 WHERE id=@id",("@id",a));ProfileLibrary.Recompute(c,"tmdb:tv:84002","watching",true);});
            await Run(cloud);
            Check("archived sole owner does not retain a cloud subscription",!cloud.Items["watching"].Contains(84002));
            HomeDb.With(c=>Profiles.Exec(c,"UPDATE user_profiles SET archived=0 WHERE id=@id",("@id",a)));
            foreach(var list in cloud.Items.Values)list.Clear();cloud.ZeroEmpty=true;
            bool emptyOkay=true;try{await Run(cloud);}catch{emptyOkay=false;}
            Check("zero-page empty provider response is a valid complete snapshot",emptyOkay);
            int commands=cloud.Commands.Count;await ProfileMirror.RunCore(cloud.Transport,true);
            Check("dry run issues no remote commands",cloud.Commands.Count==commands);
            return new JsonResult(new{passed=true,checks=tests});
        }catch(Exception e){return new JsonResult(new{passed=false,error=e.ToString(),checks=tests}){StatusCode=500};}
    }
}
