// Extension VS Code untuk .NET Cure. Sengaja tipis: semua kerja dilakukan CLI `cure`;
// extension hanya memanggilnya, menaruh diagnostiknya di panel Problems, dan menampilkan manifest.
const vscode = require('vscode');
const path = require('path');
const fs = require('fs');
const logic = require('./logic');

const TARGETS = [
  { label: 'win-x64', description: 'Windows x64' },
  { label: 'linux-x64', description: 'Linux x64 (glibc)' },
  { label: 'linux-arm64', description: 'Linux arm64 (glibc)' },
  { label: 'linux-musl-x64', description: 'Linux x64 (musl/Alpine), kandidat' },
];
const MODES = [
  { label: 'native', description: 'NativeAOT: tanpa .NET Runtime di target (bawaan)' },
  { label: 'self-contained', description: 'CoreCLR dibundel: tanpa .NET Runtime di target, artefak besar' },
  { label: 'framework-dependent', description: 'Butuh .NET Runtime terpasang di target' },
];

let statusItem;
let currentProject; // folder proyek yang dipilih

function config() { return vscode.workspace.getConfiguration('cure'); }

async function findProjects() {
  const files = await vscode.workspace.findFiles('**/cure.json', '**/{bin,obj,artifacts,node_modules}/**', 50);
  return files.map(f => path.dirname(f.fsPath)).filter(dir => fs.readdirSync(dir).some(n => n.endsWith('.csproj')));
}

async function pickProject(force) {
  if (currentProject && !force && fs.existsSync(currentProject)) return currentProject;
  const projects = await findProjects();
  if (projects.length === 0) {
    vscode.window.showWarningMessage('Tidak ada proyek Cure (folder dengan cure.json dan .csproj) di workspace ini. Buat dengan "Cure: Proyek baru…".');
    return undefined;
  }
  if (projects.length === 1 && !force) { currentProject = projects[0]; refreshStatus(); return currentProject; }
  const picked = await vscode.window.showQuickPick(
    projects.map(p => ({ label: path.basename(p), description: p })), { placeHolder: 'Proyek Cure yang dipakai' });
  if (!picked) return undefined;
  currentProject = picked.description;
  refreshStatus();
  return currentProject;
}

function refreshStatus() {
  if (!statusItem) return;
  const target = config().get('target') || 'target?';
  const project = currentProject ? path.basename(currentProject) + ' · ' : '';
  statusItem.text = `$(package) Cure: ${project}${target} · ${config().get('mode')}`;
  statusItem.tooltip = 'Klik untuk memilih target publish (RID)';
  statusItem.show();
}

// Menjalankan `cure` sebagai Task supaya keluarannya terbaca problem matcher `$cure`.
async function runCure(name, args, cwd, options = {}) {
  const exe = config().get('path') || 'cure';
  const execution = new vscode.ProcessExecution(exe, args, { cwd });
  const task = new vscode.Task({ type: 'cure', command: args[0] }, vscode.TaskScope.Workspace, name, 'cure', execution,
    options.noMatcher ? [] : ['$cure']);
  task.presentationOptions = { reveal: vscode.TaskRevealKind.Always, panel: vscode.TaskPanelKind.Dedicated, clear: true };
  task.isBackground = false;
  const started = await vscode.tasks.executeTask(task);
  return new Promise(resolve => {
    const sub = vscode.tasks.onDidEndTaskProcess(e => {
      if (e.execution === started) { sub.dispose(); resolve(e.exitCode); }
    });
  });
}

async function inProject(name, args, options) {
  const dir = await pickProject(false);
  if (!dir) return undefined;
  return { dir, code: await runCure(name, args, dir, options) };
}

async function selectTarget() {
  const picked = await vscode.window.showQuickPick(TARGETS, { placeHolder: 'Target publish (RID). Target selalu eksplisit.' });
  if (!picked) return undefined;
  await config().update('target', picked.label, vscode.ConfigurationTarget.Workspace);
  refreshStatus();
  return picked.label;
}

async function selectMode() {
  const picked = await vscode.window.showQuickPick(MODES, { placeHolder: 'Mode deploy' });
  if (!picked) return undefined;
  await config().update('mode', picked.label, vscode.ConfigurationTarget.Workspace);
  refreshStatus();
  return picked.label;
}

async function publish() {
  const dir = await pickProject(false);
  if (!dir) return;
  const target = config().get('target') || await selectTarget();
  if (!target) return;
  const mode = config().get('mode') || 'native';
  const args = logic.publishArgs(target, mode, config().get('allowFallback'));
  const code = await runCure(`publish ${target}`, args, dir);
  const message = logic.explainExit('publish', code);
  if (code === 0) {
    const manifest = logic.findManifests(dir).find(m => m.includes(path.join('publish', target)));
    const pick = await vscode.window.showInformationMessage(message, 'Laporan', 'Smoke');
    if (pick === 'Laporan' && manifest) showReport(vscode.Uri.file(manifest));
    if (pick === 'Smoke' && manifest) runCure('smoke', ['smoke', '--publish-dir', path.dirname(manifest)], dir, { noMatcher: true });
  } else if (code === 3) {
    const pick = await vscode.window.showErrorMessage(message, 'Lihat Problems');
    if (pick) vscode.commands.executeCommand('workbench.actions.view.problems');
  } else {
    vscode.window.showErrorMessage(message);
  }
  return code;
}

async function smoke() {
  const dir = await pickProject(false);
  if (!dir) return;
  const manifests = logic.findManifests(dir);
  if (manifests.length === 0) { vscode.window.showWarningMessage('Belum ada hasil publish (cure-publish.json). Jalankan "Cure: Publish" dulu.'); return; }
  const picked = manifests.length === 1 ? { description: manifests[0] } : await vscode.window.showQuickPick(
    manifests.map(m => ({ label: path.relative(dir, path.dirname(m)), description: m })), { placeHolder: 'Hasil publish yang diuji' });
  if (!picked) return;
  const code = await runCure('smoke', ['smoke', '--publish-dir', path.dirname(picked.description)], dir, { noMatcher: true });
  const status = logic.readManifest(picked.description)?.cleanEnvironmentTest?.status;
  const text = `Smoke: ${status ?? 'tidak tercatat'} (kode ${code}).`;
  if (status === 'passed-clean') vscode.window.showInformationMessage(text);
  else vscode.window.showWarningMessage(text + ' "passed-clean" hanya diberikan bila lingkungan terbukti tanpa .NET.');
}

async function newProject() {
  const kind = await vscode.window.showQuickPick(['api', 'worker', 'console'], { placeHolder: 'Jenis proyek' });
  if (!kind) return;
  const name = await vscode.window.showInputBox({
    prompt: 'Nama proyek', validateInput: v => logic.validProjectName(v) ? undefined : 'Huruf, angka, titik, garis bawah; diawali huruf.' });
  if (!name) return;
  let parent = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
  // Workspace yang dibuka adalah sebuah proyek: buat di sampingnya, jangan bersarang di dalamnya.
  if (parent && fs.readdirSync(parent).some(n => n.endsWith('.csproj'))) parent = path.dirname(parent);
  if (!parent) {
    const chosen = await vscode.window.showOpenDialog({ canSelectFolders: true, canSelectFiles: false, openLabel: 'Buat di sini' });
    if (!chosen) return;
    parent = chosen[0].fsPath;
  }
  const args = ['new', kind, name];
  if (kind === 'console') {
    const auto = await vscode.window.showQuickPick(['Tidak', 'Ya'], { placeHolder: 'Aktifkan AutoImport?' });
    if (auto === 'Ya') args.push('--autoimport');
  }
  const code = await runCure(`new ${name}`, args, parent, { noMatcher: true });
  if (code !== 0) { vscode.window.showErrorMessage(logic.explainExit('new', code)); return; }
  const dir = path.join(parent, name);
  const inside = (vscode.workspace.workspaceFolders ?? []).some(f => logic.isInside(f.uri.fsPath, dir));
  if (inside) {
    currentProject = dir; refreshStatus();
    const program = path.join(dir, 'Program.cs');
    if (fs.existsSync(program)) vscode.window.showTextDocument(vscode.Uri.file(program));
  } else {
    const pick = await vscode.window.showInformationMessage(`Proyek '${name}' dibuat di ${dir}.`, 'Buka folder', 'Buka di jendela baru');
    if (pick) vscode.commands.executeCommand('vscode.openFolder', vscode.Uri.file(dir), { forceNewWindow: pick === 'Buka di jendela baru' });
  }
  return dir;
}

function showReport(uri) {
  const file = uri?.fsPath ?? vscode.window.activeTextEditor?.document.uri.fsPath;
  const manifest = file && path.basename(file) === 'cure-publish.json' ? logic.readManifest(file) : undefined;
  if (!manifest) {
    vscode.window.showWarningMessage('Buka atau pilih berkas cure-publish.json dulu.');
    return;
  }
  const panel = vscode.window.createWebviewPanel('cureReport', `Cure: ${manifest.applicationName} ${manifest.runtimeIdentifier}`,
    vscode.ViewColumn.Beside, { enableScripts: false });
  panel.webview.html = logic.reportHtml(manifest);
}

function activate(context) {
  statusItem = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 50);
  statusItem.command = 'cure.selectTarget';
  context.subscriptions.push(statusItem);
  findProjects().then(p => { if (p.length > 0) { if (p.length === 1) currentProject = p[0]; refreshStatus(); } });
  context.subscriptions.push(vscode.workspace.onDidChangeConfiguration(e => { if (e.affectsConfiguration('cure')) refreshStatus(); }));

  const register = (id, fn) => context.subscriptions.push(vscode.commands.registerCommand(id, fn));
  register('cure.new', newProject);
  register('cure.build', () => inProject('build', ['build']));
  register('cure.test', () => inProject('test', ['test']));
  register('cure.dev', () => inProject('dev', ['dev']));
  register('cure.diagnostics', () => inProject('diagnostics', ['diagnostics', '--verbose']));
  register('cure.doctor', async () => {
    const dir = currentProject ?? vscode.workspace.workspaceFolders?.[0]?.uri.fsPath ?? process.cwd();
    await runCure('doctor', ['doctor'], dir, { noMatcher: true });
  });
  register('cure.publish', publish);
  register('cure.smoke', smoke);
  register('cure.selectTarget', selectTarget);
  register('cure.selectMode', selectMode);
  register('cure.selectProject', () => pickProject(true));
  register('cure.showReport', showReport);
}

function deactivate() {}

module.exports = { activate, deactivate };
