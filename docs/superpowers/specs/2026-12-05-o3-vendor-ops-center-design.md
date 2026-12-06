# O3 設計：廠商維運中心（Cloudflare Workers＋D1）、外部探測、匿名回報與新版本通知、告警推播

> 起草 2026-12-05（subagent 起草）｜路線段 O3｜核對基準 main `b80efdd2b`
> 前置：[維運與觀測](2026-11-11-ops-observability-design.md)（下稱「維運設計」；總體 §4.2 B 層、§4.3 C 層、§9 分段與 O3 驗收、§11 政策、§12 可寫死、§14–§16 主控判斷與 C1–C7；O1 細部 §10、O2 細部 §17 已上線）、[一鍵安裝版](2026-11-26-installer-design.md)（D-12 精靈詢問匿名回報）、[帳號安全](2026-11-21-account-security-design.md)（T18 雲端版寄信）、[MCP server](2026-11-11-mcp-server-design.md)（§5.6 維運服務帳號、§17 轉送點）、[產品內備份](2026-11-21-backup-design.md)（§7.2、§7.3 雲端隔離儲存 bk2）
> 狀態：草稿。本文件只寫設計，不改程式。深度比照維運設計 §17（O2）。
> 標記：「使用者裁決」是使用者拍板的（出處寫在句中）；「主控裁決」是 domain-advisor 分流判為不必問使用者、由主控定案（2026-12-05）；「待使用者裁決」是尚未問使用者、設計照推薦先寫但不當定案；「⚠️ 外部事實待查證」是理由用到外部法規或他牌做法、尚未對官方來源查證，不當定論；每題的裁決狀態在使用者行為類表的「裁決」欄（彙整在 §16.1）；「技術決定」是本文件直接決定的技術做法，彙整在 §16.2。O3 的決定編號 O3-U?（使用者行為類）、O3-T?（技術類）；驗收編號 O3-AC??。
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
| Cloudflare Access 保護 workers.dev | Worker 設定頁可一鍵開；要先啟用 Zero Trust；也可在程式驗 Access JWT | /workers/configuration/cloudflare-access |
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
- **公開不是問題**：安全不靠程式碼保密。所有機密（Telegram token、郵件 API key、推送金鑰、Access 設定、Cloudflare 帳號 ID 與 D1 資料庫 ID）只放 wrangler secrets 與 GitHub Actions secrets，repo 只有範例設定檔。外洩掃描照常涵蓋 `ops-center/`。
- **CI 免費**：公開 repo 的 GitHub Actions 不限分鐘；私有 repo 要算額度。
- 代價：維運中心的端點路徑與驗證規則是公開的，攻擊者知道要打哪裡。對策是 HMAC、限流與每日上限（§5、§7.4），不靠隱藏。使用者日後要閉源，整個 `ops-center/` 搬去私有 repo，契約案例留在 `shared/` 用 git submodule 或複製，約半天。

repo 內的落點：

```
ops-center/
  package.json            # bun；wrangler、vitest、@cloudflare/vitest-pool-workers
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
 │ fw-ops-console（Cloudflare Access 保護）  │──> 廠商瀏覽器
 │ 控制台 API＋靜態資源                      │
 └──────────────────────────────────────────┘
 推播：Telegram Bot API（主）、Resend HTTP API（寄給廠商信箱）
```

- **為什麼三個 Worker**：公開端點（匿名）、有簽章的端點、要登入的控制台三種信任等級分開部署。控制台整個 Worker 套 Cloudflare Access，推送端點不能套（產品不會過 Access）；公開端點關掉 Workers Logs，不留來源 IP（§14）。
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

快照格式 `fw.push.v1`（契約全文在 `shared/ops-center/push.v1.schema.json`；`additionalProperties: false`，多一個欄位維運中心就拒收）：

| 欄位 | 內容 | 來源 |
|---|---|---|
| `schema` | 固定 `fw.push.v1` | |
| `generatedUtc` | 組快照的時間（毫秒精度） | 應用程式時鐘 |
| `instance.version`、`instance.commit` | 版本、commit | `IOpsEnvironment` |
| `instance.database` | `sqlite`／`postgres` | `IDatabaseInfo.Provider` |
| `health.overall` | `ok`、`warning`、`critical` | 監控總覽同一個計算 |
| `health.checks[]` | `code`、`status`（不含數值） | `Dynamic_HealthCheck` 目前投影 |
| `open[]` | 未結（開啟、已確認）的事件，每件下列欄位 | `Dynamic_OpsIncident` |
| `open[].id`、`fingerprint`、`fingerprintVersion` | 產品端事件編號與指紋 | |
| `open[].source`、`category`、`severity`、`status` | 列舉值，照 `OpsIncident.cs` 的四個 enum 轉 camelCase | |
| `open[].code` | 例外型別全名、檢查代碼或錯誤碼 | `Code` |
| `open[].titleKey`、`titleParams` | 標題代碼與白名單參數（維運設計 §17.2.2 的表） | `TitleKey`、`TitleParamsJson` |
| `open[].moduleKey`、`ruleKind`、`ruleId`、`route` | C2 允許的四項；`route` 是樣板 | |
| `open[].count`、`firstSeenUtc`、`lastSeenUtc`、`firstVersion`、`lastVersion`、`lastRequestId`、`regression`、`reopenCount` | | |
| `openTruncated` | 沒放進來的未結事件數 | |
| `resolved[]` | 上次成功推送後結案的事件：`fingerprint`、`resolvedUtc`、`reason`（上限 200，超過的下一輪再送） | `ResolvedUtc` 大於水位 `opsCenter.pushedThroughUtc` |
| `snapshotHash` | `open` 與 `health` 正規化後的 SHA-256（十六進位），維運中心拿來判斷「沒變」 | |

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

1. 三個標頭都在、body 不超過 64 KB（技術限制），否則 400 `badRequest`／413 `tooLarge`。
2. 時間戳與維運中心時鐘相差不超過 300 秒，否則 401 `clockSkew`，回應帶 `X-FW-Server-Time`（產品據此記 Warning「時鐘差 N 秒」）。
3. 依 `keyId` 找金鑰：不存在 401 `unknownKey`；已撤銷 401 `keyRevoked`。
4. `crypto.subtle.verify` 驗 HMAC（常數時間比對），失敗 401 `badSignature`。
5. 驗 JSON 格式（契約），失敗 400 `invalidPayload`，回第一個不合格的欄位路徑。
6. **防重放**：`generatedUtc` 早於這個實例記下的 `last_generated_utc` 時回 409 `staleSnapshot`、不改狀態。同一份快照重送（雜湊相同）視為心跳。不另存 nonce（要多一張每次都寫的表；快照本身冪等，重放舊快照的唯一危害「讓已結案的事件復活」由這一步擋下）。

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

1. 讀這個實例的 `last_snapshot_hash`。相同 → 只更新心跳（若上次寫入心跳超過 `push.heartbeatWriteMinutes`，出廠 10 分鐘），回 200 `unchanged`。
2. 不同 → 讀這個實例目前所有未結的 `incident` 列（以 `(instance_id, fingerprint)` 為主鍵，一個指紋一列，和產品端同規則）。
3. 逐件比對，決定轉換：

| 情況 | 轉換 | 推播 |
|---|---|---|
| 快照有、維運中心沒有這個指紋 | `opened` | 依 §6.5 規則 |
| 快照有、維運中心是已結案 | `regressed`（重開，標回歸） | 依規則；廠商設定 `notify.regressionRaise`（出廠開，維運設計 B33）時嚴重度提高一級 |
| 快照有、嚴重度比維運中心記的高 | `escalated` | 依規則 |
| 快照有、嚴重度降低 | `deescalated` | 不推 |
| 快照有、次數或時間變了 | `updated` | 不推 |
| `resolved[]` 有 | `resolved` | 只有原本推播過的事件才推「已結案」，同一則訊息回覆原推播（Telegram `reply_parameters`） |
| 維運中心記為未結、快照沒有、`resolved[]` 也沒有，而且 `openTruncated` 為 0 | `vanished`：記為結案、原因 `missingFromSnapshot`（產品端資料被清或還原） | 不推 |

4. 這些寫入與推播佇列的列放在同一個 `db.batch()`（D1 的批次是一個交易）；寫入失敗回 503，產品下一輪重送同一份快照。
5. 更新實例的 `last_snapshot_hash`、`last_generated_utc`、版本、心跳。

產品端的「已確認」只同步狀態，不影響維運中心的重複提醒；廠商在控制台的「確認」是維運中心自己的欄位（`vendor_ack_utc`），停止維運中心對這件事件的重複提醒（§6.5），不回寫產品。

### 5.5 產品端怎麼送

- `ops.centerpush` 工作每一輪：組快照 → 簽章 → POST `{IngestUrl}/v1/push`，逾時 15 秒（技術限制）。HTTP 呼叫不在任何交易裡（同 SMTP 的規則）。
- 結果寫回：成功把水位 `opsCenter.pushedThroughUtc` 推進到這份快照 `resolved[]` 的最大 `resolvedUtc`，記 `opsCenter.lastPushUtc`、`opsCenter.lastPushResult`（`Dynamic_SystemSetting`，不另開表）。
- 「最近送出內容」只記「快照有變的那一份」與失敗；快照沒變的成功心跳不記（否則每分鐘一列、內容都一樣）。
- 回應處理：

| 回應 | 產品端 | 監控頁顯示 |
|---|---|---|
| 200 `accepted`／`unchanged` | 推進水位 | 「推送正常」與最近成功時間 |
| 401 `clockSkew` | Warning log 帶時鐘差；下一輪再試 | 「推送被拒：本機時鐘差 N 秒」 |
| 401 `unknownKey`、`keyRevoked`、`badSignature` | Error log；照常每輪再試（換金鑰重新部署後自動恢復） | 「推送被拒：金鑰無效或已撤銷，請聯絡廠商」 |
| 400 `invalidPayload` | Error log 帶欄位路徑；開一件產品缺陷事件（`ops.title.centerPushRejected`，契約不一致就是產品缺陷） | 「推送格式被拒（產品問題）」 |
| 409 `staleSnapshot` | 當成功處理（時鐘倒退或重送） | 不顯示 |
| 413 | 不會發生（產品端先截斷到 200 件）；發生就同 400 | |
| 429、503、網路錯誤、逾時 | 下一輪再試，不加速 | 「維運中心暫時無法連線」與最近失敗時間 |

- 連續推送失敗**不**在產品內開事件或寄信（避免維運中心掛掉時每個雲端客戶都收到告警）；廠商由維運中心的「推送中斷」偵測得知（§6.3）。

## 6. 外部探測、推播與看門狗（o3a）

### 6.1 探測目標

- 目標存在 `ops_core.probe_target`，由廠商在控制台新增：網址（只收 https）、間隔（分鐘，空白＝廠商設定 `probe.defaultIntervalMinutes`，出廠 1）、可選地關聯到一個雲端實例。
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

5. 延遲樣本：只在分鐘數是 5 的倍數那一輪寫（`probe_sample`），每個目標每天最多 288 列；保留 7 天（維運設計 U3），每日彙總一列（次數、失敗數、最大與中位延遲、掛掉分鐘數）保留 90 天。

**單輪上限**（Workers 免費每次呼叫 50 個 subrequest，D1 查詢 50 次）：每輪最多探 20 個目標、重試 10 個、送 10 則推播，其餘 subrequest 留給 D1 與 Access。超過 20 個目標時把多出的排到下一分鐘並在控制台總覽顯示「探測排程已滿」。正式規模另議（§2 不做）。

### 6.3 推送逾時

- 每分鐘的 cron 看每個雲端實例的最後心跳；超過 `push.staleMinutes`（出廠 10 分鐘）沒收到推送就記 `stale` 並推播「推送中斷」，恢復時推「推送恢復」。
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
| 雲端事件：產品缺陷的新開、回歸 | ✓（嚴重度警告以上） | 嚴重才寄 |
| 雲端事件：基礎設施的新開、升級 | ✓（警告以上） | 嚴重才寄 |
| 雲端事件：安全（一律 L4，維運設計 §5.1） | ✓（每次都推） | ✓ |
| 雲端事件：客戶設定 | —（廠商在控制台看得到，不派 agent，維運設計 §5.1） | — |
| 匿名回報：新指紋、擴散到 `anon.spreadThreshold` 套 | ✓（靜音） | — |
| 維運中心自己的通道失敗（Telegram 連續失敗改寄 Email、Email 失敗改推 Telegram） | 互為備援 | 互為備援 |
| 每日心跳 | ✓（靜音） | — |
| agent 診斷完成（O4） | ✓（靜音） | — |
| agent 派工失敗（重試用完）、執行者離線（有等待中工作）、實例權杖被拒或將到期（O4 §8.8） | ✓ | — |
| Mac 清理失敗（O4 §8.8） | ✓ | ✓ |
| L3 修正 PR：可審、自動合併被收回、保護漂移（O5 §6.11 末段） | ✓（保護漂移另寄信） | 保護漂移才寄 |
| L3 修正 PR：CI 失敗關閉、逾期關閉、已合併、已自動合併（O5） | ✓（靜音） | — |
| L2 處置：成功（O6 §8.6） | ✓（靜音） | — |
| L2 處置：未完成轉人工（不符、沒效、上限、產品錯誤、客戶關閉）（O6 §8.6） | ✓ | 觸發事件嚴重才寄 |
| L2 處置：權杖被拒或沒設、複驗後完整性問題仍在（O6 §8.6） | ✓ | ✓ |

**推播內容**只有：實例名稱（廠商自己取的）、類別、嚴重度、標題（維運中心依 `titleKey`＋參數以繁中組字，組字表在 `ops-center/src/shared/titles.ts`，和產品的四語檔分開維護；不認得的代碼直接顯示代碼）、次數、版本、控制台連結。沒有客戶業務資料（C2；推送本來就沒有）。

**佇列與重試**：

- 每則推播先寫 `notify_outbox`（`dedupe_key` 唯一：`實例:指紋:轉換:重開次數`，探測用 `probe:目標:狀態:state_since`），同一輪立即嘗試送出；失敗照 1、5、15、60 分鐘重試，最多 5 次（沿用產品 `AlertLimits` 的節奏），由每分鐘的 cron 掃。
- 每小時上限：Telegram `notify.telegramMaxPerHour`（出廠 30）、Email `notify.emailMaxPerHour`（出廠 10）。超過的併進下一個整點的摘要「過去一小時另有 N 則」，和產品告警信的做法一樣。
- 嚴重事件沒有被廠商確認時，每 `notify.renotifyHours`（出廠 24）重推一次。
- 推送收件時就排佇列並送，不等 cron：推送請求本身還有 subrequest 額度。用 `ctx.waitUntil` 送，不拖慢回給產品的回應。

### 6.6 看門狗（維運設計 B22；技術決定 O3-T6）

維運中心自己掛了（程式錯、額度用完、帳號被停）時，用兩道從外面看：

1. **每日心跳**：每日 cron（UTC 00:05，台灣 08:05）推一則靜音 Telegram：「維運中心正常：監控 N 個目標、M 個雲端實例；昨天推播 X 則、新事件 Y 件、匿名回報 Z 份；D1 寫入估計 W 列（額度 10 萬）」。哪天早上沒收到就是出事了。
2. **GitHub Actions 每 10 分鐘探測**（`ops-center-watchdog.yml`，排程 `*/10 * * * *`）：
   - 打 `fw-ops-ingest` 的 `GET /health`。健康端點做一次 D1 讀取，回 `{ status, lastProbeSampleUtc }`；最後一筆探測樣本超過 15 分鐘（技術限制）表示 cron 沒在跑，算失敗。不另寫「cron 最後執行時間」（每分鐘一次寫入，§9）。
   - 失敗時，從 GitHub 直接呼叫 Telegram Bot API（bot token 與 chat id 放 GitHub secrets），**完全不經 Cloudflare**。
   - 去重：用 `gh run list` 讀這個 workflow 上一次的結論，只在「上次成功、這次失敗」時推「維運中心沒有回應」，「上次失敗、這次成功」時推「維運中心恢復」；job 本身以失敗結束，Actions 頁面看得到紅色。
   - 限制：GitHub 排程高負載時會延遲；公開 repo 60 天沒有活動會停用排程（這個 repo 每天都有 commit，風險低）。延遲與停用都列已知限制（§15）。

## 7. 地端匿名回報（o3b）

### 7.1 開關與同意

- 政策 `ops.telemetryEnabled`（匿名錯誤回報，出廠是）、`ops.updateCheckEnabled`（新版本通知，出廠是），只在地端版有效、只在地端版的政策頁顯示（§12.4）。兩個開關分開（維運設計 U6）。
- **安裝時詢問、預設勾選、可取消**（使用者 2026-11-11 裁決）：精靈加一步「回報與更新」（installer D-12 的位置，§12.7），兩個勾選框都預設勾。
- **沒經過精靈的地端安裝**（從 O3 以前的版本升上來、`docker run` 不走精靈、開發環境）從沒被問過：照政策出廠值「開」，但第一份回報要等系統先通知過管理員 24 小時（O3-U2 主控裁決）：
  - O3 版第一次啟動時，若 `opsCenter.telemetryConsent` 沒有值，對 `ops.alertRecipients`（出廠全部系統管理員）發一則站內通知「本系統會送出匿名錯誤回報（只含錯誤代碼與版本），24 小時後開始；可在 維運監控 → 維運中心 關閉」，記下通知時間。
  - 24 小時內不送回報；新版本查詢不受影響（不帶識別碼）。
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
| `items[].exceptionType` | 伺服器：例外型別全名；前端：JavaScript 內建錯誤名稱，其他一律 `Error` | `Code`；格式不合 `^[A-Za-z_][A-Za-z0-9_.]{0,199}$` 一律送 `Error` |
| `items[].titleKey` | `ops.title.serverError`／`ops.title.clientError` | |
| `items[].route` | 路由樣板（`{moduleKey}`、`:moduleKey` 這種占位，不含實際值） | `Route` |
| `items[].frames` | 產品程式碼的前三個呼叫框：伺服器 `DynamicModules.命名空間.類別.方法`，前端 `函式@檔名`（不含路徑與雜湊） | 新欄位 `OpsIncident.Frames`（§12.3） |
| `items[].count` | 累計次數 | `OccurrenceCount` |
| `items[].firstSeenHour`、`lastSeenHour` | 首次與最近時間，截到整點（UTC） | 截到整點降低用時間對出是誰的可能 |
| `items[].firstVersion`、`lastVersion` | | |

**不送**（和維運設計 §4.2 的表比較，O3 更嚴；O3-T8）：

- **正規化後的訊息**：維運設計 §4.2 的表列了，但 §17.10.3 已查明正規化不會移除未加引號的姓名與業務文字，送出就可能把記錄值帶出客戶環境，違背使用者 2026-11-11 裁決「只送錯誤特徵、版本、安裝識別碼」的本意。拿掉後，廠商靠例外型別、路由樣板與呼叫框診斷，訊息原文要客戶主動提供。
- **`moduleKey`、`ruleId`**：模組代碼是客戶自取的（可能就是業務名稱）。客戶設定類事件本來就不送。
- 來源 IP、使用者、瀏覽器、語系、request id、樣本、健康檢查數值。

產品端在送出前用同一份 JSON schema 驗一次（`shared/ops-center/` 的案例同時是產品的測試），不合格就不送、開一件產品缺陷事件。

### 7.3 什麼時候送

- 工作代碼 `ops.telemetry`，間隔政策 `ops.telemetryIntervalMinutes`（出廠 360，範圍 60–1440，只在地端版顯示）。
- 每一輪：
  1. 新版本查詢（若 `ops.updateCheckEnabled`；§8.2）。
  2. 匿名回報（若 `ops.telemetryEnabled`、同意等待期已過、`PublicUrl` 有值）：挑 `LastSeenUtc` 晚於水位 `opsCenter.telemetryReportedThroughUtc` 的產品缺陷事件；**沒有就不送**（大多數客戶大多數日子什麼都不送）。超過 20 件取最近的 20 件，其餘下一輪。
  3. 先把要送的 JSON 原文寫進「最近送出內容」（§12.3 `Dynamic_OpsCenterSentLog`，結果欄先記 `sending`），再送；送完把 HTTP 狀態與結果代碼寫回同一列。順序的理由：程式在送出途中當掉，原文也已經留下，「看得到送出的每一則原文」不會漏（使用者 2026-11-11 裁決）。
  4. 成功（202）把水位推進到這批事件的最大 `LastSeenUtc`。
- 回應處理：

| 回應 | 產品端 |
|---|---|
| 202 `accepted` | 推進水位 |
| 400 `invalidPayload` | 不推進水位也不重試同一批（避免每輪重送同一份壞資料）：水位照樣推進，記 Error log、開產品缺陷事件 `ops.title.telemetryRejected` |
| 429 `rateLimited`、503 `quotaExceeded` | 不推進水位，照回應的 `Retry-After` 在這之前不送 |
| 網路錯誤、逾時 | 下一輪再送 |

### 7.4 維運中心收件與限流

`fw-ops-public` 的 `POST /v1/telemetry`，依序：

1. body 上限 16 KB（技術限制），否則 413。
2. **來源 IP 限流**：Rate Limiting binding，每 IP 每 60 秒 10 次（部署設定，寫在 wrangler 設定裡，改要重新部署）。超過回 429 `rateLimited`、`Retry-After: 60`。**不寫 D1**，被擋的請求不吃寫入額度。IP 只用來當限流鍵，不存、不記 log。
3. 驗格式（契約）：多欄位、少欄位、型別錯、字串不合格式一律 400 `invalidPayload`。
4. **安裝識別碼限流**：同一個識別碼每 60 秒 2 次（binding），每日 `anon.maxReportsPerInstallPerDay` 份（出廠 24；計數在 `installation` 列上）。超過回 429。
5. **全帳號每日總量**：`anon_daily` 這一天已接受的份數達 `anon.maxReportsPerDay`（出廠 2,000）就回 503 `quotaExceeded`，`Retry-After` 到 UTC 午夜。2,000 份約 3 萬列寫入（§9.2），保住探測與推播的額度。
6. 寫入（一個 `db.batch()`）：更新或新增 `installation`；每件 `items[]` 更新 `anon_occurrence(fingerprint, installation_id)` 與 `anon_fingerprint` 的彙總（次數以「這份的累計－上次記的累計」算增量，累計變小時當成資料被清、以這份為準）；`anon_daily` 加一。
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
- **站內通知**一則，種類 `opsUpdateAvailable`，收件人照政策 `ops.alertRecipients`（出廠全部系統管理員）；**每個新版本只通知一次**（記 `opsCenter.notifiedVersion`）。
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
| 雲端推送心跳（每 10 分鐘） | 144／實例 | 2 個（本機驗收用） | 288 |
| 雲端事件轉換＋歷程＋索引 | 約 40／實例（每天 10 次轉換） | 2 | 80 |
| 推播佇列（新增、更新、清理） | 約 5／則 | 50 則 | 250 |
| 匿名回報（一份 3 件：安裝 2＋每件 4＋日計 1） | 約 15／份 | 20 套 × 每天 1 份（有錯才送） | 300 |
| 控制台設定與稽核 | | | 50 |
| **合計** | | | **約 1,100（額度 1%）** |

規模推估（同一個免費帳號）：

- 每個每分鐘探測的目標每天約 1,150 列（樣本最密仍是 5 分鐘一筆；Demo 間隔 60 分鐘，一天只約 100 列），每個雲端實例約 200 列：**50 個雲端實例加 50 個目標約 6.8 萬列**，加上匿名回報上限 3 萬列就超過 10 萬。所以雲端客戶到 30 套左右、或地端安裝到上千套時要換 Workers Paid（每月 5 美元，D1 改月額度），屬於「正式營運另議」（§2）。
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

每日 cron 分批清（每批 500 列，一個 `db.batch()`），一輪最多 10 批，沒清完明天繼續。

## 10. 留給 O4 的介面

- **MCP 轉送點**放在新的 Worker `fw-ops-relay`（O4 建），綁定 `ops_core`；agent 的 token 與各雲端實例的 MCP 權杖由 O4 加 migration 存進 `ops_core`，權杖用本段的密封工具（`src/shared/sealing.ts`，§5.3）密封。O3 不預建任何 O4 的表或欄位。
- **實例身分**：`ops_core.instance.id` 是全維運中心唯一的實例鍵（例 `c-001`），O4 的派工與轉送都用它對應到產品網址與權杖。
- **事件**：〔2026-12-05 依 O4-T10 改〕O4 的派工單位是**指紋**，同一指紋在多個實例出現只建一件、實例掛在 `agent_job_instance`（匿名也是 `fingerprint`；原寫 `(instance_id, fingerprint)`）；`incident.category` 已區分客戶設定、產品缺陷、基礎設施、安全，派工只取產品缺陷（維運設計 §5.1）。
- **cron**：剩 3 個給 O4–O6（帳號上限 5）。O4 的 `fw-ops-relay` 不用 cron（O4-T17）、O5 不另開、O6 用 1 個（`fw-ops-runbook`）。
- **`instance` 加欄**（O4 D1 `core/0003_agent.sql`）：`mcp_url`（產品 `/mcp` 完整網址）、`diag_state`（`ok`／`credentialRejected`／`diagnosticsDisabled`／`notConfigured`）、`diag_state_since`；另有 `instance_token`、`agent_runner`、`agent_job`、`agent_job_instance`、`agent_call` 五張表（O4 §8.1）。
- **總開關**：`ops.masterEnabled` 是維運中心總開關（O4 §8.7 登記，出廠開），關＝停掉所有派工、L2、L3；`agent.dispatchEnabled`、`l2.enabled`、`l3.enabled` 是它的子開關。
- **O5**：在同一個控制台加「修正 PR」「告警類型」兩個分頁，並用每分鐘與每日 cron 各一項工作，不另開 cron；推送權杖端點放 `fw-ops-relay`（O5 §6.7.2）。
- **O6**：ingest 在事件轉換的同一個 `db.batch()` 建處置（`remediation_run`），觸發比對用共用的 `src/shared/runbooks-match.ts`（O6 §8.5）；MCP client 共用 `src/shared/mcp-client.ts`（O4 §8.5）。
- **控制台**：O4 在同一個 `fw-ops-console` 加「派工」分頁，沿用 Access 與控制台稽核。
- **bk2**：雲端隔離備份儲存另開帳號，不和本段的 Cloudflare 帳號共用（使用者 2026-11-21 裁決）；維運中心不持有任何備份憑證（維運設計 §6「備份隔離」）。

## 11. 開帳號後要交的設定值

使用者開好三個帳號後，照下表交給實作者（輸入秘密的方式照全域規則：先複製再 `-w "$(pbpaste)"`，存完驗長度與前綴）。**repo 只放範例**，真值放 wrangler secrets 或 GitHub secrets。

| # | 設定 | 誰做 | 放哪 | 說明 |
|---|---|---|---|---|
| 1 | Cloudflare 專用帳號 | 使用者開 | — | 使用者 2026-11-21 裁決，不和其他站共用 |
| 2 | workers.dev 子網域名稱 | 使用者在帳號設定取名 | 決定三個 Worker 的網址 | 網址會寫進 `appsettings.json` 的 `OpsCenter:IngestUrl`、`OpsCenter:PublicUrl`（網域可以公開） |
| 3 | Cloudflare 帳號 ID | 使用者複製 | GitHub secret `CLOUDFLARE_ACCOUNT_ID` | 不進 repo |
| 4 | 部署用 API token | 使用者在 Cloudflare 建立（權限：Workers Scripts 編輯、D1 編輯；範圍只限這個帳號） | GitHub secret `CLOUDFLARE_API_TOKEN` | `ops-center.yml` 部署用 |
| 5 | 啟用 Zero Trust（免費）並在控制台 Worker 開 Access，政策只允許廠商的 Email | 使用者 | Access 的 team domain 與 application AUD → wrangler secrets `ACCESS_TEAM_DOMAIN`、`ACCESS_AUD` | Worker 另驗 JWT（§13.2） |
| 6 | D1 兩個資料庫 | 實作者以 API token 建（`ops_core`、`ops_anon`） | 資料庫 ID → GitHub secrets `D1_CORE_ID`、`D1_ANON_ID` | 部署腳本產生 `wrangler.jsonc` |
| 7 | Telegram bot | 使用者找 BotFather 建立 | bot token → wrangler secret `TELEGRAM_BOT_TOKEN`＋GitHub secret（看門狗用） | |
| 8 | 廠商的 Telegram 聊天 id | 使用者先對 bot 送 `/start`，實作者以 `getUpdates` 讀出 | wrangler secret `TELEGRAM_CHAT_ID`＋GitHub secret | 只推到這個聊天 |
| 9 | Resend 帳號 | 使用者開（帳號信箱＝廠商收告警的信箱） | — | 研發期不需網域 |
| 10 | Resend API key（只給「寄信」權限） | 使用者建立 | wrangler secret `RESEND_API_KEY`；收件信箱 → `VENDOR_ALERT_EMAIL` | 權限名稱以 Resend 後台為準（⚠️ 未驗證有沒有「只寄信」的權限選項）；訂閱授權的啟用服務若要共用同一個 Resend 帳號寄信，另發一把 key，不與本項共用（訂閱授權設計 §21） |
| 11 | 密封金鑰、發版金鑰 | 實作者以腳本產生 32 位元組亂數 | `KEY_SEALING_KEY`（wrangler secret）；`RELEASE_HMAC_KEY`（wrangler secret）＝GitHub secret `OPS_CENTER_RELEASE_KEY` | 不經使用者 |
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
- PayloadJson 長度：推送最多 200 件約 80 KB，PostgreSQL `text`、SQLite `TEXT` 都沒問題。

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

- 雲端版：推送有設定、最近一次成功在 10 分鐘內（技術限制）→「已回報廠商」。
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

1. **事件推送**卡：狀態（「正常」「維運中心暫時無法連線」「推送被拒：金鑰無效或已撤銷，請聯絡廠商」「推送被拒：本機時鐘差 N 秒」「未設定」）、最近成功與最近失敗、金鑰編號（不顯示金鑰）、說明「雲端版由廠商維運，推送只含事件代碼、類別、次數與版本，不含業務資料與錯誤原文」。沒有開關（O3-U4）。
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

- **登入**：Cloudflare Access（Zero Trust，政策只允許廠商 Email）。Worker 另驗 `Cf-Access-Jwt-Assertion`（`aud` 與 team domain 的公鑰），沒有或不合格回 403；`ACCESS_AUD` 沒設定時一律 403（fail closed）。
- **語言**：只做繁中（O3-T14：廠商內部工具，使用者只有一人；產品的四語規則管的是客戶看到的畫面）。
- **技術**：Vue 3＋Vite 打包成靜態資源，由 Worker 的 static assets 提供（靜態資源請求免費不限量）；API 在同一個 Worker 的 `/api/*`。主題跟隨系統的淺色／深色。
- **寫入都記控制台稽核**（`console_audit`：Access Email、動作、目標、摘要）。

分頁（依子段逐步長出來）：

| 分頁 | 內容 | 子段 |
|---|---|---|
| 總覽 | 探測目標上／下數、雲端實例推送狀態、未結事件（依嚴重度）、匿名新指紋（24 小時）、通道狀態（Telegram、Email 最近成功與失敗）、今日 D1 寫入估計、「探測排程已滿」等警示 | o3a 起 |
| 探測 | 目標清單（名稱、網址、間隔、狀態、持續多久、24 小時可用率、最近延遲）；新增、停用、刪除；詳細看 7 天樣本與 90 天每日彙總 | o3a |
| 設定 | 廠商設定（§16.3 的登記表：每項顯示出廠值與範圍，留空＝出廠）；「推播測試」Telegram 與 Email 各一鈕 | o3a |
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
- **種子**（建置 Demo 資料時寫入，標示為示範）：「最近送出內容」兩筆歷史：一筆 `accepted`、一筆 `rateLimited`（含 `Retry-After`），讓失敗分支一進去就看得到。
- **關閉分支**：訪客可以把開關關掉，下一輪就不送；Demo 每天重建時回到開啟。
- **未設定分支**：維運中心網址還沒寫進 `appsettings.json` 之前，Demo 顯示「未設定廠商維運中心網址」，這也是可示範的狀態。
- 新版本：Demo 映像的版本是排程建置注入的版號；有新版時照實顯示。不另種假的「新版本」（會和真的混在一起）。
- 雲端推送在 Demo 無可示範（Demo 不是雲端版）；由本機驗收（O3-AC10 起）。
- 精靈：Demo 不走精靈（installer「Demo：無可示範」），步驟以安裝版 e2e 驗。

### 13.5 手冊與官網

- 手冊 §23 加「23.6 維運中心（匿名回報、新版本、事件推送）」：兩版的畫面、送出內容、怎麼關、怎麼看原文、安裝識別碼的用途；§23.1 總覽卡的新版本提示；安裝章節加精靈的新步驟。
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
- **控制台**：Access＋程式內驗 JWT，兩道；控制台沒有任何能連回產品的功能（O4 之前）。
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
| O3-T19 | 維運中心測試用 vitest＋`@cloudflare/vitest-pool-workers`（Workers 執行環境、本機 D1）；部署由 `ops-center.yml` 在 main 改到 `ops-center/**` 且測試通過後跑，`wrangler.jsonc` 由 secrets 產生 | 和產品的 vitest 同一套工具；帳號與資料庫 ID 不進 repo |
| O3-T20 | 事件新加 `Frames` 欄，新開時寫入、不回填 | 匿名特徵要呼叫框；舊事件沒有原始 stack 的穩定解析，回填不值得 |

### 16.3 維運中心的設定登記（單一來源：`ops-center/src/shared/settings.ts`）

出廠值與範圍只寫在這一個登記處，D1 `setting` 表只存覆寫值，控制台從 API 讀（鐵則 2 的單一來源，比照產品 `PolicyCatalog`）。

| 代碼 | 說明 | 出廠 | 範圍 |
|---|---|---|---|
| `probe.defaultIntervalMinutes` | 目標沒填間隔時用 | 1 | 1–60 |
| `probe.timeoutMs` | 單次探測逾時 | 10000 | 2000–30000 |
| `probe.retrySeconds` | 失敗後同一輪重試的等待 | 20 | 5–40 |
| `push.staleMinutes` | 多久沒收到推送算中斷 | 10 | 3–120 |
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
| `retention.*` | §9.4 的六項；O4 加 `retention.agentJobs`（出廠 90 天）、O6 加 `retention.remediationDays`（出廠 90 天） | §9.4 | §9.4；30–365 |
| `ops.masterEnabled`、`agent.*`、`relay.maxCallsPerJob` | 維運中心總開關與 O4 的派工設定，共 15 項（O4 設計 §8.7 的表：`ops.masterEnabled`、`agent.dispatchEnabled`、`agent.minSeverity`、`agent.dispatchAnon`、`agent.dailyJobs`、`agent.maxTurns`、`agent.maxMinutes`、`agent.leaseMinutes`、`agent.maxAttempts`、`agent.jobMaxAgeHours`、`agent.rediagnoseDays`、`agent.runnerOfflineHours`、`agent.instanceTokenDays`、`relay.maxCallsPerJob`，加上上列 `retention.agentJobs`） | O4 §8.7 | O4 §8.7 |
| `l3.*` | L3 修正 PR 與自動合併的設定（12 項） | O5 §6.11 | O5 §6.11 |
| `l2.*` | L2 處置的設定（含 `l2.runbook.<id>.enabled`、`l2.suggestionMode` 等） | O6 §9 | O6 §9 |

IP 與安裝識別碼的每分鐘限流寫在 wrangler 設定（binding 的 `limit`、`period` 是部署時設定），改要重新部署；值寫在 `wrangler.example.jsonc` 與本節：IP 每 60 秒 10 次、安裝識別碼每 60 秒 2 次。

## 17. 可寫死清單（使用者看過）

**資料完整性**

- 推送以快照比對，`generatedUtc` 較舊的快照不改狀態（防重放）。
- 「最近送出內容」先寫原文再送出。
- 地端回報 400 被拒時推進水位、不重送同一批（避免無限重送）。
- 事件的 `Frames` 只在新開時寫。

**安全**

- `OnPrem` 一律不推送事件（維運設計 §12 已列）。
- 推送與發版登記一律 HMAC 簽章，時間窗 300 秒；金鑰密封存放、產品端只在部署 secret。
- 匿名回報欄位白名單與格式（§7.2），兩邊同一份 JSON schema；`label` 只收 `demo`、`dev`、`test`。
- 版本查詢不帶任何參數。
- 安裝識別碼隨機產生，不從硬體、網路、機器名稱推導，不沿用 `system.instanceId`。
- 對外 HTTP 只 https、不跟隨轉址。
- 公開端點不儲存 IP、不開 Workers Logs。
- 控制台 Access＋JWT 驗證，未設定時 fail closed。
- 推播只用代碼查表組字；標題參數過格式白名單。

**技術限制**

- 推送：逾時 15 秒、body 64 KB、未結事件與結案各最多 200 件。
- 匿名回報：body 16 KB、每份最多 20 件、時間截到整點；回報與查詢的最短間隔 60 分鐘（政策下限）。
- 「立即檢查」同一管理員 60 秒一次；「已回報廠商」看最近 10 分鐘內的推送成功。
- 呼叫框最多 3 個、每個 200 字。
- 維運中心：時間窗 300 秒；每輪最多探 20 個目標、重試 10 個、送 10 則推播；Telegram 文字截到 3500 字；清理每批 500 列、每日最多 10 批；看門狗 15 分鐘沒有探測樣本算 cron 停擺；GitHub 看門狗每 10 分鐘。
- 研發期使用 Cloudflare 免費額度（已知限制，§9.3）。

## 18. ERP 對照

這是平台維運能力，不屬於任何應用程式，不新增主檔、單據或模組；ERP 資料模型 §7 檢核 1–7 不適用。對照的是 ERP 產品本身的維運：

- **Odoo**：社群版的 publisher warranty 定期回報安裝資訊、取得通知，對應地端匿名回報與新版本通知；Odoo.sh 由廠商監控雲端實例，對應雲端推送與外部探測。差異：Formwright 的回報只送產品缺陷特徵，客戶看得到每一份原文、可以關。
- **SAP**：EarlyWatch Alert 由廠商遠端分析客戶系統，對應維運中心＋O4 的 L1 診斷；SAP 的 Support Package 通知對應新版本通知。
- **vtiger**：沒有內建回報；新版本靠客戶自己看官網。這正是安裝版客戶（沒有 IT）最容易漏掉安全更新的情境。
- 檢核 8（對照一般 ERP）如上；檢核 9（核心能力）：政策的版別過濾、對外 HTTP client 與送出紀錄都是平台機制，任何應用程式與空系統都用得到。

## 19. 切段

三個子段可各自上線，順序 o3a → o3b → o3c。全部等使用者開好帳號（§11 第 1–10 項）才開工。

| 子段 | 內容 | 前置 | migration | 上線後看得到 |
|---|---|---|---|---|
| **o3a** 維運中心骨架、探測、推播、看門狗 | `ops-center/` 專案、`fw-ops-ingest`（cron、`/health`）、`ops_core` schema 的探測與推播部分、Telegram 與 Resend 通道、設定登記、每日心跳、`ops-center.yml` 部署、`ops-center-watchdog.yml`；控制台的總覽、探測、設定三個分頁 | 帳號；O1 的 health | 產品無；D1 `core/0001` | Demo 掛掉，廠商手機收到推播 |
| **o3b** 地端匿名回報與新版本通知 | 產品：對外 HTTP client、`PolicyDefinition.Edition`、五項政策、`ops.telemetry` 工作、白名單組裝與 schema 驗證、`Frames` 欄、送出紀錄表、「維運中心」分頁（地端）、總覽新版本提示、站內通知種類、精靈步驟、升級客戶的通知與等待期、處理者標示（地端）；維運中心：`fw-ops-public`、`ops_anon` schema、限流、聚合與推播、版本清單與發版登記（`release.yml` 加一步）、控制台匿名回報與版本分頁；`shared/ops-center/` 的 telemetry 與 releases 契約、HMAC 測試向量 | o3a | 產品 `OpsCenterClient`（SQLite、PostgreSQL 各一支）；D1 `anon/0001` | 地端客戶看到送出原文與新版本；廠商看到跨安裝聚合 |
| **o3c** 雲端事件推送 | 產品：`ops.centerpush` 工作、快照組裝、HMAC 簽章、回應處理、「維運中心」分頁（雲端）、處理者標示（雲端）；維運中心：`/v1/push`、金鑰密封與輪替、快照比對、事件與歷程、推送逾時、控制台實例與事件分頁；push 契約；部署文件的雲端寄信設定（T18） | o3b（共用 HTTP client、送出紀錄表、HMAC） | 產品無（用 o3b 的表）；D1 `core/0002` | 本機雲端實例的事件出現在控制台並推播 |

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
10. **控制台的 CPU 10 ms**：JWT 驗證（RS256）與 D1 查詢理論上夠，未實測（§21）。

## 21. 未驗證（開工第一步實測）

- ⚠️ Rate Limiting binding 在 Workers 免費方案可不可用（o3b 第一步；不行就走 O3-T11 的退路）。
- ⚠️ `WITHOUT ROWID` 複合主鍵表的 D1 寫入計數是否少一列（o3a 以控制台 D1 指標實測；估算已照保守算）。
- ⚠️ 控制台與推送收件的 CPU 時間在 10 ms 內（o3a、o3c 以 Workers 指標實測：JWT 驗證、HMAC 驗證、200 件快照比對）。
- ⚠️ Worker 對 Render（同在 Cloudflare 後面）的探測回應是否正常（o3a 實測）。
- ⚠️ Resend API key 有沒有「只寄信」的權限選項（§11 第 10 項）。
- ⚠️ Cloudflare 平台對公開 Worker 的請求是否另外保留 IP（隱私說明的措辭以此為準，§14）。
- ⚠️ `@cloudflare/vitest-pool-workers` 目前版本與 bun 的相容性（o3a 計畫時查，鎖版本）。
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
| 8 | 權限 fail closed、驗證不只前端、沒有執行期 DDL | 通過 | 新 API 都是 `ISystemAdminRequest`；不適用版別的政策 PUT 回 409；格式在產品送出前與維運中心收件時各驗一次；控制台 Access＋JWT，未設定 fail closed；D1 migration 是部署時的 SQL 檔 |
| 9 | 不限產業 | 通過 | 回報內容與產業無關；Demo 與範例不含任何產業資料 |

## 23. 需同步修改的既有文件

**同步狀態（2026-12-05）：** `docs/roadmap.md`（切段、前置）與 `docs/feature.md`（項目、段號、阻擋）已同步；`docs/manual.md`、`site/` 只寫已上線的事，隨各段上線時同步，本次不改。另已把 O3-U5 定為使用者裁決（2026-12-06：探測目前實際對外的 Demo、網址存 D1 不寫死平台、間隔可設定出廠 60 分鐘），同步維運設計 §4.1 外部探測列、§9 O3 驗收與 U12、roadmap 拆 o3a–o3c。下列各列已逐項同步：維運設計 §4.1、§4.2（額度、B21、白名單、新版本查詢、容量）、§7 兩版差異表、§9（O3 列與驗收）、§11（三項政策、限流出廠值指向 §16.3）、§12、§14 U1／U12、§15 第 12 條、§17.1、§17.2.2；帳號安全設計 T18、§14、§16；安裝版設計 D-03（步驟 5.5）、D-12、AC-14；MCP 設計 §5.6、§17 第 5 點；roadmap 與 feature.md 核對已有。`docs/manual.md`、`docs/deploy.md`、`site/` 隨各段上線時同步；`.gitignore` 加 `ops-center/wrangler.jsonc` 於實作時做，不動。維運設計與 MCP 設計的其他章節由別的同步作業處理。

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
狀態維持 `up`，沒有推播佇列列；`probe_state` 沒有寫入。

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
送出一則 `disable_notification: true` 的 Telegram，內容有目標數、實例數、昨天的推播數、新事件數、匿名回報份數、D1 寫入估計；同一輪清掉超過保留天數的列（每批 500）。

### O3-AC08 GitHub 看門狗 [ci][manual]
#### 步驟
把 `fw-ops-ingest` 的 cron 停用（或讓 `/health` 回 503），手動觸發 `ops-center-watchdog.yml` 兩次；再恢復，觸發一次。
#### 預期
第一次 job 失敗並推「維運中心沒有回應」；第二次 job 失敗但不再推；恢復後那次推「維運中心恢復」。推播是從 GitHub 送出（Cloudflare 端沒有對應的推播佇列列）。

### O3-AC09 控制台沒登入被拒 [oc]
#### 步驟
不帶 `Cf-Access-Jwt-Assertion`、帶簽章錯的 JWT、帶 `aud` 不符的 JWT 各打一次 `/api/overview`；另把 `ACCESS_AUD` 設為空再打一次合法的。
#### 預期
四次都 403，沒有任何 D1 讀取以外的副作用。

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
啟動後系統管理員收到一則說明通知；23 小時那輪沒有回報（新版本照查）；25 小時那輪送出回報。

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
研發期每日不超過 §9.2 估算的 2 倍（約 4,200 列）；超過就回頭查是哪張表。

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
