# Bricks4Agent 第三方授權通知 / Third-party notices

Bricks4Agent 自有程式碼採 [MIT 授權](LICENSE)。下列程式、圖示及資料保留各自的授權。散布完整原始碼時，請一併保留 `LICENSE`、本文件、`licenses/` 及各檔案內的著作權聲明。只打包部分元件時，請隨成品保留所含材料的授權原文和必要聲明。

The [MIT license](LICENSE) covers Bricks4Agent's original software. The code, icons and data listed below retain their respective licenses. Keep `LICENSE`, this file, `licenses/` and all in-file copyright notices with a full source copy. A smaller bundle should carry the licenses and applicable notices for the materials actually included.

## 隨附於瀏覽器元件庫的材料 / Bundled browser materials

Paths below are relative to [ui_components](packages/javascript/browser/ui_components/).

### Google Material Design Icons

[Google Material Design Icons](https://github.com/google/material-design-icons) · [Apache License 2.0](licenses/Apache-2.0.txt)

`common/Icon/Icon.js`、`common/NotificationCenter/NotificationCenter.js` 取用部分 Google Material Design 圖示路徑，改編為以 Canvas Path2D 繪製的圖示。色票也參考 Material Design。散布時請附 Apache 2.0 授權原文、保留適用的歸屬聲明並標明修改。

The two files above adapt selected Google Material Design icon paths for Canvas Path2D. The color palette also references Material Design. Supply the Apache 2.0 license, retain applicable attributions and identify changes when redistributing these materials.

### Leaflet 1.9.4

[Leaflet v1.9.4](https://github.com/Leaflet/Leaflet/tree/v1.9.4) · [BSD-2-Clause](licenses/Leaflet-BSD-2-Clause.txt)

Copyright (c) 2010–2023 Volodymyr Agafonkin. Copyright (c) 2010–2011 CloudMade. All rights reserved.

`vendor/leaflet/` 包含 JavaScript、CSS 及五張圖層與標記 PNG。授權檔使用 Volodymyr，發行程式的標頭使用 Vladimir。已保留兩處原文。

The directory includes JavaScript, CSS and five layer and marker PNGs. The license uses Volodymyr and the distribution header uses Vladimir. Both original notices are retained.

### html2canvas 1.4.1

[html2canvas v1.4.1](https://github.com/niklasvh/html2canvas/tree/v1.4.1) · [MIT](licenses/html2canvas-MIT.txt)

Copyright (c) 2022 Niklas von Hertzen <https://hertzen.com>

`vendor/html2canvas/html2canvas.min.js` 的 2022 年標頭與上游授權檔的 2012 年聲明皆已保留。依發行檔及[相應版本的依賴鎖檔](https://github.com/niklasvh/html2canvas/blob/v1.4.1/package-lock.json)補列內含程式與文字分段資料的聲明。

The 2022 distribution header and the 2012 notice in the upstream license are both preserved. The following notices cover code bundled in the minified file and the Unicode data used for text segmentation, based on the distribution and its [release lockfile](https://github.com/niklasvh/html2canvas/blob/v1.4.1/package-lock.json).

| 套件 / Package | 作者 / Author | 原文 / License text |
| --- | --- | --- |
| [css-line-break 2.1.0](https://www.npmjs.com/package/css-line-break/v/2.1.0) | Niklas von Hertzen | [MIT](licenses/css-line-break-LICENSE.txt) |
| [text-segmentation 1.0.3](https://www.npmjs.com/package/text-segmentation/v/1.0.3) | Niklas von Hertzen | [MIT](licenses/text-segmentation-LICENSE.txt) |
| [utrie 1.0.2](https://www.npmjs.com/package/utrie/v/1.0.2) | Niklas von Hertzen | [MIT](licenses/utrie-LICENSE.txt) |
| [base64-arraybuffer 1.0.2](https://www.npmjs.com/package/base64-arraybuffer/v/1.0.2) | Niklas von Hertzen | [MIT](licenses/base64-arraybuffer-LICENSE.txt) |
| [tslib 2.3.0](https://www.npmjs.com/package/tslib/v/2.3.0) | Microsoft Corporation | [0BSD](licenses/tslib-LICENSE.txt) · [Copyright notice](licenses/tslib-CopyrightNotice.txt) |
| [Unicode data](https://www.unicode.org/license.txt) | Unicode, Inc. | [Unicode License V3](licenses/Unicode-3.0.txt) |

### 臺灣行政區與警察機關位置圖 / Taiwan administrative and police office maps

本節適用於本版重新繪製的 52 張 PNG 及其同名副本。下列路徑相對於 `packages/javascript/browser/ui_components/`。

This section covers the 52 maps redrawn for this release and their matching copies. Paths are relative to `packages/javascript/browser/ui_components/`.

| 內容 / Content | 圖庫 / Gallery | 互動元件 / RegionMap |
| --- | --- | --- |
| 行政區 / Administrative divisions | `refresource/City/` | `data/RegionMap/maps/legacy/city/` |
| 警察機關 / Police offices | `refresource/Jurisdiction/` | `data/RegionMap/maps/legacy/jurisdiction/` |

全部地圖都使用第一項資料。只有警察機關分圖另使用第二項資料。`Taiwan.png` 和 `全臺灣.png` 是相同的全臺行政區總圖。

All maps use the first dataset. Only the local police maps also use the second. Both `Taiwan.png` and `全臺灣.png` show the same nationwide administrative overview.

#### 顯名聲明

1. 內政部國土測繪中心 2025 [鄉鎮市區界線(TWD97經緯度)](https://data.gov.tw/dataset/7441) `TOWN_MOI_1140318`
2. 內政部警政署 2026 [各縣(市)警察(分)局暨所屬分駐(派出)所地址資料](https://data.gov.tw/dataset/5958) `PoliceAddress1_1151204`

此開放資料依政府資料開放授權條款 (Open Government Data License) 進行公眾釋出，使用者於遵守本條款各項規定之前提下，得利用之。

政府資料開放授權條款：<https://data.gov.tw/license> · [第 1 版中文全文](licenses/OGDL-1.0-zh-TW.txt)

Bricks4Agent 將行政區界線自行投影、簡化、分幅繪製，並依警政署的辦公位置資料標註警察機關。圖中的行政區界線和機關位置僅供示意，無法據以判定精確警政轄界。資料提供機關未對本作品表示推薦或認可。

遵守授權條款即可商業利用。使用或散布個別地圖、整套地圖或其衍生作品時，請一併清楚保留適用的顯名聲明與授權網址。本節不溯及先前版本的舊圖，亦未授予其使用權。

#### Attribution

1. National Land Surveying and Mapping Center, Ministry of the Interior, 2025 [Township boundary (TWD97 latitude and longitude)](https://data.gov.tw/en/datasets/7441) `TOWN_MOI_1140318`
2. National Police Agency, Ministry of the Interior, 2026 [Police (branch) bureau and its resident (outpost) address information for each county (city).](https://data.gov.tw/en/datasets/5958) `PoliceAddress1_1151204`

The Open Data is made available to the public under the Open Government Data License, User can make use of it when complying to the condition and obligation of its terms.

Open Government Data License: <https://data.gov.tw/license> · [Full English text, version 1.0](licenses/OGDL-1.0-en.txt)

Bricks4Agent projected, simplified and rendered the administrative boundaries in separate map panels and labeled police offices using the agency's location data. The boundaries and office locations are illustrative. They do not establish precise police jurisdiction boundaries. The data providers do not endorse these maps.

Commercial use is permitted under the license terms. Keep the applicable attribution and license URL clearly visible when using or redistributing individual maps, the full set or derivative works. This notice grants no rights to the former artwork in earlier releases.

## 外部服務與其他資源 / External services and other materials

- `LeafletMap` 和 `OSMMapEditor` 可連線至國土測繪中心、OpenStreetMap、HOT 與 CARTO 等圖磚服務。使用地圖或輸出截圖時，須遵循各供應者的使用條件並保留來源。參閱 [OpenStreetMap 著作權](https://www.openstreetmap.org/copyright)與[圖磚使用政策](https://operations.osmfoundation.org/policies/tiles/)。選用的 CDN 備援版本與前述 Leaflet、html2canvas 相同。
- Map tiles served by NLSC, OpenStreetMap, HOT and CARTO remain subject to the provider's terms. Preserve required attribution when displaying or exporting maps. See [OSM copyright](https://www.openstreetmap.org/copyright) and the [tile usage policy](https://operations.osmfoundation.org/policies/tiles/). Optional CDN fallbacks use the same Leaflet and html2canvas versions listed above.
- 部分展示頁會連線載入 [Font Awesome Free 6.4.0](https://fontawesome.com/license/free)（圖示 CC BY 4.0、字型 SIL OFL 1.1、程式 MIT）。代理服務的管理頁另引用 [Vue 3.5.13](https://www.npmjs.com/package/vue/v/3.5.13)、[Element Plus 2.9.1](https://www.npmjs.com/package/element-plus/v/2.9.1) 與 [Element Plus Icons 2.3.1](https://www.npmjs.com/package/@element-plus/icons-vue/v/2.3.1)（MIT）。這些連線資源未內嵌於元件庫。
- Some demos reference Font Awesome Free 6.4.0 over a CDN (icons CC BY 4.0, fonts SIL OFL 1.1, code MIT). The broker dashboard references Vue 3.5.13, Element Plus 2.9.1 and Element Plus Icons 2.3.1 (MIT). These external resources are not embedded in the UI library.
- 文件截圖內的第三方素材、商標和外部地圖資料仍適用各自的授權條件。
- Third-party content in screenshots, trademarks and external maps retain their own terms.
- 透過 npm、NuGet 或容器建置另行取得的相依項目，請依實際部署的版本與授權處理。執行 `npm run audit:licenses` 可離線核對本庫的隨附檔案和授權文件。
- Dependencies installed separately by npm, NuGet or container builds retain the terms of the deployed versions. Run `npm run audit:licenses` to verify bundled files and license texts offline.
