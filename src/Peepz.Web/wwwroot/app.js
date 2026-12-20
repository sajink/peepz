// peepz: Vue 3 (global build), no bundler. Talks to Peepz.Web/PeepzApi.cs.
// Every contact keeps `base` (what Google has, as of the last check or push) and `draft` (what you
// see and edit). The push list is the difference between the two. Drafts save to the server as you go.

const { createApp, reactive, computed, ref, nextTick, onMounted, watch, toRaw } = Vue;
const LETTERS = [...'ABCDEFGHIJKLMNOPQRSTUVWXYZ#'];
const plain = (t) => (t || '').normalize('NFD').replace(/[\u0300-\u036f]/g, '').trim();

const FIELDS = [
  ['given', 'First name'], ['family', 'Last name'], ['company', 'Company'], ['title', 'Job title'],
  ['emails', 'Email'], ['phones', 'Phone'], ['groups', 'Groups'],
  ['address', 'Address'], ['birthday', 'Birthday'], ['notes', 'Notes'],
];
const LABEL = { ...Object.fromEntries(FIELDS), photo: 'Photo' };
const SCALARS = ['given', 'family', 'company', 'title', 'address', 'birthday', 'notes'];
// Crop frame on screen, and the size of the JPEG sent to Google.
const FRAME = { w: 260, h: 260, out: 512 };
let photoVersion = 0;
const clone = (o) => JSON.parse(JSON.stringify(o));
const TEXT = new Set(['given', 'family', 'company', 'title', 'address', 'birthday', 'notes']);
// plain() is costly with 3000 names; names repeat between renders, so remember the results.
const plainCache = new Map();
const plainOf = (t) => { let v = plainCache.get(t); if (v === undefined) { v = plain(t).toLowerCase(); plainCache.set(t, v); } return v; };
// Same value? Without JSON.stringify: this runs for every contact on every edit.
function sameValue(f, a, b) {
  if (TEXT.has(f)) return (a || '') === (b || '');
  a = a || []; b = b || [];
  if (a.length !== b.length) return false;
  if (f === 'groups') return a.every((g) => b.includes(g));
  return a.every((x, i) => x.value === b[i].value && x.type === b[i].type);
}
// The list renders only what's on screen. Heights are fixed so positions can be computed.
const ROW_H = 46, HEAD_H = 28, END_PAD = 96, OVERSCAN = 700;

class AuthError extends Error {}
async function call(method, url, body) {
  let r;
  try {
    r = await fetch(url, {
      method, credentials: 'same-origin',
      headers: { Accept: 'application/json', ...(body !== undefined && { 'Content-Type': 'application/json' }) },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  } catch {
    throw new Error('Can’t reach peepz. Check your connection and try again.');
  }
  if (r.status === 401) throw new AuthError('Your session ended. Sign in again.');
  const text = await r.text();
  const data = text ? JSON.parse(text) : null;
  if (!r.ok) {
    const e = new Error(data?.title || data?.detail || `The server couldn’t do that (${r.status}).`);
    e.reauth = !!data?.reauth;
    throw e;
  }
  return data;
}

createApp({
  setup() {
    const groups = reactive([]);
    const contacts = reactive([]);
    const me = ref(null);

    const ui = reactive({
      auth: 'loading',      // loading | out | in
      authNote: new URLSearchParams(location.search).has('denied') ? 'That Google account isn’t allowed to use peepz. Sign in with the account it was set up for.' : '',
      imported: false,
      view: 'all',          // all | unsorted | fresh | incomplete | conflicts | dupes | group id
      dupePick: {},         // per duplicate pair: which side each field comes from
      dupeSwap: {},
      dropOn: false,        // an image is being dragged over the editor's photo         // pairs where you chose to keep the other contact
      query: '',
      selected: [],
      anchor: null,
      openId: null,
      outbox: false,
      pushing: false,
      pulling: false,
      lastPull: null,
      toast: null,
      groupMenu: false,
      companyPrompt: false,
      companyValue: '',
      newGroup: false,
      newGroupName: '',
      renaming: null,
      dragOver: null,
      now: Date.now(),
      target: null,         // group being filled in adding mode
      hideMembers: false,
      filed: [],            // ids added during this adding session, newest first
      letter: 'A',
      scrub: null, scrubY: 0,
      picker: false, pickQuery: '', pickIndex: 0,
      saving: false, saveError: '',
      failed: [],           // contacts the last push couldn't send
    });

    // ---------------------------------------------------------------- loading
    const fromServer = (r) => ({ ...r, draft: clone(r.draft || r.base), merged: r.merged || null, conflicts: r.conflicts || null, goneAt: r.goneAt ? Date.parse(r.goneAt) : null, changedBeforeDelete: r.changedBeforeDelete ? Date.parse(r.changedBeforeDelete) : null, photoV: ++photoVersion });
    function applyState(s) {
      groups.splice(0, groups.length, ...s.groups);
      notDupes.value = new Set(s.notDupes || []);
      contacts.splice(0, contacts.length, ...s.contacts.map(fromServer));
      index.value = new Map(contacts.map((c) => [c.id, c]));
      ui.lastPull = s.lastCheck ? Date.parse(s.lastCheck) : null;
      ui.imported = s.imported;
      if (ui.openId && !byId(ui.openId)) ui.openId = null;
      if (ui.target && !groupById(ui.target)) ui.target = null;
      ui.selected = ui.selected.filter((id) => byId(id));
      if (isGroup(ui.view) && !groupById(ui.view)) ui.view = 'all';
    }
    function replaceContact(r) {
      const i = contacts.findIndex((c) => c.id === r.id);
      const c = fromServer(r);
      if (i >= 0) contacts.splice(i, 1, c); else contacts.push(c);
      index.value = new Map(contacts.map((x) => [x.id, x]));
    }
    async function start() {
      try {
        me.value = await call('GET', '/api/me');
        applyState(await call('GET', '/api/state'));
        ui.auth = 'in';
        if (location.search) history.replaceState(null, '', '/');
      } catch (e) {
        if (e instanceof AuthError) ui.auth = 'out';
        else { ui.auth = 'out'; ui.authNote = e.message; }
      }
    }
    function failed(e) {
      if (e instanceof AuthError) { ui.auth = 'out'; ui.authNote = 'Your session ended. Sign in again; your edits are saved.'; return; }
      if (e.reauth) { ui.auth = 'out'; ui.authNote = e.message; return; }
      say(e.message);
    }

    // ---------------------------------------------------------------- saving drafts
    const pending = new Set();
    let saveTimer = null, saving = null;
    function touch(...cs) {
      cs.forEach((c) => pending.add(c.id));
      refreshDupesSoon();
      clearTimeout(saveTimer);
      saveTimer = setTimeout(flush, 600);
    }
    async function flush() {
      clearTimeout(saveTimer);
      if (saving) await saving;
      if (!pending.size) return;
      const ids = [...pending]; pending.clear();
      const body = ids.map(byId).filter(Boolean).map((c) => ({ id: c.id, draft: c.draft }));
      ui.saving = true;
      saving = call('PUT', '/api/contacts', body)
        .then(() => { ui.saveError = ''; })
        .catch((e) => { ids.forEach((id) => pending.add(id)); ui.saveError = 'Not saved'; failed(e); throw e; })
        .finally(() => { ui.saving = false; saving = null; });
      return saving;
    }
    window.addEventListener('beforeunload', (e) => { if (pending.size || saving) { flush(); e.preventDefault(); } });

    // ---------------------------------------------------------------- basics
    const index = ref(new Map());
    const byId = (id) => index.value.get(id);
    const groupById = (id) => groups.find((g) => g.id === id);
    const isGroup = (v) => !!groupById(v);
    const fullName = (d) => [d.given, d.family].filter(Boolean).join(' ') || 'No name';
    const initials = (d) => (((d.given || d.family || '?')[0] || '') + ((d.given && d.family) ? d.family[0] : '')).toUpperCase();
    const hue = (gid) => groupById(gid)?.hue ?? 0;
    const isIncomplete = (d) => !d.emails.length || !d.phones.length;

    const counts = computed(() => {
      const n = { all: contacts.length, unsorted: 0, fresh: 0, incomplete: 0, conflicts: 0 };
      groups.forEach((g) => (n[g.id] = 0));
      contacts.forEach((c) => {
        if (!c.draft.groups.length) n.unsorted++;
        if (c.fresh) n.fresh++;
        if (isIncomplete(c.draft)) n.incomplete++;
        if (held(c)) n.conflicts++;
        c.draft.groups.forEach((g) => { if (g in n) n[g]++; });
      });
      return n;
    });

    const viewTitle = computed(() => ({
      all: 'All contacts', unsorted: 'Not in any group', fresh: 'New from Google',
      incomplete: 'No email or phone', conflicts: 'Conflicts with Google', dupes: 'Possible duplicates',
    }[ui.view] || groupById(ui.view)?.name));

    // Search text per contact, built once per draft change rather than on every keystroke.
    const hay = (d) => [d.given, d.family, d.company, d.title, ...d.emails.map((e) => e.value), ...d.phones.map((p) => p.value)].join(' ').toLowerCase();
    const visible = computed(() => {
      const q = ui.query.trim().toLowerCase();
      const qDigits = q.replace(/[\s\-()+]/g, '');
      return contacts
        .filter((c) => {
          const d = c.draft;
          if (ui.view === 'unsorted' && d.groups.length) return false;
          if (ui.view === 'fresh' && !c.fresh) return false;
          if (ui.view === 'incomplete' && !isIncomplete(d)) return false;
          if (ui.view === 'conflicts' && !held(c)) return false;
          if (isGroup(ui.view) && !d.groups.includes(ui.view)) return false;
          if (ui.target && ui.hideMembers && d.groups.includes(ui.target) && !ui.filed.includes(c.id)) return false;
          if (!q) return true;
          const h = hay(d);
          return h.includes(q) || (qDigits.length >= 4 && /^\d+$/.test(qDigits) && h.replace(/[\s\-()+]/g, '').includes(qDigits));
        })
        .map((c) => ({ c, L: letterOf(c.draft), k: sortKey(c.draft) }))
        .sort((a, b) => (a.L === '#') - (b.L === '#') || (a.k < b.k ? -1 : a.k > b.k ? 1 : 0))
        .map((x) => x.c);
    });

    // ---------------------------------------------------------------- A–Z
    function letterOf(d) {
      const ch = plainOf(d.given || d.family)[0]?.toUpperCase();
      return ch && ch >= 'A' && ch <= 'Z' ? ch : '#';
    }
    const sortKey = (d) => plainOf(fullName(d));
    const sections = computed(() => {
      const out = [];
      visible.value.forEach((c) => {
        const L = letterOf(c.draft);
        if (out.at(-1)?.letter !== L) out.push({ letter: L, rows: [] });
        out.at(-1).rows.push(c);
      });
      return out;
    });
    const present = computed(() => new Set(sections.value.map((s) => s.letter)));
    const listEl = ref(null);
    const railEl = ref(null);

    // Every header and row with its offset from the top of the list.
    const layout = computed(() => {
      const items = [], heads = [], rowTop = new Map();
      let y = 0;
      for (const s of sections.value) {
        heads.push({ letter: s.letter, top: y });
        items.push({ key: '#' + s.letter, h: s.letter, top: y, end: (y += HEAD_H) });
        for (const c of s.rows) { rowTop.set(c.id, y); items.push({ key: c.id, c, top: y, end: (y += ROW_H) }); }
      }
      return { items, heads, rowTop, height: y + END_PAD };
    });
    const port = reactive({ top: 0, h: 800 });
    const win = computed(() => {
      const { items, height } = layout.value;
      const from = port.top - OVERSCAN, to = port.top + port.h + OVERSCAN;
      let lo = 0, hi = items.length;
      while (lo < hi) { const m = (lo + hi) >> 1; if (items[m].end <= from) lo = m + 1; else hi = m; }
      let end = lo;
      while (end < items.length && items[end].top < to) end++;
      const slice = items.slice(lo, end);
      return { items: slice, top: slice[0]?.top ?? 0, bottom: height - (slice.at(-1)?.end ?? 0), scrolled: port.top > 0 };
    });
    function jumpTo(L) {
      const have = LETTERS.filter((x) => present.value.has(x));
      if (!have.length || !listEl.value) return;
      const T = have.find((x) => LETTERS.indexOf(x) >= LETTERS.indexOf(L)) || have.at(-1);
      const head = layout.value.heads.find((h) => h.letter === T);
      if (head) { listEl.value.scrollTop = head.top; ui.letter = T; }
    }
    function scrollToRow(id) {
      const box = listEl.value, top = layout.value.rowTop.get(id);
      if (!box || top === undefined) return;
      if (top < box.scrollTop + HEAD_H) box.scrollTop = top - HEAD_H;
      else if (top + ROW_H > box.scrollTop + box.clientHeight) box.scrollTop = top + ROW_H - box.clientHeight + 8;
    }
    function onListScroll() {
      const box = listEl.value; if (!box) return;
      port.top = box.scrollTop;
      let cur = layout.value.heads[0]?.letter;
      for (const h of layout.value.heads) { if (h.top <= box.scrollTop + 4) cur = h.letter; else break; }
      if (cur) ui.letter = cur;
    }
    let scrubbing = false;
    function railAt(e) {
      // The letters are centred in the rail and capped in height, so map against where they are drawn.
      const r = railEl.value.getBoundingClientRect();
      const cells = railEl.value.querySelectorAll('[data-letter]');
      const top = cells[0].getBoundingClientRect().top, bottom = cells[cells.length - 1].getBoundingClientRect().bottom;
      const i = Math.max(0, Math.min(LETTERS.length - 1, Math.floor(((e.clientY - top) / (bottom - top)) * LETTERS.length)));
      ui.scrub = LETTERS[i]; ui.scrubY = Math.max(0, Math.min(r.height - 48, e.clientY - r.top - 24));
      jumpTo(LETTERS[i]);
    }
    function railDown(e) { scrubbing = true; e.currentTarget.setPointerCapture(e.pointerId); railAt(e); }
    function railMove(e) { if (scrubbing) railAt(e); }
    function railUp() { scrubbing = false; ui.scrub = null; }
    watch(() => [ui.view, ui.query, ui.target, ui.hideMembers], () => nextTick(() => { if (listEl.value) listEl.value.scrollTop = 0; onListScroll(); }));

    const open = computed(() => byId(ui.openId));
    const dirty = (c, f) => !!c && !sameValue(f, c.base[f], c.draft[f]);
    // Changed fields per contact, cached: an edit recomputes only the contact it touched.
    const dirtyCache = new WeakMap();
    function dirtyFields(c) {
      let k = dirtyCache.get(c);
      if (!k) { k = computed(() => FIELDS.filter(([f]) => dirty(c, f)).map(([f]) => f)); dirtyCache.set(c, k); }
      return k.value;
    }
    const rowDirty = (c) => c.recreate || c.delete || !!c.photoChange || dirtyFields(c).length > 0;

    // Typing in the editor saves the open contact.
    let watchedId = null;
    watch(() => open.value && JSON.stringify(open.value.draft), (now, before) => {
      const id = ui.openId;
      if (id === watchedId && now !== before && open.value) touch(open.value);
      watchedId = id;
    });

    // ---------------------------------------------------------------- conflicts
    const conflictFields = (c) => Object.keys(c.conflicts || {});
    const held = (c) => !!c.goneAt || !!c.changedBeforeDelete || conflictFields(c).length > 0;
    const conflicted = computed(() => contacts.filter(held));
    const conflictCount = computed(() => conflicted.value.reduce((n, c) => n + (c.goneAt || c.changedBeforeDelete ? 1 : conflictFields(c).length), 0));
    const conflictRows = (c) => conflictFields(c).map((f) => {
      const k = c.conflicts[f];
      return { f, label: LABEL[f], was: fmt(f, c.base[f]), theirs: fmt(f, k.theirs), mine: fmt(f, c.draft[f]), at: Date.parse(k.at) };
    });
    async function resolve(c, field, pick, quiet) {
      try {
        await flush();
        const r = await call('POST', `/api/contacts/${encodeURIComponent(c.id)}/resolve`, { field, pick });
        if (r) replaceContact(r);
        else {
          const i = contacts.findIndex((x) => x.id === c.id);
          if (i >= 0) contacts.splice(i, 1);
          index.value = new Map(contacts.map((x) => [x.id, x]));
          if (ui.openId === c.id) ui.openId = null;
        }
        if (quiet) return;
        if (!field) say({
          recreate: `${fullName(c.draft)} will be recreated in Google when you push`,
          drop: `Let ${fullName(c.draft)} go`,
          delete: `${fullName(c.draft)} will be deleted in Google when you push`,
          keep: `Kept ${fullName(c.draft)}`,
        }[pick]);
        else if (r && !held(byId(r.id))) say(`${fullName(c.draft)} is resolved${rowDirty(byId(r.id)) ? ' and ready to push' : ''}`);
      } catch (e) { failed(e); }
    }
    const resolveField = (c, f, pick) => resolve(c, f, pick);
    const resolveGone = (c, pick) => resolve(c, null, pick);
    async function resolveAll(pick) {
      for (const c of [...conflicted.value]) {
        for (const f of conflictFields(c)) await resolve(byId(c.id) || c, f, pick, true);
        if (c.goneAt) await resolve(c, null, pick === 'mine' ? 'recreate' : 'drop', true);
        if (c.changedBeforeDelete) await resolve(c, null, pick === 'mine' ? 'delete' : 'keep', true);
      }
      say(pick === 'mine' ? 'Kept all your versions' : 'Used Google’s version everywhere');
    }
    function openConflicts() {
      ui.outbox = true;
      nextTick(() => document.getElementById('conflicts')?.scrollIntoView({ block: 'start' }));
    }

    // ---------------------------------------------------------------- push list
    const fmt = (f, v) => {
      if (f === 'emails' || f === 'phones') return (v || []).map((x) => x.value).join(', ') || '—';
      if (f === 'groups') return (v || []).map((g) => groupById(g)?.name).filter(Boolean).join(', ') || '—';
      if (f === 'birthday') {
        if (!v) return '—';
        const m = /^(\d{4}|-)-?(\d{2})-(\d{2})$/.exec(v);
        if (!m) return v;
        const d = new Date(Date.UTC(m[1] === '-' ? 2000 : +m[1], +m[2] - 1, +m[3]));
        return d.toLocaleDateString(undefined, { day: 'numeric', month: 'short', timeZone: 'UTC', ...(m[1] !== '-' && { year: 'numeric' }) });
      }
      return v || '—';
    };
    const changes = computed(() => {
      const out = [];
      contacts.forEach((c) => {
        // A contact being deleted shows only that: its other edits won't go.
        if (c.delete) { out.push({ c, items: [], held: held(c), del: true }); return; }
        const fs = dirtyFields(c);
        if (!fs.length && !c.recreate && !c.photoChange) return;
        const items = [];
        fs.forEach((f) => {
          if (f === 'groups') {
            const added = c.draft.groups.filter((g) => !c.base.groups.includes(g));
            const removed = c.base.groups.filter((g) => !c.draft.groups.includes(g));
            items.push({ f, groups: true, added, removed });
          } else {
            items.push({ f, from: fmt(f, c.base[f]), to: fmt(f, c.draft[f]) });
          }
        });
        if (c.photoChange) items.push({ f: 'photo', photo: c.photoChange });
        if (items.length || c.recreate) out.push({ c, items, held: held(c), recreate: c.recreate });
      });
      return out;
    });
    const size = (x) => (x.recreate || x.del ? 1 : 0) + x.items.reduce((m, i) => m + (i.groups ? i.added.length + i.removed.length : 1), 0);
    const groupChanges = computed(() => groups.filter((g) => g.created || g.name !== g.baseName));
    const changeCount = computed(() => groupChanges.value.length + changes.value.reduce((n, x) => n + size(x), 0));
    const pushCount = computed(() => changeCount.value - changes.value.filter((x) => x.held).reduce((n, x) => n + size(x), 0));

    // ---------------------------------------------------------------- selection
    const isSel = (id) => ui.selected.includes(id);
    function rowClick(c, e) {
      if (e.shiftKey && ui.anchor) {
        const ids = visible.value.map((x) => x.id);
        const [i, j] = [ids.indexOf(ui.anchor), ids.indexOf(c.id)].sort((a, b) => a - b);
        ui.selected = [...new Set([...ui.selected, ...ids.slice(i, j + 1)])];
        return;
      }
      if (e.metaKey || e.ctrlKey) return toggle(c.id);
      ui.openId = c.id;
      ui.anchor = c.id;
    }
    function toggle(id) {
      ui.selected = isSel(id) ? ui.selected.filter((x) => x !== id) : [...ui.selected, id];
      ui.anchor = id;
    }
    const allSel = computed(() => visible.value.length > 0 && visible.value.every((c) => isSel(c.id)));
    function toggleAll() { ui.selected = allSel.value ? [] : visible.value.map((c) => c.id); }
    function clearSel() { ui.selected = []; ui.groupMenu = false; ui.companyPrompt = false; }

    // ---------------------------------------------------------------- edits
    function addToGroup(ids, gid) {
      const changed = [];
      ids.forEach((id) => { const c = byId(id); if (c && !c.draft.groups.includes(gid)) { c.draft.groups.push(gid); changed.push(c); } });
      if (changed.length) touch(...changed);
      const n = changed.length;
      say(n ? `Added ${n} ${n === 1 ? 'contact' : 'contacts'} to ${groupById(gid).name}` : `Already in ${groupById(gid).name}`);
      ui.groupMenu = false;
    }
    function removeFromGroup(ids, gid) {
      const cs = ids.map(byId).filter(Boolean);
      cs.forEach((c) => (c.draft.groups = c.draft.groups.filter((g) => g !== gid)));
      touch(...cs);
      say(`Removed ${cs.length} from ${groupById(gid).name}`);
      clearSel();
    }
    function toggleGroup(c, gid) {
      const d = c.draft;
      d.groups = d.groups.includes(gid) ? d.groups.filter((g) => g !== gid) : [...d.groups, gid];
    }
    function setCompany() {
      const v = ui.companyValue.trim();
      const cs = ui.selected.map(byId).filter(Boolean);
      cs.forEach((c) => (c.draft.company = v));
      touch(...cs);
      say(`Set company to “${v || 'none'}” on ${cs.length} ${cs.length === 1 ? 'contact' : 'contacts'}`);
      ui.companyValue = ''; clearSel();
    }
    function addItem(c, f) {
      c.draft[f].push({ value: '', type: f === 'phones' ? 'mobile' : 'work' });
      nextTick(() => document.querySelector(`[data-last="${f}"]`)?.focus());
    }
    const removeItem = (c, f, i) => c.draft[f].splice(i, 1);
    function undoField(c, f) { c.draft[f] = clone(c.base[f]); touch(c); }
    function undoContact(c) { c.draft = clone(c.base); touch(c); if (c.delete) markDelete([c.id], false, true); }

    // Marking is only here until you push, like any other edit.
    async function markDelete(ids, on, quiet) {
      try {
        await flush();
        const rows = await call('POST', '/api/contacts/delete', { ids, delete: on });
        rows.forEach(replaceContact);
        if (quiet) return;
        const who = rows.length === 1 ? fullName(byId(rows[0].id).draft) : `${rows.length} contacts`;
        say(on ? `${who} will be deleted in Google when you push` : `${who} won’t be deleted`);
      } catch (e) { failed(e); }
    }
    // ---------------------------------------------------------------- photos
    // What to show for a contact: a new photo waiting here, nothing if it's being removed, or Google's.
    const photoSrc = (c) => c.photoChange === 'set' ? `/api/contacts/${encodeURIComponent(c.id)}/photo?v=${c.photoV}`
      : c.photoChange === 'remove' ? null : c.photo;
    const fileInput = ref(null);
    const crop = reactive({ open: false, src: null, iw: 0, ih: 0, zoom: 1, x: 0, y: 0, saving: false });
    const baseScale = computed(() => (crop.iw ? Math.max(FRAME.w / crop.iw, FRAME.h / crop.ih) : 1));
    function clampPan() {
      const s = baseScale.value * crop.zoom;
      const mx = Math.max(0, (crop.iw * s - FRAME.w) / 2), my = Math.max(0, (crop.ih * s - FRAME.h) / 2);
      crop.x = Math.max(-mx, Math.min(mx, crop.x));
      crop.y = Math.max(-my, Math.min(my, crop.y));
    }
    const imgStyle = computed(() => {
      const s = baseScale.value * crop.zoom;
      return { width: crop.iw * s + 'px', height: crop.ih * s + 'px', transform: `translate(calc(-50% + ${crop.x}px), calc(-50% + ${crop.y}px))` };
    });
    function pickImage() { fileInput.value.value = ''; fileInput.value.click(); }
    function onFile(e) { const f = e.target.files[0]; if (f) loadFile(f); }
    function dropImage(e) {
      const f = [...(e.dataTransfer?.files || [])].find((x) => x.type.startsWith('image/'));
      if (f) loadFile(f);
    }
    function loadFile(file) {
      if (!file.type.startsWith('image/')) return say('That file isn’t an image. Use a JPG, PNG or WebP.');
      if (file.size > 15 * 1024 * 1024) return say('That image is over 15 MB. Pick a smaller one.');
      const url = URL.createObjectURL(file);
      const img = new Image();
      img.onload = () => Object.assign(crop, { open: true, src: url, iw: img.naturalWidth, ih: img.naturalHeight, zoom: 1, x: 0, y: 0 });
      img.onerror = () => say('That image couldn’t be read. Try a JPG or PNG.');
      img.src = url;
    }
    let pan = null;
    function panStart(e) { pan = { px: e.clientX, py: e.clientY, x: crop.x, y: crop.y }; e.currentTarget.setPointerCapture(e.pointerId); }
    function panMove(e) { if (!pan) return; crop.x = pan.x + e.clientX - pan.px; crop.y = pan.y + e.clientY - pan.py; clampPan(); }
    function panEnd() { pan = null; }
    function panKey(e) {
      const d = { ArrowLeft: [8, 0], ArrowRight: [-8, 0], ArrowUp: [0, 8], ArrowDown: [0, -8] }[e.key];
      if (!d) return; e.preventDefault(); crop.x += d[0]; crop.y += d[1]; clampPan();
    }
    function zoomWheel(e) { crop.zoom = Math.min(4, Math.max(1, crop.zoom - e.deltaY * 0.002)); clampPan(); }
    // Draws the framed part at 512×512 and sends it as a JPEG. It reaches Google on the next push.
    async function applyCrop() {
      const c = open.value; if (!c || crop.saving) return;
      crop.saving = true;
      try {
        const k = FRAME.out / FRAME.w, s = baseScale.value * crop.zoom;
        const img = new Image();
        await new Promise((ok, bad) => { img.onload = ok; img.onerror = bad; img.src = crop.src; });
        const cv = document.createElement('canvas'); cv.width = cv.height = FRAME.out;
        const ctx = cv.getContext('2d');
        ctx.fillStyle = '#fff'; ctx.fillRect(0, 0, FRAME.out, FRAME.out);
        ctx.drawImage(img, (FRAME.w / 2 + crop.x - (crop.iw * s) / 2) * k, (FRAME.h / 2 + crop.y - (crop.ih * s) / 2) * k, crop.iw * s * k, crop.ih * s * k);
        const blob = await new Promise((ok) => cv.toBlob(ok, 'image/jpeg', 0.88));
        await flush();
        const r = await fetch(`/api/contacts/${encodeURIComponent(c.id)}/photo`, { method: 'PUT', credentials: 'same-origin', headers: { 'Content-Type': 'image/jpeg' }, body: blob });
        if (r.status === 401) throw new AuthError('Your session ended. Sign in again.');
        const data = await r.json().catch(() => null);
        if (!r.ok) throw new Error(data?.title || data?.detail || `The server couldn’t do that (${r.status}).`);
        replaceContact(data);
        URL.revokeObjectURL(crop.src);
        crop.open = false;
        say(`New photo for ${fullName(c.draft)}. It goes to Google when you push.`);
      } catch (e) { failed(e); }
      finally { crop.saving = false; }
    }
    function closeCrop() { if (crop.src) URL.revokeObjectURL(crop.src); crop.open = false; }
    async function photoChange(c, change) {
      try {
        await flush();
        replaceContact(await call('POST', `/api/contacts/${encodeURIComponent(c.id)}/photo`, { change }));
        say(change === 'remove' ? `${fullName(c.draft)}’s photo will be removed in Google when you push` : 'Kept the photo Google has');
      } catch (e) { failed(e); }
    }

    // ---------------------------------------------------------------- duplicates
    // Contacts that share an email, a phone number (last 10 digits) or a full name. Bucketed by those
    // keys so nothing compares every pair; a key shared by more than 6 people is too common to mean much.
    const notDupes = ref(new Set());
    // Finding pairs reads every contact, so it doesn't follow each keystroke: it reruns when the
    // contact list changes, and a second after you stop editing.
    const dupeTick = ref(0);
    let dupeTimer;
    function refreshDupesSoon() { clearTimeout(dupeTimer); dupeTimer = setTimeout(() => dupeTick.value++, 1000); }
    const normName = (s) => (s || '').normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().replace(/[^a-z0-9]/g, '');
    const richness = (d) => SCALARS.filter((f) => d[f]).length + d.emails.length + d.phones.length + d.groups.length;
    const dupePairs = computed(() => {
      void dupeTick.value; void contacts.length; void index.value;
      const all = toRaw(contacts).map(toRaw), rawById = (id) => toRaw(toRaw(index.value).get(id));
      const buckets = new Map();
      const add = (k, id, why) => { let b = buckets.get(k); if (!b) buckets.set(k, (b = { why, ids: [] })); if (!b.ids.includes(id)) b.ids.push(id); };
      for (const c of all) {
        if (c.delete || c.goneAt || c.recreate) continue;
        const d = c.draft;
        for (const e of d.emails) if (e.value.trim()) add('e:' + e.value.trim().toLowerCase(), c.id, 'email');
        for (const p of d.phones) { const dg = p.value.replace(/\D/g, ''); if (dg.length >= 8) add('p:' + dg.slice(-10), c.id, 'phone'); }
        const g = normName(d.given), f = normName(d.family);
        if (g && f) add(`n:${g}|${f}`, c.id, 'name');
      }
      const pairs = new Map();
      for (const { why, ids } of buckets.values()) {
        if (ids.length < 2 || ids.length > 6) continue;
        for (let i = 0; i < ids.length; i++) for (let j = i + 1; j < ids.length; j++) {
          const [x, y] = ids[i] < ids[j] ? [ids[i], ids[j]] : [ids[j], ids[i]];
          const key = `${x}|${y}`;
          if (notDupes.value.has(key)) continue;
          let p = pairs.get(key);
          if (!p) pairs.set(key, (p = { key, x, y, why: new Set() }));
          p.why.add(why);
        }
      }
      return [...pairs.values()].map((p) => {
        const X = rawById(p.x), Y = rawById(p.y);
        // The fuller contact stays, unless you swap them.
        let [a, b] = richness(X.draft) >= richness(Y.draft) ? [p.x, p.y] : [p.y, p.x];
        if (ui.dupeSwap[p.key]) [a, b] = [b, a];
        return { key: p.key, a, b, why: [...p.why] };
      }).map((p) => ({ ...p, name: plainOf(fullName(rawById(p.a).draft)) })).sort((p, q) => (p.name < q.name ? -1 : p.name > q.name ? 1 : 0));
    });
    const WHY = { email: 'same email', phone: 'same phone number', name: 'same name' };
    const whyText = (p) => { const w = p.why.map((x) => WHY[x]); return w.join(w.length > 2 ? ', ' : ' and ').replace(/^./, (m) => m.toUpperCase()); };
    function picks(p) { return (ui.dupePick[p.key + p.a] ||= {}); }
    function mergeRows(p) {
      const a = byId(p.a).draft, b = byId(p.b).draft, pick = picks(p);
      return SCALARS.filter((f) => a[f] || b[f]).map((f) => {
        if (!(f in pick)) pick[f] = a[f] ? 'a' : 'b';
        return { f, label: LABEL[f], a: a[f], b: b[f], differ: !!(a[f] && b[f] && a[f] !== b[f]) };
      });
    }
    function mergeList(p, f) {
      const all = [...byId(p.a).draft[f], ...byId(p.b).draft[f]];
      const key = (x) => f === 'phones' ? x.value.replace(/\D/g, '').slice(-10) : x.value.trim().toLowerCase();
      return all.filter((x, i) => x.value.trim() && all.findIndex((y) => key(y) === key(x)) === i);
    }
    async function merge(p) {
      const A = byId(p.a), B = byId(p.b), pick = picks(p);
      const d = clone(A.draft);
      SCALARS.forEach((f) => { if (pick[f] === 'b') d[f] = B.draft[f]; });
      d.emails = clone(mergeList(p, 'emails'));
      d.phones = clone(mergeList(p, 'phones'));
      d.groups = [...new Set([...A.draft.groups, ...B.draft.groups])];
      try {
        await flush();
        (await call('POST', '/api/contacts/merge', { keep: A.id, drop: B.id, draft: d })).forEach(replaceContact);
        say(`Merged into ${fullName(d)}. The other copy is deleted in Google when you push.`);
      } catch (e) { failed(e); }
    }
    async function notDupe(p, same = false) {
      try {
        notDupes.value = new Set(await call('POST', '/api/dupes', { a: p.a, b: p.b, same }));
        if (!same) say('Marked as different people');
      } catch (e) { failed(e); }
    }
    function openFromDupes(id) { go('all'); ui.openId = id; nextTick(() => scrollToRow(id)); }

    function deleteSelected() { const ids = [...ui.selected]; clearSel(); markDelete(ids, true); }
    const deleteCount = computed(() => changes.value.filter((x) => x.del && !x.held).length);
    function undoGroupChange(c, gid, wasAdded) {
      if (wasAdded) c.draft.groups = c.draft.groups.filter((g) => g !== gid);
      else c.draft.groups.push(gid);
      touch(c);
    }

    // ---------------------------------------------------------------- groups
    async function createGroup() {
      const name = ui.newGroupName.trim();
      ui.newGroup = false; ui.newGroupName = '';
      if (!name) return;
      const existing = groups.find((g) => g.name.toLowerCase() === name.toLowerCase());
      if (existing) return openTarget(existing.id);
      try {
        const g = await call('POST', '/api/groups', { name });
        groups.push(g);
        groups.sort((a, b) => a.name.localeCompare(b.name));
        if (ui.selected.length) addToGroup(ui.selected, g.id);
        openTarget(g.id);
      } catch (e) { failed(e); }
    }
    async function renameGroup(g, value) {
      ui.renaming = null;
      const name = (value || '').trim();
      if (!name || name === g.name) return;
      try { Object.assign(g, await call('PATCH', `/api/groups/${encodeURIComponent(g.id)}`, { name })); }
      catch (e) { failed(e); }
    }
    async function undoGroup(g) {
      if (!g.created) return renameGroup(g, g.baseName);
      try {
        await flush();
        await call('DELETE', `/api/groups/${encodeURIComponent(g.id)}`);
        contacts.forEach((c) => {
          c.draft.groups = c.draft.groups.filter((x) => x !== g.id);
          c.base.groups = c.base.groups.filter((x) => x !== g.id);
        });
        groups.splice(groups.indexOf(g), 1);
        if (ui.view === g.id) ui.view = 'all';
        if (ui.target === g.id) ui.target = null;
      } catch (e) { failed(e); }
    }

    // ---------------------------------------------------------------- adding mode: open a group, then → contacts into it
    const inTarget = (c) => !!ui.target && c.draft.groups.includes(ui.target);
    function openTarget(gid) {
      ui.target = gid; ui.filed = []; ui.outbox = false;
      if (ui.view === gid) ui.view = 'all';
      nextTick(() => { ui.openId = visible.value[0]?.id || null; });
    }
    function closeTarget() {
      const g = groupById(ui.target), n = ui.filed.length;
      ui.target = null; ui.hideMembers = false; ui.filed = [];
      if (n && g) say(`Added ${n} to ${g.name}. Push when you’re ready.`);
    }
    function fileIn(c) {
      const ids = isSel(c.id) && ui.selected.length > 1 ? [...ui.selected] : [c.id];
      const changed = [];
      ids.forEach((id) => {
        const x = byId(id);
        if (x && !x.draft.groups.includes(ui.target)) { x.draft.groups.push(ui.target); ui.filed = [id, ...ui.filed]; changed.push(x); }
      });
      if (changed.length) touch(...changed);
      if (ids.length > 1) ui.selected = [];
    }
    function fileOut(id) {
      const c = byId(id);
      c.draft.groups = c.draft.groups.filter((g) => g !== ui.target);
      ui.filed = ui.filed.filter((x) => x !== id);
      touch(c);
    }
    const members = computed(() => {
      if (!ui.target) return [];
      const rank = (id) => { const i = ui.filed.indexOf(id); return i < 0 ? 1e9 : i; };
      return contacts.filter((c) => c.draft.groups.includes(ui.target))
        .sort((a, b) => rank(a.id) - rank(b.id) || sortKey(a.draft).localeCompare(sortKey(b.draft)));
    });

    // ---------------------------------------------------------------- label picker (L)
    const pickList = computed(() => {
      const q = ui.pickQuery.trim().toLowerCase();
      const list = groups.filter((g) => g.name.toLowerCase().includes(q)).map((g) => ({ g }));
      if (q && !groups.some((g) => g.name.toLowerCase() === q)) list.push({ create: ui.pickQuery.trim() });
      return list;
    });
    function openPicker() {
      Object.assign(ui, { picker: true, pickQuery: '', pickIndex: 0, groupMenu: false });
      nextTick(() => document.getElementById('pick-input')?.focus());
    }
    function pickKey(e) {
      const n = pickList.value.length;
      if (!n) return;
      if (e.key === 'ArrowDown') { e.preventDefault(); ui.pickIndex = (ui.pickIndex + 1) % n; }
      else if (e.key === 'ArrowUp') { e.preventDefault(); ui.pickIndex = (ui.pickIndex - 1 + n) % n; }
      else if (e.key === 'Enter') { e.preventDefault(); choosePick(pickList.value[ui.pickIndex]); }
    }
    function choosePick(item) {
      if (!item) return;
      ui.picker = false;
      document.activeElement?.blur();
      if (item.create) { ui.newGroupName = item.create; createGroup(); }
      else openTarget(item.g.id);
    }
    function searchKey(e) {
      if (e.key !== 'ArrowDown' && e.key !== 'Enter') return;
      e.preventDefault();
      e.target.blur();
      ui.openId = visible.value[0]?.id || null;
      if (ui.openId) scrollToRow(ui.openId);
    }

    // ---------------------------------------------------------------- drag rows onto groups
    let dragIds = [];
    function dragStart(c, e) {
      dragIds = isSel(c.id) ? [...ui.selected] : [c.id];
      e.dataTransfer.effectAllowed = 'copy';
      e.dataTransfer.setData('text/plain', dragIds.join(','));
      const ghost = document.getElementById('drag-ghost');
      ghost.textContent = dragIds.length === 1 ? fullName(c.draft) : `${dragIds.length} contacts`;
      e.dataTransfer.setDragImage(ghost, 12, 12);
    }
    function drop(gid) {
      ui.dragOver = null;
      if (dragIds.length) addToGroup(dragIds, gid);
      dragIds = [];
    }

    // ---------------------------------------------------------------- sync with Google
    async function pull() {
      if (ui.pulling) return;
      ui.pulling = true;
      const first = !ui.imported;
      try {
        await flush();
        const { result: r, state } = await call('POST', '/api/check');
        applyState(state);
        if (first) { say(`Brought in ${contacts.length} contacts from Google`); return; }
        const bits = [
          r.added && `${r.added} new`, r.updated && `${r.updated} updated`, r.removed && `${r.removed} deleted in Google`,
          r.conflicts && `${r.conflicts} ${r.conflicts === 1 ? 'conflict' : 'conflicts'} to resolve`,
        ].filter(Boolean);
        say(bits.length ? `Checked Google: ${bits.join(', ')}` : 'Checked Google: nothing new or changed');
        if (r.conflicts) go('conflicts');
        else if (r.added) go('fresh');
      } catch (e) { failed(e); }
      finally { ui.pulling = false; }
    }
    async function push() {
      if (ui.pushing) return;
      const n = deleteCount.value;
      if (n && !confirm(`This push deletes ${n} ${n === 1 ? 'contact' : 'contacts'} in Google. peepz can’t bring ${n === 1 ? 'it' : 'them'} back. Push?`)) return;
      ui.pushing = true;
      try {
        await flush();
        const before = changeCount.value;
        const { result: r, state } = await call('POST', '/api/push');
        applyState(state);
        ui.failed = r.failed;
        const n = before - changeCount.value;   // what left the list
        const bits = [`Pushed ${n} ${n === 1 ? 'change' : 'changes'} to Google`];
        if (r.newConflicts) bits.push(`${r.newConflicts} changed in Google meanwhile and need${r.newConflicts === 1 ? 's' : ''} a choice`);
        if (r.failed.length) bits.push(`${r.failed.length} didn’t reach Google`);
        say(bits.join('. '));
        if (!r.failed.length && !r.newConflicts) ui.outbox = false;
      } catch (e) { failed(e); }
      finally { ui.pushing = false; }
    }
    async function discardAll() {
      if (!confirm(`Discard all ${changeCount.value} changes? They go back to what Google has. This can’t be undone.`)) return;
      try {
        pending.clear();
        applyState(await call('POST', '/api/discard'));
        ui.outbox = false; ui.failed = [];
        say('Discarded all changes');
      } catch (e) { failed(e); }
    }
    async function simulate() {
      try { const r = await call('POST', '/api/dev/outside-edits'); say(r.message + ' Check Google to see them.'); }
      catch (e) { failed(e); }
    }

    let toastTimer;
    function say(msg) {
      ui.toast = msg; clearTimeout(toastTimer);
      toastTimer = setTimeout(() => (ui.toast = null), 4200);
    }
    function ago(t) {
      if (!t) return 'never';
      const m = Math.round((ui.now - t) / 60000);
      if (m < 1) return 'just now';
      if (m < 60) return `${m} min ago`;
      if (m < 60 * 24) return `${Math.round(m / 60)} h ago`;
      const d = Math.round(m / 1440);
      return d === 1 ? 'yesterday' : `${d} days ago`;
    }
    function go(view) { ui.view = view; ui.selected = []; ui.query = ''; }

    onMounted(() => {
      start();
      const fit = () => { if (listEl.value) port.h = listEl.value.clientHeight; };
      new ResizeObserver(fit).observe(listEl.value);
      fit();
      setInterval(() => (ui.now = Date.now()), 30000);
      document.addEventListener('keydown', (e) => {
        if (ui.auth !== 'in') return;
        const typing = /INPUT|TEXTAREA|SELECT/.test(document.activeElement?.tagName);
        if (e.key === 'Escape') {
          if (crop.open) closeCrop();
          else if (ui.picker) { ui.picker = false; document.activeElement?.blur(); }
          else if (ui.outbox) ui.outbox = false;
          else if (ui.groupMenu || ui.companyPrompt) { ui.groupMenu = false; ui.companyPrompt = false; }
          else if (typing) document.activeElement.blur();
          else if (ui.selected.length) clearSel();
          else if (ui.target) closeTarget();
          else ui.openId = null;
          return;
        }
        if (typing || ui.picker || crop.open) return;
        if (e.ctrlKey || e.metaKey || e.altKey) return;
        if (e.key === '/') { e.preventDefault(); const q = document.getElementById('search'); q?.focus(); q?.select(); return; }
        if ((e.key === 'l' || e.key === 'L') && !ui.outbox) { e.preventDefault(); openPicker(); return; }
        if (ui.outbox || ui.view === 'dupes') return;
        const ids = visible.value.map((c) => c.id);
        const move = (step) => {
          const i = ids.indexOf(ui.openId);
          const next = ids[Math.max(0, Math.min(ids.length - 1, i + step))];
          if (next) { ui.openId = next; scrollToRow(next); }
        };
        if (e.key === 'j' || e.key === 'ArrowDown') { e.preventDefault(); move(1); }
        if (e.key === 'k' || e.key === 'ArrowUp') { e.preventDefault(); move(-1); }
        if (ui.target && ui.openId && (e.key === 'ArrowRight' || e.key === 'ArrowLeft')) {
          e.preventDefault();
          const c = byId(ui.openId);
          if (e.key === 'ArrowRight') { if (!inTarget(c)) fileIn(c); move(1); }
          else if (inTarget(c)) fileOut(c.id);
        }
        if (e.key === 'x' && ui.openId) toggle(ui.openId);
      });
    });

    return {
      ui, me, groups, contacts, visible, open, counts, viewTitle, changes, groupChanges, changeCount,
      LABEL, fullName, initials, groupById, isGroup, hue, dirty, rowDirty, fmt, isSel, allSel, markDelete, deleteSelected, deleteCount,
      photoSrc, fileInput, crop, FRAME, imgStyle, clampPan, pickImage, onFile, dropImage, panStart, panMove, panEnd, panKey, zoomWheel, applyCrop, closeCrop, photoChange,
      dupePairs, whyText, mergeRows, mergeList, merge, notDupe, openFromDupes,
      rowClick, toggle, toggleAll, clearSel, addToGroup, removeFromGroup, toggleGroup, setCompany,
      addItem, removeItem, undoField, undoContact, undoGroupChange, createGroup, renameGroup, undoGroup,
      dragStart, drop, byId, pull, push, discardAll, simulate, ago, go,
      LETTERS, sections, present, listEl, railEl, win, jumpTo, onListScroll, railDown, railMove, railUp,
      held, conflicted, conflictCount, conflictRows, conflictFields, resolveField, resolveGone, resolveAll, openConflicts, pushCount,
      pickList, openPicker, pickKey, choosePick, searchKey,
      inTarget, openTarget, closeTarget, fileIn, fileOut, members,
    };
  },
}).mount('#app');
