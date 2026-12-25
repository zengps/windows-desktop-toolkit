#!/usr/bin/env node
/*
 * End-to-end test of the SEND path against a real console, without touching a
 * real omp session.
 *
 * The decision helpers are covered by test-decisions.js against real captured
 * screens. What this file proves is the other half: that AttachConsole +
 * WriteConsoleInput actually delivers "continue" plus a newline into a live
 * console process, and that the read-back path sees it.
 *
 * Target is a throwaway cmd.exe running a loop that echoes whatever it reads,
 * so the injected text shows up on its own screen and we can read it back.
 * Nothing in this test involves omp, the gateways, or any real session.
 */
'use strict';
const fs = require('fs');
const os = require('os');
const path = require('path');
const { spawnSync, spawn } = require('child_process');

const M = require(path.join(__dirname, 'monitor.js'));
const PS = path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');
const SEND = path.resolve(__dirname, '..', 'claude-monitor', 'send-console-input.ps1');

let pass = 0, fail = 0;
function ok(name, cond, extra) {
  if (cond) { pass++; console.log('  PASS  ' + name); }
  else { fail++; console.log('  FAIL  ' + name + (extra ? '  -> ' + extra : '')); }
}
function sleep(ms) { return new Promise((r) => setTimeout(r, ms)); }

// The pid we need is the cmd.exe actually running our batch file, not the
// transient `start` shell.
function findTargetPid(batPath) {
  const leaf = path.basename(batPath);
  const script = "Get-CimInstance Win32_Process -Filter \"Name='cmd.exe'\" | " +
    "Select-Object ProcessId,CommandLine | ConvertTo-Json -Compress -Depth 3";
  const r = spawnSync(PS, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', script],
    { windowsHide: true, timeout: 20000 });
  let parsed;
  try { parsed = JSON.parse(String(r.stdout || 'null')); } catch (e) { return null; }
  if (!parsed) return null;
  const rows = Array.isArray(parsed) ? parsed : [parsed];
  for (const row of rows) {
    const cmd = String(row.CommandLine || '');
    if (cmd.includes(leaf) && !cmd.includes('start')) return Number(row.ProcessId);
  }
  for (const row of rows) {
    if (String(row.CommandLine || '').includes(leaf)) return Number(row.ProcessId);
  }
  return null;
}

(async () => {
  console.log('\n-- e2e: inject into a real console --');

  // A cmd.exe that echoes each line it reads. Started detached with its own
  // console window so it has a real CONIN$/CONOUT$ to attach to.
  const bat = path.join(os.tmpdir(), 'omp-monitor-e2e-' + process.pid + '.bat');
  fs.writeFileSync(bat, [
    '@echo off',
    'echo E2E-TARGET-READY',
    ':loop',
    'set "line="',
    'set /p line=PROMPT^> ',
    'if defined line echo GOT:[%line%]',
    'goto loop',
  ].join('\r\n'), 'utf8');

  // The child needs its OWN console window, which is what AttachConsole
  // requires. Two approaches failed first:
  //   - spawn(detached, stdio:'ignore') has no console at all -> AttachConsole
  //     fails with ERROR_INVALID_HANDLE.
  //   - cmd.exe /c start "title" ... got its quotes double-escaped by spawnSync,
  //     so `start` never launched anything and the outer cmd hung forever.
  // PowerShell's Start-Process takes the path as one argument and needs no
  // shell quoting, so it is the reliable way to get a real console window.
  spawnSync(PS, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command',
    'Start-Process -FilePath cmd.exe -ArgumentList \'/c\',\'' + bat + '\''],
    { windowsHide: true, timeout: 20000 });
  await sleep(2500);
  const pid = findTargetPid(bat);
  if (!pid) { console.log('  FAIL  could not find the target console pid'); process.exit(1); }
  console.log('  target console pid ' + pid);

  try {
    const before = await M.readScreen(pid);
    ok('can read the target console screen', before.ok, before.error);
    if (!before.ok) throw new Error('cannot read target screen: ' + before.error);
    ok('target is up (banner visible)', /E2E-TARGET-READY/.test(before.text),
      JSON.stringify(before.text.slice(0, 200)));

    // The real send path, same script the monitor uses.
    const res = spawnSync(PS, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', SEND,
      '-TargetPid', String(pid), '-Text', 'continue'], { windowsHide: true, timeout: 15000 });
    ok('send-console-input.ps1 exited 0', res.status === 0,
      'status ' + res.status + ' ' + String(res.stderr || '').slice(0, 200));

    await sleep(1500);
    const after = await M.readScreen(pid);
    ok('can re-read the screen after the send', after.ok, after.error);
    // The batch echoes GOT:[continue] only if the text AND the newline arrived.
    ok('the injected text was received AND submitted', after.ok && /GOT:\[continue\]/.test(after.text),
      after.ok ? JSON.stringify(after.text.slice(-260)) : after.error);
    ok('screen changed after the send',
      after.ok && M.screenFingerprint(after.text) !== M.screenFingerprint(before.text));

    // A plain cmd prompt must not be mistaken for a running omp turn.
    ok('a non-omp console is not seen as busy', after.ok && M.screenBusy(after.text) === false);
  } finally {
    try { process.kill(pid); } catch (e) {}
    spawnSync('taskkill.exe', ['/PID', String(pid), '/T', '/F'], { windowsHide: true });
    try { fs.unlinkSync(bat); } catch (e) {}
  }

  console.log('\n' + (fail === 0 ? 'ALL ' + pass + ' E2E CHECKS PASSED' : pass + ' passed, ' + fail + ' FAILED'));
  process.exit(fail === 0 ? 0 : 1);
})();
