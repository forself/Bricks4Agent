import {describe, it, expect, afterEach} from 'vitest';
import {Dropdown} from '../../ui_components/form/Dropdown/Dropdown.js';
import {FeatureCard} from '../../ui_components/common/FeatureCard/FeatureCard.js';
import {NumberInput} from '../../ui_components/form/NumberInput/NumberInput.js';
import {Progress} from '../../ui_components/common/Progress/Progress.js';

const controls = [];
function mount(control) {
    controls.push(control);
    control.mount(document.body);
    return control;
}
afterEach(() => {
    for (const c of controls.splice(0)) c.destroy();
    document.body.replaceChildren();
});

describe('Native form and keyboard contracts', () => {
    it('measures populated options and selects enabled items from the keyboard', () => {
        const d = mount(new Dropdown({name:'paper', value:'a', items:[
            {label:'A',value:'a'}, {label:'B',value:'b',disabled:true}, {label:'C',value:'c'}
        ]}));
        const key = key => d.selector.dispatchEvent(new KeyboardEvent('keydown',{key}));
        const heights = [];
        const rect = d.menu.getBoundingClientRect.bind(d.menu);
        d.menu.getBoundingClientRect = () => {heights.push(d.menu.querySelectorAll('[role=option]').length); return rect();};
        key('Enter');
        expect(d.selector.getAttribute('aria-expanded')).toBe('true');
        expect(heights[0]).toBe(3);
        key('ArrowDown');
        expect(document.getElementById(d.selector.getAttribute('aria-activedescendant')).dataset.value).toBe('c');
        key('Enter');
        expect(d.formInput.value).toBe('c');
        expect(d.selector.getAttribute('aria-expanded')).toBe('false');
        d.setValue('a');
        expect(d.formInput.value).toBe('a');
        d.setDisabled(true);
        expect(d.formInput.disabled).toBe(true);
        expect(d.selector.tabIndex).toBe(-1);
    });
    it('keeps an invalid draft until a valid commit', () => {
        const d = mount(new NumberInput({value:2,min:1,max:5,precision:0,preserveInvalidDraft:true}));
        for (const invalid of ['', '0', '1.5', '12']) {
            d.input.focus(); d.input.value=invalid; d.input.blur();
            expect(d.input.value).toBe(invalid);
            expect(d.getValue()).toBe(2);
        }
        d.input.focus(); d.input.value='3'; d.input.blur();
        expect(d.getValue()).toBe(3);
    });
    it('uses the current theme whenever the card switches modes', () => {
        const card = mount(new FeatureCard({title:'Test'}));
        const title = card.element.querySelector('.feature-card__title');
        const initial = title.style.color;
        card.setLightMode(true);
        expect(title.style.color).not.toBe(initial);
        card.setLightMode(false);
        expect(title.style.color).toBe(initial);
    });
    it('supports native progress with a bounded value or indeterminate state', () => {
        const p = mount(new Progress({controlOnly:true,value:1,max:5}));
        expect(p.element.tagName).toBe('PROGRESS');
        expect(p.element.value).toBe(1);
        p.setValue(7).setVariant('danger');
        expect(p.element.value).toBe(5);
        const busy = mount(new Progress({controlOnly:true,indeterminate:true}));
        expect(busy.element.hasAttribute('value')).toBe(false);
    });
});
