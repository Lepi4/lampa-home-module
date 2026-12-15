const test=require('node:test'),assert=require('node:assert/strict'),fs=require('fs'),vm=require('vm'),path=require('path');
const source=fs.readFileSync(path.join(__dirname,'../HomeMedia/wrestling.js'),'utf8');
const code=source.slice(source.indexOf('  function play(item, all)'),source.indexOf('  function component(',source.indexOf('  function play(item, all)')));
function launch(item,items){
 let captured,registered;
 const ctx={BASE:'http://fixture',label:x=>x.file,$:{extend:Object.assign},Lampa:{Utils:{hash:x=>String(x.charCodeAt(0))},Timeline:{view:h=>({hash:h,time:0})},Player:{play:x=>captured=x,playlist:x=>registered=x}}};
 vm.createContext(ctx);vm.runInContext(code,ctx);ctx.play(item,items);
 return {data:captured,meta:JSON.parse(captured.tl_meta),registered};
}
const older={id:'wr-old',file:'a.mp4',date:'2026-10-19',url:'/old'},newer={id:'wr-new',file:'b.mp4',date:'2026-10-26',url:'/new'};
test('later wrestling episode shares grant scope but keeps its identity',()=>{
 const r=launch(newer,[newer,older]);assert.equal(r.data.url,'http://fixture/new');assert.equal(r.meta.length,2);
 assert.ok(r.meta.every(x=>x.c==='wr_series'));assert.deepEqual(r.meta.map(x=>x.h),['97','98']);assert.deepEqual(r.meta.map(x=>x.id),['tl-97','tl-98']);
 assert.equal(r.data.wr_card,'wr_wr-new');assert.equal(r.registered[0].wr_card,'wr_wr-old');
});
test('episode missing from cached list still has native progress and audio identity',()=>{
 const r=launch(newer,[older]);assert.equal(r.data.wr_card,'wr_wr-new');assert.equal(r.meta[0].h,'98');assert.equal(r.meta[0].c,r.meta[1].c);
 assert.equal(r.data.home_base,'http://fixture');assert.equal(r.data.home_timeline_only,true);
});
test('single episode keeps same file hash as a complete wrestling playlist',()=>{
 const single=launch(newer,[newer]),full=launch(newer,[older,newer]);assert.deepEqual(single.meta[0],full.meta[1]);
});
