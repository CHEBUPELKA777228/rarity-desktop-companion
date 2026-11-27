import type { Snapshot } from "../runtime/CharacterRuntime";
export interface StageView { readonly element:HTMLCanvasElement; resize(width:number,height:number,dpr:number):void; render(snapshot:Snapshot):void; destroy():void; }
