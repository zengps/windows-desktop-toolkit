#!/usr/bin/env node
/*
 * omp-monitor - conservative auto-continue for omp coding-agent sessions.
 *
 * Counterpart to D:\APP\claude-monitor (which does the same job for Claude
 * Code). The two cannot share judgement logic: claude-monitor reads
 * ~/.claude/sessions/<pid>.json for authoritative busy state and a jsonl
 * transcript for content. omp has NEITHER -- its sessions live in SQLite with
 * WAL (~/.omp/agent/agent.db), and there is no per-pid status file at all.
 *
 * So this monitor is built on the console screen, and that turns out to be a
 * BETTER foundation than what claude-monitor started from: omp prints its own
 * running marker (a braille spinner plus a trailing <esc> hint). While that
 * line is on screen, omp itself is telling us the turn is still going. Both
 * claude-monitor incidents (07-28 input hijack, 08-04 thirty stray continues)
 * came from having to GUESS busy-vs-idle; here we do not have to guess.
 *
 * Zero dependencies. The two PowerShell helpers are used straight out of the
 * claude-monitor directory -- they are pure Win32 (AttachConsole + CONOUT$ /
 * CONIN$) and contain nothing Claude-specific, so copying them would just
 * create a second thing to keep in sync.
 */
'use strict';

const fs = require('fs');
const os = require('os');
const path = require('path');
const http = require('http');
const https = require('https');
const { spawn, spawnSync } = require('child_process');

const APP_DIR = __dirname;
const CONFIG_FILE = path.join(APP_DIR, 'config.json');
const configStore = require(path.join(APP_DIR, 'config-store.js'));
const orca = require(path.join(APP_DIR, 'orca.js'));
const { isNonRetryableProviderError } = require('./rescue-policy.js');
const CFG = configStore.readConfigRaw(CONFIG_FILE);
const configTracker = (() => {
  try {
    const st = fs.statSync(CONFIG_FILE);
    return { mtimeMs: st.mtimeMs, ctimeMs: st.ctimeMs, size: st.size, ino: st.ino };
  } catch (e) {
    return { mtimeMs: 0, ctimeMs: 0, size: 0, ino: 0 };
  }
})();
var orcaCli = orca.defaultCli;

// Borrowed helpers. Deliberately NOT copied: they are client-agnostic Win32.
// path.join keeps this readable and avoids backslash-escaping mistakes.
const CLAUDE_MONITOR_DIR = CFG.helperDir || path.resolve(APP_DIR, '..', 'claude-monitor');
const SEND_SCRIPT = path.join(CLAUDE_MONITOR_DIR, 'send-console-input.ps1');
const SCREEN_SCRIPT = path.join(CLAUDE_MONITOR_DIR, 'read-console-screen.ps1');
const JUDGE_STATS_SCRIPT = path.join(path.dirname(SEND_SCRIPT), 'judge-stats.js');
const judgeStats = require(JUDGE_STATS_SCRIPT);

const SCREEN_DIR = path.join(APP_DIR, '_screen');
// OMP_MONITOR_LOG_SUFFIX lets the test suites write their own log/status files
// instead of polluting the production ones: the tests compile this module, so
// without it their synthetic pids end up in monitor.log looking like real
// sessions that were really poked.
const SUFFIX = process.env.OMP_MONITOR_LOG_SUFFIX || '';
const LOG_FILE = path.join(APP_DIR, 'monitor' + SUFFIX + '.log');
const LOCK_FILE = path.join(APP_DIR, 'monitor.lock');
const STATUS_FILE = path.join(APP_DIR, 'monitor-status' + SUFFIX + '.json');

const state = new Map();
// Pids that answer AttachConsole but have no real terminal buffer (rpc or other
// background omp modes). They stay out of the session list for the whole run.
const noConsole = new Set();
let networkProbe = { checkedAt: 0, ok: false, detail: 'not checked' };
let judgeTracker = null;

// ---------- console output decoding
//
// PowerShell 5.1 writes its own error text in the machine ANSI codepage (GBK
// here). Decoding that as UTF-8 turned real Chinese into mojibake inside
// claude-monitor's log for weeks. Try strict UTF-8 first, fall back to GBK.
const utf8Strict = new TextDecoder('utf-8', { fatal: true });
let gbkDecoder = null;
try { gbkDecoder = new TextDecoder('gbk'); } catch (e) { gbkDecoder = null; }
function decodeConsole(buf) {
  if (buf == null) return '';
  if (typeof buf === 'string') return buf;
  if (!Buffer.isBuffer(buf)) return String(buf);
  if (!buf.length) return '';
  try { return utf8Strict.decode(buf); } catch (e) { /* not utf-8 */ }
  if (gbkDecoder) { try { return gbkDecoder.decode(buf); } catch (e) { /* fall through */ } }
  return buf.toString('latin1');
}

function numberSetting(name, fallback) {
  const value = Number(CFG[name]);
  return Number.isFinite(value) && value > 0 ? value : fallback;
}

const POLL_MS = numberSetting('pollMs', 4000);
const SCREEN_LINES = numberSetting('screenLines', 60);
const SCREEN_STABLE_MS = numberSetting('screenStableMs', 25000);
const COOLDOWN_MS = numberSetting('cooldownMs', 20000);
const MIN_SEND_GAP_MS = numberSetting('minSendGapMs', 3000);
const MAX_CONSECUTIVE = numberSetting('maxConsecutive', 3);
const SEND_WINDOW_MS = numberSetting('sendWindowMs', 3600000);
const MAX_SENDS_PER_WINDOW = numberSetting('maxSendsPerWindow', 12);
const IDLE_ERROR_MS = numberSetting('idleErrorMs', 4000);
const HOLD_HEARTBEAT_MS = numberSetting('holdHeartbeatMs', 60000);
const LOG_MAX_BYTES = numberSetting('logMaxBytes', 2097152);
const JUDGE_MAX_FAILURES = numberSetting('judgeMaxFailures', 3);
const JUDGE_COOLDOWN_MS = numberSetting('judgeCooldownMs', 300000);
const SPINNER_LIVE_MS = numberSetting('spinnerLiveMs', 12000);
// Adaptive watch (2026-09-28, 本地策略): after a stream cutoff, that session
// is more likely to cut again soon, so watch it harder -- an AMBIGUOUS stall
// (no hard error string, the case that otherwise waits the full 25s before the
// judge even looks) settles in HOT_STABLE_MS instead while the session is hot.
// Heat is set on a cutoff and lapses on its own; seeing the session actually
// run again does NOT clear it, so one recovery does not drop us back to the
// slow window -- it recovers gradually as the heat window expires. Hard-error
// paths keep IDLE_ERROR_MS (already fast), and this never touches the
// user-typing / rate-limit / provenance gates, so it cannot loosen a safety rule.
const HOT_WINDOW_MS = numberSetting('hotWindowMs', 600000);
const HOT_STABLE_MS = numberSetting('hotStableMs', 10000);


// ---------- logging
// 2026-09-03: rotation used to rename and never delete, so every 2MB became a
// permanent file (claude-monitor's dir still holds an orphan from 08-20). Keep
// the newest few archives, matching claude-monitor's own policy.
function rotateLogIfNeeded() {
  try {
    const st = fs.statSync(LOG_FILE);
    if (st.size < LOG_MAX_BYTES) return;
    const stamp = new Date().toISOString().replace(/[:.]/g, '-');
    fs.renameSync(LOG_FILE, path.join(APP_DIR, 'monitor' + SUFFIX + '-' + stamp + '.log'));
    const keep = numberSetting('logKeepArchives', 5);
    const stale = fs.readdirSync(APP_DIR)
      .filter((f) => f.startsWith('monitor' + SUFFIX + '-') && f.endsWith('.log'))
      .sort()
      .reverse()
      .slice(keep);
    for (const f of stale) { try { fs.unlinkSync(path.join(APP_DIR, f)); } catch (e) {} }
  } catch (e) { /* no log yet */ }
}

function log(msg) {
  rotateLogIfNeeded();
  const line = '[' + new Date().toISOString() + '] ' + msg + '\n';
  try { fs.appendFileSync(LOG_FILE, line, 'utf8'); } catch (e) { /* best effort */ }
}

// ---------- single instance
//
// claude-monitor once ran two instances at the same time because a
// non-elevated process CANNOT read an elevated process's CommandLine, so its
// liveness check said "not running" and the second instance took the lock.
// Here the same trap applies, so a stale lock is only reclaimed when the pid is
// genuinely gone; when the pid is alive but unreadable we assume it is us and
// step aside.
function isAlive(pid) {
  try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; }
}

// Second line of defence, because the lock file alone is not enough: delete it
// (or lose it to a crash) and nothing stops a duplicate. A duplicate is not
// harmless -- two monitors keep separate send counters, so every rate limit is
// silently doubled. Found this the hard way on 2026-08-25 while testing: a
// leftover instance from an earlier run kept writing monitor-status.json with
// its own stale config while a second one ran happily beside it.
//
// Note the CommandLine can be either an absolute path (launched by the vbs) or
// a bare "monitor.js" (launched from a shell in this directory), so matching on
// the full path alone misses real duplicates.
function otherMonitorPid() {
  const ps = process.env.SystemRoot
    ? path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
    : 'powershell.exe';
  const script = "Get-CimInstance Win32_Process -Filter \"Name='node.exe'\" | " +
    "Select-Object ProcessId,CommandLine | ConvertTo-Json -Compress -Depth 3";
  const res = spawnSync(ps, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', script],
    { windowsHide: true, timeout: 20000 });
  if (res.error || res.status !== 0) return null;   // cannot tell; the lock still applies
  let parsed;
  try { parsed = JSON.parse(decodeConsole(res.stdout) || 'null'); } catch (e) { return null; }
  if (!parsed) return null;
  const rows = Array.isArray(parsed) ? parsed : [parsed];
  for (const row of rows) {
    const pid = Number(row.ProcessId);
    if (!Number.isFinite(pid) || pid === process.pid) continue;
    const cmd = String(row.CommandLine || '');
    if (!/monitor\.js/i.test(cmd)) continue;
    // Only ours: the script path is either inside this directory, or carries
    // no directory part at all (a shell launch, whose cwd we cannot see here).
    const token = (cmd.match(/([^\s"']*monitor\.js)/i) || [])[1];
    if (!token) continue;
    const hasDir = /[\\/]/.test(token);
    if (hasDir && !token.toLowerCase().startsWith(APP_DIR.toLowerCase())) continue;
    return pid;
  }
  return null;
}

function acquireLock() {
  try {
    const raw = fs.readFileSync(LOCK_FILE, 'utf8').trim();
    const pid = Number(raw);
    if (Number.isFinite(pid) && pid > 0 && pid !== process.pid && isAlive(pid)) {
      log('another monitor is alive (pid ' + pid + '), this one is exiting');
      return false;
    }
  } catch (e) { /* no lock file */ }
  const other = otherMonitorPid();
  if (other) {
    log('another monitor process is alive (pid ' + other + ', no valid lock file), this one is exiting');
    return false;
  }
  try { fs.writeFileSync(LOCK_FILE, String(process.pid), 'utf8'); } catch (e) { return false; }
  return true;
}
function releaseLock() { try { fs.unlinkSync(LOCK_FILE); } catch (e) {} }

// ---------- network self-check
//
// Kept because it is load-bearing: when the box is offline the session is
// already showing an error, and a continue sent then is simply thrown away.
// claude-monitor's original version probed ONE target through Clash, which made
// "is Clash up" stand in for "does this machine have network" -- so a Clash
// hiccup silently disabled all recovery. Multi-target, first success wins.
function probeOne(target) {
  const timeoutMs = numberSetting('networkTimeoutMs', 6000);
  const args = ['-s', '-o', 'NUL', '-w', '%{http_code}',
    '--max-time', String(Math.ceil(timeoutMs / 1000))];
  if (target.proxy) args.push('--proxy', target.proxy);
  else args.push('--noproxy', '*');
  args.push(target.url);
  const res = spawnSync('curl.exe', args, { windowsHide: true, timeout: timeoutMs + 3000 });
  if (res.error) return { ok: false, detail: target.name + ': ' + res.error.message };
  const code = Number(decodeConsole(res.stdout).trim());
  if (!Number.isFinite(code) || code === 0) {
    return { ok: false, detail: target.name + ': no http status' };
  }
  if (code >= 200 && code < 400) return { ok: true, detail: target.name + ': ' + code };
  // A local service answering 401/403 proves the service and the box are up:
  // /v1/models rejects a missing key, which is still an answer.
  if (target.localService && (code === 401 || code === 403 || code === 404)) {
    return { ok: true, detail: target.name + ': ' + code + ' (local service alive)' };
  }
  return { ok: false, detail: target.name + ': http ' + code };
}

function networkReady(force = false) {
  if (CFG.networkCheckEnabled === false) return { ok: true, detail: 'check disabled' };
  const now = Date.now();
  const cacheMs = networkProbe.ok
    ? numberSetting('networkSuccessCacheMs', 15000)
    : numberSetting('networkFailureCacheMs', 30000);
  if (!force && now - networkProbe.checkedAt < cacheMs) return networkProbe;
  const targets = Array.isArray(CFG.networkProbeTargets) ? CFG.networkProbeTargets : [];
  const details = [];
  for (const t of targets) {
    const r = probeOne(t);
    details.push(r.detail);
    if (r.ok) {
      networkProbe = { checkedAt: now, ok: true, detail: r.detail };
      return networkProbe;
    }
  }
  networkProbe = { checkedAt: now, ok: false, detail: details.join('; ') || 'no targets' };
  return networkProbe;
}

// ---------- discovering omp sessions
//
// An omp session is an `omp.exe` with NO arguments. omp also spawns
// `omp.exe __omp_worker_js_eval_process` children -- those are workers, not
// sessions, and sending them a continue would be meaningless. Verified on this
// machine: pid 33076 (session) had child 41072 (worker).
function ompSessions() {
  const ps = process.env.SystemRoot
    ? path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
    : 'powershell.exe';
  const script = "Get-CimInstance Win32_Process -Filter \"Name='omp.exe'\" | " +
    "Select-Object ProcessId,ParentProcessId,CommandLine,CreationDate | ConvertTo-Json -Compress -Depth 3";
  const res = spawnSync(ps, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', script],
    { windowsHide: true, timeout: 20000 });
  if (res.error || res.status !== 0) {
    log('process listing failed: ' + (res.error ? res.error.message : decodeConsole(res.stderr).trim()));
    return [];
  }
  let parsed;
  try { parsed = JSON.parse(decodeConsole(res.stdout) || 'null'); } catch (e) { return []; }
  if (!parsed) return [];
  const rows = Array.isArray(parsed) ? parsed : [parsed];
  const out = [];
  for (const r of rows) {
    const cmd = String(r.CommandLine || '');
    if (cmd.includes('__omp_worker')) continue;   // worker child, not a session
    const pid = Number(r.ProcessId);
    if (!Number.isFinite(pid) || pid <= 0) continue;
    const creationDate = r.CreationDate;
    const dotnetDate = String(creationDate || '').match(/^\/Date\((\d+)(?:[+-]\d+)?\)\/$/);
    const startedAt = dotnetDate ? Number(dotnetDate[1]) : Date.parse(creationDate);
    out.push({ pid, parentPid: Number(r.ParentProcessId) || 0, cmd, CreationDate: creationDate,
      startedAt: Number.isFinite(startedAt) && startedAt > 0 ? startedAt : null,
      isAcp: orca.isAcpCommand(cmd) });
  }
  return withoutSupervisors(out);
}

// A wrapper and its supervised child share one console, not two independent
// sessions. Only a direct, explicitly marked child identifies a wrapper.
function withoutSupervisors(rows) {
  const byPid = new Map(rows.map(s => [s.pid, s]));
  const wrappers = new Set();
  for (const child of rows) {
    if (!/(?:^|\s)"?__omp_supervised"?(?=\s|$)/.test(child.cmd)) continue;
    const parent = byPid.get(child.parentPid);
    if (!parent || parent === child || (parent.startedAt && child.startedAt && parent.startedAt > child.startedAt)) continue;
    if (parent.isAcp) child.isAcp = true;
    wrappers.add(parent.pid);
  }
  return wrappers.size ? rows.filter(s => !wrappers.has(s.pid)) : rows;
}


// ---------- reading the console screen (the only evidence source omp gives us)
//
// Screen reads are asynchronous and capped at two concurrent PowerShell
// processes. A stuck AttachConsole used to block the whole event loop for 20
// seconds and leave its process attached; the timeout now kills that tree and
// lets every other session continue.
const SCREEN_READ_TIMEOUT_MS = 8000;
const SCREEN_READ_CONCURRENCY = 2;
let screenReadsRunning = 0;
const screenReadQueue = [];

function releaseScreenReadSlot() {
  screenReadsRunning = Math.max(0, screenReadsRunning - 1);
  const next = screenReadQueue.shift();
  if (next) next();
}

function acquireScreenReadSlot() {
  if (screenReadsRunning < SCREEN_READ_CONCURRENCY) {
    screenReadsRunning += 1;
    return Promise.resolve();
  }
  return new Promise((resolve) => {
    screenReadQueue.push(() => {
      screenReadsRunning += 1;
      resolve();
    });
  });
}

function killProcessTree(pid) {
  if (!Number.isFinite(pid) || pid <= 0) return;
  try {
    spawn('taskkill.exe', ['/PID', String(pid), '/T', '/F'], {
      windowsHide: true,
      stdio: 'ignore',
    });
  } catch (e) { /* best effort */ }
}

function readScreen(pid) {
  return new Promise((resolve) => {
    acquireScreenReadSlot().then(() => {
      let settled = false;
      let timer = null;
      const finish = (result) => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        releaseScreenReadSlot();
        resolve(result);
      };
      const ps = process.env.SystemRoot
        ? path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
        : 'powershell.exe';
      const outFile = path.join(SCREEN_DIR, pid + '.txt');
      let child;
      try { fs.mkdirSync(SCREEN_DIR, { recursive: true }); } catch (e) {}
      try {
        child = spawn(ps, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', SCREEN_SCRIPT,
          '-TargetPid', String(pid), '-OutFile', outFile, '-Lines', String(SCREEN_LINES)],
          { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] });
      } catch (e) {
        finish({ ok: false, error: e.message });
        return;
      }
      const stdout = [];
      const stderr = [];
      child.stdout.on('data', (chunk) => stdout.push(chunk));
      child.stderr.on('data', (chunk) => stderr.push(chunk));
      timer = setTimeout(() => {
        killProcessTree(child.pid);
        finish({ ok: false, error: 'screen read timed out after ' + SCREEN_READ_TIMEOUT_MS + 'ms' });
      }, SCREEN_READ_TIMEOUT_MS);
      child.on('error', (e) => finish({ ok: false, error: e.message }));
      child.on('close', (code) => {
        if (code !== 0) {
          const detail = decodeConsole(Buffer.concat(stderr))
            || decodeConsole(Buffer.concat(stdout))
            || ('exit ' + code);
          finish({ ok: false, error: detail.trim().split('\n')[0] });
          return;
        }
        fs.readFile(outFile, 'utf8', (e, text) => {
          finish(e ? { ok: false, error: 'read ' + e.message } : { ok: true, text });
        });
      });
    }).catch((e) => resolve({ ok: false, error: e.message }));
  });
}


// 2026-09-03: _screen/ accumulated one file per pid forever (28 files, oldest a
// week old, none for a live session). Dead captures are noise when reading the
// directory by hand, so drop the ones whose pid is gone.
function pruneScreenCaptures(livePids) {
  let files;
  try { files = fs.readdirSync(SCREEN_DIR); } catch (e) { return; }
  for (const f of files) {
    const m = /^(\d+)\.txt$/.exec(f);
    if (!m) continue;
    if (livePids.has(Number(m[1]))) continue;
    try { fs.unlinkSync(path.join(SCREEN_DIR, f)); } catch (e) {}
  }
}

// omp's own running marker -- the authoritative busy signal, and the thing
// claude-monitor never had. TWO forms are accepted, because omp's TUI moved it:
//
//   until 2026-08-28: a standalone line, ' <spinner> Working... <esc>'
//   2026-08-29 build: the spinner moved INTO the status bar beside the turn
//                     clock ('+-- <spinner> 42m  ... Opus 5 ...') and the
//                     <esc> hint is gone from it
//
// The 2026-08-29 incident is exactly that regression: ESC_HINT stopped matching,
// screenBusy() went blind, and 16 continues went into two working sessions.
// Evidence: omp.exe was rebuilt at 04:15Z, the last 'hold: running' in
// monitor.log is 08-28T13:22Z, and the first stray send is 04:18Z.
const SPINNER_CHARS = '⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏';
const ESC_HINT = /⟨esc⟩|‹esc›|\(esc\)|\[esc\]/i;

function screenLines(text) {
  return String(text || '')
    .split(/\r?\n/)
    .filter((l) => !/^\s*\[\[SCREENMETA\]\]/.test(l));
}

// SCREENMETA is appended by the capture helper. bufH is the console screen
// buffer height; a real omp TUI reports the window height (29-40 here). A
// process with no terminal of its own still answers AttachConsole but reports
// an absurd buffer -- pid 38076, an rpc-mode omp: bufW=120 bufH=9001 -- and
// nothing in it. Nothing can be rescued in one.
function screenMeta(text) {
  for (const line of String(text || '').split(/\r?\n/)) {
    if (!line.startsWith('[[SCREENMETA]]')) continue;
    const w = /bufW=(\d+)/.exec(line);
    const h = /bufH=(\d+)/.exec(line);
    if (w && h) return { bufW: Number(w[1]), bufH: Number(h[1]) };
  }
  return null;
}

function screenConsoleless(text) {
  const meta = screenMeta(text);
  return !!meta && (meta.bufH === 0 || meta.bufH > 200);
}

// AttachConsole may succeed but return only a cursor at (0,0) and geometry.
// A later poll may recover; do not permanently exclude the process.
function screenEmpty(text) {
  return !screenLines(text).some(line => /[^\s\u0000\u200b-\u200f\u2060]/u.test(line));
}

function loseObservation(st, entry, reason, detail) {
  // Never turn the gap into evidence of activity, or reuse the old judge verdict.
  st.fingerprint = null;
  st.fingerprintAt = 0;
  st.proven = entry.proven = false;
  st.provenBy = entry.provenBy = null;
  st.judgeVerdict = st.judgedFingerprint = null;
  st.spinnerFrame = null;
  st.screenError = entry.error = null;
  entry.busy = entry.verdict = null;
  entry.stableForMs = 0;
  entry.hold = reason;
  noteHold(st, entry.pid, reason, detail);
  return entry;
}

function screenBusy(text) {
  // 2026-09-03: ESC_HINT gate removed because current omp TUI (18.1.6+) no
  // longer puts <esc> in the Working line. The 2026-08-29 incident was
  // exactly this regression: ESC_HINT stopped matching, screenBusy() went
  // blind, and 16 continues went into working sessions.
  //
  // Two forms: (1) old TUI puts " ⠸ Working… <esc>" in one line; (2) current
  // TUI puts "  <icon> Working…" (no spinner char, no esc). A spinner frame in
  // the status bar is NOT a busy signal here -- that is exclusively handled by
  // spinnerBusy() which verifies animation. A static frame must not mute rescue.
  for (const line of screenLines(text)) {
    // Old form: spinner char + working/thinking keyword on the same line
    const hasSpinner = SPINNER_CHARS.split('').some(ch => line.includes(ch));
    if (hasSpinner && /working|thinking/i.test(line)) return true;
    // New form: line starts with Working/Thinking (may have leading icon)
    if (/^\s*.{0,2}\s*(Working|Thinking|esc to interrupt)/i.test(line)) return true;
  }
  return false;
}

// The spinner frame drawn in the status bar right now, or '' when there is none.
// omp draws that bar as the TOP edge of the prompt box, so only the last few
// lines count: a braille char sitting in transcript prose is not a marker.
function statusBarSpinner(text) {
  const ls = screenLines(text);
  for (let i = ls.length - 1; i >= 0 && i >= ls.length - 8; i--) {
    if (!/^\s*[╭┌]/.test(ls[i])) continue;
    for (const ch of SPINNER_CHARS) {
      if (ls[i].includes(ch)) return ch;
    }
    return '';
  }
  return '';
}

// Busy by status bar spinner, trusted ONLY while the frame is provably
// animating. A frozen frame parked on an idle screen would otherwise mute
// rescue forever -- the one failure mode worse than a stray continue. A live
// turn cycles ten frames several times a second, so two polls seconds apart
// practically always differ; st carries the record of that change.
function spinnerBusy(st, text, now) {
  const frame = statusBarSpinner(text);
  if (frame !== st.spinnerFrame) {
    st.spinnerFrame = frame;
    st.spinnerFrameAt = now;
  }
  if (!frame) return false;
  return (now - st.spinnerFrameAt) < SPINNER_LIVE_MS;
}

// omp's pending-steering block: input that arrived mid-turn and is parked until
// the turn ends. While it is on screen omp has already said it is not taking
// input. Matched by STRUCTURE -- the header plus its numbered items -- so an
// assistant writing about steering on screen is not mistaken for a real queue.
// claude-monitor carries the same rule from its 08-04 incident.
const SCREEN_QUEUED_RE = /steering\s*[\u00b7:]\s*\d+/i;
const QUEUED_ITEM_RE = /^\s*(?:\d+\.\s+\S|[\u2514\u251c\u2570]\s*(?:Alt|Shift)\+)/;

function screenQueued(text) {
  const ls = screenLines(text);
  const from = Math.max(0, ls.length - 26);
  for (let i = ls.length - 1; i >= from; i--) {
    if (!SCREEN_QUEUED_RE.test(ls[i])) continue;
    for (let j = i + 1; j < Math.min(ls.length, i + 4); j++) {
      if (QUEUED_ITEM_RE.test(ls[j])) return ls[i].trim().slice(0, 60);
    }
  }
  return '';
}

// Screen content with volatile parts stripped, so "did anything really change"
// is not answered by a spinner frame or a clock.
function screenFingerprint(text) {
  return screenLines(text)
    .map((l) => {
      let s = l;
      for (const ch of SPINNER_CHARS) s = s.split(ch).join('');
      return s.replace(/\d+(\.\d+)?\s*(s|ms|m|h)\b/gi, '')
        .replace(/\d+%/g, '')
        .replace(/\s+/g, ' ')
        .trim();
    })
    .filter((l) => l.length > 0)
    .join('\n');
}

// ---------- error evidence on screen
//
// These are the strings omp itself prints when a turn dies. The stream_read_error
// family is what prompted this whole project: on 2026-08-25 the omp bridge log
// showed 18 of them, every one arriving 31-135s AFTER a successful HTTP 200, i.e.
// the stream was established and then the upstream hung up mid-answer.
const ERROR_PATTERNS = [
  { re: /stream_read_error/i, kind: 'stream_read_error' },
  { re: /upstream stream disconnected/i, kind: 'stream_disconnected' },
  { re: /unexpected EOF/i, kind: 'unexpected_eof' },
  { re: /Upstream request failed/i, kind: 'upstream_failed' },
  // 2026-09-03: added "envelope" variant seen in recent logs (omp.2026-08-30.34684.log:89)
  { re: /Anthropic stream (envelope )?error/i, kind: 'anthropic_stream_error' },
  { re: /Thinking loop detected/i, kind: 'thinking_loop' },
  { re: /signing[- ]proxy.*\b(400|401|403|5\d\d)\b/i, kind: 'signing_proxy_error' },
  { re: /\bAPI Error\b/i, kind: 'api_error' },
  { re: /\bHTTP (5\d\d|429)\b/, kind: 'http_error' },
  { re: /overloaded_error|rate_limit_error/i, kind: 'rate_limit' },
  { re: /request timed out|context deadline exceeded/i, kind: 'timeout' },
  { re: /ECONNRESET|socket hang up/i, kind: 'conn_reset' },
  { re: /stopReason.*length.*incomplete/i, kind: 'incomplete_length' },
];

function screenErrorEvidence(text) {
  // Only the tail matters: an error string scrolled far up is history, not the
  // current state. 12 lines is roughly the post-error area omp leaves visible.
  const ls = screenLines(text);
  const tail = ls.slice(Math.max(0, ls.length - 14));
  // The latest explicit error takes priority over an older transport error.
  for (let i = tail.length - 1; i >= 0; i--) {
    const line = tail[i];
    if (isNonRetryableProviderError(line)) {
      return { kind: 'non_retryable_provider_error', line: line.trim().slice(0, 200), nonRetryable: true };
    }
    for (const p of ERROR_PATTERNS) {
      if (p.re.test(line)) return { kind: p.kind, line: line.trim().slice(0, 200) };
    }
  }
  return null;
}

// The prompt box is empty vs the user has typed something. Sending a continue
// while the user has a half-written line in the box appends to it and submits
// the mixture -- claude-monitor did exactly that on 2026-07-28, three times,
// while the user was mid-sentence. So: any sign of user-typed text means hands
// off, no exceptions, no judge.
function userIsTyping(text) {
  const ls = screenLines(text);
  // The input box is the bottom-most box-drawing frame; omp renders it as
  //   ╭── ... ──╮
  //   ╰─  <typed text or nothing>  ─╯
  for (let i = ls.length - 1; i >= 0 && i >= ls.length - 6; i--) {
    const line = ls[i];
    if (!/^\s*[╰└]/.test(line)) continue;
    const inner = line.replace(/^\s*[╰└][─-]*/, '').replace(/[─-]*[╯┘]\s*$/, '').trim();
    if (inner.length > 0) return { typing: true, text: inner.slice(0, 80) };
    return { typing: false };
  }
  return { typing: false };
}


// ---------- omp's own log: a second, independent evidence source
//
// omp writes a JSONL log per process at ~/.omp/logs/omp.<date>.<pid>.log, and
// the pid in the filename IS the session pid (verified: omp.2026-08-25.43632.log
// belongs to session pid 43632 and every line inside repeats "pid":43632).
//
// One line in there is exactly what this monitor is looking for:
//   {"level":"warn","message":"agent turn ended with provider error",
//    "errorMessage":"Anthropic stream error (stream_read_error): ...","errorId":135168}
//
// This beats the screen on two counts: it survives later output scrolling the
// error away, and it carries the provider's own wording rather than whatever
// fits the terminal width. It is used to CONFIRM, never to trigger on its own --
// a log line says a turn ended badly at some point, while only the screen can
// say whether the session is sitting there stalled right now.
const OMP_LOG_DIR = path.join(os.homedir(), '.omp', 'logs');
const LOG_TAIL_BYTES = 262144;

function readLogTail(file, bytes) {
  let fd;
  try {
    fd = fs.openSync(file, 'r');
    const size = fs.fstatSync(fd).size;
    const start = Math.max(0, size - bytes);
    const buf = Buffer.alloc(size - start);
    fs.readSync(fd, buf, 0, buf.length, start);
    return buf.toString('utf8');
  } catch (e) {
    return null;
  } finally {
    if (fd != null) { try { fs.closeSync(fd); } catch (e) {} }
  }
}

// Most recent provider error this pid logged, or null. Only errors newer than
// maxAgeMs count: an error from an hour ago has already been dealt with.
//
// 2026-09-28: the record now carries `isWorker`. omp writes subagent (task /
// scout / eval) turn failures into the MAIN session's log file, with the same
// `agent turn ended with provider error` message and only `provider` telling
// them apart. A `provider: "worker"` line means a subagent's turn died, which
// the main loop usually retries or reports on its own -- it is NOT evidence
// that the window the user is looking at is stalled. Caller decides; this
// function only stops throwing the two into one bucket.
function lastLoggedTurnError(pid, maxAgeMs) {
  let files;
  try {
    files = fs.readdirSync(OMP_LOG_DIR).filter((f) => f.endsWith('.' + pid + '.log'));
  } catch (e) { return null; }
  if (!files.length) return null;
  files.sort();
  const text = readLogTail(path.join(OMP_LOG_DIR, files[files.length - 1]), LOG_TAIL_BYTES);
  if (!text) return null;
  const cutoff = Date.now() - maxAgeMs;
  let found = null;
  // Scan forward and keep the last match: the tail may start mid-line, which
  // only costs us one possibly-truncated record at the very front.
  for (const line of text.split(/\r?\n/)) {
    if (!line.includes('provider error') && !line.includes('stream error')) continue;
    let d;
    try { d = JSON.parse(line); } catch (e) { continue; }
    const msg = String(d.message || '');
    if (msg !== 'agent turn ended with provider error') continue;
    const at = Date.parse(d.timestamp || '');
    if (!Number.isFinite(at) || at < cutoff) continue;
    const provider = String(d.provider || '');
    const errorMessage = String(d.errorMessage || '');
    found = {
      at,
      errorMessage: errorMessage.slice(0, 300),
      nonRetryable: isNonRetryableProviderError(errorMessage),
      errorId: d.errorId,
      provider: d.provider,
      model: d.model,
      // Subagent roles omp uses for task/scout/eval children. The main agent
      // loop reports its own provider (anthropic, openai, sub2api, ...).
      isWorker: /^(worker|task|scout|subagent|eval)$/i.test(provider),
    };
  }
  return found;
}

// ---------- per-session state
function defaultState() {
  return {
    fingerprint: null,        // last screen fingerprint
    fingerprintAt: 0,         // when it last CHANGED
    lastBusyAt: 0,            // last time the running marker was seen
    spinnerFrame: null,       // status bar spinner frame last seen
    spinnerFrameAt: 0,        // when that frame last CHANGED, i.e. it animates
    busySinceLastSend: true,  // has it actually RUN since we last injected
    sentCount: 0,             // consecutive sends for this same stalled screen
    lastSentAt: 0,
    lastHandledLogAt: 0,     // high-water mark for this process, independent of cooldown
    sendTimes: [],            // rolling window for maxSendsPerWindow
    judgeVerdict: null,
    judgedFingerprint: null,  // verdict belongs to this screen, not the next one
    judgeFailures: 0,
    judgeGaveUpAt: 0,        // when the chain was declared unavailable
    hold: null,               // {reason, detail, since, lastLoggedAt}
    firstSeenAt: 0,
    screenError: null,
    hotUntil: 0,              // adaptive-watch heat: until when an ambiguous stall settles fast
    // Provenance. Until we have watched this window either run or change its
    // screen, everything on it may be replayed history from a resume, and a
    // still screen proves nothing. See the 2026-08-26 note above.
    proven: false,
    provenBy: null,
    firstFingerprint: null,
    pendingReceipt: null,     // Orca official `agent send` receipt awaiting `agent wait` verification
  };
}

function getState(pid) {
  let st = state.get(pid);
  if (!st) {
    st = defaultState();
    st.firstSeenAt = Date.now();
    state.set(pid, st);
  }
  return st;
}

// A hold is "why we are not sending right now". Logged once, then at most once
// per holdHeartbeatMs. claude-monitor's silence after a false verdict looked
// exactly like a dead monitor from outside; that was the single most confusing
// failure mode, so this always leaves a trace.
function noteHold(st, pid, reason, detail) {
  const now = Date.now();
  if (!st.hold || st.hold.reason !== reason) {
    st.hold = { reason, detail, since: now, lastLoggedAt: now };
    log('pid ' + pid + ' hold: ' + reason + (detail ? ' - ' + detail : ''));
    return;
  }
  st.hold.detail = detail;
  if (now - st.hold.lastLoggedAt >= HOLD_HEARTBEAT_MS) {
    st.hold.lastLoggedAt = now;
    const heldFor = Math.round((now - st.hold.since) / 1000);
    log('pid ' + pid + ' still holding (' + reason + ', ' + heldFor + 's)' + (detail ? ' - ' + detail : ''));
  }
}

function clearHold(st) { st.hold = null; }

function sendsInWindow(st) {
  const cutoff = Date.now() - SEND_WINDOW_MS;
  st.sendTimes = st.sendTimes.filter((t) => t >= cutoff);
  return st.sendTimes.length;
}

// ---------- redaction before anything leaves this machine
function redact(text) {
  return String(text || '')
    .replace(/\b(sk|ah|pk)-[A-Za-z0-9_-]{8,}/g, '$1-REDACTED')
    .replace(/\b[A-Fa-f0-9]{32,}\b/g, 'HEX-REDACTED')
    .replace(/\b(api[_-]?key|token|password|secret|authorization)\b\s*[:=]\s*\S+/gi, '$1: REDACTED')
    .replace(/\b[\w.+-]+@[\w-]+\.[\w.]+\b/g, 'EMAIL-REDACTED');
}

// ---------- LLM judge for the ambiguous case
//
// Only reached when the screen has been byte-stable long enough AND there is no
// error string to act on. Same failover idea as claude-monitor: first valid
// verdict wins, so the most accurate judge goes first.
const JUDGE_SYSTEM = [
  'You inspect the terminal screen of an AI coding agent ("omp") and decide whether its',
  'last turn was CUT OFF mid-work, or whether it finished normally and is now correctly',
  'waiting for the human.',
  '',
  'Answer with JSON only: {"cutoff": true} or {"cutoff": false}. No other text.',
  '',
  'cutoff = true when the turn clearly stopped in the middle of doing something:',
  '  - text ends mid-sentence or mid-word',
  '  - it announced a next action ("let me check X", "now I will run Y") and no such',
  '    action or its result follows',
  '  - a tool call is printed but has no result, and nothing is running',
  '  - raw/truncated JSON or a partial code block is the last thing on screen',
  '',
  'cutoff = false when the turn ended on purpose:',
  '  - it delivered a complete answer or a summary of finished work',
  '  - it asked the human a question, or asked for a decision or confirmation',
  '  - it stated it is blocked and needs input',
  '  - it reported completion of the requested task',
  '',
  'When genuinely uncertain answer false. A wrong "true" injects text into a human\'s',
  'terminal; a wrong "false" only means the human continues it manually.',
].join('\n');

function judgeApiKey(api) {
  if (api.apiKeyEnv && process.env[api.apiKeyEnv]) return process.env[api.apiKeyEnv];
  if (api.apiKey) return api.apiKey;
  return null;
}

function judgeOnce(api, screenText, identity) {
  const key = judgeApiKey(api);
  if (!key) return { ok: false, error: 'no api key (' + (api.apiKeyEnv || 'inline') + ')' };
  const url = new URL(api.baseUrl.replace(/\/+$/, '') + '/chat/completions');
  const body = Object.assign({
    model: api.model,
    temperature: 0,
    max_tokens: Number(api.maxTokens) > 0 ? Number(api.maxTokens) : 256,
    messages: [
      { role: 'system', content: JUDGE_SYSTEM },
      { role: 'user', content: 'Terminal screen of the omp session:\n\n```\n' + screenText + '\n```\n\nJSON verdict only.' },
    ],
  }, api.extraBody || {});
  const payload = JSON.stringify(body);
  const lib = url.protocol === 'https:' ? https : http;
  const timeoutMs = Number(api.timeoutMs) > 0 ? Number(api.timeoutMs) : 12000;

  let tracker = null;
  let token = null;
  // Synchronous-style wait via a shared buffer is not available here, so the
  // caller treats this as a promise.
  return new Promise((resolve) => {
    const req = lib.request({
      protocol: url.protocol,
      hostname: url.hostname,
      port: url.port,
      path: url.pathname + url.search,
      method: 'POST',
      // Optional identity headers come from the judge configuration. Request
      // integrity headers are computed here and take precedence.
      headers: Object.assign({}, api.headers || {}, {
        'Content-Type': 'application/json',
        'Authorization': 'Bearer ' + key,
        'Content-Length': Buffer.byteLength(payload),
      }),
      timeout: timeoutMs,
      // Local gateway: never route this through the system proxy.
      agent: new lib.Agent({ keepAlive: false }),
    }, (res) => {
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => {
        const raw = Buffer.concat(chunks).toString('utf8');
        if (res.statusCode < 200 || res.statusCode >= 300) {
          resolve({ ok: false, error: 'http ' + res.statusCode + ': ' + raw.slice(0, 160) });
          return;
        }
        let text;
        try {
          const parsed = JSON.parse(raw);
          text = parsed && parsed.choices && parsed.choices[0]
            && parsed.choices[0].message && parsed.choices[0].message.content;
        } catch (e) { resolve({ ok: false, error: 'bad json: ' + raw.slice(0, 120) }); return; }
        if (!text) { resolve({ ok: false, error: 'empty content' }); return; }
        const m = String(text).match(/\{[^{}]*"cutoff"\s*:\s*(true|false)[^{}]*\}/i);
        if (!m) { resolve({ ok: false, error: 'no verdict in: ' + String(text).slice(0, 120) }); return; }
        resolve({ ok: true, cutoff: /true/i.test(m[1]), raw: String(text).slice(0, 200) });
      });
    });
    tracker = judgeTracker || (judgeTracker = judgeStats.openTracker(APP_DIR));
    token = tracker.start(identity, { name: api.name || api.model || 'judge', model: body.model });
    req.on('timeout', () => { req.destroy(); resolve({ ok: false, error: 'timeout ' + timeoutMs + 'ms' }); });
    req.on('error', (e) => resolve({ ok: false, error: e.message }));
    req.write(payload);
    req.end();
  }).then((result) => {
    if (tracker) tracker.finish(token, result.ok === true);
    return result;
  }, (error) => {
    if (tracker) tracker.finish(token, false);
    throw error;
  });
}

async function judge(screenText, identity) {
  const apis = Array.isArray(CFG.judgeApis) ? CFG.judgeApis : [];
  const tried = [];
  for (const api of apis) {
    const r = await judgeOnce(api, redact(screenText), identity);
    if (r.ok) return { ok: true, cutoff: r.cutoff, judge: api.name, raw: r.raw, tried };
    tried.push(api.name + ': ' + r.error);
  }
  return { ok: false, tried };
}

// ---------- sending
function sendContinue(pid) {
  if (CFG.dryRun) return { ok: true, dryRun: true };
  const ps = process.env.SystemRoot
    ? path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
    : 'powershell.exe';
  const res = spawnSync(ps, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', SEND_SCRIPT,
    '-TargetPid', String(pid), '-Text', CFG.message || 'continue'],
    { windowsHide: true, timeout: 15000 });
  if (res.error) return { ok: false, error: res.error.message };
  if (res.status !== 0) {
    const detail = decodeConsole(res.stderr) || decodeConsole(res.stdout) || ('exit ' + res.status);
    return { ok: false, error: detail.trim().split('\n')[0] };
  }
  return { ok: true };
}

// ---------- status file (the排障 entry point)
function writeStatus(entries) {
  const payload = {
    updatedAt: new Date().toISOString(),
    monitorPid: process.pid,
    dryRun: !!CFG.dryRun,
    policy: configStore.normalizePolicy(CFG),
    network: networkProbe,
    sessions: entries,
  };
  try {
    fs.writeFileSync(STATUS_FILE, JSON.stringify(payload, null, 2), 'utf8');
  } catch (e) { /* best effort */ }
}

// ---------- the decision for one session
//
// Order matters and is deliberately conservative. Each early return is a reason
// NOT to send; only the very bottom of this function can send.
async function evaluate(session) {
  const pid = session.pid;
  const st = getState(pid);
  const entry = { source: 'desktop', pid, startedAt: session.startedAt, CreationDate: session.CreationDate,
    cwd: null, model: null, busy: null, hold: null, sentCount: st.sentCount,
    sentInWindow: sendsInWindow(st), stableForMs: 0, verdict: null,
    proven: st.proven, provenBy: st.provenBy };

  const screen = await readScreen(pid);
  if (!screen.ok) {
    // AttachConsole fails when the target is elevated and we are not (UIPI), or
    // when the process has no console at all. Either way: no evidence, no action.
    loseObservation(st, entry, 'screen-unreadable', screen.error);
    entry.hold += ': ' + screen.error;
    return entry;
  }

  const text = screen.text;
  if (screenConsoleless(text)) {
    // rpc/background omp modes answer AttachConsole but have no real buffer:
    // there is no terminal to rescue, and polling them forever only adds a
    // phantom row to the session list. Excluded for the rest of this run.
    if (!noConsole.has(pid)) {
      noConsole.add(pid);
      log('pid ' + pid + ' has no terminal buffer, excluded from tracking');
    }
    noteHold(st, pid, 'no-console', 'process has no terminal buffer');
    entry.hold = 'no-console';
    return entry;
  }
  if (screenEmpty(text)) return loseObservation(st, entry, 'screen-empty', 'no visible console text');
  const now = Date.now();
  const fp = screenFingerprint(text);
  const status = statusBarInfo(text);
  entry.cwd = status.cwd;
  entry.model = status.model;

  // 1. omp's own running marker. Highest-priority busy signal, checked first.
  const spinning = spinnerBusy(st, text, now);
  const busyWhy = screenBusy(text) ? 'omp shows its running marker'
    : (spinning ? 'status bar spinner is animating' : '');
  if (busyWhy) {
    st.lastBusyAt = now;
    if (!st.proven) { st.proven = true; st.provenBy = 'saw-it-running'; }
    st.sentCount = 0;               // it is making progress; the streak is over
    st.busySinceLastSend = true;    // and running again is what "progress" means

    st.judgeVerdict = null;
    st.judgedFingerprint = null;
    if (fp !== st.fingerprint) { st.fingerprint = fp; st.fingerprintAt = now; }
    noteHold(st, pid, 'running', busyWhy);
    entry.busy = true;
    entry.hold = 'running';
    return entry;
  }
  entry.busy = false;

  // 2. omp already has input parked. Another continue only stacks onto that
  // queue, and when the turn ends they all submit at once and interrupt
  // whatever ran next -- 2026-08-29, where every injected continue came back to
  // the session as "Skipped due to queued user message".
  const queued = screenQueued(text);
  if (queued) {

    noteHold(st, pid, 'input-queued', queued);
    entry.hold = 'input-queued';
    return entry;
  }

  // 3. Human is typing in the prompt box. Absolute stop -- injecting here
  // appends to their half-written line and submits it (2026-07-28 incident).
  const typing = userIsTyping(text);
  if (typing.typing) {

    st.sentCount = 0;
    noteHold(st, pid, 'user-typing', 'prompt box has text');
    entry.hold = 'user-typing';
    return entry;
  }

  // 4. Screen must be stable. A change means something is still happening even
  // without the marker (streaming text, a tool printing output).
  if (fp !== st.fingerprint) {
    // A change only counts as proof if we had a previous reading to compare
    // against; the first poll of a session is not evidence of anything.
    if (st.fingerprint !== null && !st.proven) {
      st.proven = true;
      st.provenBy = 'screen-changed-while-watching';
    }
    if (st.firstFingerprint === null) st.firstFingerprint = fp;
    st.fingerprint = fp;
    st.fingerprintAt = now;
    // Only real progress ends a send streak. Our own injection changes the
    // screen too (the echoed text, the queue counter), and counting that as
    // progress is what defeated maxConsecutive on 2026-08-29: all 12 sends
    // logged streak=1, and only the hourly cap ever stopped them.
    if (st.busySinceLastSend) st.sentCount = 0;
    st.judgeVerdict = null;
    st.judgedFingerprint = null;
    noteHold(st, pid, 'screen-changing', 'fingerprint just changed');
    entry.hold = 'screen-changing';
    return entry;
  }
  const stableFor = now - (st.fingerprintAt || now);
  entry.stableForMs = stableFor;

  entry.proven = st.proven;
  entry.provenBy = st.provenBy;

  let err = screenErrorEvidence(text);

  // Second evidence source: omp's own log. The screen can lose the error line to
  // later output (a TODO tree redraw is enough), and then a genuinely stalled
  // turn looks merely quiet -- which would demote it to the judge, or to nothing
  // if the judge is down. The log keeps the provider's own wording.
  //
  // Deliberately a CONFIRMATION, not a trigger: a log line only says a turn
  // ended badly at some point, and omp may well have retried and moved on. It is
  // trusted only while the screen agrees the session is sitting still, which the
  // gates above have already established (not running, nobody typing, stable).
  let logAt = 0;
  const logAge = numberSetting('logEvidenceMaxAgeMs', 86400000);
  if (CFG.logEvidenceEnabled !== false && !(err && err.nonRetryable)) {
    const logged = lastLoggedTurnError(pid, logAge);
    // The error must not predate the moment the screen went quiet: an earlier one
    // belongs to a turn that has since produced this very screen.
    //
    // Deliberately NOT also floored at firstSeenAt (when this monitor first saw
    // the pid): that would kill log evidence for every session alive at monitor
    // startup, which is most of them after a restart. The resume hole is covered
    // elsewhere -- a resume gets a new pid, and a same-pid resume leaves the
    // window unproven, which blocks the judge path a few lines below.
    const causal = logged && logged.at >= Math.max((st.fingerprintAt || 0) - 5000,
      session.startedAt || 0, st.lastBusyAt);
    // 2026-09-28: a subagent's death is NOT the main turn's death. omp logs
    // task/scout/eval failures into the SAME per-pid file as the main loop
    // (provider "worker"), and the main loop routinely absorbs one, retries, or
    // reports it as a tool result and keeps going. Treating that as hard
    // evidence skips the judge entirely and injects into a live conversation --
    // the 2026-08-26 failure mode with a new cause. A worker error therefore
    // only annotates the entry; the screen still has to convince the judge.
    if (causal && logged.isWorker) {
      entry.workerError = String(logged.errorMessage || '').slice(0, 120);
    } else if (causal) {
      logAt = logged.at;
      if (logged.nonRetryable || isNonRetryableProviderError(logged.errorMessage)) {
        err = { kind: 'non_retryable_provider_error', nonRetryable: true, fromLog: true };
      } else if (!err) {
        err = { kind: 'logged_provider_error', line: logged.errorMessage, fromLog: true };
      }
      if (err.fromLog) entry.errorFromLog = true;
    }
  }

  st.screenError = err ? err.kind : null;
  entry.error = err ? err.kind : null;

  // Adaptive watch: a cutoff (on screen or confirmed from the log) marks this
  // session hot, so a FUTURE ambiguous stall settles fast instead of waiting
  // the full 25s. Set here, not at send time, so it arms even when this pass
  // only saw the error and did not (yet) inject. Heat lapses on its own timer;
  // running again does not clear it, so recovery is gradual.
  if (err && !err.nonRetryable && (!logAt || logAt > st.lastHandledLogAt)) st.hotUntil = Date.now() + HOT_WINDOW_MS;

  // Hard evidence (an explicit error) needs only a short settle; ambiguous
  // screens must be stable for the full window before we even ask the judge --
  // unless the session is hot from a recent cutoff, then use the fast window.
  const needStable = err
    ? IDLE_ERROR_MS
    : (st.hotUntil && Date.now() < st.hotUntil ? HOT_STABLE_MS : SCREEN_STABLE_MS);
  if (stableFor < needStable) {
    noteHold(st, pid, 'settling', Math.round(stableFor / 1000) + 's of ' + Math.round(needStable / 1000) + 's');
    entry.hold = 'settling';
    return entry;
  }

  // A permanent request rejection needs user/model-context correction, not repeated continue sends.
  if (err && err.nonRetryable) {
    noteHold(st, pid, 'non-retryable-provider-error', 'provider rejected the request; automatic retry skipped');
    entry.hold = 'non-retryable-provider-error';
    return entry;
  }

  // 4b. Independent desktop OMP auto-rescue toggle (checked after status/error so UI stays live).
  if (CFG.desktopRescueEnabled === false) {
    noteHold(st, pid, 'desktop-rescue-disabled', 'desktop OMP auto-rescue is turned off');
    entry.hold = 'desktop-rescue-disabled';
    return entry;
  }

  if (logAt && logAt <= st.lastHandledLogAt) {
    noteHold(st, pid, 'log-already-handled', 'waiting for a new failure, not replaying this log event');
    entry.hold = 'log-already-handled';
    return entry;
  }

  // 5. Rate limits. Checked before the judge so a limited session costs nothing.
  const maxConsecutive = numberSetting('maxConsecutive', MAX_CONSECUTIVE);
  if (st.sentCount >= maxConsecutive) {
    noteHold(st, pid, 'max-consecutive', st.sentCount + ' sends on this same screen');
    entry.hold = 'max-consecutive';
    return entry;
  }
  const inWindow = sendsInWindow(st);
  entry.sentInWindow = inWindow;
  const maxSendsPerWindow = numberSetting('maxSendsPerWindow', MAX_SENDS_PER_WINDOW);
  if (inWindow >= maxSendsPerWindow) {
    noteHold(st, pid, 'window-limit', inWindow + '/' + maxSendsPerWindow + ' this hour');
    entry.hold = 'window-limit';
    return entry;
  }
  // Cooldown: a first send for a fresh screen only waits the floor, a REPEAT
  // send waits the full cooldown. sentCount is cleared only once the session has
  // been seen running again, so sentCount===0 exactly means "nothing we already
  // sent is still unanswered".
  const gapNeeded = st.sentCount === 0 ? MIN_SEND_GAP_MS : COOLDOWN_MS;
  const sinceSend = now - (st.lastSentAt || 0);
  if (st.lastSentAt && sinceSend < gapNeeded) {
    noteHold(st, pid, 'cooldown', Math.round((gapNeeded - sinceSend) / 1000) + 's left');
    entry.hold = 'cooldown';
    return entry;
  }

  // 6. Decide. Hard error evidence goes straight through; anything else must
  // convince a judge.
  let reason;
  if (err) {
    reason = 'error:' + err.kind;
    entry.verdict = reason;

  } else if (!st.proven && CFG.requireProvenSession !== false) {
    // Never seen this window run or change: the text on it may be replayed by a
    // resume, in which case a finished summary looks exactly like a stalled turn.
    // Hard error evidence is exempt above because an error string dates itself.
    noteHold(st, pid, 'unproven-session',
      'never observed running or changing; a resumed window replays old output');
    entry.hold = 'unproven-session';
    return entry;
  } else if (CFG.judgeEnabled === false) {
    noteHold(st, pid, 'judge-disabled', 'no error evidence and judge is off');
    entry.hold = 'judge-disabled';
    return entry;
  } else {
    if (st.judgeFailures >= JUDGE_MAX_FAILURES) {
      const restMs = JUDGE_COOLDOWN_MS - (Date.now() - (st.judgeGaveUpAt || 0));
      if (restMs > 0) {
        noteHold(st, pid, 'judge-unavailable',
          st.judgeFailures + ' consecutive failures, retrying in ' + Math.round(restMs / 1000) + 's');
        entry.hold = 'judge-unavailable';
        return entry;
      }
      st.judgeFailures = 0;      // cooled off; give the chain another chance
      st.judgeGaveUpAt = 0;
    }
    // Reuse a verdict only if it was made about THIS screen.
    let verdict = (st.judgedFingerprint === fp) ? st.judgeVerdict : null;
    if (verdict === null) {
      const j = await judge(buildJudgeText(text), session);
      if (!j.ok) {
        st.judgeFailures += 1;
        if (st.judgeFailures >= JUDGE_MAX_FAILURES) st.judgeGaveUpAt = Date.now();
        noteHold(st, pid, 'judge-failed', j.tried.join(' | ').slice(0, 200));
        entry.hold = 'judge-failed';
        return entry;
      }
      st.judgeFailures = 0;
      st.judgeGaveUpAt = 0;
      verdict = j.cutoff;
      st.judgeVerdict = verdict;
      st.judgedFingerprint = fp;
      log('pid ' + pid + ' judge ' + j.judge + ' -> cutoff=' + verdict);
    }
    if (!verdict) {
      noteHold(st, pid, 'judged-complete', 'judge says the turn ended on purpose');
      entry.hold = 'judged-complete';
      entry.verdict = 'complete';
      return entry;
    }
    reason = 'judge:cutoff';
    entry.verdict = reason;
  }

  // 7. Network gate. Offline means the session is already erroring and a
  // continue would be thrown away.
  const net = networkReady();
  if (!net.ok) {
    noteHold(st, pid, 'offline', net.detail.slice(0, 160));
    entry.hold = 'offline';
    return entry;
  }

  // 8. Last look before typing into someone's terminal. Anything can have
  // changed while the judge was thinking (12s is a long time at a keyboard).
  const recheck = await readScreen(pid);
  if (!recheck.ok) {
    return loseObservation(st, entry, 'recheck-unreadable', recheck.error);
  }
  if (screenConsoleless(recheck.text) || screenEmpty(recheck.text)) {
    return loseObservation(st, entry, 'screen-empty', 'no visible console text at recheck');
  }
  if (screenBusy(recheck.text) || spinnerBusy(st, recheck.text, Date.now())) {
    st.lastBusyAt = Date.now();
    entry.busy = true;
    st.judgeVerdict = st.judgedFingerprint = null;
    st.sentCount = 0;
    st.busySinceLastSend = true;
    noteHold(st, pid, 'became-busy', 'started running during evaluation');

    entry.hold = 'became-busy';
    return entry;
  }
  const queued2 = screenQueued(recheck.text);
  if (queued2) {

    noteHold(st, pid, 'input-queued', queued2 + ', queued during evaluation');
    entry.hold = 'input-queued';
    return entry;
  }
  const t2 = userIsTyping(recheck.text);
  if (t2.typing) {

    st.sentCount = 0;
    noteHold(st, pid, 'user-typing', 'prompt box filled during evaluation');
    entry.hold = 'user-typing';
    return entry;
  }
  const nextFp = screenFingerprint(recheck.text);
  if (nextFp !== fp) {
    st.fingerprint = nextFp;
    st.fingerprintAt = Date.now();
    if (st.busySinceLastSend) st.sentCount = 0;
    noteHold(st, pid, 'screen-changing', 'changed during evaluation');
    entry.hold = 'screen-changing';
    return entry;
  }

  // An error may have changed while the network or judge was pending, even
  // if the UI did not repaint. A stale decision must not act on a fresh turn.
  if (CFG.logEvidenceEnabled !== false) {
    const latest = lastLoggedTurnError(pid, logAge);
    const latestAt = latest && !latest.isWorker && latest.at >= Math.max(st.fingerprintAt - 5000,
      session.startedAt || 0, st.lastBusyAt) ? latest.at : 0;
    if (latestAt !== logAt || (latestAt && (latest.nonRetryable || isNonRetryableProviderError(latest.errorMessage)))) {
      st.judgeVerdict = st.judgedFingerprint = null;
      noteHold(st, pid, 'screen-changing', 'error evidence changed during evaluation');
      entry.hold = 'screen-changing';
      entry.verdict = null;
      return entry;
    }
  }
  const sent = sendContinue(pid);
  if (!sent.ok) {
    log('pid ' + pid + ' send FAILED (' + reason + '): ' + sent.error);
    entry.hold = 'send-failed: ' + sent.error;
    return entry;
  }
  if (logAt) st.lastHandledLogAt = logAt;
  st.sentCount += 1;
  st.lastSentAt = Date.now();
  st.sendTimes.push(st.lastSentAt);
  st.busySinceLastSend = false;     // unanswered until we see it run again

  clearHold(st);
  entry.hold = null;
  entry.sentCount = st.sentCount;
  entry.sentInWindow = sendsInWindow(st);
  log('pid ' + pid + ' sent continue' + (sent.dryRun ? ' (DRY RUN)' : '') +
    ' reason=' + reason + ' streak=' + st.sentCount + ' hour=' + entry.sentInWindow +
    (err ? ' evidence="' + err.line.slice(0, 120) + '"' : ''));
  return entry;
}

// ---------- status bar parsing
//
// The top edge of the prompt is a Powerline bar: activity  model [· effort]
//  directory  context and task title. Only the model segment identifies
// what this window displays; names mentioned in titles or tool boxes do not.
function statusBarInfo(text) {
  const out = { model: null, cwd: null, contextPct: null, title: null };
  const lines = screenLines(text);
  for (let i = lines.length - 1; i >= 0; i--) {
    const line = lines[i];
    const bar = /^\s*[╭┌]─+[^\uE0B0\uE0B1╮]*\uE0B1([^\uE0B0\uE0B1╮]*)[\uE0B1\uE0B0]/u.exec(line);
    if (!bar) continue;
    // The console may capture a Nerd Font icon as U+FFFD. Keep the actual
    // label verbatim (including case and spaces); never resolve a backend.
    out.model = bar[1].split(/\s+·\s+/, 1)[0].replace(/^[\s\p{Co}\uFFFD]+/u, '').trimEnd() || null;
    const cwd = line.match(/([A-Za-z]:[\\][^\s─│╮╯]*)/);
    if (cwd) out.cwd = cwd[1];
    const pct = line.match(/(\d+)%/);
    if (pct) out.contextPct = Number(pct[1]);
    const parts = line.split(/─{2,}/).map((s) => s.trim()).filter(Boolean);
    if (parts.length) {
      const last = parts[parts.length - 1].replace(/[╮╯│]/g, '').trim();
      if (last && !/^\d+%$/.test(last) && last.length > 3) out.title = last.slice(0, 80);
    }
    break;
  }
  return out;
}

// What the judge sees. The status bar and box drawing are noise, and the top of
// the buffer is usually the tail of an older turn.
function buildJudgeText(text) {
  const ls = screenLines(text)
    .filter((l) => !/^\s*[╭╰┌└]/.test(l))
    .map((l) => l.replace(/[│┃]/g, '').trimEnd());
  const tail = ls.slice(Math.max(0, ls.length - 45));
  while (tail.length && !tail[0].trim()) tail.shift();
  while (tail.length && !tail[tail.length - 1].trim()) tail.pop();
  return tail.join('\n').slice(-6000);
}

async function evaluateOrca(session, orcaList, duplicateOrcaIds, extraDeps = {}) {
  return orca.evaluateOrcaSession(session, Object.assign({
    cfg: CFG,
    getState,
    noteHold,
    clearHold,
    sendsInWindow,
    judge,
    networkReady,
    lastLoggedTurnError,
    log,
    errorPatterns: ERROR_PATTERNS,
    orcaList,
    duplicateOrcaIds,
    cli: orcaCli,
  }, extraDeps));
}

function isOrcaSessionProcess(session) {
  if (session.isAcp || orca.isAcpCommand(session.cmd)) return true;
  if (CFG.orcaEnabled === false) return false;
  const st = orca.readRuntimeState(session.pid, session.startedAt);
  return Boolean(st.ok && st.data && st.data.source === 'orca');
}

function collectDuplicateOrcaIds(orcaSessions) {
  const counts = new Map();
  for (const s of orcaSessions) {
    const res = orca.readRuntimeState(s.pid, s.startedAt);
    if (!res.ok || !res.data || !res.data.orcaSessionId) continue;
    const id = res.data.orcaSessionId;
    counts.set(id, (counts.get(id) || 0) + 1);
  }
  const dupes = new Set();
  for (const [id, count] of counts.entries()) {
    if (count > 1) dupes.add(id);
  }
  return dupes;
}

// ---------- main loop
async function tick() {
  if (configStore.reloadConfigIfChanged(CFG, configTracker, CONFIG_FILE)) {
    log('reloaded config.json policy: desktopRescue=' + (CFG.desktopRescueEnabled !== false) +
      ' orcaRescue=' + (CFG.orcaRescueEnabled === true) +
      ' judge=' + (CFG.judgeEnabled !== false) +
      ' maxConsecutive=' + numberSetting('maxConsecutive', MAX_CONSECUTIVE) +
      ' maxSendsPerWindow=' + numberSetting('maxSendsPerWindow', MAX_SENDS_PER_WINDOW));
  }
  const sessions = ompSessions();
  const alivePids = new Set(sessions.map((s) => s.pid));
  for (const pid of Array.from(state.keys())) {
    if (!alivePids.has(pid)) {
      state.delete(pid);
      log('pid ' + pid + ' is gone, dropped from state');
      try { fs.unlinkSync(path.join(SCREEN_DIR, pid + '.txt')); } catch (e) {}
      noConsole.delete(pid);
    }
  }
  orca.pruneRuntimeStates(alivePids);

  const desktopSessions = [];
  const orcaSessions = [];
  for (const s of sessions) {
    if (isOrcaSessionProcess(s)) {
      if (CFG.orcaEnabled !== false) orcaSessions.push(s);
    } else if (!noConsole.has(s.pid)) {
      desktopSessions.push(s);
    }
  }

  if (!desktopSessions.length && !orcaSessions.length) {
    writeStatus([]);
    return;
  }

  let orcaList = null;
  let duplicateOrcaIds = new Set();
  if (orcaSessions.length > 0) {
    duplicateOrcaIds = collectDuplicateOrcaIds(orcaSessions);
    try {
      orcaList = await orcaCli.list(orca.resolveOrcaCliPath(CFG));
    } catch (e) {
      orcaList = { ok: false, code: 'cli_exception', error: e && e.message ? e.message : String(e) };
    }
  }

  // Evaluate in parallel: one session waiting on a judge must not stall the
  // others. claude-monitor was serial and a single slow judge froze every
  // other session for the whole timeout.
  const desktopTasks = desktopSessions.map(async (s) => {
    try { return await evaluate(s); }
    catch (e) {
      log('pid ' + s.pid + ' evaluate threw: ' + (e && e.stack ? e.stack.split('\n')[0] : e));
      return { source: 'desktop', pid: s.pid, startedAt: s.startedAt, CreationDate: s.CreationDate,
        hold: 'error: ' + (e && e.message ? e.message : String(e)) };
    }
  });
  const orcaTasks = orcaSessions.map(async (s) => {
    try { return await evaluateOrca(s, orcaList, duplicateOrcaIds); }
    catch (e) {
      log('pid ' + s.pid + ' [orca] evaluate threw: ' + (e && e.stack ? e.stack.split('\n')[0] : e));
      return { source: 'orca', pid: s.pid, startedAt: s.startedAt, CreationDate: s.CreationDate,
        hold: 'error: ' + (e && e.message ? e.message : String(e)) };
    }
  });
  const entries = await Promise.all([...desktopTasks, ...orcaTasks]);
  writeStatus(entries);
}

async function main() {
  if (!acquireLock()) process.exit(0);
  process.on('exit', releaseLock);
  process.on('SIGINT', () => { releaseLock(); process.exit(0); });
  process.on('SIGTERM', () => { releaseLock(); process.exit(0); });
  judgeTracker = judgeStats.openTracker(APP_DIR);

  for (const f of [SEND_SCRIPT, SCREEN_SCRIPT, JUDGE_STATS_SCRIPT]) {
    if (!fs.existsSync(f)) {
      log('FATAL: helper script missing: ' + f);
      process.exit(1);
    }
  }
  // Captures for pids this monitor never tracked (a previous run's sessions)
  // otherwise stay in _screen/ forever; the per-tick unlink only covers pids
  // that made it into `state`.
  const initialPids = new Set(ompSessions().map((s) => s.pid));
  pruneScreenCaptures(initialPids);
  orca.pruneRuntimeStates(initialPids);
  log('omp-monitor started (pid ' + process.pid + ', poll ' + POLL_MS + 'ms' +
    ', desktopRescue=' + (CFG.desktopRescueEnabled !== false) +
    ', orcaRescue=' + (CFG.orcaRescueEnabled === true) +
    (CFG.dryRun ? ', DRY RUN' : '') + ')');

  for (;;) {
    try { await tick(); }
    catch (e) { log('tick failed: ' + (e && e.stack ? e.stack.split('\n')[0] : e)); }
    await new Promise((r) => setTimeout(r, POLL_MS));
  }
}

// Exported so the test harness can exercise the pure decision helpers without
// touching a real console.
module.exports = {
  screenBusy, screenEmpty, screenFingerprint, screenErrorEvidence, userIsTyping,
  statusBarSpinner, spinnerBusy, screenQueued,
  statusBarInfo, buildJudgeText, redact, screenLines, screenMeta, screenConsoleless,
  judge, judgeOnce, judgeStats, networkReady, ompSessions, readScreen, CFG,
  lastLoggedTurnError, isNonRetryableProviderError, pruneScreenCaptures, ERROR_PATTERNS,
  orca, configStore, evaluateOrca, isOrcaSessionProcess,
};

if (require.main === module) {
  main().catch((e) => { log('fatal: ' + (e && e.stack ? e.stack : e)); process.exit(1); });
}
