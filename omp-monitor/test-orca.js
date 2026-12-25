#!/usr/bin/env node
'use strict';

// Offline Orca ACP policy, receipt, config-store, and sessions-view tests.
// All state lives under OS temp; the official CLI, user Orca profile, and every
// live chat are replaced with deterministic fakes.
const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const O = require('./orca.js');
const configStore = require('./config-store.js');
const sessionsView = require('./sessions.js');

let passed = 0;
function test(name, fn) {
  try { fn(); passed++; console.log('PASS ' + name); }
  catch (e) { console.error('FAIL ' + name + ': ' + (e && e.stack || e)); process.exitCode = 1; }
}
async function testAsync(name, fn) {
  try { await fn(); passed++; console.log('PASS ' + name); }
  catch (e) { console.error('FAIL ' + name + ': ' + (e && e.stack || e)); process.exitCode = 1; }
}

const NOW = 1_800_000_000_000;
const PID = 31415;
const STARTED = NOW - 60_000;
const ORCA_ID = 'session_12345678';

function snapshot(overrides = {}) {
  return Object.assign({
    version: 1,
    pid: PID,
    processStartedAt: STARTED,
    source: 'orca',
    orcaSessionId: ORCA_ID,
    orcaSpawnToken: 'spawn-token',
    ompSessionId: 'omp-native-session',
    cwd: 'E:/project',
    title: 'Example task',
    model: 'any/any',
    contextPct: 30,
    turnSeq: 2,
    observedActivity: true,
    inTurn: false,
    turnStartedAt: NOW - 20_000,
    lastActivityAt: NOW - 10_000,
    lastEvent: 'agent_end',
    lastPromptText: 'Do the task thoroughly',
    lastPromptIsRescue: false,
    retrying: false,
    retryAttempt: 0,
    retryError: '',
    compacting: false,
    activeTools: [],
    pendingToolApprovals: 0,
    pendingPlanReview: false,
    waitingForUser: false,
    waitingReason: null,
    waitingDetail: '',
    asyncJobsRunning: 0,
    isIdle: true,
    hasPendingMessages: false,
    lastStopReason: 'error',
    lastStopWasAborted: false,
    lastErrorMessage: 'the provider stream error (stream_read_error): unexpected EOF',
    lastAssistantText: 'I will now finish the requested implementation and verify it.',
    lastStopAt: NOW - 10_000,
    lastStopTurnSeq: 2,
    updatedAt: new Date(NOW).toISOString(),
    updatedAtMs: NOW,
  }, overrides);
}

function makeHarness(overrides = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'omp-monitor-orca-'));
  const ext = snapshot(overrides.snapshot || {});
  const stateFile = path.join(dir, PID + '.json');
  if (overrides.noState !== true) fs.writeFileSync(stateFile, JSON.stringify(ext), 'utf8');
  const states = new Map();
  const holds = [];
  const sent = [];
  const waitCalls = [];
  let now = NOW;
  const baseRow = { orcaSessionId: ORCA_ID, kind: 'chat', agent: 'omp', state: 'done', title: 'Example task', updatedAt: NOW };
  const cli = {
    wait: overrides.wait || (async (_cliPath, reqId) => {
      waitCalls.push(reqId);
      return { ok: true, status: 'timed_out', stage: 'queued' };
    }),
    read: overrides.read || (async () => ({ ok: true, state: 'done', limited: false, entries: [
      { kind: 'message', role: 'assistant', text: 'I will now finish the requested implementation and verify it.' },
    ] })),
    show: overrides.show || (async () => ({ ok: true, kind: 'chat', orcaSessionId: ORCA_ID,
      places: [{ kind: 'chat', state: 'done', paneKey: 'pane-key' }] })),
    send: overrides.send || (async (_cliPath, id, text) => {
      sent.push({ id, text });
      return { ok: true, status: 'accepted', receipt: { requestId: 'receipt-001', delivery: 'admitted_submitted', orcaSessionId: id } };
    }),
  };
  const deps = {
    cfg: Object.assign({
      orcaStateStaleMs: 15000,
      orcaReceiptStaleMs: 90000,
      orcaRescueEnabled: true,
      logEvidenceEnabled: false,
      logEvidenceMaxAgeMs: 86400000,
      idleErrorMs: 1000,
      screenStableMs: 1000,
      hotWindowMs: 600000,
      hotStableMs: 500,
      maxConsecutive: 3,
      maxSendsPerWindow: 12,
      minSendGapMs: 1000,
      cooldownMs: 20000,
      judgeEnabled: true,
      judgeMaxFailures: 3,
      judgeCooldownMs: 300000,
      message: 'continue',
      orcaCliPath: 'fake-orca.exe',
      dryRun: false,
    }, overrides.cfg || {}),
    stateDir: dir,
    getState(pid) {
      if (!states.has(pid)) states.set(pid, {
        fingerprint: null, fingerprintAt: 0, sentCount: 0, sendTimes: [], lastSentAt: 0,
        judgeVerdict: null, judgedFingerprint: null, judgeFailures: 0, judgeGaveUpAt: 0,
        proven: false, provenBy: null, firstFingerprint: null, hotUntil: 0,
        busySinceLastSend: true, pendingReceipt: null,
      });
      return states.get(pid);
    },
    noteHold(st, pid, reason, detail) { st.hold = { reason, detail }; holds.push({ pid, reason, detail }); },
    clearHold(st) { st.hold = null; },
    sendsInWindow(st) { st.sendTimes = st.sendTimes.filter(t => t >= now - 3_600_000); return st.sendTimes.length; },
    judge: overrides.judge || (async () => ({ ok: true, cutoff: true, judge: 'test', tried: [] })),
    networkReady: overrides.networkReady || (() => ({ ok: true, detail: 'offline stub' })),
    lastLoggedTurnError: overrides.lastLoggedTurnError || (() => null),
    log: () => {},
    errorPatterns: [
      { re: /stream_read_error/i, kind: 'stream_read_error' },
      { re: /unexpected EOF/i, kind: 'unexpected_eof' },
    ],
    orcaList: overrides.orcaList || { ok: true, agents: [baseRow] },
    duplicateOrcaIds: overrides.duplicateOrcaIds || new Set(),
    cli,
    nowFn: () => now,
    readStateFn(pid, processStartedAt) {
      return O.readRuntimeState(pid, processStartedAt, { stateDir: dir, staleMs: deps.cfg.orcaStateStaleMs, now });
    },
  };
  const session = { pid: PID, startedAt: STARTED, CreationDate: '/Date(' + STARTED + ')/', cmd: 'omp.exe acp', isAcp: true };
  return {
    dir, ext, stateFile, states, holds, sent, waitCalls, deps, session, cli,
    setNow(value) {
      now = value;
      ext.updatedAtMs = value;
      ext.updatedAt = new Date(value).toISOString();
      fs.writeFileSync(stateFile, JSON.stringify(ext), 'utf8');
    },
    setSnapshot(patch, updatedAtMs = now) {
      Object.assign(ext, patch, { updatedAtMs, updatedAt: new Date(updatedAtMs).toISOString() });
      fs.writeFileSync(stateFile, JSON.stringify(ext), 'utf8');
    },
    async poll() { return O.evaluateOrcaSession(session, deps); },
    cleanup() { fs.rmSync(dir, { recursive: true, force: true }); },
  };
}

async function pollUntilStable(h, advanceMs = 5000) {
  await h.poll();
  h.setNow(NOW + advanceMs);
  return h.poll();
}

(async () => {
  test('accepts only a valid Orca session address and unique chat row', () => {
    assert.strictEqual(O.isValidOrcaSessionId(ORCA_ID), true);
    assert.strictEqual(O.isValidOrcaSessionId('bad/id'), false);
    assert.strictEqual(O.isValidOrcaSessionId('short'), false);
    assert.strictEqual(O.formatOrcaAddress(ORCA_ID), 'orca_session_id:' + ORCA_ID);
    assert.strictEqual(O.findMatchingOrcaRow({ ok: true, agents: [
      { orcaSessionId: ORCA_ID, kind: 'chat', agent: 'omp', state: 'done' },
    ] }, ORCA_ID).status, 'ok');
    assert.strictEqual(O.findMatchingOrcaRow({ ok: true, agents: [
      { orcaSessionId: ORCA_ID, kind: 'terminal', agent: 'omp', state: 'done' },
    ] }, ORCA_ID).status, 'unlisted');
    assert.strictEqual(O.findMatchingOrcaRow({ ok: true, agents: [
      { orcaSessionId: ORCA_ID, kind: 'chat', agent: 'omp', state: 'done' },
      { orcaSessionId: ORCA_ID, kind: 'chat', agent: 'omp', state: 'done' },
    ] }, ORCA_ID).status, 'conflict');
  });

  test('parses Orca JSON success, wait exit-code 2 timed_out, and error envelopes', () => {
    const ok = O.parseOrcaCliJson(JSON.stringify({ id: 'local', ok: true, result: { agents: [] } }), '', 0);
    assert.strictEqual(ok.ok, true);
    assert.deepStrictEqual(ok.result.agents, []);
    const waitTimeout = O.parseOrcaCliJson(
      JSON.stringify({ id: 'local', ok: true, result: { status: 'timed_out', stage: 'turn_running' } }), '', 2
    );
    assert.strictEqual(waitTimeout.ok, true);
    assert.strictEqual(waitTimeout.result.status, 'timed_out');
    assert.strictEqual(waitTimeout.result.stage, 'turn_running');
    const waitUnproven = O.parseOrcaCliJson(
      JSON.stringify({ id: 'local', ok: true, result: { status: 'unproven', reason: 'receipt_unavailable' } }), '', 1
    );
    assert.strictEqual(waitUnproven.ok, true);
    assert.strictEqual(waitUnproven.result.status, 'unproven');
    const fail = O.parseOrcaCliJson(JSON.stringify({ id: 'local', ok: false, error: { code: 'runtime_unavailable', message: 'closed', data: { orchestrationRequestId: 'req-9' } } }), '', 1);
    assert.strictEqual(fail.ok, false);
    assert.strictEqual(fail.code, 'runtime_unavailable');
    assert.strictEqual(fail.data.orchestrationRequestId, 'req-9');
    const invalid = O.parseOrcaCliJson('garbage', '', 0);
    assert.strictEqual(invalid.code, 'invalid_cli_output');
  });

  test('judge payload excludes user prompts and error bodies, includes standalone and nested tools', () => {
    const text = O.buildOrcaJudgeText({ ok: true, entries: [
      { kind: 'message', role: 'user', text: 'private user question' },
      { kind: 'error', text: 'private access token abc' },
      { kind: 'tool', name: 'read', state: 'completed' },
      { kind: 'message', role: 'assistant', text: 'I will continue the implementation.', tools: [{ name: 'bash', state: 'done' }] },
    ] }, snapshot());
    assert(text.includes('I will continue'));
    assert(text.includes('[tool read: completed]'));
    assert(text.includes('[tool bash: done]'));
    assert(!text.includes('private user question'));
    assert(!text.includes('private access token'));
  });

  test('inspectReadEntries catches short new user message, unprocessed continue, and pending prompts', () => {
    const ext = snapshot({ lastPromptText: 'Do the task thoroughly' });
    const shortNew = O.inspectReadEntries({ ok: true, entries: [
      { kind: 'message', role: 'user', text: 'Do' },
    ] }, ext, 'continue');
    assert.strictEqual(shortNew.userNewMessage, true);
    const sameObserved = O.inspectReadEntries({ ok: true, entries: [
      { kind: 'message', role: 'user', text: 'Do the task thoroughly' },
    ] }, ext, 'continue');
    assert.strictEqual(sameObserved.userNewMessage, false);
    const unprocessedRescue = O.inspectReadEntries({ ok: true, entries: [
      { kind: 'message', role: 'user', text: 'continue' },
    ] }, ext, 'continue');
    assert.strictEqual(unprocessedRescue.userNewMessage, true);
    const pendingAsk = O.inspectReadEntries({ ok: true, entries: [
      { kind: 'question', text: 'Confirm target?', pending: true },
    ] }, ext, 'continue');
    assert.strictEqual(pendingAsk.waitingUser, true);
    assert.strictEqual(pendingAsk.waitingReason, 'waiting-question');
  });

  await testAsync('confirmed provider error sends once through injected official CLI and stores receipt', async () => {
    const h = makeHarness();
    try {
      const first = await h.poll();
      assert.strictEqual(first.hold, 'state-changing');
      h.setNow(NOW + 5000);
      const second = await h.poll();
      assert.strictEqual(h.sent.length, 1);
      assert.strictEqual(h.sent[0].id, ORCA_ID);
      assert.strictEqual(h.sent[0].text, 'continue');
      assert.strictEqual(second.verdict, 'error:stream_read_error');
      assert.strictEqual(second.receipt.requestId, 'receipt-001');
      assert(h.deps.getState(PID).pendingReceipt);
    } finally { h.cleanup(); }
  });

  await testAsync('active lifecycle states all block rescue', async () => {
    const cases = [
      [{ retrying: true, retryAttempt: 4, inTurn: true }, 'auto-retrying'],
      [{ compacting: true, inTurn: true }, 'compacting'],
      [{ activeTools: [{ id: 't1', name: 'bash', startedAt: NOW }] }, 'tools-running'],
      [{ asyncJobsRunning: 2 }, 'subagents-running'],
      [{ inTurn: true, isIdle: false }, 'running'],
      [{ pendingToolApprovals: 1, waitingForUser: true, waitingReason: 'tool_approval' }, 'waiting-approval'],
      [{ pendingPlanReview: true, waitingForUser: true, waitingReason: 'plan_review' }, 'waiting-plan'],
      [{ waitingForUser: true, waitingReason: 'ask' }, 'waiting-question'],
      [{ hasPendingMessages: true }, 'input-queued'],
      [{ lastStopReason: 'aborted', lastStopWasAborted: true }, 'user-aborted'],
    ];
    for (const [patch, expectedHold] of cases) {
      const h = makeHarness({ snapshot: patch });
      try {
        const result = await h.poll();
        assert.strictEqual(result.hold, expectedHold, 'expected ' + expectedHold + ', got ' + result.hold);
        assert.strictEqual(h.sent.length, 0);
      } finally { h.cleanup(); }
    }
  });

  await testAsync('cold/resumed unproven session never triggers rescue', async () => {
    const h = makeHarness({ snapshot: { observedActivity: false, turnSeq: 0, lastStopReason: 'error' } });
    try {
      const result = await pollUntilStable(h);
      assert.strictEqual(result.hold, 'unproven-session');
      assert.strictEqual(h.sent.length, 0);
    } finally { h.cleanup(); }
  });

  await testAsync('missing, stale, or PID-reused extension snapshot fails closed', async () => {
    const missing = makeHarness({ noState: true });
    try { assert.strictEqual((await missing.poll()).hold, 'orca-no-extension'); assert.strictEqual(missing.sent.length, 0); }
    finally { missing.cleanup(); }
    const stale = makeHarness({ snapshot: { updatedAtMs: NOW - 30000, updatedAt: new Date(NOW - 30000).toISOString() } });
    try { assert.strictEqual((await stale.poll()).hold, 'orca-state-stale'); assert.strictEqual(stale.sent.length, 0); }
    finally { stale.cleanup(); }
    const reused = makeHarness({ snapshot: { processStartedAt: STARTED - 5000 } });
    try { assert.strictEqual((await reused.poll()).hold, 'orca-state-unreadable'); assert.strictEqual(reused.sent.length, 0); }
    finally { reused.cleanup(); }
  });

  await testAsync('identity conflict, unlisted chat, CLI unavailable, show places!=1, and non-done row all fail closed', async () => {
    const invalid = makeHarness({ snapshot: { orcaSessionId: null } });
    try { assert.strictEqual((await invalid.poll()).hold, 'orca-identity-conflict'); assert.strictEqual(invalid.sent.length, 0); }
    finally { invalid.cleanup(); }

    const duplicate = makeHarness({ duplicateOrcaIds: new Set([ORCA_ID]) });
    try { assert.strictEqual((await duplicate.poll()).hold, 'orca-identity-conflict'); assert.strictEqual(duplicate.sent.length, 0); }
    finally { duplicate.cleanup(); }

    const dupList = makeHarness({ orcaList: { ok: true, agents: [
      { orcaSessionId: ORCA_ID, kind: 'chat', agent: 'omp', state: 'done' },
      { orcaSessionId: ORCA_ID, kind: 'chat', agent: 'omp', state: 'done' },
    ] } });
    try { assert.strictEqual((await dupList.poll()).hold, 'orca-identity-conflict'); assert.strictEqual(dupList.sent.length, 0); }
    finally { dupList.cleanup(); }

    const workingRow = makeHarness({ orcaList: { ok: true, agents: [{ orcaSessionId: ORCA_ID, kind: 'chat', agent: 'omp', state: 'working' }] } });
    try { assert.strictEqual((await workingRow.poll()).hold, 'running'); assert.strictEqual(workingRow.sent.length, 0); }
    finally { workingRow.cleanup(); }

    const missing = makeHarness({ orcaList: { ok: true, agents: [] } });
    try { assert.strictEqual((await pollUntilStable(missing)).hold, 'orca-session-unlisted'); assert.strictEqual(missing.sent.length, 0); }
    finally { missing.cleanup(); }

    const cliDown = makeHarness({ orcaList: { ok: false, code: 'runtime_unavailable', error: 'Orca is not running' } });
    try { assert.strictEqual((await pollUntilStable(cliDown)).hold, 'orca-cli-unavailable'); assert.strictEqual(cliDown.sent.length, 0); }
    finally { cliDown.cleanup(); }

    const nonDone = makeHarness({ orcaList: { ok: true, agents: [{ orcaSessionId: ORCA_ID, kind: 'chat', agent: 'omp', state: 'starting' }] } });
    try { assert.strictEqual((await pollUntilStable(nonDone)).hold, 'orca-not-done'); assert.strictEqual(nonDone.sent.length, 0); }
    finally { nonDone.cleanup(); }

    const multiPlace = makeHarness({ show: async () => ({
      ok: true, kind: 'chat', orcaSessionId: ORCA_ID,
      places: [{ kind: 'chat', state: 'done' }, { kind: 'chat', state: 'done' }],
    }) });
    try { assert.strictEqual((await pollUntilStable(multiPlace)).hold, 'orca-identity-conflict'); assert.strictEqual(multiPlace.sent.length, 0); }
    finally { multiPlace.cleanup(); }
  });

  await testAsync('worker log error does not bypass judge, while main provider log error confirms rescue', async () => {
    let judgeAsked = 0;
    const workerH = makeHarness({
      cfg: { logEvidenceEnabled: true },
      snapshot: { lastStopReason: 'stop', lastErrorMessage: null },
      lastLoggedTurnError: () => ({ at: NOW - 15_000, errorMessage: 'worker timed out', provider: 'worker', isWorker: true }),
      judge: async () => { judgeAsked += 1; return { ok: true, cutoff: false, judge: 'fixture', tried: [] }; },
    });
    try {
      const res = await pollUntilStable(workerH);
      assert.strictEqual(res.hold, 'judged-complete');
      assert.strictEqual(res.workerError, 'worker timed out');
      assert.strictEqual(judgeAsked, 1);
      assert.strictEqual(workerH.sent.length, 0);
    } finally { workerH.cleanup(); }

    const mainH = makeHarness({
      cfg: { logEvidenceEnabled: true },
      snapshot: { lastStopReason: 'stop', lastErrorMessage: null },
      lastLoggedTurnError: () => ({ at: NOW - 15_000, errorMessage: 'stream_read_error', provider: 'any', isWorker: false }),
      judge: async () => { throw new Error('hard main provider log error must not call judge'); },
    });
    try {
      const res = await pollUntilStable(mainH);
      assert.strictEqual(res.verdict, 'error:stream_read_error');
      assert.strictEqual(res.errorFromLog, true);
      assert.strictEqual(mainH.sent.length, 1);
    } finally { mainH.cleanup(); }
  });

  await testAsync('ambiguous judge false blocks send; judge true sends only after clean recheck', async () => {
    const complete = makeHarness({
      snapshot: { lastStopReason: 'stop', lastErrorMessage: null, lastAssistantText: 'Task completed successfully.' },
      judge: async () => ({ ok: true, cutoff: false, judge: 'fixture', tried: [] }),
    });
    try {
      const res = await pollUntilStable(complete);
      assert.strictEqual(res.hold, 'judged-complete');
      assert.strictEqual(complete.sent.length, 0);
    } finally { complete.cleanup(); }

    const cut = makeHarness({
      snapshot: { lastStopReason: 'stop', lastErrorMessage: null, lastAssistantText: 'Now I will edit the file and run tests.' },
      judge: async () => ({ ok: true, cutoff: true, judge: 'fixture', tried: [] }),
    });
    try {
      const res = await pollUntilStable(cut);
      assert.strictEqual(res.verdict, 'judge:cutoff');
      assert.strictEqual(cut.sent.length, 1);
    } finally { cut.cleanup(); }
  });

  await testAsync('pre-send recheck stops send if session became busy or user replied during judge', async () => {
    const busyDuringJudge = makeHarness({
      snapshot: { lastStopReason: 'stop', lastErrorMessage: null, lastAssistantText: 'I will now inspect the result.' },
      judge: async () => {
        busyDuringJudge.setSnapshot({ inTurn: true, isIdle: false, lastEvent: 'agent_start' }, NOW + 5000);
        return { ok: true, cutoff: true, judge: 'fixture', tried: [] };
      },
    });
    try {
      const res = await pollUntilStable(busyDuringJudge);
      assert.strictEqual(res.hold, 'became-busy');
      assert.strictEqual(busyDuringJudge.sent.length, 0);
    } finally { busyDuringJudge.cleanup(); }

    let reads = 0;
    const userReplied = makeHarness({
      snapshot: { lastStopReason: 'stop', lastErrorMessage: null, lastAssistantText: 'I will now inspect the result.' },
      read: async () => {
        reads += 1;
        return reads === 1
          ? { ok: true, state: 'done', entries: [{ kind: 'message', role: 'assistant', text: 'I will now inspect the result.' }] }
          : { ok: true, state: 'done', entries: [{ kind: 'message', role: 'user', text: 'Wait, change plan' }] };
      },
      judge: async () => ({ ok: true, cutoff: true, judge: 'fixture', tried: [] }),
    });
    try {
      const res = await pollUntilStable(userReplied);
      assert.strictEqual(res.hold, 'user-new-message');
      assert.strictEqual(userReplied.sent.length, 0);
    } finally { userReplied.cleanup(); }
  });

  await testAsync('pending receipt handles turn_running, blockedOn precedence, queued, done, and unproven', async () => {
    const running = makeHarness();
    try {
      const st = running.deps.getState(PID);
      st.sentCount = 2;
      st.pendingReceipt = { requestId: 'req-run', delivery: 'admitted_submitted', orcaSessionId: ORCA_ID, sentAt: NOW - 5000 };
      running.cli.wait = async () => ({ ok: true, status: 'timed_out', stage: 'turn_running' });
      const res = await running.poll();
      assert.strictEqual(res.hold, 'rescue-running');
      assert.strictEqual(st.sentCount, 0);
      assert.strictEqual(running.sent.length, 0);
    } finally { running.cleanup(); }

    const blocked = makeHarness();
    try {
      const st = blocked.deps.getState(PID);
      st.pendingReceipt = { requestId: 'req-blk', delivery: 'admitted_submitted', orcaSessionId: ORCA_ID, sentAt: NOW - 5000 };
      blocked.cli.wait = async () => ({ ok: true, status: 'timed_out', stage: 'turn_running', blockedOn: 'permission' });
      const res = await blocked.poll();
      assert.strictEqual(res.hold, 'waiting-approval');
      assert.strictEqual(blocked.sent.length, 0);
    } finally { blocked.cleanup(); }

    const queued = makeHarness();
    try {
      const st = queued.deps.getState(PID);
      st.pendingReceipt = { requestId: 'req-q', delivery: 'admitted_queued', orcaSessionId: ORCA_ID, sentAt: NOW - 5000 };
      queued.cli.wait = async () => ({ ok: true, status: 'timed_out', stage: 'queued' });
      const res = await queued.poll();
      assert.strictEqual(res.hold, 'rescue-queued');
      assert.strictEqual(queued.sent.length, 0);
    } finally { queued.cleanup(); }

    const done = makeHarness();
    try {
      const st = done.deps.getState(PID);
      st.sentCount = 2;
      st.pendingReceipt = { requestId: 'req-done', delivery: 'admitted_submitted', orcaSessionId: ORCA_ID, sentAt: NOW - 5000 };
      done.cli.wait = async () => ({ ok: true, status: 'done', outcome: 'success', turn: 'own' });
      const res = await done.poll();
      assert.strictEqual(st.pendingReceipt, null);
      assert.strictEqual(st.sentCount, 0);
      assert.strictEqual(res.hold, 'state-changing');
    } finally { done.cleanup(); }

    const unproven = makeHarness();
    try {
      const st = unproven.deps.getState(PID);
      st.pendingReceipt = { requestId: 'req-u', delivery: 'admitted_submitted', orcaSessionId: ORCA_ID, sentAt: NOW - 5000 };
      unproven.cli.wait = async () => ({ ok: true, status: 'unproven', reason: 'receipt_unavailable' });
      await unproven.poll();
      assert.strictEqual(st.pendingReceipt, null);
    } finally { unproven.cleanup(); }
  });

  await testAsync('unknown send outcome never resends blindly and reads receipt on next poll', async () => {
    let sendCount = 0;
    const withReqId = makeHarness({
      send: async () => {
        sendCount += 1;
        return { ok: false, code: 'operation_unknown', error: 'may have been accepted', data: { orchestrationRequestId: 'req-unknown-1' } };
      },
      wait: async (_cli, reqId) => {
        withReqId.waitCalls.push(reqId);
        return { ok: true, status: 'timed_out', stage: 'turn_running' };
      },
    });
    try {
      const first = await pollUntilStable(withReqId);
      assert.strictEqual(first.hold, 'send-outcome-unknown');
      assert.strictEqual(sendCount, 1);
      withReqId.setNow(NOW + 9000);
      const second = await withReqId.poll();
      assert.strictEqual(second.hold, 'rescue-running');
      assert.strictEqual(sendCount, 1);
      assert.deepStrictEqual(withReqId.waitCalls, ['req-unknown-1']);
    } finally { withReqId.cleanup(); }

    let sendCount2 = 0;
    const withoutReqId = makeHarness({
      send: async () => {
        sendCount2 += 1;
        return { ok: false, code: 'cli_timeout', error: 'orca cli timed out' };
      },
    });
    try {
      const first = await pollUntilStable(withoutReqId);
      assert.strictEqual(first.hold, 'send-outcome-unknown');
      assert.strictEqual(sendCount2, 1);
      withoutReqId.setNow(NOW + 9000);
      const second = await withoutReqId.poll();
      assert.strictEqual(second.hold, 'send-outcome-unknown');
      assert.strictEqual(sendCount2, 1);
    } finally { withoutReqId.cleanup(); }
  });

  await testAsync('permanent rejection from any current source stops rescue without judging', async () => {
    for (const opts of [
      { snapshot: { lastErrorMessage: '400 invalid_request_error' } },
      { cfg: { logEvidenceEnabled: true }, lastLoggedTurnError: () => ({ at: NOW - 5000, errorMessage: 'context_length_exceeded' }) },
      { read: async () => ({ ok:true, state:'done', entries:[{kind:'error', text:'Prompt is too long'}] }) },
    ]) {
      const h = makeHarness({ ...opts, judge: async () => { throw new Error('unexpected judge'); } });
      try {
        assert.strictEqual((await pollUntilStable(h)).hold, 'non-retryable-provider-error');
        assert.strictEqual(h.sent.length, 0);
      } finally { h.cleanup(); }
    }
  });

  await testAsync('a different chat at show recheck is never used as confirmation', async () => {
    const h = makeHarness({show: async () => ({ok:true, kind:'chat', orcaSessionId:'other_session', places:[{state:'done'}]})});
    try {
      assert.strictEqual((await pollUntilStable(h)).hold, 'orca-identity-conflict');
      assert.strictEqual(h.sent.length, 0);
    } finally { h.cleanup(); }
  });

  await testAsync('Orca auto-rescue is independently disabled by default', async () => {
    const h = makeHarness({ cfg: { orcaRescueEnabled: false } });
    try {
      const result = await pollUntilStable(h);
      assert.strictEqual(result.hold, 'orca-rescue-disabled');
      assert.strictEqual(h.sent.length, 0);
    } finally { h.cleanup(); }
  });

  test('config-store writes UTF-8 without BOM, preserves unrelated keys, validates bounds, and hot-reloads swaps', () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'omp-monitor-cfg-'));
    const cfgPath = path.join(dir, 'config.json');
    try {
      fs.writeFileSync(cfgPath, JSON.stringify({
        desktopRescueEnabled: true,
        orcaRescueEnabled: false,
        judgeEnabled: true,
        maxConsecutive: 3,
        maxSendsPerWindow: 12,
        _note: 'keep me',
      }, null, 2) + '\n', 'utf8');
      const updated = configStore.updatePolicy({ orcaRescueEnabled: true, maxConsecutive: 5 }, cfgPath);
      assert.strictEqual(updated.orcaRescueEnabled, true);
      assert.strictEqual(updated.maxConsecutive, 5);
      const rawBuf = fs.readFileSync(cfgPath);
      assert(!(rawBuf[0] === 0xEF && rawBuf[1] === 0xBB && rawBuf[2] === 0xBF), 'must not write UTF-8 BOM');
      const parsed = JSON.parse(rawBuf.toString('utf8'));
      assert.strictEqual(parsed._note, 'keep me');
      assert.throws(() => configStore.updatePolicy({ unknownKey: true }, cfgPath));
      assert.throws(() => configStore.updatePolicy({ maxConsecutive: 99 }, cfgPath));

      const target = configStore.readConfigRaw(cfgPath);
      const st0 = fs.statSync(cfgPath);
      const tracker = { mtimeMs: st0.mtimeMs, ctimeMs: st0.ctimeMs, size: st0.size, ino: st0.ino };
      assert.strictEqual(configStore.reloadConfigIfChanged(target, tracker, cfgPath), false);
      // Same-size boolean swap must still reload because atomic rename changes inode/ctime.
      configStore.updatePolicy({ desktopRescueEnabled: false, orcaRescueEnabled: true }, cfgPath);
      configStore.updatePolicy({ desktopRescueEnabled: true, orcaRescueEnabled: false }, cfgPath);
      assert.strictEqual(configStore.reloadConfigIfChanged(target, tracker, cfgPath), true);
      assert.strictEqual(target.orcaRescueEnabled, false);
    } finally {
      fs.rmSync(dir, { recursive: true, force: true });
    }
  });

  test('sessions view maps Orca statuses and hold labels cleanly', () => {
    assert.strictEqual(sessionsView.orcaDisplayStatus({ status: 'unattached' }, null, null, null), '待重启接入');
    assert.strictEqual(sessionsView.orcaDisplayStatus({ status: 'conflict' }, snapshot(), null, null), '身份冲突');
    assert.strictEqual(sessionsView.orcaDisplayStatus({ status: 'cli-unavailable' }, snapshot(), null, null), 'Orca接口未就绪');
    assert.strictEqual(sessionsView.orcaDisplayStatus({ status: 'ok' }, snapshot({ retrying: true }), null, null), '自动重试中');
    assert.strictEqual(sessionsView.HOLD_LABELS.get('orca-rescue-disabled'), 'Orca救援已关闭');
    assert.strictEqual(sessionsView.HOLD_LABELS.get('send-outcome-unknown'), '上次发送结果未确认');
  });

  console.log('\n' + passed + ' Orca offline policy checks passed.');
  if (process.exitCode) process.exit(process.exitCode);
})();
