import { describe, expect, it, vi } from 'vitest';
import { BasicButton } from '../../ui_components/common/BasicButton/BasicButton.js';
import { FeatureCard } from '../../ui_components/common/FeatureCard/FeatureCard.js';
import { TextInput } from '../../ui_components/form/TextInput/TextInput.js';
import { NumberInput } from '../../ui_components/form/NumberInput/NumberInput.js';
import { TextArea } from '../../ui_components/form/TextArea/TextArea.js';
import { Dropdown } from '../../ui_components/form/Dropdown/Dropdown.js';

describe('Public component theme hooks', () => {
    it('keeps stylesheet buttons in the normal cascade after pointer and state changes', () => {
        const onClick = vi.fn();
        const button = new BasicButton({
            type: 'custom', styleMode: 'stylesheet', variant: 'secondary', size: 'large',
            fullWidth: true, showIcon: false, customLabel: 'Test', onClick
        });
        const host = document.createElement('div');
        button.mount(host);
        const el = button.element;
        expect(el.classList.contains('basic-btn--css')).toBe(true);
        expect(el.classList.contains('basic-btn--wide')).toBe(true);
        expect(el.dataset.buttonVariant).toBe('secondary');
        expect(el.dataset.buttonSize).toBe('large');
        expect(el.style.getPropertyValue('--cl-button-tone')).toBe('var(--cl-text)');
        button.setDisabled(true);
        el.click();
        button.setDisabled(false);
        for (const type of ['mouseenter', 'mousedown', 'mouseup', 'mouseleave']) {
            el.dispatchEvent(new MouseEvent(type));
        }
        el.click();
        expect(onClick).toHaveBeenCalledTimes(1);
        for (const key of ['color', 'background', 'opacity', 'cursor', 'transform', 'border', 'padding']) {
            expect(el.style[key]).toBe('');
        }
        button.destroy();
        expect(host.children.length).toBe(0);
    });

    it('preserves inherited sizing tokens on card and field controls', () => {
        const components = [new FeatureCard({ title: 'Test' }), new TextInput(), new NumberInput(), new TextArea(), new Dropdown()];
        const [card, input, number, area, dropdown] = components;
        try {
            expect(card.element.querySelector('h3').style.fontSize).toContain('--cl-feature-card-title-size');
            expect(input.input.style.height).toContain('--cl-input-height');
            expect(number.wrapper.style.height).toContain('--cl-input-height');
            expect(area.element.querySelector('textarea').style.fontSize).toContain('--cl-input-font-size');
            expect(dropdown.selector.style.minHeight).toContain('--cl-dropdown-min-height');
            number.setValue(1234567890123);
            expect(number.input.style.fontSize).toContain('--cl-input-font-size');
            expect(number.input.style.fontSize).not.toContain('NaN');
        } finally {
            components.forEach(component => component.destroy());
        }
    });
});
