const {test}=require('node:test'),assert=require('node:assert/strict'),fs=require('node:fs'),vm=require('node:vm');
const src=fs.readFileSync('LAMPA/app/src/mc/assets/shell/shell.js','utf8');
function fixture(observer=true){
 let callback,options;const targets=new Set(),c={window:{},IntersectionObserver:class{constructor(fn,o){callback=fn;options=o}observe(i){targets.add(i)}unobserve(i){targets.delete(i)}}};
 if(observer)c.window.IntersectionObserver=c.IntersectionObserver;
 vm.createContext(c);vm.runInContext(src.slice(src.indexOf('  var posterObserver ='),src.indexOf('  function cardEl(')),c);
 const img=()=>{let a={};return {getAttribute:k=>a[k],setAttribute:(k,v)=>a[k]=v,removeAttribute:k=>delete a[k]}};
 return {c,img,targets,show:i=>callback([{isIntersecting:true,target:i}])};
}
test('offscreen poster waits; visible poster loads once and is unobserved',()=>{const f=fixture(),i=f.img();f.c.deferPoster(i,'/a');assert.equal(i.src,undefined);assert.equal(f.targets.size,1);f.show(i);assert.equal(i.src,'/a');assert.equal(f.targets.size,0)});
test('D-pad focus loads a card before the observer callback',()=>{const f=fixture(),i=f.img();f.c.deferPoster(i,'/a');f.c.loadCardPoster({querySelector:()=>i});assert.equal(i.src,'/a')});
test('row replacement releases pending observer targets',()=>{const f=fixture(),i=f.img();f.c.deferPoster(i,'/a');f.c.releasePosters({querySelectorAll:()=>[i]});assert.equal(f.targets.size,0)});
test('old WebView without observer retains image loading',()=>{const f=fixture(false),i=f.img();f.c.deferPoster(i,'/a');assert.equal(i.src,'/a')});
test('native and web use the same canonical image hook and retain explicit sizes',()=>{
 const paths=['server-mod/HomeMedia/profiles-web.js','LAMPA/app/src/main/assets/profile-start.js'];
 const hooks=paths.map(p=>{const s=fs.readFileSync(p,'utf8');return s.slice(s.indexOf(' // Use the same ordinary poster'),s.indexOf(' // A held OK'));});
 assert.equal(hooks[0],hooks[1]);
 const origin='http://server:9118',c={URL,origin,location:{href:origin+'/lampa'},Lampa:{Api:{img:(path,size)=>origin+'/tmdb/img/t/p/'+(size||'w300')+'/'+path}}};
 vm.createContext(c);vm.runInContext(hooks[0],c);
 assert.equal(c.Lampa.Api.img('/poster.jpg'),origin+'/tmdb/img/t/p/w342/poster.jpg');
 assert.equal(c.Lampa.Api.img('/poster.jpg','w500'),origin+'/tmdb/img/t/p/w500//poster.jpg');
 const once=c.Lampa.Api.img;vm.runInContext(hooks[0],c);assert.equal(c.Lampa.Api.img,once);
});

test('TMDB image URLs and retries collapse the duplicate separator without changing the requested size',()=>{
 const code=fs.readFileSync('server-mod/HomeMedia/tv.js','utf8');
 const start=code.indexOf('  function canonicalTmdbImageUrl(');
 const end=code.indexOf('    } catch (e) {}\n  })();',code.indexOf('  (function tmdbLocal()',start));
 assert.ok(start>=0&&end>start);
 let listener,probe,queued=[];
 const BASE='http://server:9118',Lampa={TMDB:{image:x=>x,api:x=>x}};
 const context={BASE,Lampa,window:{Lampa,addEventListener:(name,fn)=>{if(name==='error')listener=fn}},
  document:{body:{contains:()=>true}},Image:class{constructor(){probe=this;}},setTimeout:f=>queued.push(f)};
 vm.createContext(context);
 vm.runInContext(code.slice(start,end)+'    } catch (e) {}\n  })();',context);
 probe.onload();
 assert.equal(Lampa.TMDB.image('/t/p/w500//poster.jpg'),BASE+'/tmdb/img/t/p/w500/poster.jpg');
 assert.equal(Lampa.TMDB.image('t/p/original///poster.jpg?x=1'),BASE+'/tmdb/img/t/p/original/poster.jpg?x=1');
 const attrs={},img={tagName:'IMG',src:BASE+'/tmdb/img/t/p/w500//poster.jpg',
  getAttribute:k=>attrs[k],setAttribute:(k,v)=>attrs[k]=v};
 listener({target:img});
 queued.at(-1)();
 assert.equal(img.src,BASE+'/tmdb/img/t/p/w500/poster.jpg?r=1');
});
