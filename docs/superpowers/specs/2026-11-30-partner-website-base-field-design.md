# 往來對象「網站」升為基本欄位設計

票號：#161 · 狀態：草稿 · 2026-11-30

## 起因

[pb2 銷售積木包](2026-11-29-pb2-sales-package-design.md) D-18 把 MES 原有的「網站」改由銷售貢獻到往來對象（區塊「銷售」），當作過渡；domain-advisor 指出這偏離 Odoo（`website` 在 `res.partner` 本體），否決理由只是「要改共用主檔設計，不在本段」，建議另開票。

[共用主檔](2026-11-10-shared-master-design.md) §5.4 的判準：屬於「這個對象本身」、至少兩個不相干的積木包用得到，就放基本欄位；§4.4「一律不得引用的」也寫明兩個積木包要用同一個欄位時應升為基本欄位。網站是公司本身的屬性：

- 銷售：業務查客戶的官網（目前唯一用到的）。
- 採購：採購人員查供應商的線上型錄、下單入口。現在只開採購時往來對象上沒有網站可填。
- 客戶開發：業務開發新客戶時記對方官網。現在只開客戶開發時看不到網站（pb2「待使用者確認」第 8 點已寫明）。

三個積木包裡，採購與銷售、客戶開發不相干（鐵則 3），符合升格判準。

專案前提（2026-11-29 起）：還沒有客戶，內建積木包可以直接改寫，不做資料搬遷。

## 現況盤點（2026-11-30，main `925e4a5d`）

| 位置 | 現況 |
|---|---|
| `backend/apps/partner.app.json:3,7` | 主檔套件 `partner`，`formatVersion` 7、版號 `1.0.1` |
| `backend/apps/partner.app.json:59-233` | 基本區塊 `main`（4 欄）依序：`no`、`name`、`role`、`taxId`、`phone`、`email`、`address`、`owner`、`salesPaymentTerms`、`purchasePaymentTerms`、`active`；沒有網站 |
| `backend/apps/sales.app.json:7` | 銷售版號 `1.2.0` |
| `backend/apps/sales.app.json:1744-1866` | 銷售對 `partner` 的貢獻：區塊 `sales`「銷售」，欄位 `creditLevel`（enum a/b/c）、`website`（`url`，`:1801-1810`）；`fieldAccess` 兩條把 `partner/partner.creditLevel`、`partner/partner.website` 對 `viewer`（銷售查詢）設 Hidden（`:1852-1863`，pb4 commit `9611998b`） |
| 全部 `backend/apps/*.app.json` | `"type": "url"` 只有 `sales.app.json:1803` 這一個；客戶開發的潛在客戶、採購都沒有網站欄位 |
| `backend/src/DynamicModules.Domain/FieldTypes/Handlers/UrlHandler.cs:17-28` | 網址型別必須以 `http://` 或 `https://` 開頭且是絕對 URI，否則欄位錯誤 `UrlFormat`；空值通過 |
| `backend/src/DynamicModules.Application/Common/MessageText.cs:311` | `UrlFormat`「網址必須以 http:// 或 https:// 開頭」四語 |
| `backend/src/DynamicModules.Application/Dynamic/DemoService/Scenarios/MasterScenario.cs:188-197` | 建往來對象時填基本欄位，沒有網站 |
| `backend/src/DynamicModules.Application/Dynamic/DemoService/Scenarios/EquipmentCareScenario.cs:65-75` | 生產的 8 個客戶補銷售貢獻的信用等級與網站 `https://c001.example.com`…（經 `ctx.Sales!.Values`） |
| `docs/manual.md:576、586、600` | 基本欄位清單沒有網站；「銷售」區塊放「信用等級」與「網站」；網站只有銷售業務與銷售主管看得到、銷售查詢看不到 |
| `site/` | 沒有提到往來對象的網站欄位（`index.html:8` 的 `website` 是 og 標籤），官網不用改 |

既有測試斷言（照 `.claude/rules/backend.md` 先 grep，`grep -rn "website\|網站\|creditLevel" backend/tests`）：

| 測試 | 斷言 | 本設計後 |
|---|---|---|
| `ApplicationTests/Dynamic/BuiltInMasterPackagesTests.cs:32-33` | partner 基本欄位清單 | 加 `website:url`（在 `email` 後） |
| `ApplicationTests/Dynamic/BuiltInMasterPackagesTests.cs:84` | partner 版號 `1.0.1` | 改 `1.1.0` |
| `ApplicationTests/Dynamic/BuiltInMasterPackagesTests.cs:199` | sales 版號 `1.2.0` | 改 `1.3.0` |
| `ApplicationTests/Dynamic/Pb1PackagesTests.cs:20` | sales 版號 `1.2.0` | 改 `1.3.0`（實作時補列） |
| `WebAPITests/Dynamic/BuiltInAppsRuntimeTests.cs:92、319` | 採購、客戶開發業務看不到銷售貢獻的網站 | 看得到網站，只看不到信用等級（實作時補列） |
| `ApplicationTests/Dynamic/MesPackageTests.cs:113` | 銷售貢獻欄位 `creditLevel:Enum`、`website:Url` | 只剩 `creditLevel:Enum` |
| `ApplicationTests/Dynamic/MesMigrationEquivalenceTests.cs:81-82、259` | 舊 MES 欄位對照；貢獻鍵 `creditLevel`、`website` | `MergedIntoBaseFields` 加 `["website"] = "website"`；貢獻鍵只剩 `creditLevel` |
| `WebAPITests/Dynamic/BuiltInAppsMasterTests.cs:251-254` | 各開啟順序下基本區塊 11 欄、「銷售」區塊 `信用等級`、`網站` | 基本區塊 12 欄（`Email` 後加 `網站:Url:Active`）；「銷售」只剩 `信用等級:Enum:Active` |
| `WebAPITests/Dynamic/SalesPackageTests.cs:244-256`（PB2-26 後端） | 「銷售」區塊欄位是信用等級、網站 | 只剩信用等級 |
| `WebAPITests/Dynamic/ProductionPackageTests.cs:276-290`（PB4-29） | 銷售查詢看不到信用等級、網站 | 看不到信用等級、**看得到**網站（D-04） |
| `ApplicationTests/Dynamic/Demo/EquipmentCareQualityScenarioTests.cs:39-47` | 8 個有信用等級的客戶網站各不相同、以 `.example.com` 結尾 | 仍成立（D-06 改由主檔情境填，值仍唯一）；註解「MES 貢獻」改「網站是基本欄位」 |
| `WebAPITests/Dynamic/SharedMasterPackages.cs:155`、`SharedMasterDeleteTests.cs:354`、`SharedMasterMergeTests.cs:355`、`tests/Fixtures/templates/equipment-care.json:54` | 測試自建的主檔 `bp`、舊 MES 範本 | 不受影響，不改 |

## 目標

1. 往來對象基本區塊有「網站」（`url`），只要開了任一個用到往來對象的積木包（客戶開發、銷售、採購、庫存）就有。
2. 銷售不再貢獻網站；銷售區塊只剩信用等級。
3. 讀得到往來對象的群組都看得到網站，照基本欄位的一般權限與欄位權限。
4. Demo 的往來對象（客戶與供應商）都有網站。

非目標：網站以外的欄位升格（信用等級只有銷售用，留貢獻）；潛在客戶加網站欄位、轉客戶時帶網站（潛在客戶屬客戶開發的單據，要另開票）；搬移既有資料庫裡銷售貢獻的網站值（還沒有客戶）。

## 限制

- 主檔套件只收 `groups`、`modules`、`fieldAccess`、`optionScopes`、`reports`（共用主檔 §4.1）；加一個基本欄位在允許範圍內，不用升格式版本（仍是 7）。
- 貢獻欄位代號不得與主檔基本欄位代號相同（§5.4 撞名第 1 點）：網站升格後，銷售的貢獻一定要同時拿掉 `website`，兩個檔要在同一個 commit。
- 不需 migration：基本欄位是套件內容，開啟時建立。

## 做法比較

| 做法 | 說明 | 取捨 |
|---|---|---|
| A. 升基本欄位（採用） | `partner.app.json` 基本區塊加 `website`；`sales.app.json` 拿掉貢獻欄位與兩條之一的 `fieldAccess` | 符合 §5.4 判準與 Odoo；只開採購或客戶開發也有網站；改兩個套件檔、測試斷言與 Demo |
| B. 採購、客戶開發各自再貢獻一個網站 | 三個積木包各一個「網站」 | 同一家公司三個網站欄位、值不同步；違反鐵則 6「主檔全系統一份」，§5.4 標籤撞名會出警告；否決 |
| C. 維持銷售貢獻 | 不動 | 只開採購時供應商沒有網站可填；票要求的就是改掉它；否決 |

## 決定

- D-01 **網站放基本區塊、在 Email 之後**：`partner.app.json` 的 `main` 區塊在 `email` 與 `address` 之間加：

  ```json
  {
    "code": "website",
    "type": "url",
    "label": { "zh-TW": "網站", "en-US": "Website", "th": "เว็บไซต์", "vi": "Trang web" },
    "config": {}
  }
  ```

  標籤四語沿用銷售現在的那份（`sales.app.json:1804-1809`）。不必填、不列在「客戶」「供應商」兩個檢視的欄位、不設篩選（與 `email`、`address` 一致）。表單 4 欄排版，基本資料區塊從 11 欄變 12 欄。

- D-02 **銷售拿掉網站**：`sales.app.json` 對 `partner` 的貢獻 `fields` 只留 `creditLevel`；`fieldAccess` 刪掉 `partner/partner.website` 那條，只留信用等級對 `viewer` 隱藏。區塊 `sales`「銷售」保留（還有信用等級）。

- D-03 **版號**：`partner` 1.0.1 → `1.1.0`（加基本欄位是升級比對看得到的變更，有效益，不適用 #139「只改描述不升版」）；`sales` 1.2.0 → `1.3.0`。`formatVersion` 兩邊都不變（7、13）。

- D-04 **網站照基本欄位權限，銷售查詢看得到**：基本欄位對所有讀得到往來對象的群組可見（共用主檔 §6）。pb4 D-12b 隱藏網站是因為它當時是銷售自己的貢獻欄位、跟著信用等級一起收；網站是公司公開資訊，不屬於授信類敏感資料。升格後不再對 `viewer` 收緊。要藏的客戶可在設計器的欄位權限自己設 Hidden。PB4-29 的預期改成「看不到信用等級，看得到網站」。（顧問判 escalate：放寬權限；無人值守照推薦先定。使用者 2026-12-01 確認：看得到）

- D-05 **誰能改網站**：照往來對象的修改權限：主檔管理員（`steward`）、客戶開發業務／主管、銷售業務／主管、採購與庫存授予修改權的群組，都能改基本欄位，網站也一樣（手冊 `docs/manual.md:601`「有往來對象修改權限的群組，可以改所有基本欄位」）。不另設欄位權限。

- D-06 **Demo 每家往來對象都有網站**：`MasterScenario` 建往來對象時填 `("website", $"https://p{n + 1:000}.example.com")`（`n` 是公司序號，全部虛構、唯一），客戶與供應商都填；`EquipmentCareScenario` 只補信用等級，拿掉網站（`ctx.Sales.Values` 那行刪 `("website", site)` 與 `site` 變數）。Demo 的成功路徑：開供應商「XX 精工」看得到網站；失敗分支：網站填 `www.example.com` 存檔被擋（PWB-04）。

- D-07 **不做資料搬遷**：既有資料庫若已有銷售 1.2.0 貢獻的網站值，升級到銷售 1.3.0 時那個貢獻欄位照升級流程只列為「新版移除」（`removedInNew`），**不能勾、保留不刪**（套件更新設計 Q4「只新增不刪除」，使用者裁決 2026-11-17），值留在原欄位、不搬到基本欄位。還沒有客戶（專案前提），Demo 每次部署重建；列已知限制。（2026-11-30 實作時更正：原文寫「照升級流程移除」與升級機制不符）

- D-08 **文件**：手冊 §往來對象（`docs/manual.md:576`）基本欄位清單在「Email」後加「網站」；`:586` 銷售區塊改成只放「信用等級」；`:600` 改成「「信用等級」是銷售貢獻的欄位…看不到信用等級」並刪掉網站。共用主檔設計 §5.1 表加 `website` 一列並在 §12 ERP 對照表把 `creditLevel`、`website` 那列拆成兩列（`website` 改「基本」、Odoo `website`）；pb2 D-18 句尾加「（網站 2026-11-30 起由 #161 升為基本欄位）」；pb4 PB4-29 預期（約 591 行）改「看不到信用等級」；pb4 D-12b 末段（約 204 行）「信用等級、網站對 `viewer` 隱藏」加修訂註記：網站部分由 #161 改成基本欄位、對銷售查詢可見。若使用者答「維持隱藏」：D-02 改成保留 `partner/partner.website` 對 `viewer` 的 Hidden（對基本欄位收緊，先例 `item.cost`），D-04、PWB-05 與現況盤點表 `ProductionPackageTests.cs` 那列改回「看不到網站」。共用主檔 §5.4「沒有套件更新入口」已過時（pkg1d2 起主檔可隨積木包更新），在那句後加一句修訂註記。

### 可寫死清單（新增，列給使用者看）

無。網站是套件資料，客戶開啟後可在設計器改標籤、刪除或停用；網址格式檢查（`http://`、`https://` 開頭）是既有欄位型別的技術限制，不是本設計新增。

## 驗收

### PWB-01 內建套件結構（D-01、D-02、D-03） [api]
#### 步驟
1. 讀內建目錄的 `partner`、`sales`
#### 預期
- `partner` 版號 `1.1.0`，基本欄位依序 `no:autonumber, name:text, role:enum, taxid:text, phone:phone, email:email, website:url, address:text, owner:user, salespaymentterms:text, purchasepaymentterms:text, active:boolean`
- `sales` 版號 `1.3.0`，對 `partner` 的貢獻欄位只有 `creditLevel:Enum`，`fieldAccess` 只有 `partner/partner.creditLevel` 對 `viewer` Hidden
- 套件驗證通過（目錄載入不報錯）

### PWB-02 只開採購、不開銷售，供應商有網站（目標 1） [api]
#### 前置條件
- 空的測試資料庫，只開啟採購
#### 步驟
1. 讀往來對象模組的區塊
2. 以採購人員（採購對往來對象有新增、修改權的群組）建供應商「青嶂五金」，網站 `https://supplier.example.com`
3. 讀回這筆
#### 預期
- 步驟 1 只有「基本資料」一個區塊，「Email」後是「網站」（`Url`）
- 步驟 2 回 201；步驟 3 網站是 `https://supplier.example.com`

### PWB-03 只開客戶開發，業務填得到網站（目標 1） [api]
#### 前置條件
- 空的測試資料庫，只開啟客戶開發
#### 步驟
1. 以客戶開發業務把往來對象「晨曦機械」的網站改成 `https://customer.example.com`
#### 預期
- 回 200；區塊依序是「基本資料」「客戶開發」，網站在「基本資料」

### PWB-04 網址格式（反例） [api]
#### 前置條件
- 開啟銷售；往來對象「晨曦機械」
#### 步驟
1. 把網站改成 `www.example.com`
2. 改成 `ftp://example.com`
3. 改成空值
4. 改成 `https://www.example.com`
#### 預期
- 步驟 1、2 回 400，網站欄位錯誤「網址必須以 http:// 或 https:// 開頭」（`X-Locale: en-US` 時是 “The URL must start with http:// or https://”）
- 步驟 3、4 回 200

### PWB-05 銷售查詢看得到網站、看不到信用等級（D-04，改 PB4-29） [api]
#### 前置條件
- 空的測試資料庫，開啟銷售與生產；客戶晨曦機械信用等級 A、網站 `https://example.test`；使用者 V 只屬於銷售的 `viewer`
#### 步驟
1. 以 V 讀晨曦機械
2. 以 V 把網站改成 `https://other.example.test`
#### 預期
- 步驟 1 `values` 有名稱與網站，沒有信用等級
- 步驟 2 回 403

### PWB-06 任意開啟順序的區塊與欄位一致（D-01、D-02） [api]
#### 前置條件
- `BuiltInAppsMasterTests.OpeningOrders` 的每一種順序
#### 步驟
1. 依序開啟後讀往來對象區塊
#### 預期
- 區塊依序「基本資料」「客戶開發」「銷售」
- 基本資料 12 欄，`Email:Email:Active` 後是 `網站:Url:Active`
- 「銷售」只有 `信用等級:Enum:Active`；主檔完整性檢查通過

### PWB-07 空系統（鐵則 4） [api]
#### 前置條件
- 空的測試資料庫，不開任何積木包
#### 步驟
1. `GET apps/packages`
2. 讀模組清單
#### 預期
- 步驟 1 回 200，往來對象不在已開啟清單（主檔只隨使用它的積木包開啟）
- 步驟 2 回 200，沒有往來對象模組，不報錯

### PWB-08 匯出（D-02） [api]
#### 前置條件
- 開啟銷售；晨曦機械網站有值
#### 步驟
1. 匯出往來對象主檔
2. 匯出銷售積木包
#### 預期
- 步驟 1 基本區塊有 `website`（`url`）
- 步驟 2 對 `partner` 的貢獻 `fields` 只有 `creditLevel`，`fieldAccess` 沒有 `partner/partner.website`

### PWB-09 舊版升級預覽（D-03、D-07） [api]
#### 前置條件
- 測試資料庫以 `partner` 1.0.1、`sales` 1.2.0 的套件內容開啟銷售（測試把內建檔的舊版內容當成已開啟的基準，比照 `AppUpgradeMasterTests` 的做法）
#### 步驟
1. 銷售的升級預覽
2. 全選套用
#### 預期
- 步驟 1 `toVersion` 是 `1.3.0`；`masters` 有 `partner`，`fromVersion` 1.0.1、`toVersion` 1.1.0，項目 `field:partner.website` 是 `added`；銷售的項目 `field:partner/partner.website` 是 `removedInNew`
- 步驟 1 的 `field:partner/partner.website` 不能勾
- 步驟 2（勾所有可勾的項目）回 200；往來對象基本資料有網站；「銷售」區塊的信用等級與舊的網站都還在（新版移除只列出、不刪，D-07）

### PWB-10 往來對象表單與 Demo（D-01、D-06） [ui]
#### 前置條件
- 本機 Demo 重建完成（`scripts/unattended/local-demo.sh`）
#### 步驟
1. 以銷售業務開往來對象「晨曦機械」
2. 以採購人員開任一家供應商
3. 在供應商把網站改成 `www.example.com` 存檔
4. 在 390、820、1366、1920 四種寬度看步驟 1 的表單
#### 預期
- 步驟 1 「基本資料」有「網站」（可點的連結，`https://p…example.com`），「銷售」區塊只有「信用等級」
- 步驟 2 「基本資料」有網站且有值
- 步驟 3 欄位下方顯示「網址必須以 http:// 或 https:// 開頭」，沒有存進去
- 步驟 4 四種寬度都沒有橫向捲動

## ERP 對照

以 [ERP 資料模型](2026-11-10-erp-data-model-design.md) 為準：

- **主檔全系統一份**（§1 原則 1、§2.2）：網站是往來對象本身的屬性，放基本欄位；客戶開發、銷售、採購共用同一欄，不再各自貢獻。
- **基本欄位與貢獻欄位的判準**（§2.1 末段「基本欄位與貢獻欄位的判準」，同共用主檔 §5.4）：網站至少三個積木包用得到，其中採購與銷售、客戶開發不相干。
- 盤點重複主檔：本設計不新增模組或單據；全部 `*.app.json` 裡網址欄位只有這一個，沒有別的積木包另存網站。

外部對照 ⚠️ 依過去閱讀的理解，本輪未逐項查證：

- Odoo：`res.partner.website` 是往來對象本體欄位，客戶、供應商、聯絡人共用。本設計一致。
- SAP Business Partner：網址在一般資料（通訊資料）裡，與角色（客戶、供應商）無關。本設計一致。

## 宗旨檢查（`formwright-purpose-check`）

1. 機制還是政策：**通過**。網站是套件裡的欄位定義（資料），程式不加任何行為；客戶可在設計器改。
2. 寫死掃描：**不適用**（設計階段；實作只改套件 JSON、Demo 種子與測試，不改 `backend/src` 的平台程式，掃描應為零命中）。
3. 單一來源：**通過**。網站只在 `partner.app.json` 宣告一次；格式檢查仍只在 `UrlHandler`。
4. 兩個應用程式：**通過**。採購（供應商網站）與銷售、客戶開發（客戶網站）。
5. 空系統：**通過**。不開積木包時往來對象不存在，沒有影響（PWB-07）。
6. 套件只用定義組成：**通過**。只改套件檔，沒有積木包代碼分支。
7. ERP 對照：**通過**（上一節）。
8. 權限 fail closed、驗證不只在前端、沒有執行期 DDL：**通過**。權限沿用基本欄位的一般路徑與欄位權限；網址格式在後端 `UrlHandler` 驗證（PWB-04）；不建表。
9. 不限產業：**通過**。服務業（客戶官網）、貿易商（供應商型錄）、批量工廠（客戶與供應商）都用得到。

## 已知限制

1. 既有資料庫裡銷售 1.2.0 貢獻的網站值，升級時不搬到基本欄位（D-07）。只在有客戶前成立；有客戶後同類升格要另寫搬遷。
2. 既有資料庫升級後，往來對象上同時有基本的「網站」與銷售貢獻的舊「網站」兩欄（標籤相同）：升級只新增不刪除，要由管理員在設計器停用舊欄位才恢復一欄。舊欄位仍照原本的欄位權限（銷售查詢看不到）。全新開啟的資料庫只有一欄。沒有客戶，不另擋。
3. 潛在客戶沒有網站欄位，「轉客戶」不會帶網站（非目標，要另開票）。
4. 網址只檢查 `http://`、`https://` 開頭，不檢查網站是否存在。
5. 匯出時的代號別名（2026-12-01 審查後補）：升級後的資料庫匯出銷售積木包時，舊「網站」欄位的代號和基本欄位相同，匯出檔改用固定別名 `website_2`（通用規則：貢獻的欄位或選項代號撞到主檔基本代號時依欄位 Id 順序加 `_2`、`_3`…，欄位權限等引用一起改；停用的舊欄位也一樣）。升級比對仍用原代號。連帶限制：
   - 這份匯出檔匯入後會有基本「網站」與貢獻「網站」兩欄；如果拿它當**新版**匯入到之前裝過舊代號 `website` 版本的資料庫，更新頁會把 `website_2` 當新欄位、`website` 當新版移除（只影響匯出再匯入的自有積木包，內建積木包的更新來自內建目錄）。
   - 往來對象還沒升到 1.1.0 的資料庫匯出的銷售積木包仍帶 `website`，匯入到已有基本「網站」的系統會因代號撞名被擋；要先在來源端升級再匯出。

## 留給 builder

**影響範圍與檔案：**

- 套件：
  - `backend/apps/partner.app.json`：版號 `1.1.0`；`main` 區塊在 `email` 後加 `website`（D-01）。
  - `backend/apps/sales.app.json`：版號 `1.3.0`；貢獻 `fields` 刪 `website`、`fieldAccess` 刪 `partner/partner.website`（D-02）。兩個檔同一個 commit。
- Demo 種子：`backend/src/DynamicModules.Application/Dynamic/DemoService/Scenarios/MasterScenario.cs`（`m.Values` 加 `("website", …)`，D-06）、`.../Scenarios/EquipmentCareScenario.cs`（拿掉網站與 `site`，說明字串改「設定信用等級」）。
- 測試斷言（見現況盤點表）：`BuiltInMasterPackagesTests.cs`、`MesPackageTests.cs`、`MesMigrationEquivalenceTests.cs`、`BuiltInAppsMasterTests.cs`、`SalesPackageTests.cs`、`ProductionPackageTests.cs`、`EquipmentCareQualityScenarioTests.cs`（註解）。改前再 grep 一次 `網站\|website\|creditLevel` 確認沒有漏網。
- 新測試：PWB-02、03、04、07、08 放 `BuiltInAppsMasterTests`（或同檔新類 `PartnerWebsiteTests`）；PWB-09 放 `AppUpgradeMasterTests`；PWB-05 改 `ProductionPackageTests` 既有 PB4-29 段。
- 手冊與設計文件：D-08 列的段落。`docs/feature.md` 依 `.claude/rules/docs.md`「功能票升格」加一行並重算；roadmap 開段或併段由主控決定。
- 前端：不改（網址型別的顯示與輸入既有）。
- 官網 `site/`：不改（沒有寫到這個欄位）。
- 不需 migration。

**測試切法：**

- ApplicationTests（`--filter BuiltInMasterPackagesTests|MesPackageTests|MesMigrationEquivalenceTests|EquipmentCareQualityScenarioTests`）：PWB-01、Demo 斷言。
- WebAPITests（`--filter BuiltInAppsMasterTests|SalesPackageTests|ProductionPackageTests|AppUpgradeMasterTests`）：PWB-02～09。
- 端到端（`formwright-demo-verify`，四種寬度）：PWB-10。

**預估規模：** 套件 JSON 約 +12／−20 行、Demo 種子約 ±6 行、測試約 +120／−10 行、文件約 ±20 行，合計約 200 行。

**待澄清：** D-04 已由使用者 2026-12-01 確認（看得到）；「代為決定的事」不阻擋實作。

## 代為決定的事

1. **網站放在基本資料、Email 之後**（D-01）— 使用者行為類。推薦：放基本區塊、Email 後，不列在客戶／供應商檢視。理由：和電話、Email 同屬聯絡方式，排在一起好找；檢視欄位維持精簡。選錯代價：只是位置與列表欄，客戶可在設計器自己調，代價低。題目：「往來對象表單的『網站』要放在『基本資料』區塊的 Email 旁邊（所有積木包都看得到），還是留在『銷售』區塊（只開採購時供應商沒有網站可填）？」
2. **銷售查詢看得到客戶網站**（D-04）— 使用者行為類。推薦：看得到，只藏信用等級。理由：網站是公司公開資訊，基本欄位照一般權限；之前藏起來只因它是銷售貢獻欄位、跟著信用等級一起收。選錯代價：若使用者認為要藏，生管被放進「銷售查詢」時會多看到客戶官網，資訊外洩風險低；要藏可在欄位權限設 Hidden。題目：「只能查訂單的生管人員（銷售查詢）打開客戶『晨曦機械』時，要看得到它的網站 https://… 嗎？（信用等級仍然看不到）」
3. **所有有往來對象修改權的人都能改網站**（D-05）— 使用者行為類。推薦：照基本欄位一般權限，不另限。理由：手冊已寫明修改權涵蓋所有基本欄位；採購人員也要能填供應商網站。選錯代價：若只想讓主檔管理員改，採購、業務會改到對方填的網址；可由客戶在欄位權限收緊。題目：「採購人員能不能修改客戶『晨曦機械』的網站，還是只有主檔管理員能改？」
4. **Demo 每家往來對象都有網站**（D-06）— 使用者行為類。推薦：客戶與供應商都填虛構網址。理由：示範網站不只是銷售在用，供應商也有。選錯代價：Demo 資料略多，幾乎沒有代價。題目：「Demo 裡的供應商（例如五金行）也要填網站，還是只有客戶有網站？」
5. **版號 partner 1.1.0、sales 1.3.0**（D-03）— 技術類。推薦：兩個都升 minor。理由：加基本欄位、拿掉貢獻欄位都是升級比對看得到的變更，不升版既有安裝拿不到；不適用 #139「只改描述不升版」。選錯代價：不升版會讓已開啟的資料庫永遠停在舊結構；升 major 則誤示有破壞性變更。
6. **不搬遷銷售貢獻的網站值**（D-07）— 技術類。推薦：不搬。理由：還沒有客戶、Demo 每次重建；搬遷要寫一次性程式，之後就是死碼。選錯代價：若其實已有外部試用資料庫，升級後值留在銷售的舊欄位、新的基本欄位是空的，要重填並停用舊欄位；有客戶後這條前提失效。
7. **兩個套件檔同一個 commit**（限制）— 技術類。推薦：同 commit。理由：基本欄位與貢獻欄位同代號會被套件驗證擋（§5.4 撞名第 1 點），分開提交中間那個 commit 的目錄載入會失敗。選錯代價：中間 commit 測試全紅、bisect 失效。
