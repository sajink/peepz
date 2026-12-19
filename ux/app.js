// peepz — UX prototype. Vue 3 (global build), no build step.
// Model: every contact keeps `base` (what Google has, as of the last pull/push) and
// `draft` (what you see and edit). The outbox is simply the diff between the two.

const { createApp, reactive, computed, ref, nextTick, onMounted, watch } = Vue;
const LETTERS = [...'ABCDEFGHIJKLMNOPQRSTUVWXYZ#'];
const plain = (t) => (t || '').normalize('NFD').replace(/[\u0300-\u036f]/g, '').trim();

const FIELDS = [
  ['given', 'First name'], ['family', 'Last name'], ['company', 'Company'], ['title', 'Job title'],
  ['emails', 'Email'], ['phones', 'Phone'], ['groups', 'Groups'],
  ['address', 'Address'], ['birthday', 'Birthday'], ['notes', 'Notes'],
  ['photo', 'Photo'],
];
// Crop frame (on screen) and output size for contact photos.
const FRAME = { photo: { w: 260, h: 260, outW: 512, outH: 512 } };
const LABEL = Object.fromEntries(FIELDS);
const clone = (o) => JSON.parse(JSON.stringify(o));
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);

createApp({
  setup() {
    const seed = window.SEED;

    const groups = reactive(seed.groups.map((g) => ({ ...g, baseName: g.name, created: false })));
    const contacts = reactive(seed.contacts.map((c) => ({ id: c.id, base: clone(c), draft: clone(c), fresh: false })));
    const dupes = reactive(seed.duplicates.map((d) => ({ ...d, state: 'open', pick: {} })));

    // A few edits left over from "yesterday", so the outbox has something in it.
    const byId = (id) => contacts.find((c) => c.id === id);
    byId('c008').draft.title = 'Founder & Creative Director';
    byId('c008').draft.groups.push('g-clients');
    byId('c014').draft.groups.push('g-family');
    byId('c014').draft.family = 'Joseph K.';
    byId('c013').draft.groups.push('g-clients');

    const ui = reactive({
      view: 'all',          // all | unsorted | fresh | dupes | incomplete | group id
      query: '',
      selected: [],         // contact ids
      anchor: null,         // for shift-click ranges
      openId: 'c008',
      outbox: false,
      pushing: false,
      pulling: false,
      lastPull: seed.lastPull,
      toast: null,
      groupMenu: false,
      companyPrompt: false,
      companyValue: '',
      newGroup: false,
      newGroupName: '',
      renaming: null,
      dragOver: null,
      dropOn: null,
      now: Date.now(),
      target: null,         // group being filled in adding mode
      hideMembers: false,
      filed: [],            // ids added during this adding session, newest first
      letter: 'A',
      scrub: null, scrubY: 0,
      picker: false, pickQuery: '', pickIndex: 0,
    });

    const live = computed(() => contacts.filter((c) => !c.draft.deleted));
    const groupById = (id) => groups.find((g) => g.id === id);
    const fullName = (d) => [d.given, d.family].filter(Boolean).join(' ') || 'No name';
    const initials = (d) => ((d.given || '?')[0] + (d.family || '')[0] || '').toUpperCase();

    const isIncomplete = (d) => !d.emails.length || !d.phones.length;
    const openDupes = computed(() => dupes.filter((d) => d.state === 'open' && !byId(d.a).draft.deleted && !byId(d.b).draft.deleted));

    const counts = computed(() => {
      const n = { all: live.value.length, unsorted: 0, fresh: 0, incomplete: 0, conflicts: 0, dupes: openDupes.value.length };
      groups.forEach((g) => (n[g.id] = 0));
      live.value.forEach((c) => {
        if (!c.draft.groups.length) n.unsorted++;
        if (c.fresh) n.fresh++;
        if (isIncomplete(c.draft)) n.incomplete++;
        if (held(c)) n.conflicts++;
        c.draft.groups.forEach((g) => n[g]++);
      });
      return n;
    });

    const viewTitle = computed(() => ({
      all: 'All contacts', unsorted: 'Not in any group', fresh: 'New from Google',
      dupes: 'Possible duplicates', incomplete: 'No email or phone', conflicts: 'Conflicts with Google',
    }[ui.view] || groupById(ui.view)?.name));

    const visible = computed(() => {
      const q = ui.query.trim().toLowerCase();
      return live.value
        .filter((c) => {
          const d = c.draft;
          if (ui.view === 'unsorted' && d.groups.length) return false;
          if (ui.view === 'fresh' && !c.fresh) return false;
          if (ui.view === 'incomplete' && !isIncomplete(d)) return false;
          if (ui.view === 'conflicts' && !held(c)) return false;
          if (ui.view.startsWith('g-') && !d.groups.includes(ui.view)) return false;
          if (ui.target && ui.hideMembers && d.groups.includes(ui.target) && !ui.filed.includes(c.id)) return false;
          if (!q) return true;
          return [d.given, d.family, d.company, d.title, ...d.emails.map((e) => e.value), ...d.phones.map((p) => p.value)]
            .join(' ').toLowerCase().includes(q);
        })
        .sort((a, b) => (letterOf(a.draft) === '#') - (letterOf(b.draft) === '#') || sortKey(a.draft).localeCompare(sortKey(b.draft)));
    });

    // ---- A–Z ----
    function letterOf(d) {
      const ch = plain(d.given || d.family)[0]?.toUpperCase();
      return ch && ch >= 'A' && ch <= 'Z' ? ch : '#';
    }
    const sortKey = (d) => plain(fullName(d)).toLowerCase();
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
    function jumpTo(L) {
      const have = LETTERS.filter((x) => present.value.has(x));
      if (!have.length) return;
      const T = have.find((x) => LETTERS.indexOf(x) >= LETTERS.indexOf(L)) || have.at(-1);
      const el = listEl.value?.querySelector(`[data-letter="${T}"]`);
      if (el) { listEl.value.scrollTop = el.offsetTop; ui.letter = T; }
    }
    function onListScroll() {
      const box = listEl.value; if (!box) return;
      let cur = sections.value[0]?.letter;
      for (const el of box.querySelectorAll('[data-letter]')) { if (el.offsetTop <= box.scrollTop + 4) cur = el.dataset.letter; else break; }
      if (cur) ui.letter = cur;
    }
    let scrubbing = false;
    function railAt(e) {
      const r = railEl.value.getBoundingClientRect();
      const i = Math.max(0, Math.min(LETTERS.length - 1, Math.floor(((e.clientY - r.top) / r.height) * LETTERS.length)));
      ui.scrub = LETTERS[i]; ui.scrubY = Math.max(0, Math.min(r.height - 48, e.clientY - r.top - 24));
      jumpTo(LETTERS[i]);
    }
    function railDown(e) { scrubbing = true; e.currentTarget.setPointerCapture(e.pointerId); railAt(e); }
    function railMove(e) { if (scrubbing) railAt(e); }
    function railUp() { scrubbing = false; ui.scrub = null; }
    watch(() => [ui.view, ui.query, ui.target, ui.hideMembers], () => nextTick(() => { if (listEl.value) listEl.value.scrollTop = 0; onListScroll(); }));

    const open = computed(() => byId(ui.openId));
    const dirty = (c, f) => c && !same(c.base[f], c.draft[f]);
    const rowDirty = (c) => c.draft.deleted || c.recreate || FIELDS.some(([f]) => dirty(c, f));

    // ---- conflicts: you and Google both changed the same thing since the last check ----
    const conflictFields = (c) => Object.keys(c.conflicts || {});
    const held = (c) => !!c.goneAt || conflictFields(c).length > 0;
    const conflicted = computed(() => contacts.filter(held));
    const conflictCount = computed(() => conflicted.value.reduce((n, c) => n + (c.goneAt ? 1 : conflictFields(c).length), 0));
    const conflictRows = (c) => conflictFields(c).map((f) => {
      const k = c.conflicts[f];
      return { f, label: LABEL[f], was: fmt(f, c.base[f]), theirs: fmt(f, k.theirs), mine: fmt(f, c.draft[f]), at: k.at };
    });
    function resolveField(c, f, pick) {
      const theirs = c.conflicts[f].theirs;
      c.base[f] = clone(theirs);                  // Google's value is the new starting point either way
      if (pick === 'theirs') c.draft[f] = clone(theirs);
      const { [f]: _, ...rest } = c.conflicts;
      c.conflicts = Object.keys(rest).length ? rest : null;
      if (!held(c)) say(`${fullName(c.draft)} is resolved${rowDirty(c) ? ' and ready to push' : ''}`);
    }
    function resolveGone(c, pick) {
      if (pick === 'recreate') { c.goneAt = null; c.recreate = true; say(`${fullName(c.draft)} will be recreated in Google when you push`); }
      else { contacts.splice(contacts.indexOf(c), 1); if (ui.openId === c.id) ui.openId = null; say(`Let ${fullName(c.draft)} go`); }
    }
    function resolveAll(pick) {
      [...conflicted.value].forEach((c) => {
        conflictFields(c).forEach((f) => resolveField(c, f, pick));
        if (c.goneAt) resolveGone(c, pick === 'mine' ? 'recreate' : 'drop');
      });
      say(pick === 'mine' ? 'Kept all your versions' : 'Used Google’s version everywhere');
    }
    function openConflicts() {
      ui.outbox = true;
      nextTick(() => document.getElementById('conflicts')?.scrollIntoView({ block: 'start' }));
    }

    // ---- the outbox: everything that differs from Google ----
    const fmt = (f, v) => {
      if (f === 'emails' || f === 'phones') return v.map((x) => x.value).join(', ') || '—';
      if (f === 'birthday') return v ? new Date(v).toLocaleDateString(undefined, { day: 'numeric', month: 'short', year: 'numeric' }) : '—';
      return v || '—';
    };
    const changes = computed(() => {
      const out = [];
      contacts.forEach((c) => {
        if (c.draft.deleted) {
          out.push({ c, deleted: true, mergedInto: c.draft.mergedInto, items: [] });
          return;
        }
        const items = [];
        FIELDS.forEach(([f]) => {
          if (!dirty(c, f)) return;
          if (f === 'photo') {
            items.push({ f, image: true, from: c.base[f], to: c.draft[f] });
          } else if (f === 'groups') {
            const added = c.draft.groups.filter((g) => !c.base.groups.includes(g));
            const removed = c.base.groups.filter((g) => !c.draft.groups.includes(g));
            items.push({ f, groups: true, added, removed });
          } else {
            items.push({ f, from: fmt(f, c.base[f]), to: fmt(f, c.draft[f]) });
          }
        });
        if (items.length || c.recreate) out.push({ c, items, held: held(c), recreate: c.recreate });
      });
      return out;
    });
    const pushCount = computed(() => changeCount.value - changes.value.filter((x) => x.held)
      .reduce((n, x) => n + x.items.reduce((m, i) => m + (i.groups ? i.added.length + i.removed.length : 1), 0), 0));
    const groupChanges = computed(() => groups.filter((g) => g.created || g.name !== g.baseName));
    const changeCount = computed(() =>
      groupChanges.value.length +
      changes.value.reduce((n, x) => n + (x.deleted ? 1 : x.items.reduce((m, i) => m + (i.groups ? i.added.length + i.removed.length : 1), 0)), 0));

    // ---- selection ----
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
    function toggleAll() {
      ui.selected = allSel.value ? [] : visible.value.map((c) => c.id);
    }
    function clearSel() {
      ui.selected = []; ui.groupMenu = false; ui.companyPrompt = false;
    }

    // ---- edits ----
    function addToGroup(ids, gid) {
      let n = 0;
      ids.forEach((id) => { const d = byId(id).draft; if (!d.groups.includes(gid)) { d.groups.push(gid); n++; } });
      say(n ? `Added ${n} ${n === 1 ? 'contact' : 'contacts'} to ${groupById(gid).name}` : `Already in ${groupById(gid).name}`);
      ui.groupMenu = false;
    }
    function removeFromGroup(ids, gid) {
      ids.forEach((id) => { const d = byId(id).draft; d.groups = d.groups.filter((g) => g !== gid); });
      say(`Removed ${ids.length} from ${groupById(gid).name}`);
      clearSel();
    }
    function toggleGroup(c, gid) {
      const d = c.draft;
      d.groups = d.groups.includes(gid) ? d.groups.filter((g) => g !== gid) : [...d.groups, gid];
    }
    function setCompany() {
      const v = ui.companyValue.trim();
      ui.selected.forEach((id) => (byId(id).draft.company = v));
      say(`Set company to “${v || 'none'}” on ${ui.selected.length} contacts`);
      ui.companyValue = ''; clearSel();
    }
    function addItem(c, f) {
      c.draft[f].push({ value: '', type: f === 'phones' ? 'mobile' : 'work' });
      nextTick(() => document.querySelector(`[data-last="${f}"]`)?.focus());
    }
    const removeItem = (c, f, i) => c.draft[f].splice(i, 1);
    const undoField = (c, f) => (c.draft[f] = clone(c.base[f]));
    function undoContact(c) {
      const wasDeleted = c.draft.deleted;
      c.draft = clone(c.base);
      if (!wasDeleted) return;
      dupes.forEach((d) => { if (d.b === c.id && d.state === 'merged') d.state = 'open'; });
      say(`Kept ${fullName(c.draft)}`);
    }
    function undoGroupChange(c, gid, wasAdded) {
      if (wasAdded) c.draft.groups = c.draft.groups.filter((g) => g !== gid);
      else c.draft.groups.push(gid);
    }
    function createGroup() {
      const name = ui.newGroupName.trim();
      ui.newGroup = false; ui.newGroupName = '';
      if (!name) return;
      const g = { id: 'g-new-' + Date.now(), name, baseName: name, hue: (groups.length * 67) % 360, created: true };
      groups.push(g);
      if (ui.selected.length) addToGroup(ui.selected, g.id);
      openTarget(g.id);
    }

    // ---- adding mode: open a group, then → contacts into it ----
    const inTarget = (c) => !!ui.target && c.draft.groups.includes(ui.target);
    function openTarget(gid) {
      ui.target = gid; ui.filed = []; ui.outbox = false;
      if (ui.view === gid || ui.view === 'dupes') ui.view = 'all';
      nextTick(() => { ui.openId = visible.value[0]?.id || null; });
    }
    function closeTarget() {
      const g = groupById(ui.target), n = ui.filed.length;
      ui.target = null; ui.hideMembers = false; ui.filed = [];
      if (n) say(`Added ${n} to ${g.name}. Push when you’re ready.`);
    }
    function fileIn(c) {
      const ids = isSel(c.id) && ui.selected.length > 1 ? [...ui.selected] : [c.id];
      ids.forEach((id) => {
        const d = byId(id).draft;
        if (!d.groups.includes(ui.target)) { d.groups.push(ui.target); ui.filed = [id, ...ui.filed]; }
      });
      if (ids.length > 1) ui.selected = [];
    }
    function fileOut(id) {
      const d = byId(id).draft;
      d.groups = d.groups.filter((g) => g !== ui.target);
      ui.filed = ui.filed.filter((x) => x !== id);
    }
    // ---- label picker (L): keyboard way into adding mode ----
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
    // From the search box, ↓ or Enter drops you into the results.
    function searchKey(e) {
      if (e.key !== 'ArrowDown' && e.key !== 'Enter') return;
      e.preventDefault();
      e.target.blur();
      ui.openId = visible.value[0]?.id || null;
      if (ui.openId) nextTick(() => document.querySelector(`[data-row="${ui.openId}"]`)?.scrollIntoView({ block: 'nearest' }));
    }

    const members = computed(() => {
      if (!ui.target) return [];
      const rank = (id) => { const i = ui.filed.indexOf(id); return i < 0 ? 1e9 : i; };
      return live.value.filter((c) => c.draft.groups.includes(ui.target))
        .sort((a, b) => rank(a.id) - rank(b.id) || sortKey(a.draft).localeCompare(sortKey(b.draft)));
    });
    function undoGroup(g) {
      if (g.created) {
        contacts.forEach((c) => (c.draft.groups = c.draft.groups.filter((x) => x !== g.id)));
        groups.splice(groups.indexOf(g), 1);
        if (ui.view === g.id) ui.view = 'all';
      } else g.name = g.baseName;
    }

    // ---- drag rows onto groups ----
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

    // ---- duplicates ----
    const SCALARS = ['given', 'family', 'company', 'title', 'address', 'birthday', 'notes'];
    function mergeRows(p) {
      const a = byId(p.a).draft, b = byId(p.b).draft;
      return SCALARS.filter((f) => a[f] || b[f]).map((f) => {
        const conflict = a[f] && b[f] && a[f] !== b[f];
        if (!(f in p.pick)) p.pick[f] = a[f] ? 'a' : 'b';
        return { f, label: LABEL[f], a: a[f], b: b[f], conflict };
      });
    }
    function mergeList(p, f) {
      const all = [...byId(p.a).draft[f], ...byId(p.b).draft[f]];
      return all.filter((x, i) => all.findIndex((y) => y.value.replace(/\s/g, '') === x.value.replace(/\s/g, '')) === i);
    }
    function merge(p) {
      const A = byId(p.a), B = byId(p.b);
      SCALARS.forEach((f) => { if (p.pick[f] === 'b') A.draft[f] = B.draft[f]; });
      A.draft.emails = mergeList(p, 'emails');
      A.draft.phones = mergeList(p, 'phones');
      A.draft.groups = [...new Set([...A.draft.groups, ...B.draft.groups])];
      A.draft.photo = A.draft.photo || B.draft.photo;
      B.draft.deleted = true;
      B.draft.mergedInto = fullName(A.draft);
      p.state = 'merged';
      say(`Merged into ${fullName(A.draft)}. The other copy will be deleted when you push.`);
    }
    function notDupe(p) { p.state = 'dismissed'; say('Marked as different people'); }

    // ---- sync ----
    function pull() {
      ui.pulling = true;
      setTimeout(() => {
        const add = seed.incoming.filter((n) => !byId(n.id));
        add.forEach((n) => contacts.push({ id: n.id, base: clone(n), draft: clone(n), fresh: true }));
        // Edits made in Google since the last check, compared three ways (old Google / new Google / yours).
        let updated = 0, conflicts = 0;
        (seed.googleEdits || []).splice(0).forEach(({ id, field, value, at }) => {
          const c = byId(id); if (!c || same(c.base[field], value)) return;
          if (dirty(c, field) && !same(c.draft[field], value)) {
            c.conflicts = { ...(c.conflicts || {}), [field]: { theirs: clone(value), at } }; conflicts++;
          } else {
            const mineToo = dirty(c, field);
            c.base[field] = clone(value); if (!mineToo) c.draft[field] = clone(value);
            c.merged = [...(c.merged || []), field]; updated++;
          }
        });
        (seed.googleDeletes || []).splice(0).forEach(({ id, at }) => {
          const c = byId(id); if (!c) return;
          if (rowDirty(c)) { c.goneAt = at; conflicts++; }
          else { contacts.splice(contacts.indexOf(c), 1); updated++; }
        });
        ui.pulling = false; ui.lastPull = Date.now();
        const bits = [add.length && `${add.length} new`, updated && `${updated} updated`, conflicts && `${conflicts} ${conflicts === 1 ? 'conflict' : 'conflicts'} to resolve`].filter(Boolean);
        say(bits.length ? `Checked Google: ${bits.join(', ')}` : 'Checked Google: nothing new or changed');
        if (conflicts) ui.view = 'conflicts';
        else if (add.length) ui.view = 'fresh';
      }, 1100);
    }
    function push() {
      ui.pushing = true;
      const n = pushCount.value;
      setTimeout(() => {
        for (let i = contacts.length - 1; i >= 0; i--) {
          const c = contacts[i];
          if (held(c)) continue;                 // waits until you resolve it
          if (c.draft.deleted) { contacts.splice(i, 1); continue; }
          c.base = clone(c.draft); c.recreate = false;
        }
        groups.forEach((g) => { g.created = false; g.baseName = g.name; });
        ui.pushing = false; ui.outbox = false;
        if (!byId(ui.openId)) ui.openId = null;
        say(`Pushed ${n} ${n === 1 ? 'change' : 'changes'} to Google Contacts`);
      }, 1600);
    }
    function discardAll() {
      contacts.forEach((c) => (c.draft = clone(c.base)));
      dupes.forEach((d) => { if (d.state === 'merged') d.state = 'open'; });
      [...groups].forEach((g) => undoGroup(g));
      ui.outbox = false;
      say('Discarded all changes');
    }

    // ---- contact photos ----
    const fileInput = ref(null);
    const crop = reactive({ open: false, field: 'photo', src: null, iw: 0, ih: 0, zoom: 1, x: 0, y: 0, error: '' });
    const frame = computed(() => FRAME[crop.field]);
    const baseScale = computed(() => (crop.iw ? Math.max(frame.value.w / crop.iw, frame.value.h / crop.ih) : 1));
    const clampPan = () => {
      const s = baseScale.value * crop.zoom;
      const mx = Math.max(0, (crop.iw * s - frame.value.w) / 2), my = Math.max(0, (crop.ih * s - frame.value.h) / 2);
      crop.x = Math.max(-mx, Math.min(mx, crop.x));
      crop.y = Math.max(-my, Math.min(my, crop.y));
    };
    const imgStyle = computed(() => {
      const s = baseScale.value * crop.zoom;
      return { width: crop.iw * s + 'px', height: crop.ih * s + 'px',
        transform: `translate(calc(-50% + ${crop.x}px), calc(-50% + ${crop.y}px))` };
    });
    function pickImage(field) { crop.field = field; fileInput.value.value = ''; fileInput.value.click(); }
    function onFile(e) { const f = e.target.files[0]; if (f) loadFile(f); }
    function dropImage(field, e) {
      const f = [...(e.dataTransfer?.files || [])].find((x) => x.type.startsWith('image/'));
      if (!f) return;
      crop.field = field; loadFile(f);
    }
    function loadFile(file) {
      if (!file.type.startsWith('image/')) return say('That file isn’t an image. Use a JPG, PNG or WebP.');
      if (file.size > 15 * 1024 * 1024) return say('That image is over 15 MB. Pick a smaller one.');
      const r = new FileReader();
      r.onload = () => startCrop(r.result);
      r.readAsDataURL(file);
    }
    function startCrop(src) {
      const img = new Image();
      img.onload = () => {
        Object.assign(crop, { open: true, src, iw: img.naturalWidth, ih: img.naturalHeight, zoom: 1, x: 0, y: 0 });
      };
      img.src = src;
    }
    function recrop(field) { crop.field = field; startCrop(open.value.draft[field]); }
    let pan = null;
    function panStart(e) { pan = { px: e.clientX, py: e.clientY, x: crop.x, y: crop.y }; e.currentTarget.setPointerCapture(e.pointerId); }
    function panMove(e) { if (!pan) return; crop.x = pan.x + e.clientX - pan.px; crop.y = pan.y + e.clientY - pan.py; clampPan(); }
    function panEnd() { pan = null; }
    function panKey(e) {
      const d = { ArrowLeft: [8, 0], ArrowRight: [-8, 0], ArrowUp: [0, 8], ArrowDown: [0, -8] }[e.key];
      if (!d) return; e.preventDefault(); crop.x += d[0]; crop.y += d[1]; clampPan();
    }
    function applyCrop() {
      const F = frame.value, k = F.outW / F.w, s = baseScale.value * crop.zoom;
      const cv = document.createElement('canvas'); cv.width = F.outW; cv.height = F.outH;
      const img = new Image();
      img.onload = () => {
        const ctx = cv.getContext('2d');
        ctx.fillStyle = '#fff'; ctx.fillRect(0, 0, cv.width, cv.height);
        ctx.drawImage(img, (F.w / 2 + crop.x - (crop.iw * s) / 2) * k, (F.h / 2 + crop.y - (crop.ih * s) / 2) * k, crop.iw * s * k, crop.ih * s * k);
        setImage(crop.field, cv.toDataURL('image/jpeg', 0.88));
        crop.open = false;
      };
      img.src = crop.src;
    }
    function setImage(field, url) {
      const c = open.value;
      c.draft[field] = url;
    }
    function removeImage(field) { setImage(field, null); }

    let toastTimer;
    function say(msg) {
      ui.toast = msg; clearTimeout(toastTimer);
      toastTimer = setTimeout(() => (ui.toast = null), 3200);
    }
    function ago(t) {
      const m = Math.round((ui.now - t) / 60000);
      if (m < 1) return 'just now';
      if (m < 60) return `${m} min ago`;
      if (m < 60 * 24) return `${Math.round(m / 60)} h ago`;
      const d = Math.round(m / 1440);
      return d === 1 ? 'yesterday' : `${d} days ago`;
    }
    function go(view) { ui.view = view; ui.selected = []; ui.query = ''; }

    onMounted(() => {
      setInterval(() => (ui.now = Date.now()), 30000);
      document.addEventListener('keydown', (e) => {
        const typing = /INPUT|TEXTAREA|SELECT/.test(document.activeElement?.tagName);
        if (e.key === 'Escape') {
          if (ui.picker) { ui.picker = false; document.activeElement?.blur(); }
          else if (crop.open) crop.open = false;
          else if (ui.outbox) ui.outbox = false;
          else if (ui.groupMenu || ui.companyPrompt) { ui.groupMenu = false; ui.companyPrompt = false; }
          else if (typing) document.activeElement.blur();
          else if (ui.selected.length) clearSel();
          else if (ui.target) closeTarget();
          else ui.openId = null;
          return;
        }
        if (typing) return;
        if (e.ctrlKey || e.metaKey || e.altKey) return;
        if (e.key === '/') { e.preventDefault(); const q = document.getElementById('search'); q.focus(); q.select(); }
        if ((e.key === 'l' || e.key === 'L') && !ui.outbox && !crop.open) { e.preventDefault(); openPicker(); return; }
        const ids = visible.value.map((c) => c.id);
        const move = (step) => {
          const i = ids.indexOf(ui.openId);
          const next = ids[Math.max(0, Math.min(ids.length - 1, i + step))];
          if (next) { ui.openId = next; nextTick(() => document.querySelector(`[data-row="${next}"]`)?.scrollIntoView({ block: 'nearest' })); }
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
      ui, groups, contacts, live, visible, open, counts, viewTitle, changes, groupChanges, changeCount, openDupes,
      LABEL, fullName, initials, groupById, dirty, rowDirty, fmt, isSel, allSel,
      rowClick, toggle, toggleAll, clearSel, addToGroup, removeFromGroup, toggleGroup, setCompany,
      addItem, removeItem, undoField, undoContact, undoGroupChange, createGroup, undoGroup,
      dragStart, drop, mergeRows, mergeList, merge, notDupe, byId,
      pull, push, discardAll, ago, go,
      LETTERS, sections, present, listEl, railEl, jumpTo, onListScroll, railDown, railMove, railUp,
      held, conflicted, conflictCount, conflictRows, conflictFields, resolveField, resolveGone, resolveAll, openConflicts, pushCount,
      pickList, openPicker, pickKey, choosePick, searchKey,
      inTarget, openTarget, closeTarget, fileIn, fileOut, members,
      fileInput, crop, frame, imgStyle, clampPan, pickImage, onFile, dropImage, recrop, panStart, panMove, panEnd, panKey, applyCrop, removeImage,
    };
  },
}).mount('#app');
