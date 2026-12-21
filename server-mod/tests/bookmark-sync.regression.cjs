const test=require('node:test'),assert=require('node:assert/strict'),fs=require('fs'),path=require('path'),vm=require('vm');
const src=fs.readFileSync(path.join(__dirname,'../HomeMedia/tv.js'),'utf8');
const start=src.indexOf('  (function bmsync()'),end=src.indexOf('  // ---------- торренты',start),code=src.slice(start,end);
const card={id:42,title:'fixture',media_type:'movie'};
function fixture({store,local,baseline=true}={}){
 store=store||{home_bm_snap_v1:JSON.stringify(baseline?{book:{'movie:42':1}}:{})};local=local||{book:baseline?[card]:[]};
 const requests=[],timers=new Map();let id=0,denyWrite=false,denyRead=false,denyProjection=false;
 const ctx={window:{},BASE:'http://fixture',setTimeout:(fn,ms)=>{timers.set(++id,{fn,ms});return id},clearTimeout:i=>timers.delete(i),setInterval(){},document:{addEventListener(){}},
 localStorage:{getItem:k=>store[k]??null,setItem:(k,v)=>{if(denyWrite)throw Error('full');store[k]=v}},
 Lampa:{Favorite:{get:({type})=>{if(denyRead)throw Error('read failed');return local[type]||[]},add:(cat,c)=>{if(denyProjection)throw Error('write failed');(local[cat]??=[]).push(c)},remove:(cat,c)=>{if(denyProjection)throw Error('write failed');local[cat]=(local[cat]||[]).filter(x=>x.id!==c.id)},toggle(){}}},$:{ajax:o=>requests.push(o)}};
 vm.createContext(ctx);vm.runInContext(code,ctx);
 function tick(ms){const e=[...timers.entries()].find(([,x])=>x.ms===ms);assert.ok(e,'timer '+ms);timers.delete(e[0]);e[1].fn()}
 return {ctx,store,local,requests,tick,state:()=>JSON.parse(store.home_bm_state_v2||'{}'),writeFailure:v=>denyWrite=v,readFailure:v=>denyRead=v,projectionFailure:v=>denyProjection=v};
}
test('a local removal is sent before incoming bookmarks are projected',()=>{
 const f=fixture({local:{book:[]}});f.tick(7500);assert.match(f.requests[0].url,/\/set$/);assert.equal(JSON.parse(f.requests[0].data)[0].d,true);
 f.requests[0].success({ok:true});assert.match(f.requests[1].url,/\/all\?since=0/);f.requests[1].success({rows:[{cat:'book',k:'movie:42',d:true,s:10}]});assert.equal(f.local.book.length,0);
});
test('an old ACK cannot erase a newer click made during the request',()=>{
 const f=fixture({local:{book:[]}});f.tick(7500);const old=JSON.parse(f.requests[0].data)[0];f.ctx.Lampa.Favorite.add('book',card);
 f.requests[0].success({ok:true});f.requests[1].success({rows:[{cat:'book',k:'movie:42',d:true,s:10}]});
 assert.equal(f.local.book.length,1);const pending=f.state().pending['book|movie:42'];assert.equal(pending.d,false);assert.ok(pending.u>old.u);
});
test('failed delivery survives restart with the same operation timestamp',()=>{
 const f=fixture({local:{book:[]}});f.tick(7500);const row=JSON.parse(f.requests[0].data)[0];f.requests[0].error();
 const g=fixture({store:f.store,local:f.local});g.tick(7500);assert.deepEqual(JSON.parse(g.requests[0].data)[0],row);
});
test('storage failure prevents sending an operation that was not persisted',()=>{const f=fixture({local:{book:[]}});f.writeFailure(true);f.tick(7500);assert.equal(f.requests.length,0)});
test('Favorite read failure is not interpreted as deleting every bookmark',()=>{const f=fixture();f.readFailure(true);f.tick(7500);assert.equal(f.requests.length,0)});
test('incoming projection is journaled and replayed after a failed Favorite write',()=>{
 const f=fixture({baseline:false});f.tick(7500);assert.match(f.requests[0].url,/\/all/);f.projectionFailure(true);
 f.requests[0].success({rows:[{cat:'book',k:'movie:42',card,d:false,s:10}]});assert.equal(f.state().cursor,0);assert.equal(f.state().incoming.length,1);
 const g=fixture({store:f.store,local:f.local});g.tick(7500);assert.equal(g.local.book.length,1);assert.equal(g.state().cursor,10);assert.equal(g.state().incoming.length,0);
});
test('remote projection does not generate an echo operation',()=>{
 const f=fixture({baseline:false});f.tick(7500);f.requests[0].success({rows:[{cat:'book',k:'movie:42',card,d:false,s:10}]});assert.deepEqual(f.state().pending,{});
});
