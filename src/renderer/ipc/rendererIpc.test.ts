import { describe, expect, it, vi } from "vitest";
import { runHandshake } from "./rendererIpc";
import type { RendererSnapshot } from "../../shared/generated/RendererSnapshot";

const snapshot: RendererSnapshot = { epoch: 4, state_intents: [] };

describe("renderer IPC handshake", () => {
  it("applies the snapshot before announcing readiness", async () => {
    const order: string[] = [];
    await expect(runHandshake({
      hello: async () => { order.push("hello"); return snapshot; },
      applySnapshot: async () => { order.push("snapshot"); },
      ready: async ({ epoch }) => { order.push(`ready:${epoch}`); },
      sleep: async () => {},
    })).resolves.toEqual(snapshot);
    expect(order).toEqual(["hello", "snapshot", "ready:4"]);
  });

  it("does not retry an incompatible protocol", async () => {
    const hello = vi.fn(async () => { throw { code: "incompatible_protocol" }; });
    await expect(runHandshake({ hello, applySnapshot: async () => {}, ready: async () => {}, sleep: async () => {} })).rejects.toMatchObject({ code: "incompatible_protocol" });
    expect(hello).toHaveBeenCalledTimes(1);
  });

  it("retries transient IPC failures with bounded exponential backoff", async () => {
    let calls = 0;
    const delays: number[] = [];
    const result = await runHandshake({
      hello: async () => { calls += 1; if (calls < 4) throw new Error("IPC unavailable"); return snapshot; },
      applySnapshot: async () => {},
      ready: async () => {},
      sleep: async (ms) => { delays.push(ms); },
    });
    expect(result).toEqual(snapshot);
    expect(calls).toBe(4);
    expect(delays).toEqual([250, 500, 1000]);
  });

  it("stops retrying after the configured attempt limit", async () => {
    const hello = vi.fn(async () => { throw new Error("IPC unavailable"); });
    await expect(runHandshake({ hello, applySnapshot: async () => {}, ready: async () => {}, attempts: 3, sleep: async () => {} })).rejects.toThrow("IPC unavailable");
    expect(hello).toHaveBeenCalledTimes(3);
  });

  it("times out a stalled IPC handshake", async () => {
    await expect(runHandshake({
      hello: () => new Promise<RendererSnapshot>(() => {}),
      applySnapshot: async () => {},
      ready: async () => {},
      attempts: 1,
      timeoutMs: 1,
      sleep: async () => {},
    })).rejects.toThrow("renderer handshake timed out");
  });
});
