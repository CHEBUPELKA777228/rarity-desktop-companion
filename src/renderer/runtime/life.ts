import type { LifeAction, LifeProfile } from "../model/manifest";
import { mulberry32 } from "./rng";

export type LifeMode = "active" | "unfocused" | "hidden" | "suspended";
export type LifeOffset = { rotation_deg?: number; scale_x?: number; scale_y?: number };
export type LifeEvent = { action: LifeAction; duration_ms: number };
export type LifeStep = { offsets: Record<string, LifeOffset>; event?: LifeEvent };
export type LifeStatus = { selected: number; currentEvent?: string; nextEventInMs: number | null; mode: LifeMode; suppressed: Record<string, number> };

type SwayState = { node: string; amplitude: number; period: number; phase: number };

/** Local ambient controller. It emits pose offsets/events; CharacterRuntime owns composition. */
export class LifeDirector {
  private readonly profile?: LifeProfile;
  private readonly breathRandom: () => number;
  private readonly headRandom: () => number;
  private readonly swayRandom: () => number;
  private readonly eventRandom: () => number;
  private activeTime = 0;
  private previousMode: LifeMode = "active";
  private breathingPeriod = 1;
  private breathingPhase = 0;
  private swayStates: SwayState[] = [];
  private headValue = 0;
  private headVelocity = 0;
  private headTarget = 0;
  private headOmega = 3.2;
  private nextHeadAt = Number.POSITIVE_INFINITY;
  private nextEventAt: Record<"expression" | "body_clip", number> = { expression: Number.POSITIVE_INFINITY, body_clip: Number.POSITIVE_INFINITY };
  private eventBusyUntil = 0;
  private readonly actionCooldowns = new Map<string, number>();
  private recentActions: string[] = [];
  private selectedCount = 0;
  private currentEvent?: string;
  private readonly suppressed: Record<string, number> = {};

  constructor(profile: LifeProfile | undefined, seed = 1) {
    this.profile = profile;
    this.breathRandom = mulberry32(deriveSeed(seed, 0x243f6a88));
    this.headRandom = mulberry32(deriveSeed(seed, 0x85a308d3));
    this.swayRandom = mulberry32(deriveSeed(seed, 0x13198a2e));
    this.eventRandom = mulberry32(deriveSeed(seed, 0x03707344));
    if (!profile) return;

    if (profile.breathing) {
      this.breathingPeriod = sampleRange(this.breathRandom, profile.breathing.period_ms) / 1000;
      this.breathingPhase = this.breathRandom() * Math.PI * 2;
    }
    this.swayStates = (profile.sway?.targets ?? []).map((target) => ({
      node: target.node,
      amplitude: target.amplitude_deg,
      period: sampleRange(this.swayRandom, target.period_ms) / 1000,
      phase: target.phase_rad ?? this.swayRandom() * Math.PI * 2,
    }));
    if (profile.head) this.nextHeadAt = this.sampleHeadInterval();
    for (const type of ["expression", "body_clip"] as const) {
      if (profile.events.actions.some((action) => action.type === type)) this.nextEventAt[type] = this.sampleEventInterval(type);
    }
  }

  get time(): number {
    return this.activeTime;
  }

  get externalLeaseSeconds(): number {
    return (this.profile?.events.external_lease_ms ?? 0) / 1000;
  }

  status(): LifeStatus {
    const rawRemaining = Math.min(...Object.values(this.nextEventAt));
    const speed = this.previousMode === "unfocused" ? (this.profile?.modes.unfocused_speed ?? 1) : 1;
    const nextEventInMs = this.previousMode === "hidden" || this.previousMode === "suspended" || !Number.isFinite(rawRemaining)
      ? null
      : Math.max(0, (Math.max(rawRemaining, this.eventBusyUntil) - this.activeTime) * 1000 / Math.max(speed, Number.EPSILON));
    return {
      selected: this.selectedCount,
      currentEvent: this.currentEvent,
      nextEventInMs,
      mode: this.previousMode,
      suppressed: { ...this.suppressed },
    };
  }

  /** Advances only visible/active time. Resume starts fresh timers instead of replaying missed events. */
  update(dt: number, mode: LifeMode): LifeStep {
    if (mode === "hidden" || mode === "suspended") {
      this.previousMode = mode;
      return { offsets: {} };
    }

    const resumed = this.previousMode === "hidden" || this.previousMode === "suspended";
    this.previousMode = mode;
    const step = Number.isFinite(dt) ? Math.max(0, Math.min(0.1, dt)) : 0;
    const speed = mode === "unfocused" ? (this.profile?.modes.unfocused_speed ?? 1) : 1;
    const activeDt = step * speed;
    this.activeTime += activeDt;
    if (this.activeTime >= this.eventBusyUntil) this.currentEvent = undefined;

    if (!this.profile) return { offsets: {} };

    if (resumed) {
      if (this.profile.head) this.nextHeadAt = this.activeTime + this.sampleHeadInterval();
      for (const type of ["expression", "body_clip"] as const) {
        if (this.profile.events.actions.some((action) => action.type === type)) this.nextEventAt[type] = this.activeTime + this.sampleEventInterval(type);
      }
    }

    const offsets: Record<string, LifeOffset> = {};
    if (this.profile.breathing) {
      const cycle = Math.PI * 2 * this.activeTime / this.breathingPeriod + this.breathingPhase;
      const breath = Math.sin(cycle) * 0.88 + Math.sin(cycle * 2 - 0.35) * 0.12;
      for (const target of this.profile.breathing.targets) {
        addOffset(offsets, target.node, target.axis, target.amplitude * breath);
      }
    }

    this.updateHead(activeDt);
    if (this.profile.head && Math.abs(this.headValue) > 1e-5) {
      addOffset(offsets, this.profile.head.node, "rotation_deg", this.headValue);
    }
    for (const sway of this.swayStates) {
      const wave = Math.sin(Math.PI * 2 * this.activeTime / sway.period + sway.phase);
      addOffset(offsets, sway.node, "rotation_deg", sway.amplitude * wave);
    }

    return { offsets, event: this.chooseEventIfDue() };
  }

  private updateHead(dt: number): void {
    const config = this.profile?.head;
    if (!config) return;
    if (this.activeTime >= this.nextHeadAt) {
      this.headTarget = (this.headRandom() * 2 - 1) * config.max_rotation_deg;
      // An occasional settle toward center keeps the motion from wandering continuously.
      if (this.headRandom() < 0.35) this.headTarget = 0;
      const transitionMs = sampleRange(this.headRandom, config.transition_ms);
      this.headOmega = 4 / Math.max(0.25, transitionMs / 1000);
      this.nextHeadAt = this.activeTime + this.sampleHeadInterval();
    }

    if (dt <= 0) return;
    // Exact critically damped spring integration remains stable at the 100 ms frame clamp.
    const omega = this.headOmega;
    const displacement = this.headValue - this.headTarget;
    const tangent = this.headVelocity + omega * displacement;
    const decay = Math.exp(-omega * dt);
    this.headValue = this.headTarget + (displacement + tangent * dt) * decay;
    this.headVelocity = (this.headVelocity - omega * tangent * dt) * decay;
    this.headValue = Math.max(-config.max_rotation_deg, Math.min(config.max_rotation_deg, this.headValue));
  }

  private chooseEventIfDue(): LifeEvent | undefined {
    const config = this.profile?.events;
    if (!config || this.activeTime < this.eventBusyUntil) return undefined;
    const dueTypes = (["expression", "body_clip"] as const).filter((type) => this.activeTime >= this.nextEventAt[type]);
    if (!dueTypes.length) return undefined;
    const dueActions = config.actions.filter((action) => dueTypes.includes(action.type));
    const eligible = dueActions.filter((action) => {
      const id = actionId(action);
      return this.activeTime >= (this.actionCooldowns.get(id) ?? 0) && !this.recentActions.includes(id);
    });
    for (const action of dueActions) {
      const id = actionId(action);
      if (this.activeTime < (this.actionCooldowns.get(id) ?? 0)) {
        this.suppressed.cooldown = (this.suppressed.cooldown ?? 0) + 1;
        this.nextEventAt[action.type] = Math.max(this.actionCooldowns.get(id)!, this.activeTime + 0.05);
      } else if (this.recentActions.includes(id)) {
        this.suppressed["recent repeat"] = (this.suppressed["recent repeat"] ?? 0) + 1;
        this.nextEventAt[action.type] = this.activeTime + this.sampleEventInterval(action.type);
      }
    }
    const action = chooseWeightedAction(eligible, this.eventRandom());
    if (!action) {
      for (const type of dueTypes) {
        if (this.nextEventAt[type] <= this.activeTime) this.nextEventAt[type] = this.activeTime + this.sampleEventInterval(type);
      }
      return undefined;
    }
    const id = actionId(action);
    this.selectedCount += 1;
    this.currentEvent = id;
    this.actionCooldowns.set(id, this.activeTime + action.cooldown_ms / 1000);
    this.recentActions.push(id);
    while (this.recentActions.length > config.recent_limit) this.recentActions.shift();
    const duration = sampleLogNormal(this.eventRandom, config.duration_ms);
    this.nextEventAt[action.type] = this.activeTime + this.sampleEventInterval(action.type);
    this.eventBusyUntil = this.activeTime + duration / 1000;
    return { action, duration_ms: duration };
  }

  private sampleEventInterval(type: "expression" | "body_clip"): number {
    const config = this.profile!.events;
    const interval = type === "expression" ? config.expression_interval_ms : config.body_interval_ms;
    return sampleLogNormal(this.eventRandom, interval ?? config.interval_ms) / 1000;
  }

  private sampleHeadInterval(): number {
    return sampleLogNormal(this.headRandom, this.profile!.head!.interval_ms) / 1000;
  }
}

/** Pure weighted pick. `draw` is expected in [0,1), making tests deterministic. */
export function chooseWeightedAction(actions: LifeAction[], draw: number): LifeAction | undefined {
  const total = actions.reduce((sum, action) => sum + Math.max(0, action.weight), 0);
  if (!actions.length || total <= 0) return undefined;
  let cursor = Math.max(0, Math.min(0.999999999999, draw)) * total;
  for (const action of actions) {
    cursor -= Math.max(0, action.weight);
    if (cursor < 0) return action;
  }
  return actions[actions.length - 1];
}

export function sampleLogNormal(random: () => number, range: [number, number]): number {
  const [min, max] = range;
  if (min === max) return min;
  const u1 = Math.max(Number.EPSILON, random());
  const u2 = Math.max(Number.EPSILON, random());
  const standardNormal = Math.sqrt(-2 * Math.log(u1)) * Math.cos(Math.PI * 2 * u2);
  const mu = (Math.log(min) + Math.log(max)) / 2;
  const sigma = 0.38;
  const candidate = Math.exp(mu + standardNormal * sigma);
  return Math.max(min, Math.min(max, candidate));
}

function sampleRange(random: () => number, range: [number, number]): number {
  return range[0] + random() * (range[1] - range[0]);
}

function addOffset(offsets: Record<string, LifeOffset>, node: string, property: keyof LifeOffset, value: number): void {
  const offset = offsets[node] ?? (offsets[node] = {});
  offset[property] = (offset[property] ?? 0) + value;
}

function actionId(action: LifeAction): string {
  return `${action.type}:${action.name}`;
}

export function deriveSeed(seed: number, salt: number): number {
  let value = (seed ^ salt) >>> 0;
  value = Math.imul(value ^ (value >>> 16), 0x7feb352d);
  value = Math.imul(value ^ (value >>> 15), 0x846ca68b);
  return (value ^ (value >>> 16)) >>> 0;
}
