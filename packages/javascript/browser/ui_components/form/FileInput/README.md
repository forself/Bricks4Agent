# FileInput

選取本機檔案或目錄，保留瀏覽器的原生表單、鍵盤與標籤行為。可將元件掛在有文字的 label 內。元件本身不讀取、上傳或儲存檔案。

Choose local files inside a labelled host. The browser owns the selection. This component never reads, uploads or stores files.

```js
import { FileInput } from '../../index.js';

const picker = new FileInput({
    accept: 'image/png,image/jpeg',
    multiple: true,
    onChange(files) { console.log(files.length); }
}).mount('#image-label');

picker.clear();
picker.destroy();
```

- `directory` 啟用 `webkitdirectory` 與多選。Use `capture: 'environment'` to request a rear camera where supported.
- `getValue()` 回傳原生 FileList。Only a browser FileList can be assigned via `setValue()`. Empty values clear the selection.
- `onChange(files, event)` 與 `onCancel(event)` 接收瀏覽器事件。Use `setDisabled()`, `setRequired()`, `setError()` and `clearError()` for form integration.
- `.element` 是 `input[type=file]`。Call `destroy()` to discard the selection and detach its listeners.
