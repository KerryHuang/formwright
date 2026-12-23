# O3 設計：廠商維運中心（Cloudflare Workers＋D1）、外部探測、匿名回報與新版本通知、告警推播

> 起草 2026-12-05（subagent 起草）｜路線段 O3｜核對基準 main `b80efdd2b`
> 前置：[維運與觀測](2026-11-11-ops-observability-design.md)（下稱「維運設計」；總體 §4.2 B 層、§4.3 C 層、§9 分段與 O3 驗收、§11 政策、§12 可寫死、§14–§16 主控判斷與 C1–C7；O1 細部 §10、O2 細部 §17 已上線）、[一鍵安裝版](2026-11-26-installer-design.md)（D-12 精靈詢問匿名回報）、[帳號安全](2026-11-21-account-security-design.md)（T18 雲端版寄信）、[MCP server](2026-11-11-mcp-server-design.md)（§5.6 維運服務帳號、§17 轉送點）、[產品內備份](2026-11-21-backup-design.md)（§7.2、§7.3 雲端隔離儲存 bk2）
> 狀態：草稿。本文件只寫設計，不改程式。深度比照維運設計 §17（O2）。
> 修訂 2026-12-08：控制台登入由 Cloudflare Access 改為 Telegram 一次性登入碼（使用者裁決 O3-U10，理由：Zero Trust 免費方案也要綁信用卡）；改到 §3.3、§4、§6.2、§6.5、§9.2、§10、§11、§13.2、§14、§16、§17、§19–§22、§24。
> 標記：「使用者裁決」是使用者拍板的（出處寫在句中）；「主控裁決」是 domain-advisor 分流判為不必問使用者、由主控定案（2026-12-05）；「待使用者裁決」是尚未問使用者、設計照推薦先寫但不當定案；「主控裁決（待使用者確認）」是使用者看得到的取捨、主控照推薦先定，等使用者確認；「⚠️ 外部事實待查證」是理由用到外部法規或他牌做法、尚未對官方來源查證，不當定論；每題的裁決狀態在使用者行為類表的「裁決」欄（彙整在 §16.1）；「技術決定」是本文件直接決定的技術做法，彙整在 §16.2。O3 的決定編號 O3-U?（使用者行為類）、O3-T?（技術類）；驗收編號 O3-AC??。
> Cloudflare、Render、Telegram、Resend、GitHub Actions 的限制與價格是 2026-12-05 用 WebFetch 讀官方文件的結果（§3.3），讀不到的標 ⚠️ 未驗證。

## 1. 為什麼做

O1、O2 上線後，產品自己知道自己好不好：健康檢查、維運事件、站內通知與客戶自己的 SMTP 告警都有了。還缺三塊，都要產品以外的東西才補得起來：

1. **產品整台掛掉時沒人知道。** 主機停了、資料庫連不上又沒設 SMTP、Render 的服務被暫停，產品內建的看門狗也跟著停。維運設計的反目標寫明「不准用被監控的同一套產品監控自己」（使用者 2026-11-11 裁決）。
2. **廠商看不到地端版的產品缺陷。** 地端客戶遇到 500 或前端錯誤，事件只在客戶自己的監控頁；客戶不主動回報，廠商就不知道哪一版有哪個缺陷、影響多少套。
3. **地端客戶不知道有新版本。** 安裝版設計把「自動更新」列為非目標、交給 O3（installer D-12 與「非目標」）；客戶要自己記得去 GitHub Releases 看，安全修正也一樣。

另外兩件被別的段丟給 O3 的事：

- **雲端版寄信**（帳號安全 T18）：Render 免費方案擋對外 SMTP 埠（§3.3 已查證），雲端版的帳號信與告警信要另找出路。
- **廠商手機推播**（維運設計 U1）：Telegram bot。

使用者 2026-11-21 裁決 O3 的三個外部帳號由使用者開：Cloudflare 另開專用帳號、Telegram bot、郵件 API。本設計列出開帳號後要交給實作者的設定值（§11），帳號沒開之前 O3 不開工。

## 2. 目標、不做

**目標**

1. 一個獨立於產品的廠商維運中心：Cloudflare Workers＋D1，程式放在同一個 repo 的 `ops-center/`（§4.1）。
2. 外部探測：維運中心定期打產品的 `/api/health/ready`，掛掉與恢復都推播到廠商手機（Telegram），嚴重的同時寄信給廠商。研發期探測目前實際對外的 Demo、間隔可設定、出廠每 60 分鐘一次，網址存 D1、不寫死平台（U12，§16.1 O3-U5，使用者裁決 2026-12-06）。
3. 雲端版事件推送：雲端實例把維運事件的「快照」以 HMAC 簽章推到維運中心；維運中心去重、記歷程、依類別與嚴重度推播。內容只有標題代碼與白名單參數（C2，維運設計 §17.2.2、§17.10.3）。
4. 地端版匿名錯誤回報：選擇加入（安裝精靈詢問、預設勾選、可取消、可隨時關閉、可看到送出的原文；使用者 2026-11-11 裁決），只送產品缺陷類的錯誤特徵；維運中心依指紋跨安裝聚合。
5. 地端版新版本通知：維運中心公開最新版本清單（含是否為安全修正），產品比對後通知系統管理員；查詢不帶任何識別碼。
6. 看門狗：維運中心每天送一則靜音心跳；GitHub Actions 定期打維運中心的健康端點，維運中心掛了直接從 GitHub 發 Telegram（不經 Cloudflare）。
7. 產品端：推送與回報的 client、政策、「維運中心」分頁（看狀態、開關、最近送出的原文）、精靈的回報步驟、新版本通知。
8. 寫出 D1 寫入量估算（§9），並說明免費額度在帳號層共用的限制（§9.3）。

**這版不做**

| 不做 | 留給 |
|---|---|
| agent 領工佇列、MCP 轉送點、維運服務帳號（只留介面，§10） | O4、mcpO1 |
| agent 開 PR、CI gate 接派工 | O5 |
| L2 runbook、處置工具 | O6、mcpO2 |
| 自動下載或自動套用新版本；產品內一鍵升級 | 不排（安裝版設計「非目標」；升級照 D-09 跑新版安裝程式） |
| OpenTelemetry 與 OTLP 匯出（O2 延到 O3 的那一項） | 不排：維運中心不是指標後台，推送只送事件快照；要接指標後台時再加（O3-T15） |
| 「回應變慢」告警（探測延遲只記錄、在控制台看） | 💡（資料已有，之後加門檻） |
| 地端版客戶主動上傳診斷包（維運設計 §15 第 5 條） | 💡 |
| 從維運中心下載語系包（語系包設計 §2） | 不排 |
| 維運中心代寄雲端客戶的告警信（維運設計 U1 原案） | 改由雲端實例自己的寄信設定寄（O3-T13）；維運中心只通知廠商 |
| 正式營運規模（Workers Paid、自有網域、多區探測） | 雲端版第一個付費客戶前另議（使用者 2026-11-11 裁決第 11 條：只用免費服務是研發階段的限制） |

## 3. 現況盤點（main `b80efdd2b`）

### 3.1 產品端已經有的

| 能力 | 位置 | O3 怎麼用 |
|---|---|---|
| 版別部署設定 `Ops:Edition`（`Cloud`／`OnPrem`，出廠 `OnPrem`，不認得的值退回 `OnPrem`） | `backend/src/DynamicModules.WebAPI/Ops/OpsEnvironment.cs`、`Application/Dynamic/OpsService/IOpsEnvironment.cs` | 決定推送或回報（§5.1） |
| 公開的 health 與版本端點：`/api/health/ready`（2 秒逾時、失敗回 503）、`/api/version`（版本、commit、建置時間） | `WebAPI/Ops/OpsEndpoints.cs`；設定模式下由 `Setup/SetupEndpoints.cs` 回 `notReady` | 探測目標（§6）；設定模式回 503 會被當成掛掉（§6.4） |
| 版本注入：`-p:AppVersion=… -p:GitCommit=…`，沒注入時回 `dev` | `WebAPI/Ops/BuildInfo.cs`、`DynamicModules.WebAPI.csproj`、`Dockerfile`、`Dockerfile.demo` | 版本比對（§8.3） |
| 發版：tag `v*.*.*` 觸發 `release.yml`，版號檢查 `^[0-9]+\.[0-9]+\.[0-9]+([.-][A-Za-z0-9.-]+)?$` | `.github/workflows/release.yml` | 發版時登記到維運中心（§8.1） |
| 維運事件：一個指紋一列，`TitleKey`＋`TitleParamsJson`（白名單參數）、`NormalizedMessage`（只在產品內）、`Code`、`ModuleKey`、`RuleKind`、`RuleId`、`Route`（樣板）、次數、首末時間與版本、回歸、重開次數 | `Domain/Entities/Dynamic/OpsIncident.cs` | 推送快照與匿名特徵的來源（§5、§7）；沒有存呼叫框，O3 加欄（§12.3） |
| 事件訊號與收件匣 | `Application/Dynamic/OpsService/Incidents/IncidentSignal.cs`、`IncidentInbox.cs`、`IncidentRecorder.cs` | 訊號多帶呼叫框（§12.3） |
| 指紋與正規化（純函式）；伺服器端呼叫框只取 `DynamicModules.` 開頭、前三個；前端 `ClientFrames` 取 `函式@檔名`（去 Vite 雜湊） | `Domain/Ops/ErrorFingerprint.cs`、`WebAPI/Ops/ServerErrorFingerprint.cs`、`OpsHandlers.cs:47` | 匿名特徵的呼叫框（§7.2） |
| 背景排程器：`IScheduledJob`（`Key`、間隔政策 `Interval`、`RunAsync`），資料表租約保證同一工作只跑一份；工作在 `Application/DependencyInjection.cs:216-220` 註冊 | `Application/Dynamic/OpsService/Scheduling/` | 推送與回報各一個工作（§12.2） |
| 政策目錄 `PolicyCatalog`（`ops` 分類已有 `ops.upkeepMinutes`、`ops.alertRecipients` 等）；`PolicyDefinition` 沒有「依版別」的欄位 | `Domain/Policies/PolicyCatalog.cs`、`PolicyDefinition.cs` | 新政策與版別過濾（§12.4） |
| 鍵值設定 `Dynamic_SystemSetting`；已有 `system.instanceId`（語系包 `local:` 路徑用的系統識別，會寫進匯出的語系包） | `Domain/Entities/Dynamic/SystemSetting.cs` | 狀態水位與安裝識別碼另開鍵，不沿用 `system.instanceId`（O3-T9） |
| 稽核來源管道已預留 `OpsCenter`；行為者種類已預留 `OpsService` | `Domain/Entities/Dynamic/AuditLogEntry.cs` | O4 起用；O3 不寫維運中心來源的稽核（維運中心不呼叫產品） |
| 寄信介面 `IMailSender`（「給一封已組好的信、回階段與回應碼」，只有 MailKit SMTP 實作） | `Application/Dynamic/MailService/MailContracts.cs` | 雲端版改用郵件服務的 SMTP 非標準埠，不加 HTTP 實作（O3-T13） |
| 安裝精靈：`SetupCompleteBody`（資料庫、admin 密碼、網站名稱、備份位置）→ `SetupPayload`（`setup-pending.json`，一般啟動在 migration 後套用） | `WebAPI/Setup/SetupCompletion.cs`、`SetupPayload.cs`；前端 `pages/setup/SetupWizardPage.vue` | 加回報步驟（§12.7） |
| 監控頁五個分頁：總覽、事件、健康檢查、備份、告警通道 | `frontend/src/pages/system/OpsPage.vue`、`presentation/ops/` | 加「維運中心」分頁（§13.1） |
| 政策 API `GET system/policies`、`PUT system/policies/{code}` | `WebAPI/Controllers/v3/Dynamic/PoliciesController.cs` | 回報開關走同一支（§12.4） |
| 監控 API 都在 `system/ops/*` | `WebAPI/Controllers/v3/Dynamic/OpsController.cs` | 新端點同前綴（§12.6） |

### 3.2 產品端缺的

- 沒有任何對外 HTTP 呼叫：grep `IHttpClientFactory`、`AddHttpClient`、`new HttpClient` 沒有結果。O3 是第一個，要定逾時、不跟隨轉址、只走 https 的規則（§12.1）。
- 事件沒有存呼叫框，匿名特徵拿不到（§12.3）。
- 政策沒有「只在某版別有效」的機制；維運設計 §4.1 要求的「地端版政策頁不顯示 `ops.remoteDiagnosticsEnabled`」也還沒做（mcpO1 會用到，O3 先做機制）。
- 精靈依 D-12「回報機制還沒做之前不顯示這一步」，目前沒有這一步。
- `ops-center/` 目錄不存在；repo 的 workflow 有 `gate.yml`、`release.yml`、`installer-e2e.yml`、`demo-refresh.yml`、`site.yml`，沒有維運中心的部署與看門狗。

### 3.3 外部服務的限制（2026-12-05 讀官方文件）

| 項目 | 數字 | 出處 |
|---|---|---|
| Workers 免費：每日請求 | 100,000，UTC 午夜重置；帳號層 | developers.cloudflare.com/workers/platform/limits |
| Workers 免費：每次 HTTP 請求與每次 cron 的 CPU | 10 ms | 同上 |
| Workers 免費：每次呼叫的 subrequest | 50 | 同上 |
| Workers 免費：cron trigger | 每帳號 5 個；執行時間上限 15 分鐘；UTC；改設定後最多 15 分鐘才生效，生效前可能漏跑 | 同上、/workers/configuration/cron-triggers |
| cron 算不算請求數 | 限制頁沒寫；價格頁的範例把每小時一次的 cron 算成「720 requests/month」，**本設計當成會算**（維運設計 §4.2 的 ⚠️ 以此結案） | /workers/platform/pricing |
| Workers Paid | 每月 5 美元起，含 1,000 萬請求 | 同上 |
| 靜態資源請求 | 免費且不限量 | 同上 |
| D1 免費：資料庫數、單庫大小、帳號總量 | 10 個、**500 MB**、5 GB（維運設計 §4.2 寫的「D1 5GB」是帳號總量，不是單庫） | /d1/platform/limits |
| D1 免費：每次 Worker 呼叫的查詢數 | 50（`db.batch()` 算一次） | 同上 |
| D1 免費：每日讀、寫 | 讀 500 萬列、寫 10 萬列，UTC 00:00 重置；超過時查詢回錯誤到重置為止 | /d1/platform/pricing |
| D1 寫入計算 | `INSERT`、`UPDATE`、`DELETE` 每列都算；寫到有索引的欄位，每個索引另加一列 | 同上 |
| D1 讀取計算 | 算掃描的列，不是回傳的列；沒索引的過濾會掃全表 | 同上 |
| Rate Limiting binding | 期間只能 10 或 60 秒；近似值、各機房分開計、最終一致；免費方案是否可用頁面沒寫（⚠️ 未驗證，O3-T11 有退路） | /workers/runtime-apis/bindings/rate-limit |
| WAF 速率限制規則（免費方案） | 1 條、計數期 10 秒、只能依 IP；要在自己的網域（zone）上 | /waf/rate-limiting-rules |
| Cloudflare Access 保護 workers.dev（**不採用**，2026-12-08 改 Telegram 登入碼，§13.2） | Worker 設定頁可一鍵開；要先啟用 Zero Trust；Zero Trust 免費方案也要綁信用卡（使用者 2026-12-08 告知） | /workers/configuration/cloudflare-access |
| Cloudflare Email Service（Workers 寄信） | 免費方案只能寄到已驗證的收件地址；寄給任意收件人要 Workers Paid；寄件網域要先接上 | /email-service/platform/pricing |
| Render 免費 web service | **不能對外連 25、465、587 埠**（25 埠所有方案都擋）；閒置 15 分鐘休眠；每個 workspace 每月 750 個免費小時 | render.com/docs/free |
| Resend 免費 | 每月 3,000 封、每日 100 封、3 個自訂網域；`resend.dev` 測試寄件地址只能寄給帳號本人的信箱 | resend.com/pricing、resend.com/docs（403 resend.dev） |
| Resend SMTP | `smtp.resend.com`；465、2465 直接 TLS；25、587、2587 STARTTLS；帳號 `resend`、密碼是 API key | resend.com/docs/send-with-smtp |
| Telegram `sendMessage` | `text` 1–4096 字（解析實體後）；`disable_notification` 靜音 | core.telegram.org/bots/api |
| Telegram 速率 | 同一聊天每秒約 1 則；群組每分鐘 20 則；超過回 429 | core.telegram.org/bots/faq |
| GitHub Actions `schedule` | 最短每 5 分鐘；高負載時會延遲；公開 repo 60 天沒有活動會自動停用排程 | docs.github.com（events-that-trigger-workflows） |

這張表推翻維運設計的兩個前提，影響本設計的做法：

1. **D1 讀寫額度與 Workers 請求數都是帳號層共用**。維運設計 B21「匿名收件用獨立的 Worker 和 D1，被灌爆時只停匿名收件」只對儲存與資料分類成立，**對額度不成立**：灌爆公開端點一樣吃掉同一個帳號的請求數與寫入數。O3 改用「寫入前先擋」加「每日總量上限」加「Cloudflare 以外的看門狗」三層處理（§9.3）。
2. 使用者 2026-11-21 裁決 Cloudflare 另開專用帳號，維運設計 §15 第 12 條「和使用者其他免費站共用額度」的風險已不存在；剩下的是上一條的自我共用。

## 4. 架構

### 4.1 程式放哪（技術決定 O3-T1）

**決定：同一個 repo 的 `ops-center/`**（沿用維運設計 B27）。

理由：

- **推送與回報的格式是兩邊共用的契約**。產品產生、維運中心驗證，任何一邊改了欄位另一邊就要同步。放在同一個 repo，契約與範例放 `shared/ops-center/`，兩邊的測試都跑同一批案例（比照 `shared/rule-cases.json`），改錯一邊 gate 就紅。分兩個 repo 時只能靠版本號約定，漂移要到上線才發現。
- **公開不是問題**：安全不靠程式碼保密。所有機密（Telegram token、郵件 API key、推送金鑰、控制台 session 金鑰、Cloudflare 帳號 ID 與 D1 資料庫 ID）只放 wrangler secrets 與 GitHub Actions secrets，repo 只有範例設定檔。外洩掃描照常涵蓋 `ops-center/`。
- **CI 免費**：公開 repo 的 GitHub Actions 不限分鐘；私有 repo 要算額度。
- 代價：維運中心的端點路徑與驗證規則是公開的，攻擊者知道要打哪裡。對策是 HMAC、限流與每日上限（§5、§7.4），不靠隱藏。使用者日後要閉源，整個 `ops-center/` 搬去私有 repo，契約案例留在 `shared/` 用 git submodule 或複製，約半天。

repo 內的落點：

```
ops-center/
  package.json            # bun；wrangler、vitest、@cloudflare/vitest-plugin（原 vitest-pool-workers，已改名）
  wrangler.example.jsonc  # 範例；真正的 wrangler.jsonc 由部署腳本從 secrets 產生，.gitignore 排除
  migrations/core/        # ops_core 的 D1 migration（SQL，部署時套用）
  migrations/anon/        # ops_anon 的 D1 migration
  src/ingest/             # fw-ops-ingest：雲端推送、發版登記、cron（探測、推播、清理、心跳）
  src/public/             # fw-ops-public：匿名回報、版本清單
  src/console/            # fw-ops-console：廠商控制台 API
  src/shared/             # HMAC、契約驗證、設定登記、通知通道、密封金鑰
  console-ui/             # 控制台前端（Vue 3＋Vite，靜態資源）
  test/                   # vitest（Workers 執行環境）
shared/ops-center/
  push.v1.schema.json、telemetry.v1.schema.json、releases.v1.schema.json
  cases/                  # 合法與不合法範例（含禁止欄位），兩邊測試共用
  hmac-cases.json         # 簽章測試向量，兩邊各算一次要一樣
.github/workflows/
  ops-center.yml          # gate：ops-center 測試；main 上改到 ops-center/** 時部署
  ops-center-watchdog.yml # 每 10 分鐘打維運中心健康端點（§6.6）
```

D1 migration 是部署時套用的 SQL 檔，不是執行期 DDL（鐵則 5 照守）。

### 4.2 三個 Worker、兩個 D1（技術決定 O3-T2）

```
 雲端實例（Ops:Edition=Cloud）          地端安裝（OnPrem）              GitHub Actions
   │ POST /v1/push（HMAC）               │ POST /v1/telemetry（匿名）       │ release.yml：POST /v1/admin/releases（HMAC）
   │                                     │ GET  /v1/releases（不帶識別碼）  │ watchdog：GET /health → 失敗直接 Telegram
   v                                     v                                  v
 ┌──────────────────────────┐   ┌──────────────────────────┐
 │ fw-ops-ingest            │   │ fw-ops-public            │
 │ 推送收件、發版登記       │   │ 匿名收件、版本清單        │
 │ cron * * * * *：探測、   │   │ Rate Limiting binding     │
 │   推送逾時、推播佇列、   │   │ 不開 Workers Logs         │
 │   匿名新指紋通知         │   └────────────┬─────────────┘
 │ cron 5 0 * * *：彙總、   │                │
 │   清理、每日心跳         │                v
 └─────┬──────────┬─────────┘         D1 ops_anon（安裝、指紋、版本）
       │          └────────────────────────^
       v                                   │
  D1 ops_core（實例、事件、探測、推播、設定）│
       ^                                   │
 ┌─────┴───────────────────────────────────┴┐
 │ fw-ops-console（Telegram 登入碼保護）     │──> 廠商瀏覽器
 │ 控制台 API＋靜態資源                      │
 └──────────────────────────────────────────┘
 推播：Telegram Bot API（主）、Resend HTTP API（寄給廠商信箱）
```

- **為什麼三個 Worker**：公開端點（匿名）、有簽章的端點、要登入的控制台三種信任等級分開部署。控制台的 `/api/*` 全部要登入（Telegram 一次性登入碼換 session，§13.2），推送端點用 HMAC、不走登入；公開端點關掉 Workers Logs，不留來源 IP（§14）。
- **為什麼兩個 D1**：雲端客戶的事件與匿名資料分開存（資料分類不同、保留規則不同、單庫 500 MB 上限各自算）。**額度不因此隔離**（§3.3 第 1 點）。
- **cron 用兩個**（帳號上限 5 個）：每分鐘一個、每日一個；剩 3 個留給 O4–O6：O4 的 `fw-ops-relay` 不用 cron（派工掛在 `fw-ops-ingest` 的每分鐘 cron 與推送收件，[O4 設計](2026-12-05-o4-l1-diagnosis-bk2-design.md) §8.2、O4-T17）；O5 不另開 cron，在每分鐘與每日 cron 各加一項工作（[O5 設計](2026-12-05-o5-l3-fix-pr-design.md) §6.7.5）；**O6 用 1 個**（新 Worker `fw-ops-runbook`，[O6 設計](2026-12-05-o6-l2-auto-remediation-design.md) O6-T2）。所以 O4–O6 合計只用 1 個，剩 2 個。
- cron 每分鐘跑一次，但各項工作依自己的節奏決定這一輪要不要做（探測依目標的間隔、推播佇列每輪都掃），不另開 cron。

### 4.3 一件事走完的流程

**雲端實例的產品缺陷：**

1. 產品記下事件（O2 既有流程）。
2. `ops.centerPush` 工作（每分鐘）組快照：目前未結的事件＋上次推送後結案的事件＋健康總覽（§5.2）。快照沒變就只送心跳。
3. 維運中心驗簽、比對上一份快照，找出新開、回歸、升級、結案（§5.4），寫進 `incident` 與歷程，依推播規則排進推播佇列並立刻送一次（§6.5）。
4. 廠商手機收到 Telegram；產品監控頁的處理者標示改成「已回報廠商」（§12.5）。

**Demo 站掛掉：**

1. 每分鐘的 cron 看到 Demo 這個目標這一輪要探測（依該目標的間隔，Demo 出廠每 60 分鐘一輪），打 `/api/health/ready`。
2. 失敗就在同一輪 20 秒後重試一次；仍失敗判定為「掛掉」，寫一列狀態、排推播並當場送出（§6.2）。
3. 之後每輪探測仍失敗不再推播；恢復時推一則「恢復」，附掛掉多久。

**地端的匿名回報：**

1. `ops.telemetry` 工作（出廠每 6 小時）挑出上次回報後有新發生的產品缺陷事件，照白名單組回報（§7.2），先寫一份原文進本機「最近送出內容」，再送出，把結果寫回同一列。
2. 維運中心驗格式、限流，依指紋跨安裝聚合；新指紋或擴散到 3 套以上時推播廠商（§7.5）。
3. 同一個工作查新版本清單（不帶識別碼），有新版就通知系統管理員（§8）。

## 5. 雲端事件推送（o3c）

### 5.1 誰推、什麼時候推

- 條件全部成立才推：`Ops:Edition`＝`Cloud`；部署設定 `OpsCenter:IngestUrl`、`OpsCenter:PushKeyId`、`OpsCenter:PushKey` 都有值。缺一項工作照跑但回「未設定」，監控頁顯示原因（§13.1）。
- `Ops:Edition`＝`OnPrem` 時，即使金鑰有設也**一律不推**（寫死，維運設計 §12），啟動記一則 Warning「OnPrem 不推送事件，已忽略 OpsCenter:PushKey」。
- 工作代碼 `ops.centerpush`（排程器工作代碼一律小寫，`IScheduledJob.Key` 的規定），間隔政策 `ops.centerPushMinutes`（出廠 1、範圍 1–60，只在雲端版顯示；§12.4）。
- 雲端客戶不能關掉推送（O3-U4，主控裁決）：推送是廠商代管服務的一部分，內容只有代碼與白名單參數；客戶在「維運中心」分頁看得到每一份送出的原文。

### 5.2 推送內容：快照，不是事件流（技術決定 O3-T3）

產品不另開寄送佇列，每次把「目前狀態」整份送出，維運中心自己比對差異。理由：

- 冪等：同一份快照送幾次結果都一樣，推送失敗下一輪補上，不需要佇列、重試與去重表。
- 不必改 `IncidentRecorder` 的每條寫入路徑去記「哪些事件變了」。
- 事件數量小：未結事件正常是個位數；上限 200 件（技術限制，超過時依嚴重度、最近時間取前 200，另帶 `openTruncated` 筆數）。
- 另按 UTF-8 位元組截斷（o3c r2 實作定，審查 M1）：一件約 0.5–1 KB，64 KB 裝不下 200 件。產品組快照時以 body 上限減 1 KB 餘裕為預算，未結事件照上面的順序從尾端丟、計入 `openTruncated`；`resolved[]` 先保留最多四分之一的預算（事件多時結案也送得出），只取前段，水位只推進到實際放進去的最後一件；組完仍超過上限就再逐件丟。body 上限的單一來源是 `shared/ops-center/limits.json` 的 `pushMaxBytes`，產品（內嵌）與維運中心都讀這一份。
- 標題參數的整數值也照 schema 的範圍過濾，範圍外的不送（o3c r2：只看型別時，超出範圍的值會讓整份快照本機驗不過、每輪都送不出去）。

快照格式 `fw.push.v1`（契約全文在 `shared/ops-center/push.v1.schema.json`；`additionalProperties: false`，多一個欄位維運中心就拒收）：

> **o3d 起產品改送 `fw.push.v2`**（o3d 已實作，[o3d 設計](2026-12-10-o3d-disappearance-per-event-design.md) §3、§4；契約 `shared/ops-center/push.v2.schema.json`，路由仍是 `/v1/push`、HMAC 不變）：下表 v1 欄位與語意照舊，另加必填的缺席證明 `absenceProof`（`status` 與 `omittedOpenFingerprints`、`pendingResolvedFingerprints` 兩份排序後的指紋清單）。v2 的 `openTruncated`、`resolvedPending` 只算指紋合格的事件，`resolvedPending`＝水位之後合格結案數減實際送出的有效結案（前段的壞指紋不再當成送出數）；`snapshotHash` 另含版本標記、證明狀態與兩份清單的成員（§5.5）。維運中心同時收 v1、v2，依 body 的 `schema` 選驗證器。下表是 v1 原文。

| 欄位 | 內容 | 來源 |
|---|---|---|
| `schema` | 固定 `fw.push.v1` | |
| `generatedUtc` | 組快照的時間（毫秒精度） | 應用程式時鐘 |
| `instance.version`、`instance.commit` | 版本、commit | `IOpsEnvironment` |
| `instance.database` | `sqlite`／`postgres` | `IDatabaseInfo.Provider` |
| `instance.pushIntervalMinutes` | 產品目前的推送間隔（分鐘，1–1440；o3c r2 實作定，主控裁決待使用者確認） | 政策 `ops.centerPushMinutes` |
| `health.overall` | `ok`、`warning`、`critical`、`unknown`（還沒有任何檢查結果，例如剛啟動全部是 `pending`；o3c 實作定） | 監控總覽同一個計算 |
| `health.checks[]` | `code`、`status`（不含數值） | `Dynamic_HealthCheck` 目前投影 |
| `open[]` | 未結（開啟、已確認）的事件，每件下列欄位 | `Dynamic_OpsIncident` |
| `open[].id`、`fingerprint`、`fingerprintVersion` | 產品端事件編號與指紋 | |
| `open[].source`、`category`、`severity`、`status` | 列舉值，照 `OpsIncident.cs` 的四個 enum 轉 camelCase | |
| `open[].code` | 例外型別全名、檢查代碼或錯誤碼 | `Code` |
| `open[].titleKey`、`titleParams` | 標題代碼與白名單參數（維運設計 §17.2.2 的表） | `TitleKey`、`TitleParamsJson` |
| `open[].moduleKey`、`ruleKind`、`ruleId`、`route` | C2 允許的四項；`route` 是樣板 | |
| `open[].count`、`firstSeenUtc`、`lastSeenUtc`、`firstVersion`、`lastVersion`、`lastRequestId`、`regression`、`reopenCount` | | |
| `openTruncated` | 沒放進來的未結事件數 | |
| `resolved[]` | 上次成功推送後結案的事件：`fingerprint`、`resolvedUtc`、`reason`（上限 200，超過的下一輪再送） | `(ResolvedUtc, Id)` 大於水位 `opsCenter.pushedThroughUtc`（格式同匿名回報的 `{ISO 時間}#{Id}`，同一時間結案的多件不會漏；第一次推送沒有水位，不補送歷史結案，水位直接設到組快照的時間減緩衝；o3c 實作定）。只取結案時間早於「組快照時間 − 60 秒」的：結案時間在交易裡就定了，較早結案的交易可能較晚提交，水位先越過它就永遠漏送，緩衝之內的留到下一輪（o3c r2 實作定，審查 S4） |
| `resolvedPending` | 水位之後已結案、這份快照還沒放進 `resolved[]` 的件數（緩衝內或下一頁）；雜湊只算「是否大於 0」，不算件數 | 水位之後的結案總數減去放進去的件數（o3c r4 實作定，複審 M1）。未結事件與水位之後已結案的事件用**同一個查詢**讀出，結案清單與待送數從同一份結果切出（o3c r5 實作定，複審 r4 M1）：分開讀時，兩次讀取之間有事件結案或回歸重開，它可能兩邊都不在、待送數也少算，被維運中心誤判成消失 |
| `snapshotHash` | `open`、`health`、`openTruncated` 與「`resolvedPending` 是否大於 0」正規化後的 SHA-256（十六進位），維運中心拿來判斷「沒變」 | 待送由有轉無時雜湊一定變，維運中心才會走完整比對、補做先前延後的消失判定（o3c r5 實作定，複審 r4 M2）；件數不算進去，否則每結案一件都算有變 |

**絕對不送**：`NormalizedMessage`、樣本（原始訊息、stack、使用者、瀏覽器）、站內通知內容、稽核。測試以維運設計 B09 的同一句「客戶 王小明 token=abc123 fwp_… 無法出貨」驗證快照原文完全不含這些字（O3-AC15）。

這比維運設計 C2 選項 1 的字面「只給正規化後的內容」更嚴：正規化訊息不外送（維運設計 §17.10.3 已說明正規化不等於遮蔽，要求 O3 照標題代碼契約寫；這裡確認照做，方向與 C2 一致，不另開裁決）。

### 5.3 HMAC 簽章（技術決定 O3-T4）

每個雲端實例一把推送金鑰（維運設計 B23）。發版登記（§8.1）用同一套簽法、另一把金鑰。

**簽法**（測試向量在 `shared/ops-center/hmac-cases.json`，產品 C# 與維運中心 TypeScript 各算一次要一樣）：

```
canonical = "fw1" + "\n" + keyId + "\n" + timestamp + "\n" + method + "\n" + path + "\n" + hex(SHA-256(body))
signature = base64url(HMAC-SHA256(key, canonical))
```

請求標頭：

| 標頭 | 內容 |
|---|---|
| `X-FW-Key-Id` | 金鑰編號（例 `k-demo-01`；不是機密） |
| `X-FW-Timestamp` | Unix 秒 |
| `X-FW-Signature` | `fw1=` 加簽章 |
| `Content-Type` | `application/json` |

維運中心的驗證順序（任何一步失敗就停，回應不說明是哪一個欄位錯，只回代碼）：

1. 三個標頭都在、body 不超過 64 KB（技術限制，`shared/ops-center/limits.json` 的 `pushMaxBytes`），否則 400 `badRequest`／413 `tooLarge`。
2. 時間戳與維運中心時鐘相差不超過 300 秒，否則 401 `clockSkew`，回應帶 `X-FW-Server-Time`（產品據此記 Warning「時鐘差 N 秒」）。
3. 依 `keyId` 找金鑰：不存在 401 `unknownKey`；已撤銷 401 `keyRevoked`。
4. `crypto.subtle.verify` 驗 HMAC（常數時間比對），失敗 401 `badSignature`。
5. 驗 JSON 格式（契約），失敗 400 `invalidPayload`，回第一個不合格的欄位路徑。`open[]` 或 `resolved[]` 裡同一個指紋出現兩次也回 400、什麼都不寫，路徑是第二次出現的 `/open/N/fingerprint` 或 `/resolved/N/fingerprint`（`open[]`：o3c r2 實作定，審查 S7，否則兩次 INSERT 撞主鍵、整批 503，產品每輪重送都失敗；`resolved[]`：o3c r6 實作定，複審 r5 M2，否則重記結案歷程、後一筆的原因蓋掉前一筆）。同一指紋同時在兩個清單是允許的（§5.4 未結優先）。JSON schema 表達不了「物件陣列某欄位唯一」，這一條只在維運中心收件檢查、不進共用案例；產品端的指紋有全表唯一索引，正常不會送出重複。o3d 起（已實作）這條與 v2 缺席證明的跨欄位檢查（清單排序不重複、互斥、件數相符、非完整必須空清單、合計不超過技術上界）兩端都做，產品送出前也驗，案例在 `shared/ops-center/cases/push.v2.json`；不認得的 `schema` 版本回 `/schema`（[o3d 設計](2026-12-10-o3d-disappearance-per-event-design.md) §3.3、§7）。
6. **防重放**：`generatedUtc` 比維運中心時鐘快超過 300 秒時回 401 `clockSkew`（同第 2 步，帶 `X-FW-Server-Time`；o3c r2 實作定，審查 S6：否則一份時間很遠的快照會讓之後所有正常快照都回 409，而產品把 409 當成功，維運中心從此不更新）。`generatedUtc` 早於這個實例記下的 `last_generated_utc` 時回 409 `staleSnapshot`、不改狀態。同一份快照重送（雜湊相同）視為心跳。不另存 nonce（要多一張每次都寫的表；快照本身冪等，重放舊快照的唯一危害「讓已結案的事件復活」由這一步擋下）。

**金鑰存放**（技術決定 O3-T5）：

- 金鑰 32 位元組隨機值，base64url 表示。產生在維運中心控制台（只顯示一次），廠商把它放進該實例的部署 secret `OpsCenter__PushKey`，同時設 `OpsCenter__PushKeyId`。
- 維運中心 D1 存的是**密封後的金鑰**：以 Worker secret `KEY_SEALING_KEY`（AES-256-GCM）加密。HMAC 驗證需要原始金鑰，不能只存雜湊；密封讓「拿到 D1 匯出檔」不等於拿到金鑰。O4 存產品 MCP 權杖時沿用同一個密封工具（§10）。
- 產品端金鑰只在部署設定，不進資料庫、log、稽核、「最近送出內容」。

**輪替**：

1. 控制台對實例按「新增金鑰」，舊金鑰轉 `retiring`，預設 7 天後停用（廠商設定 `push.keyRetireDays`，1–30）。
2. 廠商更新實例的部署 secret 並重新部署；期間兩把都收。
3. 控制台顯示每把金鑰的「最後使用」（隨心跳一起合併寫入，最多晚 10 分鐘）；舊金鑰 24 小時沒用就可以按「撤銷」，或到期自動撤銷。
4. 金鑰外洩時直接「撤銷」：立即生效，該實例推送回 401 `keyRevoked`，監控頁「維運中心」分頁顯示「推送被拒：金鑰已撤銷」（§13.1）。

### 5.4 維運中心收件：比對與去重

一次推送進來（已驗簽、已驗格式）：

1. 讀這個實例的 `last_snapshot_hash`。相同、而且 `resolved[]` 是空的 → 只更新心跳（若上次寫入心跳超過 `push.heartbeatWriteMinutes`，出廠 10 分鐘），回 200 `unchanged`。
   雜湊不含 `resolved[]`：雜湊相同但帶了結案清單時（緩衝或分頁送出的結案），照第 2 步起的完整比對處理完才回 200 `accepted`。否則產品把回應當成功、水位越過這些結案，維運中心卻沒記（o3c r4 實作定，複審 M2）。結案處理是冪等的：已結案的不重記歷程、不重推，重送同一頁回 `accepted`、轉換數 0。
2. 不同（或帶了結案清單）→ 讀這個實例目前所有未結的 `incident` 列（以 `(instance_id, fingerprint)` 為主鍵，一個指紋一列，和產品端同規則）。
3. 逐件比對，決定轉換：

| 情況 | 轉換 | 推播 |
|---|---|---|
| 快照有、維運中心沒有這個指紋 | `opened` | 依 §6.5 規則 |
| 快照有、維運中心是已結案 | `regressed`（重開，標回歸） | 依規則；廠商設定 `notify.regressionRaise`（出廠開，維運設計 B33）時嚴重度提高一級 |
| 快照有、嚴重度比維運中心記的高 | `escalated` | 依規則 |
| 快照有、嚴重度降低 | `deescalated` | 不推 |
| 快照有、次數或時間變了 | `updated` | 不推 |
| `resolved[]` 有 | `resolved` | 只有原本推播過的事件才推「已結案」，同一則訊息回覆原推播（Telegram `reply_parameters`） |
| `resolved[]` 有、維運中心已判成消失（原因 `missingFromSnapshot`） | `resolved`：校正結案時間與原因 | 同上，補一則「已結案」 |
| 維運中心記為未結、快照沒有、`resolved[]` 也沒有，而且 `openTruncated` 與 `resolvedPending` 都是 0（v1，或 v2 非完整證明） | `vanished`：記為結案、原因 `missingFromSnapshot`（產品端資料被清或還原） | 不推 |
| v2 完整證明（`absenceProof.status = complete`）：維運中心記為未結，而且不在 `open[]`、`resolved[]`、省略未結清單、待送結案清單四者之中（逐件，不看兩個全域數字；o3d 已實作） | `vanished`：同上 | 不推 |

事件一結案就退出 `open[]`，但要過了緩衝（60 秒）才進 `resolved[]`，結案多時還可能排到下一頁。這段時間它兩邊都不在。所以產品帶 `resolvedPending`，大於 0 時維運中心不做消失判定，等正式結案送來（o3c r4 實作定，複審 M1）。延後的判定在待送歸零那一輪補做：「待送是否大於 0」算進雜湊，由有轉無時雜湊一定變，不會被第 1 步的心跳捷徑略過（o3c r5 實作定，複審 r4 M2）。雜湊相同時，上一次完整比對看到的是同一組未結事件、同樣的截斷與待送狀態，該判的消失那時已經判過，捷徑不會漏判。

o3d 起（已實作，[o3d 設計](2026-12-10-o3d-disappearance-per-event-design.md) §4.3、§4.4；裁決來源見該文件 §11）：v2 完整證明把「沒放進明細、但仍須保護」的未結與待送結案指紋列全，維運中心只對四個集合都沒有的事件判消失，其他事件的結案、緩衝與明細截斷不再擋住它；同一次重開只結案一次（沿用批次競爭守衛）。待送或省略清單的成員改變（件數不變也一樣）會改變 v2 雜湊，一定走完整比對，不會被第 1 步的心跳捷徑跳過。v1 與非完整證明（`fingerprintLimitExceeded`、`byteBudgetExceeded`）沿用上一段的全域守衛。兩種判定都記 `missingFromSnapshot`、歷程文字沿用「從快照消失（記為結案）」，不區分來源（O3D-U4）。

萬一仍先判成消失，後到的正式結案照樣套用：結案時間與原因改成產品送來的值，歷程多一列 `resolved`，推播過的補一則「已結案」。其他已結案的事件不會被結案清單改寫，所以重送同一份結案清單不會重記歷程或重推（「已結案」推播的 dedupe_key 一次開啟只有一則）。

4. 這些寫入與推播佇列的列放在同一個 `db.batch()`（D1 的批次是一個交易）；寫入失敗回 503，產品下一輪重送同一份快照。並行的另一份快照先套用時，這一批整個不成立，回 503 `conflict`（o3c r2 實作定，審查 S3）：不和舊快照共用 409 `staleSnapshot`，因為產品把 409 當成功、推進結案水位，被擠掉的若是較新的快照，它的 `resolved[]` 就再也不會送。
5. 更新實例的 `last_snapshot_hash`、`last_generated_utc`、版本、心跳。

產品端的「已確認」只同步狀態，不影響維運中心的重複提醒；廠商在控制台的「確認」是維運中心自己的欄位（`vendor_ack_utc`），停止維運中心對這件事件的重複提醒（§6.5），不回寫產品。

### 5.5 產品端怎麼送

- `ops.centerpush` 工作每一輪：組快照 → 簽章 → POST `{IngestUrl}/v1/push`，逾時 15 秒（技術限制）。HTTP 呼叫不在任何交易裡（同 SMTP 的規則）。
- 結果寫回：成功把水位 `opsCenter.pushedThroughUtc` 推進到這份快照 `resolved[]` 的最後一件（`(resolvedUtc, id)`），記 `opsCenter.lastPushUtc`、`opsCenter.lastPushResult`、`opsCenter.lastPushFailure`（`Dynamic_SystemSetting`，不另開表）。
- 「最近送出內容」只記「快照有變的那一份」與失敗；快照沒變的成功心跳不記（否則每分鐘一列、內容都一樣）。「有沒有變」以 `snapshotHash` 加 `resolved[]` 判斷（`opsCenter.pushLoggedDigest`）；一直失敗時，不論內容有沒有變，只在結果代碼改變時記一筆（例如從 `accepted` 變 `unreachable`），維運中心掛一小時、期間事件持續發生也不會記 60 列（o3c 實作定，r2 補「內容有變」也一樣，審查 S5）。上一輪成功時照「先寫原文再送」；上一輪已經失敗時不先寫 `sending`，送完結果代碼和上一輪一樣就不記，不一樣才補記實際送出的原文；恢復成功一定補記一列，內容沒變也記，「最近送出內容」才看得出已經恢復（o3c r4 實作定，複審 S1）。推送機制自己開的「推送被拒」事件（`ops.title.centerPushRejected`）的次數、最近發生、版本、請求編號不算進 `snapshotHash`，持續被拒時雜湊不會每輪變（比照 O3-T46）。
- **v2 雜湊改算證明成員**（o3d 已實作，[o3d 設計](2026-12-10-o3d-disappearance-per-event-design.md) §4.2，O3D-T6）：v1 只算「`resolvedPending` 是否大於 0」、件數不算，理由是避免每結案一件都算有變，這個理由對 v1 仍成立；v2 另把版本標記 `fw.push.v2`、證明狀態與完整排序後的兩份指紋清單算進去，因為待送成員換了而件數不變時（例如 `[D, B]` 變 `[B, C]`），若雜湊不變，D 已離開待送卻會被心跳捷徑跳過（O3D-AC3）。代價：成員進出的輪次多一次完整比對、`opsCenter.pushLoggedDigest` 變動而多一列送出紀錄（上一輪成功時；同輪多件合併為一列，持續同碼失敗仍不逐輪記），D1 多寫 `instance`、`push_key` 各一列（§9.2）。只換來源順序、成員不變的重送雜湊相同，仍走捷徑。
- **缺席證明的組裝**（o3d 已實作，§4.1）：證明由同一次查詢的完整結果、按最終送出的明細算；兩份清單合計超過政策「缺席證明指紋上限」（`ops.centerPushProofMaxFingerprints`，出廠 1000，O3D-U1 主控裁決待使用者確認）或技術上界時送 `fingerprintLimitExceeded`；放不下時從未結排序尾端減明細、至少留最高優先一件、不縮結案頁（O3D-U2 主控裁決待使用者確認），刪到底線仍放不下送 `byteBudgetExceeded`。非完整時兩份清單空、正常明細與水位照常；產品遇到 400 不自動降回 v1。
- 組好的快照先在產品端用同一份 schema 驗一次（o3d 起依 `schema` 版本分派，並驗 v2 證明的跨欄位限制、組裝不變式與精確 UTF-8 大小）；不合格就不送、水位不動，Error log 帶欄位路徑、開 `ops.title.centerPushRejected` 事件、結果記 `invalidPayload`（契約不一致就是產品缺陷，不必等維運中心拒收；o3c 實作定）。
- 回應處理：

| 回應 | 產品端 | 監控頁顯示 |
|---|---|---|
| 200 `accepted`／`unchanged` | 推進水位 | 「推送正常」與最近成功時間 |
| 401 `clockSkew` | Warning log 帶時鐘差；下一輪再試 | 「推送被拒：本機時鐘差 N 秒」 |
| 401 `unknownKey`、`keyRevoked`、`badSignature` | Error log（結果代碼改變時才記，同上）；照常每輪再試（換金鑰重新部署後自動恢復） | 「推送被拒：金鑰無效或已撤銷，請聯絡廠商」 |
| 400 `invalidPayload` | Error log 帶欄位路徑；開一件產品缺陷事件（`ops.title.centerPushRejected`，契約不一致就是產品缺陷） | 「推送格式被拒（產品問題）」 |
| 409 `staleSnapshot` | 當成功處理（時鐘倒退或重送） | 不顯示 |
| 413 | 只有產品與維運中心的上限不一致時才會發生（產品端已按同一個位元組上限截斷，o3c r2）；發生就同 400 | 「推送格式被拒（產品問題）」 |
| 429、503（含並行衝突 `conflict`）、網路錯誤、逾時 | 下一輪再試，不加速 | 「維運中心暫時無法連線」與最近失敗時間 |

- 連續推送失敗**不**在產品內開事件或寄信（避免維運中心掛掉時每個雲端客戶都收到告警）；廠商由維運中心的「推送中斷」偵測得知（§6.3）。

## 6. 外部探測、推播與看門狗（o3a）

### 6.1 探測目標

- 目標存在 `ops_core.probe_target`，由廠商在控制台新增：網址（只收 https、不帶帳密、只收公開主機，見 §14）、間隔（分鐘，空白＝廠商設定 `probe.defaultIntervalMinutes`，出廠 1）、可選地關聯到一個雲端實例（關聯欄位在 o3c 的 `core/0003` 隨實例表加；o3a 的目標還沒有這一欄）。
- 研發期只有一個目標：**目前實際對外的 Demo** 的 `/api/health/ready`，間隔做成可設定、出廠 60 分鐘（維運設計 U12；O3-U5 使用者裁決 2026-12-06，理由與成本見 §16.1）。間隔與網址一樣存 D1 的目標列（空白時沿用 `probe.defaultIntervalMinutes`，但 Demo 目標建立時就填 60）。網址存 D1、不進 repo，也不在文件或程式寫死是哪個平台（Render 或 Azure 都可能，換平台時改 D1 一個值）。
- 判定成功：HTTP 200 且 JSON `status` 為 `ready`。其他狀態碼、逾時（`probe.timeoutMs`，出廠 10 秒）、TLS 錯誤、DNS 錯誤都算失敗，記錯誤代碼（`http503`、`timeout`、`tls`、`dns`、`network`、`badBody`）。不跟隨轉址（301／302 算失敗，代碼 `redirect`）。

### 6.2 探測流程與狀態

每分鐘的 cron：

1. 挑這一輪要探的目標：`(分鐘數 + hash(目標 id)) % 間隔 == 0`。用雜湊錯開，100 個每 5 分鐘的目標平均每輪 20 個。**不寫「上次探測時間」**（每次探測都寫會吃掉寫入額度，§9）。
2. 並行 fetch，每個帶 `AbortSignal.timeout`。
3. 失敗的目標在同一輪等 `probe.retrySeconds`（出廠 20 秒）再試一次；仍失敗才算這一輪失敗。理由：免費主機偶發的一次失敗不該半夜叫醒人；又要符合 O3 驗收「下一次探測後 1 分鐘內收到推播」（不能等下一輪）。
4. 狀態機只有 `up`、`down`、`unknown`（新目標）：

| 目前 | 這一輪 | 寫入 | 推播 |
|---|---|---|---|
| `up`／`unknown` | 失敗 | 狀態改 `down`、`state_since_utc` | 「掛掉」：目標名稱、錯誤代碼、時間 |
| `down` | 失敗 | 無 | 無（重複提醒見 §6.5） |
| `down` | 成功 | 狀態改 `up` | 「恢復」：掛了多久，回覆原推播 |
| `up` | 成功 | 無 | 無 |

   寫入一律帶條件：目標的網址與狀態仍是這一輪開始時讀到的值，樣本、推播列、狀態更新才成立（同一批交易，推播列排在狀態更新之前）。cron 重疊、兩輪都讀到 `up` 時只有先提交的那一輪改狀態並排出「掛掉」；等重試期間廠商改了網址（API 會把狀態重設成 `unknown`）時，舊網址的結果整個不寫。〔o3a 修正輪補（審查 M4）〕

5. 延遲樣本（`probe_sample`）：間隔 5 分鐘以上的目標每次探測都寫一列；間隔不到 5 分鐘的只在分鐘數是 5 的倍數那一輪寫〔o3a 實作補：原寫一律「分鐘數是 5 的倍數那一輪」，間隔 60 分鐘的 Demo 因雜湊錯開可能永遠碰不到 5 的倍數，與 §9.2 的估算也不符〕；每個目標每天最多 288 列；保留 7 天（維運設計 U3），每日彙總一列（次數、失敗數、最大與中位延遲、掛掉分鐘數）保留 90 天。掛掉分鐘數＝失敗樣本到下一筆樣本（或日終）的時間，裁切到當日；日界前最後一筆樣本是失敗、且離零點不超過最長探測間隔（`probe.defaultIntervalMinutes` 的上限 60 分鐘）時，從零點延續到當日第一筆樣本〔o3a 修正輪補（審查 M7）：原本只讀當日樣本，前一天起持續故障的 60 分鐘間隔目標少算零點到第一筆樣本那段〕。

**單輪上限**（Workers 免費每次呼叫 50 個 subrequest，D1 查詢 50 次）：每輪最多探 20 個目標、重試 10 個、送 10 則推播，其餘 subrequest 留給 D1。超過 20 個目標時用欠探佇列（`probe_owed`，每個目標最多一列）：每輪先探欠探的（依欠探時間、再依 id，先進先出），再探這一分鐘到期的（依 id），湊滿 20 個；沒輪到的記成欠探、下一輪優先。所以任一到期目標最多等 ceil(到期目標數／20) 輪就探到，佇列不超過目標數、不會越積越多；保證的是等待上限，不是平均分配。佇列只在超量或還有欠探時寫，平常不多寫入；排程進度（清掉本輪選中的欠探、記下沒選中的到期目標）在任何網路呼叫之前就以一批交易提交，一輪最長約 100 秒、和下一個 cron 重疊時，下一輪也讀得到最新佇列，不會重選同一批；選中的目標本輪沒下判定也不放回欠探（已探過一次）〔r4 補（審查 M2：原本探測結束才提交，重疊時等待上限被突破）〕；目標刪除或停用時順手清掉它的欠探列。控制台總覽顯示「探測排程已滿」。〔o3a 修正輪補（審查 M2）：原寫「多出的排到下一分鐘」，實作只看上一分鐘到期清單的第 21 個以後，固定順序時第 16–20 個永遠輪不到；r2 改成單一 id 游標，在不同間隔混合時（例：25 個每分鐘＋1 個每 60 分鐘）游標週期與 60 分鐘同步就會永遠跳過同一個目標；r3 改成欠探佇列。〕正式規模另議（§2 不做）。

### 6.3 推送逾時

- 每分鐘的 cron 看每個雲端實例的最後心跳；超過 `push.staleMinutes`（出廠 10 分鐘）沒收到推送就記 `stale` 並推播「推送中斷」，恢復時推「推送恢復」（同一則訊息回覆「推送中斷」）。實際門檻是 max(`push.staleMinutes`, 產品推送間隔 × 2)＋`push.heartbeatWriteMinutes`（出廠 20 分鐘；o3c r2 實作定，審查 S1、S2）：
  - 加上心跳合併間隔：快照沒變時心跳最多晚一個合併間隔才寫，產品排程器的 tick 與慢工作又會再晚一點，只加 1 分鐘的餘裕會在推送正常時誤報「中斷→恢復」；寧可晚報、不誤報。
  - 產品推送間隔 × 2：推送間隔是雲端客戶可以調的政策（1–60 分鐘）。快照帶上 `instance.pushIntervalMinutes`，維運中心存在實例列（快照沒變、只有間隔變了也會寫），門檻至少容得下漏一輪；客戶調成 15 分鐘時門檻是 40 分鐘，不會每輪交替推「中斷／恢復」。主控裁決（2026-12-10，待使用者確認）：選「快照帶間隔、維運中心放寬」，不限制客戶可調的範圍。
- 實例在控制台設成「靜音」時，這個實例的推送中斷、雲端事件都不推播（控制台照常看得到；o3c 實作定）。
- 同一實例的探測目標是 `down` 時不推「推送中斷」（根因是整台掛了，已經推過一次）。

### 6.4 設定模式與維護模式

安裝版在設定模式回 `/api/health/ready` 503 `setupRequired`，升級前備份失敗時是維護頁（installer D-14、D-17）。雲端版不走精靈，不會遇到；遇到時照常判定失敗、錯誤代碼 `http503`，由廠商判斷。

### 6.5 推播

**通道**（使用者 2026-11-21 裁決：Telegram bot、郵件 API）：

| 通道 | 做法 | 收件人 |
|---|---|---|
| Telegram（主） | Bot API `sendMessage`，HTTPS；文字上限 4096 字（截斷到 3500 字，留給回覆標記）；每日心跳用 `disable_notification` | 廠商的聊天 id（secret） |
| Email（備） | Resend HTTP API；研發期沒有自有網域時用 `resend.dev` 測試寄件地址，只能寄給帳號本人信箱，正好就是廠商信箱（§3.3） | 廠商信箱（secret；就是 Resend 帳號的信箱） |

**推哪些**（廠商設定，出廠值如下；O3-U9 主控裁決）：

| 事件 | Telegram | Email |
|---|---|---|
| 探測掛掉、恢復 | ✓ | ✓ |
| 推送中斷、恢復 | ✓ | — |
| 雲端事件：產品缺陷的新開、回歸、升級 | ✓（嚴重度警告以上） | 嚴重才寄 |
| 雲端事件：基礎設施的新開、回歸、升級 | ✓（警告以上） | 嚴重才寄 |
| 雲端事件：安全（一律 L4，維運設計 §5.1） | ✓（每次都推） | ✓ |
| 雲端事件：客戶設定 | —（廠商在控制台看得到，不派 agent，維運設計 §5.1） | — |
| 匿名回報：新指紋、擴散到 `anon.spreadThreshold` 套 | ✓（靜音） | — |
| 維運中心自己的通道失敗（Telegram 連續失敗改寄 Email、Email 失敗改推 Telegram） | 互為備援 | 互為備援 |
| 每日心跳 | ✓（靜音） | — |
| 控制台登入：登入碼、碼作廢、達發碼上限（一般）；登入成功（靜音）（§13.2.8，安全通知、不能關） | ✓ | 只在備援開啟且 Telegram 失敗時寄登入碼 |
| agent 診斷完成（O4） | ✓（靜音） | — |
| agent 派工失敗（重試用完）、執行者離線（有等待中工作）、實例權杖被拒或將到期（O4 §8.8） | ✓ | — |
| Mac 清理失敗（O4 §8.8） | ✓ | ✓ |
| L3 修正 PR：可審、自動合併被收回、保護漂移（O5 §6.11 末段） | ✓（保護漂移另寄信） | 保護漂移才寄 |
| L3 修正 PR：CI 失敗關閉、逾期關閉、已合併、已自動合併（O5） | ✓（靜音） | — |
| L2 處置：成功（O6 §8.6） | ✓（靜音） | — |
| L2 處置：未完成轉人工（不符、沒效、上限、產品錯誤、客戶關閉）（O6 §8.6） | ✓ | 觸發事件嚴重才寄 |
| L2 處置：權杖被拒或沒設、複驗後完整性問題仍在（O6 §8.6） | ✓ | ✓ |

雲端事件的推播時機照實作（o3c r2 對齊，審查 S10）：新開、回歸、升級三種轉換都依上表的類別與嚴重度規則推；降級、更新不推；結案只回覆推過的 Telegram（§5.4）。

**推播內容**只有：實例名稱（廠商自己取的）、類別、嚴重度、標題（維運中心依 `titleKey`＋參數以繁中組字，組字表在 `ops-center/src/shared/titles.ts`，和產品的四語檔分開維護；不認得的代碼直接顯示代碼）、次數、版本、控制台連結。沒有客戶業務資料（C2；推送本來就沒有）。

**佇列與重試**：

- 每則推播先寫 `notify_outbox`（`dedupe_key` 唯一：`inc:實例:指紋:轉換:重開次數:這次開啟的時間`，升級再加嚴重度、重複提醒再加上次提醒時間；開啟時間是 #283 補的，事件消失後以相同的重開次數再出現時，新提醒才不會撞到舊列；探測用 `probe:目標:狀態:state_since`），同一輪立即嘗試送出；失敗照 1、5、15、60 分鐘重試，最多 5 次（沿用產品 `AlertLimits` 的節奏），由每分鐘的 cron 掃。
- 每小時上限：Telegram `notify.telegramMaxPerHour`（出廠 30）、Email `notify.emailMaxPerHour`（出廠 10）。超過的併進下一個整點的摘要「過去一小時另有 N 則」，和產品告警信的做法一樣。額度在 D1 以條件更新原子預留（同一小時且未達上限才把 `channel_state.hour_sent` 加 1，影響 1 列才送；送不出去就退回），cron 與控制台並行送出也不會超過上限；換整點的重設與摘要以「整點仍是讀到的舊值」為條件，不會清掉另一路剛開始的計數。**小時只能往前換**：預留、被擋下的計數、豁免訊息的計數、換整點這幾條寫入路徑都以「資料庫的小時比這次呼叫舊才換」為條件；跨過整點的舊呼叫（例如 06:59:59 開始、資料庫已是 07:00）以資料庫目前的小時重新判定額度，不會被當成額度用盡而標 `suppressed`，也不會把 07:00 的計數倒退或清零。登入安全通知與摘要本身不受上限、不預留，送出後才計數。〔o3a 修正輪補（審查 M5，r3 補跨整點）〕
- **送出前重查**（#283）：雲端事件的推播在認領要送的那一刻，以排入時間對照事件現況，過時的標 `canceled`，不送、不佔每小時額度、不進摘要，和已送的一起依保留天數清理。
  - 新開、回歸、升級、重複提醒：排入之後事件結案、從快照消失、被廠商確認，或結案後又重開，就不送。確認之後才升級的照送（升級是新消息）；是否「確認過這次升級」看確認當下的嚴重度，推送處理途中確認到升級前嚴重度的也照送。
  - 「已結案」：事件現在仍是結案才送。原提醒因通道故障沒送到時，「已結案」照送，只是沒有可回覆的原訊息。
  - 改走另一個通道的備援訊息，以原訊息判斷。探測、推送中斷、匿名回報、登入、摘要不重查。
- 嚴重事件沒有被廠商確認時，每 `notify.renotifyHours`（出廠 24）重推一次。
- 推送收件時就排佇列並送，不等 cron：推送請求本身還有 subrequest 額度。用 `ctx.waitUntil` 送，不拖慢回給產品的回應。

### 6.6 看門狗（維運設計 B22；技術決定 O3-T6）

維運中心自己掛了（程式錯、額度用完、帳號被停）時，用兩道從外面看：

1. **每日心跳**：每日 cron（UTC 00:05，台灣 08:05）推一則靜音 Telegram：「維運中心正常：監控 N 個目標、M 個雲端實例；昨天推播 X 則、新事件 Y 件、匿名回報 Z 份；D1 寫入估計 W 列（額度 10 萬）」。哪天早上沒收到就是出事了。（o3a 的心跳只有目標數、推播數與 D1 寫入估計；實例、新事件由 o3c，匿名回報份數由 o3b 補上。）
2. **GitHub Actions 每 10 分鐘探測**（`ops-center-watchdog.yml`，排程 `*/10 * * * *`）：
   - 打 `fw-ops-ingest` 的 `GET /health`。健康端點做一次 D1 讀取，回 `{ status, lastProbeSampleUtc }`；最後一筆探測樣本比「目標的間隔（不足 5 分鐘以 5 分鐘計）＋15 分鐘（技術限制）」還舊表示 cron 沒在跑，算失敗；有多個目標時任一個照間隔出現就算正常，剛新增還沒有樣本的目標從建立時間起算。〔o3a 實作補：原寫「超過 15 分鐘」，但 Demo 間隔 60 分鐘時樣本本來就一小時一筆，會一直誤報。〕沒有任何啟用中的目標時回 503 `noTargets`（看不出 cron 有沒有在跑，不當成正常）。不另寫「cron 最後執行時間」（每分鐘一次寫入，§9）。
   - 失敗時，從 GitHub 直接呼叫 Telegram Bot API（bot token 與 chat id 放 GitHub secrets），**完全不經 Cloudflare**。
   - 去重：健康判定與「告警已送達」分開保存。告警狀態（`down`＝「沒有回應」已送達、還沒送出「恢復」；否則 `none`）存成 artifact `watchdog-state`，每輪從最近幾次完成的執行取回、跑完不論成敗都存回；取不到時當 `none`（最多多推一次，不會漏報）。健康失敗且 `none` 時推「維運中心沒有回應」，**確認送達才改成 `down`**；健康正常且 `down` 時推「維運中心恢復」，送達才改回 `none`；推播失敗時狀態不變，下一輪重試。健康或推播失敗時 job 以失敗結束，Actions 頁面看得到紅色。〔o3a 修正輪補：原寫「用 `gh run list` 讀上一次的結論」，首輪推播失敗時 job 也是 failure，之後每輪都被當成「已告警」而永遠不再推（審查 M1）。〕
   - 限制：GitHub 排程高負載時會延遲；公開 repo 60 天沒有活動會停用排程（這個 repo 每天都有 commit，風險低）。延遲與停用都列已知限制（§15）。

## 7. 地端匿名回報（o3b）

### 7.1 開關與同意

- 政策 `ops.telemetryEnabled`（匿名錯誤回報，出廠是）、`ops.updateCheckEnabled`（新版本通知，出廠是），只在地端版有效、只在地端版的政策頁顯示（§12.4）。兩個開關分開（維運設計 U6）。
- **安裝時詢問、預設勾選、可取消**（使用者 2026-11-11 裁決）：精靈加一步「回報與更新」（installer D-12 的位置，§12.7），兩個勾選框都預設勾。
- **沒經過精靈的地端安裝**（從 O3 以前的版本升上來、`docker run` 不走精靈、開發環境）從沒被問過：照政策出廠值「開」，但第一份回報要等系統先通知過管理員 24 小時（O3-U2 主控裁決）：
  - 地端版的 `ops.telemetry` 第一次執行時（廠商網址有設、匿名回報開著；o3b 實作時定，原寫「第一次啟動時」：放在排程工作裡才拿得到租約與政策值，網址沒設或回報關著本來就不會送，不必先通知），若 `opsCenter.telemetryConsent` 沒有值，對 `ops.alertRecipients`（出廠全部系統管理員）發一則站內通知「本系統會送出匿名錯誤回報（只含錯誤代碼與版本），24 小時後開始；可在 維運監控 → 維運中心 關閉」，記下通知時間。
  - 24 小時內不送回報；新版本查詢不受影響（不帶識別碼）。
  - 等待期過後狀態改為「已告知」（`noticed`），分頁照一般開啟狀態顯示檢查間隔，不再顯示開始時間〔o3b 修正輪補（審查 S1）〕。
  - 精靈完成時寫入 `opsCenter.telemetryConsent`＝`wizard`（不論勾不勾），不再發這則通知。
- 系統設定可以隨時關閉，關掉立即生效：下一輪工作不送；已送出的留在維運中心，依保留天數清（§9.4）。
- 部署設定 `OpsCenter:PublicUrl` 沒有值時，兩項都不送，分頁顯示「這套系統沒有設定廠商維運中心網址，不會送出任何資料」。出廠的 `appsettings.json` 在使用者開好帳號後寫入廠商的公開網址（§11）；之前是空字串。

### 7.2 內容白名單（寫死，維運設計 §12）

回報格式 `fw.telemetry.v1`（`shared/ops-center/telemetry.v1.schema.json`，`additionalProperties: false`）：

| 欄位 | 內容 | 來源與限制 |
|---|---|---|
| `schema` | 固定 `fw.telemetry.v1` | |
| `installationId` | 安裝識別碼：隨機 UUID（v4），第一次要送回報時產生，存 `opsCenter.installationId` | 不從硬體、網路、機器名稱推導；不沿用 `system.instanceId`（那個會寫進匯出的語系包，兩者一旦相同，分享語系包就等於公開回報身分；O3-T9） |
| `label` | 部署標籤：`demo`、`dev`、`test` 或 null | 部署設定 `OpsCenter:Label`，只收這三個值；客戶安裝一律 null。維運中心據此把示範與開發的資料排除在統計與推播外 |
| `product.version`、`product.commit` | 版本號與 commit | `BuildInfo` |
| `runtime.database` | `sqlite`／`postgres` | |
| `runtime.os` | `windows`、`linux`、`macos`、`other` | `RuntimeInformation` |
| `runtime.container` | 是否在容器裡 | `DOTNET_RUNNING_IN_CONTAINER` |
| `items[]` | 產品缺陷事件，最多 20 件（技術限制） | 只挑 `Category`＝產品缺陷、`Source`＝`server`／`client` |
| `items[].fingerprint`、`fingerprintVersion` | 16 個十六進位字元、演算法版本 | `ErrorFingerprint` |
| `items[].source` | `server`／`client` | |
| `items[].exceptionType` | 伺服器：例外型別短名（事件列原本只存短名，o3b 實作查明，原寫全名）；前端：JavaScript 內建錯誤名稱，其他一律 `Error` | `Code`；格式不合 `^[A-Za-z_][A-Za-z0-9_.]{0,199}$` 一律送 `Error` |
| `items[].titleKey` | `ops.title.serverError`／`ops.title.clientError` | |
| `items[].route` | 路由樣板（`{moduleKey}`、`:moduleKey` 這種占位，不含實際值） | `Route`；還要是產品已登記的路由樣板才送，否則送 null：伺服器對照端點表的路由樣板，前端對照 `shared/ops-center/client-routes.json`（前端測試把關這份清單和路由表一致）〔o3b 修正輪補（審查 M1）：只驗字元擋不住 `/dynamic/payroll` 這種把業務名稱寫死在路徑的值〕 |
| `items[].frames` | 產品程式碼的前三個呼叫框：伺服器 `DynamicModules.命名空間.類別.方法`，前端 `?@檔名`（不含路徑與雜湊、不含函式名稱） | 新欄位 `OpsIncident.Frames`（§12.3）；前端只收同站（主機與請求相同）、路徑恰好是 `/assets/<檔名>`、檔名在產品建置實際產出的資產清單裡的框（清單是執行時 `wwwroot/assets` 第一層的 `.js`、`.mjs`）；多一層目錄（`/customer/assets/…`）、帶查詢字串或片段（正式建置的資產不會帶）、清單外的檔名（呼叫端自填的 `alice-payroll.js`）一律丟掉；沒有可信清單（開發模式、讀不到建置產物）時送空陣列。函式名稱由呼叫端提供、無法驗證，固定寫 `?`。schema 限定兩種格式（伺服器 `DynamicModules.` 開頭、前端 `?@檔名.js`）〔o3b 修正輪補（審查 M1，r2 再收緊）〕 |
| `items[].count` | 累計次數 | `OccurrenceCount` |
| `items[].firstSeenHour`、`lastSeenHour` | 首次與最近時間，截到整點（UTC） | 截到整點降低用時間對出是誰的可能 |
| `items[].firstVersion`、`lastVersion` | | |

**不送**（和維運設計 §4.2 的表比較，O3 更嚴；O3-T8）：

- **正規化後的訊息**：維運設計 §4.2 的表列了，但 §17.10.3 已查明正規化不會移除未加引號的姓名與業務文字，送出就可能把記錄值帶出客戶環境，違背使用者 2026-11-11 裁決「只送錯誤特徵、版本、安裝識別碼」的本意。拿掉後，廠商靠例外型別、路由樣板與呼叫框診斷，訊息原文要客戶主動提供。
- **`moduleKey`、`ruleId`**：模組代碼是客戶自取的（可能就是業務名稱）。客戶設定類事件本來就不送。
- 來源 IP、使用者、瀏覽器、語系、request id、樣本、健康檢查數值。

產品端在送出前用同一份 JSON schema 驗一次（`shared/ops-center/` 的案例同時是產品的測試），不合格就不送、水位照推進（同 400 的理由），開一件產品缺陷事件：標題代碼沿用 `ops.title.telemetryRejected`，沒有 HTTP 狀態參數時顯示「匿名回報不合格式，沒有送出（欄位 …）」（文字鍵 `TitleTelemetryInvalid`）。

### 7.3 什麼時候送

- 工作代碼 `ops.telemetry`，間隔政策 `ops.telemetryIntervalMinutes`（出廠 360，範圍 60–1440，只在地端版顯示）。
- 每一輪：
  1. 新版本查詢（若 `ops.updateCheckEnabled`；§8.2）。
  2. 匿名回報（若 `ops.telemetryEnabled`、同意等待期已過、`PublicUrl` 有值）：挑排在水位 `opsCenter.telemetryReportedThroughUtc` 之後的產品缺陷事件（水位是「`LastSeenUtc`＋事件 Id」的複合游標，依這兩欄排序；舊版只存時間的水位當成同一時間的事件都已送過）〔o3b 修正輪補（審查 M2）：只用時間時，同一個 `LastSeenUtc` 超過 20 件會漏送〕；**沒有就不送**（大多數客戶大多數日子什麼都不送）。超過 20 件取 `LastSeenUtc` 最早的 20 件，其餘下一輪（o3b 實作修正，原寫「最近的 20 件」：水位推進到這批的最大值，取最近的會讓較早的事件落在水位之前、永遠送不出去）。
  3. 先把要送的 JSON 原文寫進「最近送出內容」（§12.3 `Dynamic_OpsCenterSentLog`，結果欄先記 `sending`），再送；送完把 HTTP 狀態與結果代碼寫回同一列。順序的理由：程式在送出途中當掉，原文也已經留下，「看得到送出的每一則原文」不會漏（使用者 2026-11-11 裁決）。
  4. 成功（202）把水位推進到這批實際送出的最後一件（16 KB 上限縮批後，以縮完的最後一件為準）。
- 回應處理：

| 回應 | 產品端 |
|---|---|
| 202 `accepted` | 推進水位 |
| 400 `invalidPayload` | 不推進水位也不重試同一批（避免每輪重送同一份壞資料）：水位照樣推進，記 Error log、開產品缺陷事件 `ops.title.telemetryRejected` |
| 429 `rateLimited`、503 `quotaExceeded` | 不推進水位，照回應的 `Retry-After` 在這之前不送 |
| 網路錯誤、逾時 | 下一輪再送 |

### 7.4 維運中心收件與限流

`fw-ops-public` 的 `POST /v1/telemetry`，依序：

1. body 上限 16 KB（技術限制），否則 413；邊讀邊計，超過立即停止讀取（不先整份讀進記憶體），發版登記等 HMAC 端點同一做法〔o3b 修正輪補（審查 M9）〕。
2. **來源 IP 限流**：Rate Limiting binding，每 IP 每 60 秒 10 次（部署設定，寫在 wrangler 設定裡，改要重新部署）。超過回 429 `rateLimited`、`Retry-After: 60`。**不寫 D1**，被擋的請求不吃寫入額度。IP 只用來當限流鍵，不存、不記 log。
3. 驗格式（契約）：多欄位、少欄位、型別錯、字串不合格式一律 400 `invalidPayload`。
4. **安裝識別碼限流**：同一個識別碼每 60 秒 2 次（binding），每日 `anon.maxReportsPerInstallPerDay` 份（出廠 24；計數在 `installation` 列上）。超過回 429。
5. **全帳號每日總量**：`anon_daily` 這一天已接受的份數達 `anon.maxReportsPerDay`（出廠 2,000）就回 503 `quotaExceeded`，`Retry-After` 到 UTC 午夜。2,000 份約 3 萬列寫入（§9.2），保住探測與推播的額度。
6. 寫入（一個 `db.batch()`）：更新或新增 `installation`；每件 `items[]` 更新 `anon_occurrence(fingerprint, installation_id)` 與 `anon_fingerprint` 的彙總（次數以「這份的累計－上次記的累計」算增量，累計變小時當成資料被清、以這份為準；增量與「是否新安裝」在同一個 batch 內、更新 occurrence 之前用子查詢算，不用 batch 前讀的舊值〔o3b 修正輪補（審查 M3）〕）；`anon_daily` 加一。
7. 回 202 `{ accepted: n }`。

Rate Limiting binding 在免費方案可不可用官方頁沒寫（⚠️ 未驗證）。不可用時退回只靠第 4、5 步的 D1 計數（每份多一次讀），並在已知限制寫明「IP 限流沒有作用」；有自有網域時另加一條免費的 WAF 速率限制規則擋在 Worker 前面（§9.3）。

### 7.5 聚合與推播

- 指紋跨安裝聚合：`anon_fingerprint` 一個指紋一列，記例外型別、標題代碼、路由樣板、呼叫框、總次數、受影響安裝數、首末時間、首末版本。
- 只計 `label` 為 null 的安裝；示範與開發的另外看（控制台篩選）。
- 推播（每分鐘的 cron 掃旗標，送完設旗標，同一指紋各推一次）：
  - **新指紋**：第一次出現（客戶安裝）。
  - **擴散**：受影響安裝數達 `anon.spreadThreshold`（出廠 3）。
- 匿名資料只在控制台看，不派工（派工是 O4）；O4 開工時以指紋為單位派 L1。

## 8. 新版本通知（o3b）

### 8.1 版本來源

- 維運中心 `ops_anon.release` 存版本清單：版本、發布時間、是否含安全修正、說明網址（GitHub Release 頁）、是否撤回。
- **發版時登記**：`release.yml` 在建好 GitHub Release 之後多一步，以 HMAC（金鑰編號 `release`，金鑰在 GitHub secret `OPS_CENTER_RELEASE_KEY`）POST `fw-ops-ingest` 的 `/v1/admin/releases`。這一步失敗只記 workflow 警告、不讓發版失敗；廠商可在控制台補登。
- **安全修正**：tag 的註解（annotated tag message）含 `[security]` 就標「含安全修正」；漏標可在控制台改。
- 撤回（發現某版有嚴重問題）：控制台按「撤回」，該版不再出現在清單裡。

### 8.2 產品怎麼查

- `GET {PublicUrl}/v1/releases`：**不帶任何參數與識別碼**（連目前版本都不送），回最近 20 個未撤回的版本（`fw.releases.v1`）。產品自己比對。這比維運設計 U6「只送版本號」更少。
- 維運中心這條路由只讀 D1、不寫；同樣有 IP 限流。
- 產品比對：
  - 目前版本是 `dev`（沒注入版本的開發建置）時不比對，分頁顯示「開發版，不比對新版本」。
  - 依語意化版本比較；有比目前新的版本 → 記 `opsCenter.latestRelease`（最新版號、發布時間、說明網址、比目前新的版本裡有沒有安全修正、查詢時間）。
- 查詢失敗不通知、不開事件，只在分頁顯示「最近一次查詢失敗」與時間。

### 8.3 通知誰、怎麼通知（O3-U3 主控裁決）

- **監控頁總覽的「版本與版別」卡**加一行「有新版本 1.3.0」，含安全修正時標紅「含安全修正」，連到 GitHub Release 說明頁與手冊的升級章節。
- **站內通知**一則，種類 `opsUpdateAvailable`，收件人照政策 `ops.alertRecipients`（出廠全部系統管理員）；**每個新版本只通知一次**（記 `opsCenter.notifiedVersion`，存已通知的最高版本，只有比它新的版本才通知）。
- 排程與「立即檢查」可能同時在查，回應亂序：每次查詢的序號是它那一列「最近送出內容」的 Id，寫結果時序號小於 `opsCenter.latestReleaseSeq` 的就不覆蓋 `latestRelease`、不發通知〔o3b 修正輪補（審查 M7）〕。
- 不寄信：新版本不是事件，用告警通道寄會和真的告警混在一起。
- 「維運中心」分頁有「立即檢查」，同一位管理員 60 秒一次（技術限制），寫稽核 `opsCenter.checkUpdate`。

## 9. D1 與請求額度估算（技術決定 O3-T10）

### 9.1 寫入規則

- 寫入只在「狀態改變」時發生：探測狀態、事件轉換、推播；心跳合併成每 10 分鐘最多一次；探測樣本每 5 分鐘一次。
- 每張表只建查詢真的要用的索引；複合主鍵表用 `WITHOUT ROWID`，主鍵本身就是表、不另佔一個索引（D1 是否因此少算一列 ⚠️ 未驗證，估算照「主鍵也算一列」保守算）。
- 清理（`DELETE`）也算寫入，估算已含。

### 9.2 估算（每日列數，含索引與清理）

| 來源 | 每單位每日 | 研發期（假設） | 研發期合計 |
|---|---|---|---|
| 探測樣本（每次探測一列、最密每 5 分鐘一列，＋主鍵＋7 天後清掉） | 每分鐘探測的目標約 1,150；Demo 出廠 60 分鐘一次約 100 | 1 個目標（Demo） | 100 |
| 探測狀態與每日彙總 | 約 10／目標 | 1 | 10 |
| 雲端推送心跳（每 10 分鐘；`instance`、`push_key` 各一列，o3d 回寫時明列金鑰） | 288／實例 | 2 個（本機驗收用） | 576 |
| 雲端事件轉換＋歷程＋索引（含 v2 提前發生的消失轉換，那是原本卡住的轉換提早完成，不是每次比對都多） | 約 40／實例（每天 10 次轉換） | 2 | 80 |
| v2 證明成員變動多出的完整比對（o3d §4.2：每輪 `instance`、`push_key` 各一列；保守以每天 20 輪計，與到期心跳重疊時更少） | 約 40／實例 | 2 | 80 |
| 推播佇列（新增、更新、清理） | 約 5／則 | 50 則 | 250 |
| 匿名回報（一份 3 件：安裝 2＋每件 4＋日計 1） | 約 15／份 | 20 套 × 每天 1 份（有錯才送） | 300 |
| 控制台登入、session 與稽核（§13.2：每次登入約 8 列；session 最後使用時間每 5 分鐘最多寫一次；登入碼與過期 session 每日清） | 約 40／次登入（含 2 小時使用） | 每天 2 次登入＋設定變更 | 100 |
| **合計** | | | **約 1,500（額度 1.5%；o3d 回寫重算，原約 1,150）** |

規模推估（同一個免費帳號）：

- 每個每分鐘探測的目標每天約 1,150 列（樣本最密仍是 5 分鐘一筆；Demo 間隔 60 分鐘，一天只約 100 列），每個雲端實例約 370 列（心跳 288、轉換 40、v2 成員變動保守 40；o3d 重算）：**50 個雲端實例加 50 個目標約 7.6 萬列**，加上匿名回報上限 3 萬列就超過 10 萬。所以雲端客戶到 30 套左右、或地端安裝到上千套時要換 Workers Paid（每月 5 美元，D1 改月額度），屬於「正式營運另議」（§2）。
- v2 壓力情境（o3d §4.2，非 D1 實測）：每分鐘推送、連續 24 小時都因證明成員變動而完整比對時，每個實例的 `instance` 與 `push_key` 更新由 288 升到 2,880 列（不含索引、清理與真正的事件轉換）；這種實例多於約 20 個就會吃掉大半免費額度，屬於上一點的「換 Workers Paid」情境。推送請求數不變。產品端的送出紀錄（`Dynamic_OpsCenterSentLog`）不在 D1，最多每天多 K 列（K＝只因證明雜湊改變、v1 原可走捷徑的成功輪次），由保留天數政策清理。
- 請求數：每分鐘 cron 1,440、每個雲端實例每分鐘推送 1,440、每份匿名回報與版本查詢各 1、看門狗 144。研發期約 5,000 次，**約 60 個每分鐘推送的雲端實例就用滿 10 萬**（推送間隔政策可以調大）。

### 9.3 額度共用的對策（修正維運設計 B21 的前提）

D1 讀寫與 Workers 請求數都是帳號層共用（§3.3）。對策三層：

1. **寫入前先擋**：IP 與安裝識別碼限流在寫 D1 之前；格式不對不寫；同一份快照不重寫。
2. **每日總量上限**：匿名回報 2,000 份／日（約 3 萬列），剩下 7 萬列保留給探測、推送、推播。
3. **Cloudflare 以外的看門狗**（§6.6）：就算整個帳號的額度被灌爆、Workers 停了，GitHub Actions 照樣推播「維運中心沒有回應」。

做不到的：灌爆公開端點會吃掉**請求數**（限流擋得住寫入，擋不住請求本身被計數）。免費方案唯一能在 Worker 之前擋的是 WAF 速率限制規則，要有自己的網域（§3.3）。研發期列為已知限制（§15）；使用者有網域時，匿名端點改用自有網域並設一條規則（§11 選填設定）。

### 9.4 保留天數（維運中心設定；維運設計 U3）

| 資料 | 出廠 | 範圍 |
|---|---|---|
| 雲端事件（已結案）與歷程 | 90 天 | 30–365 |
| 探測樣本 | 7 天 | 1–30 |
| 探測每日彙總 | 90 天 | 30–730 |
| 匿名指紋與安裝（最後出現起算） | 90 天 | 30–365 |
| 推播佇列（已送、失敗） | 30 天 | 7–90 |
| 控制台稽核 | 365 天 | 90–1095 |

每日 cron 分批清（每批 500 列，一個 `db.batch()`），一輪最多 10 批，沒清完明天繼續。各表輪流取一批（不是清完一張才換下一張），沒東西可刪的表不佔批次，任何一張表積很多也不會讓其他表永遠輪不到；不存續跑位置。清匿名 occurrence 時，同一個 batch 先依剩下的 occurrence 重算受影響指紋的受影響安裝數與總次數，再刪（重算會丟掉已清掉的舊累計）；指紋與安裝只在已經沒有 occurrence 時才刪（occurrence 一天清不完就等隔天），不留孤兒；收件時指紋還不存在就不看殘留的舊 occurrence，新指紋的增量與安裝數照這份算〔o3b 修正輪補（審查 M5、M6）〕。

## 10. 留給 O4 的介面

- **MCP 轉送點**放在新的 Worker `fw-ops-relay`（O4 建），綁定 `ops_core`；agent 的 token 與各雲端實例的 MCP 權杖由 O4 加 migration 存進 `ops_core`，權杖用本段的密封工具（`src/shared/sealing.ts`，§5.3）密封。O3 不預建任何 O4 的表或欄位。
- **實例身分**：`ops_core.instance.id` 是全維運中心唯一的實例鍵（例 `c-001`），O4 的派工與轉送都用它對應到產品網址與權杖。
- **事件**：〔2026-12-05 依 O4-T10 改〕O4 的派工單位是**指紋**，同一指紋在多個實例出現只建一件、實例掛在 `agent_job_instance`（匿名也是 `fingerprint`；原寫 `(instance_id, fingerprint)`）；`incident.category` 已區分客戶設定、產品缺陷、基礎設施、安全，派工只取產品缺陷（維運設計 §5.1）。
- **cron**：剩 3 個給 O4–O6（帳號上限 5）。O4 的 `fw-ops-relay` 不用 cron（O4-T17）、O5 不另開、O6 用 1 個（`fw-ops-runbook`）。
- **`instance` 加欄**（O4 D1 `core/0004_agent.sql`）：`mcp_url`（產品 `/mcp` 完整網址）、`diag_state`（`ok`／`credentialRejected`／`diagnosticsDisabled`／`notConfigured`）、`diag_state_since`；另有 `instance_token`、`agent_runner`、`agent_job`、`agent_job_instance`、`agent_call` 五張表（O4 §8.1）。
- **總開關**：`ops.masterEnabled` 是維運中心總開關（O4 §8.7 登記，出廠開），關＝停掉所有派工、L2、L3；`agent.dispatchEnabled`、`l2.enabled`、`l3.enabled` 是它的子開關。
- **O5**：在同一個控制台加「修正 PR」「告警類型」兩個分頁，並用每分鐘與每日 cron 各一項工作，不另開 cron；推送權杖端點放 `fw-ops-relay`（O5 §6.7.2）。
- **O6**：ingest 在事件轉換的同一個 `db.batch()` 建處置（`remediation_run`），觸發比對用共用的 `src/shared/runbooks-match.ts`（O6 §8.5）；MCP client 共用 `src/shared/mcp-client.ts`（O4 §8.5）。
- **控制台**：O4 在同一個 `fw-ops-console` 加「派工」分頁，沿用控制台登入（§13.2）與控制台稽核。
- **bk2**：雲端隔離備份儲存另開帳號，不和本段的 Cloudflare 帳號共用（使用者 2026-11-21 裁決）；維運中心不持有任何備份憑證（維運設計 §6「備份隔離」）。

## 11. 開帳號後要交的設定值

使用者開好三個帳號後，照下表交給實作者（輸入秘密的方式照全域規則：先複製再 `-w "$(pbpaste)"`，存完驗長度與前綴）。**repo 只放範例**，真值放 wrangler secrets 或 GitHub secrets。

**2026-12-08 狀態**：Cloudflare 專用帳號（含 workers.dev 子網域）、Telegram bot、Resend 已開；`TELEGRAM_BOT_TOKEN`、`TELEGRAM_CHAT_ID`、`RESEND_API_KEY`、`VENDOR_ALERT_EMAIL` 已存 GitHub secrets（第 1、2、7–10 項）。第 3、4 項本次未確認，開工時先查 GitHub secrets 清單。第 5 項改為實作者產生，不再需要使用者動手。

| # | 設定 | 誰做 | 放哪 | 說明 |
|---|---|---|---|---|
| 1 | Cloudflare 專用帳號 | 使用者開 | — | 使用者 2026-11-21 裁決，不和其他站共用 |
| 2 | workers.dev 子網域名稱 | 使用者在帳號設定取名 | 決定三個 Worker 的網址 | 網址會寫進 `appsettings.json` 的 `OpsCenter:IngestUrl`、`OpsCenter:PublicUrl`（網域可以公開） |
| 3 | Cloudflare 帳號 ID | 使用者複製 | GitHub secret `CLOUDFLARE_ACCOUNT_ID` | 不進 repo |
| 4 | 部署用 API token | 使用者在 Cloudflare 建立（權限：Workers Scripts 編輯、D1 編輯；範圍只限這個帳號） | GitHub secret `CLOUDFLARE_API_TOKEN` | `ops-center.yml` 部署用 |
| 5 | 控制台 session 金鑰（登入碼與 session 雜湊用，§13.2） | 實作者以腳本產生 32 位元組亂數 | `fw-ops-console` 的 wrangler secret `CONSOLE_SESSION_KEY`（base64url；部署腳本從 GitHub secret 同名值寫入） | 不經使用者。原案的 Zero Trust、Access 與 `ACCESS_TEAM_DOMAIN`、`ACCESS_AUD` 不再需要（使用者 2026-12-08 裁決 O3-U10），不要建立。換這把金鑰＝全部 session 與未用的登入碼立即作廢 |
| 6 | D1 兩個資料庫 | 部署 workflow 以 API token 依名稱找、找不到就建（`ops_core` 在 o3a、`ops_anon` 在 o3b） | 資料庫 ID 不存 GitHub secret | 主控裁決（2026-12-08）：`ops-center.yml` 以 `wrangler d1 list --json` 依名稱找 ID，找不到就 `wrangler d1 create`，再產生 `wrangler.jsonc`；理由是免去人工轉存 ID |
| 7 | Telegram bot | 使用者找 BotFather 建立 | bot token → wrangler secret `TELEGRAM_BOT_TOKEN`（`fw-ops-ingest` 與 `fw-ops-console` 都要設）＋GitHub secret（看門狗用） | 也用於控制台登入碼（§13.2）；沒設時控制台一律拒絕登入 |
| 8 | 廠商的 Telegram 聊天 id | 使用者先對 bot 送 `/start`，實作者以 `getUpdates` 讀出 | wrangler secret `TELEGRAM_CHAT_ID`（`fw-ops-ingest` 與 `fw-ops-console` 都要設）＋GitHub secret | 只推到這個聊天；也用於控制台登入碼，登入碼只送這個聊天、不接受請求帶入的收件者（§13.2） |
| 9 | Resend 帳號 | 使用者開（帳號信箱＝廠商收告警的信箱） | — | 研發期不需網域 |
| 10 | Resend API key（只給「寄信」權限） | 使用者建立 | wrangler secret `RESEND_API_KEY`；收件信箱 → `VENDOR_ALERT_EMAIL`（`fw-ops-ingest` 與 `fw-ops-console` 都設：控制台的「推播測試」與佇列重送也會寄信；登入碼的 Email 備援仍只在部署設定 `CONSOLE_LOGIN_EMAIL_FALLBACK` 為 `on` 時才用，且只寄這個信箱，§13.2） | 權限名稱以 Resend 後台為準（⚠️ 未驗證有沒有「只寄信」的權限選項）；訂閱授權的啟用服務若要共用同一個 Resend 帳號寄信，另發一把 key，不與本項共用（訂閱授權設計 §21） |
| 11 | 密封金鑰、發版金鑰（控制台 session 金鑰見第 5 項） | 實作者以腳本產生 32 位元組亂數 | `KEY_SEALING_KEY`（`fw-ops-ingest` 與 `fw-ops-console` 的 wrangler secret，同值）＝GitHub secret `OPS_CENTER_KEY_SEALING_KEY`（部署腳本寫入；o3c 實作定）；`RELEASE_HMAC_KEY`（wrangler secret）＝GitHub secret `OPS_CENTER_RELEASE_KEY` | 不經使用者 |
| 12 | Demo 的部署標籤 | 使用者或實作者在 Demo 所在平台的後台加環境變數 | `OpsCenter__Label=demo` | 讓 Demo 的匿名回報不進統計 |
| 13 | （選填）自有網域 | 使用者 | 接到 Cloudflare 帳號 | 有了才能：寄信給雲端客戶（Resend 驗證網域）、在匿名端點前加 WAF 速率限制、控制台不用 workers.dev |
| 14 | （雲端客戶出現時）每個實例的推送金鑰 | 廠商在控制台產生 | 實例部署 secret `OpsCenter__PushKeyId`、`OpsCenter__PushKey` | |
| 15 | （雲端客戶出現時）每個實例的寄信設定 | 廠商在該實例的「寄信設定」頁填 | 主機 `smtp.resend.com`、埠 2587、STARTTLS、帳號 `resend`、密碼＝該實例專用的 Resend API key、寄件地址用驗證過的網域 | 解掉 T18（O3-T13），要第 13 項的網域 |

## 12. 產品端改動

### 12.1 部署設定與 HTTP client

| 設定 | 出廠 | 說明 |
|---|---|---|
| `OpsCenter:IngestUrl` | 空字串（帳號開好後寫入 `fw-ops-ingest` 的網址） | 雲端推送 |
| `OpsCenter:PublicUrl` | 空字串（同上，`fw-ops-public`） | 匿名回報與版本清單 |
| `OpsCenter:PushKeyId`、`OpsCenter:PushKey` | 無 | 只雲端版；secret |
| `OpsCenter:Label` | 無 | 只收 `demo`、`dev`、`test`；其他值啟動時記 Warning 並當作無 |

- 網址必須是 `https://`；Development 環境另允許 `http://localhost` 與 `http://127.0.0.1`（本機測維運中心的 `wrangler dev`）。不合規定的網址啟動時記 Warning、功能當作未設定。
- 具名 `HttpClient`（`IHttpClientFactory`，名稱 `opsCenter`）：逾時 15 秒、**不跟隨轉址**（避免被轉到別的主機而把內容送過去）、不帶 cookie、User-Agent 固定 `Formwright/{version}`。
- 介面 `IOpsCenterClient`（Application）；實作在 WebAPI（`Ops/OpsCenterHttpClient.cs`）。測試用替身回指定的狀態碼。

### 12.2 排程工作

| 工作代碼 | 間隔政策 | 只在 | 做什麼 |
|---|---|---|---|
| `ops.centerpush` | `ops.centerPushMinutes`（1，1–60） | 雲端版 | §5.5 |
| `ops.telemetry` | `ops.telemetryIntervalMinutes`（360，60–1440） | 地端版 | §7.3、§8.2 |

在另一個版別時工作照註冊（排程器表要有一列，避免換版別要補列），一輪直接回 `Skipped`。最近送出內容的清理掛在既有的 `ops.upkeep`。

### 12.3 資料表（migration `OpsCenterClient`，SQLite 與 PostgreSQL 各一支，在 o3b）

**`Dynamic_OpsCenterSentLog`**（新表）

| 欄位 | 型別 | 說明 |
|---|---|---|
| Id | long，自動編號主鍵 | |
| SentUtc | DateTime | 寫入原文的時間 |
| Kind | string(20) | `push`、`telemetry`、`updateCheck` |
| Endpoint | string(100) | 路徑（不含主機），例 `/v1/telemetry` |
| PayloadJson | text | 送出的原文，一字不改；`updateCheck` 沒有 body，存 null |
| ItemCount | int | 事件或回報件數 |
| HttpStatus | int，可空 | 沒有回應時 null |
| ResultCode | string(50) | `sending`、`accepted`、`unchanged`、`rateLimited`、`quotaExceeded`、`invalidPayload`、`unknownKey`、`keyRevoked`、`badSignature`、`clockSkew`、`networkError`、`timeout`、`serverError` |
| ResponseSummary | string(1000)，可空 | 版本查詢存「最新版號、安全修正」；其他存回應的代碼與 `Retry-After` |
| DurationMs | int，可空 | |

- 索引：`SentUtc`（清理與分頁）。保留 `ops.centerSentLogRetentionDays`（§12.4）。
- 版本查詢的結果代碼：200 且清單合格記 `accepted`（ResponseSummary 再分 `upToDate`、`dev`、`latest=… security=…`）；200 但清單不合格記 `invalidPayload`（o3b 實作定）。
- PayloadJson 長度：推送一份最多 64 KB（產品按位元組上限截斷，§5.2），PostgreSQL `text`、SQLite `TEXT` 都沒問題。

**`Dynamic_OpsIncident` 加一欄**

| 欄位 | 型別 | 說明 |
|---|---|---|
| Frames | string(700)，可空 | JSON 陣列，最多 3 個呼叫框，每個最多 200 字；只有 `server`、`client` 來源，由 `IncidentSignal.Frames` 帶入、事件新開時寫入（同指紋的框本來就相同，不再更新） |

既有事件沒有這一欄的值，匿名回報送 `frames: []`；新事件才有。

**`Dynamic_SystemSetting` 新鍵**（不改表）：`opsCenter.installationId`、`opsCenter.telemetryConsent`（`wizard`／通知時間）、`opsCenter.telemetryReportedThroughUtc`、`opsCenter.pushedThroughUtc`、`opsCenter.lastPushUtc`、`opsCenter.lastPushResult`、`opsCenter.latestRelease`（JSON）、`opsCenter.notifiedVersion`、`opsCenter.retryAfterUtc`。

SQLite 與 PostgreSQL 只有 EF 依 provider 產生的型別差異（同維運設計 §17.4 末段），兩支 migration 都不手改。

### 12.4 政策與版別過濾

`PolicyDefinition` 加一個欄位 `Edition`（`null`＝兩版都有、`OnPrem`、`Cloud`）：

- `GET system/policies` 只列目前版別適用的政策；`PUT system/policies/{code}` 對不適用的回 409 `policyNotApplicable`（不是 404：代碼存在、只是這一版用不到）。
- 讀政策的程式照讀（工作會先看版別），不另做例外。
- mcpO1 的 `ops.remoteDiagnosticsEnabled`、mcpO2 的 `ops.remoteActionsEnabled` 用同一個欄位（`Cloud`），這是這個機制的第二、第三個用處。

新增與調整（都在 `ops` 分類、只限全系統）：

| 代碼 | 說明 | 出廠 | 範圍 | 版別 |
|---|---|---|---|---|
| `ops.telemetryEnabled` | 匿名錯誤回報（維運設計 §11） | 是 | — | 地端 |
| `ops.updateCheckEnabled` | 新版本通知（維運設計 §11） | 是 | — | 地端 |
| `ops.telemetryIntervalMinutes` | 回報與新版本查詢的間隔（分鐘） | 360 | 60–1440 | 地端 |
| `ops.centerPushMinutes` | 推送事件到廠商維運中心的間隔（分鐘） | 1 | 1–60 | 雲端 |
| `ops.centerSentLogRetentionDays` | 「最近送出內容」保留天數（維運設計 §11 原名 `ops.telemetrySentLogRetentionDays`，雲端推送也記，所以改名；尚未實作，改名不影響既有資料） | 30 | 7–90 | 兩版 |

### 12.5 處理者標示

維運設計 §17.2.2 寫「O3 上線事件推送後，產品缺陷改成『已回報廠商』」。改成看實際送出的結果，不看版別字面：

- 雲端版：推送有設定、最近一次成功在 10 分鐘內（技術限制）→「已回報廠商」。已知限制（o3c r2，審查 S8）：看的是推送有沒有在運作，不逐件確認；被件數或位元組截斷、或格式不合沒送出的事件也標「已回報廠商」，手冊寫明這一點。
- 地端版：回報開著，而且這件事件的 `LastSeenUtc` 不晚於回報水位 → 「已匿名回報廠商；需要協助請附事件編號聯絡廠商」。
- 其他 → 照舊「產品問題：請附事件編號與錯誤代碼聯絡廠商」。

### 12.6 API（全部在 `/api/v3/dynamic`，只給系統管理員，`ISystemAdminRequest`）

| 方法 | 路徑 | 用途 |
|---|---|---|
| GET | `system/ops/center` | 狀態：版別、是否設定網址、推送狀態（雲端）、回報與同意狀態、安裝識別碼（地端且已產生）、最新版本、最近查詢 |
| GET | `system/ops/center/sent` | 最近送出內容清單（不含原文），Id 遞減 keyset，每頁 50 |
| GET | `system/ops/center/sent/{id}` | 一筆的原文與回應 |
| POST | `system/ops/center/check-update` | 立即查新版本（地端、開關開著；同一管理員 60 秒一次，否則 429 `opsCenterCheckTooSoon`；稽核 `opsCenter.checkUpdate`） |

開關走既有的 `PUT system/policies/{code}`（稽核 `policy.set` 照舊），不另開一支，避免同一個值有兩個寫入口（鐵則 2 單一來源）。

錯誤代碼與訊息鍵（四語）：`policyNotApplicable`、`opsCenterNotConfigured`（409，查新版本但沒設網址）、`opsCenterUpdateCheckDisabled`（409）、`opsCenterCheckTooSoon`（429）、`opsCenterNotApplicable`（409，雲端版呼叫查新版本）。

### 12.7 安裝精靈的「回報與更新」步驟

- 位置：「備份位置」之後、「完成」之前（D-03 的步驟 5 與 6 之間）。
- 內容：
  - 勾選框「傳送匿名錯誤回報給廠商（協助修正產品問題）」，預設勾。下方可展開「會送出哪些內容」：照 §7.2 白名單逐項列出、明寫不送訊息原文、資料、IP，並說「系統設定可以隨時關閉，也看得到每一份送出的原文」。
  - 勾選框「有新版本時通知我（只查詢版本清單，不送任何識別資料）」，預設勾。
- `SetupCompleteBody` 加 `TelemetryEnabled`、`UpdateCheckEnabled`（可空，沒給＝出廠值）；`SetupPayload` 加同名欄位，一般啟動在 migration 後套用成政策值並寫 `opsCenter.telemetryConsent`＝`wizard`。舊格式的 payload 檔（沒有這兩欄）照出廠值處理。
- 精靈畫面照產品四語（D-20）。

### 12.8 事件標題新增（四語）

`ops.title.centerPushRejected`（推送格式被維運中心拒收）、`ops.title.telemetryRejected`（匿名回報格式被拒收）：來源 `server`、類別產品缺陷、嚴重度警告；參數只有 HTTP 狀態與欄位路徑（契約裡的欄位名，不含值）。

## 13. 畫面

### 13.1 產品：監控頁「維運中心」分頁（`/system/ops?tab=center`）

放在「告警通道」之後。只有系統管理員看得到（監控頁本來就是）。內容依版別：

**地端版**

1. **匿名錯誤回報**卡：狀態（「開啟，每 6 小時檢查一次」「開啟，24 小時後開始送出」「關閉」「未設定廠商維運中心網址，不會送出」）、開關（寫政策；Demo 站照樣可切，見 §13.4）、安裝識別碼（有產生才顯示，附「複製」鈕；說明「要請廠商協助時可以提供這串碼」）、最近一次送出時間與結果、「會送出哪些內容」展開說明（與精靈同一段文字）。
2. **新版本通知**卡：開關、目前版本、最新版本（有新版時標「有新版本」，含安全修正標紅）、「看說明」連結、最近查詢時間與結果、「立即檢查」。
3. **最近送出內容**：清單（時間、種類、件數、結果）；點一列開詳細：原文 JSON（等寬字型、縮排、在框內捲動）、HTTP 狀態、結果、回應摘要。

**雲端版**

1. **事件推送**卡：狀態（「正常」「尚未推送」「維運中心暫時無法連線」「推送被拒：金鑰無效或已撤銷，請聯絡廠商」「推送被拒：本機時鐘差 N 秒」「推送格式被拒（產品問題）」「未設定，不會推送」；o3c 照 §5.5 的回應表補齊）、推送間隔、最近成功與最近失敗、金鑰編號（不顯示金鑰）、說明「雲端版由廠商維運，推送只含事件代碼、類別、次數與版本，不含業務資料與錯誤原文」。沒有開關（O3-U4）。
2. **最近送出內容**：同地端版（只有快照有變的推送與失敗）。
3. **廠商遠端維運（唯讀）**卡（O4-U3，[O4 設計](2026-12-05-o4-l1-diagnosis-bk2-design.md) §13.2）：狀態、服務權杖末四碼與到期日、最近呼叫與近 7 天次數、連到稽核；開關仍在政策頁。
4. **廠商遠端處置**卡（O6，[O6 設計](2026-12-05-o6-l2-auto-remediation-design.md) §10.1）：近期 L2 處置結果、連到稽核；開關 `ops.remoteActionsEnabled` 仍在政策頁。

**總覽**的「版本與版別」卡多一行新版本提示（§8.3）。事件詳細的「處理者」照 §12.5。

**四種寬度**（390、820、1366、1920，不得橫向捲動；比照監控頁既有分頁）：

| 寬度 | 版型 |
|---|---|
| 390（手機） | 卡片一欄；安裝識別碼斷行顯示、「複製」鈕在下一行；最近送出內容用 `q-table` 的 `grid` 模式變卡片；詳細是全螢幕對話框，JSON 區塊自己橫捲（內容捲，不是整頁捲） |
| 820（平板） | 卡片兩欄；清單隱藏「件數」欄；詳細用右側抽屜 |
| 1366（筆電） | 卡片兩欄；清單全欄位 |
| 1920（桌機） | 卡片三欄（地端版兩張卡加一張「說明」）；詳細抽屜與清單並排 |

淺色、深色主題都要看過（JSON 區塊用既有等寬樣式的主題色）。可捲動容器裡的 `column` 加 `no-wrap`（frontend 規則）。文案全部四語、走 i18n 鍵；前端不留任何間隔或上限的常數（從 API 取）。

### 13.2 廠商控制台（`fw-ops-console`）

只給廠商（使用者本人）用：

- **登入**：Telegram 一次性登入碼換 session（使用者 2026-12-08 裁決 O3-U10，不用 Zero Trust、不綁信用卡）；登入碼只送到固定的廠商聊天，設定不全時一律拒絕登入。細節在 §13.2.1–§13.2.8。
- **語言**：只做繁中（O3-T14：廠商內部工具，使用者只有一人；產品的四語規則管的是客戶看到的畫面）。
- **技術**：Vue 3＋Vite 打包成靜態資源，由 Worker 的 static assets 提供（靜態資源請求免費不限量）；API 在同一個 Worker 的 `/api/*`。主題跟隨系統的淺色／深色。
- **寫入都記控制台稽核**（`console_audit`：行為者、session 前綴、動作、目標、摘要；欄位見 §13.2.7）。登入、登出與登入失敗也記。版本清單在 `ops_anon`、稽核在 `ops_core`，兩個 D1 不能同一個交易：版本異動與一列待送稽核（`ops_anon.audit_pending`）在同一個 batch 寫，請求結束前與每分鐘 cron 搬進 `console_audit`。每筆待送在建立時產生 UUID（`event_id`，不會重用），core 以 `event_id` 的唯一索引去重、刪待送也只比對它，重試與並行補送都不會重複或誤刪（`console_audit.event_id` 由 `core/0002` 加；直接寫進 core 的稽核沒有這個值）〔o3b 修正輪補（審查 M8，r2 改識別碼）〕。

分頁（依子段逐步長出來）：

| 分頁 | 內容 | 子段 |
|---|---|---|
| 總覽 | 探測目標上／下數、雲端實例推送狀態、未結事件（依嚴重度）、匿名新指紋（24 小時）、通道狀態（Telegram、Email 最近成功與失敗）、今日 D1 寫入估計、「探測排程已滿」等警示 | o3a 起 |
| 探測 | 目標清單（名稱、網址、間隔、狀態、持續多久、24 小時可用率、最近延遲）；新增、停用、刪除；詳細看 7 天樣本與 90 天每日彙總 | o3a |
| 設定 | 廠商設定（§16.3 的登記表：每項顯示出廠值與範圍，留空＝出廠）；「推播測試」Telegram 與 Email 各一鈕；「登入中的 session」清單（session 前綴、建立時間、最後使用、是不是目前這個）與「全部登出」；Telegram 推播規則的「每日心跳」旁註明關掉後少了看門狗的第二道確認 | o3a |
| 匿名回報 | 指紋清單（例外型別、標題、路由樣板、受影響安裝數、總次數、首末版本、首末時間），可依版本、來源、標籤篩選；詳細看呼叫框與各版本分布 | o3b |
| 版本 | 版本清單；補登、改安全修正標記、撤回 | o3b |
| 實例 | 雲端實例（名稱、版本、最後推送、推送狀態、探測狀態、未結事件數、靜音）；詳細看金鑰（新增、輪替、撤銷、最後使用） | o3c |
| 事件 | 各實例事件，篩選實例、類別、嚴重度、狀態；詳細看歷程；「確認」停止維運中心的重複提醒 | o3c |

**四種寬度**（廠商控制台照產品同一條規則走查）：

| 寬度 | 版型 |
|---|---|
| 390 | 分頁列可左右滑；清單改卡片；詳細全螢幕；呼叫框與 JSON 區塊自己橫捲 |
| 820 | 總覽卡片兩欄；清單隱藏次要欄（首次時間、版本分布）；詳細右側抽屜 |
| 1366 | 總覽卡片三欄；清單全欄位 |
| 1920 | 總覽卡片一列六張；清單與詳細並排 |

#### 13.2.1 登入流程（o3a）

控制台的靜態資源（登入頁與前端程式）不需登入就能載入：程式碼本來就在公開 repo，裡面沒有任何資料。**所有資料都在 `/api/*`**，除了下列四支登入端點以外，一律要有效的 session，否則 401。

| 方法 | 路徑 | 要 session | 用途 |
|---|---|---|---|
| POST | `/api/login/code` | 否 | 產生並送出登入碼；body 一律忽略 |
| POST | `/api/login/verify` | 否（要登入挑戰 cookie） | body `{ "code": "…" }`，驗證成功發 session |
| POST | `/api/logout` | 是 | 作廢目前這個 session |
| POST | `/api/logout-all` | 是 | 作廢全部 session（含目前這個） |
| GET | `/api/sessions` | 是 | 登入中的 session 清單（只回前綴與時間） |

流程：

1. 廠商打開控制台，前端打任一支 `/api/*` 拿到 401，顯示登入頁：一個「送登入碼」按鈕，沒有任何輸入框（不收帳號、Email、聊天 id）。
2. 按下 → `POST /api/login/code`。Worker 依序：
   1. 檢查設定（§13.2.6），不全回 503 `loginNotConfigured`。
   2. 檢查 CSRF 標頭（§13.2.5），沒有回 403 `csrf`。
   3. 檢查發碼頻率（§13.2.3），太快回 429 `codeTooSoon`、超過每小時上限回 429 `codeHourlyLimit`，都帶 `Retry-After`。
   4. 產生登入挑戰權杖（32 位元組亂數）與登入碼（§13.2.2），在同一個 `db.batch()`：把之前所有還是 `pending` 的登入碼改成 `superseded`（同一時間只有一組碼有效），新增一列 `console_login`（只存雜湊，§13.2.2），寫稽核 `login.codeRequested`。
   5. 呼叫 Telegram `sendMessage`，`chat_id` **只取 wrangler secret `TELEGRAM_CHAT_ID`**；請求帶的任何欄位都不會成為收件者。訊息不靜音：「🔐 控制台登入碼 `ABCD-EFGH`，5 分鐘內有效、只能用一次。不是你按的就不要輸入：有人打開了登入頁。」（有效分鐘數照設定）
   6. 送出成功 → 回 202 `{ sent: "telegram", expiresUtc }`，並設登入挑戰 cookie `__Host-fw_login`（值是挑戰權杖；屬性同 §13.2.4，`Max-Age`＝登入碼有效秒數）。**回應、log、稽核都不含登入碼。**
   7. 送不出去 → §13.2.6。
3. 廠商在手機看到碼，輸入 → `POST /api/login/verify`。Worker 依序：
   1. 設定與 CSRF 同上。
   2. 輸入正規化：去掉空白與連字號、轉大寫；不是 8 個登入碼字元回 400 `codeFormat`（不扣次數、不寫 D1）。
   3. 沒有挑戰 cookie、找不到對應列、狀態不是 `pending`、已過期（`created_utc`＋`console.loginCodeTtlMinutes`）→ 401 `codeInvalid`。
   4. **先扣次數再比對**：`UPDATE console_login SET attempts = attempts + 1 WHERE challenge_hash = ? AND state = 'pending' AND attempts < ?`（上限是 `console.loginCodeMaxAttempts`）；影響列數 0 表示次數已用完或已被別的請求用掉，回 401 `codeInvalid`。這樣並行送多個猜測也不會超過上限。
   5. 以常數時間比對 HMAC（§13.2.2）。不符 → 401 `codeInvalid`，寫稽核 `login.failed`；這次正好用掉最後一次時，把狀態改 `voided`、寫稽核 `login.codeVoided`、推播（§13.2.8）。
   6. 相符 → `UPDATE … SET state = 'used' WHERE challenge_hash = ? AND state = 'pending'`，影響列數必須是 1（擋並行重放），否則 401 `codeInvalid`。接著一個 `db.batch()`：新增 `console_session`、超過 `console.maxSessions` 時刪掉最後使用時間最舊的、寫稽核 `login.success`。
   7. 回 204，設 session cookie `__Host-fw_console`、清掉 `__Host-fw_login`；推一則靜音 Telegram「控制台已登入（session `1a2b3c4d`）」。
4. 錯誤回應只有代碼，畫面一律顯示「登入碼錯誤或已失效，請重新取得」（不區分錯碼、過期、用過，避免透露狀態）；稽核記真正原因（`wrong`、`expired`、`used`、`superseded`、`voided`、`noChallenge`）。

#### 13.2.2 登入碼

- **格式**：8 個字元，字元集是 Crockford Base32 的 32 個符號（`0-9`、`A-Z` 去掉 `I`、`L`、`O`、`U`），顯示成 `XXXX-XXXX`。輸入不分大小寫、忽略空白與連字號。強度 40 位元。
- **產生**：`crypto.getRandomValues` 取 8 個位元組，每個取低 5 位元對應字元集（32 剛好整除 256，沒有取餘偏差）。不得用 `Math.random`。
- **只存雜湊**：D1 不存明文碼，也不存挑戰權杖。
  - `challenge_hash` ＝ hex(HMAC-SHA256(`CONSOLE_SESSION_KEY`, `"fw-console-challenge\n"` ＋ 挑戰權杖))
  - `code_mac` ＝ hex(HMAC-SHA256(`CONSOLE_SESSION_KEY`, `"fw-console-code\n"` ＋ `challenge_hash` ＋ `"\n"` ＋ 正規化後的碼))
  - 用 HMAC 而不是單純 SHA-256：碼只有 40 位元，拿到 D1 匯出檔就能窮舉純雜湊；沒有金鑰就算不出來。前綴字串讓同一把金鑰的三種用途（挑戰、碼、session）互不相通。
  - 碼綁在挑戰上：攻擊者自己按「送登入碼」，碼只會送到廠商的 Telegram，他手上的挑戰對應的碼他看不到；他也拿不到廠商瀏覽器裡的挑戰 cookie。
- **單次使用**：成功一次就 `used`；新發一組碼時舊的 `superseded`。
- **有效期**：`console.loginCodeTtlMinutes`（出廠 5 分鐘）。過期的列不即時改狀態（省寫入），驗證時以時間判斷，每日 cron 清掉 24 小時前的列。

`console_login`（`ops_core`，o3a 的 `core/0001`）：

| 欄位 | 型別 | 說明 |
|---|---|---|
| `challenge_hash` | TEXT 主鍵 | 見上 |
| `code_mac` | TEXT | 見上 |
| `created_utc` | TEXT | 有索引（發碼頻率、每小時上限、清理都用它） |
| `attempts` | INTEGER | 已比對次數 |
| `state` | TEXT | `pending`、`used`、`voided`、`superseded`、`sendFailed` |
| `channel` | TEXT，可空 | `telegram`、`email`；送不出去時 null |

#### 13.2.3 防暴力

| 防線 | 設定（§16.3） | 出廠 | 到了怎樣 |
|---|---|---|---|
| 每組碼的比對次數 | `console.loginCodeMaxAttempts` | 5 | 該組碼作廢（`voided`），稽核＋一般推播 |
| 兩次發碼的最短間隔（全域，不分來源） | `console.loginCodeMinIntervalSeconds` | 60 秒 | 429 `codeTooSoon`，不寫 D1 |
| 每小時發碼上限（全域，近 60 分鐘的 `console_login` 列數，含送不出去的） | `console.loginCodesPerHour` | 5 | 429 `codeHourlyLimit`，`Retry-After` 到最早那一列滿 60 分鐘；第一次撞到時稽核＋一般推播（同一小時只推一次） |

- 全域計數，不依 IP：控制台只有一位使用者；依 IP 計數擋不住換 IP 的攻擊，還要存 IP。
- 間隔與每小時上限用條件寫入（`INSERT … SELECT … WHERE NOT EXISTS (近間隔內的列) AND (近一小時列數) < 上限`），影響列數 0 就回 429，避免並行請求繞過。
- 強度估算：出廠每小時最多 5 組碼 × 5 次＝25 次猜測，每次猜中機率 1／2⁴⁰，持續一年約 2×10⁻⁷；設定拉到上限（20 組 × 10 次）也約 1.6×10⁻⁶。而且每作廢一組碼廠商手機就響一次，攻擊不可能安靜進行。
- **代價**：任何人都能打登入端點把每小時上限用完，讓廠商最多一小時拿不到碼（O3-U13）；廠商手機會收到「達每小時上限」的推播，知道有人在打。已登入的 session 不受影響。

#### 13.2.4 session

- **權杖**：32 位元組亂數（`crypto.getRandomValues`），base64url 放 cookie。D1 只存 `id_hash` ＝ hex(HMAC-SHA256(`CONSOLE_SESSION_KEY`, `"fw-console-session\n"` ＋ 權杖))，以它查列；拿到 D1 匯出檔不能冒用 session。
- **cookie**：`__Host-fw_console=<權杖>; HttpOnly; Secure; SameSite=Strict; Path=/; Max-Age=<console.sessionMaxHours 換成秒>`。`__Host-` 前綴讓瀏覽器拒收帶 `Domain` 或不是 `Path=/`、不是 `Secure` 的同名 cookie，同子網域下的其他 Worker 蓋不掉它。不設 `Domain`。
- **有效期**：絕對效期 `console.sessionMaxHours`（出廠 24 小時，從登入算）、閒置逾時 `console.sessionIdleMinutes`（出廠 120 分鐘，從最後一次 API 請求算）；兩者先到者為準。逾時回 401 `sessionExpired` 並清 cookie，前端回登入頁。
- **以伺服器為準**：D1 只存 `created_utc` 與 `last_seen_utc`，每次請求用**目前的**設定值算是否逾時；cookie 的 `Max-Age` 只是讓瀏覽器自己丟掉，不算數。所以把設定改短，既有 session 在下一次請求就照新值判斷；**改設定本身不強制重新登入**。
- **最後使用時間**：距上次寫入超過 5 分鐘（技術限制）才更新 `last_seen_utc`，省寫入；閒置判斷因此最多寬 5 分鐘。
- **同時登入數**：`console.maxSessions`（出廠 5）；登入時超過就刪最後使用時間最舊的。
- **登出**：`/api/logout` 刪掉這一列並清 cookie；`/api/logout-all` 刪掉全部列（稽核 `logout.all`，記刪了幾個）。畫面只在收到 204（已撤銷）或 401（session 本來就失效）時切回登入頁；其他失敗（500、網路中斷）顯示「登出未完成」並可重試，不把仍有效的 session 顯示成已登出〔o3a 修正輪補（審查 M3）〕。
- **緊急全部作廢**：換掉 wrangler secret `CONSOLE_SESSION_KEY` 並重新部署，所有 session 與未用的登入碼都對不上雜湊，立即失效（不必等 D1 清理）。
- **不另做敏感操作的二次驗證**（O3-T27）：產生推送金鑰、撤銷、改設定都只要有效 session。理由：只有一位使用者，閒置逾時已限制被冒用的時間窗；O5 的自動合併開關若要另加，在 O5 另議。

`console_session`（`ops_core`，`WITHOUT ROWID`）：`id_hash` TEXT 主鍵、`created_utc`、`last_seen_utc`。不存 IP、User-Agent。每日 cron 刪掉已超過絕對效期或閒置逾時的列。

#### 13.2.5 CSRF

**做法：SameSite=Strict＋自訂標頭（O3-T25）**。

- 所有非 GET／HEAD 的 `/api/*`（含四支登入端點）必須帶 `X-FW-Console: 1`，否則 403 `csrf`。跨來源的網頁要帶自訂標頭就得先過 CORS 預檢，控制台 Worker 不回任何 CORS 標頭，預檢一律失敗。
- 請求有 `Origin` 標頭時必須等於控制台自己的 origin，否則 403 `csrf`。
- GET 一律不改業務資料（只有 session 的最後使用時間）。
- 不用 CSRF token：自訂標頭加 SameSite 已足夠，少一份要存、要輪替的狀態。
- 為什麼不只靠 SameSite：三個 Worker 在同一個 workers.dev 子網域下，彼此可能算同站（取決於 workers.dev 在公共後綴清單的登記方式，⚠️ 未驗證，§21），SameSite 對同站請求不擋；自訂標頭與 `Origin` 檢查不受影響。

#### 13.2.6 fail closed 與送碼失敗

- **設定不全一律拒絕登入**：`TELEGRAM_BOT_TOKEN`、`TELEGRAM_CHAT_ID` 任一為空，或 `CONSOLE_SESSION_KEY` 解不出至少 32 位元組 → 四支登入端點回 503 `loginNotConfigured`，其他 `/api/*` 一律 401（既有 cookie 也一樣，因為算不出雜湊）。不提供任何不需登入的管理路徑、不退回「沒設定就放行」。
- 讀廠商設定失敗（D1 錯誤）時登入端點回 503，不用出廠值硬跑（缺席不等於通過）。
- **Telegram 送不出去**（非 2xx、逾時 10 秒，技術限制）：
  - 部署設定 `CONSOLE_LOGIN_EMAIL_FALLBACK` 不是 `on`（出廠）→ 該列改 `sendFailed`、稽核 `login.codeSendFailed`，回 502 `codeNotSent`，畫面顯示「登入碼送不出去，請稍後再試」。不顯示碼、不換別的登入方式。
  - `CONSOLE_LOGIN_EMAIL_FALLBACK`＝`on` 且 `RESEND_API_KEY`、`VENDOR_ALERT_EMAIL` 都有值 → 以 Resend 寄同一組碼，收件者**只取 wrangler secret `VENDOR_ALERT_EMAIL`**；成功時 `channel`＝`email`、回 202 `{ sent: "email" }`；Resend 也失敗才回 502。`on` 但缺 Resend 設定時視同關閉，控制台總覽顯示「Email 備援已開但未設定」。
  - 備援開關放在 wrangler 部署設定、不放 D1 的廠商設定：Telegram 壞掉時進不了控制台，改不了 D1 設定；要開就改設定後由 `ops-center.yml` 重新部署。出廠關閉的理由見 O3-U12。
- 發碼請求被計入每小時上限，送不出去也算（否則 Telegram 故障時可以無限觸發）。

#### 13.2.7 控制台稽核的行為者

`console_audit` 欄位：`created_utc`、`actor`、`session_ref`、`action`、`target`、`summary`。

- `actor`：登入後的動作固定 `vendor`（控制台只有一位使用者，沒有 Email 可記）；登入前的事件（要碼、錯碼、作廢、達上限）記 `anonymous`。
- `session_ref`：session `id_hash` 的前 8 個十六進位字元；登入前的事件記挑戰 `challenge_hash` 的前 8 碼（沒有挑戰時為空）。前綴只用來對照同一個 session 做了哪些事，不能拿來登入。
- 別的段要記「是誰按的」的欄位（O5 `alert_type.auto_merge_changed_by`、O6 `remediation_run.approved_by` 等）一律存 `vendor:<session_ref>`。
- 登入相關動作代碼：`login.codeRequested`、`login.codeSendFailed`、`login.failed`（摘要記原因）、`login.codeVoided`、`login.rateLimited`、`login.success`、`logout`、`logout.all`。

#### 13.2.8 登入的推播

照 §6.5 的通道（Telegram 主、Email 備）。這幾則是安全通知，不受 `notify.telegramRules` 開關影響（列進 §17）：

| 事件 | Telegram | Email |
|---|---|---|
| 登入碼本身 | ✓（一般；只送固定聊天） | 只在 `CONSOLE_LOGIN_EMAIL_FALLBACK`＝`on` 且 Telegram 失敗時寄 |
| 一組碼錯誤次數用完作廢 | ✓（一般） | — |
| 撞到每小時發碼上限（同一小時一次） | ✓（一般） | — |
| 登入成功 | ✓（靜音，附 session 前綴） | — |

選一般或靜音的依據沿用 §6.5：要廠商注意的（可能有人在攻擊）用一般；只是留紀錄的（自己剛登入）用靜音，被盜用時廠商回頭翻得到。

### 13.3 推播訊息的樣子（Telegram，範例）

```
🔴 [Demo] 探測失敗
錯誤：http503　時間：2026-12-05 10:15（台北）
https://<控制台>/probes/demo
```

```
🟠 [c-001] 產品缺陷（新）
伺服器錯誤：InvalidOperationException（api/v3/dynamic/modules/{moduleKey}/records）
次數 3　版本 1.2.0
https://<控制台>/incidents/c-001/1a2b3c4d5e6f7a8b
```

### 13.4 Demo 種子：成功路徑與失敗分支

Demo 站是地端版（`Ops:Edition` 沒設＝`OnPrem`），加 `OpsCenter__Label=demo`：

- **成功路徑**：Demo 真的會送匿名回報與查新版本（標籤 `demo`，維運中心不計入統計、不推播）。訪客在「維運中心」分頁看得到真的送出原文。
- **種子**（建置 Demo 資料時寫入，標示為示範）：「最近送出內容」兩筆歷史：一筆 `accepted`、一筆 `rateLimited`（含 `Retry-After`），讓失敗分支一進去就看得到。種子同時寫 `opsCenter.telemetryConsent`＝`demo`（Demo 不走精靈，不寫的話每次重建都要等 24 小時才送；O3-U14）。只在 `Demo:LoginEnabled` 開著、且部署標籤 `OpsCenter:Label` 是 `demo` 時寫：設計者也能在客戶安裝觸發「產生示範資料」，那時不能替客戶跳過等待期（o3b 實作定；部署標籤條件是修正輪補，本機 `scripts/unattended/local-demo.sh` 也帶這兩個設定，和 `Dockerfile.demo` 一致）。
- **關閉分支**：訪客可以把開關關掉，下一輪就不送；Demo 每天重建時回到開啟。
- **未設定分支**：維運中心網址還沒寫進 `appsettings.json` 之前，Demo 顯示「未設定廠商維運中心網址」，這也是可示範的狀態。
- 新版本：Demo 映像的版本是排程建置注入的版號；有新版時照實顯示。不另種假的「新版本」（會和真的混在一起）。
- 雲端推送在 Demo 無可示範（Demo 不是雲端版）；由本機驗收（O3-AC10 起）。
- 精靈：Demo 不走精靈（installer「Demo：無可示範」），步驟以安裝版 e2e 驗。

### 13.5 手冊與官網

- 手冊 §23 加「23.7 維運中心（匿名回報、新版本、事件推送）」（原定 23.6，s2ha 的「資料自動更新」先用掉）：兩版的畫面、送出內容、怎麼關、怎麼看原文、安裝識別碼的用途；§23.1 總覽卡的新版本提示；安裝章節加精靈的新步驟。
- `docs/deploy.md`：`OpsCenter:*` 四個設定、雲端版的寄信設定（Resend SMTP 2587）、維運中心的部署與看門狗。
- 官網：上線後「地端安裝版」段加一句「有新版本時系統會通知管理員；可選擇傳送匿名錯誤回報」，隱私段落寫出送出的欄位與可關閉；照「官網只寫已上線的事」在 o3b 上線同一段改。改 `site/**` 要驗四種寬度與兩種主題。

## 14. 隱私與安全

| 資料 | 送到哪 | 有什麼 | 沒有什麼 | 存多久 |
|---|---|---|---|---|
| 雲端推送 | `ops_core` | 事件代碼、類別、嚴重度、狀態、標題代碼與白名單參數、moduleKey、ruleKind、ruleId、路由樣板、次數、時間、版本、request id、健康檢查代碼與狀態 | 錯誤原文、正規化訊息、stack、使用者、記錄值、IP | 已結案 90 天 |
| 匿名回報 | `ops_anon` | §7.2 白名單 | 訊息、moduleKey、ruleId、IP、使用者、request id | 最後出現起 90 天 |
| 版本查詢 | 不存 | 無（不帶參數） | 一切 | — |
| 推播內容 | Telegram、Resend | 實例名稱、類別、標題、次數、版本、連結 | 同雲端推送的「沒有」 | 依服務商 |

- **來源 IP**：公開端點只拿來當限流鍵，不寫 D1、不寫 log；`fw-ops-public` 關掉 Workers Logs（`observability.enabled: false`）。Cloudflare 平台本身是否另外保留請求中繼資料 ⚠️ 未驗證，隱私說明不寫「Cloudflare 不留 IP」，只寫「Formwright 維運中心不儲存 IP」。
- **安裝識別碼**是假名化的識別碼，不是匿名。外銷到同意要求更嚴的地區時，精靈說明要請法務看（維運設計 §15 第 9 條照舊）。
- **和授權的安裝識別碼分開**（[訂閱授權設計](2026-12-05-subscription-license-design.md) §4、§10，2026-12-05）：匿名回報的識別碼（`opsCenter.installationId`）與授權用的安裝識別碼是兩個不同的值、分開產生與存放，兩邊的請求都不攜帶對方的值，避免匿名回報被對回客戶名。畫面與手冊用語建議把本設計的這一個稱「匿名識別碼」，保留「安裝識別碼」給授權頁，免得客戶混淆（屬畫面文案，實作 o3b 時照此命名；本文件其他處沿用「安裝識別碼」是指這個匿名識別碼）。
- **控制台**（使用者 2026-12-08 裁決 O3-U10 改用 Telegram 一次性登入碼，§13.2）：登入碼只送固定的廠商聊天、只存 HMAC、單次使用、出廠 5 分鐘有效、每組 5 次；session 存 D1 雜湊、`__Host-` cookie（HttpOnly、Secure、SameSite=Strict）、閒置與絕對逾時；寫入 API 要自訂標頭；設定不全一律拒絕。控制台沒有任何能連回產品的功能（O4 之前）。
  - **和原案 Cloudflare Access 相比少了什麼，以及對策**：
    1. **少一道 Cloudflare 邊緣驗證**：Access 在請求進 Worker 之前就擋掉未登入者；現在登入端點與靜態資源對網路公開，任何人都能打登入端點、吃請求數、觸發送碼。對策：全域發碼間隔與每小時上限、每組碼次數上限、作廢與撞上限都推播廠商（§13.2.3）；控制台頁面不含資料，`/api/*` 全部要 session。剩下的風險是有人故意用完每小時上限讓廠商一小時登不進來（O3-U13）。
    2. **只剩一個因素：Telegram 帳號**。Telegram 帳號被盜、或手機沒上鎖被人看到通知，就能登入；Access 原案還能套 Email 一次性碼或外部 IdP 的多因素。對策：Telegram 開兩步驟驗證（使用者自行設定，⚠️ 未驗證目前是否已開）；每次登入成功推一則靜音通知附 session 前綴，被冒用時看得到；「全部登出」與換 `CONSOLE_SESSION_KEY` 可立即踢掉所有 session；閒置 2 小時、絕對 24 小時逾時限制被偷 cookie 的使用時間。Email 備援出廠關閉，避免多一個入口（O3-U12）。
    3. **session、CSRF、登入碼都是自己寫的程式**，實作錯了沒有 Access 那一道兜底。對策：§24 的登入驗收案例（O3-AC09、AC39–AC47）全部是 `[oc]` 自動測試；安全底線列進 §17 不可設定。
    4. **少了 Access 的身分與登入紀錄**：稽核記不到 Email，只能記 `vendor`＋session 前綴（§13.2.7）。控制台只有一位使用者，影響是「看不出是哪台裝置」，不是「看不出是誰」。
    5. Bot token 外洩：拿到 token 的人可以冒用 bot 發訊息，但讀不到 bot 已送出的訊息（Bot API 沒有讀取歷史訊息的方法，⚠️ 外部事實待查證），所以拿不到登入碼；換 token 照 §11 第 7 項。
- **探測網址只收公開主機**（o3a 修正輪，審查 S1）：控制台新增或修改目標時拒收 `localhost`（含 `*.localhost`）、loopback、私有網段、link-local（含雲端 metadata 位址 169.254.169.254）、CGNAT、多播與保留位址，IPv4 與 IPv6 字面值都擋，十進位、十六進位等寫法經 URL 正規化後一樣擋，IPv6 內嵌的 IPv4（`::ffff:a.b.c.d`、NAT64）照 IPv4 判斷。⚠️ 已知限制：只檢查網址字面值；網域名稱經 DNS 解析到內網位址的情況，Workers 的 `fetch` 拿不到解析結果、擋不到（§20）。審查只確認「API 接受內網網址」，未證實 Workers 能藉此連到內網。
- **金鑰**：推送金鑰密封存 D1、產品端只在部署 secret；發版金鑰只在 wrangler secret 與 GitHub secret。
- **輸入不可信**：推送與匿名回報的字串都可能是攻擊者塞的（公開端點、或某實例被入侵）。控制台一律以文字顯示（Vue 的文字插值，不用 `v-html`）；推播組字只用代碼查表與數字，標題參數裡的字串先過白名單格式（`^[A-Za-z0-9_.:{}/<>@-]{1,200}$`），不合格顯示成「（略）」。這也是 O4 把事件交給 agent 時「資料不是指令」的前提。

## 15. 兩版差異與開關組合

| 項目 | 雲端版 | 地端版 |
|---|---|---|
| 事件送維運中心 | 推送快照（§5），客戶不能關 | 只有選擇加入的匿名產品缺陷特徵（§7） |
| 外部探測 | 維運中心依目標間隔探測（正式每分鐘，研發期 Demo 間隔可設定、出廠 60 分鐘） | 無（客戶可自備） |
| 告警 | 廠商：Telegram＋Email（維運中心）；客戶：實例自己的寄信設定（Resend SMTP 2587）＋站內 | 客戶 SMTP＋站內 |
| 新版本通知 | 不需要（廠商部署） | 有（§8） |
| 政策頁 | 顯示 `ops.centerPushMinutes` | 顯示回報、新版本與間隔三項 |
| 「維運中心」分頁 | 推送狀態與送出內容 | 開關、識別碼、新版本、送出內容 |

各開關組合下誰負責（docs 規則要求）：

| 組合 | 產品缺陷誰知道 | 主機掛掉誰知道 | 新版本誰知道 |
|---|---|---|---|
| 雲端版、推送正常 | 廠商（Telegram）＋客戶監控頁 | 廠商（探測） | 廠商 |
| 雲端版、推送金鑰被撤銷或設錯 | 客戶監控頁；廠商收到「推送中斷」 | 廠商（探測照常） | 廠商 |
| 雲端版、維運中心掛掉 | 客戶監控頁；廠商收到 GitHub 看門狗推播 | 只有看門狗告訴廠商「維運中心沒回應」，探測停 | 廠商 |
| 地端版、回報開、新版本開 | 廠商（匿名特徵）＋客戶 | 客戶 IT | 客戶系統管理員（站內＋總覽） |
| 地端版、回報關、新版本開 | 只有客戶；要回報得附事件編號聯絡廠商 | 客戶 IT | 客戶系統管理員 |
| 地端版、兩項都關 | 只有客戶 | 客戶 IT | 客戶自己看 GitHub Releases |
| 地端版、沒設維運中心網址 | 同「兩項都關」，分頁明寫原因 | 客戶 IT | 同上 |
| 地端版、精靈沒問過（升級上來） | 通知管理員 24 小時後才開始送 | 客戶 IT | 客戶系統管理員 |
| 任一版、沒開任何應用程式（空系統） | 照常：推送與回報只讀維運資料，不依賴任何應用程式 | 照常 | 照常 |
| 任一版、Demo 站 | 匿名回報帶 `demo` 標籤，不計入統計、不推播 | 廠商（探測 Demo） | 照實顯示 |

## 16. 代為決定的事

### 16.1 使用者行為類（每題裁決狀態見「裁決」欄）

| # | 裁決 | 決定（照推薦） | 具體例子 | 推薦理由 | 選錯的代價 |
|---|---|---|---|---|---|
| O3-U1 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 精靈的「回報與更新」步驟放兩個勾選框（匿名回報、新版本通知），都預設勾，可展開看送出內容 | 客戶裝好打開精靈，在「備份位置」之後看到這一步，取消第一個、保留第二個，裝完後只會查新版本 | 使用者裁決「安裝時詢問、預設勾選、可取消」只講回報；新版本通知是另一個開關（U6），一起問最省一步，客戶也看得到兩件事的差別 | 若只要問回報：拿掉第二個勾選框，新版本通知照出廠開，改一個畫面 |
| O3-U2 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 沒經過精靈的地端安裝（升級上來、不走精靈的 Docker）照出廠「開」，但先站內通知系統管理員，24 小時後才送第一份 | 某客戶從 1.0 升到含 O3 的 1.1：管理員隔天早上看到通知「本系統會送出匿名錯誤回報，24 小時後開始」，若不想送就去關 | 裁決是「安裝時詢問」，升級的客戶沒被問過；直接開等於沒告知，直接關則升級客戶幾乎都不會回報。通知加等待期是兩者之間最接近「被告知且可取消」的做法 | 改成「沒問過就不送、要管理員自己打開」：拿掉等待期、出廠值依同意狀態決定，一小段程式；代價是升級客戶的回報幾乎為零 |
| O3-U3 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 新版本：監控總覽提示＋每個新版本一則站內通知給系統管理員；不寄信 | 1.3.0（含安全修正）發布後，地端客戶的管理員在 6 小時內收到一則鈴鐺通知，總覽卡標紅「含安全修正」 | 新版本不是事件，寄信會和真的告警混在一起；鈴鐺一次加總覽常駐，夠被看到又不吵 | 要寄信：加一種信件範本、走帳號信佇列，半天；不要站內通知：拿掉一個種類 |
| O3-U4 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 雲端客戶不能關掉事件推送，但看得到每一份送出的原文 | 雲端客戶的管理員在「維運中心」分頁看到「事件推送：正常」，點開最近一筆看到 JSON 只有代碼與次數，找不到關閉的開關 | 推送是廠商代管服務本身的監控；內容只有代碼，C2 已定；能關等於讓廠商在不知情下失去監控 | 要讓客戶能關：加一個雲端版政策，關掉時推送停、廠商收到「推送中斷」；約半天，合約要寫明後果 |
| O3-U5 | **使用者裁決（2026-12-06）**；外部事實已查證 2026-12-05；目前實際對外的 Demo 網址是專案內部事實，非外部查證 | 探測「目前實際對外的 Demo」（網址存維運中心設定 D1，不寫死是 Render 還是 Azure）；探測間隔做成可設定，出廠 60 分鐘（不是 5 分鐘） | Demo 半夜掛掉，最晚約 60 分鐘＋20 秒重試後使用者手機收到推播；想當場驗收時把間隔改成 1 分鐘；網址或間隔都只改 D1 的一個值，不改程式或文件 | 查證結果（2026-12-05）：Render 免費方案每個 workspace 每月 750 免費實例小時（https://render.com/docs/free ），每 5 分鐘探測會讓免費服務永不休眠，31 天月份 744 小時，吃滿整個 workspace 額度；Azure Container Apps 縮到 0 的服務每 5 分鐘被叫醒一次，縮放 cool-down 預設 300 秒（https://learn.microsoft.com/en-us/azure/container-apps/scale-app ），近乎常駐且以 active 費率計，估算（推論、非 Azure 官方報價；0.5 vCPU 加 1 GiB、30 天、已扣免費額）約 33.5 美元每月（https://learn.microsoft.com/en-us/azure/container-apps/billing ）；每 60 分鐘探測則兩個平台都不會被探測吃滿額度或近乎常駐 | 代價：Demo 掛掉最多晚一小時才知道；改短間隔（例如 5 分鐘）會讓 Render 免費服務吃滿 750 小時、Azure 近乎常駐約 33.5 美元每月（估算）；改不探測：Demo 掛了沒人知道 |
| O3-U6 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 地端分頁顯示安裝識別碼並可複製 | 客戶打電話說「系統一直出錯」，廠商請他複製識別碼，在控制台篩出這一套的指紋 | 客戶自願提供時，廠商才對得上是哪一套；不提供時仍是匿名 | 不顯示：廠商無法協助特定客戶；拿掉一個欄位即可 |
| O3-U7 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 關掉回報後再打開，沿用同一個安裝識別碼；不提供「重新產生」 | 管理員關了一個月再開，維運中心看到同一套的歷史延續 | 簡單；重新產生的需求沒人提過 | 要重新產生：加一個按鈕與稽核，小改 |
| O3-U8 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 地端回報間隔出廠 6 小時、可在政策頁 1–24 小時間調；只在有新錯誤時才送 | 一套系統一天出兩次同一個錯，最晚 6 小時後送一份；整天沒錯就整天不送 | 廠商不需要即時看到地端缺陷（修正要等下一版）；少送也少吃維運中心額度 | 太慢：調政策；太快：維運中心有每日上限擋 |
| O3-U9 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 廠商推播出廠規則照 §6.5 的表：客戶設定類不推、匿名新指紋靜音、Email 只寄嚴重與探測 | 某雲端客戶的公式寫錯一整天，使用者手機不會響；同時 Demo 掛掉就會響並收到信 | 客戶設定類是客戶的事（維運設計 §5.1）；手機只響真的要廠商動手的事 | 都是控制台的設定，改值即可 |
| O3-U10 | **使用者裁決（2026-12-08）** | 控制台登入改用 Telegram 一次性登入碼（§13.2），不用 Cloudflare Access／Zero Trust | 廠商打開控制台按「送登入碼」，手機 Telegram 收到 8 碼，輸入後進入控制台 | Zero Trust 免費方案也要綁信用卡，使用者不願意；Telegram bot 本來就要開（推播），不多一個帳號 | 少一道 Cloudflare 邊緣驗證、只剩 Telegram 一個因素（§14 控制台條列對策）；日後願意綁卡可改回 Access，session 與 CSRF 的程式仍可保留當第二道 |
| O3-U11 | 使用者裁決（2026-12-08 確認推薦） | 控制台 session 絕對 24 小時、閒置 2 小時逾時；登入成功推一則靜音 Telegram | 早上 9 點登入、中午離開 1.5 小時回來照常用；離開 3 小時或隔天早上要重新取碼；每次登入手機多一則靜音訊息 | 一人使用、每天看一兩次，一天取一次碼不麻煩；閒置 2 小時限制被偷 cookie 或忘了鎖螢幕的時間窗 | 太長（例如 7 天）：cookie 被偷能用一週；太短（例如 30 分鐘）：每次看控制台幾乎都要等 Telegram 取碼。兩個值都是 §16.3 的設定，改值即可 |
| O3-U12 | 使用者裁決（2026-12-08 確認推薦） | Telegram 送不出登入碼時，出廠**不**改寄 Email（部署設定 `CONSOLE_LOGIN_EMAIL_FALLBACK` 出廠關） | Telegram 服務中斷的那一小時進不了控制台；推播照常改走 Email（§6.5），所以掛掉與事件仍收得到 | Email 也能收碼等於多一個入口，信箱被盜也能登入；控制台不是收告警的必要路徑 | 若常遇到 Telegram 故障又急著進控制台：改成 `on` 並重新部署（約 2 分鐘）；代價是信箱也成為登入因素 |
| O3-U13 | 使用者裁決（2026-12-08 確認推薦） | 發碼上限是全域的（不分來源）：每 60 秒最多一組、每小時最多 5 組；用完就要等 | 有人不斷按陌生人的登入頁，用完 5 組後廠商自己這一小時也拿不到碼，手機會收到「達每小時上限」 | 不存 IP、依 IP 擋不住換 IP；全域上限讓暴力猜碼實際上不可能（§13.2.3） | 被惡意佔用時廠商最多等一小時（已登入的 session 不受影響）；若不能接受：調高上限（猜中機率仍在 10⁻⁶ 以下）或有網域後在前面加 WAF 規則 |
| O3-U14 | 主控裁決（2026-12-08 domain-advisor 分流，不另問） | Demo 站種子寫同意值 `demo`，跳過 24 小時等待期 | 訪客打開 Demo 的「維運中心」分頁，匿名回報狀態顯示已同意（示範站），第一輪就會送 | Demo 每天重建，照等待期走的話訪客永遠看不到「真的送出」；Demo 的回報帶 `label=demo`，維運中心不計入統計 | 改成照等待期：拿掉種子的一行；代價是 Demo 上看不到送出成功的原文，只剩種子的兩筆 |
| O3-U15 | 主控裁決（2026-12-08 domain-advisor 分流，不另問） | 升級客戶的等待期通知在 `ops.telemetry` 第一次執行時發（不是第一次啟動）；網址沒設或回報關著就不發 | 客戶升到 o3b 版後約 6 小時內（第一輪）管理員收到通知，再 24 小時後才送第一份 | 通知是「即將送出」的告知；網址沒設或已關的系統本來就不送，發了反而誤導 | 要在啟動時就發：啟動流程加一段，多一條不經租約的寫入路徑 |

### 16.2 技術類（直接決定）

| # | 決定 | 理由 |
|---|---|---|
| O3-T1 | 維運中心放同 repo `ops-center/`，契約放 `shared/ops-center/` | 契約兩邊共用一批測試案例；公開 repo CI 免費；機密不進 repo（§4.1） |
| O3-T2 | 三個 Worker（ingest、public、console）、兩個 D1（core、anon）、兩個 cron | 信任等級分開；資料分類分開；cron 留 3 個給 O4–O6 |
| O3-T3 | 雲端推送用狀態快照、不用事件佇列 | 冪等、不必改 `IncidentRecorder`、不必新表 |
| O3-T4 | HMAC-SHA256 簽「版本、金鑰編號、時間戳、方法、路徑、body 雜湊」；時間窗 300 秒；以 `generatedUtc` 單調防重放，不存 nonce | 不多一張每次都寫的表；快照本身冪等 |
| O3-T5 | 推送金鑰以 AES-GCM 密封後存 D1；O4 的權杖沿用 | HMAC 驗證要原金鑰，不能存雜湊；匯出 D1 不等於拿到金鑰 |
| O3-T6 | 看門狗用 GitHub Actions 每 10 分鐘＋每日靜音心跳，從 GitHub 直接推 Telegram | 不依賴 Cloudflare；不多開帳號 |
| O3-T7 | 探測失敗同一輪 20 秒後重試一次才判定掛掉；不寫「上次探測時間」，用雜湊錯開排程 | 免費主機偶發失敗不吵人、仍在 1 分鐘內通知；省寫入 |
| O3-T8 | 匿名回報不送正規化訊息與 moduleKey（比維運設計 §4.2 的表嚴） | 正規化不等於遮蔽（維運設計 §17.10.3）；模組代碼客戶自取 |
| O3-T9 | 安裝識別碼另開 `opsCenter.installationId`，不沿用 `system.instanceId` | 後者會寫進匯出的語系包，共用就能把語系包對到回報身分 |
| O3-T10 | 寫入只在狀態改變時發生；心跳每 10 分鐘合併；樣本每 5 分鐘 | 免費 D1 每日 10 萬列寫入是帳號共用的硬上限 |
| O3-T11 | 匿名限流：IP 與安裝識別碼用 Rate Limiting binding（不寫 D1）、每安裝每日與全帳號每日用 D1 計數；binding 不可用時只用 D1 計數 | 被擋的請求不吃寫入額度；binding 免費可用性未驗證，要有退路 |
| O3-T12 | 版本查詢不帶任何參數，產品端自己比對；發版由 `release.yml` 以 HMAC 登記，安全修正看 tag 註解的 `[security]` | 最少資料；發版流程已有，不另開人工步驟 |
| O3-T13 | 雲端版寄信（帳號 T18）用 Resend 的 SMTP 2587 埠（STARTTLS），產品不加 HTTP 郵件實作；維運中心只通知廠商，不代寄客戶告警信（改維運設計 U1） | Render 免費只擋 25、465、587（已查證），2587 不在內；零產品程式；重設密碼的連結不必經過維運中心；客戶告警在資料庫斷線時仍由實例的看門狗直送 |
| O3-T14 | 廠商控制台只做繁中，Vue 3＋Vite 靜態資源，不用 Quasar | 內部工具只有一位使用者；靜態資源免費；包小 |
| O3-T15 | 不裝 OpenTelemetry（O2 延到 O3 的那項，再延） | 維運中心不是指標後台；沒有匯出端就不加套件（O1 J30 同一理由） |
| O3-T16 | 產品對外 HTTP：具名 `HttpClient`、逾時 15 秒、不跟隨轉址、只 https（Development 例外 localhost） | 第一個對外呼叫，先把規則定死 |
| O3-T17 | 「最近送出內容」先寫原文再送，結果寫回同一列 | 送到一半當掉也看得到送了什麼 |
| O3-T18 | 政策加 `Edition` 欄位做版別過濾；不適用的 PUT 回 409 | mcpO1、mcpO2 也要用；政策頁不顯示無效的開關 |
| O3-T19 | 維運中心測試用 vitest＋`@cloudflare/vitest-plugin`（原 `@cloudflare/vitest-pool-workers`，2026 年改名、舊名不再更新；Workers 執行環境、本機 D1）；部署由 `ops-center.yml` 在 main 改到 `ops-center/**` 且測試通過後跑，`wrangler.jsonc` 由 secrets 產生 | 和產品的 vitest 同一套工具；帳號與資料庫 ID 不進 repo |
| O3-T20 | 事件新加 `Frames` 欄，新開時寫入、不回填 | 匿名特徵要呼叫框；舊事件沒有原始 stack 的穩定解析，回填不值得 |

以下 O3-T21–T28 是 2026-12-08 改控制台登入時主控定的技術細節（可推翻）：

| # | 決定 | 理由 |
|---|---|---|
| O3-T21 | 登入碼 8 個 Crockford Base32 字元（40 位元）、`crypto.getRandomValues` 每位元組取低 5 位元 | 手機好輸入、不易看錯；32 整除 256 沒有取餘偏差；配合次數上限強度足夠（§13.2.3） |
| O3-T22 | 登入碼綁登入挑戰 cookie；D1 只存挑戰與碼的 HMAC（`CONSOLE_SESSION_KEY`，前綴字串分用途），比對用常數時間 | 攻擊者自己要碼也看不到碼；40 位元的碼純雜湊可窮舉，HMAC 沒金鑰算不出 |
| O3-T23 | 同一時間只有一組有效碼；先扣次數再比對、用掉時以條件更新確認影響 1 列 | 並行猜測與並行重放都不能繞過上限 |
| O3-T24 | session 權杖 32 位元組，cookie 用 `__Host-` 前綴＋HttpOnly、Secure、SameSite=Strict、Path=/；D1 只存 HMAC；逾時用目前設定值即時算；最後使用時間 5 分鐘合併寫 | 同子網域的其他 Worker 蓋不掉 cookie；D1 外洩不能冒用；改設定立即生效又不用改舊列；省寫入 |
| O3-T25 | CSRF 用 SameSite=Strict＋所有非 GET 要 `X-FW-Console: 1`＋`Origin` 檢查，不用 CSRF token；Worker 不回 CORS 標頭 | 同站的 workers.dev 子網域 SameSite 擋不住；自訂標頭逼出預檢；不多一份要存的狀態 |
| O3-T26 | 發碼頻率與每小時上限全域計算、條件寫入；不存 IP | 單一使用者；依 IP 擋不住也違反「不存 IP」 |
| O3-T27 | 敏感操作不另做二次驗證；緊急作廢全部 session 靠換 `CONSOLE_SESSION_KEY` | 一人使用、閒置逾時已限縮時間窗；換金鑰不必寫 D1 就全部失效 |
| O3-T28 | Email 備援開關放 wrangler 部署設定 `CONSOLE_LOGIN_EMAIL_FALLBACK`（不放 D1 廠商設定）；收件者只取 `VENDOR_ALERT_EMAIL` | Telegram 壞掉時進不了控制台就改不了 D1；收件者不可由請求帶入 |

以下 O3-T29–T38 是 o3b 實作時主控定的技術細節（可推翻）：

| # | 決定 | 理由 |
|---|---|---|
| O3-T29 | 產品端用 JsonSchema.Net 驗契約，套件參照設 `PrivateAssets="compile"`，schema 物件只在 Application 內部用；o3d 起推送契約（v1、v2）改用與維運中心同規則的子集直譯器，兩端錯誤路徑一致（[o3d 設計](2026-12-10-o3d-disappearance-per-event-design.md) §14 O3D-I10、I11，o3d 已實作） | 套件的根命名空間 `Json` 經專案參照外流，會和測試的 `Json(...)` helper 撞名；JsonSchema.Net 的錯誤位置與 .NET 正則 `$` 語意和中心不同 |
| O3-T30 | 維運中心不裝 JSON schema 套件，自寫只涵蓋契約用到的關鍵字的驗證器；兩邊跑同一批 `shared/ops-center/` 案例 | Workers 執行環境不允許 `eval`／`new Function`，Ajv 這類產生程式碼的驗證器不能用；用到沒實作的關鍵字直接丟錯；案例共用保證兩邊判斷一致 |
| O3-T31 | 每安裝每日與全帳號每日的計數「先讀再寫」，並行時可能多收幾份 | D1 沒有跨陳述式的條件遞增；上限是保額度用，多幾份無害 |
| O3-T32 | `fw-ops-public` 綁 `ops_core` 只讀設定（`anon.*`），寫入只到 `ops_anon` | 設定登記單一來源；公開端點不寫廠商資料 |
| O3-T33 | 發版登記只收正式版（`x.y.z`），預發版跳過 | 預發版不該提示客戶升級 |
| O3-T34 | 未知的回應代碼與 5xx 一律記 `serverError` | 結果代碼是固定集合，畫面與篩選才查得到表 |
| O3-T35 | 同意值（`opsCenter.telemetryConsent`）解析不了時當成「還沒同意」，不送 | fail closed：寧可少送 |
| O3-T36 | 「立即檢查」與排程的對外呼叫都不在交易裡：先寫 `sending` 一列、呼叫、再寫結果，各自一個交易 | 不讓 15 秒的 HTTP 卡住資料庫交易與全庫寫入鎖 |
| O3-T37 | 處理者標示（地端）在查詢開頭讀一次回報水位，逐筆比對 | 不在列舉事件時逐筆查設定 |
| O3-T38 | 匿名推播由每分鐘 cron 掃旗標送出，送完設旗標 | 收件路徑不呼叫外部服務，公開端點回應快；同一指紋各推一次 |

以下 O3-T39–T45 是 o3b 修正輪（2026-12-08，審查 r1）主控定的技術細節（可推翻）：

| # | 決定 | 理由 |
|---|---|---|
| O3-T39 | 前端路由樣板清單放 `shared/ops-center/client-routes.json`，產品內嵌；前端測試比對路由表，不一致就失敗 | 後端拿不到前端路由表；清單和路由表分開維護會漂移，靠測試抓 |
| O3-T40 | 前端呼叫框只收同站（`Host` 相同）、路徑恰好 `/assets/<檔名>`、檔名在 `wwwroot/assets` 實際檔名清單裡的框，函式名稱固定 `?`；反向代理改了 `Host`、開發模式（沒有 wwwroot）時收不到框（r2 再收緊） | fail closed：寧可少送診斷資訊，也不讓呼叫端自填的檔名或函式名稱流出；建置產物在行程存活期間不變，第一次用到時讀一次 |
| O3-T41 | frames 的 schema 收緊成兩種格式；舊版產品送不合格的框會被 400 | 契約兩邊一致；o3b 尚未上線，沒有舊版在送 |
| O3-T42 | 回報水位改複合游標「時間#Id」，舊格式只有時間時 Id 當最大值 | 同一時間超過 20 件不漏送；升級時不重送已送過的 |
| O3-T43 | 版本查詢的序號用該次「最近送出內容」的 Id，存 `opsCenter.latestReleaseSeq` | 已有遞增的鍵，不另開計數器 |
| O3-T44 | 維運中心的待送稽核以建立時產生的 UUID（`event_id`）去重與刪除（core `console_audit.event_id` 部分唯一索引、`ON CONFLICT DO NOTHING`），補送在請求結束前與每分鐘 cron；core 加欄位用 `core/0002`，o3c 順延 `core/0003`、O4 順延 `core/0004`（r2 改） | 兩個 D1 不能同交易；整數主鍵會重用，並行補送會誤刪新紀錄；o3c 還沒開工，順延編號只改文件 |
| O3-T45 | telemetry 與 HMAC 端點共用 `readBounded` 邊讀邊計 | `Content-Length` 可以不給或說謊，先整份讀會吃記憶體 |
| O3-T46 | 回報機制自己開的「回報被拒收／不合格未送」事件（標題代碼 `ops.title.telemetryRejected`）本機照記，但不進匿名回報候選，處理者也不標「已匿名回報」（審查建議 r2） | 維運中心持續拒收時，這件事件每輪更新、每輪被送出又被拒，只剩回報機制自己的流量 |

### 16.3 維運中心的設定登記（單一來源：`ops-center/src/shared/settings.ts`）

出廠值與範圍只寫在這一個登記處，D1 `setting` 表只存覆寫值，控制台從 API 讀（鐵則 2 的單一來源，比照產品 `PolicyCatalog`）。各子段只登記自己用得到的項目：o3a 有 `probe.*`、`notify.telegramMaxPerHour`、`notify.emailMaxPerHour`、`notify.*Rules`（規則鍵 `probe`、`heartbeat`）、`console.*` 與 `retention.probeSampleDays`、`retention.probeDailyDays`、`retention.notifyOutboxDays`、`retention.consoleAuditDays`；`push.*`、`notify.renotifyHours`、`notify.regressionRaise`、雲端事件的規則鍵與保留天數在 o3c，`anon.*` 與匿名的保留天數在 o3b。

| 代碼 | 說明 | 出廠 | 範圍 |
|---|---|---|---|
| `probe.defaultIntervalMinutes` | 目標沒填間隔時用 | 1 | 1–60 |
| `probe.timeoutMs` | 單次探測逾時 | 10000 | 2000–30000 |
| `probe.retrySeconds` | 失敗後同一輪重試的等待 | 20 | 5–40 |
| `push.staleMinutes` | 多久沒收到推送算中斷（實際門檻再加上心跳合併間隔，§6.3） | 10 | 3–120 |
| `push.heartbeatWriteMinutes` | 心跳合併寫入間隔 | 10 | 5–60 |
| `push.keyRetireDays` | 輪替時舊金鑰保留天數 | 7 | 1–30 |
| `notify.telegramMaxPerHour` | | 30 | 5–120 |
| `notify.emailMaxPerHour` | | 10 | 1–50 |
| `notify.renotifyHours` | 嚴重事件沒確認時重推間隔 | 24 | 1–168 |
| `notify.regressionRaise` | 回歸時提高一級嚴重度（維運設計 B33） | 開 | — |
| `notify.telegramRules`、`notify.emailRules` | §6.5 的推播規則（類別 × 最低嚴重度 × 轉換） | §6.5 的表 | — |
| `anon.maxReportsPerInstallPerDay` | | 24 | 4–200 |
| `anon.maxReportsPerDay` | 全帳號每日接受份數 | 2000 | 100–20000 |
| `anon.spreadThreshold` | 擴散推播的安裝數 | 3 | 2–100 |
| `console.loginCodeTtlMinutes` | 登入碼有效分鐘（§13.2.2） | 5 | 2–15 |
| `console.loginCodeMaxAttempts` | 每組登入碼可比對次數，用完作廢（§13.2.3） | 5 | 3–10 |
| `console.loginCodeMinIntervalSeconds` | 兩次發碼的最短間隔（全域） | 60 | 30–600 |
| `console.loginCodesPerHour` | 近 60 分鐘最多發幾組碼（全域，含送不出去的） | 5 | 3–20 |
| `console.sessionMaxHours` | session 絕對效期（O3-U11） | 24 | 1–168 |
| `console.sessionIdleMinutes` | session 閒置逾時（O3-U11）；大於絕對效期時以絕對效期為準 | 120 | 15–720 |
| `console.maxSessions` | 同時有效的 session 數，超過刪最舊 | 5 | 1–20 |
| `retention.*` | §9.4 的六項；O4 加 `retention.agentJobs`（出廠 90 天）、O6 加 `retention.remediationDays`（出廠 90 天） | §9.4 | §9.4；30–365 |
| `ops.masterEnabled`、`agent.*`、`relay.maxCallsPerJob` | 維運中心總開關與 O4 的派工設定，共 15 項（O4 設計 §8.7 的表：`ops.masterEnabled`、`agent.dispatchEnabled`、`agent.minSeverity`、`agent.dispatchAnon`、`agent.dailyJobs`、`agent.maxTurns`、`agent.maxMinutes`、`agent.leaseMinutes`、`agent.maxAttempts`、`agent.jobMaxAgeHours`、`agent.rediagnoseDays`、`agent.runnerOfflineHours`、`agent.instanceTokenDays`、`relay.maxCallsPerJob`，加上上列 `retention.agentJobs`） | O4 §8.7 | O4 §8.7 |
| `l3.*` | L3 修正 PR 與自動合併的設定（12 項） | O5 §6.11 | O5 §6.11 |
| `l2.*` | L2 處置的設定（含 `l2.runbook.<id>.enabled`、`l2.suggestionMode` 等） | O6 §9 | O6 §9 |

`console.*` 的範圍本身是安全底線（例如次數最多 10、有效期最長 15 分鐘），控制台只能在範圍內調；範圍改要改程式並經審查。控制台登入的 Email 備援開關 `CONSOLE_LOGIN_EMAIL_FALLBACK`（`on`／其他值＝關，出廠關）是 wrangler 部署設定，不在這張表（理由見 O3-T28）。

IP 與安裝識別碼的每分鐘限流寫在 wrangler 設定（binding 的 `limit`、`period` 是部署時設定），改要重新部署；值寫在 `wrangler.example.jsonc` 與本節：IP 每 60 秒 10 次、安裝識別碼每 60 秒 2 次。

## 17. 可寫死清單（使用者看過）

**資料完整性**

- 推送以快照比對，`generatedUtc` 較舊的快照不改狀態（防重放）。
- 「最近送出內容」先寫原文再送出（雲端推送在上一輪已失敗時改成送完才記，見 §5.5，o3c r2）。
- 地端回報 400 被拒時推進水位、不重送同一批（避免無限重送）；拒收事件本身不回報（O3-T46）。
- 匿名指紋與安裝只在沒有 occurrence 時才清（§9.4）。
- 事件的 `Frames` 只在新開時寫。
- 缺席證明（o3d 已實作，[o3d 設計](2026-12-10-o3d-disappearance-per-event-design.md) §5.2）：證明與明細出自同一次讀取、全有或全無（沒有部分清單）；v2 缺欄位、null、型別錯誤拒收，不當成 v1；完整性等式 `openTruncated`＝省略未結件數、`resolvedPending`＝待送結案件數＝`|B| − |R|`，兩份清單互斥、不與明細交集；同步集合只涵蓋 `^[0-9a-f]{16}$` 的合格指紋（O3D-T10）。
- 為了放下證明而減明細時，至少保留一件最高優先的未結明細（基準快照有合法未結明細時），且不縮減結案頁（O3D-U2，避免正式結案因證明而飢餓）。

**安全**

- `OnPrem` 一律不推送事件（維運設計 §12 已列）。
- 推送與發版登記一律 HMAC 簽章，時間窗 300 秒；金鑰密封存放、產品端只在部署 secret。
- 匿名回報欄位白名單與格式（§7.2），兩邊同一份 JSON schema；`label` 只收 `demo`、`dev`、`test`。
- 版本查詢不帶任何參數。
- 安裝識別碼隨機產生，不從硬體、網路、機器名稱推導，不沿用 `system.instanceId`。
- 對外 HTTP 只 https、不跟隨轉址。
- 探測網址只收公開主機：拒收 localhost、loopback、私有、link-local、CGNAT、多播與保留位址（§14）。
- 公開端點不儲存 IP、不開 Workers Logs。
- 控制台登入（§13.2）：登入碼只送 `TELEGRAM_CHAT_ID`（備援只寄 `VENDOR_ALERT_EMAIL`），收件者不可由請求帶入；碼用 crypto 安全亂數、8 個 Crockford Base32 字元；D1 只存挑戰、碼與 session 的 HMAC，不存明文；碼單次使用、綁挑戰 cookie；回應、log、稽核不含碼。
- 控制台 cookie 屬性固定 `__Host-` 前綴、HttpOnly、Secure、SameSite=Strict、Path=/；寫入 API 必須 `X-FW-Console` 標頭且 `Origin` 相符；不回 CORS 標頭。
- 控制台 `TELEGRAM_*` 或 `CONSOLE_SESSION_KEY` 沒設定時一律拒絕登入（fail closed）；送碼失敗不退回其他登入方式。
- 登入相關推播（碼作廢、撞上限、登入成功）不能關。
- `console.*` 設定的範圍（§16.3）。
- 推播只用代碼查表組字；標題參數過格式白名單。
- 升級客戶的等待期 24 小時（O3-U2）：告知用的保護期，讓沒被問過的管理員有時間關掉，不是業務政策；使用者裁決（2026-12-08）：維持寫死。
- 匿名回報的路由只送已登記的產品路由樣板、前端呼叫框只收同站 `/assets/` 下、在建置產出清單裡的資產且不送函式名稱；JSON 驗證只認物件自己的屬性（`Object.hasOwn`），`constructor`、`__proto__` 這類名稱當成多出來的欄位拒收（審查 M1、M4）。

**技術限制**

- 推送：逾時 15 秒、結案清單緩衝 60 秒（`ResolvedSettleSeconds`，大於寫入鎖等待上限 30 秒，§5.2）、body 64 KB（單一來源 `shared/ops-center/limits.json`；產品按位元組截斷時留 1 KB 餘裕、結案最多先佔四分之一預算）、未結事件與結案各最多 200 件、健康檢查最多 100 項（`MaxChecks`）。
- 缺席證明兩份清單合計的技術上界 3395＝floor((64 KB − 1 KB 餘裕) ÷ 每個指紋保守 19 位元組)，兩端都由 `limits.json` 的 `pushMaxBytes`、`pushByteMargin`、`proofFingerprintBytes` 推導，v2 schema 的 `maxItems` 與政策上限有一致性測試（o3d）。這是技術上界；出廠 1000 是政策 `ops.centerPushProofMaxFingerprints` 的可調出廠值，不是固定容量。證明的 schema 版號、欄位名、狀態列舉、指紋格式、ordinal 排序與雜湊版本標記是公開通訊機制。
- 匿名回報：body 16 KB、每份最多 20 件、時間截到整點；回報與查詢的最短間隔 60 分鐘（政策下限）；匿名回報與版本查詢同樣逾時 15 秒、回應最多讀 64 KB。
- 「立即檢查」同一管理員 60 秒一次；「已回報廠商」看最近 10 分鐘內的推送成功。
- 控制台雲端事件：清單一次最多 200 件（`INCIDENT_LIST_LIMIT`，超過時顯示「只列出前 200 件，請加篩選條件。」）、事件詳細的歷程最多列 200 筆（`HISTORY_LIMIT`）（o3c r2 補列，審查 S10）。
- 呼叫框最多 3 個、每個 200 字。
- 控制台：session 最後使用時間最多每 5 分鐘寫一次；送 Telegram 登入碼逾時 10 秒；登入碼紀錄保留 24 小時，過期 session 每日清。
- 維運中心：時間窗 300 秒；每輪最多探 20 個目標、重試 10 個、送 10 則推播；Telegram 文字截到 3500 字；清理每批 500 列、每日最多 10 批；看門狗在「目標間隔＋15 分鐘」沒有探測樣本算 cron 停擺（§6.6）；GitHub 看門狗每 10 分鐘。
- 研發期使用 Cloudflare 免費額度（已知限制，§9.3）。

## 18. ERP 對照

這是平台維運能力，不屬於任何應用程式，不新增主檔、單據或模組；ERP 資料模型 §7 檢核 1–7 不適用。對照的是 ERP 產品本身的維運：

- **Odoo**：社群版的 publisher warranty 定期回報安裝資訊、取得通知，對應地端匿名回報與新版本通知；Odoo.sh 由廠商監控雲端實例，對應雲端推送與外部探測。差異：Formwright 的回報只送產品缺陷特徵，客戶看得到每一份原文、可以關。
- **SAP**：EarlyWatch Alert 由廠商遠端分析客戶系統，對應維運中心＋O4 的 L1 診斷；SAP 的 Support Package 通知對應新版本通知。
- **vtiger**：沒有內建回報；新版本靠客戶自己看官網。這正是安裝版客戶（沒有 IT）最容易漏掉安全更新的情境。
- 檢核 8（對照一般 ERP）如上；檢核 9（核心能力）：政策的版別過濾、對外 HTTP client 與送出紀錄都是平台機制，任何應用程式與空系統都用得到。

## 19. 切段

三個子段可各自上線，順序 o3a → o3b → o3c。全部等使用者開好帳號才開工：2026-12-08 已開 Cloudflare、Telegram、Resend（§11 開頭的狀態），第 3、4 項開工時先確認。控制台登入（§13.2）屬 o3a。

| 子段 | 內容 | 前置 | migration | 上線後看得到 |
|---|---|---|---|---|
| **o3a** 維運中心骨架、探測、推播、看門狗 | `ops-center/` 專案、`fw-ops-ingest`（cron、`/health`）、`ops_core` schema 的探測與推播部分、Telegram 與 Resend 通道、設定登記、每日心跳、`ops-center.yml` 部署、`ops-center-watchdog.yml`；控制台的 Telegram 登入碼登入（`console_login`、`console_session`、稽核）與總覽、探測、設定三個分頁 | 帳號；O1 的 health | 產品無；D1 `core/0001` | Demo 掛掉，廠商手機收到推播 |
| **o3b** 地端匿名回報與新版本通知 | 產品：對外 HTTP client、`PolicyDefinition.Edition`、五項政策、`ops.telemetry` 工作、白名單組裝與 schema 驗證、`Frames` 欄、送出紀錄表、「維運中心」分頁（地端）、總覽新版本提示、站內通知種類、精靈步驟、升級客戶的通知與等待期、處理者標示（地端）；維運中心：`fw-ops-public`、`ops_anon` schema、限流、聚合與推播、版本清單與發版登記（`release.yml` 加一步）、控制台匿名回報與版本分頁；`shared/ops-center/` 的 telemetry 與 releases 契約、HMAC 測試向量 | o3a | 產品 `OpsCenterClient`（SQLite、PostgreSQL 各一支）；D1 `anon/0001`、`core/0002`（控制台稽核的 `event_id`） | 地端客戶看到送出原文與新版本；廠商看到跨安裝聚合 |
| **o3c** 雲端事件推送 | 產品：`ops.centerpush` 工作、快照組裝、HMAC 簽章、回應處理、「維運中心」分頁（雲端）、處理者標示（雲端）；維運中心：`/v1/push`、金鑰密封與輪替、快照比對、事件與歷程、推送逾時、控制台實例與事件分頁；push 契約；部署文件的雲端寄信設定（T18） | o3b（共用 HTTP client、送出紀錄表、HMAC） | 產品無（用 o3b 的表）；D1 `core/0003`（`core/0002` 已由 o3b 用掉） | 本機雲端實例的事件出現在控制台並推播 |

- 雲端版目前沒有客戶，o3c 排最後；地端安裝版已完成（in1），o3b 對第一個地端客戶最有用。
- 各子段的四語、四種寬度、PostgreSQL 雙跑照產品規則；維運中心的測試在 `ops-center.yml`，同時要進 `gate.yml`（契約案例兩邊跑）。

## 20. 風險與已知限制

1. **額度帳號層共用**（§9.3）：灌爆公開端點會吃掉請求數，可能讓探測與推播當天停擺；GitHub 看門狗會告知。有網域後加 WAF 規則；正式營運換 Workers Paid。
2. **workers.dev 定位**：Cloudflare 文件說 workers.dev 適合個人或非關鍵用途；正式營運前換自有網域。
3. **cron 不保證準時**：改 cron 設定後最多 15 分鐘生效、期間可能漏跑；探測間隔是「大約」。
4. **GitHub 排程延遲或停用**：看門狗可能晚到；每日心跳是第二道。
5. **Demo 平台的免費時數與計費**（O3-U5，外部已查證 2026-12-05）：Render 免費每 workspace 每月 750 小時，每 5 分鐘探測讓免費服務永不休眠（744 小時吃滿）；Azure Container Apps 縮到 0 的服務被探測叫醒後因 300 秒 cool-down 近乎常駐（估算約 33.5 美元每月）。使用者裁決（2026-12-06）：探測目前實際對外的 Demo，間隔可設定、出廠 60 分鐘；代價是 Demo 掛掉最多晚一小時才知道。
6. **Resend 免費每日 100 封**是帳號共用：雲端客戶的帳號信、告警信與廠商告警共用；超過時廠商仍有 Telegram。有雲端客戶前另議付費方案。
7. **研發期寄不了雲端客戶的信**：沒有自有網域時 Resend 只能寄給帳號本人（T18 的解法要網域）。雲端版目前沒有客戶，不擋 O3。
8. **安裝識別碼是假名**：法遵說明要法務看（維運設計 §15 第 9 條）。
9. **多實例的雲端版**：推送工作靠排程器租約只跑一份；`Frames` 與水位寫在共用資料庫，不受影響。
10. **控制台的 CPU 10 ms**：每次請求一次 HMAC-SHA256 與 D1 查詢，理論上夠，未實測（§21）。
11. **控制台登入只靠 Telegram**（O3-U10）：少一道 Cloudflare 邊緣驗證、Telegram 帳號被盜即可登入、發碼上限可被惡意用完讓廠商一小時登不進來；對策見 §14 控制台條列與 §13.2.3。
12. **探測網址的內網檢查只看字面值**（§14）：網域名稱解析到內網位址的情況，Workers 的 `fetch` 不給解析結果、也沒有連線前的位址檢查掛勾，擋不到；目標只有廠商自己能在控制台新增，風險限於廠商誤填。
13. **結案清單的緩衝 60 秒**（§5.2，o3c r2）：結案交易比緩衝還晚提交時（寫入鎖等待上限調超過 60 秒、或設成不限），那件結案可能漏送；維運中心之後以 `missingFromSnapshot`（`openTruncated` 與 `resolvedPending` 都是 0 時）結案，結案原因記錯、不回覆「已結案」。這件的結案時間早於水位，`resolvedPending` 也不會算到它，所以不會被後到的正式結案校正（§5.4）。
14. **送出前就被清掉的結案**（§5.4，o3c r5 盤點）：維運中心連不上的時間比產品的結案事件保留天數（政策 `OpsIncidentRetentionDays`）還長時，有些結案在送出前就被保留清理刪掉，不在快照任何地方。維運中心之後以 `missingFromSnapshot` 結案，結案原因記錯、不回覆「已結案」；而且要等某一份快照的 `openTruncated` 與 `resolvedPending` 同時是 0 才會判（第 15 項）。產品資料庫還原、或水位設定遺失時也可能如此：水位遺失後照首次推送的規則不補送歷史結案，事件即使還在產品資料庫也不會再送。
    所以「結案時間早於水位」不代表維運中心一定收到過這件結案：首次推送（水位直接設在組快照時間減緩衝，之前的結案不送）、水位遺失、第 13 項的晚提交都是例外。
15. **真正消失的事件可能一直不結案**（§5.4，複審 r5 M1）——**已解除（附條件；o3d 已實作，[o3d 設計](2026-12-10-o3d-disappearance-per-event-design.md)）**：新版維運中心收到 v2 完整證明、兩份清單與 body 都放得下時逐件判定，不再受其他事件的結案、緩衝與截斷阻擋。仍可能卡住的情況：產品送 v1、或送非完整證明（指紋超過政策值或技術上界、body 放不下），以及長期超限（o3d §9 第 4 項）；第 13、14 項的正式結案原因與時間漏送仍存在，不隨本項劃除。以下是原文：消失判定要求整份快照的 `openTruncated` 與 `resolvedPending` 同時是 0，是全域條件，不是逐件的。持續有其他事件結案（每輪推送前的緩衝期內都有新結案，`resolvedPending` 一直大於 0），或未結事件長期多到要截斷（`openTruncated` 一直大於 0）時，產品端已經不存在的事件會一直留在維運中心的未結清單，嚴重的還會照 §6.5 重複提醒（廠商可在控制台「確認」停止提醒）。不能改成逾時就判消失（會把緩衝中或被截斷的事件誤判），要讓快照提供能逐件證明缺席的資訊；只補「待送結案」逐件資訊仍只解 `resolvedPending` 那一半，截斷（`openTruncated`）也要另有做法。使用者裁決（2026-12-10）：o3c 照現況合併，逐件判定另段設計（#272），有雲端客戶之前要補上。

## 21. 未驗證（開工第一步實測）

- ⚠️ Rate Limiting binding 在 Workers 免費方案可不可用（o3b 第一步；不行就走 O3-T11 的退路）。o3b 實作時沒有網路權限，仍未查證；程式在 binding 沒綁時自動只用 D1 計數（`ops-center/test/public.test.ts` 兩種都跑），部署前在 `wrangler.example.jsonc` 依結果保留或拿掉那段。
- ⚠️ `WITHOUT ROWID` 複合主鍵表的 D1 寫入計數是否少一列（o3a 以控制台 D1 指標實測；估算已照保守算）。
- ⚠️ 控制台與推送收件的 CPU 時間在 10 ms 內（o3a、o3c 以 Workers 指標實測：控制台 session 與登入碼的 HMAC、推送 HMAC 驗證、200 件快照比對）。
- ⚠️ Worker 對 Render（同在 Cloudflare 後面）的探測回應是否正常（o3a 實測）。
- ⚠️ Resend API key 有沒有「只寄信」的權限選項（§11 第 10 項）。
- ⚠️ Cloudflare 平台對公開 Worker 的請求是否另外保留 IP（隱私說明的措辭以此為準，§14）。o3b 實作時沒有網路權限，仍未查證；`fw-ops-public` 已關 Workers Logs（`observability.enabled=false`）。
- ✅ `@cloudflare/vitest-pool-workers` 目前版本與 bun 的相容性（o3a 查證 2026-12-08）：該套件已改名 `@cloudflare/vitest-plugin`（1.10.4，支援 vitest 4、5）；bun 1.4.0 只當套件管理與 script 執行器，vitest 本身在 Node 跑（需要 Node ≥ 22.12），本機與 workflow 都照此跑通；版本鎖在 `ops-center/package.json`。
- ⚠️ workers.dev 在公共後綴清單的登記方式：同一子網域下的三個 Worker 是否算同站（§13.2.5；設計已不依賴 SameSite 單獨防 CSRF，結果只影響說明）。
- ✅ `__Host-` cookie 在本機 `wrangler dev`（http://localhost）是否照樣被瀏覽器接受（o3a 實測 2026-12-08：Chromium 接受 `Secure` 的 `__Host-` cookie；Safari、Firefox 未測）。
- ⚠️ Telegram Bot API 確實無法讀取 bot 已送出的訊息（§14 控制台第 5 點的前提）。
- ⚠️ Telegram `reply_parameters` 回覆原推播在 bot 對私人聊天的行為（o3a 實測；不行就不回覆，只在文字帶原事件連結）。
- 本文件的檔案與行號是 2026-12-05 讀 `b80efdd2b` 的結果，計畫階段再核對一次。

## 22. 宗旨檢查（`formwright-purpose-check`）

| # | 檢查項 | 結果 | 理由 |
|---|---|---|---|
| 1 | 機制還是政策 | 通過 | 回報、新版本、間隔、保留天數是政策（§12.4），管理員在政策頁改；白名單、簽章、逾時、上限是安全與技術限制，列在 §17；廠商側的門檻在維運中心的設定登記（§16.3） |
| 2 | 寫死掃描 | 不適用（設計階段） | 實作審查時照 skill 的 grep 跑；§17 是預先列好的清單 |
| 3 | 單一來源 | 通過 | 產品端的間隔與天數只在 `PolicyCatalog`，前端從 API 取；維運中心的門檻只在 `settings.ts`；推送與回報格式只在 `shared/ops-center/` 的 schema，兩邊都驗 |
| 4 | 兩個應用程式 | 通過（改問法） | 平台能力，不依應用程式；新機制的第二個用處：`PolicyDefinition.Edition`（本段的回報政策＋mcpO1／mcpO2 的遠端維運政策）、對外 HTTP client 與送出紀錄（回報、版本查詢、推送三個用處） |
| 5 | 空系統 | 通過 | 推送與回報只讀維運事件與健康檢查，空系統照常；AC 有一條空系統案例（O3-AC31） |
| 6 | 套件只用定義組成 | 不適用 | 不改積木包、不動套件格式版本 |
| 7 | ERP 對照 | 通過 | §18 |
| 8 | 權限 fail closed、驗證不只前端、沒有執行期 DDL | 通過 | 新 API 都是 `ISystemAdminRequest`；不適用版別的政策 PUT 回 409；格式在產品送出前與維運中心收件時各驗一次；控制台 Telegram 登入碼＋伺服器端 session，`TELEGRAM_*` 或 `CONSOLE_SESSION_KEY` 未設定 fail closed；D1 migration 是部署時的 SQL 檔 |
| 9 | 不限產業 | 通過 | 回報內容與產業無關；Demo 與範例不含任何產業資料 |

## 23. 需同步修改的既有文件

**同步狀態（2026-12-08 補）：** 控制台登入改 Telegram 登入碼（O3-U10），同步 O4 §12.1 權限表與 §13.4、O5 §3 現況、`alert_type`、§6 稽核與宗旨檢查第 8 項、O6 `remediation_run.approved_by` 與手動執行、roadmap o3a、feature.md O3 行。

**同步狀態（2026-12-05）：** `docs/roadmap.md`（切段、前置）與 `docs/feature.md`（項目、段號、阻擋）已同步；`docs/manual.md`、`site/` 只寫已上線的事，隨各段上線時同步，本次不改。另已把 O3-U5 定為使用者裁決（2026-12-06：探測目前實際對外的 Demo、網址存 D1 不寫死平台、間隔可設定出廠 60 分鐘），同步維運設計 §4.1 外部探測列、§9 O3 驗收與 U12、roadmap 拆 o3a–o3c。下列各列已逐項同步：維運設計 §4.1、§4.2（額度、B21、白名單、新版本查詢、容量）、§7 兩版差異表、§9（O3 列與驗收）、§11（三項政策、限流出廠值指向 §16.3）、§12、§14 U1／U12、§15 第 12 條、§17.1、§17.2.2；帳號安全設計 T18、§14、§16；安裝版設計 D-03（步驟 5.5）、D-12、AC-14；MCP 設計 §5.6、§17 第 5 點；roadmap 與 feature.md 核對已有。`docs/manual.md`、`docs/deploy.md`、`site/` 隨各段上線時同步；`.gitignore` 加 `ops-center/wrangler.jsonc` 於實作時做，不動。維運設計與 MCP 設計的其他章節由別的同步作業處理。

**o3c 同步（2026-12-09）：** `docs/manual.md` §23.7 改名為「維運中心（匿名回報、新版本、事件推送）」並加雲端版段落、事件詳細的「已回報廠商」；`docs/deploy.md` 加 `OpsCenter__IngestUrl`／`PushKeyId`／`PushKey`、維運中心 secret `OPS_CENTER_KEY_SEALING_KEY`、「雲端實例的推送設定」「雲端實例的寄信設定」（Resend SMTP 2587）；`site/` 不改（雲端版還沒有客戶，官網沒有寫到推送）。

（以下為當時列出的清單，保留作為對照）

- **維運設計 `2026-11-11-ops-observability-design.md`**
  - §4.2：Cloudflare 免費額度數字改成 §3.3（D1 單庫 500 MB、帳號 5 GB；cron 當成計入請求數，「⚠️ 未查證」結案）；B21「獨立 Worker 與 D1 被灌爆時只停匿名收件」改成「資料分開、額度仍共用，對策見 O3 設計 §9.3」；匿名白名單表拿掉「正規化後的訊息」、加 `label`、時間截到整點，指向 O3 §7.2；新版本查詢「只送版本號、不送安裝識別碼」改成「不帶任何參數」；容量推算改指向 O3 §9。
  - §4.1「告警通道：雲端版由維運中心代寄（U1）」、§7 兩版差異表「告警通道」列：改成雲端實例自己的寄信設定（Resend SMTP 2587）＋維運中心只通知廠商（O3-T13）。
  - §9：O3 列加細部設計連結；O3 驗收改指向 O3 §24。
  - §11：`ops.telemetrySentLogRetentionDays` 改名 `ops.centerSentLogRetentionDays`；新增 `ops.telemetryIntervalMinutes`、`ops.centerPushMinutes`；維運中心設定的出廠值改指向 O3 §16.3（匿名收件限流由「每 IP 每分鐘 10、每安裝每日 200」改為 O3 的值）。
  - §12：安全一節加 O3 §17 的增補指向。
  - §14 U1、U12：補「O3 已依此實作／改為 O3-T13、O3-U5」。
  - §15 第 12 條：專用帳號已裁決（11-21），改寫成「帳號內自我共用」並指向 O3 §9.3。
  - §17.1「OpenTelemetry 留給 O3」：改「不排」（O3-T15）。
  - §17.2.2 處理者標示「O3 上線後改成已回報廠商」：改指向 O3 §12.5 的條件。
- **帳號安全設計 `2026-11-21-account-security-design.md`**：T18 結案（Render 免費擋 25／465／587 已查證；雲端版用 Resend SMTP 2587）；§14 開關表「雲端版」列與 §16 第 4 點同步。
- **安裝版設計 `2026-11-26-installer-design.md`**：D-12 補「O3 已加精靈步驟（O3 §12.7）」；D-03 步驟清單加第 5.5 步；驗收加一條精靈回報步驟（對應 O3-AC28）。
- **MCP 設計 `2026-11-11-mcp-server-design.md`**：§5.6、§17 第 5 點補「轉送點在 O4 的 `fw-ops-relay`，權杖用 O3 的密封工具存 D1」；§5.6「政策頁只在雲端版顯示」改指向 `PolicyDefinition.Edition`（O3-T18）。
- **`docs/roadmap.md`**：O3 列內容改成 o3a、o3b、o3c 三子段，狀態「未開始（等帳號；設計已寫 2026-12-05）」，相關設計加本文件連結。
- **`docs/feature.md`**「核心平台：維運與監控」O3 那一行：補設計連結與子段摘要；說明「雲端版全量事件與每分鐘探測」改成「雲端版事件快照推送與外部探測」。
- **`docs/manual.md`**、**`docs/deploy.md`**、**官網 `site/`**：上線時照 §13.5 改（不是設計階段改）。
- **`.gitignore`**：加 `ops-center/wrangler.jsonc`（實作時）。

## 24. 驗收

標籤：`[oc]` 維運中心自動測試（vitest，Workers 執行環境）；`[api]` 產品後端自動測試（雙跑標 PG）；`[ui]` 前端自動測試或走查；`[ci]` workflow；`[manual]` 人工實測。

### O3-AC01 Demo 掛掉推播 [manual]
#### 前置條件
o3a 已部署；探測目標 Demo、間隔出廠 60 分鐘；廠商 Telegram 已設定。
#### 步驟
在 Demo 所在平台的後台暫停 Demo 服務；記下時間。
#### 預期
下一次輪到 Demo 的探測後 1 分鐘內（含 20 秒重試），手機收到「探測失敗」推播；廠商信箱同時收到信；控制台探測分頁顯示 `down` 與持續時間。間隔出廠 60 分鐘，所以正式情境下掛掉最多晚約一小時才推播（O3-U5 的代價）；驗收時把間隔改成 1 分鐘（維運設計 §9 O3 驗收），並確認控制台改完間隔、下一輪就依新間隔探測。

### O3-AC02 恢復推播 [manual]
#### 前置條件
O3-AC01 之後。
#### 步驟
恢復 Demo 服務。
#### 預期
恢復後第一次探測成功即收到「恢復」推播，寫出掛了多久，並回覆原推播；之間的每一輪失敗都沒有再推播。

### O3-AC03 偶發失敗不推播 [oc]
#### 步驟
以替身讓目標第一次回 503、20 秒後回 200。
#### 預期
狀態維持 `up`，沒有推播佇列列；`probe_target` 的狀態欄沒有寫入（o3a 實作：探測狀態放在 `probe_target`，沒有另開 `probe_state` 表）。

### O3-AC04 寫入只在狀態改變與樣本時點 [oc]
#### 步驟
目標連續成功 60 分鐘（每分鐘探測）。
#### 預期
`probe_sample` 12 列（每 5 分鐘一列），`probe_target` 狀態列 0 次更新；D1 寫入計數（測試以包裝的 D1 計算 `INSERT`／`UPDATE`／`DELETE` 影響列數）不超過 24。

### O3-AC05 通道失敗互為備援與重試 [oc]
#### 步驟
Telegram 替身回 500、Email 替身正常；觸發一則探測失敗。
#### 預期
推播佇列的 Telegram 列依 1、5、15、60 分鐘重試；第 5 次失敗後標失敗，並改寄一封 Email「Telegram 推播失敗」；`channel_state` 記連續失敗次數；之後 Telegram 成功一次就清零。

### O3-AC06 每小時上限與摘要 [oc]
#### 步驟
一小時內觸發 40 則 Telegram 推播（上限 30）。
#### 預期
送出 30 則，其餘 10 則併入下一個整點的一則摘要「過去一小時另有 10 則」。

### O3-AC07 每日心跳 [oc]
#### 步驟
手動觸發每日 cron。
#### 預期
送出一則 `disable_notification: true` 的 Telegram，內容有目標數、實例數、昨天的推播數、新事件數、匿名回報份數、D1 寫入估計（o3a 只有目標數、推播數與 D1 寫入估計；實例與新事件由 o3c、匿名回報份數由 o3b 加進心跳）；同一輪清掉超過保留天數的列（每批 500）。

### O3-AC08 GitHub 看門狗 [ci][manual]
#### 步驟
把 `fw-ops-ingest` 的 cron 停用（或讓 `/health` 回 503），手動觸發 `ops-center-watchdog.yml` 兩次；再恢復，觸發一次。
#### 預期
第一次 job 失敗並推「維運中心沒有回應」；第二次 job 失敗但不再推；恢復後那次推「維運中心恢復」。推播是從 GitHub 送出（Cloudflare 端沒有對應的推播佇列列）。

### O3-AC09 控制台沒登入被拒 [oc]
#### 步驟
各打一次 `GET /api/overview`：不帶 cookie、帶隨機 32 位元組的 `__Host-fw_console`、帶 D1 裡某列 `id_hash` 本身當 cookie 值、帶已超過絕對效期的 session。
#### 預期
四次都 401（最後一次回 `sessionExpired` 並清 cookie），沒有任何 D1 讀取以外的副作用；靜態資源（登入頁）不帶 cookie 也能載入，內容不含任何 D1 資料。

### O3-AC10 雲端推送端到端 [manual]
#### 前置條件
o3c 已部署；本機實例 `Ops:Edition=Cloud`、推送金鑰已設；控制台已建實例 `c-test`。
#### 步驟
在本機實例讓一個 API 丟未處理例外。
#### 預期
一分鐘內控制台「事件」出現這件產品缺陷、歷程有 `opened`；手機收到推播；本機監控頁事件詳細的處理者顯示「已回報廠商」；「維運中心」分頁最近送出內容有這一份快照，點開看得到原文。

### O3-AC11 簽章錯誤被拒 [oc]
#### 步驟
分別送：缺 `X-FW-Signature`、簽章錯一個字元、`keyId` 不存在、body 改一個字元但簽章不變。
#### 預期
依序 400 `badRequest`、401 `badSignature`、401 `unknownKey`、401 `badSignature`；`incident` 與 `instance` 都沒有寫入。

### O3-AC12 時鐘差 [oc][api]
#### 步驟
時間戳比維運中心早 301 秒送一份；產品端以手動時鐘讓本機時間快 10 分鐘跑一輪推送。
#### 預期
維運中心回 401 `clockSkew` 與 `X-FW-Server-Time`；產品記 Warning 帶時鐘差，分頁顯示「推送被拒：本機時鐘差約 600 秒」。

### O3-AC13 舊快照重放 [oc]
#### 步驟
先送快照 B（事件 X 已結案），再重送更早的快照 A（事件 X 未結）。
#### 預期
A 回 409 `staleSnapshot`，事件 X 維持已結案、沒有推播。

### O3-AC14 金鑰輪替與撤銷 [oc]
#### 步驟
為實例新增第二把金鑰；分別用舊、新金鑰推送；撤銷舊金鑰後再用舊金鑰推送。
#### 預期
輪替期間兩把都 200；撤銷後舊金鑰 401 `keyRevoked`；D1 裡兩把金鑰都是密文（測試以不知道 `KEY_SEALING_KEY` 的讀取確認不含原金鑰的 base64）。

### O3-AC15 推送不含原文 [api]
#### 前置條件
一個 API 丟例外，訊息是 `客戶 王小明 token=abc123 fwp_0123456789abcdef 無法出貨`（維運設計 B09 同一句）。
#### 步驟
等收件匣寫入事件，跑一輪 `ops.centerpush`（替身 client 收下 body）。
#### 預期
快照原文與 `Dynamic_OpsCenterSentLog.PayloadJson` 完全不含 `王小明`、`abc123`、`fwp_`、`無法出貨`；快照通過 `push.v1.schema.json`。PG 雙跑。

### O3-AC16 快照沒變只寫心跳 [oc]
#### 步驟
同一份快照連續送 20 次，間隔 1 分鐘（手動時鐘）。
#### 預期
第一次寫事件；其後 `incident` 0 寫入，`instance` 心跳只在第 10、20 分鐘各寫一次；產品端「最近送出內容」只有第一份。

### O3-AC17 推送中斷與探測掛掉的抑制 [oc]
#### 步驟
實例 A 停止推送 11 分鐘、探測正常；實例 B 停止推送 11 分鐘、探測也掛掉。
#### 預期
A 收到「推送中斷」推播；B 只有「探測失敗」，沒有「推送中斷」；兩者恢復時各推一次恢復。

### O3-AC18 回歸提高一級 [oc]
#### 步驟
已結案的警告事件在下一份快照重新出現（產品標回歸）；再把設定 `notify.regressionRaise` 關掉重做一次。
#### 預期
開著時維運中心的事件嚴重度為嚴重、推播標「回歸」；關掉時維持警告。

### O3-AC19 地端不推送 [api]
#### 步驟
`Ops:Edition=OnPrem`、但推送金鑰與網址都設，跑 `ops.centerpush`。
#### 預期
工作回 `Skipped`，替身 client 沒有收到任何呼叫；啟動 log 有 Warning「OnPrem 不推送事件」。

### O3-AC20 匿名回報白名單與原文紀錄 [api][ui]
#### 前置條件
地端版；一件伺服器 500 產品缺陷、一件前端錯誤、一件客戶設定事件、一件基礎設施事件。
#### 步驟
跑 `ops.telemetry`（同意已是 `wizard`）。
#### 預期
送出的 `items` 只有前兩件；每件只有 §7.2 的欄位，沒有 `normalizedMessage`、`moduleKey`；時間截到整點；`installationId` 是 UUID 且不等於 `system.instanceId`；送出前紀錄已寫 `sending`、送完改 `accepted`；「維運中心」分頁點開那一筆看到的 JSON 和送出的 body 一字不差。PG 雙跑。

### O3-AC21 關掉回報、只留新版本 [api]
#### 步驟
`ops.telemetryEnabled` 否、`ops.updateCheckEnabled` 是，跑一輪。
#### 預期
沒有 `POST /v1/telemetry`；`GET /v1/releases` 沒有任何查詢字串與自訂標頭（只有固定的 User-Agent）；紀錄只有一筆 `updateCheck`。

### O3-AC22 匿名收件拒收不合格內容 [oc]
#### 步驟
送：多一個欄位 `message`、`installationId` 不是 UUID、`label` 是 `customer`、`items` 21 件、`exceptionType` 含空白、body 17 KB。
#### 預期
前五種 400 `invalidPayload`（回欄位路徑），最後一種 413；全部沒有 D1 寫入。`shared/ops-center/cases/` 的同一批不合格案例在產品端的 schema 驗證也被擋下。

### O3-AC23 限流不影響推送 [oc]
#### 步驟
同一 IP 一分鐘內送 15 份匿名回報；同時有一個雲端實例推送。
#### 預期
第 11 份起 429 `rateLimited`、`Retry-After: 60`，被擋的請求沒有 D1 寫入；雲端推送全部 200（維運設計 §9 O3 驗收）。

### O3-AC24 每安裝與全帳號每日上限 [oc][api]
#### 步驟
同一安裝一天送 25 份；另把 `anon.maxReportsPerDay` 設 100、送到第 101 份。產品端收到 503 時看下一輪。
#### 預期
第 25 份 429；第 101 份 503 `quotaExceeded`、`Retry-After` 到 UTC 午夜；產品記下 `opsCenter.retryAfterUtc`，在那之前的輪次不送回報（新版本查詢照送）。

### O3-AC25 跨安裝聚合與推播 [oc]
#### 步驟
同一指紋依序由安裝 A（`label` null）、A 再送一次（累計次數增加）、B、C（null）、D（`demo`）回報。
#### 預期
A 第一次時推「新指紋」一次；A 第二次只加增量次數；C 進來時受影響安裝數 3，推「擴散」一次；D 不計入安裝數也不推播；控制台依標籤篩選看得到 D。

### O3-AC26 新版本通知一次 [api][ui]
#### 前置條件
目前版本 1.2.0；版本清單有 1.2.1、1.3.0（安全修正）。
#### 步驟
跑兩輪 `ops.telemetry`。
#### 預期
第一輪寫 `opsCenter.latestRelease`（1.3.0、含安全修正），對系統管理員發一則 `opsUpdateAvailable`；第二輪不再發；監控總覽的版本卡標「有新版本 1.3.0」與紅色「含安全修正」。

### O3-AC27 開發版不比對 [api]
#### 步驟
版本為 `dev` 時跑一輪。
#### 預期
仍查版本清單（紀錄一筆），但不寫新版本、不通知；分頁顯示「開發版，不比對新版本」。

### O3-AC28 精靈的回報步驟 [api][ui]
#### 步驟
精靈走到「回報與更新」，取消匿名回報、保留新版本，完成；重啟後讀政策。另用舊格式（沒有這兩欄）的 `setup-pending.json` 啟動一次。
#### 預期
兩個勾選框預設勾、展開看得到白名單；完成後 `ops.telemetryEnabled` 否、`ops.updateCheckEnabled` 是、`opsCenter.telemetryConsent`＝`wizard`；舊格式照出廠值，不丟例外。精靈在 390、820、1366、1920 不橫捲。

### O3-AC29 升級上來的安裝等 24 小時 [api]
#### 步驟
既有資料庫（沒有 `opsCenter.telemetryConsent`）以 O3 版啟動；手動時鐘前進 23 小時跑一輪、再前進 2 小時跑一輪。
#### 預期
`ops.telemetry` 第一輪執行後（網址有設、回報開著）系統管理員收到一則說明通知；23 小時那輪沒有回報（新版本照查）；25 小時那輪送出回報，之後分頁狀態是「已告知」（`noticed`），照一般開啟狀態顯示。

### O3-AC30 政策依版別顯示 [api]
#### 步驟
雲端版 `GET system/policies`、`PUT system/policies/ops.telemetryEnabled`；地端版 `PUT system/policies/ops.centerPushMinutes`。
#### 預期
雲端版清單沒有三項地端政策、有 `ops.centerPushMinutes`；兩個 PUT 都 409 `policyNotApplicable`，值沒有寫入、沒有稽核列。

### O3-AC31 空系統 [api]
#### 步驟
不開任何應用程式的全新資料庫，分別以雲端、地端跑一輪推送與回報。
#### 預期
都正常完成（推送空的 `open[]`、地端沒有事件就不送回報但照查新版本），沒有例外。

### O3-AC32 「維運中心」分頁 [ui]
#### 步驟
地端（開、關、未設定網址、等待期中四種狀態）與雲端（正常、金鑰被撤銷兩種狀態）各開一次分頁；非系統管理員開 `/system/ops?tab=center`。
#### 預期
文字照 §13.1；雲端沒有開關；未設定時明寫不會送出；非管理員照監控頁既有行為被擋。四種寬度不橫捲、詳細的 JSON 區塊自己捲；淺色與深色各看一次；四語都有。

### O3-AC33 契約兩邊同一批案例 [oc][api][ci]
#### 步驟
`shared/ops-center/cases/` 的合法與不合法案例、`hmac-cases.json` 的測試向量，分別在產品（xUnit）與維運中心（vitest）跑。
#### 預期
兩邊結果一致；改其中一邊的欄位而沒改 schema，`gate.yml` 失敗。

### O3-AC34 D1 寫入在估算內 [manual]
#### 步驟
o3b 上線後連續 3 天，看 Cloudflare 後台 D1 的每日寫入列數。
#### 預期
研發期每日不超過 §9.2 估算的 2 倍（約 3,000 列；o3d 依合計約 1,500 列重算。2026-12-08 曾依合計約 1,150 列更正為 2,300，原寫 4,200 與當時合計 1,100 也不符）；超過就回頭查是哪張表。

### O3-AC35 處理者標示 [api]
#### 步驟
雲端版：最近推送成功 5 分鐘前、15 分鐘前各看一次產品缺陷事件的處理者；地端版：回報開著、事件在水位之前與之後各看一次。
#### 預期
雲端 5 分鐘前「已回報廠商」、15 分鐘前回到原文字；地端水位之前「已匿名回報廠商…」、之後是原文字。

### O3-AC36 送出紀錄保留 [api]
#### 步驟
放 31 天前與 29 天前的紀錄各一筆，跑 `ops.upkeep`。
#### 預期
31 天前的刪掉、29 天前的留著；保留政策改成 7 天後再跑，29 天前的也刪掉。PG 雙跑。

### O3-AC37 發版登記 [oc][ci]
#### 步驟
以正確的發版金鑰 POST `/v1/admin/releases`（tag 註解含 `[security]`）；再以錯的金鑰送一次。
#### 預期
第一次寫入版本並標安全修正，`GET /v1/releases` 看得到；第二次 401、沒有寫入。`release.yml` 在維運中心不可用時以警告結束這一步、不讓發版失敗。

### O3-AC38 migration 一致性 [api]
#### 步驟
套 `OpsCenterClient` migration。
#### 預期
`Dynamic_OpsCenterSentLog` 與 `Dynamic_OpsIncident.Frames` 存在；`MigrationConsistencyTests` 兩個 provider 都沒有待產生的變更；PostgreSQL 樣板資料庫套 migration 成功。

### O3-AC39 控制台登入成功 [oc][manual]
#### 前置條件
`TELEGRAM_BOT_TOKEN`、`TELEGRAM_CHAT_ID`、`CONSOLE_SESSION_KEY` 都有值；Telegram 用替身（`[manual]` 用真的 bot）。
#### 步驟
帶 `X-FW-Console: 1` 送 `POST /api/login/code`，body 夾帶 `{ "chat_id": "999", "email": "x@example.com" }`；從替身收到的訊息取碼，以小寫加空白輸入 `POST /api/login/verify`；再打 `GET /api/overview`。
#### 預期
送碼回 202 `{ sent: "telegram" }`、設 `__Host-fw_login`；替身只收到一次呼叫，`chat_id` 等於 `TELEGRAM_CHAT_ID`（body 夾帶的值被忽略）；回應、Workers log、`console_audit` 都不含碼；`console_login` 的 `code_mac` 不等於碼的純 SHA-256。驗證回 204，`Set-Cookie` 有 `__Host-fw_console`，屬性含 HttpOnly、Secure、SameSite=Strict、Path=/、沒有 Domain；`console_session` 存的不是 cookie 值本身；稽核有 `login.codeRequested`、`login.success`（`actor`＝`vendor`、`session_ref` 為 8 碼）；替身另收到一則 `disable_notification: true` 的「已登入」。`/api/overview` 200。`[manual]`：在 390 與 1366 寬度各登入一次，手機確實收到碼。

### O3-AC40 錯碼與次數用完作廢 [oc]
#### 步驟
取得一組碼後，連續送 5 次錯碼，再送正確的碼；另以 10 個並行請求對新的一組碼送錯碼。
#### 預期
前 5 次都 401 `codeInvalid`、稽核 5 列 `login.failed`；第 5 次後狀態 `voided`、稽核 `login.codeVoided`、替身收到一則一般（不靜音）推播；之後送正確碼仍 401。並行那組 `attempts` 最後等於 5，不超過上限。送 `ABC`（格式不對）回 400 `codeFormat`、`attempts` 不變。

### O3-AC41 登入碼過期 [oc]
#### 步驟
取得碼後手動時鐘前進 5 分 1 秒再輸入正確碼；把 `console.loginCodeTtlMinutes` 改成 10 後重新要一組碼，前進 6 分鐘再輸入。
#### 預期
第一次 401 `codeInvalid`、稽核原因 `expired`；改成 10 分鐘後那組在 6 分鐘時成功，挑戰 cookie 的 `Max-Age` 為 600。

### O3-AC42 重放與換挑戰 [oc]
#### 步驟
(a) 用成功過的碼與同一個挑戰 cookie 再驗一次；(b) 對同一組碼以兩個並行請求送正確碼；(c) 瀏覽器 A 要碼，瀏覽器 B（沒有 A 的挑戰 cookie）自己也要一組，用 A 的碼配 B 的挑戰驗證；(d) 要第一組碼，等間隔過後要第二組，用第一組的碼驗證。
#### 預期
(a) 401；(b) 恰好一個 204、一個 401，只新增一列 session；(c) 401（碼綁挑戰）；(d) 401，第一組狀態 `superseded`。

### O3-AC43 發碼頻率與每小時上限 [oc]
#### 步驟
60 秒內送兩次 `POST /api/login/code`；接著每 61 秒送一次直到第 6 次；兩個並行請求同時要碼。
#### 預期
60 秒內第二次 429 `codeTooSoon`、帶 `Retry-After`、沒有新增 `console_login` 列；第 6 次 429 `codeHourlyLimit`、`Retry-After` 到第一組滿 60 分鐘、稽核 `login.rateLimited` 與一般推播各一次（再撞一次不再推）；並行那次只成功一個。已登入的 session 照常可用。

### O3-AC44 設定不全 fail closed [oc]
#### 步驟
分別讓 `TELEGRAM_BOT_TOKEN` 空、`TELEGRAM_CHAT_ID` 空、`CONSOLE_SESSION_KEY` 空、`CONSOLE_SESSION_KEY` 只有 16 位元組，各打 `POST /api/login/code`、`POST /api/login/verify`，以及帶原本有效 session 的 `GET /api/overview`；另讓廠商設定的 D1 讀取丟錯再要碼。
#### 預期
登入端點都 503 `loginNotConfigured`（D1 讀取錯誤那次 503），沒有呼叫 Telegram、沒有寫 `console_login`；`/api/overview` 都 401。

### O3-AC45 CSRF 被擋 [oc]
#### 步驟
帶有效 session 對一支寫入 API（例如改設定）與 `POST /api/logout-all`：不帶 `X-FW-Console`；帶標頭但 `Origin` 是 `https://evil.example`；帶標頭與正確 `Origin`。另對 `/api/*` 送 `OPTIONS` 預檢。
#### 預期
前兩種 403 `csrf`、沒有寫入；第三種成功；`OPTIONS` 回應沒有任何 `Access-Control-Allow-*` 標頭。

### O3-AC46 登出、全部登出與閒置逾時 [oc]
#### 步驟
登入兩個 session A、B；A 打 `/api/logout` 後再用 A 打 `/api/overview`；重新登入 A，B 打 `/api/logout-all` 後 A、B 各打一次；再登入一個 session，手動時鐘前進 121 分鐘不打 API 後打一次；另一個 session 每 30 分鐘打一次、連續 25 小時；最後換 `CONSOLE_SESSION_KEY` 後用仍有效的 session 打一次。
#### 預期
登出後 A 401、cookie 被清；全部登出後 A、B 都 401，`console_session` 為空、稽核 `logout.all`；閒置 121 分鐘 401 `sessionExpired`；持續使用的在第 24 小時後 401；換金鑰後 401。`last_seen_utc` 在每 30 分鐘的請求之間只在距上次寫入超過 5 分鐘時更新。

### O3-AC47 Telegram 送不出登入碼 [oc]
#### 步驟
Telegram 替身回 500：(a) `CONSOLE_LOGIN_EMAIL_FALLBACK` 未設；(b) 設 `on`、Resend 替身正常；(c) 設 `on` 但 `VENDOR_ALERT_EMAIL` 空。
#### 預期
(a) 502 `codeNotSent`、列狀態 `sendFailed`、稽核 `login.codeSendFailed`、回應不含碼；(b) 202 `{ sent: "email" }`，Resend 替身只收到一封、收件者等於 `VENDOR_ALERT_EMAIL`；(c) 同 (a)，總覽顯示「Email 備援已開但未設定」。三種情況都算進每小時上限。
