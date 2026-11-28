import type { CharacterData, Property } from "../model/manifest";
import { ease } from "./easing";
import { deriveSeed, LifeDirector, type LifeEvent, type LifeMode, type LifeOffset } from "./life";
import { mulberry32 } from "./rng";
import { buildWorld, REST, type Pose } from "./world";
import { inverse, point, type Matrix } from "./transform";

export type SnapshotEntry = { node: string; matrix: Matrix; hitMatrix: Matrix; alpha: number; textureKey: string; variantAlpha: number };
export type Snapshot = { entries: SnapshotEntry[]; width: number; height: number };
type ClipState = { name: string; time: number; weight: number; target: number; fade: number };
type AmbientExpression = { name: string; base: string; revision: number; returnsAt: number };
type AmbientBody = { name: string; revision: number; returnsAt: number };
export type CharacterLifeDiagnostics = {
  currentEvent?: string;
  nextEventInMs: number | null;
  mode: LifeMode;
  selected: number;
  started: number;
  suppressed: Record<string, number>;
  completed: number;
  returned: number;
};

/** Sole pose composer for both PixiJS and Canvas 2D StageViews. */
export class CharacterRuntime {
  private readonly life: LifeDirector;
  private readonly gazeRandom: () => number;
  private readonly blinkRandom: () => number;
  private clips: ClipState[] = [];
  private expressionName: string;
  private expressionFrom: Record<string, Pose> = {};
  private expressionProgress = 1;
  private expressionDuration = 0;
  private look: { x: number; y: number } | null = null;
  private gaze = { x: 0, y: 0 };
  private gazeTarget = { x: 0, y: 0 };
  private nextGaze = 1;
  private nextBlink = 3;
  private blink = 0;
  private blinkDuration = 0.15;
  private blinkClosing = false;
  private doublePending = false;
  private lifeMode: LifeMode = "active";
  private lifeOffsets: Record<string, LifeOffset> = {};
  private expressionRevision = 0;
  private bodyRevision = 0;
  private expressionLeaseUntil = 0;
  private bodyLeaseUntil = 0;
  private externalBodyName: string;
  private ambientExpression?: AmbientExpression;
  private ambientBody?: AmbientBody;
  private lifeCounts = { started: 0, suppressed: {} as Record<string, number>, completed: 0, returned: 0 };
  private readonly pose: Record<string, Pose> = {};
  private readonly variants: Record<string, Record<string, number>> = {};

  constructor(private readonly data: CharacterData, seed = 1) {
    this.life = new LifeDirector(data.life, deriveSeed(seed, 0xa4093822));
    this.gazeRandom = mulberry32(deriveSeed(seed, 0x299f31d0));
    this.blinkRandom = mulberry32(deriveSeed(seed, 0x082efa98));
    this.expressionName = data.manifest.default_expression;
    this.externalBodyName = data.manifest.default_body;
    this.clips = [{ name: data.manifest.default_body, time: 0, weight: 1, target: 1, fade: 0 }];
    for (const node of data.manifest.nodes) {
      if (!node.variants) continue;
      const active = data.expressionData.expressions[this.expressionName]?.variants?.[node.id]
        ?? node.default_variant
        ?? Object.keys(node.variants)[0];
      this.variants[node.id] = Object.fromEntries(Object.keys(node.variants).map((name) => [name, Number(name === active)]));
    }
    this.chooseGaze();
    this.scheduleBlink();
  }

  playBody(name: string, options: { fade_ms?: number } = {}): void {
    if (!this.data.clips[name]) throw new Error(`Unknown body clip: ${name}`);
    this.bodyRevision += 1;
    this.ambientBody = undefined;
    this.externalBodyName = name;
    this.bodyLeaseUntil = this.life.time + this.life.externalLeaseSeconds;
    this.playBodyClip(name, options.fade_ms ?? 350);
  }

  setExpression(name: string, options: { transition_ms?: number } = {}): void {
    if (!this.data.expressionData.expressions[name]) throw new Error(`Unknown expression: ${name}`);
    this.expressionRevision += 1;
    this.ambientExpression = undefined;
    this.expressionLeaseUntil = this.life.time + this.life.externalLeaseSeconds;
    this.setExpressionPose(name, options.transition_ms);
  }

  lookAt(direction: { x: number; y: number } | null): void {
    this.look = direction ? { x: clamp(direction.x, -1, 1), y: clamp(direction.y, -1, 1) } : null;
  }

  /** Focus slows ambient motion; hidden/suspended modes freeze its clock and event timers. */
  setLifeMode(mode: LifeMode): void {
    if (mode === this.lifeMode) return;
    const wasSuppressed = this.lifeMode === "hidden" || this.lifeMode === "suspended";
    const isSuppressed = mode === "hidden" || mode === "suspended";
    this.lifeMode = mode;
    if (isSuppressed) {
      this.look = null;
      this.blink = 0;
      this.blinkClosing = false;
      this.doublePending = false;
    } else if (wasSuppressed) {
      // Re-seed near-future idle timers; no hidden-time events are replayed.
      this.chooseGaze();
      this.scheduleBlink();
    }
  }

  update(dt: number): void {
    const frameDt = Number.isFinite(dt) ? clamp(dt, 0, 0.1) : 0;
    const frozen = this.lifeMode === "hidden" || this.lifeMode === "suspended";
    const animationDt = frozen ? 0 : frameDt;
    const oldLifeTime = this.life.time;
    const lifeStep = this.life.update(frameDt, this.lifeMode);
    const lifeDt = this.life.time - oldLifeTime;
    this.lifeOffsets = lifeStep.offsets;

    this.updateClips(animationDt);
    this.updateExpression(animationDt);
    this.updateVariantWeights(animationDt);
    this.updateGaze(lifeDt);
    this.updateBlink(lifeDt);
    this.returnAmbientEvents();
    if (lifeStep.event) this.startAmbientEvent(lifeStep.event);
    this.compose();
  }

  snapshot(): Snapshot {
    const origins: Record<string, [number, number]> = {};
    for (const node of this.data.manifest.nodes) origins[node.id] = this.origin(node.id);
    const world = buildWorld(this.data.manifest, this.pose, origins, this.data.rasterScale);
    const entries: SnapshotEntry[] = [];
    for (const node of this.data.manifest.nodes) {
      const entry = world[node.id];
      if (node.layer) entries.push({ node: node.id, matrix: entry.sprite, hitMatrix: entry.hit, alpha: entry.alpha, textureKey: node.layer.src, variantAlpha: 1 });
      for (const [key, weight] of Object.entries(this.variantWeights(node.id))) {
        if (node.variants?.[key]) entries.push({ node: node.id, matrix: entry.sprite, hitMatrix: entry.hit, alpha: entry.alpha, textureKey: node.variants[key].src, variantAlpha: weight });
      }
    }
    entries.sort((a, b) => (world[a.node].node.z ?? 0) - (world[b.node].node.z ?? 0));
    return { entries, width: this.data.manifest.canvas.width, height: this.data.manifest.canvas.height };
  }

  hitTest(x: number, y: number): boolean {
    const snapshot = this.snapshot();
    const nodes = new Map(this.data.manifest.nodes.map((node) => [node.id, node]));
    const threshold = this.data.manifest.hit?.alpha_threshold ?? 16;
    for (const entry of [...snapshot.entries].reverse()) {
      if (entry.alpha * entry.variantAlpha * 255 <= threshold || Math.abs(entry.hitMatrix.a * entry.hitMatrix.d - entry.hitMatrix.b * entry.hitMatrix.c) < 1e-12) continue;
      const node = nodes.get(entry.node)!;
      if (!node.layer && !node.variants?.[Object.keys(node.variants ?? {}).find((key) => node.variants?.[key].src === entry.textureKey) ?? ""]) continue;
      const local = point(inverse(entry.hitMatrix), x, y);
      const layer = this.data.layers[entry.textureKey];
      if (!layer) continue;
      const ix = Math.floor(local.x * layer.width / layer.sourceWidth);
      const iy = Math.floor(local.y * layer.height / layer.sourceHeight);
      if (ix >= 0 && iy >= 0 && ix < layer.width && iy < layer.height
        && layer.pixels[(iy * layer.width + ix) * 4 + 3] * entry.alpha * entry.variantAlpha > threshold) return true;
    }
    return false;
  }

  get clipNames(): string[] { return Object.keys(this.data.clips); }
  get expressionNames(): string[] { return Object.keys(this.data.expressionData.expressions); }

  getLifeDiagnostics(): CharacterLifeDiagnostics {
    const status = this.life.status();
    const suppressed = { ...status.suppressed };
    for (const [reason, count] of Object.entries(this.lifeCounts.suppressed)) suppressed[reason] = (suppressed[reason] ?? 0) + count;
    return { ...status, ...this.lifeCounts, suppressed };
  }

  private playBodyClip(name: string, fadeMs: number): void {
    const fade = Math.max(0, fadeMs / 1000);
    for (const clip of this.clips) { clip.target = 0; clip.fade = fade; }
    this.clips.push({ name, time: 0, weight: fade === 0 ? 1 : 0, target: 1, fade });
    if (fade === 0) this.clips = this.clips.filter((clip) => clip.target === 1);
  }

  private setExpressionPose(name: string, transitionMs?: number): void {
    this.expressionFrom = structuredClone(this.evaluatedExpressionPose());
    this.expressionName = name;
    this.expressionProgress = 0;
    this.expressionDuration = Math.max(0, (transitionMs ?? this.data.expressionData.transition_ms) / 1000);
    if (!this.expressionDuration) this.expressionProgress = 1;
  }

  private startAmbientEvent(event: LifeEvent): void {
    if (event.action.type === "expression") {
      if (this.life.time < this.expressionLeaseUntil) return this.suppressLifeEvent("expression lease");
      if (!this.data.expressionData.expressions[event.action.name]) return this.suppressLifeEvent("unsupported expression");
      const base = this.expressionName;
      this.setExpressionPose(event.action.name);
      this.ambientExpression = { name: event.action.name, base, revision: this.expressionRevision, returnsAt: this.life.time + event.duration_ms / 1000 };
      this.lifeCounts.started += 1;
      return;
    }
    if (this.life.time < this.bodyLeaseUntil) return this.suppressLifeEvent("body lease");
    if (!this.data.clips[event.action.name]) return this.suppressLifeEvent("unsupported body clip");
    this.playBodyClip(event.action.name, 350);
    this.ambientBody = { name: event.action.name, revision: this.bodyRevision, returnsAt: this.life.time + event.duration_ms / 1000 };
    this.lifeCounts.started += 1;
  }

  private suppressLifeEvent(reason: string): void {
    this.lifeCounts.suppressed[reason] = (this.lifeCounts.suppressed[reason] ?? 0) + 1;
  }

  private returnAmbientEvents(): void {
    if (this.ambientExpression && this.life.time >= this.ambientExpression.returnsAt) {
      const active = this.ambientExpression;
      this.ambientExpression = undefined;
      this.lifeCounts.completed += 1;
      if (active.revision === this.expressionRevision && this.expressionName === active.name) {
        this.setExpressionPose(active.base);
        this.lifeCounts.returned += 1;
      } else this.suppressLifeEvent("expression changed before return");
    }
    if (this.ambientBody && this.life.time >= this.ambientBody.returnsAt) {
      const active = this.ambientBody;
      this.ambientBody = undefined;
      this.lifeCounts.completed += 1;
      if (active.revision === this.bodyRevision) {
        this.playBodyClip(this.externalBodyName, 450);
        this.lifeCounts.returned += 1;
      } else this.suppressLifeEvent("body changed before return");
    }
  }

  private targetExpressionPose(): Record<string, Pose> {
    const result: Record<string, Pose> = {};
    const expression = this.data.expressionData.expressions[this.expressionName];
    for (const node of this.data.manifest.nodes) if (node.channel === "expression") result[node.id] = { ...REST };
    for (const setting of expression?.set ?? []) result[setting.node][setting.prop] = setting.v;
    return result;
  }

  private evaluatedExpressionPose(): Record<string, Pose> {
    const target = this.targetExpressionPose();
    const result: Record<string, Pose> = {};
    for (const node of this.data.manifest.nodes) {
      if (node.channel !== "expression") continue;
      const from = this.expressionFrom[node.id] ?? REST;
      const to = target[node.id] ?? REST;
      const t = this.expressionProgress;
      result[node.id] = {
        x: lerp(from.x, to.x, t), y: lerp(from.y, to.y, t),
        rotation_deg: lerp(from.rotation_deg, to.rotation_deg, t),
        scale_x: lerp(from.scale_x, to.scale_x, t), scale_y: lerp(from.scale_y, to.scale_y, t),
        alpha: lerp(from.alpha, to.alpha, t),
      };
    }
    return result;
  }

  private compose(): void {
    const target = this.targetExpressionPose();
    const deltas: Record<string, Pose> = {};
    for (const node of this.data.manifest.nodes) deltas[node.id] = { ...REST };
    for (const clipState of this.clips) {
      const clip = this.data.clips[clipState.name];
      const time = clip.loop ? clipState.time % Math.max(0.001, clip.duration_ms / 1000) : Math.min(clipState.time, clip.duration_ms / 1000);
      for (const track of clip.tracks) apply(deltas[track.node], track.prop, sample(track.keys, time * 1000), clipState.weight);
    }
    for (const node of this.data.manifest.nodes) {
      const pose = { ...REST };
      if (node.channel === "body") Object.assign(pose, deltas[node.id]);
      else {
        const from = this.expressionFrom[node.id] ?? REST;
        const to = target[node.id] ?? REST;
        const t = this.expressionProgress;
        pose.x = lerp(from.x, to.x, t); pose.y = lerp(from.y, to.y, t);
        pose.rotation_deg = lerp(from.rotation_deg, to.rotation_deg, t);
        pose.scale_x = lerp(from.scale_x, to.scale_x, t); pose.scale_y = lerp(from.scale_y, to.scale_y, t);
        pose.alpha = lerp(from.alpha, to.alpha, t);
      }
      this.pose[node.id] = pose;
    }

    // Mixer ownership: body clips own matching node/property pairs; Life offsets fill only the
    // remaining properties. Gaze and blink then own their configured expression properties.
    for (const [nodeId, offsets] of Object.entries(this.lifeOffsets)) {
      const pose = this.pose[nodeId];
      if (!pose) continue;
      for (const [property, value] of Object.entries(offsets) as [keyof LifeOffset, number][]) {
        // Blend LifeLayer in as clip ownership fades out. This avoids a one-frame jump
        // when the last owning clip is removed from the active clip list.
        const lifeWeight = 1 - this.clipOwnership(nodeId, property as Property);
        if (property === "scale_x" || property === "scale_y") pose[property] *= 1 + value * lifeWeight;
        else pose[property] += value * lifeWeight;
      }
    }
    for (const target of this.data.manifest.gaze?.targets ?? []) {
      const pose = this.pose[target.node];
      pose.x += this.gaze.x * target.range[0];
      pose.y += this.gaze.y * target.range[1];
    }
    for (const target of this.data.manifest.blink?.targets ?? []) {
      const pose = this.pose[target.node];
      pose[target.prop] = lerp(pose[target.prop], target.closed, this.blink);
    }
  }

  private clipOwnership(node: string, property: Property): number {
    const weight = this.clips.reduce((total, state) => total
      + (this.data.clips[state.name].tracks.some((track) => track.node === node && track.prop === property)
        ? state.weight : 0), 0);
    return clamp(weight, 0, 1);
  }

  private updateVariantWeights(dt: number): void {
    for (const node of this.data.manifest.nodes) {
      if (!node.variants) continue;
      const target = this.data.expressionData.expressions[this.expressionName]?.variants?.[node.id]
        ?? node.default_variant ?? Object.keys(node.variants)[0];
      const weights = this.variants[node.id] ?? {};
      for (const name of Object.keys(node.variants)) weights[name] = (weights[name] ?? 0)
        + (Number(name === target) - (weights[name] ?? 0)) * Math.min(1, dt / Math.max(0.001, this.expressionDuration || 0.001));
      const total = Object.values(weights).reduce((sum, value) => sum + value, 0) || 1;
      for (const name of Object.keys(weights)) weights[name] /= total;
      this.variants[node.id] = weights;
    }
  }

  private updateExpression(dt: number): void {
    if (this.expressionProgress < 1) this.expressionProgress = Math.min(1, this.expressionProgress + dt / Math.max(0.001, this.expressionDuration));
  }

  private updateClips(dt: number): void {
    for (const clip of this.clips) {
      clip.time += dt;
      if (clip.fade > 0) clip.weight += (clip.target - clip.weight) * Math.min(1, dt / clip.fade);
      else clip.weight = clip.target;
    }
    this.clips = this.clips.filter((clip) => clip.target > 0 || clip.weight > 0.005);
  }

  private updateGaze(dt: number): void {
    const config = this.data.manifest.gaze;
    if (!config) return;
    if (!this.look && this.life.time >= this.nextGaze) this.chooseGaze();
    const destination = this.look ?? this.gazeTarget;
    const k = 1 - Math.exp(-dt / Math.max(0.001, config.smoothing_ms / 1000));
    this.gaze.x += (destination.x - this.gaze.x) * k;
    this.gaze.y += (destination.y - this.gaze.y) * k;
  }

  private chooseGaze(): void {
    const config = this.data.manifest.gaze;
    if (!config) return;
    const amplitude = config.amplitude ?? 0.6;
    this.gazeTarget = { x: (this.gazeRandom() * 2 - 1) * amplitude, y: (this.gazeRandom() * 2 - 1) * amplitude };
    this.nextGaze = this.life.time + range(this.gazeRandom, config.interval_ms) / 1000;
  }

  private scheduleBlink(): void {
    const config = this.data.manifest.blink;
    if (!config) return;
    this.nextBlink = this.life.time + range(this.blinkRandom, config.interval_ms) / 1000;
    this.blinkDuration = range(this.blinkRandom, config.duration_ms) / 1000;
  }

  private updateBlink(dt: number): void {
    const config = this.data.manifest.blink;
    if (!config) return;
    if (this.life.time >= this.nextBlink) { this.blinkClosing = true; this.nextBlink = Number.POSITIVE_INFINITY; }
    if (this.nextBlink !== Number.POSITIVE_INFINITY) return;
    this.blink = clamp(this.blink + (this.blinkClosing ? 1 : -1) * dt / Math.max(0.04, this.blinkDuration / 2), 0, 1);
    if (this.blink === 1) { this.blinkClosing = false; this.blinkDuration = range(this.blinkRandom, config.duration_ms) / 1000; }
    if (this.blink === 0 && !this.blinkClosing) {
      if (this.doublePending) { this.doublePending = false; this.scheduleBlink(); }
      else if (this.blinkRandom() < config.double_chance) { this.doublePending = true; this.nextBlink = this.life.time + 0.18; }
      else this.scheduleBlink();
    }
  }

  private origin(id: string): [number, number] {
    const node = this.data.manifest.nodes.find((candidate) => candidate.id === id)!;
    return (node.layer ?? node.variants?.[node.default_variant ?? ""])?.origin ?? [0, 0];
  }

  private variantWeights(id: string): Record<string, number> { return this.variants[id] ?? {}; }
}

function clamp(value: number, min: number, max: number): number { return Math.max(min, Math.min(max, value)); }
function lerp(a: number, b: number, t: number): number { return a + (b - a) * t; }
function range(random: () => number, bounds: [number, number]): number { return bounds[0] + random() * (bounds[1] - bounds[0]); }
function sample(keys: { t: number; v: number; ease?: string }[], time: number): number {
  if (!keys.length) return 0;
  if (time <= keys[0].t) return keys[0].v;
  for (let index = 0; index < keys.length - 1; index += 1) {
    const a = keys[index], b = keys[index + 1];
    if (time <= b.t) return lerp(a.v, b.v, ease(a.ease, (time - a.t) / Math.max(1, b.t - a.t)));
  }
  return keys[keys.length - 1].v;
}
function apply(pose: Pose, property: Property, value: number, weight: number): void {
  if (property === "scale_x" || property === "scale_y" || property === "alpha") pose[property] *= lerp(1, value, weight);
  else pose[property] += value * weight;
}
