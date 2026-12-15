using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace HomeMedia;

public class ProgressResolveController : BaseController
{
    static ActionResult J(object data,int code=200) => new ContentResult {
        Content=JsonConvert.SerializeObject(data),ContentType="application/json; charset=utf-8",StatusCode=code
    };

    [HttpPost,AllowAnonymous,Route("home/tl/resolve")]
    public async Task<ActionResult> Resolve()
    {
        if(Profiles.Enabled && Profiles.Current==null) return J(new {error="session_required"},401);
        using var reader=new StreamReader(Request.Body);
        char[] buffer=new char[2049]; int count=0;
        while(count<buffer.Length) {int got=await reader.ReadAsync(buffer,count,buffer.Length-count);if(got==0)break;count+=got;}
        if(count>2048)return J(new {error="payload_too_large"},413);
        JObject b;
        try { b=JObject.Parse(new string(buffer,0,count)); } catch(JsonException){return J(new {error="bad_json"},400);}
        string id=b["id"]?.Type==JTokenType.String?(string)b["id"]:null;
        string hash=b["h"]?.Type==JTokenType.String?(string)b["h"]:null;
        string card=b["c"]?.Type==JTokenType.String?(string)b["c"]:null;
        if(!Regex.IsMatch(hash??"",@"^-?[0-9]{1,15}$") || hash=="0" || !Regex.IsMatch(card??"",@"^[0-9]{1,12}_(tv|movie)$")) return J(new {error="bad_target"},400);
        if(TlV2.CardFromIdentity(id)!=card && id!="tl-"+hash) return J(new {error="identity_card_mismatch"},400);
        return HomeDb.With(c => {
            var row=TlV2.Resolve(c,id,hash,card);
            return J(new {profile_id=Profiles.CurrentId,now=HomeDb.Now(),epoch=TlV2.Epoch,row=row==null?null:TlV2.ToWire(row)});
        });
    }

    [HttpPost, AllowAnonymous, Route("home/tl/movie/reset")]
    public ActionResult ResetMovie(long tmdb, string hash)
    {
        if (Profiles.Current == null) return J(new { error = "session_required" }, 401);
        if (tmdb is < 1 or > 999999999999 || !Regex.IsMatch(hash ?? "", @"\A-?[0-9]{1,15}\z") || hash == "0")
            return J(new { error = "bad_target" }, 400);
        string id = "movie-" + tmdb, card = tmdb + "_movie";
        string ev = "manual:movie-reset:" + Guid.NewGuid().ToString("N");
        var result = HomeDb.With(c =>
        {
            long now = HomeDb.Now();
            var rows = TlV2.MovieRows(c, id, card);
            var primary = rows.FirstOrDefault(r => r.Id == id);
            var display = TlV2.Get(c, hash);
            bool displayBelongs = display == null || rows.Any(r => r.H == display.H)
                || (display.Id == null && display.C == "");

            var batch = new JArray();
            if (displayBelongs && display != null && rows.All(r => r.H != display.H))
                rows.Add(display);
            if (rows.Any(r => r.U > now))
                return J(new { error = "newer_progress" }, 409);
            string primaryHash = primary?.H ?? (displayBelongs && display?.Id == null ? display?.H ?? hash : KpBridge.LampaHash(id));
            if (primaryHash == "0" || (primary == null && primaryHash != hash && TlV2.Get(c, primaryHash) != null && primaryHash != display?.H))
                return J(new { error = "hash_conflict" }, 409);
            foreach (var row in rows.Where(r => r.H != primaryHash))
                batch.Add(MovieResetRow(row.H, row.Id, card, now, ev));
            // With a canonical row, register an unused display hash as its alias in the same commit.
            string inputHash = primary != null && display == null ? hash : primaryHash;
            batch.Add(MovieResetRow(inputHash, id, card, now, ev));
            long rev = TlV2.MaxS(c);
            using var tx = c.BeginTransaction();
            foreach (var item in batch.OfType<JObject>())
            {
                var row = TlV2.Parse(item, out _);
                if (row == null || TlV2.Apply(c, row, ref rev, accepted => TlV2.InTx(c, accepted)).Status != "accepted")
                    return J(new { error = "reset_conflict" }, 409);
                if (row.Id == id) LastPlayStore.ResetMovieAccepted(row);
            }
            tx.Commit();
            var aliases = HomeDb.Query(c, "SELECT hash FROM progress_aliases WHERE profile_id=@profile AND id=@id", ("@id", id));
            var hashes = rows.Select(r => r.H).Append(primaryHash).Concat(aliases.Select(a => (string)a[0]));
            if (displayBelongs) hashes = hashes.Append(hash);
            return J(new { profile_id = Profiles.CurrentId, updated = now, hashes = hashes.Distinct().ToArray() });
        });
        TlV2.FlushJournal();
        return result;
    }

    static JObject MovieResetRow(string hash, string id, string card, long now, string ev) => new JObject
    {
        ["h"] = hash, ["id"] = id, ["c"] = card, ["u"] = now, ["event"] = ev, ["op"] = "reset"
    };
}
