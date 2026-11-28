import { describe, expect, it } from "vitest";
import type { LifeProfile } from "../model/manifest";
import { chooseWeightedAction, LifeDirector, sampleLogNormal } from "./life";

const profile: LifeProfile = {
  schema_version: 1,
  modes: { unfocused_speed: 0.25 },
  breathing: { period_ms: [4000, 4000], targets: [{ node: "body", axis: "scale_y", amplitude: 0.01 }] },
  head: { node: "head", max_rotation_deg: 2, interval_ms: [1000, 1000], transition_ms: [1000, 1000] },
  sway: { targets: [{ node: "tail", amplitude_deg: 1, period_ms: [3000, 3000], phase_rad: 0 }] },
  events: {
    interval_ms: [1000, 1000], duration_ms: [100, 100], external_lease_ms: 500, recent_limit: 1,
    actions: [
      { type: "expression", name: "calm", weight: 3, cooldown_ms: 0 },
      { type: "expression", name: "curious", weight: 1, cooldown_ms: 0 },
    ],
  },
};

describe("LifeDirector", () => {
  it("produces repeatable offsets and events for the same seed", () => {
    const a = new LifeDirector(profile, 42), b = new LifeDirector(profile, 42);
    for (let i = 0; i < 1200; i++) expect(a.update(0.1, "active")).toEqual(b.update(0.1, "active"));
  });

  it("keeps log-normal samples inside configured time bounds", () => {
    let state = 9;
    const random = () => { state = (state * 1664525 + 1013904223) >>> 0; return state / 0x1_0000_0000; };
    for (let i = 0; i < 1000; i++) {
      const sample = sampleLogNormal(random, [400, 900]);
      expect(sample).toBeGreaterThanOrEqual(400);
      expect(sample).toBeLessThanOrEqual(900);
    }
  });

  it("selects by weight and handles empty candidate lists", () => {
    expect(chooseWeightedAction(profile.events.actions, 0)).toBe(profile.events.actions[0]);
    expect(chooseWeightedAction(profile.events.actions, 0.74)).toBe(profile.events.actions[0]);
    expect(chooseWeightedAction(profile.events.actions, 0.76)).toBe(profile.events.actions[1]);
    expect(chooseWeightedAction([], 0.5)).toBeUndefined();
  });

  it("slows unfocused time, then resumes hidden time without catch-up", () => {
    const director = new LifeDirector(profile, 77);
    director.update(1, "active");
    const focusedTime = director.time;
    director.update(1, "unfocused");
    expect(director.time - focusedTime).toBeCloseTo(0.025); // per-frame delta is clamped to 100 ms
    const beforeHide = director.time;
    for (let i = 0; i < 1000; i++) expect(director.update(0.1, "hidden").event).toBeUndefined();
    expect(director.time).toBe(beforeHide);
    director.update(0.1, "active");
    expect(director.time).toBeCloseTo(beforeHide + 0.1);
    for (let i = 0; i < 5; i++) expect(director.update(0.1, "active").event).toBeUndefined();
  });

  it("emits actions at configured intervals and prevents immediate repeats", () => {
    const director = new LifeDirector(profile, 2);
    const emitted: string[] = [];
    for (let i = 0; i < 700; i++) {
      const event = director.update(0.1, "active").event;
      if (event) emitted.push(event.action.name);
    }
    expect(emitted.length).toBeGreaterThan(2);
    expect(emitted.every((name, index) => index === 0 || name !== emitted[index - 1])).toBe(true);
  });

  it("keeps an action unavailable during cooldown and makes it selectable after expiry", () => {
    const cooldownProfile: LifeProfile = {
      ...profile,
      events: {
        interval_ms: [1000, 1000],
        duration_ms: [100, 100],
        external_lease_ms: 0,
        recent_limit: 0,
        actions: [{ type: "expression", name: "calm", weight: 1, cooldown_ms: 3000 }],
      },
    };
    const director = new LifeDirector(cooldownProfile, 1234);
    const selectedAt: number[] = [];
    for (let frame = 0; frame < 39; frame += 1) {
      if (director.update(0.1, "active").event) selectedAt.push(director.time);
    }

    expect(selectedAt).toHaveLength(1);
    expect(selectedAt[0]).toBeCloseTo(1.1, 6);
    expect(director.time).toBeCloseTo(3.9, 6);
    expect(director.status().suppressed.cooldown).toBeGreaterThan(0);

    for (let frame = 0; frame < 5 && selectedAt.length < 2; frame += 1) {
      if (director.update(0.1, "active").event) selectedAt.push(director.time);
    }
    expect(selectedAt).toHaveLength(2);
    expect(selectedAt[1]).toBeGreaterThanOrEqual(selectedAt[0] + 3);
    expect(selectedAt[1]).toBeCloseTo(4.2, 6);
  });

  it("exposes the selected event and time remaining to the next selection", () => {
    const director = new LifeDirector(profile, 42);
    expect(director.status()).toMatchObject({ selected: 0, currentEvent: undefined, nextEventInMs: 1000 });
    director.update(0.1, "active");
    expect(director.status().nextEventInMs).toBeCloseTo(900);
    for (let i = 0; i < 10; i += 1) director.update(0.1, "active");
    expect(director.status()).toMatchObject({ selected: 1, currentEvent: expect.stringMatching(/expression:/) });
  });
});
