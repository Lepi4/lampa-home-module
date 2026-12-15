import os, requests, uuid, time, json
from pathlib import Path
BASE=os.environ.get("PROFILE_TEST_URL","http://192.168.1.85:9118").rstrip("/")
s=requests.Session();assert s.get(BASE+"/home/profiles",timeout=5).json().get("test_instance") is True,"Refusing production"
results=[]
def req(path,token=None,body=None):
 return s.request("POST" if body is not None else "GET",BASE+path,headers={"X-Home-Session":token} if token else {},json=body,timeout=35)
def check(name,v):
 results.append({"test":name,"passed":bool(v)});Path(__file__).with_suffix(".json").write_text(json.dumps(results,indent=2));print(("PASS " if v else "FAIL ")+name,flush=True);assert v,name
admin=req("/home/admin/login",body={"device":"hist_admin_"+uuid.uuid4().hex[:8],"boot":"history","profile_id":"u_default"}).json()["token"];s.cookies.clear()
tokens=[]
for label in ["A","B"]:
 key="u_hist_"+label+"_"+uuid.uuid4().hex[:6]
 req("/home/admin/profiles",admin,{"id":key,"name":"History test "+label}).raise_for_status()
 tokens.append(req("/home/session/login",body={"profile_id":key,"device":"hist_"+label+uuid.uuid4().hex[:6],"boot":"history"}).json()["token"])
a,b=tokens;seq=0
def event(token,op="progress",manual=False,resume=True):
 global seq
 seq+=1;now=int(time.time()*1000)
 row={"id":"movie-603","h":"98877661","c":"603_movie","t":0 if op=="reset" else 120,"d":3600,"p":0 if op=="reset" else 3.33,"u":now,"event":("manual:" if manual else "")+str(now)+":"+str(seq),"session":"history_test","op":op}
 if resume:row["resume"]={"src":"url","title":"History test","url":"https://example.invalid/file.mp4"}
 r=req("/home/tl/set",token,{"rows":[row]});check("progress accepted "+str(seq),r.status_code==200 and r.json()["results"][0]["status"]=="accepted")
event(a)
r=req("/home/history",a);check("real playback appears",r.status_code==200 and any(x.get("id")==603 for x in r.json()["results"]))
check("B does not receive A history",req("/home/history",b).json()["results"]==[])
check("cards history cache primed",len(req("/kp/cards?mode=history",a).json()["results"])==1)
event(a,"reset",True,False);check("reset retains history",len(req("/home/history",a).json()["results"])==1)
req("/home/history/hide",a,{"card":"603_movie"}).raise_for_status();check("hide removes card",req("/home/history",a).json()["results"]==[])
check("hidden card does not return through cards cache",req("/kp/cards?mode=history",a).json()["results"]==[])
event(a);check("new playback restores hidden card",len(req("/home/history",a).json()["results"])==1)
event(b,"reset",True,False);check("manual actions remain visible to devices",any(r.get("id")=="movie-603" for r in req("/home/tl/all",b).json()["rows"]))
check("manual action does not create history",req("/home/history",b).json()["results"]==[])
event(b);before=req("/home/tl/all",a).json()["rows"]
req("/home/history/clear",a,{}).raise_for_status();check("clear affects only current history",req("/home/history",a).json()["results"]==[] and len(req("/home/history",b).json()["results"])==1)
check("clear preserves progress",req("/home/tl/all",a).json()["rows"]==before)
