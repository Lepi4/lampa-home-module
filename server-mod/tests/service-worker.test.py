"""Scheduler policy and serialization; run on Linux (the worker uses flock)."""
import importlib.util, json, pathlib, sys, tempfile, unittest
from unittest.mock import patch
ROOT=pathlib.Path(__file__).resolve().parents[2];sys.path.insert(0,str(ROOT/'scripts'))
spec=importlib.util.spec_from_file_location('worker',ROOT/'scripts/service-worker.py');m=importlib.util.module_from_spec(spec);spec.loader.exec_module(m)

class Scheduler(unittest.TestCase):
 def setUp(self):
  self.temp=tempfile.TemporaryDirectory();self.root=pathlib.Path(self.temp.name)
  self.worker=m.Worker({'spool':str(self.root/'spool'),'backup_root':str(self.root/'backups'),'automation_state':str(self.root/'automation-state.json'),'components':[{'id':'lampac','source':{'repo':'fixture'}},{'id':'torserver','source':{'repo':'fixture'}},{'id':'tvheadend','monitor_only':True},{'id':'parsers','managed_by':'lampac'}]})
 def tearDown(self):self.temp.cleanup()
 def test_disabled_by_default(self):
  with patch.object(self.worker,'io',return_value={}):self.assertIsNone(self.worker.scheduled())
 def test_untrusted_policy_cannot_schedule_updates(self):
  with patch.object(self.worker,'io',return_value={'lampac':'update','tvheadend':'prepare','parsers':'prepare'}):self.assertIsNone(self.worker.scheduled())
 def test_only_check_or_prepare_and_daily_throttle(self):
  with patch.object(self.worker,'io',return_value={'lampac':'prepare','torserver':'check'}):
   a=self.worker.scheduled();b=self.worker.scheduled()
   self.assertEqual((a['action'],a['automation_mode']),('check','prepare'))
   self.assertEqual(b['component'],'torserver');self.assertIsNone(self.worker.scheduled())

if __name__=='__main__':unittest.main()
