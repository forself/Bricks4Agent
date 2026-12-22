/**
 * Slider - 數值滑桿(range)
 *
 * 基礎表單控制項:拖曳選數值,適合圓角/透明度/字級/間距等連續調整。
 * 原生 <input type="range">(CSP 安全),主題色以 accent-color: var(--cl-primary)。
 *
 * @example
 * const s = new Slider({ label:'圓角', min:0, max:24, step:1, value:8, unit:'px',
 *                        onInput:(v)=>apply(v), onChange:(v)=>save(v) });
 * s.mount('#host'); s.getValue(); s.setValue(12);
 */
import { createComponentState } from '../../utils/component-state.js';
import { setFieldError, clearFieldError, FIELD_ERROR_CONTRACT } from '../../utils/field-error.js';

export class Slider {
    constructor(options = {}) {
        this.options = {
            label: '',
            value: 0,
            min: 0,
            max: 100,
            step: 1,
            disabled: false,
            showValue: true,
            controlOnly: false, // Expose the native range as .element for an external label.
            handleOnly: false,  // Standalone accessible handle; host owns positioning and drag.
            orientation: 'horizontal',
            keyboard: true,
            unit: '',
            width: '100%',
            onInput: null,   // 拖曳中即時
            onChange: null,  // 放開後
            ...options
        };

        this.input = null;
        this.valueLabel = null;
        this.element = this._create();
        this._state = createComponentState({
            lifecycle: 'created',
            visibility: 'visible',
            availability: this.options.disabled ? 'disabled' : 'enabled',
            value: this._clamp(Number(this.options.value))
        }, {
            MOUNT: (s) => ({ ...s, lifecycle: 'mounted' }),
            DESTROY: (s) => ({ ...s, lifecycle: 'destroyed' }),
            SHOW: (s) => ({ ...s, visibility: 'visible' }),
            HIDE: (s) => ({ ...s, visibility: 'hidden' }),
            SET_VALUE: (s, p) => ({ ...s, value: this._clamp(Number(p?.value)) }),
            SET_DISABLED: (s, p) => ({ ...s, availability: p?.disabled ? 'disabled' : 'enabled' })
        });
        this._apply();
    }

    _clamp(v) {
        if (!Number.isFinite(v)) return this.options.min;
        return Math.min(this.options.max, Math.max(this.options.min, v));
    }

    _create() {
        const { label, min, max, step, width, showValue, controlOnly, handleOnly } = this.options;
        if (handleOnly) {
            const handle = document.createElement('div');
            handle.className = 'cl-slider__handle';
            handle.setAttribute('role', 'slider');
            handle.setAttribute('aria-orientation', this.options.orientation === 'vertical' ? 'vertical' : 'horizontal');
            if (label) handle.setAttribute('aria-label', label);
            if (this.options.keyboard) {
                this._key = event => this._moveHandle(event);
                handle.addEventListener('keydown', this._key);
            }
            return handle;
        }

        const input = document.createElement('input');
        input.type = 'range';
        input.className = 'cl-slider__input';
        input.min = String(min);
        input.max = String(max);
        input.step = String(step);
        input.style.cssText = 'accent-color:var(--cl-primary); cursor:pointer;';
        this._input = () => {
            this._state.send('SET_VALUE', { value: input.value });
            this._syncLabel();
            if (typeof this.options.onInput === 'function') this.options.onInput(this.getValue());
        };
        this._change = () => {
            if (typeof this.options.onChange === 'function') this.options.onChange(this.getValue());
        };
        input.addEventListener('input', this._input);
        input.addEventListener('change', this._change);
        this.input = input;
        if (controlOnly) {
            if (label) input.setAttribute('aria-label', label);
            return input;
        }
        input.style.flex = '1';
        const container = document.createElement('div');
        container.className = 'cl-slider';
        container.style.cssText = `display:flex; flex-direction:column; gap:4px; width:${width};`;

        if (label) {
            const l = document.createElement('label');
            l.className = 'cl-slider__label';
            l.style.cssText = 'font-size:var(--cl-font-size-md); color:var(--cl-text-secondary);';
            l.textContent = label;
            container.appendChild(l);
        }

        const row = document.createElement('div');
        row.style.cssText = 'display:flex; align-items:center; gap:10px;';

        row.appendChild(input);

        if (showValue) {
            const v = document.createElement('span');
            v.className = 'cl-slider__value';
            v.style.cssText = 'min-width:48px; text-align:right; font-size:var(--cl-font-size-md); color:var(--cl-text); font-variant-numeric:tabular-nums;';
            this.valueLabel = v;
            row.appendChild(v);
        }

        container.appendChild(row);
        return container;
    }

    _moveHandle(event) {
        if (this._state.snapshot().availability === 'disabled') return;
        const { min, max } = this.options;
        const step = Number(this.options.step) || 1;
        const current = this.getValue();
        let value;
        switch (event.key) {
            case 'Home': value = min; break;
            case 'End': value = max; break;
            case 'ArrowRight': case 'ArrowUp': value = current + step; break;
            case 'ArrowLeft': case 'ArrowDown': value = current - step; break;
            default: return;
        }
        event.preventDefault();
        this.setValue(value);
        if (this.getValue() !== current) {
            this.options.onInput?.(this.getValue());
            this.options.onChange?.(this.getValue());
        }
    }

    _syncLabel() {
        if (this.valueLabel) this.valueLabel.textContent = String(this.getValue()) + (this.options.unit || '');
    }

    _apply() {
        const s = this._state.snapshot();
        const disabled = s.availability === 'disabled';
        if (this.options.handleOnly) {
            const { min, max, unit } = this.options;
            this.element.tabIndex = disabled ? -1 : 0;
            this.element.hidden = s.visibility === 'hidden';
            this.element.setAttribute('aria-disabled', String(disabled));
            this.element.setAttribute('aria-valuemin', min);
            this.element.setAttribute('aria-valuemax', max);
            this.element.setAttribute('aria-valuenow', s.value);
            if (unit) this.element.setAttribute('aria-valuetext', String(s.value) + unit);
            return;
        }
        this.input.value = String(s.value);
        this.input.disabled = disabled;
        if (this.options.controlOnly) {
            this.input.hidden = s.visibility === 'hidden';
            return;
        }
        this.element.style.display = s.visibility === 'hidden' ? 'none' : 'flex';
        this.element.style.opacity = s.availability === 'disabled' ? '0.6' : '1';
        this._syncLabel();
    }

    /** Keep the same focused handle when the valid interval changes. */
    setBounds(min, max, value = this.getValue()) {
        if (!Number.isFinite(min) || !Number.isFinite(max) || min > max) {
            throw new RangeError('Invalid slider bounds');
        }
        this.options.min = min;
        this.options.max = max;
        if (this.input) {
            this.input.min = String(min);
            this.input.max = String(max);
        }
        return this.setValue(value);
    }

    clear() { return this.setValue(this.options.value); }
    getValue() { return this.options.controlOnly && this.input ? this.input.valueAsNumber : this._state.snapshot().value; }
    setValue(value) { this._state.send('SET_VALUE', { value }); this._apply(); return this; }
    setDisabled(disabled) { this._state.send('SET_DISABLED', { disabled }); this._apply(); return this; }
    show() { this._state.send('SHOW'); this._apply(); return this; }
    hide() { this._state.send('HIDE'); this._apply(); return this; }

    /**
     * 標示欄位錯誤；空訊息等同 clearError()。
     * display:false 只標示錯誤狀態、不顯示文字，給自行顯示錯誤文字的外層（FormField、SearchForm）使用。
     */
    setError(message, { display = true } = {}) {
        const placement = this.options.controlOnly || this.options.handleOnly
            ? { target: this.element, after: this.element } : { target: this.input, container: this.element };
        setFieldError(this, message, { ...placement, display });
        return this;
    }

    /** 清除 setError 的標示與文字。 */
    clearError() {
        clearFieldError(this);
        return this;
    }

    get [FIELD_ERROR_CONTRACT]() {
        return true;
    }
    snapshot() { return this._state.snapshot(); }

    mount(container) {
        const target = typeof container === 'string' ? document.querySelector(container) : container;
        if (target) { target.appendChild(this.element); this._state.send('MOUNT'); }
        return this;
    }

    destroy() {
        this.clearError();
        if (this._key) this.element.removeEventListener('keydown', this._key);
        this.input?.removeEventListener('input', this._input);
        this.input?.removeEventListener('change', this._change);
        this._state.send('DESTROY');
        if (this.element?.parentNode) this.element.remove();
    }
}

export default Slider;
