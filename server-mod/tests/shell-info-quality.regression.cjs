const fs=require('node:fs'),vm=require('node:vm'),test=require('node:test'),assert=require('node:assert/strict');
const src=fs.readFileSync(__dirname+'/../../LAMPA/app/src/mc/assets/shell/shell.js','utf8');

test('KinoPub badge clears stale days and distinguishes expired sessions from zero days', () => {
 const box = {style:{}};
 let expiry;
 const context = {$: () => box, clearTimeout: () => { expiry = null; },
   setTimeout: fn => { expiry = fn; return 1; }};
 vm.runInNewContext(src.slice(src.indexOf('  function dayWord('), src.indexOf('  function loadSub(')), context);
 context.paintSub({has:true,state:'active',days:25,fresh_for_ms:1000});
 assert.equal(box.textContent, 'Кинопаб · 25 дней');
 expiry();
 assert.equal(box.textContent, 'Кинопаб');
 context.paintSub({has:true,state:'active',days:0,fresh_for_ms:1000});
 assert.equal(box.textContent, 'Кинопаб · подписка истекла');
 context.paintSub({has:true,state:'login_required',days:25,fresh_for_ms:1000});
 assert.equal(box.textContent, 'Кинопаб не активирован');
 context.paintSub({has:false,state:'unavailable'});
 assert.equal(box.textContent, 'Кинопаб недоступен');
 context.paintSub({has:false,state:'unassigned'});
 assert.equal(box.textContent, 'Кинопаб не активирован');
 context.paintSub({has:false});
 assert.equal(box.style.display, 'none');
});
function fixture(){
 const box={innerHTML:'',classList:{add(){},remove(){}}},cache={},timers=new Map();let serial=0;
 const c={state:{dev:{}},$:()=>box,document:{body:{classList:{toggle(){}}}},clearTimeout:id=>timers.delete(id),setTimeout:fn=>{timers.set(++serial,fn);return serial},load:()=>cache,scopedKey:x=>x,cget:(m,k)=>m[k],esc:s=>String(s).replace(/</g,'&lt;'),GENRES:{},COUNTRY:{}};
 vm.createContext(c);
 vm.runInContext(src.slice(src.indexOf('  function infoOn()'),src.indexOf('  function esc('))+'\n'+src.slice(src.indexOf('  function qualityKey('),src.indexOf('  function needKp(')),c);
 function tick(){const all=[...timers.values()];timers.clear();all.forEach(fn=>fn())}
 return {c,box,cache,tick};
}
test('right detail reads the same cached quality as its poster',()=>{const f=fixture();f.cache.m42='WEBDL 4K';f.c.showInfo({id:42,title:'Fixture'});f.tick();assert.match(f.box.innerHTML,/WEBDL 4K/)});
test('late quality result repaints the still focused card',()=>{const f=fixture();f.c.showInfo({id:42,title:'Fixture'});f.tick();assert.doesNotMatch(f.box.innerHTML,/FHD/);f.cache.m42='FHD';f.c.refreshInfoQuality(['m42']);f.tick();assert.match(f.box.innerHTML,/FHD/)});
test('late result cannot replace the new focused item',()=>{const f=fixture();f.c.showInfo({id:43,title:'New focus'});f.tick();f.cache.m42='FHD';f.c.refreshInfoQuality(['m42']);f.tick();assert.match(f.box.innerHTML,/New focus/);assert.doesNotMatch(f.box.innerHTML,/FHD/)});
test('movie and series with the same ID do not share quality',()=>{const f=fixture();f.cache.m42='HD';f.cache.t42='4K';f.c.showInfo({id:42,first_air_date:'2026-01-01',media_type:'tv',name:'Series'});f.tick();assert.match(f.box.innerHTML,/4K/);assert.doesNotMatch(f.box.innerHTML,/ · HD/)});
test('explicit quality wins over cache and hidden info stays hidden',()=>{const f=fixture();f.cache.m42='HD';f.c.showInfo({id:42,title:'Fixture',cp_quality:'FHD'});f.tick();assert.match(f.box.innerHTML,/FHD/);f.c.showInfo(null);f.cache.m42='4K';f.c.refreshInfoQuality(['m42']);f.tick();assert.doesNotMatch(f.box.innerHTML,/4K/)});

test('shell.js renders split KP+N TOR+N AN+N and AL in .kstack and includes them in sig()', () => {
  function mkEl(tag, cls, txt) {
    const node = {
      tagName: tag, className: cls || '', textContent: txt || '', children: [], parentNode: null,
      appendChild(ch) { ch.parentNode = node; node.children.push(ch); return ch; },
      insertBefore(ch, ref) { ch.parentNode = node; const i = ref ? node.children.indexOf(ref) : -1; if (i >= 0) node.children.splice(i, 0, ch); else node.children.push(ch); return ch; },
      remove() { if (node.parentNode) { const i = node.parentNode.children.indexOf(node); if (i >= 0) node.parentNode.children.splice(i, 1); node.parentNode = null; } },
      querySelector(sel) {
        const clsName = sel.slice(1);
        for (const ch of node.children) {
          if (ch.className === clsName) return ch;
          const sub = ch.querySelector(sel);
          if (sub) return sub;
        }
        return null;
      },
      get firstChild() { return node.children[0] || null; }
    };
    return node;
  }
  const pic = mkEl('div', 'pic');
  const card = mkEl('div', 'card');
  card.appendChild(pic);
  const c = { el: mkEl, picOf: () => pic, state: {}, userGeneration: 1 };
  vm.createContext(c);
  vm.runInContext(
    src.slice(src.indexOf('  function isAnimeLike('), src.indexOf('  function needKp(')) + '\n' +
    src.slice(src.indexOf('  function strHash('), src.indexOf('  // Последняя плитка')),
    c
  );
  c.updateBadges(card, { id: 1, kp_id: 0, kp_new_tor: 2, kp_new_an: 1, an_has: true });
  const kstack = pic.querySelector('.kstack');
  assert.ok(kstack);
  assert.equal(kstack.children[0].className, 'kpb');
  assert.equal(kstack.children[0].textContent, 'TOR+2 AN+1');
  assert.equal(kstack.children[1].className, 'alb');
  assert.equal(kstack.children[1].textContent, 'AL');

  const s1 = c.sig([{ id: 1, name: 'A', kp_new_tor: 1, an_has: false }]);
  const s2 = c.sig([{ id: 1, name: 'A', kp_new_tor: 2, an_has: true }]);
  assert.notEqual(s1, s2);
});
