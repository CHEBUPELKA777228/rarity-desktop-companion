import { beforeEach, describe, expect, it, vi } from "vitest";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";
import { runHandshake, startRendererIpc } from "./rendererIpc";
import type { RendererSnapshot } from "../../shared/generated/RendererSnapshot";
import type { CharacterRuntime } from "../runtime/CharacterRuntime";

vi.mock("@tauri-apps/api/core", () => ({ invoke: vi.fn() }));
vi.mock("@tauri-apps/api/event", () => ({ listen: vi.fn() }));
beforeEach(() => vi.clearAllMocks());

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

describe("renderer IPC lifecycle", () => {
  it("unlistens and stops a late handshake after cleanup", async () => {
    let resolveHello!: (value: RendererSnapshot) => void;
    const helloPromise = new Promise<RendererSnapshot>((resolve) => { resolveHello = resolve; });
    const unlisten = vi.fn();
    vi.mocked(listen).mockResolvedValue(unlisten);
    vi.mocked(invoke).mockImplementation((command) => command === "renderer_hello" ? helloPromise as never : Promise.resolve() as never);
    const controller = new AbortController();
    const runtime = { clipNames: ["idle"], expressionNames: ["neutral"] } as unknown as CharacterRuntime;
    const start = startRendererIpc(runtime, vi.fn(), { signal: controller.signal });
    await vi.waitFor(() => expect(invoke).toHaveBeenCalledWith("renderer_hello", expect.anything()));
    controller.abort();
    await expect(start).rejects.toThrow("disposed");
    resolveHello(snapshot);
    await Promise.resolve();
    expect(unlisten).toHaveBeenCalledOnce();
    expect(invoke).not.toHaveBeenCalledWith("renderer_ready", expect.anything());
  });

  it("supports StrictMode setup, cleanup, setup without keeping the old heartbeat", async () => {
    vi.useFakeTimers();
    const unlistenA = vi.fn(), unlistenB = vi.fn();
    vi.mocked(listen).mockResolvedValueOnce(unlistenA).mockResolvedValueOnce(unlistenB);
    vi.mocked(invoke).mockImplementation((command) => command === "renderer_hello"
      ? Promise.resolve(snapshot) as never : Promise.resolve() as never);
    const runtime = { clipNames: ["idle"], expressionNames: ["neutral"], update: vi.fn() } as unknown as CharacterRuntime;
    const first = await startRendererIpc(runtime, vi.fn());
    first.dispose();
    const second = await startRendererIpc(runtime, vi.fn());
    await vi.advanceTimersByTimeAsync(3000);
    expect(unlistenA).toHaveBeenCalledOnce();
    expect(invoke).toHaveBeenCalledTimes(5); // hello + ready for each setup, one heartbeat for the live setup
    second.dispose();
    vi.useRealTimers();
  });

  it("recovers with a fresh epoch and drops events from the previous epoch", async () => {
    vi.useFakeTimers();
    let callback: ((event: { payload: { epoch: number } }) => void) | undefined;
    let helloCount = 0;
    vi.mocked(listen).mockImplementation(async (_event, handler) => {
      callback = handler as (event: { payload: { epoch: number } }) => void;
      return () => {};
    });
    vi.mocked(invoke).mockImplementation((command) => {
      if (command === "renderer_hello") return Promise.resolve({ epoch: ++helloCount === 1 ? 4 : 5, state_intents: [] }) as never;
      if (command === "renderer_heartbeat") return Promise.reject(new Error("offline")) as never;
      return Promise.resolve() as never;
    });
    const playBody = vi.fn();
    const runtime = { clipNames: ["idle", "tilt"], expressionNames: ["neutral"], update: vi.fn(), playBody } as unknown as CharacterRuntime;
    const session = await startRendererIpc(runtime, vi.fn());
    await vi.advanceTimersByTimeAsync(3000);
    expect(invoke).toHaveBeenCalledWith("renderer_ready", { ready: { epoch: 5 } });
    callback?.({ payload: { epoch: 4 } });
    session.drain();
    expect(playBody).not.toHaveBeenCalled();
    session.dispose();
    vi.useRealTimers();
  });
});
