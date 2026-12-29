import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Splitter } from '../../ui_components/common/Splitter/index.js';
import Locale from '../../ui_components/i18n/index.js';

describe('Splitter', () => {
    let splitter, el, host, onInput, onChange;

    beforeEach(() => {
        host = document.body.appendChild(document.createElement('div'));
        onInput = vi.fn();
        onChange = vi.fn();
        splitter = new Splitter({ min: 280, max: 500, value: 350, defaultValue: 400,
            controls: 'inspector', onInput, onChange }).mount(host);
        el = host.querySelector('[role=separator]');
        el.setPointerCapture = vi.fn();
        el.hasPointerCapture = () => true;
        el.releasePointerCapture = vi.fn();
    });

    afterEach(() => {
        splitter.destroy();
        host.remove();
        Locale.setLang('zh-TW');
    });

    const key = key => el.dispatchEvent(new KeyboardEvent('keydown', { key, cancelable: true }));
    const pointer = (type, clientX, pointerId = 7) => {
        const event = new MouseEvent(type, { clientX });
        Object.defineProperty(event, 'pointerId', { value: pointerId });
        el.dispatchEvent(event);
    };

    it('provides a named focusable separator, reflects locale and clamps responsive limits silently', () => {
        expect(el.tabIndex).toBe(0);
        expect(el.getAttribute('aria-controls')).toBe('inspector');
        expect(el.getAttribute('aria-orientation')).toBe('vertical');
        expect(el.getAttribute('aria-label')).toBe('調整面板寬度');
        Locale.setLang('en');
        expect(el.getAttribute('aria-label')).toBe('Resize panel');
        splitter.setOptions({ max: 320 });
        expect(el.getAttribute('aria-valuenow')).toBe('320');
        expect(el.getAttribute('aria-valuetext')).toBe('320 pixels');
        splitter.setValue(-9);
        expect(splitter.getValue()).toBe(280);
        expect(onInput).not.toHaveBeenCalled();
        expect(onChange).not.toHaveBeenCalled();
    });

    it('tracks only the captured pointer and commits the final constrained width once', () => {
        pointer('pointerdown', 800);
        expect(el.setPointerCapture).toHaveBeenCalledWith(7);
        pointer('pointermove', 720, 8);
        pointer('pointerup', 720, 8);
        expect(splitter.getValue()).toBe(350);
        pointer('pointermove', 730);
        expect(onInput).toHaveBeenCalledWith(420);
        expect(onChange).not.toHaveBeenCalled();
        pointer('pointerup', 610);
        expect(el.releasePointerCapture).toHaveBeenCalledWith(7);
        expect(onChange).toHaveBeenCalledExactlyOnceWith(500, 'drag');
        el.dispatchEvent(new MouseEvent('dblclick'));
        expect(onChange).toHaveBeenLastCalledWith(400, 'reset');
    });

    it.each(['Escape', 'pointercancel', 'lostpointercapture'])('undoes live changes after %s', action => {
        pointer('pointerdown', 800);
        pointer('pointermove', 740);
        expect(splitter.getValue()).toBe(410);
        if (action === 'Escape') key(action);
        else pointer(action, 740);
        pointer('pointerup', 740);
        expect(onInput).toHaveBeenLastCalledWith(350);
        expect(splitter.getValue()).toBe(350);
        expect(onChange).not.toHaveBeenCalled();
    });

    it('uses physical arrow direction on either side, supports Home/End/Enter, and ignores input while disabled', () => {
        key('ArrowLeft');
        expect(onChange).toHaveBeenCalledWith(358, 'keyboard');
        splitter.setOptions({ side: 'left', step: 10 });
        key('ArrowRight');
        expect(splitter.getValue()).toBe(368);
        key('Home');
        expect(splitter.getValue()).toBe(280);
        key('End');
        expect(splitter.getValue()).toBe(500);
        key('Enter');
        expect(splitter.getValue()).toBe(400);
        splitter.setDisabled(true);
        expect(el.tabIndex).toBe(-1);
        key('ArrowRight');
        pointer('pointerdown', 550);
        expect(el.setPointerCapture).not.toHaveBeenCalled();
        expect(splitter.getValue()).toBe(400);
    });

    it('removes the old handle and event handlers when remounted or destroyed', () => {
        splitter.mount(host);
        expect(host.childElementCount).toBe(1);
        key('ArrowLeft');
        expect(onInput).not.toHaveBeenCalled();
        splitter.destroy();
        expect(host.childElementCount).toBe(0);
    });
});
