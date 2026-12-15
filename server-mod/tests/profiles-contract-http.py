import os
import requests,json,time,uuid
from pathlib import Path
BASE=os.environ.get('PROFILE_TEST_URL','http://192.168.1.85:9118').rstrip('/');s=requests.Session();s.trust_env=False;results=[]
assert requests.get(BASE+'/home/profiles',timeout=10).json().get('test_instance') is True, 'Refusing mutations outside HOME_PROFILE_TEST=1'

def check(name,value):
 results.append({'test':name,'passed':bool(value)});Path(__file__).with_suffix('.json').write_text(json.dumps(results,indent=2));print(('PASS ' if value else 'FAIL ')+name,flush=True);assert value,name
def req(path,token=None,body=None,method=None,headers=None):
 h={'X-Home-Session':token} if token else {};h.update(headers or {});r=s.request(method or ('POST' if body is not None else 'GET'),BASE+path,json=body,headers=h,timeout=45);return r
suffix=uuid.uuid4().hex[:10]
def boot():return req('/home/session/bootstrap',body={'device':'ext_'+uuid.uuid4().hex,'boot':suffix}).json()['token']
admin=req('/home/admin/login',body={'profile_id':'u_default','device':'ext_admin_'+suffix,'boot':suffix}).json()['token']
s.cookies.clear()
a=boot();a=req('/home/session/switch',a,{'profile_id':'u_test_a'}).json()['token']
identity='tv-99910001-s1e1';card='99910001_tv';h='99110001';now=int(time.time()*1000)
grant=req('/home/play/grant',a,{'card':card,'identities':[identity]}).json()['grant']
b=req('/home/session/switch',a,{'profile_id':'u_test_b'}).json()['token']
check('switch revokes previous viewing session',req('/home/tl/all',a).status_code==401)
row={'id':identity,'c':card,'h':h,'t':720,'d':2400,'p':30,'u':now,'event':str(now)+':1','session':str(now),'op':'progress'}
def granted(r):return req('/home/tl/set',body={'rows':[r]},headers={'X-Home-Progress':grant})
r=granted(row);check('old playback grant delivers after profile switch',r.status_code==200 and r.json()['results'][0]['status']=='accepted')
check('grant cannot read history',req('/home/tl/all',headers={'X-Home-Progress':grant}).status_code==401)
check('grant cannot reset history',granted(dict(row,op='reset',event=str(now)+':2')).status_code==403)
check('grant cannot report another episode',granted(dict(row,id='tv-99910001-s1e2')).status_code==403)
check('grant cannot retarget the card',granted(dict(row,c='99910002_tv')).status_code==403)
check('B does not receive A delayed progress',not any(x.get('id')==identity for x in req('/home/tl/all',b).json()['rows']))
a=req('/home/session/switch',b,{'profile_id':'u_test_a'}).json()['token']
check('A receives own delayed progress',any(x.get('id')==identity and x.get('t')==720 for x in req('/home/tl/all',a).json()['rows']))
req('/home/view/preferences?card=ext_pref',a,{'source':'torrent','voice':'A','text_enabled':True})
req('/home/view/preferences?card=ext_pref',a,{'quality_height':720})
p=req('/home/view/preferences?card=ext_pref',a).json()['preferences']
check('preference patches preserve source and subtitles',p.get('voice')=='A' and p.get('text_enabled') and p.get('quality_height')==720)
check('B source/subtitle settings remain isolated',req('/home/view/preferences?card=ext_pref',b).status_code==401)
check('manual anime override is shared',req('/home/content-kind?media=tv&id=235930',a).json()['kind']=='anime_series')
check('profile web panel is available',req('/profiles').status_code==200)
child=req('/home/session/switch',a,{'profile_id':'u_test_child'}).json()['token']
check('child cannot call unfiltered TMDB route',req('/tmdb/api/3/movie/603',child).status_code==403)
check('child cannot alter shared server settings',req('/home/dev/set?dev=ext&k=mc_auto&v=1',child).status_code==403)
check('child cannot alter shared cloud history',req('/kp/api/watching/toggle?id=1&video=1',child).status_code==403)
check('child cannot enable own auto torrent option',req('/home/profiles/me/settings',child,{'torrent_auto':True}).status_code==403)
check('child unknown movie requires metadata/exception',req('/home/play/authorize',child,{'card':'99990000_tv'}).status_code==403)
req('/home/admin/profile-rules?profile_id=u_test_child',admin,{'kind':'content','subject':'tmdb:tv:99990000','decision':'allow'})
check('parental content exception permits playback',req('/home/play/authorize',child,{'card':'99990000_tv'}).status_code==200)
req('/home/admin/profile-rules?profile_id=u_test_child',admin,{'kind':'content','subject':'tmdb:tv:99990000','decision':'deny'})
check('parental deny immediately overrides previous permit',req('/home/play/authorize',child,{'card':'99990000_tv'}).status_code==403)
req('/home/admin/profile-rules?profile_id=u_test_child',admin,{'kind':'content','subject':'tmdb:tv:99990000','decision':'inherit'})
req('/home/admin/profile-rows?profile_id=u_test_child',admin,{'rows':[{'id':'new_movie','enabled':False,'order':0}]})
config=req('/home/shell/config',child).json();check('server omits disabled row',not any(x['id']=='new_movie' for x in config['rows']))
check('hidden row remains editable',any(x['id']=='new_movie' for x in config['all_rows']))
print('Extended profile tests passed; no production/cloud mutations.',flush=True)
