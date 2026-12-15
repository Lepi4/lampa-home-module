using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
namespace HomeMedia;
public static class ProfileAvailability
{
    // watch.kino HistorySyncWorker: the periodic job is 10 hours. It reads the watching
    // list once (movies page 1 and serials page 1) and refreshes item details only for
    // up to six titles whose local copy is older than 10 hours, with 5 seconds between them.
    static readonly TimeSpan Period=TimeSpan.FromHours(10);
    const int DetailCap=6;
    static readonly ConcurrentDictionary<string,(DateTime at,Dictionary<long,HashSet<(int,int)>> map)> snap=new();
    static readonly ConcurrentDictionary<string,DateTime> detailAt=new();
    static readonly ConcurrentDictionary<string,Lazy<Task>> lists=new();
    static readonly ConcurrentDictionary<string,(DateTime at,HashSet<(int,int)> set)> cache=new();
    static readonly SemaphoreSlim gate=new(6);
    static readonly ConcurrentDictionary<string,Lazy<Task<HashSet<(int,int)>>>> pending=new();
    public static async Task<HashSet<(int,int)>> Available(long kp,string token,string account)
    {
        string key=account+":"+kp;
        if(cache.TryGetValue(key,out var hit)&&DateTime.UtcNow-hit.at<Period)return hit.set;
        var work=pending.GetOrAdd(key,_=>new Lazy<Task<HashSet<(int,int)>>>(()=>Fetch(kp,token,account)));
        try{return await work.Value;}
        finally{if(pending.TryGetValue(key,out var current)&&ReferenceEquals(current,work))pending.TryRemove(key,out _);}
    }
    static async Task<HashSet<(int,int)>> Fetch(long kp,string token,string account)
    {
        string key=account+":"+kp;if(cache.TryGetValue(key,out var old)&&DateTime.UtcNow-old.at<Period)return old.set;
        await gate.WaitAsync();try{
            if(cache.TryGetValue(key,out old)&&DateTime.UtcNow-old.at<Period)return old.set;
            var(code,body)=await KpStore.Send(HttpMethod.Get,KpStore.Api+"/v1/items/"+kp,token);if(code!=200)return cache.TryGetValue(key,out old)?old.set:null;
            var set=Episodes(JObject.Parse(body)["item"] as JObject);
            cache[key]=(DateTime.UtcNow,set);return set;
        }catch{return cache.TryGetValue(key,out old)?old.set:null;}finally{gate.Release();}
    }
    static HashSet<(int,int)> Episodes(JObject item)
    {
        var set=new HashSet<(int,int)>();
        foreach(var season in (item?["seasons"] as JArray??new JArray()).Children<JObject>())foreach(var ep in (season["episodes"] as JArray??new JArray()).Children<JObject>()){
            if(ep["files"] is JArray files&&files.Count==0)continue;
            int s=(int?)season["number"]??0,e=(int?)ep["number"]??0;if(s>0&&e>0)set.Add((s,e));
        }
        return set;
    }
    static bool Fresh(string account,long kp)=>detailAt.TryGetValue(account+":"+kp,out var at)&&DateTime.UtcNow-at<Period;
    static async Task EnsureList(string token,string account,IReadOnlyList<long> prefer)
    {
        if(snap.TryGetValue(account,out var hit)&&DateTime.UtcNow-hit.at<Period)return;
        var work=lists.GetOrAdd(account,_=>new Lazy<Task>(()=>LoadList(token,account)));
        try{await work.Value;}
        finally{if(lists.TryGetValue(account,out var current)&&ReferenceEquals(current,work))lists.TryRemove(account,out _);}
    }
    static Task LoadList(string token,string account)=>ReadWatching(token,account,true);
    // Открытие «Я смотрю» и свайп: первая страница фильмов и первая страница сериалов.
    // Фоновый проход раз в 10 часов добавляет не больше шести устаревших карточек, с паузой 5 секунд.
    public static Task History(string token,string account,bool details)=>ReadWatching(token,account,details);
    static async Task ReadWatching(string token,string account,bool details)
    {
        var map=snap.TryGetValue(account,out var old)?new Dictionary<long,HashSet<(int,int)>>(old.map):new Dictionary<long,HashSet<(int,int)>>();
        var listed=new List<long>();
        bool ok=false;
        foreach(var kind in new[]{"movies","serials"})
        {
            try
            {
                var(code,body)=await KpStore.Send(HttpMethod.Get,KpStore.Api+"/v1/watching/"+kind+"?page=1",token);
                if(code!=200)continue;
                ok=true;
                var doc=JObject.Parse(body);
                var items=doc["items"] as JArray??new JArray();
                foreach(var it in items.Children<JObject>())
                {
                    long kp=(long?)it["id"]??0;if(kp<=0)continue;
                    listed.Add(kp);
                    if(it["seasons"] is JArray){map[kp]=Episodes(it);detailAt[account+":"+kp]=DateTime.UtcNow;}
                }
            }
            catch{}
        }
        if(!ok)return;
        snap[account]=(DateTime.UtcNow,map);
        string sig=string.Join(",",listed.Distinct().OrderBy(x=>x));
        if(HomeDb.Get("kp_watch_sig:"+account)!=sig){HomeDb.Set("kp_watch_sig:"+account,sig);KpBridge.TouchLists();}
        if(!details)return;
        var stale=listed.Distinct().Where(kp=>!Fresh(account,kp)).Take(DetailCap).ToList();
        if(stale.Count>0)await FillDetails(token,account,stale);
    }
    static async Task FillDetails(string token,string account,List<long> ids)
    {
        for(int i=0;i<ids.Count;i++)
        {
            if(i>0)await Task.Delay(TimeSpan.FromSeconds(5));
            long kp=ids[i];
            try
            {
                var(code,body)=await KpStore.Send(HttpMethod.Get,KpStore.Api+"/v1/items/"+kp,token);
                if(code!=200)continue;
                var set=Episodes(JObject.Parse(body)["item"] as JObject);
                detailAt[account+":"+kp]=DateTime.UtcNow;
                snap.AddOrUpdate(account,_=>(DateTime.UtcNow,new Dictionary<long,HashSet<(int,int)>>{{kp,set}}),(_,cur)=>{
                    var next=new Dictionary<long,HashSet<(int,int)>>(cur.map);next[kp]=set;return (cur.at,next);
                });
            }
            catch{}
        }
    }
    static void Apply(JArray cards,string account,Dictionary<long,HashSet<(int,int)>> map,Dictionary<long,HashSet<(int,int)>> watched)
    {
        foreach(var card in cards.Children<JObject>().Where(c=>CardKind.Media(c)=="tv")){
            card.Remove("kp_new");
            long id=long.TryParse(card["id"]?.ToString(),out long tid)?tid:0,kp=(long?)card["kp_id"]??KpMap.CachedKp("tv",id);
            if(kp<=0||!map.TryGetValue(kp,out var set))continue;
            watched.TryGetValue(id,out var seen);
            card["kp_new"]=set.Count(x=>seen==null||!seen.Contains(x));
        }
    }
    public static async Task EnrichCached(JArray cards,string account)
    {
        if(!Profiles.Enabled||!snap.TryGetValue(account,out var hit)){
            if(Profiles.Enabled)foreach(var card in cards.Children<JObject>().Where(c=>CardKind.Media(c)=="tv"))card.Remove("kp_new");
            return;
        }
        var watched=await KpUnified.WatchedSets();
        Apply(cards,account,hit.map,watched);
        foreach(var card in cards.Children<JObject>().Where(c=>c["kp_new"]!=null))
        {
            long id=long.TryParse(card["id"]?.ToString(),out long tid)?tid:0,kp=(long?)card["kp_id"]??KpMap.CachedKp("tv",id);
            if(kp<=0||!hit.map.TryGetValue(kp,out var set))continue;
            watched.TryGetValue(id,out var seen);
            await SuppressSubtitlesOnlyNew(card,set,seen);
        }
    }
    public static async Task Enrich(JArray cards,string token,string account)
    {
        if(!Profiles.Enabled||string.IsNullOrEmpty(token))return;
        var prefer=cards.Children<JObject>().Where(c=>CardKind.Media(c)=="tv").Select(c=>{
            long id=long.TryParse(c["id"]?.ToString(),out long tid)?tid:0;return (long?)c["kp_id"]??KpMap.CachedKp("tv",id);
        }).Where(kp=>kp>0).Distinct().ToList();
        await EnsureList(token,account,prefer);
        if(!snap.TryGetValue(account,out var hit))return;
        var watched=await KpUnified.WatchedSets();
        Apply(cards,account,hit.map,watched);
        foreach(var card in cards.Children<JObject>().Where(c=>c["kp_new"]!=null))
        {
            long id=long.TryParse(card["id"]?.ToString(),out long tid)?tid:0,kp=(long?)card["kp_id"]??KpMap.CachedKp("tv",id);
            if(!hit.map.TryGetValue(kp,out var set))continue;
            watched.TryGetValue(id,out var seen);
            await SuppressSubtitlesOnlyNew(card,set,seen);
        }
    }

    // If the newest unseen episode exists only as СТ/Sub, do not trigger «новая серия»
    // in watching/watching_anime/watching_cartoons. Unknown source => keep the badge.
    static async Task SuppressSubtitlesOnlyNew(JObject card,HashSet<(int,int)> available,HashSet<(int,int)> seen)
    {
        if(ReleasePolicy.AllowSubtitlesOnly)return;
        var unseen=available.Where(e=>seen==null||!seen.Contains(e)).ToList();
        if(unseen.Count==0){card["kp_new"]=0;return;}
        long id=long.TryParse(card["id"]?.ToString(),out long tid)?tid:0;
        string title=(string)(card["original_name"]??card["name"])??"";
        int eligible=0;
        bool trustKinopub=ReleasePolicy.TrustKinopubAudio;
        foreach(var ep in unseen){
            // available — это файлы KinoPub; для него не спрашиваем торрент-индекс.
            if(trustKinopub){eligible++;continue;}
            bool? ru=ReleasePolicy.EpisodeRu("tv",id,ep.Item1,ep.Item2);
            if(ru==null){_=ReleaseIndexer.Ensure("tv",id,title);eligible++;continue;}
            if(ru!=false)eligible++;
        }
        card["kp_new"]=eligible;
    }
}
