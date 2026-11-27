import { describe, expect, it } from "vitest";
import { Clock } from "./clock";
describe("Clock",()=>{it("clamps long frames to 100ms",()=>{const c=new Clock();expect(c.step(1000)).toBe(0);expect(c.step(1500)).toBe(.1);});it("resets after a pause",()=>{const c=new Clock();c.step(50);c.reset();expect(c.step(50000)).toBe(0);expect(c.step(50100)).toBeCloseTo(.1);});});
