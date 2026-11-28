import { describe, expect, it } from "vitest";
import { CharacterRuntime } from "./CharacterRuntime";
import type { CharacterData, CharacterManifest, LoadedLayer } from "../model/manifest";
const layer:LoadedLayer={width:2,height:2,sourceWidth:2,sourceHeight:2,rasterScale:1,pixels:new Uint8ClampedArray([0,0,0,255,0,0,0,0,0,0,0,0,0,0,0,0]),image:{} as HTMLImageElement,raster:{} as HTMLCanvasElement};
function makeData(overrides:Partial<CharacterManifest>={}):CharacterData{const manifest:CharacterManifest={schema_version:1,id:"test",canvas:{width:100,height:100},nodes:[{id:"root",parent:null,pivot:[0,0],channel:"body"},{id:"shape",parent:"root",pivot:[10,20],channel:"expression",layer:{src:"pixel.svg",origin:[10,20]}}],clips:{idle:"idle.json"},expressions:"expressions.json",default_body:"idle",default_expression:"neutral",...overrides};return{manifest,clips:{idle:{duration_ms:1000,loop:true,tracks:[]}},expressionData:{transition_ms:200,expressions:{neutral:{set:[]},happy:{set:[{node:"shape",prop:"y",v:10}]}}},layers:{"pixel.svg":layer},rasterScale:1};}
describe("CharacterRuntime",()=>{
 it("keeps legacy blink and gaze clocks running without a life profile",()=>{const data=makeData({blink:{interval_ms:[200,200],duration_ms:[80,80],double_chance:0,targets:[{node:"shape",prop:"scale_y",open:1,closed:0}]}});const rt=new CharacterRuntime(data,5);let min=1;for(let i=0;i<80;i++){rt.update(.02);min=Math.min(min,rt.snapshot().entries[0].matrix.d);}expect(min).toBeLessThan(.5);});
 it("is deterministic and composes breathing into the shared snapshot",()=>{const data=makeData();data.life={schema_version:1,modes:{unfocused_speed:.4},breathing:{period_ms:[4000,4000],targets:[{node:"root",axis:"scale_y",amplitude:.01}]},events:{interval_ms:[60000,60000],duration_ms:[1000,1000],external_lease_ms:1000,recent_limit:0,actions:[{type:"expression",name:"happy",weight:1,cooldown_ms:0}]}};const a=new CharacterRuntime(data,81),b=new CharacterRuntime(data,81);for(let i=0;i<60;i++){a.update(1/60);b.update(1/60);expect(a.snapshot()).toEqual(b.snapshot());}expect(a.snapshot().entries).toHaveLength(1);});
 it("does not let a procedural offset compete with an active clip property",()=>{const data=makeData();data.life={schema_version:1,modes:{unfocused_speed:1},breathing:{period_ms:[4000,4000],targets:[{node:"root",axis:"scale_y",amplitude:.08}]},events:{interval_ms:[60000,60000],duration_ms:[1000,1000],external_lease_ms:0,recent_limit:0,actions:[{type:"expression",name:"happy",weight:1,cooldown_ms:0}]}};data.clips.idle={duration_ms:1000,loop:true,tracks:[{node:"root",prop:"scale_y",keys:[{t:0,v:1.2}]}]};const rt=new CharacterRuntime(data);rt.update(.05);expect(rt.snapshot().entries[0].matrix.d).toBeCloseTo(1.2);});
 it("hands head rotation back to LifeLayer smoothly as a body clip fades out",()=>{
  const data=makeData();
  data.life={schema_version:1,modes:{unfocused_speed:1},head:{node:"root",max_rotation_deg:8,interval_ms:[100,100],transition_ms:[5000,5000]},events:{interval_ms:[60000,60000],duration_ms:[1000,1000],external_lease_ms:0,recent_limit:0,actions:[{type:"expression",name:"happy",weight:1,cooldown_ms:0}]}};
  data.clips.tilt={duration_ms:1000,loop:true,tracks:[{node:"root",prop:"rotation_deg",keys:[{t:0,v:4}]}]};
  data.manifest.clips.tilt="tilt.json";
  const runtime=new CharacterRuntime(data,31415);
  const rotation=()=>{const matrix=runtime.snapshot().entries[0].matrix;return Math.atan2(matrix.b,matrix.a)*180/Math.PI;};
  for(let i=0;i<50;i++)runtime.update(.1);
  const lifeRotationBefore=rotation();
  expect(Math.abs(lifeRotationBefore)).toBeGreaterThan(.05);

  runtime.playBody("tilt",{fade_ms:0});
  runtime.update(.1);
  expect(rotation()).toBeCloseTo(4,3);
  runtime.playBody("idle",{fade_ms:2000});

  let previous=rotation();
  let largestFrameChange=0;
  let largestHandoffChange=0;
  for(let i=0;i<180;i++){
   runtime.update(.1);
   const current=rotation();
   largestFrameChange=Math.max(largestFrameChange,Math.abs(current-previous));
   if(i>=100)largestHandoffChange=Math.max(largestHandoffChange,Math.abs(current-previous));
   previous=current;
  }
  expect(Math.abs(rotation())).toBeLessThan(8.1);
  expect(largestFrameChange).toBeLessThan(.75);
  expect(largestHandoffChange).toBeLessThan(.5);
 });
 it("hit-tests the opaque texel and misses the transparent one",()=>{const rt=new CharacterRuntime(makeData());expect(rt.hitTest(10.5,20.5)).toBe(true);expect(rt.hitTest(11.5,20.5)).toBe(false);});
 it("uses the same parent rotation for rendered transform and hit test",()=>{const data=makeData({nodes:[{id:"root",parent:null,pivot:[0,0],channel:"body"},{id:"shape",parent:"root",pivot:[10,20],channel:"expression",layer:{src:"pixel.svg",origin:[10,20]}}]});data.clips.idle={duration_ms:1000,loop:true,tracks:[{node:"root",prop:"rotation_deg",keys:[{t:0,v:90}]}]};const rt=new CharacterRuntime(data);rt.update(.01);const m=rt.snapshot().entries[0].matrix;expect(m.a).toBeCloseTo(0,6);expect(m.b).toBeCloseTo(1,6);expect(m.c).toBeCloseTo(-1,6);expect(m.tx).toBeCloseTo(-20,6);expect(m.ty).toBeCloseTo(10,6);expect(rt.hitTest(-20.5,10.5)).toBe(true);expect(rt.hitTest(10.5,20.5)).toBe(false);});
 it("starts a replacement expression transition from the current value",()=>{const rt=new CharacterRuntime(makeData());rt.setExpression("happy");rt.update(.1);const mid=rt.snapshot().entries[0].matrix.ty;expect(mid).toBeCloseTo(25,3);rt.setExpression("neutral");const immediately=rt.snapshot().entries[0].matrix.ty;expect(immediately).toBeCloseTo(mid,6);});
 it("accepts deterministic body playback",()=>{const rt=new CharacterRuntime(makeData());expect(rt.clipNames).toEqual(["idle"]);expect(rt.expressionNames).toEqual(["neutral","happy"]);expect(()=>rt.playBody("unknown")).toThrow("Unknown body clip");});
 it("selects, starts, visibly composes, completes, and returns a body gesture",()=>{
  const data=makeData();
  data.clips.tilt={duration_ms:500,loop:false,tracks:[{node:"root",prop:"rotation_deg",keys:[{t:0,v:12},{t:500,v:12}]}]};
  data.manifest.clips.tilt="tilt.json";
  data.life={schema_version:1,modes:{unfocused_speed:1},events:{interval_ms:[100,100],duration_ms:[1000,1000],external_lease_ms:0,recent_limit:0,actions:[{type:"body_clip",name:"tilt",weight:1,cooldown_ms:0}]}};
  const runtime=new CharacterRuntime(data,123);
  const angle=()=>{const m=runtime.snapshot().entries[0].matrix;return Math.atan2(m.b,m.a)*180/Math.PI;};
  const before=angle();
  runtime.update(.1);
  expect(runtime.getLifeDiagnostics()).toMatchObject({selected:1,started:1,currentEvent:"body_clip:tilt"});
  for(let i=0;i<6;i++)runtime.update(.1);
  expect(Math.abs(angle()-before)).toBeGreaterThan(1);
  expect(runtime.getLifeDiagnostics().completed).toBe(0);
  for(let i=0;i<5;i++)runtime.update(.1);
  expect(runtime.getLifeDiagnostics()).toMatchObject({completed:1,returned:1});
 });
 it("records body lease suppression with a reason",()=>{
  const data=makeData();
  data.clips.tilt={duration_ms:500,loop:false,tracks:[]};
  data.manifest.clips.tilt="tilt.json";
  data.life={schema_version:1,modes:{unfocused_speed:1},events:{interval_ms:[100,100],duration_ms:[500,500],external_lease_ms:500,recent_limit:0,actions:[{type:"body_clip",name:"tilt",weight:1,cooldown_ms:0}]}};
  const runtime=new CharacterRuntime(data,123);
  runtime.playBody("idle");
  runtime.update(.1);
  expect(runtime.getLifeDiagnostics()).toMatchObject({selected:1,started:0,suppressed:{"body lease":1}});
 });
 it("crossfades body clips without a transform jump",()=>{const data=makeData();data.clips.idle={duration_ms:1000,loop:true,tracks:[{node:"root",prop:"scale_x",keys:[{t:0,v:2}]}]};data.clips.tilt={duration_ms:1000,loop:true,tracks:[{node:"root",prop:"scale_x",keys:[{t:0,v:3}]}]};data.manifest.clips.tilt="tilt.json";const rt=new CharacterRuntime(data);rt.update(.01);const before=rt.snapshot().entries[0].matrix.a;rt.playBody("tilt",{fade_ms:1000});rt.update(.01);const after=rt.snapshot().entries[0].matrix.a;expect(Math.abs(after-before)).toBeLessThan(.1);});
 it("smooths gaze toward a bounded direction",()=>{const data=makeData({gaze:{interval_ms:[800,3500],amplitude:.6,smoothing_ms:80,targets:[{node:"shape",range:[6,4]}]}});const rt=new CharacterRuntime(data);rt.lookAt({x:1,y:-1});rt.update(.1);const m=rt.snapshot().entries[0].hitMatrix;expect(m.tx).toBeGreaterThan(10);expect(m.tx).toBeLessThan(16);expect(m.ty).toBeGreaterThan(16);expect(m.ty).toBeLessThan(20);});
 it("uses seeded timing and produces a close double blink",()=>{const data=makeData({blink:{interval_ms:[250,300],duration_ms:[80,100],double_chance:1,targets:[{node:"shape",prop:"scale_y",open:1,closed:0}]}});const rt=new CharacterRuntime(data,37),starts:number[]=[];let previous=1;for(let i=0;i<2500;i++){rt.update(.02);const value=rt.snapshot().entries[0].matrix.d;if(previous>=.8&&value<.8)starts.push(i*.02);previous=value;}expect(starts.length).toBeGreaterThan(4);expect(Math.min(...starts.slice(1).map((t,i)=>t-starts[i]))).toBeLessThan(.5);});
 it("keeps gaze close across 60 and 144 Hz updates",()=>{const data=makeData({gaze:{interval_ms:[800,3500],amplitude:.6,smoothing_ms:80,targets:[{node:"shape",range:[6,4]}]}}),a=new CharacterRuntime(data),b=new CharacterRuntime(data);a.lookAt({x:.7,y:-.4});b.lookAt({x:.7,y:-.4});for(let i=0;i<60;i++)a.update(1/60);for(let i=0;i<144;i++)b.update(1/144);expect(a.snapshot().entries[0].hitMatrix.tx).toBeCloseTo(b.snapshot().entries[0].hitMatrix.tx,2);});
});
