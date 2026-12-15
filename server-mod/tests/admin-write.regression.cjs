const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const root = path.join(__dirname, '..', 'HomeMedia');
const modInit = fs.readFileSync(path.join(root, 'ModInit.cs'), 'utf8');
const panel = fs.readFileSync(path.join(root, 'Panel.cs'), 'utf8');
const ops = fs.readFileSync(path.join(root, 'Ops.cs'), 'utf8');

assert.ok(panel.includes('AdminWrite(HttpRequest r, HttpContext ctx)'), 'Guard.AdminWrite missing');
assert.ok(panel.includes('AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required"'), 'torrserver write not admin');
assert.ok(panel.includes('Route("home/wallpaper/upload")') && panel.includes('AdminWrite(Request, HttpContext)'), 'wallpaper upload');
assert.ok(panel.includes('Route("anime/cache/clear")') && panel.includes('admin_required'), 'anime cache clear');
assert.ok(ops.includes('Route("home/kp/folders")') && ops.includes('admin_required'), 'kp folders');
assert.ok(modInit.includes('adminWriteRoute'), 'middleware adminWriteRoute missing');
assert.ok(modInit.includes('/home/torrserver"&&e.httpContext.Request.Query.ContainsKey("url")'), 'torrserver write scoped in middleware');
assert.ok(!modInit.includes('requestedPath=="/home/torrserver"') || modInit.includes('Query.ContainsKey("url")'), 'full torrserver path not blocked');
console.log('PASS admin-write guards present');
