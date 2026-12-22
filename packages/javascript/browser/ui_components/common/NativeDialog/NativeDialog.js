/**
 * HTML dialog with top-layer focus management, Escape and native form support.
 * Strings are text. Pass an existing Node or DocumentFragment for rich content.
 */
export class NativeDialog {
    constructor({ content, label, labelledBy, onCancel, onClose } = {}) {
        const dialog = document.createElement('dialog');
        dialog.className = 'cl-native-dialog';
        if (labelledBy) dialog.setAttribute('aria-labelledby', labelledBy);
        else if (label) dialog.setAttribute('aria-label', label);
        if (content != null) dialog.append(content);
        this.element = dialog;
        this._cancel = event => onCancel?.(event);
        this._close = event => onClose?.(dialog.returnValue, event);
        dialog.addEventListener('cancel', this._cancel);
        dialog.addEventListener('close', this._close);
    }

    showModal() { this.element.showModal(); return this; }
    show() { this.element.show(); return this; }
    close(value) { this.element.close(value); return this; }

    mount(container) {
        const target = typeof container === 'string' ? document.querySelector(container) : container;
        target?.appendChild(this.element);
        return this;
    }

    destroy() {
        this.element.removeEventListener('cancel', this._cancel);
        this.element.removeEventListener('close', this._close);
        if (this.element.open) this.close();
        this.element.remove();
    }
}

export default NativeDialog;
