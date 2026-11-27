import { Application, Container, Matrix, Sprite, Texture } from "pixi.js";
import type { CharacterData } from "../model/manifest";
import type { Snapshot } from "../runtime/CharacterRuntime";
import type { StageView } from "./StageView";

export class PixiStageView implements StageView {
 private readonly app=new Application(); private readonly root=new Container(); private readonly sprites=new Map<string,Sprite>(); private scale=1; private offsetX=0; private offsetY=0; private constructor(private readonly data:CharacterData){this.app.stage.addChild(this.root);}
 element!:HTMLCanvasElement;
 static async create(data:CharacterData,dpr=window.devicePixelRatio||1){const view=new PixiStageView(data);await view.app.init({backgroundAlpha:0,antialias:true,autoStart:false,autoDensity:true,resolution:dpr,preference:"webgl",clearBeforeRender:true});view.element=view.app.canvas;view.app.ticker.stop();view.root.sortableChildren=true;const textures=new Map<string,Texture>();for(const n of data.manifest.nodes){const refs=[...(n.layer?[n.layer]:[]),...Object.values(n.variants??{})];for(const ref of refs){const layer=data.layers[ref.src];let tex=textures.get(ref.src);if(!tex){tex=Texture.from(layer.raster);textures.set(ref.src,tex);}const sprite=new Sprite(tex);sprite.anchor.set(0);sprite.zIndex=n.z??0;view.sprites.set(`${n.id}:${ref.src}`,sprite);view.root.addChild(sprite);}}view.element.style.background="transparent";view.element.style.display="block";view.element.style.width="100%";view.element.style.height="100%";view.element.style.pointerEvents="auto";return view;}
 resize(width:number,height:number,dpr:number){if(width<=0||height<=0)return;this.app.renderer.resolution=dpr;this.app.renderer.resize(width,height);this.scale=Math.min(width/this.data.manifest.canvas.width,height/this.data.manifest.canvas.height);this.offsetX=(width-this.data.manifest.canvas.width*this.scale)/2;this.offsetY=(height-this.data.manifest.canvas.height*this.scale)/2;}
 render(snapshot:Snapshot){for(const entry of snapshot.entries){const sprite=this.sprites.get(`${entry.node}:${entry.textureKey}`);if(!sprite)continue;const m=entry.matrix; sprite.setFromMatrix(new Matrix(m.a*this.scale,m.b*this.scale,m.c*this.scale,m.d*this.scale,m.tx*this.scale+this.offsetX,m.ty*this.scale+this.offsetY));sprite.alpha=entry.alpha*entry.variantAlpha;sprite.visible=sprite.alpha>.001;}this.app.renderer.render(this.app.stage);}
 destroy(){for(const s of this.sprites.values())s.destroy();this.sprites.clear();this.app.destroy(true,{children:true,texture:false,textureSource:false});}
}
