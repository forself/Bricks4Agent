import { setFieldError, clearFieldError, FIELD_ERROR_CONTRACT } from '../../utils/field-error.js';

/**
 * Browser-owned local file selection. No reads, uploads or persistent copies.
 * Files stay on the native element so its label, form and reset semantics work.
 */
export class FileInput {
    constructor({
        accept = '', multiple = false, directory = false, capture = false,
        disabled = false, required = false, onChange, onCancel
    } = {}) {
        const input = document.createElement('input');
        input.type = 'file';
        input.className = 'cl-file-input';
        if (accept) input.accept = accept;
        if (directory) input.setAttribute('webkitdirectory', '');
        if (capture) input.setAttribute('capture', capture === true ? '' : capture);
        input.multiple = Boolean(multiple || directory);
        input.required = Boolean(required);
        input.disabled = Boolean(disabled);
        this.element = input;
        this._change = event => onChange?.(this.getValue(), event);
        this._cancel = event => onCancel?.(event);
        input.addEventListener('change', this._change);
        input.addEventListener('cancel', this._cancel);
    }

    getValue() { return this.element.files; }

    /** Only a FileList from the browser or an empty selection is accepted. */
    setValue(value) {
        if (value == null || value === '') return this.clear();
        this.element.files = value;
        return this;
    }

    clear() { this.element.value = ''; return this; }
    setDisabled(disabled) { this.element.disabled = Boolean(disabled); return this; }
    setRequired(required) { this.element.required = Boolean(required); return this; }

    setError(message, { display = true } = {}) {
        setFieldError(this, message, { target: this.element, after: this.element, display });
        return this;
    }

    clearError() { clearFieldError(this); return this; }

    get [FIELD_ERROR_CONTRACT]() { return true; }

    mount(container) {
        const target = typeof container === 'string' ? document.querySelector(container) : container;
        target?.appendChild(this.element);
        return this;
    }

    destroy() {
        this.element.removeEventListener('change', this._change);
        this.element.removeEventListener('cancel', this._cancel);
        this.clearError();
        this.clear();
        this.element.remove();
    }
}

export default FileInput;
