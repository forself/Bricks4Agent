# Stylesheet buttons and component sizing

Load `ui_components/theme.css` followed by `ui_components/common/BasicButton/BasicButton.theme.css` once. The default inline mode remains available for existing consumers. Use an external stylesheet for overrides.

```js
const save = new BasicButton({
    styleMode: 'stylesheet',
    type: 'save',
    variant: 'primary'
}).mount(host);
save.destroy();
```

The stylesheet mode supports the normal button options, including variants, size, full width and disabled state. The default tone comes from the button type. Apply these custom properties on an ancestor or the component root.

| Component | Optional properties |
| --- | --- |
| BasicButton in stylesheet mode | `--cl-button-accent`, `--cl-button-min-height`, `--cl-button-radius` |
| FeatureCard | `--cl-feature-card-padding`, `--cl-feature-card-gap`, `--cl-feature-card-title-size`, `--cl-feature-card-title-weight`, `--cl-feature-card-description-size`, `--cl-feature-card-description-margin` |
| TextInput and NumberInput | `--cl-input-height`, `--cl-input-font-size`, `--cl-control-radius` |
| TextInput | `--cl-input-padding` |
| TextArea | `--cl-input-font-size`, `--cl-control-radius`, `--cl-textarea-line-height` |
| Dropdown | `--cl-control-radius`, `--cl-dropdown-min-height`, `--cl-dropdown-padding`, `--cl-dropdown-font-size` |

All values inherit and fall back to the existing component sizing. Scope overrides locally to avoid affecting nested components.
