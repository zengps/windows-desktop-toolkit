/*
 * Orca structured OMP chat integration for omp-monitor.
 *
 * Combines two independent authoritative channels:
 *   1. Passive OMP extension runtime snapshots (`runtime-state/<pid>.json`)
 *      keyed by live PID and carrying ORCA_AGENT_SESSION_ID + lifecycle facts.
 *   2. Official Orca CLI (`orca agent list/show/read/send/wait --json`).
 *
 * Identity is strictly joined by `orcaSessionId` (never by OMP native sessionId,
 * cwd, or title, because multiple processes can open the same OMP session).
 */
'use strict';

const fs = require('fs');
const path = require('path');
const crypto = require('crypto');
const { spawn } = require('child_process');
const { isNonRetryableProviderError } = require('./rescue-policy.js');

const APP_DIR = __dirname;
const DEFAULT_ORCA_CLI = path.join('D:', 'APP', 'Orca', 'resources', 'bin', 'orca.exe');
const ORCA_SESSION_PREFIX = 'orca_session_id:';
const ORCA_SESSION_ID_RE = /^[A-Za-z0-9_-]{8,128}$/;

const DEFAULT_STATE_STALE_MS = 15000;
const DEFAULT_RECEIPT_STALE_MS = 90000;
const DEFAULT_CLI_TIMEOUT_MS = 8000;
const DEFAULT_SEND_TIMEOUT_MS = 15000;

function getStateDir() {
  return process.env.OMP_MONITOR_STATE_DIR || path.join(APP_DIR, 'runtime-state');
}

function isAcpCommand(cmd) {
  const text = String(cmd || '');
  if (!text || text.includes('__omp_worker')) return false;
  return /\bacp\b/i.test(text);
}

function isValidOrcaSessionId(id) {
  return typeof id === 'string' && ORCA_SESSION_ID_RE.test(id);
}

function formatOrcaAddress(id) {
  if (!id) return '';
  return id.startsWith(ORCA_SESSION_PREFIX) ? id : ORCA_SESSION_PREFIX + id;
}

function resolveOrcaCliPath(cfg) {
  if (cfg && typeof cfg.orcaCliPath === 'string' && cfg.orcaCliPath.trim()) {
    return cfg.orcaCliPath.trim();
  }
  return DEFAULT_ORCA_CLI;
}

function readRuntimeState(pid, procStartedAt, opts = {}) {
  const stateDir = opts.stateDir || getStateDir();
  const staleMs = Number(opts.staleMs) > 0 ? Number(opts.staleMs) : DEFAULT_STATE_STALE_MS;
  const now = Number.isFinite(opts.now) ? opts.now : Date.now();
  const file = path.join(stateDir, String(pid) + '.json');
  let raw;
  try {
    raw = fs.readFileSync(file, 'utf8');
  } catch (e) {
    return { ok: false, missing: e && e.code === 'ENOENT', error: e ? e.message : 'read failed' };
  }
  let data;
  try {
    data = JSON.parse(raw);
  } catch (e) {
    return { ok: false, missing: false, error: 'bad json: ' + (e ? e.message : 'parse error') };
  }
  if (!data || typeof data !== 'object' || data.version !== 1 || Number(data.pid) !== Number(pid)) {
    return { ok: false, missing: false, error: 'pid or schema mismatch' };
  }
  // Reject stale files left behind by an earlier process that held the same PID.
  if (Number.isFinite(procStartedAt) && procStartedAt > 0) {
    if (!Number.isFinite(data.processStartedAt) || data.processStartedAt <= 0 ||
        data.processStartedAt < procStartedAt - 2000) {
      return { ok: false, missing: false, reusedPid: true, error: 'state predates current process' };
    }
  }
  const updatedAtMs = Number.isFinite(data.updatedAtMs)
    ? data.updatedAtMs
    : Date.parse(data.updatedAt || '');
  const ageMs = Number.isFinite(updatedAtMs) ? (now - updatedAtMs) : Infinity;
  const fresh = Number.isFinite(ageMs) && ageMs >= -10000 && ageMs <= staleMs;
  return { ok: true, data, fresh, ageMs, file };
}

function pruneRuntimeStates(livePids, stateDir = getStateDir()) {
  let files;
  try { files = fs.readdirSync(stateDir); } catch (e) { return; }
  for (const f of files) {
    const m = /^(\d+)\.json(?:\.tmp)?$/.exec(f);
    if (!m) continue;
    if (livePids.has(Number(m[1]))) continue;
    try { fs.unlinkSync(path.join(stateDir, f)); } catch (e) {}
  }
}

function killTree(pid) {
  if (!Number.isFinite(pid) || pid <= 0) return;
  try {
    spawn('taskkill.exe', ['/PID', String(pid), '/T', '/F'], {
      windowsHide: true,
      stdio: 'ignore',
    });
  } catch (e) { /* best effort */ }
}

function parseOrcaCliJson(stdoutText, stderrText, exitCode) {
  const out = String(stdoutText || '').trim();
  const err = String(stderrText || '').trim();
  let parsed = null;
  if (out) {
    try { parsed = JSON.parse(out); } catch (e) {
      const start = out.indexOf('{');
      const end = out.lastIndexOf('}');
      if (start >= 0 && end > start) {
        try { parsed = JSON.parse(out.slice(start, end + 1)); } catch (e2) { parsed = null; }
      }
    }
  }
  if (parsed && typeof parsed === 'object') {
    if (parsed.ok === false) {
      const code = parsed.error && parsed.error.code ? String(parsed.error.code) : 'cli_error';
      const message = parsed.error && parsed.error.message ? String(parsed.error.message) : (err || 'orca cli error');
      return { ok: false, code, error: message, data: parsed.error ? parsed.error.data : undefined, exitCode };
    }
    if (parsed.ok === true && parsed.result !== undefined) {
      return { ok: true, result: parsed.result, exitCode };
    }
    return { ok: exitCode === 0, result: parsed, exitCode, error: exitCode === 0 ? undefined : (err || out.slice(0, 200)) };
  }
  return {
    ok: false,
    code: 'invalid_cli_output',
    error: (err || out || ('orca exited ' + exitCode)).split(/\r?\n/)[0].slice(0, 240),
    exitCode,
  };
}

function runOrcaCli(cliPath, args, timeoutMs = DEFAULT_CLI_TIMEOUT_MS) {
  return new Promise((resolve) => {
    if (!cliPath || !fs.existsSync(cliPath)) {
      resolve({ ok: false, code: 'cli_missing', error: 'orca.exe not found: ' + cliPath });
      return;
    }
    let settled = false;
    let timer = null;
    const finish = (res) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      resolve(res);
    };
    let child;
    try {
      child = spawn(cliPath, args, {
        windowsHide: true,
        stdio: ['ignore', 'pipe', 'pipe'],
      });
    } catch (e) {
      finish({ ok: false, code: 'spawn_failed', error: e.message });
      return;
    }
    const stdout = [];
    const stderr = [];
    child.stdout.on('data', (c) => stdout.push(c));
    child.stderr.on('data', (c) => stderr.push(c));
    timer = setTimeout(() => {
      killTree(child.pid);
      finish({ ok: false, code: 'cli_timeout', error: 'orca cli timed out after ' + timeoutMs + 'ms' });
    }, timeoutMs);
    child.on('error', (e) => finish({ ok: false, code: 'spawn_error', error: e.message }));
    child.on('close', (code) => {
      const outText = Buffer.concat(stdout).toString('utf8');
      const errText = Buffer.concat(stderr).toString('utf8');
      finish(parseOrcaCliJson(outText, errText, code));
    });
  });
}

async function orcaListChats(cliPath, timeoutMs = DEFAULT_CLI_TIMEOUT_MS) {
  const res = await runOrcaCli(cliPath, ['agent', 'list', '--json'], timeoutMs);
  if (!res.ok) return res;
  const agents = res.result && Array.isArray(res.result.agents) ? res.result.agents : [];
  return { ok: true, agents, truncated: Boolean(res.result && res.result.truncated) };
}

async function orcaShowChat(cliPath, orcaSessionId, timeoutMs = DEFAULT_CLI_TIMEOUT_MS) {
  const res = await runOrcaCli(cliPath, ['agent', 'show', formatOrcaAddress(orcaSessionId), '--json'], timeoutMs);
  if (!res.ok) return res;
  const places = res.result && Array.isArray(res.result.places) ? res.result.places : [];
  return {
    ok: true,
    orcaSessionId: res.result && res.result.orcaSessionId ? res.result.orcaSessionId : orcaSessionId,
    kind: res.result && res.result.kind ? res.result.kind : null,
    places,
  };
}

async function orcaReadChat(cliPath, orcaSessionId, limit = 12, timeoutMs = DEFAULT_CLI_TIMEOUT_MS) {
  const res = await runOrcaCli(
    cliPath,
    ['agent', 'read', formatOrcaAddress(orcaSessionId), '--limit', String(limit), '--json'],
    timeoutMs
  );
  if (!res.ok) return res;
  const entries = res.result && Array.isArray(res.result.entries) ? res.result.entries : [];
  return {
    ok: true,
    state: res.result && res.result.state ? String(res.result.state) : null,
    entries,
    limited: Boolean(res.result && res.result.limited),
  };
}

async function orcaSendChat(cliPath, orcaSessionId, text, timeoutMs = DEFAULT_SEND_TIMEOUT_MS) {
  const res = await runOrcaCli(
    cliPath,
    ['agent', 'send', formatOrcaAddress(orcaSessionId), String(text), '--json'],
    timeoutMs
  );
  if (!res.ok) return res;
  const result = res.result || {};
  if (result.status !== 'accepted' || !result.receipt || !result.receipt.requestId) {
    return {
      ok: false,
      code: result.code || 'send_not_accepted',
      error: result.message || 'orca agent send was not accepted',
    };
  }
  return {
    ok: true,
    status: 'accepted',
    receipt: {
      requestId: String(result.receipt.requestId),
      delivery: String(result.receipt.delivery || ''),
      orcaSessionId: String(result.receipt.orcaSessionId || orcaSessionId),
      chat: result.receipt.chat || null,
    },
  };
}

async function orcaWaitReceipt(cliPath, requestId, timeoutSec = 1, timeoutMs = 12000) {
  const res = await runOrcaCli(
    cliPath,
    ['agent', 'wait', String(requestId), '--timeout', String(timeoutSec), '--json'],
    timeoutMs
  );
  if (!res.ok) return res;
  const r = res.result || {};
  return {
    ok: true,
    requestId: r.requestId || requestId,
    orcaSessionId: r.orcaSessionId || null,
    status: String(r.status || 'unknown'),
    outcome: r.outcome ? String(r.outcome) : null,
    turn: r.turn ? String(r.turn) : null,
    stage: r.stage ? String(r.stage) : null,
    blockedOn: r.blockedOn ? String(r.blockedOn) : null,
    reason: r.reason ? String(r.reason) : null,
    message: r.message ? String(r.message) : null,
  };
}

function shortHash(text) {
  return crypto.createHash('sha1').update(String(text || ''), 'utf8').digest('hex').slice(0, 12);
}

function buildOrcaFingerprint(ext, orcaRow) {
  return JSON.stringify([
    ext.orcaSessionId || '',
    ext.ompSessionId || '',
    ext.turnSeq || 0,
    ext.lastStopAt || 0,
    ext.lastStopReason || '',
    ext.lastErrorMessage || '',
    shortHash(ext.lastAssistantText || ''),
    orcaRow ? (orcaRow.state || '') : '',
    orcaRow ? (orcaRow.updatedAt || 0) : 0,
  ]);
}

function matchErrorKind(text, errorPatterns) {
  const s = String(text || '');
  if (!s || !Array.isArray(errorPatterns)) return null;
  for (const p of errorPatterns) {
    if (p.re && p.re.test(s)) return p.kind;
  }
  return null;
}

function inspectReadEntries(readResult, ext, rescueMessage) {
  const out = {
    busy: false,
    busyReason: null,
    waitingUser: false,
    waitingReason: null,
    waitingDetail: '',
    userNewMessage: false,
    trailingError: null,
    tailHash: '',
    entryCount: 0,
  };
  if (!readResult || !readResult.ok) return out;
  const entries = Array.isArray(readResult.entries) ? readResult.entries : [];
  out.entryCount = entries.length;
  if (readResult.state === 'working') {
    out.busy = true;
    out.busyReason = 'orca-read-working';
  }
  for (const entry of entries) {
    if (!entry || typeof entry !== 'object') continue;
    if (entry.pending === true) {
      out.waitingUser = true;
      out.waitingReason = entry.kind === 'approval' || entry.kind === 'permission'
        ? 'waiting-approval'
        : 'waiting-question';
      out.waitingDetail = String(entry.text || '').slice(0, 160);
    }
    if (entry.kind === 'tool' && /^(running|pending|in_progress|in-progress|executing|started|queued|streaming)$/i.test(String(entry.state || ''))) {
      out.busy = true;
      out.busyReason = 'orca-tool-running';
    }
    if (Array.isArray(entry.tools)) {
      for (const tool of entry.tools) {
        if (tool && /^(running|pending|in_progress|in-progress|executing|started|queued|streaming)$/i.test(String(tool.state || ''))) {
          out.busy = true;
          out.busyReason = 'orca-tool-running';
        }
      }
    }
  }
  const last = entries.length ? entries[entries.length - 1] : null;
  if (last) {
    out.tailHash = shortHash(JSON.stringify(last));
    if (last.kind === 'error') {
      out.trailingError = String(last.text || 'chat error').trim().slice(0, 240);
    } else if (last.kind === 'message' && last.role === 'user') {
      const lastText = String(last.text || '').trim();
      const knownPrompt = String(ext && ext.lastPromptText || '').trim();
      // Extension truncates lastPromptText to 160 chars; only match a prefix when
      // knownPrompt was actually truncated, or when Orca itself shortened the entry.
      const sameAsObserved = Boolean(knownPrompt) && (
        lastText === knownPrompt ||
        (knownPrompt.length >= 160 && lastText.startsWith(knownPrompt)) ||
        (last.shortened === true && lastText.length > 0 && knownPrompt.startsWith(lastText))
      );
      if (lastText && !sameAsObserved) {
        out.userNewMessage = true;
      }
    }
  }
  return out;
}

function classifyOrcaError(ext, readInspection, loggedErr, errorPatterns) {
  if (!ext || ext.lastStopWasAborted || ext.lastStopReason === 'aborted') return null;
  if (!ext.observedActivity || !(ext.turnSeq > 0)) return null;

  if (ext.lastStopReason === 'error' && ext.lastStopTurnSeq === ext.turnSeq) {
    const msg = ext.lastErrorMessage || 'assistant turn stopped with error';
    return {
      kind: matchErrorKind(msg, errorPatterns) || 'provider_error',
      line: String(msg).slice(0, 200),
      source: 'extension',
    };
  }
  if (readInspection && readInspection.trailingError) {
    return {
      kind: matchErrorKind(readInspection.trailingError, errorPatterns) || 'orca_chat_error',
      line: readInspection.trailingError.slice(0, 200),
      source: 'orca-read',
    };
  }
  if (loggedErr && !loggedErr.isWorker && ext.turnStartedAt > 0 && loggedErr.at >= ext.turnStartedAt - 2000) {
    return {
      kind: matchErrorKind(loggedErr.errorMessage, errorPatterns) || 'logged_provider_error',
      line: String(loggedErr.errorMessage || '').slice(0, 200),
      fromLog: true,
      source: 'omp-log',
    };
  }
  return null;
}

function buildOrcaJudgeText(readResult, ext) {
  const parts = [];
  if (readResult && readResult.ok && Array.isArray(readResult.entries) && readResult.entries.length > 0) {
    for (const entry of readResult.entries.slice(-10)) {
      if (!entry || typeof entry !== 'object') continue;
      // Do not send user prompts or tool error details to the judge; assistant text
      // plus tool names/states is enough to recognize an unfinished response.
      if (entry.kind === 'message' && entry.role === 'assistant') {
        const lines = [];
        if (entry.text) lines.push('assistant: ' + String(entry.text));
        if (Array.isArray(entry.tools)) {
          for (const t of entry.tools) {
            if (t && t.name) lines.push('[tool ' + t.name + (t.state ? ': ' + t.state : '') + ']');
          }
        }
        if (lines.length) parts.push(lines.join('\n'));
      } else if (entry.kind === 'tool' && entry.name) {
        parts.push('[tool ' + String(entry.name) + (entry.state ? ': ' + String(entry.state) : '') + ']');
      }
    }
  }
  if (!parts.length && ext && ext.lastAssistantText) {
    parts.push('assistant: ' + ext.lastAssistantText);
  }
  return parts.join('\n\n').slice(-6000);
}

function orcaStatusLabel(ext, orcaRow, monEntry, readInspection) {
  if (!ext) return '待重启接入';
  if (ext.retrying) return '自动重试中';
  if (ext.compacting) return '压缩上下文';
  if (ext.waitingReason === 'tool_approval' || ext.pendingToolApprovals > 0) return '等待授权';
  if (ext.waitingReason === 'plan_review' || ext.pendingPlanReview) return '等待确认计划';
  if (ext.waitingReason === 'ask' || (readInspection && readInspection.waitingUser)) return '等待回答';
  if (orcaRow && orcaRow.state === 'blocked') return '等待操作';
  if (orcaRow && orcaRow.state === 'waiting') return '等待回答';
  const toolsRunning = Array.isArray(ext.activeTools) && ext.activeTools.length > 0;
  if (ext.inTurn || ext.isIdle === false || toolsRunning || (ext.asyncJobsRunning || 0) > 0 ||
      (orcaRow && orcaRow.state === 'working') || (readInspection && readInspection.busy)) {
    return '运行中';
  }
  if (ext.lastStopWasAborted || ext.lastStopReason === 'aborted') return '已取消';
  if ((ext.lastStopReason === 'error' && ext.lastStopTurnSeq === ext.turnSeq) ||
      (monEntry && monEntry.error) ||
      (readInspection && readInspection.trailingError)) {
    return '报错';
  }
  return '空闲';
}

function findMatchingOrcaRow(orcaListResult, orcaSessionId) {
  if (!orcaListResult || !orcaListResult.ok || !Array.isArray(orcaListResult.agents)) {
    return { status: 'cli-unavailable', row: null };
  }
  const matches = orcaListResult.agents.filter(
    (a) => a && a.kind === 'chat' && a.agent === 'omp' && a.orcaSessionId === orcaSessionId
  );
  if (matches.length === 0) return { status: 'unlisted', row: null };
  if (matches.length > 1) return { status: 'conflict', row: null, count: matches.length };
  return { status: 'ok', row: matches[0] };
}

function checkBusyOrWaiting(ext, orcaRow) {
  if (ext.retrying) return { kind: 'busy', hold: 'auto-retrying', detail: 'omp auto-retry attempt ' + (ext.retryAttempt || 1) };
  if (ext.compacting) return { kind: 'busy', hold: 'compacting', detail: 'omp auto-compaction in progress' };
  if (ext.waitingReason === 'tool_approval' || ext.pendingToolApprovals > 0) {
    return { kind: 'waiting', hold: 'waiting-approval', detail: ext.waitingDetail || 'tool approval pending' };
  }
  if (ext.waitingReason === 'plan_review' || ext.pendingPlanReview) {
    return { kind: 'waiting', hold: 'waiting-plan', detail: ext.waitingDetail || 'plan review pending' };
  }
  if (ext.waitingReason === 'ask') {
    return { kind: 'waiting', hold: 'waiting-question', detail: ext.waitingDetail || 'waiting for user answer' };
  }
  if (orcaRow && orcaRow.state === 'blocked') {
    return { kind: 'waiting', hold: 'waiting-approval', detail: 'orca reports chat blocked on user' };
  }
  if (orcaRow && orcaRow.state === 'waiting') {
    return { kind: 'waiting', hold: 'waiting-question', detail: 'orca reports chat waiting for user' };
  }
  if (Array.isArray(ext.activeTools) && ext.activeTools.length > 0) {
    return { kind: 'busy', hold: 'tools-running', detail: 'active tool: ' + ext.activeTools.map((t) => t.name).join(', ') };
  }
  if ((ext.asyncJobsRunning || 0) > 0) {
    return { kind: 'busy', hold: 'subagents-running', detail: ext.asyncJobsRunning + ' background async job(s)' };
  }
  if (ext.inTurn || ext.isIdle === false || (orcaRow && orcaRow.state === 'working')) {
    return { kind: 'busy', hold: 'running', detail: ext.inTurn ? 'extension reports turn in flight' : 'orca/omp reports working' };
  }
  return null;
}

/**
 * Evaluate one Orca structured OMP session (`omp acp`).
 * Every early return is a conservative hold; only the bottom can call `agent send`.
 */
async function evaluateOrcaSession(session, deps) {
  const {
    cfg,
    getState,
    noteHold,
    clearHold,
    sendsInWindow,
    judge,
    networkReady,
    lastLoggedTurnError,
    log,
    errorPatterns,
    orcaList,
    duplicateOrcaIds,
    cli,
    readStateFn,
    nowFn,
  } = deps;

  const pid = session.pid;
  const st = getState(pid);
  const now = nowFn ? nowFn() : Date.now();
  const cliPath = resolveOrcaCliPath(cfg);
  const readState = readStateFn || ((p, started) => readRuntimeState(p, started, {
    staleMs: Number(cfg.orcaStateStaleMs) > 0 ? Number(cfg.orcaStateStaleMs) : DEFAULT_STATE_STALE_MS,
    now: nowFn ? nowFn() : Date.now(),
  }));

  const entry = {
    source: 'orca',
    pid,
    startedAt: session.startedAt,
    CreationDate: session.CreationDate,
    orcaSessionId: null,
    ompSessionId: null,
    cwd: null,
    model: null,
    contextPct: null,
    title: null,
    busy: null,
    hold: null,
    sentCount: st.sentCount,
    sentInWindow: sendsInWindow(st),
    stableForMs: 0,
    verdict: null,
    proven: st.proven,
    provenBy: st.provenBy,
    receipt: st.pendingReceipt ? {
      requestId: st.pendingReceipt.requestId,
      delivery: st.pendingReceipt.delivery,
      status: st.pendingReceipt.lastStatus || 'pending',
    } : null,
  };

  // Gate 0a: Extension structured state must exist and be fresh.
  const extRes = readState(pid, session.startedAt);
  if (!extRes.ok) {
    const code = extRes.missing ? 'orca-no-extension' : 'orca-state-unreadable';
    noteHold(st, pid, code, extRes.missing ? 'acp session has no runtime-state file (restart chat to attach extension)' : extRes.error);
    entry.hold = code;
    return entry;
  }
  const ext = extRes.data;
  entry.orcaSessionId = ext.orcaSessionId || null;
  entry.ompSessionId = ext.ompSessionId || null;
  entry.cwd = ext.cwd || null;
  entry.model = ext.model || null;
  entry.contextPct = ext.contextPct != null ? ext.contextPct : null;
  entry.title = ext.title || null;

  if (!extRes.fresh) {
    noteHold(st, pid, 'orca-state-stale', 'extension heartbeat ' + Math.round(extRes.ageMs / 1000) + 's old');
    entry.hold = 'orca-state-stale';
    return entry;
  }

  // Gate 0b: Strict Orca chat identity check (never fall back to OMP sessionId/cwd/title).
  if (!isValidOrcaSessionId(ext.orcaSessionId)) {
    noteHold(st, pid, 'orca-identity-conflict', 'missing or invalid ORCA_AGENT_SESSION_ID');
    entry.hold = 'orca-identity-conflict';
    return entry;
  }
  if (duplicateOrcaIds && duplicateOrcaIds.has(ext.orcaSessionId)) {
    noteHold(st, pid, 'orca-identity-conflict', 'multiple live PIDs claim orcaSessionId ' + ext.orcaSessionId);
    entry.hold = 'orca-identity-conflict';
    return entry;
  }

  const orcaMatch = findMatchingOrcaRow(orcaList, ext.orcaSessionId);
  if (orcaMatch.status === 'conflict') {
    noteHold(st, pid, 'orca-identity-conflict', 'orca agent list returned ' + orcaMatch.count + ' rows for ' + ext.orcaSessionId);
    entry.hold = 'orca-identity-conflict';
    return entry;
  }
  const orcaRow = orcaMatch.row;
  if (orcaRow && !entry.title && orcaRow.title) entry.title = orcaRow.title;

  // Gate 0c: Verify any in-flight or unconfirmed rescue receipt before considering new sends.
  if (st.pendingReceipt) {
    const rec = st.pendingReceipt;
    if (rec.orcaSessionId !== ext.orcaSessionId) {
      st.pendingReceipt = null;
    } else if (!rec.requestId) {
      // Previous `agent send` timed out without returning a requestId. Never resend
      // blindly while the session stays on the same turn and fingerprint.
      const guardNow = checkBusyOrWaiting(ext, orcaRow);
      const fpNow = buildOrcaFingerprint(ext, orcaRow);
      if ((guardNow && guardNow.kind === 'busy') || ext.turnSeq !== rec.turnSeq ||
          (rec.fingerprint && fpNow !== rec.fingerprint)) {
        st.pendingReceipt = null;
      } else {
        entry.hold = 'send-outcome-unknown';
        entry.receipt = { requestId: null, delivery: 'unknown', status: 'outcome-unknown' };
        noteHold(st, pid, 'send-outcome-unknown', 'previous agent send outcome unknown; holding without resend');
        return entry;
      }
    } else if (cli && typeof cli.wait === 'function') {
      const waited = await cli.wait(cliPath, rec.requestId, 1);
      if (waited.ok) {
        rec.lastStatus = waited.status;
        rec.lastCheckedAt = now;
        if (waited.status === 'done') {
          log('pid ' + pid + ' [orca] rescue receipt ' + rec.requestId + ' done outcome=' + waited.outcome +
            (waited.turn ? ' turn=' + waited.turn : ''));
          if (waited.outcome === 'success') {
            st.sentCount = 0;
            st.busySinceLastSend = true;
          }
          st.pendingReceipt = null;
          entry.receipt = { requestId: rec.requestId, delivery: rec.delivery, status: 'done:' + (waited.outcome || 'unknown') };
        } else if (waited.status === 'timed_out') {
          // Check blockedOn BEFORE stage: Orca returns `{ stage: 'turn_running', blockedOn }`
          // when the turn is paused waiting for user approval or question input.
          if (waited.blockedOn) {
            entry.busy = false;
            entry.hold = waited.blockedOn === 'permission' ? 'waiting-approval' : 'waiting-question';
            entry.receipt = { requestId: rec.requestId, delivery: rec.delivery, status: 'blocked:' + waited.blockedOn };
            noteHold(st, pid, entry.hold, 'receipt ' + rec.requestId + ' blocked on ' + waited.blockedOn);
            return entry;
          }
          if (waited.stage === 'turn_running' || waited.stage === 'running') {
            st.sentCount = 0;
            st.busySinceLastSend = true;
            entry.busy = true;
            entry.hold = 'rescue-running';
            entry.receipt = { requestId: rec.requestId, delivery: rec.delivery, status: 'turn_running' };
            noteHold(st, pid, 'rescue-running', 'receipt ' + rec.requestId + ' turn is running');
            return entry;
          }
          const age = now - rec.sentAt;
          if (age < (Number(cfg.orcaReceiptStaleMs) || DEFAULT_RECEIPT_STALE_MS)) {
            entry.hold = 'rescue-queued';
            entry.receipt = { requestId: rec.requestId, delivery: rec.delivery, status: waited.stage || 'queued' };
            noteHold(st, pid, 'rescue-queued', 'receipt ' + rec.requestId + ' stage=' + (waited.stage || 'queued'));
            return entry;
          }
          log('pid ' + pid + ' [orca] rescue receipt ' + rec.requestId + ' stayed ' + (waited.stage || 'queued') +
            ' for ' + Math.round(age / 1000) + 's, clearing tracker');
          st.pendingReceipt = null;
        } else {
          // refused / fenced / unproven
          log('pid ' + pid + ' [orca] rescue receipt ' + rec.requestId + ' ended status=' + waited.status +
            ' reason=' + (waited.reason || '') + (waited.message ? ' msg=' + waited.message : ''));
          st.pendingReceipt = null;
          entry.receipt = { requestId: rec.requestId, delivery: rec.delivery, status: waited.status };
        }
      } else if (now - rec.sentAt < (Number(cfg.orcaReceiptStaleMs) || DEFAULT_RECEIPT_STALE_MS)) {
        entry.hold = 'rescue-verifying';
        noteHold(st, pid, 'rescue-verifying', 'waiting to verify receipt ' + rec.requestId + ': ' + waited.error);
        return entry;
      } else {
        st.pendingReceipt = null;
      }
    }
  }

  // Gate 1 & 2: Running / auto-retrying / compacting / tools / subagents / waiting on user.
  const activeGuard = checkBusyOrWaiting(ext, orcaRow);
  if (activeGuard) {
    if (activeGuard.kind === 'busy') {
      st.lastBusyAt = now;
      if (!st.proven) { st.proven = true; st.provenBy = 'saw-orca-running'; }
      st.sentCount = 0;
      st.busySinceLastSend = true;
      st.judgeVerdict = null;
      st.judgedFingerprint = null;
      entry.busy = true;
    } else {
      st.sentCount = 0;
      entry.busy = false;
    }
    const fpNow = buildOrcaFingerprint(ext, orcaRow);
    if (fpNow !== st.fingerprint) { st.fingerprint = fpNow; st.fingerprintAt = now; }
    noteHold(st, pid, activeGuard.hold, activeGuard.detail);
    entry.hold = activeGuard.hold;
    return entry;
  }
  entry.busy = false;

  // Gate 3: Queued input / pending messages inside OMP.
  if (ext.hasPendingMessages === true) {
    noteHold(st, pid, 'input-queued', 'omp reports pending queued messages');
    entry.hold = 'input-queued';
    return entry;
  }

  // Gate 4: User explicitly aborted the turn (Stop button in Orca).
  if (ext.lastStopWasAborted || ext.lastStopReason === 'aborted') {
    st.sentCount = 0;
    noteHold(st, pid, 'user-aborted', 'last turn ended with stopReason=aborted');
    entry.hold = 'user-aborted';
    return entry;
  }

  // Gate 5: Structured fingerprint stability.
  const fp = buildOrcaFingerprint(ext, orcaRow);
  if (fp !== st.fingerprint) {
    if (st.fingerprint !== null && !st.proven && ext.observedActivity) {
      st.proven = true;
      st.provenBy = 'orca-state-changed';
    }
    if (st.firstFingerprint === null) st.firstFingerprint = fp;
    st.fingerprint = fp;
    st.fingerprintAt = now;
    if (st.busySinceLastSend) st.sentCount = 0;
    st.judgeVerdict = null;
    st.judgedFingerprint = null;
    noteHold(st, pid, 'state-changing', 'orca session state changed');
    entry.hold = 'state-changing';
    return entry;
  }

  const stableFor = now - (st.fingerprintAt || now);
  entry.stableForMs = stableFor;

  // Gate 6: Provenance guard (blocks cold/resumed history with old errors or old prose).
  if (ext.observedActivity && ext.turnSeq > 0 && !st.proven) {
    st.proven = true;
    st.provenBy = 'extension-observed-turn';
  }
  entry.proven = st.proven;
  entry.provenBy = st.provenBy;

  if (!ext.observedActivity || !(ext.turnSeq > 0)) {
    noteHold(st, pid, 'unproven-session', 'no turn observed in this process yet (cold or resumed chat)');
    entry.hold = 'unproven-session';
    return entry;
  }

  // Gate 7: Hard error evidence (extension stopReason=error, or causal main-provider log error).
  const logged = cfg.logEvidenceEnabled !== false
    ? lastLoggedTurnError(pid, Number(cfg.logEvidenceMaxAgeMs) > 0 ? Number(cfg.logEvidenceMaxAgeMs) : 86400000)
    : null;
  if (logged && logged.isWorker && ext.turnStartedAt > 0 && logged.at >= ext.turnStartedAt - 2000) {
    entry.workerError = String(logged.errorMessage || '').slice(0, 120);
  }
  const rejectedByLog = logged && !logged.isWorker && ext.turnStartedAt > 0 &&
    logged.at >= ext.turnStartedAt && (logged.nonRetryable || isNonRetryableProviderError(logged.errorMessage));
  if (rejectedByLog || (ext.lastStopTurnSeq === ext.turnSeq && ext.lastStopReason === 'error' &&
      isNonRetryableProviderError(ext.lastErrorMessage))) {
    st.screenError = entry.error = 'non_retryable_provider_error';
    if (rejectedByLog) entry.errorFromLog = true;
    entry.hold = 'non-retryable-provider-error';
    noteHold(st, pid, entry.hold, 'request rejected; automatic retry skipped');
    return entry;
  }
  let err = classifyOrcaError(ext, null, logged, errorPatterns);
  if (err && err.fromLog) entry.errorFromLog = true;
  st.screenError = err ? err.kind : null;
  entry.error = err ? err.kind : null;

  const hotWindowMs = Number(cfg.hotWindowMs) > 0 ? Number(cfg.hotWindowMs) : 600000;
  const hotStableMs = Number(cfg.hotStableMs) > 0 ? Number(cfg.hotStableMs) : 10000;
  const idleErrorMs = Number(cfg.idleErrorMs) > 0 ? Number(cfg.idleErrorMs) : 4000;
  const screenStableMs = Number(cfg.screenStableMs) > 0 ? Number(cfg.screenStableMs) : 25000;

  if (err) st.hotUntil = now + hotWindowMs;

  // Gate 8: Settle timer.
  const needStable = err ? idleErrorMs : (st.hotUntil && now < st.hotUntil ? hotStableMs : screenStableMs);
  if (stableFor < needStable) {
    noteHold(st, pid, 'settling', 'stable ' + Math.round(stableFor / 1000) + 's / ' + Math.round(needStable / 1000) + 's');
    entry.hold = 'settling';
    return entry;
  }

  // Gate 9: Independent Orca auto-rescue toggle (checked after status/error so UI shows real state).
  if (cfg.orcaRescueEnabled !== true) {
    noteHold(st, pid, 'orca-rescue-disabled', 'Orca auto-rescue is turned off (observe-only)');
    entry.hold = 'orca-rescue-disabled';
    return entry;
  }

  // Gate 10: Rate limits & cooldown.
  const maxConsecutive = Number(cfg.maxConsecutive) > 0 ? Number(cfg.maxConsecutive) : 3;
  const maxSendsPerWindow = Number(cfg.maxSendsPerWindow) > 0 ? Number(cfg.maxSendsPerWindow) : 12;
  const minSendGapMs = Number(cfg.minSendGapMs) > 0 ? Number(cfg.minSendGapMs) : 3000;
  const cooldownMs = Number(cfg.cooldownMs) > 0 ? Number(cfg.cooldownMs) : 20000;

  if (st.sentCount >= maxConsecutive) {
    noteHold(st, pid, 'max-consecutive', st.sentCount + ' sends on this same turn state');
    entry.hold = 'max-consecutive';
    return entry;
  }
  const inWindow = sendsInWindow(st);
  entry.sentInWindow = inWindow;
  if (inWindow >= maxSendsPerWindow) {
    noteHold(st, pid, 'window-limit', inWindow + '/' + maxSendsPerWindow + ' this hour');
    entry.hold = 'window-limit';
    return entry;
  }
  const gapNeeded = st.sentCount === 0 ? minSendGapMs : cooldownMs;
  const sinceSend = now - (st.lastSentAt || 0);
  if (st.lastSentAt && sinceSend < gapNeeded) {
    noteHold(st, pid, 'cooldown', Math.round((gapNeeded - sinceSend) / 1000) + 's left');
    entry.hold = 'cooldown';
    return entry;
  }

  // Gate 11: Official Orca CLI host confirmation (`agent list` + `agent read`).
  if (orcaMatch.status === 'cli-unavailable') {
    noteHold(st, pid, 'orca-cli-unavailable', orcaList && orcaList.error ? orcaList.error : 'orca agent list unavailable');
    entry.hold = 'orca-cli-unavailable';
    return entry;
  }
  if (orcaMatch.status === 'conflict') {
    noteHold(st, pid, 'orca-identity-conflict', 'orca agent list returned ' + orcaMatch.count + ' rows for ' + ext.orcaSessionId);
    entry.hold = 'orca-identity-conflict';
    return entry;
  }
  if (orcaMatch.status === 'unlisted' || !orcaRow) {
    noteHold(st, pid, 'orca-session-unlisted', 'orca session ' + ext.orcaSessionId + ' is not currently open');
    entry.hold = 'orca-session-unlisted';
    return entry;
  }
  if (orcaRow.state !== 'done') {
    noteHold(st, pid, 'orca-not-done', 'orca reports state=' + orcaRow.state);
    entry.hold = 'orca-not-done';
    return entry;
  }

  const readRes = await cli.read(cliPath, ext.orcaSessionId, 12);
  if (!readRes.ok) {
    noteHold(st, pid, 'orca-read-failed', readRes.error || 'orca agent read failed');
    entry.hold = 'orca-read-failed';
    return entry;
  }
  const readInfo = inspectReadEntries(readRes, ext, cfg.message || 'continue');
  if (readInfo.busy) {
    st.sentCount = 0;
    st.busySinceLastSend = true;
    entry.busy = true;
    noteHold(st, pid, 'running', readInfo.busyReason);
    entry.hold = 'running';
    return entry;
  }
  if (readInfo.waitingUser) {
    st.sentCount = 0;
    noteHold(st, pid, readInfo.waitingReason || 'waiting-user', readInfo.waitingDetail || 'pending prompt in chat');
    entry.hold = readInfo.waitingReason || 'waiting-user';
    return entry;
  }
  if (readInfo.userNewMessage) {
    st.sentCount = 0;
    noteHold(st, pid, 'user-new-message', 'newer user message detected in Orca chat history');
    entry.hold = 'user-new-message';
    return entry;
  }

  if (isNonRetryableProviderError(readInfo.trailingError)) {
    st.screenError = entry.error = 'non_retryable_provider_error';
    entry.hold = 'non-retryable-provider-error';
    noteHold(st, pid, entry.hold, 'request rejected in chat; automatic retry skipped');
    return entry;
  }

  if (!err && readInfo.trailingError) {
    err = classifyOrcaError(ext, readInfo, null, errorPatterns);
    if (err) {
      st.screenError = err.kind;
      entry.error = err.kind;
      st.hotUntil = now + hotWindowMs;
    }
  }

  // Gate 12: Decide — hard error goes through, ambiguous goes through existing AI judge.
  let reason;
  if (err) {
    reason = 'error:' + err.kind;
    entry.verdict = reason;
  } else if (cfg.judgeEnabled === false) {
    noteHold(st, pid, 'judge-disabled', 'no error evidence and judge is off');
    entry.hold = 'judge-disabled';
    return entry;
  } else {
    const judgeMaxFailures = Number(cfg.judgeMaxFailures) > 0 ? Number(cfg.judgeMaxFailures) : 3;
    const judgeCooldownMs = Number(cfg.judgeCooldownMs) > 0 ? Number(cfg.judgeCooldownMs) : 300000;
    if (st.judgeFailures >= judgeMaxFailures) {
      const curNow = nowFn ? nowFn() : Date.now();
      const restMs = judgeCooldownMs - (curNow - (st.judgeGaveUpAt || 0));
      if (restMs > 0) {
        noteHold(st, pid, 'judge-unavailable',
          st.judgeFailures + ' consecutive failures, retrying in ' + Math.round(restMs / 1000) + 's');
        entry.hold = 'judge-unavailable';
        return entry;
      }
      st.judgeFailures = 0;
      st.judgeGaveUpAt = 0;
    }
    let verdict = (st.judgedFingerprint === fp) ? st.judgeVerdict : null;
    if (verdict === null) {
      const transcript = buildOrcaJudgeText(readRes, ext);
      if (!transcript) {
        noteHold(st, pid, 'orca-empty-transcript', 'no transcript text available for judge');
        entry.hold = 'orca-empty-transcript';
        return entry;
      }
      const j = await judge(transcript, session);
      if (!j.ok) {
        st.judgeFailures += 1;
        if (st.judgeFailures >= judgeMaxFailures) st.judgeGaveUpAt = nowFn ? nowFn() : Date.now();
        noteHold(st, pid, 'judge-failed', j.tried.join(' | ').slice(0, 200));
        entry.hold = 'judge-failed';
        return entry;
      }
      st.judgeFailures = 0;
      st.judgeGaveUpAt = 0;
      verdict = j.cutoff;
      st.judgeVerdict = verdict;
      st.judgedFingerprint = fp;
      log('pid ' + pid + ' [orca] judge ' + j.judge + ' -> cutoff=' + verdict);
    }
    if (!verdict) {
      noteHold(st, pid, 'judged-complete', 'judge says the Orca turn ended on purpose');
      entry.hold = 'judged-complete';
      entry.verdict = 'complete';
      return entry;
    }
    reason = 'judge:cutoff';
    entry.verdict = reason;
  }

  // Gate 13: Network gate.
  const net = networkReady();
  if (!net.ok) {
    noteHold(st, pid, 'offline', net.detail.slice(0, 160));
    entry.hold = 'offline';
    return entry;
  }

  // Gate 14: Pre-send safety recheck against both extension state and Orca host (`show` + `read`).
  // Protects against desktop/mobile user typing or session resuming while judge ran.
  const ext2Res = readState(pid, session.startedAt);
  if (!ext2Res.ok || !ext2Res.fresh || ext2Res.data.orcaSessionId !== ext.orcaSessionId) {
    noteHold(st, pid, 'recheck-unreadable', 'extension state changed or stale during evaluation');
    entry.hold = 'recheck-unreadable';
    return entry;
  }
  const ext2 = ext2Res.data;
  const active2 = checkBusyOrWaiting(ext2, null);
  if (active2) {
    if (active2.kind === 'busy') { st.sentCount = 0; st.busySinceLastSend = true; }
    noteHold(st, pid, active2.kind === 'busy' ? 'became-busy' : active2.hold, active2.detail);
    entry.hold = active2.kind === 'busy' ? 'became-busy' : active2.hold;
    return entry;
  }
  if (ext2.hasPendingMessages === true) {
    noteHold(st, pid, 'input-queued', 'pending message queued during evaluation');
    entry.hold = 'input-queued';
    return entry;
  }
  if (ext2.lastStopWasAborted || ext2.lastStopReason === 'aborted') {
    st.sentCount = 0;
    noteHold(st, pid, 'user-aborted', 'aborted during evaluation');
    entry.hold = 'user-aborted';
    return entry;
  }
  if (ext2.turnSeq !== ext.turnSeq || ext2.lastStopAt !== ext.lastStopAt ||
      ext2.orcaSpawnToken !== ext.orcaSpawnToken || ext2.ompSessionId !== ext.ompSessionId ||
      buildOrcaFingerprint(ext2, orcaRow) !== fp) {
    st.fingerprint = buildOrcaFingerprint(ext2, orcaRow);
    st.fingerprintAt = nowFn ? nowFn() : Date.now();
    noteHold(st, pid, 'state-changing', 'turn advanced during evaluation');
    entry.hold = 'state-changing';
    return entry;
  }

  const showRes = await cli.show(cliPath, ext.orcaSessionId);
  if (!showRes.ok) {
    noteHold(st, pid, 'recheck-unreadable', 'orca agent show failed: ' + showRes.error);
    entry.hold = 'recheck-unreadable';
    return entry;
  }
  if (showRes.orcaSessionId !== ext.orcaSessionId || showRes.kind !== 'chat' || showRes.places.length !== 1) {
    noteHold(st, pid, 'orca-identity-conflict', 'orca agent show returned kind=' + showRes.kind + ' places=' + showRes.places.length);
    entry.hold = 'orca-identity-conflict';
    return entry;
  }
  const livePlace = showRes.places[0];
  if (livePlace.state !== 'done') {
    const holdCode = livePlace.state === 'working' ? 'became-busy'
      : (livePlace.state === 'blocked' ? 'waiting-approval' : 'waiting-question');
    if (livePlace.state === 'working') { st.sentCount = 0; st.busySinceLastSend = true; }
    noteHold(st, pid, holdCode, 'orca state changed to ' + livePlace.state + ' before send');
    entry.hold = holdCode;
    return entry;
  }

  const read2Res = await cli.read(cliPath, ext.orcaSessionId, 12);
  if (!read2Res.ok) {
    noteHold(st, pid, 'recheck-unreadable', 'orca agent read recheck failed: ' + read2Res.error);
    entry.hold = 'recheck-unreadable';
    return entry;
  }
  const readInfo2 = inspectReadEntries(read2Res, ext2, cfg.message || 'continue');
  if (readInfo2.busy || readInfo2.waitingUser || readInfo2.userNewMessage ||
      readInfo2.entryCount !== readInfo.entryCount || readInfo2.tailHash !== readInfo.tailHash) {
    const holdCode = readInfo2.busy ? 'became-busy'
      : readInfo2.waitingUser ? (readInfo2.waitingReason || 'waiting-user')
      : readInfo2.userNewMessage ? 'user-new-message'
      : 'state-changing';
    noteHold(st, pid, holdCode, 'chat history changed during evaluation');
    entry.hold = holdCode;
    return entry;
  }

  // Gate 15: Send via official `orca agent send`.
  const msgText = cfg.message || 'continue';
  const sendNow = nowFn ? nowFn() : Date.now();
  let sent;
  if (cfg.dryRun) {
    sent = {
      ok: true,
      dryRun: true,
      receipt: {
        requestId: 'dry-run-' + sendNow,
        delivery: 'admitted_submitted',
        orcaSessionId: ext.orcaSessionId,
      },
    };
  } else {
    sent = await cli.send(cliPath, ext.orcaSessionId, msgText);
  }
  if (!sent.ok) {
    const unknownOutcome = sent.code === 'runtime_timeout' ||
      sent.code === 'runtime_unavailable' ||
      sent.code === 'operation_unknown' ||
      sent.code === 'cli_timeout';
    if (unknownOutcome) {
      const unknownReqId = sent.data && (sent.data.orchestrationRequestId || sent.data.requestId)
        ? String(sent.data.orchestrationRequestId || sent.data.requestId)
        : null;
      st.sentCount += 1;
      st.lastSentAt = sendNow;
      st.sendTimes.push(sendNow);
      st.busySinceLastSend = false;
      st.pendingReceipt = {
        requestId: unknownReqId,
        delivery: 'unknown',
        orcaSessionId: ext.orcaSessionId,
        sentAt: sendNow,
        turnSeq: ext.turnSeq,
        fingerprint: fp,
        lastStatus: 'unknown',
        unconfirmedSend: true,
      };
      entry.sentCount = st.sentCount;
      entry.sentInWindow = sendsInWindow(st);
      entry.receipt = {
        requestId: unknownReqId,
        delivery: 'unknown',
        status: unknownReqId ? 'verifying-unknown' : 'outcome-unknown',
      };
      noteHold(st, pid, 'send-outcome-unknown',
        'agent send outcome unknown (' + sent.code + ')' + (unknownReqId ? ' requestId=' + unknownReqId : ''));
      log('pid ' + pid + ' [orca] agent send outcome UNKNOWN (' + sent.code + ')' +
        (unknownReqId ? ' requestId=' + unknownReqId : '') + ': ' + sent.error);
      entry.hold = 'send-outcome-unknown';
      return entry;
    }
    log('pid ' + pid + ' [orca] agent send FAILED (' + reason + '): ' + sent.error);
    entry.hold = 'send-failed: ' + sent.error;
    return entry;
  }


  const sentAt = nowFn ? nowFn() : Date.now();
  st.sentCount += 1;
  st.lastSentAt = sentAt;
  st.sendTimes.push(sentAt);
  st.busySinceLastSend = false;
  if (!sent.dryRun && sent.receipt && sent.receipt.requestId) {
    st.pendingReceipt = {
      requestId: sent.receipt.requestId,
      delivery: sent.receipt.delivery,
      orcaSessionId: ext.orcaSessionId,
      sentAt,
      turnSeq: ext.turnSeq,
      lastStatus: sent.receipt.delivery || 'accepted',
    };
  }

  clearHold(st);
  entry.hold = null;
  entry.sentCount = st.sentCount;
  entry.sentInWindow = sendsInWindow(st);
  entry.receipt = sent.receipt ? {
    requestId: sent.receipt.requestId,
    delivery: sent.receipt.delivery,
    status: sent.dryRun ? 'dry-run' : (sent.receipt.delivery || 'accepted'),
  } : null;
  log('pid ' + pid + ' [orca] sent continue' + (sent.dryRun ? ' (DRY RUN)' : '') +
    ' chat=' + ext.orcaSessionId + ' requestId=' + (sent.receipt ? sent.receipt.requestId : '-') +
    ' delivery=' + (sent.receipt ? sent.receipt.delivery : '-') +
    ' reason=' + reason + ' streak=' + st.sentCount + ' hour=' + entry.sentInWindow +
    (err ? ' evidence="' + err.line.slice(0, 120) + '"' : ''));
  return entry;
}

const defaultCli = {
  list: orcaListChats,
  show: orcaShowChat,
  read: orcaReadChat,
  send: orcaSendChat,
  wait: orcaWaitReceipt,
};

module.exports = {
  DEFAULT_ORCA_CLI,
  ORCA_SESSION_PREFIX,
  getStateDir,
  isAcpCommand,
  isValidOrcaSessionId,
  formatOrcaAddress,
  resolveOrcaCliPath,
  readRuntimeState,
  pruneRuntimeStates,
  parseOrcaCliJson,
  runOrcaCli,
  orcaListChats,
  orcaShowChat,
  orcaReadChat,
  orcaSendChat,
  orcaWaitReceipt,
  buildOrcaFingerprint,
  inspectReadEntries,
  classifyOrcaError,
  buildOrcaJudgeText,
  orcaStatusLabel,
  findMatchingOrcaRow,
  checkBusyOrWaiting,
  evaluateOrcaSession,
  defaultCli,
};
