# 模組設定並行存檔設計

票號：#162 · 狀態：草稿 · 2026-11-30

## 起因

模組編輯頁的「模組設定」（名稱、圖示、選單分區、記錄標題欄位、標題樣板、任務開關）每個欄位離開即存，但後端只有整份覆蓋的 `PUT /api/v3/dynamic/modules/{key}`：沒送或送 null 的欄位會被清空。前端因此每次都要用「目前已知的最新值」組出整份內容（#155 的頁內排隊與暫存值）。#155 複審（2026-11-29）指出頁內排隊擋不住的三種情境：

1. 同一模組在兩個瀏覽器分頁各自編輯：分頁 A 改圖示，分頁 B 畫面上還是舊圖示，B 改名稱時整份送出，把 A 的圖示蓋回舊值。
2. 存檔送出中離頁再進來：舊頁面還沒送完的存檔與新頁面的存檔並行，舊值可能晚到蓋掉新值。
3. HTTP client 沒有逾時：某次存檔永遠不回時，同頁後續存檔一直排隊，畫面看起來沒存。

票的建議方向二選一：預期版本（樂觀並行，衝突回 409），或部分更新語意（未提供欄位＝不改）。屬公開契約變更。

## 現況盤點（2026-11-30，main `925e4a5d`）

| 位置 | 現況 |
|---|---|
| `backend/src/DynamicModules.Application/Dynamic/ModuleService/Commands/UpdateModule/UpdateModuleRequest.cs:11-12` | `UpdateModuleRequest(Key, Name, Icon, Section, TitleFieldId, TitleTemplate, TasksEnabled)`；只有 `TasksEnabled` 是「null＝不改」，其餘 null＝清空 |
| `…/UpdateModule/UpdateModuleHandler.cs:21-70` | 讀模組 → 名稱必填 → 標題變更時的唯讀、流水帳、待簽核、固定記錄守衛 → 標題欄位與樣板檢查 → `:59-67` 全部欄位指定 → `:68` `TouchVersion` → commit |
| `…/UpdateModule/UpdateModuleValidator.cs:10-14` | 名稱（`ValidModuleName`）、分區（`ValidModuleSection`） |
| `backend/src/DynamicModules.WebAPI/Controllers/v3/Dynamic/ModulesController.cs:25-26, 43-46` | `UpdateModuleBody` 與 `[HttpPut("modules/{key}")]` |
| `backend/src/DynamicModules.Domain/Entities/Dynamic/Module.cs:26, 66-70` | `Version`（int）由 `TouchVersion` 加一；**不是** concurrency token |
| `TouchVersion` 呼叫端 | 25 個檔：加欄位、改欄位、排序、選項、區塊、規則、狀態機、開關積木包、升級、語系文字、流水帳…都會加版本 |
| `…/ModuleService/Data/ModuleResponses.cs:10, 15` | 回應帶 `Version` |
| `…/AppService/Upgrade/AppUpgrader.cs:353`、`…/TemplateService/TemplateInstantiator.cs:243` | 內部以 MediatR 送整份 `UpdateModuleRequest`（套件升級、範本建立），值來自套件，本身就是整份語意 |
| MCP | `McpService/Tools/Write/` 沒有改模組設定的工具 |
| 後端測試 | 23 處直接打 `PUT modules/{key}`（`ModulesApiTests` 12、`TitleTemplateApiTests` 3、`AppTaskToggleTests` 2、Phase4/6/7 驗收、`TemplateExportTests`、`ClosedDefinitionTests`、`AutoNumberApiTests` 各 1） |
| 既有樂觀並行 | 記錄 `RowVersion`（`UpdateRecordHandler.cs:40`）、檢視 `RowVersion`（`TaskViewHandlers.cs:164`）、任務 `expectedVersion`（`TaskBoardHandlers.cs:229-230`）；衝突一律 `ServiceResult.Stale()` → 409 `code: "stale"`、`MessageText.Stale`；EF 例外由 `WebAPI/Errors/ConcurrencyExceptionHandler.cs` 轉 409 |
| 既有部分更新 | `PATCH tasks/{id}`（`TasksController.cs:41-43`）收原始 `JsonElement`，`TaskEditParser.cs:7-18`：沒送不改、送 null 清除 |
| `frontend/src/pages/system/dynamic-modules/ModuleEditorPage.vue:236-279` | 頁內 `saves` 陣列＋`queue` Promise 串行；`putModule` 用快取＋暫存 patch 疊出整份送 PUT；`:269` 「離頁後排隊中的照樣送完」 |
| `frontend/src/services/api/dynamic-api.ts:352-353` | `updateModule(key, body)` → `http.put` |
| `frontend/src/services/api/http.ts:30` | `axios.create({ baseURL })`，沒有 `timeout`；逾時（`ECONNABORTED`／`ETIMEDOUT`）已會轉成 `status 0, code 'network'`（`http.vitest.spec.ts:144-147`） |
| `frontend/src/boot/tanstack-query.ts:5` | `refetchOnWindowFocus: false`：切回分頁不會自動重抓，分頁 B 的畫面可以一直是舊值 |
| `frontend/src/application/dynamic/queries/modules-queries.ts:38-53` | `useDesignerMutation` 成功後讓 `['module', key]` 等查詢失效重抓 |
| git 歷史 | `65bbbddb` 曾把佇列搬到跟著 QueryClient 的 `module-save-queue.ts`（離頁重入排在舊的後面），`933170ab` 移除，註明改由 #162 處理 |

## 目標

1. 兩個分頁改**不同**欄位，兩邊的修改都留下（情境 1）。
2. 離頁再進來，新頁面的存檔排在舊頁面未送完的存檔後面（情境 2）。
3. 存檔不回應時有上限，逾時後通知使用者、重抓伺服器值、後續存檔不再卡住（情境 3）。
4. 既有 API 呼叫端（腳本、測試、內部升級）不必跟著改。

## 限制

- 不加 migration 以外的必要條件：最好完全不改資料表。
- 權限、稽核、守衛與現在的 `PUT` 一致（設計器 Edit、主檔設計守衛、`module.update` 稽核）。
- 驗證不只在前端（鐵則 5）。

## 做法比較

| | A. 預期版本（樂觀並行 409） | B. 部分更新（PATCH，沒送＝不改） |
|---|---|---|
| 情境 1 不同欄位 | 擋下（409），但使用者要重新載入、重打 | **兩邊都留下**，不打擾使用者 |
| 情境 1 同一欄位 | 擋下後送的 | 後送的生效（最後寫入者勝） |
| 誤判衝突 | 嚴重：`Module.Version` 由 25 個操作加一，同頁剛加欄位、或別的分頁在改規則，改名稱就 409；要避免得另開「設定版本」欄位（migration） | 無 |
| 同頁連續存檔 | 每次要拿上一次回應的版本，排隊邏輯更複雜 | 每次只送自己那欄，不必疊整份 |
| 情境 2 離頁重入 | 舊存檔晚到會 409，新頁面才知道 | 仍要排隊（同一欄位的舊值晚到）；改成跨頁佇列即可 |
| 衝突畫面 | 要設計「重新載入、你剛打的字怎麼辦」 | 不需要 |
| 契約影響 | 改 `PUT` 主體（多一個必填版本）會破壞 23 處測試與外部呼叫端；做成選填則前端以外沒保護 | 新增 `PATCH`，`PUT` 不動 |
| 對照先例 | 記錄、檢視、任務都有 | 任務 `PATCH` 有 |

A 適合「整筆資料要一致」的東西（記錄的值彼此有關聯、要整筆看過才能改）；模組設定是六個互不相干、離開即存的獨立設定，衝突幾乎都是不同欄位，A 會把它們全部變成使用者要處理的錯誤。B 剛好消掉這類衝突，剩下的同欄位競爭用最後寫入者勝，與一般線上文件、Odoo 表單欄位的行為一致。

也評估過「B＋選填 `expectedVersion`」：前端不會送（理由同上的誤判），只是替外部呼叫端多一個沒人用的選項，屬投機性功能，不做。

## 決定

- **D-01 新增 `PATCH /api/v3/dynamic/modules/{key}`，部分更新語意；前端模組設定改用它。** 沒送的鍵不改，送 null 代表清除（`name` 不能 null）。`PUT` 保留整份覆蓋、行為與回應不變（D-06）。
- **D-02 PATCH 主體（JSON 物件，鍵小寫開頭）：**

  | 鍵 | 型別 | null | 備註 |
  |---|---|---|---|
  | `name` | `I18nText`（語系→字串） | 400 | 驗證同 `ValidModuleName(isNew: false)` |
  | `icon` | string | 清除（用預設圖示） | |
  | `section` | `I18nText` 或字串（沿用 `I18nTextOrStringJsonConverter` 的兩種寫法） | 清除（不分區） | 驗證同 `ValidModuleSection` |
  | `titleFieldId` | 整數 | 清除；啟用中的模組回 400（沿用「啟用中的模組必須有記錄標題欄位」），關閉中的模組先被唯讀守衛擋下回 409（同 PUT） | |
  | `titleTemplate` | string | 清除（不用樣板） | 檢查同現在 |
  | `tasksEnabled` | bool | 400（不能清除） | |

  - 主體不是物件 → 400，錯誤鍵 `body`，訊息 `MessageText.ModulePatchNotObject`。
  - 有表外的鍵 → 400，錯誤鍵就是那個鍵，訊息 `MessageText.ModulePatchUnknownKey`（打錯字不能靜默變成「什麼都沒改」）。
  - 型別錯（例如 `tasksEnabled: "yes"`、`name: null`）→ 400，錯誤鍵是那個鍵，訊息 `MessageText.ModulePatchBadType`。
  - 空物件 `{}` → 200、不加版本、不寫稽核（沒有變更）；回應同成功。
  - 錯誤鍵大小寫：PATCH 用小寫開頭（與任務 PATCH 一致），守衛與檢查原本回的 `Name`、`TitleFieldId`、`TitleTemplate`、`Section` 在 PATCH 也改回小寫開頭；前端 `fail(e, ['Name'])` 這類比對改成新鍵（見留給 builder）。
- **D-03 只寫送來的欄位。** handler 只對 patch 裡有的欄位指定屬性，EF 只更新那幾欄（加 `Version`、修改者、修改時間）；所以兩個幾乎同時的 PATCH 改不同欄位，值不會互蓋。標題重寫（`titleChanged`）以「送來的值，沒送就用目前值」判斷。
- **D-04 回應：** 200，主體同 `PUT`（`ModuleSummary`，含新的 `version`）。404 `ModuleNotFound`、403 沿用設計器權限、400 欄位錯誤、409 沿用既有守衛（唯讀、流水帳、待簽核、固定記錄）。
- **D-05 權限與稽核：** `PatchModuleRequest` 實作與 `UpdateModuleRequest` 相同的介面：`ITransactionalRequest`、`IDesignerRequest`（`PermissionAction.Edit`）、`IMasterDesignRequest`（`ModuleKey`）、`IAuditedRequest`（`module.update`，同一個動作代碼，稽核查詢不必改）。沒權限 fail closed。
- **D-06 `PUT` 不動。** 外部呼叫端、23 處測試、套件升級與範本建立（它們本來就要整份）照舊；`PUT` 的 XML 註解寫明「整份覆蓋；並行編輯請用 PATCH」，Swagger 自動帶出。兩者共用同一段套用邏輯（TD-01），規則只寫一份。
- **D-07 前端只送改到的那一欄，取消整份疊值。** `putModule` 送 `save.patch` 本身；`overlay` 只留給畫面判斷「值有沒有變」（`latest()`），不再用來組請求。
- **D-08 跨頁排隊：** 佇列從頁面元件搬到模組層級的 `Map<模組鍵, Promise>`（跟著 QueryClient，比照 `65bbbddb` 的 `WeakMap<QueryClient, …>` 做法），離頁再進來的新存檔排在舊的後面；同一模組一次送一個。暫存 patch 仍留在頁面（只用來比對，不跨頁）。
- **D-09 存檔逾時 30 秒。** `patchModule` 呼叫帶 axios `timeout: 30000`（只這支，不改全域）。逾時後：
  - 佇列放行下一筆（下一筆照送，不等那筆）。
  - 不重送：伺服器可能已經存了。改成讓 `['module', key]` 失效重抓，畫面以伺服器為準。
  - 通知（warning，`multiLine`）：`designer.saveUncertain`「模組設定儲存逾時，不確定是否已存好；已重新載入目前的設定，請確認」。
  - 名稱欄位：沿用失敗分支，打過的語系留在草稿（`nameDirty`），重抓不蓋掉；使用者看了不對再離開欄位就會重送。
- **D-10 同一欄位在兩個分頁都改：最後存的生效，不提示。** 先存的那個分頁在它下一次任何存檔成功後（`useDesignerMutation` 會重抓），畫面就換成伺服器的值。
- **D-11 不自動偵測別的分頁的修改。** 不開 `refetchOnWindowFocus`、不輪詢；分頁 B 的畫面可能是舊的，但因 D-01 只送改到的欄位，舊畫面不會再把舊值寫回去。

### 可寫死清單（新增，列給使用者看）

- 存檔逾時 30 秒（技術限制：判斷「請求掛住」的網路參數，與業務無關，不做成設定）。只在前端一處常數（`dynamic-api.ts`，`MODULE_SAVE_TIMEOUT_MS`）。
- PATCH 可接受的鍵清單（格式限制，等於 API 契約本身）。

## 驗收

### MSC-01 PATCH 只改送來的欄位（D-01、D-03） [api]
#### 前置條件
- 草稿模組 `msc-a`：名稱「設備」、圖示 `build`、分區「維護」、任務開關 true
#### 步驟
1. `PATCH modules/msc-a` 主體 `{ "icon": "settings" }`
2. `GET modules/msc-a`
#### 預期
- 步驟 1 回 200，回應 `version` 比原本多 1
- 步驟 2 名稱「設備」、分區「維護」、任務開關 true 都沒變，圖示 `settings`

### MSC-02 送 null 清除、name 不能 null（D-02） [api]
#### 步驟
1. `PATCH modules/msc-a` `{ "section": null, "icon": null }`
2. `PATCH modules/msc-a` `{ "name": null }`
3. `PATCH modules/msc-a` `{ "tasksEnabled": null }`
#### 預期
- 步驟 1 回 200，分區、圖示都清空
- 步驟 2 回 400，`errors.name` 是 `ModulePatchBadType` 的請求語系文字
- 步驟 3 回 400，`errors.tasksEnabled` 同上

### MSC-03 不認得的鍵、非物件主體（D-02） [api]
#### 步驟
1. `PATCH modules/msc-a` `{ "icn": "settings" }`
2. `PATCH modules/msc-a` 主體 `[]`
3. `PATCH modules/msc-a` `{}`
#### 預期
- 步驟 1 回 400，`errors.icn` 是 `ModulePatchUnknownKey`，模組沒變
- 步驟 2 回 400，`errors.body` 是 `ModulePatchNotObject`
- 步驟 3 回 200，`version` 不變，稽核沒有新的 `module.update`

### MSC-04 守衛與 PUT 一致（D-04、TD-01） [api]
#### 前置條件
- 啟用中模組 `msc-b` 有記錄、標題欄位是「編號」；另一個關閉中的模組 `msc-c`
#### 步驟
1. `PATCH modules/msc-b` `{ "titleFieldId": null }`
2. `PATCH modules/msc-c` `{ "titleTemplate": "{<編號欄位 Id>}" }`
3. `PATCH modules/msc-c` `{ "name": { "zh-TW": "新名稱" } }`
#### 預期
- 步驟 1 回 400，`errors.titleFieldId`「啟用中的模組必須有記錄標題欄位」
- 步驟 2 回與 `PUT` 相同的唯讀守衛錯誤（狀態碼、訊息相同）
- 步驟 3 回 200（不動標題的設定照常可改）

### MSC-05 權限 fail closed（D-05） [api]
#### 步驟
1. 以沒有設計器 Edit 權限的使用者 `PATCH modules/msc-a` `{ "icon": "x" }`
2. 以主檔設計受限的使用者 `PATCH` 共用主檔模組（照 `IMasterDesignRequest` 既有測試的設定）
#### 預期
- 兩步都回 403，模組沒變

### MSC-06 兩個分頁改不同欄位都留下（目標 1、D-07、D-11） [ui]
#### 前置條件
- 設計者在兩個瀏覽器分頁開同一個模組 `msc-a` 的編輯頁
#### 步驟
1. 分頁 A 把圖示改成「齒輪」
2. 分頁 B（畫面仍是舊圖示）把名稱改成「設備主檔」，離開欄位
3. 兩個分頁都重新整理
#### 預期
- 兩個分頁都顯示名稱「設備主檔」、圖示「齒輪」
- 步驟 2 存好後分頁 B 的圖示自動換成「齒輪」（存檔成功會重抓）

### MSC-07 兩個分頁改同一欄位，後存的生效（D-10） [ui]
#### 步驟
1. 分頁 A 把分區改成「生產」，離開欄位
2. 分頁 B 把分區改成「品管」，離開欄位
3. 分頁 A 把圖示改成任一個
#### 預期
- 沒有任何衝突提示
- 步驟 3 後分頁 A 的分區顯示「品管」

### MSC-08 離頁再進來，新值不被舊值蓋回（目標 2、D-08） [ui]
#### 前置條件
- 用瀏覽器開發工具把 `PATCH modules/*` 節流到 5 秒回應（或 vitest 以延遲的 mock 模擬）
#### 步驟
1. 名稱改成「甲」，離開欄位，立刻回模組清單
2. 再進同一模組，名稱改成「乙」，離開欄位
3. 等兩個請求都回來後重新整理
#### 預期
- 網路面板上「乙」的請求在「甲」回來之後才送出
- 重新整理後名稱是「乙」

### MSC-09 存檔逾時（目標 3、D-09） [ui]
#### 前置條件
- vitest：`patchModule` 的 mock 第一次永遠不回、交給 axios 逾時（假時鐘推進 30 秒）；或本機用開發工具把請求擋住
#### 步驟
1. 名稱改成「甲」，離開欄位
2. 30 秒內把圖示改成「齒輪」
3. 推進到 30 秒
#### 預期
- 30 秒前只送出第一個請求；30 秒時出現通知「模組設定儲存逾時，不確定是否已存好；已重新載入目前的設定，請確認」
- 通知後圖示的請求才送出並成功
- 模組重抓一次；名稱欄位仍顯示「甲」（草稿保留）

### MSC-10 PUT 行為不變（D-06） [api]
#### 步驟
1. 跑既有 `ModulesApiTests`、`TitleTemplateApiTests`、`AppTaskToggleTests`
2. `PUT modules/msc-a` 只帶 `name`（其餘不帶）
#### 預期
- 步驟 1 全部通過、不改測試
- 步驟 2 回 200，圖示、分區、標題樣板被清空（整份覆蓋，同現在）

### MSC-11 多語訊息（D-02） [api]
#### 步驟
1. 以 `X-Locale: en-US`、`th`、`vi` 各送一次 MSC-03 步驟 1
#### 預期
- `errors.icn` 依序是三個語系的 `ModulePatchUnknownKey` 文字，含鍵名 `icn`

### MSC-12 四種寬度（有畫面改動） [ui]
#### 步驟
1. 在 390、820、1366、1920 寬度觸發 MSC-09 的逾時通知
#### 預期
- 通知完整可讀、不橫向捲動

## ERP 對照

不適用於 [ERP 資料模型](2026-11-10-erp-data-model-design.md) 的主檔、單據規則：這是設計器的平台機制，不碰業務資料。與資料模型唯一的關係是「主檔全系統一份」：共用主檔模組（往來對象、品項）的設定會被多個積木包的設計者同時打開，正是情境 1 最容易發生的地方；PATCH 走同一個 `IMasterDesignRequest` 守衛，不放寬主檔設計權限。

外部對照 ⚠️ 依過去閱讀的理解，本輪未查證：Odoo 的模型設定表單是整筆存（有 `__last_update` 檢查並行），但它不是離開即存；離開即存的線上工具（例如共用試算表、文件的設定面板）普遍用欄位級最後寫入者勝，與本設計相同。

## 宗旨檢查（`formwright-purpose-check`）

1. 機制還是政策：**通過**。部分更新、排隊、逾時都是平台機制；沒有業務政策。
2. 寫死掃描：**不適用**（設計階段）。預定可寫死：逾時 30 秒（技術限制）、PATCH 鍵清單（格式），已列「可寫死清單」。
3. 單一來源：**通過**。守衛與套用邏輯 PUT、PATCH 共用一份（TD-01）；逾時常數只在前端一處，後端沒有對應值。
4. 兩個應用程式：**通過**。所有模組都用模組設定，與應用程式無關。
5. 空系統：**通過**。不開任何應用程式時，自建模組照樣用 PATCH。
6. 套件只用定義組成：**通過**。套件升級、範本建立仍走整份 `UpdateModuleRequest`，沒有替特定套件開分支。
7. ERP 對照：**通過**（上一節，判定不適用並說明關係）。
8. 權限 fail closed、驗證不只在前端、沒有執行期 DDL：**通過**。權限介面同 PUT；鍵、型別、守衛在後端驗；不建表、不加 migration。
9. 不限產業：**通過**。與產業無關。

## 已知限制

1. 同一欄位在兩個分頁都改，後存的生效、不提示（D-10）；名稱的多個語系是同一欄位，分頁 A 改英文、分頁 B 改繁中，後存的那個分頁會把它畫面上的另一語系一起送出（`name` 是整個 `I18nText`）。要做到語系級合併得把 `name` 拆成逐語系 patch，本輪不做。
2. 分頁 B 的畫面在它自己存檔前不會更新別的分頁的修改（D-11）。
3. 兩個 PATCH 在毫秒級同時送達時，`Version` 加一可能只算一次（兩邊都讀到 N、寫 N+1）；欄位值不受影響（D-03）。`Version` 只用於顯示與預覽快取鍵，影響可忽略。
4. 逾時只套在模組設定這支；其他設計器存檔（欄位、區塊、規則）仍沒有逾時，必要時另開票。
5. 逾時後不重送，若伺服器其實沒收到，使用者要依通知自己確認並再存一次。
6. `PUT` 仍是整份覆蓋，外部呼叫端並行使用時風險同現在（API 註解寫明）。

## 留給 builder

**影響範圍與檔案：**

- Application：
  - 新增 `Dynamic/ModuleService/Commands/PatchModule/PatchModuleRequest.cs`（`PatchModuleRequest(string Key, JsonElement Patch)`，介面同 D-05）、`PatchModuleHandler.cs`、`ModulePatchParser.cs`（比照 `TaskService/TaskEditParser.cs`：回 `ModuleSettingsChange` 與錯誤字典）。
  - TD-01：把 `UpdateModule/UpdateModuleHandler.cs:25-69` 的守衛與套用抽成 `ModuleService/ModuleSettingsApplier.cs`，輸入 `ModuleSettingsChange`（每欄一個「有沒有送」＋值；PUT 對映成六欄全送，`TasksEnabled` null 仍是沒送）。`UpdateModuleHandler` 與 `PatchModuleHandler` 都呼叫它；名稱與分區的驗證在 applier 內跑（PATCH 沒有 FluentValidation 的強型別請求可掛，`UpdateModuleValidator` 保留給 PUT，兩邊呼叫同一組檢查函式）。
  - 錯誤鍵：applier 接一個鍵名對映（PUT 用 `Name`/`TitleFieldId`/`TitleTemplate`/`Section`，PATCH 用小寫開頭），訊息文字同一份。
  - `Common/MessageText.cs`：新增 `ModulePatchNotObject`「請求內容必須是物件」、`ModulePatchUnknownKey`「不認得的設定：{0}」、`ModulePatchBadType`「{0} 的格式不正確」四語（zh-TW、en-US、th、vi）。
- WebAPI：`Controllers/v3/Dynamic/ModulesController.cs` 加 `[HttpPatch("modules/{key}")] Patch(string key, [FromBody] JsonElement body)`；`Update` 加 XML 註解（D-06）。
- 前端：
  - `services/api/dynamic-api.ts`：新增 `patchModule(key, patch: ModulePatch)` → `http.patch(…, patch, { timeout: MODULE_SAVE_TIMEOUT_MS })`；`ModulePatch` 型別裡可清除的鍵允許 `null`（`icon`、`section`、`titleFieldId`、`titleTemplate`）。`updateModule` 若無其他呼叫端就移除（目前只有 `ModuleEditorPage.vue`）。
  - 新增 `application/dynamic/module-save-queue.ts`（只放跨頁佇列：`WeakMap<QueryClient, Map<string, Promise<unknown>>>`，D-08；不放暫存值）。
  - `pages/system/dynamic-modules/ModuleEditorPage.vue:236-279`：`putModule` 改送 `save.patch`（D-07）、改接跨頁佇列、逾時分支（`status 0`、`code 'network'` 且 `e.message` 含 timeout，或在 `patchModule` 內把 `ECONNABORTED` 逾時包成 `code: 'timeout'`——擇一，建議後者，`http.ts` 的 `toApiError` 補 `timeout` 判斷並保留「也算網路失敗」語意）；清除改送 `null`（目前靠「`undefined` 從 JSON 消失」清空分區，`:384` 的註解跟著改）；`fail(e, ['Name'])` 等錯誤鍵改小寫開頭。
  - 四語 `shared/i18n/<code>/ui.json` 的 `designer.saveUncertain`。
- 手冊 `docs/manual.md`：模組設定一節補「兩個分頁可同時改不同設定；同一設定以最後存的為準；存檔超過 30 秒會提示重新確認」。
- 不需 migration、不改 Demo 種子（交付說明寫「無可示範」以外的部分：MSC-06、07 可在 Demo 上手動示範，不需新資料）。

**測試切法：**

- Application 單元：`ModulePatchParser`（沒送、null、型別錯、未知鍵、非物件、section 字串與物件兩種寫法）。
- 整合（WebAPITests，新 `ModulePatchApiTests`）：MSC-01～05、10、11；另加「兩個 PATCH 改不同欄位依序送，兩欄都留下」與「PATCH 與 PUT 對同一守衛回同樣的狀態碼與訊息」。
- 前端 vitest（窄範圍 `--maxWorkers=2`）：`ModuleEditorPage.vitest.spec.ts` 改斷言送出的主體只含那一欄；MSC-08（兩個頁面實例共用佇列）、MSC-09（假時鐘逾時、佇列放行、重抓、通知、名稱草稿保留）；`http.vitest.spec.ts` 補逾時 `code`。
- 端到端（`formwright-demo-verify`，390、820、1366、1920）：MSC-06、07、12。

**待澄清：** 無。

## 實作回填（2026-12-01，#162）

- 關閉中的模組清除記錄標題欄位回 409 不是 400：清除會重寫既有記錄標題，唯讀守衛排在標題欄位檢查之前，PATCH 與 PUT 同一套順序（D-02 表格已更正）。
- 逾時的判斷放在 `http.ts` 的 `toApiError`：回 `code: 'timeout'`，訊息同網路失敗；`isNetworkFailure` 把 `network` 與 `timeout` 都算網路失敗（登入頁使用）。目前只有模組設定存檔設了逾時。
- 空物件 `{}` 不寫稽核：`AuditContext.Skip()`。
- 分區與標題樣板有自己的輸入草稿，伺服器值沒變時重抓不會帶動；逾時重抓後由頁面把該項草稿設回伺服器值（之後又改過同一項的不動，含還在輸入、尚未離開欄位的）。正在輸入的分區與標題樣板草稿，任何重抓都不蓋掉（以輸入修改序號判斷）。
- 名稱與分區的格式檢查沿用 `ValidModuleName`、`ValidModuleSection`，由 `ModuleSettingsApplier` 呼叫。

## 代為決定的事

1. **改用部分更新（PATCH），不做預期版本 409** — 使用者行為類。推薦：PATCH。理由：模組設定六個欄位互不相干、離開即存，409 會把「兩個分頁改不同欄位」變成要重新載入、重打的錯誤，且 `Module.Version` 被 25 種設計操作加一，誤判很多。選錯代價：選 409 後設計者常被「資料已被其他人修改」打斷，要另加設定版本欄位與衝突畫面。
   題目：你在分頁 A 改了模組圖示，同時在分頁 B 改模組名稱；你要兩個都自動留下（推薦），還是 B 存檔時跳「資料已被其他人修改，請重新載入」讓你重來？
2. **同一欄位兩個分頁都改，後存的生效、不提示（D-10）** — 使用者行為類。推薦：不提示。理由：與離開即存的線上工具一致；要提示就得回到版本比對，代價同上。選錯代價：做提示會多一層衝突處理與誤報。
   題目：同一個模組，同事把選單分區改成「生產」，你稍後在另一個畫面改成「品管」；你接受直接以「品管」為準、沒有任何提示（推薦）嗎？
3. **存檔 30 秒沒回應就通知「不確定是否已存好」並重新載入，不自動重送（D-09）** — 使用者行為類。推薦：30 秒、通知＋重抓、不重送。理由：伺服器可能已經存了，重送會讓順序更亂；重抓讓畫面以伺服器為準。選錯代價：一直等會讓後面的設定都卡住；自動重送可能在網路恢復時把較舊的值寫回去。
   題目：你改了模組名稱，網路卡住 30 秒還沒存好；你要系統跳出「儲存逾時，不確定是否已存好，已重新載入，請確認」讓你檢查（推薦），還是一直等它回應？
4. **不自動偵測別的分頁的修改（D-11）** — 使用者行為類。推薦：不偵測。理由：PATCH 後舊畫面不會寫回舊值，偵測只是顯示問題；開視窗聚焦重抓會影響全站查詢行為。選錯代價：開了會讓所有頁面切回分頁時都重抓，增加請求與打字中被重繪的風險。
   題目：你在分頁 A 改了圖示，切到分頁 B 時 B 還顯示舊圖示，直到你在 B 存任何一個設定或重新整理才更新；這樣可以嗎（推薦），還是要切回分頁就自動更新？
5. **`PUT` 保留整份覆蓋、不加必填版本（D-06）** — 技術類。推薦：保留。理由：23 處測試、套件升級、範本建立與外部腳本都依賴整份語意；前端換 PATCH 就解決票上的情境。選錯代價：改 PUT 會一次破壞所有呼叫端。
6. **PATCH 遇到不認得的鍵回 400（D-02）** — 技術類。推薦：400。理由：打錯鍵靜默變成「沒改」最難察覺；任務 PATCH 沒有未知鍵檢查，這裡較嚴。選錯代價：忽略未知鍵時，外部腳本拼錯鍵會以為存好了。
7. **PATCH 的錯誤鍵用小寫開頭（與任務 PATCH 一致），PUT 維持原本大寫開頭** — 技術類。推薦：如此。理由：沿用最近的 PATCH 先例，PUT 不破壞相容。選錯代價：混用時前端錯誤對不到欄位，訊息只會出現在通知。
8. **跨頁佇列跟著 QueryClient（D-08），暫存值不跨頁** — 技術類。推薦：如此。理由：PATCH 後不必疊整份，只要保證同一模組的請求順序；`65bbbddb` 已驗證過這個掛法。選錯代價：佇列留在頁面內，離頁重入時同一欄位的舊值仍可能晚到。
9. **守衛與套用抽成 `ModuleSettingsApplier`，PUT、PATCH 共用（TD-01）** — 技術類。推薦：抽出。理由：單一來源，避免兩份守衛分歧。選錯代價：PATCH 內部轉送 `UpdateModuleRequest` 會重跑交易、權限、稽核行為兩次；複製一份則守衛日後只改到一邊。
10. **逾時只加在模組設定這支，不改全域 axios** — 技術類。推薦：只這支。理由：票的範圍；全域逾時會影響上傳、匯出等長請求。選錯代價：全域加會讓大檔上傳、報表匯出被誤斷。
