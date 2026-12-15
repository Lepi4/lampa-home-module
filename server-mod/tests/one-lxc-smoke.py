"""Reversible tests on the EMPTY, test-marked one-LXC candidate only."""
import argparse,json,time,uuid,requests
from pathlib import Path
p=argparse.ArgumentParser();p.add_argument('--url',required=True);p.add_argument('--results',required=True);a=p.parse_args()
base=a.url.rstrip('/');s=requests.Session();results=[]
for _ in range(30):
 try:
  if s.get(base+'/home/health',timeout=2).json().get('ok'):break
 except Exception:pass
 time.sleep(1)
assert s.get(base+'/home/profiles',timeout=10).json().get('test_instance') is True,'Refusing production'
def check(name,ok):
 results.append({'test':name,'passed':bool(ok)});Path(a.results).write_text(json.dumps(results,indent=2),encoding='utf-8');print(('PASS ' if ok else 'FAIL ')+name,flush=True);assert ok,name
for path in ['/lampa-main/app.min.js','/lampa-main/vender/jquery/jquery.js','/lampa-main/css/app.css']:
 r=s.get(base+path,timeout=10);check('web asset '+path,r.status_code==200 and len(r.content)>1000)
r=s.post(base+'/home/admin/login',json={'profile_id':'u_default','device':'one_lxc_smoke','boot':'test'},timeout=10);s.headers['X-Home-Session']=r.json()['token'];s.cookies.clear()
now=int(time.time()*1000)
row={'id':'movie-603','h':'771604631','c':'603_movie','t':120,'d':3600,'p':3.33,'u':now,'event':str(now)+':1','session':str(now),'op':'progress','resume':{'src':'url','title':'Test','url':base+'/test.mp4'}}
r=s.post(base+'/home/tl/set',json={'rows':[row]},timeout=10);check('new clean database accepts playback',r.status_code==200 and r.json()['results'][0]['status']=='accepted')
r=s.get(base+'/kp/cards?mode=continue&fresh=1',timeout=30);check('continue uses isolated timeline on clean DB',r.status_code==200 and any(x['id']==603 for x in r.json()['results']))
r=s.get(base+'/home/history',timeout=30);check('playback creates history',any(x['id']==603 for x in r.json()['results']))
s.post(base+'/home/history/clear',json={},timeout=10).raise_for_status();check('history clear works',s.get(base+'/home/history',timeout=30).json()['results']==[])
check('history clear keeps progress',any(x['id']=='movie-603' and x['t']==120 for x in s.get(base+'/home/tl/all',timeout=10).json()['rows']))
r=s.get(base+'/home/admin/services',timeout=10).json();check('all six managed components installed and active',r.get('worker_online') and len(r.get('services',[]))==6 and all(x['installed'] and x['active'] for x in r['services']))
def job(action):
 r=s.post(base+'/home/admin/services/job',json={'component':'channel-manager','action':action},timeout=10);check('queue CM '+action,r.status_code==202);ident=r.json()['id']
 for _ in range(35):
  state=s.get(base+'/home/admin/services',timeout=10).json();done=next((j for j in state['jobs'] if j['id']==ident),None)
  target=next(x for x in state['services'] if x['id']=='channel-manager')
  if done and (not done.get('ok') or target['active']==(action=='start')):break
  time.sleep(1)
 check('execute CM '+action,done and done.get('ok'))
 return state
try:
 state=job('stop');check('only selected service stopped',not next(x['active'] for x in state['services'] if x['id']=='channel-manager') and all(x['active'] for x in state['services'] if x['id'] in ('lampac','torserver','tvheadend')))
finally:
 state=s.get(base+'/home/admin/services',timeout=10).json()
 if not next(x['active'] for x in state['services'] if x['id']=='channel-manager'):job('start')
check('CM restored',next(x['active'] for x in s.get(base+'/home/admin/services').json()['services'] if x['id']=='channel-manager'))
