'use strict';
/* KINORA admin panel. Every figure on screen comes from the server API. */
const $ = (s, root = document) => root.querySelector(s);
const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const num = n => Number(n || 0).toLocaleString('pl-PL');
const TOKEN = 'kinora_admin_token';
const token = () => sessionStorage.getItem(TOKEN);
let me = null, view = 'dash';
/* The owner manages everybody, another administrator only ordinary accounts and their own. */
const canManage = x => me.owner || x.id === me.userId || x.role !== 'admin';

/* ---------- formatting ---------- */
function bytes(n) { const u = ['B', 'KB', 'MB', 'GB', 'TB', 'PB']; let i = 0, v = Number(n) || 0; while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; } return v.toLocaleString('pl-PL', { maximumFractionDigits: v < 10 && i ? 1 : 0 }) + ' ' + u[i]; }
function duration(sec) { sec = Math.max(0, Number(sec) || 0); const d = Math.floor(sec / 86400), h = Math.floor(sec % 86400 / 3600), m = Math.floor(sec % 3600 / 60); return d ? `${d} ${d === 1 ? 'dzień' : 'dni'} ${h} h` : h ? `${h} h ${m} min` : `${m} min`; }
/* SQLite CURRENT_TIMESTAMP is UTC without a zone marker. */
function date(v) { if (!v) return null; const s = String(v); const d = new Date(/^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d$/.test(s) ? s.replace(' ', 'T') + 'Z' : s); return isNaN(d) ? null : d; }
function when(v) {
  const d = date(v); if (!d) return 'nigdy';
  const mins = (Date.now() - d) / 60000, time = d.toLocaleTimeString('pl-PL', { hour: '2-digit', minute: '2-digit' });
  if (mins >= -1 && mins < 2) return 'przed chwilą';
  const day = x => new Date(x.getFullYear(), x.getMonth(), x.getDate()).getTime(), diff = Math.round((day(new Date()) - day(d)) / 86400000);
  return diff === 0 ? 'dziś ' + time : diff === 1 ? 'wczoraj ' + time : d.toLocaleDateString('pl-PL', { day: 'numeric', month: 'short', year: d.getFullYear() === new Date().getFullYear() ? undefined : 'numeric' }) + ' ' + time;
}
function plural(n, one, few, many) { const a = Math.abs(n) % 100, b = a % 10; return `${num(n)} ${n === 1 ? one : b >= 2 && b <= 4 && (a < 12 || a > 14) ? few : many}`; }
const items = n => plural(n, 'pozycja', 'pozycje', 'pozycji');
const episode = m => m.seasonNumber != null && m.episodeNumber != null ? `S${String(m.seasonNumber).padStart(2, '0')}E${String(m.episodeNumber).padStart(2, '0')}` : '';
const empty = t => `<p class="empty">${esc(t)}</p>`;
const icon = (d, size = 20) => `<svg class="ic" width="${size}" height="${size}" viewBox="0 0 24 24" aria-hidden="true"><path d="${d}"/></svg>`;

/* ---------- API ---------- */
async function api(url, opts = {}) {
  const headers = { ...(opts.raw ? { 'Content-Type': 'application/octet-stream' } : opts.body ? { 'Content-Type': 'application/json' } : {}), ...(token() ? { Authorization: 'Bearer ' + token() } : {}) };
  let r;
  try { r = await fetch('/api/v1' + url, { ...opts, headers, body: opts.raw || (opts.body ? JSON.stringify(opts.body) : undefined) }); }
  catch { throw Error('Brak połączenia z serwerem.'); }
  const data = await r.json().catch(() => ({}));
  if (r.status === 401 && me) { me = null; sessionStorage.removeItem(TOKEN); showLogin('Sesja wygasła. Zaloguj się ponownie.'); }
  if (!r.ok) throw Error(data.error || data.detail || data.message || (r.status === 401 ? 'Wymagane logowanie.' : 'Błąd serwera (' + r.status + ').'));
  return data;
}
const post = (url, body) => api(url, { method: 'POST', body });
const del = url => api(url, { method: 'DELETE' });

/* ---------- messages ---------- */
let noticeTimer;
function notice(text, bad = false) {
  const n = $('#notice'); n.textContent = text; n.classList.toggle('bad', bad); n.hidden = !text;
  clearTimeout(noticeTimer); if (text && !bad) noticeTimer = setTimeout(() => { n.hidden = true; }, 7000);
}
let askDone = null;
function ask(text, yes) {
  askDone?.(false);
  const back = document.activeElement;
  $('#askText').textContent = text; $('#askYes').textContent = yes; $('#ask').hidden = false; $('#askNo').focus();
  return new Promise(res => { askDone = v => { askDone = null; $('#ask').hidden = true; back?.focus?.({ preventScroll: true }); res(v); }; });
}
$('#askYes').onclick = () => askDone?.(true);
$('#askNo').onclick = () => askDone?.(false);
$('#ask').onkeydown = e => { if (e.key === 'Escape') askDone?.(false); };

/* Runs an action from a button: blocks double clicks and reports the result. */
async function run(btn, fn, okText) {
  if (btn) btn.disabled = true;
  try { const r = await fn(); if (okText) notice(typeof okText === 'function' ? okText(r) : okText); return r; }
  catch (e) { notice(e.message, true); }
  finally { if (btn) btn.disabled = false; }
}
/* Delegated clicks: <button data-act="name" data-id="…"> inside a container. */
function actions(sel, map) { $(sel).addEventListener('click', e => { const b = e.target.closest('[data-act]'); if (b && !b.disabled) map[b.dataset.act]?.(b.dataset, b); }); }

/* Segmented choice made of pills. */
function choices(sel, options, value, onPick) {
  const host = $(sel);
  const api = { get value() { return value; }, set value(v) { value = v; draw(); }, labels(o) { options = o; draw(); } };
  function draw() { host.innerHTML = options.map(([v, l]) => `<button type="button" class="pill" data-v="${esc(v)}" aria-pressed="${v === value}">${esc(l)}</button>`).join(''); }
  host.addEventListener('click', e => { const b = e.target.closest('[data-v]'); if (!b) return; value = b.dataset.v; draw(); $(`[data-v="${CSS.escape(value)}"]`, host)?.focus(); onPick?.(value); });
  draw(); return api;
}
function pager(sel, page, total, go, top) {
  const h = $(sel); if (total <= 1) { h.innerHTML = ''; return; }
  h.innerHTML = `<button class="pill" ${page <= 1 ? 'disabled' : ''}>Poprzednia</button><span>${num(page)} z ${num(total)}</span><button class="pill" ${page >= total ? 'disabled' : ''}>Następna</button>`;
  const [p, n] = h.querySelectorAll('button'); const move = to => { go(to); if (top) $(top).scrollIntoView({ block: 'start' }); else scrollTo({ top: 0 }); };
  p.onclick = () => move(page - 1); n.onclick = () => move(page + 1);
}

/* ---------- navigation ---------- */
const ICON = {
  dash: 'M4 11l8-7 8 7v9h-5v-6H9v6H4z', general: 'M12 9a3 3 0 1 0 0 6 3 3 0 0 0 0-6zM12 2v3M12 19v3M2 12h3M19 12h3M5 5l2 2M17 17l2 2M5 19l2-2M17 7l2-2',
  users: 'M12 11a4 4 0 1 0 0-8 4 4 0 0 0 0 8zM4 21c0-4 4-6 8-6s8 2 8 6', devices: 'M3 5h18v12H3zM8 21h8', monitor: 'M3 13h4l3-8 4 14 3-6h4',
  libs: 'M4 5h16v14H4zM10 9l5 3-5 3z', requests: 'M4 5h16v11H9l-5 4zM12 8v5M9.500 10.500h5', media: 'M3 5h18v14H3zM8 5v14M16 5v14M3 12h18', fix: 'M4 20l1-4L16 5l3 3L8 19zM13 8l3 3', trick: 'M3 8h18v8H3zM9 8v8M15 8v8', codecs: 'M7 7h10v10H7zM10 3v4M14 3v4M10 17v4M14 17v4M3 10h4M3 14h4M17 10h4M17 14h4',
  convert: 'M3 4h18v11H3zM12 9v11M8 16l4 4 4-4',
  plugins: 'M9 3v5M15 3v5M6 8h12v3a6 6 0 0 1-12 0zM12 17v4',
  tasks: 'M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18zM12 7v5l3 2', keys: 'M8 15a4 4 0 1 1 3-7l10 0v4h-3v3h-3v-3h-4a4 4 0 0 1-3 3z', updates: 'M12 20V9M7 13l5-5 5 5M5 4h14',
  log: 'M5 6h14M5 12h14M5 18h9', settings: 'M12 3a9 9 0 1 0 0 18c2 0 2-2 1-3s0-3 2-3h4c2 0 2-3 2-3 0-5-4-9-9-9zM7 11h1M10 7h1M15 7h1',
  scan: 'M20 12a8 8 0 1 1-3-6M20 3v5h-5', backup: 'M12 4v11M7 11l5 5 5-5M5 20h14', power: 'M12 3v8M7 6a8 8 0 1 0 10 0', folder: 'M3 6h7l2 3h9v10H3z'
};
const TITLE = { plugin: 'Plugin', dash: 'Pulpit', general: 'Ogólne', users: 'Użytkownicy', devices: 'Urządzenia', monitor: 'Monitoring', libs: 'Biblioteki', media: 'Multimedia', requests: 'Prośby o filmy', fix: 'Do poprawy', trick: 'Miniatury', convert: 'Przerabianie 4K', codecs: 'Kodeki / Transkodowanie', tasks: 'Zadania', plugins: 'Pluginy', keys: 'Klucze API', updates: 'Aktualizacje', log: 'Dziennik', settings: 'Wygląd i kopia' };
const GROUPS = [['SERWER', ['dash', 'general', 'users', 'devices', 'monitor']], ['MEDIA', ['libs', 'media', 'requests', 'fix', 'trick', 'convert', 'codecs']], ['SYSTEM', ['tasks', 'plugins', 'keys', 'updates', 'log', 'settings']]];
$('#rail').innerHTML = GROUPS.map(([g, ids]) => `<div><h2>${g}</h2>${ids.map(id => `<a href="#${id}"${id === 'updates' ? ' class="host-only owner-only"' : ''}>${icon(ICON[id])}<span>${TITLE[id]}</span></a>`).join('')}</div>`).join('');
const LOAD = {}; let pageId = '', pageTimer;
function openView() {
  if (!me) return;
  const [name, id] = location.hash.slice(1).split(':'); const changed = view !== name || pageId !== (id || ''); view = TITLE[name] ? name : 'dash'; pageId = id || ''; clearTimeout(pageTimer);
  document.querySelectorAll('.page').forEach(p => { p.hidden = p.id !== view; });
  document.querySelectorAll('#rail a').forEach(a => a.setAttribute('aria-current', a.hash === '#' + view + (pageId && ':' + pageId) ? 'page' : 'false'));
  document.title = TITLE[view] + ' – Kinora'; openSub();
  $('#rail').classList.remove('open'); $('#railToggle').setAttribute('aria-expanded', 'false');
  if (changed) { notice(''); askDone?.(false); scrollTo({ top: 0 }); }
  load();
}
async function load(quiet) { if (!me) return; try { await LOAD[view]?.(); } catch (e) { if (!quiet && me) notice(e.message, true); } }
addEventListener('hashchange', openView);
$('#railToggle').onclick = e => e.currentTarget.setAttribute('aria-expanded', String($('#rail').classList.toggle('open')));
document.addEventListener('click', e => { const a = $('.account'); if (a.open && !a.contains(e.target)) a.open = false; if (e.target.matches('[data-close]')) e.target.closest('dialog').close(); else if (e.target.matches('dialog')) e.target.close(); });
/* Live pages refresh themselves while visible. */
setInterval(() => { if (me && !document.hidden && ['dash', 'monitor', 'tasks', 'libs', 'trick', 'convert', 'codecs'].includes(view)) load(true); }, 5000);

/* ---------- access ---------- */
function showLogin(info) { document.querySelectorAll('dialog[open]').forEach(d => d.close()); $('#app').hidden = true; $('#setup').hidden = true; $('#mine').hidden = true; $('#gate').hidden = false; if (info) $('#gateInfo').textContent = info; $('#gateUser').focus(); }
$('#loginForm').onsubmit = async e => {
  e.preventDefault(); const b = $('#loginForm button'); b.disabled = true; $('#gateError').textContent = '';
  try {
    const r = await fetch('/api/v1/auth/login', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ username: $('#gateUser').value.trim(), password: $('#gatePass').value }) }).catch(() => { throw Error('Brak połączenia z serwerem.'); });
    const d = await r.json().catch(() => ({}));
    if (!r.ok) throw Error(r.status === 401 ? 'Nieprawidłowy login lub hasło.' : d.error || 'Logowanie nie powiodło się.');
    sessionStorage.setItem(TOKEN, d.accessToken); $('#gatePass').value = ''; await start();
  } catch (x) { $('#gateError').textContent = x.message; } finally { b.disabled = false; }
};
$('#logout').onclick = async () => { try { await post('/auth/logout'); } catch { } me = null; sessionStorage.removeItem(TOKEN); showLogin('Wylogowano.'); };
/* An ordinary account sees only this page: signing in its own devices with a code. */
let myFound = null;
function myReset(text = '') { myFound = null; $('#mySend').textContent = 'Dalej'; $('#myMsg').textContent = text; }
function showMine(who) { $('#gate').hidden = $('#setup').hidden = $('#app').hidden = true; $('#mine').hidden = false; $('#myName').textContent = who.displayName || who.username; $('#myCode').value = ''; myReset(); $('#myCode').focus(); }
$('#myOut').onclick = async () => { try { await post('/auth/logout'); } catch { } sessionStorage.removeItem(TOKEN); showLogin('Wylogowano.'); };
$('#myCode').oninput = () => { if (myFound) myReset(); };
$('#myForm').onsubmit = async e => {
  e.preventDefault(); const b = $('#mySend'), code = $('#myCode').value; b.disabled = true;
  try {
    if (myFound !== code) { const q = await post('/me/quick-connect/lookup', { code }); myFound = code; b.textContent = 'Zaloguj to urządzenie'; $('#myMsg').textContent = `${q.app} na urządzeniu ${q.device}. Czy to Twoje urządzenie?`; }
    else { await post('/me/quick-connect/approve', { code }); $('#myCode').value = ''; myReset('Gotowe. Urządzenie zaloguje się w ciągu kilku sekund.'); }
  } catch (x) { myReset(x.message); } finally { b.disabled = false; }
};
async function start() {
  const setup = await fetch('/api/v1/setup/status').then(r => r.json()).catch(() => null);
  if (setup && !setup.completed) { $('#setup').hidden = false; setupInit(setup); return; }
  if (!token()) return showLogin();
  try { const who = await api('/me'); if (who.role !== 'admin') return showMine(who); me = await api('/admin/me'); } catch { sessionStorage.removeItem(TOKEN); return showLogin(); }
  $('#gate').hidden = true; $('#setup').hidden = true; $('#app').hidden = false; document.documentElement.classList.toggle('not-owner', !me.owner);
  $('#avatar').textContent = (me.displayName || me.username).charAt(0).toUpperCase(); $('#accountName').textContent = me.displayName || me.username;
  openView(); if (view !== 'plugins') api('/admin/plugins').then(d => { plugs = d.items; pageLinks(); }).catch(() => {}); status(); if (view !== 'requests') loadRequests().catch(() => {});
}
async function status() {
  if (!me) return; const o = $('#online');
  try { const r = await fetch('/api/v1/server/status'); if (!r.ok) throw 0; const s = await r.json(); o.textContent = `● ${s.name} działa`; o.classList.remove('off'); document.documentElement.classList.toggle('in-container', !!s.container); return s; }
  catch { o.textContent = '● Brak połączenia'; o.classList.add('off'); }
}
setInterval(status, 15000);

/* ---------- dashboard ---------- */
let heroIndex = 0, live = [];
const QUICK = [['Skanuj', 'scan', b => scanAll(b)], ['Metadane', 'fix', () => { location.hash = 'fix'; }], ['Miniatury', 'trick', () => { location.hash = 'trick'; }], ['Kopia', 'backup', b => makeBackup(b)], ['Ustawienia', 'general', () => { location.hash = 'general'; }], ['Restart', 'power', () => power('restart')]];
$('#quick').innerHTML = QUICK.map(([l, i]) => `<button>${icon(ICON[i], 26)}<span>${l}</span></button>`).join('');
$('#quick').querySelectorAll('button').forEach((b, i) => { b.onclick = () => QUICK[i][2](b); });
const percent = s => s.durationSeconds > 0 ? Math.min(100, Math.round(s.positionSeconds / s.durationSeconds * 100)) : 0;
const mode = s => ({ direct: 'Oryginał', directplay: 'Oryginał', 'direct play': 'Oryginał', transcode: 'Transkodowanie' }[String(s.transcodeMode || '').toLowerCase()] || s.transcodeMode || 'Oryginał');
const clock = sec => { const m = Math.floor(Math.max(0, sec || 0) / 60); return `${Math.floor(m / 60)}:${String(m % 60).padStart(2, '0')}`; };
/* 0:24 z 1:50 h · 22% */
const progress = s => s.durationSeconds > 0 ? `${clock(Math.min(s.positionSeconds, s.durationSeconds))} z ${clock(s.durationSeconds)} h · ${percent(s)}%` : `${clock(s.positionSeconds)} h`;
const setHtml = (el, h) => { if (el._html !== h) { el.innerHTML = h; el._html = h; } };
function drawHero() {
  const s = live.length ? live[heroIndex % live.length] : null;
  const title = s ? s.title : 'Cisza na sali';
  const body = s
    ? `<span class="tag">TERAZ ODTWARZANE</span><h1 class="big ${title.length > 18 ? 'long' : ''}">${esc(title)}</h1><p>${esc(s.username)} · ${esc(s.deviceName)} · ${progress(s)}</p><div class="chips">${[s.videoCodec, mode(s), s.audioCodec].filter(Boolean).map(x => `<span>${esc(x)}</span>`).join('')}</div><div class="row"><button class="pill main" data-act="stop" data-id="${esc(s.id)}">■ Zakończ sesję</button><button class="pill" data-act="details" data-id="${s.mediaId}">Szczegóły</button>${live.length > 1 ? '<button class="pill" data-act="next" aria-label="Następna sesja">›</button>' : ''}</div>`
    : `<h1 class="big">${title}</h1><p>Nikt teraz niczego nie ogląda.</p><div class="row"><a class="pill main" href="#media">Przeglądaj multimedia</a><a class="pill" href="#users">Historia oglądania</a></div>`;
  setHtml($('#hero'), `<img src="${esc(s?.backdrop || '/assets/panel-hero.jpg')}" alt="" class="${s?.backdrop ? 'wide' : ''}"><div class="shade"></div><svg class="wave" width="100%" height="130" viewBox="0 0 1200 130" preserveAspectRatio="none" aria-hidden="true"><path d="M0 45C220 140 520 120 760 95S1080 60 1200 15" fill="none" stroke="var(--a)" stroke-width="14" opacity=".25"/><path d="M0 45C220 140 520 120 760 95S1080 60 1200 15" fill="none" stroke="var(--l)" stroke-width="2.5"/></svg><div class="hero-body">${body}</div>`);
}
actions('#hero', {
  next: () => { heroIndex++; drawHero(); }, details: d => openDetails(d.id),
  stop: async (d, b) => { if (await ask('Zakończyć tę sesję odtwarzania na serwerze?', 'Zakończ sesję')) { await run(b, () => post(`/admin/sessions/${d.id}/stop`), 'Sesja zakończona.'); load(true); } }
});
/* Drop pseudo file systems and bind mounts of the same volume. */
function realDisks(list) { const seen = new Set(); return (list || []).filter(d => { const m = d.mount.replace(/(.)\/$/, '$1'); if (d.totalBytes < 1e9 || /^\/(proc|sys|dev|run|boot|snap|tmp)(\/|$)|docker|containerd/.test(m)) return false; const k = d.totalBytes + ':' + d.freeBytes; if (seen.has(k)) return false; seen.add(k); return true; }); }
function scanCards(scans) { return scans.map(j => `<div class="card pad stack"><div class="row between"><strong>Skanowanie: ${esc(j.libraryName)}</strong><span class="accent">${num(j.found)} plików · metadane ${num(j.metadataFound)}</span></div><div class="bar busy"><i></i></div><code class="muted">${esc(j.currentPath || 'Czeka na rozpoczęcie')}</code></div>`).join(''); }
LOAD.dash = async () => {
  $('#fAddr').textContent = location.origin;
  const [st, act, met, sc, rec] = await Promise.all([api('/server/status'), api('/admin/activity/live'), api('/admin/system/metrics'), api('/scans/active'), api('/media?page=1&pageSize=60&sort=recent&type=all')]);
  $('#fName').textContent = `${st.name} · ${st.version}`; $('#fMedia').textContent = items(st.mediaItems); $('#fUp').textContent = duration(met.uptimeSeconds);
  const d = realDisks(met.disks), total = d.reduce((a, x) => a + x.totalBytes, 0), used = d.reduce((a, x) => a + x.usedBytes, 0); $('#fDisk').textContent = `${bytes(used)} z ${bytes(total)}`;
  live = act.sessions || []; drawHero(); setHtml($('#dashScans'), scanCards(sc.scans || []));
  setHtml($('#sessions'), live.map(s => `<div class="session">${s.backdrop || s.poster ? `<img src="${esc(s.backdrop || s.poster)}" alt="">` : ''}<div><strong>${esc(s.title)}</strong><span class="small">${esc(s.username)} · ${esc(s.deviceName)} · ${s.state === 'paused' ? 'Pauza' : esc(mode(s))}</span><div class="bar" role="img" aria-label="Obejrzano ${percent(s)} procent"><i style="width:${percent(s)}%"></i></div><span class="small time">${progress(s)}</span></div></div>`).join('') || '<p class="card empty">Nikt teraz niczego nie ogląda.</p>');
  const seen = new Set(), list = (rec.items || []).filter(m => { const k = m.mediaType === 'movie' ? 'm' + m.id : 's' + m.title; if (seen.has(k)) return false; seen.add(k); return true; }).slice(0, 14);
  setHtml($('#recent'), list.map(m => posterCard(m, false)).join('') || '<p class="card empty">Dodaj bibliotekę i uruchom skanowanie, a nowe tytuły pojawią się tutaj.</p>');
};
$('#recent').onclick = e => { const b = e.target.closest('[data-media]'); if (b) openDetails(b.dataset.media); };
async function scanAll(btn) {
  await run(btn, () => post('/libraries/scan-all'), r => r.started ? `Rozpoczęto skanowanie: ${plural(r.started, 'biblioteka', 'biblioteki', 'bibliotek')}.` : 'Nie ma czego skanować. Dodaj bibliotekę z folderem.');
  load(true);
}
$('#scanAll').onclick = e => scanAll(e.currentTarget);
async function power(action) {
  const n = live.length, playing = n ? ` Przerwie to trwające odtwarzanie (${n}).` : '';
  const ok = action === 'restart' ? await ask(`Uruchomić serwer ponownie?${playing}`, 'Uruchom ponownie') : await ask(`Po wyłączeniu nie włączysz serwera z panelu.${playing} Kontynuować?`, 'Wyłącz');
  if (!ok) return;
  if (!await run(null, () => post('/admin/server/' + action))) return;
  if (action === 'shutdown') { notice('Serwer się wyłącza. Uruchom go ponownie z terminala.'); return; }
  notice('Serwer uruchamia się ponownie…');
  await new Promise(r => setTimeout(r, 2500));
  for (let i = 0; i < 30; i++) { try { if ((await fetch('/health', { cache: 'no-store' })).ok) { notice('Serwer znów działa.'); status(); load(true); return; } } catch { } await new Promise(r => setTimeout(r, 1000)); }
  notice('Serwer nie odpowiedział w ciągu 30 sekund. Sprawdź go w terminalu.', true);
}
$('#shutdown').onclick = () => power('shutdown');

/* ---------- general ---------- */
const lang = choices('#gLang', [['pl-PL', 'Polski'], ['en-US', 'English'], ['de-DE', 'Deutsch'], ['cs-CZ', 'Čeština']], 'pl-PL');
LOAD.general = async () => {
  const s = await api('/settings'); $('#gName').value = s.serverName; $('#gVersion').textContent = s.version; $('#gData').textContent = s.dataDirectory; $('#gListen').textContent = s.listen; lang.value = s.metadataLanguage;
  $('#gTmdbState').textContent = s.tmdbApiKeyConfigured ? 'Klucz jest zapisany.' : 'Brak klucza. Bez niego nie pobierzesz plakatów ani opisów.';
  await loadOnline(); showProxies(await api('/settings/proxies'));
};
$('#generalForm').onsubmit = async e => {
  e.preventDefault(); const key = $('#gTmdb').value.trim();
  if (await run(e.submitter, () => api('/settings', { method: 'PUT', body: { serverName: $('#gName').value, metadataLanguage: lang.value, tmdbApiKey: key || null } }), 'Zapisano ustawienia.')) { $('#gTmdb').value = ''; load(); status(); }
};
async function loadOnline() {
  const o = await api('/admin/subtitles/settings'); $('#osUser').value = o.username;
  $('#osState').textContent = (o.configured ? 'Klucz jest zapisany.' : 'Brak klucza.') + (o.remaining == null ? '' : ` Zostało dziś pobrań: ${num(o.remaining)}.`);
}
$('#osForm').onsubmit = async e => {
  e.preventDefault(); await run(e.submitter, () => post('/admin/subtitles/settings', { apiKey: $('#osKey').value.trim() || null, username: $('#osUser').value.trim(), password: $('#osPass').value || null }), 'Zapisano. Połączenie z OpenSubtitles działa.');
  $('#osKey').value = $('#osPass').value = ''; run(null, loadOnline);
};
function showProxies(p) {
  $('#pxList').value = p.addresses.join(', ');
  $('#pxSeen').innerHTML = p.seen.map(s => `<div class="line"><span>${esc(s.address)}<small class="muted">${s.host ? `Domena: ${esc(s.host)}. ` : ''}Podał adres: ${esc(s.forwarded)}</small></span>${s.trusted ? '<strong>Zaufany</strong>' : `<button class="pill" type="button" data-trust="${esc(s.address)}">Dodaj</button>`}</div>`).join('')
    || '<p class="muted">Nie widać jeszcze żadnego pośrednika. Otwórz KINORĘ przez swoją domenę, a potem odśwież tę stronę.</p>';
}
const saveProxies = (btn, list) => run(btn, async () => showProxies(await api('/settings/proxies', { method: 'PUT', body: { addresses: list.split(/[\s,;]+/) } })), 'Zapisano. Nowe logowania będą miały prawdziwy adres.');
$('#proxyForm').onsubmit = e => { e.preventDefault(); saveProxies(e.submitter, $('#pxList').value); };
$('#pxSeen').onclick = e => { const b = e.target.closest('[data-trust]'); if (b) saveProxies(b, $('#pxList').value + ' ' + b.dataset.trust); };
$('#tmdbTest').onclick = e => run(e.currentTarget, () => post('/metadata/tmdb/test'), 'Połączenie z TMDB działa.');

/* ---------- users ---------- */
const FACE = ['#2a8c86', '#2f80ed', '#b86b77', '#8a5a0a']; let histUser = null, histPage = 1, histSeq = 0;
const TOOLS = { hist: 'M12 4a8 8 0 1 1-7.4 5M4 4v5h5M12 8v4l3 2', edit: ICON.fix, remove: 'M5 7h14M10 7V4h4v3M7 7l1 13h8l1-13M10 11v5M14 11v5', access: 'M4 5h16v14H4zM10 9l5 3-5 3z', block: 'M7 11V8a5 5 0 0 1 10 0v3M5 11h14v9H5z', open: 'M7 11V8a5 5 0 0 1 9.6-2M5 11h14v9H5z' };
const tool = (act, x, label, look = act) => `<button class="tool" data-act="${act}" data-id="${x.id}" data-name="${esc(x.displayName)}" data-login="${esc(x.username)}" data-role="${x.role}" data-watched="${x.watchCount}" data-on="${x.enabled ? '' : '1'}" data-tip="${label}" aria-label="${label}: ${esc(x.displayName)}">${icon(TOOLS[look])}</button>`;
LOAD.users = async () => {
  const [u] = await Promise.all([api('/admin/users'), loadHistory()]);
  $('#userCards').innerHTML = u.users.map((x, i) => `<div class="card user"><div class="face" style="background:${FACE[i % 4]}" aria-hidden="true">${esc((x.displayName || x.username).charAt(0).toUpperCase())}</div><h3>${esc(x.displayName)}</h3><div class="muted small">${x.owner ? 'Właściciel' : x.role === 'admin' ? 'Administrator' : 'Domownik'} · ${x.activeSessions ? 'ogląda teraz' : esc(when(x.lastLoginUtc))}</div><strong class="${x.enabled ? 'accent' : 'warn'}">${x.enabled ? 'Aktywny' : 'Zablokowany'}</strong>${x.passwordPending ? '<div class="muted small">Hasło ze starego serwera, czeka na pierwsze logowanie</div>' : ''}<div class="tools">${tool('hist', x, 'Historia')}${canManage(x) ? tool('edit', x, 'Edytuj') : ''}${x.role === 'admin' ? '' : tool('access', x, 'Biblioteki')}${x.id === me.userId || !canManage(x) ? '' : tool('toggle', x, x.enabled ? 'Zablokuj' : 'Odblokuj', x.enabled ? 'block' : 'open')}${x.id === me.userId || !canManage(x) ? '' : tool('remove', x, 'Usuń')}</div></div>`).join('');
};
async function loadHistory() {
  const seq = ++histSeq, h = await api(`/admin/activity/history?limit=15&page=${histPage}` + (histUser ? '&userId=' + histUser.id : ''));
  if (seq !== histSeq) return; // a later click already asked for something else
  histPage = h.page; pager('#histPager', h.page, h.totalPages, p => { histPage = p; run(null, loadHistory); }, '#histTitle');
  $('#histTitle').textContent = histUser ? 'Oglądane: ' + histUser.name : 'Ostatnio oglądane'; $('#histAll').hidden = !histUser;
  $('#history').innerHTML = h.items.map(x => `<tr><th scope="row">${esc(x.title)}${x.year ? ` (${x.year})` : ''}</th><td>${esc(x.username)}</td><td>${esc(x.deviceName)}</td><td>${esc(when(x.endedUtc))}</td><td>${x.completed ? 'Do końca' : x.durationSeconds ? Math.min(100, Math.round(x.watchedSeconds / x.durationSeconds * 100)) + '%' : Math.round(x.watchedSeconds / 60) + ' min'}</td></tr>`).join('') || '<tr><td colspan="5" class="muted">Historia jest pusta. Wypełnią ją aplikacje, które zgłaszają odtwarzanie.</td></tr>';
}
let accessId = null;
async function openAccess(d, b) {
  const a = await run(b, () => api(`/admin/users/${d.id}/libraries`)); if (!a) return; accessId = d.id;
  $('#acTitle').textContent = 'Co widzi ' + d.name; $('#acMsg').textContent = ''; $('#acAll').checked = a.all;
  $('#acList').innerHTML = a.libraries.map(l => `<label class="line"><span>${esc(l.name)}</span><input type="checkbox" value="${l.id}" ${l.allowed ? 'checked' : ''}></label>`).join('') || '<p class="muted">Nie ma jeszcze żadnej biblioteki.</p>';
  $('#acList').hidden = a.all; $('#access').showModal();
}
$('#acAll').onchange = e => { $('#acList').hidden = e.target.checked; };
$('#acForm').onsubmit = async e => {
  e.preventDefault(); e.submitter.disabled = true;
  try { await api(`/admin/users/${accessId}/libraries`, { method: 'PUT', body: { all: $('#acAll').checked, libraries: [...document.querySelectorAll('#acList input:checked')].map(i => +i.value) } }); $('#access').close(); notice('Zapisano dostęp do bibliotek.'); }
  catch (x) { $('#acMsg').textContent = x.message; } finally { e.submitter.disabled = false; }
};
let editing = null, editRole = '';
const RANK = 'Administrator zarządza całym serwerem: kontami domowników, bibliotekami i usuwaniem filmów z dysku.';
const rankReady = () => { $('#pwSend').textContent = 'Zapisz'; $('#pwMsg').textContent = ''; };
$('#pwRole').onchange = rankReady;
$('#pwForm').onsubmit = async e => {
  e.preventDefault(); const b = $('#pwSend'), role = $('#pwRole').value;
  if (role === 'admin' && editRole !== 'admin' && b.textContent === 'Zapisz') { b.textContent = 'Nadaj rangę'; $('#pwMsg').textContent = RANK; return; }
  b.disabled = true;
  try { await api('/admin/users/' + editing, { method: 'PUT', body: { displayName: $('#pwName').value, username: $('#pwLogin').value, password: $('#pwNew').value, ...(role === editRole ? {} : { role }) } }); $('#password').close(); notice(role === editRole ? 'Zapisano zmiany konta.' : role === 'admin' ? 'Nadano rangę administratora. Ta osoba musi zalogować się ponownie na stronie serwera.' : 'Odebrano rangę administratora.'); load(true); }
  catch (x) { $('#pwMsg').textContent = x.message; } finally { b.disabled = false; }
};
actions('#userCards', {
  edit: d => { editing = d.id; editRole = $('#pwRole').value = d.role; $('#pwRank').hidden = !me.owner || +d.id === me.userId; rankReady(); $('#pwName').value = d.name; $('#pwLogin').value = d.login; $('#pwNew').value = $('#pwMsg').textContent = ''; $('#password').showModal(); },
  remove: async (d, b) => { if (!await ask(`Usunąć konto „${d.name}” na stałe? Zniknie jego historia (${num(+d.watched)}), ulubione i miejsca, w których przerwano. Filmy zostaną.`, 'Usuń konto')) return; if (histUser?.id === d.id) histUser = null, histPage = 1; await run(b, () => del('/admin/users/' + d.id), `Usunięto konto ${d.name}.`); load(true); },
  access: openAccess,
  hist: d => { histUser = { id: d.id, name: d.name }; histPage = 1; run(null, loadHistory); $('#histTitle').scrollIntoView({ block: 'center' }); },
  toggle: async (d, b) => { await run(b, () => api(`/admin/users/${d.id}/enabled`, { method: 'PUT', body: { enabled: !!d.on } }), d.on ? 'Konto odblokowane.' : 'Konto zablokowane.'); load(true); }
});
$('#histAll').onclick = () => { histUser = null; histPage = 1; run(null, loadHistory); };
$('#userForm').onsubmit = async e => { e.preventDefault(); const name = $('#uDisplay').value.trim(), role = me.owner ? $('#uRole').value : 'user'; if (role === 'admin' && !await ask(`Dodać ${name} jako administratora? ${RANK}`, 'Dodaj administratora')) return; if (await run(e.submitter, () => post('/admin/users', { username: $('#uName').value.trim(), displayName: name, password: $('#uPass').value, role }), `Dodano profil ${name}.`)) { e.target.reset(); load(true); } };

/* ---------- devices ---------- */
function agent(label) {
  const [ip, ua = ''] = label.split(' · '); if (!ua) return [ip, 'Nieznana aplikacja']; if (!ua.startsWith('Mozilla/')) return [ip, ua];
  const br = /Edg\//.test(ua) ? 'Edge' : /OPR\//.test(ua) ? 'Opera' : /Firefox\//.test(ua) ? 'Firefox' : /Chrome\//.test(ua) ? 'Chrome' : /Safari\//.test(ua) ? 'Safari' : ua.split(/[ (]/)[0];
  const os = /Tizen/.test(ua) ? 'Samsung TV' : /Web0S|webOS/i.test(ua) ? 'LG TV' : /Android/.test(ua) ? 'Android' : /iPhone|iPad/.test(ua) ? 'iOS' : /Windows/.test(ua) ? 'Windows' : /Mac OS/.test(ua) ? 'macOS' : /Linux/.test(ua) ? 'Linux' : '';
  return [ip, os ? `${br} · ${os}` : br];
}
const LOGINS = 15; let loginPage = 1;
LOAD.devices = async () => {
  const [d, u] = await Promise.all([api('/admin/devices'), api('/admin/users')]);
  if (document.activeElement !== $('#quickUser')) { const old = $('#quickUser').value || String(me.userId); $('#quickUser').innerHTML = u.users.filter(x => x.enabled && canManage(x)).map(x => `<option value="${x.id}">${esc(x.displayName)}</option>`).join(''); $('#quickUser').value = old; }
  const locked = new Set(u.users.filter(x => !canManage(x)).map(x => x.username));
  const pages = Math.max(1, Math.ceil(d.logins.length / LOGINS)); loginPage = Math.min(loginPage, pages);
  $('#logins').innerHTML = d.logins.slice((loginPage - 1) * LOGINS, loginPage * LOGINS).map(x => { const [ip, app] = agent(x.label); return `<tr><th scope="row">${esc(app)}</th><td>${esc(ip)}</td><td>${esc(x.displayName)}</td><td>${esc(when(x.createdUtc))}</td><td>${x.lastUsedUtc && Date.now() - date(x.lastUsedUtc) < 6e5 ? '<span class="accent">teraz</span>' : x.lastUsedUtc ? esc(when(x.lastUsedUtc)) : '<span class="muted">brak danych</span>'}</td><td>${x.current ? '<span class="accent">To urządzenie</span>' : locked.has(x.username) ? '' : `<button class="pill" data-act="out" data-id="${x.id}">Wyloguj</button>`}</td></tr>`; }).join('') || '<tr><td colspan="6" class="muted">Nikt nie jest zalogowany.</td></tr>';
  $('#loginsTitle').textContent = `Zalogowane (${num(d.logins.length)})`; pager('#loginsPager', loginPage, pages, p => { loginPage = p; load(); }, '#loginsTitle');
  $('#players').innerHTML = d.players.map(x => `<tr><th scope="row">${esc(x.deviceName)}</th><td>${esc([x.clientName || x.platform, x.appVersion].filter(Boolean).join(' '))}</td><td>${esc(x.user)}</td><td>${esc(when(x.lastSeenUtc))}</td><td>${num(x.sessions)}</td></tr>`).join('') || '<tr><td colspan="5" class="muted">Żadna aplikacja nie zgłosiła jeszcze odtwarzania.</td></tr>';
};
$('#quickForm').onsubmit = async e => {
  e.preventDefault(); const code = $('#quickCode').value, user = $('#quickUser'), q = await run(e.submitter, () => post('/admin/quick-connect/lookup', { code })); if (!q) return;
  if (!await ask(`Zalogować ${q.app} (${q.device}), adres ${q.address}, na konto ${user.selectedOptions[0].text}? Zgódź się tylko, jeśli to Twoje urządzenie.`, 'Zaloguj')) return;
  if (await run(e.submitter, () => post('/admin/quick-connect/approve', { code, userId: +user.value }), 'Gotowe. Urządzenie zaloguje się w ciągu kilku sekund.')) e.target.reset();
};
actions('#logins', { out: async (d, b) => { await run(b, () => del('/admin/devices/' + d.id), 'Urządzenie wylogowane.'); load(true); } });

/* ---------- monitoring ---------- */
const range = choices('#mRange', [['24', '24 godziny'], ['168', '7 dni']], '24', () => run(null, loadChart)); let chartAt = 0;
LOAD.monitor = async () => {
  const m = await api('/admin/system/metrics'), mem = m.memory, t = m.temperature?.celsius;
  const meter = (n, v, p, sub) => `<div class="card meter"><span class="muted">${n}</span><strong>${v}</strong><div class="bar ${p >= 85 ? 'hot' : ''}"><i style="width:${Math.min(100, p)}%"></i></div><span class="muted small">${sub}</span></div>`;
  $('#meters').innerHTML = meter('Procesor', m.cpuPercent.toLocaleString('pl-PL') + '%', m.cpuPercent, 'Średnie obciążenie ' + m.loadAverage.map(esc).join(' · ')) + meter('Pamięć', mem.usedPercent.toLocaleString('pl-PL') + '%', mem.usedPercent, `${bytes(mem.usedBytes)} z ${bytes(mem.totalBytes)}`) + (t == null ? '' : meter('Temperatura', t.toLocaleString('pl-PL') + ' °C', t, 'Najcieplejszy czujnik')) + meter('Proces Kinory', bytes(m.process.workingSetBytes), mem.totalBytes ? m.process.workingSetBytes / mem.totalBytes * 100 : 0, `PID ${m.process.pid} · ${esc(m.runtime.framework)}`);
  $('#mTime').textContent = `Host działa ${duration(m.uptimeSeconds)}`;
  $('#disks').innerHTML = realDisks(m.disks).map(d => `<div class="card meter"><div class="row between"><code>${esc(d.mount)}</code><b>${d.usedPercent.toLocaleString('pl-PL')}%</b></div><div class="bar ${d.usedPercent >= 85 ? 'hot' : ''}"><i style="width:${d.usedPercent}%"></i></div><span class="muted small">${bytes(d.freeBytes)} wolne z ${bytes(d.totalBytes)}</span></div>`).join('') || empty('Nie wykryto dysków.');
  $('#ffmpeg').innerHTML = m.ffmpegProcesses.map(p => `<div class="entry"><span class="txt"><b>${esc(p.name)}</b> · PID ${p.id}</span><span class="muted">${bytes(p.memoryBytes)} · ${p.cpuTimeSeconds ?? 0} s procesora</span></div>`).join('') || empty('Żaden proces teraz nie działa.');
  if (Date.now() - chartAt > 60000) await loadChart();
};
let samples = [];
async function loadChart() {
  chartAt = Date.now();
  const [h, a] = await Promise.all([api('/admin/system/history?hours=' + range.value), api('/admin/system/alerts?limit=30')]); samples = h.items; drawChart();
  $('#alerts').innerHTML = a.items.map(x => `<div class="entry"><span class="when">${esc(when(x.createdUtc))}</span><span class="lvl ${x.level === 'critical' ? 'err' : 'warn'}">${x.level === 'critical' ? 'Krytyczny' : 'Ostrzeżenie'}</span><span class="txt">${esc(x.title)} · ${esc(x.detail)}</span></div>`).join('') || empty('Brak aktywnych alertów.');
}
function drawChart() {
  const c = $('#chart'), w = c.clientWidth, h = c.clientHeight, q = devicePixelRatio || 1; if (!w) return;
  c.width = w * q; c.height = h * q; const g = c.getContext('2d'), css = getComputedStyle(document.documentElement); g.scale(q, q); g.font = '12px Figtree'; g.textAlign = 'right';
  const L = 40, y = v => h - 8 - v / 100 * (h - 20);
  [0, 50, 100].forEach(v => { g.strokeStyle = css.getPropertyValue('--line'); g.beginPath(); g.moveTo(L, y(v)); g.lineTo(w, y(v)); g.stroke(); g.fillStyle = css.getPropertyValue('--muted'); g.fillText(v + '%', L - 8, y(v) + 4); });
  if (samples.length < 2) { $('#chartInfo').textContent = 'Wykres pojawi się po zebraniu kilku próbek. Serwer zapisuje je co 5 minut.'; return; }
  const t0 = +new Date(samples[0].capturedUtc), t1 = +new Date(samples.at(-1).capturedUtc), x = s => L + (w - L) * (new Date(s.capturedUtc) - t0) / Math.max(1, t1 - t0);
  [['ramPercent', '--warn'], ['cpuPercent', '--l']].forEach(([k, col]) => { g.strokeStyle = css.getPropertyValue(col); g.lineWidth = 2; g.lineJoin = 'round'; g.beginPath(); samples.forEach((s, i) => { const gap = i && new Date(s.capturedUtc) - new Date(samples[i - 1].capturedUtc) > 15 * 60000; g[i && !gap ? 'lineTo' : 'moveTo'](x(s), y(Math.min(100, s[k]))); }); g.stroke(); const e = samples.at(-1); g.fillStyle = g.strokeStyle; g.beginPath(); g.arc(Math.min(w - 4, x(e)), y(Math.min(100, e[k])), 3.5, 0, 7); g.fill(); });
  $('#chartInfo').textContent = `Od ${when(samples[0].capturedUtc)} do ${when(samples.at(-1).capturedUtc)} · ${plural(samples.length, 'próbka', 'próbki', 'próbek')}`;
}
addEventListener('resize', () => { if (view === 'monitor') drawChart(); });
async function diagnose(btn) {
  const d = await run(btn, () => api('/admin/system/diagnostics')); if (!d) return null; const L = { ok: ['Poprawnie', 'accent'], warning: ['Ostrzeżenie', 'warn'], error: ['Błąd', 'err'] };
  $('#diag').innerHTML = d.checks.map(c => `<div class="entry"><span class="lvl ${L[c.status][1]}">${L[c.status][0]}</span><span class="txt">${esc(c.label)}<small>${esc(c.detail)}</small></span></div>`).join(''); return d;
}
$('#diagRun').onclick = e => diagnose(e.currentTarget);

/* ---------- libraries ---------- */
const TYPES = [['movies', 'Filmy'], ['series', 'Seriale'], ['music', 'Muzyka'], ['photos', 'Zdjęcia'], ['mixed', 'Mieszana']], typeName = t => (TYPES.find(x => x[0] === t) || [0, t])[1];
const libType = choices('#libType', TYPES.filter(t => ['movies', 'series', 'mixed'].includes(t[0])), 'movies');
const proto = choices('#mProto', [['smb', 'SMB / CIFS'], ['nfs', 'NFS']], 'smb', v => { document.querySelectorAll('.smb').forEach(x => { x.hidden = v !== 'smb'; }); $('#mShareLabel').textContent = v === 'smb' ? 'Nazwa udziału' : 'Ścieżka eksportu'; $('#mShare').placeholder = v === 'smb' ? 'Filmy' : '/volume1/Filmy'; });
let mountsAt = 0;
function drawWatch(w) {
  if (document.activeElement !== $('#watchMode')) { const s = $('#watchMode'), v = String(w.seconds); if (![...s.options].some(o => o.value === v)) s.add(new Option(`Co ${v} s`, v)); s.value = v; }
  $('#watchInfo').textContent = w.seconds ? 'Skopiowany film sam pojawia się w bibliotece, a usunięty z niej znika. Działa też na udziałach sieciowych.' + (w.lastCheckUtc ? ' Ostatnio sprawdzono: ' + when(w.lastCheckUtc) : '') : 'Nowe pliki pojawią się dopiero po kliknięciu „Skanuj”.';
}
$('#watchMode').onchange = async e => { const r = await run(null, () => post('/admin/library-watch', { seconds: +e.target.value }), 'Zapisano.'); e.target.blur(); if (r) drawWatch(r); };
LOAD.libs = async () => {
  const [l, s, w] = await Promise.all([api('/libraries'), api('/scans/active'), api('/admin/library-watch')]); drawWatch(w); const busy = new Map(s.scans.map(j => [j.libraryId, j]));
  setHtml($('#libCards'), l.libraries.map(x => { const j = busy.get(x.id); return `<div class="card lib"><img class="lib-art" src="${esc(x.cover || '/assets/panel-hero.jpg')}" alt=""><div class="lib-body"><h2 class="big sub">${esc(x.name)}</h2><div>${esc(typeName(x.type))} · ${items(x.mediaCount)}</div><div>${x.paths.map(p => `<div class="path"><code>${esc(p.path)}</code><button class="link" data-act="unpath" data-id="${p.id}" data-path="${esc(p.path)}" aria-label="Odłącz folder ${esc(p.path)}">Odłącz</button></div>`).join('') || '<span class="warn small">Brak folderu</span>'}</div>${j ? `<div class="accent small">Skanowanie: ${num(j.found)} plików</div><div class="bar busy"><i></i></div>` : ''}<div class="row"><button class="pill" data-act="scan" data-id="${x.id}" ${j || !x.paths.length ? 'disabled' : ''}>Skanuj</button><button class="pill" data-act="path" data-id="${x.id}">Dodaj folder</button><button class="pill" data-act="remove" data-id="${x.id}" data-name="${esc(x.name)}" ${j ? 'disabled' : ''}>Usuń</button></div></div></div>`; }).join('') || '<p class="card empty">Nie masz jeszcze żadnej biblioteki. Podaj nazwę i folder w formularzu powyżej.</p>');
  if (Date.now() - mountsAt > 30000) await loadMounts();
};
async function loadMounts() {
  mountsAt = Date.now(); const { mounts } = await api('/storage/mounts');
  $('#mounts').innerHTML = mounts.map(m => `<div class="entry"><span class="txt">${esc(m.source)}<small>${esc(m.protocol)} · ${esc(m.mountPoint)}</small></span>${m.mountPoint.startsWith('/mnt/kinora/') ? `<button class="pill" data-act="umount" data-path="${esc(m.mountPoint)}">Odłącz</button>` : ''}</div>`).join('') || empty('Brak podłączonych udziałów. Foldery z lokalnych dysków dodasz bez nich.');
}
actions('#libCards', {
  scan: async (d, b) => { await run(b, () => post(`/libraries/${d.id}/scan`), 'Rozpoczęto skanowanie.'); load(true); },
  path: d => pickFolder(async p => { if (await run(null, () => post(`/libraries/${d.id}/paths`, { path: p }), 'Dodano folder. Kliknij „Skanuj” albo poczekaj chwilę.')) load(true); }),
  unpath: async d => { if (await ask(`Odłączyć folder ${d.path} od biblioteki? Pliki zostaną na dysku.`, 'Odłącz folder')) { await run(null, () => del('/library/paths/' + d.id), 'Folder odłączony.'); load(true); } },
  remove: async d => { if (await ask(`Usunąć bibliotekę ${d.name} razem z jej historią oglądania? Pliki zostaną na dysku.`, 'Usuń bibliotekę')) { await run(null, () => del('/libraries/' + d.id), `Usunięto bibliotekę ${d.name}. Pliki zostały na dysku.`); load(true); } }
});
$('#libPick').onclick = () => pickFolder(p => { $('#libPath').value = p; });
$('#libForm').onsubmit = async e => {
  e.preventDefault(); const name = $('#libName').value.trim(), path = $('#libPath').value.trim(); if (!name || !path) return notice('Podaj nazwę i folder biblioteki.', true);
  await run(e.submitter, async () => {
    if ((await api('/libraries')).libraries.some(l => l.name.toLowerCase() === name.toLowerCase())) throw Error('Biblioteka o tej nazwie już istnieje.');
    const lib = await post('/libraries', { name, type: libType.value });
    try { await post(`/libraries/${lib.id}/paths`, { path }); } catch (x) { await del('/libraries/' + lib.id).catch(() => { }); throw x; }
    await post(`/libraries/${lib.id}/scan`); e.target.reset();
  }, `Dodano bibliotekę ${name}. Trwa skanowanie.`); load(true);
};
actions('#mounts', { umount: async d => { if (await ask(`Odłączyć udział ${d.path}? Biblioteki, które z niego korzystają, przestaną działać.`, 'Odłącz udział')) { await run(null, () => post('/storage/unmount', { mountPoint: d.path }), 'Udział odłączony.'); run(null, loadMounts); } } });
$('#mountForm').onsubmit = async e => { e.preventDefault(); if (await run(e.submitter, () => post('/storage/mount', { protocol: proto.value, name: $('#mName').value.trim(), server: $('#mServer').value.trim(), share: $('#mShare').value.trim(), username: $('#mUser').value.trim() || null, password: $('#mPass').value || null }), r => `Podłączono ${r.mountPoint}.`)) { e.target.reset(); run(null, loadMounts); } };
let folder = '/', onFolder = null;
async function browse(p) {
  try {
    const d = await api('/storage/browse?path=' + encodeURIComponent(p)); folder = d.currentPath; $('#foPath').textContent = folder; $('#foUp').disabled = folder === '/';
    $('#foList').innerHTML = d.directories.map(x => `<button type="button" data-path="${esc(x.path)}">${icon(ICON.folder)}<span>${esc(x.name)}</span></button>`).join('') || empty('Brak podfolderów.');
  } catch (e) { $('#foList').innerHTML = empty(e.message); }
}
function pickFolder(cb) { onFolder = cb; $('#folders').showModal(); browse('/'); }
$('#foList').onclick = e => { const b = e.target.closest('[data-path]'); if (b) browse(b.dataset.path); };
$('#foUp').onclick = () => browse(folder.replace(/\/[^/]*$/, '') || '/');
$('#foSelect').onclick = () => { $('#folders').close(); onFolder?.(folder); };

/* ---------- media ---------- */
const mediaKind = choices('#mediaType', [['all', 'Wszystko'], ['movie', 'Filmy'], ['tv', 'Seriale']], 'all', () => { mediaPage = 1; load(); }); let mediaPage = 1, searchTimer, mediaSeq = 0;
const posterCard = (m, info = true) => `<button class="poster" data-media="${m.id}"${info ? '' : ` aria-label="${esc(m.title)}" title="${esc(m.title)}"`}><span class="art">${m.poster ? `<img loading="lazy" src="${esc(m.poster)}" alt="">` : `<span class="big">${esc(m.title)}</span>`}</span>${info ? `<b>${esc(m.title)}</b><span class="muted small">${[episode(m), m.year, m.rating ? '★ ' + m.rating.toLocaleString('pl-PL', { maximumFractionDigits: 1 }) : ''].filter(Boolean).map(esc).join(' · ') || 'Brak danych'}</span>` : ''}</button>`;
LOAD.media = async () => {
  const seq = ++mediaSeq, q = $('#search').value.trim();
  const d = await api(`/media?q=${encodeURIComponent(q)}&page=${mediaPage}&pageSize=48&sort=${$('#mediaSort').value}&type=${mediaKind.value}`); if (seq !== mediaSeq) return;
  $('#mediaInfo').textContent = items(d.total) + (q ? ` dla „${q}”` : '');
  $('#mediaGrid').innerHTML = d.items.map(m => posterCard(m)).join('') || `<p class="card empty">${q ? 'Nic nie pasuje. Spróbuj krótszego tytułu.' : 'Brak pozycji. Dodaj bibliotekę i uruchom skanowanie.'}</p>`;
  pager('#mediaPager', d.page || mediaPage, d.totalPages || 1, p => { mediaPage = p; load(); });
};
$('#mediaGrid').onclick = $('#recent').onclick;
$('#mediaSort').onchange = () => { mediaPage = 1; load(); };
$('#search').oninput = () => { clearTimeout(searchTimer); searchTimer = setTimeout(() => { mediaPage = 1; if (view === 'media') load(); else if ($('#search').value.trim()) location.hash = 'media'; }, 300); };
async function openDetails(id) {
  const dlg = $('#details'); dlg.innerHTML = '<div class="dialog-body">Wczytywanie…</div>'; if (!dlg.open) dlg.showModal();
  try {
    const m = await api('/media/' + id);
    dlg.innerHTML = `<div class="det" style="${m.backdrop ? `background-image:linear-gradient(90deg,var(--card) 25%,color-mix(in srgb,var(--card) 72%,transparent)),url('${esc(encodeURI(m.backdrop))}')` : ''}">${m.poster ? `<img src="${esc(m.poster)}" alt="">` : ''}<div><span class="tag">${m.mediaType === 'movie' ? 'FILM' : 'SERIAL'}</span><h2 class="big">${esc(m.title)}</h2><div class="chips">${[m.year, m.imdbRating ? `IMDb ${m.imdbRating.toLocaleString('pl-PL', { minimumFractionDigits: 1 })} (${num(m.imdbVotes)} głosów)` : '', m.rating ? 'TMDB ' + m.rating.toLocaleString('pl-PL', { maximumFractionDigits: 1 }) : '', m.duration].filter(Boolean).map(x => `<span>${esc(x)}</span>`).join('')}</div>${m.genres ? `<p class="accent">${esc(m.genres)}</p>` : ''}<p>${esc(m.overview || 'Brak opisu.')}</p>${m.cast ? `<p class="muted">Obsada: ${esc(m.cast)}</p>` : ''}<p class="muted small">Audio: ${esc(m.audioLanguages || 'brak danych')} · Napisy w pliku: ${esc(m.subtitleLanguages || 'brak')} · ${bytes(m.sizeBytes)}</p><code class="muted">${esc(m.path)}</code><div class="row"><button class="pill main" data-act="identify">Zmień tytuł w TMDB</button><button class="pill" data-act="refresh">Pobierz metadane</button><button class="pill" data-act="edit">Edytuj dane</button><button class="pill" data-act="subs">Napisy</button><button class="pill danger" data-act="remove">Usuń</button><button class="pill" data-close>Zamknij</button></div><p class="det-msg" role="status"></p></div></div>`;
    $('[data-act=identify]', dlg).onclick = () => { dlg.close(); openIdentify(m); };
    $('[data-act=edit]', dlg).onclick = () => { dlg.close(); openEdit(id); };
    $('[data-act=subs]', dlg).onclick = () => { dlg.close(); openSubs(id, m.title); };
    $('[data-act=remove]', dlg).onclick = () => { dlg.close(); openRemove(id); };
    $('[data-act=refresh]', dlg).onclick = async e => { const b = e.currentTarget; if (m.edited && !b.dataset.sure) { b.dataset.sure = 1; b.textContent = 'Zastąp moje zmiany'; $('.det-msg', dlg).textContent = 'Te dane wpisano ręcznie. Naciśnij jeszcze raz, aby zastąpić je danymi z TMDB.'; return; } b.disabled = true; try { await post(`/media/${id}/refresh-metadata${m.edited ? '?replace=true' : ''}`); await openDetails(id); $('.det-msg', dlg).textContent = 'Metadane pobrane.'; load(true); } catch (x) { $('.det-msg', dlg).textContent = x.message; b.disabled = false; } };
  } catch (e) { dlg.innerHTML = `<div class="dialog-body stack"><p>${esc(e.message)}</p><button class="pill" data-close>Zamknij</button></div>`; }
}
const idType = choices('#idType', [['movie', 'Film'], ['tv', 'Serial']], 'movie'); let idMedia = null;
function openIdentify(m) { idMedia = m; $('#idQ').value = m.title; $('#idYear').value = m.mediaType === 'movie' ? m.year || '' : ''; idType.value = m.mediaType === 'movie' ? 'movie' : 'tv'; $('#idResults').innerHTML = ''; $('#idMsg').textContent = m.path || ''; $('#identify').showModal(); }
$('#idForm').onsubmit = async e => {
  e.preventDefault(); const b = e.submitter; b.disabled = true; $('#idMsg').textContent = 'Szukam…';
  try {
    const qs = new URLSearchParams({ title: $('#idQ').value.trim(), series: String(idType.value === 'tv') }); if ($('#idYear').value) qs.set('year', $('#idYear').value);
    const d = await api('/metadata/tmdb/search?' + qs); if (d.error) throw Error(d.error);
    $('#idMsg').textContent = d.results.length ? 'Wybierz właściwy tytuł.' : 'Nic nie znaleziono. Usuń rok albo wpisz tytuł oryginalny.';
    $('#idResults').innerHTML = d.results.map(r => `<div class="card item">${r.poster ? `<img class="thumb" src="${esc(r.poster)}" alt="">` : '<span class="thumb"></span>'}<div class="txt"><h3>${esc(r.title || r.originalTitle)}${r.year ? ` (${r.year})` : ''}</h3><p class="muted small">${esc((r.overview || 'Brak opisu').slice(0, 220))}</p></div><button class="pill" data-act="pick" data-id="${r.id}" data-series="${r.series ?? ''}">Wybierz</button></div>`).join('');
  } catch (x) { $('#idMsg').textContent = x.message; } finally { b.disabled = false; }
};
actions('#idResults', { pick: async (d, b) => { b.disabled = true; try { await post(`/media/${idMedia.id}/identify`, { tmdbId: +d.id, series: d.series ? d.series === 'true' : idType.value === 'tv' }); $('#identify').close(); notice('Zapisano metadane.'); load(true); } catch (x) { $('#idMsg').textContent = x.message; b.disabled = false; } } });

/* ---------- edit and delete ---------- */
let editId = 0, removeId = 0;
async function openEdit(id) {
  const m = await run(null, () => api('/media/' + id)); if (!m) return; editId = id;
  $('#edTitle').textContent = m.mediaType === 'movie' ? 'Edytuj dane filmu' : 'Edytuj dane całego serialu'; $('#edMsg').textContent = '';
  for (const [k, v] of [['Imdb', m.imdbId], ['Name', m.title], ['Year', m.year], ['Text', m.overview], ['Genres', m.genres], ['Cast', m.cast]]) $('#ed' + k).value = v ?? '';
  if (!$('#edit').open) $('#edit').showModal();
}
async function saveEdit(b, fn, ok) { b.disabled = true; $('#edMsg').textContent = 'Zapisywanie…'; try { await fn(); await ok(); load(true); } catch (x) { $('#edMsg').textContent = x.message; } finally { b.disabled = false; } }
$('#imdbForm').onsubmit = e => { e.preventDefault(); saveEdit(e.submitter, () => post(`/admin/media/${editId}/imdb`, { imdbId: $('#edImdb').value }), async () => { await openEdit(editId); $('#edMsg').textContent = 'Pobrano i zapisano: ' + $('#edName').value + '.'; }); };
$('#editForm').onsubmit = e => {
  e.preventDefault();
  saveEdit(e.submitter, () => api('/admin/media/' + editId, { method: 'PUT', body: { title: $('#edName').value, year: +$('#edYear').value || null, overview: $('#edText').value, genres: $('#edGenres').value, cast: $('#edCast').value, imdbId: $('#edImdb').value } }), () => { $('#edit').close(); notice('Zapisano. Skanowanie nie zmieni tych danych.'); });
};
let subsId = null; const subsLang = choices('#suLang', [['pl', 'Polskie'], ['en', 'Angielskie'], ['de', 'Niemieckie']], 'pl', () => findSubs());
const subsHave = files => { $('#suHave').innerHTML = files.length ? `<b>Pliki z napisami</b>${files.map(f => `<code class="muted path">${esc(f)}</code>`).join('')}` : '<p class="muted">Ten film nie ma osobnego pliku z napisami.</p>'; };
async function openSubs(id, title) {
  const d = await run(null, () => api(`/admin/media/${id}/subtitles`)); if (!d) return; subsId = id;
  $('#suTitle').textContent = 'Napisy: ' + title; $('#suList').innerHTML = ''; subsHave(d.files); $('#suFind').disabled = !d.configured;
  $('#suMsg').textContent = d.configured ? '' : 'Aby pobierać napisy z sieci, wpisz klucz OpenSubtitles w zakładce Ogólne.'; if (!$('#subs').open) $('#subs').showModal();
  if (d.configured) findSubs();
}
async function findSubs() {
  const id = subsId, lang = subsLang.value; if ($('#suFind').disabled) return; $('#suFind').disabled = true; $('#suMsg').textContent = 'Szukam napisów…'; $('#suList').innerHTML = '';
  try {
    const d = await api(`/admin/media/${id}/subtitles?language=${lang}`); if (id !== subsId || lang !== subsLang.value) return;
    subsHave(d.files); $('#suMsg').textContent = d.results.length ? 'Najlepiej pasujące są na górze.' : 'Nie znaleziono napisów w tym języku.';
    $('#suList').innerHTML = d.results.map(s => `<div class="entry"><span class="txt path">${esc(s.name)}<small>${[s.hashMatch && '<b class="accent">Pasują do tego pliku</b>', s.machine && 'tłumaczenie maszynowe', s.hearingImpaired && 'dla niesłyszących', 'pobrań: ' + num(s.downloads)].filter(Boolean).join(' · ')}</small></span><button class="pill" data-act="take" data-file="${s.fileId}" data-lang="${lang}">Pobierz</button></div>`).join('');
  } catch (x) { if (id === subsId) $('#suMsg').textContent = x.message; } finally { $('#suFind').disabled = false; if (id === subsId && lang !== subsLang.value) findSubs(); }
}
$('#suFind').onclick = findSubs;
actions('#suList', { take: async (d, b) => { b.disabled = true; $('#suMsg').textContent = 'Pobieram…'; try { const r = await post(`/admin/media/${subsId}/subtitles`, { fileId: +d.file, language: d.lang }); b.textContent = 'Pobrane'; $('#suMsg').textContent = 'Zapisano: ' + r.file + (r.remaining == null ? '' : `. Zostało dziś pobrań: ${num(r.remaining)}.`); subsHave((await api(`/admin/media/${subsId}/subtitles`)).files); load(true); } catch (x) { $('#suMsg').textContent = x.message; b.disabled = false; } } });
const fileFacts = f => [bytes(f.sizeBytes), f.width && `${f.width}×${f.height}`, f.codec?.toUpperCase(), f.range && f.range !== 'SDR' ? f.range : '', f.languages && 'dźwięk: ' + f.languages, f.minutes && f.minutes + ' min'].filter(Boolean).join(' · ');
async function openRemove(id) {
  const d = await run(null, () => api(`/admin/media/${id}/removal`)); if (!d) return; removeId = id;
  $('#rmTitle').textContent = 'Usunąć ' + d.title + '?'; $('#rmMsg').textContent = '';
  const list = (t, a) => a.length ? `<div><b>${t}</b>${a.map(x => `<code class="muted path">${esc(x)}</code>`).join('')}</div>` : '';
  $('#rmBody').innerHTML = `<p class="muted">${esc(fileFacts(d.file))}</p>${list(d.trashDays ? `Trafią do kosza na ${plural(d.trashDays, 'dzień', 'dni', 'dni')}` : 'Z dysku znikną na zawsze', [d.file.path, ...d.extra])}${d.copies.length ? list('Zostaną', d.copies.map(c => `${c.path} (${fileFacts(c)})`)) : '<p class="warn">To jedyna kopia w bibliotece.</p>'}`
    + (d.exists && d.canDelete ? '' : `<p class="warn">${d.exists ? 'Serwer nie ma prawa usuwać plików w tym folderze. W Dockerze usuń „:ro” przy tym folderze w docker-compose.yml.' : 'Nie widać tego pliku na dysku.'}</p>`)
    + '<p class="muted small">Usunięty tylko z biblioteki plik zostaje na dysku. Przywrócisz go w „Do poprawy → Ukryte”.</p>';
  $('#rmDisk').textContent = d.trashDays ? 'Przenieś do kosza' : 'Usuń z biblioteki i z dysku';
  $('#rmDisk').disabled = !(d.exists && d.canDelete); $('#rmBase').disabled = false; if (!$('#remove').open) $('#remove').showModal();
}
async function removeNow(disk) {
  const all = [$('#rmDisk'), $('#rmBase')], was = all.map(b => b.disabled); all.forEach(b => { b.disabled = true; });
  try { const r = await del(`/admin/media/${removeId}?disk=${disk}`); $('#remove').close(); notice(r.left.length ? 'Film usunięty, ale zostały pliki: ' + r.left.join(', ') : r.status === 'trashed' ? 'Film jest w koszu. Przywrócisz go w „Do poprawy → Kosz”.' : disk ? 'Usunięto z biblioteki i z dysku.' : 'Usunięto z biblioteki. Plik został na dysku.', r.left.length > 0); load(true); }
  catch (x) { $('#rmMsg').textContent = x.message; all.forEach((b, i) => { b.disabled = was[i]; }); }
}
$('#rmDisk').onclick = () => removeNow(true); $('#rmBase').onclick = () => removeNow(false);

/* ---------- to fix ---------- */
let fixPageNo = 1, fixItems = []; const FIX = [['metadata', 'Okładki i opisy'], ['poster', 'Brak okładki'], ['overview', 'Brak opisu'], ['subtitles', 'Brak napisów'], ['duplicates', 'Duplikaty'], ['hidden', 'Ukryte'], ['trash', 'Kosz']];
const fixKind = choices('#fixKind', FIX, 'metadata', () => { fixPageNo = 1; load(); });
async function loadDuplicates() {
  const d = await api('/admin/media/duplicates?page=' + fixPageNo); fixPageNo = d.page;
  $('#fixList').innerHTML = (d.total ? `<p class="muted">Te same filmy i odcinki w kilku plikach: ${num(d.total)}. Zostawiając tylko największe pliki, zwolnisz ${bytes(d.spareBytes)}.</p>` : '')
    + d.items.map(g => `<div class="card item">${g.poster ? `<img class="thumb" loading="lazy" src="${esc(g.poster)}" alt="">` : '<span class="thumb"></span>'}<div class="txt"><h3>${esc(g.title)}</h3>${g.files.map(f => `<div class="entry"><span class="txt">${esc(fileFacts(f))}<small class="path">${esc(f.path)}</small></span><button class="pill danger" data-act="remove" data-id="${f.id}">Usuń</button></div>`).join('')}</div></div>`).join('') || '<p class="card empty">Nie ma duplikatów.</p>';
  pager('#fixPager', d.page, d.totalPages, p => { fixPageNo = p; load(); });
}
async function loadHidden() {
  const d = await api('/admin/media/hidden'); $('#fixPager').innerHTML = '';
  $('#fixList').innerHTML = d.items.map(p => `<div class="card item"><div class="txt"><p class="path">${esc(p)}</p></div><button class="pill" data-act="restore" data-path="${esc(p)}">Przywróć</button></div>`).join('') || '<p class="card empty">Nie ma ukrytych plików. Trafiają tu filmy usunięte tylko z biblioteki.</p>';
}
async function loadTrash() {
  const d = await api('/admin/media/trash'); $('#fixPager').innerHTML = '';
  $('#fixList').innerHTML = `<div class="card pad row between"><span>${d.items.length ? `W koszu: ${plural(d.items.length, 'film', 'filmy', 'filmów')}, ${bytes(d.totalBytes)}. To miejsce na dysku zwolni się po opróżnieniu.` : 'Kosz jest pusty.'}</span><label class="row">Trzymaj usunięte filmy<select id="trashDays">${[...new Set([0, 3, 7, 14, 30, d.days])].sort((a, b) => a - b).map(n => `<option value="${n}" ${n === d.days ? 'selected' : ''}>${n ? plural(n, 'dzień', 'dni', 'dni') : 'wcale, usuwaj od razu'}</option>`).join('')}</select></label></div>`
    + d.items.map(t => `<div class="card item"><div class="txt"><h3>${esc(t.title)}</h3><p>${bytes(t.sizeBytes)} · usunięto ${esc(when(t.deletedUtc))} · zniknie ${esc(date(t.eraseUtc).toLocaleDateString('pl-PL', { day: 'numeric', month: 'long' }))}</p><p class="muted small path">${esc(t.path)}</p></div><button class="pill main" data-act="untrash" data-id="${t.id}">Przywróć</button><button class="pill danger" data-act="erase" data-id="${t.id}" data-name="${esc(t.title)}">Usuń na zawsze</button></div>`).join('');
  $('#trashDays').onchange = async e => { await run(e.target, () => post('/admin/media/trash/settings', { days: +e.target.value }), 'Zapisano.'); load(true); };
}
const FIX_OWN = { duplicates: loadDuplicates, hidden: loadHidden, trash: loadTrash };
LOAD.fix = async () => {
  if (FIX_OWN[fixKind.value]) { $('#fixPage').hidden = $('#fixSubs').hidden = true; return FIX_OWN[fixKind.value](); }
  const d = await api(`/admin/media/issues?kind=${fixKind.value}&page=${fixPageNo}&pageSize=30`); fixItems = d.items;
  if (!d.items.length && fixPageNo > 1) { fixPageNo = Math.max(1, d.totalPages); return LOAD.fix(); }
  fixKind.labels(FIX.map(([v, l]) => [v, v in d.counts ? `${l} (${num(d.counts[v])})` : l])); const subs = fixKind.value === 'subtitles'; $('#fixPage').hidden = subs || !d.items.length; $('#fixSubs').hidden = !subs || !d.items.length;
  $('#fixList').innerHTML = d.items.map((m, i) => { const p = [m.noPoster && 'okładki', m.noOverview && 'opisu', subs && (m.episodes ? `napisów w ${num(m.noSubtitles)} z ${num(m.episodes)} plików` : 'napisów')].filter(Boolean).join(' i '); return `<div class="card item">${m.poster ? `<img class="thumb" loading="lazy" src="${esc(m.poster)}" alt="">` : '<span class="thumb"></span>'}<div class="txt"><h3>${esc(m.title)}${m.year ? ` (${m.year})` : ''}</h3><p><span class="warn">Brak ${p}</span>${m.episodes ? ` · Serial, ${plural(m.episodes, 'odcinek', 'odcinki', 'odcinków')}` : ''}</p><p class="muted small">${esc(m.path)}</p></div>${subs ? `<button class="pill main" data-act="subsAuto" data-i="${i}">Pobierz polskie</button>${m.episodes ? '' : `<button class="pill" data-act="subsPick" data-i="${i}">Wybierz</button>`}` : `<button class="pill main" data-act="refresh" data-i="${i}">Pobierz metadane</button><button class="pill" data-act="identify" data-i="${i}">Wskaż tytuł</button><button class="pill" data-act="edit" data-id="${m.id}">Edytuj</button>`}</div>`; }).join('') || '<p class="card empty">Wszystko poprawione.</p>';
  pager('#fixPager', d.page, d.totalPages, p => { fixPageNo = p; load(); });
};
const stillMissing = r => !r.metadata?.poster || !r.metadata?.overview;
const takeSubs = m => post(`/admin/media/${m.id}/subtitles/auto`, { language: 'pl' });
actions('#fixList', {
  subsPick: d => openSubs(fixItems[d.i].id, fixItems[d.i].title),
  subsAuto: async (d, b) => { const m = fixItems[d.i], r = await run(b, () => takeSubs(m)); if (!r) return; notice(`${m.title}: ${r.error || (r.saved ? `pobrano napisy (${plural(r.saved, 'plik', 'pliki', 'plików')})` : r.missing ? 'nie ma polskich napisów' : 'napisy już są')}.`.replace('..', '.'), !!r.error); load(true); },
  untrash: async (d, b) => { await run(b, () => post(`/admin/media/trash/${d.id}/restore`), 'Film wrócił na swoje miejsce.'); load(true); },
  erase: async (d, b) => { if (!await ask(`Usunąć „${d.name}” na zawsze? Tego nie da się cofnąć.`, 'Usuń na zawsze')) return; await run(b, () => del('/admin/media/trash/' + d.id), 'Usunięto na zawsze.'); load(true); },
  edit: d => openEdit(+d.id), remove: d => openRemove(+d.id), restore: async (d, b) => { await run(b, () => post('/admin/media/hidden/restore', { path: d.path }), 'Plik wróci do biblioteki przy najbliższym sprawdzeniu.'); load(true); }, identify: d => openIdentify(fixItems[d.i]), refresh: async (d, b) => { const m = fixItems[d.i]; if (await run(b, () => post(`/media/${m.id}/refresh-metadata`), r => stillMissing(r) ? `${m.title}: TMDB nie ma wszystkich danych w wybranym języku.` : `Uzupełniono: ${m.title}.`)) load(true); } });
$('#fixSubs').onclick = e => run(e.currentTarget, async () => { let saved = 0, missing = 0, error = ''; const list = [...fixItems]; for (const [i, m] of list.entries()) { notice(`Pobieranie napisów: ${i + 1} z ${list.length}…`); try { const r = await takeSubs(m); saved += r.saved; missing += r.missing; if (r.error) error = r.error; if (r.stop) break; } catch (x) { error = x.message; if (!me) break; } } await LOAD.fix(); return { saved, missing, error }; }, r => `Pobrano: ${num(r.saved)}. Nie znaleziono: ${num(r.missing)}.${r.error ? ' ' + r.error : ''}`);
$('#fixPage').onclick = e => run(e.currentTarget, async () => { let ok = 0; const list = [...fixItems]; for (const [i, m] of list.entries()) { notice(`Pobieranie metadanych: ${i + 1} z ${list.length}…`); try { if (!stillMissing(await post(`/media/${m.id}/refresh-metadata`))) ok++; } catch { if (!me) return { ok, all: list.length }; } } await LOAD.fix(); return { ok, all: list.length }; }, r => `Uzupełniono ${r.ok} z ${r.all}. Pozostałym wskaż tytuł ręcznie.`);

/* ---------- requests ---------- */
const REQ = { new: ['Czeka', 'warn'], accepted: ['Będzie dodany', 'accent'], rejected: ['Odrzucona', 'muted'], done: ['Już w bibliotece', 'muted'] };
async function loadRequests() {
  const d = await api('/admin/requests'), link = $('#rail a[href="#requests"] span');
  link.textContent = TITLE.requests + (d.waiting ? ` (${num(d.waiting)})` : ''); $('#reqOn').checked = d.enabled; $('#reqKey').hidden = d.tmdb;
  const act = (id, to, label, main) => `<button class="pill${main ? ' main' : ''}" data-act="set" data-id="${id}" data-to="${to}">${label}</button>`;
  setHtml($('#reqList'), d.items.map(q => `<div class="card item">${q.poster ? `<img class="thumb" loading="lazy" src="${esc(q.poster)}" alt="">` : '<span class="thumb"></span>'}<div class="txt"><h3>${esc(q.title)}${q.year ? ` (${q.year})` : ''}</h3><p><span class="${REQ[q.status][1]}">${REQ[q.status][0]}</span> · ${q.series ? 'Serial' : 'Film'} · ${esc(when(q.created))}</p><p class="muted small">Prosi: ${esc(q.users.join(', '))}</p></div>${q.status === 'new' ? act(q.id, 'accepted', 'Dodam', true) + act(q.id, 'rejected', 'Odrzuć') : q.status === 'accepted' ? act(q.id, 'rejected', 'Odrzuć') : q.status === 'rejected' ? act(q.id, 'new', 'Przywróć') : ''}</div>`).join('') || '<p class="card empty">Nikt o nic nie prosi.</p>');
}
LOAD.requests = loadRequests;
actions('#reqList', { set: async (d, b) => { await run(b, () => api('/admin/requests/' + d.id, { method: 'PUT', body: { status: d.to } }), { accepted: 'Domownik zobaczy, że film będzie dodany. Prośba zamknie się sama, gdy film pojawi się w bibliotece.', rejected: 'Prośba odrzucona.', new: 'Prośba znowu czeka.' }[d.to]); load(true); } });
$('#reqOn').onchange = async e => { const on = e.currentTarget.checked; await run(e.currentTarget, () => api('/admin/requests/settings', { method: 'PUT', body: { enabled: on } }), on ? 'Prośby włączone.' : 'Prośby wyłączone.'); load(true); };

/* ---------- 4K to 1080p ---------- */
let convertPage = 1, convertTrash = { on: false, days: 1 };
const CV = { queued: 'W kolejce', running: 'Przerabianie', checking: 'Sprawdzanie nowego pliku', ready: 'Gotowe, czeka na zamianę', done: 'Gotowe', failed: 'Nie udało się' };
LOAD.convert = async () => {
  const d = await api('/admin/conversions?page=' + convertPage); convertPage = d.page; convertTrash = { on: d.trash, days: d.trashDays };
  $('#cvTrash').checked = d.trash; $('#cvTrashInfo').textContent = `Film będzie tam ${plural(d.trashDays, 'dzień', 'dni', 'dni')} i można go przywrócić. Potem wersji 4K nie da się odzyskać.`;
  $('#cvJobs').hidden = !d.jobs.length;
  setHtml($('#cvJobs'), d.jobs.map(j => { const live = j.status === 'running' || j.status === 'checking', over = j.status === 'done' || j.status === 'failed'; return `<div class="entry"><span class="txt"><b>${esc(j.title)}</b><small class="${j.status === 'failed' ? 'err' : ''}">${CV[j.status]}${live ? ` · ${num(j.percent)}%` : ''}${j.paused ? ' · wstrzymane, bo ktoś ogląda transkodowany film' : ''}${j.trash && !over ? ' · potem 4K do kosza' : ''}${j.note ? ' · ' + esc(j.note) : ''}</small>${live ? `<span class="bar" style="display:block;margin-top:8px"><i style="width:${j.percent}%"></i></span>` : ''}</span><button class="pill" data-act="${over ? 'clear' : 'cancel'}" data-id="${j.id}" data-name="${esc(j.title)}">${over ? 'Usuń z listy' : 'Anuluj'}</button></div>`; }).join(''));
  $('#cvHead').textContent = d.total ? `Filmy 4K: ${num(d.total)}, ${bytes(d.totalBytes)}` : 'Filmy 4K';
  setHtml($('#cvList'), (d.ffmpeg ? '' : '<p class="card warn">Na serwerze nie ma FFmpeg. Zainstaluj pakiet ffmpeg.</p>') + d.items.map(m => `<div class="card item">${m.poster ? `<img class="thumb" loading="lazy" src="${esc(m.poster)}" alt="">` : '<span class="thumb"></span>'}<div class="txt"><h3>${esc(m.title)}</h3><p>${esc(fileFacts(m.file))}${m.smaller ? ' · <span class="accent">jest też mniejsza wersja</span>' : ''}</p><p class="muted small path">${esc(m.file.path)}</p></div><button class="pill main" data-act="start" data-id="${m.file.id}" data-name="${esc(m.title)}" ${m.busy || !d.ffmpeg ? 'disabled' : ''}>${m.busy ? 'Na liście' : 'Przerób na 1080p'}</button></div>`).join('') || empty('Nie ma filmów 4K. Nowe pliki pojawią się tu, gdy serwer je sprawdzi.'));
  pager('#cvPager', d.page, d.totalPages, p => { convertPage = p; load(); });
};
$('#cvTrash').onchange = async e => { const on = e.currentTarget.checked; await run(e.currentTarget, () => api('/admin/conversions/settings', { method: 'PUT', body: { trash: on } }), on ? 'Kolejne filmy 4K trafią po przerobieniu do kosza.' : 'Wersje 4K zostaną na dysku.'); load(true); };
actions('#cvList', { start: async (d, b) => { if (convertTrash.on && !await ask(`Przerobić „${d.name}” na 1080p? Wersja 4K trafi potem do kosza na ${plural(convertTrash.days, 'dzień', 'dni', 'dni')}.`, 'Przerób')) return; await run(b, () => post('/admin/conversions', { mediaId: +d.id }), 'Dodano do kolejki.'); load(true); } });
const convertRemove = async (d, b) => { await run(b, () => del('/admin/conversions/' + d.id)); load(true); };
actions('#cvJobs', { clear: convertRemove, cancel: async (d, b) => { if (await ask(`Przerwać przerabianie „${d.name}”? Oryginał zostanie bez zmian.`, 'Przerwij')) await convertRemove(d, b); } });

/* ---------- codecs ---------- */
let codecPage = 1; const LEVEL = { broken: ['Uszkodzony plik', 'err'], video: ['Nie zagra', 'err'], silent: ['Bez dźwięku', 'warn'], partial: ['Częściowo', 'accent'], server: ['Przerobi serwer', 'accent'] }; let codecSaved = '';
const files = n => plural(n, 'plik', 'pliki', 'plików');
const codecDevice = choices('#cDevice', [['samsung', 'Samsung'], ['lg', 'LG'], ['switch', 'Switch']], 'samsung', () => { codecPage = 1; load(); });
LOAD.codecs = async () => {
  const d = await api(`/admin/codecs?device=${codecDevice.value}&page=${codecPage}`); codecPage = d.page;
  $('#cFacts').innerHTML = [['FFmpeg', d.ffmpeg.available ? esc(d.ffmpeg.version) : '<span class="err">Brak. Zainstaluj pakiet ffmpeg.</span>'], ['Dekodery', d.ffmpeg.available ? `${num(d.ffmpeg.video)} obrazu · ${num(d.ffmpeg.audio)} dźwięku` : '–'], ['Karta do obróbki wideo', d.gpu ? esc(d.gpu) : 'Brak'], ['Sprawdzone pliki', `${num(d.read + d.broken)} z ${num(d.files)}${d.waiting ? ' · trwa' : ''}`]].map(([k, v]) => `<div><div class="k">${k}</div><strong>${v}</strong></div>`).join('');
  $('#cDevices').innerHTML = d.devices.map(x => { const p = d.read ? Math.floor((x.ok + x.server) / d.read * 100) : 0; return `<div class="card meter"><span class="muted">${esc(x.name)}</span><strong>${p}%</strong><div class="bar"><i style="width:${p}%"></i></div><span class="muted small">${[`od razu ${num(x.ok)}`, x.server && `przez serwer ${num(x.server)}`, x.partial && `częściowo ${num(x.partial)}`, x.silent && `bez dźwięku ${num(x.silent)}`, x.video && `nie zagra ${num(x.video)}`].filter(Boolean).join(' · ')}</span></div>`; }).join('');
  const saved = JSON.stringify(d.transcoding); if (saved !== codecSaved) { codecSaved = saved; $('#cOn').checked = d.transcoding.enabled; $('#cLimit').value = d.transcoding.limit; $('#cHeight').value = d.transcoding.maxHeight; }
  $('#cActive').innerHTML = d.active.map(a => `<div class="entry"><span class="txt"><b>${esc(a.title)} ${esc(episode(a))}</b> · ${esc(a.device)}<small>${esc(a.description)}</small></span><span class="muted">${a.waiting ? 'Czeka, ma zapas' : 'Przetwarza'} · ${num(a.readySeconds)} s do przodu</span></div>`).join('') || empty('Serwer niczego teraz nie przerabia.');
  $('#cRule').textContent = d.devices.find(x => x.id === d.device).rule;
  $('#cList').innerHTML = d.items.map(m => `<div class="card item">${m.poster ? `<img class="thumb" loading="lazy" src="${esc(m.poster)}" alt="">` : '<span class="thumb"></span>'}<div class="txt"><h3>${esc(m.title)} ${esc(episode(m) || (m.year ? `(${m.year})` : ''))}</h3><p><b class="${LEVEL[m.level][1]}">${LEVEL[m.level][0]}</b> · ${esc(m.problem)}</p><p class="muted small">${esc(m.path)}</p></div></div>`).join('') || empty(d.read ? 'Wszystkie sprawdzone pliki powinny się odtworzyć.' : 'Serwer jeszcze nie sprawdził plików. Zrobi to sam w ciągu kilku minut po skanowaniu.');
  pager('#cPager', d.page, d.totalPages, p => { codecPage = p; load(); });
  $('#cLibrary').innerHTML = [['Obraz', d.video], ['Dźwięk', d.audio], ['Napisy', d.subtitles]].map(([t, list]) => `<div class="card pad"><h3>${t}</h3>${list.map(c => `<div class="entry"><span class="txt">${esc(c.name)}${c.server === false ? '<small class="warn">Serwer nie ma tego dekodera</small>' : ''}</span><span class="muted">${files(c.files)}</span></div>`).join('') || empty('Brak danych.')}</div>`).join('');
};
$('#cForm').onsubmit = async e => { e.preventDefault(); await run(e.submitter, () => post('/admin/codecs/settings', { enabled: $('#cOn').checked, limit: +$('#cLimit').value, maxHeight: +$('#cHeight').value }), 'Zapisano.'); load(true); };
$('#cAll').ontoggle = async e => { if (!e.target.open || $('#cAllList').innerHTML) return; const d = await run(null, () => api('/admin/codecs/server')); if (d) $('#cAllList').innerHTML = d.available ? [['Obraz', d.video], ['Dźwięk', d.audio], ['Napisy', d.subtitles]].map(([t, l]) => `<div><h3>${t} (${num(l.length)})</h3><p class="muted small">${l.map(esc).join(', ')}</p></div>`).join('') : ''; };

/* ---------- thumbnails ---------- */
let trickPage = 1, trickItems = []; const TP = { ready: 'Gotowe', failed: 'Błąd', queued: 'W kolejce', probing: 'Generowanie', indexing: 'Generowanie', not_generated: 'Brak' };
LOAD.trick = async () => {
  const [s, d] = await Promise.all([api('/admin/trickplay/summary'), api(`/media?page=${trickPage}&pageSize=24&sort=title&type=all`)]); const st = new Map(s.items.map(x => [x.mediaId, x]));
  trickItems = d.items.map(m => ({ m, s: st.get(m.id)?.status || 'not_generated', x: st.get(m.id) }));
  setHtml($('#trickFacts'), [['Gotowe', num(s.ready)], ['W toku', num(s.running)], ['Błędy', num(s.failed)], ['Zajęte miejsce', bytes(s.cacheBytes)]].map(([k, v]) => `<div><div class="k">${k}</div><strong>${v}</strong></div>`).join(''));
  setHtml($('#trickList'), trickItems.map(({ m, s, x }) => { const active = ['queued', 'probing', 'indexing'].includes(s); return `<div class="card item">${m.poster ? `<img class="thumb" loading="lazy" src="${esc(m.poster)}" alt="">` : '<span class="thumb"></span>'}<div class="txt"><h3>${esc(m.title)} ${esc(episode(m) || (m.year ? `(${m.year})` : ''))}</h3><p class="small ${s === 'failed' ? 'warn' : 'muted'}">${TP[s] || esc(s)}${s === 'probing' ? ` ${x.progress}%` : s === 'ready' ? ' · ' + bytes(x.sizeBytes) : s === 'failed' ? ': ' + esc(x.error || 'nieznany błąd') : ''}</p></div>${s === 'ready' ? `<button class="pill" data-act="drop" data-id="${m.id}">Usuń miniatury</button>` : `<button class="pill" data-act="make" data-id="${m.id}" ${active ? 'disabled' : ''}>${s === 'failed' ? 'Ponów' : 'Generuj'}</button>`}</div>`; }).join('') || '<p class="card empty">Biblioteka jest pusta.</p>');
  if (document.activeElement !== $('#trickSpeed')) { $('#trickSpeed').value = s.parallel; $('#trickSpeed').options[0].text = `Automatyczna (${s.parallel ? 'zależnie od procesora' : 'teraz ' + s.workers})`; }
  $('#trickAll').disabled = !trickItems.some(t => ['not_generated', 'failed'].includes(t.s)); pager('#trickPager', trickPage, d.totalPages || 1, p => { trickPage = p; load(); });
};
actions('#trickList', { make: async (d, b) => { await run(b, () => post(`/admin/media/${d.id}/trickplay/generate`), 'Dodano do kolejki.'); load(true); }, drop: async (d, b) => { await run(b, () => del(`/admin/media/${d.id}/trickplay`), 'Miniatury usunięte.'); load(true); } });
$('#trickSpeed').onchange = e => run(null, () => api('/admin/trickplay/settings', { method: 'PUT', body: { parallel: +e.target.value } }), 'Zapisano.');
$('#trickAll').onclick = async e => { const list = trickItems.filter(t => ['not_generated', 'failed'].includes(t.s)); await run(e.currentTarget, async () => { let n = 0; for (const t of list) { try { await post(`/admin/media/${t.m.id}/trickplay/generate`); n++; } catch { } } return n; }, n => `Dodano do kolejki: ${n} z ${list.length}.`); load(true); };

/* ---------- tasks ---------- */
let diagInfo = 'Baza, FFmpeg, ścieżki i wolne miejsce';
const TASKS = {
  scan: b => scanAll(b),
  imdb: async b => { if (await ask('Pobrać katalog tytułów IMDb (ponad 200 MB)? Pomaga rozpoznać filmy, których nie znajdzie TMDB. Oceny IMDb działają bez niego.', 'Pobierz katalog')) { await run(b, () => post('/metadata/imdb/import'), 'Rozpoczęto import IMDb.'); load(true); } },
  ratings: async b => { await run(b, () => post('/metadata/imdb/ratings'), 'Oceny odświeżą się w ciągu minuty.'); },
  backup: b => makeBackup(b),
  diag: async b => { const d = await diagnose(b); if (d) { diagInfo = `Poprawnie: ${d.summary.ok}, ostrzeżenia: ${d.summary.warning}, błędy: ${d.summary.error}`; notice('Diagnostyka zakończona. Szczegóły są w Monitoringu.'); load(true); } },
  clean: async b => { if (await ask('Usunąć z dziennika wpisy starsze niż 90 dni?', 'Wyczyść')) await run(b, () => post('/admin/events/cleanup'), r => `Usunięto wpisów: ${r.removed}.`); }
};
LOAD.tasks = async () => {
  const [s, i, b, t] = await Promise.all([api('/scans/active'), api('/metadata/imdb/status'), api('/admin/backups'), api('/metadata/imdb/ratings')]);
  const imdbBusy = i.startedAt && !i.finishedAt && !['not_started', 'completed', 'failed', 'error'].includes(i.status);
  const row = (id, n, w, busy, state, label = 'Uruchom') => `<div class="card item"><div class="txt"><h3>${n}</h3><p class="muted small">${esc(w)}</p></div><strong class="${busy ? 'accent' : 'muted'}">${esc(state)}</strong><button class="pill" data-act="${id}" ${busy ? 'disabled' : ''}>${label}</button></div>`;
  setHtml($('#taskList'), row('scan', 'Skanowanie bibliotek', 'Sprawdza wszystkie pliki od nowa. Nowe serwer znajduje sam.', s.scans.length > 0, s.scans.length ? `W trakcie, ${num(s.scans.reduce((a, j) => a + j.found, 0))} plików` : 'Bezczynne')
    + row('backup', 'Kopia zapasowa bazy', 'Automatycznie co 24 godziny', false, b.items.length ? 'Ostatnia: ' + when(b.items[0].createdUtc) : 'Brak kopii')
    + row('ratings', 'Oceny IMDb', t.error || 'Pobierane same co tydzień', false, t.updatedUtc ? `${num(t.rated)} z ${num(t.linked)} tytułów · ${when(t.updatedUtc)}` : 'Jeszcze nie pobrane', 'Odśwież')
    + row('imdb', 'Katalog tytułów IMDb', i.error ? 'Błąd: ' + i.error : 'Rozpoznaje filmy, których nie zna TMDB', imdbBusy, imdbBusy ? `W trakcie, ${num(i.processedRows)} wierszy` : i.finishedAt ? 'Ostatnio: ' + when(i.finishedAt) : 'Bezczynne')
    + row('diag', 'Diagnostyka serwera', diagInfo, false, 'Bezczynne') + row('clean', 'Czyszczenie dziennika', 'Usuwa wpisy starsze niż 90 dni', false, 'Bezczynne'));
};
actions('#taskList', Object.fromEntries(Object.entries(TASKS).map(([k, f]) => [k, (_, b) => f(b)])));

/* ---------- API keys ---------- */
/* ---------- plugins ---------- */
let plugs = [];
$('#plSample').textContent = `[Plugin("Mój plugin", "1.0", Author = "Ja", Description = "Zapisuje nowe filmy w dzienniku.")]
public class MojPlugin : KinoraPlugin
{
    public override async Task OnMediaAddedAsync(IReadOnlyList<MediaItem> added, CancellationToken stop)
    {
        foreach (var film in added) await Kinora.LogAsync("Nowy film", film.Title);
    }
}`;
LOAD.plugins = async () => {
  const d = await api('/admin/plugins'); plugs = d.items; $('#plFolder').textContent = d.folder; pageLinks();
  $('#plList').innerHTML = plugs.map((p, i) => `<div class="card item"><div class="txt"><h3>${esc(p.name)}</h3><p class="muted small">${[p.version && 'wersja ' + esc(p.version), p.author && 'autor: ' + esc(p.author)].filter(Boolean).join(' · ')}</p>${p.description ? `<p>${esc(p.description)}</p>` : ''}<p class="small pre ${p.error ? 'err' : p.running ? 'accent' : 'muted'}">${p.error ? esc(p.error) : p.running ? 'Działa' : p.isNew ? 'Nowy folder. Serwer zbuduje plugin przy włączeniu.' : p.enabled ? 'Uruchamia się' : 'Wyłączony'}</p></div><span class="row"><button class="pill owner-only ${p.enabled ? '' : 'main'}" data-act="toggle" data-i="${i}">${p.enabled ? 'Wyłącz' : 'Włącz'}</button>${p.page ? `<a class="pill main" href="#plugin:${esc(p.id)}">Otwórz</a>` : ''}${p.settings?.length ? `<button class="pill" data-act="config" data-i="${i}">Ustawienia</button>` : ''}${p.source ? `<button class="pill owner-only" data-act="update" data-i="${i}">Aktualizuj</button>` : ''}<button class="pill owner-only" data-act="remove" data-i="${i}">Usuń</button></span></div>`).join('') || '<p class="card empty">Nie masz jeszcze żadnych pluginów.</p>';
  $('#plReady').innerHTML = d.examples.filter(x => !plugs.some(p => p.name === x.name)).map(x => `<div class="row between"><span><b>${esc(x.name)}</b><br><span class="muted small">${esc(x.description)}</span></span><button class="pill" data-act="ready" data-id="${esc(x.id)}">Dodaj</button></div>`).join('');
};
const plugUrl = p => '/admin/plugins/' + encodeURIComponent(p.id);
const plugResult = (p, r, ok) => r && notice(r.error ? `${p.name}: ${r.error}` : ok, !!r.error);
actions('#plList', {
  toggle: async (d, b) => { const p = plugs[d.i]; if (!p.enabled && !await ask(`Włączyć „${p.name}”? Plugin dostanie pełny dostęp do serwera, kont i plików.`, 'Włącz')) return; plugResult(p, await run(b, () => api(plugUrl(p) + '/enabled', { method: 'PUT', body: { enabled: !p.enabled } })), p.enabled ? 'Plugin wyłączony.' : 'Plugin działa.'); load(true); },
  update: async (d, b) => { const p = plugs[d.i]; if (!await ask(`Pobrać najnowszą wersję „${p.name}” z ${p.source}?`, 'Aktualizuj')) return; const r = await run(b, () => post(plugUrl(p) + '/update')); plugResult(p, r, `Zainstalowano wersję ${r?.version}.`); load(true); },
  remove: async (d, b) => { const p = plugs[d.i]; if (!await ask(`Usunąć „${p.name}” razem z jego ustawieniami i danymi?`, 'Usuń')) return; await run(b, () => del(plugUrl(p)), 'Plugin usunięty.'); load(true); },
  config: d => {
    const p = plugs[d.i]; $('#plcTitle').textContent = p.name; $('#plcMsg').textContent = ''; $('#plcForm').dataset.id = p.id;
    $('#plcFields').innerHTML = p.settings.map(s => `<label class="line"><span>${esc(s.label)}${s.help ? `<small class="muted">${esc(s.help)}</small>` : ''}</span>${s.kind === 'switch' ? `<input type="checkbox" data-key="${esc(s.key)}" ${s.value === 'true' ? 'checked' : ''}>` : s.kind === 'choice' ? `<select data-key="${esc(s.key)}">${plugOptions([], s.value)}</select>` : `<input data-key="${esc(s.key)}" type="${s.kind === 'secret' ? 'password' : s.kind === 'number' ? 'number' : 'text'}" ${s.kind === 'number' ? 'step="any"' : ''} autocomplete="${s.kind === 'secret' ? 'new-password' : 'off'}" value="${esc(s.value)}" placeholder="${s.saved ? 'Zapisane. Zostaw puste, aby nie zmieniać' : ''}">`}</label>`).join('');
    $('#plConfig').showModal(); plugLists();
  }
});
const plugValues = () => Object.fromEntries([...document.querySelectorAll('#plcFields [data-key]')].map(x => [x.dataset.key, x.type === 'checkbox' ? String(x.checked) : x.value]));
/* A value typed in an older version may differ in case or in the slash at the end. One that is not on the list stays visible. */
function plugOptions(list, value) {
  const bare = x => x.trim().replace(/[\\/]+$/, '').toLowerCase(), now = value && list.find(x => bare(x) === bare(value));
  return `<option value="">Pierwszy z listy${list.length ? ` (${esc(list[0])})` : ''}</option>` + (value && !now ? `<option selected value="${esc(value)}">${esc(value)}${list.length ? ' – nie ma na liście' : ''}</option>` : '') + list.map(x => `<option value="${esc(x)}" ${x === now ? 'selected' : ''}>${esc(x)}</option>`).join('');
}
let plugAsk = 0;
/* Asks with what is typed now, so the lists are there before the first save. */
async function plugLists() {
  const mine = ++plugAsk, hint = $('#plcHint'), fields = [...document.querySelectorAll('#plcFields select')]; hint.textContent = ''; if (!fields.length) return;
  hint.textContent = 'Wczytywanie list…';
  let lists = {}, text = '';
  try { lists = (await post('/admin/plugins/' + encodeURIComponent($('#plcForm').dataset.id) + '/choices', plugValues())).lists; } catch (x) { text = 'Listy są niedostępne: ' + x.message; }
  if (mine !== plugAsk) return;
  hint.textContent = text; fields.forEach(f => { f.innerHTML = plugOptions(lists[f.dataset.key] || [], f.value); });
}
$('#plcFields').addEventListener('change', e => { if (e.target.tagName !== 'SELECT') plugLists(); });
$('#plcForm').onsubmit = async e => {
  e.preventDefault(); const b = e.submitter, body = plugValues();
  b.disabled = true; $('#plcMsg').textContent = '';
  try { const r = await api('/admin/plugins/' + encodeURIComponent(e.target.dataset.id) + '/settings', { method: 'PUT', body }); if (r.error) $('#plcMsg').textContent = r.error; else { $('#plConfig').close(); notice('Zapisano.'); } }
  catch (x) { $('#plcMsg').textContent = x.message; } finally { b.disabled = false; load(true); }
};
/* The pages of plugins show in the menu only while somebody is around Pluginy. */
function openSub() { const on = view === 'plugins' || view === 'plugin'; $('#rail a[href="#plugins"]').classList.toggle('unfolded', on); document.querySelectorAll('#rail .sub-link').forEach(a => { a.hidden = !on; }); }
/* A page written by a plugin. It lives in a frame without access to the panel, and can only ask its own plugin. */
function pageLinks() {
  document.querySelectorAll('#rail .sub-link').forEach(a => a.remove());
  $('#rail a[href="#plugins"]').classList.toggle('has-sub', plugs.some(p => p.page));
  $('#rail a[href="#plugins"]').insertAdjacentHTML('afterend', plugs.filter(p => p.page).map(p => `<a class="sub-link" href="#plugin:${esc(p.id)}" aria-current="${view === 'plugin' && pageId === p.id ? 'page' : 'false'}"><span>${esc(p.name)}</span></a>`).join('')); openSub();
}
const FRAME = `<script>(()=>{
const send=m=>parent.postMessage({kinora:1,...m},'*'),size=()=>send({height:Math.ceil(document.documentElement.getBoundingClientRect().height)});
document.addEventListener('submit',e=>e.preventDefault());
document.addEventListener('click',e=>{const b=e.target.closest('[data-action]');if(!b)return;e.preventDefault();const values={};if(b.form){if(!b.form.reportValidity())return;new FormData(b.form).forEach((v,k)=>{if(typeof v==='string')values[k]=v})}if(b.name)values[b.name]=b.value;b.disabled=true;send({action:b.dataset.action,values})});
addEventListener('DOMContentLoaded',()=>{new ResizeObserver(size).observe(document.documentElement);size()});
})()<\/script>`;
/* Always a new frame: a changed srcdoc can get lost in the browser, and it fills the Back button. */
function showFrame(html) { const old = $('#ppFrame'), f = old.cloneNode(); f.srcdoc = html; old.replaceWith(f); }
async function openPage(action = '', values = {}) {
  const id = pageId; clearTimeout(pageTimer);
  try {
    const r = await post(`/admin/plugins/${encodeURIComponent(id)}/page`, { action, values }); if (view !== 'plugin' || pageId !== id) return;
    $('#ppTitle').textContent = r.name; $('#ppMsg').textContent = ''; document.title = r.name + ' – Kinora';
    showFrame(`<!doctype html><html lang="pl" data-theme="${esc(document.documentElement.dataset.theme || '')}"><head><meta charset="utf-8"><base target="_blank"><link rel="stylesheet" href="${location.origin}/assets/app.css"><style>html,body{background:transparent;min-height:0}</style>${FRAME}</head><body>${r.html}</body></html>`);
    const again = +/\sdata-refresh="(\d+)"/.exec(r.html)?.[1]; if (again) pageTimer = setTimeout(() => openPage(), Math.max(2, again) * 1000);
  } catch (x) { if (view === 'plugin' && pageId === id) { $('#ppMsg').textContent = x.message; if (action) showFrame($('#ppFrame').srcdoc); } }
}
LOAD.plugin = () => { if ($('#ppFrame').dataset.id !== pageId) { $('#ppFrame').dataset.id = pageId; showFrame(''); $('#ppTitle').textContent = 'Plugin'; } return openPage(); };
addEventListener('message', e => {
  if (e.source !== $('#ppFrame').contentWindow || !e.data?.kinora || view !== 'plugin') return;
  if (e.data.height) $('#ppFrame').style.height = Math.min(20000, Math.max(80, +e.data.height || 0)) + 'px';
  else if (typeof e.data.action === 'string') openPage(e.data.action, Object.fromEntries(Object.entries(e.data.values || {}).map(([k, v]) => [k, String(v)])));
});
$('#plAdd').onclick = () => { $('#plMsg').textContent = ''; $('#plUrlForm').reset(); $('#plFileForm').reset(); $('#plInstall').showModal(); };
async function plugInstall(btn, fn) {
  const m = $('#plMsg'); m.className = 'pre muted'; m.textContent = 'Budowanie pluginu…'; btn.disabled = true;
  try { const r = await fn(); $('#plInstall').close(); notice(r.error ? `${r.name}: ${r.error}` : `${r.updated ? 'Zaktualizowano' : 'Dodano'}: ${r.name} ${r.version}.${r.enabled ? '' : ' Teraz możesz go włączyć.'}`, !!r.error); load(true); }
  catch (x) { m.className = 'pre err'; m.textContent = x.message; } finally { btn.disabled = false; }
}
actions('#plReady', { ready: (d, b) => plugInstall(b, () => post('/admin/plugins/examples/' + d.id)) });
$('#plUrlForm').onsubmit = e => { e.preventDefault(); plugInstall(e.submitter, () => post('/admin/plugins/install', { url: $('#plUrl').value.trim() })); };
$('#plFileForm').onsubmit = e => { e.preventDefault(); const f = $('#plFile').files[0]; if (f) plugInstall(e.submitter, () => api('/admin/plugins/upload?name=' + encodeURIComponent(f.name), { method: 'POST', raw: f })); };

LOAD.keys = async () => {
  const [k, u] = await Promise.all([api('/admin/api-keys'), api('/admin/users')]);
  $('#keyUser').innerHTML = u.users.filter(x => x.enabled && canManage(x)).map(x => `<option value="${x.id}" ${x.id === me.userId ? 'selected' : ''}>${esc(x.displayName)}</option>`).join('');
  const locked = new Set(u.users.filter(x => !canManage(x)).map(x => x.username));
  $('#keyList').innerHTML = k.keys.map(x => { const dead = x.revoked || date(x.expiresUtc) < new Date(); return `<div class="card item"><strong class="txt">${esc(x.label)}</strong><span class="muted">${esc(x.username)} · utworzony ${esc(when(x.createdUtc))}${dead ? '' : ' · ważny do ' + date(x.expiresUtc).toLocaleDateString('pl-PL')}</span>${dead ? `<span class="warn">${x.revoked ? 'Unieważniony' : 'Wygasł'}</span>` : locked.has(x.username) ? '' : `<button class="pill" data-act="revoke" data-id="${x.id}" data-name="${esc(x.label)}">Unieważnij</button>`}</div>`; }).join('') || '<p class="card empty">Nie ma jeszcze żadnych kluczy.</p>';
  $('#docAddress').textContent = location.host;
  $('#docCurl').textContent = `curl -H "Authorization: Bearer KLUCZ" ${location.origin}/api/v1/server/capabilities`;
};
$('#keyForm').onsubmit = async e => { e.preventDefault(); const r = await run(e.submitter, () => post('/admin/api-keys', { label: $('#keyName').value.trim(), userId: +$('#keyUser').value })); if (r) { $('#keyName').value = ''; $('#keyValue').textContent = r.apiKey; $('#keyNew').hidden = false; load(true); } };
$('#keyCopy').onclick = async () => {
  const el = $('#keyValue'); /* clipboard API is unavailable over plain HTTP */
  try { await navigator.clipboard.writeText(el.textContent); } catch { const s = getSelection(), r = document.createRange(); r.selectNodeContents(el); s.removeAllRanges(); s.addRange(r); if (!document.execCommand('copy')) return notice('Klucz jest zaznaczony. Skopiuj go skrótem Ctrl+C.'); }
  notice('Klucz skopiowany.');
};
actions('#keyList', { revoke: async d => { if (await ask(`Unieważnić klucz ${d.name}? Aplikacja straci dostęp.`, 'Unieważnij')) { await run(null, () => del('/admin/api-keys/' + d.id), 'Klucz unieważniony.'); load(true); } } });
$('#docs').ontoggle = async e => { if (e.target.open && !$('#docList').innerHTML) { const d = await run(null, () => api('/openapi')); if (d) $('#docList').innerHTML = d.endpoints.map(x => `<div class="entry"><code class="txt">${esc(x.method)} /api/v1${esc(x.path)}</code><span class="muted">${esc(x.description)}</span></div>`).join(''); } };

/* ---------- updates ---------- */
const PACKED = { install: 'Instalacja', rollback: 'Przywrócenie' };
LOAD.updates = async () => {
  const [c, s, r, h] = await Promise.all([api('/admin/updates/config'), api('/admin/updates/staged'), api('/admin/updates/rollback-points'), api('/admin/updates/history')]);
  $('#uVersion').textContent = c.currentVersion; if (document.activeElement !== $('#uFeed')) $('#uFeed').value = c.manifestUrl;
  const file = (x, act, label) => `<div class="entry"><span class="txt">${esc(x.fileName)}<small>${esc(when(x.createdUtc))} · ${bytes(x.sizeBytes)}</small></span><button class="pill" data-act="${act}" data-file="${esc(x.fileName)}">${label}</button></div>`;
  $('#uStaged').innerHTML = s.items.map(x => file(x, 'install', 'Zainstaluj')).join('') || empty('Brak pobranych paczek.');
  $('#uRollback').innerHTML = r.items.map(x => file(x, 'rollback', 'Przywróć')).join('') || empty('Brak zapisanych wersji.');
  $('#uHistory').innerHTML = h.items.map(x => `<div class="entry"><span class="when">${esc(when(x.createdUtc))}</span><span class="txt">${PACKED[x.operation] || esc(x.operation)}: ${esc(x.versionOrPoint)}</span><span class="${x.result === 'success' ? 'accent' : 'warn'}">${x.result === 'success' ? 'Udane' : 'Nieudane'}</span></div>`).join('') || empty('Nie było jeszcze aktualizacji.');
};
$('#feedForm').onsubmit = e => { e.preventDefault(); run(e.submitter, () => post('/admin/updates/config', { manifestUrl: $('#uFeed').value.trim() }), 'Zapisano źródło wydań.'); };
$('#uCheck').onclick = async e => { const d = await run(e.currentTarget, () => api('/admin/updates/check')); if (!d) return; $('#uResult').innerHTML = `<div class="entry"><span class="txt">${d.updateAvailable ? `Dostępna wersja ${esc(d.availableVersion)}` : 'Masz najnowszą wersję.'}${d.notes ? `<small>${esc(d.notes)}</small>` : ''}</span>${d.updateAvailable ? '<button type="button" class="pill main" data-act="stage">Pobierz paczkę</button>' : ''}</div>`; };
actions('#uResult', { stage: async (_, b) => { if (await run(b, () => post('/admin/updates/stage'), 'Paczka pobrana i sprawdzona.')) load(true); } });
actions('#uStaged', { install: async (d, b) => { if (await ask(`Zainstalować ${d.file}? Serwer uruchomi się ponownie.`, 'Zainstaluj')) { await run(b, () => post('/admin/updates/install', { fileName: d.file }), 'Aktualizacja zainstalowana.'); load(true); } } });
actions('#uRollback', { rollback: async (d, b) => { if (await ask(`Przywrócić ${d.file}? Serwer uruchomi się ponownie.`, 'Przywróć')) { await run(b, () => post('/admin/updates/rollback', { fileName: d.file }), 'Przywrócono poprzednią wersję.'); load(true); } } });

/* ---------- log ---------- */
const logLevel = choices('#logLevel', [['', 'Wszystko'], ['warning', 'Ostrzeżenia'], ['error', 'Błędy']], '', () => load()), LV = { information: ['Informacja', 'accent'], warning: ['Ostrzeżenie', 'warn'], error: ['Błąd', 'err'] }; let logTimer;
LOAD.log = async () => {
  const d = await api('/admin/events?' + new URLSearchParams({ limit: 300, level: logLevel.value, category: $('#logCat').value, q: $('#logQuery').value.trim() }));
  $('#logList').innerHTML = d.items.map(x => { const [n, c] = LV[x.level] || [x.level, 'muted']; return `<div class="entry"><span class="when">${esc(when(x.createdUtc))}</span><span class="lvl ${c}">${esc(n)}</span><span class="txt">${esc(x.title)}${x.detail ? `<small>${esc(x.detail)}</small>` : ''}</span></div>`; }).join('') || empty('Brak wpisów dla tych filtrów.');
};
$('#logCat').onchange = () => load();
$('#logQuery').oninput = () => { clearTimeout(logTimer); logTimer = setTimeout(load, 300); };

/* ---------- appearance and backups ---------- */
const COLORS = [['violet', 'Fioletowy', '#9b35e8'], ['blue', 'Niebieski', '#2563eb'], ['teal', 'Morski', '#0f766e'], ['green', 'Zielony', '#15803d'], ['orange', 'Pomarańczowy', '#c2410c'], ['red', 'Czerwony', '#dc2626'], ['pink', 'Różowy', '#db2777']];
$('#colors').innerHTML = COLORS.map(([id, l, c]) => `<button class="swatch" data-act="${id}" aria-label="${l}" title="${l}" style="background:${c}"></button>`).join('');
function theme(id) { document.documentElement.dataset.theme = id; localStorage.setItem('kinora_theme', id); document.querySelectorAll('.swatch').forEach(b => b.setAttribute('aria-pressed', String(b.dataset.act === id))); $('meta[name=theme-color]').content = getComputedStyle(document.documentElement).getPropertyValue('--bg').trim(); }
theme(document.documentElement.dataset.theme);
actions('#colors', Object.fromEntries(COLORS.map(([id]) => [id, () => theme(id)])));
const SOURCE = { manual: 'ręczna', automatic: 'automatyczna', prerestore: 'przed przywróceniem' };
function showCopy(c) {
  if (document.activeElement !== $('#copyFolder')) $('#copyFolder').value = c.folder;
  const s = $('#copyState'); s.className = 'small pre ' + (c.error ? 'err' : c.lastUtc ? 'accent' : 'muted');
  s.textContent = !c.folder ? 'Wyłączona.' : c.error ? 'Ostatnia kopia się nie udała. ' + c.error : c.lastUtc ? 'Działa. Ostatnia: ' + when(c.lastUtc) : 'Jeszcze nic nie skopiowano.';
}
$('#copyForm').onsubmit = e => { e.preventDefault(); $('#copyState').className = 'small pre muted'; $('#copyState').textContent = 'Sprawdzam folder…'; run(e.submitter, async () => {
  try { const c = await api('/admin/backups/copy', { method: 'PUT', body: { folder: $('#copyFolder').value.trim() } }); $('#copyFolder').blur(); showCopy(c); load(true); }
  catch (x) { $('#copyState').className = 'small pre err'; $('#copyState').textContent = x.message; }
}); };
LOAD.settings = async () => {
  if (me.owner) api('/admin/backups/copy').then(showCopy).catch(() => {});
  const d = await api('/admin/backups'); $('#backupAge').textContent = d.items.length ? 'Ostatnia: ' + when(d.items[0].createdUtc) : 'Nie ma jeszcze żadnej kopii.';
  $('#backups').innerHTML = d.items.map(x => `<div class="entry"><span class="txt">${esc(when(x.createdUtc))}<small>${esc(SOURCE[x.source] || x.source)} · ${bytes(x.sizeBytes)}</small></span><span class="row owner-only"><button class="pill" data-act="get" data-file="${esc(x.fileName)}">Pobierz</button><button class="pill" data-act="restore" data-file="${esc(x.fileName)}" data-when="${esc(when(x.createdUtc))}">Przywróć</button><button class="pill" data-act="drop" data-file="${esc(x.fileName)}" data-when="${esc(when(x.createdUtc))}">Usuń</button></span></div>`).join('') || empty('Tutaj pojawią się kopie bazy.');
};
async function makeBackup(btn) { if (await run(btn, () => post('/admin/backups'), r => `Utworzono kopię zapasową (${bytes(r.sizeBytes)}).${r.copied ? '' : ' Nie trafiła jednak na drugi komputer.'}`)) load(true); }
$('#backupNow').onclick = e => makeBackup(e.currentTarget);
const backupUrl = f => '/admin/backups/' + encodeURIComponent(f);
actions('#backups', {
  get: (d, b) => run(b, async () => { const r = await fetch('/api/v1' + backupUrl(d.file) + '/download', { headers: { Authorization: 'Bearer ' + token() } }); if (!r.ok) throw Error('Nie udało się pobrać kopii.'); const u = URL.createObjectURL(await r.blob()), a = document.createElement('a'); a.href = u; a.download = d.file; a.click(); setTimeout(() => URL.revokeObjectURL(u), 1000); }),
  restore: async (d, b) => { if (await ask(`Przywrócić kopię z: ${d.when}? Zastąpi obecną bazę, a jej stan zapiszemy jako osobną kopię.`, 'Przywróć kopię')) { await run(b, () => post(backupUrl(d.file) + '/restore'), 'Kopia przywrócona. Zalecany jest restart serwera.'); load(true); } },
  drop: async (d, b) => { if (await ask(`Usunąć kopię z: ${d.when}?`, 'Usuń kopię')) { await run(b, () => del(backupUrl(d.file)), 'Kopia usunięta.'); load(true); } }
});

/* ---------- first run ---------- */
let step = 0; const steps = [...document.querySelectorAll('[data-step]')];
function setupLib(name = '', type = 'movies') {
  const d = document.createElement('div'); d.className = 'card pad stack lib-row';
  d.innerHTML = `<div class="fields"><label class="field">Nazwa<input class="n" value="${esc(name)}"></label><label class="field">Typ<select class="ty">${TYPES.map(([v, l]) => `<option value="${v}" ${v === type ? 'selected' : ''}>${l}</option>`).join('')}</select></label><button type="button" class="pill">Usuń</button></div><label class="field">Foldery na serwerze<textarea class="p" rows="2" placeholder="/media/filmy"></textarea></label>`;
  $('button', d).onclick = () => d.remove(); $('#setupLibs').append(d);
}
const setupLibs = () => [...document.querySelectorAll('.lib-row')].map(r => ({ name: $('.n', r).value.trim(), type: $('.ty', r).value, paths: $('.p', r).value.split('\n').map(x => x.trim()).filter(Boolean) }));
function setupShow() {
  steps.forEach((s, i) => { s.hidden = i !== step; }); $('#setupStep').textContent = `Krok ${step + 1} z ${steps.length}`; $('#setupBar').style.width = (step + 1) / steps.length * 100 + '%'; $('#setupBack').disabled = !step; $('#setupNext').textContent = step === steps.length - 1 ? 'Zapisz i uruchom' : 'Dalej'; $('#setupError').textContent = '';
  if (step === 4) $('#setupSummary').textContent = `Serwer „${$('#setupName').value.trim()}”, administrator ${$('#setupUser').value.trim()}, bibliotek: ${setupLibs().filter(l => l.paths.length).length}.`;
}
function setupInit(s) { if (s.serverName) $('#setupName').value = s.serverName; if (!document.querySelector('.lib-row')) { setupLib('Filmy', 'movies'); setupLib('Seriale', 'series'); } setupShow(); }
function setupProblem() {
  if (step === 0 && !$('#setupName').value.trim()) return 'Podaj nazwę serwera.';
  if (step === 1) { const bad = setupLibs().find(l => l.paths.length && !l.name); if (bad) return 'Podaj nazwę biblioteki z folderem ' + bad.paths[0] + '.'; }
  if (step === 3) { if (!/^[a-zA-Z0-9._-]{3,40}$/.test($('#setupUser').value.trim())) return 'Login musi mieć 3–40 znaków: litery, cyfry, kropka, myślnik lub podkreślenie.'; if ($('#setupPass').value.length < 12) return 'Hasło musi mieć co najmniej 12 znaków.'; if ($('#setupPass').value !== $('#setupPass2').value) return 'Hasła nie są takie same.'; }
  return '';
}
$('#setupAddLib').onclick = () => setupLib();
$('#setupBack').onclick = () => { if (step) { step--; setupShow(); } };
$('#setupForm').onsubmit = async e => {
  e.preventDefault(); const p = setupProblem(); if (p) { $('#setupError').textContent = p; return; }
  if (step < steps.length - 1) { step++; setupShow(); return; }
  const b = $('#setupNext'); b.disabled = true;
  try {
    await post('/setup/complete', { serverName: $('#setupName').value.trim(), libraries: setupLibs().filter(l => l.name && l.paths.length), tmdbApiKey: $('#setupTmdb').value.trim() || null, metadataLanguage: $('#setupLang').value, startScan: $('#setupScan').checked, adminUsername: $('#setupUser').value.trim(), adminPassword: $('#setupPass').value });
    $('#gateUser').value = $('#setupUser').value.trim(); $('#setupPass').value = $('#setupPass2').value = ''; showLogin('Serwer jest skonfigurowany. Zaloguj się nowym kontem.'); $('#gatePass').focus();
  } catch (x) { $('#setupError').textContent = x.message; } finally { b.disabled = false; }
};

start();
