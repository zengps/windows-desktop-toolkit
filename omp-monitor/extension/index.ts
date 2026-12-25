import type { ExtensionAPI, ExtensionContext } from "@oh-my-pi/pi-coding-agent";
import { mkdir, rename, unlink, writeFile } from "node:fs/promises";
import { join } from "node:path";

/**
 * Passive structured-state observer for D:/APP/omp-monitor.
 *
 * Writes an atomic per-PID JSON snapshot for Orca structured OMP chats
 * (`omp acp`, where no Win32 console buffer exists). Every handler returns
 * `undefined`, never mutates prompts/tools/models, ignores subagents, and
 * swallows filesystem failures so it can never disturb an active session.
 */

const DEFAULT_STATE_DIR = "D:/APP/omp-monitor/runtime-state";
const HEARTBEAT_MS = 2000;
const MAX_ASSISTANT_TEXT_CHARS = 4000;
const MAX_ERROR_CHARS = 400;
const MAX_PROMPT_CHARS = 160;
const MAX_ACTIVE_TOOLS = 32;

type ActiveTool = {
  id: string;
  name: string;
  startedAt: number;
};

type WaitingReason = "ask" | "tool_approval" | "plan_review" | null;

type RuntimeSnapshot = {
  version: 1;
  pid: number;
  processStartedAt: number;
  source: "orca" | "desktop";
  orcaSessionId: string | null;
  orcaSpawnToken: string | null;
  ompSessionId: string;
  cwd: string;
  title: string;
  model: string;
  contextPct: number | null;
  turnSeq: number;
  observedActivity: boolean;
  inTurn: boolean;
  turnStartedAt: number;
  lastActivityAt: number;
  lastEvent: string;
  lastPromptText: string;
  lastPromptIsRescue: boolean;
  retrying: boolean;
  retryAttempt: number;
  retryError: string;
  compacting: boolean;
  activeTools: ActiveTool[];
  pendingToolApprovals: number;
  pendingPlanReview: boolean;
  waitingForUser: boolean;
  waitingReason: WaitingReason;
  waitingDetail: string;
  asyncJobsRunning: number;
  isIdle: boolean | null;
  hasPendingMessages: boolean | null;
  lastStopReason: string | null;
  lastStopWasAborted: boolean;
  lastErrorMessage: string | null;
  lastAssistantText: string;
  lastStopAt: number;
  lastStopTurnSeq: number;
  updatedAt: string;
  updatedAtMs: number;
};

const PROCESS_STARTED_AT = Date.now();

function readProp(value: unknown, key: string): unknown {
  if (typeof value !== "object" || value === null) return undefined;
  return Reflect.get(value, key);
}

function readString(value: unknown, key: string): string {
  const prop = readProp(value, key);
  return typeof prop === "string" ? prop : "";
}

function isOrcaStructuredProcess(): boolean {
  if (process.env.OMP_MONITOR_ALWAYS_WRITE === "1") return true;
  if (process.env.ORCA_STRUCTURED_SESSION) return true;
  if (process.env.ORCA_AGENT_SESSION_ID) return true;
  return Array.isArray(process.argv) && process.argv.slice(1).includes("acp");
}

function resolveRescueWords(): string[] {
  const raw = process.env.OMP_MONITOR_RESCUE_WORDS ?? "continue";
  return raw
    .split(",")
    .map((w) => w.trim().toLowerCase())
    .filter((w) => w.length > 0);
}

function extractMessageText(message: unknown): string {
  const content = readProp(message, "content");
  if (typeof content === "string") return content;
  if (!Array.isArray(content)) return "";
  let out = "";
  for (const part of content) {
    if (readString(part, "type") === "text") {
      const text = readString(part, "text");
      if (text) out += text;
    }
  }
  return out;
}

function extractErrorMessage(message: unknown): string | null {
  const raw = readProp(message, "errorMessage") ?? readProp(message, "error");
  if (typeof raw === "string" && raw.trim()) return raw.trim().slice(0, MAX_ERROR_CHARS);
  const nested = readString(raw, "message").trim();
  return nested ? nested.slice(0, MAX_ERROR_CHARS) : null;
}

function extractAskSummary(args: unknown): string {
  const questions = readProp(args, "questions");
  if (!Array.isArray(questions)) return "";
  const parts: string[] = [];
  for (const item of questions) {
    const q = readString(item, "question").trim();
    if (q) parts.push(q);
  }
  return parts.join(" | ").slice(0, 200);
}

function isMainSession(ctx: ExtensionContext | undefined): boolean {
  if (!ctx) return false;
  if (readString(ctx, "agentKind") === "sub") return false;
  const agentKind = readString(readProp(ctx, "agent"), "kind");
  if (agentKind && agentKind !== "main") return false;
  try {
    const mgr = readProp(ctx, "sessionManager");
    const getHeader = readProp(mgr, "getHeader");
    if (typeof getHeader === "function") {
      const header = getHeader.call(mgr);
      const parentSession = readString(header, "parentSession");
      if (parentSession.length > 0) return false;
    }
  } catch {
    // Ignore optional header accessor failures.
  }
  return true;
}

export default function ompMonitorState(pi: ExtensionAPI): void {
  if (process.env.OMP_MONITOR_EXT_DISABLED === "1") return;
  if (!isOrcaStructuredProcess()) return;

  const stateDir = process.env.OMP_MONITOR_STATE_DIR || DEFAULT_STATE_DIR;
  const rescueWords = resolveRescueWords();
  const isOrcaEnv = Boolean(process.env.ORCA_STRUCTURED_SESSION || process.env.ORCA_AGENT_SESSION_ID);
  const orcaSessionId = (process.env.ORCA_AGENT_SESSION_ID || "").trim() || null;
  const orcaSpawnToken = (process.env.ORCA_AGENT_SESSION_SPAWN_TOKEN || "").trim() || null;
  const filePath = join(stateDir, `${process.pid}.json`);

  // All state stays inside this factory instance; child sessions never share it.
  let liveCtx: ExtensionContext | undefined;
  let closing = false;
  let writing = false;
  let dirty = false;
  let dirReady = false;
  let heartbeatHandle: unknown;
  let usingGlobalHeartbeat = false;

  let ompSessionId = "";
  let turnSeq = 0;
  let observedActivity = false;
  let inTurn = false;
  let turnStartedAt = 0;
  let lastActivityAt = Date.now();
  let lastEvent = "init";
  let lastPromptText = "";
  let lastPromptIsRescue = false;

  let retrying = false;
  let retryAttempt = 0;
  let retryError = "";
  let compacting = false;

  const activeTools = new Map<string, ActiveTool>();
  let activeToolCounter = 0;
  const pendingApprovalIds = new Map<string, string>();
  let pendingPlanReviewId: string | null = null;
  let pendingPlanReviewTitle = "";
  let askDetail = "";

  let lastStopReason: string | null = null;
  let lastStopWasAborted = false;
  let lastErrorMessage: string | null = null;
  let lastAssistantText = "";
  let lastStopAt = 0;
  let lastStopTurnSeq = 0;

  function safeSessionId(ctx: ExtensionContext | undefined): string {
    try {
      const id = ctx?.sessionManager?.getSessionId?.();
      if (typeof id === "string" && id.trim()) return id.trim();
    } catch { /* ignore */ }
    return ompSessionId;
  }

  function safeTitle(ctx: ExtensionContext | undefined): string {
    try {
      const fromPi = typeof pi.getSessionName === "function" ? pi.getSessionName() : undefined;
      if (typeof fromPi === "string" && fromPi.trim()) return fromPi.trim().slice(0, 120);
    } catch { /* ignore */ }
    try {
      const mgr = readProp(ctx, "sessionManager");
      const getName = readProp(mgr, "getSessionName");
      if (typeof getName === "function") {
        const fromMgr = getName.call(mgr);
        if (typeof fromMgr === "string" && fromMgr.trim()) return fromMgr.trim().slice(0, 120);
      }
    } catch { /* ignore */ }
    return "";
  }

  function safeModel(ctx: ExtensionContext | undefined): string {
    try {
      const models = readProp(ctx, "models");
      const currentFn = readProp(models, "current");
      const m = typeof currentFn === "function" ? currentFn.call(models) : readProp(ctx, "model");
      const id = readString(m, "id").trim();
      const provider = readString(m, "provider").trim();
      if (id) return provider ? `${provider}/${id}` : id;
    } catch { /* ignore */ }
    return "";
  }

  function safeContextPct(ctx: ExtensionContext | undefined): number | null {
    try {
      const getUsage = readProp(ctx, "getContextUsage");
      if (typeof getUsage === "function") {
        const usage = getUsage.call(ctx);
        const pct = readProp(usage, "percent");
        if (typeof pct === "number" && Number.isFinite(pct)) return Math.round(pct);
      }
    } catch { /* ignore */ }
    return null;
  }

  function safeAsyncJobs(ctx: ExtensionContext | undefined): number {
    try {
      const snap = ctx?.getAsyncJobSnapshot?.();
      if (snap && Array.isArray(snap.running)) return snap.running.length;
    } catch { /* ignore */ }
    return 0;
  }

  function safeIsIdle(ctx: ExtensionContext | undefined): boolean | null {
    try {
      if (typeof ctx?.isIdle === "function") return Boolean(ctx.isIdle());
    } catch { /* ignore */ }
    return null;
  }

  function safeHasPendingMessages(ctx: ExtensionContext | undefined): boolean | null {
    try {
      if (typeof ctx?.hasPendingMessages === "function") return Boolean(ctx.hasPendingMessages());
    } catch { /* ignore */ }
    return null;
  }

  function syncPendingUiPrompts(ctx: ExtensionContext | undefined): {
    approvals: number;
    approvalDetail: string;
    planReview: boolean;
    planDetail: string;
  } {
    let approvals = pendingApprovalIds.size;
    let approvalDetail = pendingApprovalIds.size > 0 ? Array.from(pendingApprovalIds.values())[0] : "";
    try {
      const getApprovals = readProp(ctx, "getPendingToolApprovals");
      if (typeof getApprovals === "function") {
        const list = getApprovals.call(ctx);
        if (Array.isArray(list)) {
          if (list.length === 0) {
            pendingApprovalIds.clear();
            approvals = 0;
            approvalDetail = "";
          } else {
            approvals = Math.max(approvals, list.length);
            if (!approvalDetail) {
              const first = list[0];
              approvalDetail = [readString(first, "toolName"), readString(first, "reason")]
                .filter(Boolean)
                .join(": ")
                .slice(0, 160);
            }
          }
        }
      }
    } catch { /* ignore */ }

    let planReview = pendingPlanReviewId !== null;
    let planDetail = pendingPlanReviewTitle;
    try {
      const getPlan = readProp(ctx, "getPendingPlanReview");
      if (typeof getPlan === "function") {
        const currentPlan = getPlan.call(ctx);
        if (currentPlan) {
          planReview = true;
          planDetail = (readString(currentPlan, "title") || planDetail).slice(0, 160);
        } else {
          pendingPlanReviewId = null;
          pendingPlanReviewTitle = "";
          planReview = false;
          planDetail = "";
        }
      }
    } catch { /* ignore */ }

    return { approvals, approvalDetail, planReview, planDetail };
  }

  function buildSnapshot(): RuntimeSnapshot {
    const ctx = liveCtx;
    const now = Date.now();
    ompSessionId = safeSessionId(ctx);
    const tools = Array.from(activeTools.values());
    const uiWait = syncPendingUiPrompts(ctx);
    const hasAskTool = tools.some((t) => t.name === "ask");

    let waitingReason: WaitingReason = null;
    let waitingDetail = "";
    if (uiWait.approvals > 0) {
      waitingReason = "tool_approval";
      waitingDetail = uiWait.approvalDetail;
    } else if (uiWait.planReview) {
      waitingReason = "plan_review";
      waitingDetail = uiWait.planDetail;
    } else if (hasAskTool) {
      waitingReason = "ask";
      waitingDetail = askDetail;
    }

    return {
      version: 1,
      pid: process.pid,
      processStartedAt: PROCESS_STARTED_AT,
      source: isOrcaEnv ? "orca" : "desktop",
      orcaSessionId,
      orcaSpawnToken,
      ompSessionId,
      cwd: String(ctx?.cwd || process.cwd() || ""),
      title: safeTitle(ctx),
      model: safeModel(ctx),
      contextPct: safeContextPct(ctx),
      turnSeq,
      observedActivity,
      inTurn,
      turnStartedAt,
      lastActivityAt,
      lastEvent,
      lastPromptText,
      lastPromptIsRescue,
      retrying,
      retryAttempt,
      retryError,
      compacting,
      activeTools: tools,
      pendingToolApprovals: uiWait.approvals,
      pendingPlanReview: uiWait.planReview,
      waitingForUser: waitingReason !== null,
      waitingReason,
      waitingDetail,
      asyncJobsRunning: safeAsyncJobs(ctx),
      isIdle: safeIsIdle(ctx),
      hasPendingMessages: safeHasPendingMessages(ctx),
      lastStopReason,
      lastStopWasAborted,
      lastErrorMessage,
      lastAssistantText,
      lastStopAt,
      lastStopTurnSeq,
      updatedAt: new Date(now).toISOString(),
      updatedAtMs: now,
    };
  }

  function scheduleWrite(): void {
    if (closing) return;
    dirty = true;
    if (writing) return;
    writing = true;
    void flushWrites();
  }

  async function flushWrites(): Promise<void> {
    try {
      while (dirty && !closing) {
        dirty = false;
        const snap = buildSnapshot();
        if (!dirReady) {
          await mkdir(stateDir, { recursive: true });
          dirReady = true;
        }
        const tmp = `${filePath}.tmp`;
        await writeFile(tmp, JSON.stringify(snap), "utf8");
        await rename(tmp, filePath);
      }
    } catch {
      // Passive observer: never surface filesystem errors into the user session.
    } finally {
      writing = false;
      if (dirty && !closing) scheduleWrite();
    }
  }

  function resetForSessionBoundary(ctx: ExtensionContext, eventName: string): void {
    liveCtx = ctx;
    ompSessionId = safeSessionId(ctx);
    turnSeq = 0;
    observedActivity = false;
    inTurn = false;
    turnStartedAt = 0;
    lastActivityAt = Date.now();
    lastEvent = eventName;
    lastPromptText = "";
    lastPromptIsRescue = false;
    retrying = false;
    retryAttempt = 0;
    retryError = "";
    compacting = false;
    activeTools.clear();
    pendingApprovalIds.clear();
    pendingPlanReviewId = null;
    pendingPlanReviewTitle = "";
    askDetail = "";
    lastStopReason = null;
    lastStopWasAborted = false;
    lastErrorMessage = null;
    lastAssistantText = "";
    lastStopAt = 0;
    lastStopTurnSeq = 0;
    scheduleWrite();
  }

  function recordAssistantOutcome(message: unknown, eventName: string): void {
    if (typeof message !== "object" || message === null) return;
    const role = readProp(message, "role");
    if (role !== undefined && role !== "assistant") return;
    const stopReasonRaw = readString(message, "stopReason").trim();
    const stopReason = stopReasonRaw || null;
    const text = extractMessageText(message).trim();
    const errMsg = extractErrorMessage(message);

    if (text) lastAssistantText = text.slice(-MAX_ASSISTANT_TEXT_CHARS);
    if (stopReason) {
      lastStopReason = stopReason;
      lastStopWasAborted = stopReason === "aborted";
      lastStopAt = Date.now();
      lastStopTurnSeq = turnSeq;
    }
    if (errMsg) {
      lastErrorMessage = errMsg;
    } else if (stopReason && stopReason !== "error") {
      lastErrorMessage = null;
    }
    lastEvent = eventName;
    lastActivityAt = Date.now();
  }

  function onMain(eventName: string, handler: (event: unknown, ctx: ExtensionContext) => void): void {
    // Host ExtensionAPI.on overloads only list core event names; passive observer also subscribes to lifecycle events.
    const subscribe = pi.on as (name: string, cb: (event: unknown, ctx: ExtensionContext) => void) => void;
    subscribe(eventName, (event, ctx) => {
      if (!isMainSession(ctx)) return;
      liveCtx = ctx;
      try {
        handler(event, ctx);
      } catch {
        // Never throw out of a passive observer hook.
      }
    });
  }

  onMain("session_start", (_event, ctx) => {
    resetForSessionBoundary(ctx, "session_start");
    if (!heartbeatHandle) {
      const setIntervalFn = readProp(ctx, "setInterval");
      if (typeof setIntervalFn === "function") {
        heartbeatHandle = setIntervalFn.call(ctx, () => {
          if (!closing) scheduleWrite();
        }, HEARTBEAT_MS);
        usingGlobalHeartbeat = false;
      } else {
        const timer = globalThis.setInterval(() => {
          if (!closing) scheduleWrite();
        }, HEARTBEAT_MS);
        if (typeof (timer as { unref?: () => void })?.unref === "function") {
          (timer as { unref: () => void }).unref();
        }
        heartbeatHandle = timer;
        usingGlobalHeartbeat = true;
      }
    }
  });

  for (const boundary of ["session_switch", "session_branch", "session_tree"] as const) {
    onMain(boundary, (_event, ctx) => {
      resetForSessionBoundary(ctx, boundary);
    });
  }

  onMain("session_shutdown", (_event, ctx) => {
    closing = true;
    if (heartbeatHandle !== undefined) {
      try {
        if (usingGlobalHeartbeat) {
          globalThis.clearInterval(heartbeatHandle as ReturnType<typeof globalThis.setInterval>);
        } else {
          const clearTimerFn = readProp(ctx, "clearTimer");
          if (typeof clearTimerFn === "function") clearTimerFn.call(ctx, heartbeatHandle);
        }
      } catch { /* ignore */ }
      heartbeatHandle = undefined;
      usingGlobalHeartbeat = false;
    }
    void unlink(filePath).catch(() => {});
    void unlink(`${filePath}.tmp`).catch(() => {});
  });

  onMain("before_agent_start", (event) => {
    if (readProp(event, "reason") === "revive") return;
    const trimmed = readString(event, "prompt").trim();
    turnSeq += 1;
    observedActivity = true;
    inTurn = true;
    turnStartedAt = Date.now();
    lastActivityAt = turnStartedAt;
    lastEvent = "before_agent_start";
    lastPromptText = trimmed.slice(0, MAX_PROMPT_CHARS);
    lastPromptIsRescue = rescueWords.includes(trimmed.toLowerCase());
    // Clear previous turn's error/abort outcome once a genuinely new turn starts.
    lastStopReason = null;
    lastStopWasAborted = false;
    lastErrorMessage = null;
    retrying = false;
    retryAttempt = 0;
    retryError = "";
    scheduleWrite();
  });

  onMain("agent_start", () => {
    if (!inTurn) {
      turnSeq += 1;
      turnStartedAt = Date.now();
      lastStopReason = null;
      lastStopWasAborted = false;
      lastErrorMessage = null;
    }
    observedActivity = true;
    inTurn = true;
    lastActivityAt = Date.now();
    lastEvent = "agent_start";
    scheduleWrite();
  });

  onMain("turn_start", () => {
    if (!inTurn && turnSeq === 0) {
      turnSeq += 1;
      turnStartedAt = Date.now();
    }
    observedActivity = true;
    inTurn = true;
    lastActivityAt = Date.now();
    lastEvent = "turn_start";
    scheduleWrite();
  });

  onMain("turn_end", (event) => {
    observedActivity = true;
    const msg = readProp(event, "message");
    if (msg) recordAssistantOutcome(msg, "turn_end");
    else {
      lastEvent = "turn_end";
      lastActivityAt = Date.now();
    }
    scheduleWrite();
  });

  onMain("message_start", () => {
    observedActivity = true;
    inTurn = true;
    lastActivityAt = Date.now();
    lastEvent = "message_start";
    scheduleWrite();
  });

  onMain("message_end", (event) => {
    observedActivity = true;
    recordAssistantOutcome(readProp(event, "message"), "message_end");
    scheduleWrite();
  });

  onMain("tool_execution_start", (event) => {
    observedActivity = true;
    inTurn = true;
    const name = readString(event, "toolName") || "tool";
    const id = readString(event, "toolCallId") || `anon-${++activeToolCounter}`;
    if (activeTools.size >= MAX_ACTIVE_TOOLS) {
      const oldest = activeTools.keys().next().value;
      if (oldest !== undefined) activeTools.delete(oldest);
    }
    activeTools.set(id, { id, name, startedAt: Date.now() });
    if (name === "ask") {
      askDetail = extractAskSummary(readProp(event, "args"));
    }
    lastActivityAt = Date.now();
    lastEvent = "tool_execution_start";
    scheduleWrite();
  });

  onMain("tool_execution_end", (event) => {
    const id = readString(event, "toolCallId");
    const toolName = readString(event, "toolName");
    if (id && activeTools.has(id)) {
      const removed = activeTools.get(id);
      activeTools.delete(id);
      if (removed?.name === "ask") askDetail = "";
    } else if (toolName) {
      for (const [k, v] of activeTools.entries()) {
        if (v.name === toolName) {
          activeTools.delete(k);
          if (v.name === "ask") askDetail = "";
          break;
        }
      }
    }
    lastActivityAt = Date.now();
    lastEvent = "tool_execution_end";
    scheduleWrite();
  });

  onMain("tool_result", (event) => {
    const id = readString(event, "toolCallId");
    if (id && activeTools.has(id)) {
      const removed = activeTools.get(id);
      activeTools.delete(id);
      if (removed?.name === "ask") askDetail = "";
      lastActivityAt = Date.now();
      lastEvent = "tool_result";
      scheduleWrite();
    }
  });

  onMain("tool_approval_requested", (event) => {
    const id = readString(event, "approvalId") || readString(event, "toolCallId") || `approval-${Date.now()}`;
    const detail = [readString(event, "toolName"), readString(event, "reason")].filter(Boolean).join(": ").slice(0, 160);
    pendingApprovalIds.set(id, detail);
    lastActivityAt = Date.now();
    lastEvent = "tool_approval_requested";
    scheduleWrite();
  });

  onMain("tool_approval_resolved", (event) => {
    const id = readString(event, "approvalId") || readString(event, "toolCallId");
    if (id) pendingApprovalIds.delete(id);
    else pendingApprovalIds.clear();
    lastActivityAt = Date.now();
    lastEvent = "tool_approval_resolved";
    scheduleWrite();
  });

  onMain("plan_review_requested", (event) => {
    pendingPlanReviewId = readString(event, "reviewId") || "plan-review";
    pendingPlanReviewTitle = readString(event, "title").slice(0, 160);
    lastActivityAt = Date.now();
    lastEvent = "plan_review_requested";
    scheduleWrite();
  });

  onMain("plan_review_resolved", () => {
    pendingPlanReviewId = null;
    pendingPlanReviewTitle = "";
    lastActivityAt = Date.now();
    lastEvent = "plan_review_resolved";
    scheduleWrite();
  });

  onMain("auto_retry_start", (event) => {
    observedActivity = true;
    inTurn = true;
    retrying = true;
    const attemptVal = readProp(event, "attempt");
    retryAttempt = typeof attemptVal === "number" ? attemptVal : retryAttempt + 1;
    retryError = (readString(event, "error") || readString(event, "reason")).slice(0, MAX_ERROR_CHARS);
    lastActivityAt = Date.now();
    lastEvent = "auto_retry_start";
    scheduleWrite();
  });

  onMain("auto_retry_end", (event) => {
    retrying = false;
    if (readProp(event, "success") === false) {
      const finalErr = (readString(event, "finalError") || readString(event, "error")).trim();
      if (finalErr) retryError = finalErr.slice(0, MAX_ERROR_CHARS);
    }
    lastActivityAt = Date.now();
    lastEvent = "auto_retry_end";
    scheduleWrite();
  });


  onMain("auto_compaction_start", () => {
    observedActivity = true;
    inTurn = true;
    compacting = true;
    lastActivityAt = Date.now();
    lastEvent = "auto_compaction_start";
    scheduleWrite();
  });

  onMain("auto_compaction_end", () => {
    compacting = false;
    lastActivityAt = Date.now();
    lastEvent = "auto_compaction_end";
    scheduleWrite();
  });

  onMain("agent_end", (event) => {
    if (readProp(event, "willContinue") === true) {
      lastActivityAt = Date.now();
      lastEvent = "agent_end_continuing";
      scheduleWrite();
      return;
    }
    inTurn = false;
    retrying = false;
    compacting = false;
    activeTools.clear();
    askDetail = "";
    const messages = readProp(event, "messages");
    if (Array.isArray(messages)) {
      for (let i = messages.length - 1; i >= 0; i--) {
        const msg = messages[i];
        if (readString(msg, "role") === "assistant") {
          recordAssistantOutcome(msg, "agent_end");
          break;
        }
      }
    }
    lastEvent = "agent_end";
    lastActivityAt = Date.now();
    scheduleWrite();
  });

  onMain("agent_settled", () => {
    inTurn = false;
    retrying = false;
    compacting = false;
    activeTools.clear();
    askDetail = "";
    lastEvent = "agent_settled";
    lastActivityAt = Date.now();
    scheduleWrite();
  });

  onMain("session_stop", (event) => {
    observedActivity = true;
    inTurn = false;
    retrying = false;
    compacting = false;
    activeTools.clear();
    askDetail = "";
    const lastMsg = readProp(event, "last_assistant_message");
    if (lastMsg) {
      recordAssistantOutcome(lastMsg, "session_stop");
    } else {
      lastStopAt = Date.now();
      lastStopTurnSeq = turnSeq;
      lastEvent = "session_stop";
      lastActivityAt = lastStopAt;
    }
    scheduleWrite();
  });
}
