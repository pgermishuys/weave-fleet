#!/usr/bin/env node
// The canvas capability proof: which of Fleet's canvas capabilities has a check, and is that check green?
//
//   node scripts/canvas-capabilities/proof.mjs --results <file|dir>... [options]
//
// Reads tests/canvas-capabilities/capabilities.json (the manifest) and the test results CI already produces:
//   - vitest JSON      (client:  vitest run --reporter=json --outputFile=...)
//   - .NET TRX         (dotnet:  dotnet test --logger trx; e2e: the E2E project's TRX)
//   - bun test JUnit   (mobile:  bun test --reporter=junit --reporter-outfile=...)
// A directory is searched recursively and each file is told apart by its content. No dependencies.
//
// It writes proof.json and a self-contained proof.html to --out, and exits 1 when
//   - a listed check failed, didn't run or was skipped, or
//   - a capability has no check at all (unless --allow-uncovered, which only warns).
//
// Options
//   --manifest <file>        default tests/canvas-capabilities/capabilities.json
//   --results <path>...      result files or folders (repeatable)
//   --screens <dir>          screenshots; <capability id>-*.png are linked from that capability
//   --out <dir>              default canvas-proof
//   --allow-uncovered        a capability without checks warns instead of failing
//   --not-run <suites>       comma list of suites (client,dotnet,e2e,mobile) that CI skipped on this pull request
//                            (the path filters in .github/scripts/ci-changes.sh). Their checks show as "not run on
//                            this PR" and don't fail; leave it off on main, where everything runs.
//   --compare <proof.json>   an older proof (main's): shows it beside this run, check by check
//   --label <text>           name of this run in the page (default "this run")
//   --compare-label <text>   name of the older run (default "main")
//   --title <text>           page title
import fs from 'node:fs';
import path from 'node:path';

// ── arguments ───────────────────────────────────────────────────────────────
const args = process.argv.slice(2);
const opt = { results: [], manifest: 'tests/canvas-capabilities/capabilities.json', out: 'canvas-proof', label: 'this run', compareLabel: 'main', notRun: [] };
for (let i = 0; i < args.length; i++) {
  const a = args[i];
  const next = () => { if (i + 1 >= args.length) die(`${a} needs a value`); return args[++i]; };
  if (a === '--results') { while (i + 1 < args.length && !args[i + 1].startsWith('--')) opt.results.push(args[++i]); }
  else if (a === '--manifest') opt.manifest = next();
  else if (a === '--screens') opt.screens = next();
  else if (a === '--out') opt.out = next();
  else if (a === '--allow-uncovered') opt.allowUncovered = true;
  else if (a === '--not-run') opt.notRun = next().split(',').map(s => s.trim()).filter(Boolean);
  else if (a === '--compare') opt.compare = next();
  else if (a === '--label') opt.label = next();
  else if (a === '--compare-label') opt.compareLabel = next();
  else if (a === '--title') opt.title = next();
  else die(`Unknown option ${a}`);
}
function die(msg) { console.error(`proof: ${msg}`); process.exit(2); }

// ── reading results ─────────────────────────────────────────────────────────
const unxml = s => s.replace(/&(#x[0-9a-f]+|#\d+|lt|gt|amp|quot|apos);/gi, (_, e) => {
  if (e[0] === '#') return String.fromCodePoint(e[1] === 'x' || e[1] === 'X' ? parseInt(e.slice(2), 16) : parseInt(e.slice(1), 10));
  return { lt: '<', gt: '>', amp: '&', quot: '"', apos: "'" }[e.toLowerCase()];
});
const attrs = s => { const o = {}; for (const m of s.matchAll(/([\w:.-]+)\s*=\s*"([^"]*)"/g)) o[m[1]] = unxml(m[2]); return o; };
const walk = p => {
  const st = fs.statSync(p, { throwIfNoEntry: false });
  if (!st) { console.warn(`proof: no such result path ${p}`); return []; }
  return st.isDirectory() ? fs.readdirSync(p).sort().flatMap(f => walk(path.join(p, f))) : [p];
};

// vitest: key = name; each carries the absolute test file. mobile: same, with the file relative to mobile/.
// trx: key = test name (theory rows carry their arguments in parentheses).
const R = { vitest: new Map(), bun: new Map(), trx: new Map() };
const loaded = { vitest: 0, bun: 0, trx: 0 };
const add = (kind, name, file, status) => { const m = R[kind]; if (!m.has(name)) m.set(name, []); m.get(name).push({ file, status }); };

for (const f of opt.results.flatMap(walk)) {
  const text = fs.readFileSync(f, 'utf8');
  if (f.endsWith('.json')) {
    let j; try { j = JSON.parse(text); } catch { continue; }
    if (!Array.isArray(j.testResults)) continue;
    loaded.vitest++;
    for (const file of j.testResults) for (const a of file.assertionResults ?? []) {
      const s = a.status === 'passed' ? 'pass' : a.status === 'failed' ? 'fail' : 'skip';
      add('vitest', [...(a.ancestorTitles ?? []), a.title].join(' > '), file.name.replaceAll('\\', '/'), s);
    }
  } else if (f.endsWith('.trx')) {
    loaded.trx++;
    for (const m of text.matchAll(/<UnitTestResult\b([^>]*)>/g)) {
      const a = attrs(m[1]);
      if (!a.testName) continue;
      const s = a.outcome === 'Passed' ? 'pass' : a.outcome === 'Failed' || a.outcome === 'Timeout' || a.outcome === 'Aborted' ? 'fail' : 'skip';
      add('trx', a.testName, '', s);
    }
  } else if (f.endsWith('.xml') && /<testsuites[^>]*name="bun test"/.test(text)) {
    loaded.bun++;
    const stack = [];
    let cur = null;
    for (const m of text.matchAll(/<(\/?)(testsuite|testcase|failure|error|skipped)\b([^>]*?)(\/?)>/g)) {
      const [, close, tag, rest, selfClose] = m;
      if (tag === 'testsuite') {
        if (close) stack.pop(); else { const a = attrs(rest); stack.push(a.name === a.file ? null : a.name); if (selfClose) stack.pop(); }
      } else if (tag === 'testcase') {
        if (close) { if (cur) { add('bun', cur.name, cur.file, cur.status); cur = null; } }
        else {
          const a = attrs(rest);
          cur = { name: [...stack.filter(Boolean), a.name].join(' > '), file: a.file ?? '', status: 'pass' };
          if (selfClose) { add('bun', cur.name, cur.file, cur.status); cur = null; }
        }
      } else if (cur && !close) cur.status = tag === 'skipped' ? 'skip' : 'fail';
    }
  }
}

// ── matching a manifest check against the results ──────────────────────────
const KIND = { client: 'vitest', mobile: 'bun', dotnet: 'trx', e2e: 'trx' };
function lookup(check) {
  const kind = KIND[check.suite];
  if (!kind) return { status: 'missing', detail: `unknown suite "${check.suite}"` };
  let hits;
  if (kind === 'trx') {
    // A theory's rows are "Name(arg: …)": the check names the method, and every row has to pass.
    hits = [...(R.trx.get(check.name) ?? [])];
    for (const [n, v] of R.trx) if (n.startsWith(check.name + '(')) hits.push(...v);
  } else {
    hits = (R[kind].get(check.name) ?? []).filter(h => h.file && (kind === 'bun' ? check.file.endsWith(h.file) : h.file.endsWith('/' + check.file)));
  }
  if (!hits.length) return { status: 'missing', detail: 'no result with this name: it was renamed, deleted or didn’t run' };
  if (hits.some(h => h.status === 'fail')) return { status: 'fail' };
  if (hits.some(h => h.status === 'skip')) return { status: 'skip', detail: 'skipped by the runner' };
  return { status: 'pass' };
}

// ── the manifest ────────────────────────────────────────────────────────────
const manifest = JSON.parse(fs.readFileSync(opt.manifest, 'utf8'));
const seenIds = new Set();
const screensFor = id => {
  if (!opt.screens || !fs.existsSync(opt.screens)) return [];
  return walk(opt.screens).filter(f => path.basename(f).startsWith(id + '-') && /\.(png|jpe?g|webp)$/i.test(f));
};
const outScreens = path.join(opt.out, 'screens');
fs.mkdirSync(opt.out, { recursive: true });

const caps = manifest.capabilities.map(c => {
  if (seenIds.has(c.id)) die(`capability id "${c.id}" is listed twice`);
  seenIds.add(c.id);
  const checks = c.checks.map(k => {
    if (opt.notRun.includes(k.suite)) return { ...k, status: 'notrun', detail: `${k.suite} tests didn’t run in this run (a pull request’s path filters skip suites it can’t affect)` };
    return { ...k, ...lookup(k) };
  });
  const screens = screensFor(c.id).map(f => {
    fs.mkdirSync(outScreens, { recursive: true });
    const dest = path.join(outScreens, path.basename(f));
    fs.copyFileSync(f, dest);
    return 'screens/' + path.basename(f);
  });
  const bad = checks.filter(k => ['fail', 'missing'].includes(k.status));
  const skipped = checks.filter(k => k.status === 'skip');
  // Proven means every check ran and passed here; one a path filter skipped makes it "not run here", not proven.
  const status = !checks.length ? 'uncovered' : bad.length ? 'fail' : skipped.length ? 'skipped' : checks.some(k => k.status === 'notrun') ? 'notrun' : 'pass';
  return { id: c.id, group: c.group, what: c.what, setups: c.setups, status, checks, screens };
});

const count = s => caps.filter(c => c.status === s).length;
const summary = {
  total: caps.length,
  covered: caps.filter(c => c.checks.length).length,
  uncovered: count('uncovered'),
  failing: count('fail'),
  notRun: count('notrun'),
  skipped: count('skipped'),
  passing: count('pass'),
  checks: caps.reduce((n, c) => n + c.checks.length, 0),
  checksFailing: caps.reduce((n, c) => n + c.checks.filter(k => ['fail', 'missing'].includes(k.status)).length, 0),
  checksSkipped: caps.reduce((n, c) => n + c.checks.filter(k => k.status === 'skip').length, 0),
};

// ── compared with an older proof ────────────────────────────────────────────
let older = null, diff = null;
if (opt.compare) {
  try { older = JSON.parse(fs.readFileSync(opt.compare, 'utf8')); }
  catch (e) { console.warn(`proof: can't read ${opt.compare} (${e.message}); showing this run alone`); }
}
const ckey = k => `${k.suite}|${k.file}|${k.name}`;
if (older) {
  const oc = new Map(older.capabilities.map(c => [c.id, c]));
  const regressions = [], fixed = [], added = [], removedChecks = [];
  for (const c of caps) {
    const o = oc.get(c.id);
    if (!o) { added.push(c.id); c.before = { status: null }; continue; }
    const ok = new Map(o.checks.map(k => [ckey(k), k]));
    for (const k of c.checks) { const p = ok.get(ckey(k)); k.before = p ? p.status : null; ok.delete(ckey(k)); }
    c.before = { status: o.status };
    c.removed = [...ok.values()].map(k => ({ suite: k.suite, file: k.file, name: k.name, before: k.status }));
    if (c.removed.length) removedChecks.push(...c.removed.map(k => ({ id: c.id, name: k.name })));
    const wasOk = o.status === 'pass', isBad = c.status === 'fail';
    if ((wasOk && isBad) || c.checks.some(k => k.before === 'pass' && ['fail', 'missing', 'skip'].includes(k.status))) regressions.push(c.id);
    if (o.status === 'fail' && c.status === 'pass') fixed.push(c.id);
  }
  const gone = [...oc.keys()].filter(id => !seenIds.has(id));
  diff = { regressions, fixed, added, removedCapabilities: gone, removedChecks };
}

// ── the files ───────────────────────────────────────────────────────────────
const proof = {
  generatedAt: new Date().toISOString(),
  label: opt.label,
  sha: process.env.GITHUB_SHA ?? null,
  notRunSuites: opt.notRun,
  resultFilesRead: loaded,
  summary,
  diff,
  capabilities: caps,
};
fs.writeFileSync(path.join(opt.out, 'proof.json'), JSON.stringify(proof, null, 1) + '\n');
fs.writeFileSync(path.join(opt.out, 'proof.html'), renderHtml(proof, opt));

// ── the verdict ─────────────────────────────────────────────────────────────
// A check the runner skipped is a gap like a capability without a check: it only warns under --allow-uncovered.
const failingChecks = caps.flatMap(c => c.checks.filter(k => ['fail', 'missing'].includes(k.status) || (k.status === 'skip' && !opt.allowUncovered)).map(k => ({ c, k })));
const skippedChecks = caps.flatMap(c => c.checks.filter(k => k.status === 'skip').map(k => ({ c, k })));
const line = `${summary.total} capabilities: ${summary.passing} proven, ${summary.failing} failing, ${summary.skipped} skipped, ${summary.uncovered} uncovered, ${summary.notRun} not run on this run; ${summary.checks} checks`;
console.log(line);
if (!loaded.vitest && !loaded.trx && !loaded.bun) console.warn('proof: no result files were read');
for (const { c, k } of failingChecks.slice(0, 60)) console.log(`${process.env.GITHUB_ACTIONS ? '::error::' : '✗ '}${c.id}: ${k.status === 'fail' ? 'failed' : k.status === 'skip' ? 'skipped' : 'did not run'}: ${k.name} (${k.file})`);
if (failingChecks.length > 60) console.log(`… and ${failingChecks.length - 60} more`);
if (opt.allowUncovered) for (const { c, k } of skippedChecks) console.log(`${process.env.GITHUB_ACTIONS ? '::warning::' : '! '}${c.id}: skipped by the runner: ${k.name}`);
if (summary.uncovered) {
  const names = caps.filter(c => c.status === 'uncovered').map(c => c.id).join(', ');
  console.log(`${process.env.GITHUB_ACTIONS ? (opt.allowUncovered ? '::warning::' : '::error::') : (opt.allowUncovered ? '! ' : '✗ ')}No check for ${summary.uncovered} capabilities: ${names}`);
}
if (process.env.GITHUB_STEP_SUMMARY) fs.appendFileSync(process.env.GITHUB_STEP_SUMMARY, markdownSummary(proof, opt));
process.exit(failingChecks.length || (summary.uncovered && !opt.allowUncovered) ? 1 : 0);

// ── markdown for $GITHUB_STEP_SUMMARY ───────────────────────────────────────
function markdownSummary(p, o) {
  const s = p.summary;
  let t = `### Canvas capabilities\n\n| Proven | Failing | Uncovered | Not run here | Checks |\n|---|---|---|---|---|\n| ${s.passing} of ${s.total} | ${s.failing} | ${s.uncovered + s.skipped} (${s.skipped} skipped) | ${s.notRun} | ${s.checks} (${s.checksFailing} bad) |\n\n`;
  if (p.diff) {
    const d = p.diff;
    t += `Compared with ${o.compareLabel}: ${d.regressions.length} regressed, ${d.fixed.length} fixed, ${d.added.length} new capabilities, ${d.removedCapabilities.length} capabilities and ${d.removedChecks.length} checks gone.\n\n`;
    if (d.regressions.length) t += `Regressed: ${d.regressions.map(i => '`' + i + '`').join(', ')}\n\n`;
    if (d.removedChecks.length) t += `Checks no longer listed: ${d.removedChecks.slice(0, 15).map(c => '`' + c.id + '`').join(', ')}${d.removedChecks.length > 15 ? ', …' : ''}\n\n`;
  }
  if (p.notRunSuites.length) t += `Skipped by the path filters on this pull request: ${p.notRunSuites.join(', ')}.\n\n`;
  const bad = p.capabilities.filter(c => c.status === 'fail');
  if (bad.length) t += `Failing: ${bad.map(c => '`' + c.id + '`').join(', ')}\n\n`;
  return t + 'The full page is the `canvas-proof` artifact (proof.html).\n';
}

// ── the page ────────────────────────────────────────────────────────────────
function renderHtml(p, o) {
  const esc = s => String(s).replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  const WORD = { pass: 'Proven', fail: 'Failing', uncovered: 'No check', notrun: 'Not run here', missing: 'Did not run', skip: 'Skipped', skipped: 'Skipped' };
  const pill = (st, label) => `<span class="pill ${st === 'missing' ? 'fail' : st === 'skip' || st === 'skipped' ? 'uncovered' : st}">${esc(label ?? WORD[st] ?? st)}</span>`;
  const mark = st => `<span class="mk ${st === 'missing' ? 'fail' : st === 'skip' ? 'uncovered' : st}" title="${esc(WORD[st] ?? st)}"></span>`;
  const SETUP = { D: 'Desktop alone', N: 'Node + desktop', MM: 'Several machines', Br: 'Browser', Ph: 'Phone app', PW: 'Phone web' };
  const s = p.summary, d = p.diff;
  const groups = [...new Set(p.capabilities.map(c => c.group))];
  const cmp = !!d;

  const checkRow = k => `<li class="chk ${k.status}">
      ${cmp ? `<span class="pair">${k.before === undefined ? '' : k.before === null ? '<span class="new">new</span>' : mark(k.before)}<span class="arrow">→</span>${mark(k.status)}</span>` : mark(k.status)}
      <span class="nm">${esc(k.name)}</span>
      <span class="fl">${esc(k.suite)} · ${esc(k.file)}${k.detail ? ' · ' + esc(k.detail) : ''}</span></li>`;

  const capBlock = c => {
    const bad = c.checks.filter(k => ['fail', 'missing', 'skip'].includes(k.status)).length;
    // (skipped checks are listed under "bad" in the count: they don't prove anything)
    const open = c.status === 'fail' ? ' open' : '';
    const head = cmp
      ? `<span class="pair">${c.before?.status ? pill(c.before.status) : '<span class="new">new</span>'}<span class="arrow">→</span>${pill(c.status)}</span>`
      : pill(c.status);
    return `<details class="cap ${c.status}"${open} id="${esc(c.id)}">
    <summary>
      <span class="id">${esc(c.id)}</span>
      <span class="what">${esc(c.what)}</span>
      <span class="meta">${c.setups.map(x => `<abbr class="setup" title="${esc(SETUP[x] ?? x)}">${esc(x)}</abbr>`).join('')}</span>
      <span class="n">${c.checks.length ? `${c.checks.length} check${c.checks.length === 1 ? '' : 's'}${bad ? `, ${bad} bad` : ''}` : 'no check yet'}</span>
      ${head}
    </summary>
    ${c.checks.length ? `<ul class="checks">${[...c.checks].sort((a, b) => rank(a.status) - rank(b.status)).map(checkRow).join('')}</ul>` : '<p class="none">Nothing proves this yet. A capability without a check can break without anyone being told.</p>'}
    ${(c.removed ?? []).length ? `<p class="gone">No longer listed since ${esc(o.compareLabel)}:</p><ul class="checks">${c.removed.map(k => `<li class="chk"><span class="nm">${esc(k.name)}</span><span class="fl">${esc(k.suite)} · ${esc(k.file)}</span></li>`).join('')}</ul>` : ''}
    ${c.screens.length ? `<p class="shots">${c.screens.map(f => `<a href="${esc(f)}">${esc(path.basename(f))}</a>`).join(' ')}</p>` : ''}
  </details>`;
  };

  // Checks that need attention first.
  const rank = st => ['fail', 'missing', 'skip', 'notrun'].indexOf(st) === -1 ? 9 : ['fail', 'missing', 'skip', 'notrun'].indexOf(st);
  const tile = (n, label, cls) => `<div class="tile ${cls}"><b>${n}</b><span>${label}</span></div>`;
  const list = (title, ids) => ids.length ? `<p class="dl"><b>${title}</b> ${ids.slice(0, 40).map(i => `<a href="#${esc(i)}">${esc(i)}</a>`).join(' ')}${ids.length > 40 ? ' …' : ''}</p>` : '';

  return `<!doctype html>
<html lang="en"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>${esc(o.title ?? 'Canvas capability proof')}</title>
<style>
/* Fleet's tokens (client/src/assets/main.css): dark by default, light under prefers-color-scheme. */
:root{--panel-bg:#141418;--card-bg:#1b1b20;--main-bg:#0d0d10;--border:rgba(255,255,255,.075);--border-strong:rgba(255,255,255,.14);--text:#e8e8ec;--muted:#8e8e9a;--accent:#6365f1;--accent-text:#8284f4;--accent-dim:rgba(99,102,241,.15);--running:#22c55e;--running-text:#22c55e;--idle:#f59e0b;--idle-text:#f59e0b;--error:#ef4444;--error-text:#ef5e5f;--complete-text:#4f8ff7;--radius-card:10px;--radius-btn:8px;--radius-panel:12px;--transition:150ms ease-out;--font:"Inter Variable",Inter,system-ui,-apple-system,sans-serif;color-scheme:dark}
@media (prefers-color-scheme:light){:root{--panel-bg:#fff;--card-bg:#fff;--main-bg:#f3f2ef;--border:rgba(26,25,24,.09);--border-strong:rgba(26,25,24,.2);--text:#1a1918;--muted:#67645f;--accent:#5b6ec7;--accent-text:#4d5ea9;--accent-dim:rgba(91,110,199,.12);--running:#16a149;--running-text:#107435;--idle:#d27306;--idle-text:#975304;--error:#dc2626;--error-text:#b92323;--complete-text:#2159d4;color-scheme:light}}
*{box-sizing:border-box}
body{margin:0;background:var(--main-bg);color:var(--text);font:14px/1.5 var(--font);-webkit-font-smoothing:antialiased}
a{color:var(--accent-text)}
:focus-visible{outline:2px solid var(--accent);outline-offset:2px}
main{max-width:1040px;margin:0 auto;padding:32px 20px 64px}
h1{font-size:24px;font-weight:600;margin:0 0 4px;letter-spacing:-.01em}
.sub{color:var(--muted);margin:0 0 24px;max-width:70ch}
.tiles{display:grid;grid-template-columns:repeat(auto-fit,minmax(130px,1fr));gap:10px;margin-bottom:20px}
.tile{background:var(--card-bg);border:1px solid var(--border);border-radius:var(--radius-card);padding:12px 14px}
.tile b{display:block;font-size:26px;font-weight:600;line-height:1.1;font-variant-numeric:tabular-nums}
.tile span{color:var(--muted);font-size:12px}
.tile.fail b{color:var(--error-text)}.tile.pass b{color:var(--running-text)}.tile.uncovered b{color:var(--idle-text)}
.bar{display:flex;height:8px;border-radius:99px;overflow:hidden;background:var(--border);margin:0 0 24px}
.bar i{display:block}.bar .pass{background:var(--running)}.bar .fail{background:var(--error)}.bar .uncovered{background:var(--idle)}.bar .notrun{background:var(--border-strong)}
.dl{margin:6px 0;color:var(--muted)}.dl b{color:var(--text);margin-right:6px}.dl a{margin-right:8px;font-family:ui-monospace,monospace;font-size:12px}
h2{font-size:12px;font-weight:600;letter-spacing:.06em;text-transform:uppercase;color:var(--muted);margin:32px 0 10px;display:flex;gap:10px;align-items:baseline}
h2 small{font-weight:400;letter-spacing:0;text-transform:none}
.cap{background:var(--card-bg);border:1px solid var(--border);border-radius:var(--radius-card);margin-bottom:6px;transition:border-color var(--transition)}
.cap:hover{border-color:var(--border-strong)}
.cap.fail{border-color:color-mix(in srgb,var(--error) 55%,transparent)}
.cap summary{display:grid;grid-template-columns:minmax(150px,200px) 1fr auto auto auto;gap:4px 14px;align-items:center;padding:10px 14px;cursor:pointer;list-style:none}
.cap summary::-webkit-details-marker{display:none}
.id{font:12px ui-monospace,SFMono-Regular,Menlo,monospace;color:var(--accent-text);overflow-wrap:anywhere}
.what{color:var(--text)}
.n{color:var(--muted);font-size:12px;white-space:nowrap}
.meta{display:flex;gap:4px}
.setup{font-size:11px;text-decoration:none;border:1px solid var(--border-strong);border-radius:6px;padding:0 5px;color:var(--muted)}
.pill{display:inline-block;border-radius:99px;padding:1px 9px;font-size:12px;font-weight:500;white-space:nowrap;background:color-mix(in srgb,var(--muted) 16%,transparent);color:var(--muted)}
.pill.pass{background:color-mix(in srgb,var(--running) 16%,transparent);color:var(--running-text)}
.pill.fail{background:color-mix(in srgb,var(--error) 14%,transparent);color:var(--error-text)}
.pill.uncovered{background:color-mix(in srgb,var(--idle) 16%,transparent);color:var(--idle-text)}
.pair{display:inline-flex;align-items:center;gap:6px}.arrow{color:var(--muted)}
.new{font-size:11px;color:var(--complete-text);border:1px solid currentColor;border-radius:99px;padding:0 6px}
.checks{list-style:none;margin:0;padding:2px 14px 12px;border-top:1px solid var(--border)}
.chk{display:grid;grid-template-columns:auto 1fr;gap:0 10px;padding:6px 0;border-bottom:1px solid var(--border)}
.chk:last-child{border-bottom:0}
.chk .nm{overflow-wrap:anywhere}
.chk .fl{grid-column:2;color:var(--muted);font:11px ui-monospace,monospace;overflow-wrap:anywhere}
.chk.fail .nm,.chk.missing .nm{color:var(--error-text)}.chk.skip .nm{color:var(--idle-text)}
.mk{display:inline-block;width:10px;height:10px;border-radius:50%;background:var(--muted);margin-top:5px}
.mk.pass{background:var(--running)}.mk.fail{background:var(--error)}.mk.uncovered{background:var(--idle)}
.none,.gone,.shots{margin:0;padding:10px 14px 12px;border-top:1px solid var(--border);color:var(--muted)}
.gone{color:var(--idle-text);padding-bottom:0;border:0}
.shots a{margin-right:10px}
footer{margin-top:40px;color:var(--muted);font-size:12px}
@media (max-width:640px){
  main{padding:20px 12px 48px}
  .cap summary{grid-template-columns:1fr auto;gap:4px 10px}
  .id{grid-column:1}.what{grid-column:1/-1;order:3}.meta{grid-column:1/-1;order:4}.n{order:5;grid-column:1}
  .cap summary>.pill,.cap summary>.pair{grid-column:2;grid-row:1;justify-self:end}
}
</style></head><body><main>
<h1>${esc(o.title ?? 'Canvas capability proof')}</h1>
<p class="sub">Every capability of Fleet's canvases, the checks that prove it, and whether each check ran green in ${esc(o.label)}${cmp ? ` (beside ${esc(o.compareLabel)})` : ''}. A capability with no check is a gap, and a check that fails or doesn't run fails CI.</p>
<div class="tiles">
${tile(`${s.passing}<small style="font-size:14px;color:var(--muted);font-weight:400"> / ${s.total}</small>`, 'capabilities proven', 'pass')}
${tile(s.failing, 'failing', s.failing ? 'fail' : '')}
${tile(s.uncovered, 'without a check yet', s.uncovered ? 'uncovered' : '')}
${s.skipped ? tile(s.skipped, 'skipped by the runner', 'uncovered') : ''}
${s.notRun ? tile(s.notRun, 'not run here: suite skipped', '') : ''}
${tile(s.checks, `checks (${s.checksFailing} bad)`, s.checksFailing ? 'fail' : '')}
</div>
<div class="bar" role="img" aria-label="${s.passing} proven, ${s.failing} failing, ${s.uncovered} without a check, ${s.notRun} not run">
<i class="pass" style="flex:${s.passing}"></i><i class="fail" style="flex:${s.failing}"></i><i class="notrun" style="flex:${s.notRun}"></i><i class="uncovered" style="flex:${s.uncovered + s.skipped}"></i></div>
${d ? `${list(`Regressed since ${esc(o.compareLabel)}`, d.regressions)}${list('Fixed', d.fixed)}${list('New capabilities', d.added)}${list('Capabilities gone', d.removedCapabilities)}${d.removedChecks.length ? `<p class="dl"><b>${d.removedChecks.length} checks</b> were listed on ${esc(o.compareLabel)} and aren't any more (open the capability to see which).</p>` : ''}` : ''}
${p.notRunSuites.length ? `<p class="dl"><b>Skipped in ${esc(o.label)}</b> ${p.notRunSuites.map(esc).join(', ')}: those suites didn’t run, so their checks show “not run here”. On main everything runs.</p>` : ''}
${groups.map(g => {
  const cs = p.capabilities.filter(c => c.group === g);
  const ok = cs.filter(c => c.status === 'pass').length;
  return `<h2>${esc(g)} <small>${ok} of ${cs.length} proven</small></h2>\n${cs.map(capBlock).join('\n')}`;
}).join('\n')}
<footer>Setups: ${Object.entries(SETUP).map(([k, v]) => `<b>${k}</b> ${esc(v)}`).join(' · ')}. Generated ${esc(p.generatedAt)}${p.sha ? ` for ${esc(p.sha.slice(0, 9))}` : ''} by scripts/canvas-capabilities/proof.mjs.</footer>
</main></body></html>
`;
}
