// Pure logic (no VS Code API) so it can be tested with `node --test`.
const fs = require('fs');
const path = require('path');

// English is the default. Indonesian is used when VS Code's display language is Indonesian,
// or when the `cure.language` setting asks for it.
let indonesian = false;
function setLanguage(lang) { indonesian = /^id([-_]|$)/i.test(lang || ''); }
function language() { return indonesian ? 'id' : 'en'; }
function t(en, id) { return indonesian ? id : en; }

function resolveLanguage(setting, displayLanguage) {
  if (setting === 'en' || setting === 'id') return setting;
  return /^id([-_]|$)/i.test(displayLanguage || '') ? 'id' : 'en';
}

const EXIT = {
  0: ['succeeded', 'berhasil'],
  1: ['failed', 'gagal'],
  2: ['wrong usage (option or argument)', 'pemakaian salah (opsi/argumen)'],
  3: ['the application is not NativeAOT-compatible yet; the mode is not lowered automatically', 'aplikasi belum kompatibel dengan NativeAOT; mode tidak diturunkan otomatis'],
  4: ['the target is not supported from this host (NativeAOT cannot cross operating systems)', 'target tidak didukung dari host ini (NativeAOT tidak bisa lintas OS)'],
  5: ['native toolchain not found; run "Cure: Doctor"', 'toolchain native tidak ditemukan; jalankan "Cure: Doctor"'],
  6: ['build failed', 'build gagal'],
  7: ['the smoke test failed or could not be run', 'uji asap gagal atau tidak bisa dijalankan'],
};

function explainExit(command, code) {
  const meaning = EXIT[code] ? t(...EXIT[code]) : t('unknown code', 'kode tidak dikenal');
  return `cure ${command}: ${meaning} (${t('code', 'kode')} ${code}).`;
}

function publishArgs(target, mode, allowFallback) {
  const args = ['publish', '--target', target, '--mode', mode || 'native'];
  // A fallback only makes sense from native, and only to self-contained.
  if (allowFallback && (mode || 'native') === 'native') args.push('--allow-fallback', 'self-contained');
  return args;
}

function validProjectName(value) {
  return /^[A-Za-z][A-Za-z0-9_.-]*$/.test(value || ''); // the rule of 'cure new'
}

/// The folder of the Cure project a file belongs to: the nearest one up with cure.json and a .csproj.
function projectOf(file) {
  for (let dir = path.dirname(file); ; dir = path.dirname(dir)) {
    try { if (fs.existsSync(path.join(dir, 'cure.json')) && fs.readdirSync(dir).some(n => n.endsWith('.csproj'))) return dir; } catch { /* a folder that just went away */ }
    if (path.dirname(dir) === dir) return undefined;
  }
}

/// The name 'cure generate' gets for something typed on a folder: 'Invoice' on Billing/ is Billing/Invoice.
function generateName(project, folder, typed) {
  const below = path.relative(project, folder).split(path.sep).filter(Boolean);
  return below[0] === '..' || typed.includes('/') ? typed : [...below, typed].join('/');
}

function validPieceName(value) {
  return /^[A-Za-z][A-Za-z0-9]*([_-][A-Za-z0-9]+)*(\/[A-Za-z][A-Za-z0-9]*([_-][A-Za-z0-9]+)*)*$/.test(value || '');
}

/// The files that 'cure generate' says it made.
function createdFiles(output) {
  return [...output.matchAll(/^(?:created|dibuat)\s{2}(\S.*?)\r?$/gm)].map(m => m[1]);
}

/// The short names in the table of 'cure list --all'.
function shortNames(output) {
  return [...output.matchAll(/^\s+\[(.)\]\s+(\S+)\s+(\S+)/gm)].map(m => ({ name: m[2], id: m[3], present: m[1] !== ' ' }));
}

/// The program of the last Debug build, which the debugger starts.
function debugProgram(projectDir) {
  const project = fs.readdirSync(projectDir).find(n => n.endsWith('.csproj'));
  if (!project) return undefined;
  const given = /<AssemblyName>\s*([^<$]+?)\s*<\/AssemblyName>/.exec(fs.readFileSync(path.join(projectDir, project), 'utf8'));
  const name = (given ? given[1] : project.slice(0, -'.csproj'.length)) + '.dll';
  const found = [];
  const walk = (dir, depth) => {
    if (depth > 3 || !fs.existsSync(dir)) return;
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      if (entry.isDirectory()) walk(path.join(dir, entry.name), depth + 1);
      else if (entry.name === name) found.push(path.join(dir, entry.name));
    }
  };
  walk(path.join(projectDir, 'bin', 'Debug'), 0);
  return found.sort((a, b) => fs.statSync(b).mtimeMs - fs.statSync(a).mtimeMs)[0];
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
  const none = t('none', 'tidak ada');
  const notRun = t('not run yet', 'belum dijalankan');
  const list = items => (items && items.length) ? `<ul>${items.map(i => `<li>${escapeHtml(i)}</li>`).join('')}</ul>` : `<p class="muted">${none}</p>`;
  const yesNo = v => v ? t('yes', 'ya') : t('no', 'tidak');
  return `<!DOCTYPE html><html lang="${language()}"><head><meta charset="utf-8">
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
${m.fallbackReason ? `<span class="pill warn">${t('fallback from', 'fallback dari')} ${escapeHtml(m.requestedDeploymentMode)}</span>` : ''}
<span class="pill ${testClass}">${t('clean test', 'uji bersih')}: ${escapeHtml(test?.status ?? notRun)}</span></p>
${m.fallbackReason ? `<p class="warn">${t('Fallback reason', 'Alasan fallback')}: ${escapeHtml(m.fallbackReason)}</p>` : ''}
<h2>${t('Size (measured from the publish directory)', 'Ukuran (terukur dari direktori publish)')}</h2>
<table>${rows}
<tr><th>Total</th><th class="num">${formatBytes(m.totalBytes ?? 0)}</th><th></th></tr>
<tr><td>${t('Main executable', 'Executable utama')}</td><td class="num">${formatBytes(m.mainExecutableBytes ?? 0)}</td><td></td></tr></table>
<h2>${t('Deployment contract', 'Kontrak deploy')}</h2>
<table>
<tr><td>${t('Needs a .NET Runtime installed on the target', 'Butuh .NET Runtime terpasang di target')}</td><td>${yesNo(m.requiresInstalledDotnetRuntime)}</td></tr>
<tr><td>${t('Carries CoreCLR / JIT', 'Membawa CoreCLR / JIT')}</td><td>${yesNo(m.requiresCoreClr)} / ${yesNo(m.requiresJit)}</td></tr>
<tr><td>Trimming</td><td>${escapeHtml(m.trimming)}</td></tr>
<tr><td>ReadyToRun / single-file</td><td>${yesNo(m.readyToRun)} / ${yesNo(m.singleFile)}</td></tr>
<tr><td>${t('Invariant globalization', 'Globalisasi invarian')}</td><td>${yesNo(m.invariantGlobalization)}</td></tr>
<tr><td>${t('Quality profile / optimisation', 'Profil mutu / optimasi')}</td><td>${escapeHtml(m.qualityProfile)} / ${escapeHtml(m.optimizationPolicy)}</td></tr>
<tr><td>${t('Build host / SDK', 'Host build / SDK')}</td><td>${escapeHtml(m.buildHost)} / ${escapeHtml(m.sdkVersion)}</td></tr>
</table>
<h2>${t('ABI assumptions', 'Asumsi ABI')}</h2>${list(m.abiAssumptions)}
<h2>${t('Dependencies outside the artifact', 'Dependensi di luar artefak')}</h2>${list(m.externalAssumptions)}
<h2>${t('Native libraries', 'Pustaka native')} (${escapeHtml(m.nativeDependencyDiscovery)})</h2>${list(m.nativeDependencies)}
<h2>${t('Clean-environment test', 'Uji lingkungan bersih')}</h2>
<p>${escapeHtml(test?.status ?? notRun)}${test?.environment ? ` ${t('in', 'di')} ${escapeHtml(test.environment)}` : ''}</p>
${test?.detail ? `<p class="muted">${escapeHtml(test.detail)}</p>` : ''}
</body></html>`;
}

module.exports = {
  setLanguage, language, resolveLanguage, t,
  projectOf, generateName, validPieceName, createdFiles, shortNames, debugProgram,
  isInside, explainExit, publishArgs, validProjectName, findManifests, readManifest, formatBytes, sizeByCategory, reportHtml, escapeHtml,
};
