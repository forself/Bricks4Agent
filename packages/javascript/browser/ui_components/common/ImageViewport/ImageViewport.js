import Locale from '../../i18n/index.js';
import './locale.js';

const clamp = (v, low, high) => Math.max(low, Math.min(v, high));
const span = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);
const point = e => ({ x: e.clientX, y: e.clientY });
const center = ([a, b]) => b ? { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 } : a;
const t = key => Locale.t('imageViewport.' + key);

/** Inline image camera. The owner draws in source pixels and keeps ownership of the source. */
export class ImageViewport {
    constructor(options = {}) {
        this.options = options;
        this.surface = options.surface || document.createElement('canvas');
        this.width = this.height = this.x = this.y = 0;
        this.split = 50;
        this.scale = this.fitScale = 1;
        this.pointers = new Map();
        this.compare = false;
        this.fitted = true;
    }

    mount(container) {
        const host = typeof container === 'string' ? document.querySelector(container) : container;
        if (this.element) this.destroy();
        const root = this.element = document.createElement('div');
        const opts = this.options;
        root.className = 'cl-image-viewport';
        root.setAttribute('role', 'group');
        root.setAttribute('aria-label', opts.label || t('label'));
        root.setAttribute('aria-description', t('keys'));
        root.tabIndex = 0;
        this.anchor = document.createComment('ImageViewport');
        this.priorSize = [this.surface.style.width, this.surface.style.height];
        this.surface.before(this.anchor);
        root.append(this.surface);
        this.tags = ['before', 'after'].map(key => {
            const tag = document.createElement('span');
            tag.className = 'cl-image-viewport__label';
            tag.textContent = opts[key + 'Label'] ?? t(key);
            tag.hidden = true;
            root.append(tag);
            return tag;
        });
        const handle = this.handle = document.createElement('div');
        handle.className = 'cl-image-viewport__handle';
        handle.hidden = true;
        handle.tabIndex = 0;
        handle.setAttribute('role', 'slider');
        handle.setAttribute('aria-label', opts.compareLabel || t('compare'));
        handle.setAttribute('aria-valuemin', '0');
        handle.setAttribute('aria-valuemax', '100');
        root.append(handle);
        host.append(root);
        const { signal } = this.events = new AbortController();
        for (const event of ['pointerdown', 'pointermove', 'pointerup', 'pointercancel', 'lostpointercapture', 'keydown']) {
            root.addEventListener(event, this, { signal });
        }
        root.addEventListener('wheel', this, { signal, passive: false });
        // Keep normal one-finger document scrolling at fit. Two fingers always own the camera.
        root.addEventListener('touchmove', e => {
            if (e.touches.length > 1 && e.cancelable) e.preventDefault();
        }, { signal, passive: false });
        root.addEventListener('dblclick', e => {
            if (e.target !== handle && Date.now() - (this.lastTouch || 0) > 500) this.toggleZoom(point(e));
        }, { signal });
        if (typeof ResizeObserver !== 'undefined') {
            this.observer = new ResizeObserver(() => this.refresh());
            this.observer.observe(root);
        }
        return this;
    }

    getView() {
        const { scale, fitScale: fit, split, x, y, compare } = this;
        return { scale, fit, split, x, y, compare };
    }

    update({ width, height, reset = false, compare = false }) {
        if (reset || !this.width || !width || !height) {
            this.fitted = true;
            this.split = 50;
            this.x = this.y = 0;
            this.pointers.clear();
            this.dragId = this.tap = this.lastTap = null;
        } else if (width > 0 && height > 0) {
            // Keep the normalized framing when replacing a source with its resized result.
            this.scale *= this.width / width;
            this.y *= this.width / width * height / this.height;
        }
        if (!compare && this.dragId != null) {
            this.pointers.delete(this.dragId);
            this.dragId = null;
        }
        this.width = width;
        this.height = height;
        this.compare = !!(compare && width && height);
        if (!width || !height) {
            this.surface.width = this.surface.height = 0;
            this.tags.forEach(tag => { tag.hidden = true; });
            this.handle.hidden = true;
            this.element.tabIndex = -1;
            this.element.removeAttribute('data-drag');
            return this;
        }
        this.element.tabIndex = 0;
        return this.refresh();
    }

    fit() {
        this.fitted = true;
        return this.refresh();
    }

    actualSize() { return this._zoom(1); }

    toggleZoom(anchor) {
        return this.fitted ? this._zoom(this.fitScale === 1 ? 2 : 1, anchor) : this.fit();
    }

    zoomBy(factor, anchor) { return this._zoom(this.scale * factor, anchor); }

    _limit(scale) {
        return clamp(scale, Math.min(1, this.fitScale), Math.max(16, this.fitScale * 4));
    }

    _zoom(scale, anchor, dx = 0, dy = 0) {
        if (!this.width || !Number.isFinite(scale)) return this;
        const rect = this.element.getBoundingClientRect();
        const ratio = this._limit(scale) / this.scale;
        const ax = anchor ? anchor.x - rect.left - rect.width / 2 : 0;
        const ay = anchor ? anchor.y - rect.top - rect.height / 2 : 0;
        this.x = (this.x - ax) * ratio + ax + dx;
        this.y = (this.y - ay) * ratio + ay + dy;
        this.scale = this._limit(scale);
        this.fitted = this.scale === this.fitScale;
        return this.refresh();
    }

    refresh() {
        if (!this.element || !this.width || !this.height) return this;
        const root = this.element;
        const { width: w, height: h } = root.getBoundingClientRect();
        if (!(w > 0 && h > 0)) return this;
        this.fitScale = Math.min(w / this.width, h / this.height);
        this.scale = this.fitted ? this.fitScale : this._limit(this.scale);
        const sw = this.fitted ? Math.min(w, this.width * this.scale) : this.width * this.scale;
        const sh = this.fitted ? Math.min(h, this.height * this.scale) : this.height * this.scale;
        const cw = Math.min(w, sw), ch = Math.min(h, sh);
        this.x = cw === sw ? 0 : clamp(this.x, (cw - sw) / 2, (sw - cw) / 2);
        this.y = ch === sh ? 0 : clamp(this.y, (ch - sh) / 2, (sh - ch) / 2);
        this.visibleWidth = cw;
        Object.assign(root.dataset, { scale: this.scale, fit: this.fitScale, panX: this.x, panY: this.y });
        root.toggleAttribute('data-drag', sw > w + 0.01 || sh > h + 0.01);
        const canvas = this.surface;
        const native = this.fitted && !this.compare &&
            Math.max(this.width, this.height) <= this.options.nativeFitLimit;
        const density = Math.min(window.devicePixelRatio || 1, 2, 4096 / Math.max(cw, ch));
        const bw = native ? this.width : Math.max(1, Math.round(cw * density));
        const bh = native ? this.height : Math.max(1, Math.round(ch * density));
        if (canvas.width !== bw) canvas.width = bw;
        if (canvas.height !== bh) canvas.height = bh;
        canvas.style.width = cw + 'px';
        canvas.style.height = ch + 'px';
        const context = canvas.getContext('2d');
        context.clearRect(0, 0, bw, bh);
        // Clip to *disjoint integer* regions. Transparent pixels must never reveal the opposite side.
        const cut = this.compare ? Math.round(bw * this.split / 100) : 0;
        const paint = (before, left, length) => {
            if (!length) return;
            context.save();
            try {
                context.beginPath();
                context.rect(left, 0, length, bh);
                context.clip();
                context.beginPath();
                context.scale(bw / cw, bh / ch);
                context.translate((cw - sw) / 2 + this.x, (ch - sh) / 2 + this.y);
                context.scale(this.scale, this.scale);
                context.imageSmoothingEnabled = this.scale < 1;
                context.imageSmoothingQuality = 'high';
                this.options.onDraw?.({ context, before, width: this.width, height: this.height, ...this.getView() });
            } finally {
                context.restore();
            }
        };
        paint(true, 0, cut);
        paint(false, cut, bw - cut);
        this.handle.hidden = !this.compare;
        if (this.compare) {
            this.handle.style.left = (w - cw) / 2 + cw * this.split / 100 + 'px';
            this.handle.style.height = ch + 'px';
            this.handle.setAttribute('aria-valuenow', String(this.split));
            this.handle.setAttribute('aria-valuetext', this.tags[0].textContent + ' ' + this.split + '%');
        }
        this.tags.forEach((tag, i) => {
            tag.hidden = !this.compare || ch < 75 || cw * (i ? 100 - this.split : this.split) < 9500;
            tag.style.top = (h - ch) / 2 + 8 + 'px';
            tag.style[i ? 'right' : 'left'] = (w - cw) / 2 + 8 + 'px';
        });
        this.options.onViewChange?.(this.getView());
        return this;
    }

    _setSplit(value) {
        this.split = clamp(Math.round(value), 0, 100);
        this.refresh();
    }

    _key(e) {
        if (e.ctrlKey || e.metaKey || e.altKey) return;
        const actions = e.target === this.handle ? {
            ArrowLeft: () => this._setSplit(this.split - 1),
            ArrowDown: () => this._setSplit(this.split - 1),
            ArrowRight: () => this._setSplit(this.split + 1),
            ArrowUp: () => this._setSplit(this.split + 1),
            PageDown: () => this._setSplit(this.split - 10),
            PageUp: () => this._setSplit(this.split + 10),
            Home: () => this._setSplit(0),
            End: () => this._setSplit(100)
        } : {
            '1': () => this.actualSize(), '0': () => this.fit(),
            '+': () => this.zoomBy(1.25), '=': () => this.zoomBy(1.25), '-': () => this.zoomBy(0.8),
            ArrowLeft: () => this._zoom(this.scale, null, 36, 0),
            ArrowRight: () => this._zoom(this.scale, null, -36, 0),
            ArrowUp: () => this._zoom(this.scale, null, 0, 36),
            ArrowDown: () => this._zoom(this.scale, null, 0, -36)
        };
        if (Object.hasOwn(actions, e.key)) {
            e.preventDefault();
            actions[e.key]();
        }
    }

    handleEvent(e) {
        if (!this.width || !this.height) return;
        if (e.type === 'keydown') return this._key(e);
        if (e.type === 'wheel') {
            if (e.ctrlKey || e.metaKey || !e.deltaY) return;
            const delta = e.deltaY * (e.deltaMode ? 24 : 1);
            const scale = this.scale * Math.exp(clamp(-delta / 480, -1, 1));
            if (this._limit(scale) !== this.scale) {
                e.preventDefault();
                this._zoom(scale, point(e));
            }
            return;
        }
        const id = e.pointerId;
        const p = point(e);
        if (e.type === 'pointerdown') {
            if (e.button !== 0 || this.pointers.size >= 2) return;
            const slider = e.target === this.handle && !this.pointers.size;
            if (slider) {
                this.dragId = id;
                this.handle.focus({ preventScroll: true });
            } else {
                this.dragId = null;
                this.tap = !this.pointers.size && e.pointerType === 'touch' ? { ...p, time: Date.now() } : null;
            }
            this.pointers.set(id, p);
            (slider ? this.handle : this.element).setPointerCapture(id);
            return;
        }
        if (!this.pointers.has(id)) return;
        if (e.type !== 'pointermove') {
            this.pointers.delete(id);
            if (this.dragId === id) this.dragId = null;
            if (this.tap && e.type === 'pointerup' && Date.now() - this.tap.time < 350) {
                this.lastTouch = Date.now();
                if (this.lastTap && this.lastTouch - this.lastTap.time < 400 && span(this.lastTap, p) < 24) {
                    this.toggleZoom(p);
                    this.lastTap = null;
                } else this.lastTap = { ...p, time: this.lastTouch };
            }
            this.tap = null;
            return;
        }
        if (id === this.dragId) {
            this.pointers.set(id, p);
            const rect = this.element.getBoundingClientRect();
            this._setSplit(50 + (p.x - rect.left - rect.width / 2) / this.visibleWidth * 100);
            return;
        }
        if (this.tap && span(this.tap, p) > 6) this.tap = null;
        const previous = [...this.pointers.values()];
        this.pointers.set(id, p);
        if (previous.length === 1 && !this.element.hasAttribute('data-drag')) return;
        const current = [...this.pointers.values()];
        const from = center(previous), to = center(current);
        const ratio = current.length === 1 ? 1 : span(...current) / Math.max(1, span(...previous));
        this._zoom(this.scale * ratio, from, to.x - from.x, to.y - from.y);
    }

    destroy() {
        if (!this.element) return;
        this.observer?.disconnect();
        this.events.abort();
        this.pointers.clear();
        this.dragId = this.tap = this.lastTap = null;
        if (this.anchor.parentNode) this.anchor.replaceWith(this.surface);
        else this.surface.remove();
        [this.surface.style.width, this.surface.style.height] = this.priorSize;
        this.element.remove();
        this.element = null;
    }
}

export default ImageViewport;
