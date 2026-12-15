"""Panel policy endpoints against an isolated HOME_PROFILE_TEST process only."""
import json, os, pathlib, time, uuid
import requests
base=os.environ['PROFILE_TEST_URL'];s=requests.Session();s.trust_env=False
assert s.get(base+'/home/profiles',timeout=10).json().get('test_instance') is True
root=pathlib.Path.cwd()/'database/service-control';root.mkdir(parents=True,exist_ok=True)
services=[{'id':'lampac','actions':['check','prepare'],'automation_available':True},{'id':'parsers','actions':['check'],'automation_available':False},{'id':'tvheadend','actions':['check'],'automation_available':False}]
(root/'state.json').write_text(json.dumps({'at':int(time.time()*1000),'services':services}))
token=s.post(base+'/home/admin/login',json={'device':'policy_'+uuid.uuid4().hex,'boot':'policy'},timeout=10).json()['token'];s.cookies.clear();s.headers['X-Home-Session']=token
def check(name,passed):
 assert passed,name
 print('PASS '+name,flush=True)
for mode in ['check','prepare','off']:
 r=s.post(base+'/home/admin/services/automation',json={'component':'lampac','mode':mode},timeout=10)
 check('admin saves automation '+mode,r.status_code==200 and json.loads((root/'automation.json').read_text())['lampac']==mode)
check('auto apply is rejected',s.post(base+'/home/admin/services/automation',json={'component':'lampac','mode':'update'},timeout=10).status_code==400)
for component in ['tvheadend','parsers']:
 check(component+' automation is unavailable',s.post(base+'/home/admin/services/automation',json={'component':component,'mode':'prepare'},timeout=10).status_code==409)
 check(component+' independent update is rejected',s.post(base+'/home/admin/services/job',json={'component':component,'action':'update'},timeout=10).status_code==409)
check('Tvheadend packages are rejected',s.post(base+'/home/admin/services/package?component=tvheadend',data=b'test',timeout=10).status_code==400)
r=requests.post(base+'/home/admin/services/automation',json={'component':'lampac','mode':'prepare'},timeout=10)
check('unauthenticated automation rejected',r.status_code==401)
