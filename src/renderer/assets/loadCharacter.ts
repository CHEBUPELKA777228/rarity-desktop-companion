import type { CharacterData, CharacterManifest, Clip, Expression, LifeProfile, LoadedLayer } from "../model/manifest";
import { validateCharacter, validateLifeProfile } from "../model/validate";

async function json<T>(url:string):Promise<T>{ const r=await fetch(url); if(!r.ok) throw new Error(`Unable to load ${url}: ${r.status}`); return r.json() as Promise<T>; }
async function layer(src:string, maskMax:number, rasterScale:number):Promise<LoadedLayer>{ const image=new Image(); image.src=src; await image.decode(); const w=image.naturalWidth,h=image.naturalHeight,ratio=Math.min(1,maskMax/Math.max(w,h)); const c=document.createElement("canvas"); c.width=Math.max(1,Math.round(w*ratio)); c.height=Math.max(1,Math.round(h*ratio)); const ctx=c.getContext("2d",{willReadFrequently:true}); if(!ctx) throw new Error("Canvas 2D unavailable"); ctx.drawImage(image,0,0,c.width,c.height); const pixels=ctx.getImageData(0,0,c.width,c.height).data; const raster=document.createElement("canvas");raster.width=w*rasterScale;raster.height=h*rasterScale;const rctx=raster.getContext("2d");if(!rctx)throw new Error("Unable to rasterize SVG texture");rctx.scale(rasterScale,rasterScale);rctx.drawImage(image,0,0,w,h);return {width:c.width,height:c.height,sourceWidth:w,sourceHeight:h,rasterScale,pixels,image,raster}; }
export async function loadCharacter(base="/assets/characters/placeholder/"):Promise<CharacterData>{
 const manifest=await json<CharacterManifest>(`${base}character.json`);
 const [clipPairs,expressionData,life]=await Promise.all([Promise.all(Object.entries(manifest.clips).map(async([name,path])=>[name,await json<Clip>(`${base}${path}`)] as const)),json<{transition_ms:number;expressions:Record<string,Expression>}>(`${base}${manifest.expressions}`),manifest.life?json<LifeProfile>(`${base}${manifest.life}`):Promise.resolve(undefined)]);
 const clips=Object.fromEntries(clipPairs); validateCharacter(manifest,clips,expressionData.expressions);if(life)validateLifeProfile(life,manifest,clips,expressionData.expressions);
 const srcs=new Set<string>(); for(const n of manifest.nodes){if(n.layer)srcs.add(n.layer.src);for(const v of Object.values(n.variants??{}))srcs.add(v.src);}
 const rasterScale=Math.max(2,Math.ceil(window.devicePixelRatio||1));const loaded=await Promise.all([...srcs].map(async src=>[src,await layer(`${base}${src}`,manifest.hit?.mask_max_size??256,rasterScale)] as const));
 return {manifest,clips,expressionData,layers:Object.fromEntries(loaded),rasterScale,life};
}
