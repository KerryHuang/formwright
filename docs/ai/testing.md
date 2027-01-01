# 測試怎麼跑（給 AI agent）

全套約 30 分鐘、很吃 CPU。開發時只跑窄範圍；多條線的測試類別在整合分支上合併跑一次（`.plugharbor/unattended.md`「波次」）；合併前由 CI 跑輕量 gate，全套每天對 main 跑一次。

## 測試專案

| 專案 | 位置 | 內容 |
|---|---|---|
| DomainTests | `backend/tests/DynamicModules.DomainTests` | 純領域邏輯，最快 |
| ApplicationTests | `backend/tests/DynamicModules.ApplicationTests` | 服務層、EF＋SQLite（雙跑集另跑 PostgreSQL） |
| WebAPITests | `backend/tests/DynamicModules.WebAPITests` | 整合測試，最慢、最怕 CPU 爭用 |
| 前端 | `frontend`（`*.vitest.spec.ts`） | vitest、vue-tsc、quasar build |
| 瀏覽器主線 | `e2e`（`tests/*.spec.ts`） | Playwright 打本機正式建置＋Demo 資料 |

- 後端 `[Theory]` 的資料（`MemberData`、`TheoryData`）只放可序列化的值（字串、數字、列舉等）；要用 request 物件或 `JsonElement` 時，資料放在靜態陣列、Theory 參數改用編號。否則 `--list-tests` 把整組收成一筆，CI 切份比對「清單數＝執行數」會失敗（2026-11-21 mcp2a `McpWriteTargetsTests`）。

## 開發時：只跑窄範圍

```bash
# 後端：指定一個專案＋filter，不跑整個 sln
cd backend
dotnet test tests/DynamicModules.ApplicationTests --filter "FullyQualifiedName~TaskRule"

# 前端：指定檔案，限制 worker 數
cd frontend
bunx vitest run src/application/dynamic/queries --maxWorkers=2
bun run typecheck
```

改到日期時間解析或報表日期時，本機加跑一次 `TZ=UTC dotnet test ... --filter ...`（開發機是台北時區，會掩蓋誤用主機時區的錯；CI 跑 UTC）。

改到共用的種子資料、應用程式套件或 i18n 檔，就擴大到 `SeedDataTests`、`AppCatalogChecks`、`locales.vitest.spec.ts`。

## 瀏覽器主線（Playwright）

```bash
cd e2e
bun install && bunx playwright install --only-shell chromium   # 第一次
bun run e2e                       # 建站台＋跑全部
bunx playwright test tests/task.spec.ts   # 沒改產品程式時不必重建
```

- 站台在 `127.0.0.1:5181`，和本機 Demo（5180／9180）不相撞；啟動時埠已被占用會直接失敗。**同一台機器一次只跑一份**（含別的 worktree）：兩份同時啟動、啟動前都沒偵測到對方時，後者會打到前者的站台。
- 每次執行都重新產生 Demo 資料（本機約 1 分鐘，很吃 CPU，不和其他重測試同時跑），資料放 `e2e/.data/`。
- `PATH` 上的 `dotnet` 沒有 8.0 執行階段時，加 `DOTNET=<8.0 的 dotnet 路徑>`。
- 案例依賴 Demo 劇本的記錄與任務名稱；改劇本時一起改案例。定位用 `data-testid` 與畫面文字，不用 CSS class；不寫固定秒數等待、不加重試。

## PostgreSQL 雙跑集

正式版資料庫是 PostgreSQL。測試預設跑 SQLite；設 `FORMWRIGHT_TEST_DB=postgres` 時，共用的測試基礎（ApplicationTests 的 `TestDb`、WebAPITests 的 `TestApp`）改用 PostgreSQL（Windows 用 `set`／`$env:` 設同一個變數）。

- 伺服器：Testcontainers 起 `postgres:16-alpine`（要 Docker Desktop、OrbStack 或 colima），一個測試行程一個容器，跑完自動清掉。設了 `FORMWRIGHT_TEST_PG`（可以 `CREATE DATABASE` 的連線字串，例如 Homebrew 裝的本機 PostgreSQL）就改用它、不起容器。
- 資料隔離：第一次用到時建樣板資料庫並套 migration，之後每個 `TestDb`／`TestApp` 從樣板複製一個資料庫、結束時刪掉。
- 分類（xUnit trait）：`Category=Postgres` 是雙跑集，夜間全套在 SQLite 之外另在 PostgreSQL 上跑這一組；`Category=SqliteOnly` 只在 SQLite 有意義（要寫原因）。只在 PostgreSQL 有意義的案例用 `[PostgresFact]`，SQLite 跑時略過。
- **規則**：新增或修改 repository、並行、raw SQL、migration 相關的測試，類別加 `[Trait("Category", "Postgres")]` 進雙跑集，並在 PostgreSQL 跑過一次。raw SQL 的識別字一律加雙引號。
- 並行測試要證明「不靠序列化也正確」時，`TestApp` 設 `WithoutWriteSerialization = true`（無鎖模式：閘門與全庫鎖都不做事，只在 PostgreSQL 有作用），例如 `SchedulerNoLockTests`。
- 自己組 DI 的 ApplicationTests 用 `TestDb.AddProviderServices(services)` 註冊方言與交易管理，不直接寫 `SqliteDialect`／`EfTransactionManager`。
- 產品內備份的 PostgreSQL 案例（`PostgresDatabaseBackupTests`、`BackupPostgresTests`）要真的跑 `pg_dump`／`pg_restore`（`[PgDumpFact]`）：設 `FORMWRIGHT_TEST_PG_DUMP`（`pg_dump` 的路徑，同目錄要有 `pg_restore`）或放在 `PATH`，主版本不小於 16；找不到就略過並寫明原因。CI 的 PostgreSQL job 設 `FORMWRIGHT_TEST_REQUIRE_PG_DUMP=1`，找不到不略過、直接失敗。程序處理（密碼、程序樹）用假的 shell 指令稿，不需要用戶端，Windows 略過。

```bash
cd backend
# 窄範圍：一個類別在 PostgreSQL 上跑
FORMWRIGHT_TEST_DB=postgres dotnet test tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~Ops.SchedulerTests"
# 雙跑集（夜間全套的 PostgreSQL 步驟）；命令列 filter 會蓋掉 csproj 的預設，要自己再排除 Benchmark
FORMWRIGHT_TEST_DB=postgres dotnet test tests/DynamicModules.ApplicationTests --filter "Category=Postgres&Category!=SqliteOnly&Category!=Benchmark"
FORMWRIGHT_TEST_DB=postgres dotnet test tests/DynamicModules.WebAPITests --filter "Category=Postgres&Category!=SqliteOnly&Category!=Benchmark"
```

全套在 PostgreSQL 上試跑（不進 gate，動到 Persistence、migration、交易或上線前手動跑）：把上面的 filter 換成 `Category!=SqliteOnly&Category!=Benchmark`。

## 應用程式快照（WebAPITests，#255）

經 HTTP 開內建應用程式（銷售約 1 秒、庫存約 4 秒，CI 約三倍）是 WebAPITests 大類別的主要固定成本。`backend/tests/DynamicModules.WebAPITests/AppSnapshots.cs` 把「開啟動作序列」當鍵：行程內第一次真的經 HTTP 開、存資料庫快照，之後同序列直接把資料庫換成快照（SQLite 用 backup API 複製進主機自己的記憶體庫；PostgreSQL 以 `PostgresTestServer.ReplaceDatabaseAsync` 用來源庫 `CREATE DATABASE … TEMPLATE` 同名重建）。

- **走快照的入口**：`SalesRig.OpenAsync`、`AccountingRig.OpenAsync`（開會計＋放人員當一步）、`InventoryRig.OpenAsync`（整串開採購、開庫存、放人員當一步）、`SharedMasterRig.OpenOkAsync`、`ItemMasterTests.Open`，都經 `AppSnapshots.StepAsync`／`OpenPackageAsync`。新工具要開應用程式就走同一個入口，不要自己 `PostAsJsonAsync(.../open)`。開啟前要直接寫資料庫的準備動作（銷售的業務部）要放進同一步並經 `AppSnapshots.OwnWrite`，否則主機會脫離快照、每個測試都真的開一次（#603 之前的 `SalesRig` 就是這樣）。
- **安全條件**（fail closed：任一不成立就真的開，並讓該主機之後都不再走快照；快照只是最佳化，不能改變任何測試的成敗）：主機是預設樣貌（`TestApp.SnapshotShaped`：示範人員已種、X-User 驗證、記憶體庫、沒有 `Settings`、`ExtraServices`、攔截器）；這一次呼叫的 client 只帶 `X-User: admin`，沒有語系或任何其他預設標頭（每次進入都重查，不信任 `AsUser` 當時的身分）；主機啟動後除了快照自己發的開啟請求（帶 `X-Snapshot-Open` 標頭）沒有任何寫入。寫入偵測（`TestApp.ForeignWriteMark`）計非 GET／HEAD 請求，以及所有經 EF 送出、命令文字不是 SELECT／PRAGMA／交易控制字的命令（SaveChanges、`ExecuteUpdate`、`ExecuteDelete`、raw SQL；`WITH` 也算寫）。同一主機的快照步驟以主機層級的鎖序列化；等別的測試建完快照後、還原前會再驗一次條件；建快照期間若出現不屬於開啟的寫入，或擷取失敗，只放棄發布，真開的結果照常回傳。
- **要接 MCP 的主機**：`McpTestKit.NewApp` 帶 `ExtraServices`、又先建使用者，所以一律真的開；要開內建應用程式的測試改用 `McpTestKit.NewSnapshotApp()`（只設 `TestApp.ConnectionSource`，進快照鍵），要用的帳號開完應用程式再 `EnsureUser`。準備步驟一律「全部開完才寫資料」。計畫類測試（`PlanReorderTests`、`PlanMrpTests`）原本每案都真的重開四個套件，就是漏了這兩點（#413）。
- **固定時鐘**（#603）：可以走快照；主機啟動時與該步驟當下的 `Clock.Fixed` 都進快照鍵，時間不同的主機不共用。要讓同類別的測試共用快照，固定時鐘用常數，不要用 `DateTime.Now` 算出來的值。
- **快照只活在一個測試行程裡**：每次執行重建，改了程式或內建套件不會拿到舊的；每個主機拿到的是複本（SQLite backup API、PostgreSQL `CREATE DATABASE … TEMPLATE`），寫入互不相見。
- **已知限制**（主控裁決不處理，2026-12-07 經 domain-advisor 判為技術題定案）：(1) 測試自己開連線（`SqliteConnection`、`NpgsqlConnection`）繞過 EF 直接寫資料庫，偵測不到；(2) 同一主機在快照步驟進行中又有另一條並行流程對它寫入，檢查與還原之間的空窗不處理（測試對同一主機本來是循序使用）。要先寫資料再開應用程式的測試，請走 EF 或 HTTP（會被偵測、自動退回真開），或加 `Settings`／不用 rig 開啟，不要靠直接連線。
- **寫入判斷與歸屬**：命令文字去註解、轉大寫後，多陳述式、第一個字不是 SELECT／PRAGMA／交易控制字（EXPLAIN 不算）、或任何位置出現 INSERT／UPDATE／DELETE／CREATE／DROP 等寫入字（單字邊界）都算寫，誤判只會退回真開。開啟請求的標頭值是每次開啟隨機產生、登記在主機上的權杖，自己帶任意值的請求不會被當成開啟動作；同主機快照步驟內再呼叫快照步驟（重入）直接真開，不會死結。
- **為什麼透明**：開啟只寫資料庫，不碰附件與列印範本目錄、不改任何 singleton 快取（`CachedSystemPolicy` 依 TTL 與寫入序號重讀資料庫，開啟不改政策）；rig 需要的回應 JSON（模組鍵、id）隨快照保存。
- **關掉與對照**：`FORMWRIGHT_NO_APP_SNAPSHOT=1` 一律真的開；`FORMWRIGHT_APP_SNAPSHOT_STATS=<檔>` 在行程結束寫入 `hits／builds／real` 次數，確認快照真的被用到。
- 真的經 HTTP 開啟的覆蓋：每把鍵的第一個測試（本機量到：同一批 14 個類別 hits=14、builds=4、real=56）；先匯入再開的案例（`BuiltInAppsMasterTests` 多數、`AppUpgrade*`）、直接 POST open 的類別，以及任何加了設定、服務替換或攔截器的主機都不經快照。

## 合併前：gate（GitHub Actions）

功能分支推上 GitHub 會跑 `.github/workflows/gate.yml`。一般分支只跑輕量範圍：改到後端時跑 DomainTests、ApplicationTests（不含 `Dynamic.Demo`）並編譯 WebAPITests，改到前端時跑 test／typecheck／build。碰到高風險路徑（權限、migration、PostgreSQL、CI 本身）自動跑全套；清單見 [CI 流程](../ci.md) 的「範圍」。用 `bash scripts/unattended/ci-wait.sh <sha>` 等結果。

- 公開 repo：推分支前先跑外洩掃描。
- **輕量 gate 不跑 WebAPITests 與 Demo 產生測試**，錯了要到每日整測才紅。改到 API 就在本機跑對應的 WebAPITests 類別，改到 Demo 產生就跑對應的 `Dynamic.Demo` 類別，再推分支。
- 其他動到交易或鎖、但不在高風險清單裡的段，合併前手動跑一次全套，等它綠燈：`gh workflow run gate.yml --ref <分支> -f full=true -f pg=true`。
- 本機完整 gate `bash scripts/unattended/gate.sh <worktree 絕對路徑>` 留作備援；跑的時候同一台機器不跑其他測試或 build。
- 分片依 `scripts/ci/shard-weights.tsv` 的類別秒數分配。新增吃 Demo 快照（`DemoSnapshot`、`DemoGeneratedFixture`）的類別，要在表裡加一列並在第三欄填 `demo-a` 或 `demo-b`；沒加的話，它所在的那份會多產生一次快照（CI 上約 12 分鐘）。規則見 `scripts/ci/shard-tests.sh` 開頭。
- 單一測試類別在 CI 上超過約 4 分鐘（看分片輸出的「最耗時的類別」）就拆成巢狀子類別，做法與驗證見 [CI 流程](../ci.md) 的「切份」。
- 細節與失敗處理見 `formwright-ship` skill（`.claude/skills/formwright-ship/SKILL.md`）。
- 各 workflow（gate、夜間全套、Demo 每日部署、官網）的整體流程見 [CI 流程](../ci.md)。

## 異常判讀

- **大量逾時、時間是平常好幾倍**：先查電腦有沒有睡過 `pmset -g log | grep -E "Entering Sleep|DarkWake to FullWake"`（macOS）。是睡眠或爭用就照原樣重跑，不改測試、不加長逾時。
- **只在完整 gate 失敗、單獨跑會過**：多半是 CPU 爭用，先單獨重跑那個專案確認。
- **PostgreSQL 測試環境無法啟動**：Docker 沒有在跑（`docker info` 失敗），或沒設 `FORMWRIGHT_TEST_PG`。不會默默跳過；gate 一開始會叫起 Docker Desktop，到 PostgreSQL 步驟前最多再等 60 秒。
- **`53300: too many connections` 或取不到池連線**：測試容器開了 `max_connections=300`；外部伺服器的上限可能較低，調高或改用容器。也檢查新測試是否沒 Dispose `TestApp`／`TestDb`（資料庫與連線池跟著它們清）。
- **`source database "fw_template_…" is being accessed by other users`**：有測試連到樣板資料庫上。樣板只在建立時連一次，測試要用 `PostgresTestServer.CreateDatabaseAsync()` 給的連線字串，不要自己連樣板。
- **只在 PostgreSQL 失敗的 `42P01 relation "dynamic_xxx" does not exist`**：raw SQL 的識別字沒加雙引號，PostgreSQL 把它折成小寫。
- **新增種子使用者或資料後計數斷言壞掉**：改種子前先 grep 既有測試對那些資料的斷言。
