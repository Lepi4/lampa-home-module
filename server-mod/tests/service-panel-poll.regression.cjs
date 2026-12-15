// A dropped request during a core restart must not permanently stop polling.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const html = fs.readFileSync(require('node:path').join(__dirname, '../HomeMedia/panel.html'), 'utf8');
const code = html.slice(html.indexOf('  function renderServices()'), html.indexOf('\n  function load()', html.indexOf('  function renderServices()')));
const host = { errors: [], querySelector() { return this.errors[0]; }, appendChild(e) { this.errors.push(e); } };
const timers = [];
let attached = true;
const context = vm.createContext({
  serviceTimer: null,
  document: { getElementById() { return host; }, body: { contains() { return attached; } } },
  clearTimeout() {}, setTimeout(fn, ms) { timers.push({ fn, ms }); return timers.length; },
  el(tag, attrs) { return { ...attrs }; },
  api() { return Promise.reject(new Error('connection refused')); }
});
vm.runInContext(code, context);
(async () => {
  await vm.runInContext('renderServices()', context);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(timers.length, 1);
  assert.equal(timers[0].ms, 10000);
  timers[0].fn();
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(timers.length, 2, 'retry continues after a second failed request');
  assert.equal(host.errors.length, 1, 'failures do not accumulate duplicate messages');
  attached = false;
  timers[1].fn();
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(timers.length, 2, 'removed panel stops polling');
  console.log('PASS panel retries failed requests without duplicate errors; removed panel stops');
})().catch(error => { console.error(error); process.exitCode = 1; });
