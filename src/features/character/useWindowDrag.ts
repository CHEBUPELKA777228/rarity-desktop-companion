import { getCurrentWindow } from "@tauri-apps/api/window";
import { useCallback, useEffect, useRef, useState } from "react";

const DRAG_THRESHOLD_PX = 5;

type DragSession = {
  pointerId: number;
  startX: number;
  startY: number;
  target: HTMLElement;
};

export function useWindowDrag(hitTest: (clientX: number, clientY: number) => boolean) {
  const sessionRef = useRef<DragSession | null>(null);
  const [isPressed, setIsPressed] = useState(false);

  const reset = useCallback(() => {
    const session = sessionRef.current;
    if (session) {
      try {
        if (session.target.hasPointerCapture(session.pointerId)) {
          session.target.releasePointerCapture(session.pointerId);
        }
      } catch {
        // Игнорируем, если захват уже сброшен WebView при нативном drag
      }
      sessionRef.current = null;
    }
    setIsPressed(false);
  }, []);

  useEffect(() => {
    window.addEventListener("blur", reset);
    return () => {
      window.removeEventListener("blur", reset);
    };
  }, [reset]);

  const onPointerDown = useCallback(
    (e: React.PointerEvent<HTMLElement>) => {
      if (e.button !== 0) {
        return;
      }
      if (!hitTest(e.clientX, e.clientY)) {
        return;
      }
      const target = e.currentTarget;
      try {
        target.setPointerCapture(e.pointerId);
      } catch {
        // Не блокируем перетаскивание, если capture недоступен
      }
      sessionRef.current = {
        pointerId: e.pointerId,
        startX: e.clientX,
        startY: e.clientY,
        target,
      };
      setIsPressed(true);
    },
    [hitTest],
  );

  const onPointerMove = useCallback(
    (e: React.PointerEvent<HTMLElement>) => {
      const session = sessionRef.current;
      if (!session || session.pointerId !== e.pointerId) {
        return;
      }
      const distance = Math.hypot(e.clientX - session.startX, e.clientY - session.startY);
      if (distance > DRAG_THRESHOLD_PX) {
        reset();
        void getCurrentWindow().startDragging();
      }
    },
    [reset],
  );

  return {
    isPressed,
    onPointerDown,
    onPointerMove,
    onPointerUp: reset,
    onPointerCancel: reset,
    onLostPointerCapture: reset,
  };
}
