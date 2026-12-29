# Splitter

可用滑鼠、手指和鍵盤調整左右面板寬度的垂直分隔線。載入共用 theme.css 與 common/Splitter/Splitter.css。容器高度跟隨面板，建議保留至少 24px 的操作寬度。

```js
import { Splitter } from './ui_components/index.js';

const splitter = new Splitter({
    side: 'right', controls: 'details', label: '調整詳細資料寬度',
    min: 240, max: 520, value: 320, defaultValue: 320, step: 8,
    onInput: px => document.getElementById('details').style.width = px + 'px',
    onChange: (px, reason) => console.log(px, reason)
}).mount(document.getElementById('handle'));
```

- `side` 指正在調整的面板位置。右欄用 `right`，左欄用 `left`。尺寸單位為 CSS 像素，面板起始寬度由呼叫端設定。
- 拖曳、方向鍵、Home 與 End 調整大小。拖曳時按 Escape 取消。按兩下或按 Enter 還原預設寬度。
- `onInput(px)` 更新畫面，`onChange(px, reason)` 在拖曳結束、鍵盤操作或重設時通知，原因為 `drag`、`keyboard`、`reset`。元件不保存偏好。
- `setOptions({min, max, value})`、`setValue(px)` 與 `clear()` 可靜默調整值。用 `getValue()` 取得限制範圍後的值。另有 `reset()`、`setDisabled(boolean)` 與 `destroy()`。
