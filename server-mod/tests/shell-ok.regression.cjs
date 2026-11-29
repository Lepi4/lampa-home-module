const test=require('node:test'),assert=require('node:assert/strict'),fs=require('node:fs'),path=require('node:path'),vm=require('node:vm');
const source=fs.readFileSync(process.env.SHELL_SOURCE||path.resolve(__dirname,'../../LAMPA/app/src/mc/assets/shell/shell.js'),'utf8');
function method(name){const start=source.indexOf('  function '+name+'(');return source.slice(start,source.indexOf('\n  }',start)+4);}
function fixture(){
  let now=1000,seq=0,pending=new Map(),events={},actions=0,short=0;
  const state={setupOpen:false,move:false,setupItems:[],setupIdx:0};
  const c={state,Date:{now:()=>now},document:{addEventListener:(n,f)=>events[n]=f,hidden:false},window:{addEventListener:(n,f)=>events[n]=f},
    setTimeout:f=>{pending.set(++seq,f);return seq;},clearTimeout:id=>pending.delete(id),move(){},moveKey(){},enter:()=>short++,longPress:()=>{state.setupOpen=true;state.setupItems=[{_act:()=>{actions++;state.setupOpen=false;}}];return true;}};
  vm.createContext(c);vm.runInContext(method('setupKey'),c);
  const start=source.indexOf('  var lp = '),end=source.indexOf('\n  // ----------',start);
  vm.runInContext(source.slice(start,end),c);
  return {key:(type,keyCode,repeat=false)=>events[type]({keyCode,repeat,preventDefault(){}}),fire:()=>{now+=700;for(const [i,f] of [...pending]){pending.delete(i);f();}},event:n=>events[n](),state,actions:()=>actions,short:()=>short};
}
for(const key of [13,23])for(const repeat of [false,true])test(`held OK ${key} repeat=${repeat} waits for release`,()=>{
  const f=fixture();f.key('keydown',key);f.fire();for(let i=0;i<8;i++)f.key('keydown',key,repeat);
  assert.equal(f.state.setupOpen,true);assert.equal(f.actions(),0);f.key('keyup',key);assert.equal(f.actions(),0);
  f.key('keydown',key);f.key('keyup',key);assert.equal(f.actions(),1);
});
test('short OK still activates the card exactly once',()=>{const f=fixture();f.key('keydown',13);f.key('keyup',13);assert.equal(f.short(),1);});
test('losing focus cancels an unfinished hold',()=>{const f=fixture();f.key('keydown',13);f.event('blur');f.fire();f.key('keyup',13);assert.equal(f.state.setupOpen,false);assert.equal(f.short(),0);});
