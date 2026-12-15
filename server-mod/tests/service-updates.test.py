from contextlib import closing
import hashlib, importlib.util, io, json, pathlib, sqlite3, sys, tarfile, tempfile, unittest
from unittest.mock import patch

ROOT=pathlib.Path(__file__).resolve().parents[2]
spec=importlib.util.spec_from_file_location('agent',ROOT/'scripts/service_agent.py')
agent=importlib.util.module_from_spec(spec);spec.loader.exec_module(agent)

class Updates(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory();self.base=pathlib.Path(self.temp.name)
        self.binary=self.base/'binary';self.binary.write_bytes(b'v1')
        self.db=self.base/'home.db'
        with closing(sqlite3.connect(self.db)) as c, c:c.execute('CREATE TABLE t(v)');c.execute('INSERT INTO t VALUES(1)')
        self.c={'id':'yt-dlp','root':str(self.binary),'database':str(self.db)}
    def tearDown(self):self.temp.cleanup()
    def package(self,payload=b'v2',name='payload'):
        p=self.base/'package.tar'
        with tarfile.open(p,'w') as t:
            for path,data in [('manifest.json',json.dumps({'component':'yt-dlp','version':'test'}).encode()),(name,payload)]:
                info=tarfile.TarInfo(path);info.size=len(data);info.mode=0o755;t.addfile(info,io.BytesIO(data))
        self.c.update(package=str(p),sha256=hashlib.sha256(p.read_bytes()).hexdigest())
    def test_update_and_rollback_preserve_after_state(self):
        self.package();r=agent.operate(self.c,'update',self.base/'backup');self.assertTrue(r['ok']);self.assertEqual(self.binary.read_bytes(),b'v2')
        with closing(sqlite3.connect(self.db)) as c, c:c.execute('INSERT INTO t VALUES(2)')
        r=agent.operate(self.c,'rollback',self.base/'backup');self.assertTrue(r['ok']);self.assertEqual(self.binary.read_bytes(),b'v1')
        with closing(sqlite3.connect(self.db)) as c, c:self.assertEqual(c.execute('SELECT COUNT(*) FROM t').fetchone()[0],2)
        with closing(sqlite3.connect(pathlib.Path(r['backup'])/'home.db')) as c:self.assertEqual(c.execute('SELECT COUNT(*) FROM t').fetchone()[0],2)
    def test_failed_health_automatically_restores(self):
        self.package()
        with patch.object(agent,'wait_health',side_effect=[RuntimeError('unhealthy'),None]):r=agent.operate(self.c,'update',self.base/'backup')
        self.assertFalse(r['ok']);self.assertTrue(r['rolled_back']);self.assertEqual(self.binary.read_bytes(),b'v1')
    def test_bad_checksum_leaves_live_files(self):
        self.package();self.c['sha256']='0'*64
        with self.assertRaisesRegex(RuntimeError,'checksum'):agent.operate(self.c,'update',self.base/'backup')
        self.assertEqual(self.binary.read_bytes(),b'v1')
    def test_traversal_rejected(self):
        self.package(name='../outside')
        with self.assertRaisesRegex(RuntimeError,'unsafe'):agent.operate(self.c,'update',self.base/'backup')
        self.assertFalse((self.base/'outside').exists());self.assertEqual(self.binary.read_bytes(),b'v1')
    def test_wrong_component_rejected(self):
        self.package();self.c['id']='torserver'
        with self.assertRaisesRegex(RuntimeError,'wrong_component'):agent.operate(self.c,'update',self.base/'backup')
    def test_state_outside_program_directory_is_preserved(self):
        external=self.base/'external-state';external.write_bytes(b'original')
        self.c['state_paths']=[str(external)];self.package()
        agent.operate(self.c,'update',self.base/'backup');external.write_bytes(b'after')
        r=agent.operate(self.c,'rollback',self.base/'backup')
        self.assertEqual(external.read_bytes(),b'after')
        self.assertEqual((pathlib.Path(r['backup'])/'state-0').read_bytes(),b'after')

    def test_directory_rollback_keeps_current_config_and_database(self):
        root=self.base/'program';root.mkdir();(root/'main.py').write_text('old');(root/'config.json').write_text('old-config')
        self.c['root']=str(root);self.package(name='payload/main.py')
        self.assertTrue(agent.operate(self.c,'update',self.base/'backup')['ok'])
        (root/'config.json').write_text('new-config')
        self.assertTrue(agent.operate(self.c,'rollback',self.base/'backup')['ok'])
        self.assertEqual((root/'main.py').read_text(),'old');self.assertEqual((root/'config.json').read_text(),'new-config')

    def test_package_cannot_overwrite_live_state(self):
        self.package(name='payload/config.json')
        with self.assertRaisesRegex(RuntimeError,'package_contains_state'):agent.operate(self.c,'update',self.base/'backup')

    def test_nested_settings_survive_rollback(self):
        root=self.base/'program';(root/'module/Online').mkdir(parents=True)
        (root/'main.py').write_text('old');(root/'module/Online/settings.json').write_text('before')
        self.c['root']=str(root);self.package(name='payload/main.py')
        agent.operate(self.c,'update',self.base/'backup');(root/'module/Online/settings.json').write_text('after')
        agent.operate(self.c,'rollback',self.base/'backup')
        self.assertEqual((root/'module/Online/settings.json').read_text(),'after')

    def test_nested_state_cannot_be_in_a_package(self):
        self.package(name='payload/module/Online/settings.json')
        with self.assertRaisesRegex(RuntimeError,'package_contains_state'):agent.operate(self.c,'update',self.base/'backup')

    def test_readonly_components_reject_mutations(self):
        for flag in ({'monitor_only':True},{'managed_by':'lampac'}):
            for action in ('prepare','update','rollback','package','start','stop'):
                with self.assertRaisesRegex(RuntimeError,'component_read_only'):agent.operate(dict(self.c,**flag),action,self.base/'backup')

    def test_interrupted_update_is_recovered_without_rewinding_state(self):
        folder=self.base/'backup'/self.c['id'];saved=folder/'before';agent.snapshot(self.c,saved)
        self.binary.write_bytes(b'broken');agent.atomic(folder/'transaction.json',{'backup':str(saved),'running':False,'applying':True})
        with closing(sqlite3.connect(self.db)) as c,c:c.execute('INSERT INTO t VALUES(2)')
        result=agent.recover(self.c,self.base/'backup')
        self.assertTrue(result['recovered']);self.assertEqual(self.binary.read_bytes(),b'v1')
        with closing(sqlite3.connect(self.db)) as c:self.assertEqual(c.execute('SELECT COUNT(*) FROM t').fetchone()[0],2)
        self.assertFalse((folder/'transaction.json').exists())

if __name__=='__main__':unittest.main()
