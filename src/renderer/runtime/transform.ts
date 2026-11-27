export type Matrix = { a: number; b: number; c: number; d: number; tx: number; ty: number };
export const IDENTITY: Matrix = { a: 1, b: 0, c: 0, d: 1, tx: 0, ty: 0 };
export function multiply(m: Matrix, n: Matrix): Matrix { return { a: m.a*n.a+m.c*n.b, b:m.b*n.a+m.d*n.b, c:m.a*n.c+m.c*n.d, d:m.b*n.c+m.d*n.d, tx:m.a*n.tx+m.c*n.ty+m.tx, ty:m.b*n.tx+m.d*n.ty+m.ty }; }
export function translate(x: number, y: number): Matrix { return { ...IDENTITY, tx:x, ty:y }; }
export function scale(x: number, y: number): Matrix { return { a:x,b:0,c:0,d:y,tx:0,ty:0 }; }
export function inverse(m: Matrix): Matrix { const det=m.a*m.d-m.b*m.c; if (Math.abs(det)<1e-12) throw new Error("Singular transform"); return { a:m.d/det,b:-m.b/det,c:-m.c/det,d:m.a/det,tx:(m.c*m.ty-m.d*m.tx)/det,ty:(m.b*m.tx-m.a*m.ty)/det }; }
export function point(m: Matrix, x: number, y: number) { return { x:m.a*x+m.c*y+m.tx, y:m.b*x+m.d*y+m.ty }; }
export function localTransform(pivot: [number,number], p: {x:number;y:number;rotation_deg:number;scale_x:number;scale_y:number}): Matrix { const angle=p.rotation_deg*Math.PI/180, c=Math.cos(angle), s=Math.sin(angle); return multiply(multiply(multiply(translate(pivot[0]+p.x,pivot[1]+p.y),{a:c,b:s,c:-s,d:c,tx:0,ty:0}),scale(p.scale_x,p.scale_y)),translate(-pivot[0],-pivot[1])); }
