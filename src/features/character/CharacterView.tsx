import { getCurrentWindow } from "@tauri-apps/api/window";
import { useCallback, useEffect, useRef, useState } from "react";
import "./character.css";
import { CHARACTER_SPRITE } from "./sprite";
import { useAlphaHitTest } from "./useAlphaHitTest";
import { useWindowDrag } from "./useWindowDrag";

export function CharacterView() {
  const imgRef = useRef<HTMLImageElement | null>(null);
  const [isHovered, setIsHovered] = useState(false);
  const [showDebugMask, setShowDebugMask] = useState(false);

  const { test, debugMaskUrl } = useAlphaHitTest(
    imgRef,
    CHARACTER_SPRITE.url,
    CHARACTER_SPRITE.width,
    CHARACTER_SPRITE.height,
    import.meta.env.DEV && showDebugMask,
  );

  const drag = useWindowDrag(test);

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        void getCurrentWindow().close();
      } else if (import.meta.env.DEV && e.key === "F2") {
        setShowDebugMask((prev) => !prev);
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => {
      window.removeEventListener("keydown", onKeyDown);
    };
  }, []);

  const handlePointerMove = useCallback(
    (e: React.PointerEvent<HTMLImageElement>) => {
      drag.onPointerMove(e);
      setIsHovered(test(e.clientX, e.clientY));
    },
    [drag, test],
  );

  const handlePointerLeave = useCallback(() => {
    setIsHovered(false);
  }, []);

  const spriteClassName = [
    "character-sprite",
    isHovered ? "character-sprite--hovered" : "",
    drag.isPressed ? "character-sprite--pressed" : "",
  ]
    .filter(Boolean)
    .join(" ");

  return (
    <main className="character-stage">
      <img
        ref={imgRef}
        src={CHARACTER_SPRITE.url}
        alt="Rarity"
        draggable={false}
        className={spriteClassName}
        onPointerDown={drag.onPointerDown}
        onPointerMove={handlePointerMove}
        onPointerUp={drag.onPointerUp}
        onPointerCancel={drag.onPointerCancel}
        onLostPointerCapture={drag.onLostPointerCapture}
        onPointerLeave={handlePointerLeave}
      />
      {import.meta.env.DEV && showDebugMask && debugMaskUrl ? (
        <img src={debugMaskUrl} alt="" className="character-mask-debug" />
      ) : null}
    </main>
  );
}
