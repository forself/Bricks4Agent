# ImageViewport

An inline, synchronized canvas for fit, actual size, pan, zoom and a movable comparison. Load `theme.css` and `common/ImageViewport/ImageViewport.css`. Give the containing element a defined width and height. The host owns the bitmap objects and releases them after use.

```js
import { ImageViewport } from './ui_components/index.js';

const viewport = new ImageViewport({
    onDraw({ context, before, width, height }) {
        context.drawImage(before ? original : processed, 0, 0, width, height);
    },
    onViewChange({ scale }) {
        output.textContent = Math.round(scale * 100) + '%';
    }
}).mount('#stage');
viewport.update({ width: processed.width, height: processed.height, compare: true, reset: true });
```

- Supply a synchronous `onDraw` callback in source coordinates. Each side is independently clipped so transparent pixels show through to the background. Align crops, rotations and aspect ratios in the caller. A `before` value of false denotes the output or single image. Optional `surface` attaches an existing canvas whose bitmap is replaced.
- `update({width,height,compare,reset})` preserves the visible area when changing resolution. Set `reset` for a different picture, or set both dimensions to zero to clear the view. `refresh()` redraws immediately. A ResizeObserver follows layout changes.
- `fit()`, `actualSize()` (one source pixel per CSS pixel), `toggleZoom()`, `zoomBy(factor)`, `getView()` and `destroy()`. The callback and getter provide `scale`, `fit`, `split` (percentage), `x` and `y` (CSS pixels from center), and `compare`. Set `nativeFitLimit` to preserve a small source's native canvas size up to that many pixels along its longest edge in single-image fit mode.
- Wheel or pinch to zoom. Drag while magnified. Double-click or double-tap to toggle actual size and fit. Keyboard shortcuts are +, −, 0, 1 and arrows. The comparison slider accepts arrows, Page Up/Down, Home and End. Override `label`, `compareLabel`, `beforeLabel` and `afterLabel` for custom wording.
