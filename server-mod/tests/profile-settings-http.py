"""Contract checks for the two final interrupted fixes; test instance only."""
import json,os,time,uuid
from pathlib import Path
import requests
base=os.environ['PROFILE_TEST_URL'].rstrip('/')
s=requests.Session();s.trust_env=False
assert s.get(base+'/home/profiles',timeout=10).json()['test_instance'] is True
results=[];tag=uuid.uuid4().hex[:8]
def req(path,token=None,body=None):
    return s.request('POST' if body is not None else 'GET',base+path,json=body,headers={'X-Home-Session':token} if token else {},timeout=15)
def check(name,condition):
    results.append({'test':name,'passed':bool(condition)})
    Path(__file__).with_suffix('.json').write_text(json.dumps(results,indent=2))
    assert condition,name
    print('PASS',name,flush=True)
admin=req('/home/admin/login',body={'device':'settings_admin_'+tag,'boot':tag}).json()['token'];s.cookies.clear()
adult='u_settings_'+tag;child='u_settings_child_'+tag
for key,is_child in [(adult,False),(child,True)]:
    req('/home/admin/profiles',admin,{'id':key,'name':key,'is_child':is_child,'max_age':12 if is_child else 18}).raise_for_status()
device='own_'+tag
a=req('/home/session/login',body={'profile_id':adult,'device':device,'boot':tag}).json()['token'];s.cookies.clear()
c=req('/home/session/login',body={'profile_id':child,'device':device+'_child','boot':tag}).json()['token'];s.cookies.clear()
r=req('/home/profiles/me/settings',a,{'torrent_auto':True,'torrent_max_height':1080,'torrent_allow_hevc':'only'})
check('adult can enable auto torrents with codec preferences',r.status_code==200 and r.json()['settings']['torrent_auto'] is True and r.json()['settings']['torrent_allow_hevc']=='only')
r=req('/home/profiles/me/settings',a,{'torrent_min_seeds':7})
check('partial preference update retains other torrent settings',r.status_code==200 and r.json()['settings']['torrent_auto'] is True and r.json()['settings']['torrent_min_seeds']==7)
before=req('/home/profiles/me/settings',c).json()['settings']
check('child cannot change own auto torrent settings',req('/home/profiles/me/settings',c,{'torrent_auto':True}).status_code==403)
check('rejected child update preserves all preferences',req('/home/profiles/me/settings',c).json()['settings']==before)
check('adult can update settings of its own device',req('/home/dev/set?dev='+device+'&k=mc_info&v=1',a).status_code==200)
check('adult cannot update another device',req('/home/dev/set?dev=other_'+tag+'&k=mc_info&v=1',a).status_code==403)
check('child cannot update another device',req('/home/dev/set?dev='+device+'&k=mc_info&v=0',c).status_code==403)
check('child can update presentation settings of its own device',req('/home/dev/set?dev='+device+'_child&k=mc_info&v=1',c).status_code==200)
check('nonadmin cannot override device default viewer',req('/home/dev/set?dev='+device+'&k=viewer&v=u_default',a).status_code==403)
check('admin can update another device',req('/home/dev/set?dev='+device+'&k=mc_info&v=0',admin).status_code==200)
