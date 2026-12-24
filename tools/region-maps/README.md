# 臺灣地圖重繪工具 / Taiwan map builder

[中英文顯名與授權全文 / Attribution and license texts](../../THIRD_PARTY_NOTICES.md) · [圖庫 / Gallery](../../packages/javascript/browser/ui_components/viz/map_icons.html)

這 52 個檔名對應 28 張行政區圖與 24 張警察機關目錄圖，圖庫與 RegionMap 各一套。三個全臺入口共用一張總圖。每張圖都從政府資料重新繪製，使用原有檔名、畫布尺寸、透明背景及互動座標。圖內編號與左右清單相對應，清單留白處供元件顯示數值。

The 52 filenames cover 28 administrative maps and 24 entries in the police directory. Both the gallery and RegionMap receive identical copies. Three national entries share one overview. Each rendering starts with a blank canvas. The index numbers match labels beside the existing interactive counters. No previous PNG is used as input.

## 資料版本 / Pinned sources

| 提供機關 / Provider | 資料 / Dataset | 版本 / Release | 下載 / Archive |
| --- | --- | --- | --- |
| 內政部國土測繪中心 / National Land Surveying and Mapping Center | [鄉鎮市區界線 (TWD97 經緯度) / Township boundaries](https://data.gov.tw/dataset/7441) | `TOWN_MOI_1140318` · 2025 | [TGOS SHP](https://www.tgos.tw/tgos/VirtualDir/Product/3fe61d4a-ca23-4f45-8aca-4a536f40f290/%E9%84%89%28%E9%8E%AE%E3%80%81%E5%B8%82%E3%80%81%E5%8D%80%29%E7%95%8C%E7%B7%9A1140318.zip) |
| 內政部警政署 / National Police Agency | [各縣(市)警察(分)局暨所屬分駐(派出)所地址資料 / Police office locations](https://data.gov.tw/dataset/5958) | `PoliceAddress1_1151204` · 2026 | [TGOS CSV](https://www.tgos.tw/tgos/VirtualDir/Product/9927eb8a-efed-40c0-8bc4-83121ad6834a/1151204.zip) |

兩份資料皆採[政府資料開放授權條款第 1 版](https://data.gov.tw/license)。每張圖片的 `Attribution` 欄位內嵌中英文顯名。重新編碼或打包時請保留來源並另外附上可閱讀的顯名與條款。這些聲明適用於此版重繪圖。

Both datasets are under the [Open Government Data License v1.0](https://data.gov.tw/en/license). Each PNG carries a bilingual `Attribution` iTXt record. Keep visible attribution and the relevant notices with distributed maps, including after conversion or metadata stripping. The project's MIT code license does not replace these terms.

## 判讀範圍 / Reading the maps

- 以 22 個縣市共 368 個行政區的主圖層繪製，轉為 TWD97 二度分帶中央經線 121°。小比例圖省略部分遠離主圖的島礁，離島分圖與都會放大圖使用獨立比例尺。這些是索引示意圖，不適合作為導航、測量或法定界址依據。
- 紅點為警察機關辦公位置，界線為行政區界。依舊版配置顯示 163 個機關。新北中和、林口及臺中大雅分局沒有舊版互動欄位，這一版未另增按鈕。連江圖含警察所及派出所。
- `labels.json` 按指定畫面與陣列順序配對。舊版同一畫面有六組重複代碼，跨畫面也有代碼重用。圖上的順序編號用於查圖，回呼仍回傳舊版代碼。別把它當成唯一政府識別碼。
- The renderer uses the 368 administrative polygons in the main layer, projected to TWD97 TM2 zone 121 (EPSG 3826). Insets use separate scales. Some distant islets outside the local frames are omitted. These are schematic index maps.
- Red points show 163 offices present in the original layouts. Boundaries are administrative. No police precinct boundaries are inferred. Zhonghe, Linkou and Daya have no existing counter positions. The Lienchiang map includes stations.
- Match labels by catalog, view and array order. Six pairs share legacy codes within a view. Callbacks retain those codes for compatibility. Printed index numbers are local to each map.

## 重新繪製 / Rebuild

瀏覽圖片與執行授權稽核都不需要下載圖資或安裝繪圖依賴。本次重建使用 Node.js 24.16、已安裝的 Noto Sans TC，以及兩份壓縮檔。只有建置工具使用 canvas、proj4 和 polylabel。原始資料、字型檔及繪圖套件不會打包進瀏覽器元件。

The reference build uses Node.js 24.16 with Noto Sans TC installed. Extract `TOWN_MOI_1140318.shp`, `TOWN_MOI_1140318.dbf` and `PoliceAddress1_1151204.csv` into one directory. The installer and data downloads are only needed for regeneration. The builder verifies the three SHA-256 digests before reading any features. Check the visual output before replacing distributed files. Font and rasterizer versions can affect the encoded bytes.

From the repository root, substitute your input and preview directories for the examples below.

```sh
npm ci --prefix tools/region-maps --ignore-scripts
node tools/region-maps/build.mjs /path/to/extracted-data /path/to/preview
node tools/region-maps/build.mjs /path/to/extracted-data --publish
npm run audit:licenses
```

`--publish` writes only local PNG files and the checksum inventory. It does not upload anything. For a new government release, review changes to input schema, place names, point coverage, labels, credits, license terms and file hashes before updating the pins.

## 本次驗證 / Release verification

以 `8606dc4` 版為基準，比對 Chrome 桌機 1440×960、Chrome 觸控平板模擬 820×1180 及 Edge 觸控手機模擬 390×844。每種尺寸各核對 51 個配置、575 個按鈕的代碼、位置、命中、點擊與兩個事件回呼。相對原版位移均為 0 px。淺色與深色樣式下各測 575 個計數區，另在斷網時以本機檔案開啟圖庫與顯名聲明。

The three browser layouts matched the pre-redraw geometry at `8606dc4`. All 1,725 click or tap tests passed, including callback values. The offline gallery decoded all 52 images. A second generation on the reference system reproduced the complete checksum inventory. The offline audit checks the ordered layout signature, dimensions, paired copies, image checksums, embedded credits and bundled notices.
