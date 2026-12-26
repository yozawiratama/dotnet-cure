// The map, the explanations, and the conversation with 'cure editor', without VS Code.
const test = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const logic = require('../logic');
const mapping = require('../map');
const { EXPLAIN } = require('../explain');
const { CureSession } = require('../session');

const need = (type, id) => ({ type, id, state: id ? 'found' : 'missing' });
const shop = () => ({
  project: 'Shop',
  endpoints: [{ id: 'e1', verb: 'GET', route: '/todo', source: '"/todo"', takes: ['int id'], returns: 'List<Todo>', needs: [need('TodoService', 's1')], models: ['m1'], file: '/p/A.cs', line: 3 },
    { id: 'e2', verb: 'POST', route: null, source: 'address', takes: [], returns: '', needs: [], models: [], file: '/p/A.cs', line: 9 }],
  workers: [{ id: 'w1', name: 'Cleaner', implementation: 'Cleaner', lifetime: 'singleton', needs: [need('IStore', 's2')], usedBy: [], file: '/p/W.cs', line: 1 }],
  services: [{ id: 's1', name: 'TodoService', implementation: 'TodoService', lifetime: 'scoped', needs: [need('IStore', 's2'), { type: 'HttpClient', state: 'outside' }], usedBy: ['e1'], file: '/p/S.cs', line: 4 },
    { id: 's2', name: 'IStore', implementation: 'SqlStore', lifetime: 'singleton', needs: [need('IGone')], usedBy: ['s1', 'w1'], file: '/p/S.cs', line: 8 },
    { id: 's3', name: 'Nobody', implementation: 'Nobody', lifetime: 'unknown', needs: [], usedBy: [], file: '/p/S.cs', line: 12 }],
  models: [{ id: 'm1', name: 'Todo', kind: 'record', members: ['int Id'], usedBy: ['e1'], file: '/p/T.cs', line: 2 }],
  notes: [{ id: '', message: 'The address address cannot be read', file: '/p/A.cs', line: 9 }],
});
const kids = (rows, label) => rows.find(r => r.label === label).children();

test('pohon: endpoint menuju service, lalu penyimpanan, lalu yang tidak tersedia', () => {
  const rows = mapping.tree(shop());
  assert.deepStrictEqual(rows.map(r => `${r.label} ${r.description}`), ['Endpoints 2', 'Workers 1', 'Services 3', 'Models 1', 'Look at these 1']);
  const endpoints = rows[0].children();
  assert.deepStrictEqual(endpoints.map(r => r.label), ['GET /todo', 'POST address (address not readable)']);
  const inEndpoint = endpoints[0].children();
  assert.deepStrictEqual(inEndpoint.map(r => r.label), ['TodoService', 'Todo']);
  const inService = inEndpoint[0].children();
  assert.deepStrictEqual(inService.map(r => `${r.label}|${r.description}`), ['IStore → SqlStore|singleton', 'HttpClient|from outside this project']);
  assert.deepStrictEqual(inService[0].children().map(r => `${r.label}|${r.description}`), ['IGone|nothing provides it']);
  assert.deepStrictEqual([inService[0].file, inService[0].line], ['/p/S.cs', 8]);
});

test('pohon: dipakai oleh, dan service yang tidak dipakai', () => {
  const services = kids(mapping.tree(shop()), 'Services');
  assert.deepStrictEqual(kids(services.find(r => r.part === 's2').children(), 'Used by').map(r => r.label), ['TodoService', 'Cleaner']);
  assert.match(services.find(r => r.part === 's3').description, /lifetime not readable · not used by anything/);
  assert.deepStrictEqual(mapping.tree(undefined), []);
});

const circle = () => { const m = shop(); m.services[1].needs = [need('TodoService', 's1')]; return m; };

test('lingkaran: pohon dan diagram tetap berhenti', () => {
  let rows = kids(mapping.tree(circle()), 'Services').filter(r => r.part === 's1'), depth = 0;
  while (rows.length > 0 && depth < 50) { rows = rows.flatMap(r => r.leaf ? [] : r.children()).filter(r => r.part?.startsWith('s')); depth++; }
  assert.ok(depth < 10, `kedalaman ${depth}`);
  const d = mapping.layout(circle(), 's1');
  assert.ok(d.nodes.every(n => n.depth <= 3));
  assert.ok(d.edges.some(e => e.back));
});

test('diagram: kolom mengikuti kebutuhan dan kotak tidak bertumpuk', () => {
  const d = mapping.layout(shop(), 'e1');
  const depth = id => d.nodes.find(n => n.id === id).depth;
  assert.deepStrictEqual(['e1', 's1', 's2', 'missing:IGone'].map(depth), [0, 1, 2, 3]);
  const spots = d.nodes.map(n => `${n.x},${n.y}`);
  assert.strictEqual(new Set(spots).size, spots.length);
  assert.ok(d.nodes.every(n => n.x >= 0 && n.y >= 0 && n.x + 210 <= d.width && n.y + 46 <= d.height));
  assert.strictEqual(mapping.layout(shop(), 'gone'), undefined);
  assert.match(mapping.diagramHtml(shop(), 'gone', 'n'), /no longer in the code/);
});

test('diagram: teks dari kode tidak pernah menjadi markup', () => {
  const m = shop();
  m.endpoints[0].route = '/"><img src=x onerror=alert(1)><script>alert(2)</script>';
  m.endpoints[0].id = 'x" onclick="alert(3)';
  m.services[0].usedBy = [];
  const html = mapping.diagramHtml(m, m.endpoints[0].id, 'abc');
  assert.ok(!/<img|onclick="alert/.test(html));
  assert.strictEqual(html.match(/<script/g).length, 1);
  assert.match(html, /default-src 'none'; style-src 'unsafe-inline'; script-src 'nonce-abc'/);
});

test('di atas class: pemakai dan alur, hanya untuk berkas itu', () => {
  assert.deepStrictEqual(mapping.lenses(shop(), '/p/S.cs').map(l => `${l.line} ${l.title}`),
    ['4 used by 1', '4 show flow', '8 used by 2', '8 show flow', '12 not used by anything on the map']);
  assert.deepStrictEqual(mapping.lenses(shop(), '/p/T.cs').map(l => l.title), ['used by 1']);
  assert.deepStrictEqual(mapping.lenses(shop(), '/p/Z.cs'), []);
});

test('setiap diagnostik Cure punya penjelasan dalam dua bahasa', () => {
  const root = path.join(__dirname, '..', '..', '..', 'src');
  const codes = new Set();
  for (const dir of ['Cure.Analyzers', 'Cure.AutoImport'])
    for (const file of fs.readdirSync(path.join(root, dir)).filter(f => f.endsWith('.cs')))
      for (const m of fs.readFileSync(path.join(root, dir, file), 'utf8').matchAll(/"((?:CURE|LAI|CWI|CAP)\d{4})"/g)) codes.add(m[1]);
  assert.ok(codes.size > 20);
  assert.deepStrictEqual([...codes].filter(c => !(EXPLAIN[c]?.length === 2 && EXPLAIN[c].every(x => x.length > 20))), []);
});

test('nama, berkas hasil generate, dan daftar paket', () => {
  const p = path.join(os.tmpdir(), 'P');
  assert.strictEqual(logic.generateName(p, path.join(p, 'Billing', 'Tax'), 'Rate'), 'Billing/Tax/Rate');
  assert.strictEqual(logic.generateName(p, p, 'Todo'), 'Todo');
  for (const bad of ['', '1a', 'a b', 'a;calc', '../x', 'a/', '--project', 'a&b']) assert.ok(!logic.validPieceName(bad), bad);
  assert.ok(logic.validPieceName('Billing/Invoice'));
  assert.ok(logic.validProjectName('my-service'));
  assert.deepStrictEqual(logic.createdFiles('created  Todo/Todo.cs\r\ncreated  Todo/TodoService.cs\nNext: x'), ['Todo/Todo.cs', 'Todo/TodoService.cs']);
  assert.deepStrictEqual(logic.shortNames('       Short name  Package\n  [ ]  Sqlite            Microsoft.Data.Sqlite\n  [x]  Dapper  Dapper  2.1\n'),
    [{ name: 'Sqlite', id: 'Microsoft.Data.Sqlite', present: false }, { name: 'Dapper', id: 'Dapper', present: true }]);
});

test('proyek dari sebuah berkas, dan program untuk debugger', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'cure-ext-'));
  try {
    fs.writeFileSync(path.join(dir, 'cure.json'), '{}');
    fs.writeFileSync(path.join(dir, 'Shop.csproj'), '<Project><AssemblyName>Toko</AssemblyName></Project>');
    fs.mkdirSync(path.join(dir, 'bin', 'Debug', 'net10.0'), { recursive: true });
    fs.writeFileSync(path.join(dir, 'bin', 'Debug', 'net10.0', 'Toko.dll'), '');
    assert.strictEqual(logic.projectOf(path.join(dir, 'A', 'B', 'c.cs')), dir);
    assert.strictEqual(logic.projectOf(path.join(os.tmpdir(), 'c.cs')), undefined);
    assert.strictEqual(logic.debugProgram(dir), path.join(dir, 'bin', 'Debug', 'net10.0', 'Toko.dll'));
  } finally { fs.rmSync(dir, { recursive: true, force: true }); }
});

// A stand-in for the CLI: node running a few lines. It ignores the arguments a session adds.
function session(script, extra) {
  const file = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'cure-ext-')), 'fake.js');
  fs.writeFileSync(file, script);
  const log = { answers: [], problems: [] };
  const s = new CureSession({ exe: process.execPath, project: 'x', cwd: os.tmpdir(), env: { NODE_OPTIONS: `--require "${file.replace(/\\/g, '/')}"` },
    onAnswer: a => log.answers.push(a), onProblem: (kind, detail) => log.problems.push([kind, detail]), ...extra });
  return { s, log, done: () => { s.dispose(); fs.rmSync(path.dirname(file), { recursive: true, force: true }); } };
}
const until = async f => { for (let i = 0; i < 200 && !f(); i++) await new Promise(r => setTimeout(r, 50)); assert.ok(f(), 'waktu habis'); };
const ANSWERS = `require('readline').createInterface({input:process.stdin}).on('line', l => setTimeout(() => console.log(JSON.stringify({ id: l })), 100)).on('close', () => process.exit(0)); setInterval(() => {}, 1e6); throw 0;`
  .replace(' throw 0;', ' process.argv.length = 1; process.on("uncaughtException", () => {});');

test('sesi: banyak permintaan saat sibuk menjadi satu lagi, dan proses berakhir saat ditutup', async () => {
  const { s, log, done } = session(ANSWERS);
  try {
    for (let i = 0; i < 5; i++) s.refresh();
    await until(() => log.answers.length === 2);
    await new Promise(r => setTimeout(r, 300));
    assert.deepStrictEqual(log.answers.map(a => a.id), ['1', '2']);
    const child = s.child;
    s.stop();
    await until(() => child.exitCode !== null || child.signalCode !== null);
    assert.deepStrictEqual(log.problems, []); // asked to stop: not a problem
    s.refresh();
    await until(() => log.answers.length === 3);
  } finally { done(); }
});

test('sesi: berhenti sendiri setelah menganggur', async () => {
  const { s, log, done } = session(ANSWERS, { idleMs: 100 });
  try { s.refresh(); await until(() => log.answers.length === 1 && !s.child); } finally { done(); }
});

test('sesi: cure tidak ada, terlalu lama, atau rusak = satu pesan yang jelas', async () => {
  for (const [script, extra, kind] of [['', { exe: 'cure-yang-tidak-ada' }, 'missing'], ['process.exit(2)', {}, 'old'], ['console.error("boom"); process.exit(1)', {}, 'failed']]) {
    const { s, log, done } = session(script, extra);
    try { s.refresh(); await until(() => log.problems.length === 1); assert.strictEqual(log.problems[0][0], kind); } finally { done(); }
  }
});

test('problem matcher menyerahkan LAI dan CWI kepada penyegaran, kecuali yang hanya dikenal build', () => {
  const matcher = new RegExp(require('../package.json').contributes.problemMatchers[0].pattern.regexp);
  const line = code => `/srv/app/A.cs(7,3): error ${code}: pesan [/srv/app/App.csproj]`;
  for (const code of ['LAI0002', 'CWI0001']) assert.ok(!matcher.test(line(code)), code);
  for (const code of ['LAI9001', 'CWI9001', 'CURE1001', 'CS0246', 'IL2026']) assert.strictEqual(matcher.exec(line(code))[5], code);
});
