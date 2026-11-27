import type { CharacterData } from "../model/manifest";
import type { StageView } from "./StageView";
import { PixiStageView } from "./PixiStageView";
import { Canvas2DStageView } from "./Canvas2DStageView";
export async function createStageView(data:CharacterData):Promise<StageView>{try{return await PixiStageView.create(data);}catch(error){console.warn("Pixi transparent renderer could not start; using Canvas 2D",error);return new Canvas2DStageView(data);}}
