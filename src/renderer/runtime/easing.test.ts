import { describe, expect, it } from "vitest";
import { ease } from "./easing";
describe("easing curves",()=>{it("preserves endpoints",()=>{for(const name of ["linear","sine_in_out","quad_in","quad_out","quad_in_out","cubic_in_out"]){expect(ease(name,0)).toBe(0);expect(ease(name,1)).toBe(1);}});it("clamps input outside the interval",()=>{expect(ease("linear",-1)).toBe(0);expect(ease("linear",2)).toBe(1);});});
