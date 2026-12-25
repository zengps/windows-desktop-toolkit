#!/usr/bin/env node
/*
 * omp-rescue - read-only view of every live omp session.
 *
 * Counterpart to D:\APP\claude-rescue. Changes nothing, deletes nothing: it
 * reads the process list and each session's console screen, and prints what
 * each one is doing right now. Refreshes on an interval.
 *
 * Why this is worth having: omp keeps its sessions in SQLite with WAL, so
 * "which omp windows are alive and what are they on" has no easy answer on
 * disk. The console screen answers it directly, and carries omp's own running
 * marker plus its status bar (provider, cwd, context usage).
 */
'use strict';

const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');

const APP_DIR = __dirname;
const M = require(path.join(APP_DIR, 'monitor.js'));
const REFRESH_MS = Number(process.env.OMP_RESCUE_REFRESH_MS) > 0
  ? Number(process.env.OMP_RESCUE_REFRESH_MS) : 2000;
const STATUS_FILE = path.join(APP_DIR, 'monitor-status.json');
const ONCE = process.argv.includes('--once');
const JSON_MODE = process.argv.includes('--json');

// Color is a presentation-only layer. Build and measure plain text first so
// ANSI bytes never affect the existing wrapping or truncation rules.
const COLOR_DEPTH = process.stdout.isTTY
  ? (typeof process.stdout.getColorDepth === 'function' ? process.stdout.getColorDepth() : 4) : 1;
const COLOR = Boolean(!JSON_MODE && process.stdout.isTTY && COLOR_DEPTH > 1 &&
  !Object.prototype.hasOwnProperty.call(process.env, 'NO_COLOR') &&
  process.env.FORCE_COLOR !== '0' && process.env.TERM !== 'dumb' &&
  !process.argv.includes('--no-color') && !process.argv.includes('--color=never'));
const JUDGE_COLORS = COLOR_DEPTH >= 4 ? [96, 95, 92, 93] : [36, 35, 32, 33];
const MUTED_COLOR = COLOR_DEPTH >= 4 ? 90 : 37;

function paint(text, color) {
  return COLOR ? '\u001b[' + color + 'm' + text + '\u001b[39m' : String(text);
}

function bold(text) { return COLOR ? '\u001b[1m' + text + '\u001b[22m' : String(text); }

function strong(text) { return bold(text); }
function muted(text) { return paint(text, MUTED_COLOR); }
function warning(text) { return paint(text, 33); }

const DISPLAY_TOKENS = /\u001b\[[0-9;]*m|[\s\S]/gu;
function updateStyle(style, token) {
  for (const part of token.slice(2, -1).split(';')) {
    const code = Number(part);
    if (code === 0 || code === 39) style.foreground = '';
    if (code === 0 || code === 22) style.intensity = '';
    if (code >= 30 && code <= 37 || code >= 90 && code <= 97) style.foreground = code;
    if (code === 1 || code === 2) style.intensity = code;
  }
}
function openStyle(style) {
  return (style.foreground ? '\u001b[' + style.foreground + 'm' : '') +
    (style.intensity ? '\u001b[' + style.intensity + 'm' : '');
}
function closeStyle(style) {
  return (style.foreground ? '\u001b[39m' : '') + (style.intensity ? '\u001b[22m' : '');
}

function decorateJudgeLine(line, rows, colors) {
  if (!COLOR || !rows.length) return line;
  const spans = [];
  const add = (start, end, render) => {
    if (start >= end || spans.some((s) => start < s.end && end > s.start)) return;
    spans.push({ start, end, render });
  };
  const labels = [];
  for (const row of rows) {
    const label = row.name + '[' + (row.model || '模型未配置') + ']';
    let from = 0;
    while (true) {
      const at = line.indexOf(label, from);
      if (at < 0) break;
      const color = colors.get(row.name) || MUTED_COLOR;
      labels.push({ row, at, end: at + label.length });
      add(at, at + label.length, (value) => paint(value, color));
      from = at + label.length;
    }
  }
  const count = (at, end, row, value) => add(at, end,
    (text) => paint(text, value > 0 ? (colors.get(row.name) || MUTED_COLOR) : MUTED_COLOR));
  for (const item of labels) {
    const before = line.slice(0, item.at).match(/(\d+)\s*次?\s*$/);
    if (before) {
      const at = item.at - before[0].length;
      const numberAt = at + before[0].indexOf(before[1]);
      count(numberAt, numberAt + before[1].length, item.row, Number(before[1]));
    }
    const after = line.slice(item.end);
    if (line.includes('：调用 ') || line.includes('历史确认裁决')) {
      const re = /\d+/g;
      let match;
      while ((match = re.exec(after))) {
        const at = item.end + match.index;
        count(at, at + match[0].length, item.row, Number(match[0]));
      }
    }
  }
  if (line.includes('裁判调用')) {
    const match = line.includes('总计 ')
      ? line.match(/总计\s+(\d+)/) : line.match(/裁判调用\s+(\d+)/);
    if (match) {
      const at = match.index + match[0].lastIndexOf(match[1]);
      add(at, at + match[1].length, bold);
    }
  } else if (line.includes('历史确认裁决')) {
    const match = line.match(/共\s*(\d+)/);
    if (match) add(match.index + match[0].lastIndexOf(match[1]),
      match.index + match[0].lastIndexOf(match[1]) + match[1].length, bold);
  }
  spans.sort((a, b) => a.start - b.start);
  let out = '';
  let at = 0;
  for (const span of spans) {
    out += line.slice(at, span.start) + span.render(line.slice(span.start, span.end));
    at = span.end;
  }
  return out + line.slice(at);
}

function readMonitorStatus() {
  try {
    const st = JSON.parse(fs.readFileSync(STATUS_FILE, 'utf8'));
    const ageMs = Date.now() - new Date(st.updatedAt).getTime();
    return { st, ageMs };
  } catch (e) { return null; }
}

function networkLabel(net) {
  if (!net || !net.checkedAt) return 'not probed yet';
  return net.ok ? 'ok' : 'DOWN';
}

function ago(ms) {
  if (!Number.isFinite(ms) || ms < 0) return '-';
  const s = Math.round(ms / 1000);
  if (s < 60) return s + 's';
  const m = Math.floor(s / 60);
  if (m < 60) return m + 'm' + (s % 60) + 's';
  return Math.floor(m / 60) + 'h' + (m % 60) + 'm';
}

function lastMeaningfulLine(screen) {
  const ls = M.screenLines(screen)
    .filter((l) => !/^\s*[╭╰┌└]/.test(l))
    .map((l) => l.replace(/[│┃]/g, '').trim())
    .filter((l) => l.length > 0);
  return ls.length ? ls[ls.length - 1] : '(blank screen)';
}

function charWidth(char) {
  const n = char.codePointAt(0);
  return n >= 0x1100 && (n <= 0x115f || n === 0x2329 || n === 0x232a ||
    (n >= 0x2e80 && n <= 0xa4cf) || (n >= 0xac00 && n <= 0xd7a3) ||
    (n >= 0xf900 && n <= 0xfaff) || (n >= 0xfe10 && n <= 0xfe6f) ||
    (n >= 0xff00 && n <= 0xff60) || (n >= 0xffe0 && n <= 0xffe6) || n >= 0x1f300) ? 2 : 1;
}

function wrapLine(text, columns) {
  const lines = [];
  const style = { foreground: '', intensity: '' };
  let line = '';
  let width = 0;
  for (const [token] of String(text).matchAll(DISPLAY_TOKENS)) {
    if (token.startsWith('\u001b[')) {
      line += token;
      updateStyle(style, token);
      continue;
    }
    const size = charWidth(token);
    if (width + size > columns) {
      lines.push(line + closeStyle(style));
      line = '     ' + openStyle(style);
      width = 5;
    }
    line += token;
    width += size;
  }
  lines.push(line + closeStyle(style));
  return lines;
}

function shortLine(text, columns) {
  const style = { foreground: '', intensity: '' };
  let line = '';
  let width = 0;
  for (const [token] of String(text).matchAll(DISPLAY_TOKENS)) {
    if (token.startsWith('\u001b[')) {
      line += token;
      updateStyle(style, token);
      continue;
    }
    const size = charWidth(token);
    if (width + size > columns - 1) return line + '…' + closeStyle(style);
    line += token;
    width += size;
  }
  return line + closeStyle(style);
}

function judgeLines(identity, stats, compact = false, columns = process.stdout.columns || 100) {
  const key = M.judgeStats.windowKey(identity);
  const window = key && stats.windows[key];
  const available = window && window.available;
  const configured = Array.isArray(M.CFG.judgeApis) ? M.CFG.judgeApis : [];
  const judges = window ? window.judges : configured.map((api) => ({
    name: String(api.name || api.model || 'judge'),
    model: String(api.extraBody && api.extraBody.model !== undefined ? api.extraBody.model : api.model || ''),
  }));
  const colors = new Map();
  for (const api of configured) {
    const name = String(api.name || api.model || 'judge');
    if (!colors.has(name)) colors.set(name, JUDGE_COLORS[colors.size % JUDGE_COLORS.length]);
  }
  const judgeText = (row, text) => paint(text, colors.get(row.name) || MUTED_COLOR);
  const countText = (row, value, suffix = '') => value > 0
    ? judgeText(row, value + suffix) : muted(value + suffix);
  const labelText = (row) => judgeText(row, row.name + '[' + (row.model || '模型未配置') + ']');
  const out = [];
  if (compact) {
    const total = available ? strong(window.total) : muted('未知');
    const reason = !key ? '（创建时间不可用）' : '';
    out.push('   裁判调用 ' + total + reason + '：' + (judges.length ? judges.map((row) =>
      (available ? countText(row, row.calls, '次') + ' ' : muted('未知') + ' ') + labelText(row)).join(' · ') : '暂无配置裁判'));
  } else {
    if (available) {
      out.push('   裁判调用（名称[请求模型]）：总计 ' + strong(window.total) + '（自 ' + stats.since + '）');
    } else {
      out.push('   裁判调用（名称[请求模型]）：' + muted('未知（' + (!key ? '窗口创建时间不可用，无法关联' :
        stats.error || '新版统计尚未启用') + '）'));
    }
    for (const row of judges) {
      out.push('     ' + labelText(row) + '：调用 ' + (available ? countText(row, row.calls) +
        ' / 成功 ' + countText(row, row.successes) + ' / 失败 ' + countText(row, row.failures) +
        ' / 未结算 ' + countText(row, row.unresolved) : muted('未知')));
    }
    if (!judges.length) out.push('     暂无配置裁判');
  }
  const history = window && window.history;
  if (history && history.total) {
    if (compact) {
      out.push('   ' + warning('历史确认裁决（不完整）') + strong(history.total) + '：' +
        history.judges.map((row) => countText(row, row.count, '次') + ' ' + judgeText(row, row.name)).join(' · '));
    } else {
      out.push('   ' + warning('历史确认裁决（不完整，模型未知）') + '：共 ' + strong(history.total));
      for (const row of history.judges) out.push('     ' + judgeText(row, row.name) + '：' + countText(row, row.count));
    }
  } else {
    out.push('   ' + warning('历史确认裁决（不完整）') + '：' + muted('暂无可确认记录'));
  }
  return out.flatMap((line) => wrapLine(line, columns));
}

function inspectSessionSource(session) {
  const isAcp = Boolean(session.isAcp || M.orca.isAcpCommand(session.cmd));
  const extRes = M.orca.readRuntimeState(session.pid, session.startedAt, {
    staleMs: Number(M.CFG.orcaStateStaleMs) > 0 ? Number(M.CFG.orcaStateStaleMs) : 15000,
  });
  const isOrca = isAcp || Boolean(extRes.ok && extRes.data && extRes.data.source === 'orca');
  return { isOrca, isAcp, extRes };
}

let orcaListCache = { checkedAt: 0, value: null, pending: null };
async function fetchOrcaListIfNeeded(inspected) {
  if (!inspected.some((item) => item.isOrca)) return null;
  const now = Date.now();
  if (orcaListCache.value && now - orcaListCache.checkedAt < 3000) return orcaListCache.value;
  if (orcaListCache.pending) return orcaListCache.pending;
  orcaListCache.pending = (async () => {
    try {
      return await M.orca.defaultCli.list(M.orca.resolveOrcaCliPath(M.CFG), 5000);
    } catch (e) {
      return { ok: false, code: 'cli_exception', error: e && e.message ? e.message : String(e) };
    }
  })();
  try {
    const value = await orcaListCache.pending;
    orcaListCache = { checkedAt: Date.now(), value, pending: null };
    return value;
  } finally {
    if (orcaListCache.pending) orcaListCache.pending = null;
  }
}

function summarizeOrcaTail(ext, orcaRow) {
  const text = (ext && ext.lastAssistantText) || (orcaRow && orcaRow.lastAssistantMessage) || '';
  const lines = String(text).split(/\r?\n/).map((l) => l.trim()).filter(Boolean);
  return lines.length ? lines[lines.length - 1].slice(0, 180) : '';
}

function orcaDisplayStatus(orcaMatch, ext, orcaRow, monEntry) {
  if (!ext) return '待重启接入';
  if (orcaMatch && orcaMatch.status === 'cli-unavailable') return 'Orca接口未就绪';
  if (orcaMatch && orcaMatch.status === 'conflict') return '身份冲突';
  if (orcaMatch && orcaMatch.status === 'unlisted') return '聊天未打开';
  if (monEntry && monEntry.hold === 'non-retryable-provider-error') return '需处理';
  return M.orca.orcaStatusLabel(ext, orcaRow, monEntry, null);
}

function formatReceiptSummary(receipt) {
  if (!receipt || !receipt.requestId) return '';
  const bits = [receipt.requestId];
  if (receipt.delivery) bits.push(receipt.delivery);
  if (receipt.status && receipt.status !== receipt.delivery) bits.push(receipt.status);
  return bits.join(' · ');
}

async function render() {
  const sessions = M.ompSessions();
  const status = readMonitorStatus();
  const stats = M.judgeStats.readStats(APP_DIR, 'omp', sessions, M.CFG.judgeApis);
  const inspected = sessions.map((s) => Object.assign({ session: s }, inspectSessionSource(s)));
  const orcaList = await fetchOrcaListIfNeeded(inspected);
  const columns = Math.max(20, (process.stdout.columns || 100) - 1);
  const compact = sessions.length * 10 + 5 > (process.stdout.rows || 30);
  const out = [];
  out.push('omp-rescue  ' + new Date().toLocaleTimeString() +
    '   read-only, refresh ' + Math.round(REFRESH_MS / 1000) + 's' +
    (ONCE ? '' : '   Ctrl+C to quit'));

  if (status) {
    const fresh = status.ageMs < 30000;
    out.push('monitor: ' + (fresh ? 'alive' : 'STALE') +
      ' (status written ' + ago(status.ageMs) + ' ago, pid ' + status.st.monitorPid + ')' +
      (status.st.dryRun ? '  [DRY RUN]' : '') +
      '   network: ' + networkLabel(status.st.network));
  } else {
    out.push('monitor: no status file - it may not be running');
  }
  if (compact) {
    out.push(...wrapLine('裁判调用范围：' + (stats.available ? '自 ' + stats.since : stats.error || '尚未启用'), columns));
    out.push(...wrapLine(warning('历史范围：各窗创建后、统计前的保留日志；不完整，模型未知'), columns));
  }
  out.push('');

  if (!sessions.length) {
    out.push('no live omp sessions');
  }

  // Serial on purpose: the supervisor also reads screens, and each read is a
  // powershell. Concurrent reads would stack those processes.
  for (const item of inspected) {
    const s = item.session;
    const monEntry = status && Array.isArray(status.st.sessions)
      ? status.st.sessions.find((x) => x.pid === s.pid && (!x.startedAt || !s.startedAt || x.startedAt === s.startedAt))
      : null;

    if (item.isOrca) {
      const ext = item.extRes.ok ? item.extRes.data : null;
      const orcaMatch = ext && ext.orcaSessionId
        ? M.orca.findMatchingOrcaRow(orcaList, ext.orcaSessionId)
        : { status: 'unlisted', row: null };
      const orcaRow = orcaMatch.row;
      const statusLabel = orcaDisplayStatus(orcaMatch, ext, orcaRow, monEntry);
      const line = ['[Orca] pid ' + String(s.pid).padEnd(7), '[' + statusLabel + ']'];
      if (ext && ext.model) line.push(ext.model);
      if (ext && ext.contextPct != null) line.push(ext.contextPct + '% ctx');
      out.push(shortLine(line.join(' '), columns));
      const details = [];
      const cwd = (ext && ext.cwd) || (monEntry && monEntry.cwd) || '';
      const title = (ext && ext.title) || (orcaRow && orcaRow.title) || (monEntry && monEntry.title) || '';
      const errMsg = ext && ext.lastStopReason === 'error' ? ext.lastErrorMessage : '';
      if (compact) {
        if (cwd) details.push(cwd);
        if (errMsg) details.push('ERROR ' + errMsg);
      } else {
        if (ext && ext.orcaSessionId) out.push(shortLine('   orca  ' + M.orca.formatOrcaAddress(ext.orcaSessionId), columns));
        if (cwd) out.push(shortLine('   cwd   ' + cwd, columns));
        if (title) out.push(shortLine('   task  ' + title, columns));
        if (errMsg) out.push(shortLine('   ERROR ' + errMsg, columns));
        const tail = summarizeOrcaTail(ext, orcaRow);
        if (tail) out.push(shortLine('   last  ' + tail, columns));
      }
      if (monEntry) {
        const bits = [monEntry.hold ? ('holding: ' + monEntry.hold) : 'no hold'];
        if (monEntry.sentInWindow) bits.push('sent ' + monEntry.sentInWindow + ' this hour');
        if (monEntry.stableForMs) bits.push('stable ' + ago(monEntry.stableForMs));
        const recSummary = formatReceiptSummary(monEntry.receipt);
        if (recSummary) bits.push('receipt: ' + recSummary);
        if (compact) details.push(bits.join('   '));
        else out.push(shortLine('   mon   ' + bits.join('   '), columns));
      }
      if (details.length) out.push(shortLine('   ' + details.join(' | '), columns));
      out.push(...judgeLines(s, stats, compact, columns));
      out.push('');
      continue;
    }

    const screen = await M.readScreen(s.pid);
    const line = ['[OMP]  pid ' + String(s.pid).padEnd(7)];
    if (!screen.ok) {
      line.push('screen unreadable: ' + screen.error);
      out.push(shortLine(line.join(' '), columns));
      out.push(...judgeLines(s, stats, compact, columns));
      out.push('');
      continue;
    }
    const info = M.statusBarInfo(screen.text);
    const busy = M.screenBusy(screen.text);
    const typing = M.userIsTyping(screen.text);
    const empty = M.screenEmpty(screen.text);
    const consoleless = M.screenConsoleless(screen.text);
    const err = M.screenErrorEvidence(screen.text);

    // An empty capture is an observation gap, not an idle session. Say so
    // explicitly so neither this viewer nor a screenshot can report [idle]
    // for a window that had no readable text at all.
    line.push(consoleless ? '[NO CONSOLE]' : empty ? '[SCREEN EMPTY]'
      : busy ? '[RUNNING]' : (typing.typing ? '[USER TYPING]' : err ? '[ERROR]   ' : '[idle]   '));
    if (info.model) line.push(info.model);
    if (info.contextPct != null) line.push(info.contextPct + '% ctx');
    out.push(shortLine(line.join(' '), columns));
    const details = [];
    if (empty) details.push(consoleless ? 'no console buffer (observation only)' : 'no visible screen text (observation only)');
    if (compact) {
      if (info.cwd) details.push(info.cwd);
      if (err) details.push('ERROR ' + err.line);
    } else {
      if (info.cwd) out.push(shortLine('   cwd   ' + info.cwd, columns));
      if (info.title) out.push(shortLine('   task  ' + info.title, columns));
      if (err) out.push(shortLine('   ERROR ' + err.line, columns));
      out.push(shortLine('   last  ' + (empty ? '(no readable text)' : lastMeaningfulLine(screen.text)), columns));
    }

    // What the monitor thinks about this session, if it is running.
    if (monEntry) {
      const bits = [];
      if (monEntry.hold) bits.push('holding: ' + monEntry.hold);
      else bits.push('no hold');
      if (monEntry.sentInWindow) bits.push('sent ' + monEntry.sentInWindow + ' this hour');
      if (monEntry.stableForMs) bits.push('stable ' + ago(monEntry.stableForMs));
      if (compact) details.push(bits.join('   '));
      else out.push(shortLine('   mon   ' + bits.join('   '), columns));
    }
    if (details.length) out.push(shortLine('   ' + details.join(' | '), columns));
    out.push(...judgeLines(s, stats, compact, columns));
    out.push('');
  }
  return out.join('\n');
}

// Keep raw monitor reasons in details; the table is for quick decisions.
const HOLD_LABELS = new Map(Object.entries({
  running: '等待运行结束', 'judged-complete': '裁判判定已完成', 'input-queued': '已有排队输入',
  'user-typing': '等待用户输入', 'screen-changing': '屏幕变化中', 'state-changing': '状态变化中',
  settling: '等待稳定', cooldown: '冷却中',
  'max-consecutive': '已达连续上限', 'window-limit': '已达时段上限', 'unproven-session': '待确认会话',
  'judge-disabled': '裁判已关闭', 'judge-unavailable': '裁判不可用', 'judge-failed': '裁判调用失败',
  offline: '网络不可用', 'screen-unreadable': '无法读屏', 'recheck-unreadable': '复查不可读',
  'screen-empty': '没有可读屏幕，仅观察',
  'non-retryable-provider-error': '请求被拒绝，需处理',
  'log-already-handled': '这条错误已处理',
  'became-busy': '已恢复运行', 'no-console': '无控制台',
  'desktop-rescue-disabled': '桌面救援已关闭', 'orca-rescue-disabled': 'Orca救援已关闭',
  'auto-retrying': '自动重试中', compacting: '上下文压缩中',
  'tools-running': '工具执行中', 'subagents-running': '子代理运行中',
  'waiting-approval': '等待用户授权', 'waiting-question': '等待用户回答',
  'waiting-plan': '等待确认计划', 'waiting-user': '等待用户操作',
  'user-aborted': '用户主动停止', 'user-new-message': '用户已发新消息',
  'orca-no-extension': '待重启接入扩展', 'orca-state-stale': '扩展心跳过期',
  'orca-state-unreadable': '扩展状态异常', 'orca-identity-conflict': '会话身份冲突',
  'orca-cli-unavailable': 'Orca接口未就绪', 'orca-session-unlisted': '聊天未打开',
  'orca-not-done': '等待聊天结束', 'orca-read-failed': '读取聊天失败',
  'orca-empty-transcript': '无可读内容',
  'rescue-queued': '救援已排队', 'rescue-running': '救援已恢复运行', 'rescue-verifying': '核验救援回执',
  'send-outcome-unknown': '上次发送结果未确认',
}));

async function renderJson() {
  const sessions = M.ompSessions();
  const status = readMonitorStatus();
  const stats = M.judgeStats.readStats(APP_DIR, 'omp', sessions, M.CFG.judgeApis);
  const inspected = sessions.map((s) => Object.assign({ session: s }, inspectSessionSource(s)));
  const orcaList = await fetchOrcaListIfNeeded(inspected);
  const rows = [];
  for (const item of inspected) {
    const s = item.session;
    const key = M.judgeStats.windowKey(s) || String(s.pid);
    const monEntry = status && Array.isArray(status.st.sessions)
      ? status.st.sessions.find((x) => x.pid === s.pid && (!x.startedAt || !s.startedAt || x.startedAt === s.startedAt))
      : null;

    // 9 columns: 来源, PID, 状态, 模型, 上下文, 工作目录, 任务, 监工, 裁判
    const cells = [item.isOrca ? 'Orca' : 'OMP', String(s.pid), '屏幕不可读', '—', '', '', '', '', ''];
    const details = [];
    let orcaSessionId = null;

    if (item.isOrca) {
      const ext = item.extRes.ok ? item.extRes.data : null;
      orcaSessionId = ext && ext.orcaSessionId ? ext.orcaSessionId : (monEntry && monEntry.orcaSessionId || null);
      const orcaMatch = orcaSessionId
        ? M.orca.findMatchingOrcaRow(orcaList, orcaSessionId)
        : (orcaList && !orcaList.ok ? { status: 'cli-unavailable', row: null } : { status: 'unattached', row: null });
      const orcaRow = orcaMatch.row;
      const cwd = (ext && ext.cwd) || (monEntry && monEntry.cwd) || '';
      const title = (ext && ext.title) || (orcaRow && orcaRow.title) || (monEntry && monEntry.title) || '';
      const model = (ext && ext.model) || (monEntry && monEntry.model) || '—';
      const ctxPct = ext && ext.contextPct != null ? ext.contextPct : (monEntry && monEntry.contextPct != null ? monEntry.contextPct : null);
      cells[2] = orcaDisplayStatus(orcaMatch, ext, orcaRow, monEntry);
      cells[3] = model || '—';
      cells[4] = ctxPct == null ? '' : ctxPct + '%';
      cells[5] = cwd;
      cells[6] = title;

      details.push('来源　Orca 原生聊天（ACP）');
      if (orcaSessionId) details.push('Orca ID　' + M.orca.formatOrcaAddress(orcaSessionId));
      if (cwd) details.push('目录　' + cwd);
      if (title) details.push('任务　' + title);
      if (!ext) {
        details.push('扩展　未检测到结构化状态（该聊天可能在安装扩展前启动，重启聊天即可接入）');
      } else {
        if (!item.extRes.fresh) details.push('扩展　心跳过期（' + ago(item.extRes.ageMs) + '前）');
        if (ext.retrying) details.push('状态　OMP 自动重试中（第 ' + (ext.retryAttempt || 1) + ' 次）' + (ext.retryError ? ' · ' + ext.retryError : ''));
        if (ext.compacting) details.push('状态　OMP 自动压缩上下文中');
        if (Array.isArray(ext.activeTools) && ext.activeTools.length > 0) {
          details.push('执行工具　' + ext.activeTools.map((t) => t.name).join('、'));
        }
        if ((ext.asyncJobsRunning || 0) > 0) details.push('后台子代理　' + ext.asyncJobsRunning + ' 个运行中');
        if (ext.waitingForUser) details.push('等待用户　' + (ext.waitingReason || 'prompt') + (ext.waitingDetail ? ' · ' + ext.waitingDetail : ''));
        if (ext.lastStopReason) details.push('上轮结束　' + ext.lastStopReason + (ext.lastErrorMessage ? ' · ' + ext.lastErrorMessage : ''));
        const tail = summarizeOrcaTail(ext, orcaRow);
        if (tail) details.push('最近输出　' + tail);
      }
      if (orcaMatch.status !== 'ok' && orcaMatch.status !== 'unattached') {
        const statusText = orcaMatch.status === 'cli-unavailable' ? '未就绪' :
          orcaMatch.status === 'conflict' ? '身份冲突' : '聊天未打开';
        const reasonText = orcaMatch.status === 'cli-unavailable' && orcaList
          ? (orcaList.error || orcaList.code || '不可用')
          : '';
        details.push('Orca 接口　' + statusText + (reasonText ? ' · ' + reasonText : ''));
      }

    } else {
      const screen = await M.readScreen(s.pid);
      if (!screen.ok) {
        details.push('来源　桌面 OMP 终端');
        details.push('屏幕不可读：' + screen.error);
      } else {
        const info = M.statusBarInfo(screen.text);
        const busy = M.screenBusy(screen.text);
        const typing = M.userIsTyping(screen.text);
        const empty = M.screenEmpty(screen.text);
        const consoleless = M.screenConsoleless(screen.text);
        const err = M.screenErrorEvidence(screen.text);
        const nonRetryable = monEntry && monEntry.hold === 'non-retryable-provider-error';
        // A window with no readable text is not idle: the screen is the only
        // evidence source, so call it an observation gap and never count it as
        // an idle turn that can be rescued.
        if (consoleless) cells[2] = '无控制台';
        else if (empty) cells[2] = '屏幕无正文';
        else cells[2] = busy ? '运行中' : typing.typing ? '正在输入' : nonRetryable ? '需处理' : err ? '报错' : '空闲';
        cells[3] = empty || consoleless ? '—' : (info.model || '—');
        cells[4] = empty || consoleless || info.contextPct == null ? '' : info.contextPct + '%';
        cells[5] = empty || consoleless || !info.cwd ? '' : info.cwd;
        cells[6] = empty || consoleless || !info.title ? '' : info.title;
        details.push('来源　桌面 OMP 终端');
        if (consoleless) details.push('屏幕　进程应答了控制台探测，但没有终端缓冲区（仅观察）。');
        else if (empty) details.push('屏幕　无可见正文：仅观察，不判定为空闲，也不会因此自动发送。');
        if (!empty && !consoleless) {
          if (info.cwd) details.push('目录　' + info.cwd);
          if (info.title) details.push('任务　' + info.title);
          if (err) details.push('错误　' + err.line);
          if (nonRetryable) details.push('需处理　服务端拒绝了这次请求；自动重试已跳过，请调整模型或上下文后手动继续。');
          details.push('最近一行　' + lastMeaningfulLine(screen.text));
        }
      }
    }

    if (monEntry) {
      const bits = [monEntry.hold || '无等待'];
      if (monEntry.sentInWindow) bits.push('本小时已发送 ' + monEntry.sentInWindow + ' 次');
      if (monEntry.stableForMs) bits.push('稳定 ' + ago(monEntry.stableForMs));
      cells[7] = (status.ageMs > 30000 ? '上次：' : '') + (HOLD_LABELS.get(monEntry.hold) || monEntry.hold || '观察中');
      details.push('监工　' + bits.join(' · '));
      const recSummary = formatReceiptSummary(monEntry.receipt);
      if (recSummary) details.push('救援回执　' + recSummary);
    }
    const window = stats.windows[M.judgeStats.windowKey(s)];
    cells[8] = window && window.available ? String(window.total) : '未知';
    if (window && window.history && window.history.total) {
      details.push('历史确认裁决（保留日志不完整，不计入上表）：' + window.history.judges.map(j => `${j.name} ${j.count} 次`).join(' · '));
    }
    rows.push({
      key,
      source: item.isOrca ? 'orca' : 'desktop',
      orcaSessionId,
      cells,
      detail: details.join('\n'),
      judge: window && window.available ? { available: true, since: stats.since, judges: window.judges } : null,
    });
  }
  return JSON.stringify({ rows, monitor: status ? status.st : null });
}

async function loop() {
  const text = await render();
  if (ONCE) { console.log(text); return; }
  process.stdout.write((process.stdout.isTTY ? '\u001b[2J\u001b[H' : '') + text + '\n');
  // Chain, not setInterval: a slow round must finish before the next is armed,
  // otherwise late screens stack on top of the next round.
  setTimeout(loop, REFRESH_MS);
}

// Direct `node sessions.js` still starts the loop. require() stays quiet so a
// test can stub ompSessions / readScreen and call render itself.
if (require.main === module) {
  if (JSON_MODE) renderJson().then((text) => process.stdout.write(text + '\n'))
    .catch((e) => { process.stderr.write(String(e && e.stack || e) + '\n'); process.exitCode = 1; });
  else loop();
}

module.exports = { render, renderJson, loop, judgeLines, HOLD_LABELS, orcaDisplayStatus };
