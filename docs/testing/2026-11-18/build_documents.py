"""Build the dated test deliverables from retained evidence. Run with python-docx."""
from pathlib import Path
import hashlib, html, json, re, subprocess
from datetime import datetime, timezone
from docx import Document
from docx.shared import Inches, Pt, RGBColor
from docx.oxml import OxmlElement
from docx.oxml.ns import qn
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.enum.table import WD_TABLE_ALIGNMENT, WD_CELL_VERTICAL_ALIGNMENT

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
LOGS = HERE / 'evidence/logs'
SHOTS = HERE / 'evidence/screenshots'

def read(name): return (LOGS / name).read_text(encoding='utf-8-sig', errors='replace')
def shot(prefix): return sorted(SHOTS.glob(prefix + '-*.png'))[-1]
def sha(path): return hashlib.sha256(path.read_bytes()).hexdigest()
def git(*args): return subprocess.check_output(['git', *args], cwd=ROOT).decode('utf-8').strip()
def count(name):
    match = re.search(r'Verified (\d+) passing tests', read(name))
    if not match: raise RuntimeError(f'Missing passing test evidence: {name}')
    return int(match[1])

counts = {key: count(f'{key}-final.log') for key in ['unit', 'integration', 'spa']}
assert '.NET 10 build gate passed: 39/39 projects.' in read('dotnet-build-final.log')
assert '1177 passed' in read('test-final.log')
assert '332 passed, 0 failed' in read('broker-tests-final.log')
assert 'Broker verify passed.' in read('broker-verify-final.log')
BASE = git('rev-parse', '--short', 'HEAD')

def setup(title, subtitle):
    d = Document()
    for border in d.styles.element.xpath('.//w:pBdr'):
        border.getparent().remove(border)
    s = d.sections[0]
    s.page_width, s.page_height = Inches(8.27), Inches(11.69)
    s.top_margin, s.bottom_margin = Inches(.7), Inches(.65)
    s.left_margin, s.right_margin = Inches(.7), Inches(.7)
    for name, size in [('Normal', 10.5), ('Title', 24), ('Subtitle', 11), ('Heading 1', 16), ('Heading 2', 12), ('Caption', 9)]:
        style = d.styles[name]
        style.font.name = 'Microsoft JhengHei'
        style.font.size = Pt(size)
        style.font.color.rgb = RGBColor(0, 0, 0)
        style.element.get_or_add_rPr().rFonts.set(qn('w:eastAsia'), 'Microsoft JhengHei')
        style.paragraph_format.space_after = Pt(7)
        style.paragraph_format.line_spacing = 1.12
    h = s.header.paragraphs[0]
    h.text = 'Bricks4Agent　測試與展示驗證　2026 年 11 月 18 日'
    h.style = d.styles['Caption']
    f = s.footer.paragraphs[0]
    f.alignment = WD_ALIGN_PARAGRAPH.RIGHT
    f.add_run('Bricks4Agent　｜　')
    field = OxmlElement('w:fldSimple'); field.set(qn('w:instr'), 'PAGE'); f._p.append(field)
    d.add_paragraph(title, 'Title')
    d.add_paragraph(subtitle, 'Subtitle')
    return d

def p(d, text): return d.add_paragraph(text)
def h(d, text): return d.add_paragraph(text, 'Heading 1')
def page(d, title): h(d, title).paragraph_format.page_break_before = True
def steps(d, items):
    for i, item in enumerate(items, 1): p(d, f'{i}　{item}')
def code(d, text):
    for line in text.splitlines():
        r = d.add_paragraph().add_run(line)
        r.font.name = 'Consolas'; r.font.size = Pt(8.3)
        r._element.get_or_add_rPr().rFonts.set(qn('w:eastAsia'), 'Microsoft JhengHei')
        r._parent.paragraph_format.space_after = Pt(2)
def table(d, headers, rows, widths):
    t = d.add_table(rows=1, cols=len(headers)); t.alignment = WD_TABLE_ALIGNMENT.CENTER
    t.autofit = False
    for col, width in zip(t.columns, widths): col.width = Inches(width)
    for i, text in enumerate(headers): t.rows[0].cells[i].text = text
    for row in rows:
        cells = t.add_row().cells
        for i, text in enumerate(row): cells[i].text = str(text)
    for ri, row in enumerate(t.rows):
        for ci, cell in enumerate(row.cells):
            cell.width = Inches(widths[ci]); cell.vertical_alignment = WD_CELL_VERTICAL_ALIGNMENT.CENTER
            pr = cell._tc.get_or_add_tcPr()
            margins = OxmlElement('w:tcMar')
            for edge in ('top', 'left', 'bottom', 'right'):
                e = OxmlElement('w:' + edge); e.set(qn('w:w'), '90'); e.set(qn('w:type'), 'dxa'); margins.append(e)
            pr.append(margins)
            borders = OxmlElement('w:tcBorders')
            for edge in ('top', 'left', 'bottom', 'right'):
                e = OxmlElement('w:' + edge); e.set(qn('w:val'), 'single'); e.set(qn('w:sz'), '4'); e.set(qn('w:color'), 'D9D9D9'); borders.append(e)
            pr.append(borders)
            shade = OxmlElement('w:shd'); shade.set(qn('w:fill'), 'DDEAF4' if ri == 0 else ('F5F7F9' if ri % 2 == 0 else 'FFFFFF')); pr.append(shade)
            for para in cell.paragraphs:
                para.paragraph_format.space_after = Pt(2)
                para.paragraph_format.line_spacing = 1.05
                for run in para.runs: run.font.size = Pt(9); run.bold = ri == 0
        keep = OxmlElement('w:cantSplit'); row._tr.get_or_add_trPr().append(keep)
    repeat = OxmlElement('w:tblHeader'); t.rows[0]._tr.get_or_add_trPr().append(repeat)
    d.add_paragraph().paragraph_format.space_after = Pt(2)
    return t
def picture(d, path, caption, width=6.6):
    from PIL import Image
    with Image.open(path) as image:
        width = min(width, 6.6 * image.width / image.height)
    para = d.add_paragraph(); para.alignment = WD_ALIGN_PARAGRAPH.CENTER
    inline = para.add_run().add_picture(str(path), width=Inches(width))
    inline._inline.docPr.set('descr', caption)
    d.add_paragraph(caption, 'Caption')

cases = [
 ('T01', '版本與建置', '.NET 10 全專案、警告視為錯誤', '39/39'),
 ('T02', '後端單元', '政策、密碼相容、atomic 與拒絕邊界', f'{counts["unit"]}/{counts["unit"]}'),
 ('T03', 'HTTP 整合', '身分、session、撤權、訪談、生成及權限', f'{counts["integration"]}/{counts["integration"]}'),
 ('T04', 'SPA 後端', '範本與密碼格式相容', f'{counts["spa"]}/{counts["spa"]}'),
 ('T05', 'Broker 專用驗證', '自訂測試程式與功能驗證', '332/332 與 verify 通過'),
 ('T06', 'JS 元件', 'Vitest 64 檔、元件互動與清理', '1177/1177'),
 ('T07', 'JS 其他', 'UI／自訂元件／生成契約', '70／14／86 全通過'),
 ('T08', 'SPA 畫面', '路由啟動、Canvas 與 CSP', '4/4'),
 ('T09', 'Studio', '樣式、資料來源及元件來源追蹤', '16/16'),
 ('T10', '表單設計器', '拖拉、縮放、欄位映射與產物', '17/17'),
 ('T11', '自訂元件', 'JSON 匯出、動態載入及 destroy', '13/13'),
 ('T12', '元件庫瀏覽器', '公開入口、打包與示範頁', '9 個 demo 通過'),
 ('T13', 'Presale', '查詢、CRUD、角色、本地庫重用', '39 個單元與 3 個瀏覽器腳本通過'),
 ('T14', 'Formal 模式', '重啟持久化、唯讀 403、撤權 401', '通過　Broker 驗證採 mock'),
 ('T15', '靜態守門', 'CSP／SVG、樣式、依賴及 BaseOrm 同步', '通過'),
 ('T16', '測試可信度', '非空 TRX、WDAC 實際生效狀態檢查', '4 個 TRX 回歸與 WDAC guards 通過'),
]

manual = setup('Bricks4Agent 整合測試手冊', '收尾驗收　簡報展示　失敗追蹤與複測程序')
p(manual, '本手冊供開發人員、測試人員與展示者重現本次測試。流程涵蓋元件庫、生成器、Studio、表單應用、Presale 與 Broker；每次失敗均保留證據，修正後以相同案例編號複測。')
h(manual, '測試基準與環境')
table(manual, ['項目', '本次基準'], [
 ('測試日期', '2026 年 11 月 18 日　Asia/Taipei'),
 ('程式版本', f'最新系統手冊來源 3e83d8a1；整合基線 {BASE} 加本次修正，詳 evidence/manifest.json'),
 ('執行環境', 'Windows／PowerShell；Node 24.16.0；.NET SDK 10.0.300、Runtime 10.0.8'),
 ('瀏覽器', 'Microsoft Edge 157.0.4341.60；Playwright；獨立非持久化 context'),
 ('隔離', '後端使用 Testing、暫存 SQLite 與工作目錄；外部模型停用，驗證器採測試替身'),
], [1.2, 5.55])
p(manual, '執行前確認 git status 與目前分支，保存有意義的本機修改。不要以刪除工作目錄、修改正式資料庫或放寬權限來讓測試通過。本次使用者回報停用 Smart App Control 後，本機測試恢復執行。')
code(manual, 'Set-Location D:\\Bricks4Agent\n$env:PATH="$env:USERPROFILE\\.dotnet;$env:PATH"\n$env:DOTNET_ROOT="$env:USERPROFILE\\.dotnet"\ndotnet --info\nnode --version\nnpm ci\nnpm --prefix packages/javascript/browser ci')
p(manual, '依鎖定檔安裝依賴。已完成安裝且版本正確時可略過 npm ci；Playwright 使用系統 Edge，不依賴另一個專案的 node_modules。')

page(manual, '測試案例與驗收範圍')
table(manual, ['編號', '範圍', '驗證重點'], [(a,b,c) for a,b,c,_ in cases], [.55,1.25,4.95])
p(manual, '對照系統手冊：第 3、5、6、9 章對應架構、權限與生成契約；第 10 章對應測試與結果保存；第 11、12 章對應展示操作。NyaChat 分支、真實外部服務與正式部署另列人工驗收，不以本次本機通過替代。')

page(manual, '瀏覽器測試與截圖')
code(manual, '$run="docs/testing/新測試批次/evidence"\n$env:B4A_TEST_EVIDENCE_DIR="$PWD/$run/screenshots"\nnpm run test:spa-template:browser\nnpm run test:studio:browser\nnpm run test:form-designer:browser\nnpm run test:custom-components:browser\nnpm run validate:ui-library:browser')
steps(manual, ['開啟 Studio 與表單設計器，確認頁面完成初始化，沒有 console、HTTP 或 CSP 錯誤。', '拖移 Email 欄位，將 Name 改為 FullName；改變元件類型並縮放備註欄位。確認 field_id 與資料欄位映射保留。', '使用鍵盤替代操作、新增欄位，再生成 PageDefinition、API、C# 與 SQL。', '匯出 JSON，確認選定資料庫 provider 一致且連線字串未出現在匯出內容；destroy 後元件樹清空。'])
picture(manual, shot('form-designer-initial'), 'T10 起始畫面　六個欄位與十二欄畫布　實際測試截圖', 5.8)

page(manual, 'Presale 與 Formal 模式')
code(manual, 'npm run test:presale-studio\nnpm run test:presale-studio:browser\nnpm run test:presale-studio:formal-browser')
steps(manual, ['查詢流程：配置輸入、觸發按鈕與表格，確認查詢結果隨條件變化，保存後仍可重新載入。', '寫入流程：在隔離 SQLite 新增資料、修改內容、刪除資料，並核對角色限制。', '本地庫：保存元件與頁面、重新綁定資料、匯出及匯入庫，確認還原後數量與名稱。', 'Formal：新增資料後重啟服務，資料須保留；切成唯讀角色，新增按鈕停用，直接 POST 仍回 403；撤銷 token 後 API 回 401。'])
p(manual, 'Formal 測試使用確定性 mock Broker 驗證器，並非真實 Broker token 的跨程序串接驗收。不得將此結果描述成正式環境驗收完成。')
picture(manual, shot('presale-formal-readonly'), 'T14 唯讀角色畫面　寫入被禁止　HTTP 403 斷言詳對應日誌與截圖 JSON', 5.7)

page(manual, '後端整合與安全回歸')
code(manual, 'npm run test:dotnet10\n$env:B4A_DOTNET_EVIDENCE_DIR="$PWD/$run/trx"\nnode tools/scripts/run-dotnet-tests.mjs packages/csharp/tests/unit/Unit.Tests.csproj --configuration Release\nnode tools/scripts/run-dotnet-tests.mjs packages/csharp/tests/integration/Integration.Tests.csproj --configuration Release\nnode tools/scripts/run-dotnet-tests.mjs templates/spa/backend.Tests/SpaApi.Template.Tests.csproj --configuration Release')
steps(manual, ['通過條件是 TRX 有實際執行且全部通過，不能只看 dotnet exit code 0。若未探索到測試、結果中止或報告缺失，均判為失敗。', 'HTTP 案例驗證註冊憑證、session 綁定、撤權及競態、worker 簽章、管理權限、Portal、訪談版本與 Governed 生成。', '工具規格清單必須可序列化；未設定的選填 JSON 欄位不得引發 HTTP 500。', '對話 gateway 或模型任一停用時，不得呼叫外部模型。atomic 新 session 採目前 epoch，不可固定 0。', '使用者確認已檢閱 draft 後，僅可記錄同一任務、session、capability、owner 的單一步驟 User 審批；Admin、雙重審批及其他 owner 不可代批。', '產物成功回覆包含專案資料夾與相對入口；失敗回覆不得宣稱成功，任何回覆不得洩漏主機絕對路徑。'])
code(manual, 'dotnet run --project packages/csharp/broker/verify/Broker.Verify.csproj -c Release --no-build\ndotnet run --project packages/csharp/tests/broker-tests/Broker.Tests.csproj -c Release --no-build\nnpm run audit:csp\nnpm run test:audit-csp-hard-zero\nnpm run validate:backend-governance')
p(manual, '測試用資料夾及 .test-output 需清理；使用者要求保留的日誌、TRX 與截圖存入 evidence。不得清除本機原有或尚未確認歸屬的資料。')

page(manual, '失敗與複測紀錄程序')
steps(manual, ['每輪使用不同檔名，例如 T03-r01-fail、T03-r02-fail、T03-r03-pass；不得覆蓋初次失敗。保存完整命令、結束狀態、日誌及版本。', '瀏覽器可開啟時，保存當下畫面與 URL、擷取時間、viewport；啟動前失敗則保存錯誤日誌並註明沒有應用畫面。', '後端測試以日誌與 TRX 為主要證據。日誌呈現頁的截圖必須標為日誌節錄，不得冒稱故障當下的應用截圖。', '修正後先重跑失敗案例，再跑受影響的完整套件。未通過、略過、未執行、依賴替身的測試分別列示。', '報告保留缺陷編號、首次結果、根因、修正檔案、複測輪次及關閉條件。正式展示前再次核對測試基準。'])
h(manual, '展示與人工驗收')
table(manual, ['段落', '展示內容', '人工驗收'], [
 ('2 分鐘', '架構與 JSON 元件契約', '說明 broker 與 worker 邊界'),
 ('4 分鐘', 'Studio 與表單設計生成', '確認畫面可讀、操作與匯出一致'),
 ('4 分鐘', 'Presale 查詢及 CRUD', '展示持久化、唯讀拒絕與重用'),
 ('2 分鐘', '失敗到複測證據', '說明尚未驗收的外部整合'),
], [1,2.8,2.95])
p(manual, '外部驗收待辦：實際模型與 API key 配置、LINE 通知及檔案交付、TDX、Google Drive、Governed 容器跨程序派工、Formal 真實 Broker 身分、NyaChat 與正式部署。由專案負責人依實際展示範圍簽核；本手冊不預填人工驗收通過。')
p(manual, '證據索引：同目錄 evidence/manifest.json 記錄檔案大小、修改時間與 SHA-256；evidence/logs 保存各輪日誌，evidence/screenshots 保存 PNG 與對應 JSON，evidence/trx 保存最後保留的測試報告。')
manual.save(HERE / 'Bricks4Agent-整合測試手冊.docx')

report = setup('Bricks4Agent 整合測試報告', '2026 年 11 月 18 日　本機收尾驗證與缺陷複測')
p(report, '本輪已修正執行障礙與整併缺陷，完成 Windows 本機建置、後端整合、JavaScript 與主要瀏覽器流程驗證。可進入受控展示與人工驗收；正式環境、真實外部服務與跨程序部署尚未列為已驗收。')
p(report, f'基準為 origin/main 的 3e83d8a1 與本地整合 {BASE}，加上本次修正。測試版本與證據雜湊見 manifest.json。本報告未將「建置成功」或「程序回傳 0」視為測試通過。')
table(report, ['測試', '實際結果'], [(b, result) for _, b, _, result in cases], [2.0,4.75])
p(report, '計數來自各套件原始輸出，並非互斥的需求數；不將各類數字相加宣稱總覆蓋率。預期的 401／403／撤權拒絕屬負向案例通過，不列為系統故障。')

page(report, '失敗與修正紀錄')
failures = [
 ('D00', '本機測試載入遭 App Control 阻擋', '曾有 dotnet 回 0 但無有效測試結果。補充政策 OperationResult 0 也不代表實際生效。使用者回報停用 SAC 後重跑恢復；工具新增非空 TRX 與實際政策狀態檢查。', '本機執行恢復；不宣稱 SAC 例外政策有效。'),
 ('D01', 'atomic 產物回覆缺少專案資料夾', 'Broker.Verify 原始斷言失敗。改用既有型別化回覆與路徑遮蔽函式，失敗產物不再宣稱成功。', 'Broker.Verify 通過；新增成功／失敗與命名格式回歸。'),
 ('D02', '工具規格清單回 HTTP 500', 'JsonElement 的 Undefined 選填欄位無法序列化。忽略未設定欄位，保留已指定內容。', '授權、撤權與工具清單整合案例通過。'),
 ('D03', '測試呼叫真實模型並逾時', '選項綁定時機過晚，且 gateway 沒有檢查停用旗標。改為初始化前設定並阻止停用服務的模型呼叫。', '3 個停用組合回歸及訪談案例通過。'),
]
for id_, title, cause, result in failures:
    report.add_paragraph(f'{id_}　{title}', 'Heading 2'); p(report, cause); p(report, '複測結果：' + result)
p(report, 'D00 至 D03 的首次失敗主要發生在後端測試與命令列，當時未擷取應用畫面。報告引用保存的日誌；後補日誌呈現截圖明確標示，沒有重建或冒充當時畫面。')

page(report, '生成流程與測試工具複測')
for id_, title, cause, result in [
 ('D04', 'atomic session 固定使用過期 epoch', '整合測試 253/255，兩個 scaffold 案例失敗。診斷顯示 Token epoch 0 落後系統 1；改由撤權服務提供目前 epoch。', 'epoch 1 與 7 回歸通過，撤權機制保留。'),
 ('D05', 'artifact schema 驗證錯誤層級', '修正 epoch 後出現 Missing required field args。工具規格應驗證 args 本身；新回歸又揭露 code schema 的 $ref 無效。已展開參照並使用驗證器支援的 enum。', '四種 artifact schema 皆通過正向與缺欄位負向測試。'),
 ('D06', '使用者確認未銜接正式審批', '對已確認的單一步驟，以原 owner 經正式審批 API 記錄決定，更新 node、checkpoint、plan，再做完成後驗證；保留 require_approval 政策。', 'LINE／Portal scaffold 完成，正式審批紀錄驗證通過；Admin、雙人、其他 owner 等 7 類限制保留。'),
 ('D07', 'Presale 測試依賴另一個專案路徑', '四支腳本在啟動前 ERR_MODULE_NOT_FOUND。改用本專案 Playwright；新增截圖時另發生 evidencePage 宣告遺漏，修正後再次重跑。兩輪失敗都保留。', '四支瀏覽器腳本通過，包含查詢、寫入、本地庫與 Formal。'),
]:
    report.add_paragraph(f'{id_}　{title}', 'Heading 2'); p(report, cause); p(report, '複測結果：' + result)

page(report, '複測輪次與證據對照')
table(report, ['輪次', '結果', '主要證據'], [
 ('初次本機執行', 'Broker 回覆斷言、整合 500 與逾時', 'D01-broker-initial-failure.log；D02-D03-integration-initial-failure.log'),
 ('D02／D03 第一次複測', '訪談通過、工具清單仍失敗', 'D02-D03-first-retest.log'),
 ('整合第二輪', '253 通過、2 失敗', 'integration-retest-02.log'),
 ('D04 聚焦診斷', 'epoch 失敗，再揭露 schema 錯誤', 'D04-diagnostic-retest.log；D04-epoch-retest.log'),
 ('D04／D06 聚焦複測', 'LINE 與 Portal 2/2 通過', 'D04-confirmation-retest.log'),
 ('新增 schema 回歸', '1068 通過、1 失敗', 'D05-schema-ref-regression-failure.log'),
 ('最後後端回歸', f'{counts["unit"]} 單元、{counts["integration"]} 整合、{counts["spa"]} SPA 通過', 'unit-final.log；integration-final.log；spa-final.log；trx 目錄'),
 ('Presale 初次與首次複測', '外部路徑、截圖宣告錯誤', 'presale-*-initial.log；presale-*-retest.log'),
 ('Presale 最後複測', '四支腳本通過', 'presale-*-retest-02.log；Formal 最終 log'),
], [1.3,2.0,3.45])
p(report, '後端報告使用 TestServer 與暫存 SQLite，並使用測試驗證器。真實網路呼叫已停用。Broker.Verify 的 TDX live test 因未配置而略過，明確不列為通過；Broker.Tests 本輪為其內建測試模式，未使用 --integration 連線正式 Broker。')
p(report, '測試工具新增 B4A_TEST_EVIDENCE_DIR 與 B4A_DOTNET_EVIDENCE_DIR，可在成功及失敗時保留截圖與 TRX；CI 增加三個 .NET 執行測試守門。CI 工作流程已更新，但本報告不宣稱遠端 CI 已執行。')

page(report, '先前失敗的補充追蹤')
report.add_paragraph('H01　JavaScript 依賴未與鎖定檔同步', 'Heading 2')
p(report, '較早整合時的 npm test 結果為 26 失敗、1151 通過。安裝中的 Vitest／jsdom 與鎖定檔不同；依鎖定檔重新安裝後，64 個檔案、1177 項測試全部通過。本輪再次完整執行，結果相同。')
p(report, '原始證據：H01-javascript-dependencies-failure.log。最後複測：test-final.log。')
report.add_paragraph('H02　Node 24 的 JSON 深度假設', 'Heading 2')
p(report, '舊測試假設深層物件一定使 JSON.stringify 失敗，該假設不適用目前 Node。改為驗證深層物件可處理，並以循環參照與 BigInt 驗證無法序列化的分支。validate:agent-governed 最後複測通過。')
p(report, '原始證據：H02-node24-governed-failure.log。最後複測：validate-agent-governed-final.log。')
p(report, '上述為本輪截圖工作開始前已發生的失敗，使用保存日誌追溯；沒有當時畫面。此處保留歷史背景，不將舊失敗混算成最後一輪的失敗數。')

failure_image = SHOTS / 'failure-and-retest-log-evidence.png'
if failure_image.exists():
    page(report, '失敗日誌與複測證據畫面')
    p(report, '以下是保存日誌的呈現頁，擷取於修正後，並非失敗當下的應用畫面。頁面引用真實錯誤訊息及最後測試結果；完整上下文保留於原始 log。')
    picture(report, failure_image, 'D02／D04／D05 與複測結果　原始日誌節錄呈現', 6.55)

for title, prefix, caption, detail in [
 ('Studio 整合畫面', 'studio-result', 'T09　16/16 通過　實際瀏覽器截圖', '驗證官方元件來源、定義 SHA-256、Canvas、零 iframe／SVG，以及 console、HTTP、CSP 與頁面錯誤。右上「匯入失敗」是刻意提供惡意樣式的負向案例預期結果，並非未解決故障。'),
 ('表單設計與生成畫面', 'form-designer-result', 'T10　17/17 通過　操作後實際畫面', '已實際執行拖拉、欄位改名、縮放與鍵盤操作，並驗證產物一致性、連線字串排除及元件清理。'),
 ('Presale 本地庫畫面', 'presale-library-browser-smoke-result', 'T13　保存與重用通過　實際瀏覽器截圖', '驗證元件與頁面保存、元件庫重用、明確重新綁定及生成。另有 CRUD 與查詢腳本的原始截圖和日誌。'),
 ('Formal 唯讀拒絕畫面', 'presale-formal-readonly', 'T14　預期拒絕 403　屬負向案例通過', '新增按鈕停用，直接 POST 也被拒絕。此測試另驗證 SQLite 重啟持久化及 token 撤銷後 401；Broker 身分驗證為 mock。'),
]:
    page(report, title); p(report, detail); image_path = shot(prefix)
    picture(report, image_path, caption, 6.55)
    p(report, '證據檔：' + image_path.name)
    p(report, 'PNG 旁的 JSON 記錄擷取時間、當次 URL、viewport 與斷言結果；檔案 SHA-256 見 manifest.json。')

page(report, '系統手冊比對與未驗收項目')
table(report, ['手冊範圍', '本次結果', '後續驗收'], [
 ('第 3／6／9 章架構與契約', '.NET 10、元件、CSP 與生成契約已驗證', '實際部署拓撲與隔離網路'),
 ('第 5／8 章權限與資料', '憑證、session、撤權、審批與 SQLite 測試通過', '正式資料備份還原與容量'),
 ('第 10 章測試模型', '保存失敗、修正、複測、截圖與日誌', '人工驗收與展示彩排簽核'),
 ('第 11／12 章操作', 'Studio、表單、Presale 與 Formal mock 通過', '實際 LINE、Drive、模型與 Broker token'),
 ('Governed 容器', '本機契約及測試替身案例通過', '真實 broker／worker 跨程序、隔離與交付'),
 ('NyaChat 及其他附件案例', '未執行該分支或獨立專案全套驗收', '依簡報範圍指定版本後另驗'),
], [1.7,2.5,2.55])
p(report, '建議展示範圍：以已驗證的本機 Studio、表單與 Presale 流程作主要展示，並展示本報告的失敗到複測紀錄。外部服務如未完成預演，應明確標示為待驗收功能。')
p(report, '清理狀態：測試腳本自行移除暫存服務與產物；Broker.Verify 新增清空 SQLite 連線池，最後執行已無暫存刪除警告。自動核准審核以 blocked by policy 拒絕清理歷史 .run／TEMP 殘留與本次 .playwright-cli 快照，故保留並忽略其版本追蹤；evidence 則依交付要求保留。')
p(report, '文件製作：Codex 依實際程式、測試日誌及截圖整理。此報告不是人員驗收簽章，也不是安全認證。測試結論限於列出的環境、版本與範圍。')
report.save(HERE / 'Bricks4Agent-整合測試報告.docx')

def extract(name, marker, following=0):
    lines = read(name).splitlines()
    for i, line in enumerate(lines):
        if marker in line: return '\n'.join(lines[i:i+following+1])
    raise RuntimeError(f'Missing log marker {marker}')
snippets = [
    ('D02 工具清單 HTTP 500', 'D02-D03-first-retest.log', extract('D02-D03-first-retest.log', 'Unhandled broker', 2)),
    ('D04 session epoch 錯誤', 'D04-diagnostic-retest.log', extract('D04-diagnostic-retest.log', 'because execution diagnostics:').split('because execution diagnostics:')[-1]),
    ('D05 JSON schema 層級錯誤', 'D04-epoch-retest.log', extract('D04-epoch-retest.log', 'because execution diagnostics:').split('because execution diagnostics:')[-1]),
]
body = ''.join(f'<section><h2>{html.escape(title)}</h2><p>{html.escape(name)}</p><pre>{html.escape(snippet)}</pre></section>' for title, name, snippet in snippets)
summary = '\n'.join(extract(f'{key}-final.log', 'Verified ') for key in ['unit', 'integration', 'spa'])
log_page = f'''<!doctype html><html lang="zh-Hant"><head><meta charset="UTF-8"><title>Bricks4Agent 失敗與複測日誌證據</title><link rel="stylesheet" href="evidence-review.css"></head><body><h1>Bricks4Agent 失敗與複測日誌證據</h1><p>2026-11-18　原始日誌節錄呈現　非故障當下應用畫面</p>{body}<section><h2>最後複測</h2><pre>{html.escape(summary)}</pre></section><p>完整日誌位於 evidence/logs。截圖是證據閱讀輔助，測試判定以原始輸出與 TRX 為準。</p></body></html>'''
(HERE / 'evidence/evidence-review.html').write_text(log_page, encoding='utf-8')
(HERE / 'evidence/evidence-review.css').write_text('body{font-family:"Microsoft JhengHei",sans-serif;margin:30px;max-width:1150px;color:#151515;background:#fff}h1{font-size:28px}h2{font-size:21px;margin-bottom:8px}p{font-size:15px}section{border-top:1px solid #aaa;margin-top:22px;padding-top:8px}pre{font:15px/1.5 Consolas,"Microsoft JhengHei",monospace;white-space:pre-wrap;overflow-wrap:anywhere}', encoding='utf-8')

entries = []
for path in sorted((HERE / 'evidence').rglob('*')):
    if path.is_file() and path.name != 'manifest.json':
        entries.append({'path': path.relative_to(HERE).as_posix(), 'bytes': path.stat().st_size,
                        'modifiedUtc': datetime.fromtimestamp(path.stat().st_mtime, timezone.utc).isoformat(), 'sha256': sha(path)})
manifest = {'generatedUtc': datetime.now(timezone.utc).isoformat(), 'baseCommit': git('rev-parse', 'HEAD'),
            'branch': git('branch', '--show-current'), 'upstreamManualCommit': '3e83d8a1',
            'testCounts': counts, 'evidence': entries}
changed = sorted(set(git('ls-files', '--modified', '--others', '--exclude-standard').splitlines()))
manifest['testedSourceFiles'] = [{'path': path, 'sha256': sha(ROOT / path)} for path in changed
    if (ROOT / path).is_file() and not path.startswith(('docs/', '.playwright-cli/'))]
(HERE / 'evidence/manifest.json').write_text(json.dumps(manifest, ensure_ascii=False, indent=2), encoding='utf-8')
(HERE / 'README.md').write_text('''# Bricks4Agent 整合測試交付

日期：2026-11-18。內容包含首次失敗、修正過程、後續複測與實際瀏覽器截圖。

- [整合測試手冊](Bricks4Agent-整合測試手冊.docx)：環境、命令、案例、重現與展示驗收程序。
- [整合測試報告](Bricks4Agent-整合測試報告.docx)：結果、缺陷追蹤、複測輪次、截圖與未驗收範圍。
- [證據清單](evidence/manifest.json)：完整檔案清單、SHA-256、修改時間與測試計數。
- `evidence/logs`：原始失敗及複測日誌；`evidence/screenshots`：實際 PNG 與擷取資訊；`evidence/trx`：最後保留的 .NET 結果。

各套件計數不相加作為需求覆蓋率。TDX live 未配置而略過；Formal 使用 mock Broker。遠端 CI、真實外部服務與正式部署尚未驗收。

`build_documents.py` 是文件來源，需 python-docx。重建後必須重新以 Word 或 LibreOffice 渲染並檢視每頁。
''', encoding='utf-8')
print(json.dumps({'counts': counts, 'evidenceFiles': len(entries), 'documents': 2}, ensure_ascii=False))
