// Tests for proof.mjs: node --test scripts/canvas-capabilities/
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';

const script = path.join(import.meta.dirname, 'proof.mjs');
const tmp = () => fs.mkdtempSync(path.join(os.tmpdir(), 'proof-'));
const vitest = (tests) => JSON.stringify({ testResults: [{ name: '/work/repo/client/src/a.test.ts', assertionResults: tests.map(([t, status]) => ({ ancestorTitles: ['A'], title: t, status })) }] });
const trx = (tests) => `<TestRun><Results>${tests.map(([n, o]) => `<UnitTestResult testName="${n}" outcome="${o}" />`).join('')}</Results></TestRun>`;
const bun = `<testsuites name="bun test"><testsuite name="src/p.test.ts" file="src/p.test.ts"><testsuite name="grp" file="src/p.test.ts"><testcase name="works" classname="grp" file="src/p.test.ts" /><testcase name="breaks" classname="grp" file="src/p.test.ts"><failure type="x" /></testcase></testsuite></testsuite></testsuites>`;
const cap = (id, checks) => ({ id, group: 'G', what: id, setups: ['D'], checks });
const client = (name) => ({ suite: 'client', file: 'client/src/a.test.ts', name });
const dotnet = (name) => ({ suite: 'dotnet', file: 'tests/X.cs', name });

function run(caps, files, extra = []) {
  const d = tmp();
  fs.writeFileSync(path.join(d, 'manifest.json'), JSON.stringify({ capabilities: caps }));
  fs.mkdirSync(path.join(d, 'results'));
  for (const [n, c] of Object.entries(files)) fs.writeFileSync(path.join(d, 'results', n), c);
  const r = spawnSync('node', [script, '--manifest', path.join(d, 'manifest.json'), '--results', path.join(d, 'results'), '--out', path.join(d, 'out'), ...extra], { encoding: 'utf8' });
  const proofFile = path.join(d, 'out', 'proof.json');
  return { code: r.status, out: r.stdout + r.stderr, proof: fs.existsSync(proofFile) ? JSON.parse(fs.readFileSync(proofFile)) : null, dir: d };
}

test('passes when every listed check ran green, and writes both files', () => {
  const r = run([cap('a', [client('A > ok'), dotnet('Ns.C.M')])], { 'v.json': vitest([['ok', 'passed']]), 'r.trx': trx([['Ns.C.M', 'Passed']]) });
  assert.equal(r.code, 0, r.out);
  assert.equal(r.proof.capabilities[0].status, 'pass');
  assert.ok(fs.existsSync(path.join(r.dir, 'out', 'proof.html')));
});

test('fails on a failing check, a check that did not run and a skipped one', () => {
  for (const [files, why] of [
    [{ 'v.json': vitest([['ok', 'failed']]) }, 'failed'],
    [{ 'v.json': vitest([['other', 'passed']]) }, 'did not run'],
  ]) {
    const r = run([cap('a', [client('A > ok')])], files);
    assert.equal(r.code, 1, why);
    assert.equal(r.proof.capabilities[0].status, 'fail', why);
  }
});

test('a skipped check shows as skipped, never proven: it fails, or only warns under --allow-uncovered', () => {
  const files = { 'v.json': vitest([['ok', 'skipped']]) };
  const strict = run([cap('a', [client('A > ok')])], files);
  assert.equal(strict.code, 1);
  assert.equal(strict.proof.capabilities[0].status, 'skipped');
  const lenient = run([cap('a', [client('A > ok')])], files, ['--allow-uncovered']);
  assert.equal(lenient.code, 0, lenient.out);
  assert.equal(lenient.proof.capabilities[0].status, 'skipped');
  assert.equal(lenient.proof.summary.passing, 0);
});

test('a check in another file with the same name is not this check', () => {
  const r = run([cap('a', [{ suite: 'client', file: 'client/src/b.test.ts', name: 'A > ok' }])], { 'v.json': vitest([['ok', 'passed']]) });
  assert.equal(r.code, 1);
});

test('a theory passes only when every row passes', () => {
  const ok = run([cap('a', [dotnet('Ns.C.T')])], { 'r.trx': trx([['Ns.C.T(x: 1)', 'Passed'], ['Ns.C.T(x: 2)', 'Passed']]) });
  assert.equal(ok.code, 0, ok.out);
  const bad = run([cap('a', [dotnet('Ns.C.T')])], { 'r.trx': trx([['Ns.C.T(x: 1)', 'Passed'], ['Ns.C.T(x: 2)', 'Failed']]) });
  assert.equal(bad.code, 1);
  const skipped = run([cap('a', [dotnet('Ns.C.T')])], { 'r.trx': trx([['Ns.C.T', 'NotExecuted']]) });
  assert.equal(skipped.code, 1);
});

test('a capability with no check fails, unless --allow-uncovered, which only warns', () => {
  const files = { 'v.json': vitest([['ok', 'passed']]) };
  const caps = [cap('a', [client('A > ok')]), cap('b', [])];
  assert.equal(run(caps, files).code, 1);
  const r = run(caps, files, ['--allow-uncovered']);
  assert.equal(r.code, 0, r.out);
  assert.equal(r.proof.summary.uncovered, 1);
});

test('reads the phone app\'s bun JUnit, with describe blocks and failures', () => {
  const m = (name) => ({ suite: 'mobile', file: 'mobile/src/p.test.ts', name });
  assert.equal(run([cap('a', [m('grp > works')])], { 'b.xml': bun }).code, 0);
  assert.equal(run([cap('a', [m('grp > breaks')])], { 'b.xml': bun }).code, 1);
});

test('a suite the path filters skipped is "not run here", not a failure', () => {
  const r = run([cap('a', [client('A > ok'), dotnet('Ns.C.M')])], { 'v.json': vitest([['ok', 'passed']]) }, ['--not-run', 'dotnet']);
  assert.equal(r.code, 0, r.out);
  assert.equal(r.proof.capabilities[0].status, 'notrun');
  // …but a skipped suite doesn't hide a failure in one that ran.
  const bad = run([cap('a', [client('A > ok'), dotnet('Ns.C.M')])], { 'v.json': vitest([['ok', 'failed']]) }, ['--not-run', 'dotnet']);
  assert.equal(bad.code, 1);
});

test('--compare shows regressions, fixes and checks that are no longer listed', () => {
  const caps = [cap('a', [client('A > ok')]), cap('b', [client('A > ok2')])];
  const before = run(caps, { 'v.json': vitest([['ok', 'passed'], ['ok2', 'failed']]) });
  const prev = path.join(before.dir, 'out', 'proof.json');
  const now = run([cap('a', [client('A > ok')]), cap('b', [client('A > ok2')])], { 'v.json': vitest([['ok', 'failed'], ['ok2', 'passed']]) }, ['--compare', prev]);
  assert.deepEqual(now.proof.diff.regressions, ['a']);
  assert.deepEqual(now.proof.diff.fixed, ['b']);
  const fewer = run([cap('a', []), cap('b', [client('A > ok2')])], { 'v.json': vitest([['ok2', 'passed']]) }, ['--compare', prev, '--allow-uncovered']);
  assert.equal(fewer.proof.diff.removedChecks.length, 1);
});

test('the real manifest is well formed: unique ids, known suites, no duplicate checks in a capability', () => {
  const m = JSON.parse(fs.readFileSync(path.join(import.meta.dirname, '../../tests/canvas-capabilities/capabilities.json'), 'utf8'));
  const ids = new Set();
  // The proof job checks out only the manifest and the script; a file that's absent there isn't a mistake (its checks
  // show "did not run" if the name is wrong).
  const fullCheckout = fs.existsSync(path.join(import.meta.dirname, '../../client'));
  for (const c of m.capabilities) {
    assert.ok(!ids.has(c.id), `duplicate id ${c.id}`); ids.add(c.id);
    assert.ok(c.group && c.what && c.setups.length, c.id);
    const keys = new Set();
    for (const k of c.checks) {
      assert.ok(['client', 'dotnet', 'e2e', 'mobile'].includes(k.suite), `${c.id}: suite ${k.suite}`);
      if (fullCheckout) assert.ok(fs.existsSync(path.join(import.meta.dirname, '../..', k.file)), `${c.id}: no file ${k.file}`);
      const key = k.suite + k.file + k.name;
      assert.ok(!keys.has(key), `${c.id}: ${k.name} listed twice`); keys.add(key);
    }
  }
});
