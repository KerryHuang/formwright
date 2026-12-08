# O6 設計：雲端版 L2 自動處置（維運中心 runbook 引擎）＋mcpO2 產品端維運處置工具

> 起草 2026-12-05（subagent 起草，使用者不在場）｜路線段 O6、mcpO2｜核對基準 main `f9a8049f7`
> 前置：[維運與觀測](2026-11-11-ops-observability-design.md)（下稱「維運設計」；§4.2 B 層、§4.3 C 層、§5.3 分級、§6 護欄、§9 O6 驗收、§11 政策、§12 可寫死、§14 U2／T7、§16 C1、C4、C6、C7）、[MCP server](2026-11-11-mcp-server-design.md)（下稱「MCP 設計」；§5.2 範圍、§5.3 驗證、§5.6 維運服務帳號、§6.3 確認碼、§6.4 地板、§7.2 mcpO2、§8 稽核、§17 對齊）、[O3 廠商維運中心](2026-12-05-o3-vendor-ops-center-design.md)（下稱「O3」；§4 架構、§5 推送與比對、§6.5 推播、§10 留給 O4 的介面、§16.3 設定登記）、[px1 平台小項](2026-12-05-platform-small-items-design.md)（T-07：服務帳號一律走確認碼）、[O4 設計](2026-12-05-o4-l1-diagnosis-bk2-design.md)（O6 起草時它尚未出現，§14 記錄當初的假設 A1–A8 與逐項對齊結果）。
> 狀態：草稿。本文件只寫設計，不改程式。
> 標記：「使用者裁決」附出處；「依既有裁決定案」是既有使用者裁決已涵蓋、附依據；「主控裁決」是 domain-advisor 分流判為不必問使用者、由主控定案（2026-12-05）。每題的裁決狀態在 §17.1 使用者行為類表的「裁決」欄；「技術決定」彙整在 §17.2。決定編號 O6-U?（使用者行為類）、O6-T?（技術類）；驗收編號 O6-AC??。
> Cloudflare 的限制是 2026-12-05 用 WebFetch 讀官方文件的結果（§3.3），讀不到的標 ⚠️ 未驗證。

## 1. 為什麼做

O1–O3 讓產品與廠商都「看得到」問題，O4、O5 讓 agent 診斷與開修正 PR。中間還缺一層：**有些問題有固定解法、做錯也只是多做一次，半夜發生時不該等人起床。** 例如 SQLite 的 WAL 檔因為長時間沒有 checkpoint 而越長越大、排程工作因為一次資料庫忙碌而連續失敗、PostgreSQL 大量匯入後統計資訊過期讓查詢變慢。

使用者 2026-11-11 裁決 L2「有界可逆自動處置，只在雲端版」；2026-11-12 C4 裁決 L2 由**維運中心的確定性 runbook** 執行，agent 最多建議；裁決第 13 條「不另做處置 API，直接用產品 MCP 工具」。所以 O6 有兩半：

- **產品端（mcpO2）**：在 MCP server 登記維運處置工具，範圍 `ops.act`，一律高風險（預演＋確認碼），只有雲端版的維運服務帳號叫得到，客戶可用 `ops.remoteActionsEnabled` 關掉；產品自己另有寫死的硬上限，維運中心設錯也擋得住。
- **維運中心（O6）**：runbook 引擎。事件進來時比對觸發條件、套冷卻與每日上限、呼叫預演、比對預演是否符合預期、符合才帶確認碼執行、執行後驗證；任何一步不符就轉 L4 通知廠商。全程記稽核。

## 2. 目標、不做

**目標**

1. 產品端四個維運處置工具（§6）：WAL 檢查點、PostgreSQL 統計更新、重跑失敗的排程工作、複驗資料完整性。全部只碰平台、不碰業務資料，做錯最多是多做一次。
2. 產品端護欄：只限維運服務帳號、只限雲端版、`ops.remoteActionsEnabled`、高風險地板、產品端每種處置的硬上限與最短間隔（§6.6）、預演＋確認＋結果三列稽核。
3. 維運中心 runbook 引擎（§8）：runbook 寫在程式裡、事件轉換觸發、冷卻與每日上限、預演比對、確認、驗證、L4 轉交；總開關與每本 runbook 的開關。
4. agent 建議的收件（§8.7）：agent 只能點名一本已登記的 runbook，維運中心照同一套護欄跑；出廠要廠商在控制台核准（O6-U3）。
5. 畫面：產品雲端版「維運中心」分頁加「廠商遠端處置」卡、事件詳細加「遠端處置」區（§10.1）；廠商控制台加「處置」分頁（§10.2）。
6. 驗收照維運設計 §9 O6：模擬 WAL 過大 → 預演 → 確認 → checkpoint 完成；稽核看得到預演與確認；冷卻期內第二次被拒；預演不符轉 L4；客戶關閉 `ops.remoteActionsEnabled` 後一律拒絕（§16）。

**這版不做**

| 不做 | 理由／留給 |
|---|---|
| 釋放逾時的排程租約（維運設計 U2 第 2 項） | 已經自動：`ScheduledJobRepository.TryAcquireAsync` 的條件含 `LeaseUntilUtc < nowUtc`，過期租約下一輪就被別人搶走；工具只會是空操作（O6-U4） |
| 取消超時的報表查詢（U2 第 4 項） | 已經自動：`ReportQueryRepository.RunInSnapshotAsync` 以 `SqlTimeoutSeconds` 中斷 SQL（SQLite interrupt、PostgreSQL 57014），回 `TimeoutReason`（O6-U4） |
| 觸發備份、清理備份 | 備份工作的保留規則會刪舊備份；維運設計 §6「備份隔離」要求 MCP 維運工具碰不到備份（O6-T14） |
| 重啟主機、清資料、改設定、恢復被暫停的客戶規則 | 維運設計 U2「不在清單」照舊 |
| 地端版的 L2 | 使用者 2026-11-11 裁決：L2 只在雲端版 |
| 系統管理員經 AI 呼叫處置工具 | O6-U1：`ops.act` 只給維運服務帳號；管理員有監控頁的「立即檢查」 |
| agent 直接呼叫處置工具 | C4 使用者裁決：agent 只能建議；轉送點永遠不轉 `ops.act` 工具（維運設計 §6） |
| 依紀錄自動放寬（L2 動作清單變長） | 先跑一段時間看紀錄，再逐項加（維運設計 U2「從窄開始」） |

## 3. 現況盤點（main `f9a8049f7`）

### 3.1 產品端已經有的

| 能力 | 位置 | O6 怎麼用 |
|---|---|---|
| 範圍常數 `ops.act` 已登記，但不能建立（`Issuable` 只有 `business.*`） | `backend/src/DynamicModules.Domain/Mcp/McpScopes.cs` | 維持不給人建；只有服務帳號的注入權杖帶它（§6.1） |
| 工具宣告 `McpToolDescriptor(Name, AuditCode, Scope, Risk, HighRiskFloor, …)`；地板 `HighRiskFloor`（註解寫「地板工具隨 mcp3、mcpO2 加」） | `Domain/Mcp/McpToolCatalog.cs` | 四個工具宣告 `Scope=ops.act`、`Risk=HighRisk`、`HighRiskFloor=true` |
| 工具介面 `IMcpTool`：`PreviewAsync` 回 `McpPreview(Summary, TargetVersion, …)`、`ExecuteAsync(call, ticket)`；`UsesWritePath` 對高風險工具是 false | `Application/Dynamic/McpService/Tools/IMcpTool.cs` | 處置工具走非冪等的確認請求路徑（MCP 設計 §7.4「`IMcpConfirmedRequest` 保留給 mcp3、mcpO2」） |
| 確認請求 `IMcpConfirmedRequest`（必須 `ITransactionalRequest`）、`McpConfirmationBehavior` 在交易內驗碼、消耗、寫「已確認」稽核；`IMcpConfirmationScope.ConsumeAsync(currentTargetVersion)`、`IsCommitted(call)` | `McpService/Confirmations/` | 確認請求只做「驗碼＋登記執行」，長時間的資料庫維護在交易外另一個請求做（O6-T6） |
| 執行器的高風險分支（預演、確認碼送回、elicitation 重送） | `McpService/Tools/McpToolInvoker.cs:160-330` | 服務帳號固定走確認碼（px1 T-07） |
| 稽核列舉：`AuditActorKind.OpsService`、`AuditChannel.OpsCenter` 已預留 | `Domain/Entities/Dynamic/AuditLogEntry.cs:4,7` | 處置的三列稽核（§6.7）；通道值依 O4 定案（A2） |
| 稽核查詢 `ListAuditRequest(… ActionGroup, TargetKind, TargetId …)`；動作分組 `AuditActions.Groups` | `OpsService/Audit/AuditQueries.cs:17`、`Common/Audit/AuditActions.cs:21` | 新分組 `opsRemote`，畫面直接用既有查詢（§10.1） |
| 健康檢查 `database.walSize`（只檔案型資料庫，預設警告 256 MB、嚴重 1 GB）、`database.integrity`、`scheduler.jobs`（最大連續失敗次數；落後超過 N 個間隔直接嚴重 `lagging`） | `OpsService/Health/HealthCheckCatalog.cs:37-70`、`HealthProbes.cs:140-190` | 三本 runbook 的觸發來源；健康事件的 `Code` 就是檢查代碼（`HealthResultWriter.cs:91`） |
| WAL 大小量測 `IDatabaseHealthProbe.WalBytesAsync`（讀檔案，不下 PRAGMA）；PostgreSQL 回 null | `HealthProbes.cs:54-62`、`Persistence/SqliteDatabaseHealthProbe.cs`、`Persistence.Postgres/PostgresDatabaseHealthProbe.cs` | 預演與結果的 WAL 大小 |
| 健康檢查立即執行 `HealthCheckEngine.TryRunNowAsync`（背景正在跑同一檢查時回 null） | `Health/HealthCheckEngine.cs`、`Monitor/OpsMonitorCommands.cs:98-115` | 複驗完整性直接用引擎；不走 `RunHealthCheckRequest`（那是 `ISystemAdminRequest`，且有 60 秒閘門） |
| 排程器：`IScheduledJob`（`Key`、`Interval`、`RunAsync`）、租約表 `Dynamic_ScheduledJob`（`LeaseOwner`、`LeaseUntilUtc`、`ConsecutiveFailures`、`NextDueUtc`） | `OpsService/Scheduling/`、`Persistence/Repositories/Dynamic/ScheduledJobRepository.cs` | 重跑＝條件式把 `NextDueUtc` 改成現在，排程器下一個 30 秒週期自然接手 |
| 已註冊的排程工作：`notification.upkeep`、`ops.upkeep`、`ops.monitor`（另有備份工作，不在可重跑清單） | `Application/DependencyInjection.cs:216-220` | §6.4 的可重跑清單 |
| SQLite 寫入序列化 `WriteGate`；備份已有借用它的先例 | `Persistence/WriteGate.cs`、`SqliteDatabaseBackup.cs` | WAL checkpoint 拿 `WriteGate` 再下 PRAGMA（O6-T10） |
| `AfterCommitActions` 只收同步 `Action` | `Application/Common/AfterCommitActions.cs` | 不能拿來跑非同步的資料庫維護；改成兩個請求（O6-T6） |

### 3.2 產品端缺的

- 沒有任何 `ops.*` 工具；`McpToolCatalog.Production` 全是 `business.*`。
- 沒有維運服務帳號、沒有 `ops.remoteDiagnosticsEnabled`、`ops.remoteActionsEnabled`（grep 無結果）。前者與帳號在 mcpO1（O4），後者在本段。
- `PolicyDefinition` 還沒有版別欄位（O3 o3b 加 `Edition`，O3-T18）。
- 沒有「下維運指令」的資料庫介面：`wal_checkpoint`、`ANALYZE` 在產品程式裡都沒有。
- PostgreSQL 沒有任何統計過期的健康檢查（維運設計 §17.2.4 把連線、鎖、慢查詢、`amcheck` 延到 O4；統計過期不在那張清單）。

### 3.3 外部服務的限制（2026-12-05 讀官方文件）

| 項目 | 內容 | 出處 |
|---|---|---|
| Workers 免費：每次 cron 的 CPU | 10 ms | https://developers.cloudflare.com/workers/platform/limits/ |
| cron 的牆鐘時間 | 每次最長 15 分鐘（頁面沒有依方案區分） | 同上 |
| 每次呼叫的 subrequest | 免費 50 | 同上 |
| cron trigger 數 | 免費每帳號 5 個 | 同上 |
| cron 算不算每日 10 萬請求 | 限制頁沒寫；O3 §3.3 依價格頁範例當成會算，本段沿用 | 同上；O3 §3.3 |
| cron 執行保證 | 時間是 UTC；改設定後最多 15 分鐘才生效、期間「可能漏跑」；**頁面沒寫是否至少一次、會不會重疊** | https://developers.cloudflare.com/workers/configuration/cron-triggers/ |
| D1 `batch()` | 「依序在一個 SQLite 交易裡執行並一起提交」；任一句失敗或提交失敗，整批都不生效；不能自己寫 `BEGIN`／`COMMIT` | https://developers.cloudflare.com/d1/worker-api/d1-database/ |
| D1 先查再寫 | 沒有互動式交易，分開的查與寫有競態（「兩個並行請求可能都通過檢查」）；建議把條件與寫入放進同一句，例如 `UPDATE … WHERE … RETURNING`，沒有符合的列時 `first()` 回 null | https://developers.cloudflare.com/d1/best-practices/query-d1/ |
| Durable Objects 免費方案 | 可用，只能用 SQLite 後端；每日 10 萬請求、13,000 GB-s、讀 500 萬列、寫 10 萬列，超過就報錯 | https://developers.cloudflare.com/durable-objects/platform/pricing/ |

對設計的影響：

1. **冷卻與上限不用 Durable Objects。** D1 的單句條件式寫入（`INSERT … SELECT … WHERE NOT EXISTS … RETURNING`、`UPDATE … WHERE (SELECT COUNT…) < ? RETURNING`）就能原子地「檢查＋佔位」（O6-T4）。DO 免費可用，但多一種元件、多一份額度與部署，換來的只是更強的序列化，而 L2 的量是每天個位數。維運設計 B24「轉送點不用 DO」同一理由。
2. **cron 重疊與漏跑都要容得下**：官方沒保證不重疊，一次處置要等產品回應（可能數十秒），所以每筆處置有自己的租約（O6-T5）；漏跑只是晚一分鐘處理。
3. **CPU 10 ms**：一輪只處理少量處置（出廠 3 件），解析產品回的 SSE 與 JSON 都很小；⚠️ 未實測，o6b 第一步量（§20）。

## 4. ERP 對照

這是平台維運能力，不屬於任何應用程式，不新增主檔、單據或模組；ERP 資料模型 §7 檢核 1–7 不適用。對照的是 ERP 產品本身的維運：

- **SAP**：Solution Manager／Focused Run 的告警可以掛「自動反應」（alert reaction），對固定類型的告警跑預先定義的處置，其餘轉人工；對應 runbook 引擎與 L4 轉交。差異：Formwright 的處置一律先預演、比對預期才執行，客戶可以一個開關關掉。
- **Odoo.sh**：廠商代管的實例由廠商自動維護（資料庫維護、排程工作監看），客戶看不到也關不掉；Formwright 雲端版把每一次處置寫進客戶自己的稽核，客戶看得到、關得掉。
- **鐵則檢查**：處置工具與 runbook 都只碰平台（WAL、統計、排程器、完整性檢查），不依賴任何應用程式；空系統照常可用（§18 第 5 項）。

## 5. 架構

```
 雲端實例（Ops:Edition=Cloud）                         廠商維運中心（Cloudflare）
 ┌───────────────────────────────┐   推送快照（HMAC）   ┌─────────────────────────────────────┐
 │ ops.centerpush（O3）          │ ───────────────────> │ fw-ops-ingest（O3）                 │
 │                               │                      │  比對快照 → 事件轉換                 │
 │ /mcp（mcp1）                  │                      │  → 符合 runbook 觸發 → 建處置（佇列）│
 │  ops.read 工具（mcpO1，O4）   │                      └────────────────┬────────────────────┘
 │  ops.act 工具（mcpO2，本段）  │                                       │ D1 ops_core.remediation_run
 │   預演 → 確認碼 → 執行         │ <──── MCP（處置權杖）──┐               v
 │  ops.remoteActionsEnabled     │                       │  ┌─────────────────────────────────────┐
 │  產品端硬上限、三列稽核        │                       └──│ fw-ops-runbook（本段新增）           │
 └───────────────────────────────┘                          │  cron 每分鐘：領處置、預演、比對、    │
                                                            │  確認、驗證、L4 轉交                  │
   agent（Mac，O4）──診斷結果附「建議 runbook」──> 維運中心   │  只有它解得開處置權杖（ACT_SEALING_KEY）│
   （agent 永遠拿不到處置工具）                              └────────────────┬────────────────────┘
                                                                             v
                                                        notify_outbox（O3）→ Telegram／Email（L2 結果、L4 轉交）
                                                        fw-ops-console（O3）「處置」分頁：核准建議、手動執行、看步驟
```

一件 WAL 過大的處置走完：

1. 產品的 `database.walSize` 檢查變成警告，開健康事件（代碼 `database.walSize`）。
2. 下一輪推送快照帶著這件事件；ingest 比對出 `opened`，看到它符合 runbook `sqlite.walCheckpoint` 的觸發條件，在同一個 `db.batch()` 裡用單句條件式寫入建一筆處置（冷卻期內不建，§8.4）。
3. 一分鐘內 `fw-ops-runbook` 的 cron 領到它，以處置權杖呼叫產品 `ops_checkpoint_wal`（不帶確認碼）拿預演：資料庫種類、WAL 大小。
4. runbook 判斷預演：是 SQLite、WAL 大於門檻 → 佔用每日名額（單句條件式更新）→ 帶確認碼再呼叫。種類不對或格式不符 → 不確認，轉 L4。
5. 產品在交易內驗碼、檢查硬上限、寫「已確認」稽核並提交；交易外拿 `WriteGate` 下 `PRAGMA wal_checkpoint(TRUNCATE)`，寫結果稽核，回 WAL 前後大小。
6. runbook 判斷結果：變小且低於門檻 → 成功，靜音推播；沒變小 → `ineffective`，轉 L4。
7. 產品下一次 WAL 檢查回到 OK，事件結案，下一份快照帶 `resolved`。

## 6. 產品端：mcpO2 維運處置工具

### 6.1 誰叫得到

依序檢查，任一不過就拒絕（寫死，安全檢查）：

1. **認證**（mcpO1 已做，A6）：維運服務帳號的權杖；`Ops:Edition`≠`Cloud` 時 401；`ops.remoteDiagnosticsEnabled` 為否時 403。
2. **範圍**：權杖要有 `ops.act`。`ops.act` 不在 `McpScopes.Issuable`，人建的權杖永遠沒有（O6-U1）；服務帳號的兩把權杖只有處置那把帶它（MCP 設計 §5.6）。`tools/list` 依範圍過濾，沒有 `ops.act` 的權杖看不到這四個工具。
3. **行為者**：handler 再查一次呼叫者是維運服務帳號（`AuditActorKind.OpsService`），不是就 `forbidden`。範圍是第一道，這是第二道：哪天有人誤把 `ops.act` 加進 `Issuable`，人的權杖照樣叫不動。
4. **版別**：`Ops:Edition`＝`Cloud`，否則 `ops_not_applicable`（認證已擋，這裡是縱深）。
5. **客戶開關**：政策 `ops.remoteActionsEnabled` 為否 → `isError`，代碼 `remote_actions_disabled`，訊息「客戶已關閉廠商遠端處置」（MCP 設計 §17 第 1 點：工具照列在 `tools/list`，呼叫時拒絕）。預演與確認兩次呼叫都檢查；預演後才關掉的，確認時拒絕。
6. **產品端硬上限**（§6.6）：超過回 `ops_action_limit`，附 `retryAfterSeconds`。預演與確認兩次都檢查，確認時在交易內再算一次。
7. **高風險**：四個工具都是地板（`HighRiskFloor=true`），`mcp.highRiskTools` 移不出（C7 使用者裁決）；服務帳號固定走確認碼，不走 elicitation、不走畫面確認（px1 T-07）。

### 6.2 共同的呼叫形狀

- 參數：每個工具都收選填的 `incidentId`（產品端事件編號，維運中心從推送快照的 `open[].id` 取），只當稽核的關聯目標（`TargetKind=opsIncident`），**不影響做什麼**；找不到這件事件也照做，稽核記 `incidentId` 原值（O6-T18）。其他參數見各工具；沒有任何工具收表名、SQL、檔案路徑或自由文字。
- 第一次呼叫（不帶 `confirmationCode`）：回預演摘要、確認碼、到期時間（`mcp.confirmTtlSeconds`）。預演只讀，不寫業務資料、不改維運狀態。
- 第二次呼叫（同參數加 `confirmationCode`）：照 MCP 設計 §6.3 第 3 點驗碼；目標版本（§6.4 各工具的 `TargetVersion`）變了就 `confirmation_invalid`，要求重新預演。
- 執行分兩步（O6-T6）：
  1. **確認請求**（`ClaimOpsActionRequest`，`IMcpConfirmedRequest`＋`ITransactionalRequest`）：交易內驗碼、重算目標版本、檢查開關與硬上限、消耗確認碼、寫「已確認」稽核；能在交易內完成的動作（重跑排程工作）也在這裡做。
  2. **執行請求**（`RunOpsActionRequest`，非交易型）：只在確認請求已提交（`IMcpConfirmationScope.IsCommitted`）時才送；在交易外做資料庫維護，寫一列結果稽核（`IAuditLog.WriteNowAsync`），回結果。
  - 第 2 步失敗或程序中途當掉：稽核留下「已確認」但沒有結果列；硬上限照「已確認」計（§6.6），所以當掉不會讓上限失效。工具回 `isError`，代碼 `ops_action_failed`，帶失敗代碼（不帶例外原文，C2）。
- 回傳一律只有數字、代碼、時間與產品自己的識別碼（檢查代碼、工作代碼、表名），不含記錄值或例外原文（C2 使用者裁決）。

### 6.3 錯誤代碼（加進 `McpErrorCodes`）

| 代碼 | 什麼時候 | 維運中心的處理 |
|---|---|---|
| `remote_actions_disabled` | 客戶關了 `ops.remoteActionsEnabled` | 處置結束為 `customerDisabled`，轉 L4（§8.6） |
| `ops_action_limit` | 產品端硬上限或最短間隔 | `productLimit`，轉 L4（維運中心的設定比產品寬，代表設錯或時鐘不一致） |
| `ops_not_applicable` | 資料庫種類不對、版別不對 | `mismatch`，轉 L4 |
| `ops_action_failed` | 執行請求失敗（逾時、資料庫忙碌、權限不足） | `productError`，轉 L4 |
| `ops_nothing_to_do` | 確認時目標已經不需要處理（例如重跑清單變空） | `notNeeded`，不轉 L4 |
| 既有：`confirmation_invalid`、`forbidden`、`rate_limited`、`audit_unavailable` | MCP 設計 §6.5 | `confirmation_invalid` 重新預演一次，再不符轉 L4；其餘轉 L4 |

訊息走 `IMessageCatalog`，四語；服務帳號的請求通常沒有語系標頭，用系統預設語系（MCP 設計 §6.5）。

### 6.4 四個工具

工具名稱照既有 snake_case，稽核動作照 `mcp.<camelCase>`（`McpToolCatalog` 慣例）。

**`ops_checkpoint_wal`（WAL 檢查點，只 SQLite）**

| 項目 | 內容 |
|---|---|
| 參數 | `incidentId?` |
| 預演 | `{ provider: "sqlite", walBytes, check: { status, warnBytes, criticalBytes } }`；`check` 是 `database.walSize` 目前的狀態與生效門檻 |
| TargetVersion | `"sqlite"`（WAL 大小每秒都在變，不能當版本；只鎖資料庫種類） |
| 執行 | 交易外：拿 `WriteGate`（等待上限 30 秒，等不到 → `ops_action_failed`／`writeGateBusy`），下 `PRAGMA wal_checkpoint(TRUNCATE)`，讀回 `busy`、`log`、`checkpointed` 三個值，再量一次 WAL 大小 |
| 結果 | `{ busy, logFrames, checkpointedFrames, walBytesBefore, walBytesAfter, durationMs }` |
| PostgreSQL | 預演就回 `ops_not_applicable` |

**`ops_analyze_tables`（更新統計資訊，只 PostgreSQL）**

| 項目 | 內容 |
|---|---|
| 參數 | `incidentId?`（不收表名，O6-T9） |
| 預演 | `{ provider: "postgres", tables: [{ table, liveRows, modsSinceAnalyze, lastAnalyzeUtc }] }`：從 `pg_stat_user_tables` 挑本系統 schema 中符合「統計過期」條件（§6.5）的表，依 `modsSinceAnalyze` 由大到小取前 5 張；沒有符合的就回空清單 |
| TargetVersion | 排序後表名清單的 SHA-256 前 16 碼 |
| 執行 | 確認時重算清單，和預演不同 → `confirmation_invalid`；清單空 → `ops_nothing_to_do`。交易外逐表 `ANALYZE "<schema>"."<table>"`（識別字經 provider 的識別字引號函式，表名只來自 `pg_stat_user_tables` 與 EF 模型的交集），每表逾時 60 秒、總共 120 秒 |
| 結果 | `{ tables: [{ table, ok, durationMs }] }` |
| SQLite | 預演就回 `ops_not_applicable` |

**`ops_rerun_jobs`（重跑失敗的排程工作）**

| 項目 | 內容 |
|---|---|
| 參數 | `incidentId?`（不收工作代碼：要重跑哪些由產品自己算，和 `ops_analyze_tables` 同一個理由） |
| 預演 | `{ jobs: [{ jobKey, lastStatus, consecutiveFailures, lastFinishedUtc, nextDueUtc, leased, rerunnable }], lagging }`：列出 `ConsecutiveFailures ≥ 1` 的工作；`rerunnable` 看 §6.4.1 的清單且目前沒被租用、`NextDueUtc` 還在未來；`lagging` 是 `scheduler.jobs` 目前的 `lagging` 判斷 |
| TargetVersion | 可重跑清單（工作代碼＋`LastFinishedUtc`＋`ConsecutiveFailures`）排序後的雜湊 |
| 執行 | 在確認請求的交易內，逐一條件式更新 `NextDueUtc = now`（條件：`LeaseOwner IS NULL AND NextDueUtc > now`）；影響 0 列的那個工作記 `skipped`。排程器下一個 30 秒週期照常接手（租約、逾時、結果寫回都照舊） |
| 結果 | `{ jobs: [{ jobKey, queued }] }`；實際跑成功與否不等，由維運中心看事件是否結案（§8.5） |

#### 6.4.1 可重跑清單

`IScheduledJob` 加一個屬性 `bool RemoteRerunnable`（預設 false，O6-T15），只有冪等、不刪使用者資料的工作設 true：

| 工作 | 可重跑 | 理由 |
|---|---|---|
| `notification.upkeep` | 是 | 提醒補發有條件式更新，重跑不重複（維運設計 §10.2.9） |
| `ops.monitor` | 是 | 只跑健康檢查 |
| `ops.upkeep` | 否 | 依保留天數刪資料；晚一點刪沒關係，提早重跑也沒好處 |
| `ops.centerpush`（O3） | 是 | 快照冪等（O3-T3） |
| `ops.telemetry`（O3） | 否 | 地端才有，雲端版本來就跳過 |
| 備份工作 | 否 | 保留規則會刪舊備份（O6-T14） |

之後新增的工作預設不可重跑，要在宣告時明寫 true，並在交付說明寫理由。

**`ops_recheck_integrity`（複驗資料完整性）**

| 項目 | 內容 |
|---|---|
| 參數 | `incidentId?` |
| 預演 | `{ provider, lastRunUtc, lastStatus, lastIssues, running }`：`database.integrity` 的目前狀態；`running` 是背景正在跑同一檢查 |
| TargetVersion | `lastRunUtc`（期間背景已經跑過一次，就沒必要再複驗） |
| 執行 | 交易外呼叫 `HealthCheckEngine.TryRunNowAsync(database.integrity)`（不走 `RunHealthCheckRequest`，O6-T11）；回 null（正在跑）→ `ops_action_failed`／`checkBusy`；檢查本身逾時照引擎的 60 秒 |
| 結果 | `{ status, issues }`；結果照常寫健康檢查紀錄、照常開或結事件，不另開 |

### 6.5 新健康檢查：`db.statsStale`（只 PostgreSQL；o6c）

PostgreSQL 雲端版要有一個 L2 觸發來源，否則 `ops_analyze_tables` 永遠不會被自動叫到（O6-U4）。

- 登記在 `HealthCheckCatalog`：名稱「資料庫統計資訊過期」、排程型、全域、類別基礎設施、單位「張表」、越高越差；出廠每 60 分鐘、警告 1、沒有嚴重；可停用。`HealthCheckDefinition` 加 `RequiresServerDatabase`（和既有 `RequiresFileDatabase` 對稱），SQLite 上不跑、監控頁顯示「不適用」。
- 「過期」的判斷（技術限制，寫死）：`n_mod_since_analyze > 2 × (50 + 0.1 × n_live_tup)`（PostgreSQL 預設 autovacuum 分析門檻的兩倍，代表 autovacuum 已經跟不上），而且最近一次分析（`last_analyze`、`last_autoanalyze` 取晚的）早於 60 分鐘前。
- raw SQL 放 `Persistence.Postgres` 的 provider 專屬類別（`IDatabaseHealthProbe` 加 `StaleStatsTablesAsync`），SQLite 實作回 null。
- 若 O4 已經加了同類的 PostgreSQL 檢查，併進去、不另開（A8）。

### 6.6 產品端硬上限（寫死，安全檢查）

維運中心是第一道冷卻與上限（設定可調，§9）；產品端是第二道、寫死，維運中心設錯或被入侵也擋得住（維運設計 §6「冷卻與次數上限」、§12「產品端每種處置的每日硬上限（O6 定數字）」）：

| 項目 | 值 | 怎麼算 |
|---|---|---|
| 每種處置每 24 小時（滑動） | 6 次 | 稽核表裡這個工具的「已確認」列數（`ConfirmationOutcome=Confirmed`），不論後來成功或失敗 |
| 同一種處置的最短間隔 | 10 分鐘 | 同上，取最近一列的時間 |

- 從稽核表計數，不另開表（O6-T7；MCP 每日上限也是這樣做，MCP 設計 §8.2 B18）。稽核表已有（動作、時間）的索引可用；計畫階段確認索引涵蓋。
- 確認請求在交易內再算一次，兩個並行確認不會一起過。PostgreSQL 上兩個交易可能都讀到 5 列（讀已提交）；接受：最多超一次，而且並行確認在實務上只有維運中心一個呼叫者、而它的租約已經序列化（§8.3）。SQLite 寫入本來就序列化。
- 6 次＝維運中心「每實例每日」設定的上限值（§9），10 分鐘＝維運中心冷卻設定的下限，兩邊正常設定時產品端永遠不會先擋。

### 6.7 稽核（沿用 O2 的稽核表）

一次成功的處置在產品稽核表留三列：

| 列 | 動作代碼 | 預演關聯 | 結果 | 摘要 |
|---|---|---|---|---|
| 預演 | `mcp.opsCheckpointWal`（依工具） | 預演 | 成功 | 預演摘要（§6.4，只有數字與代碼） |
| 確認 | 同上 | 已確認 | 成功 | 參數雜湊、確認 id |
| 結果 | `ops.actionResult` | 以確認 id 關聯 | 成功／失敗（帶原因代碼：`writeGateBusy`、`timeout`、`checkBusy`、`databaseError`） | 結果摘要（§6.4） |

- 行為者種類 `OpsService`、風險級別高風險、權杖 id、`TargetKind=opsIncident`／`TargetId=incidentId`（有帶時）。來源管道依 O4 對服務帳號呼叫的定案（A2）；兩個值都能被 §10.1 的查詢找到，因為畫面用動作分組查。
- 逾時未確認的預演照 MCP 設計 §6.3 第 4 點另寫一列。
- 新動作分組 `opsRemote`：四個 `mcp.ops*` 與 `ops.actionResult`。四語標籤：「廠商遠端處置」。

### 6.8 政策

| 代碼 | 說明（政策頁文字） | 出廠 | 版別 | 段 |
|---|---|---|---|---|
| `ops.remoteActionsEnabled` | 允許廠商遠端處置：廠商維運中心可以自動執行檢查點、更新統計、重跑排程工作、複驗資料完整性；每次都會先預演並寫進稽核紀錄 | 是 | `Cloud`（O3-T18 的 `PolicyDefinition.Edition`） | o6a |

- 只限全系統、`ops` 分類；地端版政策頁不列，`PUT` 回 409 `policyNotApplicable`（O3 §12.4）。
- 出廠值沿用維運設計 §11（主控判斷，已在既有設計）。
- 改這個政策照既有 `policy.set` 稽核。

## 7. 維運中心：資料與權杖

### 7.1 處置權杖

- 每個雲端實例兩把服務帳號權杖：只有 `ops.read` 的（O4 轉送點用）、`ops.read`＋`ops.act` 的（本段 runbook 用）。產生、注入產品、存進維運中心的流程照 O4（A1）；本段只加兩條：
  - **處置權杖用另一把密封金鑰** `ACT_SEALING_KEY`，只設在 `fw-ops-runbook` 這個 Worker。ingest、relay、console 都沒有這把金鑰，就算被入侵也解不開處置權杖（O6-T2）。
  - 控制台「實例」詳細顯示兩把權杖的狀態（有無、到期日、最近一次被產品拒絕的時間）；處置權杖到期前 14 天在總覽顯示警示（若 O4 已做讀取權杖的同一警示，照它的做法加一列）。
- 處置權杖沒設定的實例：runbook 照樣建處置，執行時結束為 `noActToken`，轉 L4（讓廠商知道少設了東西），不靜默略過。

### 7.2 資料表（D1 `ops_core`，migration 編號接在 O4 之後）

**`remediation_run`**（一筆處置）

| 欄位 | 型別 | 說明 |
|---|---|---|
| `id` | TEXT 主鍵 | ULID |
| `instance_id` | TEXT | `instance.id`（O3） |
| `runbook_id` | TEXT | §8.1 的代碼 |
| `trigger` | TEXT | `incident`、`suggestion`、`manual` |
| `fingerprint` | TEXT，可空 | 觸發事件的指紋（`incident` 主鍵的一半） |
| `product_incident_id` | INTEGER，可空 | 快照的 `open[].id`，帶給產品當 `incidentId` |
| `status` | TEXT | §8.2 的狀態 |
| `outcome` | TEXT，可空 | 結束原因代碼（§8.6） |
| `next_step_utc` | TEXT | 下次該處理的時間（驗證要等） |
| `lease_owner`、`lease_until_utc` | TEXT，可空 | cron 領件的租約（O6-T5） |
| `confirmed_utc` | TEXT，可空 | 送出確認碼的時間；每日上限只算這欄有值的列 |
| `preview_json`、`result_json` | TEXT，可空 | 產品回的摘要，**只存白名單欄位**（§6.4 的鍵；字串過 O3 的標題參數格式白名單 `^[A-Za-z0-9_.:{}/<>@-]{1,200}$`），最多 4 KB |
| `suggestion_json` | TEXT，可空 | agent 建議的原文摘要（只存 runbook 代碼與 O4 的工作編號） |
| `approved_by` | TEXT，可空 | 核准建議或手動執行的控制台行為者 `vendor:<session 前綴>`（O3 §13.2.7） |
| `created_utc`、`updated_utc` | TEXT | |

索引：`(instance_id, runbook_id, created_utc)`（冷卻與上限）、`(status, next_step_utc)`（cron 領件）。

**`remediation_step`**（一次 MCP 呼叫一列）：`run_id`、`seq`、`phase`（`preview`、`confirm`、`verify`）、`tool`、`http_status`、`mcp_error_code`、`duration_ms`、`at_utc`。主鍵 `(run_id, seq)`，`WITHOUT ROWID`（O3 §9.1 同一做法）。

保留：已結束的處置與步驟 90 天（設定 `retention.remediationDays`，30–365），由 O3 的每日清理一起清。

### 7.3 D1 寫入估算

一筆走完的處置：建立 1 列＋2 個索引、狀態更新約 5 次（每次動到 `status`／`next_step_utc` 索引另加列）、步驟 2–3 列，合計約 25 列。研發期每天個位數，加上清理，**每日不到 300 列（額度 0.3%）**。空閒時 cron 只讀不寫（領件查詢走 `(status, next_step_utc)` 索引）。

請求數：新 cron 每分鐘一次，每日 1,440 次（cron 當成計入請求數，O3 §3.3）；每筆處置 2–3 個對產品的 subrequest，不算 Workers 請求數。合計研發期約 O3 估算的 5,000 次再加 1,500 次，仍在額度 7% 以下。

## 8. runbook 引擎

### 8.1 runbook 寫在程式裡

runbook 是 `ops-center/src/runbooks/` 下的 TypeScript 模組，登記在 `registry.ts`；廠商設定（§9）只能開關與調數字，不能新增或改步驟（O6-T1）。每本 runbook 宣告：

| 欄位 | 內容 |
|---|---|
| `id` | 代碼，例 `sqlite.walCheckpoint` |
| `tool` | 對應的產品工具 |
| `trigger` | 事件來源（`health`）、事件代碼、哪些轉換（`opened`、`escalated`、`regressed`）、最低嚴重度 |
| `acceptsSuggestion` | agent 能不能點名它 |
| `args(ctx)` | 組參數：只能用 D1 裡的結構化欄位（`product_incident_id`），不能讀事件的任何字串 |
| `judgePreview(p)` | 回 `proceed`、`notNeeded` 或 `mismatch:<代碼>` |
| `judgeResult(r)` | 回 `succeeded`、`awaitResolution` 或 `ineffective:<代碼>` |
| `resolutionWindowMinutes` | `awaitResolution` 時等事件結案的時間（設定，§9） |

v1 的四本：

| runbook | 觸發 | 預演判斷 | 結果判斷 | 段 |
|---|---|---|---|---|
| `sqlite.walCheckpoint` | `database.walSize` 開啟／升級／回歸，警告以上 | `provider≠sqlite` 或格式不符 → `mismatch`；`walBytes < l2.walMinBytes` → `notNeeded`；其餘 `proceed` | `walBytesAfter < walBytesBefore` 且 `< check.warnBytes` → `succeeded`；`busy=1` 或沒變小 → `ineffective` | o6b |
| `postgres.analyzeStale` | `db.statsStale` 開啟／回歸 | `provider≠postgres` → `mismatch`；`tables` 空 → `notNeeded` | 全部 `ok` → `awaitResolution`（等下一次檢查結案）；任一失敗 → `ineffective` | o6c |
| `scheduler.rerunJobs` | `scheduler.jobs` 開啟／升級／回歸，警告以上 | `lagging=true` → `mismatch:schedulerLagging`（排程器本身卡住，重跑沒用）；有不可重跑的失敗工作而且沒有可重跑的 → `mismatch:notRerunnable`；可重跑清單空 → `notNeeded`；其餘 `proceed` | 有 `queued` → `awaitResolution`；同時有不可重跑的失敗工作時，結束後另推一則 L4（`partial`） | o6c |
| `database.recheckIntegrity` | `database.integrity` 開啟、嚴重 | `running=true` → `notNeeded`（背景已在跑）；其餘 `proceed` | `issues=0` → `succeeded`（產品自己會結案）；`issues>0` → `confirmedIssue`，轉 L4（資料修復一律 L4，維運設計 §5.3） | o6c |

`awaitResolution`：維運中心不再呼叫產品，只看 ingest 收到的快照。觸發事件在時間窗內結案 → `succeeded`；過了時間窗仍未結 → `ineffective`，轉 L4。這樣驗證不必額外呼叫唯讀工具，也不必等 O4 的工具名稱（O6-T16）。

### 8.2 處置的狀態

```
queued ──> previewing ──┬─> notNeeded（結束）
   ^                    ├─> mismatch（結束，L4）
awaitingApproval        └─> confirming ──> executed ──┬─> succeeded（結束）
（建議、手動前）                                       ├─> awaitResolution ──> succeeded／ineffective（L4）
   └─> rejected（結束）                                └─> ineffective（結束，L4）
任一步：customerDisabled、authRejected、noActToken、productLimit、productError、capReached、timeout（結束，L4）；cancelled（廠商取消，結束）
```

- `previewing` 到 `confirming` 要在同一次 cron 呼叫裡完成（確認碼 300 秒有效，`mcp.confirmTtlSeconds`），不跨輪。
- 確認回 `confirmation_invalid`：回到 `previewing` 重來一次（同一輪），再不符就 `mismatch:targetChanged`。
- 整筆處置從建立到結束最長 `l2.runTimeoutMinutes`（出廠 30），超過記 `timeout`（不含 `awaitingApproval` 與 `awaitResolution` 的等待）。

### 8.3 cron 怎麼跑（`fw-ops-runbook`）

每分鐘一次：

1. 看開關：先看維運中心總開關 `ops.masterEnabled`，再看子開關 `l2.enabled`；任一關著就整輪不做（已建立的處置留在佇列，打開後照常處理；`awaitResolution` 的照常判斷，因為不呼叫產品）。總開關關＝停掉所有派工、L2、L3；`l2.enabled` 只管 L2（O4 §8.7 登記總開關）。
2. 領件：挑 `status IN (queued, awaitResolution) AND next_step_utc <= now`，最多 `l2.maxRunsPerRound` 件（出廠 3），逐件以單句 `UPDATE … SET lease_owner=?, lease_until_utc=now+5 分 WHERE id=? AND (lease_until_utc IS NULL OR lease_until_utc < now) RETURNING id` 佔用；回 null 表示別的 cron 呼叫已領走（O6-T5）。
3. 對每件：
   - 再看一次這本 runbook 與這個實例的開關（廠商可能剛關）；關了記 `cancelled`。
   - 解密處置權杖、呼叫預演、判斷、佔每日名額（§8.4）、確認、判斷結果，每次呼叫寫一列 `remediation_step`；狀態變化與推播排程放在同一個 `db.batch()`。
   - 對產品的每次 HTTP 呼叫逾時 150 秒（技術限制；比產品端最長的執行 120 秒多一點）。
4. 同一輪結束前釋放租約。程式中途死掉時，5 分鐘後租約過期由下一輪接手；接手時若狀態是 `confirming`（確認碼可能已送出、結果不明），**不重送**，直接記 `productError:unknownResult` 轉 L4，由人看產品稽核判斷（O6-T5）。

單輪上限（技術限制）：最多 3 件處置、對產品最多 9 個 subrequest、D1 查詢 30 次以內（免費每次呼叫 50）。

### 8.4 冷卻與每日上限

兩個檢查都在 D1 用單句條件式寫入完成（O6-T4）：

- **冷卻（建立處置時）**：同一實例、同一本 runbook 在 `l2.cooldownMinutes`（出廠 30）內建過處置（不論結果），就不建。寫法：`INSERT INTO remediation_run (…) SELECT … WHERE NOT EXISTS (SELECT 1 FROM remediation_run WHERE instance_id=? AND runbook_id=? AND created_utc > ?) RETURNING id`；回 null 表示冷卻中，ingest 記一行 debug、不推播（事件本身已依 O3 規則推過）。
  - 冷卻算「建立」而不只算「執行」，是為了連預演都不要在短時間內一直打產品。
  - 手動執行與核准建議也受冷卻約束；控制台顯示「冷卻中，N 分鐘後可再執行」。
- **每日上限（送確認碼前）**：`UPDATE remediation_run SET status='confirming', confirmed_utc=? WHERE id=? AND (SELECT COUNT(*) FROM remediation_run WHERE instance_id=? AND runbook_id=? AND confirmed_utc > ?) < ? RETURNING id`，上限 `l2.maxPerDay`（出廠 3，滑動 24 小時）；回 null → `capReached`，轉 L4。
  - 只算真的送出確認碼的處置；預演後判定不需要的不佔名額。
- 產品端另有硬上限（§6.6）；維運中心的設定範圍刻意落在產品硬上限之內（§9）。

### 8.5 觸發：ingest 建處置

- O3 的 `/v1/push` 比對出事件轉換時（O3 §5.4 第 3 步），對每個 `opened`、`escalated`、`regressed` 轉換，以共用的 `matchRunbooks(incident, transition)`（放 `src/shared/runbooks-match.ts`，ingest 與 runbook Worker 共用，O6-T3）找符合的 runbook。
- 符合、`ops.masterEnabled` 開、`l2.enabled` 開、這本 runbook 開、這個實例沒被靜音（O3 實例的「靜音」）→ 把建處置的條件式 INSERT 加進同一個 `db.batch()`。
- 只看結構化欄位：`source`、`code`、`severity`、`category`；不看 `titleParams` 或任何字串。
- 已有同一實例、同一本 runbook 未結束的處置時也不建（`NOT EXISTS` 條件一起加上 `status NOT IN (終態)`）。

### 8.6 L4 轉交與推播

結束原因與推播（推播走 O3 的 `notify_outbox`、通道與每小時上限照 O3 §6.5；新轉換類型加進 `notify.telegramRules`、`notify.emailRules` 的出廠值，O6-U5）：

| 結束 | 意思 | Telegram | Email |
|---|---|---|---|
| `succeeded` | 處置有效 | 靜音一則 | — |
| `notNeeded` | 預演後判定不需要 | — | — |
| `mismatch:*` | 預演不符預期 | ✓ | 觸發事件是嚴重才寄 |
| `ineffective:*` | 做了但沒效 | ✓ | 同上 |
| `confirmedIssue` | 複驗後完整性問題仍在 | ✓ | ✓ |
| `customerDisabled` | 客戶關了遠端處置 | ✓ | — |
| `authRejected`、`noActToken` | 權杖被撤銷、過期、沒設、或客戶關了遠端維運 | ✓ | ✓ |
| `capReached`、`productLimit` | 上限 | ✓ | — |
| `productError:*`、`timeout` | 產品回錯或結果不明 | ✓ | 觸發事件是嚴重才寄 |
| `cancelled`、`rejected` | 廠商自己取消或駁回 | — | — |

推播內容只有實例名稱、runbook 名稱（繁中，組字表在 `src/shared/titles.ts`）、結束代碼、觸發事件的連結與處置詳細的控制台連結，例：

```
🟠 [c-001] L2 未完成，請人工處理
處置：WAL 檢查點　結果：沒效（WAL 仍 1.2 GB，busy=1）
https://<控制台>/remediations/01J…
```

轉 L4 的處置，觸發事件在維運中心記 `l2_handoff_utc`，控制台事件詳細標「L2 已轉人工」；廠商在控制台「確認」事件照 O3 停止重複提醒。

### 8.7 agent 建議（o6c；已與 O4 對齊）

- 用 O4 診斷結果既有的欄位 `suggestedAction`（O4 `fw.l1result.v1`，O4 §2.4）存 runbook 代碼，**不另開 `suggestion.runbookId`（廢除）**：一個欄位、一個來源。只收 runbook 代碼，**不收參數**：參數一律由 runbook 自己從 D1 的結構化欄位組（§8.1 `args`），agent 的文字無從進到產品。
- 維運中心收件時檢查：代碼在登記表、`acceptsSuggestion=true`、這件工作所屬的實例是雲端實例；不合格就丟棄並記在 O4 工作的結果裡（`suggestionRejected:<原因>`）。
- 合格 → 建處置，`trigger=suggestion`，狀態依 `l2.suggestionMode`：
  - `approve`（出廠，O6-U3）：`awaitingApproval`，推播「agent 建議執行 WAL 檢查點，請到控制台核准」；廠商按「核准」→ `queued`（記 `approved_by`），按「駁回」→ `rejected`。等 `l2.approvalTtlHours`（出廠 24）沒動作 → `rejected:expired`。
  - `auto`：直接 `queued`。
- 冷卻、每日上限、預演比對、產品端硬上限全部照舊；建議只是多一個「誰提議」的來源。
- v1 四本 runbook 的 `acceptsSuggestion`：`sqlite.walCheckpoint`、`postgres.analyzeStale`、`scheduler.rerunJobs` 為 true；`database.recheckIntegrity` 為 false（完整性問題一律 L4，複驗只由事件觸發）。

### 8.8 手動執行（o6b）

控制台「處置」分頁可以對一個雲端實例選一本 runbook 按「執行」（`trigger=manual`，記控制台行為者 `vendor:<session 前綴>`）。用途：驗收、事件已經被人確認但想現在處理。照樣受冷卻、上限與預演比對約束；觸發事件不存在時 `product_incident_id` 為空，`awaitResolution` 的 runbook 改用「下一份快照裡同代碼的健康檢查是 OK」判斷。

## 9. 維運中心的設定登記增補（`ops-center/src/shared/settings.ts`）

出廠值與範圍只寫在登記處（O3 §16.3 同一規則）：

| 代碼 | 說明 | 出廠 | 範圍 |
|---|---|---|---|
| `l2.enabled` | L2 開關（維運中心總開關 `ops.masterEnabled` 的子開關，總開關由 O4 §8.7 登記；總開關關＝停掉所有派工、L2、L3，`l2.enabled` 只管 L2，A7） | 開 | — |
| `l2.runbook.<id>.enabled` | 每本 runbook 的開關 | 開 | — |
| `l2.cooldownMinutes` | 同實例同 runbook 的冷卻 | 30 | 10–1440 |
| `l2.maxPerDay` | 同實例同 runbook 每 24 小時送出確認的上限 | 3 | 1–6 |
| `l2.maxRunsPerRound` | 每輪 cron 最多處理幾件 | 3 | 1–3 |
| `l2.runTimeoutMinutes` | 一筆處置的最長處理時間 | 30 | 10–120 |
| `l2.walMinBytes` | WAL 檢查點的最低門檻（預演小於此值判不需要） | 64 MB | 16 MB–16 GB |
| `l2.resolutionWindowMinutes` | `awaitResolution` 等事件結案的時間 | 30 | 10–180 |
| `l2.suggestionMode` | agent 建議要不要廠商核准（`approve`／`auto`） | `approve` | 兩個值 |
| `l2.approvalTtlHours` | 建議等核准的時間 | 24 | 1–168 |
| `retention.remediationDays` | 已結束處置的保留天數 | 90 | 30–365 |

- `l2.maxPerDay` 上限 6、`l2.cooldownMinutes` 下限 10 是刻意對齊產品端硬上限（§6.6）：正常設定時產品端不會先擋。
- 維運設計 §11「L2 同一處置冷卻 30 分鐘且每實例每日 3 次」照收，改為指向本節。

## 10. 畫面

### 10.1 產品（雲端版，只有系統管理員）

**監控頁「維運中心」分頁（O3 §13.1）加「廠商遠端處置」卡**，放在「事件推送」卡之後：

- 狀態一行：「允許（廠商可自動執行檢查點、更新統計、重跑排程工作、複驗完整性）」或「已關閉」，旁邊「到政策設定修改」連結（開到政策頁 `ops.remoteActionsEnabled`；不在卡片上放開關，鐵則 2 單一寫入口，O3 §12.6 同理）。
- 最近 10 次處置：時間、處置名稱、結果（成功、失敗、預演未執行）、前後摘要（例「WAL 1.2 GB → 0 B」）。資料來自既有 `ListAuditRequest(ActionGroup=opsRemote, Limit=…)`，前端把同一確認 id 的預演、確認、結果三列併成一行；只有預演沒有確認的顯示「只預演，未執行」。
- 「在稽核頁看全部」連到稽核頁，篩選 `opsRemote`。
- 地端版不顯示這張卡（版別從 `GET system/ops/center` 取，O3 §12.6）。

**事件詳細對話框（`IncidentDetailDialog.vue`）加「遠端處置」區**：用 `ListAuditRequest(TargetKind=opsIncident, TargetId=<id>, ActionGroup=opsRemote)` 列出針對這件事件的處置；沒有就不顯示這一區。雲端版、地端版同一份程式（地端不會有資料）。

**政策頁**：雲端版多一項 `ops.remoteActionsEnabled`（O3 版別過濾）。

**四種寬度**（不得橫向捲動；淺色、深色主題都看）：

| 寬度 | 「廠商遠端處置」卡 | 事件詳細「遠端處置」區 |
|---|---|---|
| 390 | 卡片一欄；每次處置一列兩行（第一行時間＋結果徽章、第二行名稱＋前後摘要，摘要可折行） | 同左，對話框全螢幕 |
| 820 | 卡片兩欄（與事件推送卡並排）；清單一列一行，前後摘要過長以省略號、點開看全文 | 一列一行 |
| 1366 | 卡片兩欄；全欄位 | 一列一行 |
| 1920 | 卡片三欄；全欄位 | 一列一行 |

文案四語、走 i18n 鍵；處置名稱用 `opsRemote` 的動作標籤；前端不寫任何上限常數。

### 10.2 廠商控制台（`fw-ops-console`，只繁中，O3-T14）

新增「處置」分頁（o6b）：

- **清單**：時間、實例、runbook、來源（事件／建議／手動）、狀態、結果；篩選實例、runbook、狀態、日期；`awaitingApproval` 置頂並標色。
- **詳細**：觸發事件連結、每一步（預演、確認、驗證）的時間、HTTP 狀態、MCP 錯誤代碼、耗時；預演與結果的白名單 JSON（等寬字、框內捲動、文字插值不用 `v-html`）；按鈕「核准」「駁回」（建議）、「取消」（`queued` 時）。
- **手動執行**：選實例與 runbook → 確認對話框（寫明「會先預演，符合預期才執行；受冷卻與每日上限約束」）→ 建 `queued`。冷卻中按鈕停用並寫剩幾分鐘。
- **總覽**加一張卡：今日 L2 成功／轉人工／待核准數；處置權杖將到期或被拒的實例數。
- **設定**分頁列出 §9 的各項（沿用 O3 的登記表顯示方式）；`ops.masterEnabled` 在設定頁最上方（O4 §8.7），`l2.enabled` 旁標「受維運中心總開關控制」；總開關關著時「處置」分頁頂端顯示紅條「維運中心已暫停」。
- 所有寫入記控制台稽核（`console_audit`：核准、駁回、取消、手動執行、改設定）。

四種寬度照 O3 §13.2 的控制台規則：390 清單變卡片、詳細全螢幕、JSON 框內橫捲；820 詳細右側抽屜、隱藏「來源」欄；1366 全欄位；1920 清單與詳細並排。

## 11. Demo 種子與實機驗證

- **Demo 站無可示範**：Demo 是地端版（`Ops:Edition` 沒設＝`OnPrem`），政策頁不列 `ops.remoteActionsEnabled`、「廠商遠端處置」卡不顯示，服務帳號不能認證；而且 Demo 開著 `Demo:LoginEnabled`，MCP 整個停用（MCP 設計 §5.1）。不為 Demo 造假的處置紀錄（路線鐵則 4：Demo 不用假資料假裝功能存在）。
- **本機實機驗收**照維運設計 B25：Cloudflare quick tunnel 對外開一個本機實例（`Ops:Edition=Cloud`、關掉 Demo 登入），維運中心控制台建實例、設兩把權杖。
  - 成功路徑：O6-AC01（WAL 過大 → 處置成功）。
  - 失敗分支：預演不符（O6-AC05）、冷卻（O6-AC06）、客戶關閉（O6-AC08）、權杖撤銷（O6-AC10）、處置沒效（O6-AC07）、建議被駁回（O6-AC19）。
- 產品端畫面（卡片與事件詳細）以整合測試的稽核種子資料加本機雲端實例走查四種寬度。

## 12. 手冊與官網

- **手冊 §23.7**（O3 新增的「維運中心」）加「廠商遠端處置（雲端版）」：會做哪四件事、每件影響什麼（都不碰業務資料）、每次都先預演並寫稽核、在哪裡看紀錄、怎麼關（政策「允許廠商遠端處置」）、關掉之後廠商改成人工處理；§23.2 健康檢查加「資料庫統計資訊過期」（PostgreSQL）；§23.3 稽核加分組「廠商遠端處置」。
- **`docs/deploy.md`**：雲端實例要設兩把服務帳號權杖（照 O4 的步驟，A1）；維運中心多一個 Worker `fw-ops-runbook` 與 `ACT_SEALING_KEY`。
- **官網**：雲端代管版目前寫「規劃中」，O6 上線時雲端版仍未開放，不改；雲端版開放時再在「雲端代管版」卡加一句「常見的資料庫維護由維運中心自動處理，每次處置都記在你的稽核紀錄、可以關閉」。

## 13. 兩版差異與開關組合

| 項目 | 雲端版 | 地端版 |
|---|---|---|
| 處置工具 | 有，只有維運服務帳號叫得到 | 沒有人叫得到（沒有服務帳號、人建不出 `ops.act` 權杖） |
| `ops.remoteActionsEnabled` | 政策頁顯示 | 不顯示、PUT 回 409 |
| 「廠商遠端處置」卡 | 有 | 無 |
| `db.statsStale` 檢查 | PostgreSQL 有 | PostgreSQL 有（只是沒有 L2，事件照常通知客戶 IT） |

各開關組合下誰負責：

| 組合 | WAL 過大、統計過期、排程失敗誰處理 | 完整性問題誰處理 |
|---|---|---|
| 雲端版、全部開 | 維運中心 runbook 自動；沒效或不符轉廠商人工 | 自動複驗；仍有問題轉廠商人工（L4） |
| 雲端版、客戶關 `ops.remoteActionsEnabled` | 廠商收到 `customerDisabled` 推播，人工處理（登入實例或請客戶處理） | 廠商人工 |
| 雲端版、客戶關 `ops.remoteDiagnosticsEnabled` 或撤銷權杖 | 處置結束為 `authRejected`，廠商人工；推送不受影響，廠商仍看得到事件 | 同左 |
| 雲端版、廠商關 `l2.enabled` 或某本 runbook | 事件照 O3 推播，廠商人工 | 廠商人工 |
| 雲端版、廠商關維運中心總開關 `ops.masterEnabled` | 同上，並且派工、L3 也停；事件照 O3 推播 | 廠商人工 |
| 雲端版、處置權杖沒設 | `noActToken` 推播，廠商補設 | 同左 |
| 雲端版、維運中心掛了 | 沒有 L2；產品事件照常通知客戶管理員，GitHub 看門狗通知廠商（O3 §6.6） | 同左 |
| 雲端版、Mac（agent）關機 | 不影響：L2 不經過 agent；只是收不到建議 | 不影響 |
| 地端版 | 客戶 IT（監控頁事件與告警信） | 客戶 IT |
| 任一版、空系統 | 照常：四個工具與檢查都只碰平台資料 | 照常 |

## 14. 對 O4 的對齊結果（O4 設計已寫成，2026-12-05 逐項核對）

O6 起草時 O4 設計還沒出現，當時依 O3 §10 的介面與 MCP 設計 §5.6 推定八項假設（A1–A8）。O4 設計（[`2026-12-05-o4-l1-diagnosis-bk2-design.md`](2026-12-05-o4-l1-diagnosis-bk2-design.md)）寫成後逐項對照其實際章節，結果如下；有差異處已改 O6 本文或 O4 設計，兩份一致。

| # | 當初的假設 | 對齊結果 | 本文件依賴處 |
|---|---|---|---|
| A1 | 服務帳號兩把權杖由維運中心產生明文、密封存 `ops_core`，產品端從部署 secret 注入雜湊與到期日（C6） | **已對齊（O4 §2.2、§7.3、§8.1、§8.6），並補一處**：O4 的 `instance_token` 表有 `scope` 欄（`ops.read`／`ops.read ops.act`）、部署 secret 只放雜湊（`Ops:ServiceToken:*`，處置權杖用另一組 `Ops:ServiceActToken:*`，由本文件 §7.1 定）；O4 §2.2 權杖一覽的「處置權杖」改註「用 `ACT_SEALING_KEY`（只設在 `fw-ops-runbook`），由 O6 §7.1 定義」，轉送點永遠只取 `ops.read` 那列（O4-T7） | §7.1 |
| A2 | 服務帳號的稽核行為者種類記 `OpsService`；來源管道由 O4 定 | **已對齊（O4 §7.9）**：行為者種類 `OpsService`、來源管道 `Mcp`；本文件 §6.7 的稽核動作分組照此 | §6.7 |
| A3 | 維運中心有共用的 MCP client，O4 放在 `ops-center/src/shared/` | **已對齊（O4 §8.5、§17 o4a）**：O4 從 o4a 起就把 MCP client 放在 `ops-center/src/shared/mcp-client.ts`；O6 的 o6b 直接用，**不再自抽** | §8.3 |
| A4 | O3 的 `incident` 列存了產品端事件編號 | **O4 未涉及，沿用 O3**：O3 `incident` 以 `(instance_id, fingerprint)` 為主鍵（O3 §5.4）；`product_incident_id` 只當稽核關聯（O6-T18），用快照 `open[].id` 即時帶，不必存；若 o6b 要事後查再加欄 | §7.2、§8.5 |
| A5 | O4 的診斷結果可加選填的 `suggestion.runbookId` | **已對齊並統一欄位（O4 §2.4）**：O4 結果格式本來就有 `suggestedAction`（null 或 runbook 代碼字串，O4 已改成「唯一存 runbook 代碼的欄位」）；**O6 的 `suggestion.runbookId` 廢除**，§8.7 與驗收案例改用 `suggestedAction`；只收代碼的原則不變 | §8.7 |
| A6 | 認證分支與「不能登入、不能加群組」守衛由 mcpO1 做好 | **已對齊（O4 §7.1、§7.2）**：`AppUser.AccountKind`（0 人員、1 `OpsService`、2 `ScheduleService`）；守衛依種類分，`OpsService` 不能加群組、不能登入；認證分支看 `Ops:Edition`、`ops.remoteDiagnosticsEnabled` | §6.1 第 1 步 |
| A7 | O4 有派工總開關；L2 另一個開關 `l2.enabled` | **有差異，已統一改成上層總開關**：維運中心加 `ops.masterEnabled`（出廠開，O4 §8.7 登記）；`agent.dispatchEnabled`（O4）、`l2.enabled`（O6 §9）、`l3.enabled`（O5 §6.11）是它的子開關：總開關關＝停掉所有派工、L2、L3；各子開關只管自己那一塊。本文件 §8.3 cron 第 1 步、§8.5、§9、§10.2、§13、O6-AC23 都已改 | §9 |
| A8 | O4 補的 PostgreSQL 健康檢查不含統計過期 | **已對齊（O4 §11）**：O4 的 o4c 四項是 `db.connections`、`db.lockWaits`、`db.slowQueries`、`db.indexCheck`，沒有統計過期；本文件的新檢查統一命名 `db.statsStale`（原 `database.statsStale` 廢除，與 O4 同屬 `db.*` 命名空間；既有的 `database.walSize`、`database.integrity` 不改）。兩邊的 PostgreSQL 專屬寫法都放 provider 專屬類別 | §6.5 |

另外：服務帳號照用 `mcp.callsPerMinute`／`mcp.callsPerDay`（O4 §4 現況盤點表已定）；L2 每輪最多 9 次呼叫、每天個位數，遠低於上限，不影響本段。

## 15. 切段

順序 o6a → o6b → o6c；三段都在 O4（mcpO1 的服務帳號與權杖）之後。

| 子段 | 內容 | 前置 | migration | 上線後看得到 |
|---|---|---|---|---|
| **o6a** 產品端處置工具（WAL）與護欄 | `ops_checkpoint_wal`、確認請求／執行請求兩步、`McpErrorCodes` 新代碼、`ops.remoteActionsEnabled`（`Edition=Cloud`）、產品端硬上限、三列稽核與 `opsRemote` 分組（四語）、「廠商遠端處置」卡、事件詳細「遠端處置」區、`IDatabaseMaintenance`（SQLite checkpoint 經 `WriteGate`） | O3（o3b 的 `PolicyDefinition.Edition`、o3c 的「維運中心」分頁）、O4／mcpO1 | 產品無（稽核表、政策都沿用） | 本機雲端實例以服務帳號權杖手動呼叫預演與確認，稽核三列、卡片顯示 |
| **o6b** runbook 引擎＋WAL runbook | `fw-ops-runbook` Worker 與 cron（用 O3 保留的 3 個之一）、`ACT_SEALING_KEY`、處置權杖存放（照 A1）、`remediation_run`／`remediation_step`、ingest 觸發與冷卻、每日上限、預演比對、L4 推播、`sqlite.walCheckpoint`、控制台「處置」分頁（清單、詳細、手動執行、取消）、設定增補 | o6a、O3、O4 | D1 `core/00NN`（編號接 O4） | 維運設計 §9 的 O6 驗收全部（§16 的 O6-AC01–AC12） |
| **o6c** 其餘三本 runbook 與 agent 建議 | 產品：`ops_rerun_jobs`（含 `RemoteRerunnable`）、`ops_analyze_tables`、`ops_recheck_integrity`、`db.statsStale` 檢查（`RequiresServerDatabase`）；維運中心：三本 runbook、`awaitResolution`、建議收件與核准流程 | o6b；建議收件另等 O4 的 o4b（結果格式 `suggestedAction`，A5） | 產品無；D1 無（同一張表） | 本機 PostgreSQL 雲端實例的統計過期自動處理；agent 建議出現在控制台待核准 |

- o6a 單獨上線時沒有任何呼叫者（維運中心還沒有引擎），出廠行為對客戶不變；值得先上，是因為產品端護欄可以先在本機驗完，o6b 只剩維運中心一側。
- 每段的 PostgreSQL 雙跑、四語、四種寬度照產品規則；維運中心測試進 `ops-center.yml` 與 `gate.yml`。

## 16. 可驗收案例

標籤照 O3 §24：`[oc]` 維運中心自動測試（vitest，Workers 執行環境）；`[api]` 產品後端自動測試（雙跑標 PG）；`[ui]` 前端自動測試或走查；`[manual]` 人工實測。

### O6-AC01 WAL 過大自動處置 [manual]
#### 前置條件
o6b 已部署；本機 SQLite 雲端實例經 quick tunnel 對外、推送與兩把權杖已設；把 `database.walSize` 警告門檻調到 16 MB。
#### 步驟
開長時間讀取交易擋住自動 checkpoint，寫入資料讓 WAL 超過 16 MB；放開讀取交易；等檢查開出事件。
#### 預期
維運中心「處置」分頁出現一筆 `sqlite.walCheckpoint`，步驟有預演、確認兩步，結束 `succeeded`；手機收到靜音推播；產品稽核有預演、確認、結果三列，行為者是維運服務帳號；「廠商遠端處置」卡顯示「WAL xx MB → 0 B」；下一次 WAL 檢查回 OK，事件結案。

### O6-AC02 預演不寫任何東西 [api]
#### 步驟
以處置權杖呼叫 `ops_checkpoint_wal` 不帶確認碼。
#### 預期
回預演與確認碼；WAL 大小不變（量檔案）；稽核只有一列預演；過 `mcp.confirmTtlSeconds` 後清理寫一列「逾時未確認」。

### O6-AC03 確認後才執行、交易外執行 [api] PG 雙跑
#### 步驟
同參數帶確認碼呼叫；另一個案例讓執行請求丟例外（替身 `IDatabaseMaintenance`）。
#### 預期
成功案例：確認碼已用、結果列成功、回傳前後大小；失敗案例：回 `ops_action_failed`，稽核有「已確認」與失敗的結果列，硬上限計數加一。PostgreSQL 上 `ops_checkpoint_wal` 預演回 `ops_not_applicable`。

### O6-AC04 參數不符、碼重用 [api]
#### 步驟
帶確認碼但多一個參數；同一確認碼送兩次；用讀取權杖（只有 `ops.read`）帶確認碼。
#### 預期
前兩者 `confirmation_invalid`；讀取權杖 `scope_denied`，`tools/list` 也看不到四個處置工具。

### O6-AC05 預演不符轉 L4 [oc]
#### 步驟
替身產品對 `sqlite.walCheckpoint` 的預演回 `provider: "postgres"`；另一案例回少了 `walBytes` 的 JSON。
#### 預期
都不送確認碼；處置結束 `mismatch:provider`、`mismatch:badPreview`；`notify_outbox` 有一則 L4；每日上限計數不變。

### O6-AC06 冷卻期內第二次被拒 [oc][manual]
#### 步驟
一筆處置結束後 10 分鐘內，同一事件回歸（再推一次快照）；另在控制台按手動執行。
#### 預期
ingest 不建第二筆（`remediation_run` 列數不變，沒有推播）；手動執行按鈕停用並顯示剩餘分鐘；並行送兩個同實例同 runbook 的建立，只有一個成功（單句條件式寫入）。

### O6-AC07 處置沒效 [oc]
#### 步驟
替身產品確認後回 `busy: 1`、`walBytesAfter == walBytesBefore`。
#### 預期
`ineffective:busy`，Telegram 有聲推播；觸發事件標「L2 已轉人工」。

### O6-AC08 客戶關閉遠端處置 [api][manual]
#### 步驟
政策 `ops.remoteActionsEnabled` 設否後，以處置權杖呼叫預演；再讓維運中心跑一次 O6-AC01。
#### 預期
產品回 `isError`、`remote_actions_disabled`；`tools/list` 仍列出工具；維運中心處置結束 `customerDisabled` 並推播；唯讀工具（mcpO1）不受影響。

### O6-AC09 預演後才關閉 [api]
#### 步驟
拿到預演後關掉政策，再帶確認碼呼叫。
#### 預期
`remote_actions_disabled`；確認碼未被消耗（稽核沒有「已確認」列）。

### O6-AC10 權杖撤銷與遠端維運關閉 [oc][manual]
#### 步驟
客戶管理員在「AI 連線」頁撤銷處置權杖，觸發處置；再恢復權杖、關掉 `ops.remoteDiagnosticsEnabled` 觸發一次。
#### 預期
兩次都 `authRejected`，Telegram 與 Email 都有；控制台實例詳細顯示權杖被拒的時間。

### O6-AC11 每日上限 [oc]
#### 步驟
把冷卻調到 10 分鐘、`l2.maxPerDay`=2，手動時鐘下連續觸發三次（每次間隔 11 分鐘）。
#### 預期
第三次預演後 `capReached`（不送確認碼）；前兩次成功。

### O6-AC12 產品端硬上限 [api] PG 雙跑
#### 步驟
在 24 小時內以處置權杖完成 6 次確認（手動時鐘每次間隔 11 分鐘）；第 7 次預演；另外在第 1 次後 5 分鐘再預演。
#### 預期
第 7 次與 5 分鐘那次都回 `ops_action_limit` 並附 `retryAfterSeconds`；兩個並行確認在 SQLite 上只有一個過。

### O6-AC13 只有服務帳號叫得動 [api]
#### 步驟
測試裡直接造一把人員權杖、範圍含 `ops.act`（繞過 `Issuable`）呼叫預演；`McpScopes.Issuable` 的架構測試。
#### 預期
handler 回 `forbidden`；`Issuable` 不含 `ops.act`。

### O6-AC14 地端版 [api]
#### 步驟
`Ops:Edition=OnPrem`：讀政策清單、PUT `ops.remoteActionsEnabled`、讀「維運中心」分頁狀態。
#### 預期
政策清單沒有這項；PUT 回 409 `policyNotApplicable`；分頁沒有遠端處置卡的資料。

### O6-AC15 地板移不出 [api]
#### 步驟
PUT `mcp.highRiskTools` 不含四個處置工具。
#### 預期
四個工具仍是高風險（地板），政策頁顯示為鎖定。

### O6-AC16 只存白名單欄位 [oc]
#### 步驟
替身產品的預演回多一個 `note: "客戶 王小明 …"`、`walBytes` 以字串夾帶指令文字。
#### 預期
`preview_json` 不含 `note`；格式不合的值判 `mismatch:badPreview`；控制台以文字顯示。

### O6-AC17 cron 重疊與中途死掉 [oc]
#### 步驟
兩個 cron 呼叫同時領件；讓第一個在送出確認後、寫回結果前丟例外，租約到期後下一輪接手。
#### 預期
同一筆只被一個呼叫領到；接手時不重送確認碼，結束 `productError:unknownResult` 並推播。

### O6-AC18 重跑排程工作 [api][oc] PG 雙跑（o6c）
#### 步驟
用故障注入讓 `notification.upkeep` 連續失敗 3 次、`ops.upkeep` 失敗 1 次；呼叫 `ops_rerun_jobs` 預演與確認；另一案例讓 `scheduler.jobs` 是 `lagging`。
#### 預期
預演列兩個工作，`notification.upkeep` 可重跑、`ops.upkeep` 不可；確認後只有前者 `NextDueUtc` 變成現在、30 秒內被排程器跑；runbook 結束 `succeeded` 並另推一則 `partial`；`lagging` 案例 `mismatch:schedulerLagging`。

### O6-AC19 agent 建議要核准 [oc]（o6c）
#### 步驟
O4 的結果帶 `suggestedAction=sqlite.walCheckpoint`；另送一份帶 `database.recheckIntegrity` 與一份帶不存在代碼的。
#### 預期
第一份變 `awaitingApproval` 並推播；後兩份被丟棄、記 `suggestionRejected`；廠商按駁回 → `rejected`；24 小時沒動作 → `rejected:expired`；`l2.suggestionMode=auto` 時直接 `queued`。

### O6-AC20 PostgreSQL 統計過期 [api] PG（o6c）
#### 步驟
在 PostgreSQL 測試庫關掉某表的 autovacuum、大量更新；跑 `db.statsStale`；呼叫 `ops_analyze_tables` 預演與確認。
#### 預期
檢查回警告、值 1；預演列出該表；確認後 `last_analyze` 更新，下一次檢查回 OK；SQLite 上檢查顯示「不適用」、工具回 `ops_not_applicable`。

### O6-AC21 複驗完整性 [api][oc]（o6c）
#### 步驟
造一筆共用主檔完整性問題讓 `database.integrity` 嚴重；runbook 觸發。
#### 預期
處置結束 `confirmedIssue` 並有聲推播（L4）；`database.integrity` 的 runbook 不接受建議。

### O6-AC22 「廠商遠端處置」卡與事件詳細 [ui]
#### 步驟
以稽核種子資料（成功、失敗、只預演各一）在 390、820、1366、1920 走查卡片與事件詳細；淺色、深色。
#### 預期
三列併成一行、只預演的標「只預演，未執行」；沒有橫向捲動；地端版不顯示卡片。

### O6-AC23 總開關與 runbook 開關 [oc]
#### 步驟
分別關 `l2.enabled`、關維運中心總開關 `ops.masterEnabled` 後推一份會觸發的快照；再打開。關某本 runbook 時觸發。
#### 預期
兩個開關任一關著時 ingest 不建處置、cron 不呼叫產品（`ops.masterEnabled` 關時 O4 的領工也回 204 `paused`、O5 不建 L3 工作；`l2.enabled` 關時只有 L2 停，派工與 L3 照常）；打開後新事件照常；關掉的 runbook 不建處置。

### O6-AC24 空系統 [api]
#### 步驟
不開任何應用程式的雲端實例，四個工具各走一次預演。
#### 預期
都正常回預演（不依賴任何模組）。

### O6-AC25 D1 寫入在估算內 [manual]
#### 步驟
o6b 上線後跑一週，看控制台的 D1 寫入估計。
#### 預期
L2 相關寫入每日不到 300 列。

## 17. 代為決定的事

### 17.1 使用者行為類（每題裁決狀態見「裁決」欄）

| # | 裁決 | 決定（照推薦） | 具體例子 | 推薦理由 | 選錯的代價 |
|---|---|---|---|---|---|
| O6-U1 | 依既有裁決定案（依據：維運設計 §16 C4 使用者裁決 2026-11-12 選項 1「L2 改由維運中心 runbook 執行，agent 只能建議」，並與 §3 第 6 條「L2 只在雲端版」；本題把它落實為 `ops.act` 只給維運服務帳號） | `ops.act` 只給維運服務帳號；系統管理員建權杖時看不到它，也不能經 AI 叫處置工具 | 地端客戶的 IT 想叫 Claude「幫我把 WAL 清掉」：AI 連線頁沒有 `ops.act` 可勾，只能到監控頁看狀態或聯絡廠商 | 使用者裁決 L2 只在雲端版、由維運中心執行（C4）；讓人的權杖也能叫，等於在地端開了一條 AI 改資料庫狀態的路，四個處置也沒有地端的實際需求（WAL、統計、排程都會自己恢復） | 要開放：把 `ops.act` 加進 `Issuable`（管理員限定）、拿掉 handler 的行為者檢查、地端也登記政策；約半天，另要決定地端的硬上限 |
| O6-U2 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 處置不通知客戶管理員；只在「維運中心」分頁的「廠商遠端處置」卡、事件詳細與稽核看得到 | 半夜 3 點維運中心做了一次 WAL 檢查點，客戶早上沒收到任何通知；點開監控頁看得到「03:02 WAL 檢查點 成功 1.2 GB → 0 B」 | 處置是代管服務的例行維護，每天可能數次；每次都通知會讓客戶把廠商通知當雜訊，真正的告警反而被忽略。透明靠紀錄與稽核，客戶可隨時關 | 要通知：處置成功時寫一則站內通知給 `ops.alertRecipients`，加一個通知種類，小改 |
| O6-U3 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | agent 的建議出廠要廠商在控制台核准才執行（`l2.suggestionMode=approve`）；事件觸發的 runbook 自動執行 | agent 診斷某實例排程失敗時建議「重跑排程工作」，使用者手機收到「agent 建議執行，請核准」，點開控制台按核准才跑 | 事件觸發只看結構化欄位，是確定性的；agent 的建議源自 LLM 讀了不可信的事件內容，雖然只能點名 runbook、護欄照舊，先讓人看一眼的代價只是晚一點 | 改成自動：設定改 `auto` 即可，不動程式；若改成「建議一律不收」，拿掉 o6c 的收件，C4 的「agent 可以建議」就沒有實作 |
| O6-U4 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | L2 第一批改成四件：WAL 檢查點、PostgreSQL 更新統計、重跑排程工作、複驗完整性；拿掉維運設計 U2 的「釋放逾時租約」「取消超時報表」；新增 PostgreSQL 健康檢查「資料庫統計資訊過期」（客戶監控頁看得到） | 雲端客戶的監控頁健康檢查多一列「資料庫統計資訊過期」；某天大量匯入後它變警告、維運中心更新統計後恢復 | 拿掉的兩項產品已經自動處理（§2「這版不做」附程式位置），做成工具只是空操作；正式雲端版用 PostgreSQL，沒有 PostgreSQL 的觸發來源，L2 在正式環境就只剩排程與完整性 | 要保留兩項：各做一個工具與 runbook，但永遠不會被觸發；不要新檢查：`postgres.analyzeStale` 只能手動或建議觸發 |
| O6-U5 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 廠商推播：L2 成功靜音、轉人工有聲、權杖被拒與完整性問題另寄信；`notNeeded` 不推 | 某實例 WAL 處置成功，手機只出現一則靜音訊息；若處置沒效，手機會響並寫明「沒效（WAL 仍 1.2 GB）」 | 成功的處置不需要人動手；只有要人接手的才該響，與 O3-U9「手機只響真的要廠商動手的事」一致 | 都是控制台設定（`notify.*Rules`），改值即可 |

### 17.2 技術類（直接決定）

| # | 決定 | 理由 |
|---|---|---|
| O6-T1 | runbook 寫在程式（`ops-center/src/runbooks/`），設定只能開關與調數字 | 處置步驟要經 gate 與審查；資料驅動的 runbook 等於在維運中心開一個可注入的腳本環境 |
| O6-T2 | 新 Worker `fw-ops-runbook`（只有 cron、沒有對外路由）＋獨立密封金鑰 `ACT_SEALING_KEY` | 處置權杖只有一個沒有公開端點的 Worker 解得開；ingest 對外收推送、relay 面對 agent，被入侵也拿不到處置權杖。成本是一個 cron（O3 留了 3 個）與每日 1,440 次請求 |
| O6-T3 | ingest 在快照比對的同一個 `db.batch()` 建處置，觸發比對放共用模組 | 事件轉換與處置建立一起成功或一起失敗；觸發規則只寫一份 |
| O6-T4 | 冷卻與每日上限用 D1 單句條件式寫入（`INSERT … SELECT … WHERE NOT EXISTS … RETURNING`、`UPDATE … WHERE (SELECT COUNT…) < ? RETURNING`），不用 Durable Objects | 官方建議的原子寫法（§3.3）；量是每日個位數，DO 只多一種元件與額度 |
| O6-T5 | 每筆處置有 5 分鐘租約；`confirming` 狀態被接手時不重送、直接轉 L4 | 官方沒保證 cron 不重疊；確認碼已送出但結果不明時，重送可能做兩次，交給人看稽核最安全 |
| O6-T6 | 產品端拆成「交易內確認」與「交易外執行」兩個請求，結果另寫一列稽核；能在交易內完成的（重跑排程）在確認請求裡做 | `IMcpConfirmedRequest` 必須是交易型；`wal_checkpoint(TRUNCATE)` 與長時間 `ANALYZE` 不該包在業務交易裡；`AfterCommitActions` 只收同步動作 |
| O6-T7 | 產品端硬上限從稽核表計數，不開新表 | 與 MCP 每日上限同一做法（B18）；重啟與休眠不會歸零 |
| O6-T8 | 各工具的 TargetVersion：WAL 只鎖資料庫種類、統計鎖表清單雜湊、排程鎖可重跑清單雜湊、完整性鎖最近執行時間 | 鎖得住「預演看到的目標」又不會因為一直在變的數值（WAL 大小）讓確認永遠失敗 |
| O6-T9 | `ops_analyze_tables`、`ops_rerun_jobs` 不收目標參數，由產品自己算清單 | 不讓外部字串進 SQL 或排程鍵；預演與確認用同一份計算，雜湊比對防止中間變動 |
| O6-T10 | WAL 檢查點先拿 `WriteGate`（最多等 30 秒）、用 TRUNCATE 模式 | 與應用寫入序列化，避免和存檔搶鎖；TRUNCATE 才會把 WAL 檔縮回 0（備份已有同樣借用 `WriteGate` 的先例） |
| O6-T11 | 複驗直接用 `HealthCheckEngine.TryRunNowAsync`，不走 `RunHealthCheckRequest` | 後者是 `ISystemAdminRequest`、有 60 秒閘門，服務帳號不是管理員 |
| O6-T12 | 產品不加新表、不加新 API；畫面用既有稽核查詢加動作分組 `opsRemote` | 稽核已有全部資料；單一來源 |
| O6-T13 | 服務帳號固定走確認碼，不走 elicitation 與畫面確認 | px1 T-07；維運中心是確定性的執行者，沒有人可以按對話框 |
| O6-T14 | 備份相關一律不做成 L2 | 備份工作的保留規則會刪舊備份；維運設計 §6「備份隔離」 |
| O6-T15 | `IScheduledJob.RemoteRerunnable` 預設 false，逐一宣告 | 新工作預設安全；可重跑與否是工作作者最清楚 |
| O6-T16 | 「做了有沒有效」優先用工具自己的結果，其次等推送快照裡的事件結案，不呼叫 mcpO1 唯讀工具 | 少一次呼叫、少一個對 O4 工具名稱的相依；推送本來就每分鐘來 |
| O6-T17 | 維運中心只存預演與結果的白名單欄位，字串過 O3 的格式白名單 | 產品被入侵時回的內容不可信；控制台與推播只顯示代碼與數字（O3 §14「輸入不可信」） |
| O6-T18 | 工具收選填 `incidentId`，只當稽核關聯 | 客戶在事件詳細就看得到「這件事廠商做了什麼」；不影響做什麼，填錯無害 |
| O6-T19 | `confirmation_invalid` 時同一輪重新預演一次，再不符才 L4 | WAL、統計、排程的狀態可能在兩次呼叫之間合理地變動 |

## 18. 宗旨檢查（`formwright-purpose-check`）

| # | 檢查項 | 結果 | 理由 |
|---|---|---|---|
| 1 | 機制還是政策 | 通過 | 客戶能改的是政策 `ops.remoteActionsEnabled` 與健康檢查門檻（既有規則表）；廠商側的冷卻、上限、開關在維運中心設定登記（§9）；產品端硬上限、白名單、可重跑清單是安全與完整性守衛，列在 §19 |
| 2 | 寫死掃描 | 不適用（設計階段） | 實作審查照 skill 的 grep 跑；預先列在 §19 |
| 3 | 單一來源 | 通過 | 產品政策只在 `PolicyCatalog`、健康檢查門檻只在 `HealthCheckCatalog`；維運中心數字只在 `settings.ts`；硬上限只在產品一處常數類別；前端從 API 與稽核查詢取，不寫數字 |
| 4 | 兩個應用程式 | 通過（改問法） | 平台能力，不依應用程式；可重用的機制：確認請求／執行請求兩步（四個工具共用）、`RequiresServerDatabase`（之後 O4 的 PostgreSQL 檢查也用得到）、`opsRemote` 稽核分組 |
| 5 | 空系統 | 通過 | 工具與檢查只碰 WAL、統計、排程器、完整性；O6-AC24 |
| 6 | 套件只用定義組成 | 不適用 | 不改積木包、不動套件格式版本 |
| 7 | ERP 對照 | 通過 | §4 |
| 8 | 權限 fail closed、驗證不只前端、沒有執行期 DDL | 通過 | 範圍、行為者、版別、政策、硬上限五道都在後端；`ops.act` 不給人建；權杖沒設或被拒一律轉 L4、不靜默放行；`ANALYZE` 與 `wal_checkpoint` 是維護指令不是 DDL；D1 migration 是部署時的 SQL 檔 |
| 9 | 不限產業 | 通過 | 只碰平台資料，與產業無關；範例不含業務資料 |

## 19. 可寫死清單（使用者看過）

**資料完整性**

- 處置工具只碰 WAL、統計資訊、排程時間、完整性檢查；不碰業務資料、設定、備份。
- 可重跑的排程工作逐一宣告，預設不可重跑；`ops.upkeep` 與備份不可重跑。
- 確認碼送出後結果不明時不重送（§8.3 第 4 步）。

**安全**

- `ops.act` 不在可建立的範圍；處置工具只限維運服務帳號、只限雲端版；一律高風險地板（C7 使用者裁決已列）、固定走確認碼。
- 產品端硬上限：每種處置每 24 小時 6 次、同種最短間隔 10 分鐘（維運設計 §12 的「O6 定數字」）。
- 工具不收表名、SQL、路徑或自由文字；表名只取自系統目錄與 EF 模型的交集，經識別字引號。
- 處置權杖只在 `fw-ops-runbook` 解得開（`ACT_SEALING_KEY`）；agent 與轉送點永遠拿不到處置工具（維運設計 §12 已列）。
- runbook 參數只從結構化欄位組；agent 建議只收 runbook 代碼。
- 維運中心只存預演與結果的白名單欄位，字串過格式白名單。

**技術限制**

- `WriteGate` 等待 30 秒；`ANALYZE` 每表 60 秒、總共 120 秒；每次最多 5 張表；複驗沿用健康檢查 60 秒逾時。
- 「統計過期」判斷：`n_mod_since_analyze > 2 × (50 + 0.1 × n_live_tup)` 且最近分析早於 60 分鐘。
- 維運中心：每輪最多 3 件處置、每件租約 5 分鐘、對產品每次呼叫逾時 150 秒、`preview_json`／`result_json` 最多 4 KB；一筆處置的預演與確認在同一輪內完成。

## 20. 風險、已知限制與未驗證

1. **cron 的 CPU 10 ms**（⚠️ 未實測）：解密權杖（AES-GCM）、解析 SSE、組 JSON 都很小，但沒量過；o6b 第一步以 Workers 指標實測，超過就把每輪件數降到 1 或拆成每件一輪。
2. **cron 重疊與漏跑**（官方未保證，§3.3）：靠處置租約與單句條件式寫入容下；漏跑只延後一分鐘。
3. **Render 免費方案的回應時間**：本機實例經 quick tunnel，WAL checkpoint 最多約 30 秒，未超過 150 秒逾時；正式主機另議。
4. **PostgreSQL 硬上限可能超一次**（§6.6）：讀已提交下兩個並行確認可能都過；實務上只有一個呼叫者且已序列化，列為已知限制。
5. **單一實例假設**：WAL 檢查點與 `WriteGate` 只在單一實例有意義；SQLite 本來就只支援單實例（維運設計 §8）。
6. **`db.statsStale` 的誤報**：autovacuum 正常但表很小時，門檻公式的 50 列常數已經吸收；若誤報多，改成健康檢查門檻（客戶可調）而不是常數。
7. **處置權杖到期**：到期就 `authRejected`、全部轉人工；到期警示在控制台總覽（§7.1），輪替照 C6（換 secret 重啟實例）。
8. ⚠️ `PRAGMA wal_checkpoint(TRUNCATE)` 經 Microsoft.Data.Sqlite 連線池時，其他閒置連線是否會讓 `busy=1`：o6a 實測；若會，改在 `WriteGate` 內先清連線池再下指令。
9. 本文件的檔案與行號是 2026-12-05 讀 `f9a8049f7` 的結果，計畫階段再核對一次；O4 定案後依 §14 對齊。

## 21. 需同步修改的既有文件

**同步狀態（2026-12-05）：** 下列各列已同步：維運設計（§9 O6 列與驗收連結、§11 `ops.remoteActionsEnabled` 列與末段設定指向、§12 安全硬上限數字與增補指向、§14 U2 清單改四件並拿掉兩項附理由、§8 例行維護列補 `db.statsStale`、§6 總開關列加 `ops.masterEnabled`）、MCP 設計（§7.2 mcpO2 四個工具名與硬上限、§6.5 錯誤表五個代碼、§14 `mcp.highRiskTools` 地板、§5.2 `ops.act` 列）、O3 設計（§4.2 cron、§6.5 推播表、§10、§13.1「廠商遠端處置」卡、§16.3 設定登記）、O4 設計（§2.2 處置權杖註記、§8.5 共用 MCP client、§2.4 `suggestedAction`、§8.7 總開關，對齊結果見本文件 §14）、px1 設計 T-07、`docs/roadmap.md` O6 列、`docs/feature.md` O6、mcpO2 兩行與新增 o6c 統計過期檢查一行。未改、隨該段上線時同步：`docs/manual.md`、`docs/deploy.md`、官網 `site/`（依 §12 隨 o6 各段上線時改）。

- **維運設計 `2026-11-11-ops-observability-design.md`**
  - §9 表 O6 列：加本文件連結與 o6a–o6c；O6 驗收改指向本文件 §16。
  - §11：`ops.remoteActionsEnabled` 補「版別 `Cloud`，見 O6 §6.8」；末段維運中心設定的「L2 同一處置冷卻 30 分鐘且每實例每日 3 次」改指向 O6 §9。
  - §12 安全「產品端每種處置的每日硬上限（O6 定數字）」：改成「每 24 小時 6 次、最短間隔 10 分鐘（O6 §6.6）」；加 O6 §19 的增補指向。
  - §14 U2：清單改為 O6-U4 的四件，拿掉的兩件附理由（已自動處理）；標「O6 已依此設計（O6-U4，主控裁決 2026-12-05）」。
  - §8 表「例行維護（L2 候選）」列：補 PostgreSQL 的觸發來源 `db.statsStale`（O6 §6.5）。
- **MCP 設計 `2026-11-11-mcp-server-design.md`**
  - §7.2 mcpO2：五個動作改成 O6 的四個工具名（`ops_checkpoint_wal`、`ops_analyze_tables`、`ops_rerun_jobs`、`ops_recheck_integrity`）；「每日硬上限，數字由 O6 定」改成 O6 §6.6 的數字；加「`ops.act` 不在 `Issuable`，只有服務帳號的注入權杖帶它（O6-U1）」。
  - §6.5 錯誤表：加 `remote_actions_disabled`、`ops_action_limit`、`ops_not_applicable`、`ops_action_failed`、`ops_nothing_to_do`。
  - §14 `mcp.highRiskTools` 出廠值：地板加上四個處置工具。
  - §5.2 表 `ops.act` 列：補「只給維運服務帳號（O6-U1）」。
- **O3 設計 `2026-12-05-o3-vendor-ops-center-design.md`**：§4.2「cron 剩 3 個給 O4–O6」補「O6 用 1 個（`fw-ops-runbook`）」；§6.5 推播表加 L2 結果列（O6 §8.6）；§10 加 `remediation_run` 的觸發點；§16.3 設定登記加 O6 §9 各項；§13.1 雲端版「維運中心」分頁加「廠商遠端處置」卡。
- **O4 設計 `2026-12-05-o4-l1-diagnosis-bk2-design.md`**：已依 §14 的 A1–A8 對齊（處置權杖的存放、結果格式統一用 `suggestedAction`、共用 MCP client、總開關 `ops.masterEnabled` 的關係）。
- **px1 設計**：T-07 補「O6 §6.1 第 7 步已採用」（可選）。
- **`docs/roadmap.md`**：O6、mcpO2 列內容改成 o6a、o6b、o6c 三子段，狀態「未開始（設計已寫 2026-12-05）」，相關設計加本文件連結；相依補「O3（o3b 版別過濾、o3c 推送）」。
- **`docs/feature.md`**：「雲端版自動處置（段 O6）」與「MCP 維運處置工具（段 mcpO2）」兩行補設計連結與四件處置摘要；新增一行「📋 PostgreSQL 統計過期健康檢查（段 o6c）」或併進 O6 那行。
- **`docs/manual.md`**、**`docs/deploy.md`**：上線時照 §12 改（不是設計階段改）。
