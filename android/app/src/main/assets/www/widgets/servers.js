import { D, ago, degText, fmtRate, h, METRICS, r1, t, tp } from '../main.js';
import { W } from '../registry.js';

// ---------------------------------------------------------------- remote servers
// The CPU, RAM, GPU and network of machines that are not this computer. Nothing is read from them here: a small
// script on each server pushes its numbers to this PC's agent (POST /api/push/server-<name>, see docs/REMOTE-SERVERS.md)
// and the widget draws what arrived. Each server is one column; within the column the four metrics stack top to
// bottom (CPU, RAM, GPU, network). A server that stops pushing is never shown as if it were alive: its last numbers
// stay but the column goes dim and says how old they are. A metric the server cannot report (no GPU card, no
// network reading) keeps its row and says "No data" — it is never dropped and never a made-up number.
//
// What a push carries (every number optional but the ones you want drawn; percentages 0–100, memory in GB, rates in
// bytes per second):
//   {"name":"ADA","cpu":42,"ramUsed":12.3,"ramTotal":32,"gpu":78,"gpuMemUsed":4.2,"gpuMemTotal":24,
//    "gpuTemp":65,"cpuTemp":58,"netDownBps":120000,"netUpBps":34000,"ttl":86400}
// "ttl" (seconds) is the push store's own: once it passes the value is gone and the column says "No data yet" again.

const PREFIX = 'server-';
const STALE_DEFAULT = 90; // seconds; the script on a server pushes far more often than this
const MAX_COLS = 12;
const NET_FLOOR = 1e6; // the network bar's smallest full scale: 1 MB/s, so an idle server still reads as idle

/** A server name as a push key's suffix: lower case, one dash between words, no other punctuation. */
export function serverSlug(name) {
  return String(name ?? '').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 40);
}

/** The name a key alone gives: "server-rogue-one" reads as "Rogue One". */
function prettyKey(key) {
  const rest = key.toLowerCase().startsWith(PREFIX) ? key.slice(PREFIX.length) : key;
  const words = rest.split(/[-_.]+/).filter(Boolean).map((w) => w.charAt(0).toUpperCase() + w.slice(1));
  return words.join(' ') || key;
}

const num = (v) => {
  if (typeof v === 'number') return Number.isFinite(v) ? v : null;
  if (typeof v === 'string' && v.trim() !== '' && Number.isFinite(Number(v))) return Number(v);
  return null;
};
const pct = (v) => (v == null ? null : Math.max(0, Math.min(100, v)));

/**
 * What the widget draws, one view per column. With `o.servers` (comma-separated names) exactly those names become
 * columns — a name nothing pushed for stays as "No data yet" — and without it every pushed key that starts with
 * "server-" becomes one, in name order. Pure, so a test can feed it a push store's shape directly.
 */
export function serverViews(push, o = {}, now = Date.now()) {
  const items = push && typeof push === 'object' ? push : {};
  const own = (k) => (Object.prototype.hasOwnProperty.call(items, k) ? items[k] : null); // not Object.prototype for "__proto__"
  const staleMs = (num(o.staleAfter) ?? STALE_DEFAULT) * 1000;
  const wanted = String(o.servers ?? '').split(',').map((s) => s.trim()).filter(Boolean).slice(0, MAX_COLS);
  const slugOf = (key) => serverSlug(key.toLowerCase().startsWith(PREFIX) ? key.slice(PREFIX.length) : key);

  let keys;
  if (wanted.length) {
    const all = Object.keys(items);
    keys = wanted.map((name) => {
      const slug = serverSlug(name);
      const hit = all.find((k) => slugOf(k) === slug || serverSlug(own(k)?.data?.name) === slug);
      return { name, key: hit || PREFIX + slug };
    });
  } else {
    keys = Object.keys(items)
      .filter((k) => k.length <= 64 && k.toLowerCase().startsWith(PREFIX))
      .map((key) => ({ name: null, key }))
      .sort((a, b) => prettyKey(a.key).localeCompare(prettyKey(b.key)));
  }

  return keys.slice(0, MAX_COLS).map(({ name, key }) => {
    const item = own(key);
    const d = item && item.data && typeof item.data === 'object' ? item.data : {};
    const ramUsed = num(d.ramUsed), ramTotal = num(d.ramTotal);
    return {
      key,
      name: typeof d.name === 'string' && d.name.trim() ? d.name.trim().slice(0, 24) : (name || prettyKey(key)),
      missing: !item,
      stale: !!item && item.at != null && now - item.at > staleMs,
      at: item?.at ?? null,
      cpu: pct(num(d.cpu)),
      ram: pct(ramTotal > 0 && ramUsed != null ? (ramUsed / ramTotal) * 100 : num(d.ramPct)),
      ramUsed, ramTotal,
      gpu: pct(num(d.gpu)),
      gpuMemUsed: num(d.gpuMemUsed), gpuMemTotal: num(d.gpuMemTotal),
      gpuTemp: num(d.gpuTemp), cpuTemp: num(d.cpuTemp),
      netDown: num(d.netDownBps), netUp: num(d.netUpBps),
    };
  });
}

/** The line a row's tooltip carries: what the number is made of, when the push said more. */
function barTip(v, which) {
  if (v.missing) return '';
  const parts = [];
  if (which === 'ram' && v.ramUsed != null && v.ramTotal > 0) parts.push(`${r1(v.ramUsed)} / ${Math.round(v.ramTotal)} ${tp('GB')}`);
  if (which === 'gpu') {
    if (v.gpuMemUsed != null && v.gpuMemTotal > 0) parts.push(`${r1(v.gpuMemUsed)} / ${Math.round(v.gpuMemTotal)} ${tp('GB')}`);
    if (v.gpuTemp != null) parts.push(degText(v.gpuTemp));
  }
  if (which === 'cpu' && v.cpuTemp != null) parts.push(degText(v.cpuTemp));
  if (which === 'net') {
    if (v.netDown != null) parts.push('↓ ' + fmtRate(v.netDown).join(' '));
    if (v.netUp != null) parts.push('↑ ' + fmtRate(v.netUp).join(' '));
  }
  return parts.join(' · ');
}

/** The value a row shows: a percent for the loads, the rate itself for the network. */
function rowText(v, which) {
  if (which === 'net') return v.netDown == null ? null : fmtRate(v.netDown).join(' ');
  const value = v[which];
  return value == null ? null : `${Math.round(value)}%`;
}

/** The network bar's full scale: the busiest this server has been seen since the widget mounted, never under 1 MB/s. */
function netScale(peaks, key) {
  return Math.max(NET_FLOOR, (peaks.get(key) || 0) * 1.15);
}

const ROWS = [
  { k: 'cpu', label: () => tp(METRICS.cpu.label), cls: 'cpu' },
  { k: 'ram', label: () => tp(METRICS.ram.label), cls: 'ram' },
  { k: 'gpu', label: () => tp(METRICS.gpu.label), cls: 'gpu' },
  { k: 'net', label: () => tp(METRICS.net.label), cls: 'net' },
];

W['remote-servers'] = {
  needs: ['push', 'tick'],
  create(box, { o }) {
    const root = h('div', 'srv-root');
    if (o.title) box.append(h('div', 'w-title', o.title));
    box.append(root);
    const peaks = new Map(); // per key, the busiest network reading since mount: the network bar's own scale
    let cols = []; // the drawn columns that have numbers: { col, age, parts }, in view order
    let sig = null; // what they were built from: keys, names, missing and stale — values paint over the top

    const build = (views) => {
      cols = [];
      root.replaceChildren();
      if (!views.length) {
        root.append(h('div', 'srv-empty', t('w.noDataYet'), h('code', null, `POST /api/push/${PREFIX}<name>`)));
        return;
      }
      for (const v of views) {
        const col = h('div', 'srv-col');
        const name = h('div', 'srv-name', v.name);
        name.title = v.key;
        const age = h('div', 'srv-age');
        col.append(name, age);
        let parts = null;
        if (v.missing) {
          col.append(h('div', 'srv-nodata', t('w.noDataYet')));
        } else {
          const rows = h('div', 'srv-rows');
          parts = ROWS.map((b) => {
            const val = h('span', 'srv-val', '—');
            const row = h('div', `srv-row ${b.cls}`, h('div', 'srv-rhead', h('span', 'srv-lbl', b.label()), val),
              h('div', 'srv-track', h('div', `srv-fill ${b.cls}`)));
            rows.append(row);
            return { b, row, val, fill: row.lastChild.lastChild };
          });
          col.append(rows);
        }
        root.append(col);
        if (parts) cols.push({ col, age, parts });
      }
    };

    const paint = (v, c) => {
      for (const p of c.parts) {
        const which = p.b.k;
        const text = rowText(v, which);
        if (p.val.textContent !== (text ?? tp('No data'))) p.val.textContent = text ?? tp('No data');
        // the bar: the percent itself for the loads, the network against this server's own busiest reading
        const width = which === 'net'
          ? (v.netDown == null ? 0 : pct((v.netDown / netScale(peaks, v.key)) * 100))
          : (v[which] ?? 0);
        const w = `${Math.round(width)}%`;
        if (p.fill.style.width !== w) p.fill.style.width = w;
        // the gauge's own thresholds on the loads: warn from 85, red from 95 — the same the local tiles use;
        // the network has no "too much", it keeps its own colour
        const level = which === 'net' || v[which] == null ? '' : v[which] >= 95 ? ' crit' : v[which] >= 85 ? ' hi' : '';
        const cls = `srv-row ${p.b.cls}${level}${text == null ? ' nodata' : ''}`;
        if (p.row.className !== cls) p.row.className = cls;
        const tip = barTip(v, which);
        if (p.row.title !== tip) p.row.title = tip;
      }
      const age = v.at != null ? ago(v.at) : '';
      if (c.age.textContent !== age) c.age.textContent = age;
      const cls = v.stale ? 'srv-col stale' : 'srv-col';
      if (c.col.className !== cls) c.col.className = cls;
    };

    return {
      update() {
        const views = serverViews(D.push, o, Date.now());
        for (const v of views) if (v.netDown != null) peaks.set(v.key, Math.max(peaks.get(v.key) || 0, v.netDown));
        const next = JSON.stringify(views.map((v) => [v.key, v.name, v.missing, v.stale]));
        if (next !== sig) { build(views); sig = next; }
        // cols line up with the views that have numbers, in the same order: paint always draws the newest numbers,
        // even when the columns themselves did not change (a value that only moves must never stay frozen)
        const live = views.filter((v) => !v.missing);
        for (let i = 0; i < cols.length; i++) paint(live[i], cols[i]);
      },
    };
  },
};
