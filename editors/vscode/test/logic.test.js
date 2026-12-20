const test = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const logic = require('../logic');
const pkg = require('../package.json');

const matcher = new RegExp(pkg.contributes.problemMatchers[0].pattern.regexp);

test('problem matcher: peringatan analyzer dengan kolom', () => {
  const m = matcher.exec("C:\\kerja\\Halo\\Bad.cs(5,50): warning CURE1001: '.Result' memblokir thread sampai task selesai; gunakan await (https://x) [C:\\kerja\\Halo\\Halo.csproj]");
  assert.deepStrictEqual(m.slice(1, 7), ['C:\\kerja\\Halo\\Bad.cs', '5', '50', 'warning', 'CURE1001', "'.Result' memblokir thread sampai task selesai; gunakan await (https://x)"]);
});

test('problem matcher: error strict dan baris menjorok', () => {
  const m = matcher.exec('  /srv/app/Bad.cs(7,30): error CURE1002: Metode async void [/srv/app/App.csproj]');
  assert.strictEqual(m[1], '/srv/app/Bad.cs');
  assert.strictEqual(m[4], 'error');
  assert.strictEqual(m[5], 'CURE1002');
});

test('problem matcher: peringatan ILC tanpa kolom ("Trim analysis warning")', () => {
  const m = matcher.exec('  C:\\kerja\\Halo\\Program.cs(13): Trim analysis warning IL2026: Program.Main(): Using member X [C:\\kerja\\Halo\\Halo.csproj]');
  assert.strictEqual(m[1], 'C:\\kerja\\Halo\\Program.cs');
  assert.strictEqual(m[2], '13');
  assert.strictEqual(m[3], undefined);
  assert.strictEqual(m[5], 'IL2026');
});

test('problem matcher: baris biasa tidak cocok', () => {
  assert.strictEqual(matcher.exec('  Halo -> C:\\kerja\\Halo\\bin\\Debug\\net10.0\\Halo.dll'), null);
  assert.strictEqual(matcher.exec('error: Aplikasi belum kompatibel dengan NativeAOT: 4 penghalang.'), null);
});

test('publishArgs: fallback hanya dari native dan hanya bila diminta', () => {
  assert.deepStrictEqual(logic.publishArgs('win-x64', 'native', false), ['publish', '--target', 'win-x64', '--mode', 'native']);
  assert.deepStrictEqual(logic.publishArgs('win-x64', 'native', true), ['publish', '--target', 'win-x64', '--mode', 'native', '--allow-fallback', 'self-contained']);
  assert.deepStrictEqual(logic.publishArgs('linux-x64', 'self-contained', true), ['publish', '--target', 'linux-x64', '--mode', 'self-contained']);
});

test('explainExit mengenal kode keluar cure', () => {
  assert.match(logic.explainExit('publish', 3), /NativeAOT/);
  assert.match(logic.explainExit('publish', 4), /cross operating systems/);
  assert.match(logic.explainExit('publish', 99), /unknown code/);
});

test('bahasa: Inggris default, Indonesia bila diminta atau VS Code berbahasa Indonesia', () => {
  assert.strictEqual(logic.resolveLanguage('auto', 'en'), 'en');
  assert.strictEqual(logic.resolveLanguage('auto', 'id'), 'id');
  assert.strictEqual(logic.resolveLanguage(undefined, 'ja'), 'en');
  assert.strictEqual(logic.resolveLanguage('id', 'en'), 'id');
  assert.strictEqual(logic.resolveLanguage('en', 'id'), 'en');
  assert.strictEqual(logic.language(), 'en');
  assert.match(logic.explainExit('publish', 6), /build failed \(code 6\)/);
  logic.setLanguage('id');
  try {
    assert.match(logic.explainExit('publish', 6), /build gagal \(kode 6\)/);
    assert.match(logic.reportHtml({ artifacts: [] }), /Kontrak deploy/);
  } finally { logic.setLanguage('en'); }
  assert.match(logic.reportHtml({ artifacts: [] }), /Deployment contract/);
});

test('validProjectName menolak nama yang berbahaya untuk baris perintah', () => {
  assert.ok(logic.validProjectName('Halo.Api_2'));
  for (const bad of ['', '2Halo', 'Halo Api', 'Halo;rm', '../Halo', 'Halo&calc']) assert.ok(!logic.validProjectName(bad), bad);
});

test('findManifests dan reportHtml: manifest nyata, teks di-escape', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'cure-ext-'));
  try {
    const out = path.join(dir, 'artifacts', 'publish', 'win-x64', 'native-aot');
    fs.mkdirSync(out, { recursive: true });
    const manifest = {
      applicationName: '<script>alert(1)</script>', runtimeIdentifier: 'win-x64', deploymentMode: 'native-aot',
      totalBytes: 3000, mainExecutableBytes: 2000,
      artifacts: [{ path: 'a.exe', bytes: 2000, category: 'MainExecutable' }, { path: 'a.pdb', bytes: 1000, category: 'Symbols' }],
      cleanEnvironmentTest: { status: 'passed-unclean', environment: 'host' },
    };
    fs.writeFileSync(path.join(out, 'cure-publish.json'), '\uFEFF' + JSON.stringify(manifest));
    const found = logic.findManifests(dir);
    assert.strictEqual(found.length, 1);
    const html = logic.reportHtml(logic.readManifest(found[0]));
    assert.ok(!html.includes('<script>alert(1)</script>'));
    assert.ok(html.includes('&lt;script&gt;'));
    assert.ok(html.includes('passed-unclean'));
    assert.deepStrictEqual(logic.sizeByCategory(manifest), [['MainExecutable', 2000], ['Symbols', 1000]]);
  } finally { fs.rmSync(dir, { recursive: true, force: true }); }
});
test('isInside: di dalam, sama, di samping, dan awalan nama yang mirip', () => {
  const root = path.join(os.tmpdir(), 'kerja');
  assert.ok(logic.isInside(root, path.join(root, 'Halo')));
  assert.ok(logic.isInside(root, root));
  assert.ok(!logic.isInside(path.join(root, 'Halo'), path.join(root, 'Baru')));
  assert.ok(!logic.isInside(path.join(root, 'Halo'), path.join(root, 'HaloDua')));
});