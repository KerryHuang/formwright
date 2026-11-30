# 反向關聯分頁顯示欄位設計

票號：#180 · 狀態：已上線（2026-12-01，本機走查四寬度與深色主題通過） · 2026-11-30

## 起因

記錄明細頁的反向關聯分頁（手冊 §6.3）對所有模組都只列「標題＋修改時間」。pb3 本機走查（2026-11-30）發現：往來對象頁的「送貨地址 · 往來對象」分頁看不到收件人與地址，要逐筆點開；聯絡人、訂單分頁也一樣。[pb3 設計](2026-11-29-pb3-purchase-inventory-design.md) PB3-18 的預期因此改成「只列名稱、點開看內容」，是遷就現況。

票的要求：設計者可以設定反向關聯分頁顯示哪些欄位（例如沿用目標模組的列表欄位設定，或另設），照使用者權限遮罩。

名詞：本文「來源模組」指有參照欄位指向這筆記錄的模組（例如送貨地址）；「目標記錄」指正在看的那筆（例如往來對象「晨曦機械」）。票文的「目標模組的列表欄位」就是本文的來源模組的列表欄位。

## 現況盤點（2026-11-30，main `925e4a5d`）

| 位置 | 現況 |
|---|---|
| `frontend/src/presentation/dynamic/related/RelatedTabs.vue:40-45` | 每列只畫 `r.title \|\| #id` 與 `modifiedTime`，`q-list` 不分寬窄 |
| `RelatedTabs.vue:10` | 每頁 `SIZE = 10` |
| `frontend/src/application/dynamic/queries/relation-queries.ts:9-24` | `useRelatedTabs`、`useRelatedPaged` |
| `frontend/src/services/api/dynamic-api.ts:552-554` | `GET /records/{id}/related`、`GET /records/{id}/related/{fieldId}/paged` |
| `backend/src/DynamicModules.WebAPI/Controllers/v3/Dynamic/RelationsController.cs:12-18` | 兩支端點 |
| `backend/src/DynamicModules.Application/Dynamic/RelationService/Data/RelatedTabs.cs:25-38` | `VisibleAsync`：來源模組啟用、非明細、使用者有 Read、來源參照欄位 `CanSee` 才列分頁 |
| `RelationService/Queries/GetRelatedPaged/GetRelatedPagedHandler.cs:25-32` | 已載入來源模組、解析參照（`ReferenceResolver`），每筆用 `ToResponse(source.Key, perms, source, refs)` 回**完整** `DynamicRecordResponse` |
| `backend/src/DynamicModules.Application/Dynamic/RecordService/Data/RecordResponses.cs:40-51` | `ToResponse` 白名單：`values` 只留 `p.CanSee(f)` 的欄位；標題欄位看不到時 `Title` 回空字串（`TitleVisibleTo`） |
| `RecordService/Queries/GetPagedRecords/GetPagedRecordsHandler.cs:38-40` | 一般列表用同一套 `ResolveAsync`＋`ToResponse`，兩邊回應形狀相同 |
| `backend/src/DynamicModules.Domain/ValueObjects/FieldConfig.cs:24` | 欄位設定 `ShowInList`（設計器「列表顯示」） |
| `frontend/src/pages/dynamic/ListPage.vue:75-76` | 預設欄：`showInList && key !== titleFieldKey`；檢視（`ListView.columns`）可覆蓋 |
| `ListPage.vue:140-169` | 欄定義：標題欄、列表欄（參照用 `referenceView` 文字，其他用 `fieldTypeRegistry[type].format`）、修改時間 |
| `ListPage.vue:171-178`、`:301`、`:326-345` | 手機（`$q.screen.lt.sm`）卡片：標題列放標題與狀態章（`statusChipOf`），其餘欄以欄名／值列出，空值不顯示 |
| `frontend/src/application/dynamic/queries/schema-queries.ts:11` | `useModuleSchema(key)`；後端 `ModuleSchemaBuilder.cs:82` 只回 `Active` 且 `CanSee` 的欄位 |
| `frontend/src/presentation/dynamic/designer/FieldEditorDialog.vue:423` | 「列表顯示」開關 |
| `docs/manual.md` §6.3 | 反向關聯分頁說明，沒寫列出哪些欄位 |

結論：**後端已經回足資料且已照欄位權限過濾**，問題全在前端只畫標題。

各內建積木包「列表顯示」的欄位（扣掉標題欄位與指回目標的參照欄位）就是分頁會多出的欄位，例如：

| 分頁（在哪一頁） | 多出的欄 |
|---|---|
| 送貨地址 · 往來對象（往來對象頁） | 收件人、地址、狀態 |
| 聯絡人 · 目前公司（往來對象頁） | 職稱 |
| 訂單 · 客戶（往來對象頁） | 來源報價單、訂單日期、交期、狀態、負責業務、含稅總計 |
| 工令 · 品項（品項頁） | 品名、工令數量、交期、優先度、狀態、已完工量 |

## 目標

1. 反向關聯分頁顯示來源模組「列表顯示」的欄位，不必逐筆點開。
2. 設計者用既有的「列表顯示」開關決定，不學新設定。
3. 欄位權限照舊 fail closed：看不到的欄位不出欄、不回值。
4. 手機、平板、筆電、桌機四種寬度不橫向捲動。

## 限制

- 不改後端 API 契約（回應已足夠）。
- 不升套件格式（`formatVersion`）、不需 migration。
- 不做分頁內排序、篩選、關鍵字（後端沒有這些參數，另開票才做）。

## 做法比較

| 做法 | 設計者怎麼設 | 改動 | 缺點 |
|---|---|---|---|
| **A. 沿用來源模組「列表顯示」**（扣標題與指回的參照欄位） | 既有開關，一處設定兩處生效 | 只改前端；不動套件格式 | 分頁欄位不能和列表不同 |
| B. 在參照欄位另設 `relatedColumns: fieldId[]` | 參照欄位設定多一個多選 | 前後端、`FieldConfig`、套件格式升版、驗證器、匯出、升級比對、設計器 UI | 內建積木包每個參照欄位都要補設定，否則預設是空（等於現況）；改動約 4 倍 |
| C. A 為預設、B 可覆蓋 | 兩處 | B 的全部加上 A | 兩套規則，設計者要懂優先序 |

選 **A**。理由：

- 內建積木包的「列表顯示」已經挑過重點欄位（上表），開關一開就解決 PB3-18 的走查問題，不用每個積木包補設定。
- 簡單優先：B、C 要升套件格式、改升級比對；目前沒有「分頁要和列表不同」的實例。真的出現時再加 C 的覆蓋，A 的行為就是 C 的預設，不必回頭改。
- 設定仍在設計者手上（鐵則 2）：勾掉「列表顯示」，分頁就不再列那欄。

## 決定

- **D-01 欄位來源**：分頁的欄依序是「標題」、來源模組 `showInList` 的欄位（依表單區塊與欄位順序，即 schema 的 `blocks[].fields[]` 順序）、「修改時間」。扣掉：標題欄位本身、這個分頁指回目標記錄的參照欄位（每列都是同一筆，例如送貨地址分頁不列「往來對象」）。同一來源模組有別的參照欄位也指向同一個目標模組（例如品質異常的品項、往來對象），只扣這個分頁的那一個。
- **D-02 不吃列表檢視**：只看模組的「列表顯示」設定，不套使用者自己或共用的列表檢視（`ListView.columns`）。檢視是列表頁的個人化，分頁裡沒有選檢視的地方。
- **D-03 不另設、不升格式**：本段不在參照欄位加分頁專用的欄位設定（做法 B）；列為已知限制。
- **D-04 權限**：
  - 欄只從來源模組的 schema（`GET /modules/{key}/schema`，後端已只回 `Active` 且 `CanSee` 的欄位）挑；看不到的欄位不出欄。
  - 值只用分頁 API 回的 `values`（後端白名單），前端不另取資料。
  - 標題欄位看不到時沿用現況顯示 `#<id>`；參照欄的目標看不到時沿用 `referenceView` 的「無權限檢視」，被刪除顯示「已失效」。
  - 只靠簽核臨時讀取權看這筆的人，明細頁本來就不顯示反向關聯分頁（`DetailPage.vue:250-254` 的 `v-if="!grant"`），不變。
- **D-05 版面**：
  - 寬度 ≥ 600（`$q.screen.gt.xs`）：`q-table`，`wrap-cells`、`flat`、`dense`，欄頭不可點排序，點列進來源記錄明細頁（同現在）；不出現表格內橫向捲軸（`.q-table__middle` 的 `scrollWidth ≤ clientWidth`）。
  - 寬度 < 600（`$q.screen.lt.sm`）：照[動態列表卡片](2026-11-27-mobile-cards-design.md) §1：卡片標題列放記錄標題與流程狀態章，其餘欄以「欄名＋值」排下面，空值不顯示，點卡片進明細頁。
  - 數值欄靠右、單號欄用 `code` 字型，同列表頁（`ListPage.vue:134-137` 的 `cellClass`）。
- **D-06 排序與分頁**：順序照舊（後端依建立先後由新到舊），每頁 10 筆、分頁器照舊。
- **D-07 參照欄的值**：只顯示文字，不做成連結（整列已可點，列內再放連結在手機上會誤觸）；同列表頁。
- **D-08 schema 讀取失敗**：來源模組 schema 取不到（網路錯誤、403）時，退回現在的「標題＋修改時間」清單，不顯示錯誤橫幅；分頁 API 本身失敗的行為不變。
- **D-09 設計器提示**：「列表顯示」開關下加一行說明「也會顯示在參照這個模組的記錄頁分頁裡」，i18n 鍵 `designer.showInListHint`，四語。
- **D-10 沒有可列的欄**：扣完之後沒有欄（例如只有標題欄位勾了「列表顯示」）時，表格只有「標題」「修改時間」兩欄，等於現況。

### 單一來源（技術決定）

- **TD-01**：「列表預設欄」的挑法抽成純函式 `listColumnFields(schema, excludeKeys: string[]): SchemaField[]`，放 `frontend/src/domain/dynamic/list-columns.ts`；`ListPage.vue` 的 `defaultColumns` 改用它（`excludeKeys = [titleFieldKey]`），`RelatedTabs.vue` 用 `[titleFieldKey, active.fieldKey]`。
- **TD-02**：一欄的 `QTableColumn` 組法（對齊、`cellClass`、參照文字或 `format`）抽成 `fieldColumn(f, t, locale)`，放 `frontend/src/presentation/dynamic/list/field-column.ts`，`ListPage.vue:157-161` 與 `RelatedTabs.vue` 共用；卡片過濾（`cardColumns`）同理抽成 `cardColumnsOf(cols, schema)` 放同一檔。只抽這三個，`ListPage` 其餘不動。
- **TD-03**：`RelatedTabs.vue` 用 `useModuleSchema(computed(() => active.value?.moduleKey ?? ''), enabled)` 取來源模組 schema，`enabled = !!active.value`；query key 與列表頁共用，切回列表頁不重抓。
- **TD-04**：後端不改程式，只補一支整合測試把「分頁 API 照欄位權限過濾 values」釘住（現有 `RelationsApiTests` 沒有這條）。

### API（不變，列出來給實作者對照）

- `GET /api/v3/dynamic/records/{id}/related` → `RelatedTab[]`：`{ fieldId, fieldKey, fieldLabel, moduleKey, moduleName, canAdd }`。
- `GET /api/v3/dynamic/records/{id}/related/{fieldId}/paged?page=&size=` → `PagedResponse<DynamicRecord>`；每筆 `values` 只含讀者看得到的欄位，`references` 帶參照顯示資訊。錯誤：目標記錄看不到或不存在 404（`RecordReadGate.NotFound`）；`fieldId` 不在可見分頁 404「關聯不存在」。
- `GET /api/v3/dynamic/modules/{key}/schema` → `ModuleSchema`；沒有 Read 權 403（前端照 D-08 退回）。

### 可寫死清單（列給使用者看）

1. 手機改卡片的斷點 600px（`$q.screen.lt.sm`，與列表頁相同；畫面呈現，不屬政策）。
2. 每頁 10 筆（既有，畫面呈現）。
3. 扣掉「指回目標的參照欄位」與「標題欄位」（呈現規則，避免每列重複）。

沒有新的業務政策常數；欄位多寡由設計者勾選決定，不設上限（版面靠 `wrap-cells`，見已知限制 2）。

## 驗收

### RTC-01 往來對象頁的送貨地址分頁列出收件人與地址（D-01、D-05） [ui]
#### 前置條件
- Demo 重建完成；以 Demo 業務登入；晨曦機械有送貨地址「中部廠」（收件人林志明、地址示範市工業一路 10 號）、「南部倉」
#### 步驟
1. 寬度 1366，開啟往來對象「晨曦機械」，點「送貨地址 · 往來對象」分頁
#### 預期
- 表格欄頭依序是「名稱」「收件人」「地址」「狀態」「修改時間」，沒有「往來對象」欄
- 「中部廠」那列收件人「林志明」、地址「示範市工業一路 10 號」
- 點「中部廠」那列進到送貨地址明細頁

### RTC-02 其他內建分頁一起受惠（D-01） [ui]
#### 前置條件
- 同 RTC-01
#### 步驟
1. 在「晨曦機械」點「聯絡人 · 目前公司」分頁
2. 點「訂單 · 客戶」分頁
#### 預期
- 步驟 1 欄頭「姓名」「職稱」「修改時間」
- 步驟 2 欄頭「訂單號」「來源報價單」「訂單日期」「交期」「狀態」「負責業務」「含稅總計」「修改時間」；沒有「客戶」欄；含稅總計靠右

### RTC-03 改「列表顯示」後分頁跟著變（D-01、D-09） [ui]
#### 前置條件
- 以有設計器權限的帳號登入
#### 步驟
1. 動態模組設計 → 送貨地址 → 編輯欄位「收件人」，看「列表顯示」開關下方
2. 關掉「列表顯示」存檔，回「晨曦機械」的送貨地址分頁
3. 把開關打開恢復
#### 預期
- 步驟 1 開關下有「也會顯示在參照這個模組的記錄頁分頁裡」
- 步驟 2 分頁沒有「收件人」欄，送貨地址列表頁也沒有
- 步驟 3 後兩處都恢復

### RTC-04 看不到的欄位不出欄也不回值（D-04） [api]
#### 前置條件
- 空資料庫、不開積木包；自建模組「客戶」（標題 `name`）、「拜訪」（標題 `subject`；欄位 `customer` 參照客戶、`cost` 金額、`note` 文字，三者都勾「列表顯示」）
- 群組 G 對「拜訪」有讀取權，欄位例外把 `cost` 設為隱藏；使用者 u1 只在 G
- 客戶 C1 有一筆拜訪 V1（cost 500、note「初訪」）
#### 步驟
1. 以 u1 呼叫 `GET records/{C1}/related/{customer 欄位 Id}/paged`
2. 以 u1 呼叫 `GET modules/visit/schema`
#### 預期
- 步驟 1 回 200，V1 的 `values` 有 `note`、沒有 `cost` 鍵
- 步驟 2 的欄位沒有 `cost`
- （前端 vitest 對應：同樣 schema 下表格欄頭只有「主旨」「備註」「修改時間」）

### RTC-05 標題欄位看不到時顯示編號、其他欄照常（D-04） [api]
#### 前置條件
- 同 RTC-04，另把 `subject` 對 G 設為隱藏
#### 步驟
1. 以 u1 呼叫分頁 API
#### 預期
- V1 的 `title` 是空字串、`values` 有 `note`；畫面該列標題顯示 `#<V1 Id>`、備註「初訪」（vitest）

（2026-12-01 實作補記：權限設定 API 與模組設定都擋「標題欄位設為隱藏」，畫面上做不出這個前置條件；整合測試直接寫例外列，釘住讀取端的 fail closed。）

### RTC-06 參照欄的目標看不到時顯示「無權限檢視」（D-04、D-07） [api]
#### 前置條件
- 同 RTC-04，「拜訪」多一個參照欄位 `owner` 指向自建模組「員工」並勾「列表顯示」；u1 對「員工」沒有讀取權；V1 的 owner 是 E1
#### 步驟
1. 以 u1 呼叫分頁 API
#### 預期
- V1 的 `references.owner.state` 是 `restricted`；畫面該格顯示「無權限檢視」，不是連結（vitest）

### RTC-07 手機版是卡片（D-05） [ui]
#### 前置條件
- 同 RTC-01
#### 步驟
1. 寬度 390，開啟「晨曦機械」，點送貨地址分頁
#### 預期
- 每筆一張卡片：標題列左邊「中部廠」、右邊狀態章；下方「收件人 林志明」「地址 示範市工業一路 10 號」「修改時間 …」，空值的欄不出現；沒有「往來對象」
- 點卡片進送貨地址明細頁；頁面不橫向捲動

### RTC-08 四種寬度不橫向捲動（D-05） [ui]
#### 前置條件
- 同 RTC-01；Demo 開了生產與銷售
#### 步驟
1. 用 `scripts/unattended/rwd-check.js` 在 390、820、1366、1920 量「晨曦機械」頁（點開「訂單 · 客戶」分頁）與一筆品項頁（點開「工令 · 品項」分頁）
2. 淺色、深色主題各看一次
#### 預期
- 四種寬度 `innerOverflow` 為空，頁面與分頁表格都不橫捲；長地址在格內換行

### RTC-09 列表檢視不影響分頁（D-02） [ui]
#### 前置條件
- 同 RTC-01
#### 步驟
1. 到送貨地址列表，用「欄位」面板只留「地址」，另存成自己的預設檢視
2. 回「晨曦機械」的送貨地址分頁
#### 預期
- 分頁仍是「名稱」「收件人」「地址」「狀態」「修改時間」

### RTC-10 沒有可列的欄時等於現況（D-10、D-08） [ui]
#### 前置條件
- 自建模組「拜訪」只有標題欄位勾「列表顯示」，參照欄位 `customer` 不勾
#### 步驟
1. 開客戶 C1 的「拜訪 · 客戶」分頁
#### 預期
- 只有「主旨」「修改時間」兩欄；有「新增」鈕時位置與行為不變
- （vitest：schema 請求失敗時同樣只有這兩欄，沒有錯誤橫幅）

## 實作補記（2026-12-01，主控暫定）

- 分頁裡的流程狀態欄顯示狀態章、網址欄（`http`／`https`）顯示連結，同列表頁；D-07「只顯示文字」只管參照欄。
- 標題欄位看不到或來源模組取不到表單結構時，標題欄的欄頭用「標題」。
- 表格列可用鍵盤聚焦、按 Enter 開啟；標題格是真正的連結（可中鍵、Ctrl／⌘ 點開新分頁），點連結不重複開啟。手機卡片不變（最終審查建議，主控裁決採用）。
- 只有同一筆記錄的同一個參照欄位換頁時沿用前次結果；換分頁（含同一來源模組的另一個參照欄位）或換記錄時，列與總數清空，新資料回來前顯示載入中。
- 表單結構重抓失敗（403、網路錯誤）時不沿用快取，照 D-08 退回兩欄。
- 只有標題、文字、多行文字、Email、網址欄允許在字串中間換行；數字與時間不拆。

## ERP 對照

以 [ERP 資料模型](2026-11-10-erp-data-model-design.md) 為準：

- **主檔頁看得到底下的資料**：§2.3「公司頁面的反向關聯列出底下的聯絡人」；§2.2 送貨地址改共用主檔後（pb3 D-09），往來對象頁同樣要看得到地址內容。本設計讓這兩處不必逐筆點開。
- **主檔全系統一份**：不新增模組、不複製資料，分頁直接讀來源模組的記錄。

外部對照 ⚠️ 依過去閱讀 Odoo、SAP 的理解，本輪未逐項查證：

- Odoo：表單裡的 one2many 子清單與 smart button 開出的清單，預設用子模型的 list view；要不同欄位才另寫一個 view。本設計同 A 的思路（沿用列表設定），另設留到真的需要。
- SAP：客戶主檔的相關文件清單（如 document flow、聯絡人）欄位由系統或版面設定決定，使用者可調版面。本設計不做個人化欄位（D-02）。

## 宗旨檢查（`formwright-purpose-check`）

1. 機制還是政策：**通過**。顯示哪些欄位由設計者用「列表顯示」決定（存在欄位定義）；程式只放「扣標題與指回欄」的呈現規則（已列可寫死清單）。
2. 寫死掃描：**不適用**（設計階段，實作審查時跑）。預期沒有新的 Max／Min／Default 常數；`SIZE = 10` 是既有的畫面分頁。
3. 單一來源：**通過**。預設欄挑法與欄定義抽成共用函式（TD-01、TD-02），列表頁與分頁同一份。
4. 兩個應用程式：**通過**。主檔（往來對象頁的送貨地址、聯絡人）、銷售（訂單）、生產（工令）、品質管理、維修保養都用得到；是所有反向關聯的通用行為。
5. 空系統：**通過**。不開積木包時自建模組照樣有反向關聯（RTC-04～06、10 用自建模組）。
6. 套件只用定義組成：**通過**。沒有積木包代碼分支；內建積木包靠既有 `showInList` 定義。
7. ERP 對照：**通過**（上一節）。
8. 權限 fail closed、驗證不只在前端、沒有執行期 DDL：**通過**。欄只取後端已過濾的 schema、值只取後端白名單；schema 取不到就退到最少的欄（D-08）；不建表。
9. 不限產業：**通過**。服務業（客戶頁看拜訪紀錄）、貿易商（往來對象頁看送貨地址與訂單）、批量工廠（品項頁看工令）都一樣用。

## 已知限制

1. 分頁欄位和列表頁共用「列表顯示」，不能分別設（D-03）；要不同時再加參照欄位上的覆蓋設定（做法 C）。
2. 欄位不設上限：設計者勾很多「列表顯示」時，平板寬度格子會很窄（`wrap-cells` 換行，不橫捲）；RTC-08 只驗內建積木包。
3. 分頁內不能排序、篩選、搜尋（後端分頁 API 沒有參數）。
4. 欄位例外是「唯讀」的欄位照常顯示（唯讀不影響看）；只有「隱藏」才不出欄。

## 留給 builder

**影響範圍與檔案：**

- 前端：
  - 新增 `frontend/src/domain/dynamic/list-columns.ts`（`listColumnFields`，TD-01）與 `list-columns.vitest.spec.ts`。
  - 新增 `frontend/src/presentation/dynamic/list/field-column.ts`（`fieldColumn`、`cardColumnsOf`，TD-02），自 `frontend/src/pages/dynamic/ListPage.vue:75-76、134-178` 抽出；`ListPage.vue` 改用，行為不變（`ListPage.vitest.spec.ts` 應全過）。
  - `frontend/src/presentation/dynamic/related/RelatedTabs.vue`：用 `useModuleSchema`（`frontend/src/application/dynamic/queries/schema-queries.ts:11`）取來源 schema；`q-list` 換成 `q-table`（`:grid="$q.screen.lt.sm"`、`wrap-cells`、`#item` 卡片 slot、點列導頁）；保留 `data-testid`：`related-tabs`、`related-tab-<id>`、`related-add`、`related-row`（表格列與卡片都掛）、`related-pagination`；卡片加 `related-card-<id>`；分頁器保留外部 `q-pagination`（`hide-pagination`），不改 API 呼叫。
  - `frontend/src/presentation/dynamic/related/RelatedTabs.vitest.spec.ts`：mock 加 `schema`（或對應 `dynamicApi` 方法），補 RTC-04、05、06、10 的畫面斷言與 D-08 失敗退回。
  - `frontend/src/presentation/dynamic/designer/FieldEditorDialog.vue:423`：開關下加提示（D-09）。
  - `shared/i18n/<code>/ui.json` 四語：`designer.showInListHint`。
  - `frontend/src/pages/dynamic/DetailPage.vitest.spec.ts` 有 `related-*` 斷言，跑一次確認不退步。
- 後端：不改程式。`backend/tests/DynamicModules.WebAPITests/Dynamic/RelationsApiTests.cs` 加 RTC-04～06 的整合測試（自建模組，不依賴積木包）。
- 套件：不升 `formatVersion`、不改 `backend/apps/*.app.json`。
- Demo 種子：不改（晨曦機械的送貨地址已在 `DemoService/Scenarios/MasterScenario.cs`）。
- 文件：
  - `docs/manual.md` §6.3 補一句：「分頁列出來源模組勾了『列表顯示』的欄位（不含指回這筆的欄位），看不到的欄位不顯示；手機上每筆是一張卡片。」
  - `docs/superpowers/specs/2026-11-29-pb3-purchase-inventory-design.md` PB3-18 預期改成「分頁列出『中部廠』『南部倉』及收件人、地址（#180）」。
  - `docs/feature.md` 加或勾對應項並重算統計；`docs/roadmap.md` 照段落規則。
- 不需 migration。

**測試切法：**

- vitest（窄範圍 `--maxWorkers=2`）：`list-columns`（扣標題、扣指回欄、保留區塊順序、`showInList=false` 不列）；`RelatedTabs`（欄頭、值格式、隱藏欄、標題隱藏 `#id`、參照 restricted、schema 失敗退回、`lt.sm` 卡片）；`ListPage` 既有測試不變。
- 整合（`dotnet test backend/tests/DynamicModules.WebAPITests --filter RelationsApiTests`）：RTC-04、05、06。
- 端到端（`formwright-demo-verify`，390、820、1366、1920，淺深兩主題）：RTC-01、02、03、07、08、09。
- 標 `[api]` 的案例由整合測試涵蓋，qa-verify 不執行。

**預估規模：** 約 300～350 行（前端元件與抽出約 150、vitest 約 120、後端測試約 50、i18n 與文件約 20）。

**待澄清：** 無。

## 代為決定的事

| # | 分類 | 決定（推薦） | 理由 | 選錯代價 |
|---|---|---|---|---|
| 1 | 使用者行為類 | 分頁欄位沿用來源模組的「列表顯示」，不另設（D-01、D-03） | 內建積木包已挑好重點欄，零設定就解決走查問題；另設要升套件格式、改約 4 倍 | 若使用者要分頁與列表不同，得再做覆蓋設定（C），A 的行為可當預設不用回頭改 |
| 2 | 使用者行為類 | 不列指回這筆的參照欄位與重複的標題（D-01） | 每列都是同一個值，佔寬度沒資訊 | 反過來會在窄螢幕多一欄重複值、更容易擠 |
| 3 | 使用者行為類 | 不套使用者自己或共用的列表檢視（D-02） | 分頁沒有選檢視的地方，套「預設檢視」會讓同一頁不同人看到不同欄、難教 | 使用者若期望個人化，要另做；反過來做則 RTC-09 行為相反 |
| 4 | 使用者行為類 | 手機（< 600）改卡片、寬螢幕表格不可點排序（D-05、D-06） | 與列表頁卡片一致；後端分頁 API 沒排序參數 | 若要排序得改後端 API；卡片與列表不一致會讓使用者兩套操作 |
| 5 | 使用者行為類 | 參照欄只顯示文字、不做連結（D-07） | 整列可點，格內連結在手機易誤觸；同列表頁 | 要跳到參照目標得先進來源記錄再點 |
| 6 | 使用者行為類 | 設計器「列表顯示」下加提示一句（D-09） | 一個開關影響兩處，不說設計者會意外 | 不加提示，設計者關掉列表欄時會不知道分頁也少了 |
| 7 | 技術類 | 抽 `listColumnFields`、`fieldColumn`、`cardColumnsOf` 共用（TD-01、TD-02） | 單一來源，列表頁與分頁挑欄、格式一致 | 不抽會兩份邏輯漂移 |
| 8 | 技術類 | 欄位定義從前端取 schema（`useModuleSchema`），不在 `RelatedTab` DTO 加 `columns`（TD-03） | 格式化需要完整欄位定義（選項、小數位），schema 已有且已照權限過濾、可共用快取 | 改走 DTO 要後端組欄位定義、重複 schema 邏輯 |
| 9 | 技術類 | schema 取不到時退回「標題＋修改時間」不報錯（D-08） | 有讀取權才有分頁，schema 失敗多半是暫時性；退到最少欄是 fail closed | 報錯橫幅會蓋住整個明細頁下方 |
| 10 | 技術類 | 後端只補整合測試、不改程式（TD-04） | 白名單已在 `ToResponse`，補測試釘住 | 不補測試，日後改分頁 API 可能漏過濾 |

**行為類題目（不看設計也能回答）：**

1. 往來對象頁的「送貨地址」分頁，要直接沿用送貨地址列表勾的「列表顯示」欄（收件人、地址、狀態），還是另外讓設計者在參照欄位上挑一組分頁專用的欄？
2. 「送貨地址 · 往來對象」分頁每列都屬於同一家公司，要不要省掉「往來對象」那一欄？
3. 業務把自己的送貨地址列表檢視改成只看「地址」，往來對象頁的送貨地址分頁要跟著只剩地址，還是維持設計者設定的欄？
4. 手機上看往來對象頁的訂單分頁，要像訂單列表一樣一筆一張卡片嗎？寬螢幕時要不要能點欄頭排序（目前做不到，要另改後端）？
5. 訂單分頁裡「來源報價單」欄要做成可點的連結直接跳到報價單，還是只顯示文字、點整列先進訂單？
6. 設計者在送貨地址關掉「收件人」的「列表顯示」，要不要在設計器提醒他「往來對象頁的分頁也會少這欄」？
