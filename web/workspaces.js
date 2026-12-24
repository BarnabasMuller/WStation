'use strict';
/* Munkaterületek (3.0 – 2.3): választó a fejlécben, váltás újratöltés nélkül, új munkaterület, átnevezés, törlés.
   A kérések és időzítők munkaterülethez kötése (WS, wsEpoch, onWsReset): app.js. */

let WORKSPACES = [{ id: 'alap', name: '', base: true, attached: false }];
let WS_SWITCHING = false, WS_WANT = null;   // folyamatban lévő váltás; közben kért újabb cél (a legutolsó számít)
let WS_BROKEN = null;                       // a sérült nyilvántartás félretett fájljának neve (sáv a lap tetején)

const wsInfo = id => WORKSPACES.find(w => w.id === id);
function wsIsBase() { const w = wsInfo(WS); return w ? w.base : WS === 'alap'; }
// a kijelzett név: az alap munkaterület gyári neve a felület nyelvén, minden más a felhasználó szövege
const wsName = w => w.base && w.name === 'Alap' ? tr('Alap') : w.name;
const macrotask = () => new Promise(r => setTimeout(r, 0));

function setWorkspaces(r) {
  WORKSPACES = r.workspaces;
  if (r.corruptCopy && WS_BROKEN === null) { WS_BROKEN = r.corruptCopy; showWsNotice(); }
  renderWsPicker(); renderWorkspaces();
}
async function loadWorkspaces() {
  try { const r = await api('/api/sys/workspaces', { process: true }); WS = r.selected; setWorkspaces(r); }
  catch (e) { logError(e); }   // a lista nélkül az alap munkaterület nyílik; a hibát a betöltés (start) mutatja
}

// ------------------------------------------------------------------ a felület kiinduló állapota
// Az index.html állandó elemeinek gyerekei, attribútumai és mezőértékei induláskor. Váltáskor ide áll vissza minden, így az előző
// munkaterület adata nem maradhat egy mezőben (és nem mentődhet az újba). A csomópontok ugyanazok: az eseményfigyelőik megmaradnak.
const WS_SNAP = [];
// nem a munkaterülethez tartozó részek: párbeszédablakok, a választó, a nyelvek listája, a program frissítése
const WS_SNAP_SKIP = '#overlay, #cdlg, #modal, #toast, #wsBox, #btnBell, #langSel, #updateBanner, #wsNotice, #wsList, script';
const wsAttrs = el => [...el.attributes].filter(a => !a.name.startsWith('data-i18n')).map(a => [a.name, a.value]);
function wsSnapshot() {
  WS_SNAP.length = 0;
  const walk = el => {
    if (el.matches(WS_SNAP_SKIP)) return;
    const s = { el, nodes: [...el.childNodes], attrs: wsAttrs(el) };
    if (el.matches('input, select, textarea')) { s.value = el.value; s.checked = el.checked; }
    WS_SNAP.push(s);
    [...el.children].forEach(walk);
  };
  [...document.body.children].forEach(walk);
}
function wsRestoreDom() {
  for (const s of WS_SNAP) {
    const el = s.el;
    if (el.childNodes.length !== s.nodes.length || s.nodes.some((n, i) => el.childNodes[i] !== n)) el.replaceChildren(...s.nodes);
    const want = new Map(s.attrs);
    wsAttrs(el).forEach(([k]) => { if (!want.has(k)) el.removeAttribute(k); });
    want.forEach((v, k) => { if (el.getAttribute(k) !== v) el.setAttribute(k, v); });
  }
  // a mezők a végén: a legördülők értéke csak a visszaállított elemekkel érvényes
  for (const s of WS_SNAP) if (s.value !== undefined && s.el.type !== 'file') { s.el.value = s.value; s.el.checked = s.checked; }
}

// ------------------------------------------------------------------ váltás
// nyitott, nem mentett űrlap a mostani nézetben
function wsUnsaved() {
  return MODAL_DIRTY || !!document.querySelector('.settings .unsaved') || !$('fEditor').classList.contains('hidden') ||
    !!($('pgForm') && $('pgForm').children.length) || WS_TYPED;
}
// kitöltött, de még nem rögzített bejegyzés (kerti napló, futás, öntözés): gépeléskor igaz, a rögzítés (app.js post) és a váltás törli
let WS_TYPED = false;
onWsReset(() => { WS_TYPED = false; });
document.addEventListener('input', e => { if (e.target.closest && e.target.closest('#dText, #dAmount, #logWho, #logWhen, #logInt, #logLayers, #logFeel, .irr-sched, .water-card .w-amount')) WS_TYPED = true; });
const confirmLeave = async () => !wsUnsaved() || askConfirm('Munkaterületet váltasz? Van nem mentett változásod.', { sub: 'A megkezdett, nem mentett űrlap tartalma elvész. A mostani munkaterület mentett adatai megmaradnak.', ok: 'Váltás mentés nélkül', cancel: 'Nem váltok' });
// minden függő írás menjen ki, és érjen célba a mostani munkaterületen; false, ha nem sikerült
async function wsSettle() {
  const t0 = Date.now();
  for (;;) {
    if (!(await flushUi())) return false;
    // makrofeladat-határ: a már megérkezett válaszok folytatása lefut, mielőtt döntünk
    await macrotask();
    const waited = Date.now() - t0;
    // egy folyamatban lévő olvasásból is lehet írás (pl. a Letöltő nyelvének igazítása): rövid ideig arra is várunk
    if (!uiTimer && !wsWrites && (!wsReads || waited > 1500)) return true;
    if (waited > 10000) return false;
    await new Promise(r => setTimeout(r, 25));
  }
}
// a mostani munkaterület elengedése: innen a végéig nincs várakozás, így más kód nem futhat közbe
function wsLeave(id) {
  wsEpoch++; wsReads = wsWrites = 0;
  wsAbort.abort(); wsAbort = new AbortController();
  WS = id;
  ALL_CHARTS.forEach(c => { if (!c.isDisposed()) c.dispose(); }); ALL_CHARTS.clear();
  WS_RESETS.forEach(f => f());
  wsRestoreDom();
}
const wsSelect = id => post('/api/sys/workspaces/select', { id }, { process: true });

// Váltás a megadott munkaterületre. true, ha a végén az a látható. force: a nem mentett űrlapról már döntött a felhasználó
async function switchWorkspace(id, force) {
  if (WS_SWITCHING) { WS_WANT = id; return false; }
  if (id === WS) return true;
  WS_SWITCHING = true;
  try {
    if (!force && !(await confirmLeave())) return false;
    WS_WANT = id;
    while (WS_WANT !== null && WS_WANT !== WS) { const next = WS_WANT; WS_WANT = null; if (!(await switchTo(next))) return false; }
    return WS === id;
  } finally { WS_SWITCHING = false; WS_WANT = null; renderWsPicker(); renderWorkspaces(); overlayWsPicker(); }
}
async function switchTo(id) {
  const from = WS, tab = currentTab, fromBase = wsIsBase();
  // a takaró alatt a felület nem kattintható és nem gépelhető, így váltás közben nem keletkezik új módosítás
  if (!$('modal').classList.contains('hidden')) closeModal();
  overlay('loading', 'Váltás másik munkaterületre…', '');
  setBackgroundInert(true);
  let left = false;
  const back = msg => { toast('⚠ ' + msg, 12000); return false; };
  const unselect = () => { if (fromBase) UI.workspace = from; wsSelect(from).catch(() => { }); };   // a szerver is tudja: a régi maradt látható
  try {
    if (!(await wsSettle())) return back('Nem váltottam munkaterületet, mert egy mentés vagy művelet még nem fejeződött be. Várd meg a végét, majd próbáld újra.');
    // a választás az alap munkaterület beállításai közé kerül; ha épp az alapban vagyunk, a memóriában lévő példány is ezt vigye tovább
    if (fromBase) UI.workspace = id;
    let ui, kept = true;
    try {
      kept = (await wsSelect(id)).ok;
      const r = await fetch(apiUrl('/api/ui', id), { cache: 'no-store' });
      ui = await r.json();
      if (!r.ok) throw new Error(ui.error || ('HTTP ' + r.status));
    } catch (e) {
      unselect();
      return back(tf('A munkaterület nem nyitható meg: {error}', { error: tr(e.message) }));
    }
    if (!(await wsSettle())) { unselect(); return back('Nem váltottam munkaterületet, mert egy mentés vagy művelet még nem fejeződött be. Várd meg a végét, majd próbáld újra.'); }
    wsLeave(id); left = true;
    setUi(ui);
    applyTheme(); applyFont(); await applyLang();
    if (!kept) toast('⚠ A választott munkaterületet nem tudtam megjegyezni: a program legközelebb az alapot nyitja meg.', 12000);
  } finally {
    setBackgroundInert(false);
    if (!left) hideSwitchOverlay();
    renderWsPicker();
  }
  enterView(tab);
  return true;
}
// megszakadt váltás után: vissza a régi nézethez (ha annak nem volt még adata, a saját takarója kell)
function hideSwitchOverlay() { if (META) overlay('hide'); else start(); }

// ------------------------------------------------------------------ választó (fejléc, és több munkaterületnél a teljes képernyős üzenet)
const wsOptions = () => WORKSPACES.map(w => '<option class="notr" value="' + w.id + '"' + (w.id === WS ? ' selected' : '') + '>' + esc(wsName(w)) + '</option>').join('');
async function pickWorkspace(e) { const sel = e.target; if (!(await switchWorkspace(sel.value))) sel.value = WS; }
function renderWsPicker() {
  $('wsBox').classList.toggle('hidden', WORKSPACES.length < 2);
  $('wsSel').innerHTML = wsOptions(); $('wsSel').value = WS;
}
$('wsSel').addEventListener('change', pickWorkspace);
function overlayWsPicker() {
  const old = $('ovWs'); if (old) old.remove();
  if (WORKSPACES.length < 2 || WS_SWITCHING) return;
  $('ovActions').insertAdjacentHTML('afterend', '<div class="ov-ws" id="ovWs"><label>Másik munkaterület: <select class="sel" id="ovWsSel">' + wsOptions() + '</select></label></div>');
  $('ovWsSel').value = WS;
  $('ovWsSel').addEventListener('change', pickWorkspace);
}
// a nem alap munkaterületen másképp működő kártyák (ütemezés, riasztások, mappák)
function wsMarks() {
  const other = !wsIsBase();
  document.querySelectorAll('.settings > .card.ws-card').forEach(c => c.classList.toggle('ws-other', other));
  $('btnOpenBase').textContent = other ? 'A munkaterület mappája' : 'Programmappa';
}
function showWsNotice() {
  const b = $('wsNotice');
  b.innerHTML = '⚠ A munkaterületek listája sérült volt, ezért újat kezdtem, amelyben csak az alap munkaterület szerepel. A többi munkaterület adata megvan a munkateruletek mappában, nem nyúltam hozzá. A sérült lista félretett példánya: <code>' + esc('rendszer\\' + WS_BROKEN) + '</code> <button class="btn small" id="wsNoticeOk">Értem</button>';
  b.classList.remove('hidden');
  $('wsNoticeOk').addEventListener('click', () => b.classList.add('hidden'));
}

// ------------------------------------------------------------------ Beállítások › Munkaterületek
function renderWorkspaces() {
  const T = { open: 'Megnyitás', ren: 'Átnevezés', del: 'Törlés' };
  $('wsList').innerHTML = '<table class="dtable"><tbody>' + WORKSPACES.map(w => '<tr><td><b class="notr">' + esc(wsName(w)) + '</b></td><td>' +
    (w.id === WS ? '<span class="tag ok">most ezt látod</span> ' : '') + (w.base ? '<span class="tag mild">alap</span>' : '') + '</td><td class="nowrap">' +
    (w.id !== WS ? '<button class="btn small" data-wsopen="' + w.id + '">' + T.open + '</button> ' : '') +
    '<button class="btn small csakAdmin" data-wsren="' + w.id + '">' + T.ren + '</button>' + (w.base ? '' : ' <button class="btn small csakAdmin" data-wsdel="' + w.id + '">' + T.del + '</button>') + '</td></tr>').join('') + '</tbody></table>';
  $('wsList').querySelectorAll('[data-wsopen]').forEach(b => b.addEventListener('click', () => switchWorkspace(b.dataset.wsopen)));
  $('wsList').querySelectorAll('[data-wsren]').forEach(b => b.addEventListener('click', () => renameWorkspace(b.dataset.wsren)));
  $('wsList').querySelectorAll('[data-wsdel]').forEach(b => b.addEventListener('click', () => deleteWorkspace(b.dataset.wsdel)));
}
$('wsNew').addEventListener('click', newWorkspace);

const wsField = (id, label, input, hint) => '<div class="pl-row"><label for="' + id + '">' + label + '</label>' + input + (hint ? '<div class="hint">' + hint + '</div>' : '') + '<div class="perr" id="' + id + 'Err"></div></div>';
function wsNameError(name, selfId) {
  if (!name) return 'Adj nevet a munkaterületnek.';
  if (WORKSPACES.some(w => w.id !== selfId && w.name.toLowerCase() === name.toLowerCase())) return 'Már van ilyen nevű munkaterület.';
  return '';
}
const wsErr = (id, msg) => { $(id).classList.toggle('bad', !!msg); $(id + 'Err').textContent = msg ? '⚠ ' + msg : ''; return !!msg; };

// 2.4: a már használt kulcsok és állomások felajánlása. A teljes kulcs nem jut a felületre: a forrás munkaterület azonosítója megy vissza.
const wsNames = ids => ids.map(wsInfo).filter(Boolean).map(wsName).join(', ');
function wsKeyInput(keys) {
  const input = '<input class="inp" type="password" id="wsnKey" maxlength="64" autocomplete="new-password" spellcheck="false" style="width:min(100%,320px)"' + (keys.length ? ' aria-label="Másik API-kulcs"' : '') + '>';
  if (!keys.length) return input;
  return '<select class="sel ws-known" id="wsnKeySel">' + keys.map(k => '<option class="notr" value="' + k.from + '">' + esc(tf('Ugyanaz, mint itt: {names} (…{tail})', { names: wsNames(k.ids), tail: k.tail })) + '</option>').join('') +
    '<option value="">Másik kulcs megadása</option></select><div id="wsnKeyNew" class="ws-new hidden">' + input + '</div>';
}
function wsStationInput(stations) {
  const input = '<input class="inp" id="wsnStation" maxlength="32" spellcheck="false" style="width:200px;text-transform:uppercase" placeholder="pl. IBUDAP123"' + (stations.length ? ' aria-label="Másik állomás azonosítója"' : '') + '>';
  if (!stations.length) return input;
  return '<select class="sel ws-known" id="wsnStationSel"><option value="">Másik állomás megadása</option>' + stations.map(s => '<option class="notr" value="' + esc(s.id) + '">' +
    esc(tf('{station} (itt használod: {names})', { station: s.id + (s.place ? ' – ' + s.place : ''), names: wsNames(s.ids) })) + '</option>').join('') + '</select><div id="wsnStationNew" class="ws-new">' + input + '</div>';
}
async function newWorkspace() {
  $('wsNew').disabled = true;
  let known = { keys: [], stations: [] };
  try { known = await api('/api/sys/workspaces/known', { process: true }); } catch (e) { logError(e); }   // felajánlás nélkül is használható
  finally { $('wsNew').disabled = false; }
  $('wsNew').focus();   // a letiltás elvitte a fókuszt; bezáráskor ide tér vissza
  if (WS_SWITCHING || !$('modal').classList.contains('hidden')) return;
  openModal('<h2>Új munkaterület</h2><p>Egy munkaterület egy másik időjárás-állomás a saját adataival és beállításaival. A mostani adataidhoz nem nyúl.</p><form id="wsForm" autocomplete="off">' +
    wsField('wsnName', 'A munkaterület neve', '<input class="inp" id="wsnName" maxlength="60" style="width:min(100%,320px)" placeholder="pl. Nyaraló">', 'Ezen a néven választhatod ki a fejlécben. Később átírhatod.') +
    wsField('wsnKey', 'Az API-kulcs', wsKeyInput(known.keys), 'A Weather Underground oldalán, a saját fiókodban találod (Member Settings › API Keys). Általában 32 betű és szám.') +
    wsField('wsnStation', 'Az állomás azonosítója', wsStationInput(known.stations), 'Az állomásod Weather Underground-oldalának címében is benne van.') +
    '<div class="cal-warn" id="wsnStationUsed" role="status"></div>' +
    '<p class="hint">A nyelvet, a mértékegységeket, a témát és a betűméretet az alap munkaterülettől veszi át.</p>' +
    '<div class="row2"><button class="btn primary" id="wsnOk" type="submit">Létrehozás</button><button class="btn" id="wsnCancel" type="button">Mégse</button></div><div class="msg" id="wsnMsg" role="status"></div></form>');
  const keySel = $('wsnKeySel'), stSel = $('wsnStationSel');
  const stationNow = () => stSel && stSel.value || $('wsnStation').value.trim().toUpperCase();
  const refresh = () => {
    if (keySel) $('wsnKeyNew').classList.toggle('hidden', !!keySel.value);
    if (stSel) $('wsnStationNew').classList.toggle('hidden', !!stSel.value);
    const used = known.stations.find(s => s.id === stationNow());
    $('wsnStationUsed').innerHTML = used ? '<span class="notr">' + esc(tf('Ezt az állomást már használod itt: {names}. Ha újra felveszed, a mérései kétszer töltődnek le.', { names: wsNames(used.ids) })) + '</span>' : '';
  };
  // a rejtett mező korábbi hibája ne maradjon kint, ha közben egy korábbi értéket választott
  if (keySel) { document.querySelector('label[for="wsnKey"]').htmlFor = 'wsnKeySel'; keySel.addEventListener('change', () => { wsErr('wsnKey', ''); refresh(); if (!keySel.value) $('wsnKey').focus(); }); }
  if (stSel) { document.querySelector('label[for="wsnStation"]').htmlFor = 'wsnStationSel'; stSel.addEventListener('change', () => { wsErr('wsnStation', ''); refresh(); if (!stSel.value) $('wsnStation').focus(); }); }
  $('wsnStation').addEventListener('input', refresh);
  refresh();
  $('wsnName').focus();
  $('wsnCancel').addEventListener('click', requestCloseModal);
  $('wsForm').addEventListener('submit', async e => {
    e.preventDefault();
    const name = $('wsnName').value.trim(), from = keySel ? keySel.value : '', key = from ? '' : $('wsnKey').value.trim(), station = stationNow();
    const bad = [
      wsErr('wsnName', wsNameError(name, null)),
      wsErr('wsnKey', from || /^[A-Za-z0-9_-]{8,64}$/.test(key) ? '' : 'Az API-kulcs csak betűkből és számokból állhat (általában 32 karakter).'),
      wsErr('wsnStation', /^[A-Z0-9_-]{3,32}$/.test(station) ? '' : 'Az állomásazonosító csak betűkből és számokból állhat (pl. IBUDAP123).')
    ];
    if (bad.some(Boolean)) return;
    // a varázslóból átkerülve a mostani nézet nem mentett űrlapjai elvesznének: előbb kérdezünk, és csak utána hozzuk létre
    MODAL_DIRTY = false;
    if (!(await confirmLeave())) { MODAL_DIRTY = true; return; }
    const msg = $('wsnMsg'); msg.className = 'msg'; msg.textContent = 'Létrehozás…'; $('wsnOk').disabled = true;
    try {
      // az alap friss (még nem mentett) nyelvét, egységeit is vigye tovább
      await flushUi();
      const r = await post('/api/sys/workspaces', Object.assign({ name, stationId: station }, from ? { apiKeyFrom: from } : { apiKey: key }), { process: true });
      $('wsnKey').value = ''; closeModal(); $('modalBody').innerHTML = '';
      setWorkspaces(r);
      await switchWorkspace(r.created, true);
    } catch (err) {
      MODAL_DIRTY = true;
      if ($('wsnMsg')) { msg.className = 'msg err'; msg.textContent = '⚠ ' + err.message; $('wsnOk').disabled = false; } else toast('⚠ ' + err.message);
    }
  });
}

function renameWorkspace(id) {
  const w = wsInfo(id);
  openModal('<h2>Munkaterület átnevezése</h2><form id="wsForm">' + wsField('wsnName', 'A munkaterület neve', '<input class="inp" id="wsnName" maxlength="60" style="width:min(100%,320px)" value="' + esc(w.name) + '">', 'Csak a név változik, a mappa és az adatok nem.') +
    '<div class="row2"><button class="btn primary" type="submit">Mentés</button><button class="btn" id="wsnCancel" type="button">Mégse</button></div><div class="msg" id="wsnMsg" role="status"></div></form>');
  $('wsnName').focus(); $('wsnName').select();
  $('wsnCancel').addEventListener('click', requestCloseModal);
  $('wsForm').addEventListener('submit', async e => {
    e.preventDefault();
    const name = $('wsnName').value.trim();
    if (wsErr('wsnName', wsNameError(name, id))) return;
    try { setWorkspaces(await post('/api/sys/workspaces/rename', { id, name }, { process: true })); closeModal(); toast('Átnevezve.'); }
    catch (err) { $('wsnMsg').className = 'msg err'; $('wsnMsg').textContent = '⚠ ' + err.message; }
  });
}

async function deleteWorkspace(id) {
  const w = wsInfo(id);
  if (!(await askConfirm(tf('Törlöd ezt a munkaterületet: „{name}”?', { name: w.name }), {
    sub: w.attached ? 'Csak a listából kerül ki; a mappája és minden adata változatlanul megmarad a helyén.'
      : 'A munkaterület eltűnik a listából, de az adatai nem vesznek el: a mappája átnevezve megmarad a munkateruletek mappában (a neve „törölt_” kezdetű lesz).',
    ok: 'Munkaterület törlése', cancel: 'Mégse', danger: true }))) return;
  // a látott munkaterület törlése előtt az alapra váltunk (a függő mentések még kimennek)
  if (id === WS && !(await switchWorkspace(WORKSPACES.find(x => x.base).id))) return;
  try { setWorkspaces(await post('/api/sys/workspaces/delete', { id }, { process: true })); toast(w.attached ? 'A munkaterület kikerült a listából.' : 'A munkaterület törölve. A mappája átnevezve megmaradt.'); }
  catch (e) { toast('⚠ ' + e.message, 12000); }
}
