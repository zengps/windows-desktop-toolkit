#!/usr/bin/env node
/*
 * claude-monitor - conservative auto-continue for Claude Code sessions.
 *
 * Local rules handle only high-confidence recovery cases. A judge is used for
 * unresolved assistant turns, never for normal end_turn responses.
 */
'use strict';

const fs = require('fs');
const os = require('os');
const path = require('path');
const http = require('http');
const https = require('https');
const { spawnSync } = require('child_process');
const { openTracker } = require('./judge-stats');

const APP_DIR = __dirname;
const CFG = JSON.parse(fs.readFileSync(path.join(APP_DIR, 'config.json'), 'utf8'));
const HOME = os.homedir();
const SESS_DIR = path.join(HOME, '.claude', 'sessions');
const PROJ_DIR = path.join(HOME, '.claude', 'projects');
const SEND_SCRIPT = path.join(APP_DIR, 'send-console-input.ps1');
const SCREEN_SCRIPT = path.join(APP_DIR, 'read-console-screen.ps1');
const SCREEN_DUMP = path.join(APP_DIR, '_screen');
const LOG_FILE = path.join(APP_DIR, 'monitor.log');
const LOCK_FILE = path.join(APP_DIR, 'monitor.lock');
const STATUS_FILE = path.join(APP_DIR, 'monitor-status.json');
const transcriptCache = new Map();
const state = new Map();
let networkProbe = { checkedAt: 0, ok: false, detail: 'not checked' };
let judgeTracker = null;

// PowerShell 5.1 emits its messages in the machine ANSI codepage (GBK here),
// so decoding child output as UTF-8 turned real Chinese into mojibake inside
// monitor.log. Capture bytes and decode strict UTF-8 first, then GBK.
const utf8Strict = new TextDecoder('utf-8', { fatal: true });
let gbkDecoder = null;
try { gbkDecoder = new TextDecoder('gbk'); } catch (e) { gbkDecoder = null; }
function decodeConsole(buf) {
  if (buf == null) return '';
  if (typeof buf === 'string') return buf;
  if (!Buffer.isBuffer(buf)) return String(buf);
  if (!buf.length) return '';
  try { return utf8Strict.decode(buf); } catch (e) { /* not utf-8, fall through */ }
  if (gbkDecoder) { try { return gbkDecoder.decode(buf); } catch (e) { /* fall through */ } }
  return buf.toString('latin1');
}

function numberSetting(name, fallback) {
  const value = Number(CFG[name]);
  return Number.isFinite(value) && value > 0 ? value : fallback;
}

// Probe one target with curl. `proxy` may be null for a direct connection.
// Returns { ok, detail }.
//
// A target counts as reachable when curl exits 0 and we got an HTTP status
// back. 2xx/3xx always pass. For a local service (anyAnswerOk, e.g. the
// local judge gateway) an auth rejection such as 401/403 also passes:
// the point of that probe is "is the service answering at all", and /v1/models
// answers 401 without a key. It still proves the box and the gateway are up.
// Only a transport failure (no answer / timeout / refused) is a miss.
function probeOne(curl, url, proxy, timeoutMs, anyAnswerOk = false) {
  const args = [];
  if (proxy) args.push('--proxy', String(proxy));
  else args.push('--noproxy', '*');
  args.push(
    '--connect-timeout', String(Math.max(1, Math.ceil(timeoutMs / 2000))),
    '--max-time', String(Math.max(2, Math.ceil(timeoutMs / 1000))),
    '--silent', '--show-error', '--output', 'NUL', '--write-out', '%{http_code}',
    String(url),
  );
  const result = spawnSync(curl, args, {
    cwd: APP_DIR,
    windowsHide: true,
    timeout: timeoutMs + 2000,
  });
  const statusCode = decodeConsole(result.stdout).trim().match(/\d{3}$/)?.[0] || '';
  const answered = result.status === 0 && /^\d{3}$/.test(statusCode);
  const ok = answered && (/^[23]\d\d$/.test(statusCode) || (anyAnswerOk && /^(401|403)$/.test(statusCode)));
  const error = decodeConsole(result.stderr).trim().split(/\r?\n/).pop();
  return {
    ok,
    detail: ok ? `HTTP ${statusCode}` : (statusCode ? `HTTP ${statusCode}` : (error || result.error?.message || `curl exit ${result.status}`)),
  };
}

// Is this machine online at all?
//
// Sending "continue" while the box is truly offline is pointless (the session
// would just error again), so this gate must stay. But asking only "is Clash
// reachable?" is the wrong question: when Clash is briefly down the box is
// still online, and the old single-probe version then blocked every send
// (false negative -- observed as an endless "network unavailable" log spam).
//
// So try several independent targets and treat ANY success as online:
//   1. the local Magpie judge gateway
//   2. a direct-connect public host, proxy bypassed (raw physical link)
//   3. gstatic via Clash            (the original probe)
// Only when every target fails do we call it offline and hold sends back.
// Targets are configurable via CFG.networkProbeTargets.
function defaultProbeTargets() {
  return [
    { name: 'magpie', url: 'http://127.0.0.1:13425/', proxy: null },
    { name: 'direct', url: 'https://www.baidu.com', proxy: null },
    { name: 'proxy', url: String(CFG.networkCheckUrl || 'https://www.gstatic.com/generate_204'),
      proxy: String(CFG.networkProxy || 'http://127.0.0.1:7897') },
  ];
}
function probeTargets() {
  const configured = CFG.networkProbeTargets;
  if (Array.isArray(configured) && configured.length) {
    return configured.map((target, i) => ({
      name: String(target.name || `target${i + 1}`),
      url: String(target.url || ''),
      proxy: target.proxy ? String(target.proxy) : null,
      // A local service answering 401/403 still proves the box is alive.
      anyAnswerOk: target.localService === true || target.anyAnswerOk === true,
    })).filter((target) => target.url);
  }
  return defaultProbeTargets();
}
function networkReady(force = false) {
  if (CFG.networkCheckEnabled === false) return { ok: true, detail: 'disabled' };
  const now = Date.now();
  const cacheMs = networkProbe.ok
    ? numberSetting('networkSuccessCacheMs', 15000)
    : numberSetting('networkFailureCacheMs', 30000);
  if (!force && networkProbe.checkedAt && now - networkProbe.checkedAt < cacheMs) return networkProbe;

  const curl = process.env.SystemRoot
    ? path.join(process.env.SystemRoot, 'System32', 'curl.exe')
    : 'curl.exe';
  const timeoutMs = numberSetting('networkTimeoutMs', 6000);
  const failures = [];
  for (const target of probeTargets()) {
    const attempt = probeOne(curl, target.url, target.proxy, timeoutMs, target.anyAnswerOk === true);
    if (attempt.ok) {
      networkProbe = { checkedAt: Date.now(), ok: true, detail: `${target.name} ${attempt.detail}` };
      return networkProbe;
    }
    failures.push(`${target.name}:${attempt.detail}`);
  }
  networkProbe = {
    checkedAt: Date.now(),
    ok: false,
    detail: failures.length ? `all probes failed (${failures.join(' | ')})` : 'no probe target configured',
  };
  return networkProbe;
}

function networkAllowsContinue(sessionState, short, force = false) {
  const network = networkReady(force);
  if (network.ok) {
    sessionState.networkLogAt = 0;
    return true;
  }
  const now = Date.now();
  if (now - sessionState.networkLogAt >= numberSetting('networkFailureCacheMs', 30000)) {
    log(`skip continue for ${short}: network unavailable via configured proxy (${network.detail})`);
    sessionState.networkLogAt = now;
  }
  return false;
}

// ---------- logging ----------
function rotateLogIfNeeded() {
  const maxBytes = numberSetting('logMaxBytes', 2 * 1024 * 1024);
  try {
    if (!fs.existsSync(LOG_FILE) || fs.statSync(LOG_FILE).size < maxBytes) return;
    const stamp = new Date().toISOString().replace(/[:.]/g, '-');
    fs.renameSync(LOG_FILE, path.join(APP_DIR, `monitor-${stamp}.log`));
    const oldLogs = fs.readdirSync(APP_DIR)
      .filter((f) => /^monitor-.*\.log$/i.test(f))
      .sort()
      .reverse()
      .slice(5);
    for (const file of oldLogs) fs.unlinkSync(path.join(APP_DIR, file));
  } catch (e) {}
}
function log(msg) {
  const line = `[${new Date().toISOString()}] ${msg}`;
  try { rotateLogIfNeeded(); fs.appendFileSync(LOG_FILE, line + '\n'); } catch (e) {}
  console.log(line);
}

// ---------- observability ----------
// Why this exists: when the judge returns cutoff=false the monitor caches that
// verdict and then silently returns on every later poll. From the outside that
// is indistinguishable from "the monitor is dead" -- you sit there not knowing
// whether a continue is ever coming. noteHold() records the current holding
// reason per session and writeStatus() dumps it to monitor-status.json every
// tick, so `type monitor-status.json` always answers "what is it thinking now".
function noteHold(sessionState, reason, detail) {
  sessionState.holdReason = reason;
  sessionState.holdDetail = detail || '';
  sessionState.holdAt = Date.now();
}

function writeStatus(sessions) {
  const now = Date.now();
  const cooldownMs = numberSetting('cooldownMs', 20000);
  const rows = sessions.map((session) => {
    const sessionState = state.get(session.sessionId) || null;
    const row = {
      session: session.sessionId.slice(0, 8),
      sessionId: session.sessionId,
      startedAt: session.startedAt,
      procStart: session.procStart,
      pid: session.pid,
      cwd: session.cwd || '',
      status: session.status || '',
      source: session.registered === false ? 'transcript-fallback' : 'pid-json',
    };
    if (sessionState) {
      row.hold = sessionState.holdReason || '';
      row.holdDetail = sessionState.holdDetail || '';
      row.sentCount = sessionState.sentCount || 0;
      row.judgeVerdict = sessionState.judgeVerdict;
      row.cooldownLeftMs = sessionState.lastSentAt
        ? Math.max(0, (sessionState.sentCount === 0 ? numberSetting('minSendGapMs', 3000) : cooldownMs) - (now - sessionState.lastSentAt))
        : 0;
      row.nextJudgeInMs = sessionState.nextJudgeAt
        ? Math.max(0, sessionState.nextJudgeAt - now)
        : 0;
      row.judgeFailures = sessionState.judgeFailures || 0;
      row.sentInWindow = ((sessionState.sendTimes || [])
        .filter((at) => (now - at) < numberSetting('sendWindowMs', 3600000))).length;
    }
    return row;
  });
  const payload = {
    updatedAt: new Date().toISOString(),
    monitorPid: process.pid,
    elevated: true,
    config: {
      pollMs: numberSetting('pollMs', 3000),
      pendingUserEnabled: CFG.pendingUserEnabled === true,
      judges: judgeConfigs().map((api) => String(api.name || api.model)),
    },
    network: networkProbe,
    sessions: rows,
  };
  try {
    fs.writeFileSync(STATUS_FILE, JSON.stringify(payload, null, 2));
  } catch (e) {}
}

// ---------- single instance lock ----------
function acquireLock() {
  try {
    if (fs.existsSync(LOCK_FILE)) {
      const old = parseInt(fs.readFileSync(LOCK_FILE, 'utf8').trim(), 10);
      if (Number.isInteger(old) && isMonitorProcess(old)) {
        log(`another monitor already running (pid ${old}); exit`);
        process.exit(0);
      }
    }
    fs.writeFileSync(LOCK_FILE, String(process.pid));
  } catch (e) {}
}
function releaseLock() { try { fs.unlinkSync(LOCK_FILE); } catch (e) {} }

// ---------- process liveness ----------
function isAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try { process.kill(pid, 0); return true; }
  catch (e) { return e.code === 'EPERM'; }
}
function isMonitorProcess(pid) {
  if (!isAlive(pid)) return false;
  if (process.platform !== 'win32') return true;
  const powershell = process.env.SystemRoot
    ? path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
    : 'powershell.exe';
  const query = spawnSync(powershell, ['-NoProfile', '-Command',
    `(Get-CimInstance Win32_Process -Filter 'ProcessId=${pid}').CommandLine`],
  { windowsHide: true, timeout: 5000 });
  return query.status === 0 && decodeConsole(query.stdout).includes(path.join(APP_DIR, 'monitor.js'));
}

// ---------- detection primitives ----------
const BROKEN_TOOLCALL_TAIL_RE =
  /(<\/invoke>|<\/parameter>|<invoke\s+name="[^"\n]*"?\s*>?|<parameter\s+name="[^"\n]*"?[^>\n]*>?)\s*$/;
const RETRYABLE_ERROR_RE = new RegExp([
  'upstream stream disconnected', 'unexpected EOF', 'empty or malformed response',
  'Service temporarily unavailable', 'Upstream request failed', 'Connection error',
  'ECONNRESET', 'ETIMEDOUT', 'socket hang up', 'fetch failed', 'network error',
  'overloaded', 'rate.?limit', 'temporarily unavailable', 'gateway timeout',
  'ValidationException[\\s\\S]{0,240}thinking[\\s\\S]{0,80}Field required',
  'Bedrock Runtime[\\s\\S]{0,240}thinking[\\s\\S]{0,80}Field required',
].join('|'), 'i');
const TERMINAL_ERROR_RE = new RegExp([
  'invalid API key', 'invalid key', 'unauthorized', 'forbidden', 'insufficient',
  'credit balance', 'quota exceeded', 'model.*not found', 'model.*unavailable',
  'Please run /login', 'authentication', '\\b401\\b', '\\b403\\b',
].join('|'), 'i');
const TERMINAL_STATUS_SCAFFOLD_RE = new RegExp([
  'The user is watching their terminal[\\s\\S]{0,600}(?:update to be shown|status update)',
  'Please write a very short[\\s\\S]{0,300}status update[\\s\\S]{0,300}terminal',
  'Since this will be programatically read[\\s\\S]{0,300}(?:update to be shown|status update)',
].join('|'), 'i');
const SECRET_RE = [
  /\bsk-[A-Za-z0-9_-]{12,}\b/g,
  /\b(?:Bearer\s+)[A-Za-z0-9._-]{16,}\b/gi,
  /\b(?:api[_-]?key|token|password|secret)\s*[:=]\s*[^\s"']+/gi,
  /\bCLAUDE_CODE_OAUTH_TOKEN\s*=\s*[^\s"']+/gi,
];

function textBlocks(record) {
  const content = record && record.message && record.message.content;
  return Array.isArray(content) ? content : [];
}
function lastTextBlock(record) {
  const blocks = textBlocks(record);
  for (let i = blocks.length - 1; i >= 0; i--) {
    if (blocks[i] && blocks[i].type === 'text' && typeof blocks[i].text === 'string') return blocks[i].text;
  }
  return '';
}
function firstTextBlock(record) {
  const block = textBlocks(record).find((item) => item && item.type === 'text' && typeof item.text === 'string');
  return block ? block.text : '';
}
function stopReason(record) {
  return (record && record.message && record.message.stop_reason) || '';
}
function recordKey(record) {
  if (!record) return '';
  return String(record.uuid || (record.message && record.message.id) || record.timestamp || record.created_at || '');
}
function isApiErrorRecord(record) {
  if (!record || record.type !== 'assistant') return false;
  return record.isApiErrorMessage === true || /^\s*API Error:/i.test(firstTextBlock(record));
}
function apiErrorKind(record) {
  if (!isApiErrorRecord(record)) return '';
  const text = firstTextBlock(record);
  if (TERMINAL_ERROR_RE.test(text)) return 'terminal';
  if (RETRYABLE_ERROR_RE.test(text)) return 'retryable';
  return 'unknown';
}
function looksLikeBrokenToolCall(text) {
  const value = String(text || '').trimEnd();
  return value ? BROKEN_TOOLCALL_TAIL_RE.test(value) : false;
}
function hasEmbeddedToolResult(record) {
  return /(?:^|\n)\s*user Tool results:\s*(?:\n|$)/i.test(lastTextBlock(record));
}
function looksLikeUnfinishedAction(record) {
  const text = lastTextBlock(record).trim();
  if (!text) return false;
  const tail = text.slice(-500);
  const action = '(?:查|找|打开|运行|执行|修改|修复|创建|启动|检查|确认|测试|读取|查看|处理|安装|配置|登录|提交|更新|搜索|调用|分析|进入|写|做)';
  const chineseIntent = new RegExp(
    '(?:^|[。！？.!?\\n])\\s*(?:'
      + '我(?:现在|接下来)?\\s*(?:会|将|先|再|马上|直接|继续|来|去|开始|准备)'
      + '|(?:现在|接下来|然后|下一步)\\s*(?:我\\s*)?(?:会|将|先|再|马上|直接|继续|开始|准备)?'
      + '|(?:先|再|马上|直接|继续|开始|准备)'
      + ')\\s*(?:去|来)?\\s*' + action,
    'i');
  const englishIntent = /(?:^|[.!?\n])\s*(?:I(?:'ll| will| am going to)|Next I(?:'ll| will)|Let me)\s+(?:check|find|open|run|execute|edit|fix|create|start|verify|test|read|inspect|install|configure|update|search|call|analyze|write|do)\b/i;
  const finalParagraph = tail.split(/\n+/).map((line) => line.trim()).filter(Boolean).pop() || '';
  const finalSentence = finalParagraph.split(/[。！？.!?]+/).map((part) => part.trim()).filter(Boolean).pop() || finalParagraph;
  const imperativeTail = new RegExp(
    '^(?:用|先|再|然后|接着|继续|开始|马上|直接)?\\s*'
      + '(?:截图|)' + action + '[^。！？.!?\\n]{0,100}(?:。|！|!|$)',
    'i');
  const completionSignal = /(?:已(?:经)?(?:完成|成功|结束|通过|生效|恢复|解决)|完成|成功|结束|通过|正常|好了|完毕)/i;
  return chineseIntent.test(tail)
    || englishIntent.test(tail)
    || (imperativeTail.test(finalSentence) && !completionSignal.test(finalSentence));
}
function isNormalCompletion(record) {
  return stopReason(record) === 'end_turn'
    && !isApiErrorRecord(record)
    && !looksLikeBrokenToolCall(lastTextBlock(record))
    && !looksLikeUnfinishedAction(record);
}
function looksLikeUserWait(record) {
  const text = lastTextBlock(record).trim();
  if (!text) return false;
  return /[?？]\s*$/.test(text)
    || /(let me know|tell me|your call|please confirm|请选择|请确认|告诉我|等你|需要你)/i.test(text);
}
function isToolResultUser(record) {
  if (!record || record.type !== 'user') return false;
  return textBlocks(record).some((block) => block && block.type === 'tool_result');
}
// Claude Code queues typed input while it is working and journals every change
// as a queue-operation record (operation = enqueue | dequeue | remove). A
// positive enqueue balance is the most direct busy signal there is: it is
// Claude Code itself saying "I am mid-turn, so I parked your text".
// 2026-08-04: 25 of 30 continues sent to one session were enqueued exactly like
// this, and one batch of three was later submitted together and interrupted a
// live Bash call. Never stack another continue on top of a queued one.
// Bounded by queueStaleMs so a leaked enqueue cannot mute rescue forever, and
// clamped at zero because the tail window can start after an enqueue.
function pendingQueuedInput(records) {
  let balance = 0;
  let newestAt = 0;
  for (const record of records) {
    if (!record || record.type !== 'queue-operation') continue;
    const operation = String(record.operation || '');
    if (operation === 'enqueue') balance++;
    // Clamp at every step, not just at the end: the tail window can begin in
    // the middle of a batch and show a remove whose enqueue scrolled out, which
    // would otherwise drive the balance negative and swallow the enqueues that
    // came after it.
    else if (operation === 'dequeue' || operation === 'remove') balance = Math.max(0, balance - 1);
    const at = Date.parse(record.timestamp || '');
    if (Number.isFinite(at) && at > newestAt) newestAt = at;
  }
  if (balance <= 0) return 0;
  if (newestAt && (Date.now() - newestAt) > numberSetting('queueStaleMs', 600000)) return 0;
  return balance;
}
// A tool_use with no matching tool_result anywhere after it. Two completely
// different situations share this exact shape: the turn was cut off after the
// tool call, or the tool is STILL RUNNING and has not written its result yet.
// A registered session settles it with Claude Code's own status field; a
// transcript-only session cannot, which is why localDecision refuses to guess.
// Main chain only: a subagent's pairs live on isSidechain records.
function hasDanglingToolUse(records) {
  const pending = new Set();
  for (const record of records) {
    if (!record || record.isSidechain === true) continue;
    if (record.type === 'assistant') {
      for (const block of textBlocks(record)) {
        if (block && block.type === 'tool_use' && block.id) pending.add(block.id);
      }
    } else if (record.type === 'user') {
      for (const block of textBlocks(record)) {
        if (block && block.type === 'tool_result' && block.tool_use_id) pending.delete(block.tool_use_id);
      }
    }
  }
  return pending.size > 0;
}
function hasTerminalStatusInterruption(records) {
  let lastHumanUser = -1;
  for (let i = 0; i < records.length; i++) {
    if (records[i].type === 'user' && !isToolResultUser(records[i])) lastHumanUser = i;
  }
  const turn = records.slice(Math.max(0, lastHumanUser));
  const scaffoldIndex = turn.findIndex((record) => record.type === 'assistant'
    && TERMINAL_STATUS_SCAFFOLD_RE.test(lastTextBlock(record)));
  if (scaffoldIndex < 0) return false;
  const resumedWithTool = turn.slice(scaffoldIndex + 1).some((record) => record.type === 'assistant'
    && textBlocks(record).some((block) => block && block.type === 'tool_use'));
  return !resumedWithTool && lastMeaningfulRecord(turn)?.type === 'assistant';
}
function redact(text) {
  let value = String(text || '');
  for (const pattern of SECRET_RE) value = value.replace(pattern, '[REDACTED]');
  return value;
}

// ---------- transcript reading ----------
function findTranscript(sessionId) {
  const cached = transcriptCache.get(sessionId);
  if (cached && fs.existsSync(cached)) return cached;
  transcriptCache.delete(sessionId);
  let dirs;
  try { dirs = fs.readdirSync(PROJ_DIR); } catch (e) { return null; }
  for (const dir of dirs) {
    const file = path.join(PROJ_DIR, dir, sessionId + '.jsonl');
    if (fs.existsSync(file)) {
      transcriptCache.set(sessionId, file);
      return file;
    }
  }
  return null;
}
function readTail(file, maxRecords) {
  let stat;
  try { stat = fs.statSync(file); } catch (e) { return []; }
  const bytes = Math.min(stat.size, numberSetting('tailReadBytes', 1024 * 1024));
  let buffer;
  try {
    const fd = fs.openSync(file, 'r');
    buffer = Buffer.alloc(bytes);
    fs.readSync(fd, buffer, 0, bytes, stat.size - bytes);
    fs.closeSync(fd);
  } catch (e) { return []; }
  const lines = buffer.toString('utf8').split(/\r?\n/);
  if (bytes < stat.size) lines.shift();
  const records = [];
  for (const line of lines.slice(-maxRecords)) {
    if (!line.trim()) continue;
    try { records.push(JSON.parse(line)); } catch (e) {}
  }
  return records;
}
function lastMeaningfulRecord(records) {
  for (let i = records.length - 1; i >= 0; i--) {
    if (records[i].type === 'assistant' || records[i].type === 'user') return records[i];
  }
  return null;
}
function lastAssistantRecord(records) {
  for (let i = records.length - 1; i >= 0; i--) {
    if (records[i].type === 'assistant') return records[i];
  }
  return null;
}

// ---------- judge LLM ----------
function buildTailText(records) {
  const parts = [];
  for (const record of records.slice(-8)) {
    if (record.type === 'assistant') {
      const kinds = textBlocks(record).map((block) => block && block.type).filter(Boolean);
      parts.push(`[assistant stop=${stopReason(record) || '?'} blocks=${kinds.join(',')}]\n${redact(lastTextBlock(record).slice(-350))}`);
    } else if (record.type === 'user') {
      const content = record.message && record.message.content;
      if (typeof content === 'string') parts.push(`[user]\n${redact(content.slice(0, 250))}`);
      else parts.push(`[user blocks=${(Array.isArray(content) ? content.map((block) => block && block.type) : []).join(',')}]`);
    }
  }
  return parts.join('\n\n').slice(-4000);
}
function judgeApiKey(api) {
  if (api.apiKeyEnv && process.env[api.apiKeyEnv]) return process.env[api.apiKeyEnv];
  return api.apiKey || '';
}
function judgeConfigs() {
  if (Array.isArray(CFG.judgeApis) && CFG.judgeApis.length) return CFG.judgeApis;
  return CFG.judgeApi ? [CFG.judgeApi] : [];
}
function judgeLLM(tailText, api, mode, identity) {
  const apiKey = judgeApiKey(api);
  if (!api.baseUrl || !apiKey || apiKey === 'PUT-YOUR-KEY-HERE') {
    return Promise.resolve({ ok: false, error: 'judgeApi not configured' });
  }
  const system = mode === 'screen'
    ? 'You are shown the last visible lines of a Claude Code terminal. Decide whether the session is stuck '
      + 'mid-turn and needs an automatic "continue" typed into it. '
      + 'cutoff=true when the last output is a truncated/raw tool call (bare JSON fragments like '
      + '\'--status","description":"..."}\' echoed as plain text), a stream or network failure, an API error that '
      + 'retrying would fix, or an announced next action with nothing after it. '
      + 'cutoff=false when the assistant finished normally, asked the user a question, is waiting for a choice, '
      + 'or the screen shows an idle prompt after a complete answer. '
      + 'Note: a line like "Crunched for 4m 49s" only means the turn ENDED; it does not mean it ended correctly -- '
      + 'judge by what came before it. A "recap:" line is client-side chrome, ignore it. '
      + 'When unsure, use false. Reply only JSON: {"cutoff":true|false,"reason":"up to 12 words"}'
    : 'You judge whether a Claude Code coding session was cut off mid-turn and needs an automatic continue. '
      + 'cutoff=true only for a clearly truncated tool call, stream/network failure, or an unfinished action. '
      + 'cutoff=false for a normal completion or when waiting for the user. When unsure, use false. '
      + 'Do not trust stop_reason=end_turn by itself; some interrupted sessions are incorrectly marked end_turn. '
      + 'If the final assistant text announces an immediate next action such as "I will check", "我直接找", or "截图看", '
      + 'but no following tool call or result exists, classify cutoff=true. '
      + 'Reply only JSON: {"cutoff":true|false,"reason":"up to 12 words"}';
  const body = Object.assign({
    model: api.model || 'gpt-4o-mini',
    messages: [{ role: 'system', content: system }, { role: 'user', content: tailText }],
    max_tokens: Number(api.maxTokens) || 384,
    temperature: 0,
    stream: false,
  }, api.extraBody && typeof api.extraBody === 'object' ? api.extraBody : {});
  const data = JSON.stringify(body);
  let url;
  try { url = new URL(api.baseUrl.replace(/\/$/, '') + '/chat/completions'); }
  catch (e) { return Promise.resolve({ ok: false, error: 'invalid judge baseUrl' }); }
  const transport = url.protocol === 'https:' ? https : http;
  const headers = Object.assign({
    'Content-Type': 'application/json',
    'Authorization': 'Bearer ' + apiKey,
    'Content-Length': Buffer.byteLength(data),
  }, api.headers || {});
  const timeout = Number(api.timeoutMs) || 30000;
  return new Promise((resolve) => {
    let settled = false;
    let deadline = null;
    let tracker = null;
    let token = null;
    const finish = (result) => {
      if (!settled) {
        settled = true;
        if (deadline) clearTimeout(deadline);
        resolve(result);
        if (tracker) tracker.finish(token, result.ok === true);
      }
    };
    const req = transport.request(url, { method: 'POST', headers, timeout }, (res) => {
      let response = '';
      res.setEncoding('utf8');
      res.on('data', (chunk) => { response += chunk; });
      res.on('aborted', () => finish({ ok: false, error: 'response aborted' }));
      res.on('error', (error) => finish({ ok: false, error: error.code || error.message }));
      res.on('end', () => {
        if (res.statusCode < 200 || res.statusCode >= 300) return finish({ ok: false, error: `HTTP ${res.statusCode}` });
        try {
          const parsed = JSON.parse(response);
          const content = parsed.choices && parsed.choices[0] && parsed.choices[0].message && parsed.choices[0].message.content;
          if (!content || !String(content).trim()) return finish({ ok: false, error: 'no content' });
          const match = String(content).match(/\{[\s\S]*\}/);
          const verdict = JSON.parse(match ? match[0] : content);
          return finish({ ok: true, cutoff: verdict.cutoff === true, reason: String(verdict.reason || '').slice(0, 60) });
        } catch (e) { return finish({ ok: false, error: 'invalid judge JSON' }); }
      });
    });
    tracker = judgeTracker || (judgeTracker = openTracker(APP_DIR));
    token = tracker.start(identity, { name: String(api.name || api.model || 'judge'), model: body.model });
    req.on('error', (error) => finish({ ok: false, error: error.code || error.message }));
    req.on('timeout', () => { req.destroy(); finish({ ok: false, error: 'timeout' }); });
    deadline = setTimeout(() => {
      req.destroy();
      finish({ ok: false, error: 'absolute timeout' });
    }, timeout);
    req.write(data);
    req.end();
  });
}
async function judgeWithFailover(tailText, mode, identity) {
  const failures = [];
  for (const api of judgeConfigs()) {
    const name = String(api.name || api.model || 'judge');
    const verdict = await judgeLLM(tailText, api, mode, identity);
    if (verdict.ok) return Object.assign(verdict, { judge: name });
    failures.push(`${name}:${verdict.error}`);
  }
  return { ok: false, error: failures.length ? failures.join(' -> ') : 'no judge configured' };
}

// ---------- delivery ----------
function sendContinue(pid) {
  if (CFG.dryRun) return { ok: true, dryRun: true };
  const powershell = process.env.SystemRoot
    ? path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
    : 'powershell.exe';
  const result = spawnSync(powershell, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', SEND_SCRIPT,
    '-TargetPid', String(pid), '-Text', CFG.message || 'continue'],
  { cwd: APP_DIR, windowsHide: true, timeout: 15000 });
  if (result.error) return { ok: false, error: result.error.message };
  if (result.status !== 0) {
    // PowerShell error text is ANSI/GBK, not UTF-8; decodeConsole keeps it readable in the log.
    const detail = decodeConsole(result.stderr) || decodeConsole(result.stdout) || ('exit ' + result.status);
    return { ok: false, error: detail.trim() };
  }
  return { ok: true };
}

// ---------- console screen: the evidence source that survives a dead transcript
//
// 2026-08-08. A session broke mid-tool_use ("--status","description":"Test
// ledger status output"} printed as raw text, then "Crunched for 4m 49s"). The
// stream died inside the tool_use block, so Claude Code could not assemble a
// valid assistant record and wrote NOTHING to the transcript -- the whole
// 4m49s turn left zero trace on disk. Meanwhile an away_summary recap landed in
// a fresh 582-byte jsonl, which won the orphan-discovery "newest mtime" race,
// so the monitor sat staring at a file holding one system record and bailed at
// the !assistant guard on every poll: no log, no judge, no continue, forever.
//
// Every transcript-based rule is blind to that class of failure by
// construction. The console screen is not: it still shows the truncated JSON,
// and -- far more valuable -- it shows "esc to interrupt", which is Claude
// Code's own running-turn marker. That is a REAL busy/idle signal, the thing
// blind sessions never had (see the blindMode note in config.json: their only
// idle evidence was "transcript quiet for 15s", which a slow curl mimics
// exactly). Screen stability across polls replaces that guess with an
// observation.
//
// Same AttachConsole path send-console-input.ps1 already uses, so it needs the
// same elevation and nothing new. Read-only: CONOUT$ + ReadConsoleOutputCharacter.
function screenEnabled() {
  return CFG.screenReadEnabled !== false;
}
function readConsoleScreen(pid) {
  const powershell = process.env.SystemRoot
    ? path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
    : 'powershell.exe';
  const dump = `${SCREEN_DUMP}-${pid}.txt`;
  const result = spawnSync(powershell, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', SCREEN_SCRIPT,
    '-TargetPid', String(pid), '-OutFile', dump,
    '-Lines', String(numberSetting('screenLines', 60))],
  { cwd: APP_DIR, windowsHide: true, timeout: 15000 });
  if (result.error) return { ok: false, error: result.error.message };
  if (result.status !== 0) {
    const detail = decodeConsole(result.stderr) || decodeConsole(result.stdout) || ('exit ' + result.status);
    return { ok: false, error: detail.trim().replace(/\s+/g, ' ').slice(0, 160) };
  }
  let raw;
  try { raw = fs.readFileSync(dump, 'utf8'); } catch (e) { return { ok: false, error: 'screen dump unreadable' }; }
  try { fs.unlinkSync(dump); } catch (e) {}
  const lines = [];
  let meta = '';
  for (const line of raw.split(/\r?\n/)) {
    if (line.startsWith('[[SCREENMETA]]')) { meta = line.slice(14).trim(); continue; }
    lines.push(line.replace(/\s+$/, ''));
  }
  while (lines.length && !lines[lines.length - 1]) lines.pop();
  return { ok: true, lines, text: lines.join('\n'), meta };
}
// "esc to interrupt" is printed by Claude Code for the whole time a turn is
// running and vanishes the moment it stops. Treat it as absolute: if it is on
// screen the session is working, no matter what the transcript looks like.
const SCREEN_BUSY_RE = /esc to interrupt|to run in background|\besc\b[^\n]{0,24}\binterrupt\b/i;
const SCREEN_QUEUED_RE = /\b\d*\s*(?:message|msg|prompt)s?\s+queued\b|\bqueued\b[^\n]{0,20}\bmessage/i;
// The observed break: a tool_use JSON object streamed halfway, so Claude Code
// gave up parsing and echoed the raw remainder. BROKEN_TOOLCALL_TAIL_RE only
// covers the XML-ish form; these cover the JSON form seen on 2026-08-08.
const SCREEN_TOOL_PARAM_JSON_RE = /","(?:description|command|timeout|file_path|content|old_string|new_string|pattern|prompt|url|path|query|glob|offset|limit|replace_all|notebook_path|cell_id)"\s*:/;
const SCREEN_JSON_TAIL_RE = /"\s*\}\s*$/;
// Turn-finished marker ("Crunched for 4m 49s"). Past tense, unlike the spinner.
const SCREEN_TURN_ENDED_RE = /\b(?:Crunched|Thought|Worked|Pondered|Mulled|Noodled|Cogitated|Ruminated|Deliberated)\s+for\s+\d/i;
const SCREEN_CHROME_RE = /^[\s╭╮╰╯│─┌┐└┘├┤┬┴┼|+=_-]*$/;
const SCREEN_HINT_RE = /\?\s*for shortcuts|for shortcuts|^\s*--\s*(?:INSERT|NORMAL)\s*--\s*$|bypass permissions|auto-accept edits|shift\+tab|ctrl\+[a-z]|^\s*\d+\s*(?:lines?|files?)\s+(?:selected|changed)\s*$/i;

// Drop the input box, hint bars and pure box-drawing rows so the "last thing
// Claude actually printed" is not buried under UI furniture.
function screenContentLines(lines) {
  const out = [];
  for (const raw of lines) {
    const line = String(raw || '');
    const bare = line.replace(/^\s*[│|]\s?/, '').replace(/\s*[│|]\s*$/, '').trim();
    if (!bare) continue;
    if (SCREEN_CHROME_RE.test(line)) continue;
    if (SCREEN_HINT_RE.test(bare)) continue;
    if (/^>\s*$/.test(bare)) continue;
    out.push(bare);
  }
  return out;
}
function screenBusy(text) {
  if (SCREEN_BUSY_RE.test(text)) return 'esc-to-interrupt on screen';
  if (SCREEN_QUEUED_RE.test(text)) return 'input already queued on screen';
  return '';
}
// Hard, local evidence only -- the same bar the transcript rules are held to.
function screenCutoffEvidence(lines) {
  const content = screenContentLines(lines);
  if (!content.length) return '';
  const tail = content.slice(-8);
  for (let i = tail.length - 1; i >= 0; i--) {
    const line = tail[i];
    if (SCREEN_TURN_ENDED_RE.test(line)) continue;
    if (/^※\s*recap:/i.test(line)) continue;
    if (SCREEN_TOOL_PARAM_JSON_RE.test(line)) return 'raw tool-call JSON echoed on screen';
    if (SCREEN_JSON_TAIL_RE.test(line) && /":\s*"/.test(line)) return 'truncated JSON tail on screen';
    if (looksLikeBrokenToolCall(line)) return 'broken tool call on screen';
    break;
  }
  const joined = tail.join('\n');
  if (/API Error:/i.test(joined)) {
    if (TERMINAL_ERROR_RE.test(joined)) return '';
    if (RETRYABLE_ERROR_RE.test(joined)) return 'retryable API error on screen';
  }
  return '';
}
function buildScreenJudgeText(lines) {
  const content = screenContentLines(lines).slice(-28);
  return redact(content.join('\n')).slice(-3500);
}
// SCREEN_SCRIPT_MARKER_A

// ---------- session discovery ----------
// Primary source: ~/.claude/sessions/<pid>.json, written by Claude Code at
// startup. Secondary source: discoverOrphanSessions() below, which recovers
// live sessions that have NO pid.json at all (observed 2026-08-02: a session
// started before the CLI gained the pid.json mechanism, then /clear rotated
// its sessionId, so the monitor lost sight of it entirely and every "continue"
// had to be typed by hand). Registered sessions always win; the fallback only
// fills gaps.
function listSessions() {
  let files;
  try { files = fs.readdirSync(SESS_DIR); } catch (e) { files = []; }
  const sessions = [];
  const seenPids = new Set();
  const takenSessionIds = new Set();
  for (const file of files) {
    if (!file.endsWith('.json')) continue;
    let session;
    try { session = JSON.parse(fs.readFileSync(path.join(SESS_DIR, file), 'utf8')); } catch (e) { continue; }
    const pid = Number.isInteger(session.pid) ? session.pid : parseInt(file, 10);
    if (!Number.isInteger(pid)) continue;
    seenPids.add(pid);
    if (session.sessionId) takenSessionIds.add(session.sessionId);
    sessions.push({
      pid,
      sessionId: session.sessionId,
      cwd: session.cwd,
      status: session.status,
      kind: session.kind,
      startedAt: session.startedAt || 0,
      procStart: session.procStart || null,
      updatedAt: Number(session.updatedAt) || 0,
      registered: true,
    });
  }
  for (const orphan of discoverOrphanSessions(seenPids, takenSessionIds)) sessions.push(orphan);
  return sessions;
}
// PowerShell 5.1 writes its messages in the machine's ANSI codepage (GBK here),
// so decoding child output as UTF-8 turned real Chinese into mojibake inside
// monitor.log ("使用。" arrived as "ʹ\ufffd\u00e1\ufffd"). Capture bytes instead and
// decode strictly as UTF-8 first, falling back to GBK.

// Recover live sessions that have no pid.json. Claude Code writes
// ~/.claude/sessions/<pid>.json at startup; a session that predates that
// mechanism (or whose file went missing) is invisible to the normal path.
// Observed 2026-08-02: a claude.exe started 08-01 17:10 had no pid.json, then
// /clear rotated its sessionId, so the monitor never saw it and every
// "continue" had to be typed by hand.
//
// Pairing must be exact, because a wrong (pid -> sessionId) match would type
// into the wrong console -- the same failure mode as the 2026-07-28 input
// hijack. So: the process is claude.exe, its project directory comes from the
// parent cmd.exe launcher path, and the transcript must declare the same cwd.
// Any ambiguity (two unregistered sessions in one directory) is skipped, never
// guessed. Missing a rescue is acceptable; injecting into the wrong window is not.
let orphanCache = { at: 0, rows: [] };
function claudeProcesses() {
  if (process.platform !== 'win32') return [];
  const ttl = numberSetting('orphanScanMs', 15000);
  if (orphanCache.at && (Date.now() - orphanCache.at) < ttl) return orphanCache.rows;
  const powershell = process.env.SystemRoot
    ? path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
    : 'powershell.exe';
  const script = '$ErrorActionPreference=\'SilentlyContinue\'; $out=@();'
    + ' foreach($p in Get-CimInstance Win32_Process -Filter "Name=\'claude.exe\'"){'
    + ' $par=Get-CimInstance Win32_Process -Filter "ProcessId=$($p.ParentProcessId)";'
    + ' $out+=[pscustomobject]@{ pid=$p.ProcessId; parentCmd=[string]$par.CommandLine } }'
    + ' ConvertTo-Json -InputObject @($out) -Compress';
  let out;
  try {
    out = spawnSync(powershell, ['-NoProfile', '-NonInteractive', '-Command', script],
      { timeout: 10000, windowsHide: true });
  } catch (e) { return orphanCache.rows; }
  if (!out || out.status !== 0) return orphanCache.rows;
  let rows;
  try { rows = JSON.parse(decodeConsole(out.stdout)); } catch (e) { return orphanCache.rows; }
  if (!Array.isArray(rows)) rows = rows ? [rows] : [];
  orphanCache = { at: Date.now(), rows };
  return rows;
}

// Project directory of a session process, taken from the launcher path in its
// parent cmd.exe command line (e.g. `cmd.exe /k E:\dir\start.cmd` -> `E:\dir`).
function projectDirFromParent(parentCmd) {
  const text = String(parentCmd || '');
  const match = text.match(/([A-Za-z]:\\[^"<>|]*?\.cmd)/i);
  if (!match) return '';
  return path.dirname(match[1].trim());
}

function samePath(a, b) {
  if (!a || !b) return false;
  const norm = (v) => path.resolve(String(v)).replace(/[\\/]+$/, '').toLowerCase();
  try { return norm(a) === norm(b); } catch (e) { return false; }
}

function transcriptCwd(file) {
  // cwd rides on user/assistant/system records; read the tail because the head
  // of a /clear'd transcript can be just the bare mode record.
  const records = readTail(file, 12);
  for (let i = records.length - 1; i >= 0; i -= 1) {
    const cwd = records[i] && records[i].cwd;
    if (typeof cwd === 'string' && cwd) return cwd;
  }
  return '';
}

function hasConversationRecord(file) {
  for (const record of readTail(file, 40)) {
    if (record && (record.type === 'assistant' || record.type === 'user')) return true;
  }
  return false;
}

function discoverOrphanSessions(seenPids, takenSessionIds) {
  if (CFG.transcriptFallbackEnabled === false) return [];
  const procs = claudeProcesses()
    .filter((row) => row && Number.isInteger(row.pid) && !seenPids.has(row.pid) && isAlive(row.pid))
    .map((row) => ({ pid: row.pid, dir: projectDirFromParent(row.parentCmd) }))
    .filter((row) => row.dir);
  if (!procs.length) return [];
  // Ambiguity guard: one unregistered session per directory, or skip the lot.
  const byDir = new Map();
  for (const row of procs) {
    const key = row.dir.toLowerCase();
    byDir.set(key, (byDir.get(key) || []).concat(row));
  }
  let dirs;
  try { dirs = fs.readdirSync(PROJ_DIR); } catch (e) { return []; }
  const found = [];
  for (const group of byDir.values()) {
    if (group.length !== 1) continue;
    const row = group[0];
    let best = null;
    for (const dir of dirs) {
      let files;
      try { files = fs.readdirSync(path.join(PROJ_DIR, dir)); } catch (e) { continue; }
      for (const file of files) {
        if (!file.endsWith('.jsonl')) continue;
        const sessionId = file.slice(0, -6);
        if (takenSessionIds.has(sessionId)) continue;
        const full = path.join(PROJ_DIR, dir, file);
        let stat;
        try { stat = fs.statSync(full); } catch (e) { continue; }
        if (best && stat.mtimeMs <= best.mtimeMs) continue;
        if (!samePath(transcriptCwd(full), row.dir)) continue;
        // 2026-08-08: an away_summary recap landed in a fresh 582-byte jsonl
        // holding exactly one system record. Newest mtime won, so the monitor
        // adopted it as "the session" and then bailed at the !assistant guard
        // on every poll -- silently, forever. A file with no conversation in it
        // is not a session; do not let it beat a real transcript.
        if (!hasConversationRecord(full)) continue;
        best = { full, mtimeMs: stat.mtimeMs, sessionId };
      }
    }
    if (!best) continue;
    takenSessionIds.add(best.sessionId);
    found.push({
      pid: row.pid,
      sessionId: best.sessionId,
      cwd: row.dir,
      status: 'unknown',
      kind: 'interactive',
      startedAt: 0,
      updatedAt: best.mtimeMs,
      registered: false,
    });
  }
  return found;
}

function sessionIsIdleNow(session) {
  if (session.registered === false) {
    // No pid.json to consult. Require the process to be alive and the
    // transcript to have been quiet for at least the ambiguous-idle window,
    // which is the same signal the judge path already relies on.
    if (!isAlive(session.pid)) return false;
    const transcript = findTranscript(session.sessionId);
    if (!transcript) return false;
    try {
      const stat = fs.statSync(transcript);
      return (Date.now() - stat.mtimeMs) >= numberSetting('idleAmbiguousMs', 15000);
    } catch (e) { return false; }
  }
  try {
    const current = JSON.parse(fs.readFileSync(path.join(SESS_DIR, session.pid + '.json'), 'utf8'));
    return current.sessionId === session.sessionId && current.status === 'idle' && isAlive(session.pid);
  } catch (e) { return false; }
}

function defaultState() {
  return {
    lastSentAt: 0, sentCount: 0, progressKey: '', transcriptPath: '', transcriptMtimeMs: 0,
    records: [], judgeRecordKey: '', judgeFailures: 0, nextJudgeAt: 0, judgeVerdict: null,
    pendingUserKey: '', terminalRecordKey: '', networkLogAt: 0, sendTimes: [],
    judgeReason: '', holdReason: '', holdDetail: '', holdAt: 0, holdLoggedAt: 0,
    screenHash: '', screenStableSince: 0, screenReadAt: 0, screenFailLoggedAt: 0,
    screenJudgeHash: '', screenJudgeVerdict: null, screenJudgeReason: '',
    screenJudgeFailures: 0, screenNextJudgeAt: 0,
  };
}
function getSnapshot(session, sessionState) {
  const transcript = findTranscript(session.sessionId);
  if (!transcript) return null;
  let stat;
  try { stat = fs.statSync(transcript); } catch (e) { transcriptCache.delete(session.sessionId); return null; }
  if (sessionState.transcriptPath !== transcript || sessionState.transcriptMtimeMs !== stat.mtimeMs) {
    sessionState.transcriptPath = transcript;
    sessionState.transcriptMtimeMs = stat.mtimeMs;
    sessionState.records = readTail(transcript, 40);
  }
  return { records: sessionState.records, idleMs: Math.max(0, Date.now() - stat.mtimeMs), mtimeMs: stat.mtimeMs };
}
function resetJudgeForRecord(sessionState, key) {
  if (sessionState.judgeRecordKey === key) return;
  sessionState.judgeRecordKey = key;
  sessionState.judgeFailures = 0;
  sessionState.nextJudgeAt = 0;
  sessionState.judgeVerdict = null;
  // New assistant record -> the old "judge said no" hold no longer applies.
  sessionState.judgeReason = '';
  sessionState.holdReason = '';
  sessionState.holdDetail = '';
  sessionState.holdLoggedAt = 0;
}
function localDecision(session, last, assistant, idleMs, sessionState, records = []) {
  // Claude Code only parks input when it is mid-turn, so anything still sitting
  // in its queue means the session is working AND is already holding a continue.
  // This check comes first because it outranks every inference below it.
  const queued = pendingQueuedInput(records);
  if (queued > 0) return { action: 'skip', reason: `input-queued(${queued})` };
  // Registered sessions carry Claude Code's own status field. Unregistered ones
  // (discoverOrphanSessions) have none, so require transcript silence to stand
  // in for "idle" -- a session still streaming output has a fresh mtime.
  if (session.registered === false) {
    if (idleMs < numberSetting('idleAmbiguousMs', 15000)) return { action: 'skip', reason: 'session-busy' };
  } else if (session.status !== 'idle') {
    return { action: 'skip', reason: 'session-busy' };
  }
  if (last.type === 'user') {
    // pending-user is DISABLED by default (set pendingUserEnabled:true in config to restore).
    // Why: when the newest transcript record is a user record, the human just typed
    // (a message, or a slash-command echo such as /model) and is sitting at the keyboard.
    // Auto-continue is then both unnecessary AND destructive: WriteConsoleInput appends
    // "continue\r" to whatever the user is currently typing and submits it for them.
    // On 2026-07-28 this hijacked the user's half-written message three times in a row.
    const key = recordKey(last);
    if (CFG.pendingUserEnabled !== true || session.status !== 'idle' || isToolResultUser(last) || idleMs < numberSetting('pendingUserMs', 60000) || sessionState.pendingUserKey === key) {
      return { action: 'skip', reason: 'pending-user' };
    }
    return { action: 'send', reason: 'pending-user', recordKey: key };
  }
  const key = recordKey(assistant);
  const errorKind = apiErrorKind(assistant);
  if (errorKind === 'terminal') {
    if (sessionState.terminalRecordKey !== key) {
      sessionState.terminalRecordKey = key;
      return { action: 'log', reason: 'terminal-api-error' };
    }
    return { action: 'skip', reason: 'terminal-api-error' };
  }
  if (errorKind === 'retryable' && idleMs >= numberSetting('idleErrorMs', 3000)) return { action: 'send', reason: 'retryable-api-error' };
  if (hasTerminalStatusInterruption(records) && idleMs >= numberSetting('idleErrorMs', 3000)) {
    return { action: 'send', reason: 'terminal-status-interruption' };
  }
  if (stopReason(assistant) === 'end_turn'
      && hasEmbeddedToolResult(assistant)
      && idleMs >= numberSetting('idleErrorMs', 3000)) {
    return { action: 'send', reason: 'embedded-tool-result' };
  }
  if (looksLikeUserWait(assistant)) return { action: 'skip', reason: 'waiting-for-user' };
  if (looksLikeBrokenToolCall(lastTextBlock(assistant)) && idleMs >= numberSetting('idleBrokenToolMs', 6000)) {
    return { action: 'send', reason: 'broken-toolcall' };
  }
  if (idleMs < numberSetting('idleAmbiguousMs', 15000)) return { action: 'skip', reason: 'not-idle' };
  // Everything above this line rests on hard evidence in the transcript: an
  // explicit API error, a terminal-status interruption, a syntactically broken
  // tool call. Everything below is inference, and inference needs a reliable
  // busy/idle signal to be safe.
  //
  // A fallback-discovered session has none. Its only "idle" evidence is that
  // the transcript file has not been written for idleAmbiguousMs -- and a tool
  // call that simply takes longer than that (curl, a DB query, a big grep)
  // looks IDENTICAL to a cut-off turn: an assistant tool_use with no result
  // yet. On 2026-08-04 this produced 27 judge-driven continues into a session
  // that was working fine the whole time; the judge answered "final tool call
  // has no corresponding tool result" every time, which was true and yet
  // exactly wrong. So a blind session stops here: hard evidence rescues it,
  // guesswork does not.
  if (session.registered === false) {
    if (hasDanglingToolUse(records)) return { action: 'skip', reason: 'blind-tool-running' };
    if (CFG.blindJudgeEnabled !== true) return { action: 'skip', reason: 'blind-no-judge' };
  }
  return { action: 'judge', reason: 'ambiguous', key };
}

// ---------- main loop ----------
// Shared by the transcript path and the screen path so both draw down the SAME
// counters. A screen-driven rescue must not get its own fresh budget.
function passesSendGuards(session, sessionState, short) {
  if (sessionState.sentCount >= numberSetting('maxConsecutive', 3)) {
    if (sessionState.sentCount === numberSetting('maxConsecutive', 3)) {
      log(`give up on ${short} pid=${session.pid}: ${sessionState.sentCount} continues, no progress`);
      sessionState.sentCount++;
    }
    return false;
  }
  // Absolute backstop, independent of maxConsecutive. sentCount resets to 0 on
  // every new assistant record, which is correct for real rescue but means
  // "3 strikes" is only ever 3 strikes PER RECORD. A session that keeps
  // producing output -- i.e. one that is working normally -- clears the counter
  // over and over, so on 2026-08-04 the 3-strike gate fired six times in 18
  // minutes for 17 continues. This window cap does not reset on progress.
  const windowMs = numberSetting('sendWindowMs', 3600000);
  const maxPerWindow = numberSetting('maxSendsPerWindow', 12);
  sessionState.sendTimes = (sessionState.sendTimes || []).filter((at) => (Date.now() - at) < windowMs);
  if (sessionState.sendTimes.length >= maxPerWindow) {
    const waitMs = windowMs - (Date.now() - sessionState.sendTimes[0]);
    noteHold(sessionState, 'rate-capped', `${sessionState.sendTimes.length}/${maxPerWindow} in window, ${Math.ceil(waitMs / 60000)}min left`);
    const heartbeatMs = numberSetting('holdHeartbeatMs', 60000);
    if (Date.now() - (sessionState.holdLoggedAt || 0) >= heartbeatMs) {
      sessionState.holdLoggedAt = Date.now();
      log(`rate cap hit for ${short} pid=${session.pid}: ${sessionState.sendTimes.length} continues in the last ${Math.round(windowMs / 60000)}min; holding ${Math.ceil(waitMs / 60000)}min`);
    }
    return false;
  }
  return true;
}

function deliverContinue(session, sessionState, short, reason, progressKey, idleLabel) {
  if (!networkAllowsContinue(sessionState, short)) return;
  const delivery = sendContinue(session.pid);
  sessionState.lastSentAt = Date.now();
  sessionState.sentCount++;
  sessionState.sendTimes = (sessionState.sendTimes || []).concat(Date.now());
  sessionState.progressKey = progressKey;
  noteHold(sessionState, 'cooldown', `just sent (${reason})`);
  sessionState.holdLoggedAt = Date.now();
  if (delivery.ok) {
    log(`sent continue to ${short} pid=${session.pid} ${idleLabel} reason=${reason}${delivery.dryRun ? ' (dryRun)' : ''}`);
  } else {
    log(`send FAILED to ${short} pid=${session.pid}: ${delivery.error}`);
  }
}

// The screen path. Used for sessions the transcript cannot describe: no
// pid.json (blind) or a transcript with no conversation in it. The busy/idle
// call comes from the console itself, not from file mtime, which is why this
// path is allowed to consult the judge where the old blind path was not.
async function evaluateByScreen(session, sessionState, short) {
  const minReadGap = numberSetting('screenPollMs', 5000);
  if (Date.now() - (sessionState.screenReadAt || 0) < minReadGap) return;

  // A recent transcript write is reliable POSITIVE evidence of work (only the
  // absence of writes is ambiguous -- that is the bug being fixed). Skipping the
  // ~350ms console read while output is flowing keeps this cheap during the
  // normal case, which is most of the time.
  try {
    const transcript = findTranscript(session.sessionId);
    if (transcript && (Date.now() - fs.statSync(transcript).mtimeMs) < numberSetting('screenSkipFreshMs', 10000)) {
      sessionState.screenHash = '';
      sessionState.screenStableSince = 0;
      noteHold(sessionState, 'transcript-live', 'output written just now');
      return;
    }
  } catch (e) { /* no transcript: fall through and read the screen */ }

  sessionState.screenReadAt = Date.now();

  const screen = readConsoleScreen(session.pid);
  if (!screen.ok) {
    noteHold(sessionState, 'screen-unavailable', screen.error || 'read failed');
    const heartbeatMs = numberSetting('holdHeartbeatMs', 60000);
    if (Date.now() - (sessionState.screenFailLoggedAt || 0) >= heartbeatMs) {
      sessionState.screenFailLoggedAt = Date.now();
      log(`screen read failed for ${short} pid=${session.pid}: ${screen.error}`);
    }
    return;
  }

  const busy = screenBusy(screen.text);
  if (busy) {
    sessionState.screenHash = '';
    sessionState.screenStableSince = 0;
    noteHold(sessionState, 'screen-busy', busy);
    return;
  }

  const content = screenContentLines(screen.lines);
  if (!content.length) {
    noteHold(sessionState, 'screen-empty', 'nothing readable on screen');
    return;
  }

  // Screen stability IS the idle signal here. A turn that is still printing
  // changes the buffer between polls even when no spinner is caught.
  const hash = content.slice(-14).join('\n');
  if (hash !== sessionState.screenHash) {
    sessionState.screenHash = hash;
    sessionState.screenStableSince = Date.now();
    sessionState.sentCount = 0;
    noteHold(sessionState, 'screen-changing', 'output still moving');
    return;
  }
  const stableMs = Date.now() - (sessionState.screenStableSince || Date.now());
  const needStableMs = numberSetting('screenStableMs', 25000);
  if (stableMs < needStableMs) {
    noteHold(sessionState, 'screen-settling', `${Math.ceil((needStableMs - stableMs) / 1000)}s to go`);
    return;
  }

  const cooldownMs = numberSetting('cooldownMs', 20000);
  const minGapMs = numberSetting('minSendGapMs', 3000);
  const requiredGapMs = sessionState.sentCount === 0 ? minGapMs : cooldownMs;
  const sinceLastSendMs = Date.now() - sessionState.lastSentAt;
  if (sessionState.lastSentAt && sinceLastSendMs < requiredGapMs) {
    noteHold(sessionState, 'cooldown', `${Math.ceil((requiredGapMs - sinceLastSendMs) / 1000)}s left`);
    return;
  }
  if (!passesSendGuards(session, sessionState, short)) return;

  const idleLabel = `screen-stable=${Math.round(stableMs / 1000)}s`;
  const hard = screenCutoffEvidence(screen.lines);
  if (hard) {
    deliverContinue(session, sessionState, short, `screen:${hard}`, hash, idleLabel);
    return;
  }

  if (CFG.screenJudgeEnabled === false) {
    noteHold(sessionState, 'screen-no-judge', 'no hard evidence, judge disabled');
    return;
  }
  if (sessionState.screenJudgeHash !== hash) {
    sessionState.screenJudgeHash = hash;
    sessionState.screenJudgeVerdict = null;
    sessionState.screenJudgeReason = '';
    sessionState.screenJudgeFailures = 0;
    sessionState.screenNextJudgeAt = 0;
  }
  if (sessionState.screenJudgeVerdict === false) {
    noteHold(sessionState, 'screen-judge-said-no', sessionState.screenJudgeReason || '');
    const heartbeatMs = numberSetting('holdHeartbeatMs', 60000);
    if (Date.now() - (sessionState.holdLoggedAt || 0) >= heartbeatMs) {
      sessionState.holdLoggedAt = Date.now();
      log(`holding ${short}: screen judge says no cutoff (${sessionState.screenJudgeReason || 'no reason'}); stable=${Math.round(stableMs / 1000)}s`);
    }
    return;
  }
  if (sessionState.screenJudgeVerdict !== true) {
    if (Date.now() < (sessionState.screenNextJudgeAt || 0)) {
      noteHold(sessionState, 'screen-judge-backoff', `retry in ${Math.round((sessionState.screenNextJudgeAt - Date.now()) / 1000)}s`);
      return;
    }
    if (!networkAllowsContinue(sessionState, short)) return;
    const verdict = await judgeWithFailover(buildScreenJudgeText(screen.lines), 'screen', session);
    if (!verdict.ok) {
      sessionState.screenJudgeFailures++;
      const backoff = [30000, 60000, 120000][Math.min(sessionState.screenJudgeFailures - 1, 2)];
      sessionState.screenNextJudgeAt = Date.now() + backoff;
      noteHold(sessionState, 'screen-judge-unavailable', verdict.error || '');
      log(`screen judge unavailable for ${short}: ${verdict.error}; retry in ${Math.round(backoff / 1000)}s`);
      return;
    }
    sessionState.screenJudgeVerdict = verdict.cutoff;
    sessionState.screenJudgeReason = verdict.reason || '';
    if (!verdict.cutoff) {
      log(`screen judge ${verdict.judge} rejected cutoff for ${short}: ${verdict.reason || 'no reason'}`);
      noteHold(sessionState, 'screen-judge-said-no', verdict.reason || '');
      sessionState.holdLoggedAt = Date.now();
      return;
    }
  }

  // Re-read right before sending: the judge call can take tens of seconds and
  // the window may have woken up in the meantime.
  const recheck = readConsoleScreen(session.pid);
  if (recheck.ok) {
    if (screenBusy(recheck.text)) {
      log(`skip stale continue for ${short}: screen became busy`);
      sessionState.screenHash = '';
      return;
    }
    if (screenContentLines(recheck.lines).slice(-14).join('\n') !== hash) {
      log(`skip stale continue for ${short}: screen changed during decision`);
      sessionState.screenHash = '';
      return;
    }
  }
  deliverContinue(session, sessionState, short,
    `screen-llm:${sessionState.screenJudgeReason || 'cutoff'}`, hash, idleLabel);
}

async function evaluate(session) {
  const short = session.sessionId.slice(0, 8);
  const sessionState = state.get(session.sessionId) || defaultState();
  state.set(session.sessionId, sessionState);

  // A blind session's transcript is untrustworthy by construction -- that is
  // the whole reason localDecision refuses to guess for it. The console gives
  // this case a real busy/idle signal, so read the screen instead of squinting
  // at file mtimes. Registered sessions keep the transcript path unchanged.
  if (session.registered === false && screenEnabled()) {
    return evaluateByScreen(session, sessionState, short);
  }

  if (!sessionIsIdleNow(session)) return;
  const snapshot = getSnapshot(session, sessionState);
  if (!snapshot || !snapshot.records.length) {
    // Previously a silent return. On 2026-08-08 this and the !assistant guard
    // below swallowed a stuck session for over an hour with no log line at all,
    // which is indistinguishable from a dead monitor.
    if (screenEnabled()) return evaluateByScreen(session, sessionState, short);
    noteHold(sessionState, 'no-transcript', 'transcript missing or empty');
    return;
  }
  const last = lastMeaningfulRecord(snapshot.records);
  const assistant = lastAssistantRecord(snapshot.records);
  if (!last || !assistant) {
    // The 2026-08-08 hole: an away_summary recap file has records but no
    // conversation, so both of these are null. Fall through to the screen
    // rather than returning without a trace.
    if (screenEnabled()) return evaluateByScreen(session, sessionState, short);
    noteHold(sessionState, 'no-assistant-record', 'transcript has no conversation');
    return;
  }
  const assistantKey = recordKey(assistant);
  if (assistantKey && sessionState.progressKey && assistantKey !== sessionState.progressKey) sessionState.sentCount = 0;
  // Cooldown, but scoped to what it is actually protecting against.
  //
  // sentCount resets to 0 whenever a new assistant record appears (above), so
  // sentCount === 0 means "this is the first continue for the current record"
  // -- i.e. the session moved on and we are reacting to fresh output. Making
  // that case wait the full 20s cooldown was pure latency (observed: approved
  // verdicts sitting for 73s / 101s / 130s before going out).
  //
  // A REPEAT send for the same record ("the last continue did not help, try
  // again") is the dangerous one -- that is what could machine-gun a stuck
  // session -- so it keeps the full cooldown. A small floor still applies to
  // every send so nothing can fire back-to-back.
  const cooldownMs = numberSetting('cooldownMs', 20000);
  const minGapMs = numberSetting('minSendGapMs', 3000);
  const requiredGapMs = sessionState.sentCount === 0 ? minGapMs : cooldownMs;
  const sinceLastSendMs = Date.now() - sessionState.lastSentAt;
  if (sessionState.lastSentAt && sinceLastSendMs < requiredGapMs) {
    noteHold(sessionState, 'cooldown', `${Math.ceil((requiredGapMs - sinceLastSendMs) / 1000)}s left (${sessionState.sentCount === 0 ? 'floor' : 'repeat-send'})`);
    return;
  }
  if (!passesSendGuards(session, sessionState, short)) return;
  let decision = localDecision(session, last, assistant, snapshot.idleMs, sessionState, snapshot.records);
  if (decision.action === 'log') {
    log(`terminal API error for ${short}; no continue sent`);
    return;
  }
  if (decision.action === 'skip') return;
  if (!networkAllowsContinue(sessionState, short)) return;
  if (decision.action === 'judge') {
    if (!sessionIsIdleNow(session)) return;
    resetJudgeForRecord(sessionState, decision.key);
    if (sessionState.judgeVerdict === false) {
      // Judge already said "not a cutoff" for this exact assistant record.
      // Stay quiet in the log, but say so periodically so the user can tell
      // "monitor decided to wait" apart from "monitor is dead".
      noteHold(sessionState, 'judge-said-no', sessionState.judgeReason || '');
      const heartbeatMs = numberSetting('holdHeartbeatMs', 60000);
      if (Date.now() - (sessionState.holdLoggedAt || 0) >= heartbeatMs) {
        sessionState.holdLoggedAt = Date.now();
        log(`holding ${short}: judge says no cutoff (${sessionState.judgeReason || 'no reason'}); idle=${Math.round(snapshot.idleMs / 1000)}s, watching for new output`);
      }
      return;
    }
    if (sessionState.judgeVerdict === true) decision = { action: 'send', reason: 'llm-approved' };
    else if (Date.now() < sessionState.nextJudgeAt) {
      noteHold(sessionState, 'judge-backoff', `retry in ${Math.round((sessionState.nextJudgeAt - Date.now()) / 1000)}s`);
      return;
    }
    else {
      const verdict = await judgeWithFailover(buildTailText(snapshot.records), 'transcript', session);
      if (!verdict.ok) {
        sessionState.judgeFailures++;
        const backoff = [30000, 60000, 120000][Math.min(sessionState.judgeFailures - 1, 2)];
        sessionState.nextJudgeAt = Date.now() + backoff;
        if (sessionState.judgeFailures >= numberSetting('judgeMaxFailures', 3)) {
          sessionState.judgeVerdict = false;
          log(`judge circuit open for ${short}: ${sessionState.judgeFailures} failed attempts (${verdict.error})`);
        } else {
          log(`judge unavailable for ${short}: ${verdict.error}; retry in ${Math.round(backoff / 1000)}s`);
        }
        return;
      }
      sessionState.judgeVerdict = verdict.cutoff;
      sessionState.judgeReason = verdict.reason || '';
      if (!verdict.cutoff) {
        log(`judge ${verdict.judge} rejected cutoff for ${short}: ${verdict.reason || 'no reason'}`);
        noteHold(sessionState, 'judge-said-no', verdict.reason || '');
        sessionState.holdLoggedAt = Date.now();
        return;
      }
      decision = { action: 'send', reason: `llm:${verdict.judge}:${verdict.reason || 'cutoff'}` };
    }
  }
  if (!sessionIsIdleNow(session)) {
    log(`skip stale continue for ${short}: session became busy`);
    return;
  }
  try {
    if (fs.statSync(sessionState.transcriptPath).mtimeMs !== snapshot.mtimeMs) {
      log(`skip stale continue for ${short}: transcript changed during decision`);
      return;
    }
  } catch (e) { return; }
  // Re-check the network right before sending, but WITHOUT force: a fresh
  // cached verdict (networkSuccessCacheMs) is good enough. Forcing here meant
  // every local-rule send paid for a second full probe milliseconds after the
  // first one. If the judge call took long, the cache has expired anyway and
  // this re-probes naturally.
  if (!networkAllowsContinue(sessionState, short)) return;
  const delivery = sendContinue(session.pid);
  sessionState.lastSentAt = Date.now();
  sessionState.sentCount++;
  sessionState.sendTimes = (sessionState.sendTimes || []).concat(Date.now());
  sessionState.progressKey = assistantKey;
  noteHold(sessionState, 'cooldown', `just sent (${decision.reason})`);
  sessionState.holdLoggedAt = Date.now();
  if (delivery.ok) {
    if (decision.reason === 'pending-user') sessionState.pendingUserKey = decision.recordKey;
    log(`sent continue to ${short} pid=${session.pid} idle=${Math.round(snapshot.idleMs / 1000)}s reason=${decision.reason}${delivery.dryRun ? ' (dryRun)' : ''}`);
  } else {
    log(`send FAILED to ${short} pid=${session.pid}: ${delivery.error}`);
  }
}
async function tick() {
  const candidates = listSessions().filter((session) => session.sessionId && session.kind === 'interactive' && isAlive(session.pid));
  const sessions = newestSessions(candidates);
  const active = new Set(sessions.map((session) => session.sessionId));
  for (const sessionId of state.keys()) if (!active.has(sessionId)) state.delete(sessionId);
  for (const sessionId of transcriptCache.keys()) if (!active.has(sessionId)) transcriptCache.delete(sessionId);
  // Evaluate sessions in parallel. Serial `await` used to let one session's
  // judge call (up to ~85s across the failover chain) block every other
  // session behind it; each session's state is independent so there is no
  // shared mutable state to race on.
  await Promise.all(sessions.map((session) => evaluate(session)
    .catch((e) => log(`eval error ${session.sessionId.slice(0, 8)}: ${e.message}`))));
  writeStatus(sessions);
}
function newestSessions(candidates) {
  const newestBySession = new Map();
  for (const session of candidates) {
    const current = newestBySession.get(session.sessionId);
    // A registered session (real pid.json) always beats a fallback-discovered
    // one for the same sessionId; the registered record has Claude Code's own
    // status field and an authoritative pid.
    if (current && current.registered !== false && session.registered === false) continue;
    if (!current
        || (current.registered === false && session.registered !== false)
        || session.startedAt > current.startedAt
        || (session.startedAt === current.startedAt && session.updatedAt > current.updatedAt)) {
      newestBySession.set(session.sessionId, session);
    }
  }
  return Array.from(newestBySession.values());
}

function offlineReport() {
  const sessions = newestSessions(listSessions().filter((session) => session.sessionId && session.kind === 'interactive'));
  for (const session of sessions) {
    const probeState = defaultState();
    const snapshot = getSnapshot(session, probeState);
    if (!snapshot || !snapshot.records.length) continue;
    const last = lastMeaningfulRecord(snapshot.records);
    const assistant = lastAssistantRecord(snapshot.records);
    if (!last || !assistant) continue;
    const decision = localDecision(session, last, assistant, snapshot.idleMs, probeState, snapshot.records);
    console.log(`${session.sessionId.slice(0, 8)} status=${session.status} last=${last.type} stop=${stopReason(assistant) || '?'} local=${decision.action}:${decision.reason}`);
  }
}
function main() {
  if (process.argv.includes('--offline-report')) return offlineReport();
  acquireLock();
  process.on('exit', releaseLock);
  process.on('SIGINT', () => { releaseLock(); process.exit(0); });
  process.on('SIGTERM', () => { releaseLock(); process.exit(0); });
  judgeTracker = openTracker(APP_DIR);
  log(`claude-monitor started: poll=${numberSetting('pollMs', 3000)}ms ambiguous=${numberSetting('idleAmbiguousMs', 15000)}ms cap=${numberSetting('maxConsecutive', 3)} judges=${judgeConfigs().map((api) => api.name || api.model).join('>')} dryRun=${!!CFG.dryRun}`);
  let ticking = false;
  setInterval(async () => {
    if (ticking) return;
    ticking = true;
    try { await tick(); } catch (e) { log('tick error: ' + e.message); }
    ticking = false;
  }, numberSetting('pollMs', 3000));
}

if (require.main === module) main();
module.exports = { apiErrorKind, buildTailText, hasDanglingToolUse, hasEmbeddedToolResult, hasTerminalStatusInterruption, isNormalCompletion, judgeWithFailover, localDecision, looksLikeUnfinishedAction, networkReady, pendingQueuedInput, readTail, redact, screenBusy, screenContentLines, screenCutoffEvidence, buildScreenJudgeText, hasConversationRecord, readConsoleScreen };
