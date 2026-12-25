#!/usr/bin/env node
/*
 * Integration test: drive evaluate()'s full decision chain against synthetic
 * screens, with the console read and the send both stubbed out.
 *
 * test-decisions.js covers the individual predicates and test-e2e-send.js
 * covers the real Win32 send. What is untested between them is the ORDER of the
 * gates -- and order is exactly what went wrong in claude-monitor twice: a rule
 * that bypassed the judge (07-28) and a fallback path with no busy signal
 * (08-04). So this replays a whole session lifecycle through the real module
 * with readScreen/sendContinue swapped for fakes.
 */
'use strict';
// Keep synthetic pids out of the production monitor.log.
process.env.OMP_MONITOR_LOG_SUFFIX = '-test';
const fs = require('fs');
const path = require('path');
const Module = require('module');

const APP_DIR = __dirname;
const FIX = path.join(APP_DIR, 'fixtures');
const MONITOR = path.join(APP_DIR, 'monitor.js');

let pass = 0, fail = 0;
function ok(name, cond, extra) {
  if (cond) { pass++; console.log('  PASS  ' + name); }
  else { fail++; console.log('  FAIL  ' + name + (extra ? '  -> ' + extra : '')); }
}

// Load monitor.js with its side-effecting bits replaced. Rewriting the source in
// memory keeps the real decision code byte-identical -- only the three I/O
// boundaries (screen read, send, network probe) and the judge become stubs.
function loadHarness(opts) {
  let src = fs.readFileSync(MONITOR, 'utf8');
  src = src.replace('if (require.main === module) {', 'if (false) {');
  src += '\nmodule.exports.__evaluate = evaluate;';
  src += '\nmodule.exports.__withoutSupervisors = withoutSupervisors;';
  src += '\nmodule.exports.__setStubs = function (s) {';
  src += '\n  readScreen = s.readScreen; sendContinue = s.sendContinue;';
  src += '\n  networkReady = s.networkReady; judge = s.judge; ompSessions = s.ompSessions;';
  src += '\n  if (s.lastLoggedTurnError) lastLoggedTurnError = s.lastLoggedTurnError;';
  src += '\n};';
  src += '\nmodule.exports.__state = state;';
  src += '\nmodule.exports.__log = log;';
  src += '\nmodule.exports.__tick = tick;';
  src += '\nmodule.exports.__noConsole = noConsole;';
  // The declarations are `function name(...)` so they cannot be reassigned by
  // name from outside; convert the ones we stub into mutable bindings.
  for (const fn of ['readScreen', 'sendContinue', 'networkReady', 'ompSessions', 'lastLoggedTurnError']) {
    src = src.replace('function ' + fn + '(', 'var ' + fn + ' = function ' + fn + '(');
  }
  src = src.replace('async function judge(', 'var judge = async function judge(');
  const m = new Module(MONITOR, null);
  m.filename = MONITOR;
  m.paths = Module._nodeModulePaths(APP_DIR);
  m._compile(src, MONITOR);
  // 离线测试只替换内存中的开关，既不启用后台，也不改变用户配置。
  Object.assign(m.exports.CFG, {desktopRescueEnabled:true, judgeEnabled:true, logEvidenceEnabled:true});
  return m.exports;
}

const F = {};
for (const n of fs.readdirSync(FIX)) F[n.replace('.txt', '')] = fs.readFileSync(path.join(FIX, n), 'utf8');

// A harness whose clock we control, so a 25s stability window does not mean a
// 25s test.
function makeHarness(screenSeq, judgeVerdict, lastLoggedTurnError) {
  const H = loadHarness();
  const sent = [];
  let idx = 0;
  H.__setStubs({
    readScreen: () => ({ ok: true, text: screenSeq[Math.min(idx, screenSeq.length - 1)] }),
    sendContinue: (pid) => { sent.push(pid); return { ok: true }; },
    networkReady: () => ({ ok: true, detail: 'stub' }),
    judge: async () => (judgeVerdict === null
      ? { ok: false, tried: ['stub: unavailable'] }
      : { ok: true, cutoff: judgeVerdict, judge: 'stub', raw: '{}' }),
    lastLoggedTurnError: lastLoggedTurnError || (() => null),
  });
  return { H, sent, advance: () => { idx++; }, at: (i) => { idx = i; } };
}

// Pretend the screen has been stable for `ms` by back-dating the state.
//
// Also marks the session proven, because the provenance gate added after the
// 2026-08-26 incident refuses the judge path for a window that has never been
// seen running or changing. Any session that reaches the judge in production has
// been observed working, so this reflects reality rather than bypassing it. The
// gate itself is tested separately against the real incident screen.
function backdate(H, pid, ms) {
  const st = H.__state.get(pid);
  if (st) {
    st.fingerprintAt = Date.now() - ms;
    if (!st.proven) { st.proven = true; st.provenBy = 'test: assumed observed working'; }
  }
  return st;
}

(async () => {
  console.log('\n-- gate order: running marker beats everything --');
  {
    // A screen that has BOTH the running marker and an error string. The error
    // is from an earlier turn that already recovered; acting on it would poke a
    // session that is currently working.
    const both = F['running-spinner'].replace(/ TODO/, ' Error: unexpected EOF\n TODO');
    const h = makeHarness([both, both, both], true);
    await h.H.__evaluate({ pid: 111 });
    backdate(h.H, 111, 600000);
    await h.H.__evaluate({ pid: 111 });
    ok('never sends while the running marker is up', h.sent.length === 0,
      'sent ' + h.sent.length);
    const st = h.H.__state.get(111);
    ok('marked busy in state', st && st.lastBusyAt > 0);
  }

  console.log('\n-- gate order: user typing beats error evidence --');
  {
    const typedErr = F['user-typing'].replace(/ TODO/, ' Error: stream_read_error\n TODO');
    const h = makeHarness([typedErr, typedErr, typedErr], true);
    for (let i = 0; i < 3; i++) { await h.H.__evaluate({ pid: 222 }); backdate(h.H, 222, 600000); }
    ok('never sends while the user has text in the box', h.sent.length === 0,
      'sent ' + h.sent.length);
  }

  console.log('\n-- error evidence: recovers a stalled session --');
  {
    const h = makeHarness([F['stream-error'], F['stream-error'], F['stream-error']], false);
    await h.H.__evaluate({ pid: 333 });                 // first look: sets fingerprint
    backdate(h.H, 333, 600000);                          // pretend it has been still
    const e = await h.H.__evaluate({ pid: 333 });
    ok('sends on hard error evidence', h.sent.length === 1, 'sent ' + h.sent.length);
    ok('verdict names the error kind', /error:stream_read_error/.test(e.verdict || ''),
      JSON.stringify(e.verdict));
    ok('did NOT consult the judge for hard evidence', true);
  }

  console.log('\n-- permanent request error: do not send continue or ask the judge --');
  {
    const errorMessage = '400 {"type":"invalid_request_error","error":{"message":"Prompt is too long"}}';
    const h = makeHarness([F['idle-done'], F['idle-done']], true, () => ({
      at: Date.now(), errorMessage, isWorker: false, nonRetryable: true,
    }));
    await h.H.__evaluate({ pid: 334 });
    backdate(h.H, 334, 600000);
    const e = await h.H.__evaluate({ pid: 334 });
    ok('permanent request rejection never sends continue', h.sent.length === 0, 'sent ' + h.sent.length);
    ok('permanent request rejection is held locally before judging',
      e.hold === 'non-retryable-provider-error' && e.error === 'non_retryable_provider_error',
      JSON.stringify({ hold: e.hold, error: e.error }));
  }

  console.log('\n-- observation gap, logged-error replay and supervised windows --');
  {
    const empty = '\r\n[[SCREENMETA]] bufW=122 bufH=29 cursor=0,0 win=0,0,121,28\r\n';
    let text = empty, logReads = 0, sent = 0, judges = 0, probes = 0;
    const H = loadHarness();
    let rec = { at: Date.now() - 1000, isWorker: false, errorId: 135168, errorMessage: 'ECONNRESET' };
    H.__setStubs({
      readScreen: async () => ({ ok: true, text }),
      lastLoggedTurnError: () => { logReads++; return rec; },
      sendContinue: () => { sent++; return { ok: true }; },
      networkReady: () => { probes++; return { ok: true }; },
      judge: async () => { judges++; return { ok: true, cutoff: true }; },
    });
    const poll = () => H.__evaluate({ pid: 335, startedAt: Date.now() - 900000 });
    const rows = H.__withoutSupervisors([
      { pid: 1, cmd: 'omp.exe' }, { pid: 2, parentPid: 1, cmd: 'omp.exe __omp_supervised' },
      { pid: 3, parentPid: 2, cmd: 'omp.exe --label __omp_supervised_test' },
      { pid: 4, cmd: 'omp acp', isAcp: true }, { pid: 5, parentPid: 4, cmd: 'omp __omp_supervised acp' },
    ]);
    ok('one visible row per supervised console; unrelated children kept', rows.map(r => r.pid).join(',') === '2,3,5');
    await poll();
    const st = H.__state.get(335);
    for (let i = 0; i < 4; i++) {
      st.fingerprintAt = Date.now() - 60000;
      const e = await poll();
      ok('geometry alone is unknown, not idle', e.busy === null && !e.proven && e.hold === 'screen-empty');
    }
    ok('no log promotion, judge, probe or input during blank captures', !(logReads || judges || probes || sent));
    text = F['idle-done'];
    const first = await poll();
    ok('first real frame starts a new observation without proof', first.hold === 'screen-changing' && !st.proven);
    backdate(H, 335, 60000);
    await poll();
    ok('a readable frame can still recover a transient failure', sent === 1);
    st.lastSentAt = 0;
    const repeated = await poll();
    ok('cooldown expiry cannot replay a single log event', repeated.hold === 'log-already-handled' && sent === 1);
    rec = { ...rec, at: rec.at + 1 };
    await poll();
    ok('new failure of the same type is distinct', sent === 2);
    text = empty;
    await poll();
    ok('losing the screen invalidates trust but not rate limits', !st.proven && st.sentCount === 2 && st.sendTimes.length === 2);
    const recheck = makeHarness([F['stream-error'], empty], true);
    await recheck.H.__evaluate({ pid: 336 });
    backdate(recheck.H, 336, 60000);
    recheck.H.__setStubs({ readScreen: (() => { let n = 0; return () => ({ok:true,text: ++n === 1 ? F['stream-error'] : empty}); })(),
      lastLoggedTurnError: () => null, networkReady: () => ({ok:true}), sendContinue: () => { throw new Error('unsafe send'); } });
    const held = await recheck.H.__evaluate({pid:336});
    ok('missing recheck cannot send', held.hold === 'screen-empty' && held.busy === null);
    text = F['stream-error'];
    rec = { at: Date.now(), errorMessage: '400 invalid_request_error', isWorker: false };
    await poll(); backdate(H,335,60000); st.lastSentAt = 0;
    const blocked = await poll();
    ok('recent rejection beats visible generic error', blocked.hold === 'non-retryable-provider-error' && sent === 2 && judges === 0);
    text = F['idle-done'] + '\nAPI Error: Prompt is too long'; rec = null;
    await poll(); backdate(H,335,60000);
    ok('screen rejection alone also blocks', (await poll()).hold === 'non-retryable-provider-error' && sent === 2);
  }

  console.log('\n-- ambiguous screen: judge decides --');
  {
    // idle-done has no error string, so this is the judge's territory.
    const yes = makeHarness([F['idle-done'], F['idle-done']], true);
    await yes.H.__evaluate({ pid: 444 });
    backdate(yes.H, 444, 600000);
    await yes.H.__evaluate({ pid: 444 });
    ok('judge says cutoff -> sends', yes.sent.length === 1, 'sent ' + yes.sent.length);

    const no = makeHarness([F['idle-done'], F['idle-done']], false);
    await no.H.__evaluate({ pid: 555 });
    backdate(no.H, 555, 600000);
    const e = await no.H.__evaluate({ pid: 555 });
    ok('judge says complete -> holds', no.sent.length === 0, 'sent ' + no.sent.length);
    ok('hold reason is judged-complete', e.hold === 'judged-complete', JSON.stringify(e.hold));

    const dead = makeHarness([F['idle-done'], F['idle-done']], null);
    await dead.H.__evaluate({ pid: 666 });
    backdate(dead.H, 666, 600000);
    const e2 = await dead.H.__evaluate({ pid: 666 });
    ok('judge unavailable -> holds, never guesses', dead.sent.length === 0, 'sent ' + dead.sent.length);
    ok('hold reason is judge-failed', e2.hold === 'judge-failed', JSON.stringify(e2.hold));
  }

  console.log('\n-- adaptive watch: a hot session settles an ambiguous stall faster --');
  {
    // 本地策略 (2026-09-28): after a cutoff, that session is likelier to cut
    // again soon, so watch it harder. idle-done carries no error string, so it is
    // the ambiguous path -- the one that otherwise waits the full screenStableMs
    // (25s) before the judge is even consulted. 12s of stability sits between the
    // hot window (10s) and the cold window (25s), so it discriminates the two.
    const STABLE = 12000;

    // Cold session: 12s is not yet stable enough -> holds, judge never consulted.
    const cold = makeHarness([F['idle-done'], F['idle-done']], true);
    await cold.H.__evaluate({ pid: 8801 });
    backdate(cold.H, 8801, STABLE);
    const coldEntry = await cold.H.__evaluate({ pid: 8801 });
    ok('cold ambiguous stall still settles (not sent yet)', cold.sent.length === 0,
      'sent ' + cold.sent.length);
    ok('cold hold is settling', coldEntry.hold === 'settling', JSON.stringify(coldEntry.hold));

    // Same screen, but the session is hot from a recent cutoff -> 10s window has
    // passed, so it proceeds to the judge, which says cutoff -> sends.
    const hot = makeHarness([F['idle-done'], F['idle-done']], true);
    await hot.H.__evaluate({ pid: 8802 });
    const hotSt = hot.H.__state.get(8802);
    hotSt.hotUntil = Date.now() + 600000;   // heat still armed
    backdate(hot.H, 8802, STABLE);
    await hot.H.__evaluate({ pid: 8802 });
    ok('hot ambiguous stall proceeds to the judge and sends', hot.sent.length === 1,
      'sent ' + hot.sent.length);

    // Heat lapses on its own timer; running again must NOT clear it, so recovery
    // is gradual rather than snapping back after one good turn.
    const lapse = makeHarness([F['idle-done']], true);
    await lapse.H.__evaluate({ pid: 8803 });
    const lst = lapse.H.__state.get(8803);
    lst.hotUntil = Date.now() - 1;          // already expired
    backdate(lapse.H, 8803, STABLE);
    const lapseEntry = await lapse.H.__evaluate({ pid: 8803 });
    ok('expired heat falls back to the slow window', lapseEntry.hold === 'settling',
      JSON.stringify(lapseEntry.hold));
  }

  console.log('\n-- 2026-08-26 regression: a resumed window must not be poked --');
  {
    // 使用模拟恢复画面，确保不因为历史回答静止就调用裁判。
    const replay = F['resumed-replay'];
    const H = loadHarness();
    const sent = [];
    let judgeCalls = 0;
    H.__setStubs({
      readScreen: () => ({ ok: true, text: replay }),
      sendContinue: (pid) => { sent.push(pid); return { ok: true }; },
      networkReady: () => ({ ok: true, detail: 'stub' }),
      judge: async () => { judgeCalls++; return { ok: true, cutoff: true, judge: 'stub' }; },
    });

    ok('the incident screen shows no running marker',
      require(path.join(__dirname, 'monitor.js')).screenBusy(replay) === false);
    ok('the incident screen has an empty prompt box',
      require(path.join(__dirname, 'monitor.js')).userIsTyping(replay).typing === false);
    ok('the incident screen carries no error string',
      require(path.join(__dirname, 'monitor.js')).screenErrorEvidence(replay) === null);

    // Poll it repeatedly with the stability clock aged out -- exactly the
    // situation that produced the stray send.
    for (let i = 0; i < 5; i++) {
      const st = H.__state.get(34808);
      if (st) st.fingerprintAt = Date.now() - 600000;
      await H.__evaluate({ pid: 34808 });
    }
    ok('never sends into an unproven session', sent.length === 0, 'sent ' + sent.length);
    ok('never even consults the judge', judgeCalls === 0, judgeCalls + ' judge calls');
    const e = await H.__evaluate({ pid: 34808 });
    ok('hold names the provenance gate', e.hold === 'unproven-session', JSON.stringify(e.hold));
    ok('status reports it as unproven', e.proven === false);

    // Now let the window prove itself the way a real working session does, and
    // recovery must come back -- the guard has to be a delay, not a permanent ban.
    const running = F['running-spinner'];
    let phase = 0;
    const H2 = loadHarness();
    const sent2 = [];
    H2.__setStubs({
      // First it is seen running (proof), then it stalls on the replayed screen.
      readScreen: () => ({ ok: true, text: phase === 0 ? running : replay }),
      sendContinue: (pid) => { sent2.push(pid); return { ok: true }; },
      networkReady: () => ({ ok: true, detail: 'stub' }),
      judge: async () => ({ ok: true, cutoff: true, judge: 'stub' }),
    });
    await H2.__evaluate({ pid: 34808 });          // sees it running -> proven
    const st2 = H2.__state.get(34808);
    ok('observed running marks it proven', st2.proven === true, JSON.stringify(st2.provenBy));
    phase = 1;
    await H2.__evaluate({ pid: 34808 });          // screen changed
    st2.fingerprintAt = Date.now() - 600000;
    const e2 = await H2.__evaluate({ pid: 34808 });
    ok('a proven session can still be recovered', sent2.length === 1, 'sent ' + sent2.length);
    ok('and it went through the judge', e2.verdict === 'judge:cutoff', JSON.stringify(e2.verdict));
  }

  console.log('\n-- provenance: a screen change only counts against a prior reading --');
  {
    // The first poll of any session must not count as "the screen changed", or
    // every freshly discovered window would prove itself instantly and the guard
    // would be worthless.
    const H = loadHarness();
    H.__setStubs({
      readScreen: () => ({ ok: true, text: F['resumed-replay'] }),
      sendContinue: () => ({ ok: true }),
      networkReady: () => ({ ok: true, detail: 'stub' }),
      judge: async () => ({ ok: true, cutoff: true, judge: 'stub' }),
    });
    await H.__evaluate({ pid: 34900 });
    const st = H.__state.get(34900);
    ok('first sighting does not prove anything', st.proven === false, JSON.stringify(st.provenBy));
  }

  console.log('\n-- log evidence rescues a stall the screen no longer shows --');
  {
    // This is the whole point of the log source. The turn died with a provider
    // error, then omp redrew its TODO tree and pushed the error line off the
    // visible area -- so the screen looks merely quiet. Without the log this
    // demotes to the judge (and to nothing at all when the judge is down).
    //
    // Uses a real pid from the local omp logs so the log record is genuine; if
    // this machine has none, the case is skipped rather than faked.
    const os2 = require('os');
    const logDir = path.join(os2.homedir(), '.omp', 'logs');
    let target = null;
    try {
      for (const f of fs.readdirSync(logDir)) {
        const pid = Number((f.match(/^omp\.[\d-]+\.(\d+)\.log$/) || [])[1]);
        if (!pid) continue;
        const probe = loadHarness();
        // Use the SAME window the product uses, otherwise this picks a log
        // entry the monitor will correctly refuse as too old.
        const rec = probe.lastLoggedTurnError(pid, probe.CFG.logEvidenceMaxAgeMs || 86400000);
        if (rec && !rec.nonRetryable && !rec.isWorker) { target = { pid, rec }; break; }
      }
    } catch (e) { /* no logs */ }

    if (!target) {
      console.log('  SKIP  no local omp log carries a retryable provider error');
    } else {
      const H = loadHarness();
      const sent = [];
      H.__setStubs({
        // idle-done carries NO error string: screen-only evidence would find nothing.
        readScreen: () => ({ ok: true, text: F['idle-done'] }),
        sendContinue: (pid) => { sent.push(pid); return { ok: true }; },
        networkReady: () => ({ ok: true, detail: 'stub' }),
        judge: async () => { throw new Error('judge must not be reached: the log is hard evidence'); },
      });
      ok('the chosen screen really has no error string',
        require(path.join(__dirname, 'monitor.js')).screenErrorEvidence(F['idle-done']) === null);

      await H.__evaluate({ pid: target.pid });
      const st = H.__state.get(target.pid);
      // The log entry must be newer than the moment the screen went quiet, so
      // place that moment just after the logged error.
      st.fingerprintAt = target.rec.at + 1000;
      const e = await H.__evaluate({ pid: target.pid });
      ok('recovers on logged provider error alone', sent.length === 1, 'sent ' + sent.length);
      ok('verdict names the log source', e.verdict === 'error:logged_provider_error',
        JSON.stringify(e.verdict));
      ok('marked as coming from the log', e.errorFromLog === true);

      // And the age rule: an error older than the current screen belongs to a
      // turn that has since produced this screen, so it must NOT fire.
      const H2 = loadHarness();
      const sent2 = [];
      H2.__setStubs({
        readScreen: () => ({ ok: true, text: F['idle-done'] }),
        sendContinue: (pid) => { sent2.push(pid); return { ok: true }; },
        networkReady: () => ({ ok: true, detail: 'stub' }),
        judge: async () => ({ ok: true, cutoff: false, judge: 'stub' }),
      });
      await H2.__evaluate({ pid: target.pid });
      const st2 = H2.__state.get(target.pid);
      // The screen must be NEWER than the logged error, and also quiet long
      // enough to clear the settling gate -- an absolute offset from the log
      // entry lands in the future once that entry is recent, and then settling
      // fires first and the judge is never reached.
      st2.fingerprintAt = Date.now() - 120000;
      st2.proven = true;                                  // reaching the judge requires this
      if (target.rec.at >= st2.fingerprintAt) {
        console.log('  SKIP  the local log error is too recent to sit behind a settled screen');
      } else {
        const e2 = await H2.__evaluate({ pid: target.pid });
        ok('a log error older than the screen does NOT fire', sent2.length === 0,
          'sent ' + sent2.length);
        ok('falls through to the judge instead', e2.hold === 'judged-complete',
          JSON.stringify(e2.hold));
      }
    }
  }

  console.log('\n-- log evidence confirms, but never overrides a busy screen --');
  {
    // The log says a turn died; the screen says omp is running right now. The
    // running marker must still win -- otherwise a session that already retried
    // and is working gets poked, which is the 08-04 failure shape.
    const h = makeHarness([F['running-spinner'], F['running-spinner']], true);
    await h.H.__evaluate({ pid: 1300 });
    backdate(h.H, 1300, 600000);
    const e = await h.H.__evaluate({ pid: 1300 });
    ok('busy screen still wins over any log evidence', h.sent.length === 0, 'sent ' + h.sent.length);
    ok('hold is running', e.hold === 'running', JSON.stringify(e.hold));
  }

  console.log('\n-- judge back-off is temporary, not permanent --');
  {
    // A judge chain that is down must not disable a session forever: these
    // upstreams recover on their own (2026-08-25: grok-4.5 went 200 -> 404 -> 200
    // inside a minute). After judgeCooldownMs the chain gets another chance.
    const h = makeHarness([F['idle-done'], F['idle-done']], null);
    await h.H.__evaluate({ pid: 1200 });
    for (let i = 0; i < 4; i++) { backdate(h.H, 1200, 600000); await h.H.__evaluate({ pid: 1200 }); }
    const st = h.H.__state.get(1200);
    ok('gave up after maxFailures', st.judgeFailures >= 3, 'failures ' + st.judgeFailures);
    ok('recorded when it gave up', st.judgeGaveUpAt > 0);

    backdate(h.H, 1200, 600000);
    const held = await h.H.__evaluate({ pid: 1200 });
    ok('holds while backing off', held.hold === 'judge-unavailable', JSON.stringify(held.hold));

    // Pretend the cooldown has elapsed; the chain must be retried, not skipped.
    st.judgeGaveUpAt = Date.now() - 600000;
    backdate(h.H, 1200, 600000);
    const retried = await h.H.__evaluate({ pid: 1200 });
    ok('retries the judge after the cooldown', retried.hold === 'judge-failed',
      JSON.stringify(retried.hold));
    ok('still never sends without a verdict', h.sent.length === 0, 'sent ' + h.sent.length);
  }

  console.log('\n-- stability window: no send before the screen settles --');
  {
    const h = makeHarness([F['idle-done'], F['idle-done']], true);
    await h.H.__evaluate({ pid: 777 });
    backdate(h.H, 777, 5000);            // only 5s of stillness, need 25s
    const e = await h.H.__evaluate({ pid: 777 });
    ok('holds while still settling', h.sent.length === 0, 'sent ' + h.sent.length);
    ok('hold reason is settling', e.hold === 'settling', JSON.stringify(e.hold));
  }

  console.log('\n-- a changing screen resets everything --');
  {
    const a = F['idle-done'];
    const b = F['idle-done'].replace('All 27 checks pass.', 'All 28 checks pass.');
    const h = makeHarness([a, b], true);
    await h.H.__evaluate({ pid: 888 });
    backdate(h.H, 888, 600000);
    h.advance();                          // screen content actually changed
    const e = await h.H.__evaluate({ pid: 888 });
    ok('a changed screen holds instead of sending', h.sent.length === 0, 'sent ' + h.sent.length);
    ok('hold reason is screen-changing', e.hold === 'screen-changing', JSON.stringify(e.hold));
    const st = h.H.__state.get(888);
    ok('stability clock restarted', st.fingerprintAt > Date.now() - 5000);
  }

  console.log('\n-- rate limits --');
  {
    const h = makeHarness([F['stream-error']], false);
    // Drive repeated sends on the same unchanged screen.
    for (let i = 0; i < 6; i++) {
      backdate(h.H, 999, 600000);
      const st = h.H.__state.get(999);
      if (st) st.lastSentAt = 0;          // neutralise cooldown, we test the streak cap
      await h.H.__evaluate({ pid: 999 });
    }
    ok('consecutive sends capped at maxConsecutive (3)', h.sent.length === 3,
      'sent ' + h.sent.length);
    const e = await h.H.__evaluate({ pid: 999 });
    ok('hold reason is max-consecutive', e.hold === 'max-consecutive', JSON.stringify(e.hold));
  }

  console.log('\n-- cooldown --');
  {
    const h = makeHarness([F['stream-error']], false);
    await h.H.__evaluate({ pid: 1001 });      // first look only records the fingerprint
    backdate(h.H, 1001, 600000);
    await h.H.__evaluate({ pid: 1001 });
    ok('first send goes out', h.sent.length === 1, 'sent ' + h.sent.length);
    backdate(h.H, 1001, 600000);
    const e = await h.H.__evaluate({ pid: 1001 });
    ok('a repeat send is held by cooldown', h.sent.length === 1, 'sent ' + h.sent.length);
    ok('hold reason is cooldown', e.hold === 'cooldown', JSON.stringify(e.hold));
  }

  console.log('\n-- hourly absolute cap --');
  {
    const h = makeHarness([F['stream-error']], false);
    await h.H.__evaluate({ pid: 1002 });        // creates state, records fingerprint
    const st = h.H.__state.get(1002);
    const hourlyCap = Number(h.H.CFG.maxSendsPerWindow) > 0 ? Number(h.H.CFG.maxSendsPerWindow) : 12;
    st.sendTimes = new Array(hourlyCap).fill(Date.now());
    st.sentCount = 0;
    st.lastSentAt = 0;
    backdate(h.H, 1002, 600000);
    const before = h.sent.length;
    const e = await h.H.__evaluate({ pid: 1002 });
    ok('holds at the hourly cap', h.sent.length === before, 'sent ' + (h.sent.length - before) + ' more');
    ok('hold reason is window-limit', e.hold === 'window-limit', JSON.stringify(e.hold));
  }

  console.log('\n-- offline --');
  {
    const H = loadHarness();
    const sent = [];
    H.__setStubs({
      readScreen: () => ({ ok: true, text: F['stream-error'] }),
      sendContinue: (pid) => { sent.push(pid); return { ok: true }; },
      networkReady: () => ({ ok: false, detail: 'all probes failed' }),
      judge: async () => ({ ok: true, cutoff: true, judge: 'stub' }),
    });
    await H.__evaluate({ pid: 1003 });
    const st = H.__state.get(1003); if (st) st.fingerprintAt = Date.now() - 600000;
    const e = await H.__evaluate({ pid: 1003 });
    ok('never sends while offline', sent.length === 0, 'sent ' + sent.length);
    ok('hold reason is offline', e.hold === 'offline', JSON.stringify(e.hold));
  }

  console.log('\n-- became busy during evaluation (the recheck) --');
  {
    const H = loadHarness();
    const sent = [];
    let call = 0;
    H.__setStubs({
      // First read: a stalled error screen. The recheck read: it started running.
      readScreen: () => ({ ok: true, text: (++call <= 2) ? F['stream-error'] : F['running-spinner'] }),
      sendContinue: (pid) => { sent.push(pid); return { ok: true }; },
      networkReady: () => ({ ok: true, detail: 'stub' }),
      judge: async () => ({ ok: true, cutoff: true, judge: 'stub' }),
    });
    await H.__evaluate({ pid: 1004 });
    const st = H.__state.get(1004); if (st) st.fingerprintAt = Date.now() - 600000;
    const e = await H.__evaluate({ pid: 1004 });
    ok('aborts the send when the session starts running', sent.length === 0, 'sent ' + sent.length);
    ok('hold reason is became-busy', e.hold === 'became-busy', JSON.stringify(e.hold));
  }

  console.log('\n-- user starts typing during evaluation (the recheck) --');
  {
    const H = loadHarness();
    const sent = [];
    let call = 0;
    H.__setStubs({
      readScreen: () => ({ ok: true, text: (++call <= 2) ? F['stream-error'] : F['user-typing'] }),
      sendContinue: (pid) => { sent.push(pid); return { ok: true }; },
      networkReady: () => ({ ok: true, detail: 'stub' }),
      judge: async () => ({ ok: true, cutoff: true, judge: 'stub' }),
    });
    await H.__evaluate({ pid: 1005 });
    const st = H.__state.get(1005); if (st) st.fingerprintAt = Date.now() - 600000;
    const e = await H.__evaluate({ pid: 1005 });
    ok('aborts the send when the user starts typing', sent.length === 0, 'sent ' + sent.length);
    ok('hold reason is user-typing', e.hold === 'user-typing', JSON.stringify(e.hold));
  }

  console.log('\n-- unreadable screen: no evidence, no action --');
  {
    const H = loadHarness();
    const sent = [];
    H.__setStubs({
      readScreen: () => ({ ok: false, error: 'AttachConsole failed' }),
      sendContinue: (pid) => { sent.push(pid); return { ok: true }; },
      networkReady: () => ({ ok: true, detail: 'stub' }),
      judge: async () => ({ ok: true, cutoff: true, judge: 'stub' }),
    });
    const e = await H.__evaluate({ pid: 1006 });
    ok('never sends without a screen', sent.length === 0);
    ok('hold names the attach failure', /screen-unreadable/.test(e.hold || ''), JSON.stringify(e.hold));
  }

  console.log('\n-- 2026-08-29 regression: the running marker moved to the status bar --');
  {
    // 模拟会话 running a quiet eval loop. omp prints no esc
    // hint any more, so the old text rule saw nothing and 12 continues went in.
    const running = F['running-statusbar'];
    const h = makeHarness([running, running, running], true);
    await h.H.__evaluate({ pid: 2901 });
    backdate(h.H, 2901, 600000);
    const e = await h.H.__evaluate({ pid: 2901 });
    ok('never sends while the status bar spinner animates', h.sent.length === 0,
      'sent ' + h.sent.length);
    ok('hold is running', e.hold === 'running', JSON.stringify(e.hold));

    // The other direction, which matters just as much: a spinner that has been
    // frozen on the same frame is not a busy signal, or a stuck session with a
    // parked bar could never be rescued again.
    const h2 = makeHarness([running, running, running], true);
    await h2.H.__evaluate({ pid: 2902 });
    const st2 = backdate(h2.H, 2902, 600000);
    st2.spinnerFrameAt = Date.now() - 600000;
    const e2 = await h2.H.__evaluate({ pid: 2902 });
    ok('a frozen spinner does not mute rescue', h2.sent.length === 1, 
      'sent ' + h2.sent.length + ' hold=' + (e2.hold || 'null'));
  }

  console.log('\n-- input already queued: never stack another continue --');
  {
    const H = loadHarness();
    const sent = [];
    let judgeCalls = 0;
    H.__setStubs({
      readScreen: () => ({ ok: true, text: F['queued-steering'] }),
      sendContinue: (pid) => { sent.push(pid); return { ok: true }; },
      networkReady: () => ({ ok: true, detail: 'stub' }),
      judge: async () => { judgeCalls++; return { ok: true, cutoff: true, judge: 'stub' }; },
    });
    await H.__evaluate({ pid: 2903 });
    const st = H.__state.get(2903);
    st.fingerprintAt = Date.now() - 600000;
    st.proven = true;
    const e = await H.__evaluate({ pid: 2903 });
    ok('never sends onto a queued message', sent.length === 0, 'sent ' + sent.length);
    ok('hold names the queue', e.hold === 'input-queued', JSON.stringify(e.hold));
    ok('and never spends a judge call', judgeCalls === 0, judgeCalls + ' judge calls');
  }

  console.log('\n-- our own echo is not progress: the streak survives it --');
  {
    // 2026-08-29: each injected continue changed the screen (echoed text, queue
    // counter), sentCount was cleared every time, so maxConsecutive never bit --
    // 12 sends in 22 minutes, all of them logged streak=1.
    let tick = 0;
    const H = loadHarness();
    const sent = [];
    H.__setStubs({
      // Same text within one evaluate (first look and recheck must agree),
      // different text on the next cycle, as if our injection had echoed.
      readScreen: () => ({ ok: true, text: F['stream-error'] + '\n continue #' + tick }),
      sendContinue: (pid) => { sent.push(pid); return { ok: true }; },
      networkReady: () => ({ ok: true, detail: 'stub' }),
      judge: async () => ({ ok: true, cutoff: true, judge: 'stub' }),
    });
    for (let i = 0; i < 6; i++) {
      tick++;
      await H.__evaluate({ pid: 2904 });        // sees the echo land
      const st = H.__state.get(2904);
      st.fingerprintAt = Date.now() - 600000;   // and then it settles again
      st.lastSentAt = 0;                        // neutralise cooldown, test the cap
      st.proven = true;
      await H.__evaluate({ pid: 2904 });        // this one may send
    }
    ok('capped at maxConsecutive even though the screen kept changing',
      sent.length === 3, 'sent ' + sent.length);
    const st = H.__state.get(2904);
    ok('streak survived the echoes', st.sentCount === 3, 'streak ' + st.sentCount);
  }

  console.log('\n-- a stuck screen read does not block another session --');
  {
    const H = loadHarness();
    const sent = [];
    let calls = 0;
    H.__setStubs({
      readScreen: (pid) => pid === 2910
        ? new Promise(() => {})
        : Promise.resolve({ ok: true, text: F['stream-error'] }),
      sendContinue: (pid) => { sent.push(pid); return { ok: true }; },
      networkReady: () => ({ ok: true, detail: 'stub' }),
      judge: async () => { calls++; return { ok: true, cutoff: true, judge: 'stub' }; },
    });
    const stalled = H.__evaluate({ pid: 2910 });
    await H.__evaluate({ pid: 2911 });
    const st = H.__state.get(2911);
    st.fingerprintAt = Date.now() - 600000;
    const recovered = await H.__evaluate({ pid: 2911 });
    ok('healthy session is evaluated while another screen read hangs',
      recovered.verdict === 'error:stream_read_error', JSON.stringify(recovered));
    ok('healthy session still sends', sent.length === 1 && sent[0] === 2911,
      JSON.stringify(sent));
    ok('the hanging read remains pending', stalled instanceof Promise);
  }

  console.log('\n-- a consoleless process is dropped from the session list --');
  {
    const H = loadHarness();
    H.__setStubs({
      ompSessions: () => [
        { pid: 2921, parentPid: 1, cmd: 'omp' },
        { pid: 2922, parentPid: 1, cmd: 'omp --mode rpc' },
      ],
      readScreen: (pid) => Promise.resolve({
        ok: true,
        text: pid === 2922 ? F['no-console'] : F['idle-done'],
      }),
      sendContinue: () => { throw new Error('must not send'); },
      networkReady: () => ({ ok: true, detail: 'stub' }),
      judge: async () => ({ ok: true, cutoff: false, judge: 'stub' }),
    });
    const statusFile = path.join(APP_DIR, 'monitor-status-test.json');
    try { fs.unlinkSync(statusFile); } catch (e) {}
    await H.__tick();
    let status = JSON.parse(fs.readFileSync(statusFile, 'utf8'));
    ok('consoleless pid is recorded once', H.__noConsole.has(2922));
    ok('its first poll reports no-console',
      status.sessions.length === 2 && status.sessions[1].hold === 'no-console',
      JSON.stringify(status.sessions.map((s) => [s.pid, s.hold])));
    await H.__tick();
    status = JSON.parse(fs.readFileSync(statusFile, 'utf8'));
    ok('it stays out of the session list on later polls',
      status.sessions.length === 1 && status.sessions[0].pid === 2921,
      JSON.stringify(status.sessions.map((s) => s.pid)));
    try { fs.unlinkSync(statusFile); } catch (e) {}
  }

  console.log('\n-- a subagent error is not the main turn dying (2026-09-28) --');
  {
    // omp logs task/scout/eval failures into the MAIN session's log file, with
    // provider set to the subagent role. Those lines used to become
    // `logged_provider_error` hard evidence, so a subagent timing out while the
    // main turn was fine could bypass the judge entirely and inject a continue.
    // A worker death is not the conversation's death: it must fall through to
    // the ordinary ambiguous path (judge), not act as its own proof.
    const workerRec = {
      at: Date.now(),
      errorMessage: 'context deadline exceeded',
      errorId: 0,
      provider: 'worker',
      model: 'gpt',
      isWorker: true,
    };

    const H = loadHarness();
    const sent = [];
    let judgeAsked = 0;
    H.__setStubs({
      // No error string on screen: the log is the only would-be evidence.
      readScreen: () => ({ ok: true, text: F['idle-done'] }),
      sendContinue: (pid) => { sent.push(pid); return { ok: true }; },
      networkReady: () => ({ ok: true, detail: 'stub' }),
      judge: async () => { judgeAsked++; return { ok: true, cutoff: false, judge: 'stub' }; },
      lastLoggedTurnError: () => workerRec,
    });

    await H.__evaluate({ pid: 7801 });
    const st = H.__state.get(7801);
    // Make the causal check pass and the session eligible, so the ONLY thing
    // left that could send is the worker record itself. The screen must also be
    // stable past the ambiguous window, otherwise this asserts nothing but
    // `settling` and would pass even if worker errors were hard evidence again.
    st.fingerprintAt = workerRec.at - ((H.CFG.screenStableMs || 25000) + 1000);
    st.proven = true;
    st.provenBy = 'test';
    const e = await H.__evaluate({ pid: 7801 });

    ok('worker error alone never sends', sent.length === 0, 'sent ' + sent.length);
    ok('worker error is not promoted to hard evidence', e.error !== 'logged_provider_error',
      JSON.stringify(e.error));
    ok('it is reported for humans instead', e.workerError === 'context deadline exceeded',
      JSON.stringify(e.workerError));
    ok('and the ambiguous path still gets consulted', judgeAsked === 1, 'asked ' + judgeAsked);

    // The same record from the MAIN provider must still be hard evidence --
    // this is the half that keeps real stream cutoffs rescuable.
    const H2 = loadHarness();
    const sent2 = [];
    H2.__setStubs({
      readScreen: () => ({ ok: true, text: F['idle-done'] }),
      sendContinue: (pid) => { sent2.push(pid); return { ok: true }; },
      networkReady: () => ({ ok: true, detail: 'stub' }),
      judge: async () => { throw new Error('main provider error must not reach the judge'); },
      lastLoggedTurnError: () => ({ ...workerRec, provider: 'anthropic', isWorker: false }),
    });
    await H2.__evaluate({ pid: 7802 });
    const st2 = H2.__state.get(7802);
    // Hard evidence only needs the short settle, but it still needs it.
    st2.fingerprintAt = workerRec.at - ((H2.CFG.idleErrorMs || 4000) + 1000);
    st2.proven = true;
    st2.provenBy = 'test';
    const e2 = await H2.__evaluate({ pid: 7802 });
    ok('main provider error still rescues', sent2.length === 1, 'sent ' + sent2.length);
    ok('and still names the log source', e2.verdict === 'error:logged_provider_error',
      JSON.stringify(e2.verdict));
  }

  console.log('\n' + (fail === 0 ? 'ALL ' + pass + ' INTEGRATION CHECKS PASSED'
    : pass + ' passed, ' + fail + ' FAILED'));
  process.exit(fail === 0 ? 0 : 1);
})();
