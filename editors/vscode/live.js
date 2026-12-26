// Keeps the editor up to date while you work: after a save the generated files are refreshed (AutoImport,
// JSON, services), the findings go to Problems, and the architecture map is drawn again. No build runs.
const vscode = require('vscode');
const path = require('path');
const fs = require('fs');
const crypto = require('crypto');
const logic = require('./logic');
const mapping = require('./map');
const { explain } = require('./explain');
const { CureSession } = require('./session');

const { t } = logic;
const FOLLOWED = /[\\/](bin|obj|node_modules|artifacts|\.git|\.vs)[\\/]/i;

const codeOf = d => String(typeof d.code === 'object' ? d.code?.value : d.code);

class Live {
  /// options: { exe(), currentProject(), hasProject() }
  constructor(context, options) {
    this.options = options;
    this.projects = new Map(); // folder → { session, answer, problem }
    this.findings = vscode.languages.createDiagnosticCollection('cure-live');
    this.changed = new vscode.EventEmitter();
    this.onDidChange = this.changed.event;
    context.subscriptions.push(this.findings, this.changed, { dispose: () => this.stopAll() });

    const touched = uri => {
      const responseFile = /[\\/]obj[\\/]Debug[\\/].*cure-(wire|autoimport|json)\.rsp$/i.test(uri.fsPath);
      if (!responseFile && FOLLOWED.test(uri.fsPath)) return;
      const dir = logic.projectOf(uri.fsPath);
      if (dir) this.soon(dir);
    };
    // The response files change when a build saw other packages or settings.
    for (const pattern of ['**/*.{cs,csproj}', '**/cure.json', '**/obj/Debug/**/cure-*.rsp']) {
      const watcher = vscode.workspace.createFileSystemWatcher(pattern);
      const listChanged = uri => { touched(uri); if (/\.cs$/i.test(uri.fsPath) && !FOLLOWED.test(uri.fsPath)) this.reloadSoon(logic.projectOf(uri.fsPath)); };
      context.subscriptions.push(watcher, watcher.onDidChange(touched), watcher.onDidCreate(listChanged), watcher.onDidDelete(listChanged));
    }
    context.subscriptions.push(vscode.workspace.onDidSaveTextDocument(d => { if (/\.(cs|csproj)$|cure\.json$/i.test(d.fileName)) touched(d.uri); }));
  }

  get enabled() { return vscode.workspace.getConfiguration('cure').get('refreshOnSave'); }

  /// Several files saved together are one refresh.
  soon(dir) {
    if (!this.enabled) return;
    const state = this.state(dir);
    clearTimeout(state.timer);
    state.timer = setTimeout(() => this.refresh(dir), 150);
  }

  /// The C# extension on its own never notices a new or deleted file: until the project is read again, a new
  /// class has no IntelliSense and is unknown everywhere else. A new date on the .csproj (its content stays
  /// as it is) makes it read the project again. C# Dev Kit has its own project system and needs no help.
  reloadSoon(dir) {
    if (!dir || !this.enabled || vscode.extensions.getExtension('ms-dotnettools.csdevkit')) return;
    const state = this.state(dir);
    clearTimeout(state.reload);
    state.reload = setTimeout(() => {
      try {
        const project = path.join(dir, fs.readdirSync(dir).find(n => n.endsWith('.csproj')));
        // Somebody is editing it: saving will do the same, and a new date now would look like a conflict.
        if (vscode.workspace.textDocuments.some(d => d.isDirty && mapping.samePath(d.fileName, project))) return;
        fs.utimesSync(project, new Date(), new Date());
      } catch { /* read-only, or gone: IntelliSense stays as it was */ }
    }, 300);
  }

  state(dir) {
    if (!this.projects.has(dir)) this.projects.set(dir, {});
    return this.projects.get(dir);
  }

  refresh(dir) {
    const state = this.state(dir);
    // An old or missing cure is said once, not at every save; the refresh button asks again.
    if (state.problem) return;
    state.session ??= new CureSession({
      exe: this.options.exe(), project: dir, cwd: dir, env: { CURE_LANG: logic.language() },
      onAnswer: answer => this.answered(dir, answer),
      onProblem: (kind, detail) => this.failed(dir, kind, detail),
    });
    state.session.refresh();
  }

  /// The button: also starts again after a problem.
  again(dir) {
    const state = this.state(dir);
    state.problem = undefined;
    state.session?.dispose();
    state.session = undefined;
    this.refresh(dir);
  }

  stopAll() {
    for (const state of this.projects.values()) { clearTimeout(state.timer); clearTimeout(state.reload); state.session?.dispose(); state.session = undefined; state.problem = undefined; }
  }

  answered(dir, answer) {
    const state = this.state(dir);
    // A file in the middle of being written: the last picture stays, marked as old.
    if (answer.error) { state.stale = answer.error; this.changed.fire(dir); return; }
    state.stale = undefined;
    state.answer = answer;
    this.publish(dir, answer);
    this.changed.fire(dir);
  }

  failed(dir, kind, detail) {
    const state = this.state(dir);
    state.problem = kind;
    state.session = undefined;
    this.changed.fire(dir);
    const message = {
      missing: t('Cure cannot refresh IntelliSense: the "cure" command was not found. Install it, or set "cure.path".', 'Cure tidak bisa menyegarkan IntelliSense: perintah "cure" tidak ditemukan. Pasang, atau isi "cure.path".'),
      old: t('This "cure" is older than the extension and cannot refresh IntelliSense. Install the newer one.', '"cure" ini lebih lama dari extension dan tidak bisa menyegarkan IntelliSense. Pasang yang lebih baru.'),
      failed: t(`Cure stopped refreshing IntelliSense: ${detail}`, `Cure berhenti menyegarkan IntelliSense: ${detail}`),
    }[kind];
    const retry = t('Try again', 'Coba lagi');
    vscode.window.showWarningMessage(message, retry).then(pick => { if (pick === retry) this.again(dir); });
  }

  publish(dir, answer) {
    this.fixes = (this.fixes ?? []).filter(f => f.dir !== dir);
    const byFile = new Map();
    for (const d of answer.diagnostics) {
      const at = new vscode.Position(d.line - 1, d.column - 1);
      // Up to the end of the name; the compiler knows the exact end, this does not need to.
      const open = vscode.workspace.textDocuments.find(x => mapping.samePath(x.fileName, d.file));
      const range = (open && at.line < open.lineCount && open.getWordRangeAtPosition(at)) || new vscode.Range(at, at.translate(0, 1));
      const finding = new vscode.Diagnostic(range, d.message, d.severity === 'error' ? vscode.DiagnosticSeverity.Error : vscode.DiagnosticSeverity.Warning);
      finding.source = 'cure';
      finding.code = d.id;
      byFile.set(d.file, [...(byFile.get(d.file) ?? []), finding]);
      this.fixes.push({ dir, file: d.file, line: d.line - 1, code: d.id, fixes: d.fixes ?? [] });
    }
    for (const [uri] of this.findings) if (logic.isInside(dir, uri.fsPath)) this.findings.delete(uri);
    for (const [file, list] of byFile) this.findings.set(vscode.Uri.file(file), list);
  }

  mapOf(dir) { return dir && this.projects.get(dir)?.answer?.map; }
}

function fixTitle(fix) {
  if (fix.kind === 'using') return t(`Add using ${fix.subject}`, `Tambahkan using ${fix.subject}`);
  if (fix.kind === 'create') return t(`Create class '${fix.subject}' and register it`, `Buat class '${fix.subject}' dan daftarkan`);
  return t(`Register '${fix.subject}' as a service`, `Daftarkan '${fix.subject}' sebagai service`);
}

const openAt = (file, line) => vscode.window.showTextDocument(vscode.Uri.file(file), { selection: new vscode.Range(line - 1, 0, line - 1, 0) });

/// The panel, the drawing, the lines above classes, the explanations, and the quick fixes.
function register(context, live, options) {
  const cs = { language: 'csharp', scheme: 'file' };
  const push = (...items) => context.subscriptions.push(...items);

  // ---- panel -----------------------------------------------------------------------------------
  const redraw = new vscode.EventEmitter();
  const rows = {
    onDidChangeTreeData: redraw.event,
    getChildren: row => row ? row.children() : mapping.tree(live.mapOf(options.currentProject())),
    getTreeItem: row => {
      const item = new vscode.TreeItem(row.label, row.leaf ? vscode.TreeItemCollapsibleState.None
        : row.open ? vscode.TreeItemCollapsibleState.Expanded : vscode.TreeItemCollapsibleState.Collapsed);
      item.description = row.description;
      item.tooltip = row.tooltip;
      item.iconPath = new vscode.ThemeIcon(row.icon);
      if (row.part && !row.part.startsWith('model:')) item.contextValue = 'cureNode';
      if (row.file) item.command = { command: 'cure.openPart', title: '', arguments: [row.file, row.line] };
      return item;
    },
  };
  const view = vscode.window.createTreeView('cure.architecture', { treeDataProvider: rows, showCollapseAll: true });
  const drawn = () => {
    const dir = options.currentProject();
    const state = dir && live.projects.get(dir);
    view.description = dir ? path.basename(dir) : '';
    view.message = state?.stale ? t(`Showing the last map that could be read: ${state.stale}`, `Menampilkan peta terakhir yang terbaca: ${state.stale}`)
      : state?.answer && !state.answer.built ? t('Build the project once to see its structure.', 'Build proyek sekali untuk melihat strukturnya.')
      : state?.problem ? t('The "cure" command is needed for this panel.', 'Panel ini membutuhkan perintah "cure".') : undefined;
    redraw.fire();
  };
  const show = async () => {
    const dir = await options.pickProject();
    if (dir && !live.mapOf(dir)) live.refresh(dir);
    drawn();
  };
  push(redraw, view, view.onDidChangeVisibility(e => { if (e.visible) show(); }), live.onDidChange(drawn));
  if (view.visible) show();

  // ---- drawing ---------------------------------------------------------------------------------
  let panel, shown;
  const draw = () => { if (panel) panel.webview.html = mapping.diagramHtml(live.mapOf(shown.dir), shown.part, crypto.randomBytes(16).toString('hex')); };
  const showFlow = async target => {
    const dir = options.currentProject();
    let part = typeof target === 'string' ? target : target?.part;
    if (!part) {
      const parts = [...mapping.index(live.mapOf(dir)).values()].filter(p => p.kind !== 'model');
      if (parts.length === 0) { vscode.window.showInformationMessage(t('There is no map yet. Build the project once.', 'Belum ada peta. Build proyek sekali.')); return; }
      part = (await vscode.window.showQuickPick(parts.map(p => ({ label: p.title, description: p.kind, part: p.id })), { placeHolder: t('Where does the flow start?', 'Alurnya mulai dari mana?') }))?.part;
      if (!part) return;
    }
    shown = { dir, part };
    if (!panel) {
      panel = vscode.window.createWebviewPanel('cureFlow', '', vscode.ViewColumn.Beside, { enableScripts: true, localResourceRoots: [] });
      panel.onDidDispose(() => { panel = undefined; });
      panel.webview.onDidReceiveMessage(m => {
        const found = mapping.index(live.mapOf(shown.dir)).get(m?.open);
        if (found?.file) vscode.window.showTextDocument(vscode.Uri.file(found.file), { viewColumn: vscode.ViewColumn.One, selection: new vscode.Range(found.line - 1, 0, found.line - 1, 0) });
      });
    }
    panel.title = t('Flow', 'Alur') + ': ' + (mapping.index(live.mapOf(dir)).get(part)?.title ?? '');
    draw();
    return panel.webview.html;
  };
  push(live.onDidChange(dir => { if (shown?.dir === dir) draw(); }));

  // ---- above classes and endpoints -------------------------------------------------------------
  const lensChanged = new vscode.EventEmitter();
  push(lensChanged, live.onDidChange(() => lensChanged.fire()));
  push(vscode.languages.registerCodeLensProvider(cs, {
    onDidChangeCodeLenses: lensChanged.event,
    provideCodeLenses: document => {
      const map = live.mapOf(logic.projectOf(document.fileName));
      if (!map || !vscode.workspace.getConfiguration('cure').get('codeLens')) return [];
      return mapping.lenses(map, document.fileName).filter(l => l.line <= document.lineCount).map(l => new vscode.CodeLens(new vscode.Range(l.line - 1, 0, l.line - 1, 0),
        l.users ? { title: l.title, command: l.users.length > 0 ? 'cure.showUsers' : '', arguments: [document.fileName, l.users] }
          : { title: l.title, command: 'cure.showFlow', arguments: [l.part] }));
    },
  }));
  const showUsers = async (file, ids) => {
    const parts = mapping.index(live.mapOf(logic.projectOf(file)));
    const users = ids.map(i => parts.get(i)).filter(Boolean);
    const pick = users.length === 1 ? { part: users[0] }
      : await vscode.window.showQuickPick(users.map(u => ({ label: u.title, description: `${path.basename(u.file)}:${u.line}`, part: u })), { placeHolder: t('Used by', 'Dipakai oleh') });
    if (pick) await openAt(pick.part.file, pick.part.line);
  };

  // ---- explanations and fixes --------------------------------------------------------------------
  push(vscode.languages.registerHoverProvider(cs, {
    provideHover: (document, position) => {
      const codes = new Set(vscode.languages.getDiagnostics(document.uri).filter(d => d.range.contains(position)).map(codeOf).filter(explain));
      return codes.size === 0 ? undefined : new vscode.Hover([...codes].map(c => new vscode.MarkdownString(`**${c}** ${explain(c)}`)));
    },
  }));
  push(vscode.languages.registerCodeActionsProvider(cs, {
    provideCodeActions: (document, range, action) => action.diagnostics.flatMap(d => (live.fixes ?? [])
      .filter(f => f.code === codeOf(d) && f.line === d.range.start.line && mapping.samePath(f.file, document.fileName))
      .flatMap(f => f.fixes).map(fix => {
        const result = new vscode.CodeAction(fixTitle(fix), vscode.CodeActionKind.QuickFix);
        result.edit = new vscode.WorkspaceEdit();
        result.edit.insert(vscode.Uri.file(fix.file), new vscode.Position(fix.line - 1, 0), fix.text);
        result.diagnostics = [d];
        return result;
      })),
  }, { providedCodeActionKinds: [vscode.CodeActionKind.QuickFix] }));

  const command = (id, run) => push(vscode.commands.registerCommand(id, run));
  command('cure.openPart', openAt);
  command('cure.showFlow', showFlow);
  command('cure.showUsers', showUsers);
  command('cure.refresh', async () => { const dir = await options.pickProject(); if (dir) live.again(dir); });
  return { drawn, rows };
}

module.exports = { Live, register };
