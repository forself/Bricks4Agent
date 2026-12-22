# NativeDialog

保留瀏覽器的對話框焦點管理、Esc 取消與表單回傳值機制。請設定 label 或指定 labelledBy 標題元素 ID，先掛載再開啟。

Use the browser's dialog layer for native focus and form handling. Supply an accessible label or heading ID, and mount before opening. Content can be a Node or plain text.

```js
import { NativeDialog } from '../../index.js';

const popup = new NativeDialog({
    label: 'Preview',
    content: document.querySelector('#preview'),
    onClose(value) { console.log(value); }
}).mount('#host');

popup.showModal();
popup.close('done');
```

`.element` 是 dialog。Use `show()` for a non-modal dialog. To intercept dismissal, call `event.preventDefault()` inside `onCancel(event)`. Native close notifications are asynchronous. Call `destroy()` at final teardown. The owner destroys mounted child components.
