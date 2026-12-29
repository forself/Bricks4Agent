# AGENT-UI-GUIDE — 元件庫調用入口（給 AI Agent）

> **任務情境**：把一個「重度依賴第三方套件的 React 網站」重製成**只使用本元件庫**的網站。
> 缺的元件 → **補進本元件庫**（而不是引入第三方）。

> 本文件是給 AI Agent 的操作入口。開始動手前**必讀本文件**。
> 元件的權威清單以機器可讀檔為準：
> [`packages/javascript/browser/ui_components/metadata/component-catalog.json`](packages/javascript/browser/ui_components/metadata/component-catalog.json)
> （AGENT.md 內的數字是舊敘述，以 catalog 為準。）

---

## 0. 三條鐵則（違反即失敗）

1. **零第三方 runtime**：不得 `import` 任何 npm UI/圖表/地圖/日期/富文本套件。全站只用本元件庫 + 原生瀏覽器 API。唯一例外是 `ui_components/vendor/` 內 **vendored** 的 Leaflet 1.9.4（`vendor/leaflet/`，由 `LeafletMap` 載入）與 html2canvas（`vendor/html2canvas/`，由 `OSMMapEditor` 截圖時載入）：兩者都預設本地載入、零外網、嚴格 CSP 可用；本地缺檔才退 CDN 備援。

2. **樣式只用 theme token**：顏色/圓角/陰影/字體一律用 `var(--cl-*)` CSS 變數，禁止寫死色碼。換膚靠文件根的 `[data-theme="dark"]`，元件不寫 media query。

3. **輸出一律跳脫**：任何把資料塞進 HTML 的地方用 `escapeHtml()`；要放原始 HTML 必須顯式呼叫 `raw()`。`raw()` 產出的標記帶有 `Symbol.for('bricks4agent.rawHtml')` 品牌鍵，`isRawHtml()` 只認這個自身屬性：手寫或 `JSON.parse` 來的 `{ __html: '…' }` **不再是** opt-in（會退回跳脫或 `sanitizeHTML()`），API 回應因此無法偽造授權。`__html` 仍保留在標記上供舊讀取端取值，但不具授權效力。

4. **嚴格 CSP + SVG 禁用（機器執法）**：禁 `<style>` 注入、禁 innerHTML 模板內 `style=`/`on*=`、禁 eval/`javascript:`（樣式走 CSSOM `cssText`/`setProperty` 或同目錄 `.css` + 同源 `<link>`）；**視覺一律 Canvas、禁用 SVG**（`tools/scripts/svg-baseline.json` 現為空的盤點快照，不能豁免任何命中；圖表基底＝`viz/CanvasChart.js`，主題響應靠 `utils/theme-bus.js`，Path2D 可直接吃 SVG path 字串）。守門員：`node tools/scripts/audit-csp.mjs`（A–F 與 H–J 九類 CSP 全零 + G 類 SVG 硬零）、`node tools/scripts/validate-ui-library.mjs`（風格 token 稽核：元件內禁散裝 hex，色回退唯一來源＝theme-bus 的 `FALLBACK_PAINT`）。合規宣稱只認機器判定。

---

## 1. 唯一的匯入入口

所有元件從單一 barrel 匯出：

```js
import {
  TextInput, Dropdown, NumberInput, DatePicker, ToggleSwitch,   // form
  DataTable, TabContainer, SideMenu, PanelManager,              // layout
  BasicButton, Pagination, Notification, Tag, TreeList,         // common
  BarChart, LineChart, PieChart, DrawingBoard,                  // viz
  Avatar, FeedCard, StatCard,                                   // social
  WebTextEditor,                                                // editor
  ComponentFactory, ComponentBinder,                            // binding
  Locale,                                                       // i18n
} from '<相對路徑>/packages/javascript/browser/ui_components/index.js';
```

生成器（把 JSON 定義變成頁面）從另一個 barrel 匯出：

```js
import {
  PageGenerator, FieldTypes, PageTypes, validateDefinition,     // 靜態產碼 / schema
  DynamicPageRenderer, FieldResolver, TriggerEngine,            // 動態渲染
  PageDefinitionAdapter,
} from '<相對路徑>/packages/javascript/browser/page-generator/index.js';
```

---

### FeatureCard 圖像與排版

在 theme.css 後載入同源的 `common/FeatureCard/FeatureCard.theme.css`，以 `new FeatureCard({title, description, leading, trailing, styleMode: 'stylesheet', onClick})` 建立。leading、trailing 接受不含互動控制項的 DOM Element，例如標記為 aria-hidden 的 Canvas。外部樣式模式可由父層提供 --cl-card-ink、--cl-card-muted、--cl-card-accent、--cl-card-title-size、--cl-card-description-size、--cl-card-radius、--cl-card-gap、--cl-card-padding、--cl-card-border 及 --cl-card-surface。徽章顏色也使用 accent。保留預設模式時，舊有 badgeColor 與動態樣式維持原行為。

## 2. 通用元件契約（**每個元件都一樣，先記這個**）

本庫是 **imperative（命令式）Vanilla JS class**，不是 React。沒有 JSX、沒有 virtual DOM。模式固定：

```js
const c = new TextInput({ label: '姓名', required: true, onChange: (v) => {...} });
c.mount(container);   // container 可傳 DOM 元素或 CSS 選擇器字串；回傳 this
// ...操作...
c.destroy();          // 卸載並移除 DOM
```

**共通方法**（依 [TextInput.js](packages/javascript/browser/ui_components/form/TextInput/TextInput.js) 等實作，具值元件皆有）：

| 方法 | 說明 |
|---|---|
| `new X(options)` | 建構；`options` 是純物件，未給的走預設值 |
| `.mount(containerOrSelector)` | 掛載到 DOM，回傳 `this` |
| `.destroy()` | 卸載並移除 |
| `.getValue()` / `.setValue(v)` | 讀/寫值 |
| `.setDisabled(bool)` / `.clear()` | 停用 / 清空 |
| `.show()` / `.hide()` | 顯示 / 隱藏 |
| `.setError(msg, { display })` / `.clearError()` | 表單元件的錯誤狀態：紅框、`aria-invalid` 與錯誤文字；`display: false` 只標示狀態、不顯示文字 |
| `.snapshot()` / `.send(event, payload)` | 直接操作內部狀態機（進階，見 §7） |

**事件走 callback**，透過 `options` 傳入：`onChange`、`onClick`、`onBlur`、`onFocus` 等（各元件不同，看該元件建構子）。

**欄位錯誤**：所有輸入元件（含 `Checkbox.createGroup`、`Radio.createGroup` 回傳的群組）都有 `setError(msg, { display })` / `clearError()`，外觀一致：控制項紅框、`aria-invalid="true"`，錯誤文字以 `role="alert"` 顯示在元件下方並用 `aria-describedby` 連回控制項。`Checkbox`、`ToggleSwitch`、`ColorPicker`、`Rating` 的根元素是橫排，文字改插在元件正後方（元件外），所以要先掛載才看得到文字；`ChainedInput` 只在整組下方顯示文字，不替個別欄位畫紅框。

- 自己顯示錯誤文字的外層改傳 `display: false`，避免同一個錯誤出現兩次。
- `FormField` 預設只顯示自己的錯誤文字；設 `markControl: true` 才會一併標示內部元件。
- `SearchForm` 預設維持原本的畫面；設 `markInvalidFields: true` 才會在驗證失敗時標示欄位元件。
- 自訂元件可直接委派 [utils/field-error.js](packages/javascript/browser/ui_components/utils/field-error.js) 的 `setFieldError` / `clearFieldError`，外觀與無障礙標示就會一致。

> ⚠️ 元件建構子的 `options` 欄位**各不相同**。動手用某元件前，先開它的原始碼看 `constructor(options = {...})` 的預設物件，那就是完整可用參數表。例如 [DataTable.js](packages/javascript/browser/ui_components/layout/DataTable/DataTable.js) 支援三種 columns 格式與三種呼叫簽章。

`destroy()` 是契約的必要項而非選配：每個元件（含 `viz/MapEditor`、`viz/MapEditorV2` 這類重量級畫布元件）都要能被卸載乾淨，換頁不留 DOM／監聽／計時器。

**對話框**：`ModalPanel.confirm/alert/prompt` 這三個捷徑帶 `destroyOnClose: true`，關閉後（延後一個 microtask，讓 `onClose` 有機會否決關閉）自行 `destroy()`，呼叫端不必也不該再持有它；已銷毀的面板再 `open()`/`mount()` 只會 warn。直接 `new ModalPanel` 預設 `destroyOnClose: false`，可 `close()` 後重複 `open()`，但生命週期由你負責——這是「越用越慢」的常見來源。兩邊都可用 options 明示覆寫。

對話框的無障礙行為：面板帶 `role="dialog"`、`aria-modal="true"`，以標題命名（沒有標題時用 `ariaLabel` 選項）。疊加多層時，一次 Escape 只關最上層；內部元件已處理的 Escape（例如先關掉展開中的下拉選單）不會連帶關閉對話框。焦點管理預設關閉以維持既有行為，新專案建議在啟動時設定 `ModalPanel.defaults.manageFocus = true`：開啟時把焦點移入（可用 `initialFocus` 指定），Tab 限制在對話框內，關閉時還原到開啟前的元素。

### 用字串名動態建立（重製時很常用）

```js
import { ComponentFactory } from '.../ui_components/index.js';
const dt = ComponentFactory.create('DataTable', { columns, data });   // 查不到回傳 null 並 warn
ComponentFactory.register('MyNewThing', MyNewThingClass);             // 註冊新元件
```

`ComponentFactory` 是 **eager** 版：import 它等於把整套元件庫拉進 bundle。若只需要定義中點名的那幾個元件，改用同介面的 [LazyComponentFactory](packages/javascript/browser/ui_components/binding/LazyComponentFactory.js)（`import { LazyComponentFactory } from '.../ui_components/binding/LazyComponentFactory.js'`，走此直接路徑才有省載入的效果）：

```js
await LazyComponentFactory.preload(['DataTable', 'BarChart']);        // 先載入，之後 create() 維持同步
const dt = LazyComponentFactory.create('DataTable', { columns, data });
```

工具頁（`DynamicToolRenderer`）預設就是它，`preload()` 在 `init()` 內自動執行；名稱不在延遲註冊表時會回退到 eager `ComponentFactory` 的即時 registry，`ComponentFactory.register()` 註冊的元件照樣看得到。

---

## 3. 元件清單（139 個，權威來源＝catalog）

`*` = `generator.usable=false`（`manual_only`：不能靠生成器欄位自動映射，需**手動組合**；仍可正常 `new` 使用）。

- **form (24)**：`BatchUploader, Checkbox, DatePicker, Dropdown, FileInput*, FormField*, MultiSelectDropdown, NumberInput, Radio, SearchForm*, Slider, TextArea, TextInput, TimePicker, ToggleSwitch` + 0626 併入:`CommandComposer*, Form*, Rating*, TagInput*`(Textarea 已併入 TextArea,單一實作雙名稱) + 2026-09 新增:`ConditionBuilder*, DateRangePicker*, RemoteSelect*, TimeRangePicker*, Transfer*`

- **common (50)**：`ActionButton*, AuthButton*, Badge*, BasicButton, Breadcrumb*, ButtonGroup, ColorPicker, Disclosure*, NativeDialog*, Divider*, DownloadButton*, EditorButton, FeatureCard*, Icon*, ImageViewer, ImageViewport*, Splitter*, LoadingSpinner*, Notification*, Pagination*, PhotoCard*, Progress*, SimpleDialog*, SortButton*, Tag*, Tooltip*, TreeList*, UploadButton*` + 0626 併入的 atoms/composites:`Alert*, CardGrid*, CodeBlock*, DescriptionList*, DropdownMenu*, EmptyState*, FilterBar*, Heading*, Link*, List*, MediaPlayer*, ResultList*, Skeleton*, StatGrid*, StepIndicator*, Text*` + 2026-09 新增:`ApprovalTimeline*, ConflictNotice*, Countdown*, IssueList*, NotificationCenter*, Popover*`

- **layout (17)**：`DataTable*, DocumentWall*, FormRow*, FunctionMenu*, InfoPanel*, PanelManager*, PhotoWall*, SideMenu*, Stepper*, TabContainer*, WorkflowPanel*, EditableTable*, FormDesigner`（12 欄表單設計畫布；拖拉、縮放、換元件、改欄位） + 2026-09 新增:`DataGrid*, ImportWizard*, PrintLayout*, TimeGrid*`

- **input (11, 複合輸入)**：`AddressInput, AddressListInput, ChainedInput, DateTimeInput, ListInput, OrganizationInput, PersonInfoList, PhoneListInput, SocialMediaList, StudentInput` + 2026-09 新增:`DateTimeRangePicker*`

- **viz (25)**：`BarChart*, CanvasMap*, ClusterGraph*, DrawingBoard, FlameChart*, HeatmapChart*, HierarchyChart*, LeafletMap*, LineChart*, MapEditor*, MapEditorV2*, OrgChart*, OSMMapEditor*, PieChart*, RelationChart*, RoseChart*, SankeyChart*, ScatterChart*, Sparkline*, SunburstChart*, TGOSMapEditor*, TimelineChart*, WebPainter` + 2026-10 新增:`QrCode*, Barcode*`（全數 Canvas 渲染；共同基底 `viz/CanvasChart.js` 非目錄元件、不在 catalog。舊 SVG 基底 BaseChart 已刪除）

- **social (5)**：`Avatar*, ConnectionCard*, FeedCard*, StatCard*, Timeline*`

- **editor (1)**:`WebTextEditor`

- **sections (4,0626 併入)**:`BannerSection*, ContentSection*, PageFooter*, PageHeader*`(頁首/頁尾/橫幅/內容區段複合)

- **data (1)**:`RegionMap*`(台灣著色地圖,Canvas/Path2D)

- **analytics (1)**:`DataExplorer*`(統計探索複合件:繫結表單/資料 → ChartSpec → 聚合引擎 → 8 種圖型 2D~4D + 聚合表/明細分頁/CSV/PNG 匯出;spec 白名單 fail-closed)

> 想查某元件能不能被生成器直接吃、支援哪些 field type、可綁哪些事件/動作 → 查它在 catalog 的 `generator` / `binding` 區塊，或它資料夾內的 `*.manifest.json`。

### 3.1 2026-09 新增元件與補強（摘要，詳細選項看各元件 README）

2026-09 新增的 16 個元件在 catalog 中標為 `beta`，全部預設不接生成器（`manual_only`），手動 `new` 使用。

| 元件 | 用途 |
|---|---|
| `TimeGrid` | 時段格線：列為時段、欄為日期或資源，項目可跨格、重疊並排，支援點選、拖放與鍵盤搬移 |
| `DataGrid` | 試算表式資料格：逐格編輯與驗證、方向鍵導覽、貼上 TSV、未存標記、`getChanges()`；`EditableTable` 保持原樣 |
| `RemoteSelect` | 遠端查找選擇器：輸入即查、防抖、分頁載入、過期回應自動丟棄 |
| `DateRangePicker`、`TimeRangePicker`、`DateTimeRangePicker` | 日期、時間、日期時間區間，兩端互相限制並提供 `isValid()` |
| `Transfer` | 穿梭框：左右清單搬移、搜尋、排序、上限 |
| `ConditionBuilder` | 條件編輯器：欄位、運算子、值與且或巢狀群組，輸出純資料，不執行程式碼 |
| `ImportWizard` | 匯入精靈：CSV/TSV 上傳或貼上、欄位對應、逐列驗證、確認匯入 |
| `Popover` | 可互動浮層：可放按鈕與連結，支援點擊、滑過、聚焦開啟 |
| `Countdown` | 倒數計時：可注入時鐘與伺服器時差，門檻變色，完成只觸發一次 |
| `IssueList` | 問題清單：依嚴重度排列、篩選，點擊回傳來源供定位 |
| `ApprovalTimeline` | 審核歷程：各關卡狀態、處理人、時間、意見與附件 |
| `NotificationCenter` | 通知中心：未讀徽章、浮動清單、全部已讀、載入更多 |
| `PrintLayout` | 列印版面：只列印指定區塊，紙張大小、方向、邊界 |
| `ConflictNotice` | 版本衝突提示：列出差異，讓使用者選重新載入、覆寫或取消 |

工具（`utils/index.js` 匯出）：`createPermissionGate` 依權限隱藏或停用元素與元件（僅改善介面，權限仍必須由伺服器把關）；`createDirtyGuard` 追蹤未存變更、離開前確認。

既有元件的補強全部預設關閉，不傳新選項時行為不變：

- `DataTable`：`serverSide` + `dataSource` 伺服器端排序分頁搜尋、`stickyHeader`、欄位 `sticky`、`columnToggle`、`expandable` 列展開、`rowKey` 跨頁勾選。
- `TreeList`：`checkable` 勾選多選（含半選）、`loadChildren` 延遲載入。
- `WorkflowPanel`：`stages`、`fieldMap` 自訂階段與資料欄位；內建 13 階段只為相容保留，新專案請自行傳入。
- `Progress`：`segments` 分段堆疊。
- Canvas 圖表：`accessibleTable` 產生輔助科技可讀的資料表，見 [viz/ACCESSIBILITY.md](packages/javascript/browser/ui_components/viz/ACCESSIBILITY.md)。

### 3.2 2026-10 新增：QR Code 與條碼產生器

兩個元件都是純 Canvas、零依賴，編碼器自行實作並可單獨匯入（不需要畫面時直接取得模組矩陣或條寬）。catalog 中標為 `beta`、`manual_only`。

| 元件 | 用途 |
|---|---|
| `QrCode` | QR Code：版本 1～40、錯誤修正 L/M/Q/H、UTF-8 中文；`exportPNG(scale)` 供列印；編碼器 `encodeQr` |
| `Barcode` | 一維條碼：Code 128、Code 39（台灣超商代收與郵局劃撥的繳費單）、EAN-13、EAN-8；編碼器 `encodeBarcode` |

顏色預設取主題 token，深色主題下自動對調，模組或條永遠比底色暗；內容不合格式時不擲錯，改在畫面上顯示訊息並由 `getError()` 取得原因。詳見 [QrCode](packages/javascript/browser/ui_components/viz/QrCode/README.md)、[Barcode](packages/javascript/browser/ui_components/viz/Barcode/README.md)。

### 3.3 原生控制項與可組合容器

選取檔案時使用 `FileInput`。`accept`、`multiple`、`directory`、`capture` 與 `onChange(files, event)` 支援一般選檔、選資料夾及要求相機拍攝。實際可用功能依瀏覽器而定。

使用 `Disclosure({ summary, content })` 建立可收合區塊，使用 `NativeDialog({ label, content })` 取得對話框及原生焦點管理。內容可傳入文字或 DOM 節點，字串會以純文字顯示。兩者皆需先 `new` 再 `mount`。

當外層已有欄位標籤或數值顯示，`ColorPicker`、`Slider` 與單值 `Progress` 可指定 `controlOnly: true`，直接使用 `.element` 上的原生輸入或進度 API。請提供可讀的標籤。

在圖面上使用 `Slider({ handleOnly: true, orientation: 'vertical', unit: ' px' })` 時，由呼叫端處理座標與拖曳，透過 `setBounds(min, max, value)` 同步無障礙屬性。若已有鍵盤邏輯，可用 `keyboard: false` 停用內建方向鍵、Home 與 End。

---

## 4. 建頁面的三種方式（依情境選）

> **建「新專案」**(而非單頁)用產生器:`node tools/create-project/create-project.mjs --name my-app`(跨平台零依賴)——
> 產出的專案內建「junction 開發(直用活腳手架)+ 發佈快照(自含複本+SNAPSHOT.json 憑證+封閉性驗證)」機制,
> import 一律 `lib/…` 相對路徑。見 [tools/create-project/README.md](tools/create-project/README.md)。

### 方式 A：手動組合（重製任意 React 畫面的主力）

直接 `new` 元件、`mount` 進版面容器。適合非 CRUD 的自訂畫面（儀表板、落地頁、圖表牆）。

```js
const table = new DataTable({ columns, data, options: { selectableRows: 'multiple' } });
table.mount('#list-area');
const chart = ComponentFactory.create('BarChart', { data: series });
chart.mount('#chart-area');
```

### 方式 B：動態渲染（有一份 JSON 定義，執行期畫出來，免產碼）

適合表單/清單/詳情這類「欄位驅動」頁面。

```js
import { DynamicPageRenderer } from '.../page-generator/index.js';
const renderer = new DynamicPageRenderer({
  definition: pageDefinition,          // 見 §4 方式 C 的 PageDefinition 形狀
  mode: 'form',                        // 'form' | 'detail' | 'list' | 'tool'
  data: null,                          // 編輯/詳情時帶入資料物件
  lazyTabs: true,                      // detail 模式分頁延後產生內容，預設 true
  onSave: (values) => {...}, onSearch: (q) => {...}, onEdit: (row) => {...},
});
await renderer.init();
renderer.mount('#app');
// await renderer.switchMode('list', data)  // 切換模式（會重建並重掛）
```

底層：`FieldResolver`（34 種 field type → 元件實例）＋ `TriggerEngine`（8 種動作 clear/setValue/show/hide/setReadonly/setRequired/reload/reloadOptions 做欄位連動）。

**`lazyTabs`（detail 模式）預設 `true`**：`DynamicPageRenderer`／`DynamicDetailRenderer` 只立即建立分頁面板元素，內容等該分頁首次啟用才產生，多分頁詳情頁不必在開頁時就把全部子表／附件／圖表建出來。因此**別假設未啟用分頁裡的元件已存在**（測試或截圖前要先切過去）。要回到建構時就產生全部內容，明確傳 `lazyTabs: false`。未產生內容的面板會帶 `data-tab-pending="true"`，填充後移除——檢視 DOM 時可據此分辨「尚未啟用」與「定義有誤」。

### 方式 C：靜態產碼（把 JSON 定義落地成 `.js` 頁面檔）

適合要進版控、成為原始碼的頁面。

```js
import { PageGenerator } from '.../page-generator/index.js';
const { code, errors } = new PageGenerator().generate(pageDefinition);
// errors 為空陣列才算成功；code 是一個完整的 BasePage 子類別原始碼字串
```

或用 CLI：`node tools/page-gen.js --def page.json --mode static --output ./out/`（`--list-types` 看支援型別，`--validate` 只驗證）。CLI 的輸入須為 page-gen 格式 `{ page: {...}, fields: [{ fieldName, fieldType, ... }] }` 或 DefinitionTemplate，直接餵下方的 PageDefinition 形狀會被拒（`缺少 page 區塊`）；`--list-types` 列出 34 種，不含 `rocDate`、`slider`、`memo`。輸入若是 DefinitionTemplate（多頁定義），可用 `--page <id>` 取單頁，或用 `--pages <id,id,...>` / `--all` 在**同一個 process 內**批次產出（舊做法是每頁開一個 process），批次模式輸出彙總 JSON `{ success, results: [{ pageId, files }], errors? }`，且會先驗證全部選取頁再開始生成：

```bash
node tools/page-gen.js --def site-definition.json --pages products-list,orders-form --mode static --output ./out/
node tools/page-gen.js --def site-definition.json --all --mode static --output ./out/
```

**PageDefinition 形狀**（見 [PageDefinition.js](packages/javascript/browser/page-generator/PageDefinition.js)）：

```jsonc
{
  "name": "EmployeePage",           // PascalCase，靜態格式以 Page 結尾
  "type": "form",                   // form | list | detail | dashboard
  "fields": [
    { "name": "title", "type": "text", "label": "標題", "required": true,
      "validation": { "maxLength": 50 } }
  ],
  "api": { "list": "/api/employee", "get": "...", "create": "...", "update": "...", "delete": "..." },
  "behaviors": { "onSave": "navigateToList", "fieldTriggers": { "city": "reloadDistricts" } },
  "styles": { "layout": "single" }
}
```

> `behaviors.onInit/onSave/onDelete` 與 `behaviors.fieldTriggers[欄位名]` 的值是**方法名字串**（生成器會產出對應的 `_方法名()` stub）。欄位層級的動作清單 `[{ target, action }]` 是 `field.triggers` 的形狀，不要放進 `behaviors.fieldTriggers`。

**識別字限制（會被生成器擋下）**：`definition.name`、`field.name` 與上述 `behaviors.*` 的值都是直接寫進生成檔的**裸 JavaScript 識別字**，無法跳脫，因此在產碼前就會驗證：

- 必須是合法的 JS `IdentifierName`（依 Unicode `ID_Start`/`ID_Continue`，所以 `姓名`、`項目1` 都合法；`a-b`、`2col`、含空白或引號的名稱不合法）。

- 保留字只在「繫結位置」被擋（`definition.name` → class 名稱／import 繫結）；欄位名／行為名輸出在成員存取與加前綴的方法名上，保留字在那裡合法。

- 不合法時走既有契約回報：`generate()` 回傳 `{ code: null, errors: [...] }`，不會產出無法剖析或可注入的程式碼。**產碼後一律先檢查 `errors` 是否為空**。

---

## 5. 應用外殼（多頁 App 用這個，取代 react-router / redux）

生成/重製的 SPA 跑在 [templates/spa/frontend/core](templates/spa/frontend/core) 上：

- **`BasePage`**：頁面基底。覆寫 `template()` 回傳 HTML 字串、`events()` 回傳事件委派表 `{ 'click .btn': 'onClick' }`、生命週期 `onInit()/onMounted()/onDestroy()`。`this.data` 是 reactive Proxy（改值自動重繪）。內建 `esc()/escAttr()`、`navigate()`、`showMessage()`、`confirm()`。

- **`Router`**：hash/history 模式、`:param` 動態路由、`beforeEach/afterEach` 守衛。取代 react-router。

- **`Store`**：`get/set/update/subscribe`、dot-notation、可選 localStorage 持久化。取代 redux/zustand。

一鍵產全端 CRUD（前端頁 + C# 後端 Model/Service/API + 自動更新 routes）：

```bash
node templates/spa/scripts/spa-cli.js feature Article --fields "Title:string,Content:text,IsPublic:bool"
```

---

## 6. React → 本庫 對照 playbook

重製時逐一把 React 概念翻譯過來：

| React 生態 | 本庫替代 |
|---|---|
| JSX / function component | `class` + `template()` 字串 或 手動 `new`+`mount` |
| `useState` / props | 元件 `options` + `getValue/setValue`；跨頁共享用 `Store` |
| `useEffect` / 生命週期 | `BasePage.onInit/onMounted/onDestroy` |
| react-router | `core/Router` |
| redux / zustand / context | `core/Store` |
| axios / react-query | 原生 `fetch` + `Store`（或 spa 範本的 `ApiService`） |
| MUI / AntD 表單 | `form/*`（TextInput, Dropdown, DatePicker...）+ `FormField` 包裝 |
| MUI DataGrid / AntD Table | `layout/DataTable` |
| Recharts / ECharts / Chart.js | `viz/*`（Bar/Line/Pie/Sankey/Org...） |
| Leaflet / Google Map React | `viz/LeafletMap` / `CanvasMap` / `MapEditor` |
| TGOS 地圖截圖標記(GIS 標註) | `viz/TGOSMapEditor`(臺灣通用電子地圖;OSM 版為 `OSMMapEditor`,兩者僅地圖來源不同,政網可用 `tileLayers` 指向後端 TGOS 代理) |
| react-jvectormap(區域著色地圖) | `data/RegionMap`(內建台灣地圖,Canvas/Path2D) |
| 民國曆日期(react-datepicker + 民國轉換) | `form/DatePicker` 用 **`format:'taiwan'`**(`useROC` 是舊參數) |
| FontAwesome / MUI icons | `common/Icon`(內建 104 個圖示,可 `Icon.register()` 擴充;已收斂為 Canvas/Path2D,無 SVG) |
| antd Steps / react-stepzilla | `layout/Stepper` |
| react-sparklines | `viz/Sparkline` |
| react-quill / Draft.js | `editor/WebTextEditor` |
| Ant Modal / Drawer / Tabs | `layout/PanelManager`（Modal/Drawer/Toast...）、`TabContainer` |
| react-i18next | `Locale`（`Locale.t(key)`、`Locale.setLang('en')`） |
| Formik / RHF 驗證 | 元件 `validation` + `setError/clearError`，或動態渲染的 field `validation` |

**流程建議**：
1. 盤點 React 專案的畫面與其第三方元件清單。
2. 每個第三方元件 → 查 §3 / catalog 找對應。**找得到就用**。
3. 找不到對應 → 走 §8 **新增到本庫**（不要引第三方）。
4. CRUD/表單類頁面優先用生成器（方式 B/C）；自訂視覺頁面用手動組合（方式 A）。
5. 用 §9 檢查表逐頁驗收。

---

## 7. 進階：直接操作狀態機（少數情況才需要）

每個元件內部用 [component-state.js](packages/javascript/browser/ui_components/utils/component-state.js) 的不可變狀態機。`snapshot()` 取當前狀態深拷貝，`send(event, payload)` 觸發轉移。一般用 §2 的高階方法即可；只有做自訂衍生元件時才會直接碰 `createComponentState(initialState, transitions)`。

---

## 8. 新增缺漏元件到本庫（**核心任務**，照步驟做）

### 8.1 元件實作契約

在 `ui_components/<category>/<Name>/` 建立：

- **`<Name>.js`**：`export class <Name> { constructor(options={}){...} mount(c){...return this} destroy(){...} }`。

- 具值元件請實作 `getValue/setValue/setDisabled/clear`（＋表單類的 `setError(msg, { display })/clearError`，直接委派 `utils/field-error.js` 的 `setFieldError` / `clearFieldError` 即可）。

- 內部狀態建議走 `createComponentState`（與既有元件一致）。

- 樣式只用 `var(--cl-*)`；輸出用 `escapeHtml`/`raw`（`import ... from '../../utils/security.js'`）。

- 文案走 i18n：`import Locale from '../../i18n/index.js'`。

- **`index.js`**：`export { <Name>, default } from './<Name>.js';`。其他元件要用它時一律從這個 `index.js` 匯入，不可直接匯入 `<Name>.js`（`validate-ui-library` 會擋）。

- **`locale.js`**（新元件建議）：在元件資料夾內以 `Locale.register('zh-TW', '<namespace>', {...})`、`Locale.register('en', '<namespace>', {...})` 自行註冊字串，`<Name>.js` 以 `import './locale.js';` 載入。修改既有元件時沿用它原本在 `i18n/locales/*.js` 的命名空間。

- **`component.manifest.json`**：機器可讀 metadata（見 8.2），由 `build-metadata.mjs` 產生。

### 8.2 manifest.json 必填格式

由 [manifest-schema.js](packages/javascript/browser/ui_components/metadata/manifest-schema.js) 驗證，欄位與合法值固定：

```jsonc
{
  "schema_version": 1,
  "component_id": "form.my_widget",           // "<category>.<snake_case>"
  "registry_name": "MyWidget",                // = class 名 = ComponentFactory 註冊名
  "display_name": "MyWidget",
  "category": "form",                          // common|form|input|layout|sections|social|editor|data|viz|utils|analytics
  "kind": "atomic",                            // atomic|composite|container|visualizer|service_bridge
  "source_path": "ui_components/form/MyWidget/MyWidget.js",
  "docs_path": "",                             // 有 README 就填，沒有留空字串
  "maturity": "stable",                        // stable|beta|legacy
  "generator": {
    "usable": true,                            // 生成器能否用它
    "usage_mode": "field_direct",              // field_direct|definition_explicit|runtime_only|manual_only
    "supported_field_types": ["text"],         // field_direct 必須非空
    "supported_page_types": ["form","detail","list"],
    "definition_runtime": true
  },
  "composition": { "role": "input", "requires_form_field_wrapper": true, "manual_only": false },
  "binding": {
    "value_io": true,
    "listener_events": ["change","blur"],
    "target_actions": ["clear","setValue","setReadonly","setRequired"]  // 必須是 TriggerEngine 支援的動作
  },
  "styling": { "theme_token_only": true, "style_knobs": ["size","width","disabled"] }
}
```

> 若只是純手動組合的展示/動作元件（如按鈕、卡片），設 `generator.usable=false`、`usage_mode="manual_only"`、`supported_field_types=[]`。

> manifest 由 `build-metadata.mjs` 依元件原始碼推導後覆寫，手動修改會在下次重建時消失。推導結果不對時，改 [metadata/renderer.js](packages/javascript/browser/ui_components/metadata/renderer.js) 的 `KIND_OVERRIDES`、`ROLE_OVERRIDES` 或 `BETA_COMPONENTS`。監聽事件是從原始碼中的 `onChange`、`onClick` 等字樣推得，內部函式請避開這些名稱，以免誤列事件。

### 8.3 註冊與收尾（缺一不可）

1. 在該 category 的 `index.js` 加 `export`。

2. 若要能被字串名/生成器使用，在 [ComponentFactory.js](packages/javascript/browser/ui_components/binding/ComponentFactory.js) 的 `registry` 加入 `'MyWidget': MyWidget`。

3. 若要被生成器當 field type 用，把 field type → 元件映射補進 [PageDefinition.js](packages/javascript/browser/page-generator/PageDefinition.js) 的 `ComponentMapping` 與 [FieldResolver.js](packages/javascript/browser/page-generator/FieldResolver.js)；靜態產碼還要在 [PageGenerator.js](packages/javascript/browser/page-generator/PageGenerator.js) 的 `ComponentPaths` 登記 import 路徑（缺了會回報 `Component X is not available in the custom component library`）。

4. **重建 catalog**：
   ```bash
   node packages/javascript/browser/ui_components/metadata/build-metadata.mjs
   ```
   CI/驗證用 `--check`（唯讀：校驗每個 registry 元件都有合法 manifest，且 manifest.registry_name 存在於 ComponentFactory；有 manifest 卻沒註冊的元件會讓檢查失敗）。先完成第 2 步註冊，再執行不帶 `--check` 的重建。

   Metadata 的 `value_io` 與 `target_actions` 只會依元件類別本身公開的方法推導；呼叫子元件的同名方法不算公開能力。宣告 `clear`、`reload`、`setValue` 或 `reloadOptions` 時，manifest 驗證會要求對應公開方法確實存在。

### 8.4 不寫 JavaScript 的 JSON 客製元件

若需求是調整既有元件 options 或組合既有元件，不必新增一套 JS 元件。使用 [CUSTOM-COMPONENTS.md](CUSTOM-COMPONENTS.md) 的純 JSON 定義：

1. 開啟 [Theme Studio](tools/theme-studio/) 的「元件組合」頁籤，組裝、預覽並匯出 JSON。舊的 [Custom Component Studio](tools/custom-component-studio/) URL 保留為相容入口，會導向同一頁籤。

2. 將 JSON 放進 `packages/javascript/browser/custom_components/definitions/`。

3. 執行 `npm run custom-components:build` 產生 deterministic `registry.json`。

4. 執行 `npm run custom-components:check` 與 `npm run test:custom-components`。

5. Runtime 以 `CustomComponentRegistry.loadFolder()` 載入；dynamic form 可直接傳 `customComponents: { folder }`。

JSON 客製元件分為 `atomic`、`composite`、`template`，由組合樹自動推導；不得靠手填 `kind` 規避深度規則。客製 JSON 禁止函式、raw HTML、任意 style/import 與 prototype-sensitive key。

### 8.5 Studio 自舉規則

Studio 頁面不得複製或手刻另一套工具 UI。唯一權威定義是 `tools/theme-studio/studio.page.json`，由 `DynamicPageRenderer({ mode: 'tool' })` 交給 `DynamicToolRenderer` 建立。定義中的 `component` 必須由 `ComponentFactory` 解析，事件只能引用 controller 提供的可信 command ID；JSON 不得承載函式或 raw HTML。

若 Studio 需要的互動能力不足，先補正式元件公開 API，再由 state binding 使用。例如 action `List`、父節點可選的 `TreeList`、穩定 file input 與不遞迴觸發的 `NumberInput.setValue()` 都屬這類自舉需求。驗收至少執行 `npm run test:studio:self-host`、`npm run test:studio:browser`，並確認同一 renderer、DOM identity、control provenance、JSON round-trip、CSP 與 SVG hard-zero。

---

## 9. 每頁驗收檢查表

- [ ] 沒有任何第三方 UI/圖表/地圖/日期/富文本 npm import（`ui_components/vendor/` 的 Leaflet 1.9.4、html2canvas 除外；兩者本地優先，缺檔才退 CDN）

- [ ] 所有顏色/尺寸走 `var(--cl-*)`，無寫死色碼；`[data-theme="dark"]` 下正常

- [ ] 所有動態內容經 `escapeHtml`/`esc()`；原始 HTML 皆顯式呼叫 `raw()`，沒有任何地方拿 `{ __html }` 物件字面量當 opt-in

- [ ] 元件都有 `mount`/`destroy`，換頁時正確 `destroy` 無殘留 DOM/監聽；對話框用 `ModalPanel.confirm/alert/prompt`（自動銷毀）或自行管理 `new ModalPanel` 的生命週期

- [ ] 文案走 `Locale.t()`，切語言可更新

- [ ] 新增的元件：有 `index.js` export + manifest + ComponentFactory 註冊 + `build-metadata.mjs --check` 通過

- [ ] 路由用 `Router`、共享狀態用 `Store`

---

## 10. 關鍵檔案索引

| 用途 | 路徑 |
|---|---|
| 設計系統(設計說明) | [ui_components/DESIGN-SYSTEM.md](packages/javascript/browser/ui_components/DESIGN-SYSTEM.html) |
| 主題/客製(使用說明) | [ui_components/THEME-USAGE.md](packages/javascript/browser/ui_components/THEME-USAGE.html) |
| 元件客製工作台（樣式客製 + 元件組合） | [tools/theme-studio/](tools/theme-studio/) |
| 元件組合相容入口 | [tools/custom-component-studio/](tools/custom-component-studio/) |
| 客製元件完整契約 | [CUSTOM-COMPONENTS.md](CUSTOM-COMPONENTS.md) |
| 客製 JSON/runtime/registry | [custom_components/](packages/javascript/browser/custom_components/) |
| Schema→表單/API/資料表工作台 | [tools/form-application-studio/](tools/form-application-studio/) |
| 表單應用定義與生成器 | [form-application/](packages/javascript/browser/form-application/) |
| 元件總入口 | [ui_components/index.js](packages/javascript/browser/ui_components/index.js) |
| 元件權威清單 | [metadata/component-catalog.json](packages/javascript/browser/ui_components/metadata/component-catalog.json) |
| 字串名工廠 | [binding/ComponentFactory.js](packages/javascript/browser/ui_components/binding/ComponentFactory.js) |
| 字串名工廠(延遲載入,工具頁預設) | [binding/LazyComponentFactory.js](packages/javascript/browser/ui_components/binding/LazyComponentFactory.js) |
| 狀態機 | [utils/component-state.js](packages/javascript/browser/ui_components/utils/component-state.js) |
| 安全工具 | [utils/security.js](packages/javascript/browser/ui_components/utils/security.js) |
| i18n | [i18n/index.js](packages/javascript/browser/ui_components/i18n/index.js) |
| manifest 規則 | [metadata/manifest-schema.js](packages/javascript/browser/ui_components/metadata/manifest-schema.js) |
| catalog 重建 | [metadata/build-metadata.mjs](packages/javascript/browser/ui_components/metadata/build-metadata.mjs) |
| 生成器入口 | [page-generator/index.js](packages/javascript/browser/page-generator/index.js) |
| PageDefinition schema | [page-generator/PageDefinition.js](packages/javascript/browser/page-generator/PageDefinition.js) |
| 動態渲染 | [page-generator/DynamicPageRenderer.js](packages/javascript/browser/page-generator/DynamicPageRenderer.js) |
| App 外殼 | [templates/spa/frontend/core](templates/spa/frontend/core) |
| CLI | [templates/spa/scripts/spa-cli.js](templates/spa/scripts/spa-cli.js) · [tools/page-gen.js](tools/page-gen.js) |


---

## 11. Schema → 表單／API／資料表

[Form Application Studio](tools/form-application-studio/) 接受資料表 schema，先產生可編輯的欄位清單與 12 欄 `FormDesigner` 畫布，再輸出設計 JSON、前端 `PageDefinition`、.NET 10 Minimal API／BaseOrm 程式碼、建表與 rollback SQL。工具頁本身由 [`studio.page.json`](tools/form-application-studio/studio.page.json) 經 `DynamicPageRenderer({ mode: 'tool' })` 產生，`FormDesigner` 也來自正式元件庫，作為自舉驗證。

- 左側欄位可改欄位名、顯示名、圖示／輸入元件，也可新增、刪除欄位。

- 欄位可拖到右側畫布；畫布上的元件可拖曳、以滑鼠或鍵盤調整位置與長寬。

- 未提供連線字串時，目標固定為本地 SQLite `data/<application_id>.db`。

- 有連線字串時，須明確選擇 provider；密碼只留在 Studio controller 記憶體，預設不進 design JSON 或下載 bundle。只有明確勾選時才輸出至 `backend/appsettings.Development.json`。

- Studio 與 CLI 都只生成／預覽，不會連線或寫入資料庫。套用生成的 SQL 前，仍須依資料表、欄位、來源、寫入規則、例外處理及 rollback 計畫另行確認。

CLI 範例：

```bash
node tools/form-application-studio/generate.mjs --schema tools/form-application-studio/sample-schema.json --output ./out/form-app
```

若使用外部資料庫，連線字串必須經環境變數傳入；參數與產物契約見 [工具 README](tools/form-application-studio/README.md)。驗收執行 `npm run test:form-designer:all`。
