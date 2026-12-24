'use strict';
/* Általános hibakezelő (3.0 – 4.3): ami hiba a felületen sehol nincs lekezelve, arról a felhasználó üzenetet kap, a részlete pedig a hibanaplóba
   kerül (/api/sys/clienterror). Az app.js ELŐTT töltődik be, hogy annak a hibáit is lássa; a $, a toast és a post csak hibakor kell. */

const ERR_SENT = new Map();   // hiba → mikor jelentettük: ugyanazt 10 percen belül nem küldjük és nem mutatjuk újra
// részlet a naplóba, üzenet nélkül (olyan hibához, amelyet a felület már lekezelt, de tudni kell róla); true, ha most új
function logError(e, where) {
  console.error(e);
  // a szerver válaszában jött hibát a szerver naplózta; a megszakadt kapcsolaton nincs mit és hova küldeni
  if (e && (e.api || e.name === 'AbortError' || e.message === 'Failed to fetch')) return true;
  const message = String(e && e.message || e || 'ismeretlen hiba').slice(0, 500), stack = String(e && e.stack || '').slice(0, 1400), key = message + '|' + (where || stack.slice(0, 200)), now = Date.now();
  if (now - (ERR_SENT.get(key) || 0) < 10 * 60000) return false;
  if (ERR_SENT.size > 100) ERR_SENT.clear();
  ERR_SENT.set(key, now);
  if (typeof post === 'function') try { post('/api/sys/clienterror', { message: (e && e.name && e.name !== 'Error' ? e.name + ': ' : '') + message, where: where || '', stack }, { process: true }).catch(() => { }); } catch (x) { }
  return true;
}
function showError(e, where) {
  if (!logError(e, where) || typeof toast !== 'function') return;
  // a szerver hibaüzenete kész, érthető mondat; a program saját hibájáé nem az
  toast('⚠ ' + (e && e.api ? e.message : e && e.message === 'Failed to fetch' ? 'A program nem válaszol. Ha bezártad, indítsd el újra.'
    : 'Váratlan hiba történt a felületen. Ha valami nem működik, töltsd újra (F5).'), 9000);
}
window.addEventListener('error', ev => {
  // a ResizeObserver figyelmeztetése ártalmatlan (a böngésző a következő képkockában pótolja)
  if (/^ResizeObserver loop/.test(ev.message || '')) return;
  showError(ev.error || new Error(ev.message || 'ismeretlen hiba'), String(ev.filename || '').replace(/^.*\//, '') + ':' + ev.lineno + ':' + ev.colno);
});
window.addEventListener('unhandledrejection', ev => showError(ev.reason));
