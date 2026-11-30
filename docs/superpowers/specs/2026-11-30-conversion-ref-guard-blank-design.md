# 轉換複製值不符參照守衛時留白設計

票號：#178 · 狀態：草稿 · 2026-11-30

## 起因

業務確認訂單時選了送貨地址「南部倉」，之後南部倉停用；倉管做「訂單轉出貨單」時，整個轉換回 400「目標記錄的狀態不符，不能選」。出貨單的送貨地址是選填，轉換視窗也不列這個欄位，倉管無從排除，只能請業務先改訂單（[pb3](2026-11-29-pb3-purchase-inventory-design.md) 已知限制 11、手冊同一條）。

同類情境「複製來的下層已不屬於本單上層」在 [pb2](2026-11-29-pb2-sales-package-design.md) D-15、D-16 已改成留白建立並提示（`ConversionParentFilter`）。票的要求：參照守衛（`refGuard`）不符時比照辦理——該欄位留白、其餘照常建立、回應附提示。

## 現況盤點（2026-11-30，main `925e4a5d`）

| 位置 | 現況 |
|---|---|
| `backend/src/DynamicModules.Application/Dynamic/ConversionService/Commands/ConvertRecord/ConvertRecordHandler.cs:81-94` | `CopyValues` 組表頭；`headerCopied`＝來自 `copy`、轉換視窗沒送的欄位鍵（扣掉追溯欄位與固定值） |
| 同檔 `:108-116` | 先呼叫 `ConversionParentFilter.BlankHeaderAsync`／`BlankRowsAsync` 留白並收集 `notices`；新增失敗時 `created.WithExplanations(notices)` 把說明併到同一個欄位錯誤前面；成功回 `ConvertedRecordResponse(response, Texts(notices))` |
| 同檔 `:113` | 明細的「複製來的」鍵集合：`lineDef.Copy` 扣掉數量與追溯欄位 |
| 同檔 `:219-241` | `CopyValues`：看不到的來源欄位不複製；目的欄位使用者寫不進去也不複製（凍結欄位例外，照帶、讓寫入管線擋） |
| `backend/src/DynamicModules.Application/Dynamic/ConversionService/ConversionParentFilter.cs:24-131` | 上層過濾留白的做法：只看 `copied`、跳過凍結欄位（`:98-104`）、提示點名規則（`:117-131`，看得到欄位與兩筆標題才點名） |
| `backend/src/DynamicModules.Application/Dynamic/References/ReferenceValidator.cs:134-152` | `ValidKeysAsync`：每個有值的參照欄位求合法鍵集合 |
| 同檔 `:175-199` | `ResolveAsync`：呼叫端看得到目標但守衛不符時回 `ReferenceHandler.RejectedByGuard`；看不到或不存在回空集合 |
| 同檔 `:202-211` | `InAllowedStateAsync`：守衛欄位不存在或停用一律不允許（fail closed） |
| `backend/src/DynamicModules.Domain/FieldTypes/Handlers/ReferenceHandler.cs:14,37-39` | 合法集合是 `RejectedByGuard` 時回 `RefStateMismatch`，否則 `RefNotFound` |
| `backend/src/DynamicModules.Application/Common/MessageText.cs:34,347-352` | `ConvertParentDropped`、`ConvertParentDroppedUnnamed` 四語 |
| 同檔 `:315` | `RefStateMismatch`「目標記錄的狀態不符，不能選」 |
| `backend/src/DynamicModules.Application/Dynamic/ConversionService/Data/ConversionModels.cs:30-35` | `ConvertedRecordResponse.Notices`（字串陣列，沒有時空陣列） |
| `backend/src/DynamicModules.Application/Dynamic/ConversionService/Queries/GetConversionInputs/GetConversionInputs.cs:40-53` | 轉換視窗要補的欄位＝驗證後錯誤含「此欄位必填」的欄位；守衛不符的欄位錯誤是 `RefStateMismatch`，不會列進視窗 |
| `frontend/src/presentation/dynamic/conversions/ConvertDialog.vue:132-133` | 成功後把 `notices` 逐句以 warning 通知顯示（不自動關） |
| 同檔 `:137-144` | 400 時視窗外的欄位錯誤以 `messagesOutside` 合成一則負面通知 |
| `backend/tests/DynamicModules.WebAPITests/Dynamic/AddressMasterTests.cs:335-363` | `OrderToShipment_AddressDeactivatedAfterOrder_Rejected` 固定現行行為（400） |
| `backend/tests/DynamicModules.ApplicationTests/Common/ServerTextBaseline/convert-notices.json` | 轉換提示的四語基準檔 |
| `docs/manual.md:618,930` | 地址守衛說明；§9 已知限制「停用的送貨地址轉出貨被擋」 |

內建積木包的 `refGuard`（`backend/apps/*.app.json`）：往來對象角色（銷售、採購、庫存、客戶開發的客戶／供應商欄位）、品項類型（庫存各明細的品項）、送貨地址狀態（銷售訂單、庫存出貨單）。

## 目標

1. 轉換時，**複製來的**參照值不符目標欄位的參照守衛：該欄位留白，其餘照常建立，回應 `notices` 附一句提示。
2. 使用者在轉換視窗或 API `values` 自己送的值照驗，不符回 400（`RefStateMismatch`）。
3. 留白後欄位仍必填：整個轉換失敗，該欄位錯誤前面先說明「為什麼是空的」（比照 pb2 `ABlankedRequiredField_SaysWhy`）。
4. 表頭、明細列都適用；一般轉換與整合轉換都適用（同一個 handler）。

## 限制

- 不改公開 DTO：`notices` 已存在，只多一種句子。
- 不新增設定鍵、套件格式不變、不需 migration。
- 前端不需改程式（提示與視窗外錯誤的呈現已存在）。

## 做法比較

| 做法 | 說明 | 取捨 |
|---|---|---|
| A. 轉換前留白（推薦） | 在呼叫新增流程前，對複製來的守衛欄位逐一判斷，不符就設 null 並記提示；和 `ConversionParentFilter` 同一段、同一組 `notices` | 和 D-15 結構一致；只影響轉換；判斷時機在寫入前，不必重試 |
| B. 新增失敗後剝掉錯誤欄位重送 | 先呼叫新增，看到 `RefStateMismatch` 的鍵就清空重來 | 要靠錯誤文字辨認來源；欄位錯誤也可能來自使用者自己送的值，分不清；多跑一次寫入管線 |
| C. 寫入管線對「系統填入」一律放寬守衛 | 把轉換的系統鍵當成照抄舊值 | 會把停用地址、非客戶角色寫進新單據，違反守衛本意（§ERP 對照），否決 |

## 決定

- D-01 **留白範圍：複製來的、設了 `refGuard` 的模組參照欄位**：條件全部成立才留白——(1) 欄位型別是參照、啟用中、`config.refGuard` 不為 null、目標是模組（實體目標沒有守衛）；(2) 鍵在「複製來的」集合（表頭 `headerCopied`，明細照 `ConvertRecordHandler.cs:113` 的集合，且該列此鍵有值）；(3) 不是凍結欄位（`perms.Frozen`，比照 `ConversionParentFilter.Filtered`）；(4) `ReferenceValidator` 以呼叫端身分判定結果是「看得到但守衛不符」（`RejectedByGuard`）。目標不存在或呼叫端看不到（`RefNotFound`）不在範圍，照舊整個轉換失敗（已知限制 1）。
- D-02 **所有設了守衛的欄位一律適用**，不另設「這個守衛不能留白」的開關。要硬擋的情境，設計者把目標欄位設成必填（D-04 會整個擋下並說明）。
- D-03 **使用者自己送的值照驗**：轉換視窗或 API `values` 送了這個欄位（含送 null），就不在「複製來的」集合，守衛不符回 400，欄位錯誤「目標記錄的狀態不符，不能選」。
- D-04 **留白後仍必填：整個轉換失敗並說明**：回 400，該欄位（明細是 `details.{明細模組鍵}[{列}].{欄位鍵}`）的錯誤陣列是 `[留白提示, "此欄位必填"]`，沿用 `WithExplanations`。轉換視窗**不**把這個欄位列成可補選（`GetConversionInputs` 不改）：守衛不符多半是主檔該處理（例如往來對象角色被改掉），不讓下游的人另選一筆蓋過去。前端照現有邏輯把視窗外的欄位錯誤合成一則通知。
- D-05 **提示句型**（新訊息鍵，走 `IMessageCatalog` 四語＋基準檔）：
  - `ConvertGuardDropped`：「{欄位名稱}{記錄標題}目前的狀態不能選，沒有帶到{目標模組名稱}」，例「送貨地址南部倉目前的狀態不能選，沒有帶到出貨單」。
  - `ConvertGuardDroppedUnnamed`：「有一個欄位的值目前的狀態不能選，沒有帶到{目標模組名稱}」。
  - 點名條件比照 `ConversionParentFilter.NoticeAsync`：操作者看得到該欄位、而且解析得到該記錄的標題才點名，否則用不帶名稱的句子。句子不寫目標記錄實際的狀態值（守衛欄位操作者不一定看得到）。
  - 四語：

    | 鍵 | zh-TW | en-US | th | vi |
    |---|---|---|---|---|
    | `ConvertGuardDropped` | {0}{1}目前的狀態不能選，沒有帶到{2} | {0} {1} is not in a selectable status, so it was not carried over to {2} | {0} {1} อยู่ในสถานะที่เลือกไม่ได้ จึงไม่ได้นำไปใส่ใน{2} | {0} {1} đang ở trạng thái không thể chọn nên không được chuyển sang {2} |
    | `ConvertGuardDroppedUnnamed` | 有一個欄位的值目前的狀態不能選，沒有帶到{0} | A field value is not in a selectable status, so it was not carried over to {0} | ค่าของฟิลด์หนึ่งอยู่ในสถานะที่เลือกไม่ได้ จึงไม่ได้นำไปใส่ใน{0} | Giá trị của một trường đang ở trạng thái không thể chọn nên không được chuyển sang {0} |

- D-06 **順序：先守衛、後上層過濾**：守衛留白的欄位若是另一個上層過濾欄位的上層，上層變空白，下層由既有 `ConversionParentFilter` 跟著留白（上層空白算不符），提示照它的規則（上層沒有標題，用不帶名稱的句子）。`notices` 順序：守衛的在前、上層過濾的在後；相同句子去重（沿用 `Texts`）。
- D-07 **文字快照不動**：留白只清參照值；同一次轉換複製來的文字欄位（例如出貨單「送貨地址內容」）照常帶入，帶值（`fill` default 模式）因參照為空不覆寫。
- D-08 **API 契約**：
  - `POST /api/v3/dynamic/records/{id}/conversions/{key}/convert`（`ConversionsController.cs:53`，路徑不變）
  - 成功 201：`ConvertedRecordResponse`，`notices: string[]` 多出 D-05 的句子（依請求語系）。
  - 400：D-03、D-04 的欄位錯誤；其他錯誤不變。
  - 權限：不新增。判定守衛用呼叫端身分（`asCaller: true`），和寫入管線一致；提示點名只用呼叫端看得到的欄位與標題。
  - AI 工具（MCP）目前沒有轉換工具，不適用（同 pb2 D-15）。
- D-09 **實作形狀**：
  - `ReferenceValidator` 新增公開方法 `Task<bool> RejectedByGuardAsync(Field field, string key, CancellationToken ct)`：只對 D-01 (1) 的欄位回 true/false，內部呼叫既有 `ResolveAsync(field.Config.RefTarget!, field.Config.RefGuard, key, asCaller: true, ct)`，結果 `ReferenceEquals(…, ReferenceHandler.RejectedByGuard)`。
  - 新類別 `ConversionGuardFilter`（`ConversionService/`，與 `ConversionParentFilter` 同層）：
    - `Task<List<(string Key, MessageRef Message)>> BlankHeaderAsync(Module target, EffectivePermissions perms, Dictionary<string, JsonElement?> values, IReadOnlySet<string> copied, CancellationToken ct)`：符合 D-01 的鍵設 null，回提示（鍵＝欄位鍵）。
    - `Task<List<(string Key, MessageRef Message)>> BlankRowsAsync(Module target, string lineModuleKey, List<DetailRowInput> rows, IReadOnlySet<string> copied, CancellationToken ct)`：取明細模組與 `guard.AuthorizeDetailAsync(target, lineModule, PermissionAction.Add)` 的權限，逐列處理，回提示鍵 `details.{lineModuleKey}[{i}].{欄位鍵}`，改過的列以 `rows[i] = rows[i] with { Values = … }` 換掉。
    - 標題解析比照 `ConversionParentFilter.TitleAsync`（`ReferenceResolver.ResolveAsync`，以留白前的值做探針）。
  - `ConvertRecordHandler` 在 `:108` 之前呼叫兩個方法，把結果放進同一個 `notices`（先守衛）；之後的 `ConversionParentFilter` 收到的 `headerCopied` 與明細 copied 集合不變（值已是 null，`MismatchesAsync` 會略過空值）。
  - DI：`DependencyInjection.cs` 加 `services.AddScoped<Dynamic.ConversionService.ConversionGuardFilter>();`（`:85` 旁）。
- D-10 **Demo**：`MasterScenario.PlanAddresses` 多一筆晨曦機械「東部倉」（虛構地址「示範市港口路 7 號」）；`ShipmentScenario` 走查單據多一張已確認、尚未轉出貨的訂單（備註「指定送東部倉，地址之後停用」），建好後由管理者把東部倉狀態改成停用。走查時轉出貨單：成功、送貨地址空白、送貨地址內容是港口路、畫面出現提示。

### 可寫死清單（新增，列給使用者看）

- 「複製來的值守衛不符就留白」是平台機制（轉換對主檔變動的容錯），沒有設定；要硬擋的由欄位必填表達（D-02）。
- 凍結欄位不留白（完整性守衛，沿用 pb2）。

## 驗收

### RGB-01 轉出貨時停用的送貨地址留白並提示（D-01、D-05、D-07） [ui]
#### 前置條件
- 開啟銷售、庫存；晨曦機械地址「南部倉」（示範市倉儲路 5 號）
- 業務建立並確認訂單，送貨地址南部倉，一列 A-100 數量 2；之後管理者把南部倉改成停用
#### 步驟
1. 倉管開這張訂單，按「訂單轉出貨單」，出庫倉選主倉，不動其他欄位，送出
#### 預期
- 轉換成功，跳到新出貨單；畫面出現提示「送貨地址南部倉目前的狀態不能選，沒有帶到出貨單」
- 出貨單送貨地址空白、送貨地址內容「示範市倉儲路 5 號」、客戶晨曦機械、一列數量 2

### RGB-02 API 轉換回應帶提示（D-05、D-08） [api]
#### 前置條件
- 同 RGB-01 的資料
#### 步驟
1. 以倉管呼叫 `inv-order-to-shipment` 轉換，`values` 只帶出庫倉，`lines` 一列數量 2
2. 同樣資料，請求標頭 `X-Locale: en-US`（系統讀的語系標頭）再轉一張（另一張相同條件的訂單）
#### 預期
- 步驟 1 回 201；`notices` 等於 `["送貨地址南部倉目前的狀態不能選，沒有帶到出貨單"]`；新出貨單送貨地址 null
- 步驟 2 的 `notices` 是英文句「… is not in a selectable status, so it was not carried over to …」

### RGB-03 自己送停用的地址仍被擋（反例，D-03） [api]
#### 前置條件
- 同 RGB-01
#### 步驟
1. 呼叫轉換，`values` 明確送送貨地址＝南部倉
#### 預期
- 回 400，送貨地址欄位錯誤「目標記錄的狀態不符，不能選」；出貨單筆數不變

### RGB-04 必填欄位被留白：整個擋下並說明（第二個用途，D-04） [api]
#### 前置條件
- 開啟採購、庫存；供應商「示範五金」角色是供應商；採購單 PO-G4 已確認，一列數量 10
- 之後把示範五金的角色改成客戶
#### 步驟
1. 倉管呼叫 `inv-po-to-receipt` 轉換 PO-G4 第 1 列 10
2. 把示範五金角色改回供應商後再轉一次
#### 預期
- 步驟 1 回 400，進貨單「供應商」欄位錯誤依序是「供應商示範五金目前的狀態不能選，沒有帶到進貨單」「此欄位必填」，錯誤只有這一個鍵；進貨單筆數不變；採購單可轉量不變
- 步驟 2 回 201、`notices` 空陣列

### RGB-05 明細列的複製值留白並提示（D-01、D-09） [api]
#### 前置條件
- 測試專用套件（`ParentFilterRig` 加守衛選項，見「留給 builder」）：人員有「狀態」（在職／離職），提貨明細「提貨收件人」選填、守衛＝在職
- 訂貨單兩列，收件人分別是甲一、甲二；之後甲二改離職
#### 步驟
1. 轉換兩列，不送明細覆寫
#### 預期
- 回 201；第 1 列收件人甲一、第 2 列收件人空白
- `notices` 等於 `["提貨收件人甲二目前的狀態不能選，沒有帶到提貨單"]`

### RGB-06 明細列必填被留白：錯誤掛在那一列（D-04） [api]
#### 前置條件
- 同 RGB-05，但「提貨收件人」設必填
#### 步驟
1. 轉換兩列
#### 預期
- 回 400；`details.pick-pickrow[1].{收件人鍵}` 的錯誤依序是留白提示、「此欄位必填」；第 0 列沒有錯誤；提貨單筆數不變

### RGB-07 解析不到標題時不點名（D-05） [api]
#### 前置條件
- 同 RGB-05；人員模組的標題欄位（姓名）在甲二這筆是空的
#### 步驟
1. 轉換兩列
#### 預期
- 回 201；`notices` 等於 `["有一個欄位的值目前的狀態不能選，沒有帶到提貨單"]`

> 註：「操作者看不到欄位」這條分支在轉換裡走不到——`CopyValues` 只複製操作者寫得進去的目的欄位，而操作者讀不到目標模組時守衛判定回的是 `RefNotFound`（已知限制 1），不是守衛不符。點名條件與 `ConversionParentFilter.NoticeAsync` 同一份邏輯，可抽成共用私有方法，不另寫案例。

### RGB-08 凍結欄位不留白（D-01） [api]
#### 前置條件
- 沿用 `SharedMasterFreezeTests` 的轉換情境（`:210`）：轉換複製到一個凍結的貢獻參照欄位；為該欄位加守衛，來源值不符守衛
#### 步驟
1. 轉換
#### 預期
- 回凍結的既有錯誤（`ShouldBeFrozenAsync`），沒有留白提示、`notices` 不出現

### RGB-09 守衛留白連帶上層過濾的下層（D-06） [api]
#### 前置條件
- `ParentFilterRig`：提貨單「提貨客戶」加守衛（公司狀態＝往來中），「提貨人」設上層過濾＝提貨客戶 → 人員所屬公司
- 訂貨單客戶甲公司、聯絡人甲一；之後甲公司改成停止往來
#### 步驟
1. 轉換，不送表頭覆寫（提貨客戶選填）
#### 預期
- 回 201；提貨客戶、提貨人都空白
- `notices` 依序是「提貨客戶甲公司目前的狀態不能選，沒有帶到提貨單」「有一個欄位的值已不屬於本單的上層，沒有帶到提貨單」

### RGB-10 守衛相符時行為不變（回歸） [api]
#### 步驟
1. 跑既有 `AddressMasterTests.OrderToShipment_*`（除被改寫的一案）、`ParentFilterConversionTests` 全部
#### 預期
- 全綠；`OrderToShipment_SnapshotNotOverwritten` 的 `notices` 仍空

### RGB-11 Demo 示範（D-10） [ui]
#### 前置條件
- Demo 重建完成
#### 步驟
1. 以倉管開備註「指定送東部倉，地址之後停用」的訂單，按「訂單轉出貨單」，出庫倉選主倉，送出
#### 預期
- 成功；提示「送貨地址東部倉目前的狀態不能選，沒有帶到出貨單」；出貨單送貨地址空白、送貨地址內容「示範市港口路 7 號」
- 390、820、1366、1920 四種寬度提示完整顯示、不橫向捲動

## ERP 對照

以 [ERP 資料模型](2026-11-10-erp-data-model-design.md) 為準：

- **主檔全系統一份、單據引用主檔**（§2）：往來對象角色、地址狀態、品項類型是主檔的屬性，守衛表達「新單據只能選目前合法的主檔」。轉換建立的是新單據，所以守衛照樣成立，不把停用地址寫進新出貨單（否決做法 C）。
- **往來對象角色用 `refGuard` 篩選**（§2.2）：客戶角色被拿掉後，下游單據不該再以它當客戶；客戶是必填，所以轉換擋下並說明（D-04、RGB-04）。
- **單據鏈的文字快照**（§2.4「帶值快照」）：參照留白、文字快照保留（D-07），出貨單仍看得到原本要送的地址。
- **單據鏈接點是轉換**（§3.1）：容錯只在轉換這個接點，不改一般新增與修改的驗證。

外部對照 ⚠️ 依過去閱讀 SAP、Odoo 的理解，本輪未逐項查證：

- SAP SD 的複製控制（copy control）從參考單據帶夥伴與地址時，主檔被封鎖（blocked）的夥伴會出訊息；可設成警告或錯誤。本設計對應「選填＝警告後留白、必填＝錯誤」。
- Odoo 從銷售訂單建出貨時沿用訂單上的送貨地址，不重驗地址是否封存；本設計比它嚴：新單據不帶停用的地址。

## 宗旨檢查（`formwright-purpose-check`）

1. 機制還是政策：**通過**。留白是轉換的平台機制；哪些欄位有守衛、哪些必填，都是設計者的資料。沒有新常數。
2. 寫死掃描：**不適用**（設計階段，實作審查時跑）。預定可寫死項已列「可寫死清單」。
3. 單一來源：**通過**。守衛判定只在 `ReferenceValidator`（D-09 包既有 `ResolveAsync`），前端不判斷。
4. 兩個應用程式：**通過**。銷售＋庫存（訂單轉出貨，送貨地址留白）；採購＋庫存（採購轉進貨，供應商角色改變時擋下並說明）；客戶開發商機轉報價的客戶角色守衛同樣適用。
5. 空系統：**通過**。沒有轉換或沒有守衛時沒有影響。
6. 套件只用定義組成：**通過**。程式不看積木包或模組代碼，只看欄位的 `refGuard` 設定。
7. ERP 對照：**通過**（上一節）。
8. 權限 fail closed、驗證不只在前端、沒有執行期 DDL：**通過**。判定以呼叫端身分（看不到的照舊擋，不因留白而放寬）；守衛欄位失效仍 fail closed（`InAllowedStateAsync`）且會留白而非寫入；不建表。
9. 不限產業：**通過**。停用地址、角色變更、品項改類型在服務業、貿易商、工廠都會發生。

## 已知限制

1. 複製來的值指向已刪除或呼叫端看不到的記錄（`RefNotFound`），仍整個轉換失敗；被引用的主檔通常刪不掉（刪除預覽擋），看不到則屬權限設定。
2. 必填欄位被留白時不讓轉換的人在視窗補選（D-04），要先處理主檔或來源單據。
3. 提示只說「目前的狀態不能選」，不說是哪個狀態。
4. 內建積木包的明細守衛（品項類型）與轉換的明細條件（`where` 只轉實物）相同，品項改成服務後那一列會先被明細條件擋（「這一列不符合轉換條件」），走不到留白；明細留白只在測試套件與客戶自訂的轉換出現。
5. 上層過濾的「留白後必填」同樣不在轉換視窗補選（pb2 現狀），本設計不改。

## 留給 builder

**影響範圍與檔案：**

- Application：
  - `Dynamic/References/ReferenceValidator.cs`：加 `RejectedByGuardAsync`（D-09）。
  - 新檔 `Dynamic/ConversionService/ConversionGuardFilter.cs`（D-09）。
  - `Dynamic/ConversionService/Commands/ConvertRecord/ConvertRecordHandler.cs`：建構子注入、`:108` 前呼叫、`notices` 合併（D-06）。
  - `DependencyInjection.cs`：註冊。
  - `Common/MessageText.cs`：`ConvertGuardDropped`、`ConvertGuardDroppedUnnamed` 鍵與四語（D-05）。
- 測試基準：`backend/tests/DynamicModules.ApplicationTests/Common/ServerTextBaseline/convert-notices.json` 加兩鍵。
- 測試：
  - `backend/tests/DynamicModules.WebAPITests/Dynamic/AddressMasterTests.cs`：`OrderToShipment_AddressDeactivatedAfterOrder_Rejected` 改寫為 `…_BlankWithNotice`（RGB-01 後端部分、RGB-02、RGB-03）。
  - 採購轉進貨的整合測試（放在既有採購轉進貨測試類別，grep `inv-po-to-receipt` 找）：RGB-04。
  - `backend/tests/DynamicModules.WebAPITests/Dynamic/ParentFilterRig.cs`：`Package(...)` 加選用參數（例如 `guards`），為人員加「狀態」下拉、公司加「往來狀態」下拉，並可為指定欄位加 `refGuard`；預設不加，既有測試不受影響。
  - 新檔 `backend/tests/DynamicModules.WebAPITests/Dynamic/RefGuardConversionTests.cs`：RGB-05～09。
- Demo 種子：`Dynamic/DemoService/Scenarios/MasterScenario.cs`（東部倉）、`ShipmentScenario.cs`（訂單＋停用，D-10）；同步改 `backend/tests/DynamicModules.ApplicationTests/Dynamic/Demo/MasterScenarioTests.cs:208` 的地址清單斷言，改前 grep 其他 Demo 測試對地址筆數、訂單筆數的斷言（`Pb*DemoSeedTests`、`DemoDataApiTests`）。
- 前端：不改程式。`ConvertDialog.vue:132` 的註解改成涵蓋兩種留白（可選）。
- 文件：`docs/manual.md:930` 刪掉這條已知限制，改在轉換一節寫「轉換帶過來的值已不能選（例如地址停用）：選填欄位留白並提示、必填欄位擋下並說明」；`:618` 補一句轉換的情形；pb3 設計已知限制 11 標「已由 #178 處理」並連到本文件。
- 不需 migration、套件格式不變。

**測試切法：**

- 整合（WebAPITests）：RGB-02～10。
- 前端：無新測試（行為已由 `ConvertDialog.vitest.spec.ts` 的 `notices` 案例覆蓋）。
- 端到端（`formwright-demo-verify`，四種寬度）：RGB-01、RGB-11。
- 標 `[api]` 的案例由整合測試涵蓋，qa-verify 不執行。

**預估規模：** 產品程式約 150 行（新類別約 90、handler 與 validator 約 20、訊息 10、Demo 30）；測試約 300 行；文件約 15 行。

## 代為決定的事

1. **所有設了守衛的欄位一律留白，不另設開關**（D-02）— 使用者行為類。推薦：一律適用。理由：機制單純、和上層過濾一致；需要硬擋的情境以「必填」表達就會擋下並說明。選錯代價：若改成可設定，每個守衛多一個選項要設計者理解；若之後真有選填但必須硬擋的欄位，要回頭加開關。題目：「訂單上的送貨地址後來停用了，倉管轉出貨單時，要讓出貨單的送貨地址空著並提示照樣建立，還是像現在一樣整張擋下、請業務先改訂單？」
2. **必填欄位被留白時整個擋下並說明，不在轉換視窗讓人補選**（D-04）— 使用者行為類。推薦：擋下並說明。理由：守衛不符多半是主檔問題（例如往來對象的角色被改掉），讓下游的倉管另選一個供應商會蓋掉來源單據的事實。選錯代價：改成可補選時，倉管可能選錯對象、單據鏈對不起來；維持擋下時，倉管要等主檔處理。題目：「採購單的供應商後來被改成只是客戶，倉管做採購轉進貨時，要擋下並說明『供應商示範五金目前的狀態不能選』，還是讓倉管在轉換視窗另選一家供應商？」
3. **提示句不寫實際狀態**（D-05）— 使用者行為類。推薦：「送貨地址南部倉目前的狀態不能選，沒有帶到出貨單」。理由：守衛欄位（地址狀態、往來對象角色）操作者不一定看得到，寫出狀態可能洩漏欄位內容；句型也通用於角色、類型、狀態三種守衛。選錯代價：句子較不具體，使用者要點開地址才知道是停用。題目：「提示要寫成『送貨地址南部倉目前的狀態不能選』，還是『送貨地址南部倉已停用』（後者要多讀一個欄位、操作者看不到時就不能這樣寫）？」
4. **目標已刪除或看不到時照舊整個擋**（D-01、已知限制 1）— 使用者行為類。推薦：照舊擋。理由：票只談守衛；看不到屬權限設定，留白會讓權限不足的問題被靜默吞掉。選錯代價：少數情境下倉管仍要找人處理。題目：「業務的訂單選了一筆倉管看不到的送貨地址，倉管轉出貨時，要留白照樣建立，還是擋下（現在的行為）？」
5. **判定時機在新增前、做法 A**（做法比較）— 技術類。推薦：轉換前留白。理由：和 `ConversionParentFilter` 同結構，能分辨「複製來的」與「使用者送的」。選錯代價：做法 B 要靠錯誤文字辨認來源，容易誤剝使用者的值。
6. **先守衛、後上層過濾**（D-06）— 技術類。推薦：先守衛。理由：守衛留白的上層能讓下層由既有機制連鎖處理，不必雙向迭代。選錯代價：反過來時上層過濾先判定通過，守衛再清掉上層，下層會留下不屬於任何上層的值。
7. **凍結欄位不留白**（D-01）— 技術類。推薦：不留白、照舊擋。理由：沿用 pb2 對凍結貢獻欄位的處理，凍結代表這個值不能被系統改掉。選錯代價：留白會讓凍結欄位被轉換改成空值。
8. **Demo 新增東部倉而不停用既有南部倉**（D-10）— 技術類。推薦：新增一筆。理由：南部倉被其他測試與示範（帶值快照）使用，停用會改變它們的結果。選錯代價：改既有地址要連帶改多個斷言。
