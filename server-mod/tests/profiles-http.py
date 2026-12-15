import os
import requests,time,json
from pathlib import Path
BASE=os.environ.get('PROFILE_TEST_URL','http://192.168.1.85:9118').rstrip('/')
s=requests.Session();s.headers['User-Agent']='McShell profile regression'
results=[]
assert requests.get(BASE+'/home/profiles',timeout=10).json().get('test_instance') is True, 'Refusing mutations outside HOME_PROFILE_TEST=1'

def req(method,path,token=None,body=None):
 r=s.request(method,BASE+path,headers={'X-Home-Session':token} if token else {},json=body,timeout=15)
 if r.status_code>=400:raise AssertionError((path,r.status_code,r.text[:600]))
 return r.json()
def check(name,ok):
 results.append({'test':name,'passed':bool(ok)});Path(__file__).with_suffix('.json').write_text(json.dumps(results,indent=2));assert ok,name;print('PASS',name,flush=True)
check('unauthenticated timeline denied',s.get(BASE+'/home/tl/all',timeout=10).status_code==401)
admin=req('POST','/home/admin/login',body={'device':'profile_regression','boot':'regression_admin'})['token']
users=[]
for uid in ['u_test_a','u_test_b']:
 req('POST','/home/admin/profiles',admin,{'id':uid,'name':uid,'settings':{'torrent_auto':False}})
 token=req('POST','/home/session/switch',admin,{'profile_id':uid})['token']
 users.append(token)
 admin=req('POST','/home/admin/login',body={'device':'profile_admin_'+uid,'boot':'regression_admin'})['token']
a,b=users
now=int(time.time()*1000)
def send(token,t,seq=1,op='progress'):
 row={'h':'1977331901','id':'tv-235930-s1e3','c':'235930_tv','t':t,'d':2400,'p':t/24,'u':now+seq,'event':str(now)+':'+str(seq),'op':op}
 if op=='progress':row['resume']={'src':'torrent' if token==a else 'kinopub','url':'https://example.invalid/'+('a' if token==a else 'b')+'.mp4','title':'Isolated series fixture'}
 return req('POST','/home/tl/set',token,{'rows':[row]})
check('A timeline accepted',send(a,600)['merged']==1)
check('B same hash accepted independently',send(b,1800)['merged']==1)
def row(token):return next(x for x in req('GET','/home/tl/all',token)['rows'] if x['h']=='1977331901')
check('A reads own 600 seconds',row(a)['t']==600)
check('B reads own 1800 seconds',row(b)['t']==1800)
def resume(token):return req('GET','/home/lastplay/get?card=235930_tv',token)
check('same episode resume has A position and source',resume(a).get('pos')==600 and resume(a).get('src')=='torrent')
check('same episode resume has B position and source',resume(b).get('pos')==1800 and resume(b).get('src')=='kinopub')
check('resume URLs remain separate per profile',resume(a).get('url')!=resume(b).get('url'))
check('A reset accepted',send(a,0,2,'reset')['merged']==1)
check('B unaffected by A reset',row(b)['t']==1800)
check('A reset removes only A continuation',not resume(a) and resume(b).get('pos')==1800)
for tok,src,voice in [(a,'torrent','Voice A'),(b,'kinopub','Voice B')]:
 req('POST','/home/view/preferences?card=235930_tv',tok,{'source':src,'voice':voice})
check('independent source preferences',req('GET','/home/view/preferences?card=235930_tv',a)['preferences']['source']=='torrent' and req('GET','/home/view/preferences?card=235930_tv',b)['preferences']['source']=='kinopub')
req('POST','/home/profiles/me/rows',a,{'rows':[{'id':'watching','enabled':False,'order':10}]})
check('row hidden in A',req('GET','/home/profiles/me/rows',a)['rows'][0]['enabled']==False)
check('B row preferences unchanged',req('GET','/home/profiles/me/rows',b)['rows']==[])
Path(__file__).with_suffix('.json').write_text(json.dumps(results,indent=2))

# Same episode through another source hash must update one personal identity and echo incoming ACK.
r=req('POST','/home/tl/set',a,{'rows':[{'h':'1977331999','id':'tv-235930-s1e3','c':'235930_tv','t':900,'d':2400,'p':37.5,'u':now+4,'event':str(now)+':4','op':'progress'}]})
check('canonical episode accepts second source hash',r['results'][0]['h']=='1977331999' and r['merged']==1)
check('source change retains A identity progress',row(a)['t']==900)
check('source change still isolated from B',row(b)['t']==1800)
check('A can complete the shared episode',send(a,2400,6,'completed')['merged']==1 and row(a)['op']=='completed')
check('A completion does not complete B episode',row(b)['t']==1800 and row(b)['op']=='progress')
check('cursor epoch differs per profile',req('GET','/home/tl/all',a)['epoch']!=req('GET','/home/tl/all',b)['epoch'])
# Cloud state only; test instance cannot write the real provider.
item=987654321
for tok in [a,b]:req('GET','/kp/watchlist/toggle?type=tv&tmdb='+str(item)+'&on=1',tok)
def desired():
 return next(x['desired'] for x in req('GET','/home/admin/mirror',admin)['states'] if x['content_id']=='tmdb:tv:'+str(item))
check('secondary owners request a shared cloud subscription',desired()==True)
req('GET','/kp/watchlist/toggle?type=tv&tmdb='+str(item)+'&on=1',admin)
check('primary owner enables the desired cloud subscription',desired()==True)
req('GET','/kp/watchlist/toggle?type=tv&tmdb='+str(item)+'&on=0',a)
check('removing first owner keeps cloud subscription',desired()==True)
check('removing first owner does not remove B',req('GET','/kp/watchlist/state?type=tv&tmdb='+str(item),b)['on']==True)
req('GET','/kp/watchlist/toggle?type=tv&tmdb='+str(item)+'&on=0',b)
check('removing secondary owners preserves the primary subscription',desired()==True)
req('GET','/kp/watchlist/toggle?type=tv&tmdb='+str(item)+'&on=0',admin)
check('removing primary owner clears desired cloud subscription',desired()==False)
# Protected adult and optional PIN; default cold start.
req('POST','/home/admin/profiles',admin,{'id':'u_test_pin','name':'PIN adult','pin':'1234'})
req('POST','/home/admin/profiles',admin,{'id':'u_test_child','name':'Child','is_child':True,'max_age':13})
child=req('POST','/home/session/bootstrap',body={'device':'pin_child_device','boot':'pin_child_boot'})['token']
child=req('POST','/home/session/switch',child,{'profile_id':'u_test_child'})['token']
check('child cannot enter protected adult without PIN',s.post(BASE+'/home/session/switch',headers={'X-Home-Session':child},json={'profile_id':'u_test_pin'},timeout=10).status_code==403)
adult=req('POST','/home/session/switch',child,{'profile_id':'u_test_pin','pin':'1234'})['token']
check('correct PIN enters protected adult',req('GET','/home/session',adult)['profile']['id']=='u_test_pin')
child=req('POST','/home/session/switch',adult,{'profile_id':'u_test_child'})['token']
check('adult to child needs no PIN',req('GET','/home/session',child)['profile']['is_child']==True)
check('child cannot access admin settings',s.get(BASE+'/home/admin/profiles',headers={'X-Home-Session':child},timeout=10).status_code==403)
req('POST','/home/admin/default-profile',admin,{'profile_id':'u_test_child'})
try:
 fresh=req('POST','/home/session/bootstrap',body={'device':'cold_start_test','boot':'cold_boot_2'})
 check('cold boot selects configured default',fresh['profile']['id']=='u_test_child')
finally:req('POST','/home/admin/default-profile',admin,{'profile_id':'u_default'})
Path(__file__).with_suffix('.json').write_text(json.dumps(results,indent=2))
