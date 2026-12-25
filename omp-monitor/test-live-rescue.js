#!/usr/bin/env node
/*
 * The last untested claim: that a real stalled session, showing the real error
 * this project exists for, gets a real "continue" typed into it.
 *
 * test-decisions.js checks the predicates, test-integration.js checks the gate
 * order with stubs, test-e2e-send.js checks the Win32 send. This one wires the
 * whole thing together against a live console window: a cmd.exe whose screen
 * carries the genuine omp error text, driven by the unmodified monitor.js
 * decision path.
 *
 * The target is a throwaway console, never a real omp session, so a mistake here
 * cannot type into the user's work.
 */
'use strict';
// Keep synthetic pids out of the production monitor.log.
process.env.OMP_MONITOR_LOG_SUFFIX = '-test';
const fs = require('fs');
const os = require('os');
const path = require('path');
const Module = require('module');
const { spawnSync } = require('child_process');

const APP_DIR = __dirname;
const MONITOR = path.join(APP_DIR, 'monitor.js');
const PS = path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');

let pass = 0, fail = 0;
function ok(name, cond, extra) {
  if (cond) { pass++; console.log('  PASS  ' + name); }
  else { fail++; console.log('  FAIL  ' + name + (extra ? '  -> ' + extra : '')); }
}
function sleep(ms) { return new Promise((r) => setTimeout(r, ms)); }

// Load the real monitor with only the judge stubbed (there is no ambiguity to
// resolve here: the screen carries hard error evidence, so the judge must never
// be consulted -- and this stub proves it by throwing if it is).
function loadMonitor() {
  let src = fs.readFileSync(MONITOR, 'utf8');
  src = src.replace('if (require.main === module) {', 'if (false) {');
  src = src.replace('async function judge(', 'var judge = async function judge(');
  src += '\nmodule.exports.__evaluate = evaluate;';
  src += '\nmodule.exports.__state = state;';
  src += '\nmodule.exports.__stubJudge = function (fn) { judge = fn; };';
  const m = new Module(MONITOR, null);
  m.filename = MONITOR;
  m.paths = Module._nodeModulePaths(APP_DIR);
  m._compile(src, MONITOR);
  return m.exports;
}

function findPid(batLeaf) {
  const script = "Get-CimInstance Win32_Process -Filter \"Name='cmd.exe'\" | " +
    'Select-Object ProcessId,CommandLine | ConvertTo-Json -Compress -Depth 3';
  const r = spawnSync(PS, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', script],
    { windowsHide: true, timeout: 20000 });
  let parsed;
  try { parsed = JSON.parse(String(r.stdout || 'null')); } catch (e) { return null; }
  if (!parsed) return null;
  const rows = Array.isArray(parsed) ? parsed : [parsed];
  for (const row of rows) {
    if (String(row.CommandLine || '').includes(batLeaf)) return Number(row.ProcessId);
  }
  return null;
}

(async () => {
  console.log('\n-- live rescue: real error on a real console --');

  // A console whose screen looks like an omp session that just died mid-stream,
  // then sits at a prompt echoing whatever is typed.
  const bat = path.join(os.tmpdir(), 'omp-live-' + process.pid + '.bat');
  const ERR = 'Error: Anthropic stream error (stream_read_error): upstream stream disconnected: unexpected EOF';
  fs.writeFileSync(bat, [
    '@echo off',
    'echo  I will check the bridge health endpoint next.',
    'echo.',
    'echo ' + ERR,
    'echo.',
    ':loop',
    'set "line="',
    'set /p line=^> ',
    'if defined line echo RECEIVED:[%line%]',
    'goto loop',
  ].join('\r\n'), 'utf8');

  spawnSync(PS, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command',
    "Start-Process -FilePath cmd.exe -ArgumentList '/c','" + bat + "'"],
    { windowsHide: true, timeout: 20000 });
  await sleep(2500);
  const pid = findPid(path.basename(bat));
  if (!pid) { console.log('  FAIL  could not start the target console'); process.exit(1); }
  console.log('  target console pid ' + pid);

  try {
    const M = loadMonitor();
    Object.assign(M.CFG, {desktopRescueEnabled:true, dryRun:false, networkCheckEnabled:false, message:'continue'});
    let judgeCalls = 0;
    M.__stubJudge(async () => { judgeCalls++; return { ok: false, tried: ['must not be called'] }; });

    // First pass records the screen fingerprint, as it does for any new session.
    const first = await M.__evaluate({ pid });
    ok('screen is readable', first.hold !== undefined && !/screen-unreadable/.test(first.hold || ''),
      JSON.stringify(first.hold));
    ok('not treated as running (no omp marker on this screen)', first.busy === false);

    // Nothing is written yet: the screen has to settle first.
    const st = M.__state.get(pid);
    ok('holds on the first pass', first.hold === 'screen-changing' || first.hold === 'settling',
      JSON.stringify(first.hold));

    // Age the stability clock instead of waiting out idleErrorMs for real.
    st.fingerprintAt = Date.now() - 60000;
    const second = await M.__evaluate({ pid });
    ok('the real error text is recognised', second.error === 'stream_read_error',
      JSON.stringify(second.error));
    ok('decides to recover on hard evidence', second.verdict === 'error:stream_read_error',
      JSON.stringify(second.verdict));
    ok('the judge was never consulted', judgeCalls === 0, judgeCalls + ' calls');
    ok('no hold blocked the send', !second.hold, JSON.stringify(second.hold));

    // And the payload really landed in that console.
    await sleep(1500);
    const after = spawnSync(PS, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File',
      path.resolve(__dirname, '..', 'claude-monitor', 'read-console-screen.ps1'),
      '-TargetPid', String(pid), '-OutFile', path.join(APP_DIR, '_live.txt'), '-Lines', '40'],
      { windowsHide: true, timeout: 20000 });
    let screen = '';
    if (after.status === 0) screen = fs.readFileSync(path.join(APP_DIR, '_live.txt'), 'utf8');
    ok('continue was received AND submitted by the target', /RECEIVED:\[continue\]/.test(screen),
      JSON.stringify(screen.slice(-200)));

    // A second recovery attempt on the SAME unchanged screen must be held by
    // cooldown -- this is the guard against the 08-04 style burst.
    const third = await M.__evaluate({ pid });
    ok('an immediate repeat is held by cooldown', third.hold === 'cooldown' || third.hold === 'screen-changing',
      JSON.stringify(third.hold));
  } finally {
    spawnSync('taskkill.exe', ['/PID', String(pid), '/T', '/F'], { windowsHide: true });
    try { fs.unlinkSync(bat); } catch (e) {}
    try { fs.unlinkSync(path.join(APP_DIR, '_live.txt')); } catch (e) {}
  }

  console.log('\n' + (fail === 0 ? 'ALL ' + pass + ' LIVE RESCUE CHECKS PASSED'
    : pass + ' passed, ' + fail + ' FAILED'));
  process.exit(fail === 0 ? 0 : 1);
})();
