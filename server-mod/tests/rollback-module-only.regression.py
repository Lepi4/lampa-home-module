"""Execute the actual rollback body against disposable folders and SQLite, no services."""
import ast,contextlib,datetime,io,json,pathlib,shutil,sqlite3,tempfile,types
ROOT=pathlib.Path(__file__).resolve().parents[2]
tree=ast.parse((ROOT/'scripts/profiles-lxc.py').read_text(encoding='utf-8'))
fn=next(n for n in tree.body if isinstance(n,ast.FunctionDef) and n.name=='rollback')
assignment=next(n for n in fn.body if isinstance(n,ast.Assign) and any(isinstance(t,ast.Name) and t.id=='code' for t in n.targets))
body=assignment.value.right.value
for module_only in [True,False]:
    with tempfile.TemporaryDirectory(prefix='lmpc-rollback-test-') as temp:
        task=pathlib.Path(temp).resolve();mod=task/'live';mod.mkdir();(mod/'code.cs').write_text('new')
        db=task/'home.db';root=task/'backups';target=root/'baseline';(target/'module').mkdir(parents=True)
        (target/'module/code.cs').write_text('old');(target/'manifest.json').write_text('{}')
        for path,value in [(db,200),(target/'home.db',100)]:
            with contextlib.closing(sqlite3.connect(path)) as c:c.execute('CREATE TABLE progress(t INTEGER)');c.execute('INSERT INTO progress VALUES(?)',(value,));c.commit()
        def snapshot(path):
            path.mkdir();shutil.copytree(mod,path/'module');shutil.copy2(db,path/'home.db')
        safe_shutil=types.SimpleNamespace(copytree=shutil.copytree,copy2=shutil.copy2,rmtree=shutil.rmtree,chown=lambda *a,**kw:None)
        actions=[];namespace=dict(pathlib=pathlib,json=json,datetime=datetime,shutil=safe_shutil,v={'backup':str(target),'module_only':module_only},root=root,mod=mod,db=db,service=actions.append,snapshot=snapshot)
        assert mod.parent==task and target.resolve().parent==root.resolve()
        with contextlib.redirect_stdout(io.StringIO()):exec(compile(body,'<actual rollback>','exec'),namespace)
        assert (mod/'code.cs').read_text()=='old'
        with contextlib.closing(sqlite3.connect(db)) as c:assert c.execute('SELECT t FROM progress').fetchone()[0]==(200 if module_only else 100)
        saved=next(target.glob('after-*'))
        with contextlib.closing(sqlite3.connect(saved/'home.db')) as c:assert c.execute('SELECT t FROM progress').fetchone()[0]==200
        assert (saved/'module/code.cs').read_text()=='new' and actions==['stop','start']
        print('PASS '+('module-only rollback preserves current progress' if module_only else 'full rollback restores snapshot and preserves newer data separately'))
