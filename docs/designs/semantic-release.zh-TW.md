# C4｜Broker 確定性發布與部署

狀態：工作區實作與隔離測試，**未上線，不可直接用於全量交付**。這是 Broker 對生成成果的最後一道發布檢查，不是替代程式庫自身的建置、簽署、CI 或既有的部署授權。

## 工作流

參考 n8n 的 [Compare Datasets](https://docs.n8n.io/integrations/builtin/core-nodes/n8n-nodes-base.comparedatasets/)、[Switch](https://docs.n8n.io/integrations/builtin/core-nodes/n8n-nodes-base.switch/) 及 [Stop And Error](https://docs.n8n.io/integrations/builtin/core-nodes/n8n-nodes-base.stopanderror/) 的分流方式。工作流是 Broker 內的固定版本規則，沒有引入 n8n、動態運算式、外部裁判或視覺化流程編輯器。

```text
已確認的需求快照 -> request  -> A: 需求樹   ┐
候選檔案與雜湊   -> artifact -> B: 成品樹   ┴─> compare -> switch
  same                  -> 圖片與短片另驗同名欄位門檻 -> 稽核寫入成功 -> 交付 / 部署
  only_request          -> missing_requirement    -> stop
  different             -> value_mismatch         -> stop
  only_artifact         -> unexpected_capability  -> stop
  unresolved            -> contract_required      -> stop
  不可讀 / 雜湊變更 / 稽核失敗 / 未知分支          -> stop
```

1. [需求編譯](../../packages/csharp/broker/Services/ReleaseRequirements.cs)：使用原始要求和已確認的補充，不以生成者的完成摘要、成品描述或信心分數替代。Governed 執行在派工前保存需求文字，交付時依固定語法編譯。版本升級前必須先排空舊任務或提供版本遷移。
2. [成品取證](../../packages/csharp/broker/Services/ReleaseEvidenceReader.cs)：獨立讀取候選檔案。核對 SHA-256、ZIP 項目與展開上限、實際定義、入口及已審查範本；不執行產物內程式碼。既有 ingest 與權限檢查仍然有效。
3. [比對及分流](../../packages/csharp/broker/Services/SemanticReleaseGate.cs)：以完整父子路徑建立索引，型別、值與數量不以近似字詞代替。欄位及頁面以名稱定位，順序不影響結果；文件以行序定位。僅忽略指定的描述性屬性，如未指定的顯示標籤，不忽略額外欄位或動作。重複鍵拒絕。多項差異同時存在時保留各分支計數。
4. 記錄 `SEMANTIC_RELEASE_CHECK`：含版本、節點順序、原因碼、需求與產物摘要、各分支計數及最多 32 筆差異摘要，不含原始內容。僅 `matched` 且稽核成功才可進入發布。再由原有的權限及交付服務決定是否執行。通過檢核本身不是交付收據。

## 可重播範例

已確認需求：`表單 Orders：total(數字)；清單 Members：status(文字)`。英文字典等價寫法為 `form Orders:total(number);list Members:status(text)`。這是驗收契約語法，不是額外註冊的 LINE 指令。

| 驗收鍵 | A 要求 | B 實際 | 分流 |
| --- | --- | --- | --- |
| `/page:Orders/type` | form | form | same |
| `/page:Orders/field:total/type` | number | text | different |
| `/page:Members/field:status` | status | 無 | only_request |
| `/page:Orders/field:status` | 無 | status | only_artifact |

即使兩個頁面的關鍵字總數完全相同，欄位移到別頁也會停止交付。規則只證明列出的結構，不推論資料能儲存、頁面能正確操作或網路連線可用。

## 圖片與短片：release-v2

1. [提案 Worker](../../packages/csharp/workers/media-proposal-worker/README.md) 只處理 `media.propose`。缺可見欄位就追問，使用者核對主體、場景，影片另有動作與秒數。只有本人在最新卡片點確認派工，才能建立 LINE 的生成工作。生成提示與驗收樹使用同一份不可變提案，原始簡述不作驗收。舊卡、重送、取消或過期不能再次派工。
2. [生成端](../../packages/csharp/workers/media-worker/README.md) 完成後，獨立本機視覺模型看實際圖像或影片抽幀，不提供使用者要求。它只填[三個觀察欄位](fixed-replies.zh-TW.md)，不能給分或准駁。Broker 檢查工作代號、原檔 SHA-256、模型識別及抽幀數，再用同一份暫存原檔轉檔。缺少或無法綁定描述回 `review_required`，缺確認版回 `proposal_required`。
3. 核對最終 JPEG 或 MP4、影片的 ffprobe 片長（毫秒，與要求精確相等）。不補秒或截短來達標。解析度只列入資訊，不以 384 × 256 作發布門檻。發布前的檔案放在暫存目錄，拒絕時不登錄、不簽發連結。
4. [media-slots-v1](../../packages/csharp/broker/Services/MediaSimilarity.cs) 採同名欄位逐一計算。以 NFKC、大小寫、固定同義詞表及停用詞正規化，不在詞表的漢字片段取相鄰雙字，英數以詞為單位。每欄分數為 **同極性命中的不同要求詞數 × 100 ÷ 該欄不同要求詞數**，取整數下限；重複詞不加分、額外背景不扣分。每一適用欄均須達 `LineMedia:MinimumSimilarityPercent`（整數 1 至 100，初始 80，尚未用正式樣本校準）。80% 在門檻 80 可過，在 81 不過。未辨識為零；空要求、明確的正反衝突、規則可識別的顏色衝突或任一欄不足皆停止，不用平均分補過。
5. 查 `SEMANTIC_RELEASE_CHECK.media` 的規則版、門檻、各欄命中與總數、衝突、秒數、幀數、確認版、檢閱者、描述及來源摘要。拒絕原因包括 `content_conflict`、`similarity_below_threshold`、`invalid_threshold`。此事件不存原文；現有任務資料庫仍保存請求與結果，依既有權限管理。相同資料可重算；三幀不保證涵蓋所有事件，斷詞與同義詞表也不具任意自然語言的理解能力。分數不是正確機率。

## 覆蓋與停止條件

| 路徑 | 可驗證 | 未覆蓋 |
| --- | --- | --- |
| 受治理網站 | 固定語法的表單、清單、明細，名稱、欄位型別、頁目錄與入口範本；固定井字遊戲範本 | 一般自然語言、任意遊戲、未列入樹的執行行為 |
| 本機原子任務 | 交付前先驗文字或暫存 ZIP。`逐字：` 可表示逐行文字契約 | 自由撰寫文件、舊版多檔 scaffold、一般網站重建尚無完整契約 |
| LINE 圖片、短片 | 確認版、獨立檢閱、雜湊、格式、影片長度與逐欄相似度 | 非任意語意等價或逐幀保證；未設自動重新生成 |
| VR | 場景幾何計數 | 場景還原度尚無驗收契約，維持停止，不套用短片規則 |
| IIS | 真部署在打包後、解析部署密鑰前驗 ZIP、組件標記、web.config、runtimeconfig 和雜湊。dry-run 僅預覽 | 不證明業務功能或健康檢查已通過，部署授權另計 |

僅在交付或部署決策使用確定性規則。執行模型依 `HighLevelExecutionModelPolicy:TaskTypeAliases` 精確對應至唯一啟用項，否則沿用 Broker 預設。模型仍可由代理或內容生成服務使用，不能決定驗收。管理員手動傳檔、一般問答不屬此產物閘門。

## 驗收與上線條件

```powershell
dotnet test packages/csharp/tests/unit/Unit.Tests.csproj -c Release
dotnet test packages/csharp/tests/integration/Integration.Tests.csproj -c Release
npm run validate:roadmap -- --base HEAD
```

重點測試：[確定性與拒絕條件](../../packages/csharp/tests/unit/Broker/SemanticReleaseGateTests.cs)、[證據讀取](../../packages/csharp/tests/unit/Broker/ReleaseEvidenceReaderTests.cs)、[實際派送前阻擋](../../packages/csharp/tests/unit/Broker/GenerationDeliveryServiceTests.cs)、[停用模型的 Broker 整合](../../packages/csharp/tests/integration/Api/SemanticReleaseIntegrationTests.cs)。最後一項使用真實 DI、SQLite 稽核與 ZIP 測試檔，不代表正式環境已部署。原有訪談及模擬 Worker 的傳輸測試有獨立替身，不可當成此閘門的通過證明。

上線前每條使用中的路徑都要有至少一個通過和拒絕案例。未定義需求必須先取得可驗收契約，或設置與請求、版本和成品雜湊綁定的正式覆核流程。先在隔離環境演練中斷、撤權、失敗回退；驗收不完整時保留現有正式版，不可把預設分支改成放行。
