import { invoke } from "@tauri-apps/api/core";
import { listen, type UnlistenFn } from "@tauri-apps/api/event";
import type { Intent } from "../../shared/generated/Intent";
import type { IntentReport } from "../../shared/generated/IntentReport";
import type { RendererHello } from "../../shared/generated/RendererHello";
import type { RendererSnapshot } from "../../shared/generated/RendererSnapshot";
import type { RendererReady } from "../../shared/generated/RendererReady";
import { CharacterRuntime } from "../runtime/CharacterRuntime";
import { decodeIntentPayload } from "../../shared/contracts/intent";

type HandshakePorts = {
  hello: () => Promise<RendererSnapshot>;
  applySnapshot: (snapshot: RendererSnapshot) => Promise<void>;
  ready: (ready: RendererReady) => Promise<void>;
  attempts?: number;
  timeoutMs?: number;
  sleep?: (ms: number) => Promise<void>;
  isActive?: () => boolean;
  generation?: number;
  signal?: AbortSignal;
};

let nextGeneration = 0;

function trace(generation: number, epoch: number | string, stage: string, detail?: string): void {
  console.info("[renderer-ipc]", { generation, epoch, stage, ...(detail ? { detail } : {}) });
}

function ensureActive(ports: HandshakePorts): void {
  if (ports.isActive && !ports.isActive()) throw new Error("renderer IPC setup was disposed");
}

function timeout<T>(promise: Promise<T>, ms: number, signal?: AbortSignal): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    const cleanup = () => {
      clearTimeout(timer);
      signal?.removeEventListener("abort", onAbort);
    };
    const onAbort = () => { cleanup(); reject(new Error("renderer IPC setup was disposed")); };
    const timer = setTimeout(() => { cleanup(); reject(new Error("renderer handshake timed out")); }, ms);
    if (signal?.aborted) { onAbort(); return; }
    signal?.addEventListener("abort", onAbort, { once: true });
    promise.then(
      (value) => { cleanup(); resolve(value); },
      (error: unknown) => { cleanup(); reject(error); },
    );
  });
}

function incompatible(error: unknown): boolean {
  if (typeof error === "string") return error.includes("incompatible_protocol");
  if (error instanceof Error && error.message.includes("incompatible_protocol")) return true;
  return JSON.stringify(error).includes("incompatible_protocol");
}

export async function runHandshake(ports: HandshakePorts): Promise<RendererSnapshot> {
  const attempts = ports.attempts ?? 5;
  const timeoutMs = ports.timeoutMs ?? 5000;
  const sleep = ports.sleep ?? ((ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms)));
  let lastError: unknown;
  for (let attempt = 0; attempt < attempts; attempt += 1) {
    try {
      ensureActive(ports);
      trace(ports.generation ?? 0, "pending", "hello:start", `attempt ${attempt + 1}/${attempts}`);
      let snapshot: RendererSnapshot;
      try {
        snapshot = await timeout(ports.hello(), timeoutMs, ports.signal);
      } catch (error) {
        trace(ports.generation ?? 0, "pending", "hello:failed", String(error));
        throw error;
      }
      ensureActive(ports);
      trace(ports.generation ?? 0, snapshot.epoch, "hello:success");
      await timeout(ports.applySnapshot(snapshot), timeoutMs, ports.signal);
      ensureActive(ports);
      await timeout(ports.ready({ epoch: snapshot.epoch }), timeoutMs, ports.signal);
      ensureActive(ports);
      trace(ports.generation ?? 0, snapshot.epoch, "ready");
      return snapshot;
    } catch (error) {
      if (ports.isActive && !ports.isActive()) throw error;
      lastError = error;
      trace(ports.generation ?? 0, "pending", "handshake:retry", String(error));
      if (incompatible(error)) throw error;
      if (attempt + 1 < attempts) await sleep(Math.min(4000, 250 * 2 ** attempt));
    }
  }
  throw lastError instanceof Error ? lastError : new Error("renderer handshake failed");
}

function report(intent: Intent, state: IntentReport["state"]): IntentReport {
  return { intent_id: intent.id, epoch: intent.epoch, state };
}

async function sendReport(intent: Intent, state: IntentReport["state"]): Promise<void> {
  await invoke("submit_intent_report", { report: report(intent, state) });
}

function unsupported(runtime: CharacterRuntime, intent: Intent): string | null {
  const payload = decodeIntentPayload(intent.payload);
  if (intent.kind !== "state") return "action intents are not supported by this renderer";
  if (intent.channel === "body" && payload.type === "set_body") {
    if (!runtime.clipNames.includes(payload.body)) return `unsupported body: ${payload.body}`;
    return null;
  }
  if (intent.channel === "expression" && payload.type === "set_expression") {
    if (!runtime.expressionNames.includes(payload.expression)) return `unsupported expression: ${payload.expression}`;
    return null;
  }
  return "unsupported intent channel or payload";
}

function apply(runtime: CharacterRuntime, intent: Intent): void {
  const payload = decodeIntentPayload(intent.payload);
  if (payload.type === "set_body") runtime.playBody(payload.body);
  else if (payload.type === "set_expression") runtime.setExpression(payload.expression);
}

type QueuedIntent = { intent: Intent; receivedAt: number };

export async function startRendererIpc(
  runtime: CharacterRuntime,
  render: () => void,
  options: { signal?: AbortSignal } = {},
): Promise<{ epoch: number; drain: () => void; dispose: () => void }> {
  const generation = ++nextGeneration;
  const queue: QueuedIntent[] = [];
  let processing = Promise.resolve();
  let epoch = 0;
  let active = true;
  let unlisten: UnlistenFn | undefined;
  let heartbeatTimer: ReturnType<typeof setInterval> | undefined;
  const onAbort = () => {
    active = false;
    if (heartbeatTimer !== undefined) clearInterval(heartbeatTimer);
    queue.length = 0;
    unlisten?.();
    unlisten = undefined;
  };
  if (options.signal?.aborted) throw new Error("renderer IPC setup was disposed");
  options.signal?.addEventListener("abort", onAbort, { once: true });

  const hello: RendererHello = {
    protocol_version: { major: 1, minor: 0 },
    capabilities: {
      bodies: runtime.clipNames,
      expressions: runtime.expressionNames,
      hit_test_modes: ["alpha"],
    },
  };
  try {
    unlisten = await listen<Intent>("renderer:intent", (event) => {
    if (active && event.payload.epoch === epoch) queue.push({ intent: event.payload, receivedAt: performance.now() });
    });
    if (!active) { unlisten(); throw new Error("renderer IPC setup was disposed"); }
    trace(generation, "pending", "listener:registered");
  } catch (error) {
    trace(generation, "pending", "listener:failed", String(error));
    options.signal?.removeEventListener("abort", onAbort);
    throw error;
  }

  const ports: HandshakePorts = {
    generation,
    signal: options.signal,
    isActive: () => active && !options.signal?.aborted,
    hello: () => invoke<RendererSnapshot>("renderer_hello", { hello }),
    applySnapshot: async (state) => {
      epoch = state.epoch;
      for (const intent of state.state_intents) {
        if (intent.epoch !== state.epoch || intent.kind !== "state") continue;
        const problem = unsupported(runtime, intent);
        if (problem) throw new Error(problem);
        apply(runtime, intent);
      }
      runtime.update(0);
      render();
    },
    ready: (ready) => invoke("renderer_ready", { ready }),
  };
  let snapshot: RendererSnapshot;
  try {
    snapshot = await runHandshake(ports);
  } catch (error) {
    active = false;
    unlisten?.();
    options.signal?.removeEventListener("abort", onAbort);
    trace(generation, epoch || "pending", "offline", String(error));
    throw error;
  }
  epoch = snapshot.epoch;
  trace(generation, epoch, "session:ready");
  let recovering = false;
  heartbeatTimer = setInterval(() => {
    if (!active || recovering) return;
    const heartbeatEpoch = epoch;
    void invoke("renderer_heartbeat", { epoch: heartbeatEpoch }).then(() => {
      if (active && epoch === heartbeatEpoch) trace(generation, heartbeatEpoch, "heartbeat:accepted");
    }).catch(async (error: unknown) => {
      if (!active || recovering) return;
      recovering = true;
      trace(generation, heartbeatEpoch, "heartbeat:rejected", String(error));
      trace(generation, heartbeatEpoch, "offline", "heartbeat rejected; recovery started");
      try {
        const restored = await runHandshake(ports);
        if (!active) return;
        epoch = restored.epoch;
        trace(generation, epoch, "recovered");
      } catch (recoveryError) {
        if (active) trace(generation, epoch, "offline", `recovery failed: ${String(recoveryError)}`);
      } finally {
        recovering = false;
      }
    });
  }, 3000);

  const drain = () => {
    if (!active) return;
    while (queue.length) {
      const { intent, receivedAt } = queue.shift()!;
      processing = processing.then(async () => {
        if (!active || intent.epoch !== epoch) return;
        if (performance.now() - receivedAt >= intent.ttl_ms) {
          const payload = decodeIntentPayload(intent.payload);
          const intentType = payload.type === "unknown" ? payload.rawType : payload.type;
          await sendReport(intent, { type: "rejected", reason: "expired", intent_type: intentType, detail: "intent TTL expired before execution" });
          return;
        }
        try {
          const problem = unsupported(runtime, intent);
          if (problem) {
            const payload = decodeIntentPayload(intent.payload);
            const intentType = payload.type === "unknown" ? payload.rawType : payload.type;
            await sendReport(intent, { type: "rejected", reason: "unsupported", intent_type: intentType, detail: problem });
            return;
          }
          await sendReport(intent, { type: "accepted" });
          if (!active || intent.epoch !== epoch) return;
          await sendReport(intent, { type: "started" });
          if (!active || intent.epoch !== epoch) return;
          if (performance.now() - receivedAt >= intent.ttl_ms) {
            const payload = decodeIntentPayload(intent.payload);
            const intentType = payload.type === "unknown" ? payload.rawType : payload.type;
            await sendReport(intent, { type: "rejected", reason: "expired", intent_type: intentType, detail: "intent TTL expired before runtime execution" });
            return;
          }
          apply(runtime, intent);
          runtime.update(0);
          render();
          await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
          if (!active || intent.epoch !== epoch) return;
          await sendReport(intent, { type: "completed" });
        } catch (error) {
          if (!active || intent.epoch !== epoch) return;
          console.warn("renderer intent IPC failed", error);
          const payload = decodeIntentPayload(intent.payload);
          const intentType = payload.type === "unknown" ? payload.rawType : payload.type;
          await sendReport(intent, { type: "rejected", reason: "invalid", intent_type: intentType, detail: String(error) }).catch((reportError: unknown) => console.warn("renderer rejection report failed", reportError));
        }
      }).catch((error: unknown) => console.warn("renderer intent queue failed", error));
    }
  };
  return {
    epoch,
    drain,
    dispose: () => {
      active = false;
      if (heartbeatTimer !== undefined) clearInterval(heartbeatTimer);
      queue.length = 0;
      unlisten?.();
      unlisten = undefined;
      options.signal?.removeEventListener("abort", onAbort);
      trace(generation, epoch, "disposed");
    },
  };
}
