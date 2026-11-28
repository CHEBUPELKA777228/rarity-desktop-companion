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
};

function timeout<T>(promise: Promise<T>, ms: number): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("renderer handshake timed out")), ms);
    promise.then(
      (value) => { clearTimeout(timer); resolve(value); },
      (error: unknown) => { clearTimeout(timer); reject(error); },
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
      const snapshot = await timeout(ports.hello(), timeoutMs);
      await timeout(ports.applySnapshot(snapshot), timeoutMs);
      await timeout(ports.ready({ epoch: snapshot.epoch }), timeoutMs);
      return snapshot;
    } catch (error) {
      lastError = error;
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
): Promise<{ epoch: number; drain: () => void; dispose: () => void }> {
  const queue: QueuedIntent[] = [];
  let processing = Promise.resolve();
  let epoch = 0;
  let active = true;
  let unlisten: UnlistenFn | undefined;

  const hello: RendererHello = {
    protocol_version: { major: 1, minor: 0 },
    capabilities: {
      bodies: runtime.clipNames,
      expressions: runtime.expressionNames,
      hit_test_modes: ["alpha"],
    },
  };
  unlisten = await listen<Intent>("renderer:intent", (event) => {
    if (active && event.payload.epoch === epoch) queue.push({ intent: event.payload, receivedAt: performance.now() });
  });

  const ports: HandshakePorts = {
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
    throw error;
  }
  epoch = snapshot.epoch;
  let recovering = false;
  const heartbeatTimer = setInterval(() => {
    if (!active || recovering) return;
    void invoke("renderer_heartbeat", { epoch }).catch(async (error: unknown) => {
      if (!active || recovering) return;
      recovering = true;
      console.warn("Renderer connection lost; requesting a fresh snapshot", error);
      try {
        const restored = await runHandshake(ports);
        epoch = restored.epoch;
        console.info(`Renderer recovered (epoch ${epoch})`);
      } catch (recoveryError) {
        console.warn("Renderer recovery handshake failed", recoveryError);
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
          await sendReport(intent, { type: "started" });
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
          await sendReport(intent, { type: "completed" });
        } catch (error) {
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
    dispose: () => { active = false; clearInterval(heartbeatTimer); queue.length = 0; unlisten?.(); },
  };
}
