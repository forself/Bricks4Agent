/**
 * Composable disclosure with the browser's keyboard and focus handling.
 * Strings are text. Pass an existing Node or DocumentFragment for rich content.
 */
export class Disclosure {
    constructor({ summary = '', content, open = false, name, onToggle } = {}) {
        this.element = document.createElement('details');
        this.element.className = 'cl-disclosure';
        this.summary = document.createElement('summary');
        this.summary.className = 'cl-disclosure__summary';
        this.setSummary(summary);
        this.element.appendChild(this.summary);
        if (content != null) this.element.append(content);
        if (name) this.element.setAttribute('name', name);
        this.setOpen(open);
        this._toggle = event => onToggle?.(this.element.open, event);
        this.element.addEventListener('toggle', this._toggle);
    }

    setSummary(summary) {
        this.summary.replaceChildren(summary ?? '');
        return this;
    }

    setOpen(open) { this.element.open = Boolean(open); return this; }
    toggle() { return this.setOpen(!this.element.open); }

    mount(container) {
        const target = typeof container === 'string' ? document.querySelector(container) : container;
        target?.appendChild(this.element);
        return this;
    }

    destroy() {
        this.element.removeEventListener('toggle', this._toggle);
        this.element.remove();
    }
}

export default Disclosure;
