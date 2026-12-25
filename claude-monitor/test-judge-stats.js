'use strict';
const assert = require('assert/strict');
const fs = require('fs');
const os = require('os');
const path = require('path');
const S = require('./judge-stats');
const root = fs.mkdtempSync(path.join(os.tmpdir(), 'monitor-judge-stats-'));
const configs = [{ name: 'ds', model: 'ds' }, { name: 'grok', model: 'gork' }];
const startedAt = Date.now() - 600000;
const a = { pid: 100, startedAt, sessionId: '12345678-full-a', procStart: '10001' };
const b = { pid: 101, startedAt, sessionId: '87654321-full-b', procStart: '10002' };
let passed = 0;
function test(name, fn) { fn(); passed++; console.log('PASS ' + name); }
function dir(name) { const d = path.join(root, name); fs.mkdirSync(d); return d; }
function view(d, identity, kind = 'omp', list = [identity], cfg = configs) {
  return S.readStats(d, kind, list, cfg).windows[S.windowKey(identity)];
}
try {
  test('actual attempts, failure and fallback are independent of valid verdict', () => {
    const d = dir('attempts'); const t = S.openTracker(d);
    const failed = t.start(a, { name: 'ds', model: 'ds' }); t.finish(failed, false);
    const valid = t.start(a, { name: 'grok', model: 'gork' }); t.finish(valid, true);
    const pending = t.start(a, { name: 'ds', model: 'ds' });
    let v = view(d, a);
    assert.equal(v.total, 3);
    assert.deepEqual(v.judges.map(j => [j.calls, j.successes, j.failures, j.unresolved]), [[2, 0, 1, 1], [1, 1, 0, 0]]);
    t.finish(valid, false); t.finish(pending, true); t.finish(pending, true);
    v = view(d, a);
    assert.deepEqual(v.judges.map(j => [j.calls, j.successes, j.failures, j.unresolved]), [[2, 1, 1, 0], [1, 1, 0, 0]]);
    assert.equal(view(d, b).total, 0);
  });
  test('restart and repeated viewer reads cannot reset or duplicate counts', () => {
    const d = dir('restart'); let t = S.openTracker(d);
    t.finish(t.start(a, { name: 'ds', model: 'ds' }), true);
    const before = view(d, a);
    t = S.openTracker(d);
    for (let i = 0; i < 3; i++) assert.deepEqual(view(d, a), before);
    t.finish(t.start(a, { name: 'ds', model: 'ds' }), false);
    assert.equal(view(d, a).total, 2);
    fs.writeFileSync(path.join(d, 'monitor.log'), 'rotated unrelated log\n');
    fs.renameSync(path.join(d, 'monitor.log'), path.join(d, 'monitor-2026-11-07T12-00-00-000Z.log'));
    assert.equal(view(d, a).total, 2);
  });
  test('PID reuse, session change and creation-time representations', () => {
    const d = dir('identity'); const t = S.openTracker(d);
    t.finish(t.start(a, { name: 'ds', model: 'ds' }), true);
    assert.equal(view(d, { ...a, startedAt: startedAt + 1 }).total, 0);
    assert.equal(view(d, { ...a, sessionId: '12345678-full-other' }).total, 0);
    assert.equal(view(d, { ...a, procStart: 'different' }).total, 0);
    assert.equal(S.windowKey({ ...a, startedAt: new Date(startedAt).toISOString() }), S.windowKey(a));
    assert.equal(S.windowKey({ ...a, startedAt: '/Date(' + startedAt + ')/' }), S.windowKey(a));
    assert.equal(S.windowKey({ pid: 100 }), null);
  });
  test('requested model overrides and historical model identities stay distinct', () => {
    const d = dir('models'); const t = S.openTracker(d);
    t.finish(t.start(a, { name: 'ds', model: 'previous' }), true);
    const cfg = [{ name: 'ds', model: 'ds', extraBody: { model: 'overridden' } }];
    const v = view(d, a, 'omp', [a], cfg);
    assert.deepEqual(v.judges.map(j => [j.model, j.calls]), [['overridden', 0], ['previous', 1]]);
  });
  test('old log bounds exclude PID reuse, cache holds, duplicates and test logs', () => {
    const d = dir('history');
    const stamp = new Date(startedAt + 1000).toISOString();
    const line = '[' + stamp + '] pid 100 judge ds -> cutoff=false\n';
    fs.writeFileSync(path.join(d, 'monitor.log'), line + '[' + stamp + '] pid 100 still holding (judged-complete, 60s) - cached\n');
    fs.writeFileSync(path.join(d, 'monitor-2026-11-07T12-00-00-000Z.log'), line);
    fs.writeFileSync(path.join(d, 'monitor-test.log'), '[' + stamp + '] pid 100 judge fake -> cutoff=true\n');
    let v = view(d, a); assert.equal(v.available, false); assert.equal(v.history.total, 1);
    assert.equal(view(d, { ...a, startedAt: startedAt + 2000 }).history.total, 0);
    const t = S.openTracker(d); t.finish(t.start(a, { name: 'ds', model: 'ds' }), true);
    const since = JSON.parse(fs.readFileSync(path.join(d, 'judge-stats.json'), 'utf8')).trackingStartedAt;
    fs.appendFileSync(path.join(d, 'monitor.log'), '[' + since + '] pid 100 judge ds -> cutoff=true\n');
    v = view(d, a); assert.equal(v.total, 1); assert.equal(v.history.total, 1);
  });
  test('Claude prefix collisions are not assigned to arbitrary windows', () => {
    const d = dir('claude'); const stamp = new Date(startedAt + 1000).toISOString();
    fs.writeFileSync(path.join(d, 'monitor.log'), '[' + stamp + '] judge ds rejected cutoff for 12345678: complete\n');
    assert.equal(view(d, a, 'claude').history.total, 1);
    const other = { ...b, sessionId: '12345678-full-b' };
    assert.equal(view(d, a, 'claude', [a, other]).history.total, 0);
    assert.equal(view(d, { ...a, startedAt: startedAt + 2000 }, 'claude').history.total, 0);
  });
  test('unavailable or corrupt data cannot silently masquerade as zero calls', () => {
    const d = dir('corrupt'); fs.writeFileSync(path.join(d, 'judge-stats.json'), '{broken');
    const before = fs.readFileSync(path.join(d, 'judge-stats.json'), 'utf8');
    const t = S.openTracker(d); assert.ok(t.error);
    assert.equal(t.start(a, { name: 'ds', model: 'ds' }), null);
    assert.equal(view(d, a).available, false);
    assert.equal(view(d, a).total, null);
    assert.deepEqual(view(d, a).judges.map(j => [j.calls, j.successes, j.failures, j.unresolved]), [[null, null, null, null], [null, null, null, null]]);
    assert.equal(fs.readFileSync(path.join(d, 'judge-stats.json'), 'utf8'), before);
  });
  console.log(passed + ' behavioral cases passed; no network requests');
} finally { fs.rmSync(root, { recursive: true, force: true }); }
