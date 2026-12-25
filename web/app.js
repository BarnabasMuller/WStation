'use strict';
/* WStation – felület */

let TZ = 'Europe/Budapest';   // a META-ból felülíródik (Beállítások › Helyszín › Időzóna)
// a hely neve a felületen (Beállítások › Helyszín; alapból az állomás WU-helyneve)
function placeName() { return (typeof META !== 'undefined' && META && (META.place || META.station)) || ''; }
const $ = id => document.getElementById(id);
const cssVar = n => getComputedStyle(document.documentElement).getPropertyValue(n).trim();
const H = 3600e3, D = 24 * H;

// ------------------------------------------------------------------ munkaterületek (3.0 – 2.3)
// Minden munkaterületi kérés a KÜLDÉSEKOR érvényes munkaterülethez kötődik (/api/ws/<azonosító>/…). Váltáskor nő a wsEpoch: ami a régi
// munkaterületre várt (válasz, időzítő, sleep), az soha nem folytatódik – így régi adat nem rajzolódhat ki, és nem mentődhet az újba.
// A modulok a munkaterülethez kötött változóikat a deklarációjuk mellett, onWsReset(…)-tel ürítik. A váltás maga: workspaces.js.
let WS = 'alap', wsEpoch = 0;
let wsWrites = 0, wsReads = 0;   // a mostani munkaterület folyamatban lévő kérései (a váltás megvárja őket)
let wsAbort = new AbortController();
const NEVER = () => new Promise(() => { });
const WS_RESETS = [];
function onWsReset(fn) { WS_RESETS.push(fn); }
// időzítő, amely munkaterület-váltás után nem fut le
function wsTimer(fn, ms) { const ep = wsEpoch; return setTimeout(() => { if (ep === wsEpoch) fn(); }, ms); }
// állandó elemre rajzoláskor feltett eseményfigyelőhöz: { signal: wsSignal() } – váltáskor lekerül
function wsSignal() { return wsAbort.signal; }
const sleep = async ms => { const ep = wsEpoch; await new Promise(r => setTimeout(r, ms)); if (ep !== wsEpoch) return NEVER(); };
// a kérés címe: '/api/sys/…' változatlan, minden más '/api/…' a munkaterületé
function apiUrl(path, ws) { return path.startsWith('/api/sys/') ? path : '/api/ws/' + (ws || WS) + path.slice(4); }

// ------------------------------------------------------------------ nyelv és formázók (a nyelv a Beállításokban állítható)
// a nyelvek a web/lang/<kód>.json fájlokból jönnek (i18n.js); itt csak a kód és a hozzá tartozó számformátum
function lang() { let u = null; try { u = UI; } catch (e) { } return (u && typeof u.lang === 'string' && /^[a-z]{2,3}(-[A-Za-z]{2})?$/.test(u.lang)) ? u.lang : 'hu'; }
function numLocale() {
  const L = lang();
  if (L === 'hu') return 'hu-HU';
  const m = typeof langMeta === 'function' ? langMeta(L) : {};
  try { return m.locale && Intl.NumberFormat.supportedLocalesOf([m.locale]).length ? m.locale : L; } catch (e) { return 'hu-HU'; }
}
const F = {};
function buildFormatters() {
  const L = numLocale();
  F.time = new Intl.DateTimeFormat(L, { timeZone: TZ, hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
  F.day = new Intl.DateTimeFormat(L, { timeZone: TZ, month: 'short', day: 'numeric' });
  F.dayY = new Intl.DateTimeFormat(L, { timeZone: TZ, year: 'numeric', month: 'short', day: 'numeric' });
  F.month = new Intl.DateTimeFormat(L, { timeZone: TZ, year: 'numeric', month: 'short' });
  F.full = new Intl.DateTimeFormat(L, { timeZone: TZ, year: 'numeric', month: 'short', day: 'numeric', weekday: 'short', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
  // a fejlécben és a „Ma” kártyán kiírt napnévvel (7.27: a „P” rövidítés rejtvény)
  F.fullL = new Intl.DateTimeFormat(L, { timeZone: TZ, year: 'numeric', month: 'short', day: 'numeric', weekday: 'long', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
  F.ymd = new Intl.DateTimeFormat('en-CA', { timeZone: TZ, year: 'numeric', month: '2-digit', day: '2-digit' });
  F.hour = new Intl.DateTimeFormat('en-GB', { timeZone: TZ, hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
}
buildFormatters();

function num(v, d = 1) {
  if (v === null || v === undefined || isNaN(v)) return '–';
  // valódi mínuszjel (−) a kötőjel helyett, mint a signed()-nál (7.23); a −0 helyett 0
  const s = Number(v).toLocaleString(numLocale(), { minimumFractionDigits: d, maximumFractionDigits: d });
  return /^-0([.,]0*)?$/.test(s) ? s.slice(1) : s.replace(/^-/, '−');
}
// egy nap akkor „teljes”, ha legalább ennyi része lefedett (mint a szerveren: DayStat.FullCoverage) – 8.6
const COV_FULL = 0.8;
// felhasználói szöveg (programnév, napló, kedvenc…): a fordítás csak akkor cseréli, ha egészében egy ismert kifejezés (6.7)
function ut(s) { return '<span class="ut">' + esc(s) + '</span>'; }
function esc(s) { return String(s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])); }
// időtartam egységesen (6.22): „55 perc”, „1 óra 49 perc”, 48 óra fölött „3 nap 4 óra”
function fmtDuration(min) {
  if (min == null || isNaN(min)) return '–';
  const m = Math.round(min);
  if (m < 60) return tf('{m} perc', { m });
  if (m < 48 * 60) { const h = Math.floor(m / 60), r = m % 60; return r ? tf('{h} óra {m} perc', { h, m: r }) : tf('{h} óra', { h }); }
  const d = Math.floor(m / 1440), h = Math.round((m % 1440) / 60); return h ? tf('{d} nap {h} óra', { d, h }) : tf('{d} nap', { d });
}
function signed(v, d = 1) { if (v === null || isNaN(v)) return '–'; return (v > 0 ? '+' : v < 0 ? '−' : '±') + num(Math.abs(v), d); }

function relTime(ms) {
  const m = Math.round((Date.now() - ms) / 60000);
  if (m < 1) return 'épp most';
  if (m < 60) return m + ' perce';
  const h = Math.round(m / 60);
  if (h < 48) return h + ' órája';
  return Math.round(h / 24) + ' napja';
}
function dayLabel(ms) {
  const today = F.ymd.format(Date.now()), d = F.ymd.format(ms);
  const y = F.ymd.format(Date.now() - D);
  if (d === today) return 'ma ' + F.time.format(ms);
  if (d === y) return 'tegnap ' + F.time.format(ms);
  return F.fullL.format(ms);
}

// ------------------------------------------------------------------ mértékegységek (belül mindig metrikus; csak a kijelzés vált)
function units() {
  const u = (typeof UI !== 'undefined' && UI.units) || {};
  return {
    temp: u.temp === 'F' ? 'F' : 'C',
    rain: u.rain === 'in' ? 'in' : 'mm',
    pres: u.pres === 'inHg' ? 'inHg' : 'hPa',
    wind: ['kmh', 'kn', 'bft', 'ms', 'mph'].includes(u.wind) ? u.wind : (UI && UI.windUnit) || (META && META.settings.windUnit === 'csomo' ? 'kn' : META && META.settings.windUnit === 'beaufort' ? 'bft' : 'kmh')
  };
}
// hőmérséklet (abszolút) és hőmérséklet-különbség
function tconv(c) { if (c == null || isNaN(c)) return null; return units().temp === 'F' ? c * 9 / 5 + 32 : c; }
function tdconv(c) { if (c == null || isNaN(c)) return null; return units().temp === 'F' ? c * 9 / 5 : c; }
function tlabel() { return units().temp === 'F' ? '°F' : '°C'; }
function ttext(c, dec = 1) { const v = tconv(c); return v == null ? '–' : num(v, dec) + ' ' + tlabel(); }
function tdtext(c, dec = 1) { const v = tdconv(c); return v == null ? '–' : num(v, dec) + ' ' + tlabel(); }
function tsigned(c, dec = 1) { const v = tdconv(c); return v == null ? '–' : signed(v, dec) + ' ' + tlabel(); }
// csapadék / vízmagasság (mm → inch: egy tizedessel több)
function rconv(mm) { if (mm == null || isNaN(mm)) return null; return units().rain === 'in' ? mm / 25.4 : mm; }
function rlabel() { return units().rain === 'in' ? 'in' : 'mm'; }
function rdec(dec) { return units().rain === 'in' ? dec + 1 : dec; }
function rtext(mm, dec = 1) { const v = rconv(mm); return v == null ? '–' : num(v, rdec(dec)) + ' ' + rlabel(); }
// küszöbérték kiírása (pl. ≥ 1 mm → ≥ 0,04 in)
function rthr(mm) { return units().rain === 'in' ? num(mm / 25.4, 2) + ' in' : num(mm, mm % 1 ? 1 : 0) + ' mm'; }
function rrlabel() { return units().rain === 'in' ? 'in/h' : 'mm/h'; }
function rrtext(mmh, dec = 1) { const v = rconv(mmh); return v == null ? '–' : num(v, units().rain === 'in' ? dec + 2 : dec) + ' ' + rrlabel(); }
// légnyomás (hPa → inHg: 0,02953)
function pconv(h) { if (h == null || isNaN(h)) return null; return units().pres === 'inHg' ? h * 0.0295300 : h; }
function plabel() { return units().pres === 'inHg' ? 'inHg' : 'hPa'; }
function pdec(dec) { return units().pres === 'inHg' ? dec + 1 : dec; }
function ptext(h, dec = 1) { const v = pconv(h); return v == null ? '–' : num(v, pdec(dec)) + ' ' + plabel(); }
function psigned(h, dec = 1) { const v = pconv(h); return v == null ? '–' : signed(v, pdec(dec)) + ' ' + plabel(); }

// általános mennyiség-átváltás: q = temp | tdiff | rain | rate | wind | pres | presd | gdd (más: változatlan)
const QTY = {
  temp: { c: v => tconv(v), l: () => tlabel(), d: d => d },
  tdiff: { c: v => tdconv(v), l: () => tlabel(), d: d => d },
  gdd: { c: v => tdconv(v), l: () => tf('{u}·nap', { u: tlabel() }), d: d => d },
  rain: { c: v => rconv(v), l: () => rlabel(), d: d => rdec(d) },
  rate: { c: v => rconv(v), l: () => rrlabel(), d: d => rdec(d) },
  wind: { c: v => wconv(v), l: () => wlabel(), d: d => (windUnit() === 'kmh' || windUnit() === 'mph') ? d : Math.max(1, d) },
  pres: { c: v => pconv(v), l: () => plabel(), d: d => pdec(d) },
  presd: { c: v => pconv(v), l: () => plabel(), d: d => pdec(d) },
  hours: { c: v => v, l: () => trWhole('óra'), d: () => 0 }
};
const UNIT_Q = { '°C': 'temp', 'mm': 'rain', 'mm/h': 'rate', 'km/h': 'wind', 'hPa': 'pres' };
function qv(q, v) { if (v == null || isNaN(v)) return null; return QTY[q] ? QTY[q].c(v) : v; }
function qu(q, unit) { return QTY[q] ? QTY[q].l() : (unit || ''); }
function qd(q, dec) { return QTY[q] ? QTY[q].d(dec) : dec; }
// visszaalakítás a kijelzett egységből a belső metrikusba (beviteli mezőkhöz)
function qback(q, x) {
  if (x == null || isNaN(x)) return null;
  const u = units();
  switch (q) {
    case 'temp': return u.temp === 'F' ? (x - 32) * 5 / 9 : x;
    case 'tdiff': case 'gdd': return u.temp === 'F' ? x * 5 / 9 : x;
    case 'rain': case 'rate': return u.rain === 'in' ? x * 25.4 : x;
    case 'pres': case 'presd': return u.pres === 'inHg' ? x / 0.0295300 : x;
    case 'wind': return ({ kn: x * 1.852, ms: x * 3.6, mph: x * 1.609344, bft: 0.836 * Math.pow(Math.max(0, x), 1.5) * 3.6 })[u.wind] || x;
  }
  return x;
}
function qtext(q, v, dec, unit) { const x = qv(q, v); return x == null ? '–' : num(x, qd(q, dec)) + (qu(q, unit) ? ' ' + qu(q, unit) : ''); }

// ------------------------------------------------------------------ betűméret (akadálymentesség)
// a kis betűk legalább UI.minFont px-esek; a közepesek arányosan nőnek, a nagy címek alig
function fs(px) {
  const m = (typeof UI !== 'undefined' && UI.minFont) || 0;
  if (!m) return px;
  if (px <= 13.5) return Math.max(px, m);
  if (px <= 16) return Math.max(px, m + 2);
  if (px <= 24) return Math.max(px, m + 6);
  return px;
}

// minden grafikon: fülváltáskor és ablakméret-váltáskor a láthatók átméreteződnek (6.8 – a rejtett fülön nem kapnak méretet)
const ALL_CHARTS = new Set();
function resizeVisibleCharts() {
  ALL_CHARTS.forEach(c => {
    if (c.isDisposed()) { ALL_CHARTS.delete(c); return; }
    const el = c.getDom();
    if (el && el.offsetParent !== null && el.clientWidth && c.getWidth() !== el.clientWidth) c.resize();
  });
}
window.addEventListener('resize', () => { clearTimeout(resizeVisibleCharts._t); resizeVisibleCharts._t = setTimeout(resizeVisibleCharts, 100); });

// sima görgő = oldalgörgetés a grafikonok fölött is; nagyítás csak Ctrl + görgővel (6.14).
// Az ECharts a vásznon elkapná a görgetést, ezért Ctrl nélkül a szülőn megállítjuk, mielőtt odaérne.
document.addEventListener('wheel', e => { if (!e.ctrlKey && e.target.closest && e.target.closest('[_echarts_instance_]')) e.stopPropagation(); }, { capture: true, passive: true });

// a grafikonok alap betűmérete (tengelyfeliratok stb.) is kövesse a beállítást
(function () {
  const init0 = echarts.init;
  echarts.init = function () {
    const c = init0.apply(this, arguments), so = c.setOption;
    ALL_CHARTS.add(c);
    c.setOption = function (o) {
      if (o && typeof o === 'object' && UI && UI.minFont) o.textStyle = Object.assign({ fontSize: fs(12) }, o.textStyle || {});
      if (o && typeof o === 'object' && typeof trOption === 'function') trOption(o, 0);
      const r = so.apply(this, arguments);
      // szöveges alternatíva a vásznon rajzolt grafikonnak (7.6): a címe, vagy a kártya / panel címe
      try {
        const dom = c.getDom(), ts = o && o.title ? (Array.isArray(o.title) ? o.title : [o.title]).map(t => String(t.text || '').replace(/\{\w+\|([^}]*)\}/g, '$1')).filter(Boolean) : [];
        const box = dom.closest('.card, .panel, .page'), h = box && box.querySelector('h2, h3');
        const name = ts.length ? ts.join(', ') : h ? h.textContent.replace(/ƒx|\?/g, '').trim() : '';
        if (name) { dom.setAttribute('role', 'img'); dom.setAttribute('aria-label', tf('Grafikon: {name}. A fontos számok a kártyákon szövegesen is megvannak.', { name })); }
      } catch (e) { }
      return r;
    };
    return c;
  };
})();

// ------------------------------------------------------------------ szél segédek
// szélcsend: 1 csomó alatt (Beaufort 0) – a Szél fül statisztikája és a fokozat neve ugyanezzel számol (9.3)
const CALM_KMH = 1.852;
const BFT_NAME = ['szélcsend', 'gyenge szellő', 'enyhe szél', 'gyenge szél', 'mérsékelt szél', 'élénk szél', 'erős szél',
  'igen erős szél', 'viharos szél', 'erős vihar', 'teljes vihar', 'orkánszerű vihar', 'orkán'];
// egész fokozat (a fokozat nevéhez): a tört érték kerekítve, ahogy az ƒx ablak is írja (9.3); szélcsend 1 csomó alatt
function beaufort(kmh) { if (kmh == null || isNaN(kmh)) return null; return kmh < CALM_KMH ? 0 : Math.max(1, Math.round(beaufortF(kmh))); }
function bftText(kmh) { const b = beaufort(kmh); return b == null ? '' : b + ' Bft (' + BFT_NAME[b] + ')'; }
// tört Beaufort: a WMO-képlet (v = 0,836 · B^1,5 m/s) megfordítva, legfeljebb 12
function beaufortF(kmh) { if (kmh == null || isNaN(kmh)) return null; return Math.min(12, Math.pow(Math.max(0, kmh / 3.6) / 0.836, 2 / 3)); }
function windUnit() { return units().wind; }
function wconv(kmh) {
  if (kmh == null || isNaN(kmh)) return null;
  switch (windUnit()) {
    case 'kn': return kmh / 1.852;
    case 'bft': return beaufortF(kmh);
    case 'ms': return kmh / 3.6;
    case 'mph': return kmh / 1.609344;
    default: return kmh;
  }
}
function wlabel() { return ({ kmh: 'km/h', kn: 'csomó', bft: 'Bft', ms: 'm/s', mph: 'mph' })[windUnit()]; }
// alapból: km/h és mph 1 tizedes (nagy értéknél egész), csomó, m/s és Bft 1 tizedes; a dec paraméter felülírja
function wdec(dec, kmh) { if (dec != null) return dec; const u = windUnit(); return u === 'kmh' || u === 'mph' ? (kmh >= 30 ? 0 : 1) : 1; }
function wtext(kmh, dec) { const v = wconv(kmh); return v == null ? '–' : num(v, wdec(dec, kmh)) + ' ' + wlabel(); }
const DIRS = ['É', 'ÉÉK', 'ÉK', 'KÉK', 'K', 'KDK', 'DK', 'DDK', 'D', 'DDNy', 'DNy', 'NyDNy', 'Ny', 'NyÉNy', 'ÉNy', 'ÉÉNy'];
// 8 égtáj (a kártyákra: a „KÉK”, „NyÉNy” fejtörő volt – 7.25); a 16-os lista minden második eleme, így a fordítás is jó
function dirText8(deg) { if (deg == null || isNaN(deg)) return '–'; return DIRS[(Math.round(((deg % 360) + 360) % 360 / 45) % 8) * 2]; }
function dirText(deg) { if (deg == null || isNaN(deg)) return '–'; return DIRS[Math.round(((deg % 360) + 360) % 360 / 22.5) % 16]; }
const MONTH_ADJ = ['januári', 'februári', 'márciusi', 'áprilisi', 'májusi', 'júniusi', 'júliusi', 'augusztusi', 'szeptemberi', 'októberi', 'novemberi', 'decemberi'];

// ------------------------------------------------------------------ API
// o.process: a program egészének szóló kérés (nyelvek, frissítés, munkaterületek) – a válasza munkaterület-váltás után is érvényes
// a szerver hibaválasza; az api jel: az üzenete kész mondat, a részletét a szerver naplózta (errors.js)
function apiError(r, j) { return Object.assign(new Error(j.error || ('HTTP ' + r.status)), { status: r.status, api: true }); }
async function api(path, o) {
  const ep = wsEpoch, bound = !(o && o.process), url = apiUrl(path), quiet = path === '/api/status';   // az állapot-lekérdezés folyamatos: nem várunk rá
  if (bound && !quiet) wsReads++;
  try {
    let r, j;
    for (let tries = 0; ; tries++) {
      r = await fetch(url, { cache: 'no-store' });
      j = await r.json();
      if (bound && ep !== wsEpoch) return NEVER();
      // betöltött nézetben az 503 (nincs betöltött adat) törzse állapot, nem adat: megvárjuk a betöltést, és újra kérdezünk.
      // Betöltött nézet nélkül (indulás, „nincs adat”) marad a régi működés: ott a start() figyeli az állapotot
      if (r.status !== 503 || !META || !bound || quiet) break;
      const loading = j.status === 'loading' || j.status === 'downloading';
      if (!loading || tries >= 3 || !(await waitLoaded())) throw new Error('Az adatok most nem olvashatók be. Várj egy kicsit, majd próbáld újra.');
    }
    if (!r.ok && r.status !== 503) throw apiError(r, j);
    return j;
  } catch (e) { if (bound && ep !== wsEpoch) return NEVER(); throw e; }
  finally { if (bound && !quiet && ep === wsEpoch) wsReads--; }
}
// közös várakozás a szerver betöltésére (több egyszerre váró kérésnek is egy lekérdezés); true, ha az adat kész
let wsLoadWait = null;
function waitLoaded() {
  if (!wsLoadWait) wsLoadWait = (async () => {
    const own = $('busy').classList.contains('hidden'), end = Date.now() + 35 * 60000;   // a letöltés legfeljebb 30 perc
    try {
      while (Date.now() < end) {
        const s = await api('/api/status');
        if (s.status !== 'loading' && s.status !== 'downloading') return s.status === 'ready';
        if (own) setBusy('Betöltés…');
        await sleep(400);
      }
      return false;
    } finally { wsLoadWait = null; if (own) setBusy(null); }
  })();
  return wsLoadWait;
}
// ------------------------------------------------------------------ szerep és képességek (4.2, /api/sys/info)
let ROLE = 'admin', CAPS = new Set();
const isAdmin = () => ROLE === 'admin';
const can = c => CAPS.has(c);
// amit néző is küldhet (a RouteTable-lel teszt veti össze): a saját felületbeállításai és a munkaterület-választása
const NEZO_POST = ['/api/ui', '/api/sys/workspaces/select', '/api/sys/notifications/read', '/api/sys/clienterror'];
// A módosító vezérlők a csakAdmin osztályt kapják (index.html, a kirajzolt részek), a CSS rejti el őket; a data-kepesseg a gazda képességéhez köt.
function applyRole(info) {
  ROLE = info.szerep === 'nezo' ? 'nezo' : 'admin';
  CAPS = new Set(info.kepessegek || []);
  document.documentElement.classList.toggle('nezo', !isAdmin());
  applyCaps();
}
function applyCaps() { document.querySelectorAll('[data-kepesseg]').forEach(e => e.classList.toggle('nincs', !can(e.dataset.kepesseg))); }
async function loadRole() {
  try { applyRole(await api('/api/sys/info', { process: true })); }
  catch (e) { logError(e); }   // belépés nélkül ez is 401: a hibát a betöltés (start) mutatja
}
// nézőnél a mezők csak olvashatók (a paraméterablakok a képletek magyarázata miatt nézőként is megnyithatók)
function lockFields(root, sel) { if (!isAdmin()) root.querySelectorAll(sel).forEach(e => { e.disabled = true; }); }

// módosító kérés (a szerver csak a saját fejléccel fogadja el); a törzs a hívás pillanatában rögzül
async function post(path, body, o) {
  if (!isAdmin() && !NEZO_POST.includes(path.split('?')[0])) throw new Error('Ehhez rendszergazdai belépés kell.');
  const ep = wsEpoch, bound = !(o && o.process), url = apiUrl(path), data = body == null ? '' : JSON.stringify(body);
  if (bound) wsWrites++;
  try {
    const r = await fetch(url, { method: 'POST', cache: 'no-store', headers: { 'X-Idojaras': '1', 'Content-Type': 'application/json' }, body: data });
    const j = await r.json().catch(() => ({}));
    if (bound && ep !== wsEpoch) return NEVER();
    if (!r.ok) throw apiError(r, j);
    if (/^\/api\/(store|drought)\//.test(path)) WS_TYPED = false;   // a bejegyzés mentve
    return j;
  } catch (e) { if (bound && ep !== wsEpoch) return NEVER(); throw e; }
  finally { if (bound && ep === wsEpoch) wsWrites--; }
}
// letöltés a böngészőben (nem fetch): ugyanabból a munkaterületből
function downloadFrom(path) { location.href = apiUrl(path); }

// felület-beállítások (appdata_megjelenítő\felulet.json)
let UI = {};
// a felulet.json sérült / idegen értékei ne akasszák meg a felületet (2.2.7.2): a rossz típusú mező törlődik, alapérték lép a helyére
function sanitizeUi() {
  const obj = ['stat', 'units', 'cal', 'week', 'rain', 'water', 'rep', 'map', 'find'], arr = ['formulas'];
  const str = ['lang', 'tab', 'theme', 'windPeriod', 'windUnit', 'drSub', 'runWho'], numk = ['minFont', 'lastOpen', 'calTempCenter'];
  obj.forEach(k => { if (k in UI && (typeof UI[k] !== 'object' || UI[k] === null || Array.isArray(UI[k]))) delete UI[k]; });
  arr.forEach(k => { if (k in UI && !Array.isArray(UI[k])) delete UI[k]; });
  str.forEach(k => { if (k in UI && (typeof UI[k] !== 'string' || UI[k].length > 80)) delete UI[k]; });
  numk.forEach(k => { if (k in UI && (typeof UI[k] !== 'number' || !isFinite(UI[k]))) delete UI[k]; });
  if (UI.tab && !/^[a-z]+$/.test(UI.tab)) delete UI.tab;   // a fülnév kiválasztóba kerül: egy idézőjel az egész indulást megakasztaná
  if (UI.lastOpen < 0 || UI.lastOpen > 8e15) delete UI.lastOpen;   // ezen túl nincs érvényes dátum
  if (UI.stat && UI.stat.ranges) { if (Array.isArray(UI.stat.ranges)) UI.stat.ranges = UI.stat.ranges.filter(r => r && typeof r === 'object'); else delete UI.stat.ranges; }
  if (UI.lang && !/^[a-z]{2,3}(-[A-Za-z]{2})?$/.test(UI.lang)) delete UI.lang;
  if (UI.formulas) UI.formulas = UI.formulas.filter(f => f && typeof f === 'object' && typeof f.expr === 'string' && typeof f.name === 'string');
}
let uiTimer = 0;
// késleltetett mentés (300 ms); az időzítő a saját munkaterületéé – váltás előtt a flushUi() azonnal kiküldi
function saveUi() { clearTimeout(uiTimer); uiTimer = wsTimer(sendUi, 300); }
let uiLost = false;   // a mentett beállítások most nem olvashatók: az alapértékek ne írják felül őket
function sendUi() { uiTimer = 0; if (uiLost) return Promise.resolve(true); return post('/api/ui', UI).then(() => true, e => { toast('A beállítás nem menthető: ' + e.message); return false; }); }
// a függő mentés azonnal; true, ha nincs mit menteni vagy sikerült
async function flushUi() { if (!uiTimer) return true; clearTimeout(uiTimer); return sendUi(); }

let META = null, TODAY = null, BASE = null, DETAIL = null, chart = null;
let hideSuspect = false, detailToken = 0, currentRange = '7d', span = 7 * D;
onWsReset(() => {
  UI = {}; uiLost = false; clearTimeout(uiTimer); uiTimer = 0;
  META = TODAY = BASE = DETAIL = chart = null;
  hideSuspect = false; currentRange = '7d'; span = 7 * D; detailToken++; baseToken++;
  STATUS = null; SCHED = null; CLOUD_SER = {}; wsLoadWait = null;
  if (TZ !== 'Europe/Budapest') { TZ = 'Europe/Budapest'; buildFormatters(); }
  clearTimeout(toastTimer); $('toast').classList.remove('show');
});

// ------------------------------------------------------------------ betöltés, hibák
function overlay(mode, title, text, actions) {
  const ov = $('overlay');
  if (mode === 'hide') { ov.classList.add('hidden'); return; }
  ov.classList.remove('hidden');
  $('ovSpinner').classList.toggle('hidden', mode !== 'loading');
  $('ovTitle').textContent = title;
  $('ovText').innerHTML = text || '';
  const a = $('ovActions'); a.innerHTML = '';
  (actions || []).forEach(x => {
    const b = document.createElement('button');
    b.className = 'btn' + (x.primary ? ' primary' : '');
    b.textContent = x.label; b.onclick = x.onClick; a.appendChild(b);
  });
  overlayWsPicker();   // több munkaterületnél innen is át lehet váltani (pl. ha ebben még nincs adat)
}

let STATUS = null;
async function waitReady() {
  for (;;) {
    const s = await api('/api/status');
    STATUS = s;
    if (s.status !== 'loading' && s.status !== 'downloading') return s;
    const title = s.status === 'downloading' ? 'Új adatok letöltése…' : 'Adatok betöltése…';
    const dl = s.status === 'downloading';
    if (!META) overlay('loading', title, esc(s.progress || ''), dl && isAdmin() ? [{ label: 'Megszakítás', onClick: cancelDownload }] : null);
    else setBusy(dl ? 'Letöltés: ' + (s.progress || '…') : 'Betöltés…', dl);
    await sleep(400);
  }
}

function setBusy(text, cancellable) {
  const b = $('busy');
  if (!text) { b.classList.add('hidden'); return; }
  b.classList.remove('hidden');
  $('busyText').textContent = text;
  $('btnCancelDl').classList.toggle('hidden', !cancellable);
}
// a futó letöltés leállítása (12.3) – a már letöltött napok megmaradnak
function cancelDownload() { $('btnCancelDl').disabled = true; post('/api/refresh/cancel').catch(() => { }).finally(() => wsTimer(() => { $('btnCancelDl').disabled = false; }, 2000)); }
$('btnCancelDl').addEventListener('click', cancelDownload);

function showProblem(s) {
  // a néző nem tud letölteni, és a mappák útvonalát sem kapja meg
  if (!isAdmin()) {
    const again = [{ label: 'Újrapróbálás', primary: true, onClick: () => location.reload() }];
    if (s.status === 'nodata') overlay('problem', 'Még nincs időjárás-adat', 'A méréseket a rendszergazda töltheti le.', again);
    else overlay('problem', 'Hiba történt', esc(s.message || 'Ismeretlen hiba.'), again);
    return;
  }
  if (s.status === 'nodata') {
    const dl = s.hasDownloader;
    const msg = s.downloadSerial > 0 && !s.downloadOk ? '<b>' + esc(s.downloadMessage) + '</b>\n\n' : '';
    overlay('problem', 'Még nincs időjárás-adat',
      msg + esc(s.message) + '\n\nA mérési adatok helye:\n<code>' + esc(s.dataDir) + '</code>\n\n' +
      (dl ? !wsIsBase() ? 'A gombra kattintva a program letölti az ehhez a munkaterülethez megadott állomás méréseit. Az első letöltés több percig is tarthat.'
          : 'Kattints az <b>Adatok letöltése</b> gombra. Ha még nem adtad meg az API kulcsot, előbb indítsd el egyszer a <b>Letöltő.exe</b>-t dupla kattintással.'
          : 'Tedd a Letöltő.exe-t a Megjelenítő mellé, vagy másold a data mappába az <b>idojaras_adatok.csv</b> fájlt.'),
      [dl ? { label: 'Adatok letöltése', primary: true, onClick: () => reload(true) } : null,
       { label: 'Újraolvasás', primary: !dl, onClick: () => reload(false) }].filter(Boolean));
  } else {
    overlay('problem', 'Hiba történt', esc(s.message || 'Ismeretlen hiba.'),
      [{ label: 'Újrapróbálás', primary: true, onClick: () => reload(false) }]);
  }
}

async function start() {
  try {
    const s = await waitReady();
    if (s.status !== 'ready') { showProblem(s); return; }
    await loadAll(true);
    overlay('hide');
  } catch (e) {
    // munkamenet-azonosító nélkül (pl. könyvjelzőből / régi fülből) az újrapróbálás nem segít: útmutatás (2.2.8)
    if (e.status === 401 || e.status === 403)
      overlay('problem', 'Nincs hozzáférés', 'A WStation felülete csak a programból nyitható meg: indítsd el a Megjelenítőt (pl. az asztali WStation ikonnal). Egy elmentett cím vagy könyvjelző nem működik, mert a program minden indításkor új azonosítót kap.', []);
    else overlay('problem', 'Hiba történt', esc(e.message), [{ label: 'Újrapróbálás', primary: true, onClick: () => location.reload() }]);
  }
}

async function loadAll(first) {
  META = await api('/api/meta');
  if (META.settings && META.settings.tz && META.settings.tz !== TZ) { TZ = META.settings.tz; buildFormatters(); }
  TODAY = await api('/api/today');
  renderHeader(); renderToday(); renderFooter();
  if (typeof onDataLoaded === 'function') onDataLoaded();
  loadNotifications();   // a letöltés riasztást is hozhatott
  BASE = await api('/api/series?n=2400&clean=' + (hideSuspect ? 1 : 0));
  if (chart) {
    chart.setOption({ xAxis: xAxes().map(a => ({ min: a.min, max: a.max })) });
    applyData(); refreshDetail();
  } else ensureChart();
  if (currentTab === 'beallitasok') renderSettings();
}

// az idővonal grafikonja csak látható fülön épülhet fel (különben 0 a mérete)
function ensureChart() {
  if (chart || !BASE || currentTab !== 'idovonal') return;
  buildChart();
  setRange(currentRange || '7d');
}

// download = true: a Letöltő lefuttatása, utána újraolvasás
async function reload(download) {
  const btn = $('btnRefresh');
  btn.disabled = true; btn.classList.add('spin');
  try {
    const before = STATUS ? STATUS.downloadSerial : 0;
    await post('/api/refresh?download=' + (download ? 1 : 0));
    const s = await waitReady();
    setBusy(null);
    if (s.status !== 'ready') { showProblem(s); return; }
    const hadData = !!META;
    await loadAll(!hadData);
    overlay('hide');
    const dlMsg = download && s.downloadSerial > before ? s.downloadMessage : '';
    const rows = META.newRows > 0 ? num(META.newRows, 0) + ' új mérés' : 'nincs új mérés';
    if (dlMsg && !s.downloadOk) toast('⚠ ' + dlMsg + ' · ' + rows, 9000);
    else toast('Frissítve · ' + rows);
  } catch (e) {
    setBusy(null);
    toast('Hiba a frissítéskor: ' + e.message);
  } finally {
    btn.disabled = false; btn.classList.remove('spin');
  }
}
let toastTimer = 0;
function toast(msg, ms) {
  const t = $('toast'); t.textContent = msg; t.classList.add('show');
  // legalább 8 másodpercig látszik (7.11: 3 másodperc kevés volt), a képernyőolvasó felolvassa (role=status)
  clearTimeout(toastTimer); toastTimer = setTimeout(() => t.classList.remove('show'), Math.max(ms || 0, 8000));
}

// ------------------------------------------------------------------ fejléc, lábléc
// az „elavult adat” sáv küszöbe a beállított letöltési gyakoriság kb. 1,5-szerese (12.4); ütemezés nélkül 1 nap
let SCHED = null;
function staleLimitMin() {
  if (!SCHED) return 90;
  const per = SCHED.kind === 'interval' && SCHED.minutes > 0 ? SCHED.minutes : SCHED.kind === 'weekly' ? 10080 / Math.max(1, (SCHED.days || []).length) : 1440;
  return Math.max(90, Math.round(per * 1.5));
}
function loadSchedule() {
  // az ütemezés az alap munkaterületé; a többinél nincs (kézi frissítés): a sáv küszöbe mint kikapcsolt ütemezésnél
  if (!wsIsBase() || !isAdmin()) { SCHED = { kind: 'off' }; return; }
  api('/api/sys/schedule').then(x => { SCHED = x; if (META && TODAY) renderHeader(); }).catch(() => { });
}
function renderHeader() {
  const n = TODAY.now || {};
  $('sub').textContent = META.station + (placeName() !== META.station ? ' · ' + placeName() : '') + ' · ' + tf('utolsó mérés: {when}', { when: dayLabel(Math.max(META.last, n.t || 0)) });
  const b = $('staleBanner');
  if (n.ageMin > staleLimitMin()) {
    b.textContent = 'Az utolsó mérés ' + relTime(n.t) + ' készült (' + F.fullL.format(n.t) + ').' + (isAdmin() ? ' Kattints a Frissítés gombra az új adatok letöltéséhez.' : '');
    b.classList.remove('hidden');
  } else b.classList.add('hidden');
}

function renderFooter() {
  const m = META;
  const parts = [
    num(m.n, 0) + ' mérés',
    F.dayY.format(m.first) + ' – ' + F.dayY.format(m.last),
    // a technikai részletek (fájlok, betöltési idő) a Névjegyben (7.29)
    num(m.flaggedRows, 0) + ' gyanús mérés jelölve',
    tf('{n} adathiány (> {d})', { n: m.gaps.length, d: fmtDuration(m.settings.gapMinutes) })
  ];
  let html = parts.map(esc).join(' · ') + ' · v' + esc(m.version);
  if (m.warnings.length) html += '<br><span class="warn">⚠ ' + m.warnings.map(esc).join('<br>⚠ ') + '</span>';
  $('foot').innerHTML = html;
}

// ------------------------------------------------------------------ Ma kártyák
function renderToday() {
  const n = TODAY.now || {}, t = TODAY.today || {}, y = TODAY.year || {};
  const st = META.settings;
  const bft = beaufort(n.wind);
  const p3 = TODAY.now ? TODAY.now.pres3h : null;
  let trend = 'nincs adat';
  if (p3 != null && !isNaN(p3)) {
    const a = Math.abs(p3);
    const dir = p3 > 0 ? 'emelkedik' : 'csökken';
    trend = a < 1 ? 'állandó' : a < 3 ? 'lassan ' + dir : a < 6 ? 'gyorsan ' + dir : 'nagyon gyorsan ' + dir;
  }
  const arrow = p3 == null || isNaN(p3) || Math.abs(p3) < 1 ? '→' : p3 > 0 ? '↗' : '↘';
  // ha az utolsó adat nem mai (pl. régen futott a letöltő), ne írjunk "ma"-t
  const isToday = t.date === F.ymd.format(Date.now());
  const ma = isToday ? 'ma' : 'aznap', Ma = isToday ? 'Ma' : 'Aznap';
  const dayName = t.date ? F.day.format(Date.parse(t.date + 'T12:00:00')) : '';
  const ty = n.tempYesterday;
  const yLine = ty != null && !isNaN(ty) && n.temp != null
    ? ' · ' + (isToday ? 'Tegnap ilyenkor' : '24 órával korábban') + ' <b>' + ttext(ty) + '</b> (' + tsigned(n.temp - ty) + ')' : '';

  const year = [];
  // közérthető mondatok (7.27), egészben fordítható sablonnal (6.33)
  const dayLong = t.date ? new Intl.DateTimeFormat(numLocale(), { timeZone: 'UTC', weekday: 'long' }).format(Date.parse(t.date + 'T12:00:00Z')) : '';
  if (y.monthTmaxAvg != null && t.tmax != null) {
    const d = t.tmax - y.monthTmaxAvg, mi = new Date(t.date + 'T12:00:00').getMonth();
    const v = { day: dayLong.charAt(0).toUpperCase() + dayLong.slice(1), t: '<b>' + ttext(t.tmax) + '</b>', d: '<b>' + num(tdconv(Math.abs(d)), 1) + '</b>', month: MONTH_ADJ[mi], avg: ttext(y.monthTmaxAvg) };
    year.push(Math.abs(d) < 0.5
      ? tf(isToday ? 'Ma eddig {t} volt a legmelegebb – nagyjából annyi, mint egy átlagos {month} napon ({avg}).' : '{day}: {t} volt a legmelegebb – nagyjából annyi, mint egy átlagos {month} napon ({avg}).', v)
      : d > 0 ? tf(isToday ? 'Ma eddig {t} volt a legmelegebb – {d} fokkal melegebb egy átlagos {month} napnál ({avg}).' : '{day}: {t} volt a legmelegebb – {d} fokkal melegebb egy átlagos {month} napnál ({avg}).', v)
      : tf(isToday ? 'Ma eddig {t} volt a legmelegebb – {d} fokkal hűvösebb egy átlagos {month} napnál ({avg}).' : '{day}: {t} volt a legmelegebb – {d} fokkal hűvösebb egy átlagos {month} napnál ({avg}).', v));
  }
  if (y.warmRank && y.days >= 10) {
    // a rangsor helyett egy szó: hol áll a nap az idei napok között (a pontos helyezés a buboréksúgóban)
    const q = (y.warmRank - 1) / Math.max(1, y.days - 1), rank = tf('{n}. a(z) {all} idei napból', { n: y.warmRank, all: y.days });
    const txt = q <= 0.05 ? tf('Az idei év egyik legmelegebb napja volt.') : q <= 0.25 ? tf('Melegebb nap volt az idei napok többségénél.') : q < 0.75 ? tf('Átlagos meleg nap volt (az idei napok középmezőnyében).') : q < 0.95 ? tf('Hűvösebb nap volt az idei napok többségénél.') : tf('Az idei év egyik leghűvösebb napja volt.');
    year.push('<span title="' + esc(rank) + '">' + txt + '</span>');
  }
  year.push('Idén eddig: <b>' + y.hotDays + '</b> hőségnap (≥ ' + ttext(st.hotDay, 0) + ') · <b>' + y.tropicalNights + '</b> trópusi éjszaka · <b>' + y.frostDays + '</b> fagyos nap');
  year.push('Idei csapadék: <b>' + rtext(y.rain, 1) + '</b>, ' + y.rainDays + ' esős nappal (≥ ' + rtext(1, 0) + ')');
  if (y.maxT != null) year.push('Az év legmelegebb pillanata: <b>' + ttext(y.maxT) + '</b> (' + F.dayY.format(y.maxTt) + '), leghidegebb: <b>' + ttext(y.minT) + '</b> (' + F.dayY.format(y.minTt) + ')');

  $('today').innerHTML = `
    <div class="card hero">
      <div>
        <h3>${isToday ? 'Most' : 'Utolsó mérés'} · ${esc(placeName())}</h3>
        <div class="temp">${num(tconv(n.temp))}<sup>${tlabel()}</sup></div>
        <div class="line">Hőérzet <b>${ttext(n.feels)}</b> · Harmatpont <b>${ttext(n.dew)}</b>${yLine}</div>
      </div>
      <div>
        <div class="minmax">
          <span>${isToday ? 'Ma' : dayName} ▼ <b>${ttext(t.tmin)}</b> ${t.tminT ? F.time.format(t.tminT) : ''}</span>
          <span>▲ <b>${ttext(t.tmax)}</b> ${t.tmaxT ? F.time.format(t.tmaxT) : ''}</span>
        </div>
        <div class="when">Utolsó mérés: ${n.t ? dayLabel(n.t) + ' (' + relTime(n.t) + ')' : '–'}</div>
        ${!isToday && t.coverage != null && t.coverage < 0.97 ? '<div class="when">' + tf('Részleges nap: a mérések {p}%-a van meg, ezért a napi értékek nem teljesek.', { p: num(t.coverage * 100, 0) }) + '</div>' : ''}
      </div>
    </div>

    <div class="card">
      <h3>Szél</h3>
      <svg class="compass" viewBox="0 0 64 64" aria-hidden="true">
        <circle cx="32" cy="32" r="26"/>
        <text x="32" y="11">${DIRS[0]}</text><text x="32" y="60">${DIRS[8]}</text><text x="57" y="35">${DIRS[4]}</text><text x="7" y="35">${DIRS[12]}</text>
        ${n.dir != null && !isNaN(n.dir) ? `<path class="arrow" d="M32 13 L38.5 36 L32 31.5 L25.5 36 Z" style="transform: rotate(${n.dir + 180}deg)"/>` : ''}
      </svg>
      <div class="big">${num(wconv(n.wind), 1)}<small>${wlabel()}</small></div>
      <div class="row"><span>Lökés <b>${wtext(n.gust)}</b></span></div>
      <div class="line">${bft == null ? '' : '<b>' + bft + ' Bft</b> – ' + BFT_NAME[bft] + ' · '}${dirText(n.dir)} felől${n.dir != null && !isNaN(n.dir) ? ' (' + num(n.dir, 0) + '°)' : ''}</div>
      <div class="line">${Ma} legnagyobb lökés: <b>${wtext(t.gustMax)}</b> ${t.gustMaxT ? F.time.format(t.gustMaxT) : ''}</div>
    </div>

    <div class="card">
      <h3>Légnyomás</h3>
      <div class="big">${num(pconv(n.pres), pdec(1))}<small>${plabel()}</small></div>
      <div class="line"><b>${arrow} ${psigned(p3)}</b> / 3 óra – ${trend}</div>
      <div class="line">${Ma}: <b>${num(pconv(t.presMin), pdec(1))} – ${num(pconv(t.presMax), pdec(1))}</b> ${plabel()}</div>
    </div>

    <div class="card">
      <h3>Páratartalom</h3>
      <div class="big">${num(n.hum, 0)}<small>%</small></div>
      <div class="line">Harmatpont <b>${ttext(n.dew)}</b></div>
      <div class="line">${Ma}: <b>${num(t.humMin, 0)} – ${num(t.humMax, 0)} %</b></div>
    </div>

    <div class="card">
      <h3>Csapadék</h3>
      <div class="big">${num(rconv(t.rain), rdec(1))}<small>${rlabel()} ${isToday ? 'ma' : dayName}</small></div>
      <div class="line">${isToday ? 'Most' : 'Utoljára'}: <b>${rrtext(n.rainRate, 1)}</b> · ${ma} max <b>${rrtext(t.rainRateMax, 1)}</b></div>
      <div class="line">Idén: <b>${rtext(y.rain, 0)}</b>, ${y.rainDays} esős nap</div>
    </div>

    <div class="card">
      <h3>Napsugárzás</h3>
      <div class="big">${num(n.solar, 0)}<small>W/m²</small></div>
      <div class="line">UV-index most <b>${num(n.uv, 0)}</b> · ${ma} max <b>${num(t.uvMax, 0)}</b></div>
      <div class="line">${Ma} napenergia: <b>${num(t.energy, 2)} kWh/m²</b></div>
    </div>

    <div class="card wide">
      <h3>${isToday ? tf('A mai nap az idei évben') : tf('Az utolsó adatnap ({day}) az idei évben', { day: esc(dayName) })} <span style="text-transform:none;letter-spacing:0;font-weight:500">${isToday ? tf('(a nap még tart)') : ''}</span></h3>
      <ul class="year-list">${year.map(x => '<li>' + x + '</li>').join('')}</ul>
    </div>`;
  if (typeof renderInsights === 'function') renderInsights();
}

// ------------------------------------------------------------------ idővonal
// panelenkénti magasság: a napsugárzás / UV / felhőzet panel magasabb, mert három adatsor osztozik rajta (2.2.8)
const TOP0 = 92, GAP = 50, GHS = [132, 132, 132, 132, 132, 168];
const TOPS = GHS.map((h, i) => TOP0 + GHS.slice(0, i).reduce((s, x) => s + x + GAP, 0));
const PANELS = [
  { title: 'Hőmérséklet és harmatpont', unit: '°C' },
  { title: 'Páratartalom', unit: '%' },
  { title: 'Légnyomás', unit: 'hPa' },
  { title: 'Szél és széllökés', unit: 'km/h' },
  { title: 'Csapadék', unit: 'mm/h · mm' },
  { title: 'Napsugárzás, UV-index és felhőzet (becslés)', unit: 'W/m² · UV · %' }
];
const SERIES_INFO = {}; // id -> { unit, dec }

// napos időtengely felirata: a hónap első napján csak a hónapnév, és az ütköző feliratok elrejtve (6.16: „aug. 29 aug. 1.”)
function dayAxisFmt(v) { const s = F.ymd.format(v); return s.endsWith('-01') ? new Intl.DateTimeFormat(numLocale(), { timeZone: TZ, month: 'short' }).format(v) : F.day.format(v); }
function axisFmt(v) {
  if (span > 120 * D) return F.month.format(v);
  const hm = F.hour.format(v);
  if (hm === '00:00') return F.day.format(v);
  return span > 12 * D ? F.day.format(v) : hm;
}

function xAxes() {
  const min = META.first, max = META.last;
  return PANELS.map((p, i) => ({
    type: 'time', gridIndex: i, min, max,
    axisLabel: { formatter: axisFmt, color: cssVar('--muted'), fontSize: fs(11), hideOverlap: true },
    axisLine: { lineStyle: { color: cssVar('--line') } },
    axisTick: { show: false },
    splitLine: { show: true, lineStyle: { color: cssVar('--line'), opacity: .6 } },
    axisPointer: { label: { show: i === 5, formatter: o => F.full.format(o.value) } }
  }));
}

// a panelcímek a mértékegységgel egy sorban (6.15: a tengely tetején a mértékegység rácsúszott a címre)
function panelTitles() {
  const u = [[tlabel()], ['%'], [plabel()], [wlabel()], [rrlabel(), rlabel()], ['W/m²', 'UV', '%']];
  return PANELS.map((p, i) => ({
    text: '{t|' + p.title + '}  {u|' + u[i].join(' · ') + '}', top: TOPS[i] - 30, left: 6,
    textStyle: { rich: { t: { fontSize: fs(13.5), fontWeight: 600, color: cssVar('--ink') }, u: { fontSize: fs(11.5), color: cssVar('--muted') } } }
  }));
}
function buildChart() {
  const el = $('chart');
  chart = echarts.init(el, null, { renderer: 'canvas' });
  const ink = cssVar('--ink'), muted = cssVar('--muted'), line = cssVar('--line');
  const yBase = (gi, name, extra) => Object.assign({
    type: 'value', gridIndex: gi, name, nameTextStyle: { color: muted, fontSize: fs(11), align: 'left' },
    axisLabel: { color: muted, fontSize: fs(11), formatter: v => num(v, Math.abs(v) < 10 && v % 1 ? (Math.abs(v) < 1 && v % 0.1 ? 2 : 1) : 0) },
    splitLine: { lineStyle: { color: line, opacity: .6 } }, scale: true
  }, extra || {});

  const C = {
    temp: cssVar('--c-temp'), dew: cssVar('--c-dew'), hum: cssVar('--c-hum'), pres: cssVar('--c-pres'),
    wind: cssVar('--c-wind'), gust: cssVar('--c-gust'), rain: cssVar('--c-rain'), sun: cssVar('--c-sun'), uv: cssVar('--c-uv'), flag: cssVar('--c-flag'), cloud: cssVar('--muted')
  };
  const ln = (id, name, xi, yi, color, unit, dec, extra) => {
    SERIES_INFO[id] = { unit, dec };
    return Object.assign({
      id, name, type: 'line', xAxisIndex: xi, yAxisIndex: yi, showSymbol: false, symbolSize: 4,
      connectNulls: false, lineStyle: { width: 1.6, color }, itemStyle: { color }, data: [], animation: false,
      emphasis: { disabled: true }
    }, extra || {});
  };
  const flags = (id, xi, yi) => ({
    id, name: 'Gyanús mérés', type: 'scatter', xAxisIndex: xi, yAxisIndex: yi, symbolSize: 7, z: 5,
    itemStyle: { color: C.flag, borderColor: '#fff', borderWidth: 1 }, data: [], animation: false
  });

  const option = {
    animation: false,
    textStyle: { fontFamily: '"Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif' },
    title: panelTitles(),
    // jelmagyarázat panelenként (12.5): a színek mellett vonaltípus is különbözik (harmatpont, lökés, halmozott, felhőzet szaggatott)
    legend: [[0, ['Hőmérséklet', 'Harmatpont', 'Min–max']], [3, ['Átlagszél', 'Széllökés']], [4, ['Csapadékintenzitás', 'Napi csapadék', 'Napi halmozott']], [5, ['Napsugárzás', 'UV-index', 'Felhőzet (becslés)']]]
      .map(([i, data]) => ({ data, top: TOPS[i] - 28, right: 58, selectedMode: false, itemWidth: 18, itemHeight: 8, itemGap: 12, textStyle: { color: muted, fontSize: fs(11.5) } })),
    grid: PANELS.map((p, i) => ({ left: 58, right: 58, top: TOPS[i], height: GHS[i] })),
    xAxis: xAxes(),
    yAxis: [
      yBase(0, ''), yBase(1, '', { min: 0, max: 100, scale: false }), yBase(2, ''),
      yBase(3, '', { min: 0, scale: false }), yBase(4, '', { min: 0, scale: false }),
      yBase(4, '', { min: 0, scale: false, position: 'right', splitLine: { show: false } }),
      yBase(5, '', { min: 0, scale: false }),
      // az UV-skála legfeljebb 15 – egy lehetetlen tüske (pl. 130) ne lapítsa el a valódi görbét
      yBase(5, '', { min: 0, max: v => Math.max(1, Math.min(Math.ceil(v.max), 15)), scale: false, position: 'right', splitLine: { show: false } }),
      // a felhőzet-becslés saját, rejtett 0–100 %-os tengelye
      yBase(5, '', { min: 0, max: 105, scale: false, show: false })   // 105: a 100 %-os felhőzet ne a panel szélére essen (2.2.8)
    ],
    axisPointer: { link: [{ xAxisIndex: 'all' }], lineStyle: { color: muted, type: 'dashed' } },
    tooltip: {
      trigger: 'axis', confine: true, formatter: tooltipFmt, transitionDuration: 0,
      backgroundColor: cssVar('--card'), borderColor: line, textStyle: { color: ink, fontSize: fs(12.5) }
    },
    dataZoom: [
      { type: 'inside', xAxisIndex: [0, 1, 2, 3, 4, 5], filterMode: 'weakFilter', zoomOnMouseWheel: 'ctrl', moveOnMouseWheel: false, moveOnMouseMove: true, minValueSpan: 2 * H },
      {
        type: 'slider', xAxisIndex: [0, 1, 2, 3, 4, 5], filterMode: 'weakFilter', top: 8, height: 34, left: 58, right: 58,
        minValueSpan: 2 * H, labelFormatter: v => F.dayY.format(v), textStyle: { color: muted },
        borderColor: line, fillerColor: 'rgba(37,99,235,.12)', handleStyle: { color: cssVar('--accent') },
        dataBackground: { lineStyle: { color: C.temp, opacity: .5 }, areaStyle: { color: C.temp, opacity: .08 } }
      }
    ],
    series: [
      // láthatatlan sor csak a felső csúszka hátterének: mindig a teljes, egységes felbontású idősor (2.2.8 –
      // eddig a csúszka az összefésült adatot mutatta, ezért a látható szakasz részletesebb volt, mint a többi)
      ln('ovw', '', 0, 0, 'transparent', tlabel, 1, { lineStyle: { width: 0, opacity: 0 }, silent: true, tooltip: { show: false }, z: 0 }),
      ln('tLo', 'Minimum', 0, 0, 'transparent', tlabel, 1, { stack: 'band', lineStyle: { width: 0 }, tooltip: { show: false } }),
      ln('tBand', 'Min–max', 0, 0, C.temp, tlabel, 1, { stack: 'band', lineStyle: { width: 0 }, areaStyle: { color: C.temp, opacity: .16 } }),
      ln('tAvg', 'Hőmérséklet', 0, 0, C.temp, tlabel, 1, { lineStyle: { width: 2, color: C.temp }, markArea: gapAreas() }),
      ln('tDew', 'Harmatpont', 0, 0, C.dew, tlabel, 1, { lineStyle: { width: 1.4, color: C.dew, type: 'dashed' } }),
      flags('fTemp', 0, 0),
      ln('hum', 'Páratartalom', 1, 1, C.hum, '%', 0, { areaStyle: { color: C.hum, opacity: .08 }, markArea: gapAreas() }),
      flags('fHum', 1, 1),
      ln('pres', 'Légnyomás', 2, 2, C.pres, plabel, () => pdec(1), { lineStyle: { width: 2, color: C.pres }, markArea: gapAreas() }),
      flags('fPres', 2, 2),
      ln('wind', 'Átlagszél', 3, 3, C.wind, 'km/h', 1, { areaStyle: { color: C.wind, opacity: .14 }, markArea: gapAreas() }),
      ln('gust', 'Széllökés', 3, 3, C.wind, 'km/h', 1, { lineStyle: { width: 1.2, color: C.wind, opacity: .8, type: 'dotted' } }),
      flags('fWind', 3, 3),
      ln('rate', 'Csapadékintenzitás', 4, 4, C.rain, rrlabel, () => rdec(1), { areaStyle: { color: C.rain, opacity: .2 }, markArea: gapAreas() }),
      { id: 'rainDay', name: 'Napi csapadék', type: 'bar', xAxisIndex: 4, yAxisIndex: 5, barMaxWidth: 16, itemStyle: { color: C.rain, opacity: .55, borderRadius: [3, 3, 0, 0] }, data: [], animation: false },
      ln('rainTot', 'Napi halmozott', 4, 5, C.rain, rlabel, () => rdec(1), { lineStyle: { width: 1.6, color: C.rain, type: 'dashed' } }),
      flags('fRain', 4, 4),
      ln('sol', 'Napsugárzás', 5, 6, C.sun, 'W/m²', 0, { areaStyle: { color: C.sun, opacity: .18 }, markArea: gapAreas() }),
      ln('uv', 'UV-index', 5, 7, C.uv, '', 0, { lineStyle: { width: 1.3, color: C.uv } }),
      ln('cloud', 'Felhőzet (becslés)', 5, 8, C.cloud, '%', 0, { lineStyle: { width: 1.3, color: C.cloud, opacity: .85 }, areaStyle: { color: C.cloud, opacity: .12 }, z: 1 }),
      flags('fSun', 5, 6),
      flags('fUv', 5, 7)
    ]
  };
  SERIES_INFO.rainDay = { unit: 'mm', dec: 1 };
  chart.setOption(option);

  let zt = 0;
  chart.on('datazoom', () => { clearTimeout(zt); zt = wsTimer(onZoom, 220); updateSpan(); });
  // a figyelők egyszer (14.6: témaváltáskor minden újraépítés újabbat tett fel); az ablakméretet a közös resizeVisibleCharts kezeli
  if (!buildChart._ro && window.ResizeObserver) { buildChart._ro = true; new ResizeObserver(() => chart && chart.getWidth() !== el.clientWidth && chart.resize()).observe(el); }
}

function gapAreas() {
  if (!META) return {};
  const data = META.gaps.filter(g => g[1] - g[0] >= H).map(g => [{ xAxis: g[0] }, { xAxis: g[1] }]);
  return { silent: true, itemStyle: { color: cssVar('--c-gap') }, data };
}

function tooltipFmt(params) {
  if (!params || !params.length) return '';
  let html = '<div style="font-weight:600;margin-bottom:4px">' + F.full.format(params[0].axisValue) + '</div>';
  for (const p of params) {
    const d = p.data;
    if (!d || p.seriesId === 'tLo' || p.seriesId === 'ovw') continue;
    if (p.seriesId === 'tBand') {
      if (d[2] == null || d[3] == null) continue;
      html += p.marker + ' Min–max: <b>' + num(d[2]) + ' – ' + num(d[3]) + ' ' + tlabel() + '</b><br>';
      continue;
    }
    if (p.seriesType === 'scatter') {
      html += '<span style="color:' + cssVar('--c-flag') + '">⚠ ' + esc(flagText(d[2])) + '</span> (' + num(d[1]) + ')<br>';
      continue;
    }
    if (d[1] == null) continue;
    const info = SERIES_INFO[p.seriesId] || { unit: '', dec: 1 };
    const u = typeof info.unit === 'function' ? info.unit() : info.unit, dec = typeof info.dec === 'function' ? info.dec() : info.dec;
    let extra = '';
    if (p.seriesId === 'wind' || p.seriesId === 'gust') {
      html += p.marker + ' ' + p.seriesName + ': <b>' + wtext(d[3] != null ? d[3] : d[1]) + '</b>' + (windUnit() !== 'kmh' ? ' (' + num(d[3] != null ? d[3] : d[1], 1) + ' km/h)' : '') + (windUnit() !== 'bft' ? ' · ' + num(beaufortF(d[3] != null ? d[3] : d[1]), 1) + ' Bft' : '') + (p.seriesId === 'wind' && d[2] != null ? ' · ' + dirText(d[2]) + ' felől' : '') + '<br>';
      continue;
    }
    if (p.seriesId === 'cloud') { html += p.marker + ' Felhőzet (becslés): <b>' + num(d[4] != null ? d[4] : d[1], 0) + ' %</b>' + (d[3] != null ? ' (' + num(d[3], 0) + ' okta)' : ' (nappali átlag)') + (d[2] ? ' – ' + esc(d[2]) : '') + '<br>'; continue; }
    if (p.seriesId === 'rainDay') html += p.marker + ' ' + p.seriesName + ' (' + F.dayY.format(d[0]) + '): <b>' + num(d[1], rdec(1)) + ' ' + rlabel() + '</b><br>';
    else html += p.marker + ' ' + p.seriesName + ': <b>' + num(d[1], dec) + (u ? ' ' + u : '') + '</b>' + extra + '<br>';
  }
  return html;
}

function flagText(bits) {
  const t = META.flagTexts, out = [];
  for (const k in t) if (bits & Number(k)) out.push(t[k]);
  return out.join('; ') || 'gyanús érték';
}

// az alap (teljes időszak, ritkított) és a részletes (látható szakasz) adat összefésülése
function mergeGroup(b, d) {
  if (!d || !d.t.length) return b;
  const t0 = d.t[0], t1 = d.t[d.t.length - 1];
  const keys = Object.keys(b);
  const out = {}; keys.forEach(k => out[k] = []);
  const push = (g, i) => keys.forEach(k => out[k].push(g[k][i]));
  for (let i = 0; i < b.t.length && b.t[i] < t0; i++) push(b, i);
  for (let i = 0; i < d.t.length; i++) push(d, i);
  for (let i = 0; i < b.t.length; i++) if (b.t[i] > t1) push(b, i);
  return out;
}
function mergeFlags(b, d, from, to) {
  if (!d) return b;
  return b.filter(p => p[0] < from).concat(d, b.filter(p => p[0] > to));
}

function applyData() {
  if (!chart || !BASE) return;
  const g = {}, f = {};
  for (const k of Object.keys(BASE.groups)) g[k] = mergeGroup(BASE.groups[k], DETAIL && DETAIL.groups[k]);
  for (const k of Object.keys(BASE.flags)) f[k] = hideSuspect ? [] : mergeFlags(BASE.flags[k], DETAIL && DETAIL.flags[k], DETAIL ? DETAIL.from : 0, DETAIL ? DETAIL.to : 0);
  const pts = (gr, key, cv) => gr.t.map((t, i) => [t, cv ? cv(gr[key][i]) : gr[key][i]]);
  const fp = (arr, cv) => (arr || []).map(p => [p[0], cv(p[1]), p[2]]);
  const T = g.temp, W = g.wind;
  const band = T.t.map((t, i) => {
    const lo = tconv(T.lo[i]), hi = tconv(T.hi[i]);
    return [t, lo == null || hi == null ? null : +(hi - lo).toFixed(2), lo, hi];
  });
  const daily = span > 3 * D;
  chart.setOption({
    series: [
      { id: 'ovw', data: pts(BASE.groups.temp, 'v', tconv) },
      { id: 'tLo', data: pts(T, 'lo', tconv) },
      { id: 'tBand', data: band },
      { id: 'tAvg', data: pts(T, 'v', tconv) },
      { id: 'tDew', data: pts(T, 'dew', tconv) },
      { id: 'fTemp', data: fp(f.temp, tconv) },
      { id: 'hum', data: pts(g.hum, 'v') },
      { id: 'fHum', data: f.hum || [] },
      { id: 'pres', data: pts(g.pres, 'v', pconv) },
      { id: 'fPres', data: fp(f.pres, pconv) },
      { id: 'wind', data: W.t.map((t, i) => [t, wconv(W.v[i]), W.dir[i], W.v[i]]) },
      { id: 'gust', data: W.t.map((t, i) => [t, wconv(W.gust[i]), null, W.gust[i]]) },
      { id: 'fWind', data: (f.wind || []).map(p => [p[0], wconv(p[1]), p[2]]) },
      { id: 'rate', data: pts(g.rain, 'v', rconv) },
      { id: 'rainDay', data: daily ? BASE.daily.t.map((t, i) => [t, rconv(BASE.daily.rain[i])]) : [] },
      { id: 'rainTot', data: daily ? [] : pts(g.rain, 'tot', rconv) },
      { id: 'fRain', data: fp(f.rain, rconv) },
      { id: 'sol', data: pts(g.sun, 'v') },
      { id: 'uv', data: pts(g.sun, 'uv') },
      { id: 'fSun', data: f.sun || [] },
      { id: 'fUv', data: f.uv || [] },
      { id: 'cloud', data: cloudPts() }
    ],
    title: panelTitles()
  });
  if (typeof decorateTimeline === 'function') decorateTimeline();
}

function visibleRange() {
  const dz = chart.getOption().dataZoom[0];
  let from = dz.startValue, to = dz.endValue;
  if (from == null || to == null) {
    const a = META.first, b = META.last;
    from = a + (b - a) * (dz.start || 0) / 100;
    to = a + (b - a) * (dz.end == null ? 100 : dz.end) / 100;
  }
  return [Math.round(from), Math.round(to)];
}

function updateSpan() {
  const [a, b] = visibleRange();
  const old = span > 3 * D;
  span = b - a;
  if ((span > 3 * D) !== old) applyData();
}

async function onZoom() {
  if (!chart) return;   // késleltetve fut: közben a grafikon megszűnhetett (téma- vagy fülváltás)
  updateSpan();
  const [a, b] = visibleRange();
  // az 5 perces saját képletek a látható ablak adatát kérik le: görgetés / nagyítás után újra kell rajzolni (2.2.7.2)
  if (typeof formulas === 'function' && formulas().some(f => f.on && f.res === '5perc') && typeof drawFormulas === 'function') drawFormulas();
  // a gombok jelölése, ha a felhasználó maga zoomolt
  const match = Object.entries(rangeOf).find(([k, f]) => { const r = f(); return Math.abs(r[0] - a) < 60e3 && Math.abs(r[1] - b) < 60e3; });
  currentRange = match ? match[0] : '';
  document.querySelectorAll('#ranges button').forEach(x => x.classList.toggle('on', x.dataset.r === currentRange));
  await refreshDetail();
}

async function refreshDetail() {
  const [a, b] = visibleRange();
  const token = ++detailToken;
  const n = Math.max(600, Math.round(chart.getWidth() * 1.3));
  const res = await api('/api/series?from=' + a + '&to=' + b + '&n=' + n + '&clean=' + (hideSuspect ? 1 : 0));
  if (token !== detailToken) return; // közben újabb zoom jött
  DETAIL = res;
  // felhőzet-becslés: 45 napig 10 perces lépésekben, azon túl a napi (nappali) átlag
  if (b - a <= 45 * D) {
    const c = await api('/api/cloud?from=' + a + '&to=' + b).catch(() => null);
    if (token !== detailToken) return;
    CLOUD_SER.cur = c;
  } else {
    CLOUD_SER.cur = null;
    if (typeof getCloudDays === 'function') await getCloudDays().catch(() => null);
    if (token !== detailToken) return;
  }
  applyData();
}

// felhőzet-becslés pontjai az idővonalhoz: [idő, %, jelleg, okta]
let CLOUD_SER = {};
function cloudPts() {
  const c = CLOUD_SER.cur;
  // a 10 perces becslés zajos: a vonal ±2 lépés (kb. 50 perc) átlaga, a buborék a pontos értéket írja (5. mező) – 2.2.8
  if (c && c.t) return c.t.map((t, i) => {
    let s = 0, n = 0;
    if (c.pct[i] != null) for (let j = Math.max(0, i - 2); j <= Math.min(c.t.length - 1, i + 2); j++) if (c.pct[j] != null && Math.abs(c.t[j] - t) <= 30 * 60e3) { s += c.pct[j]; n++; }
    return [t, n ? Math.round(s / n) : null, c.type[i], c.okta[i], c.pct[i]];
  });
  if (typeof CLOUD_DAYS !== 'undefined' && CLOUD_DAYS && CLOUD_DAYS.date) return CLOUD_DAYS.date.map((s, i) => [DS.ms(s) + 11 * H, CLOUD_DAYS.pct[i], CLOUD_DAYS.type[i], null]);
  return [];
}

const rangeOf = {
  '1d': () => [META.last - D, META.last],
  '3d': () => [META.last - 3 * D, META.last],
  '7d': () => [META.last - 7 * D, META.last],
  '30d': () => [META.last - 30 * D, META.last],
  'year': () => {
    const y = Number(F.ymd.format(META.last).slice(0, 4));
    return [Math.max(META.first, Date.UTC(y, 0, 1) - H), META.last];
  },
  'all': () => [META.first, META.last]
};

function setRange(r) {
  currentRange = r;
  const [a, b] = rangeOf[r]();
  span = b - a;
  document.querySelectorAll('#ranges button').forEach(x => x.classList.toggle('on', x.dataset.r === r));
  DETAIL = null;
  applyData();
  chart.dispatchAction({ type: 'dataZoom', startValue: Math.max(META.first, a), endValue: b });
}

// ------------------------------------------------------------------ események
document.querySelectorAll('#ranges button').forEach(b => b.addEventListener('click', () => setRange(b.dataset.r)));
$('btnRefresh').addEventListener('click', () => reload(STATUS ? STATUS.hasDownloader : true));
let baseToken = 0;
$('hideSuspect').addEventListener('change', async e => {
  hideSuspect = e.target.checked;
  // gyors kétszeri kattintásnál a régebbi válasz ne írja felül az újabbat (14.6)
  const tok = ++baseToken;
  const res = await api('/api/series?n=2400&clean=' + (hideSuspect ? 1 : 0));
  if (tok !== baseToken) return;
  BASE = res;
  DETAIL = null;
  if (!chart) return;
  applyData();
  refreshDetail();
});

// ------------------------------------------------------------------ fülek
let currentTab = 'attekintes';
function showTab(t, save) {
  if (!document.querySelector('.page[data-page="' + t + '"]')) t = 'attekintes';
  currentTab = t;
  document.querySelectorAll('#tabs button').forEach(b => b.classList.toggle('on', b.dataset.tab === t));
  document.querySelectorAll('.page').forEach(p => p.classList.toggle('hidden', p.dataset.page !== t));
  $('staleBanner').style.display = t === 'beallitasok' ? 'none' : '';
  if (t === 'idovonal') { if (chart) chart.resize(); else ensureChart(); }
  if (t === 'beallitasok') renderSettings();
  if (t === 'naptar' && typeof renderCalendar === 'function') renderCalendar();
  if (t === 'szarazsag' && typeof renderDrought === 'function') renderDrought();
  if (t === 'eso') renderRain();
  if (t === 'szel') renderWind();
  if (t === 'stat') renderStats();
  if (t === 'futas') renderRun();
  if (t === 'jelentes') renderReport();
  if (t === 'idovonal' && typeof renderFormulaPanel === 'function') renderFormulaPanel();
  if (t === 'beallitasok' && typeof renderAlerts === 'function') renderAlerts();
  if (save) { UI.tab = t; saveUi(); }
  requestAnimationFrame(resizeVisibleCharts); setTimeout(resizeVisibleCharts, 600);   // az aszinkron rajzolók után is
  window.scrollTo(0, 0);
}
document.querySelectorAll('#tabs button').forEach(b => b.addEventListener('click', () => showTab(b.dataset.tab, true)));

// ------------------------------------------------------------------ téma
const darkMq = window.matchMedia('(prefers-color-scheme: dark)');
function applyTheme() {
  const mode = UI.theme || 'auto';
  const dark = mode === 'dark' || (mode === 'auto' && darkMq.matches);
  const want = dark ? 'dark' : 'light';
  document.querySelectorAll('#themeSeg button').forEach(b => b.classList.toggle('on', b.dataset.v === mode));
  if (document.documentElement.dataset.theme === want) return;
  document.documentElement.dataset.theme = want;
  if (typeof onThemeChanged === 'function') onThemeChanged();
  if (chart) {
    // a grafikon színei a témából jönnek: újraépítés ugyanarra a nézetre
    const r = visibleRange();
    chart.dispose(); chart = null;
    buildChart();
    applyData();
    chart.dispatchAction({ type: 'dataZoom', startValue: r[0], endValue: r[1] });
  }
}
darkMq.addEventListener('change', applyTheme);
$('btnTheme').addEventListener('click', () => {
  const dark = document.documentElement.dataset.theme === 'dark';
  UI.theme = dark ? 'light' : 'dark';
  applyTheme(); saveUi();
});
document.querySelectorAll('#themeSeg button').forEach(b => b.addEventListener('click', () => { const old = UI.theme || 'auto'; UI.theme = b.dataset.v; applyTheme(); saveUi(); if (typeof logUi === 'function') logUi('theme', old, UI.theme); }));

// ------------------------------------------------------------------ beállítások oldal
async function renderSettings() {
  if (META) {
    const m = META;
    if (isAdmin()) $('folders').innerHTML =
      '<dt>' + (wsIsBase() ? 'Program' : 'A munkaterület mappája') + '</dt><dd><code>' + esc(m.baseDir || '') + '</code></dd>' +
      '<dt>Adatok</dt><dd><code>' + esc(m.dir) + '</code></dd>' +
      '<dt>CSV fájlok</dt><dd>' + m.files.map(esc).join(', ') + '</dd>';
    $('about').innerHTML =
      '<dt>Verzió</dt><dd>' + esc(m.version) + '</dd>' +
      '<dt>Állomás</dt><dd>' + esc(m.station) + ' · ' + esc(placeName()) + ' (' + num(m.lat, 4) + ', ' + num(m.lon, 4) + (m.latSource === 'beállítás' ? ' – az adatokban nincs koordináta, a Beállítások › Helyszín tartalékértéke' : '') + ')</dd>' +
      '<dt>Mérések</dt><dd>' + num(m.n, 0) + ' db, ' + F.dayY.format(m.first) + ' – ' + F.dayY.format(m.last) + '</dd>' +
      '<dt>Gyanús mérések</dt><dd>' + num(m.flaggedRows, 0) + ' jelölve (semmi nincs törölve)</dd>' +
      '<dt>Adathiányok</dt><dd>' + tf('{n} db (> {d})', { n: m.gaps.length, d: fmtDuration(m.settings.gapMinutes) }) + '</dd>' +
      '<dt>Betöltés</dt><dd>' + (m.fromCache ? 'gyorsítótárból' : 'CSV-ből') + ', ' + tf('{s} mp', { s: num(m.loadMs / 1000, 1) }) + ' (' + esc(m.loadedAt) + ')</dd>' +
      (m.warnings.length ? '<dt>Figyelmeztetések</dt><dd>' + m.warnings.map(esc).join('<br>') + '</dd>' : '');
  }
  renderSettingsV2();
}

$('btnExport').addEventListener('click', async () => {
  const msg = $('exportMsg');
  msg.className = 'msg'; msg.textContent = '';
  try {
    const raw = $('exportRaw').checked ? '?raw=1' : '';
    // „mentés másként” ablak nélkül (böngészőben) és nézőként letöltésként jön
    const r = isAdmin() && can('fajlablak') ? await post('/api/export' + raw) : { download: true };
    if (r.download) { downloadFrom('/api/export.csv' + raw); msg.className = 'msg ok'; msg.textContent = 'A böngésző letölti a fájlt.'; return; }
    if (r.saved) { msg.className = 'msg ok'; msg.textContent = 'Elmentve (' + r.rows + ' nap): ' + r.path; }
    else if (r.error) { msg.className = 'msg err'; msg.textContent = r.error; }
  } catch (e) { msg.className = 'msg err'; msg.textContent = e.message; }
});

document.querySelectorAll('[data-open]').forEach(b => b.addEventListener('click', () =>
  post('/api/open?what=' + b.dataset.open).then(r => { if (r.error) toast(r.error); }).catch(e => toast(e.message))));

// szél-egység váltó (minden .wunit csoport)
function syncWindUnitButtons() { document.querySelectorAll('.wunit button').forEach(b => b.classList.toggle('on', b.dataset.w === windUnit())); }
document.addEventListener('click', e => {
  const b = e.target.closest && e.target.closest('.wunit button');
  if (!b) return;
  const old = windUnit();
  if (old === b.dataset.w) return;
  UI.units = Object.assign({}, UI.units || {}); UI.units.wind = b.dataset.w; delete UI.windUnit;
  saveUi(); syncWindUnitButtons();
  if (typeof logUi === 'function') logUi('units.wind', old, b.dataset.w);
  if (TODAY) renderToday();
  if (chart) applyData();
  if (typeof onWindUnitChanged === 'function') onWindUnitChanged();
});

async function init() {
  wsSnapshot();             // a felület kiinduló állapota, mielőtt bármi rajzolódna: munkaterület-váltáskor ide áll vissza
  await loadRole();
  await loadWorkspaces();   // a legutóbb választott munkaterület nyílik; ha már nincs meg, az alap
  let ui; uiLost = false; try { ui = await api('/api/ui'); } catch (e) { ui = {}; uiLost = true; toast(e.message); }
  setUi(ui);
  applyTheme(); applyFont(); applyLang().then(() => { if (lang() !== 'hu' && META) refreshView(); });
  enterView(UI.tab || 'attekintes');
  checkUpdate();
}
function setUi(ui) {
  UI = ui;
  if (typeof UI !== 'object' || UI === null || Array.isArray(UI)) UI = {};
  sanitizeUi();
  if (UI.windUnit && !(UI.units && UI.units.wind)) { UI.units = Object.assign({}, UI.units || {}, { wind: UI.windUnit }); delete UI.windUnit; }
}
// a munkaterület nézetének felépítése (induláskor és váltáskor), a beállítások (UI), a téma és a nyelv után
function enterView(tab) {
  if (typeof markOpen === 'function') markOpen();
  syncWindUnitButtons(); syncUnitButtons(); wsMarks(); applyCaps();   // a váltás a kiinduló állapotot állítja vissza
  try { showTab(tab, false); } catch (e) { showError(e, 'enterView'); }   // egy fül hibája miatt ne maradjon el az adatok betöltése
  start();
  loadSchedule();
}
// minden szkript betöltése után indul (a Beállítások és a többi modul függvényei addigra megvannak)
if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init); else setTimeout(init, 0);

// rekordok (a szerver metrikusan küldi): érték és részletek a választott mértékegységben
function recQ(r) { return r.key === 'range' || r.key === 'tdrop' ? 'tdiff' : /^pdrop/.test(r.key) ? 'presd' : UNIT_Q[r.unit]; }
function recValue(r) { return qtext(recQ(r), r.value, r.unit === 'km/h' ? 0 : r.dec, r.unit); }   // km/h egészre, mint a Szél fülön (10.9)
// front / zivatar részletei a választott egységekben (11.8: a szerver szövege fixen metrikus)
function evDetail(e) {
  if (e.drop == null) return e.detail || '';
  const p = [tdtext(-e.drop) + ' 1 óra alatt'];
  if (e.gust > 0) p.push('lökés ' + wtext(e.gust));
  if (e.turn >= 30) p.push('szélfordulás ' + num(e.turn, 0) + '°');
  if (e.rain >= 0.2) p.push(rtext(e.rain, 1) + ' eső');
  if (e.presRise >= 1) p.push('utána nyomásemelkedés ' + psigned(e.presRise));
  return p.join(', ');
}
// a rekord címe a küszöbbel a választott egységben (9.5: a szerver csak a számot küldi)
function recTitle(r) {
  if (r.thrQ === 'rainLt') return tf('{t} (< {v}/nap)', { t: r.title, v: rthr(r.thr) });
  if (r.thrQ === 'rainGe') return tf('{t} (≥ {v}/nap)', { t: r.title, v: rthr(r.thr) });
  return r.title;
}
// a hihetőségi határ fölötti hőmérséklet-csúcs jelzése (8.5)
function recWarn(r) {
  // egész mondatos sablonok: a címke egy tag közepén van, a súgóban szám is van (a kulcsgyűjtő így megtalálja)
  return r.unverified ? ' <span class="neg small" title="' + esc(tf('A hihetőségi határ ({v}) fölött: valószínűleg a napsütés melegítette fel a hőmérő árnyékolóját. Beállítások › Helyszín', { v: ttext(r.thr) })) + '">' + esc(tf('⚠ ellenőrizetlen')) + '</span>' : '';
}
function recDetail(r) {
  // a szerver ÉÉÉÉ.HH.NN dátumai helyi formában (pl. „2026. ápr. 1.”), mint a többi dátum (6.5)
  const d = (r.detail || '').replace(/(\d{4})\.(\d{2})\.(\d{2})/g, (m, y, mo, da) => DS.fmt(y + '-' + mo + '-' + da, { year: 'numeric', month: 'short', day: 'numeric' }));
  if (r.key === 'range') { const m = d.match(/(-?[\d,]+) → (-?[\d,]+) °C/); if (m) return ttext(parseFloat(m[1].replace(',', '.'))) .replace(' ' + tlabel(), '') + ' → ' + ttext(parseFloat(m[2].replace(',', '.'))); }
  if (r.key === 'gust') return windUnit() === 'kn' ? num(beaufortF(r.value), 1) + ' Bft' : d;
  return d;
}

// ------------------------------------------------------------------ akadálymentesség (7.3, 7.4)
// A gombként viselkedő nem-gomb elemek (rekordkártya, rendezhető fejléc, kattintható sor): fókuszálhatók, Enter / Szóköz = kattintás
document.addEventListener('keydown', e => {
  if ((e.key !== 'Enter' && e.key !== ' ') || e.repeat) return;
  const el = e.target;
  if (el && el.getAttribute && el.getAttribute('role') === 'button' && !/^(BUTTON|A|INPUT|SELECT|TEXTAREA)$/.test(el.tagName)) { e.preventDefault(); el.click(); }
});
// a szegmensgombok (24 óra / 7 nap, km/h / csomó, Év / Hónap…) és a fülsor állapota kiolvasható; az aktív állapotot nem csak a szín jelzi
function syncAria(root) {
  (root || document).querySelectorAll('.seg button').forEach(b => b.setAttribute('aria-pressed', b.classList.contains('on') ? 'true' : 'false'));
  document.querySelectorAll('#tabs button').forEach(b => { b.setAttribute('role', 'tab'); b.setAttribute('aria-selected', b.classList.contains('on') ? 'true' : 'false'); });
}
$('tabs').setAttribute('role', 'tablist');
new MutationObserver(muts => { if (muts.some(m => m.type === 'childList' || (m.target.matches && m.target.matches('.seg button, #tabs button')))) { clearTimeout(syncAria._t); syncAria._t = setTimeout(() => syncAria(), 50); } })
  .observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ['class'] });
syncAria();

// címke nélküli mezők neve (7.7): a fix mezőké kézzel, a táblázatban lévőké a sor első cellájából, máskor a helykitöltőből
const FIELD_NAMES = {
  windPeriod: 'Időszak', stMetric: 'Mennyiség', stHmMetric: 'Mennyiség a hőtérképen', stFavSel: 'Kedvenc időszakok', cmpMode: 'Hossz',
  stFavName: 'A kedvenc időszak neve', dTag: 'Címke', calMetric: 'Mennyiség', dText: 'Megjegyzés', dDate: 'Dátum', dZone: 'Zóna', dAmount: 'Mennyiség',
  repPick: 'Hónap vagy év', rainYear: 'Év', rainMonth: 'Hónap', rainMin: 'Legalább ennyi csapadék', schedKind: 'Gyakoriság', langSel: 'Nyelv',
  fontSel: 'Legkisebb betűméret', fontRange: 'Legkisebb betűméret (csúszka)', plLon: 'Tartalék hosszúság', plH3: 'Hőség-figyelő, III. fokozat',
  clFilter: 'Szűrés a változásnaplóban'
};
const RNUM_NAMES = { ay: 'tól: év', am: 'tól: hónap', ad: 'tól: nap', by: 'ig: év', bm: 'ig: hónap', bd: 'ig: nap' };
function autoLabel() {
  document.querySelectorAll('input:not([type=hidden]), select, textarea').forEach(e => {
    if (e.getAttribute('aria-label') || e.getAttribute('aria-labelledby') || (e.id && document.querySelector('label[for="' + e.id + '"]'))) return;
    const l = e.closest('label'); if (l && [...l.childNodes].some(n => n !== e && n.textContent.trim())) return;
    let name = FIELD_NAMES[e.id] || (e.classList.contains('rnum') && RNUM_NAMES[e.dataset.k]);
    if (!name) { const td = e.closest('td'); let c = td && td.previousElementSibling; while (c && !c.textContent.trim()) c = c.previousElementSibling; if (c) name = c.textContent.trim(); }
    if (!name && l && l.classList.contains('switch')) { const sib = l.nextElementSibling || l.parentElement; name = sib ? sib.textContent.trim().slice(0, 80) : ''; }
    if (!name && e.dataset.wt) { const w = e.closest('.w-t'); name = w && w.querySelector('span') ? w.querySelector('span').textContent.trim() + ' – célállapot' : ''; }
    if (!name && e.dataset.ci != null) name = tf('{n}. időszak kezdőnapja', { n: +e.dataset.ci + 1 });
    if (name && e.dataset.k === 'CsendesIg') name += ' (vége)';
    if (!name && e.placeholder) name = e.placeholder;
    if (name) e.setAttribute('aria-label', name.slice(0, 80));
  });
}
new MutationObserver(() => { clearTimeout(autoLabel._t); autoLabel._t = setTimeout(autoLabel, 150); }).observe(document.body, { subtree: true, childList: true });
autoLabel();

// minden állapotüzenet-hely bejelentett (7.11)
$('toast').setAttribute('role', 'status'); $('toast').setAttribute('aria-live', 'polite');
document.querySelectorAll('.msg').forEach(m => { if (!m.getAttribute('role')) m.setAttribute('role', 'status'); });

const SAVE_BTNS = '#placeSave, #alertSave, #schedApply, #bkSave, #calSave, #suSave, #metarSave';
// nem mentett változás jelzése a Beállítások kártyáin (7.18): a kártya címe mellett „● nem mentett”, mentéskor eltűnik
function markUnsaved(el) {
  const card = el.closest && el.closest('.settings > .card');
  // csak a mentés gombos kártyákon (a téma, nyelv, mértékegység azonnal érvényes)
  if (!card || !card.querySelector(SAVE_BTNS)) return;
  const h = card.querySelector('h3');
  if (h && !h.querySelector('.unsaved')) h.insertAdjacentHTML('beforeend', ' <span class="unsaved" title="A kártyán nem mentett változás van">● nem mentett</span>');
}
document.addEventListener('input', e => markUnsaved(e.target));
document.addEventListener('click', e => {
  const b = e.target.closest && e.target.closest(SAVE_BTNS);
  if (b) { const u = b.closest('.card').querySelector('h3 .unsaved'); if (u) setTimeout(() => u.remove(), 300); }
});
