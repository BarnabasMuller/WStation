'use strict';
/* Értesítési lista (3.0 – 4.3): harang a fejlécben az olvasatlanok számával; a riasztások (fagy, szél, felhőszakadás…) utólag is megnézhetők.
   A lista a program egészéé: minden munkaterület értesítése benne van. */

let NOTIF = { seen: 0, items: [] };
const NOTIF_ICON = { fagy: '❄️', hoseg: '🌡️', nyomas: '📉', szel: '💨', eso: '🌧️', nincsadat: '📡', utemezo: '⚠️' };
async function loadNotifications() {
  try { const r = await api('/api/sys/notifications', { process: true }); if (r && Array.isArray(r.items)) { NOTIF = r; renderBell(); } }
  catch (e) { logError(e); }   // a harang nélkül minden más működik
}
function renderBell() {
  const n = NOTIF.items.filter(x => x.t > NOTIF.seen).length, b = $('bellCount');
  b.textContent = n > 99 ? '99+' : n; b.classList.toggle('hidden', !n);
  $('btnBell').setAttribute('aria-label', trWhole('Értesítések') + (n ? ' – ' + tf('{n} olvasatlan', { n }) : ''));
}
async function openNotifications() {
  await loadNotifications();
  const many = WORKSPACES.length > 1, name = id => { const w = wsInfo(id); return w ? ' · <span class="notr">' + esc(wsName(w)) + '</span>' : ''; };
  openModal('<h2>Értesítések</h2>' + (NOTIF.items.length ? '<div class="nt-list">' + NOTIF.items.map(x =>
    '<div class="nt' + (x.t > NOTIF.seen ? ' new' : '') + '"><span class="nt-i" aria-hidden="true">' + (NOTIF_ICON[x.key] || '🔔') + '</span><div><b>' + esc(x.title) + '</b>' + (x.t > NOTIF.seen ? ' <span class="tag mild">új</span>' : '') +
    '<div>' + esc(x.text) + '</div><div class="muted small">' + F.full.format(x.t) + (many ? name(x.ws) : '') + '</div></div></div>').join('') + '</div>'
    : '<p class="muted">Még nincs értesítés. Itt jelennek meg a riasztások (fagy, nyomásesés, szél, felhőszakadás, hőség).</p>'));
  const t = Math.max(0, ...NOTIF.items.map(x => x.t));
  if (t <= NOTIF.seen) return;
  try { await post('/api/sys/notifications/read', { t }, { process: true }); NOTIF.seen = t; renderBell(); }
  catch (e) { logError(e); }   // legfeljebb olvasatlannak látszik továbbra is
}
$('btnBell').addEventListener('click', openNotifications);
// az ütemezett Letöltő a program tudta nélkül is írhat bele
setInterval(loadNotifications, 5 * 60000);
