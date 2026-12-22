import { describe, it, expect, vi } from 'vitest';
import { FeatureCard } from '../../ui_components/common/FeatureCard/FeatureCard.js';

describe('FeatureCard visual slots', () => {
    it('preserves the supplied nodes and forwards keyboard activation without style attributes', () => {
        const leading = document.createElement('canvas');
        const trailing = document.createElement('span');
        const onClick = vi.fn();
        const card = new FeatureCard({ styleMode: 'stylesheet', leading, trailing, onClick,
            title: 'A', badge: 'B', tags: ['C'], customData: { id: 5 } });
        card.mount(document.body);
        card.setLightMode(true);
        card.setBadge('D');
        card.setTitle('<img>');
        card.setDescription('Updated');
        card.setTags(['E']);
        const root = card.element;
        expect(root.firstElementChild).toBe(leading);
        expect(root.lastElementChild).toBe(trailing);
        expect(root.classList.contains('feature-card--stylesheet')).toBe(true);
        expect(root.querySelector('img, [style]')).toBeNull();
        expect(root.hasAttribute('style')).toBe(false);
        expect(root.textContent).toContain('<img>');
        for (const key of ['Enter', ' ']) root.dispatchEvent(new KeyboardEvent('keydown', { key }));
        expect(onClick).toHaveBeenCalledTimes(2);
        expect(onClick).toHaveBeenCalledWith({ id: 5 });
        card.destroy();
        expect(root.isConnected).toBe(false);
    });
    it('defaults to the existing renderer and ignores strings in visual slots', () => {
        const card = new FeatureCard({ leading: '<img>', trailing: '<em>' });
        expect(card.element.querySelector('img, em')).toBeNull();
        expect(card.element.hasAttribute('style')).toBe(true);
        card.destroy();
    });
});
