// Uji integrasi di dalam extension host VS Code.
// Dijalankan lewat: Code.exe --extensionDevelopmentPath=<folder ini> --extensionTestsPath=<berkas ini> <workspace>
// Workspace harus berisi proyek Cure dengan Bad.cs (CURE1001 + CURE1002) dan .vscode/settings.json
// yang mengisi cure.path. Hasil ditulis ke berkas di CURE_EXT_RESULT.
const vscode = require('vscode');
const fs = require('fs');
const path = require('path');

const EXPECTED = ['cure.new', 'cure.build', 'cure.test', 'cure.dev', 'cure.diagnostics', 'cure.publish', 'cure.smoke',
  'cure.doctor', 'cure.selectTarget', 'cure.selectMode', 'cure.selectProject', 'cure.showReport',
  'cure.generate', 'cure.add', 'cure.upgrade', 'cure.debug', 'cure.refresh', 'cure.showFlow'];

async function run() {
  const results = [];
  const check = (name, ok, detail) => results.push({ name, ok: !!ok, detail: detail === undefined ? '' : String(detail) });
  try {
    const ext = vscode.extensions.getExtension('cure-experimental.dotcure');
    check('extension ditemukan', ext);
    await ext.activate();
    check('extension aktif', ext.isActive);

    const commands = await vscode.commands.getCommands(true);
    const missing = EXPECTED.filter(c => !commands.includes(c));
    check('18 perintah terdaftar', missing.length === 0, missing.join(','));

    const build = await vscode.commands.executeCommand('cure.build');
    check('Cure: Build berjalan dan selesai (kode 0, peringatan saja)', build && build.code === 0, JSON.stringify(build));
    await new Promise(r => setTimeout(r, 1500));
    const all = vscode.languages.getDiagnostics();
    const bad = all.filter(([uri]) => path.basename(uri.fsPath) === 'Bad.cs').flatMap(([, d]) => d);
    const codes = bad.map(d => (typeof d.code === 'object' ? d.code.value : d.code));
    check('Problems: CURE1001 di Bad.cs', codes.includes('CURE1001'), codes.join(','));
    check('Problems: CURE1002 di Bad.cs', codes.includes('CURE1002'), codes.join(','));
    const first = bad.find(d => (typeof d.code === 'object' ? d.code.value : d.code) === 'CURE1001');
    check('Problems: baris dan keparahan benar', first && first.range.start.line === 4 && first.severity === vscode.DiagnosticSeverity.Warning,
      first ? `baris ${first.range.start.line + 1}, severity ${first.severity}` : 'tidak ada');

    const doctor = await vscode.commands.executeCommand('cure.doctor');
    check('Cure: Doctor berjalan', doctor === undefined);

    const manifests = await vscode.workspace.findFiles('**/cure-publish.json', null, 5);
    check('manifest publish ada di workspace', manifests.length > 0, manifests.length);
    if (manifests.length > 0) {
      await vscode.commands.executeCommand('cure.showReport', manifests[0]);
      await new Promise(r => setTimeout(r, 500));
      const tabs = vscode.window.tabGroups.all.flatMap(g => g.tabs).map(t => t.label);
      check('laporan publish terbuka sebagai panel', tabs.some(l => l.startsWith('Cure: ')), tabs.join(' | '));
    }

    // --- Alur yang memakai dialog: jawaban disuntikkan, perintahnya dijalankan sungguhan. ---
    const dir = build.dir;
    const answers = { info: undefined, quickPick: [], input: undefined };
    const shown = { info: [], error: [] };
    const original = { info: vscode.window.showInformationMessage, error: vscode.window.showErrorMessage,
      quickPick: vscode.window.showQuickPick, input: vscode.window.showInputBox };
    vscode.window.showInformationMessage = async (message) => { shown.info.push(message); return answers.info; };
    vscode.window.showErrorMessage = async (message) => { shown.error.push(message); return undefined; };
    vscode.window.showQuickPick = async (items) => {
      const want = answers.quickPick.shift();
      const list = await items;
      return list.find(i => (typeof i === 'string' ? i : i.label) === want);
    };
    vscode.window.showInputBox = async (options) => {
      const problem = options.validateInput ? options.validateInput(answers.input) : undefined;
      return problem ? undefined : answers.input;
    };
    try {
      answers.quickPick = ['win-x64'];
      await vscode.commands.executeCommand('cure.selectTarget');
      check('Pilih target: tersimpan di setelan workspace', vscode.workspace.getConfiguration('cure').get('target') === 'win-x64');

      // Bad.cs masih ada: profil production menjadikan CURE1002 error, jadi publish harus gagal jelas.
      const rejected = await vscode.commands.executeCommand('cure.publish');
      check('Cure: Publish dengan kode salah = gagal (kode 6), pesan error tampil', rejected === 6 && shown.error.some(m => m.includes('build failed')),
        `kode ${rejected}; ${shown.error.join(' | ')}`);

      fs.unlinkSync(path.join(dir, 'Bad.cs'));
      const before = Date.now();
      answers.info = 'Report';
      const published = await vscode.commands.executeCommand('cure.publish');
      await new Promise(r => setTimeout(r, 800));
      const manifest = path.join(dir, 'artifacts', 'publish', 'win-x64', 'native-aot', 'cure-publish.json');
      check('Cure: Publish berhasil (kode 0) dan menulis manifest baru', published === 0 && fs.existsSync(manifest) && fs.statSync(manifest).mtimeMs >= before - 1000,
        `kode ${published}`);
      check('Publish: notifikasi sukses menawarkan Laporan/Smoke', shown.info.some(m => m.includes('succeeded')), shown.info.join(' | '));
      const reportTabs = vscode.window.tabGroups.all.flatMap(g => g.tabs).filter(t => t.label.startsWith('Cure: '));
      check('Publish → Laporan: panel laporan terbuka', reportTabs.length >= 2, reportTabs.map(t => t.label).join(' | '));

      const name = 'DariMenu';
      const created = path.join(path.dirname(dir), name);
      fs.rmSync(created, { recursive: true, force: true });
      answers.quickPick = ['console'];
      answers.input = name;
      answers.info = undefined;
      const newDir = await vscode.commands.executeCommand('cure.new');
      check('Cure: Proyek baru dibuat di SAMPING proyek yang terbuka, bukan di dalamnya',
        newDir === created && fs.existsSync(path.join(created, `${name}.csproj`)) && !fs.existsSync(path.join(dir, name)), String(newDir));
      check('Proyek baru: tawaran membuka folder tampil', shown.info.some(m => m.includes(name)), shown.info.join(' | '));
      answers.quickPick = ['console'];
      answers.input = 'nama buruk; rm';
      const refused = await vscode.commands.executeCommand('cure.new');
      check('Proyek baru: nama tidak sah ditolak sebelum perintah dijalankan', refused === undefined);
      fs.rmSync(created, { recursive: true, force: true });
    } finally {
      vscode.window.showInformationMessage = original.info;
      vscode.window.showErrorMessage = original.error;
      vscode.window.showQuickPick = original.quickPick;
      vscode.window.showInputBox = original.input;
    }
  } catch (error) {
    check('tanpa pengecualian', false, error && error.stack || error);
  }
  const file = process.env.CURE_EXT_RESULT;
  if (file) fs.writeFileSync(file, JSON.stringify(results, null, 2));
  const failed = results.filter(r => !r.ok);
  if (failed.length > 0) throw new Error(`${failed.length} pemeriksaan gagal`);
}

module.exports = { run };
