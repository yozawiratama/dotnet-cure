// VS Code extension for .NET Cure. Deliberately thin: the `cure` CLI does all the work;
// the extension only calls it, puts its diagnostics in the Problems panel, and shows the manifest.
const vscode = require('vscode');
const path = require('path');
const fs = require('fs');
const logic = require('./logic');

const t = logic.t;

const targets = () => [
  { label: 'win-x64', description: 'Windows x64' },
  { label: 'linux-x64', description: 'Linux x64 (glibc)' },
  { label: 'linux-arm64', description: 'Linux arm64 (glibc)' },
  { label: 'linux-musl-x64', description: t('Linux x64 (musl/Alpine), candidate', 'Linux x64 (musl/Alpine), kandidat') },
];
const modes = () => [
  { label: 'native', description: t('NativeAOT: no .NET Runtime on the target (default)', 'NativeAOT: tanpa .NET Runtime di target (bawaan)') },
  { label: 'self-contained', description: t('CoreCLR bundled: no .NET Runtime on the target, large artifact', 'CoreCLR dibundel: tanpa .NET Runtime di target, artefak besar') },
  { label: 'framework-dependent', description: t('Needs a .NET Runtime installed on the target', 'Butuh .NET Runtime terpasang di target') },
];

let statusItem;
let currentProject; // the selected project folder

function config() { return vscode.workspace.getConfiguration('cure'); }

function applyLanguage() {
  logic.setLanguage(logic.resolveLanguage(config().get('language'), vscode.env.language));
}

async function findProjects() {
  const files = await vscode.workspace.findFiles('**/cure.json', '**/{bin,obj,artifacts,node_modules}/**', 50);
  return files.map(f => path.dirname(f.fsPath)).filter(dir => fs.readdirSync(dir).some(n => n.endsWith('.csproj')));
}

async function pickProject(force) {
  if (currentProject && !force && fs.existsSync(currentProject)) return currentProject;
  const projects = await findProjects();
  if (projects.length === 0) {
    vscode.window.showWarningMessage(t(
      'No Cure project (a folder with cure.json and a .csproj) in this workspace. Create one with "Cure: New project…".',
      'Tidak ada proyek Cure (folder dengan cure.json dan .csproj) di workspace ini. Buat dengan "Cure: Proyek baru…".'));
    return undefined;
  }
  if (projects.length === 1 && !force) { currentProject = projects[0]; refreshStatus(); return currentProject; }
  const picked = await vscode.window.showQuickPick(
    projects.map(p => ({ label: path.basename(p), description: p })), { placeHolder: t('Cure project to use', 'Proyek Cure yang dipakai') });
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
  statusItem.tooltip = t('Click to choose the publish target (RID)', 'Klik untuk memilih target publish (RID)');
  statusItem.show();
}

// Runs `cure` as a Task so that the `$cure` problem matcher reads its output.
async function runCure(name, args, cwd, options = {}) {
  const exe = config().get('path') || 'cure';
  // The CLI speaks the same language as the extension.
  const execution = new vscode.ProcessExecution(exe, args, { cwd, env: { CURE_LANG: logic.language() } });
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
  const picked = await vscode.window.showQuickPick(targets(),
    { placeHolder: t('Publish target (RID). The target is always explicit.', 'Target publish (RID). Target selalu eksplisit.') });
  if (!picked) return undefined;
  await config().update('target', picked.label, vscode.ConfigurationTarget.Workspace);
  refreshStatus();
  return picked.label;
}

async function selectMode() {
  const picked = await vscode.window.showQuickPick(modes(), { placeHolder: t('Deployment mode', 'Mode deploy') });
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
    const report = t('Report', 'Laporan');
    const pick = await vscode.window.showInformationMessage(message, report, 'Smoke');
    if (pick === report && manifest) showReport(vscode.Uri.file(manifest));
    if (pick === 'Smoke' && manifest) runCure('smoke', ['smoke', '--publish-dir', path.dirname(manifest)], dir, { noMatcher: true });
  } else if (code === 3) {
    const pick = await vscode.window.showErrorMessage(message, t('Show Problems', 'Lihat Problems'));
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
  if (manifests.length === 0) {
    vscode.window.showWarningMessage(t(
      'No publish output yet (cure-publish.json). Run "Cure: Publish" first.',
      'Belum ada hasil publish (cure-publish.json). Jalankan "Cure: Publish" dulu.'));
    return;
  }
  const picked = manifests.length === 1 ? { description: manifests[0] } : await vscode.window.showQuickPick(
    manifests.map(m => ({ label: path.relative(dir, path.dirname(m)), description: m })),
    { placeHolder: t('Publish output to test', 'Hasil publish yang diuji') });
  if (!picked) return;
  const code = await runCure('smoke', ['smoke', '--publish-dir', path.dirname(picked.description)], dir, { noMatcher: true });
  const status = logic.readManifest(picked.description)?.cleanEnvironmentTest?.status;
  const text = `Smoke: ${status ?? t('not recorded', 'tidak tercatat')} (${t('code', 'kode')} ${code}).`;
  if (status === 'passed-clean') vscode.window.showInformationMessage(text);
  else vscode.window.showWarningMessage(text + t(
    ' "passed-clean" is only given when the environment is proven to have no .NET.',
    ' "passed-clean" hanya diberikan bila lingkungan terbukti tanpa .NET.'));
}

async function newProject() {
  const kind = await vscode.window.showQuickPick(['api', 'worker', 'console'], { placeHolder: t('Project kind', 'Jenis proyek') });
  if (!kind) return;
  const name = await vscode.window.showInputBox({
    prompt: t('Project name', 'Nama proyek'),
    validateInput: v => logic.validProjectName(v) ? undefined
      : t('Letters, digits, dots, underscores; start with a letter.', 'Huruf, angka, titik, garis bawah; diawali huruf.') });
  if (!name) return;
  let parent = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
  // The opened workspace is itself a project: create next to it, never nested inside it.
  if (parent && fs.readdirSync(parent).some(n => n.endsWith('.csproj'))) parent = path.dirname(parent);
  if (!parent) {
    const chosen = await vscode.window.showOpenDialog({ canSelectFolders: true, canSelectFiles: false, openLabel: t('Create here', 'Buat di sini') });
    if (!chosen) return;
    parent = chosen[0].fsPath;
  }
  const args = ['new', kind, name];
  if (kind === 'console') {
    const yes = t('Yes', 'Ya');
    const auto = await vscode.window.showQuickPick([t('No', 'Tidak'), yes], { placeHolder: t('Turn on AutoImport?', 'Aktifkan AutoImport?') });
    if (auto === yes) args.push('--autoimport');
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
    const newWindow = t('Open in new window', 'Buka di jendela baru');
    const pick = await vscode.window.showInformationMessage(
      t(`Project '${name}' created in ${dir}.`, `Proyek '${name}' dibuat di ${dir}.`), t('Open folder', 'Buka folder'), newWindow);
    if (pick) vscode.commands.executeCommand('vscode.openFolder', vscode.Uri.file(dir), { forceNewWindow: pick === newWindow });
  }
  return dir;
}

function showReport(uri) {
  const file = uri?.fsPath ?? vscode.window.activeTextEditor?.document.uri.fsPath;
  const manifest = file && path.basename(file) === 'cure-publish.json' ? logic.readManifest(file) : undefined;
  if (!manifest) {
    vscode.window.showWarningMessage(t('Open or select a cure-publish.json file first.', 'Buka atau pilih berkas cure-publish.json dulu.'));
    return;
  }
  const panel = vscode.window.createWebviewPanel('cureReport', `Cure: ${manifest.applicationName} ${manifest.runtimeIdentifier}`,
    vscode.ViewColumn.Beside, { enableScripts: false });
  panel.webview.html = logic.reportHtml(manifest);
}

function activate(context) {
  applyLanguage();
  statusItem = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 50);
  statusItem.command = 'cure.selectTarget';
  context.subscriptions.push(statusItem);
  findProjects().then(p => { if (p.length > 0) { if (p.length === 1) currentProject = p[0]; refreshStatus(); } });
  context.subscriptions.push(vscode.workspace.onDidChangeConfiguration(e => {
    if (e.affectsConfiguration('cure')) { applyLanguage(); refreshStatus(); }
  }));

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
