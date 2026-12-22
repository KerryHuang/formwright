# mcp3 設計：MCP 設計器工具（讓 AI 讀設計、起草模組、做日常小改）

> 起草 2026-12-05（主控派工，使用者不在場）｜路線段 mcp3｜前置：[MCP server](2026-11-11-mcp-server-design.md)（下稱「MCP 設計」）§5、§6、§7.2–7.4、§8、§12、§20、[權限軸](2026-11-19-permission-axes-design.md) §7、§14（M8）、[套件更新](2026-11-21-package-upgrade-design.md) §6.4、§9.6.1（T27、T32）、[歷程標示經 AI](2026-12-01-history-ai-source-design.md)、[通知工具](2026-12-01-mcp-notifications-design.md)、[簽核流程](2026-11-10-approval-workflow-design.md) §8.6、[2026-11-20 設計題裁決](2026-11-20-design-rulings/README.md)（下稱「11-20 裁決」，引用寫成「platform.md mcp3-4」）
> 現況以 main `b80efdd2` 的程式為準。本文件只寫設計，不改程式。
> 標記：「依 11-20 裁決」直接採用不重問；「使用者裁決」是使用者親自裁決（2026-12-05 起 §14.1 每題一欄標明）；「依既有裁決定案」是既有使用者裁決已涵蓋、附依據；「主控裁決」是 domain-advisor 分流判為不必問使用者、由主控定案（2026-12-05）；「主控技術決定」可推翻（§14.2）。驗收編號 AC-xx（§13）。

## 1. 目的與範圍

MCP 設計 §1 的三種用法裡，「設計者用 AI 建模組」是唯一還沒有工具的一種。mcp3 讓設計者用自己的 AI client（Claude Code、Codex）：

- 讀模組設計：欄位、選項、規則、檢視、報表定義，以及狀態機與流程類設定（唯讀）。
- 起草新模組：一次送出整份定義，先驗證再建成**草稿**；啟用由人在設計器按（依 11-20 裁決 platform.md mcp3-1、mcp3-2）。
- 日常小改：在已啟用、已有資料的模組加欄位、改標籤、加選項、加規則、加檢視與報表；會影響既有資料的修改不開放（依 11-20 裁決 platform.md mcp3-3）。
- 刪欄位、刪模組：高風險，地板項目，一律要人確認（MCP 設計 §6.4，C7 使用者裁決）。

**這版不做：**

| 項目 | 理由 |
|---|---|
| 改權限（模組權限、群組對應、欄位例外、選項範圍）、設定「不提供給 AI」 | 依 11-20 裁決 platform.md mcp3-4（A：不提供，AI 只回建議）；權限軸 M8 維持，MCP 通道一律拒絕權限設定 |
| 開啟、關閉、重新開啟、刪除應用程式套件；套用套件升級 | 依 11-20 裁決 platform.md mcp3-5（A：不提供，AI 只讀清單） |
| 寫狀態機、簽核流程、任務規則、連動事件、單據轉換、列印範本、分錄、檢查 | 依 11-20 裁決 platform.md mcp3-6（A：流程類只讀） |
| 啟用、停用模組 | 依 11-20 裁決 platform.md mcp3-2（啟用由人按）；停用會讓模組從全公司選單消失，比照不開 |
| 改欄位型別 | 設計器本來就不能改（`UpdateFieldHandler.cs:38`「欄位型別建立後不能更改」），要改是停用舊欄位、另建新欄位 |
| 刪除區塊、刪除檢視與報表、分享報表給群組 | 工具數最少；刪區塊會連帶刪欄位，分享報表決定誰看得到資料（§14.1 U-05） |
| 報表試算（`PreviewReport`） | 會回業務資料，屬 `business.read` 的範圍；AI 存好報表後用既有的 `run_report` 驗 |
| 沒有設計器權限的人叫 AI 建個人報表、個人檢視 | 報表與個人檢視本來不需設計器權限，但只開在 `design.write` 下（§14.1 U-07） |
| 設計器畫面標示「經 AI」 | 依 11-20 裁決 platform.md mcp3-7：不標，稽核表已記來源管道＝MCP |
| MCP resources、prompts | MCP 設計 §2 非目標（U13） |

## 2. ERP 對照

這是平台能力，不新增主檔或單據，不動 [ERP 資料模型](2026-11-10-erp-data-model-design.md) 的任何單據鏈；它讓設計者用 AI 組出模組，組出來的東西和在設計器手做的完全相同（同一套設計器指令與守衛），所以銷售、採購、庫存、設備保養與客戶自建模組都適用。

外部對照 ⚠️ 依過去閱讀的理解，本輪未逐項查證：

- Odoo：自訂模型與欄位（`x_` 開頭）可由管理員經 XML-RPC 寫 `ir.model`、`ir.model.fields`，等同後台 Studio；沒有「草稿」，建了就生效，也沒有 AI 專屬的守衛。
- SAP：資料字典變更走傳輸請求（transport），開發機改、測試機驗、正式機匯入，變更要人放行。
- Formwright 的取捨：照 SAP 的「人放行」思路，但不另做傳輸機制——AI 建的模組停在草稿，人啟用才生效；已啟用模組只開不改寫既有資料的修改。權限等同設計者本人，不另開帳號。

## 3. 現況盤點（main `b80efdd2`）

| 位置 | 現況 | mcp3 怎麼用 |
|---|---|---|
| `backend/src/DynamicModules.Domain/Mcp/McpScopes.cs` | 六個範圍；`Issuable` 寫死只有 `business.*`；`Requires` 只有 `business.write → business.read` | `Issuable` 改成依使用者算（§6.2）；加 `design.write → design.read` |
| `backend/src/DynamicModules.Domain/Mcp/McpToolCatalog.cs` | 24 個工具；`HighRiskFloor` 目前沒有正式工具；`LoopTargetArg` 只認數字記錄 id | 加 21 個工具；`delete_field`、`delete_module` 進地板；迴圈目標加種類（§7.6） |
| `backend/src/DynamicModules.Application/Dynamic/McpService/Tools/McpToolInvoker.cs` | 範圍 → 速率 → 實際級別 → 預演／確認 → 執行 → 稽核；寫入迴圈只對記錄 | 加「設計器工具開關」與設計寫入每分鐘上限（§7.5） |
| `…/McpService/Writes/McpWriteAuditBehavior.cs` | 只接手 MCP 通道最外層 `IIdempotentRequest`；同時是 `IAuditedRequest` 就丟例外 | 設計器請求都是 `IAuditedRequest`、不是冪等請求，所以要一個冪等的外殼請求（§7.1） |
| `…/McpService/Confirmations/IMcpConfirmedRequest.cs` | 註解寫「保留給 mcp3、mcpO2 的非冪等確認請求」 | mcp3 不用它，刪除也走寫入路徑（§7.1，T-03） |
| `backend/src/DynamicModules.Application/Common/Audit/IAuditedRequest.cs`、`Common/Behaviors/AuditBehavior.cs` | 設計器請求成功時寫一列；巢狀的只由最外層寫 | 外殼不是稽核請求，所以每個巢狀設計器指令各寫一列子紀錄（§8） |
| `Common/Security/IDesignerRequest.cs`、`Common/Behaviors/DesignerAccessBehavior.cs` | 設計器動作軸由 behavior 把關，回 `Forbidden` | 照用，不在工具層重做 |
| `Common/Security/PermissionAdminGate.cs` | MCP 通道一律 `McpChannel`（M8）；`IPermissionAdminRequest` 共 14 個 | 照用；定義裡的權限與「不提供給 AI」在送出前就拒收（§7.3） |
| `Dynamic/TemplateService/TemplateInstantiator.cs`、`TemplateValidator.cs`、`Data/TemplatePackage.cs` | 從範本建立：依序重播設計器指令（建模組、區塊、欄位、選項、計算欄位、預設值、排序、標題、規則、共用檢視、權限）；範本格式 1、2 | 整份定義直接用範本格式 2（§7.2） |
| `Dynamic/ModuleService/Commands/CreateModule/CreateModuleHandler.cs` | 新模組一律 `ModuleStatus.Draft` | AI 建的模組自然是草稿 |
| `Dynamic/ModuleService/Commands/PatchModule/` | 模組設定部分更新（#162） | `update_module` 用它 |
| `Domain/Entities/Dynamic/Module.cs` `Version`、`TouchVersion` | 加改欄位、選項、區塊、規則、狀態機都會加一（25 個呼叫端），不是 concurrency token | AI 改既有物件時帶 `moduleVersion` 比對（§7.4） |
| `Dynamic/FieldService/FieldChangeImpact.cs` | 「會不會影響既有資料」的分類，pkg1 與 mcp3 共用（T27）；目前只有「改必填而有記錄沒填」 | 擴充成多種影響（§7.3），pkg1 的行為不變 |
| `Dynamic/DeleteService/Queries/CheckDelete/`、`Commands/DeleteField`、`DeleteModule` | 刪除前檢查（`DeleteCheckResponse`：`CanDelete`、`Blockers`、`Purge`）；刪除要帶 `Purged`，交易內重算不符就拒絕 | 高風險預演就是刪除前檢查（§7.7） |
| `Dynamic/ApprovalService/PendingApprovalGuard`、`LockedDataGuard`、`ClosedDataGuard`、`LedgerService/ImmutableDataGuard` | 簽核 §8.6 的進行中實例守衛、鎖定資料、關閉的積木包、流水帳 | 都在設計器 handler 內，AI 呼叫同樣被擋（回 `conflict`） |
| `Dynamic/AppService/PackageLimitReader.cs`、`PolicyCatalog.DesignMax*` | 套件的模組數、每模組欄位數、選項數、規則數、檢視數上限都是政策 | 整份定義的大小上限沿用（§7.2） |
| `Domain/Policies/PolicyCatalog.cs:480` `mcp.highRiskTools` | 多選代碼；地板缺一個就不合法 → `SystemUnusable` → 寫入類工具全部拒絕（審查 R2） | 新增地板項目會讓上線前存過的值失效，要處理（§7.7，T-09） |
| `ViewService/Commands/CreateView`、`UpdateView` | 不是設計器請求；共用檢視要設計器修改權（handler 內判斷） | `save_view` 照用 |
| `ReportService/Commands/CreateReport`、`UpdateReport` | 不是設計器請求；報表屬於建立者，只有擁有者能改 | `save_report` 照用 |
| `frontend/src/presentation/mcp/CreateAiTokenDialog.vue` | 範圍清單從 `me/mcp` 取 | 多兩個勾選框（§10） |

## 4. 已定決定（本設計照用，不再問）

| 出處 | 內容 |
|---|---|
| platform.md mcp3-1 | AI 建模組以整份定義為主，先驗證與預覽、同意後一次建成草稿；細部修改用逐項工具 |
| platform.md mcp3-2 | AI 不能啟用模組，只能建草稿 |
| platform.md mcp3-3 | 已啟用、已有資料的模組只開不影響既有資料的修改；刪欄位走高風險；簽核中與鎖定守衛照舊 |
| platform.md mcp3-4（A） | AI 不能改權限，只回建議 |
| platform.md mcp3-5（A） | AI 不能開關應用程式，只讀清單 |
| platform.md mcp3-6（A） | 模組、區塊、欄位、選項、規則、檢視、報表可寫；其他流程類只讀 |
| platform.md mcp3-7 | 設計器不標「經 AI」，稽核記來源管道 |
| platform.md mcp3-8 | 政策「允許 AI 設計器工具」出廠關閉；關閉時建權杖畫面不列 `design.*`，既有權杖呼叫被拒 |
| platform.md mcp3-漏1 | AI 改的設計在 pkg1 看來和人改的一樣（算「你改過」）；AI 新建的模組不屬於任何應用程式 |
| platform.md D 區 29–34 | 定義用最新格式、驗證錯誤帶路徑；預覽唯讀、建立帶冪等鍵、一個交易；名稱與標籤當不可信資料；權限交給既有 behavior；總紀錄加子紀錄；設計寫入另設每分鐘上限與定義大小上限；Claude Code、Codex 各跑一次「從零建兩模組」。29、33、34 依本文件調整，見 §14.2 |
| MCP 設計 §6.4、C7 | 刪除模組或欄位在地板，移不出高風險清單 |
| MCP 設計 §5.5、mcp2a D1 | 「不提供給 AI」的欄位 AI 當成看不到 |
| 權限軸 M8 | MCP 通道不能行使權限設定 |

**與 mcp3-1 字面不同的解讀（主控裁決 U-01，2026-12-05）：** mcp3-1 寫「先驗證與預覽、同意後一次建成草稿」。本設計把「同意」解讀成不在建草稿前加一道強制的預覽確認：建草稿前不強制先預覽，預覽工具只給 AI 自己檢查、向人說明用。真正的關卡是 mcp3-2「啟用由人按」；草稿別人看不到、可以刪，使用者在設計器的「預覽」分頁看完整全貌後才決定要不要啟用。若日後認為這樣放太寬，要補的是預覽碼綁定（見 §14.1 U-01 的代價）。

## 5. 設計總覽

```
AI client ──/mcp──▶ 工具執行器（範圍 → 設計器工具開關 → 速率與設計寫入上限 → 實際級別 → 迴圈 → 預演／確認）
                        │
                        ├─ 唯讀工具 ──▶ 既有設計器查詢（GetModules、GetModule、GetRules、GetViews、GetWorkflow…）
                        │
                        └─ 寫入工具 ──▶ McpDesignChangeRequest（冪等外殼，交易一層）
                                           │  ① 比對 moduleVersion
                                           │  ② MCP 專屬收緊：定義不得帶權限與 AI 旗標、不得引用 AI 看不到的欄位、
                                           │     不得影響既有資料
                                           └─▶ 既有設計器指令（巢狀，各自過 DesignerAccess／MasterDesigner／
                                               PermissionAdmin／Validation 與 handler 內守衛，各寫一列稽核）
```

- 工具類別照舊只依賴 `IMediator`（MCP 設計 T4）。外殼的 handler 是一般 Application handler，負責 ①② 與依序送出既有指令。
- MCP 專屬的判斷只會**收緊**，沒有任何放寬（MCP 設計 §2 反目標）。

## 6. 權限與範圍

### 6.1 兩條軸怎麼對應

- 設計器工具一律照對應請求原本的宣告把關（權限軸 §14）：`IDesignerRequest` 的動作軸（讀取、新增、修改、刪除）、共用主檔模組另要系統管理員（`MasterDesignerBehavior`）、應用程式查詢要系統管理員（`ISystemAdminRequest`）。
- 授權軸：任何宣告 `IPermissionAdminRequest` 或經 `PermissionAdminGate` 的寫入在 MCP 通道都是 403 `mcpPermissionAdminDenied`（M8，mcp3-4 答 A 後成為定案）。mcp3 沒有任何會碰到它們的工具；定義裡帶權限或「不提供給 AI」在送出前就拒收（§7.3），不靠 gate 兜底。
- 報表與個人檢視不是設計器請求，照 handler 自己的規則（報表只有擁有者能改；共用檢視要設計器修改權）。

### 6.2 範圍

| 範圍 | 工具 | 誰看得到這個勾選框 |
|---|---|---|
| `design.read` | §7.8 的唯讀工具 | 政策 `mcp.designToolsEnabled` 為是，且使用者有任何設計器動作（`DesignerActionsAsync` 非空） |
| `design.write` | §7.8 的寫入與高風險工具，加 `preview_module_definition` | 同上，且設計器動作含新增、修改、刪除任一 |

- `McpScopes.Requires` 加 `design.write → design.read`（寫入回應會帶出設計，理由同 `business.write`）。
- `Issuable` 從常數改成依使用者算（主控技術決定 T-07）：`me/mcp` 回這個人能勾的範圍；建立權杖時送出不在其中的範圍回 400 `TokenScopeInvalid`（訊息沿用）。
- 權杖建立後，使用者被拿掉設計器權限：權杖照舊有 `design.*`，呼叫由 behavior 回 `forbidden`，不撤銷權杖（比照業務範圍）。
- 政策 `mcp.designToolsEnabled` 關閉時：建權杖畫面不列 `design.*`；既有權杖呼叫設計器工具回 `forbidden`，訊息「系統管理員已關閉 AI 設計器工具」；`tools/list` 不變（MCP 設計 §9.2：清單只依權杖範圍變化）；業務工具不受影響。`whoami` 多回 `designToolsEnabled`。

### 6.3 各開關組合下誰負責

| 組合 | AI 能做的設計動作 | 誰處理 |
|---|---|---|
| `mcp.enabled` 否 | 沒有（整個 MCP 停用） | — |
| `mcp.enabled` 是、`mcp.designToolsEnabled` 否（出廠） | 沒有；權杖畫面不列設計範圍 | 系統管理員決定要不要開 |
| 兩者都是，使用者沒有設計器權限 | 沒有（勾選框不出現） | — |
| 兩者都是，使用者有設計器讀取 | 讀設計 | 使用者自己的權杖 |
| 兩者都是，使用者有設計器新增／修改／刪除 | 依動作軸：建草稿、小改、刪除（刪除要確認） | 使用者確認 AI 的草稿並按「啟用」；權限由權限設定者到權限分頁設定 |
| 共用主檔模組 | 只有系統管理員的權杖能改（`MasterDesignerBehavior`） | 系統管理員 |
| 已關閉積木包的模組 | 讀得到，寫入被既有守衛擋（`conflict`） | 重新開啟積木包後再改 |
| Demo 站（`Demo:LoginEnabled`） | 整個 MCP 停用 | — |

## 7. 核心機制

### 7.1 寫入外殼：`McpDesignChangeRequest`

設計器請求都是 `IAuditedRequest`、不是 `IIdempotentRequest`，`McpWriteAuditBehavior` 不能直接接手它們（`McpWriteAuditBehavior.cs:46-47`）。做法：

- 新請求 `McpDesignChangeRequest(string Tool, JsonElement Arguments)`：`IIdempotentRequest`（因此也是 `ITransactionalRequest`），**不**是 `IAuditedRequest`、`IDesignerRequest`。只在 MCP 通道使用，畫面通道送出直接回 `Forbidden`。
- handler 依 `Tool` 交給對應的命令物件（每個寫入工具一個，Application 內的 `IMcpDesignCommand`），命令做 §7.3、§7.4 的檢查後，以 `ISender` 送出既有設計器請求（巢狀，交易層數 2 以上）。
- 一次呼叫一個外殼：`McpWriteAuditBehavior` 照舊接手最外層、寫 `mcp.<工具>` 那一列並與業務同交易；冪等由 `IdempotencyBehavior` 照舊處理（MCP 通道雜湊加後綴）。
- 巢狀的設計器請求照常過 `DesignerAccessBehavior`、`MasterDesignerBehavior`、`PermissionAdminBehavior`、`ValidationBehavior`，任何一個回失敗，外殼就回該失敗、整筆回滾。
- 高風險（刪除）也走這條：外殼上膛時帶確認資訊，`McpWriteAuditBehavior` 在交易內驗碼與目標版本（同 mcp2b，MCP 設計 §7.4）。不實作 `IMcpConfirmedRequest`（T-03）。
- `McpWriteTargets.Of` 加外殼的對照：目標種類與 id 由命令算好放在請求上（`module`＋模組代碼、`field`＋欄位 id、`option`、`block`、`view`、`report`），稽核與迴圈偵測都用它。

### 7.2 整份定義

- 格式：範本格式 2 的 `modules` 陣列（`TemplateModule`：代號、模組代碼、名稱、區塊、欄位、選項、規則、共用檢視）。工具參數只收 `{ "modules": [...] }`，伺服器包成 `TemplatePackage(FormatVersion: 2, Key: "mcp-definition", Name: 繁中「AI 定義」)` 再驗證（T-04）；AI 不必填範本本身的代號與名稱。
- 為什麼用範本格式不用應用程式套件格式 20：範本格式涵蓋的正好是 mcp3-6 A 的可寫範圍；套件格式還有狀態機、事件、轉換、簽核流程等 AI 不能寫的段落。「從範本建立」的重播流程（`TemplateInstantiator`）就是 D 區 30「沿用從範本建立」。
- 驗證順序（預覽與建立同一份，`McpDefinitionCheck`）：
  1. `TemplateValidator.Validate`（格式、代號、引用）。
  2. 大小上限：沿用 `PackageLimitReader` 讀的 `design.maxModulesPerPackage`、`design.maxFieldsPerModule`、`design.maxOptionsPerField`、`design.maxRulesPerModule`、`design.maxViewsPerModule`（單一來源，不另設；T-05）。
  3. MCP 收緊（§7.3）：任何模組帶非空 `permissions`、任何欄位 `excludeFromAi: true`、任何欄位設定引用 AI 看不到的欄位，都整份拒收。
  4. 模組代碼已存在：列在 `conflicts`。
- `preview_module_definition`（唯讀級別，範圍 `design.write`）：只跑上面四步，不寫任何東西；回 `valid`、`errors`、`conflicts`、`summary`（每個模組：代碼、名稱、區塊數、欄位清單〔代號、標籤、型別、是否必填〕、規則數、檢視數）。沒有確認碼，也不強制先預覽再建立（§14.1 U-01）。
- `create_modules_from_definition`（一般寫入）：同一份驗證，再呼叫 `TemplateInstantiator.InstantiateAsync`（`app: null`、不排除欄位）。全部模組在一個交易內建成，任何一步失敗整筆回滾、不留半成品；模組狀態是草稿（`CreateModuleHandler` 現況）。回應：建出的模組（代碼、id、狀態 `draft`）、`warnings`，以及固定的下一步說明：「已建成草稿，請使用者到『動態模組設計』檢查並按『啟用』；權限請由權限設定者到權限分頁設定」。
- 錯誤帶路徑：`TemplateValidator` 的錯誤是「`<模組代號>.<欄位代號>: 原因`」，工具把冒號前的部分當 `fields` 的鍵、原因當訊息；`TemplateInstantiator` 的失敗本來就以模組代號前綴。這兩處的原因文字目前只有繁中（不經訊息目錄），列已知限制（§12 第 2 點），不在本段改寫驗證器。

### 7.3 MCP 專屬的收緊

三條都只在 MCP 通道判斷，畫面行為不變。

**(1) 權限與「不提供給 AI」：拒收，不略過**

- 定義的 `permissions` 非空、欄位 `excludeFromAi: true` → `invalid_arguments`，鍵 `modules[<i>].permissions`、`modules[<i>].blocks[<j>].fields[<k>].excludeFromAi`。訊息：「AI 不能設定權限；請把建議的群組與動作告訴使用者，由權限設定者到模組的權限分頁設定」／「AI 不能設定『不提供給 AI 工具』，請使用者在設計器的欄位設定勾選」。
- 現行從範本建立遇到沒有權限設定時是「略過並警告」（權限軸 M3）；對 AI 改成拒收，是因為警告文字「你沒有權限設定權限」對 AI 是誤導，而拒收讓 AI 知道要改成「回建議給人」（§14.1 U-06）。
- 逐項工具沒有權限與旗標參數；`update_field` 送給 `UpdateFieldRequest` 的 `ExcludeFromAi` 一律 null（不改）。

**(2) 不能引用 AI 看不到的欄位**

- 「AI 看不到」＝欄位標了「不提供給 AI」，或是依賴它的公式、彙總（`PermissionResolver` 的 AI 連帶遮罩同一份判斷，結構性、不看使用者的資料權限）。
- 新建或**變更了引用**的設定裡，以下位置引用到這類欄位 → `invalid`，鍵指向該設定，訊息「不能引用 AI 看不到的欄位（標了『不提供給 AI 工具』的欄位與依賴它的計算欄位）」：公式、參照帶值的來源（`config.fill`）、帶表頭的值（`parentDefaultField`）、彙總的加總對象與條件、標題樣板、規則的目標（區塊與 `*` 照規則引擎展開成欄位，§14.3 I-11）與條件、檢視的欄位與篩選、報表定義用到的欄位。
- 引用沒變的既有設定不擋：例如欄位原本就帶值自一個被標的欄位，AI 只改它的標籤，照常成功。
- 理由：帶值與帶表頭的值是存檔當下複製成快照，新欄位不受遮罩保護，人類設計者也有這條「轉手路徑」（權限軸 §12.1，L3 已知限制）；AI 可能被提示注入誘導，所以對 AI 直接封住。統一成「看不到就不能拿來設計」，和業務通道「被遮欄位當成看不到」（mcp2a D1）同語意，也比逐條分辨哪種引用會外洩簡單（§14.1 U-04）。
- 不看使用者本人的欄位權限：設計者對新模組本來就沒有資料權限（權限軸-5），看使用者權限會讓 AI 在草稿裡什麼公式都建不了。

**(3) 會影響既有資料的修改：不開放**

`FieldChangeImpact` 擴充成 `DesignChangeImpact`（同一份，仍與 pkg1 共用，T27），回一串影響，每項有種類與筆數：

| 種類 | 什麼時候算 | 筆數 |
|---|---|---|
| `requiredMissing`（既有） | 既有欄位改成必填，模組裡有記錄沒填 | 沒填的筆數 |
| `recalculatesValues`（新） | 改既有公式或彙總的計算設定（公式、結果型別、加總對象、條件）、改數字欄位的小數位，而受影響模組集合（被改的模組，加上以它為來源的彙總所在的父模組，同 `ClosedDataGuard.RejectFormulaRecalcAsync` 的範圍）有未刪除記錄；新增公式或彙總欄位也算（§14.3 I-10） | 受影響的記錄數 |
| `titleChanged`（新） | 換記錄標題欄位或改標題樣板，或改了標題樣板用到的下拉選項名稱（§14.3 補充說明），而模組有未刪除記錄 | 記錄數 |

- MCP 通道：任何一項影響 → `conflict`，`fields` 帶 `code: affectsExistingData`、`kind`、`count`；訊息「這項修改會影響既有資料（{原因}，{N} 筆），AI 不能直接改；請使用者在設計器處理」。不寫入。
- 沒有記錄（草稿、空模組）時沒有影響，照常可改。AI 起草過程中反覆調整公式不受限（§14.1 U-03）。
- pkg1 照舊只把 `requiredMissing` 當成「無法套用」，其他兩種仍照現行（套用時重算），行為不變；pkg1 要不要比照收緊，留給 pkg1 自己決定（§16）。
- 簽核 §8.6 的進行中實例守衛、鎖定資料、流水帳、關閉積木包的守衛照舊在 handler 內，比本條更早或更晚擋到都回 `conflict`，訊息照 handler。

### 7.4 改既有物件要帶 `moduleVersion`

- 修改類工具（`update_module`、`update_block`、`update_field`、`set_field_status`、`reorder_fields`、`update_option`、`save_rules`、`delete_field`、`delete_module`）必填 `moduleVersion`（`describe_module_design` 回的 `version`）。
- 外殼在交易內、送出設計器指令前比對模組現在的 `Version`；不符回 `stale`，訊息「模組設計剛被修改過，請用 describe_module_design 重新讀取後再改」。比對與寫入在同一把寫入鎖內（SQLite 的 `WriteGate`；PostgreSQL 由 `Persistence.Postgres` 既有的交易鎖，實作者照記錄寫入的做法鎖模組列）。
- 理由：`save_rules` 是整份取代、`update_field` 最後送的是整份欄位設定；設計者同時在畫面改、AI 拿舊版本覆蓋，會把人的修改蓋掉。
- 新增類（`add_block`、`add_field`、`add_option`、`create_modules_from_definition`）不比對：不會蓋掉別人的東西。
- 檢視與報表沒有版本欄位，`save_view`、`save_report` 的修改是後寫的蓋前面，和畫面相同（§12 第 4 點）。

### 7.5 速率與開關

- 新政策 `mcp.designToolsEnabled`（§9）。執行器在範圍檢查之後、速率之前判斷：工具範圍是 `design.*` 且政策為否 → `forbidden`（稽核「被拒」、原因 `designToolsDisabled`，計入每日名額，同 mcp2a D8）。政策讀不到或存了壞值 → 當成關閉（fail closed）。
- 新政策 `mcp.designWritesPerMinute`（出廠 10，1–60）：`design.write` 的寫入類呼叫另計一個每分鐘固定窗，和 `mcp.callsPerMinute` 同時生效（取先到者）；超過回 `rate_limited`，訊息「AI 設計器寫入每分鐘最多 {N} 次」。實作照 `McpRateGate` 的固定窗與鎖（記憶體、單一實例，同 MCP 設計 §8.2 已知限制）。
- 理由：設計變更可能觸發整模組重算、影響全公司畫面；比記錄寫入重，需要較低的上限（D 區 34）。D 區 34 原寫成技術限制，這裡改成政策（鐵則 2：上限可設定；T-06）。

### 7.6 冪等與寫入迴圈

- 冪等：每個寫入工具 `idempotencyKey` 必填（MCP 設計 §6.2），同 key 同內容回放、不同內容回 `idempotency_key_reused`；回放不重新判斷權限與遮罩（mcp2a 已知限制，同語意）。
- 迴圈偵測沿用 mcp2a 的機制與兩項政策（`ops.ruleLoopTriggersPerRecord`、`ops.ruleLoopWindowMinutes`），但目標從「記錄」推廣成「設計物件」：
  - `McpToolDescriptor.LoopTargetArg` 旁加 `LoopTargetKind`（出廠 `record`），參數可以是數字或字串（模組代碼）；`McpUsage.CountLoopWritesAsync` 改成收（種類、id），底層 `CountWritesForTargetSinceAsync` 本來就收種類。
  - 偵測的工具與目標：`update_module`（模組）、`update_block`（區塊）、`update_field`、`set_field_status`（欄位）、`update_option`（選項）、`reorder_fields`（區塊）、`save_rules`（模組的規則組，種類 `rule`、id＝模組代碼）、`save_view`、`save_report` 的修改（檢視、報表）。
  - 新增類與整份定義不偵測（同 `create_record`）：AI 一次加 40 個欄位是正常的起草。新增成功列記原因碼 `created`，之後修改同一個物件時不算進次數（§14.3 I-12）；門檻在交易寫入鎖內再查一次（I-13）。
  - 擋下時照 mcp2a：回 `write_loop`、稽核一列被拒、開維運事件 `mcp.writeLoop`；標題改成「AI 權杖 #{權杖 id} 在 {N} 分鐘內修改設計物件（{種類} {id}）達 {M} 次，已暫停它對這個物件的寫入」，指紋＝代碼＋權杖 id＋種類＋id。
- 為什麼對單一物件而不是整個模組計數：AI 一次改 30 個欄位的標籤是正常工作，以模組計會誤擋；迴圈的本質是「同一個東西改來改去」。

### 7.7 高風險：刪欄位、刪模組

- `delete_field`、`delete_module` 標 `HighRiskFloor`，一律高風險，管理員移不出清單（C7）。
- 預演：`CheckDeleteRequest`（設計器刪除權）。`CanDelete` 為否 → 不建確認碼，回 `conflict`，`fields` 帶 `blockers`（種類、所在模組、名稱），AI 據此告訴使用者先處理什麼；沿用設計器規則：欄位要先停用且沒有未刪除記錄在這個欄位有值，模組要不是啟用中且沒有未刪除記錄（手冊「刪除」一節的表）。
- `CanDelete` 為是 → 預演摘要（伺服器產生）：目標（模組代碼、欄位 id 與標籤）、將永久清除的軟刪除記錄、索引、歷程筆數（`PurgeCounts`），以及一句「刪除後無法復原」。目標版本＝模組 `Version`＋`PurgeCounts`＋排序後 blockers 的雜湊；確認時在交易內重算，不符回 `confirmation_invalid`。
- 執行：外殼送 `DeleteFieldRequest(FieldId, Purged)`／`DeleteModuleRequest(Key, Purged)`，`Purged` 用預演時的筆數（既有的「交易內重算不符就拒絕」再擋一次）。
- elicitation 與確認碼兩條路、`mcp.highRiskWithoutElicitation` 都照 mcp2b。
- 刪模組的預演常超過對話框上限（3,000 字）：原本回 `invalid`；px1b 上線且政策選了 `screen` 或 `screenAlways` 時改走 Formwright 畫面確認（px1 U-04，[平台小項目設計](2026-12-05-platform-small-items-design.md) §6.1），`code`（出廠）與 `reject` 行為不變。
- AI 不能停用模組（§1），所以 AI 能刪的模組只有草稿，或人已經停用的模組。

**地板新增造成舊政策值失效（T-09）**：`mcp.highRiskTools` 的地板「少一個就不合法」，上線前存過這項政策的資料庫，存值不含 `delete_field`、`delete_module`，讀取時會變成 `SystemUnusable`，依審查 R2 所有寫入類工具都被拒。改法：讀取時把「只缺地板項目、其他都合法」的存值視為合法並補上地板（`McpPolicies.ReadHighRiskAsync` 本來就會 `UnionWith(Required)`）；透過政策 API 儲存時仍要求含地板。只缺地板之外還有別的問題，照舊 `SystemUnusable`。

### 7.8 工具清單

名稱與描述是固定英文（MCP 設計 T9）；回傳的模組名稱、標籤、規則訊息放 `data` 區、標成不可信資料（MCP 設計 §9.1，D 區 31）。

**`design.read`（唯讀）**

| 工具 | 既有請求 | 參數 | 回傳 |
|---|---|---|---|
| `list_design_modules` | `GetModulesRequest`（設計器讀取） | 無 | 代碼、名稱、狀態（草稿／啟用／停用／關閉）、種類、明細所屬、所屬積木包、`version` |
| `describe_module_design` | `GetModuleRequest`、`GetRulesRequest`、`GetViewsRequest`（只取共用與自己的）、`GetWorkflowRequest`、`GetModulePermissionsRequest`；流程類用各服務既有的列表請求 | `moduleKey`；`include` 選填：`fields`、`rules`、`views`、`workflow`、`flows`、`permissions`，出廠前三項 | 模組設定與 `version`；區塊、欄位（id、代號、型別、標籤、設定、狀態、`excludeFromAi`、`aiMasked`、選項）；規則；檢視；狀態機（唯讀）；流程類（事件、檢查、轉換、簽核流程、列印範本、任務規則）的代碼與名稱（唯讀）；權限（群組與動作，唯讀，供 AI 提建議） |
| `describe_report` | `GetReportRequest` | `reportId` | 報表定義（自己的或分享給自己的） |
| `list_groups` | `GetGroupsRequest`（設計器讀取） | 無 | 群組 id、代碼、名稱（供 AI 建議權限） |
| `list_apps` | `GetAppsRequest`、`GetAppPackagesRequest`（系統管理員＋設計器讀取） | 無 | 已開啟的積木包（代碼、名稱、版本、狀態）與可開啟的套件清單；不是系統管理員回 `forbidden` |

- 設計讀取看得到「不提供給 AI」欄位的**定義**（標 `excludeFromAi: true`，依賴它的計算欄位標 `aiMasked: true`），任何設計工具都不回記錄值（§14.1 U-04）。
- 結果超過 40,000 字回 `result_too_large`，提示改用 `include` 分段讀（`OversizeHint`）。

**`design.write`**

| 工具 | 級別 | 既有請求（巢狀於外殼） | 主要參數 |
|---|---|---|---|
| `preview_module_definition` | 唯讀 | 無（`McpDefinitionCheck`） | `definition` |
| `create_modules_from_definition` | 一般寫入 | `TemplateInstantiator`（重播 `CreateModule`、`AddBlock`、`UpdateBlock`、`AddField`、`AddOption`、`UpdateField`、`ReorderFields`、`UpdateModule`、`SaveRules`、`CreateView`） | `definition` |
| `update_module` | 一般寫入 | `PatchModuleRequest` | `moduleKey`、`moduleVersion`、`changes`（`name`、`icon`、`section`、`titleFieldId`、`titleTemplate`、`tasksEnabled`，沒送的不改） |
| `add_block` | 一般寫入 | `AddBlockRequest`（`Designer: true`） | `moduleKey`、`label` |
| `update_block` | 一般寫入 | `UpdateBlockRequest` | `blockId`、`moduleVersion`、`changes`（`label`、`collapsed`、`columns`） |
| `add_field` | 一般寫入 | `AddFieldRequest`（`Designer: true`、`ExcludeFromAi: false`） | `moduleKey`、`blockId`、`type`、`label`、`config` |
| `update_field` | 一般寫入 | `UpdateFieldRequest`（`Designer: true`、型別取現值、`ExcludeFromAi: null`） | `fieldId`、`moduleVersion`、`changes`（`label`、`blockId`、`config` 以 JSON merge patch 套在現值上） |
| `set_field_status` | 一般寫入 | `SetFieldStatusRequest` | `fieldId`、`moduleVersion`、`status`（`active`／`inactive`） |
| `reorder_fields` | 一般寫入 | `ReorderFieldsRequest` | `blockId`、`moduleVersion`、`fieldIds` |
| `add_option` | 一般寫入 | `AddOptionRequest`（`Designer: true`） | `fieldId`、`label`、`color` |
| `update_option` | 一般寫入 | `UpdateOptionRequest` | `optionId`、`moduleVersion`、`changes`（`label`、`color`、`active`） |
| `save_rules` | 一般寫入 | `SaveRulesRequest`（整份取代） | `moduleKey`、`moduleVersion`、`rules` |
| `save_view` | 一般寫入 | `CreateViewRequest`／`UpdateViewRequest` | `moduleKey`、`viewId`（選填，有＝修改）、`name`、`shared`、`columns`、`filter`、`sort`、`isDefault` |
| `save_report` | 一般寫入 | `CreateReportRequest`／`UpdateReportRequest` | `reportId`（選填）、`name`、`definition` |
| `delete_field` | 高風險（地板） | `DeleteFieldRequest` | `fieldId`、`moduleVersion` |
| `delete_module` | 高風險（地板） | `DeleteModuleRequest` | `moduleKey`、`moduleVersion` |

- 寫入類都多選填的 `confirmationCode`（mcp2b：管理員可把任何寫入工具加進高風險清單）、必填 `idempotencyKey`。
- `update_field` 用 merge patch：AI 只送要改的鍵，伺服器以現值為底合併成整份 `FieldConfig` 再送；送 `type` 會被當成未宣告參數忽略（MCP 設計 §8.1）。
- `add_field`、`add_option`、`add_block` 帶 `Designer: true`，和設計器畫面一樣走共用主檔的歸屬規則。
- 工具描述固定提醒三件事：建出的模組是草稿、要人啟用；權限只能建議；遇到 `affectsExistingData`、`write_loop` 停下來請使用者處理。

## 8. 稽核與歷程

- 每次呼叫一列 `mcp.<工具>`（MCP 設計 §8.1），動作代碼登記進 `AuditActions`（camelCase，例如 `mcp.createModulesFromDefinition`、`mcp.updateField`）；參數摘要照 mcp2a 的去值規則：`definition` 只記模組代號、各模組欄位數與規則數，`config` 只記鍵，標籤與名稱只記長度。
- 寫入類另有子紀錄：外殼不是稽核請求，所以每個巢狀設計器指令照 `AuditBehavior` 各寫一列（`field.add`、`rule.save`、`module.create`…），新舊值照 handler 的 `AuditContext` 補，來源管道是 MCP，與 `mcp.<工具>` 那一列同一個 request id。整份定義建立兩個模組約 30–80 列子紀錄（D 區 33 的「總紀錄加每條指令的子紀錄」；量見 §12 第 5 點）。
- 稽核頁用「來源管道＝MCP」篩選看得到全部；設計器畫面不標「經 AI」（mcp3-7）。
- 記錄歷程不受影響：設計工具不寫記錄；設計變更觸發的公式重算本來就不寫歷程（`RecordHistoryWriter` 的呼叫端沒有重算路徑）。刪欄位、刪模組清除軟刪除記錄的歷程照 `FieldPurge`、`ModuleRemover` 現況。
- pkg1：AI 對已開啟積木包模組的修改，升級預覽算「你改過」（mcp3-漏1），不另做判斷。

## 9. 政策與套件格式

| 代碼 | 說明 | 出廠 | 範圍 | 上下限 | 分類 |
|---|---|---|---|---|---|
| `mcp.designToolsEnabled` | 允許 AI 設計器工具 | 否 | S | — | AI 連線（MCP） |
| `mcp.designWritesPerMinute` | AI 設計器寫入每分鐘上限 | 10 | S | 1–60 | AI 連線（MCP） |

- 沿用，不另設：`mcp.highRiskTools`（多兩個地板項目，選項多 15 個：13 個一般寫入、2 個地板）、`mcp.highRiskWithoutElicitation`、`mcp.callsPerMinute`、`mcp.callsPerDay`、`mcp.confirmTtlSeconds`、`ops.ruleLoopTriggersPerRecord`、`ops.ruleLoopWindowMinutes`、`design.maxModulesPerPackage` 等設計上限。
- 套件格式不升版：整份定義用範本格式 2 現有的結構；應用程式套件格式維持 20。沒有 migration（確認列、稽核表、冪等表都是既有的）。

## 10. 畫面

改到的畫面只有四處，設計器本身不改。

| 畫面 | 改動 |
|---|---|
| 個人「AI 存取權杖」的建立對話框 | 範圍多兩個勾選框（只在 `me/mcp` 有給時出現）：「讀取模組設計：查看模組、欄位、規則、檢視與報表的定義（唯讀）」、「修改模組設計：建立草稿模組，新增與修改區塊、欄位、選項、規則、檢視、報表；刪除欄位與模組要你確認」（mcp3b 上線時先用只講已上線能力的版本，見 §14.3 I-06；「區塊」是 mcp3b 補的，mcp3d 起即此原文，見 §14.5 D-10）；勾「修改」時下方提示要連同「讀取模組設計」一起勾（同業務範圍的提示）。出廠都不勾 |
| 權杖清單（個人頁、管理員「AI 連線」頁） | 範圍欄多兩種標籤的文字 |
| 政策頁「AI 連線（MCP）」分類 | 新增開關與整數兩項；高風險工具清單多 15 個勾選框，其中刪除欄位、刪除模組顯示成勾選且停用（地板）（mcp3b 上線時只多 12 個、清單共 23 個；15 個、26 個是 mcp3 全段完成後的數字） |
| 稽核頁 | 新動作代碼的顯示名稱（四語） |

- 四種寬度（390、820、1366、1920）：建立對話框在 390 寬時範圍勾選框一列一個；政策頁高風險清單 26 個勾選框（mcp3b 時 23 個，見上表）照既有網格換行；都不得橫向捲動。
- i18n：範圍說明、政策標籤與說明、稽核動作名稱、MCP 訊息（§11）在 `shared/i18n/{zh-TW,en-US,th,vi}`；後端訊息走 `IMessageCatalog`。

## 11. 錯誤行為與訊息

| 情況 | 工具結果 | 訊息（繁中） |
|---|---|---|
| 設計器工具關閉 | `forbidden` | 系統管理員已關閉 AI 設計器工具 |
| 沒有對應的設計器動作 | `forbidden`（behavior） | 沒有權限（通用句，MCP 設計 §6.5） |
| 定義帶權限 | `invalid_arguments` | AI 不能設定權限；請把建議的群組與動作告訴使用者，由權限設定者到模組的權限分頁設定 |
| 定義帶「不提供給 AI」 | `invalid_arguments` | AI 不能設定「不提供給 AI 工具」，請使用者在設計器的欄位設定勾選 |
| 引用 AI 看不到的欄位 | `invalid` | 不能引用 AI 看不到的欄位（標了「不提供給 AI 工具」的欄位與依賴它的計算欄位） |
| 定義驗證失敗、超過大小上限 | `invalid`（`fields` 帶路徑） | 照 `TemplateValidator`、`PackageLimitReader` 的原文 |
| 模組代碼已存在 | `conflict` | 照 `CreateModuleHandler`「模組代碼已存在」，鍵前綴模組代號 |
| `moduleVersion` 不符 | `stale` | 模組設計剛被修改過，請用 describe_module_design 重新讀取後再改 |
| 影響既有資料 | `conflict`（`code: affectsExistingData`） | 這項修改會影響既有資料（{原因}，{N} 筆），AI 不能直接改；請使用者在設計器處理 |
| 簽核中、鎖定、流水帳、關閉的積木包、被引用 | `conflict` | 照 handler |
| 刪除被擋 | `conflict`（`fields.blockers`） | 照 `DeleteMessages.Blocked` |
| 設計寫入超過每分鐘上限 | `rate_limited` | AI 設計器寫入每分鐘最多 {N} 次 |
| 迴圈 | `write_loop` | 同一個設計物件在 {N} 分鐘內已被這把權杖修改 {M} 次，已暫停這把權杖對它的寫入，請停下來請使用者確認 |
| 畫面通道送 `McpDesignChangeRequest` | 403 | 通用句（程式錯誤防線） |

新訊息鍵集中在 `McpMessages`（四語）：`DesignToolsDisabled`、`DefinitionPermissionsNotAllowed`、`DefinitionAiExclusionNotAllowed`、`AiMaskedReference`、`DesignStale`、`AffectsExistingData`（含三種原因的子鍵）、`DesignRateLimited`、`DesignWriteLoop`、`DefinitionNextStep`。

## 12. 已知限制

1. 確認碼擋不住會自動連續呼叫的 AI（MCP 設計 §6.3）；刪除仍以 elicitation 為主，手冊照舊提醒不要把高風險工具設成自動允許。管理員可選「一律到 Formwright 畫面確認」（`mcp.highRiskWithoutElicitation` 的 `screenAlways`，px1b，[平台小項目設計](2026-12-05-platform-small-items-design.md) §6；使用者 2026-12-06 裁決 U-01），由人在確認頁按。
2. 定義驗證與實例化的原因文字只有繁中（`TemplateValidator`、`TemplateInstantiator` 不經訊息目錄），英文、泰文、越南文介面的 AI 也拿到繁中原因。改寫驗證器另開票。
3. AI 建的草稿裡，欄位一律沒有「不提供給 AI」標記；敏感欄位要使用者在啟用前到設計器勾。手冊與工具回應的下一步說明都提醒。
4. 檢視與報表沒有版本比對，同時修改後者蓋前者（與畫面相同）。
5. 子紀錄量：整份定義一次可能寫幾十列稽核；以 MCP 設計 §8.1 的估算基準，一天建十個模組約多 500 列，可忽略。
6. 設計寫入每分鐘上限在單一實例記憶體（同 MCP 設計 §8.2）。
7. 刪除預演的目標版本不涵蓋其他模組對被刪欄位的引用之外的變化（例如別人同時改了另一個模組的報表加入引用）：確認時 `DeleteFieldHandler` 會重新規劃、被擋就回 `conflict`，不會誤刪。
8. 「AI 看不到」只看「不提供給 AI」旗標與其連帶，不看群組隱藏：設計者本人對某欄位是群組隱藏時，AI 仍可以拿它做公式或帶值，這是人類設計者既有的 L3、L4 已知限制（權限軸 §13），本段不擴大。
9. 知識庫設計（kn1、kn2）的兩個設定：欄位的 `config.searchable`（可搜尋）由 `update_field` 的 config merge patch 涵蓋，kn1 上線後驗證訊息（`SearchableTypeNotSupported`、`SearchableFieldLimit`）照一般欄位驗證回給 AI；群組讀取條件 `readWhen` 屬權限設定，依 mcp3-4（A）AI 不能寫，`describe_module_design` 的權限段在 kn2 上線後多回條件摘要供 AI 建議（見[知識庫設計](2026-12-05-knowledge-base-design.md) §14 第 8 項）。
10. 對外存取（[對外存取設計](2026-12-05-external-access-design.md) §10.1）：公開表單、入口項目、外部使用者與對外存取設定比照權限設定，AI 不讀不改（沒有對應工具）；`describe_module_design` 不列公開表單與入口的綁定欄位。外部帳號沒有 MCP 權杖。
11. 欄位補強（[核心欄位補強設計](2026-12-05-field-capabilities-design.md) fd1～fd4）：`add_field`／`update_field` 的 config 要能設 `unique`（欄位值不可重複）、格式化文字欄位型別 `richtext`、檢查的 `onLimitChange`；驗證訊息照一般欄位驗證回給 AI。明細附件欄位沿用附件型別，AI 設計明細附件欄位時比照一般欄位。

## 13. 可驗收案例

`[api]` 由 WebAPITests 真的走 `/mcp`；`[ui]` 由前端 vitest 與四種寬度走查；`[manual]` 是實機 client。

**mcp3a 設計讀取**

- **AC-01** 開關 `[api]`：`mcp.designToolsEnabled` 否時，有設計器權限的使用者 `me/mcp` 不含 `design.*`；建權杖送 `design.read` 回 400；已有 `design.read` 的權杖呼叫 `list_design_modules` 回 `forbidden`、稽核原因 `designToolsDisabled`；`tools/list` 和開啟時相同；業務工具照常。
- **AC-02** 誰能勾 `[api]`：政策開啟；沒有設計器權限的使用者 `me/mcp` 不含 `design.*`，送了回 400；只有設計器讀取的人只有 `design.read`；只勾 `design.write` 不勾 `design.read` 回 400 `TokenScopeMissingRequired`。
- **AC-03** 讀設計 `[api]`：一個啟用中、有資料、其中「身分證字號」標了「不提供給 AI」的模組；`describe_module_design` 回所有欄位定義，該欄位 `excludeFromAi: true`、引用它的公式 `aiMasked: true`；整份結果沒有任何記錄值；`data` 區標 `contentTrust`。
- **AC-04** 分段讀 `[api]`：欄位多到超過 40,000 字的模組，不帶 `include` 回 `result_too_large` 與提示；`include: ["fields"]` 成功。
- **AC-05** 應用程式清單 `[api]`：設計者（非系統管理員）呼叫 `list_apps` 回 `forbidden`；系統管理員成功。
- **AC-06** 建權杖對話框 `[ui]`：`me/mcp` 給設計範圍時出現兩個勾選框、出廠不勾；只勾修改時顯示提示；390、820、1366、1920 無橫向捲動。

**mcp3b 逐項寫入**

- **AC-07** 加欄位 `[api]`：對啟用中、有 200 筆記錄的模組 `add_field` 加一個文字欄位；設計器 `GetModuleRequest` 看到新欄位；稽核有一列 `mcp.addField` 與一列 `field.add`，同一 request id、來源管道 MCP。
- **AC-08** merge patch `[api]`：`update_field` 只送 `changes.label`，其餘設定（必填、預設值、帶值）不變；送 `type` 被忽略。
- **AC-09** 版本 `[api]`：讀到 `version` 後畫面改了同模組另一個欄位，AI 用舊 `moduleVersion` 呼叫 `save_rules` 回 `stale`，規則不變。
- **AC-10** 改必填 `[api]`：200 筆裡 30 筆沒填「交期」，`update_field` 設必填回 `conflict`、`affectsExistingData`、`kind: requiredMissing`、`count: 30`，欄位不變；同一修改在沒有記錄的草稿模組成功。
- **AC-11** 改公式 `[api]`：有記錄的模組改既有公式回 `affectsExistingData`、`kind: recalculatesValues`；明細模組的公式改動，表頭有記錄時同樣被擋；空模組成功。
- **AC-12** 引用看不到的欄位 `[api]`：`add_field` 建公式 `{salary}*12`（`salary` 標了不提供給 AI）回 `invalid`；`update_field` 對一個原本就帶值自 `salary` 的欄位只改標籤，成功；把它的帶值改成另一個被標欄位，回 `invalid`。
- **AC-13** 簽核守衛 `[api]`：模組有簽核中的單，`set_field_status` 停用流程條件用到的欄位回 `conflict`，訊息照 handler（簽核 §8.6）。
- **AC-14** 冪等 `[api]`：同 `idempotencyKey` 重送 `add_field` 回放、只多一個欄位；同 key 不同 `label` 回 `idempotency_key_reused`。
- **AC-15** 迴圈 `[api]`：迴圈次數政策設 5；同一權杖對欄位 A `update_field` 第 5 次後回 `write_loop`、開維運事件；對欄位 B 照常；連續 `add_field` 20 次不觸發。
- **AC-16** 設計寫入上限 `[api]`：`mcp.designWritesPerMinute` 設 3，第 4 次寫入回 `rate_limited`；同一分鐘的業務寫入不受影響。
- **AC-17** 報表與檢視 `[api]`：`save_report` 建的報表只有權杖擁有者在 `list_reports` 看得到；沒有設計器修改權的人 `save_view` 帶 `shared: true` 回 `forbidden`，`shared: false` 成功。
- **AC-18** 沒有權限工具 `[api]`：`tools/list` 沒有任何改權限、開關積木包、啟用模組、寫狀態機或流程的工具；`update_field` 的 schema 沒有 `excludeFromAi`。
- **AC-19** pkg1 `[api]`：AI 改了已開啟積木包模組某欄位的標籤，升級預覽把該欄位的標籤屬性列為「只有客戶改」。

**mcp3c 整份定義**

- **AC-20** 預覽 `[api]`：送一份第二個模組公式引用不存在欄位的定義，`preview_module_definition` 回 `valid: false`、錯誤鍵含該模組與欄位代號；資料庫沒有任何新模組；稽核一列、級別唯讀。
- **AC-21** 建草稿 `[api]`：送「設備」「保養紀錄」（保養紀錄參照設備、含下拉、必填、一條規則、一個共用檢視）；兩個模組狀態都是 `draft`；一般使用者 `list_modules` 看不到；回應含下一步說明。
- **AC-22** 拒收權限與旗標 `[api]`：定義帶 `permissions` 或 `excludeFromAi: true` 回 `invalid_arguments`，鍵指到該位置，沒有建立任何東西。
- **AC-23** 不留半成品 `[api]`：第二個模組的公式在實例化時才失敗，回錯誤、第一個模組也不存在、沒有子稽核列。
- **AC-24** 大小上限 `[api]`：`design.maxModulesPerPackage` 設 1，送兩個模組的定義回 `invalid`。
- **AC-25** 實機 `[manual]`：Claude Code 與 Codex 各用一把權杖，從零起草「設備」「保養紀錄」兩個模組；人在設計器看到的區塊、欄位、選項、規則、檢視與定義一致，按「啟用」後選單出現。Codex 未驗到時標「未驗證」。

**mcp3d 刪除**

- **AC-26** 刪欄位 `[api]`：欄位仍啟用時預演回 `conflict`、`blockers` 含 `fieldActive`，不建碼；停用後預演回清除筆數與確認碼；帶碼送出後欄位不存在；稽核預演與確認兩列、級別高風險。
- **AC-27** 版本改變 `[api]`：預演後畫面改了同模組，帶碼送出回 `confirmation_invalid`，欄位還在。
- **AC-28** 刪草稿模組 `[api]`：AI 建的草稿 `delete_module` 經 elicitation 同意後刪除；啟用中的模組預演回 `blockers` 含 `moduleActive`。
- **AC-29** 地板 `[api]`：政策 API 把 `mcp.highRiskTools` 存成不含 `delete_field` 回 400；資料庫直接存一個 mcp3 之前的合法值（只有刪除記錄與簽核），寫入類工具照常可用、`delete_field` 仍是高風險。
- **AC-30** 政策頁 `[ui]`：高風險清單顯示刪除欄位、刪除模組勾選且停用；新增兩項政策；四種寬度無橫向捲動。

## 14. 代為決定的事

### 14.1 使用者行為類

| # | 裁決 | 決定（推薦） | 例子 | 推薦理由 | 選錯的代價 |
|---|---|---|---|---|---|
| U-01 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 建草稿前不強制先預覽；預覽是給 AI 自己檢查與向人說明用 | 使用者說「幫我建設備保養模組」，AI 可以直接建成草稿，再請使用者到設計器看 | 草稿對其他人不可見、可刪，設計器「預覽」分頁就是完整全貌；真正的關卡是人按「啟用」（mcp3-2）。這是對 mcp3-1「同意後建草稿」的解讀，字面不同處見 §4 末段。強制預覽要多一個預覽碼綁定，擋不住會自動連續呼叫的 AI | 反過來要加預覽碼與綁定（約一個小工作），AI 多一次往返 |
| U-02 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | AI 可以停用、重新啟用欄位 | AI 起草時加錯欄位，先停用再刪除；或在已啟用模組停用不用的欄位 | 停用保留資料、可復原，屬「不影響既有資料」；沒有它，AI 刪不了自己加錯的欄位 | 反過來：AI 只能刪人已停用的欄位，起草修錯要人介入；啟用中的模組被 AI 停用欄位時，使用者表單少一欄（可由設計者重新啟用） |
| U-03 | 依既有裁決定案（platform.md mcp3-3） | 「影響既有資料」除了既有的「改必填而有記錄沒填」，再加「有記錄時改公式、彙總、小數位」與「有記錄時換標題」；這幾種 AI 一律不能做，沒有記錄時照常可改 | 銷售單有 500 筆，AI 想把稅額公式從四捨五入改成無條件捨去 → 被擋，請設計者在設計器改；草稿模組裡怎麼改都行 | mcp3-3 只開「不影響既有資料」的修改；改公式會重算並改寫既有記錄的值，簽核 §8.6 也把這幾種列為「會改寫記錄值的定義」 | 反過來：AI 能一次改掉幾百筆既有金額；改嚴：AI 起草時也不能調公式，起草變很難用 |
| U-04 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 設計讀取看得到「不提供給 AI」欄位的定義（不含值）；AI 新設的任何設定都不能引用這類欄位 | 人資模組的「薪資」標了不提供給 AI：AI 讀設計時看得到有這個欄位，但不能建「年薪＝薪資×12」，也不能建從薪資帶值的欄位 | 旗標保護的是值；讓 AI 看到結構可以避免它再建一個重複的「薪資」欄位。帶值與帶表頭的值會把值複製成不受遮罩保護的快照，統一封住最簡單 | 反過來（連定義都藏）：AI 改規則、排序時看不到全貌，整份取代的工具可能誤刪人設的規則；放寬（准引用）：AI 被提示注入時能建出把薪資複製出來的欄位 |
| U-05 | 依既有裁決定案（platform.md mcp3-4（A）） | AI 建的報表只屬於權杖擁有者，不能分享給群組；共用檢視照畫面規則（要設計器修改權） | AI 幫業務主管建「本月各區業績」報表，主管自己看得到；要給全組看，主管到畫面按分享 | 分享決定誰看得到資料，比照權限只給建議；報表本來就以擁有者為準 | 反過來要開分享工具，等於讓 AI 決定資料曝光範圍；目前做法的代價是多一次畫面操作 |
| U-06 | 依既有裁決定案（platform.md mcp3-4（A）） | 定義帶權限建議或「不提供給 AI」標記時整份拒收，不是像從範本建立那樣略過並警告 | AI 送的定義帶「業務群組可讀取」→ 回錯誤，AI 改成把建議講給使用者聽 | 「略過」對 AI 不明顯，它會以為權限已設好；拒收讓 AI 學到「權限只能建議」（mcp3-4） | 反過來：AI 建好模組卻以為已授權，使用者以為同事看得到；目前做法 AI 要重送一次 |
| U-07 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 建個人報表、個人檢視也只開在「修改模組設計」範圍下，沒有設計器權限的人不能叫 AI 建報表 | 一般業務想叫 AI 建自己的報表 → 權杖畫面沒有設計範圍，只能到報表頁自己建 | 設計範圍的勾選框只給設計者，規則簡單；報表定義屬設計類工具 | 反過來要把 `save_report` 放進 `business.write`，範圍語意變得混雜；目前做法一般使用者少一個 AI 能力 |

### 14.2 技術類（主控技術決定，可推翻）

| # | 決定 | 理由 |
|---|---|---|
| T-01 | 寫入用冪等外殼 `McpDesignChangeRequest` 包既有設計器請求 | 設計器請求是稽核請求、不是冪等請求，外殼讓 mcp2a 的冪等、寫入稽核、確認全部照用，不改 50 多個設計器請求 |
| T-02 | 子紀錄＝每個巢狀設計器指令各自的稽核列（不再包一層 `template.instantiate`） | 正好就是 D 區 33；外殼不是稽核請求，`AuditBehavior` 自然逐條寫 |
| T-03 | 刪除走寫入路徑驗碼，不用 `IMcpConfirmedRequest` | 一條路徑；管理員要把設計寫入工具加進高風險清單時同樣適用 |
| T-04 | 整份定義用範本格式 2 的 `modules`，伺服器補範本代號與名稱（調整 D 區 29「最新的套件格式」） | 範本格式剛好是可寫範圍；套件格式的流程段落 AI 不能寫 |
| T-05 | 定義大小上限沿用 `design.*` 政策（調整 D 區 34「列進可寫死清單」） | 單一來源，已是可設定的政策 |
| T-06 | 設計寫入每分鐘上限做成政策 `mcp.designWritesPerMinute`，出廠 10 | 鐵則 2；10 次足夠逐項小改，起草走整份定義 |
| T-07 | `McpScopes.Issuable` 改成依使用者計算，建立時驗證 | 畫面與後端同一份判斷 |
| T-08 | 迴圈偵測推廣到設計物件、只對修改類 | §7.6 |
| T-09 | 地板缺項的舊政策值讀取時補地板、不算壞值；寫入仍要求含地板 | 不然 mcp3 上線瞬間所有 AI 寫入都被拒（§7.7） |
| T-10 | 修改類必帶 `moduleVersion`，比對在交易與寫入鎖內 | 防止整份取代蓋掉人剛做的修改 |
| T-11 | 驗證錯誤鍵用 `TemplateValidator` 的「模組代號.欄位代號」，不另做 JSON Pointer（調整 D 區 29） | 不在本段改寫驗證器；AI 拿代號就能定位 |
| T-12 | 政策關閉時 `tools/list` 不變、呼叫回 `forbidden` | MCP 設計 §9.2 清單只依範圍變化 |
| T-13 | `describe_module_design` 用 `include` 分段，出廠讀欄位、規則、檢視 | 控制回應大小（40,000 字） |
| T-14 | 「AI 看不到」用結構性判斷（旗標與連帶遮罩），不看使用者資料權限 | 設計者對新模組沒有資料權限（權限軸-5），看使用者權限會讓草稿裡什麼都建不了 |

### 14.3 mcp3b 實作時代為決定（2026-12-08，實作者暫定，主控可推翻）

設計沒寫到的分岔，照「最保守」做（拒絕或不開放）。

| # | 決定 | 類別 |
|---|---|---|
| I-01 | 新增必填欄位、重新啟用必填欄位，而模組有記錄沒有值，也算 `requiredMissing` | 使用者行為 |
| I-02 | 有記錄時重新啟用公式或彙總欄位算 `recalculatesValues` | 使用者行為 |
| I-03 | 標籤與名稱逐語系合併：只送一個語系時其他語系保留 | 使用者行為 |
| I-04 | `save_view` 修改既有檢視時帶的 `shared` 和現況不同 → `invalid`（鍵 `shared`） | 使用者行為 |
| I-05 | `changes` 只收 §7.8 列出的鍵，其他鍵 → `invalid_arguments`；merge patch 合併後有未知設定鍵 → `invalid`（鍵 `changes.config`） | 技術 |
| I-06 | 「修改模組設計」勾選框文案先用已上線的能力 | 使用者行為 |
| I-07 | `design.write` 的勾選資格：設計器新增、修改、刪除任一項 | 使用者行為 |
| I-08 | 設計寫入上限在範圍、開關與每分鐘呼叫上限之後計次：被這三關擋下的不計，之後參數錯誤或被守衛擋下的照計（同 `mcp.callsPerMinute` 的計法） | 技術 |
| I-09 | `save_view`、`save_report` 遇到別人的檢視或報表時，當成沒有現況（引用差集不拿別人的定義放寬），由 handler 回不存在或禁止 | 技術 |
| I-10 | 有記錄時新增公式或彙總欄位算 `recalculatesValues`（同 I-02） | 使用者行為 |
| I-11 | 規則目標照規則引擎展開後再比對 AI 看不到的欄位：區塊目標展開成區塊內欄位，`*`（整筆記錄）展開成模組所有欄位；模組有任何 AI 看不到的欄位，以 `*` 為目標的規則就存不了 | 使用者行為 |
| I-12 | 迴圈計數排除新增成功列：新增區塊、欄位、選項，以及沒帶 id 的 `save_view`、`save_report`，成功列的原因碼記 `created`（稽核頁照原始碼顯示，同既有 MCP 原因碼）；新增選項的稽核目標是新選項（`option` 與新 id），不是父欄位 | 技術 |
| I-13 | 寫入迴圈在交易寫入鎖內重查一次（執行器的預檢在交易外，並行呼叫會一起越過門檻）；鎖內擋下時同樣回 `write_loop`、稽核記被拒、開維運事件 | 技術 |

補充說明：

- I-01、I-02：新增必填欄位時，既有記錄都沒有值；重新啟用公式或彙總欄位會整批重算並寫回記錄值（`SetFieldStatusHandler` 同一判斷）。兩者都是「會影響既有資料」，§7.3 (3) 的表沒列到，比照從嚴。反過來放行的代價：AI 一次讓幾百筆記錄存不了檔，或改寫既有金額。
- I-04：不讓 AI 藉修改把個人檢視變成共用、或把共用檢視收回成個人；要改共用與否請在畫面另存。
- I-06：§10 的原文提到「建立草稿模組」「刪除欄位與模組要你確認」，這兩項分別在 mcp3c、mcp3d 才上線。mcp3b 的文案是「修改模組設計：新增與修改區塊、欄位、選項、規則、檢視、報表；會影響既有資料的修改要你在設計器做」（四語在 `shared/i18n`）；mcp3c、mcp3d 上線時再改回 §10 的原文。
- I-07：和設計器畫面一致，只有讀取權的人不能改設計，所以不給 `design.write`。同一個判斷也用在執行時：`save_view`（個人檢視）、`save_report` 每次呼叫都重查使用者目前仍有設計器新增、修改、刪除任一項，權杖建立後被撤銷設計器權限就回 `forbidden`；共用檢視另外仍要模組的修改權（2026-12-08 codex 審查 R1）。
- I-01 擋下時（`requiredMissing`），訊息另外提示替代做法：「可以改成先建成非必填欄位，請使用者補完既有記錄的值後再改成必填」（四語，訊息鍵 `McpAffectsExistingDataRequiredMissing`）。
- 選項改名的影響（2026-12-08 codex 審查 R2）：下拉欄位用在標題樣板裡、選項的系統預設語系標籤變了、模組有記錄時，改名會重寫既有記錄的標題，算 `titleChanged`。判斷與 `UpdateOptionHandler` 的重寫條件共用同一個函式。
- I-10：新增公式欄位會整模組計算並寫回值，新增彙總欄位會重算父模組的彙總值；和 I-02 同理從嚴。
- I-11：`*` 也展開，是因為規則引擎把整筆記錄目標套到所有欄位；被標的欄位一樣會被設成唯讀或隱藏。錯誤訊息是通用句，不點名是哪個欄位。代價：模組裡只要有一個 AI 看不到的欄位，AI 就不能寫以整筆記錄為目標的規則，要請使用者在設計器做。
- I-13：重播（同 `idempotencyKey` 同內容）在冪等層直接回放，不進到重查，所以不計次也不會被擋。

### 14.4 mcp3c 實作時代為決定（2026-12-10，實作者暫定，主控可推翻）

同 §14.3：設計沒寫到的分岔照「最保守」做。

| # | 決定 | 類別 |
|---|---|---|
| C-01 | `preview_module_definition` 除了 `design.write` 範圍，也要設計器新增權（和建立同一關）；沒有就回 `forbidden` | 技術 |
| C-02 | 預覽的 `valid` ＝沒有錯誤**且**沒有衝突；有衝突時 `valid: false`、`errors` 可能是空的 | 技術 |
| C-03 | 建立前先查模組代碼：任一已存在就回 `conflict`（機器碼 `moduleKeyExists`，`fields` 帶 `module`、`key`），訊息新鍵 `McpDefinitionModuleKeyExists`「模組代碼已存在：{代碼}」（四語），不進實例化 | 技術 |
| C-04 | 定義只收範本格式 2 的已知屬性：未知屬性、`config` 的未知鍵、直接寫欄位 id 的三個設定（`parentDefaultFieldId`、`toleranceFieldId`、`perUnitOfFieldId`，要改用代號版）、`extensible`，一律 `invalid_arguments`，鍵指到該位置（`modules[i]...`） | 技術 |
| C-05 | 匯入範本已有的「明細追溯不收」同樣適用：`relation` 是明細追溯的參照欄位回 `invalid` | 技術 |
| C-06 | 多語文字（名稱、標籤）收字串或語系物件，和範本匯入相同 | 技術 |
| C-07 | 回應的 `nextStep` 依請求語系放 `data`；訊息照 §7.2 原文，畫面名稱用實際的「動態模組設計」「啟用」 | 技術 |
| C-08 | 稽核目標：只建一個模組時記模組代碼，建好幾個時留空（參數摘要仍列出全部代號） | 技術 |
| C-09 | 「不能引用 AI 看不到的欄位」：範本代號只解析到同一份定義的欄位，而 AI 送的欄位一律沒有旗標（C-04），結構上碰不到；仍在實例化後對新欄位設定跑一次 §7.3 (2) 的檢查，命中就回 `invalid` 並整批回滾（防禦，日後範本格式能引用既有欄位時才有作用） | 技術 |
| C-10 | 大小上限用的五項 `design.*` 政策，政策頁說明目前寫「匯入與開啟積木包時檢查」，沒提 AI 起草也會檢查；本段不改政策說明文字，手冊 §24.9 已寫明 | 使用者行為（待主控確認是否補說明） |
| C-11 | （審查 r1 M1，2026-12-10）整份定義的驗證改用套件驗證：把定義包成只有模組、目前格式的積木包跑 `AppPackageValidator.Validate`（結構層的欄位設定巢狀鍵與形狀、引用層的 `TemplateValidator` 與帶值、守衛、查表等代號引用），錯誤鍵照套件的「模組代號.欄位代號」。連帶：參照其他積木包的模組（`refTarget.app`）一律拒收（定義沒有 requires.apps；原本實例化會留下沒換掉的代碼）；參照既有實體的目標自動列進 requires.entities；名稱與標籤照套件要求繁中必填。畫面的範本匯入與積木包匯入行為不變 | 技術 |
| C-12 | （審查 r1 M2，2026-12-10）設定值型別在參數解析就驗：和 `FieldConfig` 同形的鍵直接試轉，代號引用的 `parentDefaultField`、`rollup` 各項要是字串（`rollup.condition` 是物件），錯了回 `invalid_arguments`、鍵到該設定。實例化轉換時才發現的型別錯（套件驗證沒查型別的巢狀值，例如查表的 `asSystem`）由 `TemplateInstantiator` 包成 `TemplateFieldConfigException`（仍是 `JsonException`），建立命令轉成 `invalid`、鍵「模組代號.欄位代號.config」，外殼整批回滾 | 技術 |
| C-13 | （審查 r2 M1，2026-12-10）「實例化會丟掉的設定值」改用通用的試算判斷，不再逐鍵補白名單：用實例化同一份轉換（`TemplateInstantiator.IdMap.Config`，所有代號配假 id，照實例化挑最後寫進欄位的那一輪）算出每個欄位的 `FieldConfig`，再逐一改動輸入設定的每個葉值重算，結果不變＝這個值會被丟掉，回 `invalid_arguments`、鍵是完整路徑（例如 `modules[1].blocks[0].fields[2].config.lookup.date.timezone`）；基準就轉換失敗的欄位回該欄位的 `config`。範本驗證有錯（結構壞了）時不試算 | 技術 |
| C-14 | （審查 r2 M2，2026-12-10）範本驗證先跑，有錯就只回報範本錯誤、不進套件驗證（套件的引用層假設代號唯一，重複代號會拋例外） | 技術 |
| C-15 | （審查 r2 M3，2026-12-10）自動組出的 requires.entities 合併擴充模組的 `hostEntityKey`，擴充模組照舊可起草 | 技術 |
| C-16 | （審查 r3 M1，2026-12-10）試算改動數字時不做算術：換成 0，原值是 0 就換 1。超出 decimal 範圍的數字（`79228162514264337593543950335`、`1e100`）照常試算，被丟掉就回 `invalid_arguments`、完整路徑，不再變成 `internal_error` | 技術 |
| C-17 | （審查 r3 M2，2026-12-10）規則條件、檢視篩選與彙總條件（`rollup.condition`）在參數解析做遞迴形狀驗證，鍵集合照條件語意的權威來源 `ConditionParser`：群組只有單一 `all`／`any` 且是陣列；條件只收 `field`、`op`、`value`，`field`、`op` 是字串；`value` 物件帶 `fieldRef` 時只能有這一個鍵、值是代號字串。違反回 `invalid_arguments`，鍵是完整路徑（例如 `modules[0].rules[0].condition.value.memo`、`modules[0].rules[0].condition.all[0].value.memo`） | 技術 |
| C-18 | （審查 r3 S2，2026-12-10）試算移出同步的參數解析，改由唯讀請求 `McpDefinitionProbeRequest`（工具只能經 ISender）在工具執行時先查設計上限政策（模組、欄位、選項、規則、檢視數，和驗證同一份 `PackageLimitReader`）：結構壞了或超過上限就不試算，只回驗證的錯誤（建立 `invalid`、預覽 `valid: false`）；每次轉換與複製設定之前檢查取消，含第一次基準轉換（#275）。試算請求要設計器新增權（`IDesignerRequest`，和預覽、建立相同），沒有權限就不試算，預覽直接回 `forbidden`；建立把拒絕結果帶進冪等外殼，命令不執行、不再查一次權限（兩次查詢之間權限可能變，沒試算過的定義不得被接受），所以同 key 回放（§7.6）、`idempotency_key_reused`、`confirmation_invalid` 仍先於 `forbidden`（#275）。高風險預演的參數檢查只跑同步解析（不試算），實際執行時才試算 | 技術 |

補充說明：

- C-01：預覽會說出哪些模組代碼已存在，等於能探測模組代碼；設計器讀取權本來就看得到全部模組，這裡從嚴比照建立要新增權，沒有新增權的人用預覽也沒意義。
- C-04：範本匯入（`TemplateJson.Options`）對未知屬性是略過；對 AI 改成拒收（`UnmappedMemberHandling.Disallow` 加 `config` 鍵白名單），免得 AI 以為設定生效（review-checklist 第 6 類）。畫面的範本匯入行為不變。
- C-09：測試以單元與整合測試覆蓋白名單，複驗路徑本身在目前格式下無法由外部輸入觸發。
- C-11：範本驗證不查帶值（`config.fill`）的對應，實例化又把解析不了或不是字串的對應整組略過，審查 r1 的反例（`"map":[{"from":123,"to":456}]`）會建立成功卻沒有帶值。不另寫一套檢查，直接共用積木包匯入的兩層驗證；只在 MCP 入口從嚴，不改範本匯入。
- C-12：保險層只包轉換本身（純記憶體運算，沒有發出 SQL），不會吞掉資料庫錯誤；其他呼叫端（從範本建立、開啟積木包）拿到的仍是 `JsonException`，行為不變。C-13 上線後，轉換才會發現的型別錯在試算時就被擋下（基準轉換失敗），保險層外部輸入到不了，留作防禦。
- C-13 為什麼涵蓋全部：比的是實例化真正寫進欄位的結果，不管值是在重組物件時漏掉、照抄後被 `FieldConfig` 反序列化忽略、還是因代號解析不了而整組略過，都會表現成「改了也沒差」。改動一律產生不同的值（字串加後綴、數字換成 0 或 1、布林反轉、null 與空物件換成字串，C-16），有作用的值一定會讓結果不同或讓轉換拋例外（拋例外算有作用）。已知不涵蓋：① 欄位設定以外的部分（規則條件、檢視、模組屬性）：規則條件與檢視篩選的轉換並非整段照抄——`value.fieldRef` 物件會被重建成只剩 `fieldRef`，其他鍵靜默丟掉，改由 C-17 的形狀驗證擋；其餘由型別的 Disallow 與既有驗證處理；② 引用其他積木包的設定（假對照表沒有主檔；這類定義在套件驗證一律拒收，C-11）；③ 實例化以外的後續處理（設計器指令自己的驗證）不在試算內。誤判的檢查：內建積木包所有只引用自己的欄位設定（300 個以上）試算都沒有被判成會丟掉（`McpDefinitionProbeTests`）。只在 MCP 入口使用，範本匯入與積木包匯入行為不變。
- C-17 為什麼選形狀驗證、不把試算套到條件：條件的鍵集合是封閉的（`ConditionParser` 對條件以外的鍵一律報格式錯誤），照它檢查就涵蓋全部條件鍵，包含試算判斷不了的情況（例如 `value.fieldRef` 寫成數字會被當成原始 id 照抄，試算比對結果會有差異、判成「有作用」）。欄位存不存在、運算子、值的型別、深度與數量照舊由範本驗證與存檔時的 `ConditionParser` 判斷。彙總設定裡的 `rollup.condition` 同樣過形狀驗證（它也經同一份條件轉換），會被丟的鍵另外也會被試算找到。只在 MCP 入口從嚴，範本匯入與積木包匯入行為不變。
- C-18 的剩餘風險：單一欄位設定的葉值數沒有政策上限（設計上限只管模組、欄位、選項、規則、檢視數），試算成本約為「葉值數 × 一次轉換」；試算前要先通過權杖的 `design.write` 範圍與設計器新增權（#275），請求中斷時可取消，沒有另設寫死的葉值上限。
- 實例化重組或挑鍵的地方與 MCP 入口的防線（審查 r3 盤點，2026-12-10）：欄位設定的轉換（帶值、守衛、上層過濾、履約上下限、帶值鏈、查表、位數來源、轉換係數、明細挑選、唯讀追溯、彙總、`refTarget.app` 移除、公式與預設值代號替換、第一輪移除延後寫入的鍵）由試算涵蓋（C-13、C-16）；規則與檢視的條件由形狀驗證涵蓋（C-17）；規則的目標與選項限制、檢視的欄與排序、標題樣板只做代號換 id，代號不存在由範本驗證報錯，沒有丟鍵；區塊欄數超過欄數政策會被夾到上限（範本與積木包同樣行為，是改值不是丟鍵，未另設防線）；排除欄位造成的整條略過（規則、檢視篩選、欄位例外、選項範圍）在 MCP 不會發生（不排除欄位、沒有權限設定）。
- 勾選框文案（§15 末段）：mcp3c 只補「建立草稿模組」，現為「修改模組設計：建立草稿模組，新增與修改區塊、欄位、選項、規則、檢視、報表；會影響既有資料的修改要你在設計器做」（四語）；「會影響既有資料…」那半句在 mcp3d 換成「刪除欄位與模組要你確認」時再一起處理。

### 14.5 mcp3d 實作時代為決定（2026-12-10，實作者暫定，主控可推翻）

同 §14.3：設計沒寫到的分岔照「最保守」做。

| # | 決定 | 類別 |
|---|---|---|
| D-01 | AI 看不到的欄位（標了「不提供給 AI」與依賴它的計算欄位，`McpDesignAiMask`）AI 不能刪；模組裡有任何這類欄位，整個模組 AI 也不能刪。回 `invalid`（共用的錯誤對照，和其他設計工具的 `ServiceResult.Invalid` 相同；`fields` 的鍵是 `fieldId`／`moduleKey`；審查 r1 M3 統一），新訊息鍵 `McpDeleteAiHidden`（四語），請使用者在設計器處理 | 使用者行為（待主控確認） |
| D-02 | 預演也比對 `moduleVersion`（兩個工具都必填）：不符回 `stale`、不產生確認碼，和逐項修改工具一致 | 技術 |
| D-03 | 擋下時回 `conflict`（機器碼 `deleteBlocked`，訊息沿用設計器的 `DeleteMessages.Blocked`，目前只有繁中，既有限制），`fields.blockers` 是 blockers 陣列的 JSON 字串（`kind`、`moduleKey`、`id`、`name`、`count` 等，同 `CheckDeleteRequest`） | 技術 |
| D-04 | 目標版本＝SHA-256（目標、模組 id 與 `Version`、三種清除筆數、排序後 blockers 的種類／模組／id／筆數）前 32 字；不含名稱，避免請求語系不同造成誤判不符。模組 id 不重用：預演後模組被刪、再建同代碼同版本的模組，舊確認碼回 `confirmation_invalid`（審查 r1 M1） | 技術 |
| D-05 | 預演、確認時重算目標版本、外殼執行前重檢共用同一個唯讀請求 `McpDesignDeletePreviewRequest`；執行送 `DeleteFieldRequest(FieldId, Purged)`／`DeleteModuleRequest(Key, Purged)`，`Purged` 用交易內重算的筆數——`McpWriteAuditBehavior` 已在同一交易比對含筆數的目標版本，等同預演時的筆數 | 技術 |
| D-06 | 預演摘要：`{tool, target{kind, moduleKey, moduleName, fieldId?, fieldLabel?}, purge{records, indexRows, historyRows}}`，名稱與標籤依請求語系、在對話框可截短（Descriptive）；`Notice` 新訊息鍵 `McpDeleteIrreversible`（四語）。摘要固定很短，實務上不會超過對話框 3,000 字；超過時照原行為回 `invalid`（px1b 未上線） | 技術 |
| D-07 | 刪除工具計入設計寫入每分鐘上限（含預演呼叫，和其他 `design.write` 寫入類工具同一套計數）；不納入迴圈偵測（刪掉的物件不會再被改） | 技術 |
| D-08 | 稽核目標：`delete_field` 記欄位（`field`＋欄位 id）、`delete_module` 記模組代碼；兩個動作代碼 `mcp.deleteField`、`mcp.deleteModule` 標高風險 | 技術 |
| D-09 | T-09 做成通用機制：`PolicyDefinition.NormalizeStored` 對有地板的多選代碼政策，存值只缺地板時補上再驗；資料庫存值與部署設定值（`PolicyEnvironmentDefaults`）都適用。政策 API 寫入仍用嚴格的 `Normalize`（缺地板回 400） | 技術 |
| D-10 | 建權杖「修改模組設計」文案保留 mcp3b 加的「區塊」（§10 原文漏列，AI 確實能新增與修改區塊），§10 同步補上 | 使用者行為（文案，待主控確認） |
| D-11 | 刪除工具成功時 `data` 照 handler 原樣回（刪除請求沒有回傳資料） | 技術 |
| D-12 | （審查 r1 M2）擋下時 `blockers` 依呼叫者可見性遮罩：讀不到的檢視（別人的個人檢視，或所在模組不可讀、是明細、沒有讀取權——同檢視清單，共用 `ViewReadAccess`，審查 r2 M4）、沒分享給他的報表（`ReportAccess.CanView`）、不是他的也沒指派給他的儀表板（`DashboardAccess.FindAsync`），以及別人的儀表板個人版（呼叫者現在仍讀得到母版、而且自己的個人版也引用目標時才列出；只看得到母版不算，審查 r2 M5；取消指派後保留的個人版也遮罩，審查 r3 M6）；看不到的依種類合併成一條（`id`、`moduleKey` 為 null，`name` 是「你看不到的引用來源 N 個……」，`count` 是筆數，新訊息鍵 `McpDeleteHiddenSources` 四語）。引用檢查照樣看全庫、照樣擋刪。設計器畫面的刪除檢查（`GET …/delete-check`）與刪除 409 自 #279 起共用同一份遮罩（`DeleteSourceMask`，遮罩列另帶 `hidden: true`；安全刪除設計「後端 API」） | 技術（安全） |

## 15. 切段

子段各自可上線，順序 mcp3a → mcp3b →（mcp3c、mcp3d 可平行）。相依：mcp2b（已上線）、權限軸（已上線）、pkg1（已上線，共用 `FieldChangeImpact`）。與 mcp4 無相依。

| 子段 | 範圍 | 驗收 |
|---|---|---|
| mcp3a 設計讀取 | 政策 `mcp.designToolsEnabled`；`Issuable` 依使用者；`design.read` 可建立；五個唯讀工具；建權杖對話框兩個勾選框中的「讀取」；`whoami` 多一欄；手冊 §24.9 前半 | AC-01–06 |
| mcp3b 逐項寫入 | 外殼與命令；`design.write`、範圍相依；`moduleVersion`；`DesignChangeImpact`；AI 看不到的欄位守衛；設計寫入上限政策；迴圈推廣；12 個逐項寫入工具；稽核動作四語；建權杖「修改」勾選框（文案先用 §14.3 I-06 的版本） | AC-07–19 |
| mcp3c 整份定義 | `McpDefinitionCheck`；預覽與建立兩個工具；實機「從零建兩模組」 | AC-20–25 |
| mcp3d 刪除 | 兩個地板工具；預演與目標版本；T-09 政策讀取；政策頁地板顯示 | AC-26–30 |

mcp3c、mcp3d 上線時，要把建權杖對話框「修改模組設計」勾選框的四語文案改回 §10 的原文（mcp3b 先用 §14.3 I-06 的版本）：「建立草稿模組」在 mcp3c 上線、「刪除欄位與模組要你確認」在 mcp3d 上線，兩段都上線後才是 §10 原文；只上線其中一段時，文案只補那一段的能力。

**Demo 種子**：Demo 站開著 `Demo:LoginEnabled`，整個 MCP 停用（MCP 設計 §5.1），所以四個子段都「Demo 站無可示範」；政策頁的新開關在 Demo 站看得到、出廠關閉。成功路徑與失敗分支（被擋、影響既有資料、迴圈、刪除確認）由整合測試涵蓋，本機實機驗收步驟寫進手冊 §24.9（比照 mcp2a）。

**手冊**（`docs/manual.md`）：§24 開頭補設計範圍一句；§24.1 政策清單加兩項；§24.2 範圍說明加兩個勾選框；新增 §24.9「AI 設計器工具」：能做與不能做（對照 §1 的表）、草稿與啟用、權限只給建議、「影響既有資料」被擋時怎麼處理、刪除要確認、「不提供給 AI」要在啟用前自己勾、看 AI 改了什麼到稽核頁。

**官網**（`site/index.html` AI 段落）：mcp3c 上線時補一句「設計者也能請 AI 起草模組，建成草稿、由人檢查後啟用」；之前不寫（官網只寫已上線的事）。

**手冊與官網上線時同步（2026-12-05 裁示）：** 手冊 §24 各項與官網一句話都只寫已上線的事，隨 mcp3a～mcp3d 對應子段上線時一併改；本次不改 `docs/manual.md` 與 `site/`。

## 16. 需同步修改的既有文件（2026-12-05 主控已同步第 1～6 項；第 7 項程式註解留給實作者）

1. [MCP 設計](2026-11-11-mcp-server-design.md)：§5.2 範圍表 `design.write` 的高風險改成「刪欄位、刪模組」（拿掉套用應用程式、改權限）；§6.4 與 §15 地板說明註記「套用套件、改權限」沒有工具（mcp3-4、mcp3-5 答 A）；§7.2 mcp3 大綱換成連到本文件；§12 mcp3 列驗收拿掉「套用套件走兩段式」；§14 加兩項政策；§15 可寫死清單加 §17 的項目。 ✅ 已同步（2026-12-05）。
2. [權限軸設計](2026-11-19-permission-axes-design.md) §14：「直到 mcp3-4 有答案」改成「mcp3-4 已答 A（不提供），M8 為定案」。 ✅ 已同步（2026-12-05）。
3. [套件更新設計](2026-11-21-package-upgrade-design.md) §6.4、§21：`FieldChangeImpact` 擴充成 `DesignChangeImpact`，多兩種影響；pkg1 仍只把 `requiredMissing` 當成無法套用，是否比照收緊另議。 ✅ 已同步（2026-12-05，`DesignChangeImpact` 的兩種新影響 pkg1 暫不收緊）。
4. `docs/feature.md` 第 134 行 mcp3：改寫成四個子段的摘要；不必補「⛔ 等：權限軸／pkg1」（兩段已上線，且 mcp3-4、mcp3-5 答 A）。 ✅ 已改寫成 mcp3a～mcp3d 四項（`docs/feature.md`）。
5. `docs/roadmap.md` mcp3 列：內容改成子段、設計連到本文件。 ✅ 已改（`docs/roadmap.md`，狀態「未開始（設計已寫 2026-12-05）」）。
6. [11-20 裁決 platform.md](2026-11-20-design-rulings/platform.md) E 區第 5、6、10 點：本文件已處理，主控核對後註記。 ✅ 已在 E 區第 5、6、10 點與 D 區第 29、34 點註記。
7. `backend/src/DynamicModules.Application/Dynamic/McpService/Confirmations/IMcpConfirmedRequest.cs` 的註解（「保留給 mcp3」）在 mcp3d 實作時改寫（程式，交實作者）。 ✅ mcp3d 已改寫（2026-12-10）：「保留給 mcp3」字樣在 mcp2b 已移除，mcp3d 補上現況——正式工具都走寫入路徑驗碼、沒有正式請求實作此介面，保留給將來無法做成冪等寫入的確認請求。

## 17. 可寫死清單

| 項目 | 分類 |
|---|---|
| 工具清單、名稱、級別、範圍歸屬；`delete_field`、`delete_module` 在地板 | 平台功能清單；安全（C7） |
| `design.*` 只給有設計器權限的人；`design.write` 要連同 `design.read` | 安全與權限檢查 |
| AI 不能改權限、設定「不提供給 AI」、開關積木包、啟用停用模組、寫流程類設定 | 安全（依 11-20 裁決） |
| 定義帶權限或 AI 旗標整份拒收；不能引用 AI 看不到的欄位 | 安全 |
| 「影響既有資料」的三種分類 | 資料完整性 |
| 修改類比對 `moduleVersion` | 資料完整性 |
| 範本格式 2 作為定義格式；範本代號與名稱由伺服器補 | 技術限制 |
| `describe_module_design` 的 `include` 區段與出廠組合；回應 40,000 字（既有） | 技術限制 |
| 設計寫入每分鐘上限的窗長 1 分鐘、只在單一實例記憶體（§12 第 6 點） | 技術限制 |
| 逐項工具的多語標籤單一語系最多 500 字（參數檢查；實際長度規則仍由設計器 handler 判斷） | 技術限制 |
| 「影響既有資料」從嚴的補充（§14.3 I-01、I-02、I-10，以及選項改名重寫標題） | 資料完整性 |
| AI 看不到的欄位不給 AI 刪、含這類欄位的模組不給 AI 刪（§14.5 D-01） | 安全 |
| AI 刪除被擋時，呼叫者看不到的引用來源不回名稱與 id（§14.5 D-12） | 安全 |
| 多選代碼政策的存值只缺地板項目時讀取補上地板（T-09，§14.5 D-09） | 資料完整性（舊值相容） |
| 迴圈偵測的目標對照（哪些工具、哪種物件） | 平台機制 |

數量上限與預設值一律是政策（§9），不寫死。

## 18. 宗旨檢查（`formwright-purpose-check`）

1. **機制還是政策**：通過。工具、範圍、守衛是平台機制；可調的開關、每分鐘上限、定義大小上限、迴圈門檻、高風險清單都是政策（§9）。
2. **寫死掃描**：不適用（設計階段，實作審查時跑）；預計新增的寫死項已列在 §17。
3. **單一來源**：通過。定義大小沿用 `design.*` 政策；「影響既有資料」只有 `DesignChangeImpact` 一份，pkg1 共用；權杖可勾範圍只在後端算，前端照 `me/mcp` 顯示。
4. **兩個應用程式**：通過。工具通用，銷售、採購、設備保養與客戶自建模組都用同一組；AC-21 用設備保養，AC-10、AC-11 用銷售類單據。
5. **空系統**：通過。不開任何應用程式時，設計者照樣能讓 AI 從零起草模組（AC-21、AC-25 就是從空系統開始）；`list_apps` 回空清單。
6. **套件只用定義組成**：通過。AI 建的東西全經既有設計器指令，沒有替任何應用程式開後門；不碰積木包。
7. **ERP 對照**：通過（§2）。
8. **權限 fail closed、驗證不只在前端、沒有執行期 DDL**：通過。權限全由既有 behavior 與 handler；政策讀不到當成關閉；地板舊值只補不放寬；所有限制在後端；沒有 migration，更沒有 DDL。
9. **不限產業**：通過。例子用設備保養、銷售、人資，取捨沒有假設單一產業。
