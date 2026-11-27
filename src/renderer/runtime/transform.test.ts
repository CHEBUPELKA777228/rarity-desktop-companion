import { describe, expect, it } from "vitest";
import { IDENTITY, inverse, localTransform, multiply, point, scale, translate } from "./transform";
import { buildWorld, REST } from "./world";
import type { CharacterManifest } from "../model/manifest";
const close=(a:number,b:number)=>expect(a).toBeCloseTo(b,6);
describe("rig transforms",()=>{
 it("keeps the rest pose at the canvas origin",()=>{const p=localTransform([180,270],REST);expect(p).toEqual(IDENTITY);const sprite=multiply(multiply(p,translate(15,26)),scale(.5,.5));expect(point(sprite,0,0)).toEqual({x:15,y:26});});
 it("rotates clockwise around a fixed pivot in y-down space",()=>{const m=localTransform([5,8],{...REST,rotation_deg:90});const pivot=point(m,5,8),east=point(m,6,8);close(pivot.x,5);close(pivot.y,8);close(east.x,5);close(east.y,9);});
 it("moves a child's pivot by its parent's rotation in a three-level chain",()=>{const manifest={nodes:[{id:"r",parent:null,pivot:[0,0],channel:"body"},{id:"p",parent:"r",pivot:[0,0],channel:"body"},{id:"c",parent:"p",pivot:[10,0],channel:"body"}]} as CharacterManifest;const world=buildWorld(manifest,{r:{...REST,x:4,y:5,rotation_deg:90,scale_x:1,scale_y:1,alpha:1},p:REST,c:REST},{},1);const q=point(world.c.world,10,0);close(q.x,4);close(q.y,15);});
 it("applies nonuniform scale before rotation",()=>{const m=localTransform([0,0],{...REST,rotation_deg:90,scale_x:2,scale_y:3});const q=point(m,1,1);close(q.x,-3);close(q.y,2);});
 it("maps nonzero layer origins to their canvas coordinates",()=>{const m=multiply(IDENTITY,translate(42,73));expect(point(m,0,0)).toEqual({x:42,y:73});});
 it("round-trips seeded random affine transforms",()=>{let seed=812;const rand=()=>{seed=(seed*1664525+1013904223)>>>0;return seed/4294967296;};for(let i=0;i<80;i++){const m=localTransform([rand()*200,rand()*200],{x:rand()*8-4,y:rand()*8-4,rotation_deg:rand()*360,scale_x:.5+rand()*2,scale_y:.5+rand()*2});const p={x:rand()*300,y:rand()*300},q=point(inverse(m),...Object.values(point(m,p.x,p.y)) as [number,number]);close(q.x,p.x);close(q.y,p.y);}});
});
