import type { CharacterData } from "../model/manifest";
import type { Snapshot } from "../runtime/CharacterRuntime";
import type { StageView } from "./StageView";
export class Canvas2DStageView implements StageView {
 readonly element=document.createElement("canvas");private ctx=this.element.getContext("2d");private scale=1;private ox=0;private oy=0;private dpr=1;
 constructor(private readonly data:CharacterData){if(!this.ctx)throw new Error("Canvas 2D unavailable");this.element.style.cssText="position:absolute;inset:0;width:100%;height:100%;display:block";}
 resize(width:number,height:number,dpr:number){this.dpr=dpr;this.element.width=Math.max(1,Math.round(width*dpr));this.element.height=Math.max(1,Math.round(height*dpr));this.scale=Math.min(width/this.data.manifest.canvas.width,height/this.data.manifest.canvas.height);this.ox=(width-this.data.manifest.canvas.width*this.scale)/2;this.oy=(height-this.data.manifest.canvas.height*this.scale)/2;}
 render(snapshot:Snapshot){const ctx=this.ctx;if(!ctx)return;ctx.setTransform(1,0,0,1,0,0);ctx.clearRect(0,0,this.element.width,this.element.height);ctx.setTransform(this.dpr*this.scale,0,0,this.dpr*this.scale,this.dpr*this.ox,this.dpr*this.oy);for(const e of snapshot.entries){const image=this.data.layers[e.textureKey]?.image;if(!image)continue;const m=e.hitMatrix;ctx.globalAlpha=e.alpha*e.variantAlpha;ctx.setTransform(this.dpr*this.scale*m.a,this.dpr*this.scale*m.b,this.dpr*this.scale*m.c,this.dpr*this.scale*m.d,this.dpr*(this.scale*m.tx+this.ox),this.dpr*(this.scale*m.ty+this.oy));ctx.drawImage(image,0,0);}ctx.globalAlpha=1;}
 destroy(){this.ctx?.clearRect(0,0,this.element.width,this.element.height);this.element.remove();}
}
