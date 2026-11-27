import type { DegradeReason } from "../generated/DegradeReason";
import type { IntentId } from "../generated/IntentId";
import type { IntentPayload as WireIntentPayload } from "../generated/IntentPayload";
import type { IntentState as WireIntentState } from "../generated/IntentState";
import type { KnownIntentStateTs } from "../generated/KnownIntentStateTs";
import type { RejectReason } from "../generated/RejectReason";

export type UnknownWireVariant = {
  type: "unknown";
  rawType: string;
  raw: Record<string, unknown>;
};

export type IntentPayload =
  | { type: "set_body"; body: string }
  | { type: "set_expression"; expression: string }
  | UnknownWireVariant;

export type IntentState = KnownIntentStateTs | UnknownWireVariant;

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

export function decodeIntentPayload(raw: WireIntentPayload): IntentPayload {
  if (raw.type === "set_body" && typeof raw.body === "string") {
    return { type: "set_body", body: raw.body };
  }
  if (raw.type === "set_expression" && typeof raw.expression === "string") {
    return { type: "set_expression", expression: raw.expression };
  }
  const rawType = raw.type;
  const record: Record<string, unknown> = isRecord(raw) ? raw : { type: rawType };
  return {
    type: "unknown",
    rawType,
    raw: record,
  };
}

export function decodeIntentState(raw: WireIntentState): IntentState {
  switch (raw.type) {
    case "accepted":
      return { type: "accepted" };
    case "started":
      return { type: "started" };
    case "completed":
      return { type: "completed" };
    case "cancelled":
      return { type: "cancelled" };
    case "interrupted": {
      const by: IntentId | null = typeof raw.by === "string" ? raw.by : null;
      return { type: "interrupted", by };
    }
    case "rejected":
      if (typeof raw.reason === "string") {
        const reason: RejectReason = raw.reason;
        const intent_type = typeof raw.intent_type === "string" ? raw.intent_type : null;
        const detail = typeof raw.detail === "string" ? raw.detail : null;
        return { type: "rejected", reason, intent_type, detail };
      }
      break;
    case "degraded":
      if (typeof raw.reason === "string") {
        const reason: DegradeReason = raw.reason;
        const detail = typeof raw.detail === "string" ? raw.detail : null;
        return { type: "degraded", reason, detail };
      }
      break;
    default:
      break;
  }

  const rawType = raw.type;
  const record: Record<string, unknown> = isRecord(raw) ? raw : { type: rawType };
  return {
    type: "unknown",
    rawType,
    raw: record,
  };
}
