'use strict';
/* Kasa arayüzü. Bütün veri /api/* üzerinden süreç içinde gelir; gizli değerler yalnız istenince alınır. */

const KINDS = {
  VPN:  { label: 'VPN',           fields: ['İstemci', 'Ağ geçidi', 'Kullanıcı', 'Parola'], action: 'Parolayı kopyala' },
  RDP:  { label: 'Uzak masaüstü', fields: ['Host', 'Port', 'Kullanıcı', 'Parola'],        action: 'Bağlan' },
  SSH:  { label: 'SSH',           fields: ['Alias', 'Host', 'Port', 'Kullanıcı', 'Parola', 'Anahtar'], action: 'Terminalde aç' },
  DB:   { label: 'Veritabanı',    fields: ['Tür', 'Host', 'Port', 'Veritabanı', 'Şema', 'Kullanıcı', 'Parola'], action: 'Bağlantı dizesini kopyala' },
  USER: { label: 'Hesap',         fields: ['Kullanıcı', 'Parola', 'Adres', 'Doğrulama'],  action: 'Parolayı kopyala' },
  NOT:  { label: 'Not',           fields: [],                                              action: 'Notu kopyala' },
};
const ORDER = ['VPN', 'RDP', 'SSH', 'DB', 'USER', 'NOT'];
const SECRET = new Set(['Parola', 'Doğrulama']);
const HINT = { Alias: 'ssh config adı, örn. web01', Anahtar: 'özel anahtar dosyası yolu (isteğe bağlı)', Doğrulama: 'otpauth://… ya da gizli anahtar', Tür: 'PostgreSQL / SQL Server / MySQL' };
const PALETTE = ['#e2806c', '#6b9bd1', '#d6a56e', '#b69ddb', '#86c495', '#d9c56e', '#6cc3c9', '#d98bb4'];

const S = {
  projects: [], entries: [], file: '',
  view: { kind: 'all' },      // all | fav | trash | project{id} | tag{tag}
  type: 'Tümü', sel: null, q: '',
  reveal: {}, otpTimer: null,
  multi: new Set(),           // Ctrl/Shift ile seçilenler (sürükle-bırak için)
};

const $ = (id) => document.getElementById(id);
const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const trLower = (s) => String(s ?? '').replace(/İ/g, 'i').replace(/I/g, 'ı').toLocaleLowerCase('tr');

async function api(path, body) {
  const r = await fetch('/api/' + path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body || {}) });
  const data = await r.json().catch(() => ({}));
  if (!r.ok) {
    const err = new Error(data.error || 'Beklenmeyen hata');
    if (data.error === 'Kasa kilitli.') showAuth();
    throw err;
  }
  return data;
}

let toastT;
function toast(msg, err) {
  if (!msg) return;
  const t = $('toast');
  t.textContent = msg;
  t.classList.toggle('err', !!err);
  t.classList.add('show');
  clearTimeout(toastT);
  toastT = setTimeout(() => t.classList.remove('show'), err ? 3500 : 2200);
}
const fail = (e) => toast(e.message, true);

function color(name) {
  let h = 0;
  for (const ch of String(name)) h = (h * 31 + ch.codePointAt(0)) >>> 0;
  return PALETTE[h % PALETTE.length];
}
const projectName = (id) => (S.projects.find((p) => p.id === id) || {}).name || '';

/* ------------------------------------------------------------------ giriş */

let authMode = 'unlock';
async function showAuth() {
  stopOtp();
  closeModal();
  S.entries = []; S.projects = []; S.reveal = {};
  const st = await fetch('/api/state', { method: 'POST' }).then((r) => r.json());
  authMode = st.exists ? 'unlock' : 'create';
  $('app').hidden = true;
  caption();
  $('auth').hidden = false;
  $('authCreate').hidden = authMode !== 'create';
  $('authUnlock').hidden = authMode !== 'unlock';
  $('authBtn').textContent = authMode === 'create' ? 'Kasayı oluştur' : 'Aç';
  $('auth').classList.toggle('create', authMode === 'create');
  $('authFile').hidden = authMode !== 'create';   // yalnız ilk kurulumda; açık kasada dosya seçimi içeride
  $('authErr').textContent = '';
  for (const id of ['pw', 'pw1', 'pw2']) $(id).value = '';
  setTimeout(() => (authMode === 'create' ? $('pw1') : $('pw')).focus(), 30);
}

$('authForm').addEventListener('submit', async (e) => {
  e.preventDefault();
  const btn = $('authBtn');
  $('authErr').textContent = '';
  try {
    btn.disabled = true;
    if (authMode === 'create') {
      if ($('pw1').value !== $('pw2').value) throw new Error('Parolalar aynı değil.');
      btn.textContent = 'Oluşturuluyor…';
      await api('create', { password: $('pw1').value });
    } else {
      btn.textContent = 'Açılıyor…';
      await api('unlock', { password: $('pw').value });
    }
    for (const id of ['pw', 'pw1', 'pw2']) $(id).value = '';
    $('auth').hidden = true;
    $('app').hidden = false;
    caption();
    await load();
    $('q').focus();
  } catch (err) {
    $('authErr').textContent = err.message;
    btn.textContent = authMode === 'create' ? 'Kasayı oluştur' : 'Aç';
    (authMode === 'create' ? $('pw1') : $('pw')).select();
  } finally {
    btn.disabled = false;
  }
});
$('chooseFile').addEventListener('click', async () => { await api('choose-file'); showAuth(); });

/* ------------------------------------------------------------------ veri */

async function load(selectId) {
  const d = await api('data');
  S.projects = d.projects; S.entries = d.entries; S.file = d.file;
  if (S.view.kind === 'project' && !S.projects.some((p) => p.id === S.view.id)) S.view = { kind: 'all' };
  if (selectId) {
    S.sel = selectId;
    // kaydedilen kayıt bu görünümde yoksa kendi projesine geç
    const e = S.entries.find((x) => x.id === selectId);
    if (e && !visible().some((x) => x.id === selectId)) {
      S.q = ''; $('q').value = ''; S.type = 'Tümü';
      S.view = { kind: 'project', id: e.project };
    } else if (e && S.type !== 'Tümü' && S.type !== e.type) S.type = 'Tümü';
  }
  render();
}

function matches(e, q) {
  const hay = [e.title, e.sub, projectName(e.project), e.notes, ...e.tags, ...e.fields.filter((f) => !f.secret).map((f) => f.value), KINDS[e.type].label, e.type, e.env];
  return hay.some((h) => trLower(h).includes(q));
}

function visible() {
  let L = S.entries;
  const q = trLower(S.q.trim());
  if (q) return L.filter((e) => !e.trashed && matches(e, q));
  switch (S.view.kind) {
    case 'trash': return L.filter((e) => e.trashed);
    case 'fav': L = L.filter((e) => e.fav); break;
    case 'project': L = L.filter((e) => e.project === S.view.id); break;
    case 'tag': L = L.filter((e) => e.tags.includes(S.view.tag)); break;
  }
  return L.filter((e) => !e.trashed);
}

/* ------------------------------------------------------------------ çizim */

function render() { renderSide(); renderList(); renderDetail(); }

function renderSide() {
  const live = S.entries.filter((e) => !e.trashed);
  const on = (k, id) => (!S.q && S.view.kind === k && (id === undefined || S.view.id === id || S.view.tag === id) ? ' on' : '');
  let h = `<div class="nav${on('all')}" data-act="view" data-kind="all">Tüm kayıtlar<span class="n">${live.length}</span></div>
           <div class="nav${on('fav')}" data-act="view" data-kind="fav"><span class="star">★</span> Favoriler<span class="n">${live.filter((e) => e.fav).length}</span></div>
           <div class="sec">Projeler<button class="ico" data-act="project-new" title="Yeni proje">+</button></div>`;
  // Genel her zaman en üstte, diğerleri alfabetik
  const projects = [...S.projects].sort((a, b) => (b.name === 'Genel') - (a.name === 'Genel') || a.name.localeCompare(b.name, 'tr'));
  for (const p of projects) {
    const mine = live.filter((e) => e.project === p.id);
    h += `<div class="nav${on('project', p.id)}" data-act="view" data-kind="project" data-id="${esc(p.id)}">
            <span class="dot" style="background:${color(p.name)}"></span><span class="nm">${esc(p.name)}</span>
            <button class="ico edit" data-act="project-edit" data-id="${esc(p.id)}" title="Düzenle">✎</button><span class="n">${mine.length}</span></div>`;
  }
  const tags = [...new Set(live.flatMap((e) => e.tags))].sort((a, b) => a.localeCompare(b, 'tr'));
  if (tags.length) {
    h += `<div class="sec">Etiketler</div>`;
    for (const t of tags) h += `<div class="nav${on('tag', t)}" data-act="view" data-kind="tag" data-tag="${esc(t)}"># ${esc(t)}<span class="n">${live.filter((e) => e.tags.includes(t)).length}</span></div>`;
  }
  const trash = S.entries.filter((e) => e.trashed).length;
  h += `<div class="sec"></div><div class="nav${on('trash')}" data-act="view" data-kind="trash">Çöp kutusu<span class="n">${trash || ''}</span></div>
        <div class="side-foot"><span>${esc(S.file)}</span><button class="link" data-act="backup">Yedek al</button><button class="link" data-act="other-file">Başka dosya aç</button></div>`;
  $('side').innerHTML = h;
}

function listTitle() {
  if (S.q.trim()) return 'Arama: ' + S.q.trim();
  switch (S.view.kind) {
    case 'fav': return 'Favoriler';
    case 'trash': return 'Çöp kutusu';
    case 'project': return projectName(S.view.id);
    case 'tag': return '# ' + S.view.tag;
    default: return 'Tüm kayıtlar';
  }
}

function renderList() {
  let L = visible();
  const types = ['Tümü', ...ORDER.filter((t) => L.some((e) => e.type === t))];
  if (!types.includes(S.type)) S.type = 'Tümü';
  if (S.type !== 'Tümü') L = L.filter((e) => e.type === S.type);
  $('ltitle').textContent = listTitle();
  $('lact').innerHTML = S.view.kind === 'trash' && !S.q && L.length ? '<button class="btn sm danger" data-act="trash-empty">Boşalt</button>' : '';
  $('chips').innerHTML = types.length > 2 ? types.map((t) => `<span class="chip${t === S.type ? ' on' : ''}" data-act="type" data-type="${t}">${t === 'Tümü' ? t : KINDS[t].label}</span>`).join('') : '';
  if (!L.some((e) => e.id === S.sel)) S.sel = L.length ? sorted(L)[0].id : null;
  const cross = S.view.kind !== 'project' || S.q.trim();
  let h = '';
  for (const t of ORDER) {
    const g = sorted(L.filter((e) => e.type === t));
    if (!g.length) continue;
    h += `<div class="grp">${KINDS[t].label}</div>`;
    for (const e of g) {
      const sub = cross ? [projectName(e.project), e.sub].filter(Boolean).join(' · ') : e.sub;
      h += `<div class="it${e.id === S.sel || S.multi.has(e.id) ? ' on' : ''}" data-act="pick" data-id="${esc(e.id)}" draggable="true"><span class="ty ${e.type}">${e.type}</span>
              <div class="tx"><div class="t">${e.fav ? '<span class="star">★</span> ' : ''}${esc(e.title)}</div><div class="s">${esc(sub)}</div></div>
              ${envBadge(e.env)}</div>`;
    }
  }
  if (!h) h = `<div class="empty">${S.q.trim() ? 'Eşleşen kayıt yok.' : S.view.kind === 'trash' ? 'Çöp kutusu boş.' : 'Burada henüz kayıt yok.<br><br><button class="btn" data-act="new">+ Yeni kayıt</button>'}</div>`;
  $('items').innerHTML = h;
  const on = $('items').querySelector('.it.on');
  if (on) on.scrollIntoView({ block: 'nearest' });
}

const sorted = (L) => [...L].sort((a, b) => (b.fav - a.fav) || a.title.localeCompare(b.title, 'tr', { numeric: true }));
const envBadge = (env) => (env ? `<span class="env ${env}">${env === 'canli' ? 'canlı' : 'test'}</span>` : '');

function orderedFields(e) {
  const schema = KINDS[e.type].fields;
  const known = schema.map((k) => e.fields.find((f) => f.key === k)).filter(Boolean);
  const rest = e.fields.filter((f) => !schema.includes(f.key));
  return [...known, ...rest];
}

function renderDetail() {
  stopOtp();
  const e = S.entries.find((x) => x.id === S.sel);
  const d = $('det');
  if (S.multi.size > 1) {
    const inTrash = S.view.kind === 'trash' && !S.q.trim();
    d.innerHTML = `<div class="dhead"><h1>${S.multi.size} kayıt seçili</h1></div>
      <div class="crumb">Soldaki bir projenin üstüne sürükleyip bırak${inTrash ? ' (geri alınır)' : ''}. Ctrl ile ekle/çıkar, Shift ile aralık seç, Ctrl+A hepsi.</div>
      <div class="acts"><button class="btn" data-act="multi-clear">Seçimi kaldır</button><button class="btn danger" data-act="multi-delete">${inTrash ? 'Kalıcı sil' : 'Çöp kutusuna taşı'}</button></div>`;
    return;
  }
  if (!e) { d.innerHTML = `<div class="blank">${S.entries.length ? 'Bir kayıt seç.' : 'Kasa boş. Sağ üstten yeni kayıt ekle ya da Bitwarden\'dan içe aktar.'}</div>`; return; }
  const k = KINDS[e.type];
  const hasUrl = e.fields.some((f) => f.key === 'Adres' && f.value);
  let acts;
  if (e.trashed) {
    acts = `<button class="btn pri" data-act="restore">Geri al</button><button class="btn danger" data-act="delete">Kalıcı sil</button>`;
  } else {
    const canPrimary = e.type === 'NOT' ? !!e.notes : e.type === 'DB' || e.type === 'RDP' || e.type === 'SSH' || e.hasPassword;
    acts = (canPrimary ? `<button class="btn pri" data-act="primary">${k.action}</button>` : '')
      + (hasUrl ? `<button class="btn" data-act="open-url">Adresi aç</button>` : '')
      + `<button class="btn" data-act="edit">Düzenle</button>`
      + `<button class="btn" data-act="fav">${e.fav ? '★ Favoriden çıkar' : '☆ Favori'}</button>`
      + `<button class="btn danger" data-act="delete">Sil</button>`;
  }
  const rows = orderedFields(e).map((f) => {
    if (f.key === 'Doğrulama') {
      return `<div class="row"><span class="k">Doğrulama kodu</span><span class="v otp" id="otp">······</span>
              <span class="btns"><button class="ico" data-act="copy" data-key="@totp">Kopyala</button></span></div>`;
    }
    const shown = f.secret ? S.reveal[e.id + '|' + f.key] : f.value;
    const multi = shown && shown.includes('\n');
    return `<div class="row"><span class="k">${esc(f.key)}</span><span class="v${multi ? ' multi' : ''}">${f.secret && shown === undefined ? '••••••••••••' : esc(shown)}</span>
            <span class="btns">${f.secret ? `<button class="ico" data-act="reveal" data-key="${esc(f.key)}">${shown === undefined ? 'Göster' : 'Gizle'}</button>` : ''}<button class="ico" data-act="copy" data-key="${esc(f.key)}">Kopyala</button></span></div>`;
  }).join('');
  d.innerHTML = `
    <div class="dhead"><span class="ty ${e.type}">${e.type}</span><h1>${esc(e.title)}</h1>${envBadge(e.env)}</div>
    <div class="crumb">${esc(projectName(e.project) || '—')} › ${k.label}${e.trashed ? ' · çöp kutusunda' : ''}</div>
    <div class="acts">${acts}</div>
    ${rows ? `<div class="card">${rows}</div>` : ''}
    ${e.notes ? `<div class="card"><div class="note-head">Not<span class="sp"></span><button class="ico" data-act="copy" data-key="@not">Kopyala</button></div><div class="note">${esc(e.notes)}</div></div>` : ''}
    ${e.tags.length ? `<div class="tags">${e.tags.map((t) => `<span class="tag"># ${esc(t)}</span>`).join('')}</div>` : ''}
    <p class="meta">Son değişiklik: ${esc(e.modified)}</p>`;
  if (e.hasOtp) startOtp(e.id);
}

function startOtp(id) {
  const tick = async () => {
    try {
      const r = await api('totp', { id });
      const el = $('otp');
      if (!el) return stopOtp();
      el.innerHTML = `${esc(r.code.replace(/(\d{3})(\d{3})/, '$1 $2'))}<span class="otp-left">${r.remaining} sn</span>`;
    } catch { stopOtp(); }
  };
  tick();
  S.otpTimer = setInterval(tick, 1000);
}
function stopOtp() { clearInterval(S.otpTimer); S.otpTimer = null; }

/* ------------------------------------------------------------------ olaylar */

document.addEventListener('click', async (ev) => {
  const el = ev.target.closest('[data-act]');
  if (!el) return;
  const act = el.dataset.act;
  const e = S.entries.find((x) => x.id === S.sel);
  try {
    switch (act) {
      case 'view':
        S.q = ''; $('q').value = '';
        S.view = { kind: el.dataset.kind, id: el.dataset.id, tag: el.dataset.tag };
        S.type = el.dataset.type || 'Tümü';
        S.sel = null; S.multi.clear(); render(); break;
      case 'type': S.type = el.dataset.type; S.sel = null; renderList(); renderDetail(); break;
      case 'pick': {
        const id = el.dataset.id;
        if (ev.ctrlKey || ev.metaKey) {
          if (!S.multi.size && S.sel) S.multi.add(S.sel);
          if (S.multi.has(id)) S.multi.delete(id); else S.multi.add(id);
          if (S.multi.size === 1) { S.sel = [...S.multi][0]; S.multi.clear(); }
          else S.sel = id;
          renderList(); renderDetail(); break;
        }
        if (ev.shiftKey && S.sel) {
          const ids = [...$('items').querySelectorAll('.it')].map((x) => x.dataset.id);
          const [a, b] = [ids.indexOf(S.sel), ids.indexOf(id)].sort((x, y) => x - y);
          if (a >= 0) { S.multi = new Set(ids.slice(a, b + 1)); renderList(); renderDetail(); break; }
        }
        S.multi.clear();
        await pick(id, true); break;
      }
      case 'multi-clear': S.multi.clear(); renderList(); renderDetail(); break;
      case 'multi-delete': {
        const ids = [...S.multi];
        if (S.view.kind === 'trash' && !S.q.trim()) {
          if (!(await confirmBox(`${ids.length} kayıt kalıcı olarak silinsin mi? Geri alınamaz.`, 'Kalıcı sil', true))) break;
          for (const id of ids) await api('entry/delete', { id });
          toast(`${ids.length} kayıt kalıcı silindi`);
        } else {
          const r = await api('entry/move', { ids, trash: true });
          toast(`${r.moved} kayıt çöp kutusuna taşındı`);
        }
        S.multi.clear(); S.sel = null; await load(); break;
      }
      case 'primary': toast((await api('action', { id: e.id })).message); break;
      case 'open-url': toast((await api('open-url', { id: e.id })).message); break;
      case 'copy': toast((await api('copy', { id: e.id, key: el.dataset.key })).message); break;
      case 'reveal': {
        const key = e.id + '|' + el.dataset.key;
        if (S.reveal[key] === undefined) S.reveal[key] = (await api('reveal', { id: e.id, key: el.dataset.key })).value;
        else delete S.reveal[key];
        renderDetail(); break;
      }
      case 'edit': openEditor(e.id); break;
      case 'new': openEditor(null); break;
      case 'fav': await api('entry/fav', { id: e.id, fav: !e.fav }); await load(); break;
      case 'delete':
        if (e.trashed) {
          if (!(await confirmBox(`"${e.title}" kalıcı olarak silinsin mi? Geri alınamaz.`, 'Kalıcı sil', true))) break;
        }
        await api('entry/delete', { id: e.id });
        toast(e.trashed ? 'Kalıcı silindi' : 'Çöp kutusuna taşındı');
        S.sel = null; await load(); break;
      case 'restore': await api('entry/restore', { id: e.id }); toast('Geri alındı'); await load(); break;
      case 'trash-empty':
        if (await confirmBox('Çöp kutusundaki bütün kayıtlar kalıcı olarak silinsin mi?', 'Boşalt', true)) { await api('trash/empty'); await load(); }
        break;
      case 'project-new': openProject(null); break;
      case 'backup': { const r = await api('backup'); if (!r.cancelled) toast(r.message); break; }
      case 'other-file': if (!(await api('choose-file')).open) showAuth(); break;
      case 'project-edit': ev.stopPropagation(); openProject(el.dataset.id); break;
    }
  } catch (err) { fail(err); }
});

async function pick(id, copy) {
  if (S.sel !== id) { S.sel = id; S.reveal = {}; }
  $('items').querySelectorAll('.it').forEach((x) => x.classList.toggle('on', x.dataset.id === id));
  renderDetail();
  const e = S.entries.find((x) => x.id === id);
  if (copy && e && !e.trashed && e.hasPassword) toast((await api('copy', { id, key: 'Parola' })).message);
}

$('q').addEventListener('input', () => { S.q = $('q').value; S.sel = null; S.multi.clear(); S.type = 'Tümü'; renderSide(); renderList(); renderDetail(); });
$('q').addEventListener('keydown', (ev) => {
  if (ev.key === 'ArrowDown' || ev.key === 'Enter') { ev.preventDefault(); $('items').focus(); if (ev.key === 'Enter') primaryOnSelected(); }
  if (ev.key === 'Escape') { $('q').value = ''; S.q = ''; render(); }
});
$('items').addEventListener('keydown', async (ev) => {
  const ids = [...$('items').querySelectorAll('.it')].map((x) => x.dataset.id);
  const i = ids.indexOf(S.sel);
  if (ev.key === 'ArrowDown' && i < ids.length - 1) { ev.preventDefault(); pick(ids[i + 1], false); $('items').querySelector('.it.on')?.scrollIntoView({ block: 'nearest' }); }
  if (ev.key === 'ArrowUp') { ev.preventDefault(); if (i > 0) { pick(ids[i - 1], false); $('items').querySelector('.it.on')?.scrollIntoView({ block: 'nearest' }); } else $('q').focus(); }
  if (ev.key === 'Enter') { ev.preventDefault(); primaryOnSelected(); }
  if (ev.key === 'a' && ev.ctrlKey) { ev.preventDefault(); S.multi = new Set(ids); renderList(); renderDetail(); }
  if (ev.key === 'Escape' && S.multi.size) { S.multi.clear(); renderList(); renderDetail(); }
});
async function primaryOnSelected() {
  const e = S.entries.find((x) => x.id === S.sel);
  if (!e || e.trashed) return;
  try { toast((await api('action', { id: e.id })).message); } catch (err) { fail(err); }
}

document.addEventListener('keydown', (ev) => {
  if ($('app').hidden) return;
  if (ev.key === 'Escape') {
    const nested = document.querySelector('.modal-bg:not(#modalBg)');
    if (nested) { nested.remove(); return; }
    if (!$('modalBg').hidden) { closeModal(); return; }
  }
  if (!ev.ctrlKey) return;
  const k = ev.key.toLowerCase();
  if (k === 'k' || k === 'f') { ev.preventDefault(); $('q').focus(); $('q').select(); }
  if (k === 'n' && $('modalBg').hidden) { ev.preventDefault(); openEditor(null); }
  if (k === 'l') { ev.preventDefault(); lock(); }
});

$('btnNew').addEventListener('click', () => openEditor(null));
$('btnGen').addEventListener('click', () => openGenerator(null));
$('btnImport').addEventListener('click', openImport);
$('btnLock').addEventListener('click', lock);
$('btnTheme').addEventListener('click', () => {
  document.body.classList.toggle('light');
  localStorage.setItem('kasa.tema', document.body.classList.contains('light') ? 'light' : 'dark');
  caption();
});
if (localStorage.getItem('kasa.tema') === 'light') document.body.classList.add('light');

async function lock() { try { await api('lock'); } catch { /* zaten kilitli */ } showAuth(); }

// Windows kilitlenince uygulama da kilitlenir
// Windows başlık çubuğu ekranla aynı renkte: girişte siyah, içeride üst çubuğun rengi
function caption() {
  const auth = !$('auth').hidden || $('app').hidden;
  const light = !auth && document.body.classList.contains('light');
  const bg = auth ? '#050407' : getComputedStyle(document.querySelector('.top')).backgroundColor;
  const hex = bg.startsWith('#') ? bg : '#' + (bg.match(/\d+/g) || [0, 0, 0]).slice(0, 3).map((n) => (+n).toString(16).padStart(2, '0')).join('');
  window.chrome?.webview?.postMessage(`caption:${hex}:${light ? 'light' : 'dark'}`);
}
window.chrome?.webview?.addEventListener('message', (m) => { if (m.data === 'locked') showAuth(); });

/* ------------------------------------------------------------------ sürükle-bırak */

const DND = 'application/x-kasa';
$('items').addEventListener('dragstart', (ev) => {
  const row = ev.target.closest('.it');
  if (!row) return;
  const id = row.dataset.id;
  const ids = S.multi.size > 1 && S.multi.has(id) ? [...S.multi] : [id];
  ev.dataTransfer.setData(DND, JSON.stringify(ids));
  ev.dataTransfer.effectAllowed = 'move';
  if (ids.length > 1) {
    const ghost = document.createElement('div');
    ghost.className = 'drag-ghost';
    ghost.textContent = `${ids.length} kayıt`;
    document.body.appendChild(ghost);
    ev.dataTransfer.setDragImage(ghost, 10, 10);
    setTimeout(() => ghost.remove(), 0);
  }
  document.body.classList.add('dragging');
});
document.addEventListener('dragend', () => {
  document.body.classList.remove('dragging');
  document.querySelectorAll('.nav.drop').forEach((x) => x.classList.remove('drop'));
});
const dropTarget = (ev) => {
  const nav = ev.target.closest('.nav[data-kind="project"], .nav[data-kind="trash"]');
  return nav && ev.dataTransfer.types.includes(DND) ? nav : null;
};
$('side').addEventListener('dragover', (ev) => {
  const nav = dropTarget(ev);
  if (!nav) return;
  ev.preventDefault();
  ev.dataTransfer.dropEffect = 'move';
  document.querySelectorAll('.nav.drop').forEach((x) => x !== nav && x.classList.remove('drop'));
  nav.classList.add('drop');
});
$('side').addEventListener('dragleave', (ev) => {
  const nav = ev.target.closest('.nav');
  if (nav && !nav.contains(ev.relatedTarget)) nav.classList.remove('drop');
});
$('side').addEventListener('drop', async (ev) => {
  const nav = dropTarget(ev);
  if (!nav) return;
  ev.preventDefault();
  nav.classList.remove('drop');
  const ids = JSON.parse(ev.dataTransfer.getData(DND) || '[]');
  const trash = nav.dataset.kind === 'trash';
  try {
    const r = await api('entry/move', { ids, project: trash ? null : nav.dataset.id, trash });
    toast(r.moved ? `${r.moved} kayıt ${trash ? 'çöp kutusuna' : projectName(nav.dataset.id) + ' projesine'} taşındı` : 'Zaten orada');
    S.multi.clear();
    await load();
  } catch (err) { fail(err); }
});

/* ------------------------------------------------------------------ pencereler */

function openModal(html, narrow) {
  // her açılışta yeni öğe: önceki pencerenin olay dinleyicileri taşınmasın
  const old = $('modal');
  const m = old.cloneNode(false);
  old.replaceWith(m);
  m.className = 'modal' + (narrow ? ' narrow' : '');
  m.innerHTML = html;
  $('modalBg').hidden = false;
  return m;
}
function closeModal() { $('modalBg').hidden = true; $('modal').innerHTML = ''; }
$('modalBg').addEventListener('mousedown', (ev) => { if (ev.target === $('modalBg')) closeModal(); });

function confirmBox(msg, ok, danger) {
  return new Promise((resolve) => {
    const m = openModal(`<h3>Emin misin?</h3><p>${esc(msg)}</p><div class="mfoot"><button class="btn" data-r="0">Vazgeç</button><button class="btn ${danger ? 'danger' : 'pri'}" data-r="1">${esc(ok)}</button></div>`, true);
    m.querySelectorAll('[data-r]').forEach((b) => b.addEventListener('click', () => { closeModal(); resolve(b.dataset.r === '1'); }));
    m.querySelector('[data-r="1"]').focus();
  });
}

/* --- proje */
function openProject(id) {
  const p = S.projects.find((x) => x.id === id);
  const count = S.entries.filter((e) => e.project === id && !e.trashed).length;
  const m = openModal(`<h3>${p ? 'Projeyi düzenle' : 'Yeni proje'}</h3>
    <div class="f"><label>Ad</label><input id="pName" value="${esc(p ? p.name : '')}" placeholder="örn. Müşteri A"></div>
    <div class="mfoot">${p ? `<button class="btn danger left" id="pDel" ${count ? `disabled title="Projede ${count} kayıt var"` : ''}>Projeyi sil</button>` : ''}
      <button class="btn" id="pCancel">Vazgeç</button><button class="btn pri" id="pSave">Kaydet</button></div>`, true);
  const save = async () => {
    try {
      const r = await api('project/save', { id, name: $('pName').value });
      closeModal();
      S.view = { kind: 'project', id: r.id }; S.q = ''; $('q').value = '';
      await load();
    } catch (err) { fail(err); }
  };
  m.querySelector('#pSave').addEventListener('click', save);
  m.querySelector('#pCancel').addEventListener('click', closeModal);
  $('pName').addEventListener('keydown', (ev) => { if (ev.key === 'Enter') save(); });
  m.querySelector('#pDel')?.addEventListener('click', async () => {
    if (!(await confirmBox(`"${p.name}" projesi silinsin mi?`, 'Sil', true))) return;
    try { await api('project/delete', { id }); S.view = { kind: 'all' }; await load(); } catch (err) { fail(err); }
  });
  $('pName').focus();
}

/* --- kayıt düzenleyici */
async function openEditor(id) {
  let src = null;
  try { if (id) src = await api('full', { id }); } catch (err) { return fail(err); }
  const defProject = src ? src.project : S.view.kind === 'project' ? S.view.id : (S.projects.find((p) => p.name === 'Genel') || S.projects[0] || {}).id;
  const ed = {
    type: src ? src.type : (S.type !== 'Tümü' ? S.type : 'USER'),
    env: src ? src.env || '' : '',
    values: {}, secretKeys: new Set(SECRET), extras: [],
  };
  if (src) for (const f of src.fields) { ed.values[f.key] = f.value || ''; if (f.secret) ed.secretKeys.add(f.key); }
  const schemaAll = new Set(Object.values(KINDS).flatMap((k) => k.fields));
  if (src) ed.extras = src.fields.filter((f) => !schemaAll.has(f.key)).map((f) => ({ key: f.key, value: f.value || '', secret: f.secret }));

  const m = openModal(`<h3>${src ? 'Kaydı düzenle' : 'Yeni kayıt'}</h3>
    <div class="f">
      <label>Tür</label><div class="seg" id="eType">${ORDER.map((t) => `<button type="button" data-t="${t}">${KINDS[t].label}</button>`).join('')}</div>
      <label>Proje</label><select id="eProject">${S.projects.map((p) => `<option value="${esc(p.id)}"${p.id === defProject ? ' selected' : ''}>${esc(p.name)}</option>`).join('')}</select>
      <label>Başlık</label><input id="eTitle" value="${esc(src ? src.title : '')}" placeholder="örn. Uygulama sunucusu RDP">
      <label>Ortam</label><div class="seg" id="eEnv"><button type="button" data-e="">Yok</button><button type="button" data-e="canli">Canlı</button><button type="button" data-e="test">Test</button></div>
      <div class="divider"></div>
    </div>
    <div class="f" id="eFields"></div>
    <div id="eExtras"></div>
    <div style="margin:8px 0 4px"><button type="button" class="link" id="eAddField">+ Alan ekle</button></div>
    <div class="f" style="margin-top:8px">
      <label>Not</label><textarea id="eNotes" placeholder="Serbest not">${esc(src ? src.notes : '')}</textarea>
      <label>Etiketler</label><input id="eTags" value="${esc(src ? src.tags.join(', ') : '')}" placeholder="virgülle ayır">
      <label></label><label class="chk"><input type="checkbox" id="eFav"${src && src.fav ? ' checked' : ''}> Favori</label>
    </div>
    <div class="mfoot"><button class="btn" id="eCancel">Vazgeç</button><button class="btn pri" id="eSave">Kaydet</button></div>`);

  const collect = () => {
    m.querySelectorAll('#eFields [data-k]').forEach((i) => { ed.values[i.dataset.k] = i.value; });
    ed.extras = [...m.querySelectorAll('#eExtras .extra')].map((r) => ({ key: r.querySelector('.xk').value, value: r.querySelector('.xv').value, secret: r.querySelector('.xs').checked }));
  };
  const drawFields = () => {
    m.querySelectorAll('#eType button').forEach((b) => b.classList.toggle('on', b.dataset.t === ed.type));
    m.querySelectorAll('#eEnv button').forEach((b) => b.classList.toggle('on', b.dataset.e === ed.env));
    $('eFields').innerHTML = KINDS[ed.type].fields.map((k) => {
      const secret = SECRET.has(k);
      const input = `<input data-k="${esc(k)}" type="${secret ? 'password' : 'text'}" value="${esc(ed.values[k] || '')}" placeholder="${esc(HINT[k] || '')}" spellcheck="false"${k === 'Tür' ? ' list="dbTypes"' : ''}>`;
      if (k === 'Parola') return `<label>${k}</label><div class="inrow">${input}<button type="button" class="ico" data-show>Göster</button><button type="button" class="btn sm" data-gen>Üret</button></div>`;
      if (secret) return `<label>${k}</label><div class="inrow">${input}<button type="button" class="ico" data-show>Göster</button></div>`;
      return `<label>${k}</label>${input}`;
    }).join('') + '<datalist id="dbTypes"><option>PostgreSQL</option><option>SQL Server</option><option>MySQL</option><option>Oracle</option></datalist>';
    $('eExtras').innerHTML = ed.extras.map((x) => extraRow(x)).join('');
  };
  const extraRow = (x) => `<div class="extra"><input class="xk" value="${esc(x.key)}" placeholder="Alan adı"><input class="xv" type="${x.secret ? 'password' : 'text'}" value="${esc(x.value)}" placeholder="Değer" spellcheck="false">
      <label class="chk"><input type="checkbox" class="xs"${x.secret ? ' checked' : ''}> Gizli</label><button type="button" class="ico" data-rm title="Kaldır">✕</button></div>`;

  m.addEventListener('click', (ev) => {
    const b = ev.target.closest('button,input');
    if (!b) return;
    if (b.dataset.t) { collect(); ed.type = b.dataset.t; drawFields(); }
    else if (b.dataset.e !== undefined && b.closest('#eEnv')) { ed.env = b.dataset.e; m.querySelectorAll('#eEnv button').forEach((x) => x.classList.toggle('on', x === b)); }
    else if (b.hasAttribute('data-show')) { const i = b.parentElement.querySelector('input'); i.type = i.type === 'password' ? 'text' : 'password'; b.textContent = i.type === 'password' ? 'Göster' : 'Gizle'; }
    else if (b.hasAttribute('data-gen')) { const i = b.parentElement.querySelector('input'); openGenerator((v) => { i.value = v; i.type = 'text'; }, true); }
    else if (b.hasAttribute('data-rm')) b.closest('.extra').remove();
    else if (b.classList.contains('xs')) b.closest('.extra').querySelector('.xv').type = b.checked ? 'password' : 'text';
    else if (b.id === 'eAddField') { collect(); ed.extras.push({ key: '', value: '', secret: false }); drawFields(); $('eExtras').lastElementChild.querySelector('.xk').focus(); }
    else if (b.id === 'eCancel') closeModal();
    else if (b.id === 'eSave') save();
  });

  const save = async () => {
    collect();
    const fields = [
      ...KINDS[ed.type].fields.map((k) => ({ key: k, value: ed.values[k] || '', secret: SECRET.has(k) })),
      ...ed.extras.filter((x) => x.key.trim() && x.value),
      // tür değişince şemada olmayan eski alanlar kaybolmasın
      ...Object.entries(ed.values).filter(([k, v]) => v && !KINDS[ed.type].fields.includes(k) && !ed.extras.some((x) => x.key === k) && schemaAll.has(k))
        .map(([k, v]) => ({ key: k, value: v, secret: ed.secretKeys.has(k) })),
    ];
    const body = {
      id: src ? src.id : null, project: $('eProject').value, type: ed.type, title: $('eTitle').value, env: ed.env || null,
      fav: $('eFav').checked, tags: $('eTags').value.split(',').map((t) => t.trim()).filter(Boolean), fields, notes: $('eNotes').value,
    };
    try {
      if (!body.project) throw new Error('Önce bir proje oluştur.');
      const r = await api('entry/save', body);
      closeModal();
      toast('Kaydedildi');
      await load(r.id);
    } catch (err) { fail(err); }
  };
  m.addEventListener('keydown', (ev) => { if (ev.key === 'Enter' && ev.ctrlKey) save(); });
  drawFields();
  $('eTitle').focus();
}

/* --- parola üretici */
function openGenerator(use, nested) {
  const st = JSON.parse(localStorage.getItem('kasa.uretici') || '{"length":20,"upper":true,"lower":true,"digits":true,"symbols":true}');
  // düzenleyicinin üstünde açılırsa ayrı katman kullan
  const host = nested ? document.createElement('div') : null;
  let m;
  const html = `<h3>Parola üret</h3><div class="gen-out" id="gOut"></div>
    <div class="f"><label>Uzunluk <b id="gLenV"></b></label><input type="range" id="gLen" min="8" max="64" value="${st.length}">
      <label></label><div class="seg" style="gap:14px">
        <label class="chk"><input type="checkbox" id="gU"${st.upper ? ' checked' : ''}> A-Z</label>
        <label class="chk"><input type="checkbox" id="gL"${st.lower ? ' checked' : ''}> a-z</label>
        <label class="chk"><input type="checkbox" id="gD"${st.digits ? ' checked' : ''}> 0-9</label>
        <label class="chk"><input type="checkbox" id="gS"${st.symbols ? ' checked' : ''}> !@#</label></div></div>
    <div class="mfoot"><button class="btn" id="gNew">Yenile</button><button class="btn" id="gCopy">Kopyala</button>${use ? '<button class="btn pri" id="gUse">Kullan</button>' : '<button class="btn pri" id="gClose">Kapat</button>'}</div>`;
  if (nested) {
    host.className = 'modal-bg';
    host.innerHTML = `<div class="modal narrow">${html}</div>`;
    document.body.appendChild(host);
    m = host.firstElementChild;
  } else m = openModal(html, true);
  const q = (s) => m.querySelector(s);
  const close = () => { if (nested) host.remove(); else closeModal(); };
  const gen = async () => {
    const o = { length: +q('#gLen').value, upper: q('#gU').checked, lower: q('#gL').checked, digits: q('#gD').checked, symbols: q('#gS').checked };
    localStorage.setItem('kasa.uretici', JSON.stringify(o));
    q('#gLenV').textContent = o.length;
    q('#gOut').textContent = (await api('generate', o)).value;
  };
  m.addEventListener('input', gen);
  q('#gNew').addEventListener('click', gen);
  q('#gCopy').addEventListener('click', async () => { try { toast((await api('copy-text', { text: q('#gOut').textContent })).message); } catch (err) { fail(err); } });
  q('#gUse')?.addEventListener('click', () => { use(q('#gOut').textContent); close(); });
  q('#gClose')?.addEventListener('click', close);
  if (nested) host.addEventListener('mousedown', (ev) => { if (ev.target === host) close(); });
  gen();
}

/* --- içe aktarma */
function openImport() {
  const m = openModal(`<h3>Bitwarden'dan içe aktar</h3>
    <ol class="steps">
      <li>Bitwarden'da <b>Araçlar → Kasayı dışa aktar</b>'ı aç.</li>
      <li>Dosya biçimi olarak <b>.json</b> seç (şifreli olanı değil) ve dışa aktar.</li>
      <li>Aşağıdan o dosyayı seç.</li>
    </ol>
    <p>Klasörler proje olur. Adında RDP / SSH / VPN / DB geçen girişler o türe, diğer girişler Hesap'a, notlar / kartlar / kimlikler Not'a girer. Aynı dosyayı tekrar aktarırsan önceden gelenler atlanır.</p>
    <div id="iRes"></div>
    <div class="mfoot"><button class="btn" id="iClose">Kapat</button><button class="btn pri" id="iPick">Dosyayı seç ve aktar</button></div>`);
  m.querySelector('#iClose').addEventListener('click', closeModal);
  m.querySelector('#iPick').addEventListener('click', async () => {
    try {
      const r = await api('import/bitwarden');
      if (r.cancelled) return;
      const kinds = Object.entries(r.byKind).map(([k, n]) => `${KINDS[k].label} ${n}`).join(', ');
      $('iRes').innerHTML = `<div class="res"><b>${r.added} kayıt eklendi</b>${r.skipped ? `, ${r.skipped} atlandı (zaten vardı)` : ''}.<br>
        <span class="muted">${esc(kinds)}${r.projects.length ? ' · Projeler: ' + esc(r.projects.join(', ')) : ''}</span></div>
        <p style="color:var(--red)">Dışa aktarılan dosyada bütün parolaların düz metin olarak duruyor:<br><span class="mono" style="font-size:12px">${esc(r.file)}</span></p>
        <button class="btn danger" id="iShred">Dosyayı güvenli sil</button>`;
      m.querySelector('#iPick').textContent = 'Başka dosya';
      m.querySelector('#iShred').addEventListener('click', async (ev) => {
        try { toast((await api('import/shred')).message); ev.target.disabled = true; ev.target.textContent = 'Silindi'; } catch (err) { fail(err); }
      });
      await load();
    } catch (err) { fail(err); }
  });
}

/* ------------------------------------------------------------------ başlangıç */
showAuth();
