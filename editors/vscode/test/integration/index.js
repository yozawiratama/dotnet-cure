// Uji integrasi di dalam extension host VS Code.
// Dijalankan lewat: Code.exe --extensionDevelopmentPath=<folder ini> --extensionTestsPath=<berkas ini> <workspace>
// Workspace harus berisi proyek Cure dengan Bad.cs (CURE1001 + CURE1002) dan .vscode/settings.json
// yang mengisi cure.path. Hasil ditulis ke berkas di CURE_EXT_RESULT.
const vscode = require('vscode');
const fs = require('fs');
const path = require('path');

const EXPECTED = ['cure.new', 'cure.build', 'cure.test', 'cure.dev', 'cure.diagnostics', 'cure.publish', 'cure.smoke',
  'cure.doctor', 'cure.selectTarget', 'cure.selectMode', 'cure.selectProject', 'cure.showReport'];

async function run() {
  const results = [];
  const check = (name, ok, detail) => results.push({ name, ok: !!ok, detail: detail === undefined ? '' : String(detail) });
  try {
    const ext = vscode.extensions.getExtension('cure-experimental.dotnet-cure');
    check('extension ditemukan', ext);
    await ext.activate();
    check('extension aktif', ext.isActive);

    const commands = await vscode.commands.getCommands(true);
    const missing = EXPECTED.filter(c => !commands.includes(c));
    check('12 perintah terdaftar', missing.length === 0, missing.join(','));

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
  } catch (error) {
    check('tanpa pengecualian', false, error && error.stack || error);
  }
  const file = process.env.CURE_EXT_RESULT;
  if (file) fs.writeFileSync(file, JSON.stringify(results, null, 2));
  const failed = results.filter(r => !r.ok);
  if (failed.length > 0) throw new Error(`${failed.length} pemeriksaan gagal`);
}

module.exports = { run };
