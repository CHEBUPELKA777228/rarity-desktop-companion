import type { CharacterManifest, Clip, Expression, Property } from "./manifest";
const props = new Set<Property>(["x", "y", "rotation_deg", "scale_x", "scale_y", "alpha"]);
function fail(path: string, message: string): never { throw new Error(`${path}: ${message}`); }
function onlyKeys(value:unknown,path:string,allowed:string[]){if(!value||typeof value!=="object"||Array.isArray(value))return;for(const key of Object.keys(value))if(!allowed.includes(key))fail(`${path?`${path}.`:""}${key}`,"unknown property");}
export function validateCharacter(m: CharacterManifest, clips: Record<string, Clip>, expressions: Record<string, Expression>): void {
  onlyKeys(m,"",["schema_version","id","canvas","nodes","clips","expressions","default_body","default_expression","blink","gaze","hit"]);
  if (!m || m.schema_version !== 1) fail("schema_version", "expected 1");
  onlyKeys(m.canvas,"canvas",["width","height"]);
  if (!m.id || !m.canvas || m.canvas.width <= 0 || m.canvas.height <= 0 || !Array.isArray(m.nodes)) fail("character", "invalid header");
  const nodes = new Map<string, (typeof m.nodes)[number]>();
  m.nodes.forEach((n, i) => { onlyKeys(n,`nodes[${i}]`,["id","parent","pivot","channel","z","layer","variants","default_variant"]); if (!n.id || nodes.has(n.id)) fail(`nodes[${i}].id`, "duplicate or empty id"); if (n.channel !== "body" && n.channel !== "expression") fail(`nodes[${i}].channel`, "unknown channel"); nodes.set(n.id, n); });
  m.nodes.forEach((n, i) => { if (n.parent && !nodes.has(n.parent)) fail(`nodes[${i}].parent`, "unknown node"); if (n.layer && n.variants) fail(`nodes[${i}]`, "layer and variants are exclusive"); if(n.layer)onlyKeys(n.layer,`nodes[${i}].layer`,["src","origin"]);for(const [variant,ref]of Object.entries(n.variants??{}))onlyKeys(ref,`nodes[${i}].variants.${variant}`,["src","origin"]);if (n.default_variant && !n.variants?.[n.default_variant]) fail(`nodes[${i}].default_variant`, "unknown variant"); });
  for (const n of m.nodes) { const seen = new Set<string>(); let p: string | null = n.id; while (p) { if (seen.has(p)) fail(`nodes.${n.id}.parent`, "parent cycle"); seen.add(p); p = nodes.get(p)?.parent ?? null; } }
  if(!m.clips[m.default_body])fail("default_body","unknown body clip");
  for (const name of Object.keys(m.clips)) if (!clips[name]) fail(`clips.${name}`, "clip missing");
  if (!expressions[m.default_expression]) fail("default_expression", "unknown expression");
  for (const [name, clip] of Object.entries(clips)) {onlyKeys(clip,`clips.${name}`,["duration_ms","loop","tracks"]);for (const [i, track] of clip.tracks.entries()) { onlyKeys(track,`clips.${name}.tracks[${i}]`,["node","prop","keys"]); const node=nodes.get(track.node);if (!node) fail(`clips.${name}.tracks[${i}].node`, "unknown node");if(node.channel!=="body")fail(`clips.${name}.tracks[${i}].node`,"clip may only write body-owned nodes"); if (!props.has(track.prop)) fail(`clips.${name}.tracks[${i}].prop`, "unknown property"); for(const [j,key]of track.keys.entries())onlyKeys(key,`clips.${name}.tracks[${i}].keys[${j}]`,["t","v","ease"]); }}
  for (const [name, expr] of Object.entries(expressions)) {onlyKeys(expr,`expressions.${name}`,["set","variants"]);for (const [i, set] of expr.set.entries()) {onlyKeys(set,`expressions.${name}.set[${i}]`,["node","prop","v"]);const n = nodes.get(set.node); if (!n) fail(`expressions.${name}.set[${i}].node`, "unknown node"); if (n.channel !== "expression") fail(`expressions.${name}.set[${i}].node`, "node is not expression-owned"); if (!props.has(set.prop)) fail(`expressions.${name}.set[${i}].prop`, "unknown property"); } for (const [nodeId, variant] of Object.entries(expr.variants ?? {})) if (!nodes.get(nodeId)?.variants?.[variant]) fail(`expressions.${name}.variants.${nodeId}`, "unknown variant"); }
  for (const target of [...(m.blink?.targets ?? []), ...(m.gaze?.targets ?? []).map(t => ({ node: t.node }))]) if (!nodes.has(target.node)) fail(`target.${target.node}`, "unknown node");
}
