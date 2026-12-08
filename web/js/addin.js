// SPDX-License-Identifier: AGPL-3.0-or-later
// Kosha CAD Task Pane (#/addin): a compact copy of Kosha for the WebView2 pane inside SolidWorks.
// The pane talks to the CAD program only through window.koshaHost; in a normal browser every CAD action is
// replaced by a short explanation and the Explorer and Search keep working.
import { S, h, mount, icon, get, post, tabs, toast, typeChip, stateChip, STATE_LABEL, can, prompt, dialog, debounce } from './core.js';

const TABS = [['active', 'Active'], ['assembly', 'Assembly'], ['browse', 'Browse'], ['search', 'Search']];
const TAB_KEYS = new Set(TABS.map(([key]) => key));

let A = null;

// ------------------------------------------------------------------ small helpers

function str(value) {
  return value === null || value === undefined ? '' : String(value);
}

function num(value) {
  const n = Number(value);
  return Number.isFinite(n) && n > 0 ? n : null;
}

function errText(error) {
  const message = error && error.message ? error.message : typeof error === 'string' ? error : '';
  return message || 'The CAD add-in did not answer. Make sure the CAD program is running, then try again.';
}

function summarize(result, fallback = 'Done.') {
  if (result === null || result === undefined) return fallback;
  if (typeof result === 'string') return result || fallback;
  if (typeof result !== 'object') return fallback;
  const message = result.message || result.summary || result.msg || (result.data && result.data.message);
  return typeof message === 'string' && message.trim() ? message : fallback;
}

function toList(value) {
  if (value === null || value === undefined) return [];
  return Array.isArray(value) ? value : [value];
}

function labelOf(value) {
  if (value === null || value === undefined) return '';
  if (typeof value !== 'object') return String(value);
  return str(value.partNumber ?? value.part_number ?? value.filename ?? value.name ?? value.path ?? value.message ??
    value.error);
}

function baseName(path) {
  const text = str(path);
  const at = Math.max(text.lastIndexOf('/'), text.lastIndexOf('\\'));
  return at >= 0 ? text.slice(at + 1) : text;
}

function extOf(name) {
  const match = str(name).toLowerCase().match(/\.([a-z0-9]+)$/);
  return match ? match[1] : '';
}

function kindOf(value) {
  const text = str(value).toLowerCase();
  if (/sldasm|assembl|\basm\b/.test(text)) return 'Assembly';
  if (/slddrw|drawing|\bdrw\b/.test(text)) return 'Drawing';
  if (/sldprt|part|\bprt\b|model/.test(text)) return 'Part';
  return value ? str(value) : 'Part';
}

function normalizePath(path) {
  return str(path).replace(/\\/g, '/').replace(/\/+$/, '');
}

function relativeToRoot(file, root) {
  const f = normalizePath(file);
  const r = normalizePath(root);
  if (!f || !r) return '';
  const fl = f.toLowerCase();
  const rl = r.toLowerCase();
  if (fl === rl) return '';
  return fl.startsWith(rl + '/') ? f.slice(r.length + 1) : '';
}

function nodeKey(node) {
  return node.path || node.filePath || node.filename || '';
}

function plural(count, word) {
  return `${count} ${word}${count === 1 ? '' : 's'}`;
}

function hasActive(state) {
  return Boolean(state && (state.filename || state.filePath || state.documentId));
}

// The pane is narrow: keep state chips to one or two words instead of the guided long sentence.
function shortStateChip(value) {
  return value ? stateChip(value, STATE_LABEL[value]) : null;
}

// A page that was left behind must not write into the state of the page the person moved on to.
function alive(session) {
  return Boolean(session) && A === session && !session.disposed;
}

function loadingBox(text) {
  return h('div', { class: 'cad-loading', role: 'status' }, icon('refresh', 16), h('span', null, text));
}

function emptyState(iconName, title, text, actions = []) {
  return h('div', { class: 'cad-empty' }, icon(iconName, 30), h('strong', null, title),
    text ? h('p', null, text) : null,
    actions.length ? h('div', { class: 'cad-btns' }, actions) : null);
}

function previewCard(title, text, actions = []) {
  return h('div', { class: 'cad-section' },
    h('h3', null, icon('info', 15), title),
    h('div', { class: 'cad-note' }, text),
    actions.length ? h('div', { class: 'cad-btns' }, actions) : null);
}

function banner(kind, text) {
  return h('div', { class: `banner ${kind}` }, icon(kind === 'err' || kind === 'warn' ? 'warn' : 'info'),
    h('div', null, text));
}

// ------------------------------------------------------------------ CAD host bridge

async function callHost(method, args) {
  if (!A || !A.host) throw new Error('The CAD add-in is not connected. Open Kosha inside the CAD Task Pane.');
  const result = await A.host.call(method, args || {});
  if (result && typeof result === 'object' && result.ok === false) {
    throw new Error(str(result.error || result.message || result.summary) || 'The CAD add-in reported a problem.');
  }
  return result;
}

async function runHost(button, what, method, args, options = {}) {
  if (!A || !A.host) {
    toast('The CAD add-in is not connected. Open Kosha inside the CAD Task Pane.', 'err');
    return null;
  }
  if (button) button.disabled = true;
  try {
    const result = await callHost(method, args);
    const message = typeof options.ok === 'function' ? options.ok(result)
      : options.ok || summarize(result, `Done: ${what}.`);
    toast(message, options.kind || 'ok');
    if (options.after) await options.after(result);
    return result;
  } catch (error) {
    toast(`Could not ${what}: ${errText(error)}`, 'err');
    return null;
  } finally {
    if (button && button.isConnected) button.disabled = false;
  }
}

function applyHostInfo(result) {
  if (!result) return;
  if (typeof result === 'string') { A.workspaceRoot = result; return; }
  const data = result.data && typeof result.data === 'object' ? result.data : result;
  const root = data.workspaceRoot ?? data.workspace_root ?? data.root ?? data.workspace;
  const program = data.programName ?? data.program_name ?? data.program ?? data.cad ?? data.host;
  if (root !== null && root !== undefined) A.workspaceRoot = str(root);
  if (program !== null && program !== undefined) A.programName = str(program);
}

async function syncHostAuth(extra = {}) {
  if (!A || !A.host) return null;
  const result = await A.host.call('syncAuth', {
    serverUrl: location.origin,
    token: S.token,
    username: S.user?.username || '',
    ...extra,
  });
  if (result && typeof result === 'object' && result.ok === false) {
    throw new Error(str(result.error || result.message) || 'The CAD add-in could not accept the sign-in.');
  }
  applyHostInfo(result);
  return result;
}

async function workspaceSettings() {
  if (!A || !A.host) return;
  try {
    const result = await A.host.call('pickWorkspaceFolder', { current: A.workspaceRoot || '' });
    if (result === null || result === undefined) return;
    if (typeof result === 'object' && result.cancelled) return;
    if (result && typeof result === 'object' && result.ok === false) {
      throw new Error(str(result.error || result.message) || 'No folder picker is available.');
    }
    const root = typeof result === 'string' ? result
      : str(result.workspaceRoot ?? result.workspace_root ?? result.path ?? result.folder);
    if (!root) return;
    await syncHostAuth({ workspaceRoot: root });
    A.workspaceRoot = root;
    A.folderChoice = '';
    updateHeader();
    toast(`Workspace folder: ${root}`, 'ok');
    await refreshActive({ noRender: true });
    drawTab();
  } catch (error) {
    // Some hosts have no folder picker; let the person type the workspace path instead.
    const typed = await prompt('Workspace folder', 'Folder where Kosha keeps checked-out CAD files',
      A.workspaceRoot || '', 'Use this folder', 'The CAD add-in saves and opens files in this folder.');
    if (typed === null) return;
    if (!typed) { toast('Enter a folder path.', 'err'); return; }
    try {
      await syncHostAuth({ workspaceRoot: typed });
      A.workspaceRoot = typed;
      A.folderChoice = '';
      updateHeader();
      toast(`Workspace folder: ${typed}`, 'ok');
      await refreshActive({ noRender: true });
      drawTab();
    } catch (next) {
      toast(`Could not change the workspace folder: ${errText(next)}`, 'err');
    }
  }
}

// ------------------------------------------------------------------ data shapes from the host and the server

function normalizeProperties(raw) {
  if (!raw) return [];
  if (Array.isArray(raw)) {
    return raw.map(entry => {
      if (typeof entry !== 'object' || entry === null) return { name: str(entry), value: '' };
      const name = entry.name ?? entry.key ?? entry.property ?? entry.title;
      const value = entry.value ?? entry.val ?? entry.text ?? '';
      return { name: str(name), value: typeof value === 'object' ? JSON.stringify(value) : str(value) };
    }).filter(entry => entry.name);
  }
  if (typeof raw === 'object') {
    return Object.entries(raw).map(([name, value]) => ({
      name,
      value: value === null || value === undefined ? '' : typeof value === 'object' ? JSON.stringify(value) : str(value),
    }));
  }
  return [];
}

function normalizeState(raw) {
  const root = raw && typeof raw === 'object' ? raw : {};
  const nested = [root.activeDocument, root.active_document, root.document, root.state]
    .filter(value => value && typeof value === 'object');
  const source = (root.filename || root.filePath || root.path || root.name)
    ? root : (nested.find(value => value.filename || value.filePath || value.path || value.name) || root);
  const file = source.file && typeof source.file === 'object' ? source.file : {};
  const document = source.document && typeof source.document === 'object' ? source.document : {};
  const path = str(source.filePath ?? source.filepath ?? source.path ?? source.fullPath ?? source.full_path ??
    file.path ?? '');
  const filename = str(source.filename ?? source.fileName ?? source.file_name ?? source.name ?? file.name ??
    baseName(path));
  const properties = normalizeProperties(source.properties ?? source.customProperties ?? source.custom_properties ??
    source.props ?? file.properties);
  const property = name => properties.find(item => item.name.toLowerCase() === name.toLowerCase())?.value || '';
  const propValue = (...names) => {
    for (const name of names) {
      const value = property(name);
      if (value) return value;
    }
    return '';
  };
  const documentId = num(source.documentId ?? source.document_id ?? source.docId ?? source.doc_id ??
    document.id ?? file.documentId);
  const insideRaw = source.insideWorkspace ?? source.inWorkspace ?? source.in_workspace ?? source.inside_workspace;
  let insideWorkspace = typeof insideRaw === 'boolean' ? insideRaw : undefined;
  if (insideWorkspace === undefined && path && A.workspaceRoot) {
    insideWorkspace = relativeToRoot(path, A.workspaceRoot) !== '' || normalizePath(path).toLowerCase() ===
      normalizePath(A.workspaceRoot).toLowerCase();
  }
  const checkedOutByRaw = source.checkedOutBy ?? source.checked_out_by ?? source.checkout?.by ??
    document.checked_out_by_name ?? '';
  const checkedOutBy = checkedOutByRaw && typeof checkedOutByRaw === 'object'
    ? str(checkedOutByRaw.name ?? checkedOutByRaw.full_name ?? checkedOutByRaw.username) : str(checkedOutByRaw);
  return {
    filename,
    filePath: path,
    kind: kindOf(str(source.kind ?? source.docKind ?? source.doc_kind ?? source.type ?? source.docType ?? '') ||
      filename),
    properties,
    partNumber: str(source.partNumber ?? source.part_number ?? source.number ?? propValue('PartNumber', 'Part Number', 'part_number')),
    description: str(source.description ?? source.desc ?? propValue('Description', 'description')),
    revision: str(source.revision ?? propValue('Revision', 'revision')),
    documentId,
    koshaFolder: str(source.koshaFolder ?? source.kosha_folder ?? source.folderPath ?? source.folder_path ??
      source.koshaPath ?? source.kosha_path ?? source.folder?.path ?? document.folder_path ?? ''),
    insideWorkspace,
    status: str(source.status ?? source.message ?? source.stateMessage ?? ''),
    state: str(source.state ?? document.state ?? ''),
    warning: str(source.warning ?? source.warn ?? ''),
    checkedOut: Boolean(source.checkedOut ?? source.checked_out ?? source.isCheckedOut ?? source.checkout?.mine ??
      source.checkout?.isMine ?? (document.checked_out_by && document.checked_out_by === S.user?.id)),
    checkedOutBy,
  };
}

function nodeStatus(node) {
  const outside = node.outsideWorkspace ?? node.outside_workspace ?? node.inWorkspace === false;
  if (outside) return { label: 'Outside workspace', cls: 'chip out' };
  const raw = node.status ?? node.koshaStatus ?? node.kosha_status ?? node.pdmStatus;
  if (typeof raw === 'string' && raw.trim()) {
    const text = raw.toLowerCase();
    if (text.includes('outside')) return { label: 'Outside workspace', cls: 'chip out' };
    if (text.includes('new') || text.includes('not in kosha')) return { label: 'New', cls: 'chip st-draft' };
    if (text.includes('check')) {
      if (node.checkedOutByMe || node.checked_out_to_me || text.includes('you') || text.includes(' me')) {
        return { label: 'Checked out to you', cls: 'chip st-in_work' };
      }
      return { label: 'Checked out', cls: 'chip st-spares_only' };
    }
    if (text.includes('release')) return { label: 'Released', cls: 'chip st-released' };
    if (text.includes('work') || text.includes('progress')) return { label: 'In work', cls: 'chip st-in_work' };
    return { label: raw, cls: 'chip' };
  }
  const inKosha = node.inKosha ?? node.in_kosha ?? node.documentId ?? node.document_id;
  if (!inKosha) return { label: 'New', cls: 'chip st-draft' };
  if (node.checkedOutByMe ?? node.checked_out_to_me) return { label: 'Checked out to you', cls: 'chip st-in_work' };
  if (node.checkedOutBy || node.checked_out_by) return { label: 'Checked out', cls: 'chip st-spares_only' };
  if (node.checkedOut === true) return { label: 'Checked out to you', cls: 'chip st-in_work' };
  const state = str(node.state ?? node.documentState ?? '');
  if (state === 'released') return { label: 'Released', cls: 'chip st-released' };
  if (state) return { label: state.replace(/_/g, ' '), cls: `chip st-${state}` };
  return { label: 'In Kosha', cls: 'chip st-approved' };
}

function normalizeAssembly(raw) {
  let source = [];
  if (Array.isArray(raw)) source = raw;
  else if (Array.isArray(raw?.nodes)) source = raw.nodes;
  else if (Array.isArray(raw?.assembly)) source = raw.assembly;
  else if (Array.isArray(raw?.assembly?.nodes)) source = raw.assembly.nodes;
  else if (Array.isArray(raw?.assembly?.tree)) source = raw.assembly.tree;
  else if (Array.isArray(raw?.tree)) source = raw.tree;
  else if (Array.isArray(raw?.children)) source = raw.children;
  else if (raw?.root) source = [raw.root];
  else if (raw && (raw.filename || raw.path || raw.name || raw.filePath)) source = [raw];

  const nodes = [];
  const walk = (entry, depth) => {
    if (typeof entry === 'string') entry = { path: entry, filename: baseName(entry) };
    if (!entry || typeof entry !== 'object') return;
    const path = str(entry.path ?? entry.filePath ?? entry.file_path ?? entry.fullPath ?? entry.full_path ??
      entry.filename ?? entry.name ?? '');
    const filename = str(entry.filename ?? entry.fileName ?? entry.file_name ?? entry.name ?? baseName(path));
    const node = {
      ...entry,
      raw: entry,
      path,
      filename,
      kind: kindOf(str(entry.kind ?? entry.docKind ?? entry.doc_kind ?? entry.type ?? entry.docType ?? '') ||
        filename),
      description: str(entry.description ?? entry.desc ?? ''),
      partNumber: str(entry.partNumber ?? entry.part_number ?? ''),
      depth: Number.isFinite(Number(entry.depth)) ? Number(entry.depth)
        : Number.isFinite(Number(entry.level)) ? Number(entry.level) : depth,
      checked: entry.selected !== false && entry.checked !== false,
      documentId: num(entry.documentId ?? entry.document_id ?? entry.id),
    };
    node.statusInfo = nodeStatus(node);
    nodes.push(node);
    for (const child of [...toList(entry.children), ...toList(entry.components)]) walk(child, node.depth + 1);
  };
  source.forEach(entry => walk(entry, 0));
  return nodes;
}

// ------------------------------------------------------------------ folder index

function buildFolderIndex(rows) {
  const byId = new Map();
  for (const row of rows) byId.set(row.id, { ...row });
  const roots = [];
  for (const folder of byId.values()) {
    const chain = [];
    const seen = new Set();
    let current = folder;
    while (current && !seen.has(current.id) && chain.length < 100) {
      seen.add(current.id);
      chain.unshift(current);
      current = current.parent_id ? byId.get(current.parent_id) : null;
    }
    folder.path = chain.map(part => part.name).join('/');
    folder.depth = Math.max(0, chain.length - 1);
    if (!folder.parent_id) roots.push(folder.id);
  }
  const singleRoot = roots.length === 1 ? roots[0] : null;
  for (const folder of byId.values()) {
    if (singleRoot !== null) {
      folder.displayPath = folder.id === singleRoot ? '' : folder.path.split('/').slice(1).join('/');
    } else {
      folder.displayPath = folder.path;
    }
  }
  return {
    byId,
    rows: [...byId.values()],
    rootId: singleRoot ?? roots[0] ?? null,
    rootName: singleRoot !== null ? str(byId.get(singleRoot)?.name) : '',
  };
}

function folderPath(folderId) {
  const folder = A?.folderById?.get(Number(folderId));
  return folder ? (folder.displayPath || folder.path) : '';
}

function suggestFolder(state) {
  if (!A || !state) return '';
  if (state.koshaFolder) {
    const wanted = normalizePath(state.koshaFolder).toLowerCase();
    const match = A.folders.find(folder => {
      const path = normalizePath(folder.displayPath).toLowerCase();
      return path === wanted || path.endsWith('/' + wanted) || normalizePath(folder.path).toLowerCase() === wanted;
    });
    if (match) return match.displayPath;
  }
  const relative = relativeToRoot(state.filePath, A.workspaceRoot);
  if (relative.includes('/')) {
    const directory = relative.split('/').slice(0, -1).join('/');
    const match = A.folders.find(folder => folder.displayPath.toLowerCase() === directory.toLowerCase());
    if (match) return match.displayPath;
  }
  return '';
}

// ------------------------------------------------------------------ shell

function updateHeader() {
  if (!A || A.disposed || !A.ui) return;
  const badge = A.ui.programBadge;
  const line = A.ui.workspaceLine;
  if (badge) {
    badge.hidden = !A.host;
    badge.textContent = A.host ? (A.programName || 'CAD') : '';
    badge.title = A.host ? `Connected to ${A.programName || 'the CAD program'}` : '';
  }
  if (line) {
    if (!A.host) line.textContent = 'Browser preview: browsing, projects and search are fully available.';
    else if (A.syncError) line.textContent = 'CAD add-in not connected.';
    else if (A.workspaceRoot) line.textContent = `Workspace: ${A.workspaceRoot}`;
    else line.textContent = 'Workspace folder not set';
    line.title = line.textContent;
  }
}

function syncTabs() {
  if (!A?.ui?.tabBar) return;
  const buttons = [...A.ui.tabBar.querySelectorAll('button')];
  buttons.forEach((button, index) => {
    button.setAttribute('aria-selected', String(TABS[index][0] === A.tab));
  });
}

function goTab(key) {
  if (!A || A.disposed || !TAB_KEYS.has(key)) return;
  A.tab = key;
  try { sessionStorage.setItem('kosha.addin.tab', key); } catch (e) { /* ignore */ }
  syncTabs();
  drawTab();
}

function drawTab() {
  if (!A || A.disposed || !A.ui?.body) return;
  syncTabs();
  if (A.tab === 'assembly') {
    renderAssemblyTab();
    if (A.host && !A.assembly.loaded && !A.assembly.loading) loadAssembly();
  } else if (A.tab === 'browse') {
    renderBrowseTab();
    ensureBrowse();
  } else if (A.tab === 'search') {
    renderSearchTab();
  } else {
    renderActiveTab();
  }
}

function buildShell(container, setTitle) {
  const programBadge = h('span', { class: 'chip cad-program', hidden: !A.host }, A.programName || 'CAD');
  const workspaceLine = h('div', { class: 'cad-workspace' });
  const head = h('div', { class: 'cad-head' },
    h('div', { class: 'cad-head-row' },
      h('div', { class: 'cad-brand' }, icon('cube', 16), h('b', null, 'Kosha CAD')),
      programBadge,
      h('span', { class: 'spacer' }),
      h('div', { class: 'cad-head-actions' },
        h('button', { class: 'btn ghost icon sm', 'aria-label': 'Refresh', title: 'Refresh the CAD file, folders and this tab',
          onclick: event => refreshAll(event.currentTarget) }, icon('refresh', 16)),
        A.host ? h('button', { class: 'btn ghost icon sm', 'aria-label': 'Workspace folder',
          title: 'Choose the folder where Kosha keeps checked-out CAD files', onclick: () => workspaceSettings() },
        icon('settings', 16)) : null,
        h('a', { class: 'btn ghost sm cad-open-full', href: '#/home', title: 'Browse full Kosha web inside this pane' },
          icon('home', 14), h('span', null, 'Web')),
        A.host ? h('button', { class: 'btn ghost icon sm', 'aria-label': 'Open in browser',
          title: 'Open Kosha in your default web browser',
          onclick: () => callHost('openExternal', { url: `${location.origin}/#/home` }).catch(() => {}) },
        icon('external', 14)) : null)));
  const tabBar = tabs(TABS, A.tab, key => goTab(key));
  tabBar.classList.add('cad-tabs');
  const body = h('div', { class: 'cad-body', role: 'tabpanel' });
  const notices = h('div', { class: 'cad-notices' });
  const page = h('div', { class: 'cad-page' }, head, notices, tabBar, body);
  A.ui = { body, tabBar, programBadge, workspaceLine, notices };
  refreshNotices();
  mount(container, page);
  updateHeader();
  setTitle?.('Kosha CAD');
}

function refreshNotices() {
  if (!A || A.disposed || !A.ui?.notices) return;
  mount(A.ui.notices);
  if (!A.host) {
    A.ui.notices.appendChild(banner('info',
      'Running in browser preview mode. Inside SolidWorks / CAD Task Pane, local CAD actions connect automatically.'));
  } else if (A.syncError) {
    A.ui.notices.appendChild(banner('err', `The CAD add-in did not answer syncAuth: ${A.syncError}. ` +
      'You can still browse and search Kosha.'));
  }
}

// ------------------------------------------------------------------ tab 1: active CAD

function folderSelect(selected, onPick) {
  const options = [];
  const known = A.folders.some(folder => folder.displayPath === selected);
  if (selected && !known) options.push(h('option', { value: selected, selected: true }, selected));
  for (const folder of A.folders) {
    options.push(h('option', { value: folder.displayPath, selected: folder.displayPath === selected }, folder.displayPath));
  }
  return h('select', { class: 'input', 'aria-label': 'Kosha folder', onchange: event => onPick(event.target.value) },
    h('option', { value: '' }, A.folders.length ? 'Choose a Kosha folder…' : 'No Kosha folders available'), ...options);
}

function renderActiveTab() {
  const wrap = h('div', { class: 'cad-tab' });
  mount(A.ui.body, wrap);
  if (!A.host) {
    mount(wrap, previewCard('Active CAD',
      'The active document, check-out buttons and all CAD properties appear when this page runs inside the CAD Task Pane.', [
        h('button', { class: 'btn sm primary', onclick: () => goTab('browse') }, icon('kosha', 15), 'Browse Products & Projects'),
        h('button', { class: 'btn sm', onclick: () => goTab('search') }, icon('search', 15), 'Search Kosha'),
      ]));
    return;
  }
  if (A.stateLoading && !A.state) { mount(wrap, loadingBox('Reading the active CAD document…')); return; }
  if (A.stateError) {
    mount(wrap, banner('err', A.stateError),
      h('div', { class: 'cad-btns' }, h('button', { class: 'btn sm', onclick: () => refreshActive() },
        icon('refresh', 15), 'Try again')));
    return;
  }
  const state = A.state;
  if (!hasActive(state)) {
    mount(wrap, emptyState('cube', 'No CAD file is open',
      (state && state.status) || 'Open a part, assembly or drawing in the CAD program, then choose Refresh.', [
        h('button', { class: 'btn sm', onclick: () => refreshActive() }, icon('refresh', 15), 'Refresh'),
        h('button', { class: 'btn sm ghost', onclick: () => goTab('browse') }, 'Browse Kosha instead'),
      ]));
    return;
  }

  const status = state.checkedOut ? h('span', { class: 'chip st-in_work' }, 'Checked out to you')
    : state.checkedOutBy ? h('span', { class: 'chip st-spares_only' }, `Checked out to ${state.checkedOutBy}`)
      : shortStateChip(state.state);
  const card = h('div', { class: 'cad-file-card' },
    h('div', { class: 'cad-file-head' },
      h('span', { class: 'cad-file-icon' }, icon(state.kind === 'Drawing' ? 'file' : 'cube', 18)),
      h('div', { class: 'cad-file-title-wrap' },
        h('div', { class: 'cad-file-title' }, state.filename),
        h('div', { class: 'cad-file-sub' }, h('span', { class: 'chip cad-kind' }, state.kind),
          state.revision ? h('span', { class: 'chip' }, `Rev ${state.revision}`) : null, status))),
    h('div', { class: 'cad-path', title: state.filePath }, icon('folder', 13),
      h('span', { class: 'ellipsis' }, state.filePath || 'No file path reported')),
    h('div', { class: 'cad-path' }, h('span', { class: 'cad-label' }, 'Kosha'),
      state.koshaFolder ? h('span', { class: 'chip st-approved' }, state.koshaFolder)
        : h('span', { class: 'muted' }, 'Not linked to a Kosha folder yet')),
    state.status ? h('div', { class: 'cad-note' }, state.status) : null);
  mount(wrap, card);
  const assembly = state.kind === 'Assembly';
  if (state.warning) wrap.appendChild(banner('warn', state.warning));
  if (state.insideWorkspace === false) {
    wrap.appendChild(banner('warn', assembly
      ? 'This assembly is outside the CAD workspace. Choose a Kosha folder below (Save here / Check in here), or open the Assembly tab to create all items and upload the whole local assembly.'
      : 'This file is outside the CAD workspace. Choose a Kosha folder below and click Save here (or Check in here directly).'));
  }

  // Save into a Kosha folder (also the way back into the workspace for a file opened from elsewhere).
  let saveButton = null;
  let directCheckinButton = null;
  const select = folderSelect(A.folderChoice, value => {
    A.folderChoice = value;
    if (saveButton) {
      saveButton.disabled = !value;
      saveButton.title = value ? '' : 'Choose a Kosha folder first.';
    }
    if (directCheckinButton) {
      directCheckinButton.disabled = !value;
      directCheckinButton.title = value ? '' : 'Choose a Kosha folder first.';
    }
  });
  saveButton = h('button', { class: 'btn primary sm', disabled: !A.folderChoice, onclick: () => saveActiveTo(saveButton, select.value, false),
    title: A.folderChoice ? '' : 'Choose a Kosha folder first.' }, icon('upload', 15), 'Save here');
  directCheckinButton = h('button', { class: 'btn sm', disabled: !A.folderChoice,
    title: A.folderChoice ? 'Check in directly to this Kosha folder without moving the local file' : 'Choose a Kosha folder first.',
    onclick: () => runHost(directCheckinButton, 'check in to folder', 'checkIn', {
      partNumber: A.checkout.partNumber || state.partNumber || '',
      description: A.checkout.description || state.description || '',
      comment: A.checkout.comment || '',
      keepCheckedOut: Boolean(A.checkout.keepCheckedOut),
      withComponents: assembly ? Boolean(A.checkout.withComponents) : false,
      overrideFolder: select.value,
    }, { ok: 'Checked in to Kosha.', after: () => Promise.allSettled([refreshActive(), refreshCurrentFolder()]) }) },
  icon('checkin', 15), 'Check in here');
  const renameProblem = (!state.documentId
    ? 'Check the file in first: only a file in Kosha can be renamed or moved.'
    : state.state && state.state !== 'in_work'
      ? `Only files In work can be renamed or moved. This file is ${STATE_LABEL[state.state] || state.state}.`
      : state.checkedOutBy && !state.checkedOut
        ? `This file is checked out by ${state.checkedOutBy}. Undo that check-out first.`
        : '');
  const renameButton = h('button', { class: 'btn sm', disabled: Boolean(renameProblem),
    title: renameProblem || 'Rename the file, move it to another Kosha folder or change its part number. Parent assemblies keep their references.',
    onclick: () => renameMoveDialog() },
  icon('edit', 15), 'Rename / Move');
  wrap.appendChild(h('div', { class: 'cad-section' },
    h('h3', null, icon('folderPlus', 15), 'Kosha folder'),
    h('div', { class: 'cad-note' },
      'Choose Products/…, Projects/…/MEC or another Kosha folder to save or check in directly.'),
    select,
    h('div', { class: 'cad-btns' }, saveButton, directCheckinButton, renameButton)));

  const docLink = state.documentId ? h('a', { class: 'btn sm ghost', href: `#/doc/${state.documentId}` },
    icon('external', 15), 'Open in Kosha') : null;
  const actionButton = (label, iconName, method, args, ok) => h('button', { class: 'btn sm', onclick: event =>
    runHost(event.currentTarget, label.toLowerCase(), method, args, { ok, after: () => refreshActive() }) },
  icon(iconName, 15), label);
  wrap.appendChild(h('div', { class: 'cad-section' },
    h('h3', null, icon('checkout', 15), 'Check-out and files'),
    h('div', { class: 'cad-actions' },
      actionButton('Check out', 'checkout', 'checkOut', { includeChildren: false },
        `${state.filename} is checked out to you.`),
      assembly ? actionButton('Check out + children', 'checkout', 'checkOut', { includeChildren: true },
        `${state.filename} and its children are checked out to you.`) : null,
      h('button', { class: 'btn sm', onclick: event => runHost(event.currentTarget, 'undo the check-out', 'undoCheckOut',
        { includeChildren: false }, { ok: 'Check-out released.', after: () => refreshActive() }) },
      icon('unlock', 15), 'Undo check-out'),
      assembly ? h('button', { class: 'btn sm', onclick: event => runHost(event.currentTarget, 'undo the check-out',
        'undoCheckOut', { includeChildren: true }, { ok: 'Check-out released for the assembly and its children.',
          after: () => refreshActive() }) }, icon('unlock', 15), 'Undo + children') : null,
      h('button', { class: 'btn sm', onclick: event => runHost(event.currentTarget, 'get the latest file', 'getLatest',
        { includeChildren: false }, { ok: `${state.filename} is up to date.`, after: () => refreshActive() }) },
      icon('download', 15), 'Get latest')),
    h('div', { class: 'cad-btns' },
      docLink,
      state.documentId && state.checkedOut ? h('button', { class: 'btn sm ghost', title: 'Copy the Kosha revision and properties into the open CAD file',
        onclick: event => runHost(event.currentTarget, 'sync from Kosha', 'syncWriteback', { documentId: state.documentId },
          { ok: 'Kosha data written into the CAD file.', after: () => refreshActive() }) },
      icon('revise', 15), 'Sync from Kosha') : null)));

  // Check-in panel
  const partInput = h('input', { class: 'input', value: A.checkout.partNumber || state.partNumber || '',
    placeholder: 'Part number', 'aria-label': 'Part number', oninput: event => { A.checkout.partNumber = event.target.value; } });
  const descriptionInput = h('input', { class: 'input', value: A.checkout.description || state.description || '',
    placeholder: 'Description', 'aria-label': 'Description',
    oninput: event => { A.checkout.description = event.target.value; } });
  const commentInput = h('textarea', { class: 'input', placeholder: 'What changed? e.g. “Bore changed to Ø82 H7”',
    'aria-label': 'Check-in comment', oninput: event => { A.checkout.comment = event.target.value; } },
  A.checkout.comment || '');
  const keep = h('input', { type: 'checkbox', checked: A.checkout.keepCheckedOut,
    onchange: event => { A.checkout.keepCheckedOut = event.target.checked; } });
  const children = h('input', { type: 'checkbox', checked: A.checkout.withComponents !== false,
    onchange: event => { A.checkout.withComponents = event.target.checked; } });
  const prefix = h('input', { class: 'input', value: A.nextPrefix || '', placeholder: 'Prefix, e.g. MX-100-',
    'aria-label': 'Part number prefix', oninput: event => { A.nextPrefix = event.target.value; } });
  const nextButton = h('button', { class: 'btn sm', onclick: () => nextNumber(nextButton, partInput, prefix.value) },
    icon('plus', 15), 'Next number');
  const checkinButton = h('button', { class: 'btn primary sm', onclick: () => runHost(checkinButton, 'check in the file', 'checkIn', {
    partNumber: partInput.value.trim(),
    description: descriptionInput.value.trim(),
    comment: commentInput.value.trim(),
    keepCheckedOut: keep.checked,
    withComponents: assembly ? children.checked : false,
    overrideFolder: A.folderChoice || '',
  }, { ok: `Checked in ${state.filename}.`, after: async () => { A.assembly.loaded = false; await refreshActive(); } }) },
  icon('checkin', 15), 'Check in');
  wrap.appendChild(h('div', { class: 'cad-section' },
    h('h3', null, icon('checkin', 15), 'Check in'),
    h('div', { class: 'cad-field-row' }, h('label', null, 'Part number'), partInput,
      h('div', { class: 'cad-inline' }, prefix, nextButton)),
    h('div', { class: 'cad-field-row' }, h('label', null, 'Description'), descriptionInput),
    h('div', { class: 'cad-field-row' }, h('label', null, 'Comment'), commentInput),
    h('label', { class: 'check' }, keep, 'Keep checked out'),
    assembly ? h('label', { class: 'check' }, children, 'Also check in new/changed children') : null,
    h('div', { class: 'cad-btns' }, checkinButton)));

  wrap.appendChild(propertiesSection(state));
}

function propertiesSection(_state) {
  const list = h('div', { class: 'cad-prop-list' });
  const filter = h('input', { class: 'input', type: 'search', placeholder: 'Filter properties…',
    'aria-label': 'Filter properties', oninput: event => filterProperties(event.target.value) });
  const details = h('details', { class: 'cad-props' },
    h('summary', null, h('span', null, `All CAD properties (${A.props.length})`),
      h('span', { class: 'muted small' }, 'Edit, then write to CAD')),
    h('div', { class: 'cad-props-body' }, filter, list,
      h('div', { class: 'cad-btns' },
        h('button', { class: 'btn sm', onclick: () => addProperty(list) }, icon('plus', 14), 'Add property'),
        h('button', { class: 'btn primary sm', onclick: event => writeProperties(event.currentTarget) },
          icon('upload', 14), 'Write properties to CAD'))));
  A.ui.propsList = list;
  fillProperties(list);
  return details;
}

function fillProperties(list) {
  if (!list) return;
  mount(list);
  if (!A.props.length) {
    list.appendChild(h('div', { class: 'cad-note' }, 'No custom properties were reported. Use Add property to create one.'));
    return;
  }
  for (const property of A.props) {
    const isNew = property.isNew;
    const name = isNew
      ? h('input', { class: 'input cad-prop-name-input', value: property.name || '', placeholder: 'Property name',
        'aria-label': 'Property name', oninput: event => {
          property.name = event.target.value;
          const row = event.target.closest('.cad-prop-row');
          if (row) row.dataset.name = event.target.value.toLowerCase();
        } })
      : h('span', { class: 'cad-prop-name', title: property.name }, property.name);
    const value = h('input', { class: 'input', value: property.value ?? '', 'aria-label': property.name || 'Property value',
      oninput: event => { property.value = event.target.value; } });
    const row = h('div', { class: `cad-prop-row${isNew ? ' has-remove' : ''}`,
      dataset: { name: (property.name || '').toLowerCase() } },
    name, value, isNew ? h('button', { class: 'btn ghost icon sm', 'aria-label': 'Remove property',
      title: 'Remove this new property', onclick: () => {
        A.props = A.props.filter(entry => entry !== property);
        fillProperties(list);
      } }, icon('x', 13)) : null);
    list.appendChild(row);
  }
}

function filterProperties(query) {
  const needle = str(query).trim().toLowerCase();
  const list = A?.ui?.propsList;
  if (!list) return;
  for (const row of list.querySelectorAll('.cad-prop-row')) {
    const input = row.querySelector('input:not(.cad-prop-name-input)');
    const value = input ? input.value.toLowerCase() : '';
    row.hidden = Boolean(needle) && !row.dataset.name.includes(needle) && !value.includes(needle);
  }
}

function addProperty(list) {
  A.props.push({ name: '', value: '', isNew: true });
  fillProperties(list);
  list.querySelector('.cad-prop-row:last-child .cad-prop-name-input')?.focus();
}

async function writeProperties(button) {
  const properties = {};
  for (const property of A.props) {
    const name = str(property.name).trim();
    if (name) properties[name] = property.value ?? '';
  }
  if (!Object.keys(properties).length) { toast('There are no properties to write.', 'err'); return; }
  const count = Object.keys(properties).length;
  await runHost(button, 'write the properties to CAD', 'saveProperties', { properties }, {
    ok: `Wrote ${count} ${count === 1 ? 'property' : 'properties'} to CAD.`,
    after: () => refreshActive(),
  });
}

async function nextNumber(button, target, prefix) {
  if (!A || !A.host) { toast('The CAD add-in is not connected.', 'err'); return; }
  if (button) button.disabled = true;
  try {
    const result = await callHost('nextNumber', { prefix: str(prefix).trim() });
    const number = typeof result === 'string' ? result
      : str(result?.partNumber ?? result?.part_number ?? result?.number ?? result?.next ?? '');
    if (!number) { toast('The CAD add-in did not return a part number.', 'err'); return; }
    target.value = number;
    A.checkout.partNumber = number;
    toast(`Next part number: ${number}`, 'ok');
  } catch (error) {
    toast(`Could not get the next part number: ${errText(error)}`, 'err');
  } finally {
    if (button && button.isConnected) button.disabled = false;
  }
}

function renameMoveDialog() {
  if (!A || !A.host) { toast('The CAD add-in is not connected.', 'err'); return; }
  const state = A.state;
  if (!state || !state.documentId) { toast('Check the file in first: only a file in Kosha can be renamed or moved.', 'err'); return; }
  const currentFolder = suggestFolder(state) || state.koshaFolder || '';
  const folderChoice = { value: currentFolder };
  const nameInput = h('input', { class: 'input', value: state.filename || '', 'aria-label': 'New file name' });
  const folderPicker = folderSelect(currentFolder, value => { folderChoice.value = value; });
  const partInput = h('input', { class: 'input', value: state.partNumber || '', 'aria-label': 'New part number' });
  const reasonInput = h('input', { class: 'input', placeholder: 'Why is it renamed or moved? (optional)',
    'aria-label': 'Reason for the rename or move' });
  dialog({
    title: 'Rename or move',
    body: h('div', { class: 'cad-tab' },
      h('div', { class: 'cad-note' },
        'Kosha keeps the part and its history. Parent assemblies in your workspace have their references ' +
        'updated, so they keep opening the renamed file.'),
      h('div', { class: 'field' }, h('label', null, 'New file name'), nameInput),
      h('div', { class: 'field' }, h('label', null, 'Kosha folder'), folderPicker,
        h('span', { class: 'hint' }, 'Choose another folder to move the file; keep the current one to rename it only.')),
      h('div', { class: 'field' }, h('label', null, 'Part number'), partInput,
        h('span', { class: 'hint' }, 'Change it only when the part really gets a new number.')),
      h('div', { class: 'field' }, h('label', null, 'Reason'), reasonInput)),
    actions: [
      { label: 'Cancel' },
      { label: 'Rename / Move', primary: true, onClick: async () => {
        const nextName = nameInput.value.trim();
        const nextPart = partInput.value.trim();
        if (!nextName) { toast('Enter a file name.', 'err'); return false; }
        if (nextName === state.filename && nextPart === (state.partNumber || '') &&
            (!folderChoice.value || folderChoice.value === currentFolder)) {
          toast('Nothing would change: edit the name, the folder or the part number first.', 'err');
          return false;
        }
        const result = await callHost('renameOrMove', {
          koshaFolder: folderChoice.value || '',
          fileName: nextName,
          partNumber: nextPart,
          reason: reasonInput.value.trim(),
        });
        const failed = result && result.ok === false;
        toast(summarize(result, 'The file was renamed or moved.'), failed ? 'err' : 'ok');
        A.assembly.loaded = false;
        A.checkout.partNumber = '';
        A.checkout.description = '';
        A.folderChoice = '';
        await Promise.allSettled([loadFolders(), refreshActive(), refreshCurrentFolder()]);
        return true;
      } },
    ],
  });
}

// ------------------------------------------------------------------ tab 2: assembly

function selectedPaths() {
  if (!A) return [];
  return A.assembly.nodes.filter(node => node.checked)
    .map(node => node.path || node.filePath || node.filename).filter(Boolean);
}

function updatePdmState() {
  if (!A?.ui?.assemblyCount) return;
  const count = A.assembly.nodes.filter(node => node.checked).length;
  A.ui.assemblyCount.textContent = `${plural(A.assembly.nodes.length, 'file')} · ${count} selected`;
  for (const button of A.ui.pdmButtons || []) {
    button.disabled = count === 0;
    button.title = count ? '' : 'Select at least one file in the tree first.';
  }
}

function renderAssemblyTab() {
  const wrap = h('div', { class: 'cad-tab' });
  mount(A.ui.body, wrap);
  if (!A.host) {
    mount(wrap, previewCard('Assembly',
      'The recursive assembly tree, check-out and the bulk “create items and upload” workflow need the CAD Task Pane. ' +
      'Products & Projects and Search work here in the browser.', [
        h('button', { class: 'btn sm primary', onclick: () => goTab('browse') }, 'Browse products & projects'),
        h('button', { class: 'btn sm', onclick: () => goTab('search') }, 'Search Kosha'),
      ]));
    return;
  }
  if (A.assembly.loading && !A.assembly.nodes.length) { mount(wrap, loadingBox('Reading the assembly tree…')); return; }
  if (A.assembly.error) {
    mount(wrap, banner('err', A.assembly.error),
      h('div', { class: 'cad-btns' }, h('button', { class: 'btn sm', onclick: () => loadAssembly() },
        icon('refresh', 15), 'Inspect again')));
    return;
  }
  if (!A.assembly.nodes.length) {
    mount(wrap, emptyState('cube', 'No active assembly',
      'Open an assembly or subassembly in CAD, then inspect it again.', [
        h('button', { class: 'btn sm', onclick: () => loadAssembly() }, icon('refresh', 15), 'Inspect assembly'),
      ]));
    return;
  }

  if (A.projects === null && !A.projectsLoading) loadProjects();

  const count = h('span', { class: 'cad-note' }, '');
  A.ui.assemblyCount = count;
  const list = h('div', { class: 'cad-node-list' });
  for (const node of A.assembly.nodes) {
    const checkbox = h('input', { type: 'checkbox', checked: node.checked, 'aria-label': `Select ${node.filename}`,
      onchange: event => { node.checked = event.target.checked; updatePdmState(); } });
    const status = node.statusInfo || nodeStatus(node);
    const partNumber = h('input', { class: 'input', value: node.partNumber || '', placeholder: 'Part number',
      'aria-label': `Part number for ${node.filename}`, oninput: event => { node.partNumber = event.target.value; } });
    list.appendChild(h('div', { class: 'cad-node', style: { paddingLeft: `${8 + Math.min(node.depth || 0, 8) * 10}px` } },
      checkbox,
      h('div', { class: 'cad-node-main' },
        h('div', { class: 'cad-node-title' },
          h('span', { class: 'cad-node-file' }, node.filename),
          h('span', { class: 'chip cad-kind' }, node.kind),
          h('span', { class: status.cls }, status.label)),
        node.path && node.path !== node.filename ? h('div', { class: 'cad-node-sub', title: node.path }, node.path) : null,
        h('div', { class: 'cad-pn-row' }, h('span', null, 'Part no.'), partNumber))));
  }
  const selectAll = h('button', { class: 'btn sm ghost', onclick: () => {
    for (const node of A.assembly.nodes) node.checked = true;
    for (const input of list.querySelectorAll('input[type=checkbox]')) input.checked = true;
    updatePdmState();
  } }, 'Select all');
  const selectNone = h('button', { class: 'btn sm ghost', onclick: () => {
    for (const node of A.assembly.nodes) node.checked = false;
    for (const input of list.querySelectorAll('input[type=checkbox]')) input.checked = false;
    updatePdmState();
  } }, 'None');
  wrap.appendChild(h('div', { class: 'cad-section' },
    h('h3', null, icon('cube', 15), 'Assembly tree'),
    h('div', { class: 'cad-inline' }, count, h('span', { class: 'spacer' }), selectAll, selectNone),
    list));

  // Recursive actions for an assembly already in Kosha.
  const comment = h('textarea', { class: 'input', placeholder: 'Comment for the check-in (optional)',
    'aria-label': 'Comment for the recursive check-in', oninput: event => { A.assembly.comment = event.target.value; } },
  A.assembly.comment || '');
  const keep = h('input', { type: 'checkbox', checked: A.assembly.keepCheckedOut,
    onchange: event => { A.assembly.keepCheckedOut = event.target.checked; } });
  const pdmButton = (label, iconName, method, argsFor, ok) => h('button', { class: 'btn sm', onclick: event => {
    const paths = selectedPaths();
    if (!paths.length) { toast('Select at least one file in the tree first.', 'err'); return; }
    return runHost(event.currentTarget, label.toLowerCase(), method, argsFor(paths), {
      ok,
      after: () => loadAssembly(),
    });
  } }, icon(iconName, 15), label);
  const pdmButtons = [
    pdmButton('Check out selected', 'checkout', 'checkOut', paths => ({ includeChildren: true, selectedPaths: paths }),
      'The selected files are checked out to you.'),
    pdmButton('Check in selected', 'checkin', 'checkIn', paths => ({
      withComponents: true, selectedPaths: paths, comment: A.assembly.comment || '',
      keepCheckedOut: Boolean(A.assembly.keepCheckedOut),
    }), 'The selected files are checked in.'),
    pdmButton('Undo check-out selected', 'unlock', 'undoCheckOut', paths => ({ includeChildren: true, selectedPaths: paths }),
      'The selected check-outs are released.'),
    pdmButton('Get latest selected', 'download', 'getLatest', paths => ({ includeChildren: true, selectedPaths: paths }),
      'The selected files are up to date.'),
  ];
  A.ui.pdmButtons = pdmButtons;
  wrap.appendChild(h('div', { class: 'cad-section' },
    h('h3', null, icon('checkout', 15), 'Recursive check-out and check-in'),
    h('div', { class: 'cad-note' }, 'The ticked files in the tree are used by these buttons.'),
    h('div', { class: 'cad-field-row' }, h('label', null, 'Comment for check-in'), comment),
    h('label', { class: 'check' }, keep, 'Keep the selected files checked out'),
    h('div', { class: 'cad-actions' }, pdmButtons)));
  updatePdmState();

  const copySection = copyTreeSection();
  if (copySection) wrap.appendChild(copySection);
  wrap.appendChild(bulkSection());
}

function copyTreeSection() {
  if (!A.host || !A.assembly.nodes.length) return null;
  if (A.projects === null && !A.projectsLoading) loadProjects();
  let refreshRun = () => {};
  const folderSlot = h('div', { class: 'cad-field-row' });
  const paintFolders = () => {
    const available = foldersForProject(A.copyTree.projectId).filter(folder => folder.displayPath);
    const known = available.some(folder => folder.displayPath === A.copyTree.targetKoshaFolder);
    const picker = h('select', { class: 'input', 'aria-label': 'Copy tree target Kosha folder',
      onchange: event => { A.copyTree.targetKoshaFolder = event.target.value; refreshRun(); } },
    h('option', { value: '' }, available.length ? 'Choose the target Kosha folder…' : 'No Kosha folders available'),
    !known && A.copyTree.targetKoshaFolder
      ? h('option', { value: A.copyTree.targetKoshaFolder, selected: true }, A.copyTree.targetKoshaFolder) : null,
    ...available.map(folder => h('option', { value: folder.displayPath,
      selected: folder.displayPath === A.copyTree.targetKoshaFolder }, folder.displayPath)));
    mount(folderSlot, h('label', null, 'Clone into Kosha folder'), picker);
  };
  paintFolders();

  const projects = A.projects || [];
  const projectSelect = h('select', { class: 'input', 'aria-label': 'Project of the clone', onchange: event => {
    const project = projects.find(entry => String(entry.id) === String(event.target.value));
    A.copyTree.projectId = project ? project.id : null;
    A.copyTree.projectCode = project ? project.code : '';
    const available = foldersForProject(A.copyTree.projectId);
    const root = project ? folderPath(project.folder_id) : '';
    const suggested = available.find(folder => /(^|\/)MEC$/i.test(folder.displayPath)) ||
      available.find(folder => folder.displayPath === root) || available[0];
    if (suggested && suggested.displayPath) A.copyTree.targetKoshaFolder = suggested.displayPath;
    paintFolders();
    refreshRun();
  } },
  h('option', { value: '' }, 'No project (optional)'),
  ...projects.map(project => h('option', { value: String(project.id),
    selected: String(project.id) === String(A.copyTree.projectId) },
  `${project.code}${project.name ? ' — ' + project.name : ''}`)));

  const prefix = h('input', { class: 'input', value: A.copyTree.prefix || '',
    placeholder: 'Part number prefix, e.g. CL-100-', 'aria-label': 'Part number prefix for the clone',
    oninput: event => { A.copyTree.prefix = event.target.value; refreshRun(); } });
  const drawings = h('input', { type: 'checkbox', checked: A.copyTree.includeDrawings !== false,
    onchange: event => { A.copyTree.includeDrawings = event.target.checked; } });
  const keep = h('input', { type: 'checkbox', checked: A.copyTree.keepCheckedOut,
    onchange: event => { A.copyTree.keepCheckedOut = event.target.checked; } });
  const rows = A.assembly.nodes.map(node => {
    const key = nodeKey(node);
    const current = A.copyTree.actions[key] || 'Copy';
    const action = h('select', { class: 'input', 'aria-label': `Copy action for ${node.filename}`,
      onchange: event => { A.copyTree.actions[key] = event.target.value; refreshRun(); } },
    h('option', { value: 'Copy', selected: current === 'Copy' }, 'Copy (new part number)'),
    h('option', { value: 'Reuse', selected: current === 'Reuse' }, 'Reuse the existing file'));
    return h('div', { class: 'cad-node', style: { paddingLeft: `${8 + Math.min(node.depth || 0, 8) * 10}px` } },
      h('div', { class: 'cad-node-main' },
        h('div', { class: 'cad-node-title' },
          h('span', { class: 'cad-node-file' }, node.filename),
          h('span', { class: 'chip cad-kind' }, node.kind)),
        h('div', { class: 'cad-pn-row' }, h('span', null, 'Action'), action)));
  });
  const run = h('button', { class: 'btn primary', onclick: () => copyTree(run) },
    icon('layers', 15), A.copyTree.running ? 'Copying…' : 'Copy tree & upload clone');
  refreshRun = () => {
    const reasons = [];
    if (!A.assembly.nodes.length) reasons.push('open an assembly in CAD first');
    if (!A.copyTree.targetKoshaFolder) reasons.push('choose the target Kosha folder');
    if (!str(A.copyTree.prefix).trim()) reasons.push('enter a part number prefix');
    run.disabled = reasons.length > 0 || A.copyTree.running;
    run.title = reasons.length ? `To copy the tree, ${reasons.join(' and ')}.` : '';
  };
  refreshRun();

  return h('details', { class: 'cad-props cad-copytree' },
    h('summary', null, h('span', null, icon('layers', 15), ' Copy Tree (clone assembly)'),
      h('span', { class: 'muted small' }, 'new part numbers, references kept')),
    h('div', { class: 'cad-props-body' },
      h('div', { class: 'cad-note' },
        'Kosha copies every file with a new part number and remaps the references inside the copies, so the clone ' +
        'opens without pointing back at the original. Mark standard parts Reuse to keep using the existing file.'),
      folderSlot,
      h('div', { class: 'cad-field-row' }, h('label', null, 'Project (links the clone)'), projectSelect),
      h('div', { class: 'cad-field-row' }, h('label', null, 'Part number prefix'), prefix),
      h('label', { class: 'check' }, drawings, 'Also copy matching 2D drawings (.SLDDRW)'),
      h('label', { class: 'check' }, keep, 'Keep the cloned root checked out'),
      h('div', { class: 'cad-node-list' }, rows),
      h('div', { class: 'cad-btns' }, run),
      A.copyTree.result ? copyTreeResult(A.copyTree.result) : null));
}

function copyTreeResult(result) {
  const copied = toList(result?.copied).map(entry => typeof entry === 'object' && entry
    ? [entry.partNumber, entry.fileName].filter(Boolean).join(' · ')
    : entry);
  const reused = toList(result?.reused);
  const skipped = toList(result?.skipped);
  const errors = toList(result?.errors);
  const failed = errors.length > 0 || result?.ok === false;
  const listBlock = (title, entries) => {
    if (!entries.length) return null;
    return h('div', null, h('div', { class: 'cad-summary-k' }, `${title} (${entries.length})`),
      h('ul', null, entries.slice(0, 50).map(entry => h('li', null, labelOf(entry))),
        entries.length > 50 ? h('li', { class: 'muted' }, `… and ${entries.length - 50} more`) : null));
  };
  return h('div', { class: 'cad-summary' },
    h('div', { class: `banner ${failed ? 'err' : 'ok'}` }, icon(failed ? 'warn' : 'check'),
      h('div', null, summarize(result, failed ? 'The copy finished with problems.' : 'The tree was copied.'))),
    listBlock('Copied files', copied),
    listBlock('Reused', reused),
    listBlock('Skipped', skipped),
    listBlock('Errors', errors));
}

async function copyTree(button) {
  if (!A || !A.host) { toast('The CAD add-in is not connected.', 'err'); return; }
  if (!A.assembly.nodes.length) { toast('Open an assembly in CAD first.', 'err'); return; }
  if (!A.copyTree.targetKoshaFolder) { toast('Choose the target Kosha folder first.', 'err'); return; }
  if (!str(A.copyTree.prefix).trim()) { toast('Enter a part number prefix, e.g. CL-100-.', 'err'); return; }
  const session = A;
  const overrides = {};
  for (const node of A.assembly.nodes) {
    const action = A.copyTree.actions[nodeKey(node)] || 'Copy';
    if (action === 'Reuse') overrides[node.path || node.filename] = { action };
  }
  const args = {
    targetKoshaFolder: A.copyTree.targetKoshaFolder,
    partNumberPrefix: str(A.copyTree.prefix).trim(),
    projectCode: A.copyTree.projectCode || '',
    comment: A.copyTree.comment || '',
    includeDrawings: A.copyTree.includeDrawings !== false,
    keepCheckedOut: Boolean(A.copyTree.keepCheckedOut),
    overrides,
  };
  A.copyTree.running = true;
  A.copyTree.result = null;
  if (button) { button.disabled = true; button.textContent = 'Copying…'; }
  try {
    const result = await callHost('copyTree', args);
    if (!alive(session)) return;
    A.copyTree.result = result;
    const failed = toList(result?.errors).length > 0 || result?.ok === false;
    toast(summarize(result, 'The tree was copied.'), failed ? 'err' : 'ok');
    A.assembly.loaded = false;
    await Promise.allSettled([loadAssembly(), refreshActive({ noRender: true }), refreshCurrentFolder()]);
    if (alive(session) && A.tab === 'assembly') renderAssemblyTab();
  } catch (error) {
    if (!alive(session)) return;
    A.copyTree.result = { error: errText(error) };
    toast(`Could not copy the tree: ${errText(error)}`, 'err');
    if (A.tab === 'assembly') renderAssemblyTab();
  } finally {
    if (alive(session)) {
      A.copyTree.running = false;
      if (A.tab === 'assembly') renderAssemblyTab();
    }
  }
}

function foldersForProject(projectId) {
  const project = (A.projects || []).find(entry => String(entry.id) === String(projectId));
  if (!project) return A.folders;
  const root = folderPath(project.folder_id);
  if (!root) return A.folders;
  const inside = A.folders.filter(folder => folder.displayPath === root ||
    folder.displayPath.startsWith(root + '/'));
  return inside.length ? inside : A.folders;
}

function bulkFolders() {
  return foldersForProject(A.bulk.projectId);
}

function bulkSection() {
  let refreshRun = () => {};
  const folderSlot = h('div', { class: 'cad-field-row' });
  const paintFolders = () => {
    const available = bulkFolders();
    const inside = available.some(folder => folder.displayPath === A.bulk.targetKoshaFolder);
    const folderSelect = h('select', { class: 'input', 'aria-label': 'Target Kosha folder',
      onchange: event => { A.bulk.targetKoshaFolder = event.target.value; refreshRun(); } },
    h('option', { value: '' }, available.length ? 'Choose the target Kosha folder…' : 'No Kosha folders available'),
    !inside && A.bulk.targetKoshaFolder
      ? h('option', { value: A.bulk.targetKoshaFolder, selected: true }, A.bulk.targetKoshaFolder) : null,
    ...available.map(folder => h('option', { value: folder.displayPath,
      selected: folder.displayPath === A.bulk.targetKoshaFolder }, folder.displayPath)));
    mount(folderSlot, h('label', null, 'Target Kosha folder'), folderSelect);
  };
  paintFolders();

  const projects = A.projects || [];
  const projectSelect = h('select', { class: 'input', 'aria-label': 'Project', onchange: event => {
    const project = projects.find(entry => String(entry.id) === String(event.target.value));
    A.bulk.projectId = project ? project.id : null;
    A.bulk.projectCode = project ? project.code : '';
    const available = bulkFolders();
    const root = project ? folderPath(project.folder_id) : '';
    const suggested = available.find(folder => /(^|\/)MEC$/i.test(folder.displayPath)) ||
      available.find(folder => folder.displayPath === root) || available[0];
    A.bulk.targetKoshaFolder = suggested ? suggested.displayPath : '';
    paintFolders();
    refreshRun();
  } },
  h('option', { value: '' }, 'No project (optional)'),
  ...projects.map(project => h('option', { value: String(project.id),
    selected: String(project.id) === String(A.bulk.projectId) }, `${project.code}${project.name ? ' — ' + project.name : ''}`)));

  const prefix = h('input', { class: 'input', value: A.bulk.prefix || '', placeholder: 'Part number prefix, e.g. MX-100-',
    'aria-label': 'Part number prefix', oninput: event => { A.bulk.prefix = event.target.value; } });
  const autoNumber = h('input', { type: 'checkbox', checked: A.bulk.autoNumberMissing,
    onchange: event => { A.bulk.autoNumberMissing = event.target.checked; } });
  const moveFiles = h('input', { type: 'checkbox', checked: A.bulk.moveIntoWorkspace,
    onchange: event => { A.bulk.moveIntoWorkspace = event.target.checked; } });
  const includeDrawings = h('input', { type: 'checkbox', checked: A.bulk.includeDrawings !== false,
    onchange: event => { A.bulk.includeDrawings = event.target.checked; } });
  const comment = h('textarea', { class: 'input', placeholder: 'Comment for the uploaded files (optional)',
    'aria-label': 'Comment for the bulk upload', oninput: event => { A.bulk.comment = event.target.value; } },
  A.bulk.comment || '');
  const keep = h('input', { type: 'checkbox', checked: A.bulk.keepCheckedOut,
    onchange: event => { A.bulk.keepCheckedOut = event.target.checked; } });
  const run = h('button', { class: 'btn primary', onclick: () => bulkUpload(run) },
    icon('upload', 15), A.bulk.running ? 'Uploading…' : 'Create all items & upload assembly');
  refreshRun = () => {
    const reasons = [];
    if (!A.assembly.nodes.length) reasons.push('open an assembly in CAD first');
    if (!A.bulk.targetKoshaFolder) reasons.push('choose the target Kosha folder');
    run.disabled = reasons.length > 0 || A.bulk.running;
    run.title = reasons.length ? `To upload, ${reasons.join(' and ')}.` : '';
  };
  refreshRun();
  const panel = h('div', { class: 'cad-section' },
    h('h3', null, icon('layers', 15), 'Create items & upload local assembly'),
    h('div', { class: 'cad-note' },
      'Kosha creates a part for every file, numbers the missing ones and uploads the whole assembly. ' +
      'Files outside the workspace are uploaded without moving them unless you ask.'),
    folderSlot,
    h('div', { class: 'cad-field-row' }, h('label', null, 'Project (links every new item and file)'), projectSelect),
    A.projectsError ? h('div', { class: 'cad-note' },
      `Projects could not be loaded: ${A.projectsError} You can still upload without linking a project.`) : null,
    h('div', { class: 'cad-field-row' }, h('label', null, 'Part number prefix'), prefix),
    h('label', { class: 'check' }, autoNumber, 'Auto-generate missing part numbers'),
    h('label', { class: 'check' }, includeDrawings, 'Also upload matching 2D drawings (.SLDDRW) in the same folder'),
    h('label', { class: 'check' }, moveFiles, 'Copy/save files into local workspace'),
    h('div', { class: 'cad-field-row' }, h('label', null, 'Comment'), comment),
    h('label', { class: 'check' }, keep, 'Keep the uploaded files checked out'),
    h('div', { class: 'cad-btns' }, run));
  if (A.bulk.result) panel.appendChild(bulkResult(A.bulk.result));
  return panel;
}

function bulkResult(result) {
  const lists = {
    created: toList(result?.createdItems ?? result?.created_items ?? result?.itemsCreated ?? result?.items_created ??
      result?.created ?? result?.items),
    uploaded: toList(result?.uploadedDocuments ?? result?.uploaded_documents ?? result?.documentsUploaded ??
      result?.documents_uploaded ?? result?.uploaded ?? result?.documents),
    skipped: toList(result?.skipped ?? result?.skippedFiles ?? result?.skipped_files ?? result?.skippedItems ??
      result?.skipped_items),
    errors: toList(result?.errors ?? result?.failures ?? result?.problems ?? result?.error),
  };
  const failed = lists.errors.length > 0 || result?.ok === false;
  const listBlock = (title, entries) => {
    if (!entries.length) return null;
    return h('div', null, h('div', { class: 'cad-summary-k' }, `${title} (${entries.length})`),
      h('ul', null, entries.slice(0, 50).map(entry => h('li', null, labelOf(entry))),
        entries.length > 50 ? h('li', { class: 'muted' }, `… and ${entries.length - 50} more`) : null));
  };
  return h('div', { class: 'cad-summary' },
    h('div', { class: `banner ${failed ? 'err' : 'ok'}` }, icon(failed ? 'warn' : 'check'),
      h('div', null, summarize(result, failed ? 'Upload finished with problems.' : 'Upload finished.'))),
    listBlock('Created items', lists.created),
    listBlock('Uploaded files', lists.uploaded),
    listBlock('Skipped', lists.skipped),
    listBlock('Errors', lists.errors));
}

async function bulkUpload(button) {
  if (!A || !A.host) { toast('The CAD add-in is not connected.', 'err'); return; }
  if (!A.bulk.targetKoshaFolder) { toast('Choose the target Kosha folder first.', 'err'); return; }
  if (!A.assembly.nodes.length) { toast('Open an assembly in CAD first.', 'err'); return; }
  const session = A;
  const overrides = {};
  for (const node of A.assembly.nodes) {
    const key = node.path || node.filename;
    if (!key) continue;
    const entry = {};
    if (node.partNumber) entry.partNumber = node.partNumber;
    if (node.description) entry.description = node.description;
    if (node.filename) entry.filename = node.filename;
    if (Object.keys(entry).length) overrides[key] = entry;
  }
  const args = {
    targetKoshaFolder: A.bulk.targetKoshaFolder,
    partNumberPrefix: A.bulk.prefix || '',
    autoNumberMissing: Boolean(A.bulk.autoNumberMissing),
    moveIntoWorkspace: Boolean(A.bulk.moveIntoWorkspace),
    includeDrawings: A.bulk.includeDrawings !== false,
    projectCode: A.bulk.projectCode || '',
    comment: A.bulk.comment || '',
    keepCheckedOut: Boolean(A.bulk.keepCheckedOut),
    overrides,
  };
  A.bulk.running = true;
  A.bulk.result = null;
  if (button) { button.disabled = true; button.textContent = 'Uploading…'; }
  try {
    const result = await callHost('bulkUploadAssembly', args);
    if (!alive(session)) return;
    A.bulk.result = result;
    const lists = [result?.errors, result?.failures, result?.error].flatMap(value => toList(value));
    toast(summarize(result, 'Items created and assembly uploaded.'), lists.length ? 'err' : 'ok');
    A.assembly.loaded = false;
    await Promise.allSettled([loadAssembly(), refreshActive({ noRender: true }), refreshCurrentFolder()]);
    if (alive(session) && A.tab === 'assembly') renderAssemblyTab();
  } catch (error) {
    if (!alive(session)) return;
    A.bulk.result = { error: errText(error) };
    toast(`Could not create and upload the assembly: ${errText(error)}`, 'err');
    if (A.tab === 'assembly') renderAssemblyTab();
  } finally {
    if (alive(session)) {
      A.bulk.running = false;
      if (A.tab === 'assembly') renderAssemblyTab();
    }
  }
}

// ------------------------------------------------------------------ tab 3: products & projects

function productsFolderId() {
  if (!A || !A.foldersAll) return null;
  const match = A.foldersAll.find(f => str(f.name).toLowerCase() === 'products' && f.depth <= 1)
    || A.foldersAll.find(f => str(f.name).toLowerCase() === 'products');
  return match ? match.id : A.rootId;
}

function renderBrowseTab() {
  const wrap = h('div', { class: 'cad-tab' });
  mount(A.ui.body, wrap);
  const pickMode = mode => {
    A.browse.mode = mode;
    try { sessionStorage.setItem('kosha.addin.browseMode', mode); } catch (e) { /* ignore */ }
    if (mode === 'products') {
      const pid = productsFolderId();
      if (pid) loadFolder(pid);
    } else if (mode === 'folders' && A.rootId) {
      loadFolder(A.rootId);
    }
    renderBrowseTab();
    ensureBrowse();
  };
  const switcher = h('div', { class: 'seg cad-seg', role: 'group', 'aria-label': 'Browse section' },
    h('button', { 'aria-pressed': String(A.browse.mode === 'products'), onclick: () => pickMode('products') },
      icon('cube', 14), 'Products'),
    h('button', { 'aria-pressed': String(A.browse.mode === 'projects'), onclick: () => pickMode('projects') },
      icon('layers', 14), 'Projects'),
    h('button', { 'aria-pressed': String(A.browse.mode === 'folders'), onclick: () => pickMode('folders') },
      icon('kosha', 14), 'All folders'));
  const slot = h('div', { class: 'cad-browse-slot' });
  A.ui.browseSlot = slot;
  wrap.appendChild(switcher);
  wrap.appendChild(slot);
  renderBrowsePane();
}

function renderBrowsePane() {
  if (!A || A.disposed || A.tab !== 'browse' || !A.ui?.browseSlot) return;
  if (A.browse.mode === 'projects') renderProjectsPane(A.ui.browseSlot);
  else renderFoldersPane(A.ui.browseSlot);
}

function ensureBrowse() {
  if (!A || A.disposed) return;
  if (A.browse.mode === 'projects') {
    if (A.projects === null && !A.projectsLoading) loadProjects();
  } else if (!A.browse.contents && !A.browse.loading) {
    const startId = A.browse.mode === 'products' ? (productsFolderId() || A.rootId) : A.rootId;
    if (startId) loadFolder(startId);
  }
}

function folderSaveBar(targetPath, options = {}) {
  if (!A.host) return null;
  const ready = hasActive(A.state);
  const canSave = ready && Boolean(targetPath);
  const why = !ready ? 'Open a part or assembly in CAD first.'
    : !targetPath ? 'This project has no folder to save into yet.' : '';
  const save = h('button', { class: 'btn primary sm', disabled: !canSave, title: why,
    onclick: event => saveActiveTo(event.currentTarget, targetPath, false) },
  icon('upload', 14), 'Save active CAD here');
  const saveCheckin = options.checkin === false ? null : h('button', { class: 'btn sm', disabled: !canSave,
    title: why, onclick: event => saveActiveTo(event.currentTarget, targetPath, true) },
  icon('checkin', 14), 'Save & Check in here');
  return h('div', { class: 'cad-section' },
    h('h3', null, icon('folderPlus', 15), 'Save the active CAD file here'),
    h('div', { class: 'cad-note' }, targetPath ? `Target: ${targetPath}` : 'Choose a folder first.'),
    h('div', { class: 'cad-btns' }, save, saveCheckin));
}

function renderFoldersPane(slot) {
  if (A.foldersError) {
    mount(slot, banner('err', `Could not load the Kosha folders: ${A.foldersError}`),
      h('div', { class: 'cad-btns' }, h('button', { class: 'btn sm', onclick: async () => {
        await loadFolders();
        renderBrowsePane();
      } }, icon('refresh', 14), 'Try again')));
    return;
  }
  if (A.browse.loading && !A.browse.contents) { mount(slot, loadingBox('Loading folder…')); return; }
  if (A.browse.error) {
    mount(slot, banner('err', `Could not load this folder: ${A.browse.error}`),
      h('div', { class: 'cad-btns' }, h('button', { class: 'btn sm', onclick: () => loadFolder(A.browse.folderId) },
        icon('refresh', 14), 'Try again')));
    return;
  }
  if (!A.browse.contents) {
    mount(slot, emptyState('folder', 'No Kosha folders yet',
      'Create the first folder to start filing CAD files.', [
        can('engineer') ? h('button', { class: 'btn sm primary', onclick: () => createFolder(null) },
          icon('folderPlus', 14), 'New folder')
          : h('button', { class: 'btn sm', disabled: true, title: 'Creating folders needs the engineer role.' },
            icon('folderPlus', 14), 'New folder'),
      ]));
    return;
  }
  const contents = A.browse.contents;
  const path = A.browse.contents.folder ? folderPath(A.browse.contents.folder.id) : '';
  const crumbs = h('div', { class: 'cad-crumbs', 'aria-label': 'Folder path' });
  for (const [index, part] of (contents.path || []).entries()) {
    if (index) crumbs.appendChild(h('span', { class: 'sep' }, '/'));
    crumbs.appendChild(h('button', { onclick: () => loadFolder(part.id) }, part.name));
  }
  const up = h('button', { class: 'btn sm ghost', onclick: () => loadFolder(contents.folder.parent_id),
    disabled: !contents.folder.parent_id, title: contents.folder.parent_id ? '' : 'This is the top folder.' },
  icon('back', 14), 'Up');
  const newFolder = h('button', { class: 'btn sm ghost', onclick: () => createFolder(contents.folder.id),
    disabled: !can('engineer'), title: can('engineer') ? '' : 'Creating folders needs the engineer role.' },
  icon('folderPlus', 14), 'New folder');
  const filterQ = str(A.browse.filter).trim().toLowerCase();
  const filterInput = h('input', { class: 'input', type: 'search', value: A.browse.filter || '',
    placeholder: 'Filter this folder…', 'aria-label': 'Filter folders and files in this folder',
    oninput: event => {
      A.browse.filter = event.target.value;
      const needle = A.browse.filter.trim().toLowerCase();
      for (const el of slot.querySelectorAll('[data-cad-filter]')) {
        el.hidden = Boolean(needle) && !el.dataset.cadFilter.includes(needle);
      }
    } });
  const parts = [crumbs, h('div', { class: 'cad-btns' }, up, newFolder), filterInput];
  const saveBar = folderSaveBar(path);
  if (saveBar) parts.push(saveBar);
  if ((contents.folders || []).length) {
    parts.push(h('div', { class: 'cad-section' }, h('h3', null, icon('folder', 15), `Folders (${contents.folders.length})`),
      h('div', { class: 'cad-folder-grid' }, contents.folders.map(folder => {
        const key = str(folder.name).toLowerCase();
        return h('button', {
          class: 'cad-folder-row',
          dataset: { cadFilter: key },
          hidden: Boolean(filterQ) && !key.includes(filterQ),
          onclick: () => { A.browse.filter = ''; loadFolder(folder.id); },
        }, icon('folder', 15), h('span', { class: 'ellipsis' }, folder.name),
        h('span', { class: 'cnt' }, plural(folder.files || 0, 'file')));
      }))));
  }
  const docs = contents.documents || [];
  parts.push(h('div', { class: 'cad-section' }, h('h3', null, icon('file', 15), `Files (${docs.length})`),
    docs.length
      ? h('div', { class: 'cad-doc-list' }, docs.map(document => {
        const row = renderDocRow(document, { openLabel: 'Open', insertLabel: 'Insert' });
        const key = [document.filename, document.part_number, document.description].filter(Boolean).join(' ').toLowerCase();
        row.dataset.cadFilter = key;
        if (filterQ && !key.includes(filterQ)) row.hidden = true;
        return row;
      }))
      : h('div', { class: 'cad-note' }, 'This folder has no files yet.')));
  mount(slot, parts);
}

function renderProjectsPane(slot) {
  if (A.browse.project) { renderProjectDetail(slot); return; }
  if (A.projectsError) {
    mount(slot, banner('err', `Could not load the projects: ${A.projectsError}`),
      h('div', { class: 'cad-btns' }, h('button', { class: 'btn sm', onclick: () => loadProjects(true) },
        icon('refresh', 14), 'Try again')));
    return;
  }
  if (A.projectsLoading && (!A.projects || !A.projects.length)) {
    mount(slot, loadingBox('Loading open projects…'));
    return;
  }
  if (!A.projects) { mount(slot, loadingBox('Loading open projects…')); return; }
  if (A.browse.projectLoading) { mount(slot, loadingBox('Opening the project…')); return; }
  if (A.browse.projectError) {
    mount(slot, banner('err', `Could not open the project: ${A.browse.projectError}`),
      h('div', { class: 'cad-btns' }, h('button', { class: 'btn sm', onclick: () => renderBrowsePane() },
        'Back to projects')));
    return;
  }
  const projects = A.projects;
  mount(slot, h('div', { class: 'cad-section' },
    h('h3', null, icon('layers', 15), `Open projects (${projects.length})`),
    projects.length ? h('div', { class: 'cad-folder-grid' },
      projects.map(project => h('button', { class: 'cad-project', onclick: () => openProject(project.id) },
        h('span', { class: 'code' }, project.code),
        h('span', { class: 'name' }, project.name || ''),
        h('span', { class: 'meta' }, [project.customer, plural(project.doc_count || 0, 'file'),
          project.due_date ? `due ${project.due_date}` : ''].filter(Boolean).join(' · ')))))
      : h('div', { class: 'cad-note' }, 'There are no open projects yet.')));
}

function renderProjectDetail(slot) {
  const project = A.browse.project;
  const folders = project.folders || [];
  const back = h('button', { class: 'btn sm ghost', onclick: () => {
    A.browse.project = null;
    A.browse.projectContents = null;
    A.browse.projectFolderId = null;
    A.browse.projectError = '';
    renderBrowsePane();
  } }, icon('back', 14), 'All projects');
  const head = h('div', { class: 'cad-section' },
    h('div', { class: 'cad-inline' }, h('span', { class: 'cad-label' }, project.code),
      project.status ? h('span', { class: `chip st-${project.status}` }, project.status_label || project.status) : null,
      h('span', { class: 'spacer' }), back),
    h('div', { class: 'cad-file-title' }, project.name || project.code),
    h('div', { class: 'cad-note' }, [project.customer, plural(project.doc_count || 0, 'file')].filter(Boolean).join(' · ')));
  const parts = [head];
  const selectedFolder = folders.find(folder => folder.id === A.browse.projectFolderId);
  const target = A.browse.projectFolderId ? folderPath(A.browse.projectFolderId) : folderPath(project.folder_id);
  if (folders.length) {
    parts.push(h('div', { class: 'cad-section' }, h('h3', null, icon('folder', 15), 'Project folders'),
      h('div', { class: 'cad-folder-grid' }, folders.map(folder => h('button', {
        class: `cad-folder-row${folder.id === A.browse.projectFolderId ? ' active' : ''}`,
        style: { paddingLeft: `${8 + Math.min(folder.depth || 0, 8) * 10}px` },
        onclick: () => loadProjectFolder(folder.id),
      }, icon(folder.is_root ? 'folderOpen' : 'folder', 15),
      h('span', { class: 'ellipsis' }, folder.is_root ? `${project.code} (project root)` : folder.name),
      h('span', { class: 'cnt' }, plural(folder.doc_count ?? folder.direct_count ?? 0, 'file')))))));
  } else {
    parts.push(h('div', { class: 'cad-note' },
      'This project has no folder in Explorer yet. Add the standard project folders from the full web.'));
  }
  const saveBar = folderSaveBar(target);
  if (saveBar) parts.push(saveBar);
  if (A.browse.projectFolderLoading) parts.push(loadingBox('Loading folder…'));
  else if (A.browse.projectFolderError) parts.push(banner('err', `Could not load this folder: ${A.browse.projectFolderError}`));
  else if (A.browse.projectContents) {
    const docs = A.browse.projectContents.documents || [];
    parts.push(h('div', { class: 'cad-section' },
      h('h3', null, icon('file', 15), `${selectedFolder ? (selectedFolder.is_root ? project.code : selectedFolder.name) : 'Folder'} (${docs.length})`),
      docs.length
        ? h('div', { class: 'cad-doc-list' }, docs.map(document => renderDocRow(document,
          { openLabel: 'Open', insertLabel: 'Insert' })))
        : h('div', { class: 'cad-note' }, 'This folder has no files yet.')));
  }
  const others = (project.documents || []).filter(document => document.folder_id !== A.browse.projectFolderId);
  if (others.length) {
    parts.push(h('div', { class: 'cad-section' },
      h('h3', null, icon('link', 15), `Also linked to this project (${others.length})`),
      h('div', { class: 'cad-doc-list' }, others.map(document => renderDocRow(document,
        { openLabel: 'Open', insertLabel: 'Insert' })))));
  }
  mount(slot, parts);
}

function renderDocRow(document, options = {}) {
  const ext = document.ext || extOf(document.filename);
  const actions = [];
  if (A.host) {
    const openButton = h('button', { class: 'btn sm', title: `Open ${document.filename} in CAD`,
      onclick: () => openFromKosha(openButton, document, false) },
    icon('external', 13), options.openLabel || 'Open');
    const insertButton = h('button', { class: 'btn sm ghost', title: `Insert ${document.filename} in the active assembly`,
      onclick: () => openFromKosha(insertButton, document, true) },
    icon('plus', 13), options.insertLabel || 'Insert');
    actions.push(openButton, insertButton);
  }
  actions.push(h('a', { class: 'btn sm ghost', href: `#/doc/${document.id}` }, 'Details'));
  return h('div', { class: 'cad-doc' },
    h('div', { class: 'cad-doc-head' },
      h('div', { class: 'cad-doc-title' },
        h('div', { class: 'cad-doc-name' }, h('a', { href: `#/doc/${document.id}` },
          document.filename || `Document ${document.id}`)),
        h('div', { class: 'cad-doc-meta' },
          typeChip(ext),
          document.part_number ? h('span', { class: 'mono' }, document.part_number) : null,
          document.description ? h('span', { class: 'ellipsis', title: document.description }, document.description) : null,
          shortStateChip(document.state),
          document.folder_name ? h('span', { class: 'ellipsis', title: document.folder_name }, document.folder_name) : null))),
    h('div', { class: 'cad-doc-actions' }, actions));
}

function renderItemRow(item) {
  return h('div', { class: 'cad-doc' },
    h('div', { class: 'cad-doc-head' },
      h('div', { class: 'cad-doc-title' },
        h('div', { class: 'cad-doc-name' }, h('a', { href: `#/item/${item.id}` },
          item.part_number || `Item ${item.id}`)),
        h('div', { class: 'cad-doc-meta' },
          item.description ? h('span', { class: 'ellipsis', title: item.description }, item.description) : null,
          shortStateChip(item.state),
          item.item_type ? h('span', { class: 'chip cad-kind' }, item.item_type) : null))),
    h('div', { class: 'cad-doc-actions' }, h('a', { class: 'btn sm ghost', href: `#/item/${item.id}` }, 'Open part')));
}

async function openFromKosha(button, document, insert) {
  if (!A || !A.host) { toast('Open in CAD needs the CAD Task Pane.', 'err'); return; }
  if (button) button.disabled = true;
  try {
    const result = await callHost('openFromKosha', {
      documentId: document.id,
      filename: document.filename,
      partNumber: document.part_number || '',
      version: document.version ?? document.latest_version,
      folderId: document.folder_id,
      koshaFolder: folderPath(document.folder_id),
      insert: Boolean(insert),
    });
    toast(summarize(result, insert ? `Inserted ${document.filename} in the assembly.` : `Opening ${document.filename} in CAD.`), 'ok');
  } catch (error) {
    toast(`Could not ${insert ? 'insert' : 'open'} ${document.filename}: ${errText(error)}`, 'err');
  } finally {
    if (button && button.isConnected) button.disabled = false;
  }
}

async function saveActiveTo(button, targetPath, checkin) {
  if (!A || !A.host) { toast('The CAD add-in is not connected.', 'err'); return; }
  if (!targetPath) { toast('Choose a Kosha folder first.', 'err'); return; }
  if (!hasActive(A.state)) { toast('Open a part or assembly in CAD first.', 'err'); return; }
  const session = A;
  if (button) button.disabled = true;
  try {
    const result = await callHost('saveActiveToFolder', { koshaFolder: targetPath });
    if (!alive(session)) return;
    toast(summarize(result, `Saved into ${targetPath}.`), 'ok');
    if (checkin) {
      try {
        const checked = await callHost('checkIn', {
          partNumber: A.checkout.partNumber || A.state.partNumber || '',
          description: A.checkout.description || A.state.description || '',
          comment: 'Saved and checked in from the CAD Task Pane.',
          keepCheckedOut: false,
          withComponents: A.state.kind === 'Assembly',
          overrideFolder: targetPath,
        });
        if (alive(session)) toast(summarize(checked, `Saved and checked in to ${targetPath}.`), 'ok');
      } catch (error) {
        if (alive(session)) toast(`Saved into ${targetPath}, but the check-in did not finish: ${errText(error)}`, 'err');
      }
    }
    if (!alive(session)) return;
    A.assembly.loaded = false;
    await Promise.allSettled([refreshActive({ noRender: true }), refreshCurrentFolder()]);
    if (!alive(session)) return;
    if (A.tab === 'active') renderActiveTab();
    else if (A.tab === 'browse') renderBrowsePane();
  } catch (error) {
    if (alive(session)) toast(`Could not save the active CAD file${checkin ? ' and check it in' : ''}: ${errText(error)}`, 'err');
  } finally {
    if (button && button.isConnected) button.disabled = false;
  }
}

async function createFolder(parentId) {
  if (!can('engineer')) { toast('Creating folders needs the engineer role.', 'err'); return; }
  const name = await prompt('New folder', 'Folder name', '', 'Create folder',
    'The folder is visible to everyone who can see its parent folder.');
  if (name === null) return;
  if (!name) { toast('Enter a folder name.', 'err'); return; }
  try {
    await post('/api/folders', parentId ? { parent_id: parentId, name } : { name });
    await loadFolders();
    if (A.browse.mode !== 'projects' && (parentId || A.rootId)) await loadFolder(parentId || A.rootId);
    toast(`Folder ${name} created.`, 'ok');
  } catch (error) {
    toast(`Could not create the folder: ${errText(error)}`, 'err');
  }
}

// ------------------------------------------------------------------ tab 4: search

function renderSearchTab() {
  const wrap = h('div', { class: 'cad-tab' });
  mount(A.ui.body, wrap);
  const input = h('input', { class: 'input', type: 'search', value: A.search.q || '',
    placeholder: 'Search part numbers, descriptions or files', 'aria-label': 'Search Kosha', autocomplete: 'off' });
  const delayed = debounce(() => runSearch(input.value), 300);
  input.addEventListener('input', delayed);
  input.addEventListener('keydown', event => {
    if (event.key === 'Enter') { event.preventDefault(); runSearch(input.value); }
    if (event.key === 'Escape') { input.value = ''; runSearch(''); }
  });
  const results = h('div', { class: 'cad-search-results' });
  A.ui.searchResults = results;
  wrap.appendChild(h('div', { class: 'cad-search-box' }, icon('search', 16), input));
  wrap.appendChild(results);
  renderSearchResults();
}

async function runSearch(query) {
  if (!A || A.disposed) return;
  const session = A;
  A.search.q = str(query);
  const needle = A.search.q.trim();
  const seq = ++A.search.seq;
  A.search.error = '';
  if (!needle) {
    A.search.results = null;
    A.search.loading = false;
    renderSearchResults();
    return;
  }
  A.search.loading = true;
  renderSearchResults();
  try {
    const result = await get(`/api/search?q=${encodeURIComponent(needle)}&limit=100`);
    if (!alive(session) || seq !== A.search.seq) return;
    A.search.results = result;
  } catch (error) {
    if (!alive(session) || seq !== A.search.seq) return;
    A.search.error = errText(error);
    A.search.results = null;
  } finally {
    if (alive(session) && seq === A.search.seq) {
      A.search.loading = false;
      renderSearchResults();
    }
  }
}

function renderSearchResults() {
  if (!A || A.disposed || A.tab !== 'search' || !A.ui?.searchResults) return;
  const box = A.ui.searchResults;
  if (A.search.loading) { mount(box, loadingBox('Searching Kosha…')); return; }
  if (A.search.error) {
    mount(box, banner('err', `Search did not finish: ${A.search.error}`),
      h('div', { class: 'cad-btns' }, h('button', { class: 'btn sm', onclick: () => runSearch(A.search.q) },
        icon('refresh', 14), 'Try again')));
    return;
  }
  const needle = A.search.q.trim();
  if (!needle) {
    mount(box, emptyState('search', 'Search Kosha',
      'Find parts, assemblies, drawings and documents by number, description or file name.'));
    return;
  }
  const result = A.search.results;
  if (!result) return;
  const documents = result.documents || [];
  const items = result.items || [];
  if (!documents.length && !items.length) {
    mount(box, emptyState('search', 'No matches',
      `Nothing matches “${needle}”. Try a shorter or different word.`));
    return;
  }
  const parts = [];
  if (result.understood) parts.push(banner('info', `Read as: ${result.understood}`));
  if (documents.length) {
    parts.push(h('div', { class: 'cad-section' }, h('h3', null, icon('file', 15), `Files (${documents.length})`),
      h('div', { class: 'cad-doc-list' }, documents.map(document => renderDocRow(document,
        { openLabel: 'Open in CAD', insertLabel: 'Insert in assembly' })))));
  }
  if (items.length) {
    parts.push(h('div', { class: 'cad-section' }, h('h3', null, icon('cube', 15), `Parts (${items.length})`),
      h('div', { class: 'cad-doc-list' }, items.map(renderItemRow))));
  }
  mount(box, parts);
}

// ------------------------------------------------------------------ loaders

async function loadFolders() {
  if (!A || A.disposed) return;
  const session = A;
  try {
    const result = await get('/api/folders');
    if (!alive(session)) return;
    const index = buildFolderIndex(result.folders || []);
    A.folderById = index.byId;
    A.foldersAll = index.rows;
    A.rootId = index.rootId;
    A.folders = index.rows.filter(folder => folder.displayPath)
      .sort((a, b) => a.displayPath.localeCompare(b.displayPath, undefined, { sensitivity: 'base' }));
    A.foldersError = '';
    if (A.state && !A.folderChoice) A.folderChoice = suggestFolder(A.state);
  } catch (error) {
    if (!alive(session)) return;
    A.foldersError = errText(error);
  }
}

async function refreshActive(options = {}) {
  if (!A || A.disposed || !A.host) return;
  const session = A;
  try {
    const raw = await callHost('getState');
    if (!alive(session)) return;
    A.state = normalizeState(raw);
    A.stateError = '';
    A.props = (A.state.properties || []).map(property => ({ name: property.name, value: property.value }));
    if (A.state.partNumber && !A.checkout.partNumber) A.checkout.partNumber = A.state.partNumber;
    if (A.state.description && !A.checkout.description) A.checkout.description = A.state.description;
    if (!A.folderChoice) A.folderChoice = suggestFolder(A.state);
  } catch (error) {
    if (!alive(session)) return;
    A.stateError = `Could not read the active CAD document: ${errText(error)}`;
  } finally {
    if (!alive(session)) return;
    A.stateLoading = false;
    if (!options.noRender) {
      if (A.tab === 'active') renderActiveTab();
      else if (A.tab === 'browse') renderBrowsePane();
    }
  }
}

async function loadAssembly() {
  if (!A || A.disposed || !A.host) return;
  const session = A;
  A.assembly.loading = true;
  A.assembly.error = '';
  if (A.tab === 'assembly') renderAssemblyTab();
  try {
    const result = await callHost('inspectAssembly');
    if (!alive(session)) return;
    const previous = new Set(A.assembly.nodes.filter(node => node.checked).map(nodeKey));
    const nodes = normalizeAssembly(result);
    if (previous.size) {
      for (const node of nodes) node.checked = previous.has(nodeKey(node));
    }
    A.assembly.nodes = nodes;
    A.assembly.loaded = true;
    A.assembly.error = '';
  } catch (error) {
    if (!alive(session)) return;
    A.assembly.error = `Could not read the assembly: ${errText(error)}`;
    A.assembly.loaded = false;
  } finally {
    if (!alive(session)) return;
    A.assembly.loading = false;
    if (A.tab === 'assembly') renderAssemblyTab();
  }
}

async function loadProjects(force = false) {
  if (!A || A.disposed) return A?.projects || [];
  const session = A;
  if (A.projects && !force) return A.projects;
  if (A.projectsLoading) return A.projectsPromise;
  A.projectsLoading = true;
  A.projectsError = '';
  if (A.tab === 'browse' && A.browse.mode === 'projects') renderBrowsePane();
  A.projectsPromise = get('/api/projects?status=open&limit=500')
    .then(result => {
      if (!alive(session)) return A.projects || [];
      A.projects = result.projects || [];
      return A.projects;
    })
    .catch(error => {
      if (!alive(session)) return [];
      A.projects = [];
      A.projectsError = errText(error);
      return A.projects;
    })
    .finally(() => {
      if (!alive(session)) return;
      A.projectsLoading = false;
      if (A.tab === 'browse' && A.browse.mode === 'projects') renderBrowsePane();
      else if (A.tab === 'assembly') renderAssemblyTab();
    });
  return A.projectsPromise;
}

async function loadFolder(id, options = {}) {
  if (!A || A.disposed || !id) return;
  const session = A;
  const changing = A.browse.folderId !== id;
  A.browse.folderId = id;
  if (changing) A.browse.contents = null;
  A.browse.loading = true;
  A.browse.error = '';
  if (!options.silent) renderBrowsePane();
  try {
    const result = await get(`/api/folders/${id}/contents`);
    if (!alive(session)) return;
    A.browse.contents = result;
  } catch (error) {
    if (!alive(session)) return;
    A.browse.error = errText(error);
  } finally {
    if (!alive(session)) return;
    A.browse.loading = false;
    if (!options.silent) renderBrowsePane();
  }
}

async function openProject(id) {
  if (!A || A.disposed) return;
  const session = A;
  A.browse.projectLoading = true;
  A.browse.projectError = '';
  A.browse.project = null;
  A.browse.projectContents = null;
  A.browse.projectFolderId = null;
  renderBrowsePane();
  try {
    const result = await get(`/api/projects/${id}`);
    if (!alive(session)) return;
    const project = result.project;
    A.browse.project = project;
    const folders = project.folders || [];
    const withFiles = folders.find(folder => !folder.is_root && (folder.direct_count || 0) > 0);
    const pick = withFiles || folders.find(folder => folder.path === 'MEC') ||
      folders.find(folder => !folder.is_root) || folders.find(folder => folder.is_root);
    A.browse.projectFolderId = pick ? pick.id : null;
    if (pick) await loadProjectFolder(pick.id, { silent: true });
  } catch (error) {
    if (!alive(session)) return;
    A.browse.projectError = errText(error);
  } finally {
    if (!alive(session)) return;
    A.browse.projectLoading = false;
    renderBrowsePane();
  }
}

async function loadProjectFolder(id, options = {}) {
  if (!A || A.disposed || !id) return;
  const session = A;
  const changing = A.browse.projectFolderId !== id;
  A.browse.projectFolderId = id;
  if (changing) A.browse.projectContents = null;
  A.browse.projectFolderLoading = true;
  A.browse.projectFolderError = '';
  if (!options.silent) renderBrowsePane();
  try {
    const result = await get(`/api/folders/${id}/contents`);
    if (!alive(session)) return;
    A.browse.projectContents = result;
  } catch (error) {
    if (!alive(session)) return;
    A.browse.projectFolderError = errText(error);
  } finally {
    if (!alive(session)) return;
    A.browse.projectFolderLoading = false;
    if (!options.silent) renderBrowsePane();
  }
}

async function refreshCurrentFolder() {
  if (!A || A.disposed) return;
  const silent = A.tab !== 'browse';
  if (A.browse.mode !== 'projects' && A.browse.folderId) {
    await loadFolder(A.browse.folderId, { silent });
  } else if (A.browse.mode === 'projects' && A.browse.projectFolderId) {
    await loadProjectFolder(A.browse.projectFolderId, { silent });
  }
}

async function refreshAll(button) {
  if (!A || A.disposed) return;
  const session = A;
  if (button) button.disabled = true;
  try {
    await loadFolders();
    if (!alive(session)) return;
    if (A.host) await refreshActive({ noRender: true });
    if (!alive(session)) return;
    if (A.tab === 'assembly' && A.host) {
      A.assembly.loaded = false;
      await loadAssembly();
    } else if (A.tab === 'browse') {
      A.projects = null;
      await refreshCurrentFolder();
      if (alive(session) && A.browse.mode === 'projects') await loadProjects(true);
    } else if (A.tab === 'search' && A.search.q) {
      await runSearch(A.search.q);
    }
    if (!alive(session)) return;
    updateHeader();
  } finally {
    if (button && button.isConnected) button.disabled = false;
    if (alive(session)) drawTab();
  }
}

// ------------------------------------------------------------------ entry point

export async function renderAddin(container, _m, params, { setTitle } = {}) {
  const host = window.koshaHost && typeof window.koshaHost.call === 'function' ? window.koshaHost : null;
  let savedTab = '';
  let savedBrowseMode = 'products';
  try {
    savedTab = sessionStorage.getItem('kosha.addin.tab') || '';
    savedBrowseMode = sessionStorage.getItem('kosha.addin.browseMode') || 'products';
  } catch (e) { /* ignore */ }
  const requestedTab = params && TAB_KEYS.has(params.tab) ? params.tab
    : (params && params.q ? 'search' : (TAB_KEYS.has(savedTab) ? savedTab : 'active'));
  A = {
    disposed: false,
    host,
    tab: requestedTab,
    params: params || {},
    programName: '',
    workspaceRoot: '',
    syncError: '',
    folderById: new Map(),
    folders: [],
    foldersAll: [],
    foldersError: '',
    rootId: null,
    folderChoice: '',
    state: null,
    stateError: '',
    stateLoading: Boolean(host),
    props: [],
    checkout: { partNumber: '', description: '', comment: '', keepCheckedOut: false, withComponents: true },
    nextPrefix: '',
    assembly: {
      loaded: false, loading: false, error: '', nodes: [], comment: '', keepCheckedOut: false,
    },
    bulk: {
      projectId: null, projectCode: '', targetKoshaFolder: '', prefix: '', autoNumberMissing: true,
      includeDrawings: true, moveIntoWorkspace: false, comment: '', keepCheckedOut: false, running: false, result: null,
    },
    copyTree: {
      projectId: null, projectCode: '', targetKoshaFolder: '', prefix: '', comment: '',
      includeDrawings: true, keepCheckedOut: false, running: false, result: null, actions: {},
    },
    projects: null,
    projectsLoading: false,
    projectsError: '',
    projectsPromise: null,
    browse: {
      mode: ['products', 'projects', 'folders'].includes(savedBrowseMode) ? savedBrowseMode : 'products',
      filter: '', loading: false, error: '', folderId: null, contents: null,
      project: null, projectLoading: false, projectError: '', projectFolderId: null,
      projectContents: null, projectFolderLoading: false, projectFolderError: '',
    },
    search: { q: params?.q || '', results: null, loading: false, error: '', seq: 0 },
    ui: null,
  };
  const session = A;

  buildShell(container, setTitle);
  mount(A.ui.body, loadingBox(host ? 'Connecting to the CAD program…' : 'Loading Kosha folders…'));

  let eventCallback = null;
  let offEvent = null;
  let eventToken = null;
  if (host && typeof host.onEvent === 'function') {
    eventCallback = type => {
      if (!alive(session)) return;
      if (type === 'activeDocChanged') {
        A.assembly.loaded = false;
        A.checkout.partNumber = '';
        A.checkout.description = '';
        A.folderChoice = '';
        refreshActive();
      }
    };
    try {
      const subscription = host.onEvent(eventCallback);
      if (typeof subscription === 'function') offEvent = subscription;
      else if (subscription && typeof subscription.unsubscribe === 'function') offEvent = () => subscription.unsubscribe();
      else if (subscription && typeof subscription.off === 'function') offEvent = () => subscription.off();
      else if (subscription !== null && subscription !== undefined) eventToken = subscription;
    } catch (error) {
      console.error('Kosha CAD: could not subscribe to CAD events', error);
    }
  }
  const cleanup = () => {
    session.disposed = true;
    if (A === session) A.disposed = true;
    try {
      if (offEvent) offEvent();
      else if (eventToken !== null && typeof host.offEvent === 'function') host.offEvent(eventToken);
      else if (eventCallback && typeof host.offEvent === 'function') host.offEvent(eventCallback);
    } catch (error) { /* the CAD program may already be closing */ }
  };

  if (host && S.token) {
    try {
      await syncHostAuth();
    } catch (error) {
      if (alive(session)) session.syncError = errText(error);
    }
  }
  if (!alive(session)) return cleanup;
  refreshNotices();
  updateHeader();

  await Promise.allSettled([
    loadFolders(),
    host ? refreshActive({ noRender: true }) : Promise.resolve(),
  ]);
  if (!alive(session)) return cleanup;
  refreshNotices();
  updateHeader();
  drawTab();
  if (A.tab === 'search' && A.search.q) runSearch(A.search.q);
  return cleanup;
}
