#!/usr/bin/env node
/*
 * Unit tests for the pure decision helpers, driven by 脱敏模拟终端样例
 * plus synthetic variants for the cases that are hard to catch live.
 *
 * The two claude-monitor incidents both came from rules that looked right and
 * were never replayed against real data, so every assertion here is anchored to
 * either a 公开版屏幕样例 or a minimal edit of one.
 */
'use strict';
const fs = require('fs');
const path = require('path');
const M = require(path.join(__dirname, 'monitor.js'));
const FIX = path.join(__dirname, 'fixtures');

let pass = 0, fail = 0;
function ok(name, cond, extra) {
  if (cond) { pass++; console.log('  PASS  ' + name); }
  else { fail++; console.log('  FAIL  ' + name + (extra ? '  -> ' + extra : '')); }
}
function readFix(n) { return fs.readFileSync(path.join(FIX, n), 'utf8'); }

console.log('\n-- screenBusy: omp running marker --');
{
  const running = readFix('running-spinner.txt');
  ok('real running screen is busy', M.screenBusy(running) === true);

  const idle = readFix('idle-done.txt');
  ok('real finished screen is NOT busy', M.screenBusy(idle) === false);

  // Every spinner frame must be recognised: we poll every few seconds and will
  // land on all ten of them over time. Missing one = a stray continue.
  const frames = '⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏';
  let allFrames = true, missing = [];
  for (const ch of frames) {
    // 2026-09-03: screenBusy() no longer checks spinner frames; those are
    // handled exclusively by spinnerBusy() which verifies animation. A static
    // frame in the status bar must not count as a busy signal.
    if (!M.screenBusy('  ' + ch + ' Working…')) { allFrames = false; missing.push(ch); }
  }
  ok('spinner+Working detected (spinner alone would not suffice)', allFrames, 'missing ' + missing.join(''));

  ok('Working keyword alone is enough',
    M.screenBusy('  Working…') === true);
  ok('Thinking keyword alone is enough',
    M.screenBusy('  Thinking…') === true);
  ok('esc to interrupt keyword is enough',
    M.screenBusy('  esc to interrupt') === true);
  ok('working/thinking keywords need line-start context',
    M.screenBusy('I was working on that bug earlier and fixed it.') === false);
}

console.log('\n-- statusBarSpinner / spinnerBusy: the 2026-08-29 marker --');
{
  // Real capture from a session that was running an eval loop while the monitor
  // injected 12 continues into it. The old text rule cannot see this at all.
  const nu = readFix('running-statusbar.txt');
  ok('statusbar-form screen has spinner in status bar (not in Working line)',
    M.screenBusy(nu) === false);
  ok('status bar spinner frame is found', M.statusBarSpinner(nu) === '⠸',
    JSON.stringify(M.statusBarSpinner(nu)));
  ok('older TUI keeps its spinner off the status bar',
    M.statusBarSpinner(readFix('running-spinner.txt')) === '');

  // The frame is trusted only while it MOVES. A frozen frame parked on an idle
  // screen would mute rescue forever, which is worse than a stray continue.
  const st = { spinnerFrame: null, spinnerFrameAt: 0 };
  const t0 = Date.now();
  ok('first sighting of a frame is busy', M.spinnerBusy(st, nu, t0) === true);
  ok('same frame one poll later is still busy', M.spinnerBusy(st, nu, t0 + 4000) === true);
  ok('a frozen frame stops counting as busy', M.spinnerBusy(st, nu, t0 + 60000) === false);
  ok('a new frame revives it', M.spinnerBusy(st, nu.replace('⠸ 5m', '⠼ 5m'), t0 + 60500) === true);
  ok('no spinner at all is never busy',
    M.spinnerBusy({ spinnerFrame: null, spinnerFrameAt: 0 }, readFix('idle-done.txt'), t0) === false);
}

console.log('\n-- screenQueued: input is already parked --');
{
  const q = readFix('queued-steering.txt');
  ok('the real steering block is detected', /steering/i.test(M.screenQueued(q)),
    JSON.stringify(M.screenQueued(q)));
  ok('a finished screen carries no queue', M.screenQueued(readFix('idle-done.txt')) === '');
  ok('a running screen carries no queue', M.screenQueued(readFix('running-spinner.txt')) === '');
  ok('prose about steering is not a queue',
    M.screenQueued('I will drop the Steering · 3 block from the fixture.\nNothing follows it.') === '');
  ok('a header without its items is not a queue',
    M.screenQueued(' Steering · 2\n\n some other text') === '');
}

console.log('\n-- userIsTyping: the hard stop --');
{
  ok('empty prompt box -> not typing', M.userIsTyping(readFix('idle-done.txt')).typing === false);
  ok('real running screen prompt box empty', M.userIsTyping(readFix('running-spinner.txt')).typing === false);
  const typed = readFix('user-typing.txt');
  const r = M.userIsTyping(typed);
  ok('text in prompt box -> typing', r.typing === true, JSON.stringify(r));
  ok('captured the typed text', /wait/i.test(r.text || ''), JSON.stringify(r.text));
}

console.log('\n-- screenErrorEvidence --');
{
  const e = M.screenErrorEvidence(readFix('stream-error.txt'));
  ok('stream_read_error detected', e && e.kind === 'stream_read_error', JSON.stringify(e));

  // The exact string that started this project.
  const real = 'Error: Anthropic stream error (stream_read_error): upstream stream disconnected: unexpected EOF';
  ok('real omp error line matches', M.screenErrorEvidence('x\n' + real) !== null);

  ok('clean screen has no error evidence', M.screenErrorEvidence(readFix('idle-done.txt')) === null);

  // An error far up the buffer is history, not the current state. Sending a
  // continue for it would re-poke a turn that already recovered.
  const old = ['ERROR: unexpected EOF'].concat(new Array(30).fill('  ... later normal output ...')).join('\n');
  ok('error scrolled out of the tail is ignored', M.screenErrorEvidence(old) === null);

  // 2026-09-03: the wording omp actually emits now. The old /Anthropic stream
  // error/i missed the "envelope" variant entirely, which is the most common
  // failure in ~/.omp/logs today.
  ok('envelope variant matches',
    (M.screenErrorEvidence('x\n Anthropic stream envelope error: stream ended before message_stop') || {}).kind
      === 'anthropic_stream_error');
  ok('thinking loop matches',
    (M.screenErrorEvidence('x\n Thinking loop detected, aborting turn') || {}).kind === 'thinking_loop');
  ok('plain stream error still matches',
    (M.screenErrorEvidence('x\n Anthropic stream error (stream_read_error): boom') || {}).kind
      === 'stream_read_error');
}

console.log('\n-- screenFingerprint: stability --');
{
  const a = ' ⠋ Working… ⟨esc⟩\n context 12% used 3.4s';
  const b = ' ⠏ Working… ⟨esc⟩\n context 15% used 9.9s';
  ok('spinner frame + timings + pct do not count as a change',
    M.screenFingerprint(a) === M.screenFingerprint(b),
    JSON.stringify([M.screenFingerprint(a), M.screenFingerprint(b)]));
  ok('real content change IS a change',
    M.screenFingerprint('hello there') !== M.screenFingerprint('hello world'));
  ok('SCREENMETA line excluded',
    M.screenLines('a\n[[SCREENMETA]] bufW=112').length === 1);
}

console.log('\n-- statusBarInfo --');
{
  const s = M.statusBarInfo(readFix('running-spinner.txt'));
  ok('cwd parsed', /^[A-Za-z]:[\\]/.test(s.cwd || ''), JSON.stringify(s.cwd));
  ok('legacy model label without icon or effort', s.model === 'Opus 5 (Sub2API)', JSON.stringify(s.model));
  ok('context pct parsed', typeof s.contextPct === 'number', JSON.stringify(s.contextPct));
  const bar = model => `╭── ⠸ 5m  � ${model}   E:\\Sample\\demo ──9%──1M─ 添加 Opus any 映射 ──╮`;
  for (const label of ['any', 'Annie', 'GPT', 'my local model']) {
    const screen = '╭── Edit: E:\\GPT\\demo.js ─╮\n' + bar(label);
    ok(`only this window's literal model: ${label}`, M.statusBarInfo(screen).model === label);
  }
  ok('current bar wins over earlier output', M.statusBarInfo(bar('GPT') + '\n' + bar('Annie')).model === 'Annie');
  ok('empty model never falls back to title', M.statusBarInfo(bar('')).model === null);
  ok('a tool box is not a model source', M.statusBarInfo('╭── Edit: E:\\GPT\\demo.js ─╮').model === null);
}

console.log('\n-- non-retryable provider errors --');
{
  ok('invalid_request_error is not eligible for automatic retry',
    M.isNonRetryableProviderError('400 {"type":"invalid_request_error","message":"Prompt is too long"}'));
  ok('transport failure remains eligible for rescue',
    !M.isNonRetryableProviderError('ECONNRESET: socket connection was closed unexpectedly'));
}

console.log('\n-- lastLoggedTurnError: the second evidence source --');
{
  // Real logs on this machine, so this also asserts the filename convention
  // (omp.<date>.<pid>.log) and that the pid in the name is the session pid.
  const os2 = require('os');
  const logDir = path.join(os2.homedir(), '.omp', 'logs');
  let pids = [];
  try {
    pids = fs.readdirSync(logDir)
      .map((f) => (f.match(/^omp\.[\d-]+\.(\d+)\.log$/) || [])[1])
      .filter(Boolean);
  } catch (e) { /* no omp logs here */ }
  ok('omp log dir follows omp.<date>.<pid>.log', pids.length > 0, 'found ' + pids.length);

  // A pid that has certainly never run omp must yield nothing rather than throw.
  ok('unknown pid -> null', M.lastLoggedTurnError(999999, 600000) === null);

  // Age filter: with a 1ms window nothing can qualify, however many errors exist.
  let anyWithinMs = false;
  for (const pid of pids.slice(0, 20)) {
    if (M.lastLoggedTurnError(Number(pid), 1) !== null) anyWithinMs = true;
  }
  ok('age filter excludes old errors', anyWithinMs === false);

  // And with a wide window, whatever it returns must be well-formed.
  let sample = null;
  for (const pid of pids) {
    const r = M.lastLoggedTurnError(Number(pid), 30 * 24 * 3600 * 1000);
    if (r) { sample = r; break; }
  }
  if (sample) {
    ok('returned record has a timestamp', Number.isFinite(sample.at));
    ok('returned record has the provider error text',
      typeof sample.errorMessage === 'string' && sample.errorMessage.length > 0,
      JSON.stringify(sample.errorMessage).slice(0, 120));
    ok('returned record classifies automatic retry safety',
      typeof sample.nonRetryable === 'boolean');
  } else {
    console.log('  SKIP  no logged provider error in any local omp log (nothing to assert)');
  }
}

console.log('\n-- redact --');
{
  const r = M.redact('key sk-abcdef1234567890 and ah-deadbeefcafe1234 mail demo@example.invalid');
  ok('sk- key redacted', !/sk-abcdef/.test(r), r);
  ok('ah- key redacted', !/ah-deadbeef/.test(r), r);
  ok('email redacted', !/a@b\.com/.test(r), r);
}

console.log('\n-- buildJudgeText --');
{
  const t = M.buildJudgeText(readFix('idle-done.txt'));
  ok('judge text drops the status bar', !/╭──/.test(t));
  ok('judge text is not empty', t.trim().length > 0);
  ok('judge text is bounded', t.length <= 6000);
}

console.log('\n-- screenConsoleless: the phantom session --');
{
  // 模拟无控制台进程: an rpc-mode omp that answers AttachConsole but
  // has no terminal of its own. Without this rule it shows up in the session
  // list forever, held as unproven, one screen read every poll.
  const phantom = readFix('no-console.txt');
  ok('rpc-mode screen is consoleless', M.screenConsoleless(phantom) === true);
  ok('its buffer is absurdly tall', M.screenMeta(phantom).bufH === 9001,
    JSON.stringify(M.screenMeta(phantom)));

  // Every other fixture is a 可见终端样例 and must stay in the session list.
  const real = fs.readdirSync(FIX).filter((f) => f !== 'no-console.txt');
  const notConsoleless = real.every((f) => M.screenConsoleless(readFix(f)) === false);
  ok('every real TUI screen is not consoleless', notConsoleless,
    JSON.stringify(real.filter((f) => M.screenConsoleless(readFix(f)))));

  // No SCREENMETA at all: no geometry to judge, so do not exclude.
  ok('missing meta is not consoleless', M.screenConsoleless('just some text\n') === false);
  ok('missing meta yields null', M.screenMeta('just some text\n') === null);
}

console.log('\n' + (fail === 0 ? 'ALL ' + pass + ' TESTS PASSED' : pass + ' passed, ' + fail + ' FAILED'));
process.exit(fail === 0 ? 0 : 1);
