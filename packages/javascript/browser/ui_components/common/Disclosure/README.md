# Disclosure

可展開的區塊，使用瀏覽器原生 details 與 summary。標題及內容接受文字或 DOM 節點，字串只會以純文字顯示。

An accessible section with native keyboard controls. Both summary and content accept text or an existing Node. Strings are never interpreted as markup.

```js
import { Disclosure } from '../../index.js';

const section = new Disclosure({
    summary: 'Details',
    content: document.querySelector('#info'),
    open: false,
    onToggle(open) { console.log(open); }
}).mount('#host');

section.setSummary('More information').setOpen(true);
section.destroy();
```

`.element` 是 details，`.summary` 是 summary。Use `toggle()` to change state. An optional `name` groups sections for mutually exclusive expansion where supported. The owner destroys mounted child components.
