# {{PROJECT_NAME}}

以 **Bricks4Agent** 元件庫 + 頁面生成器建置(零第三方 runtime)。腳手架引用機制=「junction 開發 + 發佈快照」,詳見 [docs/dev-and-publish.md](docs/dev-and-publish.md)。

## 結構

```
{{PROJECT_NAME}}\
├── lib\                 腳手架掛載點(gitignored):開發=junction、發佈=快照
│   ├── ui_components\   元件庫(權威清單 metadata\component-catalog.json)
│   ├── page-generator\  PageDefinition 靜態產碼 + 動態渲染
│   └── custom_components\ JSON 客製元件(definitions + registry)
├── src\frontend\        應用(index.html / app.js / styles\)
├── scripts\             dev-link(junction)/ dev / sync-lib(複本後備)/ publish(快照+封閉驗證)
├── docs\                機制文件
└── dist\                發佈產物(gitignored;publish.mjs 產生)
```

## 快速開始

```powershell
node scripts/dev-link.mjs     # 一次性:lib 轉 junction(建立專案時已自動執行)
node scripts/dev.mjs          # http://127.0.0.1:8123/src/frontend/index.html
node scripts/publish.mjs      # 發佈:dist\(完整快照 + SNAPSHOT.json 憑證 + 封閉性驗證)
# 實驗性裁剪：建立 publish-policy.json，或 node scripts/publish.mjs --policy <檔案>（限制見 docs/dev-and-publish.md）
```

## 提交前檢查

建立專案時已裝好 git pre-commit hook（`.githooks/pre-commit` → `node scripts/b4a-check.mjs --staged`），只看暫存區內容：

- **定義**：`src/frontend/definitions/*.json` 依格式交給 lib 自己的驗證器；tool 定義另查元件是否已註冊、綁定的每段路徑是否出現在載入它的頁面程式、事件命令是否存在；表單欄位型別須為 FieldResolver 認得的型別；頁面載入不存在的定義也擋。
- **不得自製控制項**：`src/frontend/pages/` 內不可 `createElement` 控制項標籤、直接 `new` 元件、寫 `innerHTML`/`insertAdjacentHTML` 或在字串裡寫控制項標籤。
- **不得改 lib**：擋提交 `lib/` 內檔案；連結模式擋 Bricks4Agent 三個庫目錄的未提交修改；複本模式比對同步時的 tree。也擋改動未列在 `scripts/mechanism.json` customized 的機制腳本。

選用設定 `b4a-checks.json`：`{"handmadeControls":{"include":["src/frontend/pages/"]},"protected":["src/frontend/core/Router.js"]}`。手動跑全工作區：`node scripts/b4a-check.mjs`；CI：`node scripts/b4a-check.mjs --base origin/main`。綁定檢查是靜態推測（state 在執行期組出），只抓拼錯字，抓不到「綁到存在但錯的欄位」。

## 規則

1. 只用 `lib\ui_components`,import 一律**相對路徑**(層數=檔案到專案根的深度;禁根絕對 `/lib/`、禁 `../Bricks4Agent/`——publish 驗證器會擋)。

2. 缺元件 → 加到 Bricks4Agent repo(照其 AGENT-UI-GUIDE.md),junction 模式即時生效。

3. 樣式只用 `var(--cl-*)` token;動態字串一律 escapeHtml;無 inline script/style(CSP)。

4. 元件調用入口=Bricks4Agent 的 `AGENT-UI-GUIDE.md`;主題客製=Theme Studio(`tools/theme-studio/`),產出 `theme.custom.css` 放本專案並最後載入。
