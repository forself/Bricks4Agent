import Locale from '../../i18n/index.js';
import './locale.js';

const pixels = (n, fallback) => Number.isFinite(n) ? Math.max(0, Math.round(n)) : fallback;

/** A vertical separator. The host owns both panels and applies the width in onInput. */
export class Splitter {
    constructor(options = {}) {
        this.options = { side: 'right', min: 0, max: 1024, defaultValue: options.value ?? 320, step: 8 };
        this.setOptions(options);
    }

    mount(container) {
        this.destroy();
        const el = this.element = document.createElement('div');
        el.className = 'cl-splitter';
        el.setAttribute('role', 'separator');
        el.setAttribute('aria-orientation', 'vertical');
        this._listeners = new AbortController();
        const signal = this._listeners.signal;
        const listen = (type, handler) => el.addEventListener(type, handler.bind(this), { signal });
        listen('pointerdown', this._start);
        listen('pointermove', this._move);
        listen('pointerup', this._end);
        listen('lostpointercapture', this._cancel);
        listen('pointercancel', this._cancel);
        listen('keydown', this._key);
        listen('dblclick', this.reset);
        window.addEventListener('locale-changed', () => this._sync(), { signal });
        container.appendChild(el);
        this._sync();
        return this;
    }

    setOptions(options) {
        Object.assign(this.options, options);
        const o = this.options;
        o.min = pixels(o.min, 0);
        o.max = Math.max(o.min, pixels(o.max, 1024));
        o.step = Math.max(1, pixels(o.step, 8));
        o.defaultValue = pixels(o.defaultValue, o.min);
        if (o.disabled) this._cancel();
        return this.setValue(o.value);
    }

    getValue() { return this.options.value; }

    setValue(value) {
        const o = this.options;
        o.value = Math.min(o.max, Math.max(o.min, pixels(value, o.defaultValue)));
        this._sync();
        return this;
    }

    setDisabled(disabled) { return this.setOptions({ disabled }); }
    clear() { return this.setValue(this.options.defaultValue); }

    reset() {
        if (this.options.disabled || this._drag) return;
        this._input(this.options.defaultValue);
        this.options.onChange?.(this.getValue(), 'reset');
    }

    _sync() {
        const el = this.element;
        if (!el) return;
        const { disabled, label, controls, min, max, value } = this.options;
        el.tabIndex = disabled ? -1 : 0;
        el.title = Locale.t('splitter.hint');
        el.setAttribute('aria-label', label || Locale.t('splitter.label'));
        if (controls) el.setAttribute('aria-controls', controls);
        else el.removeAttribute('aria-controls');
        el.setAttribute('aria-disabled', String(!!disabled));
        el.setAttribute('aria-valuemin', min);
        el.setAttribute('aria-valuemax', max);
        el.setAttribute('aria-valuenow', value);
        el.setAttribute('aria-valuetext', Locale.t('splitter.width', { value }));
    }

    _input(value) {
        const old = this.getValue();
        this.setValue(value);
        if (old === this.getValue()) return false;
        this.options.onInput?.(this.getValue());
        return true;
    }

    _direction() { return this.options.side === 'left' ? 1 : -1; }

    _start(e) {
        if (this.options.disabled || this._drag || e.button !== 0 || e.isPrimary === false) return;
        this.element.focus({ preventScroll: true });
        this.element.setPointerCapture(e.pointerId);
        this._drag = { id: e.pointerId, x: e.clientX, value: this.getValue() };
        this.element.classList.add('is-dragging');
    }

    _move(e) {
        const drag = this._drag;
        if (drag && e.pointerId === drag.id) {
            this._input(drag.value + (e.clientX - drag.x) * this._direction());
        }
    }

    _release() {
        const id = this._drag.id;
        this._drag = null;
        this.element.classList.remove('is-dragging');
        if (this.element.hasPointerCapture(id)) this.element.releasePointerCapture(id);
    }

    _cancel(e) {
        if (!this._drag || (e && this._drag.id !== e.pointerId)) return;
        const { value } = this._drag;
        this._release();
        this._input(value);
    }

    _end(e) {
        const drag = this._drag;
        if (!drag || e.pointerId !== drag.id) return;
        this._move(e);
        this._release();
        if (drag.value !== this.getValue()) this.options.onChange?.(this.getValue(), 'drag');
    }

    _key(e) {
        const { disabled, step, min, max, value } = this.options;
        if (disabled || e.ctrlKey || e.altKey || e.metaKey) return;
        if (this._drag) {
            if (e.key === 'Escape') {
                e.preventDefault();
                this._cancel();
            }
            return;
        }
        const delta = step * this._direction();
        const keys = { ArrowLeft: value - delta, ArrowRight: value + delta, Home: min, End: max };
        if (e.key === 'Enter') {
            e.preventDefault();
            this.reset();
        } else if (Object.hasOwn(keys, e.key)) {
            e.preventDefault();
            if (this._input(keys[e.key])) this.options.onChange?.(this.getValue(), 'keyboard');
        }
    }

    destroy() {
        this._listeners?.abort();
        if (this._drag) this._release();
        this.element?.remove();
        this.element = null;
    }
}

export default Splitter;
