import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
    ColorPicker, ComponentFactory, Disclosure, FileInput, LazyComponentFactory,
    NativeDialog, Slider,
} from '../../ui_components/index.js';

describe('native control roots', () => {
    let host;
    beforeEach(() => {
        host = document.createElement('div');
        document.body.appendChild(host);
    });
    afterEach(() => {
        host.remove();
        vi.restoreAllMocks();
    });

    it('resolves each new component via the public barrel and both factories', async () => {
        const registry = { Disclosure, FileInput, NativeDialog };
        await LazyComponentFactory.preload(Object.keys(registry));
        for (const [name, Control] of Object.entries(registry)) {
            expect(ComponentFactory.getComponentClass(name)).toBe(Control);
            expect(LazyComponentFactory.getComponentClass(name)).toBe(Control);
        }
    });

    it('keeps a browser-owned selection, supports capture and removes handlers and errors', () => {
        const onChange = vi.fn();
        const onCancel = vi.fn();
        const picker = new FileInput({
            accept: 'image/png', capture: 'environment', multiple: true, onChange, onCancel,
        }).mount(host);
        const input = picker.element;
        expect(input.type).toBe('file');
        expect(input.accept).toBe('image/png');
        expect(input.getAttribute('capture')).toBe('environment');
        expect(input.multiple).toBe(true);
        expect(input.hasAttribute('webkitdirectory')).toBe(false);
        const event = new Event('change');
        input.dispatchEvent(event);
        expect(onChange).toHaveBeenCalledWith(input.files, event);
        input.dispatchEvent(new Event('cancel'));
        expect(onCancel).toHaveBeenCalledOnce();
        expect(() => picker.setValue('path.txt')).toThrow();
        picker.setValue(input.files).clear().setRequired(true).setDisabled(true).setError('Missing');
        expect(input.required && input.disabled).toBe(true);
        expect(input.getAttribute('aria-invalid')).toBe('true');
        picker.destroy();
        input.dispatchEvent(new Event('change'));
        input.dispatchEvent(new Event('cancel'));
        expect(onChange).toHaveBeenCalledOnce();
        expect(onCancel).toHaveBeenCalledOnce();
        expect(host.children.length).toBe(0);
        const folder = new FileInput({ directory: true }).mount(host);
        expect(folder.element.hasAttribute('webkitdirectory')).toBe(true);
        expect(folder.element.multiple).toBe(true);
        folder.destroy();
    });

    it('preserves summary and nested content identity without parsing text as HTML', () => {
        const child = document.createElement('p');
        const onToggle = vi.fn();
        const section = new Disclosure({
            summary: '<b>test</b>', content: child, name: 'group', onToggle,
        }).mount(host);
        expect(section.element.localName).toBe('details');
        expect(section.element.firstElementChild).toBe(section.summary);
        expect(section.summary.localName).toBe('summary');
        expect(section.summary.textContent).toBe('<b>test</b>');
        expect(section.summary.childElementCount).toBe(0);
        expect(section.element.getAttribute('name')).toBe('group');
        expect(section.element.lastElementChild).toBe(child);
        section.toggle();
        expect(section.element.open).toBe(true);
        const event = new Event('toggle');
        section.element.dispatchEvent(event);
        expect(onToggle).toHaveBeenCalledWith(true, event);
        section.destroy();
        section.element.dispatchEvent(event);
        expect(onToggle).toHaveBeenCalledOnce();
        expect(section.element.contains(child)).toBe(true);
        expect(host.children.length).toBe(0);
    });

    it('keeps dialog events cancellable and detaches both callbacks at teardown', () => {
        const onClose = vi.fn();
        const dialog = new NativeDialog({
            labelledBy: 'title', content: '<i>preview</i>',
            onCancel: event => event.preventDefault(), onClose,
        }).mount(host);
        const el = dialog.element;
        expect(el.localName).toBe('dialog');
        expect(el.getAttribute('aria-labelledby')).toBe('title');
        expect(el.childElementCount).toBe(0);
        expect(el.dispatchEvent(new Event('cancel', { cancelable: true }))).toBe(false);
        el.returnValue = 'ok';
        const close = new Event('close');
        el.dispatchEvent(close);
        expect(onClose).toHaveBeenCalledWith('ok', close);
        dialog.destroy();
        expect(el.dispatchEvent(new Event('cancel', { cancelable: true }))).toBe(true);
        el.dispatchEvent(close);
        expect(onClose).toHaveBeenCalledOnce();
        expect(el.isConnected).toBe(false);
    });

    it('mounts a single labelled color input without a second editor', () => {
        const onChange = vi.fn();
        const initial = ['#', '12', 'ab', 'cd'].join('');
        const next = ['#', 'aa', 'cc', 'dd'].join('');
        const picker = new ColorPicker({
            label: 'Ink', controlOnly: true, value: initial, onChange, disabled: true,
        }).mount(host);
        expect(picker.element).toBe(picker.colorInput);
        expect(picker.element.disabled).toBe(true);
        expect(picker.element.type).toBe('color');
        expect(picker.element.getAttribute('aria-label')).toBe('Ink');
        picker.setDisabled(false);
        picker.element.value = next;
        picker.element.dispatchEvent(new Event('input'));
        expect(picker.getValue()).toBe(next);
        expect(onChange).toHaveBeenCalledWith(next);
        picker.clear();
        expect(picker.getValue()).toBe(initial);
        picker.destroy();
        picker.element.dispatchEvent(new Event('input'));
        expect(onChange).toHaveBeenCalledOnce();
    });

    it('supports native range values, sibling error messages, reset and unmounting', () => {
        const onInput = vi.fn();
        const slider = new Slider({
            controlOnly: true, value: 50, min: 15, max: 85, step: 0.5, onInput,
        }).mount(host);
        expect(slider.element).toBe(slider.input);
        expect(slider.element.type).toBe('range');
        slider.input.value = '42.5';
        slider.input.dispatchEvent(new Event('input'));
        expect(onInput).toHaveBeenCalledWith(42.5);
        slider.setBounds(5, 10);
        expect(slider.getValue()).toBe(10);
        slider.setError('Value');
        expect(slider.element.nextElementSibling.textContent).toBe('Value');
        slider.destroy();
        slider.input.dispatchEvent(new Event('input'));
        expect(onInput).toHaveBeenCalledOnce();
        expect(host.children.length).toBe(0);
    });

    it('keeps a focused handle in place when bounds change, with optional delegated keys', () => {
        const slider = new Slider({
            handleOnly: true, orientation: 'vertical', label: 'Guide', unit: ' px',
        }).mount(host);
        const handle = slider.element;
        handle.focus();
        slider.setBounds(2, 10, 8);
        expect(document.activeElement).toBe(handle);
        expect(handle.getAttribute('role')).toBe('slider');
        expect(handle.getAttribute('aria-orientation')).toBe('vertical');
        expect(handle.getAttribute('aria-label')).toBe('Guide');
        expect(handle.getAttribute('aria-valuemin')).toBe('2');
        expect(handle.getAttribute('aria-valuemax')).toBe('10');
        handle.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight' }));
        expect(handle.getAttribute('aria-valuenow')).toBe('9');
        expect(handle.getAttribute('aria-valuetext')).toBe('9 px');
        expect(() => slider.setBounds(2, 1)).toThrow(RangeError);
        slider.setDisabled(true);
        expect(handle.tabIndex).toBe(-1);
        handle.dispatchEvent(new KeyboardEvent('keydown', { key: 'Home' }));
        expect(slider.getValue()).toBe(9);
        slider.destroy();
        const delegated = new Slider({ handleOnly: true, keyboard: false, value: 7 }).mount(host);
        delegated.element.dispatchEvent(new KeyboardEvent('keydown', { key: 'End' }));
        expect(delegated.getValue()).toBe(7);
        delegated.destroy();
    });
});
