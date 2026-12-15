const test=require('node:test'),assert=require('node:assert/strict'),fs=require('fs'),path=require('path'),vm=require('vm');
const src=fs.readFileSync(path.join(__dirname,'../HomeMedia/youtube.js'),'utf8');
const code=src.slice(src.indexOf('  function ytComponent(object)'),src.indexOf("  Lampa.Component.add('yt_list'"));
function fixture(mode='feed',owned=false){
 const requests=[],timers=new Map(),cards=[];let id=0,builds=0,nativeLimits=0,visibleCalls=0;
 const ctx={q:encodeURIComponent,profile:()=> 'fixture',cardOf:x=>x,channelCard:x=>x,noty(){},setTimeout:(fn,ms)=>{timers.set(++id,{fn,ms});return id},clearTimeout:i=>timers.delete(i),
 api:(url,ok,fail)=>{var r={url,ok,fail,aborted:false};requests.push(r);return {abort:()=>r.aborted=true}},
 Lampa:{InteractionCategory:function(){this.activity={loader(){}};this.render=()=>({addClass(){}});this.limit=()=>{nativeLimits++};this.build=res=>{builds++;this.append(res)};this.append=res=>res.results.forEach(data=>{var node={rendered:false,classList:{toggle(name,on){node.rendered=on}}};var c={render:()=>node};cards.push(c);this.cardRender({},data,c)});this.destroy=()=>{};},Controller:{own:()=>owned},Layer:{visible(){visibleCalls++}}}};
 vm.createContext(ctx);vm.runInContext(code,ctx);const c=ctx.ytComponent({yt:{mode,q:'fixture'}});
 function answer(i,ids,more,extra={}){requests[i].ok({results:ids.map(id=>({id})),has_more:more,...extra})}
 function tick(ms){const e=[...timers.entries()].find(([,t])=>ms===undefined||t.ms===ms);assert.ok(e,'timer');timers.delete(e[0]);e[1].fn()}
 return {c,requests,cards,timers,answer,tick,builds:()=>builds,nativeLimits:()=>nativeLimits,visibleCalls:()=>visibleCalls};
}
const ids=(n,count=24)=>Array.from({length:count},(_,i)=>n+i);
test('network failure repeats the same feed cursor',()=>{const f=fixture();f.c.create();f.answer(0,ids(1),true);f.tick(40);f.requests[1].fail();f.tick(1000);assert.match(f.requests[2].url,/page=2/);f.answer(2,ids(25),false);assert.equal(f.cards.length,48)});
test('a temporary empty snapshot does not advance its cursor',()=>{const f=fixture();f.c.create();f.answer(0,[],true,{retry_page:true});f.tick(2000);assert.match(f.requests[1].url,/page=1/);assert.equal(f.builds(),0)});
test('overlapping pages keep the prefix and drop duplicate IDs',()=>{const f=fixture();f.c.create();f.answer(0,ids(1),true);const first=f.cards[0];f.tick(40);f.answer(1,[23,24,25],false);assert.equal(f.cards.length,25);assert.equal(f.cards[0],first);f.c.next();assert.equal(f.requests.length,2)});
test('focus prefetch uses actual cards beyond the first 36 items',()=>{const f=fixture();f.c.create();f.answer(0,ids(1),true);f.tick(40);f.answer(1,ids(25),true);f.cards[40].onFocus();f.tick(40);assert.match(f.requests[2].url,/page=3/)});
test('destroy cancels the request and ignores late completion',()=>{const f=fixture();f.c.create();f.c.destroy();assert.equal(f.requests[0].aborted,true);f.answer(0,ids(1),true);assert.equal(f.cards.length,0)});
test('search requests page two from the backend',()=>{const f=fixture('search');f.c.create();f.answer(0,ids(1,40),true);f.cards[35].onFocus();f.tick(40);assert.match(f.requests[1].url,/search\?n=40&page=2/)});

test('active category starts image visibility without an exported Navigator',()=>{const f=fixture('feed',true);f.c.create();f.answer(0,ids(1),true);f.tick(40);f.answer(1,ids(25),false);assert.equal(f.nativeLimits(),1);assert.equal(f.visibleCalls(),1);assert.equal(f.cards[0].render().rendered,true);assert.equal(f.cards[40].render().rendered,false)});

test('inactive category cannot replace active navigation',()=>{const f=fixture();f.c.create();f.answer(0,ids(1),true);f.tick(40);f.answer(1,ids(25),false);assert.equal(f.nativeLimits(),0);assert.equal(f.visibleCalls(),1)});
