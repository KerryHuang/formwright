# 部署與環境變數

Formwright 的 Demo 站與容器部署做法。本機開發與測試見 [CONTRIBUTING.md](../CONTRIBUTING.md)；操作畫面見[操作手冊](manual.md)。

## Demo 部署（GHCR 映像＋託管平台拉映像）

`Dockerfile.demo` 把前端建置結果、後端與建置時產生的 Demo 資料打包成一個容器，API 與畫面在同一個網址。Render 免費方案每月的建置額度不夠用，所以改成由 GitHub Actions 建好映像推上 GHCR，託管平台只拉現成映像、不自己建置（使用者 2026-11-20 裁決）。目前 Render（公開 Demo）與 Azure Container Apps（內部備案）同步部署。

### 部署架構

原本由 Render 從 git 自己建置，推上 `main` 就自動部署。2026-11 本月 Render 建置額度用完，改成 GitHub Actions 每天建映像推上 GHCR，Render 與 Azure 備案拉同一份映像同步部署（使用者 2026-11-20 裁決）。推上 `main` 不再部署。

```mermaid
flowchart TD
  T["每天 02:00（台北）<br/>或手動 gh workflow run"] --> W["GitHub Actions<br/>demo-refresh.yml"]
  W --> V{"job verify<br/>這個 commit 的<br/>夜間全套通過？"}
  V -- 否 --> N["今晚不部署"]
  V -- 是，或手動 force --> I["job image<br/>用 Dockerfile.demo 建映像<br/>（建置時產生 Demo 資料）"]
  I --> G[("GHCR<br/>formwright-demo:latest / :sha<br/>公開、免登入可拉")]
  G --> R1["job deploy<br/>POST DEMO_DEPLOY_HOOK"]
  G --> A1["job deploy-azure<br/>OIDC 登入 Azure<br/>containerapp update → :sha"]
  R1 --> R2["Render formwright-demo<br/>Existing Image・Free・Singapore<br/>拉 :latest，不自己建置"]
  A1 --> A2["Azure Container Apps（內部備案）<br/>East Asia・0.25 vCPU<br/>副本 0～1"]
  R2 --> RV{"/api/version 的 commit<br/>= 這次的 sha？<br/>每 20 秒，最多 15 分"}
  A2 --> AV{"/api/version 的 commit<br/>= 這次的 sha？<br/>每 20 秒，最多 10 分"}
  RV -- 是 --> OK1["Render 新版上線"]
  RV -- 逾時 --> F1["workflow 失敗"]
  AV -- 是 --> OK2["Azure 新版上線"]
  AV -- 逾時 --> F2["workflow 失敗"]
  A2 -. 當月花費 ≥ 1 美元 .-> B["Azure 預算 monthly-1usd"]
  B -.-> AG["動作群組"] -.-> LA["Logic App<br/>POST …/stop"] -.-> S["app 停機<br/>（手動重開）"]
```

| | Render（公開 Demo） | Azure（內部備案） |
|---|---|---|
| 角色 | 公開 Demo | 內部備案 |
| 區域 | Singapore | East Asia |
| 休眠 | 閒置 15 分 | 閒置約 6.5 分縮到 0 |
| 喚醒 | 約 1 分鐘 | 約 27 秒 |
| 費用 | 免費 | 免費額度內，每月約 200 小時；超過 1 美元自動停機 |

1. 映像：`ghcr.io/kerryhuang/formwright-demo`，標籤有 `latest` 和 commit sha。託管平台要能拉得到：把 GHCR package 設成公開，或在平台設定 registry 認證。
2. 託管平台：建一個「從映像部署」的服務，映像填 `ghcr.io/kerryhuang/formwright-demo:latest`、健康檢查路徑 `/api/health/ready`，關掉 Auto-Deploy；把平台的 Deploy Hook 網址設成 GitHub secret `DEMO_DEPLOY_HOOK`。

目前的 Demo：<https://formwright-demo.onrender.com>，Render 與 Azure 同步部署（2026-11-20 run 44700316887 起）。

- **Render 服務 `formwright-demo`**：Existing Image 服務（拉 `ghcr.io/kerryhuang/formwright-demo:latest`），Free 方案、Singapore 區，健康檢查 `/api/health/ready`。環境變數三個：`Demo__LoginEnabled=true`、`Auth__TrustForwardedHeaders=true`、`Auth__ClientIpHeader=True-Client-IP`（登入限流讀 Cloudflare 填的來源 IP）。2026-11-20 本月建置額度已用完，拉映像部署仍成功；尚未在 Render 用量頁確認是否計入建置分鐘。
- **舊服務** `dynamic-modules-demo`（舊的 git 建置服務）：已在 Render 暫停（Suspend，使用者 2026-11-20 裁決），舊網址回 503；要恢復到該服務的 Settings 按 Resume。

限制：免費方案閒置 15 分鐘會休眠，下次開啟要等約 1 分鐘；沒有永久磁碟，休眠重啟後資料回到映像建置時的 Demo 資料（`Dockerfile.demo` 在建置時就產生好，喚醒後不用等），日期停在建置那天，每天的排程部署會更新。Demo 站開了一鍵登入（`Demo__LoginEnabled`），任何人點一下就能以任何 Demo 帳號含 `admin` 登入，所以站上只放虛構的示範資料，請勿輸入真實資料。Render 上 cookie 帶 `secure; samesite=lax; httponly`（2026-11-05 實測）。

啟動時自動產生 Demo 資料：設定環境變數 `Demo__SeedOnStartup=true`，站台會在背景產生訂單、設備報修、設備保養、品質異常四組模組與範例記錄；本機預設關閉，Demo 映像改在建置時產生，不需要這個設定。也可以由系統管理員在「系統管理 → Demo 資料」手動產生。各情境怎麼示範見 [Demo 腳本](demo.md)。

### Demo 每日部署

推上 `main` 不會部署。`.github/workflows/demo-refresh.yml` 每天台北時間 02:00（UTC 18:00）跑一次，不判斷當天有沒有改動，順便讓 Demo 資料的日期每天更新。只部署夜間全套（`nightly.yml`，台北 00:00）通過的 commit：沒通過、還沒跑完，或 00:00 之後 main 又有新 commit，當晚就不部署，Demo 維持前一版，原因寫在該次 run 的 summary（見 [CI 流程](ci.md)）。通過時：

1. 用 `Dockerfile.demo` 建映像（build-arg `GIT_COMMIT` 是這次的 sha），推上 GHCR 的 `latest` 與 `<sha>`。
2. 呼叫 `DEMO_DEPLOY_HOOK`，接著每 20 秒讀一次 `<DEMO_URL>/api/version`，`commit` 等於這次的 sha 才算成功，最多等 15 分鐘，逾時讓排程失敗。部署期間舊實例會繼續服務，只看健康檢查分不出新舊版，所以比對 commit。

設定：

- secret `DEMO_DEPLOY_HOOK`：託管平台的 Deploy Hook 網址（GitHub repo → Settings → Secrets and variables → Actions → Secrets）。沒設定時只建映像、印警告、照樣成功結束；有設定時先去掉前後空白與換行，不是 `https://` 開頭就報錯讓排程失敗。舊 secret `RENDER_DEPLOY_HOOK` 已於 2026-11-20 刪除。
- variable `DEMO_URL`：Demo 站網址（同一頁的 Variables），沒設定時用 `https://formwright-demo.onrender.com`。

GitHub Deployments：Render 的部署寫入環境 `demo`（附 Demo 網址）；舊環境 `main - dynamic-modules-demo` 是舊服務的 Render 整合留下的歷史紀錄。Azure 備案刻意不寫入：它是不公開的內部備案，不放進公開的 Deployments（使用者 2026-11-20 裁決）。若日後要加，需先在 Azure 新增 subject 為 `repo:<owner>@<owner-id>/<repo>@<repo-id>:environment:demo-azure` 的聯合憑證，否則 OIDC 登入會失敗（現有憑證只認 `ref:refs/heads/main`）。

急著上線：先跑 `gh workflow run nightly.yml` 等全套通過，再跑 `gh workflow run demo-refresh.yml`（或 GitHub → Actions → demo-refresh → Run workflow），不必等到隔天 02:00。緊急時用 `gh workflow run demo-refresh.yml -f force=true` 略過夜間全套的檢查。

### Azure Container Apps 備案

同一個映像另外部署一份到 Azure Container Apps 當備案（使用者 2026-11-20 裁決），由 `demo-refresh.yml` 的 `deploy-azure` job 和 `deploy` 並列執行，每天跟著排程更新。

- 資源：資源群組 `formwright-demo-rg`、Container App `formwright-demo`，區域 `eastasia`，0.25 vCPU／0.5Gi，最少 0、最多 1 個副本，不接 Log Analytics。縮到 0 後第一個請求冷啟動約 27 秒。
- 費用：用 Container Apps 的每月免費額度，以這個規格約可運作 200 小時；閒置時縮到 0 不計費。
- 費用保護：預算 `monthly-1usd`（每月 1 美元）。實際花費達 80% 寄信、預估超過 100% 寄信；實際達 100% 時，預算觸發動作群組 `formwright-demo-stop`，由 Logic App `formwright-demo-stop` 以受控識別 POST Container App 的 `/stop` 停機（受控識別只授權到這個 app）。
  - 費用資料約延遲一天，可能小幅超過預算。
  - 停機後備案就沒了，要手動重開（az 2.90 沒有 `containerapp start` 子指令）：`az rest --method post --url "https://management.azure.com/subscriptions/<訂閱 ID>/resourceGroups/formwright-demo-rg/providers/Microsoft.App/containerApps/formwright-demo/start?api-version=2024-03-01"`。
  - 2026-11-20 實測：Logic App 觸發後 20 秒內停機，重開正常；預算到 100% 的整條鏈還沒真的觸發過。
- 身分：GitHub OIDC（不存 client secret），聯合憑證只允許本 repo 的 `main` 分支，角色只授予這個 Container App。聯合憑證的 subject 要用 GitHub 的新格式 `repo:<owner>@<owner-id>/<repo>@<repo-id>:ref:refs/heads/main`；用舊格式 `repo:<owner>/<repo>:ref:...` 會登入失敗（AADSTS700213）。
- job 步驟：`azure/login` 登入 → `az containerapp update` 把映像換成 `ghcr.io/kerryhuang/formwright-demo:<sha>` → 每 20 秒讀一次 `<DEMO_AZURE_URL>/api/version`，`commit` 等於這次的 sha 才算成功，最多 10 分鐘，逾時讓 job 失敗。

設定（GitHub repo → Settings → Secrets and variables → Actions）：

- secrets `AZURE_CLIENT_ID`、`AZURE_TENANT_ID`、`AZURE_SUBSCRIPTION_ID`：OIDC 身分的識別碼。`AZURE_CLIENT_ID` 沒設定時 job 印警告、略過部署、照樣成功結束。
- variable `DEMO_AZURE_URL`：備案站網址（不含結尾斜線）；網址不公開，只存在這個 variable。

## 環境變數

| 變數 | 用途 |
|---|---|
| `Auth__InitialAdminPassword` | 全新安裝時 `admin` 的初始密碼（至少 8 碼）；沒設就產生隨機密碼，印在啟動 log |
| `Auth__ResetAdminPassword` | 緊急救援：啟動時重設 `admin` |
| `Auth__ClientIpHeader` | 反向代理後面時，登入限流改讀這個標頭的來源 IP（須是代理自己填、不接受客戶端帶入的標頭，如 `True-Client-IP`）；沒設就用連線來源，所有人會共用一個額度 |
| `Auth__TrustForwardedHeaders` | 在反向代理後面時設 `true`，cookie 才會加 `Secure` |
| `Demo__LoginEnabled` | 登入頁列出 Demo 帳號一鍵登入 |
| `Demo__SeedOnStartup` | 啟動時背景產生 Demo 資料 |
| `Attachments__Root` | 附件存放目錄；沒設就放在資料庫旁的 `attachments`（記憶體資料庫放暫存目錄） |
| `Attachments__UploadEnabled` | 是否開放上傳；沒設時 `Demo__LoginEnabled` 為 `true` 就關閉，否則開放 |
| `Localization__PackImportEnabled` | 是否開放匯入語系包（套用、回到上一版、移除覆寫、移除語系）；沒設時 `Demo__LoginEnabled` 為 `true` 就關閉（只能預覽報告），否則開放 |
| `Attachments__DisabledReason` | 關閉上傳時顯示給使用者的原因 |
| `Attachments__MaxBytes`、`Attachments__MaxFilesPerField`、`Attachments__AllowedExtensions__0`… | 附件政策在這個環境的預設值，見下方「附件設定與政策預設值」 |
| `App__PublicUrl` | 站台對外網址（例如 `https://erp.example.com`），帳號信（驗證信）與告警信裡的連結、AI 連線的伺服器網址與來源檢查都用它；不用請求的 Host 標頭。要填完整網址（含 `https://`），格式不對的值會被忽略並在啟動 log 記警告（`App__PublicUrl` 填錯時改讀舊鍵）；正式環境用 `http://` 也會記警告，因為信裡的驗證連結會以明文傳輸。沒設時讀舊鍵 `Ops__PublicUrl`；兩個都沒設時告警信不放連結、帶連結的帳號信寄不出去（寄送紀錄標「沒有站台網址」）。Demo 站不必設（收件匣用站內相對網址） |
| `OpsCenter__PublicUrl` | 廠商維運中心的公開網址（地端版的匿名錯誤回報與新版本查詢送到這裡，例如 `https://fw-ops-public.<子網域>.workers.dev`）。只收 `https://`；開發環境另允許 `http://localhost`、`http://127.0.0.1`（本機 `wrangler dev`）。格式不對的值會被忽略並在啟動 log 記警告，等同沒設。沒設時兩件事都不送，「維運監控 → 維運中心」顯示「未設定廠商維運中心網址」。送出時不跟隨轉址、逾時 15 秒 |
| `OpsCenter__IngestUrl` | 只在雲端版（`Ops__Edition`＝`Cloud`）讀：廠商維運中心的收件網址，例如 `https://fw-ops-ingest.<子網域>.workers.dev`，事件快照送到它的 `/v1/push`。網址規則同 `OpsCenter__PublicUrl`。地端版不讀 |
| `OpsCenter__PushKeyId`、`OpsCenter__PushKey` | 只在雲端版讀，放部署平台的 secret：廠商在維運中心控制台「實例」頁按「新增金鑰」時給的金鑰編號與金鑰（base64url 的 32 位元組，只顯示一次）。和 `OpsCenter__IngestUrl` 三項都合法才推送；缺一項或格式不對時推送工作照跑但不送，「維運監控 → 維運中心」的「事件推送」卡顯示「未設定，不會推送」。地端版**一律不推**，有設 `OpsCenter__PushKey` 時啟動 log 記警告「OnPrem 不推送事件，已忽略 OpsCenter:PushKey」 |
| `OpsCenter__Label` | 部署標籤：只收 `demo`、`dev`、`test`，其他值記警告並當成沒設。廠商維運中心依它把示範與開發站的回報排除在統計與推播外；客戶安裝不設。Demo 映像（`Dockerfile.demo`）已設 `demo` |
| `Mail__Delivery__Enabled` | 帳號信寄送服務，預設 `true`；設 `false` 時信留在寄送紀錄的「等待寄送」不寄出（多台部署可以只讓一台開著，同一封信靠資料表領取只寄一次） |
| `Ops__Edition` | 版別，`Cloud` 或 `OnPrem`（區分大小寫，其他值記 Warning 並當 `OnPrem`）；顯示在系統管理員的 ops info。⚠️ 雲端主機填錯（例如 `cloud`）會被當成地端版，備份狀態會把備份路徑顯示給客戶管理員 |
| `Backup__Root` | 產品內備份的位置（本機目錄）；沒設就不備份。見下方「產品內備份」 |
| `Backup__PgDumpPath` | 只在 `Postgres` 用：`pg_dump` 的路徑，`pg_restore` 要在同一個目錄；沒設就找 `PATH`。客戶用 `Dockerfile` 已裝好並設成 `/usr/lib/postgresql/16/bin/pg_dump`（用戶端工具讓映像下載多約 15 MB、解開後多約 60 MB） |
| `Ops__TrustIncomingTraceParent` | 預設 `false`：忽略外來的 `traceparent`，request id 由伺服器產生；放在自家反向代理後面、要串接上游 trace 時才設 `true` |
| `Ops__Scheduler__Enabled` | 背景排程器（通知維護等），預設 `true`；設 `false` 整個不跑。多實例時同一工作靠資料表租約只跑一份，也可以只讓其中一台開著；實例之間的時鐘誤差由 5 分鐘租約吸收，主機請開 NTP 校時 |
| `Sqlite__MmapSizeMb` | SQLite 每條連線的記憶體對映大小，單位 MB，預設 `0`（關閉）；也可寫在 `appsettings.json` 的 `Sqlite:MmapSizeMb` |
| `Database__Provider` | 資料庫種類：`Sqlite`（預設）或 `Postgres`，其他值拒絕啟動。`Postgres` 時 `ConnectionStrings__Dynamic` 是 Npgsql 連線字串，目標資料庫要先建好（不存在就拒絕啟動，系統不代建）。報表在兩種資料庫行為相同（能在資料庫端聚合就走 SQL 路徑） |
| `Database__LockTimeoutSeconds` | 只在 `Postgres` 生效：寫入排隊與全庫寫入鎖各自的等待上限（秒），預設 `30`，逾時回 503；`0` 是不設上限 |
| `DataProtection__KeysDirectory` | 加密金鑰的存放目錄（相對路徑以站台目錄解析）：登入 cookie、寄信設定的 SMTP 密碼、雙因素驗證的金鑰都靠它。沒設時，SQLite 檔案資料庫放在資料庫檔案旁的 `keys`；其他情況（PostgreSQL、記憶體資料庫、`file:` 開頭的連線字串）在 Development 以外的環境**拒絕啟動**。Development 環境允許不落地，但雙因素驗證不能啟用，並開「伺服器沒有保存加密金鑰」事件。金鑰目錄要和資料庫一起備份；換成空目錄啟動且資料庫裡已有雙因素或 SMTP 密碼的密文時，開「金鑰可能遺失」事件 |
| `Install__ConfigFile` | 安裝版設定檔的路徑（對應設定鍵 `Install:ConfigFile`）；有設就以這份 JSON 為最高優先的設定來源，優先於環境變數與命令列。沒設的部署（Demo、`docker run`、開發）行為不變 |
| `Install__InitIfMissing` | 只有 Docker compose 設：設定檔不存在時容器啟動自動建立並產生設定碼 |
| `Install__DataDirectory`、`Install__BackupDirectory` | 安裝版的資料與備份位置，精靈的環境檢查用它檢查可寫與是否重疊 |
| `Install__BackupBeforeUpgrade` | 只有 Docker compose 設（`true`）：換映像後第一次啟動先備份再升級，失敗進維護模式。Windows 與 Ubuntu 由安裝程式在升級前備份，不用這個鍵 |
| `Setup__Pending` | 設定模式旗標：精靈完成前為 `true`，站台只開精靈；由安裝程式寫入設定檔，精靈完成後自動移除 |
| `Server__Port` | 站台聽的連接埠，安裝版預設 8080 |

`Auth__InitialAdminPassword` 只在資料庫還沒有可用的管理員時有效，之後改它不會覆寫既有密碼。`Auth__ResetAdminPassword` 的長度要符合資料庫裡的「密碼最短長度」政策（預設 8 碼，可設 8 到 128），會重設 `admin` 的密碼、啟用、解鎖、要求改密碼並讓所有 session 失效；它也會清掉 `admin` 的雙因素驗證（金鑰、復原碼），救回後要把它移除，否則每次重啟都會再重設，維運監控也會一直開「緊急救援設定還沒移除」事件。`Demo__LoginEnabled` 絕不能在正式站開啟，它不驗密碼。Swagger 只在 Development 環境開放。

`Sqlite__MmapSizeMb` 是大型部署的效能設定，用在資料庫檔案達數 GB、查詢以索引篩選為主的站台：負載測試中索引型查詢單人快 30% 至 45%（[儲存層負載報告](superpowers/specs/2026-11-06-storage-load-report.md) §5）。對映大小要接近資料庫檔案的大小才有效果（只開 256 MB 對 3 GB 的資料庫看不出差別），數值大於檔案時只會用到檔案那麼多；代價是占用位址空間，頁面快取由作業系統管理，實體記憶體不足的主機請維持關閉。設定逐連線生效，改值後要重啟站台；0、負數與非數字都視為關閉。只有 SQLite 會套用。

## 附件設定與政策預設值

`Attachments` 節（環境變數寫成 `Attachments__名稱`，也可寫在 `appsettings.json`）分兩類：

- **部署設定**：`Root`、`UploadEnabled`、`DisabledReason`，只能在這裡設定。
- **政策預設值**：`MaxBytes`（單檔大小，位元組）、`MaxFilesPerField`（每個附件欄位的檔案數）、`AllowedExtensions`（副檔名白名單，陣列；環境變數用 `Attachments__AllowedExtensions__0`、`__1`…）。有寫才算，沒寫用程式預設值。這幾個值是該環境的**預設值**，系統管理員可以在「系統管理 → 政策設定」覆蓋它（單檔大小、檔案數也可以再由模組覆寫）；畫面上按「恢復預設值」回到這裡的值。改設定檔要重啟站台才會生效。

政策有技術上下限（單檔 1 到 52428800 位元組、每欄位 1 到 100 個檔案、白名單最多 40 個）。設定檔的值超出範圍時，啟動會記一則 Warning 並夾到上下限（例如 `MaxBytes=999999999` 會變成 52428800）；非數字的值記 Warning 並改用程式預設值。白名單裡的網頁、腳本與可執行檔副檔名（html、svg、js、exe 等，完整清單見[操作手冊](manual.md#系統管理政策設定)）不論誰設都不收：設定檔裡的這類項目會被丟掉並記 Warning。

## log、健康檢查與版本

- **log**：非開發環境輸出 JSON 到 stdout（`appsettings.json` 的 `Logging:Console`），由 Docker、systemd 或 Windows 服務包裝程式收集；開發環境維持純文字。4xx、5xx 與超過慢請求門檻的請求結束時記一行（只用路由樣板，不記查詢字串）；一般成功的請求是 Debug，預設不輸出，要看時設 `Logging__LogLevel__DynamicModules.WebAPI.Ops=Debug`，同一個請求的所有 log 都帶 `requestId` 欄位，回應標頭 `X-Request-Id` 與錯誤回應主體的 `traceId` 是同一個值。框架自帶的 `RequestId` 欄位（連線序號格式）是另一個東西，查同一請求請用 `requestId`。慢請求門檻在「系統管理 → 政策設定」。
- ⚠️ **產品 log 可能含例外原文**：框架的例外訊息可能帶輸入值，前端錯誤回報也會把原始訊息與 stack 記進 log，所以 log 視同敏感資料控管存取。
- **健康檢查**：`/api/health/live`（程序活著）、`/api/health/ready`（資料庫可連線，逾時 2 秒回 503）、`/api/health`（同 live，相容舊設定）。Render 與 Azure 的健康檢查都設 `/api/health/ready`。
- **版本**：`GET /api/version` 回 `version`、`commit`、`builtAt`。Docker build-arg `APP_VERSION`、`GIT_COMMIT`（沒給時退回 Render 的 `RENDER_GIT_COMMIT`）、`BUILD_TIME`（沒給時用建置當下）注入；沒注入的欄位顯示 `dev`。原始碼沒變時 Docker 沿用快取層，`builtAt` 可能停在舊時間。
- **自訂指標**：目前沒有匯出端；要看用 `dotnet-counters monitor --counters Formwright`（執行次數、前端錯誤收件數、規則失敗數）。

## 單一 instance 與 volume

登入失敗計數用程序內的鎖保護，假設每家客戶只跑一個後端 instance。Docker 部署要把資料庫目錄（`/app/data`）掛成 volume，登入金鑰才會保留。

⚠️ 已知限制：資料庫持續讀不到時，政策設定（含營運時區與語系）沿用上次成功讀到的值、沒有時間上限；站台啟動時就讀不到資料庫則先用預設值，恢復後最多 10 秒重新讀取。

⚠️ 多台部署：全系統政策（含維運政策與營運時區）每台各自快取，在別台改的值最多 60 秒後才在這台生效（與 O1 的維運政策快取是同一份）。改營運時區的那一刻，其他台在這段時間內用舊時區寫入的日期時間索引會永久差一段時差，所以**改時區請在離峰時段、先縮成一台再改**，改完再擴回多台。

## 產品內備份

設了 `Backup__Root` 就每天自動備份一份（政策「每天幾點自動備份」，營運時區，預設 02:00），系統管理員也可以按「立即備份」。一份備份含資料庫快照與附件，不含登入金鑰（設計見[備份設計](superpowers/specs/2026-11-21-backup-design.md)）。SQLite 的快照是 `database.sqlite`，PostgreSQL 是 `pg_dump` 產生的 `database.pgdump`（custom 格式）。

- **放另一顆磁碟或另一個 volume**：備份位置不能和資料庫目錄、附件根目錄、金鑰目錄、站台的 `wwwroot` 相同或互相包含（不分大小寫），否則啟動記 Warning、不備份、「備份」檢查判嚴重。Docker 部署要另掛一個 volume，例如 `-v formwright-backup:/backup -e Backup__Root=/backup`。
- **多台部署**：每台的 `Backup__Root` 要指到同一個共享掛載（同一份備份只會有一台在做），或只讓其中一台開背景工作（`Ops__Scheduler__Enabled=true`），其他台設 `false`。背景工作關閉的那台不做備份。
- **位置標記檔**：第一次備份時在位置根目錄寫 `.formwright-backup-location`。之後位置裡的標記檔和資料庫記的不同（換了掛載、或兩台指到不同地方）就停下來不備份、判嚴重。要換到新位置：直接改 `Backup__Root`，新位置沒有標記檔，會當成新位置重新做第一份；**要換回以前用過的位置，先刪掉那裡的標記檔**。
- **保留**：排程備份留最新 7 份、立即備份留 7 天（政策設定可改），最新一份成功的永遠不刪；清掉的備份記在稽核（`backup.prune`）。位置空間不夠時備份失敗、不寫任何檔。
- 備份目錄權限：目錄 0700、檔案 0600（作業系統不支援時記一次 Warning）。
- **部署與重啟**：重啟會中斷執行中的備份，記成「中斷」並在下一輪自動重試（同一時段最多 3 次）。部署前先確認沒有執行中的備份（`GET /api/v3/dynamic/system/ops/backups` 的 `current`；監控頁的「備份」分頁隨 bk1c 上線）。
- **PostgreSQL 的 `pg_dump`**：
  - 站台主機（或容器）要有 PostgreSQL 用戶端，主版本不小於資料庫伺服器（新版用戶端能備舊版伺服器）。找不到是 `pgDumpMissing`，版本太舊是 `pgDumpVersion`，訊息帶兩個版本。
  - 連線沿用 `ConnectionStrings__Dynamic`：主機、埠、資料庫、帳號以環境變數交給 `pg_dump`，密碼寫進只有站台帳號讀得到的暫存檔、用完即刪，不出現在命令列或 log。
  - 帳號與密碼要寫在 `ConnectionStrings__Dynamic` 裡（或用連線字串的 `Passfile`）。只靠 `PGUSER`、`PGPASSWORD` 這類環境變數給的部署，站台連得上，但 `pg_dump` 拿不到（子程序只帶必要的環境變數），備份會認證失敗。
  - 用 `Passfile` 時，檔案權限要是 0600：`pg_dump`（libpq）會拒絕群組或其他人讀得到的檔，站台本身（Npgsql）不檢查，所以會出現站台正常、備份認證失敗的情況。
  - `pg_dump` 子程序只帶白名單裡的環境變數，含密碼的變數（`PGPASSWORD`、連線字串）兩邊都不帶：
    - Linux、macOS：`PATH`、`HOME`、語系（`LANG`、`LC_*`）、`TZ`、`TMPDIR`、OpenSSL 憑證（`SSL_CERT_FILE`、`SSL_CERT_DIR`、`OPENSSL_CONF`）、Kerberos（`KRB5CCNAME`、`KRB5_CONFIG`）、動態連結器的搜尋路徑（`LD_LIBRARY_PATH`、`DYLD_LIBRARY_PATH`，PostgreSQL 用戶端裝在非標準位置、要靠它找到 libpq 時用得到）。
    - Windows（名稱不分大小寫）：`PATH`、`PATHEXT`、`SystemRoot`、`windir`、`SystemDrive`、`TEMP`、`TMP`、`USERPROFILE`、`APPDATA`、`LOCALAPPDATA`、`COMSPEC`、OpenSSL 憑證（`SSL_CERT_FILE`、`SSL_CERT_DIR`、`OPENSSL_CONF`）、Kerberos（`KRB5CCNAME`、`KRB5_CONFIG`）。不帶 `LD_*`、`DYLD_*`、`LC_*`、`HOME`。
  - 備份歷程的錯誤摘要會遮掉資料庫主機、IP、帳號、資料庫名、`pg_dump` 路徑（設定的或從 `PATH` 找到的）、站台的工作目錄、家目錄（`HOME`、`USERPROFILE`、`APPDATA`、`LOCALAPPDATA`，換成 `<家目錄>`）、暫存目錄（換成 `<暫存目錄>`），以及連線字串的 `Root Certificate`、`SSL Certificate`、`SSL Key`、`Passfile` 路徑；完整訊息記在站台 log 的 Warning「備份失敗」。遮罩本身出錯時，摘要只寫一句固定文字，這份照樣記成失敗。
  - SSL：`SSL Mode` 照同名對應；`Trust Server Certificate=true` 只能配 `SSL Mode=Require`（不驗憑證）；`VerifyCA` 要設 `Root Certificate`；不支援 `SSL Password`。對不上時是 `pgDumpConfig`，訊息寫出是哪個設定。`Check Certificate Revocation=true` 只對站台自己的連線有效：`pg_dump` 沒有對應的開關，備份的連線**不檢查憑證撤銷**。
  - 備份寫完會用 `pg_restore` 把整份快照讀過一遍（不連資料庫），資料截斷或損毀會記成「備份驗證失敗」；資料量大時「正在驗證」會花比較久。
- **PostgreSQL 部署前**：先確認沒有執行中的備份（同上）。`pg_dump` 不擋一般寫入，但會擋住新版啟動時的 migration（DDL 要等它的鎖）：排程備份避開備份時段部署即可；立即備份任何時刻都可能在跑，有的話等它結束再部署，否則新版會卡在啟動。站台關閉或備份逾時時，產品會結束整個 `pg_dump` 程序。

### 從備份還原（SQLite）

> 產品內還原（階段 5 的 v5 段，設計見 [階段 5 設計](superpowers/specs/2026-12-05-stage5-views-wrapup-design.md) §10）上線後，一般還原改在產品畫面做（手冊 23.5）；它還沒上線前，以及產品起不來時，用下面的手動步驟。手動步驟保留為退路。

安裝版（Windows、Ubuntu、Docker compose）的指令與路徑見[安裝版的還原](#安裝版的還原)。

1. 停站台。
2. 在 `<Backup__Root>/sets/` 選一份，確認它不比要啟動的版本新：舊備份可以用新版啟動（migration 會往前升），新備份不能用舊版開。
   - 比對 `manifest.json` 的 `appVersion`。
   - 版本是 `dev`（本機與 Demo）時改比 `migrationId`：備份的 `migrationId` 必須在要啟動的版本的 migration 清單裡。
3. 把那份的 `database.sqlite` 複製成資料庫檔（例如 `/app/data/poc.db`），刪掉舊的 `-wal`、`-shm`。
4. 把 `<Backup__Root>/attachments/` 整個複製到附件根目錄。多出來的檔案是別份備份的，之後可以用「清孤兒附件」清掉。
5. 啟動。
   - 原本的金鑰目錄還在（同一台主機、只是資料庫壞了）：保留金鑰目錄，不必重新登入、也不必重填密碼。
   - 金鑰目錄也沒了（換主機、整顆磁碟壞）：所有人要重新登入，系統管理員要到「寄信設定」重填密碼，啟用過雙因素的人要用復原碼登入後重新綁定。安裝版換主機的完整流程（含選用的金鑰另存）見[換主機或資料遺失](#換主機或資料遺失)。

### 從備份還原（PostgreSQL）

還原到一個**新的空資料庫**，確認沒問題再把站台切過去；原本的資料庫留到確認完再刪。用的 PostgreSQL 用戶端主版本不小於備份時的伺服器。

1. 停站台（多台部署時全部停）。
2. 選一份 `sets/<名稱>/`，確認它不比要啟動的版本新（同 SQLite 第 2 步）；`manifest.json` 的 `provider` 要是 `postgres`。
3. 用站台的資料庫帳號建一個空資料庫，再還原進去：

   ```bash
   createdb -h <主機> -U <站台帳號> -T template0 <新資料庫>
   pg_restore -h <主機> -U <站台帳號> --no-owner --no-privileges --exit-on-error --dbname=<新資料庫> <Backup__Root>/sets/<名稱>/database.pgdump
   ```

   - 帳號沒有建庫權限時，請資料庫管理員建好 `<新資料庫>` 並把擁有者設成站台帳號。
   - 確認：`psql -h <主機> -U <站台帳號> -d <新資料庫> -c 'SELECT max("MigrationId") FROM "__EFMigrationsHistory"'` 的結果等於 `manifest.json` 的 `migrationId`。
4. 把 `<Backup__Root>/attachments/` 整個複製到附件根目錄（同 SQLite 第 4 步）。
5. 把 `ConnectionStrings__Dynamic` 的 `Database` 改成 `<新資料庫>`，啟動。金鑰目錄的處理同 SQLite 第 5 步。

## 安裝版（Windows、Ubuntu、Docker compose）

給 50 人以下、放在公司內網的站台：三種安裝方式共用同一套瀏覽器設定精靈（環境檢查、資料庫、管理員密碼、公司名稱、備份位置），畫面步驟見[操作手冊](manual.md#安裝版的設定精靈)。只管內網；要從外網連進來請自行用 VPN 或 Cloudflare Tunnel，或改用雲端版，安裝版不處理。第一版不簽章。

安裝檔都在專案的 [Releases 頁](https://github.com/KerryHuang/formwright/releases)。

### 三條安裝路

第一次安裝、不熟電腦請看 [Windows 安裝教學](install-windows.md)、[Ubuntu 安裝教學](install-ubuntu.md)或 [Docker 安裝教學](install-docker.md)（含截圖）。

| | 指令或操作 |
|---|---|
| Windows 10／Server 2019 以上（x64） | 下載 `Formwright-Setup-<版號>.exe`，按右鍵「以系統管理員身分執行」。最後一頁顯示網址與設定碼 |
| Ubuntu 22.04／24.04（x86_64） | `curl -fsSL https://github.com/KerryHuang/formwright/releases/latest/download/install.sh \| sudo bash`；終端輸出網址與設定碼 |
| Docker compose | 下載 Releases 的 `docker-compose.yml`，`docker compose up -d`；設定碼用 `docker compose logs formwright` 找 |

- **預發版**（tag 有後綴，例 `v0.1.0-rc.1`）：Release 標成 prerelease，`releases/latest` 不會指向它；Ubuntu 改用 `curl -fsSL https://github.com/KerryHuang/formwright/releases/download/<tag>/install.sh | sudo bash`，Windows 與 Docker 到該版的 Release 頁下載。映像只推版號 tag，不更新 `latest`。
- **SmartScreen**：Windows 安裝檔沒有簽章，執行時會出現「Windows 已保護您的電腦」。按「其他資訊」→「仍要執行」。
- **設定碼**：精靈第一步要輸入的 12 碼英數字（例 `K7QM-3HZP-W2XA`），只能用一次。Windows 在安裝程式最後一頁；Ubuntu 在安裝指令的輸出（`FORMWRIGHT_SETUP_CODE=` 那一行）；Docker 在容器 log。**沒抄到或忘了**：設定碼存在資料目錄的 `setup-code` 檔，重啟不會重生，精靈完成才刪除，所以精靈完成前都能讀回來：Windows 用「以系統管理員身分執行」的記事本開 `C:\ProgramData\Formwright\data\setup-code`；Ubuntu 執行 `sudo cat /var/lib/formwright/data/setup-code`（資料目錄只有 root 與 `formwright` 帳號讀得到）；Docker 執行 `docker compose logs formwright` 找 `FORMWRIGHT_SETUP_CODE=` 那一行（檔案在 data volume 的 `/app/data/setup-code`）。安裝程式只在全新安裝時顯示設定碼，升級與重新安裝不會再顯示。
- **雙因素**：依系統預設，管理員第一次登入後會先被要求設定雙因素驗證，要準備好驗證器 App。
- **語言**：安裝程式與腳本提供繁體中文與英文。Windows 只有繁中介面的 Windows（含香港、澳門）用繁中，其他一律英文；Ubuntu 只有系統語言是 `zh_TW`、`zh_HK`、`zh_MO` 才用繁中，其他一律英文。`sudo` 會丟掉呼叫端的環境變數，所以要指定語言請寫成 `curl … \| sudo bash -s -- --lang zh-TW`（或 `--lang en`）。
- **Ubuntu 的選項**：`--port <n>`（只在全新安裝生效）、`--skip-backup`、`--lang <zh-TW|en>`；動作 `remove`、`purge`（`curl … \| sudo bash -s -- remove`）。Windows 靜默安裝參數：`/PORT=<n>`、`/SKIPBACKUP`、`/FIREWALLSCOPE=<範圍>`；解除安裝帶 `/DELETEDATA`。
- **Windows 防火牆**：安裝程式建一條輸入規則「Formwright」，只放行 Formwright 程式、該連接埠，來源預設只有同網段（`localsubnet`），所有網路設定檔都適用。其他網段的電腦要連，安裝時帶 `/FIREWALLSCOPE=<netsh remoteip 值>`（例 `192.0.2.0/24,198.51.100.0/24`）；之後升級或重裝不帶參數會沿用上次的範圍。每次安裝都會刪掉舊的同名規則再重建。
- **Windows 安裝失敗時**：權限、初始化、防火牆或服務 60 秒內沒有正常回應任一步失敗，安裝程式以結束碼 20 結束，Formwright 服務會停止並設成「停用」，避免一直自動重啟；排除問題後重新執行安裝程式即可（會改回自動並啟動）。若訊息說服務沒能停用，請手動執行 `sc config Formwright start= disabled` 與 `sc stop Formwright`。
- **資料目錄權限（Windows）**：全新安裝時安裝程式建立資料目錄（`C:\ProgramData\Formwright`）並設定權限，只留 SYSTEM、Administrators 與服務帳號。升級（目錄已存在）只檢查、不重設：安裝程式不改寫任何既有檔案與目錄的權限或擁有者。整棵樹先唯讀檢查，有連結（junction、符號連結）、擁有者不是 SYSTEM／Administrators／TrustedInstaller／Formwright 服務帳號、SYSTEM／Administrators／Formwright 服務帳號以外有人有寫入類權限，或檔案有多個硬連結，再比對是否恰為預期的權限：父目錄是受保護（不繼承）、擁有者 Administrators、三條明確 ACE（SYSTEM、Administrators 完全控制，服務帳號剛好是「修改」，多一個權限位元也不行）；其下每個子項由父目錄繼承同樣三條 ACE，沒有任何其他授權。**本機系統管理員帳號的授權不擋升級**（使用者裁決 2026-11-27）：目前是本機 Administrators 群組直接成員的使用者帳號，名下額外的 Allow 授權（任意權限、明確或繼承）視為可信，例如用檔案總管開資料夾、按「繼續」時 Windows 自動替該帳號加的完全控制；這類授權不會被改寫，安裝 log 會各留一行說明（SID 與第一個路徑）。群組的巢狀成員不展開，Deny 授權、非管理員帳號（含 Users 與一般本機使用者）的授權（含唯讀）、擁有者規則都照舊；列不出本機 Administrators 的成員時一律拒絕。其他有偏差——包括自己替非管理員帳號加的讀取授權——就拒絕安裝，以結束碼 20 結束（服務維持停用，原因、路徑與違反的規則寫在安裝 log）。拒絕時既有項目的權限與擁有者沒有被改寫，但升級前備份、程式檔替換與補建缺少的 `data`、`backup` 子目錄（只繼承父目錄的權限）可能已經完成。請依 log 寫的路徑手動移除該授權或修好（例如移除授權後對該項目執行 `icacls <路徑> /reset`），再重新執行安裝程式（會重新啟用服務）。資料目錄的上一層 `C:\ProgramData` 若有非系統帳號能刪除或改名它，全新安裝與升級都會拒絕。請勿另外把資料目錄的寫入權授給其他帳號：既有項目不會被改權限，但安裝程式無法排除該帳號持有舊檔案控制代碼、在目錄內植入連結，此後安裝與服務在目錄內做的事不在這項檢查的保護範圍。

### 預設位置

來源是 [`installer/install-defaults.json`](../installer/install-defaults.json)，安裝程式、腳本與 compose 檔的預設值都由它產生；要改預設值改那一份，不要手改產生的檔案。

| | Windows | Ubuntu | Docker compose |
|---|---|---|---|
| 程式 | `C:\Program Files\Formwright` | `/opt/formwright` | 映像內 `/app` |
| 資料（資料庫、附件、金鑰） | `C:\ProgramData\Formwright\data` | `/var/lib/formwright/data` | volume `formwright-data` → `/app/data` |
| 備份 | `C:\ProgramData\Formwright\backup` | `/var/lib/formwright/backup` | volume `formwright-backup` → `/backup` |
| 設定檔 | `C:\ProgramData\Formwright\formwright.json` | `/etc/formwright/formwright.json` | `/app/data/formwright.json`（在 `formwright-data` volume 裡） |
| 連接埠 | 8080 | 8080 | 主機 8080（改 `FORMWRIGHT_PORT`） |
| 服務 | 服務 `Formwright`，帳號 `NT SERVICE\Formwright`，開機自動啟動 | systemd `formwright`，帳號 `formwright` | `restart: unless-stopped` |
| 擁有者與權限 | 資料目錄不給 `BUILTIN\Users` | `/etc/formwright`：root:formwright 0770；`/var/lib/formwright`：root 0755；其下 `data`、`backup`：formwright 0700 | volume 由容器管理 |

### 改連接埠

改設定檔的 `Server:Port`，再讓服務用新埠重啟。

- **Windows**：改完重啟服務；另要改防火牆規則「Formwright」的連接埠（安裝時只替安裝當下選的埠開規則）。
- **Ubuntu**：改完設定檔後，**重跑同一行安裝指令**。腳本偵測到已安裝會走升級流程：先停服務、備份、換程式，並依設定檔裡的新埠重寫服務單元（埠低於主機「非特權埠起點」時自動加 `CAP_NET_BIND_SERVICE`），再啟動；重跑也會升級到 Releases 目前最新版。只重啟（`systemctl restart formwright`）**不會**重寫服務單元，改成低埠會綁不上。不想重跑腳本時，改用 systemd override：`sudo systemctl edit formwright`，加入 `[Service]` 與 `AmbientCapabilities=CAP_NET_BIND_SERVICE`，存檔後 `sudo systemctl daemon-reload && sudo systemctl restart formwright`。只有 `/proc/sys/net/ipv4/ip_unprivileged_port_start`（Ubuntu 預設 1024）大於新埠時才需要這個設定。升級流程**不會**改 ufw 規則（自動開放可能放寬你原本的來源限制），ufw 有啟用時要自己執行 `sudo ufw allow <新埠>/tcp`；原本限制了來源的話改用 `sudo ufw allow from <來源> to any port <新埠> proto tcp`。舊埠的規則確定不用時執行 `sudo ufw delete allow <舊埠>/tcp`（限制來源的舊規則用 `sudo ufw status numbered` 查編號後 `sudo ufw delete <編號>`）。腳本發現設定的埠和上次安裝記下的不同（記在服務單元的 `# formwright-port=` 註解），會印出這些指令提醒；從沒有這行的舊版第一次升級時無法判斷有沒有改過，也會提示一次。用 systemd override、沒有重跑腳本時沒有提示，同樣要自己開埠。
- **Docker compose**：改主機這一側：`FORMWRIGHT_PORT=9090 docker compose up -d`。

設定檔優先於環境變數：安裝版的所有設定都以設定檔為準，精靈完成後改的也是這份；Docker compose 要改設定請改 `formwright-data` volume 裡的 `formwright.json`，不是改環境變數。

### 升級

- **Windows**：直接執行新版安裝程式。會先停服務、用舊版程式做一次備份，備份成功才換檔案；備份失敗就中止，安裝程式會把舊版服務重新啟動並等它回應；舊版沒能重新啟動時訊息會明說，要手動啟動服務。備份位置沒設時會問要不要略過備份（靜默安裝要帶 `/SKIPBACKUP`，否則中止）。資料與設定不動。
- **Ubuntu**：重跑同一行安裝指令。流程同上，備份失敗以結束碼 20 中止、舊版照跑；備份位置沒設或設定無效、又沒加 `--skip-backup` 時以結束碼 21 中止。`--skip-backup` 只略過「備份位置沒設或設定無效」，不略過備份失敗。升級前備份的完整輸出不印在終端，寫進 `/var/lib/formwright/logs/upgrade-<UTC 時間>-<隨機碼>.log`（目錄 root 0700、檔案 0600；每次升級一個，不自動清除），終端只印一行結果；備份中止時印出 `FORMWRIGHT_BACKUP_…` 標記行、紀錄檔路徑與查看指令，不印原始內容。升級會先把 `/var/lib/formwright` 收緊成 root 0755。`logs` 目錄如果不是 `root:root` 0700（例如手動改過權限），會整個刪掉重建，裡面的舊紀錄一併消失；要留的紀錄請複製到別處。停服務之前會建立紀錄檔並寫入第一行；這時就建不出來或寫不進去（例如 `logs` 是符號連結、磁碟已滿）就中止，舊版照跑。開始之後才滿的情況檢查不到，會照備份程序的結束碼處理。
- **Docker compose**：Releases 附的 `docker-compose.yml` 固定在該版的映像版號，`docker compose pull` 只會重拉同一版，不會升級。升級用下列任一種方式：
  - 下載新版 Release 的 `docker-compose.yml` 覆蓋舊檔，再 `docker compose pull && docker compose up -d`。
  - 或不動檔案，pull 與 up 都帶同一個映像設定：`FORMWRIGHT_IMAGE=ghcr.io/kerryhuang/formwright:<新版號> docker compose pull && FORMWRIGHT_IMAGE=ghcr.io/kerryhuang/formwright:<新版號> docker compose up -d`（也可寫進 shell 環境，兩個指令才一致）。
  - repo 裡的 `deploy/docker-compose.yml` 範本才指向 `latest`。

  換映像後第一次啟動會自動先備份、再升級資料庫；備份做完前站台連不上，用 `docker compose logs -f formwright` 看進度。備份失敗，或備份位置沒設，站台只顯示「系統維護中」頁、資料庫不動。處理方式有兩條：換回舊版映像再 `up -d`，或修好備份 volume（可寫、空間夠）後重啟容器。

映像位址 `ghcr.io/kerryhuang/formwright`，標籤是版號與 `latest`（`latest` 在該版 Release 建好後才指到新版）。第一次發版後，套件預設是私有，要在 GitHub 套件設定頁改成 Public 才能免登入拉取。

### 安裝版的還原

用[產品內備份](#產品內備份)的一份 `sets/<名稱>/` 把資料庫與附件放回安裝版的資料目錄。通用原則同[從備份還原（SQLite）](#從備份還原sqlite)；這裡只列各平台的路徑與指令。先確認備份的 `manifest.json` 的 `appVersion` 不比已安裝的版本新（新備份不能用舊版開）。升級前備份在歷程裡顯示為「立即」、沒有操作者，`snapshotUtc` 在升級那一刻之前、`appVersion` 是升級前的版本。

下面三個平台的順序大致相同：停服務 → 另存現有資料 → 比對備份的 SHA-256 → 讀備份 manifest 的附件數、核對並補附件（Ubuntu、Docker 放在覆蓋之前，逐筆核對附件清單 `attachments.txt`；Windows 在覆蓋之前只核對清單本身，覆蓋之後補附件）→ 覆蓋資料庫 → 啟動。**比對、另存、附件階段失敗時資料庫還沒被覆蓋**，停在那裡、不要啟動服務；**覆蓋資料庫開始之後才失敗**（複製、刪 WAL／SHM、啟動），要假設資料庫已經不是原樣：維持停站，不要啟動，從另存的副本取回（各平台的取回方式見下面每段結尾）。

**Windows**（已在真機演練，Windows 11、Formwright 0.1.0-rc.1；第 3 步的明確比對寫法是演練之後改的，沒有再單獨演練）：

1. 以系統管理員開 PowerShell，執行 `Stop-Service Formwright`，確認 `(Get-Service Formwright).Status` 是 `Stopped`。
2. 先把現有資料另存，還原有問題時可以放回去：把 `C:\ProgramData\Formwright\data\formwright.db*`（含 `-wal`、`-shm`）複製到別處（不要放進 `C:\ProgramData\Formwright`）。
3. 在 `C:\ProgramData\Formwright\backup\sets\` 選一份，看 `manifest.json` 的 `appVersion` 不比已安裝版本新，再比對雜湊，不符就停（`<名稱>` 換成那份的目錄名）：

   ```powershell
   $set = 'C:\ProgramData\Formwright\backup\sets\<名稱>'
   $want = (Get-Content -Raw "$set\manifest.json" | ConvertFrom-Json).database.sha256
   $got = (Get-FileHash "$set\database.sqlite" -Algorithm SHA256).Hash
   if ($want -notmatch '^[0-9a-fA-F]{64}$' -or $got -ne $want) { throw "SHA-256 不符或 manifest 讀不到，不要還原這一份" }
   ```

   覆蓋之前也核對附件清單（這項檢查是演練之後加的，沒有在 Windows 跑過）：`@(Get-Content "$set\attachments.txt").Count`（行數）要等於 `manifest.json` 的 `attachments.count`，`(Get-FileHash "$set\attachments.txt" -Algorithm SHA256).Hash` 要等於 `attachments.listSha256`（大小寫不拘）；任一不符就停，不要還原這一份。這只檢查清單本身，不代表附件池裡的檔案齊全。

4. `Copy-Item "$set\database.sqlite" C:\ProgramData\Formwright\data\formwright.db -Force`，再刪掉 `formwright.db-wal`、`formwright.db-shm`。這樣是**覆蓋既有檔**，保留原檔的權限；不要用會保留來源權限的工具（`robocopy /SEC`、`xcopy /O`），否則資料目錄的權限會和預期不同，下次升級被拒絕。
5. 附件：先看所選備份的 `manifest.json` 裡 `attachments.count`（附件數）：是 0 就沒有附件要補，略過這一步；大於 0 就把 `C:\ProgramData\Formwright\backup\attachments\` 的內容複製到 `C:\ProgramData\Formwright\data\attachments\`：`robocopy C:\ProgramData\Formwright\backup\attachments C:\ProgramData\Formwright\data\attachments /E /R:1 /W:1`（結束碼 0 到 7 是成功；不要加 `/SEC`、`/COPYALL`；多出來的檔案可用「清孤兒附件」清掉）。大於 0 卻找不到 `backup\attachments` 資料夾，表示搬備份時漏帶了共用附件池，請先把同一備份根目錄的 `attachments\` 找回來；**不要用資料夾有沒有來判斷有沒有附件**。manifest 讀不到 `attachments.count` 時同樣先停下來。這一步在覆蓋資料庫之後，所以附件補不齊、決定放棄還原時，請用步驟 2 另存的副本把資料庫放回去。
6. `Start-Service Formwright`，用瀏覽器或 `Invoke-RestMethod http://127.0.0.1:<埠>/api/version` 確認有回應（埠見 `C:\ProgramData\Formwright\formwright.json` 的 `Server:Port`，預設 8080）。
7. **不要用檔案總管進 `C:\ProgramData\Formwright` 按「繼續」**：Windows 會替你的帳號加一條明確授權。管理員帳號的授權不擋升級（見上面「資料目錄權限」），但其他帳號的授權會。

**Ubuntu**（2026-11-27 在 WSL2 Ubuntu 24.04 以 root 照下面這段實跑：備份沒有附件時略過附件、還原後資料與備份一致、服務正常啟動。一般 sudo 帳號與備份裡有附件的真機情況未演練；附件清單的逐筆核對是實跑之後加的；有附件、附件池空或缺檔、大小不符、清單雜湊或行數不符這幾種在 Ubuntu 24.04 容器內用假的 `systemctl` 驗過，不含真服務與真附件）：服務名 `formwright`，資料 `/var/lib/formwright/data`，備份 `/var/lib/formwright/backup`，資料庫檔 `formwright.db`；資料目錄與備份目錄擁有者是 `formwright:formwright`、0700，一般登入帳號進不去，所以檔案的列舉與複製都放在同一個 root shell 裡做。升級流程只對 `/var/lib/formwright`、`/etc/formwright`、`data`、`backup` 這幾個目錄重設擁有者與權限（另外只處理自己的升級紀錄目錄 `logs`，見上面的[升級](#升級)），**不檢查也不重設 `data`、`backup` 其下的檔案**，所以還原後檔案的擁有者要維持 `formwright`，否則服務寫不進去。把 `<名稱>` 換成要還原的那份：

```bash
sudo systemctl stop formwright
sudo sh -c 'set -e
  # 服務必須確實停了：停止時 is-active 回非 0 是正常的，所以只比對輸出
  test "$(systemctl is-active formwright || true)" = inactive
  SET=/var/lib/formwright/backup/sets/<名稱>
  BACKUP=/var/lib/formwright/backup
  DATA=/var/lib/formwright/data
  # 另存現有資料（絕對路徑，只有 root 讀得到）；任何一步失敗就停，後面不會覆蓋
  SAVE=/root/formwright-pre-restore-$(date +%Y%m%d%H%M%S)
  mkdir -p "$SAVE" && chmod 700 "$SAVE"
  echo "原資料另存在 $SAVE"
  for f in "$DATA"/formwright.db*; do if [ -e "$f" ]; then cp -p "$f" "$SAVE"/; fi; done
  test -s "$SAVE/formwright.db"
  # 比對 manifest 的 database.sha256，不符就停
  want=$(sed -n "s/.*\"sha256\" *: *\"\([0-9a-fA-F]\{64\}\)\".*/\1/p" "$SET/manifest.json" | head -n 1 | tr A-F a-f)
  test -n "$want"
  got=$(sha256sum "$SET/database.sqlite" | cut -d" " -f1)
  test "$got" = "$want"
  # 附件數以 manifest 的 attachments.count 為準，不看附件池資料夾在不在；讀不到就停，不當成 0
  count=$(sed -n "/\"attachments\" *:/,/}/p" "$SET/manifest.json" | sed -n "s/.*\"count\" *: *\([0-9][0-9]*\).*/\1/p" | head -n 1)
  if [ -z "$count" ]; then echo "manifest 讀不到附件數（attachments.count），中止；資料庫沒有被動到" >&2; exit 1; fi
  if [ "$count" -eq 0 ]; then
    echo "這份備份沒有附件，略過"
  else
    # 覆蓋資料庫前核對附件清單與附件池；清單每行是「附件編號、Tab、大小」
    fail() { echo "$1；中止，資料庫沒有被動到" >&2; exit 1; }
    LIST="$SET/attachments.txt"
    listwant=$(sed -n "s/.*\"listSha256\" *: *\"\([0-9a-fA-F]\{64\}\)\".*/\1/p" "$SET/manifest.json" | head -n 1 | tr A-F a-f)
    [ -n "$listwant" ] || fail "manifest 讀不到 attachments.listSha256"
    [ -f "$LIST" ] || fail "找不到附件清單 $LIST"
    listgot=$(sha256sum "$LIST" | cut -d" " -f1)
    [ "$listgot" = "$listwant" ] || fail "附件清單的 SHA-256 不符"
    lines=$(grep -c "" "$LIST" || true)
    [ "$lines" = "$count" ] || fail "附件清單有 $lines 行，和 manifest 的附件數 $count 不一致"
    TAB=$(printf "\t")
    # 第一輪只檢查：清單裡每一個附件都在附件池、大小相符
    while IFS="$TAB" read -r aid size || [ -n "$aid" ]; do
      case "$aid" in *[!0-9a-f]*) fail "附件清單裡有格式不對的附件編號" ;; esac
      [ ${#aid} -eq 32 ] || fail "附件清單裡有格式不對的附件編號"
      rel="$(echo "$aid" | cut -c1-2)/$(echo "$aid" | cut -c3-4)/$aid"
      src="$BACKUP/attachments/$rel"
      [ -f "$src" ] && [ "$(stat -c %s "$src")" = "$size" ] || fail "附件池 $BACKUP/attachments/ 缺少 $rel 或大小不符（請把同一備份根目錄的 attachments/ 一起找回再重跑）"
    done < "$LIST"
    # 第二輪只複製清單裡的附件，複製後核對目的檔
    while IFS="$TAB" read -r aid size || [ -n "$aid" ]; do
      rel="$(echo "$aid" | cut -c1-2)/$(echo "$aid" | cut -c3-4)/$aid"
      dst="$DATA/attachments/$rel"
      mkdir -p "${dst%/*}" && cp "$BACKUP/attachments/$rel" "$dst" && [ "$(stat -c %s "$dst")" = "$size" ] || fail "附件 $rel 複製失敗（附件目錄可能留下 root 擁有的項目，修好後重跑會補正，不要直接啟動服務）"
      chown formwright:formwright "$DATA/attachments" "$DATA/attachments/${rel%%/*}" "${dst%/*}" "$dst" || fail "附件 $rel 改擁有者失敗（附件目錄可能留下 root 擁有的項目，修好後重跑會補正，不要直接啟動服務）"
    done < "$LIST"
    echo "已核對並複製 $count 個附件"
  fi
  # 從這裡開始資料庫會被覆蓋
  install -o formwright -g formwright -m 600 "$SET/database.sqlite" "$DATA/formwright.db"
  rm -f "$DATA/formwright.db-wal" "$DATA/formwright.db-shm"
  echo "還原完成；原資料另存在 $SAVE"
'
```

上面那段印出「還原完成」才執行 `sudo systemctl start formwright`，再 `curl -fsS http://127.0.0.1:<埠>/api/version` 確認（埠見 `/etc/formwright/formwright.json`）。沒印就不要啟動。排查：

- 在「從這裡開始資料庫會被覆蓋」之前停下來（訊息寫「資料庫沒有被動到」，或 SHA、另存失敗）：資料庫沒動，修好原因（例如把漏掉的 `attachments/` 找回）後重跑同一段。
- 覆蓋之後才失敗（`install` 或 `rm` 出錯、磁碟滿），或「還原完成」之後服務啟動失敗：**不要假設原資料庫沒變**，維持停站。另存副本在 `/root/formwright-pre-restore-<時間>/`，用 `sudo ls /root/` 找最新的那個目錄（腳本開頭也印過完整路徑）。取回原資料：`sudo sh -c 'cp -p /root/formwright-pre-restore-<時間>/formwright.db* /var/lib/formwright/data/ && chown formwright:formwright /var/lib/formwright/data/formwright.db*'`（原本若有 `-wal`、`-shm` 檔，副本裡也會一起在；取回前先刪掉資料目錄裡還原版留下的同名 `-wal`、`-shm`）。服務啟動失敗先用 `sudo journalctl -u formwright -e` 看原因。

**Docker compose**（2026-11-27 在 Windows 11＋Docker Desktop 照停服務、跑還原腳本、啟動這個順序實跑成功，備份沒有附件。**有附件、Linux 主機未真機演練。** 同日在同一台機器的 Windows PowerShell 5.1 照本段逐字再跑一次：`restore.sh` 用記事本預設的格式存（UTF-8 無 BOM、CRLF 換行），列備份、看 manifest、停服務、還原（資料庫 SHA 與備份相符）、取回原資料（印 `OK`，SHA 與 `pre-restore` 相符）、啟動（不回設定精靈）都成功。附件清單的逐筆核對只在 macOS 的 Docker 上（linux/amd64 模擬）用模擬附件驗過）：下面的指令都在**放 `docker-compose.yml` 的資料夾**執行，Windows 用 PowerShell（不要用命令提示字元）。資料 volume 掛在容器的 `/app/data`，備份 volume 掛在 `/backup`（備份在 `/backup/sets/<名稱>/`）；容器內以 root 執行，不必另外改檔案擁有者。指令用 `docker compose run` 開一個暫時容器，volume 與映像沿用 compose 檔，不必另拉映像、也不必查 volume 名稱。不用 `docker run … sh -c '…'` 把整段腳本寫在指令列：Windows PowerShell 5.1 會吃掉引號內的雙引號，腳本會以 `Syntax error: Unterminated quoted string` 失敗，所以腳本存成檔案再執行。有用 `FORMWRIGHT_IMAGE` 指定映像的話，執行這些指令時要帶同樣的設定。Linux 帳號沒有 Docker 權限時，每個 `docker` 指令前面加 `sudo`。

**本段適用同一套安裝、資料 volume 還在的情況**（例如資料改壞、資料庫損壞、想回到某一天的備份）。換電腦或 volume 不見了，先照[換主機或資料遺失](#換主機或資料遺失)建好新安裝、放回備份根目錄，再回來做這一段（下面的腳本在沒有現有資料庫時會中止）。

1. 列出備份、看要還原那份的 `manifest.json`（`appVersion` 不比已安裝版本新）。輸出前面的 `Container … Creating`、`Created` 是暫時容器的訊息：

   ```bash
   docker compose run --rm --no-deps --entrypoint ls formwright /backup/sets
   docker compose run --rm --no-deps --entrypoint cat formwright /backup/sets/<名稱>/manifest.json
   ```

2. 把下面整段存成同一個資料夾裡的 `restore.sh`（UTF-8 編碼；Windows 記事本存檔類型選「所有檔案」，免得變成 `restore.sh.txt`），並把 `<名稱>` 換成要還原的那份：

   ```sh
   # Formwright Docker compose 還原腳本（在暫時容器裡執行）
   set -e
   SET=/backup/sets/<名稱>
   BACKUP=/backup
   DATA=/app/data
   want=$(sed -n "s/.*\"sha256\" *: *\"\([0-9a-fA-F]\{64\}\)\".*/\1/p" "$SET/manifest.json" | head -n 1 | tr A-F a-f)
   [ -n "$want" ] || { echo "manifest 讀不到 database.sha256，中止；資料庫沒有被動到" >&2; exit 1; }
   got=$(sha256sum "$SET/database.sqlite" | cut -d" " -f1)
   [ "$got" = "$want" ] || { echo "SHA-256 不符，不還原；資料庫沒有被動到" >&2; exit 1; }
   # 另存現有資料到 pre-restore 資料夾；失敗就停，後面不會覆蓋
   for f in /app/data/formwright.db*; do [ -e "$f" ] || continue; cp -p "$f" /save/; done
   [ -s /save/formwright.db ] || { echo "現有資料另存失敗，中止；資料庫沒有被動到" >&2; exit 1; }
   # 附件數以 manifest 的 attachments.count 為準，不看附件池資料夾在不在；讀不到就停，不當成 0
   count=$(sed -n "/\"attachments\" *:/,/}/p" "$SET/manifest.json" | sed -n "s/.*\"count\" *: *\([0-9][0-9]*\).*/\1/p" | head -n 1)
   [ -n "$count" ] || { echo "manifest 讀不到附件數（attachments.count），中止；資料庫沒有被動到" >&2; exit 1; }
   if [ "$count" -eq 0 ]; then
     echo "這份備份沒有附件，略過"
   else
     # 覆蓋資料庫前核對附件清單與附件池；清單每行是「附件編號、Tab、大小」
     fail() { echo "$1；中止，資料庫沒有被動到" >&2; exit 1; }
     LIST="$SET/attachments.txt"
     listwant=$(sed -n "s/.*\"listSha256\" *: *\"\([0-9a-fA-F]\{64\}\)\".*/\1/p" "$SET/manifest.json" | head -n 1 | tr A-F a-f)
     [ -n "$listwant" ] || fail "manifest 讀不到 attachments.listSha256"
     [ -f "$LIST" ] || fail "找不到附件清單 $LIST"
     listgot=$(sha256sum "$LIST" | cut -d" " -f1)
     [ "$listgot" = "$listwant" ] || fail "附件清單的 SHA-256 不符"
     lines=$(grep -c "" "$LIST" || true)
     [ "$lines" = "$count" ] || fail "附件清單有 $lines 行，和 manifest 的附件數 $count 不一致"
     TAB=$(printf "\t")
     # 第一輪只檢查：清單裡每一個附件都在附件池、大小相符
     while IFS="$TAB" read -r aid size || [ -n "$aid" ]; do
       case "$aid" in *[!0-9a-f]*) fail "附件清單裡有格式不對的附件編號" ;; esac
       [ ${#aid} -eq 32 ] || fail "附件清單裡有格式不對的附件編號"
       rel="$(echo "$aid" | cut -c1-2)/$(echo "$aid" | cut -c3-4)/$aid"
       src="$BACKUP/attachments/$rel"
       [ -f "$src" ] && [ "$(stat -c %s "$src")" = "$size" ] || fail "附件池 $BACKUP/attachments/ 缺少 $rel 或大小不符（請把同一備份根目錄的 attachments/ 一起找回再重跑）"
     done < "$LIST"
     # 第二輪只複製清單裡的附件，複製後核對目的檔
     while IFS="$TAB" read -r aid size || [ -n "$aid" ]; do
       rel="$(echo "$aid" | cut -c1-2)/$(echo "$aid" | cut -c3-4)/$aid"
       dst="$DATA/attachments/$rel"
       mkdir -p "${dst%/*}" && cp "$BACKUP/attachments/$rel" "$dst" && [ "$(stat -c %s "$dst")" = "$size" ] || fail "附件 $rel 複製失敗"
     done < "$LIST"
     echo "已核對並複製 $count 個附件"
   fi
   # 從這裡開始資料庫會被覆蓋
   cp "$SET/database.sqlite" /app/data/formwright.db
   rm -f /app/data/formwright.db-wal /app/data/formwright.db-shm
   echo "還原完成；原資料另存在 pre-restore 資料夾"
   ```

3. 停服務：

   ```bash
   docker compose stop formwright
   docker compose ps -a
   ```

   `ps -a` 的 `STATUS` 欄顯示 `Exited` 才往下做；`stop` 報錯，或仍顯示 `Up`，就停在這裡，不要執行後面的指令（不加 `-a` 的 `docker compose ps` 不列出已停止的容器）。

4. 建立另存原資料用的 `pre-restore` 資料夾，再執行腳本。資料夾已經存在（以前還原過）時，先把舊的改名，不要混用。Windows PowerShell：

   ```powershell
   mkdir pre-restore
   docker compose run --rm --no-deps -v "${PWD}:/work:ro" -v "${PWD}\pre-restore:/save" --entrypoint sh formwright -c "tr -d '\r' < /work/restore.sh > /tmp/restore.sh && sh /tmp/restore.sh"
   ```

   Linux、macOS：

   ```bash
   mkdir pre-restore
   docker compose run --rm --no-deps -v "${PWD}:/work:ro" -v "${PWD}/pre-restore:/save" --entrypoint sh formwright -c "tr -d '\r' < /work/restore.sh > /tmp/restore.sh && sh /tmp/restore.sh"
   ```

   指令裡的 `tr -d '\r'` 會先去掉 Windows 的換行字元：CRLF 換行的腳本直接交給 `sh` 執行會失敗（`set: Illegal option -`，資料庫不會被動到）。存成帶 BOM 的 UTF-8 時，輸出會多一行 `#: not found`，不影響結果。

5. **最後一行印出「還原完成」**才啟動服務，沒印就不要啟動：

   ```bash
   docker compose start formwright
   ```

   再用瀏覽器開站台、登入確認資料（`http://localhost:8080/api/version` 可看版本；改過連接埠就換成你的）。

指令失敗時服務保持停止、不要啟動。**比對、另存與附件階段失敗時（訊息寫「資料庫沒有被動到」），資料庫還沒被覆蓋**（附件只會多出檔案，之後可用「清孤兒附件」清掉），修好原因後重跑第 4 步的 `docker compose run`。**覆蓋之後才失敗**（`cp`、`rm` 出錯、磁碟滿，或啟動之後服務起不來）：不要假設原資料庫沒變，維持停站，**也不要重跑腳本**（會用覆蓋後的資料蓋掉另存的副本）。原資料在 `pre-restore/` 裡，用下面的指令取回（服務起得來但資料不對時，先 `docker compose stop formwright`），再 `docker compose start formwright`。Windows PowerShell：

```powershell
docker compose run --rm --no-deps -v "${PWD}\pre-restore:/save:ro" --entrypoint sh formwright -c "test -s /save/formwright.db && rm -f /app/data/formwright.db-wal /app/data/formwright.db-shm && cp -p /save/formwright.db* /app/data/ && echo OK"
```

Linux、macOS：

```bash
docker compose run --rm --no-deps -v "${PWD}/pre-restore:/save:ro" --entrypoint sh formwright -c "test -s /save/formwright.db && rm -f /app/data/formwright.db-wal /app/data/formwright.db-shm && cp -p /save/formwright.db* /app/data/ && echo OK"
```

最後一行印出 `OK` 才算取回。服務啟動失敗用 `docker compose logs formwright` 看原因。

**退回舊版程式**：兩種安裝程式都**不擋降版**——Windows 的 `formwright.iss` 用同一個 AppId、不比對版本、程式檔以 `ignoreversion` 覆蓋，`install.sh` 也不比對版本，所以執行舊版安裝檔會當成一次升級做完（Windows：停服務、用目前已裝的程式做一次備份、換成舊版程式、檢查資料目錄權限、啟動）。但**舊程式開到新版升過的資料庫不保證相容**：沒有統一的降版拒絕機制，可能啟動失敗（Windows 的安裝程式最後等服務就緒逾時、結束碼 20、服務被停用），也可能啟動成功、之後寫入新版的資料結構，或在特定功能出錯。所以不要把「啟動失敗」當成保護，也不要讓舊程式先碰到新版資料庫。建議順序：

1. 先停服務、讓使用者暫時不要連（維護時段）。
2. 用上面的步驟，以**升級前那份備份**還原資料（服務保持停止）。
3. 再執行舊版安裝檔（Ubuntu 用舊版 tag 的 `install.sh`；Docker 換回舊版映像再 `docker compose up -d`，只 `start` 不會換映像）。Windows 與 Ubuntu 的安裝程式會先停服務、用目前已裝的新版程式對已還原的舊資料做一次備份（`--backup-now`；這一步新版程式會不會順便把資料往前升沒有查證），再換程式。

⚠️ 這個順序與降版相容性都只讀了程式碼，**沒有在真機演練**，已知限制。

### 換主機或資料遺失

（2026-11-28 以 0.1.0-rc.2 照本節逐步演練，三種安裝方式都成功：舊安裝建一筆含附件的記錄並備份 → 照下面的指令把備份根目錄與金鑰複製出來 → 刪掉安裝與全部資料（Windows 解除安裝並刪資料、Ubuntu `purge`、Docker `down -v`）→ 全新安裝、走精靈 → 還原。結果：記錄與附件都在、附件內容雜湊相符、備份位置正常。帶金鑰還原時，舊的雙因素驗證碼可以登入；不帶金鑰（只在 Docker 演練）時舊碼被拒、復原碼可以登入。Windows 還原後再執行一次同版安裝程式（升級路徑），權限檢查通過、結束碼 0。Windows 在 Windows 11 真機，Ubuntu 在 WSL2 Ubuntu 以 root 執行，Docker 在 macOS 的 Docker Desktop（linux/amd64 模擬）。沒有演練：Ubuntu 實體機與一般 sudo 帳號、Linux 主機上的 Docker、`Auth__ResetAdminPassword` 救援、寄信密碼重填。）

適用於換電腦、硬碟壞掉、重灌系統，或 Docker 的資料 volume 不見了。**前提是手上有一份放在這台主機以外的備份根目錄**：備份只放在同一台主機（預設位置就是）時，主機壞了備份也一起沒了，沒有東西可以還原。所以平時就要做下面的「把備份複製到主機以外」。

#### 平時：把備份複製到主機以外

定期（建議每天或每週）把**整個備份根目錄**複製到另一台電腦、NAS 或外接硬碟。只帶 `sets/` 不夠：附件的實體放在共用的 `attachments/`，根目錄的 `.formwright-backup-location` 標記檔也要一起帶（少了它，還原後不會再自動備份，見下面第 4 步）。`<保存處>` 換成你的目的地資料夾：

下面的 Windows、Ubuntu 指令用的是預設備份位置；精靈第 6 步改過備份位置（例如另一顆磁碟或 NAS）的，把來源換成設定檔 `formwright.json` 裡 `Backup:Root` 的路徑（設定檔位置見[預設位置](#預設位置)），否則會複製到空的或過期的預設資料夾。Docker 的備份位置固定是 `/backup`。複製完打開保存處的 `sets/`，確認最新一份的資料夾名稱（開頭是 UTC 日期時間，例如 `20261128T153108Z-…`）是最近的日期。

- **Windows**（系統管理員 PowerShell）：`robocopy C:\ProgramData\Formwright\backup <保存處> /E /R:1 /W:1`。只複製新增或變更的檔案；結束碼 0 到 7 都是成功，8 以上是失敗。預設不複製權限，目的地的檔案用目的地資料夾的權限。
- **Ubuntu**：`sudo rsync -a /var/lib/formwright/backup/ <保存處>/`（兩邊路徑結尾都要有 `/`）。`<保存處>` 會留著擁有者 `formwright` 與 0700，一般帳號讀不到，這是刻意的。
- **Docker compose**（在放 `docker-compose.yml` 的資料夾執行）：Windows PowerShell 用 `docker compose run --rm --no-deps -v "<保存處>:/out" --entrypoint sh formwright -c "cp -a /backup/. /out/"`，Linux、macOS 同一行。`<保存處>` 要寫完整路徑（例如 `D:\formwright-backup`、`/mnt/usb/formwright-backup`）。

要自動化就用 Windows 的「工作排程器」或 Linux 的 cron 排上面的指令。備份裡有完整的業務資料，保存處請比照正式資料控管存取權限。

#### 選用：另外保存登入金鑰

產品備份**刻意不含**登入金鑰（資料目錄的 `keys`），理由見[從備份還原（SQLite）](#從備份還原sqlite)。沒有原本的金鑰也能還原，代價是還原後：所有人要重新登入；系統管理員要到「寄信設定」重填寄信密碼；**所有人的雙因素驗證都要重新綁定**（用一組復原碼登入，再到「帳號安全」按「重新綁定」，見[使用手冊](manual.md)）。人數多、又不想讓每個人重綁，就另外保存金鑰：

> ⚠️ **金鑰絕對不要和備份放在同一個地方**（同一個隨身碟、同一個 NAS 資料夾、同一個雲端硬碟）。拿到備份加金鑰的人，可以解開寄信密碼、偽造任何人的登入。建議放進密碼管理器的附件，或交給另一位保管人保存在另一個媒體上。

- 金鑰目錄：Windows `C:\ProgramData\Formwright\data\keys`、Ubuntu `/var/lib/formwright/data/keys`、Docker 在資料 volume 的 `/app/data/keys`。裡面是 `key-<編號>.xml` 檔。
- 取出：Windows `Copy-Item C:\ProgramData\Formwright\data\keys\*.xml <金鑰保存處>`；Ubuntu `sudo sh -c 'cp -p /var/lib/formwright/data/keys/*.xml <金鑰保存處>/'`（整段包在 `sudo sh -c` 裡：資料目錄只有服務帳號與 root 進得去，`*.xml` 要由 root 的 shell 展開）；Docker `docker compose run --rm --no-deps -v "<金鑰保存處>:/out" --entrypoint sh formwright -c "cp -a /app/data/keys/. /out/"`。
- 系統大約每 90 天自動多產生一個新的金鑰檔，舊的不會刪。**金鑰目錄多了新檔就要重新保存**（保留舊檔、加上新檔）；只有舊金鑰時，新金鑰加密過的東西（之後才綁定的雙因素、之後才改的寄信密碼、所有登入）一樣解不開。

#### 在新主機上還原

1. 在新主機安裝**同一版或較新版**的 Formwright（看保存的備份裡要還原那份 `manifest.json` 的 `appVersion`，新版可以開舊備份，反過來不行）。Docker 用同一版的 `docker-compose.yml`。
2. 打開網頁走完設定精靈。管理員密碼先隨便設一個：還原後會回到舊資料庫裡的帳號與密碼。備份位置**保持預設**：下面第 4、5 步的指令以預設位置為準。一定要改到別處的話，第 4 步的目的地與第 5 步還原段裡的備份路徑都要換成新填的位置。還原完成後再照上面的做法定期複製到主機以外。
3. 停服務：Windows `Stop-Service Formwright`；Ubuntu `sudo systemctl stop formwright`；Docker `docker compose stop formwright`，再用 `docker compose ps -a` 確認是 `Exited`。
4. 把保存處的**整個備份根目錄**複製進新主機的備份位置，**蓋過**精靈建立的 `.formwright-backup-location` 標記檔。標記檔的識別碼要和舊資料庫記的一致，否則還原後「維運監控」的備份檢查會顯示備份位置不一致、不再自動備份。精靈完成後新主機已做的那一份備份會留在 `sets/` 裡，不影響還原，不想留可以手動刪掉。
   - **Windows**（系統管理員 PowerShell）：`robocopy <保存處> C:\ProgramData\Formwright\backup /E /R:1 /W:1`（不要加 `/SEC`、`/COPYALL`，否則會帶入保存處的權限，下次升級被拒絕）。
   - **Ubuntu**：`sudo rsync -a <保存處>/ /var/lib/formwright/backup/`，再 `sudo chown -R formwright:formwright /var/lib/formwright/backup`（保存處在別台機器或隨身碟時，擁有者可能不是 `formwright`）。
   - **Docker**：`docker compose run --rm --no-deps -v "<保存處>:/off:ro" --entrypoint sh formwright -c "cp -a /off/. /backup/"`。
5. 照上面[安裝版的還原](#安裝版的還原)該平台的步驟，從「選一份備份」開始做到「還原完成」為止（服務已經停了；另存現有資料那步另存的是精靈剛建的空資料庫，照做即可）。**先不要啟動。**
6. （選用）放回另外保存的金鑰：把保存的 `key-*.xml` 複製進新主機的金鑰目錄。新主機精靈建立的金鑰檔留著，不用刪。
   - **Windows**：`Copy-Item <金鑰保存處>\key-*.xml C:\ProgramData\Formwright\data\keys\`
   - **Ubuntu**：`sudo sh -c 'set -e; cp <金鑰保存處>/key-*.xml /var/lib/formwright/data/keys/; chown formwright:formwright /var/lib/formwright/data/keys/*.xml; chmod 600 /var/lib/formwright/data/keys/*.xml'`（同上，萬用字元要在 root 的 shell 裡展開；任一步失敗就停，不要啟動）
   - **Docker**：`docker compose run --rm --no-deps -v "<金鑰保存處>:/k:ro" --entrypoint sh formwright -c "cp /k/key-*.xml /app/data/keys/"`
7. 啟動：Windows `Start-Service Formwright`；Ubuntu `sudo systemctl start formwright`；Docker `docker compose start formwright`。開網頁，用**舊的**管理員帳號密碼登入，確認資料與附件。
8. 沒有放回金鑰時，登入要輸入雙因素驗證碼的帳號，驗證器 App 的碼會被拒絕，改點「改用復原碼」登入，再到「帳號安全」重新綁定；寄信設定要重填密碼。手機和復原碼都不見的使用者，請系統管理員在「使用者」頁「重設雙因素」。唯一的系統管理員連復原碼也沒有時，用[`Auth__ResetAdminPassword`](#環境變數) 救援：安裝版在設定檔 `formwright.json`（位置見[預設位置](#預設位置)）最外層加 `"Auth": { "ResetAdminPassword": "<暫時密碼>" }`（長度要符合舊系統的「密碼最短長度」政策，預設 8 碼；不知道舊系統設多少時用 128 碼的隨機密碼（政策上限就是 128）；長度不足時服務會啟動失敗，log 會寫原因），重啟服務，用 `admin` 與暫時密碼登入、改密碼、重新綁定雙因素後，把這段刪掉再重啟（這個救援方式在安裝版沒有演練過）。

還原後看得到、但不用處理的現象：

- 備份歷程裡，被還原的那一份顯示「中斷」。備份的資料庫快照是在那份備份執行當中拍的，所以快照裡它還沒做完。服務啟動後，備份執行器第一輪在備份位置找到它的清單，就把它標成中斷、放掉它帶著的附件鎖，之後可以直接「立即備份」，不必等。點開那一列，「錯誤摘要」寫明它在 `sets/` 裡的檔案齊不齊全（只比檔案在不在與大小，不重驗資料庫檔內容）：寫「檔案齊全、大小相符，可以用來還原」的照樣可以再用；寫「缺檔或大小不符」的改用其他份。
  - 備份位置裡沒有那一份的清單、或清單檔壞掉缺欄位時（例如沒把 `sets/` 一起複製過來，或複製到一半），系統分不出它是不是另一台正在跑的備份：等最後一次心跳超過 5 分鐘才標中斷，沒有上面的說明；附件鎖最多等到快照後 30 分鐘到期，這段時間新的備份顯示「進行中」並等待，也不能清孤兒附件。備份位置沒設定、無效或和資料庫記的不一致時，執行器整個不動作，那一筆會一直停在「進行中」，先把位置修好（下面第 4 步）。

### 移除

- **Windows**：「設定 → 應用程式」解除安裝。預設保留資料，要連資料一起刪就在詢問時選「是」（靜默解除安裝帶 `/DELETEDATA`）。
- **Ubuntu**：`remove` 只移除程式與服務，資料與設定保留，之後可重新安裝；`purge` 連資料、設定、升級紀錄（`/var/lib/formwright/logs/`）與服務帳號一併刪除，要輸入 `yes` 確認（沒有終端機時加 `--yes`）。備份位置設在預設目錄之外時不會被刪，腳本會列出路徑。
- **Docker compose**：`docker compose down` 保留 volume；`docker compose down -v` 連資料與備份 volume 一起刪。

### 資料庫與備份工具

預設 SQLite，不必另外安裝資料庫。要用 PostgreSQL，在精靈的「資料庫」步驟展開「進階」貼上連線字串；Docker 映像已內附 `pg_dump`，Windows 與 Ubuntu 要自己安裝 PostgreSQL 用戶端工具（`pg_dump` 版本不可低於資料庫伺服器），否則精靈的環境檢查會亮紅燈。Windows 的用戶端工具要裝在 `C:\Program Files`（或 `Program Files (x86)`）底下：升級前備份由安裝程式以系統管理員身分執行，為了不讓其他帳號換掉工具或旁邊的 DLL，系統管理員身分只執行這兩個位置的 `pg_dump`（`pg_restore` 要在同一個目錄）；`Backup:PgDumpPath` 或 `PATH` 指到別處時升級前備份會失敗、升級中止。

### 設定檔遺失

設定檔遺失但資料還在時，精靈的環境檢查會亮「已有資料」紅燈，並且不會覆蓋資料。處理方式：找回原本的設定檔，放回畫面上列出的路徑後重啟服務；找不到就聯絡支援。

### 看 log

- Windows：事件檢視器（Windows 記錄 → 應用程式）。
- Ubuntu：`journalctl -u formwright`。升級前備份那一次的輸出不在 journal，在 `/var/lib/formwright/logs/`（用 `sudo` 讀）。
- Docker compose：`docker compose logs formwright`。

## 本機試跑容器

容器以 Production 環境執行，`admin` 沒有預設密碼：請加 `-e Auth__InitialAdminPassword=...`，或從啟動 log 找隨機密碼。

```bash
docker build -t dynamic-modules . && docker run -p 8080:8080 dynamic-modules
```

開 `http://localhost:8080`。

## 廠商維運中心（ops-center）

廠商自己用的監控，獨立於產品部署在 Cloudflare Workers＋D1（設計：[O3 廠商維運中心](superpowers/specs/2026-12-05-o3-vendor-ops-center-design.md)）。目前做到 o3c：外部探測 Demo、推播到廠商的 Telegram 與信箱、每日心跳、GitHub 看門狗、控制台（Telegram 一次性登入碼）、地端版的匿名錯誤回報收件（跨安裝聚合、新指紋與擴散推播）、版本清單與發版登記，以及雲端實例的事件快照收件（事件比對、推送中斷、推送金鑰）。程式在 `ops-center/`，測試指令見 [CONTRIBUTING.md](../CONTRIBUTING.md#測試)。

| Worker | 做什麼 |
|---|---|
| `fw-ops-ingest` | 每分鐘 cron：探測、送推播佇列、判斷雲端實例推送中斷；每日 UTC 00:05：探測彙總、靜音心跳、清理；`GET /health` 給看門狗；`POST /v1/push` 收雲端實例的事件快照（HMAC 簽章） |
| `fw-ops-console` | 控制台畫面與 `/api/*`（總覽、實例、事件、探測、設定、匿名回報、版本） |
| `fw-ops-public` | 不需登入的公開端點：`POST /v1/telemetry`（地端匿名回報）、`GET /v1/releases`（版本清單）。只靠格式驗證與限流（Rate Limiting binding 依來源 IP 與安裝識別碼每分鐘限次，外加 D1 的每日計數；方案不提供 binding 時在 `wrangler.example.jsonc` 拿掉那段，只剩每日計數），不存 IP、關閉 Workers Logs |

D1 有兩個資料庫：`ops_core`（探測、推播、控制台、設定）與 `ops_anon`（匿名回報與版本清單，和其他資料分開；三個 Worker 都綁）。資料表由 `ops-center/migrations/core/`、`ops-center/migrations/anon/` 在部署時套用（不是執行期 DDL）。發版登記 `POST /v1/admin/releases` 在 `fw-ops-ingest`，要 HMAC 簽章。

### 部署

`main` 上改到 `ops-center/**` 時，`.github/workflows/ops-center.yml` 先跑測試，通過後部署；也可以手動觸發。repo 只有範例設定 `ops-center/wrangler.example.jsonc`，部署時產生真正的 `wrangler.jsonc`（不進 repo）。

部署需要的 GitHub secrets，缺任何一個 workflow 就失敗並列出缺的名稱：

| Secret | 內容 |
|---|---|
| `CLOUDFLARE_ACCOUNT_ID` | 維運中心專用 Cloudflare 帳號的 ID |
| `CLOUDFLARE_API_TOKEN` | 部署用 API token：Workers Scripts 編輯、D1 編輯，範圍只限這個帳號 |
| `TELEGRAM_BOT_TOKEN`、`TELEGRAM_CHAT_ID` | 推播與控制台登入碼都只送到這個聊天 |
| `RESEND_API_KEY`、`VENDOR_ALERT_EMAIL` | 寄給廠商信箱（研發期用 Resend 的測試寄件地址，只能寄給 Resend 帳號本人的信箱） |
| `CONSOLE_SESSION_KEY` | 控制台登入碼與 session 的雜湊金鑰：32 位元組亂數、base64url，例如 `openssl rand -base64 32 \| tr '+/' '-_' \| tr -d '='` |
| `OPS_CENTER_RELEASE_KEY` | 發版登記的 HMAC 金鑰（o3b）：同一個值部署成 `fw-ops-ingest` 的 Worker secret `RELEASE_HMAC_KEY`，`release.yml` 也用它簽章。產生方式同上 |
| `OPS_CENTER_KEY_SEALING_KEY` | 推送金鑰的密封金鑰（o3c）：同一個值部署成 `fw-ops-ingest` 與 `fw-ops-console` 的 Worker secret `KEY_SEALING_KEY`；D1 只存密封後的推送金鑰。產生方式同上。換掉這把＝既有的推送金鑰全部解不開，每個雲端實例都要重新產生金鑰 |

- D1 資料庫 ID 不存 secret：workflow 用 `wrangler d1 list --json` 依名稱找 `ops_core`、`ops_anon`，找不到就建立。
- 發版登記：`release.yml` 建好 GitHub Release 後跑 `ops-center/scripts/register-release.mjs`，把正式版（預發版跳過）登記到維運中心；tag 註解含 `[security]` 時標「含安全修正」。要設 repository variable `OPS_CENTER_INGEST_URL`（`https://fw-ops-ingest.<子網域>.workers.dev`）與上面的 secret；維運中心連不上時這一步只留警告，不讓發版失敗，可以事後在控制台「版本」分頁補登。
- 產品端要送匿名回報與查新版本，地端安裝的 `OpsCenter__PublicUrl` 填 `https://fw-ops-public.<子網域>.workers.dev`（見[環境變數](#環境變數)）。
- 雲端實例要推送事件，照下面的[雲端實例的推送設定](#雲端實例的推送設定)。
- 推播訊息裡的控制台連結由 workers.dev 子網域組出；取不到子網域時照樣部署，只是訊息不附連結（workflow 會留警告）。
- secrets 以 `wrangler deploy --secrets-file` 隨部署寫入；暫存檔在 runner 暫存目錄，部署完就刪。

### 第一次部署後

1. 開 `https://fw-ops-console.<子網域>.workers.dev`，按「送登入碼」，把 Telegram 收到的 8 碼輸入登入。
2. 到「探測」新增目標：目前實際對外的 Demo 的 `/api/health/ready`，間隔 60 分鐘（使用者 2026-12-06 裁決）。網址只存在 D1，換平台時改這個值即可，不必改程式。
3. 到「設定」按「測試 Telegram」「測試 Email」，確認兩個通道都收得到。

⚠️ 部署完請**先做第 2 步新增 Demo 探測目標**。還沒有任何啟用中的探測目標時，`/health` 回 503 `noTargets`（看不出 cron 有沒有在跑，不當成正常），所以在新增目標之前，GitHub 看門狗會送一則原因是 `HTTP 503，status=noTargets` 的「維運中心沒有回應」，這是預期的；新增目標後（還沒有樣本的目標從建立時間起算），下一輪看門狗會推「維運中心恢復」。

### 看門狗

兩道從外面看維運中心自己有沒有掛：

- **每日心跳**：每天台灣時間 08:05 左右，Telegram 收到一則靜音的「維運中心正常」（目標數、昨天推播數、D1 寫入估計）。哪天早上沒收到就是出事了。可以在控制台「設定」的 Telegram 推播規則關掉，但關掉後就只剩 GitHub 看門狗一道。
- **GitHub 看門狗**：`.github/workflows/ops-center-watchdog.yml` 每 10 分鐘打 `fw-ops-ingest` 的 `/health`。最後一筆探測樣本比「目標間隔＋15 分鐘」還舊（cron 沒在跑）、503、逾時或連不上，就從 GitHub 直接呼叫 Telegram（不經 Cloudflare）推「維運中心沒有回應」；恢復時推「維運中心恢復」。同一次故障只推一次：以「告警已送達」去重（狀態存在 artifact `watchdog-state`），Telegram 當下送不出去時下一輪會重送；Actions 頁面每次健康或推播失敗都是紅色。看門狗用的 secrets 是 `CLOUDFLARE_ACCOUNT_ID`、`CLOUDFLARE_API_TOKEN`（查 workers.dev 子網域）、`TELEGRAM_BOT_TOKEN`、`TELEGRAM_CHAT_ID`。
- 限制：GitHub 排程在高負載時會延遲；公開 repo 60 天沒有任何活動會停用排程。

### 控制台登入的設定

- 登入碼只送 `TELEGRAM_CHAT_ID`，5 分鐘有效、只能用一次；`TELEGRAM_*` 或 `CONSOLE_SESSION_KEY` 沒設定時一律拒絕登入。
- 全部 session 與未用的登入碼要立刻作廢：換掉 GitHub secret `CONSOLE_SESSION_KEY` 再手動觸發 `ops-center.yml`。
- Telegram 送不出登入碼時出廠不改寄 Email。要開備援：把 `ops-center/wrangler.example.jsonc` 的 `CONSOLE_LOGIN_EMAIL_FALLBACK` 改成 `on`、推上 main 重新部署；備援只寄 `VENDOR_ALERT_EMAIL`。
- 有效期、次數、發碼上限、session 逾時等門檻在控制台「設定」分頁調，範圍是寫死的安全底線。

### 雲端實例的推送設定

每個雲端實例（`Ops__Edition`＝`Cloud`）各自一把推送金鑰：

1. 控制台「實例」頁按「新增」建立實例（代碼只收小寫英數與連字號），點實例名稱打開明細，在「推送金鑰」按「新增金鑰」。金鑰只顯示這一次，按「複製金鑰」存好再按「我已保存」。
2. 在該實例的部署平台設 `OpsCenter__IngestUrl`（`https://fw-ops-ingest.<子網域>.workers.dev`）、`OpsCenter__PushKeyId`、`OpsCenter__PushKey`（後兩項用 secret），重新部署。
3. 實例的「維運監控 → 維運中心」的「事件推送」卡狀態變成「正常」；控制台「實例」頁看得到最後推送時間。
4. 換金鑰：在控制台再按一次「新增金鑰」，舊金鑰進入輪替、在設定 `push.keyRetireDays`（出廠 7 天）內仍然有效；把新的值部署到實例後，可以提早按「撤銷」。金鑰外洩時直接撤銷，該實例下一輪推送就被拒（「事件推送」卡顯示「推送被拒：金鑰無效或已撤銷，請聯絡廠商」）。

推送間隔是實例的政策「事件推送間隔」（`ops.centerPushMinutes`，出廠 1 分鐘）。多久沒收到推送算中斷（`push.staleMinutes`，實際門檻再加上心跳合併間隔 `push.heartbeatWriteMinutes`，出廠合計 20 分鐘；實例的推送間隔調大時，門檻至少是推送間隔的兩倍再加心跳合併間隔）、嚴重事件重推間隔、回歸是否提高嚴重度、雲端事件推播規則都在控制台「設定」分頁調。

### 雲端實例的寄信設定

雲端實例寄給客戶的信（帳號信、告警信）由實例自己寄，不經維運中心；Render 免費方案擋 25、465、587 埠，所以用 Resend 的 SMTP 2587 埠。在該實例「系統管理 → 寄信設定」填：

| 欄位 | 值 |
|---|---|
| 主機 | `smtp.resend.com` |
| 埠 | `2587`（STARTTLS） |
| 帳號 | `resend` |
| 密碼 | 該實例專用的 Resend API key（只給寄信權限，不和維運中心共用） |
| 寄件地址 | Resend 驗證過的網域上的地址 |

⚠️ Resend 驗證網域要先有自有網域；研發期的測試寄件地址只能寄給 Resend 帳號本人，不能拿來寄客戶。

### 本機試跑

```bash
cd ops-center && bun install && bun run build:ui
CLOUDFLARE_ACCOUNT_ID=local D1_OPS_CORE_ID=00000000-0000-0000-0000-000000000000 \
  RESEND_FROM='Ops <onboarding@resend.dev>' CONSOLE_URL=http://localhost:8787 node scripts/gen-wrangler.mjs
printf 'TELEGRAM_BOT_TOKEN=…\nTELEGRAM_CHAT_ID=…\nCONSOLE_SESSION_KEY=…\n' > .dev.vars   # 不進 repo
npx wrangler d1 migrations apply ops_core --local --env console
npx wrangler dev --env console --port 8787
```

本機資料在 `ops-center/.wrangler/`（不進 repo）。`__Host-` cookie 在 `http://localhost` 可以用（Chromium 實測）。
