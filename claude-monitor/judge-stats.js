'use strict';

// Shared by the two supervisors and their read-only viewers. Only a supervisor
// opens a tracker; viewers read the ledger and explicitly incomplete old logs.
const fs = require('fs');
const path = require('path');
const LEDGER = 'judge-stats.json';
const archives = /^monitor-\d{4}-\d{2}-\d{2}T\d{2}-\d{2}-\d{2}-\d{3}Z\.log$/;
const historyCache = new Map();

function epoch(value) {
  if (typeof value === 'number') return Number.isFinite(value) && value > 0 ? value : null;
  if (typeof value !== 'string' || !value) return null;
  const dotnet = value.match(/^\/Date\((\d+)(?:[+-]\d+)?\)\/$/);
  const n = dotnet ? Number(dotnet[1]) : Date.parse(value);
  return Number.isFinite(n) && n > 0 ? n : null;
}

function windowKey(identity) {
  const started = identity && epoch(identity.startedAt);
  const pid = identity && Number(identity.pid);
  if (!started || !Number.isSafeInteger(pid) || pid <= 0) return null;
  return JSON.stringify([pid, started, identity.sessionId || '', identity.procStart || '']);
}

function judgeKey(name, model) { return JSON.stringify([name, model]); }

function load(appDir) {
  try {
    const data = JSON.parse(fs.readFileSync(path.join(appDir, LEDGER), 'utf8'));
    if (data.version !== 1 || !epoch(data.trackingStartedAt) || !data.windows ||
        typeof data.windows !== 'object' || Array.isArray(data.windows)) {
      throw new Error('账本格式无效');
    }
    for (const entry of Object.values(data.windows)) {
      if (!entry || !entry.judges || typeof entry.judges !== 'object') throw new Error('窗口记录无效');
      for (const row of Object.values(entry.judges)) {
        if (!row || typeof row.name !== 'string' || typeof row.model !== 'string' ||
            ![row.calls, row.successes, row.failures].every(n => Number.isSafeInteger(n) && n >= 0) ||
            row.successes + row.failures > row.calls) throw new Error('裁判计数无效');
      }
    }
    return { data, error: null, missing: false };
  } catch (e) {
    return { data: null, error: e.code === 'ENOENT' ? '新版统计尚未启用' : '统计账本不可读：' + e.message,
      missing: e.code === 'ENOENT' };
  }
}

function openTracker(appDir) {
  const loaded = load(appDir);
  let data = loaded.data;
  let error = loaded.missing ? null : loaded.error;
  if (!data && loaded.missing) {
    data = { version: 1, trackingStartedAt: new Date().toISOString(), windows: {} };
  }
  const file = path.join(appDir, LEDGER);
  const temp = file + '.tmp-' + process.pid;
  function save() {
    if (!data) return false;
    try {
      fs.writeFileSync(temp, JSON.stringify(data) + '\n', 'utf8');
      fs.renameSync(temp, file);
      error = null;
      return true;
    } catch (e) {
      error = '统计账本写入失败：' + e.message;
      try { fs.unlinkSync(temp); } catch (_) {}
      return false;
    }
  }
  if (loaded.missing) save();
  return {
    get error() { return error; },
    start(identity, judge) {
      const key = windowKey(identity);
      if (!data || !key) return null;
      const name = String(judge.name || judge.model || 'judge');
      const model = String(judge.model || '');
      if (!data.windows[key]) {
        data.windows[key] = { pid: Number(identity.pid), startedAt: epoch(identity.startedAt),
          sessionId: identity.sessionId || '', procStart: identity.procStart || '', judges: {} };
      }
      const entry = data.windows[key];
      const jkey = judgeKey(name, model);
      if (!entry.judges[jkey]) entry.judges[jkey] = { name, model, calls: 0, successes: 0, failures: 0, lastAt: null };
      const row = entry.judges[jkey];
      row.calls++;
      row.lastAt = new Date().toISOString();
      save();
      return { row, finished: false };
    },
    finish(token, ok) {
      if (!token || token.finished) return;
      token.finished = true;
      if (ok === true) token.row.successes++;
      else token.row.failures++;
      save();
    },
  };
}

function readHistory(appDir, kind) {
  let files;
  try {
    files = fs.readdirSync(appDir).filter(name => name === 'monitor.log' || archives.test(name)).sort();
    const signature = files.map(name => {
      const stat = fs.statSync(path.join(appDir, name));
      return [name, stat.ino, stat.size, stat.mtimeMs].join(':');
    }).join('|');
    const cacheKey = appDir + ':' + kind;
    const cached = historyCache.get(cacheKey);
    if (cached && cached.signature === signature) return cached.events;
    const events = [];
    const seen = new Set();
    for (const file of files) {
      const text = fs.readFileSync(path.join(appDir, file), 'utf8');
      // A log append/rotation can race a refresh; only consume complete lines.
      const lines = text.split('\n');
      lines.pop();
      for (const raw of lines) {
        const line = raw.replace(/\r$/, '');
        let match;
        if (kind === 'omp') {
          match = line.match(/^\[([^\]]+)\] pid (\d+) judge (.+?) -> cutoff=(true|false)$/);
          if (!match) continue;
          const at = epoch(match[1]);
          if (at && !seen.has(line)) events.push({ at, pid: Number(match[2]), name: match[3] });
        } else {
          match = line.match(/^\[([^\]]+)\] (?:screen )?judge (\S+) rejected cutoff for ([0-9a-f]{8}): /i);
          if (!match) continue;
          const at = epoch(match[1]);
          if (at && !seen.has(line)) events.push({ at, prefix: match[3].toLowerCase(), name: match[2] });
        }
        seen.add(line);
      }
    }
    historyCache.set(cacheKey, { signature, events });
    return events;
  } catch (_) {
    // A renamed archive is retried next refresh; never reuse stale totals as
    // if they were a complete history. The UI already labels this as partial.
    return [];
  }
}

function readStats(appDir, kind, identities, configs) {
  const loaded = load(appDir);
  const data = loaded.data;
  const result = { available: !!data, since: data ? data.trackingStartedAt : null,
    error: loaded.error, windows: {} };
  const before = data ? epoch(data.trackingStartedAt) : Infinity;
  const events = readHistory(appDir, kind);
  const prefixCounts = new Map();
  for (const identity of identities) {
    if (!identity.sessionId) continue;
    const prefix = identity.sessionId.slice(0, 8).toLowerCase();
    prefixCounts.set(prefix, (prefixCounts.get(prefix) || 0) + 1);
  }
  for (const identity of identities) {
    const key = windowKey(identity);
    if (!key) continue;
    const entry = data && data.windows[key];
    const rows = new Map();
    for (const api of configs || []) {
      const model = String(api.extraBody && api.extraBody.model !== undefined ? api.extraBody.model : api.model || '');
      const name = String(api.name || api.model || 'judge');
      const count = data ? 0 : null;
      rows.set(judgeKey(name, model), { name, model, calls: count, successes: count, failures: count, unresolved: count, lastAt: null });
    }
    if (entry) {
      for (const [jkey, row] of Object.entries(entry.judges)) {
        rows.set(jkey, Object.assign({}, row, { unresolved: row.calls - row.successes - row.failures }));
      }
    }
    const judges = Array.from(rows.values());
    const history = { total: 0, judges: [], lastAt: null };
    const counts = new Map();
    const started = epoch(identity.startedAt);
    const prefix = identity.sessionId ? identity.sessionId.slice(0, 8).toLowerCase() : null;
    for (const event of events) {
      if (event.at < started || event.at >= before) continue;
      if (kind === 'omp' ? event.pid !== Number(identity.pid) :
          (!prefix || prefixCounts.get(prefix) !== 1 || event.prefix !== prefix)) continue;
      counts.set(event.name, (counts.get(event.name) || 0) + 1);
      history.total++;
      if (!history.lastAt || event.at > epoch(history.lastAt)) history.lastAt = new Date(event.at).toISOString();
    }
    history.judges = Array.from(counts, ([name, count]) => ({ name, count }));
    result.windows[key] = { available: !!data, total: data ? judges.reduce((n, row) => n + row.calls, 0) : null, judges, history };
  }
  return result;
}

module.exports = { openTracker, windowKey, readStats };
