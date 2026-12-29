import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ImageViewport } from '../../ui_components/common/ImageViewport/index.js';

describe('ImageViewport', () => {
    let view, host, canvas, el, context, draw, handle;
    const key = (target, key) => target.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true }));
    const touch = (target, type, pointerId, clientX) => {
        const e = new MouseEvent(type, { bubbles: true, clientX, clientY: 100 });
        Object.assign(e, { pointerId, pointerType: 'touch' });
        target.dispatchEvent(e);
    };
    beforeEach(() => {
        host = document.body.appendChild(document.createElement('div'));
        canvas = host.appendChild(document.createElement('canvas'));
        context = Object.fromEntries('save restore clearRect rect beginPath clip scale translate'.split(' ').map(k => [k, vi.fn()]));
        canvas.getContext = () => context;
        draw = vi.fn();
        view = new ImageViewport({ surface: canvas, nativeFitLimit: 1800, onDraw: draw }).mount(host);
        el = view.element;
        el.getBoundingClientRect = () => ({ left: 0, top: 0, width: 400, height: 200 });
        handle = el.querySelector('[role=slider]');
        el.setPointerCapture = handle.setPointerCapture = vi.fn();
        view.update({ width: 800, height: 400 });
    });
    afterEach(() => {
        view.destroy();
        host.remove();
    });

    it('keeps small images at native backing size on fit and clips large images to the viewport', () => {
        expect(canvas.width).toBe(800);
        expect(view.getView().fit).toBe(.5);
        view.update({ width: 10000, height: 5000 });
        expect(canvas.width).toBe(400);
        key(el, '1');
        expect(view.getView().scale).toBe(1);
        key(el, 'ArrowRight');
        expect(view.getView().x).toBe(-36);
        key(el, '0');
        expect(view.getView()).toMatchObject({ scale: .04, x: 0, y: 0 });
    });

    it('keeps both layers synchronized and clips them without overlapping translucent pixels', () => {
        draw.mockClear();
        context.rect.mockClear();
        view.update({ width: 800, height: 400, compare: true });
        expect(draw.mock.calls.map(([arg]) => [arg.before, arg.scale])).toEqual([[true, .5], [false, .5]]);
        expect(context.rect.mock.calls).toEqual([[0, 0, 200, 200], [200, 0, 200, 200]]);
        key(handle, 'ArrowRight');
        expect(handle.getAttribute('aria-valuenow')).toBe('51');
        key(handle, 'End');
        expect(draw.mock.lastCall[0].before).toBe(true);
        key(handle, 'Home');
        expect(draw.mock.lastCall[0].before).toBe(false);
    });

    it('anchors wheel zoom to the cursor, maintains normalized framing, then resets pan on fit', () => {
        el.dispatchEvent(new WheelEvent('wheel', { clientX: 250, clientY: 100, deltaY: -100 }));
        expect(view.getView().x).toBeLessThan(0);
        const { x, scale } = view.getView();
        view.update({ width: 1600, height: 800 });
        expect(view.getView()).toMatchObject({ x, scale: scale / 2 });
        view.fit();
        expect(view.getView()).toMatchObject({ x: 0, y: 0 });
    });

    it('allows pinching from the comparison slider and releases canceled contacts', () => {
        view.update({ width: 800, height: 400, compare: true });
        touch(handle, 'pointerdown', 1, 200);
        touch(handle, 'pointermove', 1, 220);
        expect(view.getView().split).toBe(55);
        touch(el, 'pointerdown', 2, 250);
        touch(el, 'pointermove', 2, 280);
        expect(view.getView().scale).toBe(1);
        touch(handle, 'pointercancel', 1, 220);
        touch(el, 'pointercancel', 2, 280);
        touch(el, 'pointermove', 2, 310);
        expect(view.getView().scale).toBe(1);
        expect(view.getView().split).toBe(55);
    });

    it('toggles actual size on touch double tap and on desktop double click', () => {
        for (const id of [1, 2]) {
            touch(el, 'pointerdown', id, 200);
            touch(el, 'pointerup', id, 200);
        }
        expect(view.getView().scale).toBe(1);
        view.lastTouch = null;
        el.dispatchEvent(new MouseEvent('dblclick'));
        expect(view.getView().scale).toBe(.5);
    });

    it('handles empty content and removes observers and event listeners on teardown', () => {
        view.update({ width: 0, height: 0 });
        expect(canvas.width).toBe(0);
        expect(handle.hidden).toBe(true);
        view.destroy();
        expect(canvas.parentNode).toBe(host);
        expect(canvas.style.width).toBe('');
        draw.mockClear();
        key(el, '1');
        expect(draw).not.toHaveBeenCalled();
    });
});
