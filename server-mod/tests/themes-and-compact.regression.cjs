'use strict';
const assert = require('assert');
const fs = require('fs');
const vm = require('vm');
const path = require('path');

const themesSrc = fs.readFileSync(path.join(__dirname, '../HomeMedia/themes.js'), 'utf8');
const rootAttrs = {};
const nodes = {};
const ctx = {
  console,
  Date,
  Math,
  localStorage: { _m: {}, getItem(k) { return this._m[k] || null; }, setItem(k, v) { this._m[k] = String(v); } },
  document: {
    hidden: false,
    head: { appendChild(el) { nodes[el.id] = el; } },
    body: { appendChild(el) { nodes[el.id] = el; } },
    documentElement: {
      setAttribute(k, v) { rootAttrs[k] = v; },
      removeAttribute(k) { delete rootAttrs[k]; }
    },
    getElementById(id) { return nodes[id] || null; },
    createElement(tag) {
      return {
        tag, id: '', textContent: '', style: {}, width: 0, height: 0,
        parentNode: { removeChild: (el) => { delete nodes[el.id]; } },
        setAttribute() {},
        getContext() { return null; }
      };
    },
    addEventListener() {}
  },
  addEventListener() {},
  requestAnimationFrame() { return 1; },
  cancelAnimationFrame() {},
  innerWidth: 1920,
  innerHeight: 1080
};
ctx.window = ctx;
vm.runInNewContext(themesSrc, ctx);

const ht = ctx.HomeThemes;
assert.ok(ht, 'HomeThemes must be exported');
assert.strictEqual(ht.list().length, 20, 'Must expose exactly 20 theme entries');
assert.strictEqual(ht.normalize('christmas'), 'christmas');
assert.strictEqual(ht.normalize('__evil__'), 'off');
assert.strictEqual(ht.normalize(''), 'off');
assert.strictEqual(ht.resolveSeason(new Date('2026-12-20T12:00:00Z')), 'christmas');
assert.strictEqual(ht.resolveSeason(new Date('2026-04-10T12:00:00Z')), 'sakura');
assert.strictEqual(ht.resolveSeason(new Date('2026-07-15T12:00:00Z')), 'summer_glare');
assert.strictEqual(ht.resolveSeason(new Date('2026-10-15T12:00:00Z')), 'autumn_leaves');
assert.strictEqual(ht.apply('aurora', true), 'aurora');
assert.strictEqual(rootAttrs['data-home-theme'], 'aurora');
assert.strictEqual(ht.apply('off', true), 'off');
assert.strictEqual(rootAttrs['data-home-theme'], undefined);
console.log('themes-and-compact.regression: PASS');
