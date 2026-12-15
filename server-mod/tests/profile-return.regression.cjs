const test = require('node:test'), assert = require('node:assert/strict');
const fs = require('node:fs'), vm = require('node:vm'), path = require('node:path');
const html = fs.readFileSync(path.join(__dirname, '../HomeMedia/profiles.html'), 'utf8');
const source = html.slice(html.indexOf('function safeNext()'), html.indexOf('\nfunction action('));
function next(value) {
  const context = { URLSearchParams, location: { search: '?next=' + encodeURIComponent(value) } };
  vm.createContext(context); vm.runInContext(source, context);
  return context.safeNext();
}
test('login returns to the panel and mounted service', () => {
  for (const value of ['/home', '/home/services/tvheadend/gui/', '/home/services/channel-manager/?tab=logs'])
    assert.equal(next(value), value);
});
test('login does not accept external, traversal or control-character redirects', () => {
  for (const value of ['//evil.invalid', 'https://evil.invalid', '/home/../outside', '/home/\\evil', '/home/\r\nX:1', '/home/' + 'x'.repeat(513)])
    assert.equal(next(value), '', JSON.stringify(value));
});
