// VS Code extension for DotCure. Deliberately thin: the `cure` CLI does all the work;
// the extension only calls it, puts its diagnostics in the Problems panel, and shows the manifest.
const vscode = require('vscode');
const path = require('path');
const fs = require('fs');
const { execFile } = require('child_process');
const logic = require('./logic');
const { Live, register: registerLive } = require('./live');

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
let live;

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
  vscode.commands.executeCommand('setContext', 'cure.hasProject', currentProject !== undefined);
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
      if (e.execution !== started) return;
      sub.dispose();
      // The matcher leaves LAI and CWI findings to the refresh: those go away when they are fixed, while
      // what a matcher found stays until the next build.
      if (!options.noMatcher) live?.refresh(cwd);
      resolve(e.exitCode);
    });
  });
}

// Runs `cure` without a terminal, for an answer the extension itself reads.
function askCure(args, cwd) {
  return new Promise(resolve => execFile(config().get('path') || 'cure', [...args, '--no-input'],
    { cwd, env: { ...process.env, CURE_LANG: logic.language() }, windowsHide: true },
    (error, stdout, stderr) => resolve({ code: error ? (typeof error.code === 'number' ? error.code : 1) : 0, stdout, stderr: stderr || (error?.code === 'ENOENT' ? error.message : '') })));
}

const pieces = () => [
  { label: 'feature', description: t('model, service and the way in, together', 'model, service, dan pintu masuknya sekaligus') },
  { label: 'model', description: t('a record for your data', 'record untuk datamu') },
  { label: 'service', description: t('a class for the work, registered by itself', 'class untuk pekerjaannya, terdaftar otomatis') },
  { label: 'endpoint', description: t('addresses of an API', 'alamat API') },
  { label: 'worker', description: t('work in the background', 'pekerjaan di latar') },
  { label: 'command', description: t('a command of a console program', 'perintah program konsol') },
];

async function generate(uri) {
  const dir = uri?.fsPath ? logic.projectOf(path.join(uri.fsPath, 'x')) : await pickProject(false);
  if (!dir) { if (uri) vscode.window.showWarningMessage(t('This folder is not inside a Cure project.', 'Folder ini tidak berada di dalam proyek Cure.')); return; }
  const kind = await vscode.window.showQuickPick(pieces(), { placeHolder: t('What do you want to create?', 'Mau membuat apa?') });
  if (!kind) return;
  const folder = uri?.fsPath ?? dir;
  const typed = await vscode.window.showInputBox({
    prompt: folder === dir ? t('Name, for example Todo or Billing/Invoice', 'Nama, misalnya Todo atau Billing/Invoice')
      : t(`Name, created in ${path.relative(dir, folder)}`, `Nama, dibuat di ${path.relative(dir, folder)}`),
    validateInput: v => logic.validPieceName(v) ? undefined : t('Letters and digits, starting with a letter.', 'Huruf dan angka, diawali huruf.') });
  if (!typed) return;
  const result = await askCure(['generate', kind.label, logic.generateName(dir, folder, typed)], dir);
  if (result.code !== 0) { vscode.window.showErrorMessage(result.stderr.trim() || logic.explainExit('generate', result.code)); return result; }
  const files = logic.createdFiles(result.stdout).map(f => path.join(dir, f));
  if (files.length > 0) await vscode.window.showTextDocument(vscode.Uri.file(files[files.length - 1]));
  live?.soon(dir);
  return { ...result, files };
}

async function addPackage() {
  const dir = await pickProject(false);
  if (!dir) return;
  const known = logic.shortNames((await askCure(['list', '--all'], dir)).stdout);
  const other = t('Another package…', 'Paket lain…');
  const pick = await vscode.window.showQuickPick([...known.filter(k => !k.present).map(k => ({ label: k.name, description: k.id })), { label: other, description: t('by its NuGet name', 'dengan nama NuGet-nya') }],
    { placeHolder: t('Package to add', 'Paket yang ditambahkan'), matchOnDescription: true });
  if (!pick) return;
  const name = pick.label !== other ? pick.label : await vscode.window.showInputBox({ prompt: t('NuGet package', 'Paket NuGet'),
    validateInput: v => /^[A-Za-z0-9_][A-Za-z0-9_.-]*$/.test(v) ? undefined : t('Letters, digits, dots, hyphens and underscores.', 'Huruf, angka, titik, tanda hubung, dan garis bawah.') });
  if (!name) return;
  const code = await runCure(`add ${name}`, ['add', name], dir, { noMatcher: true });
  if (code !== 0) { vscode.window.showErrorMessage(logic.explainExit('add', code)); return code; }
  // AutoImport learns about the new package from a build.
  return runCure('build', ['build'], dir);
}

async function upgrade() {
  const done = await inProject('upgrade', ['upgrade'], { noMatcher: true });
  if (done?.code === 0) await runCure('build', ['build'], done.dir);
  return done;
}

async function debug() {
  const dir = await pickProject(false);
  if (!dir) return;
  if (!vscode.extensions.getExtension('ms-dotnettools.csharp')) {
    vscode.window.showWarningMessage(t('Debugging needs the C# extension (ms-dotnettools.csharp).', 'Debug membutuhkan extension C# (ms-dotnettools.csharp).'));
    return;
  }
  const code = await runCure('build', ['build'], dir);
  if (code !== 0) { vscode.window.showErrorMessage(logic.explainExit('build', code)); return; }
  const program = logic.debugProgram(dir);
  if (!program) { vscode.window.showErrorMessage(t('The build left no program in bin/Debug.', 'Build tidak menghasilkan program di bin/Debug.')); return; }
  return vscode.debug.startDebugging(vscode.workspace.getWorkspaceFolder(vscode.Uri.file(dir)), {
    name: `Cure: ${path.basename(dir)}`, type: 'coreclr', request: 'launch', program, cwd: dir, console: 'integratedTerminal',
    env: { ASPNETCORE_ENVIRONMENT: 'Development', DOTNET_ENVIRONMENT: 'Development' } });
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
  const picked = await vscode.window.showQuickPick([
    { label: 'api', description: t('an HTTP API', 'API HTTP'), args: ['api'] },
    { label: 'api + Svelte', description: t('an API with a web page in Svelte', 'API dengan halaman web Svelte'), args: ['api'], web: 'svelte' },
    { label: 'api + React', description: t('an API with a web page in React', 'API dengan halaman web React'), args: ['api'], web: 'react' },
    { label: 'worker', description: t('a background service', 'layanan latar'), args: ['worker'] },
    { label: 'console', description: t('a command-line program', 'program baris perintah'), args: ['console'] },
  ], { placeHolder: t('Project kind', 'Jenis proyek') });
  if (!picked) return;
  const name = await vscode.window.showInputBox({
    prompt: t('Project name', 'Nama proyek'),
    validateInput: v => logic.validProjectName(v) ? undefined
      : t('Letters, digits, dots, hyphens, underscores; start with a letter.', 'Huruf, angka, titik, tanda hubung, garis bawah; diawali huruf.') });
  if (!name) return;
  let parent = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
  // The opened workspace is itself a project: create next to it, never nested inside it.
  if (parent && fs.readdirSync(parent).some(n => n.endsWith('.csproj'))) parent = path.dirname(parent);
  if (!parent) {
    const chosen = await vscode.window.showOpenDialog({ canSelectFolders: true, canSelectFiles: false, openLabel: t('Create here', 'Buat di sini') });
    if (!chosen) return;
    parent = chosen[0].fsPath;
  }
  const args = ['new', ...picked.args, name, ...(picked.web ? ['--web', picked.web] : [])];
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
  live = new Live(context, { exe: () => config().get('path') || 'cure' });
  const panel = registerLive(context, live, { currentProject: () => currentProject, pickProject: () => pickProject(false) });
  findProjects().then(p => {
    if (p.length === 0) return;
    if (p.length === 1) currentProject = p[0];
    refreshStatus();
    // The first answer is the slow one: ask for it now, not at the first save.
    if (currentProject && live.enabled) live.refresh(currentProject);
  });
  context.subscriptions.push(vscode.workspace.onDidChangeConfiguration(e => {
    if (e.affectsConfiguration('cure')) { applyLanguage(); refreshStatus(); }
    if (e.affectsConfiguration('cure.path') || e.affectsConfiguration('cure.language') || e.affectsConfiguration('cure.refreshOnSave')) {
      live.stopAll();
      if (currentProject && live.enabled) live.refresh(currentProject);
    }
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
  register('cure.selectProject', async () => { const dir = await pickProject(true); if (dir) live.refresh(dir); panel.drawn(); return dir; });
  register('cure.generate', generate);
  register('cure.add', addPackage);
  register('cure.upgrade', upgrade);
  register('cure.debug', debug);
  register('cure.showReport', showReport);
  return { live, panel }; // for the integration test
}

function deactivate() {}

module.exports = { activate, deactivate };
