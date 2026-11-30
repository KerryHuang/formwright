# 必填規則自訂訊息設計

票號：#181 · 狀態：已實作（2026-12-01） · 2026-11-30

## 起因

規則種類「必填」（條件式必填，`kind: required`）在設計器、積木包、API 都看得到 `message` 欄位，但核心從來不用它：存檔被擋時一律顯示「此欄位必填」。使用者看不出這次為什麼必填。

例：品質管理「檢驗紀錄」的規則「結果是不合格或特採時，處置說明必填」，原本在品質檢驗範本裡帶了四語訊息，從沒顯示過。pb4 併入品質管理積木包時把這條規則的 `message` 改成 null（commit 52ec867c），[pb4 設計](2026-11-29-pb4-maintenance-quality-design.md) PB4-15 的預期改成「此欄位必填」，缺口留給本票。

票的要求：必填規則可以帶自己的訊息，存檔被擋時欄位顯示規則的訊息。範圍是平台機制：後端規則引擎與存檔驗證、前端規則引擎、`shared/rule-cases.json`、積木包開啟與同版比對、規則設計器的訊息輸入。

## 現況盤點（2026-11-30，main `925e4a5d`）

| 位置 | 現況 |
|---|---|
| `backend/src/DynamicModules.Domain/Entities/Dynamic/Rule.cs:16` | `Rule.MessageI18n`（`I18nText?`），JSON 欄位（`RuleConfiguration.cs:25`），所有種類共用 |
| `backend/src/DynamicModules.Domain/Rules/RuleEngine.cs:46-48` | Required 成立時只把目標加進 `required`，不帶訊息；`:60-61` Validation 才把 `MessageI18n` 放進 `failed` |
| `backend/src/DynamicModules.Domain/Rules/RuleOutcome.cs:12-18` | 沒有必填訊息的欄位 |
| `backend/src/DynamicModules.Application/Dynamic/RecordService/RecordValueProcessor.cs:107-109` | 必填沒填一律 `rules.Messages.Get(rules.Locale, MessageText.Required)`；`:124-129` 驗證規則用 `message.Resolve(rules.Locale.Locale, rules.Locale.Fallbacks)` |
| `backend/src/DynamicModules.Application/Dynamic/RuleService/Commands/SaveRules/SaveRulesHandler.cs:52` | `MessageI18n = r.Kind == RuleKind.Validation ? r.Message : null`：必填規則的訊息存檔時丟掉；`:79-84` 只對驗證規則檢查訊息（`RequiredTextGuard`，`unclaimed` 配對舊值） |
| `backend/src/DynamicModules.Application/Dynamic/TemplateService/TemplateInstantiator.cs:567-579` | 積木包與範本開啟時把 `TemplateRule.Message` 原樣放進 `RuleInput`，再經 `SaveRulesHandler`（所以開啟時也被丟掉） |
| `backend/src/DynamicModules.Application/Dynamic/AppService/Upgrade/AppUpgrader.cs:408-412` | 升級套用規則組也走 `SaveRulesRequest` |
| `backend/src/DynamicModules.Application/Dynamic/TemplateService/TemplateExporter.cs:325-326` | 匯出帶 `r.MessageI18n`；同版比對（`UpgradeItems.cs:154-155` 的 `rules:<模組>` 整組序列化比對，`TemplateRule` 在 `AutoCompared`）拿套件的規則組和匯出的現況比，套件帶了必填訊息、資料庫是 null，同版就會出現差異——pb4 因此把訊息改成 null |
| `backend/src/DynamicModules.Application/Dynamic/TemplateService/TemplateValidator.cs:143-147` | 套件規則訊息只檢查語系格式（`CheckLocales`），不看種類 |
| `backend/src/DynamicModules.Application/Dynamic/ConversionService/Queries/GetConversionInputs/GetConversionInputs.cs:47-51` | 「轉換視窗要使用者補填哪些欄位」用**字串比對**：錯誤訊息含「此欄位必填」的欄位才列出。必填訊息一旦自訂，這裡會漏列 |
| `backend/src/DynamicModules.Application/Dynamic/SchemaService/Queries/GetModuleSchema/ModuleSchemaBuilder.cs:131-144` | schema 已把每條規則的 `MessageI18n` 送給前端（不分種類） |
| `backend/src/DynamicModules.Application/Dynamic/LocaleService/DesignData/DesignTextCatalog.cs:33,233-235` | 語系包的設計文字目錄收所有 `MessageI18n` 不是 null 的規則（不分種類），存了就能翻譯 |
| `frontend/src/domain/dynamic/rule-engine.ts:10-18,248-270` | `RuleState` 沒有必填訊息；只有 `failedValidations` 帶 `message` |
| `frontend/src/presentation/dynamic/build-zod-schema.ts:36-39` | 每個欄位 `zodFor(field, previous, required, t)`；`field-type-registry.ts:141-147` 必填空值一律 `t('dynamic.validation.required')` |
| `frontend/src/presentation/dynamic/rules/RuleEditorDialog.vue:95,102,144-146` | 訊息輸入框只在驗證規則顯示；送出只對驗證規則帶 `message` |
| `frontend/src/presentation/dynamic/designer/I18nTextInput.vue:9,13` | 已有 `optional` 屬性（必填語系不加 *、不驗證） |
| `shared/rule-cases.json` | `outcomes[].expected` 有 `hidden`、`required`、`readOnly`、`readOnlyAll`、`allowedOptions`、`failedValidations`（只比目標，不比訊息）；後端 `backend/tests/DynamicModules.DomainTests/Rules/SharedRuleCasesTests.cs:108-122`、前端 `frontend/src/domain/dynamic/rule-engine.vitest.spec.ts:35-58` 都跑 |
| 內建積木包 | `kind: required` 共 8 條（purchase 1、maintenance 1、sales 1、production 3、quality 2），`message` 全是 null；其他種類沒有帶訊息的 |
| 刪掉的品質檢驗範本（52ec867c 之前） | 兩條必填規則有四語訊息：「判定方式是數值時，單位必填」「結果是不合格或特採時，處置說明必填」 |
| `docs/manual.md` §4.1 規則表、`:871` | 只寫「驗證要填驗證訊息」；品質段寫「欄位顯示『此欄位必填』」 |

## 目標

1. 必填規則可帶多語訊息（選填）；條件成立、欄位沒填而存檔被擋時，前後端都在該欄位顯示規則的訊息。
2. 沒帶訊息時行為與現在完全相同（「此欄位必填」）。
3. 訊息隨設計器存檔、積木包開啟、升級、匯出、同版比對、語系包翻譯一路保留。
4. 品質管理積木包恢復那兩句訊息；PB4-15 改回預期規則訊息。

## 限制

- 鐵則 1、2：訊息是設計資料，不在程式裡寫任何模組的句子。
- 不加資料表、不加 migration（`MessageI18n` 已存在）。
- 前後端語意以 `shared/rule-cases.json` 為準，兩邊同一份案例。
- 不得讓轉換、匯入等依賴「必填錯誤」的流程因訊息改變而行為改變（現況的字串比對要換掉）。

## 做法比較

| 做法 | 說明 | 取捨 |
|---|---|---|
| A. 沿用 `Rule.MessageI18n`，引擎回「欄位 → 訊息」 | `RuleOutcome` 加 `RequiredMessages`，存檔驗證用它 | 不動資料結構與套件格式；匯出、語系包、同版比對自動跟上 |
| B. 欄位設定加 `requiredMessage` | 放在 `Field.Config` | 只能一句，和「為什麼這次必填」的條件脫鉤；條件式必填有多條規則時說不清 |
| C. 必填改成驗證規則 | 叫設計者改寫成「處置說明不是空的或結果是合格」的驗證規則 | 不用改核心，但必填的 `*` 標示、轉換補填、權限隱藏不檢查等必填語意都沒了 |

選 A。

## 決定

- **D-01 存放：** 必填規則的訊息存在既有的 `Rule.MessageI18n`。API 的 `RuleInput.message`、`RuleResponse.message`、schema 的 `rules[].message`、套件的 `rules[].message` 欄名與型別都不變（`I18nText`，語系 → 文字）。只有驗證與必填兩種規則存訊息；其他種類存檔時照舊丟成 null。
- **D-02 選填與留白：** 必填規則的訊息是選填。存檔時 `message` 為 null、缺鍵、或所有語系都是空白，一律存 null；有任何語系有字，存 `Compacted()` 後的值（去前後空白、去空語系）。
- **D-03 必填語系：** 有字時要通過 `RequiredTextGuard`（政策 `locale.requiredText`，開啟套件期間只要求繁中）：缺必填語系回 400，鍵 `rules[{i}].message`，訊息為 guard 的原句（例「訊息必須有繁體中文」）。舊值配對沿用 `unclaimed`（內容沒變就不重驗，政策調嚴不溯及既有）。驗證規則原本的訊息「驗證規則必須有訊息」不變。
- **D-04 引擎輸出：** `RuleOutcome` 加 `IReadOnlyDictionary<long, I18nText> RequiredMessages`。求值時依規則順序（`Sequence`），Required 規則成立且 `MessageI18n` 有字時，對它展開後的每個目標欄位 `TryAdd`——**同一欄位以規則順序第一條「成立且有訊息」的為準**。最後扣掉被隱藏的欄位（與 `required.ExceptWith(hidden)` 同步）。`Config.Required`（欄位本身必填）沒有訊息，不進字典。
- **D-05 存檔驗證的訊息選擇：** `RecordValueProcessor` 必填檢查改成：`RequiredMessages` 有這個欄位、且 `Resolve(rules.Locale.Locale, rules.Locale.Fallbacks)` 不是空字串，就用它；否則用 `MessageText.Required`。欄位同時是 `Config.Required`、又有成立的帶訊息規則時，**顯示規則的訊息**（規則訊息說明了原因，比通用句有用）。錯誤仍是 `errors[field.Key] = [一句]`，狀態碼 400，回應格式不變。明細列（`DetailWriter`）走同一個 `Process`，自動適用。
- **D-06 不提前顯示：** 訊息只在存檔被擋時顯示在欄位下方；欄位旁的 `*` 照舊，不把訊息當提示常駐。
- **D-07 前端引擎：** `RuleState` 加 `requiredMessages: Map<number, I18nText>`，語意同 D-04（規則陣列順序就是 schema 的 `Sequence, Id` 順序；`message` 至少一個語系有非空白文字才算有訊息）；`state.hidden` 刪 `required` 時一起刪。`zodFor` 加第五個參數 `requiredMessage?: string`，空值且必填時有它就用它、沒有就 `t(REQUIRED)`；`buildZodSchema` 傳 `resolveI18n(ruleState.requiredMessages.get(field.id), locale) || undefined`。表單、明細列（`detail-rows.ts`）、簽核可編輯欄位（`ApprovalEditableFields.vue`）都經 `buildZodSchema`，一處改全適用。
- **D-08 共用案例：** `shared/rule-cases.json` 每個 `outcomes[].expected` 加 `requiredMessages`（物件，欄位 Id 字串 → I18nText；沒有就是 `{}`），既有 53 筆全部補上 `{}`。兩邊測試讀不到這個鍵就讓案例失敗（不當成空物件），比對完整的語系 → 文字。新增案例見「測試切法」。
- **D-09 轉換補填不再比字串：** `RecordValueProcessor.Process` 與 `RecordCreator.ValidateAsync` 加選填參數 `ISet<string>? requiredMissing = null`，必填沒填時把 `field.Key` 加進去；`GetConversionInputs` 改傳一個 `HashSet<string>`，用它（而不是比對「此欄位必填」）決定要列哪些欄位。其他呼叫端不傳，行為不變。
- **D-10 套件：** 不升 `formatVersion`（`rules[].message` 本來就在格式裡）。`TemplateValidator` 在規則檢查加一條：`kind` 不是 `validation`、`required` 卻帶了有字的 `message`，回錯誤「{模組}: 規則 {n}：只有驗證與必填規則能帶訊息」（範本與套件共用，開啟、匯入都擋）；內建積木包與測試 fixture 目前沒有這種情形。這樣套件裡寫了訊息就一定存進資料庫，同版比對不會因為「訊息被丟掉」出現假差異。
- **D-11 內建積木包：** `quality.app.json` 兩條必填規則恢復原範本的四語訊息（「判定方式是數值時，單位必填」「結果是不合格或特採時，處置說明必填」，原文見 52ec867c 之前的 `quality-inspection.app.json`），版號不升（還沒有客戶，2026-11-29 起可直接改寫）。其他 6 條必填規則維持 null，不另寫訊息。
- **D-12 規則設計器：** `RuleEditorDialog.vue` 的訊息輸入框在「必填」也顯示，`I18nTextInput` 帶 `optional`、`multiline`，標籤 `designer.rules.requiredMessage`「必填時的提示訊息」，hint `designer.rules.requiredMessageHint`「留白時顯示『此欄位必填』」。送出時必填規則的 `message` 先 `compactI18n`，結果是空的就不送 `message` 鍵。從驗證切到必填（或反過來）時保留已輸入的訊息；切到其他種類，送出時不帶。驗證規則的輸入框、驗證與標籤不變（`designer.rules.message`「驗證訊息」）。四語 `shared/i18n/<code>/ui.json` 都加這兩個鍵。
- **D-13 權限：** 規則存檔權限不變（`SaveRulesRequest` 是設計者請求，`RequiredDesignerAction = Edit`，主檔走 `IMasterDesignRequest`）。訊息只在使用者看得到的欄位上顯示：被權限隱藏或無權寫入的欄位本來就不檢查必填（`Writable(f)`），不會露出訊息。
- **D-14 語系包：** 不用改程式；`DesignTextCatalog` 本來就收所有帶訊息的規則，必填訊息存進去後自動出現在語系包匯出、可以翻譯。

### 可寫死清單（新增，列給使用者看）

- 「只有驗證與必填規則能帶訊息」（D-10）：格式限制。
- 「同一欄位取規則順序第一條成立且有訊息的」（D-04）：合併語意，屬機制。
- 沒有訊息時的通用句「此欄位必填」：既有的 `MessageText.Required` 四語。

## 驗收

### RRM-01 設計器設定必填訊息（D-12） [ui]
#### 前置條件
- 以設計者登入；測試模組有下拉欄位「結果」（合格、不合格）與文字欄位「處置說明」
#### 步驟
1. 「規則」分頁按「新增」，種類選「必填」，條件「結果 等於 不合格」，目標「處置說明」
2. 「必填時的提示訊息（zh-TW）」填「不合格時要寫處置說明」，按「儲存」，再按「儲存規則」
3. 重新開啟這條規則
#### 預期
- 步驟 1 出現「必填時的提示訊息」輸入框，沒有 *，下方提示「留白時顯示『此欄位必填』」
- 步驟 3 訊息仍是「不合格時要寫處置說明」

### RRM-02 留白存成 null（D-02） [api]
#### 步驟
1. `PUT /modules/{key}/rules` 送一條必填規則不帶 `message`
2. 送一條必填規則 `message: {"zh-TW": "  ", "en-US": ""}`
3. 送一條顯示規則 `message: {"zh-TW": "x"}`
#### 預期
- 三次都回 200；回應裡三條規則的 `message` 都是 null

### RRM-03 有字但缺必填語系（D-03，反例） [api]
#### 前置條件
- 政策 `locale.requiredText` 是繁中
#### 步驟
1. 送一條必填規則 `message: {"en-US": "Need disposition"}`
#### 預期
- 400，`errors["rules[0].message"]` 是「訊息必須有繁體中文」，規則沒有寫入

### RRM-04 存檔被擋顯示規則訊息（D-05、D-07） [ui]
#### 前置條件
- RRM-01 的規則已存；以有新增權限的使用者登入
#### 步驟
1. 新增記錄，「結果」選不合格，「處置說明」留白，按「儲存」
2. 「結果」改合格，按「儲存」
#### 預期
- 步驟 1 處置說明下方顯示「不合格時要寫處置說明」，沒有存進去
- 步驟 2 存檔成功

### RRM-05 後端訊息與語系（D-05） [api]
#### 前置條件
- RRM-01 的規則，訊息另填 en-US「Disposition is required when failed」
#### 步驟
1. 直接 `POST records`（`X-Locale: zh-TW`），結果不合格、處置說明不給
2. 同樣請求但 `X-Locale: en-US`
3. 同樣請求但 `X-Locale: th`（規則訊息沒有 th）
#### 預期
- 都回 400，`errors[<處置說明的 key>]` 只有一句：步驟 1「不合格時要寫處置說明」、步驟 2「Disposition is required when failed」、步驟 3 依退回鏈取到的文字（不是空字串，也不是通用句）

### RRM-06 多條規則同一欄位（D-04） [api]
#### 前置條件
- 規則 1：必填、條件「數量 > 5」、目標「備註」、無訊息
- 規則 2：必填、條件「數量 > 3」、目標「備註」、訊息「數量大於 3 要寫備註」
- 規則 3：必填、條件「數量 > 1」、目標「備註」、訊息「數量大於 1 要寫備註」
#### 步驟
1. 新增記錄數量 10、備註不給
2. 數量 2、備註不給
3. 把規則 2、3 對調順序後，數量 10、備註不給
#### 預期
- 步驟 1「數量大於 3 要寫備註」（規則 1 沒訊息，跳過）
- 步驟 2「數量大於 1 要寫備註」
- 步驟 3「數量大於 1 要寫備註」

### RRM-07 欄位本身必填加規則訊息（D-05） [api]
#### 前置條件
- 「備註」欄位設定勾必填；另有必填規則「數量 > 5」目標備註、訊息「大量訂購要寫備註」
#### 步驟
1. 數量 1、備註不給
2. 數量 10、備註不給
#### 預期
- 步驟 1「此欄位必填」
- 步驟 2「大量訂購要寫備註」

### RRM-08 被隱藏的欄位不檢查（D-04） [api]
#### 前置條件
- RRM-01 的規則；另有顯示規則「結果 等於 合格」才顯示處置說明
#### 步驟
1. 結果不合格、處置說明不給，存檔
#### 預期
- 201（處置說明被隱藏，不必填，不出現訊息）

### RRM-09 轉換補填照常列出（D-09） [api]
#### 前置條件
- 一個轉換的目標模組有必填規則（條件永遠成立）目標「收件人」、訊息「請填收件人」，轉換沒有帶值到收件人
#### 步驟
1. 呼叫轉換的補填欄位查詢（`GetConversionInputs` 對應的 API）
#### 預期
- 回傳的欄位清單包含收件人的 key（和訊息改成自訂之前一樣）

### RRM-10 積木包開啟、同版比對、匯出（D-01、D-10、D-11） [api]
#### 步驟
1. 空資料庫開啟品質管理
2. 讀檢驗紀錄模組的規則
3. 拿品質管理套件跟自己比對（同版）
4. 匯出品質管理
#### 預期
- 步驟 2 處置說明那條必填規則的 `message` 是四語「結果是不合格或特採時，處置說明必填」…；檢驗項目的單位規則是「判定方式是數值時，單位必填」…
- 步驟 3 零差異（`AppUpgradeCompareTests.U1` 涵蓋所有內建積木包）
- 步驟 4 匯出檔兩條規則的 `message` 與套件原文相同

### RRM-11 其他種類帶訊息的套件被擋（D-10，反例） [api]
#### 步驟
1. 匯入一個套件，顯示規則帶 `message: {"zh-TW": "x"}`
#### 預期
- 400，錯誤含「只有驗證與必填規則能帶訊息」

### RRM-12 明細列的必填訊息（D-05、D-07） [ui]
#### 前置條件
- 明細模組有必填規則「數量 > 0」目標「單位」、訊息「有數量就要填單位」
#### 步驟
1. 表頭新增明細列，數量 3、單位留白，按「儲存」
#### 預期
- 該列單位顯示「有數量就要填單位」，整筆沒存

### RRM-13 語系包可翻譯必填訊息（D-14） [api]
#### 前置條件
- RRM-01 的規則（只有繁中）
#### 步驟
1. 匯出 en-US 語系包的設計文字
#### 預期
- 有這條規則的訊息項目（`rule` 類），原文「不合格時要寫處置說明」

### RRM-14 品質檢驗示範（D-11；取代 PB4-15 的預期） [ui]
#### 前置條件
- Demo 重建完成，以 `qa01` 登入
#### 步驟
1. 開啟「品管 → 檢驗紀錄」，新增，檢驗類型成品、結果不合格，處置說明留白，按「儲存」
2. 處置說明填「整批重工」，按「儲存」
#### 預期
- 步驟 1 處置說明顯示「結果是不合格或特採時，處置說明必填」，沒有存進去
- 步驟 2 存檔成功

## 實作紀錄（2026-12-01）

- RRM-05 的語系標頭原寫 `Accept-Language`，核心讀的是 `X-Locale`，案例已改（主控暫定）。
- 規則設計器的提示字串在介面上用「」：「留白時顯示「此欄位必填」」，與其他介面文字一致；D-12 內文的『』是引號巢狀寫法（主控暫定）。
- 簽核可編輯欄位（D-07）：`ApprovalEditableFields.vue` 原本不帶 `RuleState`，只改 `buildZodSchema` 不會生效。改成用整份 schema 與記錄值求規則，只取必填訊息（`buildZodSchema` 的 `requiredMessages` 選項）；前端擋哪些欄位維持 `config.required`，只靠規則必填的欄位照常送出、顯示後端訊息（主控暫定）。帶訊息的必填規則條件引用計算欄位（前端不求值）時，它指向的欄位在簽核視窗不做前端必填檢查，由後端回訊息；欄位的 `*` 照舊（主控暫定）。
- 匯入範本時驗證規則與有字的必填訊息缺繁中就回 400；同版比對對規則訊息套用與存檔相同的正規化（主控暫定，跨家族審查後修正）。
- 匯出積木包（#128 的補值）：驗證規則訊息與有字的必填訊息缺繁中時一併補值，警告新增一類「規則訊息」（`ExportNameFilledRuleMessage`）；語系數到上限又沒繁中時整份 409（`ExportRuleMessageTooManyLocales`）。否則上一條的匯入檢查會讓匯出的檔案匯不回去（主控暫定，CI 紅後修正）。

## ERP 對照

以 [ERP 資料模型](2026-11-10-erp-data-model-design.md) 為準：本票不動主檔、單據鏈與數量規則，只改驗證訊息的呈現；條件式必填在單據鏈上的用途（例：出貨單「已出貨時必填物流單號」、採購單「金額超過某值必填申請原因」、檢驗「不合格必填處置」）都受益。

外部對照 ⚠️ 依過去閱讀 SAP、Odoo 的理解，本輪未逐項查證：

- Odoo：欄位的 `required` 屬性（可依條件）只顯示通用的「欄位無效」並標紅，自訂原因要另寫 constraint 丟 `ValidationError`。本設計讓條件式必填直接帶原因，比 Odoo 的設定方式簡單。
- SAP：欄位狀態群組設「必填」時訊息是通用句；要自訂原因靠 validation／substitution 或 user exit。
- 差異：主流 ERP 把「為什麼必填」放在客製程式裡；Formwright 放在設計資料裡，符合「業務邏輯是資料」。

## 宗旨檢查（`formwright-purpose-check`）

1. 機制還是政策：**通過**。訊息文字是設計資料（規則上），程式只決定合併語意（D-04）與留白時的通用句。
2. 寫死掃描：**不適用**（設計階段，實作審查時跑）。預定可寫死項已列「可寫死清單」。
3. 單一來源：**通過**。訊息只存在規則上；前後端合併語意由 `shared/rule-cases.json` 固定，不各寫一份規則。
4. 兩個應用程式：**通過**。品質管理（不合格必填處置）、銷售／庫存（例：出貨單已出貨必填物流單號）、設備維修（完工必填處理說明）都用得上。
5. 空系統：**通過**。不開任何應用程式時，自建模組的規則照樣能帶訊息；沒有訊息時行為不變。
6. 套件只用定義組成：**通過**。品質管理只是在規則資料上寫訊息，程式沒有積木包分支。
7. ERP 對照：**通過**（上一節）。
8. 權限 fail closed、驗證不只在前端、沒有執行期 DDL：**通過**。後端存檔驗證照樣擋、訊息只多不少；隱藏與無權寫入的欄位不檢查、不露訊息；不建表、不加 migration。
9. 不限產業：**通過**。只是訊息呈現，不假設產業；例子涵蓋製造（檢驗）、貿易（出貨）、服務（維修）。

## 已知限制

1. 欄位本身的「必填」勾選（`Config.Required`）不能帶訊息；要說明原因就用必填規則（條件留空＝永遠成立）。
2. 同一欄位多條帶訊息的必填規則同時成立時只顯示一句（規則順序第一條），不合併。
3. 訊息只在存檔被擋時出現，填寫前看不到原因（D-06）。
4. 規則清單（`RulesTab`）不顯示訊息，要點開規則才看得到。
5. 舊版設計器存過的必填規則訊息早已被丟掉（存成 null），不會自己回來；還沒有客戶，不做補救。

## 留給 builder

**影響範圍與檔案：**

- Domain：
  - `backend/src/DynamicModules.Domain/Rules/RuleOutcome.cs`：加 `IReadOnlyDictionary<long, I18nText> RequiredMessages`（放在 `FailedValidations` 之後，更新 param 註解）。
  - `backend/src/DynamicModules.Domain/Rules/RuleEngine.cs`：Required 分支收訊息（D-04），回傳前扣掉隱藏欄位；「有字」用 `I18nText.IsWellFormed` 或 `Values.Any(非空白)`。
- Application：
  - `RecordService/RecordValueProcessor.cs`：必填訊息選擇（D-05）、`requiredMissing` 參數（D-09）。
  - `RecordService/RecordCreator.cs`：`ValidateAsync` 轉傳 `requiredMissing`。
  - `ConversionService/Queries/GetConversionInputs/GetConversionInputs.cs`：改用 `requiredMissing`，拿掉 `messages.Get(...Required)` 比對與用不到的 `messages`／`locale` 相依（若再無其他用途）。
  - `RuleService/Commands/SaveRules/SaveRulesHandler.cs`：`:52` 改成驗證與必填都存（必填走 D-02 正規化）；`Check` 對必填規則有字時跑 `RequiredTextGuard`（同一份 `unclaimed`）。
  - `TemplateService/TemplateValidator.cs`：`ValidateRule` 加 D-10 檢查。
- 套件：`backend/apps/quality.app.json` 兩條規則恢復四語訊息（D-11）；`backend/apps/app.schema.json` 不改。
- 共用：`shared/rule-cases.json`（D-08，補 `requiredMessages` 並加新案例）。
- 前端：
  - `frontend/src/domain/dynamic/rule-engine.ts`（`RuleState.requiredMessages`、`evaluateRules`）。
  - `frontend/src/presentation/dynamic/field-type-registry.ts`（`zodFor` 第五參數）、`build-zod-schema.ts`（傳訊息）。
  - `frontend/src/presentation/dynamic/rules/RuleEditorDialog.vue`（D-12）。
  - `shared/i18n/{zh-TW,en-US,th,vi}/ui.json`：`designer.rules.requiredMessage`、`designer.rules.requiredMessageHint`。
  - 其他建 `RuleState` 字面值的地方（測試 helper、`rule-state.ts` 若有）補 `requiredMessages: new Map()`；以 `grep -rn "failedValidations: \[\]" frontend/src` 找全。
- 文件：`docs/manual.md` §4.1 規則表下加「**必填**可以填提示訊息，存檔被擋時顯示在欄位下方；留白就顯示『此欄位必填』」；`:871` 改成顯示規則訊息；pb4 設計 PB4-15 預期改回規則訊息並註記本票。
- 不需 migration、不升 `formatVersion`。

**測試切法：**

- 共用案例（Domain 與 vitest 同跑）新增：必填成立帶訊息；兩條成立取第一條有訊息的（RRM-06）；第一條無訊息時取第二條；欄位被顯示規則隱藏時沒有訊息（RRM-08）；`Config.Required` 不產生訊息；空白訊息 `{"zh-TW": " "}` 不算有訊息；目標是區塊時（必填只能指向欄位，`SaveRules` 擋）不用測。
- 後端 `SharedRuleCasesTests`：比對 `requiredMessages`，缺鍵就 fail。
- 整合（WebAPITests）：`RuleWriteTests`／`RulesApiTests` 加 RRM-02、03；記錄存檔加 RRM-05、06、07、08（可放 `SchemaRulesTests` 或新類 `RequiredRuleMessageTests`）；轉換 RRM-09（對照既有 `GetConversionInputs` 測試）；`QualityPackageTests.Inspection_FailWithoutResolution_Rejected` 改斷言規則訊息並刪掉 ⚠️ 註解；套件 RRM-10、11（`AppUpgradeCompareTests.U1` 已涵蓋同版零差異，跑一次確認）；RRM-13 對照既有語系包設計文字測試。
- 前端 vitest（窄範圍 `--maxWorkers=2`）：`rule-engine.vitest.spec.ts`（共用案例）、`build-zod-schema.vitest.spec.ts`（必填訊息覆蓋通用句、沒有時通用句）、`RuleEditorDialog.vitest.spec.ts`（必填顯示訊息框、留白不送 `message`、切換種類保留）、`DynamicForm.vitest.spec.ts`（RRM-04）、`DetailGrid.vitest.spec.ts`（RRM-12）。
- 端到端（`formwright-demo-verify`，390、820、1366、1920）：RRM-01、04、14。
- 改 `quality.app.json` 前照 `.claude/rules/backend.md` grep 既有斷言（`此欄位必填`、`QualityPackageTests`、Demo 種子測試）。

**預估規模：** 實作約 150 行、測試與共用案例約 250 行、套件與 i18n、文件約 60 行，合計約 450～550 行。

**待澄清：** 無。

## 代為決定的事

| # | 分類 | 決定（推薦） | 理由 | 選錯代價 | 題目（行為類） |
|---|---|---|---|---|---|
| 1 | 使用者行為類 | 同一欄位多條必填規則同時成立，只顯示規則順序第一條「有訊息」的那句（D-04） | 一個欄位下方一句話最好讀；順序設計者可調 | 選「全部列出」：欄位下可能疊三句意思相近的話；之後要改成合併只動引擎與共用案例 | 「數量大於 3 要寫備註」和「數量大於 1 要寫備註」兩條都成立時，備註欄下面只顯示排在前面那條，還是兩句都列？ |
| 2 | 使用者行為類 | 欄位本身勾了必填、又有成立的帶訊息規則時，顯示規則的訊息（D-05） | 規則訊息說明原因，比「此欄位必填」有資訊 | 反過來會讓設計者以為訊息沒生效；改回只動一行 | 「備註」本來就必填，另有規則「大量訂購要寫備註」成立時，存檔被擋要顯示「大量訂購要寫備註」還是「此欄位必填」？ |
| 3 | 使用者行為類 | 必填規則的訊息選填，留白就顯示「此欄位必填」（D-02、D-12） | 現有 8 條內建規則不用補文字；行為與現在相容 | 改成必填會逼設計者每條都寫，且內建積木包要補 6 句 | 設計者新增「付款方式是月結時，結帳日必填」這條規則，訊息可以不填嗎？不填時顯示「此欄位必填」？ |
| 4 | 使用者行為類 | 有填訊息時要有政策要求的語系（預設繁中），只填英文會被擋（D-03） | 與驗證訊息、名稱的規矩一致，不會出現中文介面顯示英文原因 | 放寬會讓繁中使用者看到退回鏈的英文句；收緊回來會擋到既存資料 | 設計者只填了英文的必填提示「Need disposition」，儲存規則時要不要擋下來、要求補繁中？ |
| 5 | 使用者行為類 | 訊息只在存檔被擋時顯示，不在欄位旁常駐當提示（D-06） | 與驗證訊息一致；常駐提示要另設計版面與 RWD | 使用者填寫前看不到原因；要常駐時另開票 | 「不合格時處置說明必填」這句，要等按儲存被擋才出現，還是選了不合格就先顯示在處置說明下面？ |
| 6 | 使用者行為類 | 品質管理恢復「單位」「處置說明」兩句四語訊息，其他 6 條內建必填規則不補（D-11） | 只恢復原本就寫好的句子，不替其他積木包發明文字 | 其他積木包仍顯示通用句；之後要補只改套件資料 | 品質檢驗不合格沒填處置說明時，Demo 要顯示「結果是不合格或特採時，處置說明必填」嗎？採購、生產那幾條必填規則要不要也一起補說明？ |
| 7 | 技術類 | 沿用 `Rule.MessageI18n`，不加欄位、不加 migration（D-01） | API、套件、匯出、語系包都已帶這個欄位 | 另開欄位要改五個管線與 migration | — |
| 8 | 技術類 | 不升 `formatVersion`（D-10） | `rules[].message` 本來就在格式內，只是核心以前沒用 | 若要區分新舊語意得加門檻驗證，還沒有客戶不需要 | — |
| 9 | 技術類 | 套件與範本裡驗證、必填以外的規則帶訊息就擋（D-10） | 寫了就一定存，同版比對不會出假差異 | 不擋：這類套件同版比對永遠顯示差異 | — |
| 10 | 技術類 | 轉換補填改用 `requiredMissing` 收集，不再比對錯誤字串（D-09） | 自訂訊息後字串比對會漏列欄位 | 不改：有自訂訊息的必填欄位不會出現在轉換視窗，轉換直接 400 | — |
| 11 | 技術類 | 共用案例每筆都要有 `requiredMessages`，缺鍵視為失敗（D-08） | 缺席不等於通過；兩邊實作漏掉時馬上發現 | 允許缺鍵會讓某一邊沒實作也照樣綠 | — |
| 12 | 技術類 | 規則存檔錯誤沿用既有的中文原句（`RequiredTextGuard.Check`），不新增 `MessageText` 鍵 | 與同一個 handler 的其他錯誤一致 | 要四語時再整批改 handler | — |
