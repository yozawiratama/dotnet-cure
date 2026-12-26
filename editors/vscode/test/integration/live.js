// Uji di dalam VS Code bersama extension C#: tanpa build, sesudah menyimpan, IntelliSense dan peta harus benar.
// Workspace: proyek api yang sudah di-build sesudah 'cure g feature Todo', dengan .vscode/settings.json berisi cure.path.
const vscode = require('vscode');
const fs = require('fs');
const path = require('path');

const sleep = ms => new Promise(r => setTimeout(r, ms));
const until = async (f, seconds) => {
  const start = Date.now();
  while (Date.now() - start < seconds * 1000) { if (await f()) return `${((Date.now() - start) / 1000).toFixed(1)} dtk`; await sleep(200); }
  return undefined;
};

async function run() {
  const results = [];
  const check = (name, ok, detail) => results.push({ name, ok: !!ok, detail: detail === undefined ? '' : String(detail) });
  const root = vscode.workspace.workspaceFolders[0].uri.fsPath;
  const codeOf = d => String(d.code?.value ?? d.code);
  const said = uri => vscode.languages.getDiagnostics(uri).map(d => `${codeOf(d)}${d.source === 'cure' ? '*' : ''} ${d.message}`);
  const has = (uri, text) => said(uri).some(m => m.includes(text));
  const open = async (name, text) => {
    const file = path.join(root, name);
    fs.mkdirSync(path.dirname(file), { recursive: true });
    if (text !== undefined) fs.writeFileSync(file, text);
    const doc = await vscode.workspace.openTextDocument(file);
    await vscode.window.showTextDocument(doc, vscode.ViewColumn.One);
    return doc;
  };
  const actionsAt = async (doc, needle) => {
    const at = doc.positionAt(doc.getText().indexOf(needle) + 1);
    return await vscode.commands.executeCommand('vscode.executeCodeActionProvider', doc.uri, new vscode.Range(at, at), undefined, 30) ?? [];
  };
  const apply = async action => { if (action.edit) await vscode.workspace.applyEdit(action.edit); if (action.command) await vscode.commands.executeCommand(action.command.command, ...action.command.arguments ?? []); };
  try {
    const ext = vscode.extensions.getExtension('cure-experimental.dotcure');
    const { live, panel } = await ext.activate();
    const first = await until(() => live.mapOf(root), 90);
    check('peta tiba tanpa diminta', first, first);
    const rows = panel.rows.getChildren();
    check('panel: endpoint, service, dan model tampil', ['Endpoints', 'Services', 'Models'].every(l => rows.some(r => r.label === l)), rows.map(r => `${r.label} ${r.description}`).join(', '));
    const endpoint = rows.find(r => r.label === 'Endpoints')?.children().find(r => r.children().some(c => /TodoService/.test(c.label)));
    check('panel: endpoint → TodoService', endpoint, endpoint?.label);
    const html = await vscode.commands.executeCommand('cure.showFlow', { part: endpoint.part });
    const tabs = () => vscode.window.tabGroups.all.flatMap(g => g.tabs).map(t => t.label);
    check('diagram alur terbuka dan memuat TodoService', html.includes('TodoService') && await until(() => tabs().some(t => t.startsWith('Flow: ')), 5), tabs().join(' | '));
    const projectText = fs.readFileSync(path.join(root, 'Shop.csproj'), 'utf8');

    // The C# extension is ready once it reports a mistake made on purpose.
    const ready = await open('Live/Ready.cs', 'namespace Shop;\npublic class Ready { int x = "x"; }\n');
    const started = await until(() => has(ready.uri, 'CS0029'), 150);
    check('extension C# siap, dan berkas baru langsung dikenal', started, started);

    const auto = await open('Live/Auto.cs', '');
    await vscode.window.activeTextEditor.edit(e => e.insert(new vscode.Position(0, 0), 'namespace Shop;\npublic class Auto\n{\n    public object Run() { var text = new StringBuilder(); return text; }\n}\n'));
    const red = await until(() => has(auto.uri, 'StringBuilder'), 40);
    await auto.save();
    const green = red && await until(() => !has(auto.uri, 'StringBuilder'), 40);
    check('AutoImport: garis merah hilang sesudah menyimpan, tanpa build', green, `muncul ${red}, hilang ${green}`);
    const at = auto.positionAt(auto.getText().indexOf('return text;'));
    await vscode.window.activeTextEditor.edit(e => e.insert(at, 'text.'));
    const list = await vscode.commands.executeCommand('vscode.executeCompletionItemProvider', auto.uri, at.translate(0, 5));
    check('IntelliSense mengenal isi tipe yang baru diimpor', list.items.some(i => (i.label.label ?? i.label).startsWith('AppendLine')), list.items.length);
    await vscode.window.activeTextEditor.edit(e => e.delete(new vscode.Range(at, at.translate(0, 5))));
    await auto.save();

    const late = await open('Live/Late.cs', 'namespace Shop;\n\npublic interface IClock\n{\n}\n\n[Service(ServiceLifetime.Scoped)]\npublic class Late(IClock clock) { public object Clock => clock; }\n');
    const missing = await until(() => has(late.uri, 'CWI0001*'), 40);
    check('service yang lupa didaftarkan: tampil tanpa build', missing, missing);
    const doubled = await Promise.race([vscode.commands.executeCommand('cure.build'), sleep(90000)]);
    await sleep(3000);
    const times = said(late.uri).filter(m => m.startsWith('CWI0001')).length;
    check('build yang gagal karena temuan yang sama tidak menampilkannya dua kali', doubled?.code !== 0 && times === 1, `kode ${doubled?.code}, ${times} kali`);
    const hovers = await vscode.commands.executeCommand('vscode.executeHoverProvider', late.uri, vscode.languages.getDiagnostics(late.uri).find(d => codeOf(d) === 'CWI0001').range.start);
    check('penjelasan tampil saat kursor di atasnya', hovers.some(h => h.contents.some(c => /CWI0001.*nobody registered/.test(c.value ?? c))));
    const create = (await vscode.commands.executeCommand('vscode.executeCodeActionProvider', late.uri, vscode.languages.getDiagnostics(late.uri).find(d => codeOf(d) === 'CWI0001').range)).find(a => /Create class 'Clock'/.test(a.title));
    check('ikon lampu: buat class dan daftarkan', create, create?.title);
    await apply(create);
    await late.save();
    const solved = await until(() => !has(late.uri, 'CWI0001'), 40);
    check('sesudah diterapkan: temuan hilang', solved, solved);
    const lenses = await vscode.commands.executeCommand('vscode.executeCodeLensProvider', late.uri, 20);
    check('di atas class: dipakai oleh 1', lenses.some(l => l.command?.title === 'used by 1'), lenses.map(l => l.command?.title).join(', '));

    const wait = await open('Live/Wait.cs', 'using System.Linq;\nnamespace Shop;\npublic class Wait\n{\n    private int unused;\n    public async Task<int> Run() { var t = Task.FromResult(1); await Task.Yield(); return t.Result; }\n}\n');
    const found = await until(() => has(wait.uri, 'CURE1001'), 60);
    check('CURE1001 tampil saat mengetik', found, found);
    const offered = await actionsAt(wait, 't.Result');
    const awaiting = offered.find(a => /^Use await$/.test(a.title));
    check('ikon lampu: ganti menjadi await', awaiting, offered.map(a => a.title).join(' | '));
    if (awaiting) { await apply(awaiting); check('hasilnya memakai await', await until(() => /return await t;/.test(wait.getText()), 10), wait.lineAt(5).text.trim()); }
    const unused = (await actionsAt(wait, 'using System.Linq')).concat(await actionsAt(wait, 'unused')).map(a => a.title);
    check('hapus kode tak terpakai: ditawarkan extension C#', unused.some(t => /unnecessary usings/i.test(t)) && unused.some(t => /unused member/i.test(t)), unused.join(' | '));

    const original = { quickPick: vscode.window.showQuickPick, input: vscode.window.showInputBox };
    try {
      vscode.window.showQuickPick = async items => (await items).find(i => i.label === 'service');
      vscode.window.showInputBox = async () => 'Rate';
      const made = await vscode.commands.executeCommand('cure.generate', vscode.Uri.file(path.join(root, 'Live')));
      check('Generate di folder yang diklik', made?.code === 0 && made.files.some(f => f.includes(`${path.sep}Live${path.sep}`)), JSON.stringify(made?.files));
      const inMap = await until(() => live.mapOf(root).services.some(s => /Rate/.test(s.name)), 40);
      check('service baru masuk peta tanpa build', inMap, inMap);
    } finally { vscode.window.showQuickPick = original.quickPick; vscode.window.showInputBox = original.input; }

    const config = path.join(root, 'cure.json'), saved = fs.readFileSync(config);
    fs.writeFileSync(config, '{ rusak');
    const stale = await until(() => live.projects.get(root).stale, 40);
    check('cure.json rusak: peta terakhir tetap, ditandai lama', stale && live.mapOf(root), live.projects.get(root).stale);
    fs.writeFileSync(config, saved);
    check('cure.json diperbaiki: segar lagi', await until(() => !live.projects.get(root).stale, 40));

    check('isi .csproj tidak berubah', fs.readFileSync(path.join(root, 'Shop.csproj'), 'utf8') === projectText);
    await wait.save();
    fs.rmSync(ready.fileName); // its mistake is on purpose; the debugger needs a build that works
    const session = new Promise(r => vscode.debug.onDidStartDebugSession(r));
    const launched = await vscode.commands.executeCommand('cure.debug');
    const running = await Promise.race([session, sleep(30000)]);
    check('Debug: program berjalan di bawah debugger', launched === true && running, `${launched} ${running?.type}`);
    if (running) await vscode.debug.stopDebugging(running);

    const child = live.projects.get(root).session?.child;
    await vscode.workspace.getConfiguration('cure').update('refreshOnSave', false, vscode.ConfigurationTarget.Workspace);
    check('refreshOnSave dimatikan: proses latar berakhir', child && await until(() => child.exitCode !== null, 10));
    await vscode.workspace.getConfiguration('cure').update('refreshOnSave', undefined, vscode.ConfigurationTarget.Workspace); // the next run starts the same
  } catch (error) {
    check('tanpa pengecualian', false, error && error.stack || error);
  }
  fs.writeFileSync(process.env.CURE_EXT_RESULT, JSON.stringify(results, null, 2));
  if (results.some(r => !r.ok)) throw new Error('ada pemeriksaan gagal');
}

module.exports = { run };
