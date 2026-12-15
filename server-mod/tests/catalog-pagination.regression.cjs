const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
const source=fs.readFileSync(require('node:path').join(__dirname,'../HomeMedia/kinopub.js'),'utf8');
const component=source.slice(source.indexOf('  function component(object) {'),source.indexOf("  Lampa.Component.add('kp_list', component);"));
let passed=0;
function test(name,fn){fn();passed++;console.log('OK '+name);}
function fixture(){
  const requests=[],timers=new Map(),notices=[],state={builds:0,limits:0,cards:[],destroyed:false};let serial=0;
  const context={console,fetchItems(mode,page,ok,fail){requests.push({page,ok,fail});},setTimeout(fn){timers.set(++serial,fn);return serial;},clearTimeout(id){timers.delete(id);},Lampa:{Noty:{show(x){notices.push(x);}},InteractionCategory:function(object){
    this.next=()=>{throw Error('legacy next must not own cursor');};
    this.append=(res)=>res.results.forEach(data=>{const card={data,onFocus(){},render(){return {};}};state.cards.push(card);this.cardRender(object,data,card);});
    this.build=res=>{state.builds++;this.append(res);};this.limit=()=>state.limits++;
    this.destroy=()=>{state.destroyed=true;};this.activity={loader(){}};
  }}};
  vm.createContext(context);vm.runInContext(component,context);
  const object={kp:'new_serial',page:1},comp=context.component(object);
  function answer(index,ids,more,extra={}){requests[index].ok({page:requests[index].page,total_pages:more?requests[index].page+1:requests[index].page,has_more:more,results:ids.map(id=>({id,media_type:'tv'})),...extra});}
  function tick(){const entry=timers.entries().next().value;if(entry){timers.delete(entry[0]);entry[1]();}}
  return {comp,object,requests,state,answer,tick,timers,notices};
}
const ids=(a,n=20)=>Array.from({length:n},(_,i)=>a+i);
test('focus near the end loads page three after forty cards',()=>{const f=fixture();f.comp.create();f.answer(0,ids(1),true);f.tick();f.answer(1,ids(21),true);assert.equal(f.requests.length,2);f.state.cards[32].onFocus();f.tick();assert.equal(f.requests[2].page,3);});
test('failed request retries same page without skipping or removing cards',()=>{const f=fixture();f.comp.create();f.answer(0,ids(1),true);f.tick();f.requests[1].fail();assert.equal(f.object.page,1);assert.equal(f.state.cards.length,20);f.tick();assert.equal(f.requests[2].page,2);f.answer(2,ids(21),false);assert.equal(f.object.page,2);assert.equal(f.state.cards.length,40);assert.equal(f.state.builds,1);});
test('temporary empty page retries its cursor rather than consuming it',()=>{const f=fixture();f.comp.create();f.answer(0,ids(1),true);f.tick();f.answer(1,[],true,{retry_page:true});f.tick();assert.equal(f.requests[2].page,2);f.answer(2,ids(21),false);assert.equal(f.state.cards.length,40);});
test('overlapping source pages append only new identities and retain the prefix',()=>{const f=fixture();f.comp.create();f.answer(0,ids(1),true);const first=f.state.cards[0];f.tick();f.answer(1,[19,20,21,22],false);assert.equal(f.state.cards.length,22);assert.equal(f.state.cards[0],first);assert.equal(f.state.builds,1);});
test('explicit end stops every subsequent next request',()=>{const f=fixture();f.comp.create();f.answer(0,ids(1),false);f.comp.next();f.tick();assert.equal(f.requests.length,1);});
test('only one request may run while scrolling repeatedly',()=>{const f=fixture();f.comp.create();for(let i=0;i<30;i++)f.comp.next();assert.equal(f.requests.length,1);});
test('destroy ignores late results and cancels retry',()=>{const f=fixture();f.comp.create();f.requests[0].fail();f.comp.destroy();f.tick();f.answer(0,ids(1),true);assert.equal(f.requests.length,1);assert.equal(f.state.cards.length,0);assert.equal(f.state.destroyed,true);});
test('initial temporary empty result waits to build a usable grid',()=>{const f=fixture();f.comp.create();f.answer(0,[],true,{retry_page:true});assert.equal(f.state.builds,0);f.tick();f.answer(1,ids(1),false);assert.equal(f.state.builds,1);assert.equal(f.state.cards.length,20);});
test('legacy page totals terminate without a has_more field',()=>{const f=fixture();f.comp.create();f.requests[0].ok({page:1,total_pages:1,results:[{id:1}]});f.comp.next();assert.equal(f.requests.length,1);});
console.log(passed+' catalog pagination tests passed');
