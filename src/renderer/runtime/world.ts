import type { CharacterManifest, NodeDef } from "../model/manifest";
import { localTransform, multiply, scale, translate, type Matrix } from "./transform";
export type Pose = { x:number;y:number;rotation_deg:number;scale_x:number;scale_y:number;alpha:number };
export const REST: Pose = { x:0,y:0,rotation_deg:0,scale_x:1,scale_y:1,alpha:1 };
export type WorldEntry = { node: NodeDef; world: Matrix; hit:Matrix; sprite: Matrix; alpha: number };
export function buildWorld(m: CharacterManifest, pose: Record<string, Pose>, origins: Record<string,[number,number]>, rasterScale: number): Record<string,WorldEntry> {
  const defs=new Map(m.nodes.map(n=>[n.id,n])); const out:Record<string,WorldEntry>={}; const visiting=new Set<string>();
  const visit=(id:string):WorldEntry=>{ if(out[id]) return out[id]; if(visiting.has(id)) throw new Error(`Parent cycle at ${id}`); visiting.add(id); const node=defs.get(id)!; const p=pose[id]??REST; const local=localTransform(node.pivot,p); const parent=node.parent?visit(node.parent):null; const world=parent?multiply(parent.world,local):local; const alpha=p.alpha*(parent?.alpha??1); const origin=origins[id]??[0,0]; const hit=multiply(world,translate(origin[0],origin[1])); const sprite=multiply(hit,scale(1/rasterScale,1/rasterScale)); const entry={node,world,hit,sprite,alpha}; out[id]=entry; visiting.delete(id); return entry; };
  for(const n of m.nodes) visit(n.id); return out;
}
