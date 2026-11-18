# Bricks4Agent 整合測試交付

日期：2026-11-18。內容包含首次失敗、修正過程、後續複測與實際瀏覽器截圖。

- [整合測試手冊](Bricks4Agent-整合測試手冊.docx)：環境、命令、案例、重現與展示驗收程序。
- [整合測試報告](Bricks4Agent-整合測試報告.docx)：結果、缺陷追蹤、複測輪次、截圖與未驗收範圍。
- [證據清單](evidence/manifest.json)：完整檔案清單、SHA-256、修改時間與測試計數。
- `evidence/logs`：原始失敗及複測日誌；`evidence/screenshots`：實際 PNG 與擷取資訊；`evidence/trx`：最後保留的 .NET 結果。

各套件計數不相加作為需求覆蓋率。TDX live 未配置而略過；Formal 使用 mock Broker。遠端 CI、真實外部服務與正式部署尚未驗收。

`build_documents.py` 是文件來源，需 python-docx。重建後必須重新以 Word 或 LibreOffice 渲染並檢視每頁。
