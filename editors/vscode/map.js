// The architecture map as a tree and as a drawing. Pure logic, no VS Code API.
const { t, escapeHtml } = require('./logic');

const samePath = (a, b) => process.platform === 'win32' ? a.toLowerCase() === b.toLowerCase() : a === b;

function index(map) {
  const parts = new Map();
  for (const e of map?.endpoints ?? []) parts.set(e.id, { ...e, kind: 'endpoint', title: endpointTitle(e) });
  for (const w of map?.workers ?? []) parts.set(w.id, { ...w, kind: 'worker', title: w.name });
  for (const s of map?.services ?? []) parts.set(s.id, { ...s, kind: 'service', title: serviceTitle(s) });
  for (const m of map?.models ?? []) parts.set(m.id, { ...m, modelKind: m.kind, kind: 'model', title: m.name });
  return parts;
}

const endpointTitle = e => `${e.verb} ${e.route ?? `${e.source} ${t('(address not readable)', '(alamat tidak terbaca)')}`}`;
const serviceTitle = s => s.implementation && s.implementation !== s.name ? `${s.name} → ${s.implementation}` : s.name;
const lifetime = s => s.lifetime === 'unknown' ? t('lifetime not readable', 'umur tidak terbaca') : s.lifetime;
const usedBy = n => n === 0 ? t('not used by anything on the map', 'tidak dipakai apa pun di peta') : t(`used by ${n}`, `dipakai oleh ${n}`);

function describe(part) {
  if (part.kind === 'endpoint') return part.returns ? `→ ${part.returns}` : '';
  if (part.kind === 'worker') return 'worker';
  if (part.kind === 'service') return lifetime(part);
  return part.modelKind;
}

const ICONS = { endpoint: 'globe', worker: 'clock', service: 'symbol-class', model: 'symbol-structure' };

/// The rows of the panel. `children` is a function: a circle of services is only as deep as it is opened.
function tree(map) {
  const parts = index(map);
  const row = (part, path = []) => ({
    label: part.title, description: describe(part), icon: ICONS[part.kind], part: part.id, file: part.file, line: part.line,
    tooltip: tooltip(part), children: () => path.includes(part.id) ? [] : inside(part, [...path, part.id]),
    leaf: path.includes(part.id) || inside(part, [...path, part.id]).length === 0,
  });
  const inside = (part, path) => {
    const rows = (part.needs ?? []).map(n => n.id && parts.has(n.id)
      ? (path.includes(n.id) ? { ...row(parts.get(n.id), path), description: t('goes in a circle', 'berputar') } : row(parts.get(n.id), path))
      : { label: n.type, leaf: true, icon: n.state === 'missing' ? 'warning' : 'package',
          description: n.state === 'missing' ? t('nothing provides it', 'tidak ada yang menyediakan') : t('from outside this project', 'dari luar proyek ini') });
    // Models and users are shown once, on the part itself, not again on every level below it.
    if (path.length === 1) {
      for (const m of part.models ?? []) if (parts.has(m)) rows.push({ ...row(parts.get(m), path), leaf: true, children: () => [] });
      const users = (part.usedBy ?? []).filter(u => parts.has(u)).map(u => parts.get(u));
      if (users.length > 0) rows.push({ label: t('Used by', 'Dipakai oleh'), description: String(users.length), icon: 'references',
        children: () => users.map(u => ({ label: u.title, description: describe(u), icon: ICONS[u.kind], part: u.id, file: u.file, line: u.line, leaf: true })) });
    }
    return rows;
  };
  const section = (label, icon, list) => list.length === 0 ? [] : [{ label, description: String(list.length), icon, open: true, children: () => list }];
  const of = kind => [...parts.values()].filter(p => p.kind === kind).map(p => row(p));
  return [
    ...section('Endpoints', 'globe', of('endpoint')),
    ...section('Workers', 'clock', of('worker')),
    ...section('Services', 'symbol-class', of('service').map(r => {
      const n = parts.get(r.part).usedBy.length;
      return n === 0 ? { ...r, description: `${r.description} · ${usedBy(0)}` } : r;
    })),
    ...section('Models', 'symbol-structure', of('model')),
    ...section(t('Look at these', 'Perlu dilihat'), 'warning', (map?.notes ?? []).map(n => ({
      label: n.id || t('Not readable', 'Tidak terbaca'), description: n.message, tooltip: n.message, icon: n.id ? 'warning' : 'question', file: n.file, line: n.line, leaf: true }))),
  ];
}

function tooltip(part) {
  const lines = [part.title];
  if (part.takes?.length) lines.push(`${t('Takes', 'Menerima')}: ${part.takes.join(', ')}`);
  if (part.returns) lines.push(`${t('Returns', 'Mengembalikan')}: ${part.returns}`);
  if (part.kind === 'service') lines.push(`${lifetime(part)}, ${usedBy(part.usedBy.length)}`);
  if (part.members?.length) lines.push(part.members.join('\n'));
  return lines.join('\n');
}

/// What the lines above a class or an endpoint say, for one file.
function lenses(map, file) {
  const parts = [...index(map).values()].filter(p => p.file && samePath(p.file, file));
  return parts.flatMap(p => {
    const found = [];
    if (p.kind === 'service' || p.kind === 'model' && p.usedBy.length > 0) found.push({ line: p.line, title: usedBy(p.usedBy.length), part: p.id, users: p.usedBy });
    if (p.kind !== 'model' && (p.needs ?? []).length > 0) found.push({ line: p.line, title: t('show flow', 'lihat alur'), part: p.id });
    return found;
  });
}

const WIDTH = 210, HEIGHT = 46, GAP_X = 70, GAP_Y = 18;

/// Everything reachable from one part, in columns: a part stands to the right of all that need it.
function layout(map, start) {
  const parts = index(map);
  if (!parts.has(start)) return undefined;
  const nodes = new Map(), edges = [];
  const visit = (id, path) => {
    const part = parts.get(id);
    const node = nodes.get(id) ?? { id, title: part.title, sub: describe(part), kind: part.kind, file: part.file, line: part.line, depth: 0 };
    const first = !nodes.has(id);
    nodes.set(id, node);
    if (!first) return;
    for (const need of part.needs ?? []) {
      const target = need.id && parts.has(need.id) ? need.id : `${need.state}:${need.type}`;
      if (!parts.has(target)) {
        if (!nodes.has(target)) nodes.set(target, { id: target, title: need.type, kind: need.state, depth: 0,
          sub: need.state === 'missing' ? t('nothing provides it', 'tidak ada yang menyediakan') : t('from outside this project', 'dari luar proyek ini') });
      }
      edges.push({ from: id, to: target, back: path.includes(target) });
      if (parts.has(target)) visit(target, [...path, target]);
    }
    if (path.length === 1) for (const model of part.models ?? []) if (parts.has(model)) {
      if (!nodes.has(model)) nodes.set(model, { id: model, title: parts.get(model).title, sub: parts.get(model).modelKind, kind: 'model', file: parts.get(model).file, line: parts.get(model).line, depth: 0 });
      edges.push({ from: id, to: model, model: true });
    }
  };
  visit(start, [start]);
  // Longest way from the start. The steps are bounded, so a circle cannot push its members to the right for ever.
  for (let i = 0; i < nodes.size; i++) {
    let moved = false;
    for (const e of edges) if (!e.back && nodes.get(e.to).depth < nodes.get(e.from).depth + 1) { nodes.get(e.to).depth = nodes.get(e.from).depth + 1; moved = true; }
    if (!moved) break;
  }
  const columns = new Map();
  for (const n of nodes.values()) columns.set(n.depth, [...(columns.get(n.depth) ?? []), n]);
  const tallest = Math.max(...[...columns.values()].map(c => c.length));
  const height = tallest * (HEIGHT + GAP_Y) + GAP_Y;
  for (const [depth, column] of columns) column.forEach((n, i) => {
    n.x = GAP_Y + depth * (WIDTH + GAP_X);
    n.y = (height - column.length * (HEIGHT + GAP_Y) + GAP_Y) / 2 + i * (HEIGHT + GAP_Y);
  });
  return { title: parts.get(start).title, nodes: [...nodes.values()], edges, height, width: Math.max(...columns.keys()) * (WIDTH + GAP_X) + WIDTH + 2 * GAP_Y };
}

const cut = (text, n) => text.length > n ? text.slice(0, n - 1) + '…' : text;

/// Names come from code that somebody else may have written: they are text here, never markup, and only
/// the script with this nonce may run.
function diagramHtml(map, start, nonce) {
  const d = layout(map, start);
  const body = !d ? `<p>${t('This part is no longer in the code.', 'Bagian ini sudah tidak ada di kode.')}</p>` : `
<h1>${escapeHtml(d.title)}</h1>
<p class="muted">${t('An arrow means "needs". Click a box to open its code.', 'Panah berarti "membutuhkan". Klik kotak untuk membuka kodenya.')}</p>
<svg width="${d.width}" height="${d.height}" viewBox="0 0 ${d.width} ${d.height}" role="group" aria-label="${escapeHtml(d.title)}">
<defs><marker id="arrow" viewBox="0 0 8 8" refX="7" refY="4" markerWidth="7" markerHeight="7" orient="auto"><path d="M0 0L8 4L0 8z" class="head"/></marker></defs>
${d.edges.map(e => {
    const a = d.nodes.find(n => n.id === e.from), b = d.nodes.find(n => n.id === e.to);
    const y1 = a.y + HEIGHT / 2, y2 = b.y + HEIGHT / 2;
    const path = b.x > a.x ? `M${a.x + WIDTH} ${y1}C${a.x + WIDTH + GAP_X / 2} ${y1} ${b.x - GAP_X / 2} ${y2} ${b.x - 1} ${y2}`
      : `M${a.x + WIDTH / 2} ${a.y + HEIGHT}C${a.x + WIDTH / 2} ${a.y + HEIGHT + 30} ${b.x + WIDTH / 2} ${b.y + HEIGHT + 30} ${b.x + WIDTH / 2} ${b.y + HEIGHT + 1}`;
    return `<path d="${path}" class="edge${e.back ? ' missing' : e.model ? ' dashed' : ''}" marker-end="url(#arrow)"/>`;
  }).join('\n')}
${d.nodes.map(n => `<g class="node ${n.kind}"${n.file ? ` data-id="${escapeHtml(n.id)}" tabindex="0" role="button"` : ''} transform="translate(${n.x} ${n.y})"><title>${escapeHtml(n.title)}</title>
<rect width="${WIDTH}" height="${HEIGHT}" rx="5"/><text x="12" y="20">${escapeHtml(cut(n.title, 28))}</text><text x="12" y="36" class="sub">${escapeHtml(cut(n.sub ?? '', 32))}</text></g>`).join('\n')}
</svg>`;
  return `<!DOCTYPE html><html><head><meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; script-src 'nonce-${nonce}';">
<style>
  body { font-family: var(--vscode-font-family); color: var(--vscode-foreground); padding: 16px 24px; }
  h1 { font-size: 1.3em; margin: 0; overflow-wrap: anywhere; } .muted { color: var(--vscode-descriptionForeground); margin-top: 4px; }
  text { fill: var(--vscode-foreground); font-size: 13px; } .sub { fill: var(--vscode-descriptionForeground); font-size: 11px; }
  rect { fill: var(--vscode-editorWidget-background); stroke: var(--vscode-charts-blue); stroke-width: 1.5; }
  .endpoint rect, .worker rect { stroke: var(--vscode-charts-green); } .model rect { stroke: var(--vscode-charts-purple); }
  .outside rect { stroke: var(--vscode-descriptionForeground); stroke-dasharray: 4 3; } .missing rect { stroke: var(--vscode-charts-red); }
  [data-id] { cursor: pointer; } [data-id]:hover rect, [data-id]:focus rect { stroke-width: 3; } g:focus { outline: none; }
  .edge { fill: none; stroke: var(--vscode-descriptionForeground); } .dashed { stroke-dasharray: 4 3; } .edge.missing { stroke: var(--vscode-charts-red); }
  .head { fill: var(--vscode-descriptionForeground); }
</style></head><body>${body}
<script nonce="${nonce}">
  const vscode = acquireVsCodeApi();
  const open = e => { const g = e.target.closest('[data-id]'); if (g) vscode.postMessage({ open: g.dataset.id }); };
  document.addEventListener('click', open);
  document.addEventListener('keydown', e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); open(e); } });
</script></body></html>`;
}

module.exports = { index, tree, lenses, layout, diagramHtml, samePath };
