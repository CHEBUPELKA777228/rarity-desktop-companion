import { useCallback, useEffect, useRef, useState } from "react";

const ALPHA_THRESHOLD = 16;

type MaskData = {
  alpha: Uint8ClampedArray;
  width: number;
  height: number;
  dpr: number;
};

function computeContainedRect(
  boxWidth: number,
  boxHeight: number,
  imgWidth: number,
  imgHeight: number,
) {
  const scale = Math.min(boxWidth / imgWidth, boxHeight / imgHeight);
  const drawWidth = imgWidth * scale;
  const drawHeight = imgHeight * scale;
  const offsetX = (boxWidth - drawWidth) / 2;
  const offsetY = (boxHeight - drawHeight) / 2;
  return { drawWidth, drawHeight, offsetX, offsetY };
}

export function useAlphaHitTest(
  imgRef: React.RefObject<HTMLImageElement | null>,
  url: string,
  intrinsicWidth: number,
  intrinsicHeight: number,
  buildDebugOverlay: boolean,
) {
  const maskRef = useRef<MaskData | null>(null);
  const imageRef = useRef<HTMLImageElement | null>(null);
  const [debugMaskUrl, setDebugMaskUrl] = useState<string | null>(null);

  const rebuildMask = useCallback(() => {
    const imgEl = imgRef.current;
    const loaded = imageRef.current;
    if (!imgEl || !loaded || !loaded.complete || loaded.naturalWidth === 0) {
      return;
    }

    const rect = imgEl.getBoundingClientRect();
    if (rect.width <= 0 || rect.height <= 0) {
      return;
    }

    const dpr = window.devicePixelRatio || 1;
    const canvasWidth = Math.max(1, Math.round(rect.width * dpr));
    const canvasHeight = Math.max(1, Math.round(rect.height * dpr));

    const canvas = document.createElement("canvas");
    canvas.width = canvasWidth;
    canvas.height = canvasHeight;
    const ctx = canvas.getContext("2d", { willReadFrequently: true });
    if (!ctx) {
      return;
    }

    const { drawWidth, drawHeight, offsetX, offsetY } = computeContainedRect(
      rect.width,
      rect.height,
      intrinsicWidth,
      intrinsicHeight,
    );

    ctx.clearRect(0, 0, canvasWidth, canvasHeight);
    ctx.drawImage(
      loaded,
      offsetX * dpr,
      offsetY * dpr,
      drawWidth * dpr,
      drawHeight * dpr,
    );

    const imageData = ctx.getImageData(0, 0, canvasWidth, canvasHeight);
    const pixels = imageData.data;
    const alpha = new Uint8ClampedArray(canvasWidth * canvasHeight);

    for (let i = 0; i < alpha.length; i++) {
      alpha[i] = pixels[i * 4 + 3];
    }

    maskRef.current = {
      alpha,
      width: canvasWidth,
      height: canvasHeight,
      dpr,
    };

    if (buildDebugOverlay) {
      for (let i = 0; i < alpha.length; i++) {
        const idx = i * 4;
        if (alpha[i] > ALPHA_THRESHOLD) {
          pixels[idx] = 255;
          pixels[idx + 1] = 40;
          pixels[idx + 2] = 40;
          pixels[idx + 3] = 110;
        } else {
          pixels[idx + 3] = 0;
        }
      }
      ctx.putImageData(imageData, 0, 0);
      setDebugMaskUrl(canvas.toDataURL());
    } else {
      setDebugMaskUrl(null);
    }
  }, [imgRef, intrinsicWidth, intrinsicHeight, buildDebugOverlay]);

  useEffect(() => {
    let cancelled = false;
    const img = new Image();
    img.onload = () => {
      if (!cancelled) {
        imageRef.current = img;
        rebuildMask();
      }
    };
    img.src = url;
    return () => {
      cancelled = true;
    };
  }, [url, rebuildMask]);

  useEffect(() => {
    const imgEl = imgRef.current;
    if (!imgEl) {
      return;
    }

    const observer = new ResizeObserver(() => {
      rebuildMask();
    });
    observer.observe(imgEl);

    let mediaQuery: MediaQueryList | null = null;
    const bindDprListener = () => {
      mediaQuery?.removeEventListener("change", onDprChange);
      mediaQuery = window.matchMedia(`(resolution: ${window.devicePixelRatio}dppx)`);
      mediaQuery.addEventListener("change", onDprChange);
    };
    const onDprChange = () => {
      rebuildMask();
      bindDprListener();
    };
    bindDprListener();

    return () => {
      observer.disconnect();
      mediaQuery?.removeEventListener("change", onDprChange);
    };
  }, [imgRef, rebuildMask]);

  const test = useCallback(
    (clientX: number, clientY: number): boolean => {
      const imgEl = imgRef.current;
      const mask = maskRef.current;
      if (!imgEl || !mask) {
        return false;
      }

      const rect = imgEl.getBoundingClientRect();
      const localX = clientX - rect.left;
      const localY = clientY - rect.top;
      if (localX < 0 || localY < 0 || localX >= rect.width || localY >= rect.height) {
        return false;
      }

      const px = Math.min(mask.width - 1, Math.max(0, Math.floor(localX * mask.dpr)));
      const py = Math.min(mask.height - 1, Math.max(0, Math.floor(localY * mask.dpr)));
      return mask.alpha[py * mask.width + px] > ALPHA_THRESHOLD;
    },
    [imgRef],
  );

  return { test, debugMaskUrl };
}
