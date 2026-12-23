// Probes a published full-stack Cure app: node eng/e2e-web-probe.mjs http://127.0.0.1:5187
// Every line is a claim that can fail; the exit code is 1 when any did.
const base = process.argv[2];
// Nothing here may wait for ever: the port could belong to another program that never answers.
setTimeout(() => { console.log('probe: timed out'); process.exit(1); }, 60_000).unref();
let failed = 0;
const check = (name, ok, detail = '') => {
  if (!ok) failed++;
  console.log(`${ok ? 'ok  ' : 'FAIL'} ${name}${detail ? '  [' + detail + ']' : ''}`);
};
const get = async (path, init) => {
  const r = await fetch(base + path, { ...init, signal: AbortSignal.timeout(10_000) });
  return { status: r.status, type: r.headers.get('content-type') ?? '', cache: r.headers.get('cache-control') ?? '', text: await r.text() };
};
const json = (body) => ({ method: 'POST', headers: { 'content-type': 'application/json' }, body });
const socket = (headers) => new Promise((resolve) => {
  const s = new WebSocket(base.replace('http', 'ws') + '/live/messages', headers ? { headers } : undefined);
  s.onopen = () => resolve(s);
  s.onerror = () => resolve(null);
  setTimeout(() => resolve(null), 5_000).unref();
});

let r = await get('/');
check('the page is served from the binary', r.status === 200 && r.type.startsWith('text/html') && r.text.includes('<div id="app">') && r.cache === 'no-cache');
const asset = r.text.match(/\/assets\/[^"]+\.js/)?.[0] ?? '/assets/none.js';
r = await get(asset);
check('a hashed asset is served and cached for good', r.status === 200 && r.type.startsWith('text/javascript') && r.cache.includes('immutable') && r.text.length > 1000);
r = await get('/some/client/route');
check('an address without an extension is the page (client-side routing)', r.status === 200 && r.text.includes('<div id="app">'));
check('a missing file is 404', (await get('/missing.js')).status === 404);
check('a miss under /api is 404, not the page', (await get('/api/nope')).status === 404);
check('path traversal finds nothing', (await get('/..%2f..%2fappsettings.json')).status === 404 && (await get('/assets/..%5c..%5ccure.json')).status === 404);
check('the page answers GET only', (await get('/', { method: 'POST' })).status === 404);
r = await get('/api/greeting');
check('the API answers', r.status === 200 && JSON.parse(r.text).status === 'ok');
check('health is still there', (await get('/health/live')).status === 200);
check('a publication refuses a plain request', (await get('/live/messages')).status === 400);

const foreign = await socket({ Origin: 'https://evil.example' });
check('a page on another site cannot subscribe', foreign === null);
foreign?.close();

const a = await socket();
const b = await socket();
check('two subscribers connect', a !== null && b !== null);
const got = [];
if (a) a.onmessage = (e) => got.push(JSON.parse(e.data).text.length);
if (b) b.onmessage = (e) => got.push(JSON.parse(e.data).text.length);
r = await get('/api/messages', json(JSON.stringify({ text: 'x'.repeat(300) })));
check('an over-long message is cut to the limit', r.status === 200 && JSON.parse(r.text).text.length === 200);
// A busy machine may be slow to deliver: wait for the messages, then a moment longer for a duplicate.
for (let i = 0; i < 100 && got.length < 2; i++) await new Promise((done) => setTimeout(done, 100));
await new Promise((done) => setTimeout(done, 400));
check('every subscriber received the message once', got.length === 2 && got.every((n) => n === 200), got.join(','));
check('malformed JSON is 400', (await get('/api/messages', json('{bad'))).status === 400);
a?.close();
b?.close();

console.log(failed === 0 ? 'probe: ok' : `probe: ${failed} failed`);
process.exit(failed === 0 ? 0 : 1);
