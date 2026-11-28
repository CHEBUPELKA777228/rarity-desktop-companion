import { getCurrentWindow } from "@tauri-apps/api/window";
import { useCallback, useEffect, useRef, useState } from "react";
import { loadCharacter } from "../../renderer/assets/loadCharacter";
import { startRendererIpc } from "../../renderer/ipc/rendererIpc";
import { CharacterRuntime } from "../../renderer/runtime/CharacterRuntime";
import { Clock } from "../../renderer/runtime/clock";
import type { LifeMode } from "../../renderer/runtime/life";
import type { StageView } from "../../renderer/view/StageView";
import { createStageView } from "../../renderer/view/createStageView";
import { useWindowDrag } from "./useWindowDrag";
import "./character.css";

function toCanvasPoint(runtime: CharacterRuntime, element: HTMLCanvasElement, x: number, y: number) {
  const rect = element.getBoundingClientRect();
  const snapshot = runtime.snapshot();
  const scale = Math.min(rect.width / snapshot.width, rect.height / snapshot.height);
  const offsetX = (rect.width - snapshot.width * scale) / 2;
  const offsetY = (rect.height - snapshot.height * scale) / 2;
  return { x: (x - rect.left - offsetX) / scale, y: (y - rect.top - offsetY) / scale };
}

function runtimeSeed(): number {
  const params = new URLSearchParams(window.location.search);
  if (import.meta.env.DEV && params.has("seed")) {
    const seed = Number(params.get("seed"));
    if (Number.isFinite(seed)) return seed >>> 0;
  }
  if (import.meta.env.DEV && params.get("life") === "body") return 0x0b0d;
  const bytes = new Uint32Array(1);
  crypto.getRandomValues(bytes);
  return bytes[0];
}

function configureDevLife(data: Awaited<ReturnType<typeof loadCharacter>>): void {
  if (!import.meta.env.DEV || new URLSearchParams(window.location.search).get("life") !== "body" || !data.life) return;
  const bodyAction = data.life.events.actions.find((action) => action.type === "body_clip" && data.clips[action.name]);
  if (!bodyAction) return;
  data.life = {
    ...data.life,
    events: {
      ...data.life.events,
      interval_ms: [1000, 1000], body_interval_ms: [1000, 1000], duration_ms: [900, 900], external_lease_ms: 0,
      recent_limit: 0, actions: [{ ...bodyAction, weight: 1, cooldown_ms: 0 }],
    },
  };
}

export function CharacterStage() {
  const host = useRef<HTMLDivElement>(null);
  const canvas = useRef<HTMLCanvasElement>(null);
  const debugCanvas = useRef<HTMLCanvasElement>(null);
  const debugRef = useRef(false);
  const runtimeRef = useRef<CharacterRuntime | null>(null);
  const mouseRef = useRef<{ x: number; y: number } | null>(null);
  const showLifeRef = useRef(false);
  const [hover, setHover] = useState(false);
  const [debug, setDebug] = useState(false);
  const [showStats, setShowStats] = useState(false);
  const [stats, setStats] = useState({ fps: 0, dt: 0 });
  const [loadError, setLoadError] = useState("");
  const [showLife, setShowLife] = useState(false);
  const [lifeDiagnostics, setLifeDiagnostics] = useState<ReturnType<CharacterRuntime["getLifeDiagnostics"]> | null>(null);

  const hitTest = useCallback((x: number, y: number) => {
    const runtime = runtimeRef.current;
    const element = canvas.current;
    if (!runtime || !element) return false;
    const point = toCanvasPoint(runtime, element, x, y);
    return runtime.hitTest(point.x, point.y);
  }, []);
  const drag = useWindowDrag(hitTest);

  useEffect(() => {
    let disposed = false;
    const ipcAbort = new AbortController();
    let raf = 0;
    let observer: ResizeObserver | undefined;
    let media: MediaQueryList | undefined;
    let onDpr: (() => void) | undefined;
    let view: StageView | null = null;
    let ipcSession: Awaited<ReturnType<typeof startRendererIpc>> | undefined;
    const clock = new Clock();
    let fpsFrames = 0;
    let fpsTime = performance.now();
    let frameDt = 0;
    let lastHitTest = 0;

    const resetClock = () => clock.reset();
    const updateLifeMode = () => {
      const runtime = runtimeRef.current;
      if (!runtime) return;
      const bounds = host.current?.getBoundingClientRect();
      const minimized = !bounds || bounds.width <= 0 || bounds.height <= 0;
      const mode: LifeMode = document.visibilityState !== "visible" || minimized
        ? "hidden"
        : document.hasFocus() ? "active" : "unfocused";
      runtime.setLifeMode(mode);
    };
    const onBlur = () => {
      resetClock();
      runtimeRef.current?.lookAt(null);
      updateLifeMode();
    };
    const onFocus = () => { resetClock(); updateLifeMode(); };
    const onVisibility = () => { resetClock(); updateLifeMode(); };
    const onPageHide = () => { resetClock(); runtimeRef.current?.setLifeMode("suspended"); };
    const onPageShow = () => { resetClock(); updateLifeMode(); };

    void (async () => {
      try {
        const data = await loadCharacter();
        if (disposed) return;
        configureDevLife(data);
        const runtime = new CharacterRuntime(data, runtimeSeed());
        runtimeRef.current = runtime;
        view = await createStageView(data);
        if (disposed) { view.destroy(); return; }
        const element = view.element;
        canvas.current = element;
        host.current?.appendChild(element);

        const resize = () => {
          const bounds = host.current?.getBoundingClientRect();
          const debugElement = debugCanvas.current;
          if (!bounds) return;
          view?.resize(bounds.width, bounds.height, window.devicePixelRatio || 1);
          if (debugElement) {
            const dpr = window.devicePixelRatio || 1;
            debugElement.width = Math.round(bounds.width * dpr);
            debugElement.height = Math.round(bounds.height * dpr);
          }
          updateLifeMode();
        };
        observer = new ResizeObserver(resize);
        if (host.current) observer.observe(host.current);
        const bindDpr = () => {
          if (onDpr) media?.removeEventListener("change", onDpr);
          media = matchMedia(`(resolution: ${window.devicePixelRatio}dppx)`);
          if (onDpr) media.addEventListener("change", onDpr);
        };
        onDpr = () => { resize(); bindDpr(); };
        bindDpr();
        resize();

        const masks = new Map<string, HTMLCanvasElement>();
        for (const [src, layer] of Object.entries(data.layers)) {
          const mask = document.createElement("canvas");
          mask.width = layer.width;
          mask.height = layer.height;
          const context = mask.getContext("2d");
          if (!context) continue;
          const imageData = context.createImageData(mask.width, mask.height);
          for (let index = 0; index < layer.width * layer.height; index += 1) {
            imageData.data[index * 4] = 255;
            imageData.data[index * 4 + 1] = 40;
            imageData.data[index * 4 + 2] = 40;
            imageData.data[index * 4 + 3] = layer.pixels[index * 4 + 3] > 16 ? 110 : 0;
          }
          context.putImageData(imageData, 0, 0);
          masks.set(src, mask);
        }

        void startRendererIpc(runtime, () => view?.render(runtime.snapshot()), { signal: ipcAbort.signal })
          .then((session) => {
            if (disposed) { session.dispose(); return; }
            ipcSession = session;
            console.info(`Renderer IPC ready (epoch ${session.epoch})`);
          })
          .catch((error) => { if (!ipcAbort.signal.aborted) console.warn("Renderer IPC handshake failed; renderer remains available", error); });

        const draw = () => {
          if (disposed) return;
          const now = performance.now();
          frameDt = clock.step(now);
          // Apply queued external commands before the ambient director advances this frame.
          ipcSession?.drain();
          runtime.update(frameDt);
          if (mouseRef.current) {
            const rect = element.getBoundingClientRect();
            runtime.lookAt({
              x: Math.max(-1, Math.min(1, ((mouseRef.current.x - rect.left) / rect.width - 0.5) * 2)),
              y: Math.max(-1, Math.min(1, ((mouseRef.current.y - rect.top) / rect.height - 0.5) * 2)),
            });
            if (now - lastHitTest >= 66) {
              lastHitTest = now;
              const point = toCanvasPoint(runtime, element, mouseRef.current.x, mouseRef.current.y);
              setHover(runtime.hitTest(point.x, point.y));
            }
          }
          const snapshot = runtime.snapshot();
          view?.render(snapshot);
          const debugElement = debugCanvas.current;
          const context = debugElement?.getContext("2d");
          if (debugElement && context) {
            context.clearRect(0, 0, debugElement.width, debugElement.height);
            if (debugRef.current) {
              const bounds = host.current?.getBoundingClientRect();
              if (bounds) {
                const scale = Math.min(bounds.width / snapshot.width, bounds.height / snapshot.height);
                const offsetX = (bounds.width - snapshot.width * scale) / 2;
                const offsetY = (bounds.height - snapshot.height * scale) / 2;
                const dpr = window.devicePixelRatio || 1;
                for (const entry of snapshot.entries) {
                  const mask = masks.get(entry.textureKey);
                  if (!mask) continue;
                  const matrix = entry.hitMatrix;
                  context.globalAlpha = entry.alpha * entry.variantAlpha;
                  context.setTransform(dpr * scale * matrix.a, dpr * scale * matrix.b, dpr * scale * matrix.c, dpr * scale * matrix.d,
                    dpr * (scale * matrix.tx + offsetX), dpr * (scale * matrix.ty + offsetY));
                  context.drawImage(mask, 0, 0, data.layers[entry.textureKey].sourceWidth, data.layers[entry.textureKey].sourceHeight);
                }
              }
            }
            context.globalAlpha = 1;
          }
          fpsFrames += 1;
          if (now - fpsTime >= 500) {
            setStats({ fps: Math.round(fpsFrames * 1000 / (now - fpsTime)), dt: frameDt * 1000 });
            if (showLifeRef.current) setLifeDiagnostics(runtime.getLifeDiagnostics());
            fpsFrames = 0;
            fpsTime = now;
          }
          raf = requestAnimationFrame(draw);
        };
        raf = requestAnimationFrame(draw);
      } catch (error) {
        console.error("Character renderer failed to load", error);
        setLoadError(String(error));
      }
    })();

    window.addEventListener("blur", onBlur);
    window.addEventListener("focus", onFocus);
    window.addEventListener("pagehide", onPageHide);
    window.addEventListener("pageshow", onPageShow);
    document.addEventListener("visibilitychange", onVisibility);
    return () => {
      disposed = true;
      ipcAbort.abort();
      ipcSession?.dispose();
      cancelAnimationFrame(raf);
      observer?.disconnect();
      if (onDpr) media?.removeEventListener("change", onDpr);
      window.removeEventListener("blur", onBlur);
      window.removeEventListener("focus", onFocus);
      window.removeEventListener("pagehide", onPageHide);
      window.removeEventListener("pageshow", onPageShow);
      document.removeEventListener("visibilitychange", onVisibility);
      view?.destroy();
      runtimeRef.current?.setLifeMode("suspended");
      runtimeRef.current = null;
    };
  }, []);

  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (event.key === "Escape") { void getCurrentWindow().close(); return; }
      if (!import.meta.env.DEV) return;
      const runtime = runtimeRef.current;
      if (event.key === "F2") { debugRef.current = !debugRef.current; setDebug(debugRef.current); return; }
      if (event.key === "F3") { setShowStats((value) => !value); return; }
      if (event.key === "F4") { showLifeRef.current = !showLifeRef.current; setShowLife(showLifeRef.current); return; }
      if (event.key.toLowerCase() === "b") {
        const names = runtime?.clipNames ?? [];
        if (names.length > 1) runtime?.playBody(names[names.indexOf("idle") === 0 ? 1 : 0]);
        return;
      }
      const index = Number(event.key) - 1;
      if (index >= 0 && index < 4) runtime?.setExpression(runtime.expressionNames[index]);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, []);

  const pointerMove = useCallback((event: React.PointerEvent<HTMLDivElement>) => {
    drag.onPointerMove(event);
    mouseRef.current = { x: event.clientX, y: event.clientY };
    setHover(hitTest(event.clientX, event.clientY));
  }, [drag, hitTest]);
  const pointerLeave = useCallback(() => {
    mouseRef.current = null;
    runtimeRef.current?.lookAt(null);
    setHover(false);
  }, []);
  const pointerDown = useCallback((event: React.PointerEvent<HTMLDivElement>) => drag.onPointerDown(event), [drag]);
  const resetPressed = useCallback(() => drag.onPointerUp(), [drag]);

  return <main ref={host} className={`character-stage${hover ? " character-stage--hovered" : ""}${drag.isPressed ? " character-stage--pressed" : ""}`} onPointerDown={pointerDown} onPointerMove={pointerMove} onPointerLeave={pointerLeave} onPointerUp={resetPressed} onPointerCancel={resetPressed} onLostPointerCapture={resetPressed} aria-label="Character stage">
    <canvas ref={debugCanvas} className="character-hit-debug" />
    {debug ? <div className="character-debug-hint">Hit test mask</div> : null}
    {showStats ? <output className="character-stats">{stats.fps} FPS · {stats.dt.toFixed(1)} ms</output> : null}
    {showLife && lifeDiagnostics ? <output className="character-life-debug">
      <strong>Idle · {lifeDiagnostics.currentEvent ?? "waiting"}</strong><br />
      Next: {lifeDiagnostics.nextEventInMs === null ? "paused" : `${(lifeDiagnostics.nextEventInMs / 1000).toFixed(1)} s`} ({lifeDiagnostics.mode})<br />
      Selected {lifeDiagnostics.selected} · started {lifeDiagnostics.started} · completed {lifeDiagnostics.completed} · returned {lifeDiagnostics.returned}<br />
      Suppressed {Object.entries(lifeDiagnostics.suppressed).map(([reason, count]) => `${reason}: ${count}`).join(" · ") || "0"}
    </output> : null}
    {loadError ? <output className="character-error">Renderer could not load. See console.</output> : null}
  </main>;
}
