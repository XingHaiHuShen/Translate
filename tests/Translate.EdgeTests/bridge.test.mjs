// Run with Node's built-in test runner. Executes the shipping page script with an in-memory
// Translator API double. No browser profile, download or external service is touched.
import { readFile } from 'node:fs/promises';
import vm from 'node:vm';
import test from 'node:test';
import assert from 'node:assert/strict';

const html = await readFile(new URL('../../src/Translate.Extension/EdgeLocal/bridge.html', import.meta.url), 'utf8');
const script = html.match(/<script nonce="__NONCE__">([\s\S]*?)<\/script>/)[1];
const source = 'Good morning.\n末行 ${nothing}';
async function run(mode, direction, states) {
  const nodes = new Map(), calls = [], submits = [];
  function node(id) { if (!nodes.has(id)) nodes.set(id, {}); return nodes.get(id); }
  const activation = { isActive:false };
  const env = {
    document:{querySelector:node, getElementById:node}, navigator:{userActivation:activation},
    location:{pathname:'/test/'}, addEventListener(){}, AbortController,
    Translator: class {
      static async availability({sourceLanguage, targetLanguage}) {
        return states[sourceLanguage+'>'+targetLanguage];
      }
      static async create(opts) {
        calls.push(opts);
        const id = opts.sourceLanguage+'>'+opts.targetLanguage;
        if(states[id]!=='available'&&!activation.isActive) throw Error('not a user gesture');
        states[id]='available';
        return {async translate(text, {signal}) { assert.equal(signal.aborted,false); assert.equal(text,source); return '结果\nEND'; }, destroy(){}};
      }
    },
    async fetch(path, opts) {
      const name = path.split('/').at(-1), data = JSON.parse(opts.body);
      submits.push({name,data});
      return {ok:true,async json(){ return {text:source}; }};
    },
  };
  vm.runInNewContext(script.replaceAll('__MODE__',mode).replaceAll('__DIRECTION__',direction),env);
  await new Promise(setImmediate);
  return {nodes,calls,submits,activation};
}
test('probe never opens a translator session or reads input', async () => {
  const r=await run('check','ez',{'en>zh-Hans':'downloadable','zh-Hans>en':'available'});
  assert.equal(r.calls.length,0);assert.deepEqual(r.submits.map(s=>[s.name,s.data.code]),[['result','checked']]);
});
test('both language directions must be checked independently and missing model never sees source', async () => {
  const r=await run('translate','ze',{'en>zh-Hans':'available','zh-Hans>en':'downloadable'});
  assert.equal(r.calls.length,0);assert.deepEqual(r.submits.map(s=>[s.name,s.data.code]),[['result','not-ready']]);
});
for(const [d,src,dst] of [['ez','en','zh-Hans'],['ze','zh-Hans','en']]) {
  test('installed model translates '+src+' to '+dst+' with exact input and returns full reply',async()=>{
    const r=await run('translate',d,{'en>zh-Hans':'available','zh-Hans>en':'available'});
    assert.equal(r.calls.length,1);assert.equal(r.calls[0].sourceLanguage,src);assert.equal(r.calls[0].targetLanguage,dst);
    assert.deepEqual(r.submits.map(s=>s.name),['input','result']);assert.equal(r.submits[1].data.text,'结果\nEND');
  });
}
test('preparation waits for a real user activation for each missing direction',async()=>{
  const r=await run('prepare','ez',{'en>zh-Hans':'downloadable','zh-Hans>en':'downloadable'});
  assert.equal(r.calls.length,0);await r.nodes.get('ez').onclick();assert.equal(r.calls.length,0);
  r.activation.isActive=true;await r.nodes.get('ez').onclick();assert.equal(r.calls.length,1);
  assert.equal(r.submits.length,0);await r.nodes.get('ze').onclick();assert.equal(r.calls.length,2);
  assert.deepEqual(r.submits.map(s=>[s.name,s.data.code]),[['result','ready']]);
});
