import { ATTR, TextMode } from './options';
import { Selectors, markForCapture, processClone } from './scramble';

export interface CaptureRequest {
  mode: TextMode;
  images: 'keep' | 'blur' | 'hide';
  area: 'viewport' | 'page';
  selectors: Selectors;
  seed: number;
  maxScale: number;
}

export interface Screenshot { canvas: HTMLCanvasElement; width: number; height: number; scale: number }

/**
 * Renders the page from a cloned DOM (never pixels from the screen), scrambling and redacting
 * the clone first. The live page is not modified apart from temporary marker attributes.
 */
export async function captureScreenshot(req: CaptureRequest): Promise<Screenshot> {
  const { domToCanvas } = await import('modern-screenshot');
  const doc = document.documentElement;
  const scale = Math.max(1, Math.min(window.devicePixelRatio || 1, req.maxScale));
  const viewport = req.area === 'viewport';
  const width = viewport ? window.innerWidth : Math.max(doc.scrollWidth, window.innerWidth);
  const height = viewport ? window.innerHeight : Math.max(doc.scrollHeight, window.innerHeight);
  const bg = getComputedStyle(document.body).backgroundColor;
  const cleanup = markForCapture(document, req.selectors);
  try {
    const canvas = await domToCanvas(doc, {
      width, height, scale,
      backgroundColor: bg && bg !== 'rgba(0, 0, 0, 0)' ? bg : '#ffffff',
      filter: node => !(node instanceof Element && node.hasAttribute(ATTR.ignore)),
      style: viewport ? { transform: `translate(${-window.scrollX}px, ${-window.scrollY}px)`, transformOrigin: '0 0' } : undefined,
      onCloneNode: cloned => processClone(cloned, { mode: req.mode, images: req.images, seed: req.seed }),
      timeout: 15000,
    });
    return { canvas, width: canvas.width, height: canvas.height, scale };
  } finally {
    cleanup();
  }
}

export function canvasToBlob(canvas: HTMLCanvasElement, type = 'image/png', quality?: number): Promise<Blob> {
  return new Promise((resolve, reject) =>
    canvas.toBlob(b => (b ? resolve(b) : reject(new Error('Could not encode screenshot'))), type, quality));
}
