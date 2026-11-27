import {
  decodeIntentPayload,
  decodeIntentState,
  type IntentPayload,
  type IntentState,
} from "./intent.ts";

// Проверка narrowing через switch (value.type)
export function describePayloadSwitch(payload: IntentPayload): string {
  switch (payload.type) {
    case "set_body": {
      const body: string = payload.body;
      return `body:${body}`;
    }
    case "set_expression": {
      const expression: string = payload.expression;
      return `expression:${expression}`;
    }
    case "unknown": {
      const rawType: string = payload.rawType;
      const raw: Record<string, unknown> = payload.raw;
      return `unknown:${rawType}:${String(raw["type"])}`;
    }
  }
}

// Проверка narrowing через if (value.type === "...")
export function extractBodyIf(payload: IntentPayload): string | null {
  if (payload.type === "set_body") {
    const body: string = payload.body;
    return body;
  }
  return null;
}

// Проверка narrowing для IntentState через switch (value.type) и if (value.type === "...")
export function describeStateSwitch(state: IntentState): string {
  switch (state.type) {
    case "accepted":
    case "started":
    case "completed":
    case "cancelled":
      return state.type;
    case "interrupted": {
      const by: string | null = state.by;
      return `interrupted:${by ?? "none"}`;
    }
    case "rejected": {
      const reason: string = state.reason;
      const intentType: string | null = state.intent_type;
      return `rejected:${reason}:${intentType ?? ""}`;
    }
    case "degraded": {
      const reason: string = state.reason;
      const detail: string | null = state.detail;
      return `degraded:${reason}:${detail ?? ""}`;
    }
    case "unknown": {
      const rawType: string = state.rawType;
      const raw: Record<string, unknown> = state.raw;
      return `unknown:${rawType}:${String(raw["progress"] ?? "")}`;
    }
  }
}

export function extractRejectedReasonIf(state: IntentState): string | null {
  if (state.type === "rejected") {
    const reason: string = state.reason;
    return reason;
  }
  return null;
}

export function runIntentContractNarrowingChecks(): void {
  const knownPayload = decodeIntentPayload({ type: "set_expression", expression: "neutral" });
  const unknownPayload = decodeIntentPayload({
    type: "set_gaze",
    target: { x: 10, y: 20 },
  });

  if (describePayloadSwitch(knownPayload) !== "expression:neutral") {
    throw new Error("known payload switch failed");
  }
  if (extractBodyIf(decodeIntentPayload({ type: "set_body", body: "idle" })) !== "idle") {
    throw new Error("known payload if-narrowing failed");
  }
  if (describePayloadSwitch(unknownPayload) !== "unknown:set_gaze:set_gaze") {
    throw new Error("unknown payload fallback failed");
  }

  const knownState = decodeIntentState({
    type: "rejected",
    reason: "unsupported",
    intent_type: "set_gaze",
    detail: null,
  });
  const unknownState = decodeIntentState({
    type: "paused",
    progress: 0.42,
  });

  if (extractRejectedReasonIf(knownState) !== "unsupported") {
    throw new Error("known state if-narrowing failed");
  }
  if (describeStateSwitch(unknownState) !== "unknown:paused:0.42") {
    throw new Error("unknown state fallback failed");
  }
}
