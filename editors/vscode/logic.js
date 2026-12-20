// Logika murni (tanpa API VS Code) supaya bisa diuji dengan `node --test`.
const fs = require('fs');
const path = require('path');

const EXIT = {
  0: 'berhasil',
  1: 'gagal',
  2: 'pemakaian salah (opsi/argumen)',
  3: 'aplikasi belum kompatibel dengan NativeAOT; mode tidak diturunkan otomatis',
  4: 'target tidak didukung dari host ini (NativeAOT tidak bisa lintas OS)',
  5: 'toolchain native tidak ditemukan; jalankan "Cure: Doctor"',
  6: 'build gagal',
  7: 'uji asap gagal atau tidak bisa dijalankan',
};

function explainExit(command, code) {
  const meaning = EXIT[code] ?? 'kode tidak dikenal';
  return `cure ${command}: ${meaning} (kode ${code}).`;
}

function publishArgs(target, mode, allowFallback) {
  const args = ['publish', '--target', target, '--mode', mode || 'native'];
  // Fallback hanya masuk akal dari native, dan hanya ke self-contained.
  if (allowFallback && (mode || 'native') === 'native') args.push('--allow-fallback', 'self-contained');
  return args;
}

function validProjectName(value) {
  return /^[A-Za-z][A-Za-z0-9_.]*$/.test(value || '');
}

function isInside(parent, child) {
  const rel = path.relative(parent, child);
  return rel === '' || (!rel.startsWith('..') && !path.isAbsolute(rel));
}

function findManifests(projectDir) {
  const root = path.join(projectDir, 'artifacts');
  const found = [];
  const walk = (dir, depth) => {
    if (depth > 5 || !fs.existsSync(dir)) return;
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) walk(full, depth + 1);
      else if (entry.name === 'cure-publish.json') found.push(full);
    }
  };
  walk(root, 0);
  return found.sort((a, b) => fs.statSync(b).mtimeMs - fs.statSync(a).mtimeMs);
}

function readManifest(file) {
  try { return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '')); }
  catch { return undefined; }
}

function formatBytes(bytes) {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(2)} KB`;
  return `${(bytes / 1024 / 1024).toFixed(2)} MB`;
}

function sizeByCategory(manifest) {
  const totals = new Map();
  for (const a of manifest.artifacts ?? []) totals.set(a.category, (totals.get(a.category) ?? 0) + a.bytes);
  return [...totals.entries()].sort((a, b) => b[1] - a[1]);
}

function escapeHtml(text) {
  return String(text ?? '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
}

function reportHtml(m) {
  const total = m.totalBytes || 1;
  const rows = sizeByCategory(m).map(([category, bytes]) => `
    <tr><td>${escapeHtml(category)}</td><td class="num">${formatBytes(bytes)}</td>
    <td class="bar"><div style="width:${Math.max(1, Math.round(bytes / total * 100))}%"></div></td></tr>`).join('');
  const test = m.cleanEnvironmentTest;
  const testClass = test?.status === 'passed-clean' ? 'ok' : test?.status === 'failed' ? 'bad' : 'warn';
  const list = items => (items && items.length) ? `<ul>${items.map(i => `<li>${escapeHtml(i)}</li>`).join('')}</ul>` : '<p class="muted">tidak ada</p>';
  const yesNo = v => v ? 'ya' : 'tidak';
  return `<!DOCTYPE html><html lang="id"><head><meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline';">
<style>
  body { font-family: var(--vscode-font-family); color: var(--vscode-foreground); padding: 16px 24px; line-height: 1.5; }
  h1 { font-size: 1.4em; margin-bottom: 0; } h2 { font-size: 1.05em; margin-top: 1.6em; }
  .muted { opacity: .7; } table { border-collapse: collapse; width: 100%; max-width: 720px; }
  td, th { padding: 4px 12px 4px 0; text-align: left; vertical-align: top; } .num { text-align: right; white-space: nowrap; font-variant-numeric: tabular-nums; }
  .bar { width: 45%; } .bar div { height: 10px; background: var(--vscode-charts-blue); border-radius: 2px; }
  .pill { display: inline-block; padding: 1px 8px; border-radius: 10px; border: 1px solid currentColor; font-size: .9em; }
  .ok { color: var(--vscode-charts-green); } .warn { color: var(--vscode-charts-yellow); } .bad { color: var(--vscode-charts-red); }
</style></head><body>
<h1>${escapeHtml(m.applicationName)} <span class="muted">${escapeHtml(m.runtimeIdentifier)}</span></h1>
<p><span class="pill">${escapeHtml(m.deploymentMode)}</span>
${m.fallbackReason ? `<span class="pill warn">fallback dari ${escapeHtml(m.requestedDeploymentMode)}</span>` : ''}
<span class="pill ${testClass}">uji bersih: ${escapeHtml(test?.status ?? 'belum dijalankan')}</span></p>
${m.fallbackReason ? `<p class="warn">Alasan fallback: ${escapeHtml(m.fallbackReason)}</p>` : ''}
<h2>Ukuran (terukur dari direktori publish)</h2>
<table>${rows}
<tr><th>Total</th><th class="num">${formatBytes(m.totalBytes ?? 0)}</th><th></th></tr>
<tr><td>Executable utama</td><td class="num">${formatBytes(m.mainExecutableBytes ?? 0)}</td><td></td></tr></table>
<h2>Kontrak deploy</h2>
<table>
<tr><td>Butuh .NET Runtime terpasang di target</td><td>${yesNo(m.requiresInstalledDotnetRuntime)}</td></tr>
<tr><td>Membawa CoreCLR / JIT</td><td>${yesNo(m.requiresCoreClr)} / ${yesNo(m.requiresJit)}</td></tr>
<tr><td>Trimming</td><td>${escapeHtml(m.trimming)}</td></tr>
<tr><td>ReadyToRun / single-file</td><td>${yesNo(m.readyToRun)} / ${yesNo(m.singleFile)}</td></tr>
<tr><td>Globalisasi invarian</td><td>${yesNo(m.invariantGlobalization)}</td></tr>
<tr><td>Profil mutu / optimasi</td><td>${escapeHtml(m.qualityProfile)} / ${escapeHtml(m.optimizationPolicy)}</td></tr>
<tr><td>Host build / SDK</td><td>${escapeHtml(m.buildHost)} / ${escapeHtml(m.sdkVersion)}</td></tr>
</table>
<h2>Asumsi ABI</h2>${list(m.abiAssumptions)}
<h2>Dependensi di luar artefak</h2>${list(m.externalAssumptions)}
<h2>Pustaka native (${escapeHtml(m.nativeDependencyDiscovery)})</h2>${list(m.nativeDependencies)}
<h2>Uji lingkungan bersih</h2>
<p>${escapeHtml(test?.status ?? 'belum dijalankan')}${test?.environment ? ` di ${escapeHtml(test.environment)}` : ''}</p>
${test?.detail ? `<p class="muted">${escapeHtml(test.detail)}</p>` : ''}
</body></html>`;
}

module.exports = { isInside, explainExit, publishArgs, validProjectName, findManifests, readManifest, formatBytes, sizeByCategory, reportHtml, escapeHtml };
