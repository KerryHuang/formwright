# Formwright ERP 路線與進度

這份文件只放開發順序與工作段表，是進度的單一來源，每段上線後更新狀態。各段的設計理由留在設計文件（`docs/superpowers/specs/`），設計文件不維護段狀態。路線的目的、已定決定、鐵則與階段內容見[路線設計](superpowers/specs/2026-11-06-erp-roadmap-design.md)。

逐項功能的完成狀態見[功能總清單](feature.md)，每段上線時一併打勾。

## 工作段

表格列序是偏好的開發順序：已上線的段在最前，其後依使用者裁決排序。非等不可的前置寫在功能清單項目的 `⛔ 等：`，不靠列序表達。

| 工作段 | 內容 | 狀態 | 設計 |
|---|---|---|---|
| t1a、t1b、t2、t3a、t3b | 任務資料表、權限、API；留言、@、附件；站內通知與到期提醒；前端任務區塊、我的任務、通知鈴與首頁卡片 | ✅ 已上線（2026-11-11，9aa90b25） | [任務管理](superpowers/specs/2026-11-10-task-management-design.md) |
| t4a1、t4a2、t4b、t4c、t4d、t5 | 任務規則（定義、引擎、手動套用）、套件格式 7、設計器分頁、逐模組開關、Demo 與文件 | ✅ 已上線（2026-11-11，c0005bd0） | [任務管理](superpowers/specs/2026-11-10-task-management-design.md) |
| a1、a2a、a2b | 組織骨架；簽核定義、版本、約束驗證；送出、同意、退回、撤回（含 a2b2：查詢、簽核中心 API、防少簽補強） | ✅ 已上線（2026-11-10，067b0195） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) |
| a2c | 重新比對、預覽、臨時讀取權 | ✅ 已上線（2026-11-11，5c0bab07；程式與測試已在 main，功能清單已勾） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) |
| m1、i1、i2a、i2b、i2c | 多語系：模組選單分區、前端寫死文字、後端語系機制、記錄寫入與簽核訊息 | ✅ 已上線（2026-11-11，0dd0e2ea） | — |
| s2c、s3a | 應用程式整合層；報表資料庫端聚合 | ✅ 已上線（2026-11-08，751162c6） | [應用程式整合](superpowers/specs/2026-11-09-app-integration-design.md)、[報表資料庫端聚合](superpowers/specs/2026-11-10-report-db-aggregation-design.md) |
| p1a | 政策後端基礎：政策登記、讀值服務、模組覆寫表與 migration、政策 API；接上 A1、A2 | ✅ 已上線（2026-11-11，1b67aa23） | [政策設定](superpowers/specs/2026-11-11-policy-settings-design.md) §9 |
| p1b | 政策前端：系統「政策設定」頁、模組設計「政策」分頁；任務規則畫面改讀生效值 | ✅ 已上線（2026-11-11，1b67aa23） | [政策設定](superpowers/specs/2026-11-11-policy-settings-design.md) §9 |
| p1c | 任務與通知政策：A6、A7、A13、A14 | ✅ 已上線（2026-11-11，1b67aa23） | [政策設定](superpowers/specs/2026-11-11-policy-settings-design.md) §9 |
| p1d | 附件政策：A20（含部署設定檔當出廠值） | ✅ 已上線（2026-11-11，1b67aa23） | [政策設定](superpowers/specs/2026-11-11-policy-settings-design.md) §9 |
| a2d1 | 簽核鎖定寫入：鎖定狀態、鎖定欄位與明細的寫入守衛（只驗 SQLite，PostgreSQL 在 pg0 後補驗） | ✅ 已上線（2026-11-12，ef3c00ab） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md)、[政策設定](superpowers/specs/2026-11-11-policy-settings-design.md) §9 |
| a4b | 前端：送簽畫面與簽核中心 | ✅ 已上線（2026-11-12，6ac7ec80） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) |
| a6 | CRM 設計案與簽核 Demo、文件 | ✅ 已上線（2026-11-12，026620fd） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) |
| a2d2 | 附件：上傳改走記錄寫入管線、失敗不留檔；簽核中、鎖定、已記帳的單據不能上傳（只驗 SQLite，PostgreSQL 在 pg0 後補驗） | ✅ 已上線（2026-11-12，be0dda9e） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) §8.5 |
| a2d3 | 整批重算：固定簽核中、鎖定狀態的單據與其明細列，欄位對話框提示保留筆數（只驗 SQLite，PostgreSQL 在 pg0 後補驗） | ✅ 已上線（2026-11-13，2a596156） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) §8.6 |
| a2d4 | 進行中實例守衛：有簽核中的單據時，設計器不能改會改寫記錄值的定義，也不能拆掉實例要走的轉移與狀態（只驗 SQLite，PostgreSQL 在 pg0 後補驗） | ✅ 已上線（2026-11-13，568ba627） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) §8.6 |
| a2d5 | 鎖定資料守衛與閉包重檢：有單據停在鎖定狀態時不能整批解鎖、不能刪鎖定欄位的值；改公式、彙總、帶值後重檢可編輯欄位與條件閉包（只驗 SQLite，PostgreSQL 在 pg0 後補驗） | ✅ 已上線（2026-11-13，568ba627） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) §8.6、§9.2 |
| a2d6 | 簽核數值與開關政策：關卡數、每關人數、逾期時數、主管層數（可模組覆寫）、意見字數、發起人自簽、管理員略過轉移群組改讀政策設定（只驗 SQLite，PostgreSQL 在 pg0 後補驗） | ✅ 已上線（2026-11-13，22e61ad8） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md)、[政策設定](superpowers/specs/2026-11-11-policy-settings-design.md) §9 |
| a2d7 | 簽核收件人政策（備援對象、異常通知對象）；總收文件與設計寫回（只驗 SQLite，PostgreSQL 在 pg0 後補驗） | ✅ 已上線（2026-11-13，a651b8e6） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md)、[政策設定](superpowers/specs/2026-11-11-policy-settings-design.md) §9 |
| a4a | 前端：簽核設計器 | ✅ 已上線（2026-11-13，6821b793） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) |
| ci1 | gate 加速：合併前總檢查搬到 GitHub Actions、分路平行；依改動決定範圍（只改文件不跑、只改前端只跑前端、動到後端全跑）；功能分支外洩掃描通過才推（使用者 11-13 裁決） | ✅ 已上線（2026-11-13，c3d12146） | — |
| tz1 | 報表「今天、本月」等日期區間與無時區日期時間改用營運時區（Asia/Taipei），不依主機時區；修好後 CI 拿掉 `TZ` 覆寫。ci1 在 UTC 的 GitHub 機器上抓到：SQL 路徑依主機時區計算，Render 也是 UTC | ✅ 已上線（2026-11-13，b51c169d） | — |
| a5 | 套件格式 8：簽核流程；接手 CRM 設計案流程：套件內建，刪 `DemoApprovals`；採購單金額門檻的 Demo 在這裡驗收 | ✅ 已上線（2026-11-14，ef66fda7） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) |
| a3 | 轉交、管理員終止與改派、後加簽、個人代理設定、逾期提醒、臨時讀取的列印預覽（使用者 11-12 裁決） | ✅ 已上線（2026-11-14，a3a–a3d 3f584c8a、6a5dc263 等；a3e、a3f affc0766） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) |
| a3g | a3 收尾：Demo 補採購單列印範本、a3 裁決寫回設計文件、手冊總收 | ✅ 已完成（2026-11-14，b35c79e7；待上線） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) |
| fg1 | 簽核流程圖地基（fg1a 資料欄位、只有草稿的流程、執行期守門、分支數政策；fg1b 型別、參照、轉換；fg1c 結構驗證與共用案例；fg1d 警告、Application 驗證、總收）：圖形定義型別、結構驗證、sequence → graph 轉換、migration、分支數政策；API 仍不收 graph（只驗 SQLite，PostgreSQL 在 pg0 後補驗） | ✅ 已上線（2026-11-14，fg1a 301b0da1、fg1b＋fg1c 6a3681cb、fg1d d5ae6594） | [簽核流程圖](superpowers/specs/2026-11-13-approval-flowgraph-design.md) §17 |
| fg2 | 流程圖執行引擎（fg2a1–fg2g2 九段）：並行分支、全部到齊／任一到齊匯合、分支取消、退回與撤回延伸、重新比對、預覽與試算預計路徑、同一單據動作序列化、與 sequence 的等價性；API 開始接受 graph 存檔（沒有畫面，只能從 API 建立）、已存的 graph 流程可送出與簽核；通知節點、匯出仍不收 | ✅ 已上線（2026-11-15，9f3a7cb6）；回退下限 fg2g2 | [簽核流程圖](superpowers/specs/2026-11-13-approval-flowgraph-design.md) §17 |
| fg4 | 單據頁唯讀進度流程圖（fg4a 並行摘要文案、fg4b 後端進度圖資料、fg4c Vue Flow 與寬螢幕進度圖、fg4d 手機縮圖與全螢幕、節點細節；使用者 11-15 裁決提前到 fg3 之前，首次引入 Vue Flow；左到右排版）、並行時簽核摘要列出進行中的關 | ✅ 已上線（2026-11-16，fg4a 5959b8fc、fg4b 756eada5、fg4c ec502385、fg4d c40152d4）；<br>沒有資料變更，回退到任何更早版本都安全 | [簽核流程圖](superpowers/specs/2026-11-13-approval-flowgraph-design.md) §17 |
| fg3 | 拖拉式流程圖設計器（Vue Flow）：草稿與發布、四種寬度（手機只看圖＋改屬性），移除舊關卡編輯 | ✅ 已上線（2026-11-25，fg3g 52584cc5）：<br>fg3a 後端草稿與發布、fg3b 前端地基已上線（2026-11-16，4444d28a）；<br>fg3c 設計頁（看圖、改屬性、存草稿、發布，只開給流程圖格式與只有草稿的流程）已上線（2026-11-16，c0b4c82d）；<br>fg3d 試算疊圖與 Demo 流程圖範例流程（停用）已上線（2026-11-16）；<br>fg3e 結構編輯（節點面板、拉線、線上「＋」插入、刪除、復原重做、整理排版）已上線（2026-11-25，92b0b00b）；<br>fg3f 切換與移除舊對話框（所有流程走設計頁、卡片徽章含「有未發布的變更」#110、狀態機只算已發布）已上線（2026-11-25，b8477039）；<br>fg3g 進度圖讀手排版面已上線（2026-11-25，52584cc5）。沒有 migration，回退下限見計畫 fg3f 列 | [簽核流程圖](superpowers/specs/2026-11-13-approval-flowgraph-design.md) §17 |
| fg5 | 通知節點：站內通知、收件人解析、範本帶欄位值並依收件人權限遮蔽 | ✅ 已上線（2026-11-26，64433182）：fg5a 收件人解析與逐人可見性、fg5b 引擎推進與寫入、fg5c 鈴鐺與歷程顯示（7edaff2d）；fg5d 設計器與開放存檔、fg5e Demo（活動報名「活動取消通知」）、手冊、官網（64433182）。沒有 migration | [簽核流程圖](superpowers/specs/2026-11-13-approval-flowgraph-design.md) §17；[計畫](superpowers/plans/2026-11-25-flowgraph-fg5.md) |
| fg6 | 流程圖收尾：既有流程批次轉換、套件格式升版、手冊與文件 | ✅ 已上線（2026-11-26，bd683fe2）：啟動時把目前版本是關卡格式的流程批次轉成流程圖（每條一個交易、可重跑、資料庫忙碌整輪中止）；套件格式 9（`approvalFlows` 收 nodes／edges，格式 8 的 stages 開啟時轉換，匯出一律流程圖、不再擋啟用中的流程圖流程）；`app.schema.json`、手冊。沒有 migration；回退下限仍是 fg2g2，fg6 之後匯出的套件舊環境開不了 | [簽核流程圖](superpowers/specs/2026-11-13-approval-flowgraph-design.md) §17 |
| kb1、kb2 | 主管看部屬任務與重派；看板資料表、存檔與分享 API、欄查詢與移動 API | ✅ 已上線（2026-11-14，kb1 3d56fc56、kb2 74616b3f） | [任務看板、報表與甘特圖](superpowers/specs/2026-11-13-task-board-reports-gantt-design.md) §20 |
| kb3 | 任務看板畫面：清單／看板切換、拖拉改值、自訂看板與分享 | ✅ 已上線（2026-11-17，a9b9894d）；<br>看板欄查詢回應多帶 `config`，沒有 migration，回退到 kb2 安全 | [任務看板、報表與甘特圖](superpowers/specs/2026-11-13-task-board-reports-gantt-design.md) §20 |
| kr1、kr2、kr3 | 任務報表：任務進報表資料來源、條件量值與中位數、內建任務統計報表 | ✅ 已上線（kr3 2026-11-29，16eeb669：五份內建任務報表、人人可見只能另存、量值名稱、套件格式 11、業務儀表板負載卡與歷史任務 Demo）；<br>kr1 已上線（edce4f20：任務與任務事件資料來源、符合條件筆數、中位數、只算符合條件的加總與平均，API 層）；<br>kr2 已上線（a5f9122f：設計器選任務資料來源與新量值、報表頁期間與部門暫時篩選、下鑽點開任務、匯出帶篩選） | [任務看板、報表與甘特圖](superpowers/specs/2026-11-13-task-board-reports-gantt-design.md) §20 |
| st1、st2 | 子任務（一層、父任務顯示進度）；st1 拆 st1a 資料與可見性、st1b 狀態連動、st1c 報表層級（設計 §10.7.6） | ✅ 已上線（2026-11-18；st1a 3b093e25 資料與可見性、st1b f9e58417 狀態連動與 cascade、政策 A40、st1c cbe8b4cb 報表層級 -16、st2 子任務畫面、進度、三選一確認框、看板「顯示子任務」、Demo 行銷活動子任務）；<br>`TaskParent` 只有 SQLite 一份，PostgreSQL 那份隨 pg0 | [任務看板、報表與甘特圖](superpowers/specs/2026-11-13-task-board-reports-gantt-design.md) §20 |
| gt1、gt2 | 甘特圖：任務開始日、甘特檢視與拖拉調整日期；拆 gt1a–gt1c（gt1d 可選）、gt2a–gt2c（設計 §11.5） | ✅ 已上線（gt1d 可選，未做）：<br>gt1a 已上線（2026-11-18，bb9c1cf7；開始日欄位、驗證、到期日改早時開始日跟著移、T21、DTO、任務詳細與新增對話框、看板提示）；<br>gt1b 已上線（2026-11-18，3ed521bc）（甘特設定 `TaskGanttConfig`、`task-views` 收 `kind=gantt`、看板端點拿到甘特 Id 回 404、`POST /tasks/{id}/schedule`、前端型別與 API）；<br>gt1c 已上線（2026-11-18，e850ac4e）（`POST /tasks/gantt`：時間窗、範圍與篩選同看板、未排程、`parents`、`spans`、500／100／366 上限；前端型別、normalize、`getGantt`）；<br>gt2a 已上線（2026-11-18，c44e6cd9）（任務頁「清單／看板／甘特圖」三段切換與 `view=gantt`、預設甘特圖唯讀畫面：日／週／月刻度與平移、三種分組與收合、子任務跨度、今天線、逾期與完成樣式、未排程、500 列提示、四語、Demo 行銷活動開始日；採 §11.5.8 拆分備案：平板與手機暫顯示「甘特圖請用較寬的螢幕」說明，日期對話框與手機週清單移 gt2b）；<br>gt2b 再拆 gt2b1、gt2b2；<br>gt2b1 已上線（2026-11-18，a9c9b8a3）（feature/gt2b1）（平板與手機已可用：平板時間軸、手機依週分組清單、「編輯日期」與「排程」鈕、日期對話框走 `schedule` 與 409 重新整理）；<br>gt2b2 已上線（2026-11-18，62f05471）（feature/gt2b2）（桌機筆電拖拉改日期：整條、兩緣、菱形、未排程拖入、Esc 取消、樂觀更新與 409、請求中不重送、觸控不拖）；<br>gt2c 已上線（2026-11-18）（feature/gt2c）（存檔甘特圖：選擇器、設定、分享沿用看板元件，`gantt=<id>`、上次打開與看板分開、D6、D7、手冊）；<br>`TaskStartDate` 只有 SQLite 一份，PostgreSQL 那份隨 pg0 | [任務看板、報表與甘特圖](superpowers/specs/2026-11-13-task-board-reports-gantt-design.md) §11.5 |
| O1 | 維運地基：結構化 log 與 request id、health live／ready、版本端點、前端錯誤收集、背景排程器（o1a、o1b、o1c）；任務「即將到期」提醒改為到期前 N 天內補一次、同一任務只補一次（使用者 2026-11-12 裁決，排進 o1b） | ✅ 已上線：<br>o1a（觀測地基）已上線（2026-11-12）；<br>o1b（背景排程器、租約表、通知維護工作與提醒新規則，migration `OpsScheduledJob`）已上線（2026-11-18，5658f512）；<br>o1c（前端錯誤回報、錯誤代碼、版本注入、source map 移出 wwwroot）已上線（2026-11-18，6697f019） | [維運與觀測](superpowers/specs/2026-11-11-ops-observability-design.md) §9、§10 |
| un1 | 列表、匯出、篩選的使用者欄位顯示姓名（小段穿插，使用者 11-11 裁決；位置是主控判斷） | ✅ 已完成（2026-11-18 查證為既有行為：清單與明細 `field-type-registry.ts` 的 user 格式化、篩選選項、匯出 `ExportRecordsHandler` 皆顯示姓名，`FieldDisplayTests.User_UsesName_OrRaw` 涵蓋；不另開工） | — |
| pg0a | PostgreSQL provider 抽象：依 `Database:Provider` 選資料庫，SQLite 行為不變、不加 migration | ✅ 已上線（2026-11-18；前半 a0bf0749：設定與 DI、錯誤分類、dialect、WriteGate.ForKey；後半 16266e57：TestDb 改名、SqliteOnly 標記、MigrationConsistency、字串長度與 Kind 守衛） | [PostgreSQL provider](superpowers/specs/2026-11-12-postgres-provider-design.md) |
| pg0 | （pg0b–pg0d）PostgreSQL provider 與 migration＋可在 PostgreSQL 跑的測試環境；驗收要含 O1 的排程器（兩實例搶同一工作）與通知維護（兩條路徑並行不重複）在 PostgreSQL 上通過（WebAPITests 的 `Ops.SchedulerTests`、`Ops.ScheduledJobLeaseTests`、`Ops.NotificationUpkeepJobTests`，不在 ApplicationTests；「無鎖模式」的替換點由 pg0 在 `TestApp` 加）；`OpsScheduledJob` 只有 SQLite 一份，PostgreSQL 那份隨 pg0；pg0a 另列；pg0 做完後另排 Demo 站改接 Neon PostgreSQL（使用者 2026-11-18 改判 U4，產品仍支援 SQLite） | ✅ 已上線（2026-11-19，af820397）：<br>pg0b（2026-11-18，3d3e3c1d；`Persistence.Postgres`、baseline `InitialCreate`、WriteGate＋全庫 advisory lock、啟動串行鎖、報表強制 MemoryOnly、擴充資料衝突只接唯一鍵；本機 postgres:16 走查 §8 第 5、6 項）；<br>pg0c（2026-11-18，a80b8852；Testcontainers 測試環境、`FORMWRIGHT_TEST_DB=postgres` 切換、雙跑集、O1 排程器與通知維護在 PostgreSQL 上通過、CI 加 PostgreSQL job）；<br>pg0d（全套在 PostgreSQL 上 0 失敗：ApplicationTests 3313、WebAPITests 1383；產品程式未改；報表 SQL 路徑 3 類標 PgDeferred 等 pg1） | [PostgreSQL provider](superpowers/specs/2026-11-12-postgres-provider-design.md) |
| a4c | 清單頁系統篩選「簽核中」（記錄清單查詢加簽核實例子查詢）；要在兩種資料庫一次驗證，等 pg0（使用者 11-12 裁決 U2） | ✅ 已上線（2026-11-19，3c5ef44d；`approval=pending |none` 參數、schema `approvalEnabled`、清單頁「全部／簽核中／未在簽核」切換列、匯出帶條件；設計 §13.4.1；兩種資料庫驗證） | [簽核流程](superpowers/specs/2026-11-10-approval-workflow-design.md) §13.4 |
| 權限軸 | 設計與授權分成兩條權限軸（使用者 11-19 裁決排在 O2 之後、p2 之前；授權範圍＝模組權限分頁四塊、共用主檔貢獻欄位開放、開啟套件的群組對應、「不提供給 AI」旗標，簽核人與狀態轉移群組、共用檢視仍歸設計，自授簽核讀取與彙總路徑寫手冊已知限制） | ✅ 完成（2026-11-20；-a 後端 60db37ea、-b 畫面 62e47f43） | [權限軸](superpowers/specs/2026-11-19-permission-axes-design.md) |
| pg1 | 報表資料庫端聚合 SQL 路徑的 PostgreSQL 改寫（pg0 期間 PostgreSQL 上報表強制走記憶體路徑） | ✅ 已上線（2026-11-19，92af014a；識別字引號、索引提示與 `OrderedJoin` 走 dialect、`PostgresDialect.DateBucket`、PostgreSQL 唯讀快照（REPEATABLE READ READ ONLY＋`statement_timeout`，不經寫入閘門）、拿掉強制 MemoryOnly 與 `PgDeferred`；報表 SQL 三類進雙跑集） | [PostgreSQL provider](superpowers/specs/2026-11-12-postgres-provider-design.md) |
| O2 | 事件中心：健康檢查、維運事件、稽核表（與 MCP 共用）、告警通道、監控頁、規則失控自動暫停 | ✅ 完成（2026-11-19）：<br>細部設計 §17 已定稿（2026-11-19，14cec776，兩輪審查）；<br>實作分 o2a–o2e 各自交付；<br>o2a 已上線（2026-11-19，7748ed07；維運九張表與 `OpsEventCenter` migration、`IDatabaseErrors` 唯讀／空間滿／連不上、稽核寫入（73 個請求）與保留清理、稽核查詢 API、Demo 登入每來源總量）；<br>o2b 已上線（2026-11-19，93d70d10；七個健康檢查與看門狗、`ops.monitor`、維運事件記錄器與收件匣、500 與前端錯誤接事件、站內通知、唯讀／空間滿回 503、監控 API）；<br>o2c 已上線（2026-11-19，7fd188b9；SMTP 告警通道設定與加密、MailKit 寄送、測試信、寄送佇列與重試、每小時節流與摘要信、通道失敗事件、資料庫寫不進時看門狗直送與交接）；<br>o2d 已上線（2026-11-19，a858e208）；<br>o2e 已上線（2026-11-19，32ab3355；監控頁、稽核頁、共用寄信設定頁與 `SharedMailSettings` migration、任務規則暫停畫面、Demo 關 diskFree） | [維運與觀測](superpowers/specs/2026-11-11-ops-observability-design.md) §9 |
| p2、p3 | 設計與處理上限；地區與組織政策 | ✅ 已完成：<br>p2（6d647080，2026-11-20）；<br>p3a（ae542b83，2026-11-20：營運時區、部門層數）；<br>p3b（bc8d7203，2026-11-20：預設、啟用、必填語系，沒指定語系用預設語系；剩 11 行靜態路徑見 #66） | [政策設定](superpowers/specs/2026-11-11-policy-settings-design.md) §9、§3.7 |
| i3 | 多語系：名稱欄位多語（報表、儀表板、卡片標題、任務看板與甘特檢視），切 i3a（名稱多語＋migration）、i3b（Demo 群組部門與系統程式四語、選單分區 API）、i3c（＝i4f：套件格式 10（9 已給 fg6）、語系鍵改代碼格式、`excludeFromAi`、範本格式 2） | ✅ 已上線（2026-11-26）：i3a c3111b40（報表、儀表板、卡片標題、看板與甘特名稱多語，migration `NameI18n`；降版會失去繁中以外的譯名、改過卡片標題的儀表板打不開，見設計 §22.2）；i3b c2c7129f（Demo 群組部門與系統程式四語、選單分區 API 收字串、缺繁中回 400）；i3c aeb74ad7（套件格式 10、範本格式 2、`excludeFromAi` 往返、內建 CRM／進銷存／MES 升格式 10 與 13 份報表四語；另兩個內建套件見 #124） | [名稱欄位多語](superpowers/specs/2026-11-21-name-i18n-design.md) |
| i4 | 語系包與自訂語系（可新增語系、JSON 語系包匯入匯出、內建語系可覆寫、設計資料 Excel 翻譯），切 i4a–i4f（i4d 分 i4d1、i4d2）；段內順序 i4a → i4b／i4c → i3 → i4d1 → i4d2 → i4e；i4f 併進 i3（i3c） | ✅ 已上線（2026-11-26，i4e 1aceafd7）：<br>i4a 3d0dd59b；<br>i4b 7843faa9；<br>i4c bf6fef7b；<br>i4d1 0e42b98e；<br>i4d2（2026-11-21，028015c5）；<br>i4f 隨 i3c（2026-11-26，aeb74ad7）；<br>i4e 設計資料翻譯（Excel 與 JSON 樣板、原文已改、`local:` 只匯回同一套系統；沒有 migration） | [語系包與自訂語系](superpowers/specs/2026-11-17-language-packs-design.md) §20 |
| lt1 | SQLite 50 人同時使用壓測（一鍵安裝版的前置；不過就把精靈的 PostgreSQL 改成推薦）；在另開的 worktree 和 ERP 主線平行做 | ✅ 已完成（2026-11-26，8207f37a）：<br>通過；讀 p95 43.8 ms、寫 p95 85.2 ms，5xx 與鎖錯誤 0；D-01 維持預設 SQLite | [一鍵安裝版](superpowers/specs/2026-11-26-installer-design.md) |
| in1 | 一鍵安裝版：Windows 安裝檔、Ubuntu 一行指令、Docker compose，三條路共用瀏覽器設定精靈（設定模式＋一次性設定碼）；跟在 lt1 後面，和 ERP 主線平行 | ✅ 已完成（2026-11-27；in1a 後端 800bb2b9、in1b 前端精靈與維護頁 930c823d 2026-11-26；in1c Ubuntu／Docker 0cc078ac、in1d Windows 58156262、in1e 發版 workflow 與文件 0b049246）；第一版發版（打 tag、GHCR 套件設公開、官網拿掉「規劃中」）待使用者 | [一鍵安裝版](superpowers/specs/2026-11-26-installer-design.md) |
| mcp1a | MCP 後端地基：權杖、範圍、工具分級與確認碼、稽核寫入點、速率限制、12 個唯讀工具；權杖與確認碼的 repository 測試在 PostgreSQL 與 SQLite 各跑一次 | ✅ 已上線（2026-11-21，2c5f921b）：<br>四個子段一起上線（mcp1a-1 權杖與政策、mcp1a-2 帳號連動與 AI 遮罩、mcp1a-3 /mcp 端點與名額、mcp1a-4 確認碼與 12 個唯讀工具）；<br>migration `McpFoundation`（兩表＋欄位旗標），回退到 96081206 以前需先移除這組 migration；<br>Claude Code 實機連線已驗、Codex 實機未驗證 | [MCP server](superpowers/specs/2026-11-11-mcp-server-design.md) §12 |
| mcp1b | MCP 畫面：個人「AI 存取權杖」頁、管理員「AI 連線」頁、設計器欄位旗標、手冊 | ✅ 已上線（2026-11-21，99129622）：<br>個人「AI 存取權杖」頁、管理員「AI 連線」頁、設計器「不提供給 AI 工具」勾選框、手冊 §24；沒有 migration；<br>Claude Code 實機（curl 建權杖→連上→撤銷後 401）已驗，從畫面建權杖只有 vitest、Codex 實機未驗證 | [MCP server](superpowers/specs/2026-11-11-mcp-server-design.md) §12 |
| bk1 | 產品內備份：排程備份與立即備份、存放位置（本機目錄、NAS）、O2「備份新鮮度」檢查接上真實時間；雲端隔離儲存拆到 bk2；還原留在階段 5（使用者 11-19、11-21 裁決） | ✅ 已上線（2026-11-22，main 6f5d13b3）：<br>bk1a 後端核心（SQLite）40d350df；<br>bk1b PostgreSQL pg_dump 6f5d13b3；<br>bk1c 備份分頁與 Demo d870fe8c；<br>migration BackupRuns 一支；SQLite、PostgreSQL 手動還原演練通過 | [產品內備份](superpowers/specs/2026-11-21-backup-design.md)、[維運與觀測](superpowers/specs/2026-11-11-ops-observability-design.md) |
| pkg1 | 套件更新入口：把新版內建應用程式套到客戶已開啟的應用程式（先寫設計；第一個客戶上線前必須有結論；方向為升級預覽與逐項套用，使用者 11-17 裁決） | ✅ 已上線（2026-11-24，8d923593）：<br>pkg1a 基準表與寫入 9c891b79；<br>pkg1b 比對與唯讀預覽 92eb102f；<br>pkg1c 套用第一批 f88416dd；<br>pkg1d1a 狀態機與簽核流程 51d04d24；<br>pkg1d1b 轉換事件檢查分錄列印任務 2ca8cab4；<br>pkg1d2 貢獻整合與共用主檔 8d923593 | [套件更新](superpowers/specs/2026-11-21-package-upgrade-design.md) |
| au1 | 帳號安全：帳號信的寄信佇列（不節流、不摘要）、寄信重設密碼、雙因素登入 TOTP（使用者 11-17 裁決，雲端版對外開放前必須有；開工前先寫設計）。SMTP 連線已在 o2e 抽成核心「寄信設定」，與告警信共用連線、佇列分開（使用者 11-19 裁決） | ✅ 已上線（2026-11-25）：<br>au1a 核心寄信佇列、帳號 Email、站台名稱與站台網址已上線（2026-11-25，dcbb3e7c；migration `AccountSecurity`）；<br>au1b 寄信重設密碼已上線（2026-11-25，1c6dc510；無 migration；Demo 先建 `mfa01`，雙因素留 au1c）；<br>au1c1 雙因素核心（TOTP 綁定、第二步三層猜碼上限、復原碼、管理員重設、金鑰守衛、Demo `mfa01`）已上線（2026-11-25，a7c14869；無 migration）；<br>au1c2 記住這台裝置與強制政策（四項、寬限、強制綁定頁）已上線（2026-11-25，9189ed2f；無 migration） | [帳號安全](superpowers/specs/2026-11-21-account-security-design.md)、[功能清單](feature.md)「寄信重設密碼與核心寄信能力」「雙因素登入」兩列、[維運與觀測](superpowers/specs/2026-11-11-ops-observability-design.md) §17.2.6 |
| o3a | 廠商維運中心之一：骨架、外部探測（目前實際對外的 Demo，網址存 D1；是否探測與間隔待使用者裁決 O3-U5）、告警推播、看門狗；前置 帳號（Cloudflare、Telegram、郵件 API） | 未開始（等帳號；設計已寫 2026-12-05） | [O3 細部設計](superpowers/specs/2026-12-05-o3-vendor-ops-center-design.md) §19 |
| o3b | 廠商維運中心之二：地端匿名回報與新版本通知（精靈步驟、送出原文可見、升級客戶 24 小時等待期）；前置 o3a | 未開始（等帳號；設計已寫 2026-12-05） | [O3 細部設計](superpowers/specs/2026-12-05-o3-vendor-ops-center-design.md) §19 |
| o3c | 廠商維運中心之三：雲端事件快照推送（取代全量事件）與雲端寄信出路；前置 o3b | 未開始（等帳號；設計已寫 2026-12-05） | [O3 細部設計](superpowers/specs/2026-12-05-o3-vendor-ops-center-design.md) §19 |
| bk2 | 雲端隔離備份儲存：雲端版的備份寫到只寫不刪的獨立物件儲存（不和 O3 帳號共用），當 O4–O6 共同前置（使用者 11-21 裁決）；要使用者另開物件儲存帳號 | 未開始（等帳號） | bk1 設計 §7.3 | [維運與觀測](superpowers/specs/2026-11-11-ops-observability-design.md) §9 |
| O4、mcpO1 | agent L1 唯讀診斷；產品端維運唯讀工具與維運服務帳號；相依：bk2 雲端隔離儲存 | 未開始 | [維運與觀測](superpowers/specs/2026-11-11-ops-observability-design.md) §9、[MCP server](superpowers/specs/2026-11-11-mcp-server-design.md) §12 |
| O5 | agent L3 修正 PR、CI gate | 未開始 | [維運與觀測](superpowers/specs/2026-11-11-ops-observability-design.md) §9 |
| O6、mcpO2 | 雲端版 L2 自動處置；產品端維運處置工具 | 未開始 | [維運與觀測](superpowers/specs/2026-11-11-ops-observability-design.md) §9、[MCP server](superpowers/specs/2026-11-11-mcp-server-design.md) §12 |
| mcp2a | MCP 一般寫入工具（7 個）、冪等鍵、寫入迴圈偵測（使用者 11-21 裁決：寫入範圍預設不勾、被遮欄位 AI 不能寫、歷程先不標經 AI） | ✅ 已上線（2026-11-21，main 00ced081 起；四批 mcp2a-1 至 mcp2a-4、兩輪審查修正；沒有 migration；Demo 站無可示範，本機實機驗收見手冊 §24.7） | [MCP server](superpowers/specs/2026-11-11-mcp-server-design.md) §12、[mcp2a 計畫](superpowers/plans/2026-11-11-mcp-server-mcp2a.md) |
| mcp2b | MCP 高風險業務工具；client 支援 elicitation 時改由人確認，不支援退回確認碼（使用者 11-26 裁決） | ✅ 已上線（2026-11-27，57db330a） | [MCP server](superpowers/specs/2026-11-11-mcp-server-design.md) §12 |
| mcp3a、mcp3b、mcp3c、mcp3d | MCP 設計器工具（讓 AI 讀設計、起草模組、做日常小改；AI 不改權限、不啟用模組、不開關應用程式）：<br>mcp3a 設計讀取（政策 `mcp.designToolsEnabled` 出廠關、`design.read`、五個唯讀工具、建權杖畫面勾選框）；<br>mcp3b 逐項寫入（冪等外殼、`design.write`、12 個逐項工具、`moduleVersion`、影響既有資料守衛、設計寫入每分鐘上限政策）；<br>mcp3c 整份定義（驗證與預覽、建成草稿由人啟用）；<br>mcp3d 刪除欄位與模組（高風險地板、舊政策值補地板）；<br>順序 mcp3a → mcp3b →（mcp3c、mcp3d 可平行），與 mcp4 無相依 | 未開始（設計已寫 2026-12-05） | [mcp3 設計](superpowers/specs/2026-12-05-mcp3-designer-tools-design.md)、[MCP server](superpowers/specs/2026-11-11-mcp-server-design.md) §12 |
| mcp4a、mcp4b、mcp4c | MCP OAuth 2.1（讓 Claude.ai、ChatGPT 連接器用自己的帳號連上；可視雲端版第一個客戶的需求提前；自建窄版授權伺服器，只做授權碼＋PKCE、CIMD、refresh 輪替；`/mcp` 同時收個人權杖與 OAuth 權杖）：<br>mcp4a 連接器授權（migration `McpOAuth`、PRM 與 AS metadata、授權／權杖／撤銷端點、CIMD 抓取與 SSRF 防護、同意頁 `/account/ai-connect`、三項政策與 `HostList` 型別、稽核與清理、手冊新節；Claude.ai、ChatGPT 實機連線）；<br>mcp4b 管理與說明（個人頁「連接器」與「存取權杖」兩區、`me/mcp` 的 `oauth` 狀態、管理員種類篩選與說明頁籤、Demo 展示列、官網）；<br>mcp4c DCR（條件段：只有實機證明目標 client 不支援 CIMD 才開工；⚠️ 未驗證 Claude.ai 是走 CIMD 還是 DCR）；<br>順序 mcp4a → mcp4b，與 mcp3 無相依；mcp4a 實機驗收要非 Demo、有 https 公開網址的測試站（⏳ 外部） | 未開始（設計已寫 2026-12-05） | [mcp4 設計](superpowers/specs/2026-12-05-mcp4-oauth-design.md)、[MCP server](superpowers/specs/2026-11-11-mcp-server-design.md) §12 |
| s2d-1g | Demo 公司跨應用程式共用、移除模擬客戶與全部內建模擬實體 | ✅ 已上線（2026-11-14，8719cc5b） | [共用主檔](superpowers/specs/2026-11-10-shared-master-design.md) |
| tp1 | 範本套件開啟機制：應用程式套件加「範本」種類（使用者 11-25 裁決），開啟後屬於客戶、不升級、不被依賴、不參與整合；tp1a 後端格式與排除、tp1b 應用程式頁範本分區與內建「品質檢驗」範本、tp1c 應用程式頁刪除入口（所有種類通用，使用者 11-25 裁決）；固定資產登記範本改等 eq1（使用者 11-23 裁決提前到 s2d-1h 之前） | 已上線（tp1a–c，2026-11-25） | [範本套件](superpowers/specs/2026-11-25-template-package-design.md) |
| tp2 | 活動報名範本：內建第二個範本，活動與報名明細、名額規則、統計報表；Demo 預設開啟（使用者 11-25 裁決，招募維持第二版） | ✅ 已上線（2026-11-25，bd6a539d） | [活動報名範本](superpowers/specs/2026-11-25-event-registration-template-design.md) |
| ux1 | UI／UX 修正（2026-11-27 全站審查，報告編號 P01–P32）：依序 #135 手機寬度清單與表格改卡片 → #137 空狀態、載入、停用原因（含儀表板名稱閃出 JSON）→ #136 單據頁呈現 → #141 導覽與首頁 → #139 「應用程式／套件」統一叫「積木包」→ #140 設計器白話化 → #138 外觀對齊官網（先寫外觀設計；等 #130）；官網修正 #142 已完成 | ✅ 已上線（2026-11-29）：<br>#142 已完成；<br>#135 已上線（2026-11-27）；<br>#137 已上線（2026-11-27）；<br>#136 已上線（2026-11-28）；<br>#141 已上線（2026-11-28）；<br>#139 已上線（2026-11-29）；<br>#140 已上線（2026-11-29）；<br>#138 已上線（2026-11-29） | 各票內文；[功能清單](feature.md) |
| s2d-1h | 主檔收尾：參照挑選器守衛、CRM 補測試等 | ✅ 已上線（2026-11-29，20ccd8de；挑選器依目標狀態守衛篩選、主檔基本欄位參照限制、內建 CRM 補測試、Demo 依實際開啟） | [共用主檔](superpowers/specs/2026-11-10-shared-master-design.md) |
| rf1 | 參照挑選器依上層欄位過濾：參照欄位可宣告依本單另一個參照過濾候選；s2d-2 多送貨地址、s2g 批號、客服工單選設備都用（位置使用者 2026-11-29 確認：先 rf1 再 s2d-2） | ✅ 已上線（2026-11-29） | [參照挑選器依上層欄位過濾](superpowers/specs/2026-11-29-ref-parent-filter-design.md)、[ERP 模組藍圖](superpowers/specs/2026-11-23-erp-module-blueprint-design.md) §6 |
| pb0 | 積木包邊界重劃之一：品項共用主檔（s2d-2 的品項部分提前；CRM 產品、進銷存品項併成一份，MES 文字品號改參照；含實物／服務類型、所屬款式、進價拆分）（使用者 2026-11-29 裁決：邊界重劃排在路線最前面，rf1 合併後開工） | ✅ 已上線（2026-11-29，615d0601） | [積木包邊界重劃](superpowers/specs/2026-11-29-package-boundary-design.md) §6.1.1、§7；[共用主檔](superpowers/specs/2026-11-10-shared-master-design.md) §5.3、§15.4 |
| pb1 | 積木包邊界重劃之二：轉換核心——整合帶轉換（商機轉報價、訂單轉出貨、採購轉進貨可跨積木包）；併入 s2e-a 的轉換部分（狀態機加取消類、取消的單據釋放已轉量、目標改大數量重驗上限、追溯到來源明細列）、轉換明細依條件過濾（服務品項不轉進貨與出貨）（2026-11-29 整合：同一支轉換程式一次改完；轉換對話框空模組代碼的修正已由另一班 fix/147 處理，不併入；明細列追溯 pb1 只做唯讀顯示，手選挑選器與追溯槽留 s2e-a） | ✅ 已上線（2026-11-29，aa596091） | [pb1 轉換核心](superpowers/specs/2026-11-29-pb1-conversion-core-design.md)；[積木包邊界重劃](superpowers/specs/2026-11-29-package-boundary-design.md) §6.2 |
| pb2 | 積木包邊界重劃之三：銷售積木包成立（報價訂單只留一份）、商機轉報價、工令參照來源訂單；CRM 改名客戶開發、MES 改名生產（含 mg1 的改名）、各語系不用專有名詞、代號改新前綴；2026-11-29 整合併入：mg1 的製程與不良原因選項通用化、銷售與生產的數量欄位改小數 3 位（s2e-a）、沖銷不重驗上層過濾與驗證器訊息改稱「積木包」（這兩項已由另一班提前上線，2026-11-29）（更新頁權限標題露代碼已由另一班 fix/158-95 處理，不併入） | ✅ 完成（2026-11-30，main `20cca689`..`7f64ac52`） | [pb2 銷售積木包](superpowers/specs/2026-11-29-pb2-sales-package-design.md)；[積木包邊界重劃](superpowers/specs/2026-11-29-package-boundary-design.md) §4、§6.3 |
| pb3 | 積木包邊界重劃之四：採購從進銷存拆出、MES 出貨單刪除、出貨只歸庫存（取代 s2e-b 的「出貨只走進銷存、移除 stockOut」）；2026-11-29 整合併入：s2d-2 多送貨地址（訂單選地址、轉出貨帶入，用 rf1）、採購與庫存的數量欄位改小數 3 位（s2e-a）（CI 偶發的併發出貨測試那張票經 pb3 D-17 判定與本段無關，不併入，票號見設計 D-17） | ✅ 完成（2026-11-30，main `c8b41d39`..`7079aa84`） | [pb3 採購與庫存](superpowers/specs/2026-11-29-pb3-purchase-inventory-design.md)；[積木包邊界重劃](superpowers/specs/2026-11-29-package-boundary-design.md) §4 |
| pb4 | 積木包邊界重劃之五：設備共用主檔（併入 eq1）、設備保養拆出、品質管理成立（併品質檢驗範本）、設計案改範本；2026-11-29 整合併入 #124 | ✅ 完成（2026-11-30，`d2674046`；#124） | [pb4 設備保養與品質管理](superpowers/specs/2026-11-29-pb4-maintenance-quality-design.md)；[積木包邊界重劃](superpowers/specs/2026-11-29-package-boundary-design.md) §4、§6.1.1 |
| pb1t | 轉換超轉容許比例可設定：明細轉換的允許超轉比例（超收、超交），轉換量上限與來源減量下限共用同一比例，取代 pb1 寫死的兩條守衛（使用者 2026-11-30 裁決屬業務政策；套件格式 14） | ✅ 完成（2026-11-30，main `5f4352ac`..`7fc79079`；#184） | [超轉容許設計](superpowers/specs/2026-11-30-conversion-tolerance-design.md)；[pb1 轉換核心](superpowers/specs/2026-11-29-pb1-conversion-core-design.md) D-02、D-06 |
| rt180 | 反向關聯分頁顯示欄位：分頁沿用來源模組的「列表顯示」欄（扣標題與指回的參照欄位、照欄位權限），手機改卡片，設計器加提示 | ✅ 完成（2026-12-01，main `bbe45563`..`449f17c2`；#180） | [反向關聯分頁顯示欄位](superpowers/specs/2026-11-30-related-tab-columns-design.md) |
| ai81 | 記錄歷程標示「經 AI」：歷程記下寫入來源（沿用稽核的來源管道），AI（MCP）寫入的列在使用者名稱旁標「經 AI」，歷程 API 與 MCP 歷程工具也帶來源；上線前的舊歷程不補標（#81；mcp2a 時使用者 11-21 裁決先不標、另開票） | ✅ 完成（2026-12-01，main `9d23f367`；#81；migration RecordHistoryChannel） | [歷程標示經 AI](superpowers/specs/2026-12-01-history-ai-source-design.md)；[MCP server](superpowers/specs/2026-11-11-mcp-server-design.md) §7.3 |
| s2d-2 | （2026-11-29 拆完）品項共用主檔、實物／服務類型、所屬款式移到 pb0；往來對象多送貨地址併入 pb3 | 併入 pb0、pb3 | [共用主檔](superpowers/specs/2026-11-10-shared-master-design.md) |
| mg1 | MES 改為通用生產管理：應用程式改名與製程、不良原因選項通用化（2026-11-29 併入 pb2）、完工入庫不限單一末道（併入 s2e-b2 的完工入庫）、專屬主檔改為通用設備主檔（mfg1 處理）、Demo 與手冊同步（使用者 11-17 裁決，排在 s2e 前避免重工；開工前先寫設計） | ✅ 已完成（2026-12-03 核對，不另開工）：<br>前置 mfg1 已上線（2026-11-21）；<br>改名「生產」、工序主檔與選項通用化、Demo 九道工序隨 pb2 完成（2026-11-30，`20cca689`..`7f64ac52`）；<br>設備共用主檔隨 pb4 完成（2026-11-30，`d2674046`）；<br>完工入庫不限單一末道（`countAllReports`）隨 s2e-b2 完成（2026-12-03，`da2e5d2b`..`943adecd`） | [ERP 路線](superpowers/specs/2026-11-06-erp-roadmap-design.md) 2026-11-17 一節 |
| eq1 | （2026-11-29 併入 pb4）設備共用主檔：設備從 MES 自有模組升格為共用主檔，MES 改用這一份並經套件更新升版；之後固定資產登記範本替它加取得日期、取得成本、保管人（使用者 11-25 裁決；位置建議和 mg1 一起排，主控判斷，待確認；開工前先寫設計） | ✅ 併入 pb4 完成（2026-11-30，`d2674046`；固定資產登記範本另排） | [範本套件](superpowers/specs/2026-11-25-template-package-design.md) §16 |
| s2e-a | 訂單到出貨：履約量核心（已完工量、已出貨量由事實推算）、追溯守衛（有下游時擋上游取消與刪除）、手選來源明細列的挑選器與追溯槽（pb1 D-01 移回）；轉換部分與數量改 3 位 2026-11-29 併入 pb1–pb3，單開適配因新邊界不做；開工前依[積木包邊界重劃](superpowers/specs/2026-11-29-package-boundary-design.md) §6.1.2 改寫設計 | ✅ 完成（2026-12-02，main `e91a4953`..`e3e46d29`） | [訂單到出貨](superpowers/specs/2026-11-11-order-workorder-shipment-design.md) |
| s2e-b1 | 訂單到出貨之一：訂單狀態依履約量自動轉移（已確認 ⇄ 已出貨，含整批重算後評估、手動推進攔截）、短交結案（銷售主管）、歷程記來由、來源適用條件（服務與無品項列可手記已出貨量）、Demo 每張已出貨／已完成訂單都有實際履約來源；格式 16（2026-12-02 依設計 T-41 拆段） | ✅ 完成（2026-12-03，main `be192072`..`5af4affa`） | [訂單到出貨](superpowers/specs/2026-11-11-order-workorder-shipment-design.md) §9.3 b1 |
| s2e-b2 | 訂單到出貨之二：訂單確認自動建工令（夥伴觸發事件、確認後訂單鎖住）、完工入庫（不限單一末道，含公式布林條件）、報工沖銷沖銷入庫、列層級事實鎖例外、補連動（不做沖抵盤點調整）、整合卸除；格式 17 | ✅ 完成（2026-12-03，main `da2e5d2b`..`943adecd`） | [訂單到出貨](superpowers/specs/2026-11-11-order-workorder-shipment-design.md) §9.3 b2 |
| s2f | 訂單變更（2026-12-03 使用者裁決：在原單上進入「變更中」改完再確認，記變更序號與差異，銷售訂單與採購單共用；草稿工令自動跟、已投產通知生管）；併入可設定的超交、超收容許量（往來對象 → 品項帶入明細） | ✅ 已上線（2026-12-04，f44335d6）：變更狀態旗標、變更紀錄、再確認調和下游工令、可設定的超交超收容許量（格式 18）；codex 跨家族審查三輪 | [訂單變更](superpowers/specs/2026-12-03-order-change-design.md) |
| s2g | 進銷存補強：單位換算、銷貨與採購退回、調撥／雜項出入庫／領退料、庫存預留與可用量、批號與有效期（使用者 11-17 裁決，庫存異動結構一次改完）；拆 s2g1 單位與異動結構（開頭先做和 tx1、s2h 共用的核心：查表帶值、小數位依參照、被引用後鎖定、主檔套件檢查與出廠記錄）→ s2g2 退回（含轉換表頭一致）／s2g3 調撥雜項領退料（可平行）→ s2g4 預留與可用量（4a、4b 同日上線）→ s2g5 批號與效期；退貨期限這版不做（使用者 2026-12-03） | 進行中：s2g1 已上線 2026-12-04（單位主檔與換算、異動結構與 14 種類型、共用核心 C-01～C-04、C-16、C-17）；s2g2 已上線 2026-12-05（銷貨與採購退回、格式 20：多履約來源、表頭一致、套件可手選追溯）；s2g3 已上線 2026-12-05（調撥、雜項出入庫與報廢、領退料；核心補整合欄位候選守衛、整合停止時擋帶值單據、規則比較兩個參照欄位，格式仍 20）；s2g4～s2g5 未開始 | [進銷存補強](superpowers/specs/2026-12-03-inventory-enhancement-design.md) |
| tx1 | 稅別共用主檔：銷售、採購積木包的報價、訂單、採購單在表頭參照稅別並在成立時固定稅率，出廠四筆稅別；s3c 硬前置（使用者 11-23 裁決做成共用主檔；2026-12-03 使用者裁決與 s2h 前半合寫一份設計，排在 s2g 之後）；與 s2h 前半共拆 tx1a 核心 → s2ha 外部資料來源（匯率自動更新）→ txh 套件（稅別、幣別主檔與各積木包一次升版） | 未開始（設計已寫 2026-12-03，待寫實作計畫；前置 s2f、s2g1、s2g2） | [稅別與幣別](superpowers/specs/2026-12-03-tax-currency-design.md) |
| s2h | 多幣別完整版：前半（單據幣別、匯率表與自動更新、成立時固定匯率、表頭存本位幣金額）與 tx1 合寫、共用 tx1a／s2ha／txh 三段；已實現匯差併入 s3c；期末外幣重估另開 s2h-c 排在 s3c5、s3c6 之後（依 2026-11-20 裁決 erp.md s2h-1）（使用者 11-17 裁決；匯差與重估需會計專業確認） | 前半：未開始（設計已寫 2026-12-03，隨 tx1）；s2h-c：未開始（設計待寫） | [稅別與幣別](superpowers/specs/2026-12-03-tax-currency-design.md)；[ERP 路線](superpowers/specs/2026-11-06-erp-roadmap-design.md) 2026-11-17 一節 |
| s3b1、s3b2、s3b3、s3b4 | 期間鎖定、分組小計、損益表列結構、Top N：<br>s3b1 期間鎖定核心（鎖定組、依據欄位、鎖定與解鎖歷程、兩道檢查、沖銷日期、政策 `periodLock.adminOverride`）；<br>s3b2 庫存月結（庫存積木包的鎖定組、Demo、手冊）；<br>s3b3 分組小計與 Top N（並列一起列出、每組內前 N、可選「其他」出廠關、政策 `report.maxTopN`，銷售兩張報表）；<br>s3b4 量值期間與損益表列結構（五種視窗、會計年度起始月政策、庫存、生產、銷售三張報表）；<br>s3b3 與 s3b1 可平行、s3b2 與 s3b3 都動套件不並行；s3c 的前置是 s3b1、s3b3、s3b4 | 未開始（設計已寫 2026-12-05） | [s3b 設計](superpowers/specs/2026-12-05-s3b-period-lock-report-structure-design.md)、[ERP 資料模型](superpowers/specs/2026-11-10-erp-data-model-design.md) |
| s3c1、s3c2、s3c3、s3c4、s3c5、s3c6 | 會計應用程式；含銀行帳戶與手動對帳（使用者 11-23 裁決；已對帳記在銀行收支清單、不記在收付款，使用者 2026-12-05 裁決），稅別參照 tx1：<br>s3c1 核心一（K-01 事件建立含明細的記錄、K-02 取值鏈與查表、K-03 明細公式引用表頭、K-09、K-10、K-12；前置 s2g、tx1）；<br>s3c2 會計積木包 1.0（科目、過帳設定、銀行帳戶、傳票與手動傳票、銀行收支與對帳、會計期間鎖定組、試算表、損益表、資產負債表、科目明細、銀行對帳餘額；前置 s3c1、s3b1、s3b3、s3b4）；<br>s3c3 核心二（K-04 同積木包履約來源、K-05 表頭條件自動轉移、K-07、K-08、K-11；庫存 `returnedQty`、銷貨退回多選；回答 #207）；<br>s3c4 銷項（發票格式、銷項發票、銷貨折讓、三條開票路徑、`invoicedQty`、服務履約、營業稅明細帳銷項）；<br>s3c5 收款（收款單、手續費與短收、已實現匯差、預收、應收帳齡）；<br>s3c6 進項（進項發票、進貨折讓、付款、`billedQty`、營業稅明細帳進項、應付帳齡、401 對照、官網）；<br>s3c2 起改同一個套件不並行，s3c3 可與 s3c2 平行；HRM hr6b 在 s3c2 之後（進項稅額進營業稅明細帳要 s3c6）、ct1 在 s3c4 之後、s2h-c 在 s3c5、s3c6 之後 | 未開始（設計已寫 2026-12-05） | [s3c 設計](superpowers/specs/2026-12-05-s3c-accounting-design.md) §17、[ERP 資料模型](superpowers/specs/2026-11-10-erp-data-model-design.md) |
| s4p1、s4p2、s4p3、s4p4、s4p5 | 生產與採購：依欄位分組拆單（第一個情境：請購單）→ 多層 BOM 與版本 → 安全庫存補貨 → 簡化 MRP（使用者 11-17 裁決，排在 s3c 後、HRM 前）：<br>s4p1 依欄位分組拆單、請購單、請購人員群組、請購轉採購單；<br>s4p2 物料表與版本、循環與層數、工令製程帶出、記錄複製（報價複製）；<br>s4p3 工令用料與依物料表領料、用料預留；<br>s4p4 補貨計畫（品項最低量與補貨量、立即檢查、排程與執行身分）；<br>s4p5 簡化 MRP（重跑保留人改過的草稿，使用者 2026-12-05 裁決）、`forOrder`；<br>s4p1 與 s4p2 可平行 | 未開始（設計已寫 2026-12-05） | [s4p 設計](superpowers/specs/2026-12-05-s4p-production-purchase-planning-design.md)、[ERP 路線](superpowers/specs/2026-11-06-erp-roadmap-design.md) 2026-11-17 一節 |
| ct1 | 核心週期性自動產生單據＋合約與週期開票應用程式（使用者 11-17 裁決；位置為主控判斷，需要 s3c4 的銷項發票；開工前先寫設計） | 未開始（設計待寫） | [ERP 路線](superpowers/specs/2026-11-06-erp-roadmap-design.md) 2026-11-17 一節 |
| hr0 | 階段 4 之一：核心工作日曆、日期公式、簽核逾期可依工作時數（H-01～H-03）；可與 hr1a 平行 | 未開始（設計已寫 2026-12-05） | [HRM 設計](superpowers/specs/2026-12-05-hrm-design.md) §6、§23 |
| hr1a | 階段 4 之二：部門與班別當參照、依使用者帶入部門（跟隨或快照）、組織管理系統權限（H-04～H-06）；維修申請報修部門 | 未開始（設計已寫 2026-12-05） | [HRM 設計](superpowers/specs/2026-12-05-hrm-design.md) §7、§23 |
| hr1b | 階段 4 之三：資料範圍「本部門」「本部門含下級」、記錄主體、寫入範圍檢查、「我的」篩選（H-07～H-09）；進銷存客戶負責人（銷售依客戶負責人分範圍）；前置 hr1a | 未開始（設計已寫 2026-12-05） | [HRM 設計](superpowers/specs/2026-12-05-hrm-design.md) §8、§23 |
| hr2 | 階段 4 之四：員工共用主檔（專案與工時也依賴它；專案貢獻成本費率欄位，使用者 2026-12-05 裁決）、HRM 積木包骨架（群組、個資、薪資帳戶分模組授權）、H-10、H-11；階段 5 專案與工時的相依改為本段；前置 hr1b | 未開始（設計已寫 2026-12-05） | [HRM 設計](superpowers/specs/2026-12-05-hrm-design.md) §9、§23 |
| hr3a | 階段 4 之五：請假與假別餘額（假別、給假帳與佔用、上限、證明、銷假、代理人）；核心時段不重疊檢查（H-13，自階段 5 的日曆段移出併入本段）、依記錄主體找主管、套件出廠記錄、上限取自欄位（重用既有檢查 `assert.limit.field`，不新增能力；H-12～H-15）；前置 hr0、hr2、s2g4 | 未開始（設計已寫 2026-12-05） | [HRM 設計](superpowers/specs/2026-12-05-hrm-design.md) §10、§23 |
| hr3b | 階段 4 之六：特休依年資自動給假（級距、排程、H-17）、未休特休報表；前置 hr3a、s2g4（C-10） | 未開始（設計已寫 2026-12-05） | [HRM 設計](superpowers/specs/2026-12-05-hrm-design.md) §10.7、§23 |
| hr4 | 階段 4 之七：加班單、補休給假（期限可設定：加班所在曆年或與特休同一期間）、月上限提醒、到期提醒；前置 hr3a | 未開始（設計已寫 2026-12-05） | [HRM 設計](superpowers/specs/2026-12-05-hrm-design.md) §11、§23 |
| hr5 | 階段 4 之八：快捷動作（H-16）網頁打卡、出勤、補卡單、打卡鐘匯入、報表；前置 hr0、hr2、hr3a、s2g4、s2g5 | 未開始（設計已寫 2026-12-05） | [HRM 設計](superpowers/specs/2026-12-05-hrm-design.md) §12、§23 |
| hr6a | 階段 4 之九：費用類別、費用報支單與明細、依金額多關簽核、出納標記付款；只開 HRM 不進傳票；前置 hr2、hr3a | 未開始（設計已寫 2026-12-05） | [HRM 設計](superpowers/specs/2026-12-05-hrm-design.md) §13、§23 |
| hr6b | 階段 4 之十：費用報支核准與付款進傳票（HRM 擁有的整合，夥伴會計）；前置 hr6a、s3c2（傳票）、s3c6（進項營業稅） | 未開始（設計已寫 2026-12-05） | [HRM 設計](superpowers/specs/2026-12-05-hrm-design.md) §13.5、§23 |
| v1 | 階段 5 之一：記錄看板（`ListView` 顯示方式、拖拉改值、需簽核欄標灰、三條政策、內建商機與設備報修看板）；任何模組的清單多一種看法；前置 無 | 未開始（設計已寫 2026-12-05） | [階段 5 設計](superpowers/specs/2026-12-05-stage5-views-wrapup-design.md) §6、§5 |
| v2 | 階段 5 之二：日曆檢視（單日期或起迄、月週日與手機議程、拖拉改日期、假日底色、`noOverlap` 被擋退回；資源時段衝突檢查已移到 hr3a，這裡只尊重它）；內建保養日曆；前置 v1（同一個 migration 欄位與檢視切換）；hr0、hr3a 有就用 | 未開始（設計已寫 2026-12-05） | [階段 5 設計](superpowers/specs/2026-12-05-stage5-views-wrapup-design.md) §7、§5 |
| v3 | 階段 5 之三：已刪除記錄還原（刪除批次表、模組回收區、保留期政策與清理排程；有該模組刪除權且記錄在自己刪除範圍內的人可看可還原，使用者 2026-12-05 裁決）；前置 無（O1 排程器已上線） | 未開始（設計已寫 2026-12-05） | [階段 5 設計](superpowers/specs/2026-12-05-stage5-views-wrapup-design.md) §8、§5 |
| v4 | 階段 5 之四：積木包詳細頁（應用程式開啟頁面：成員模組、相依、整合狀態與啟停重試、匯出、手動群組對應只增不減）；前置 無（pkg1 已上線） | 未開始（設計已寫 2026-12-05） | [階段 5 設計](superpowers/specs/2026-12-05-stage5-views-wrapup-design.md) §9、§5 |
| v5 | 階段 5 之五：備份還原（預檢、二次確認含密碼與雙因素、還原前備份、啟動時套用、失敗回原狀）；建議在 v3 之後；前置 無（bk1 已上線）；安裝版重啟設定 | 未開始（設計已寫 2026-12-05） | [階段 5 設計](superpowers/specs/2026-12-05-stage5-views-wrapup-design.md) §10、§5 |
| v6 | 階段 5 之六：客戶 Logo（淺／深）與主色（使用者 11-17 裁決）：登入頁、頁首、列印 `{{_logo}}`、主色自動過對比；前置 無（au1a 已上線） | 未開始（設計已寫 2026-12-05） | [階段 5 設計](superpowers/specs/2026-12-05-stage5-views-wrapup-design.md) §11、§5 |
| v7 | 階段 5 之七：參照任務欄位型別、複製記錄帶任務與日期平移（依日曆天，依工作日列第二版候選；擴充 s4p K-04）；前置 s4p2（K-04） | 未開始（設計已寫 2026-12-05） | [階段 5 設計](superpowers/specs/2026-12-05-stage5-views-wrapup-design.md) §12、§5 |
| v8a | 階段 5 之八：專案與工時積木包（專案、里程碑、工時、報表、複製為新專案、可選工時簽核；員工成本費率為專案貢獻在員工主檔的欄位，工時新增與改員工時固定當時費率；使用者 2026-12-05 裁決）；實作前補細節；前置 HRM hr2（員工主檔）、v1、v7；hr3a（簽核依主體，選用） | 未開始（設計已寫 2026-12-05） | [階段 5 設計](superpowers/specs/2026-12-05-stage5-views-wrapup-design.md) §13、§5 |
| v8b | 階段 5 之九：請款單與依工時開票（核心 V-10 條件彙總帶入明細；專案 → 請款單 → 轉發票，使用者 2026-12-05 裁決）；實作前補細節；前置 v8a、s3c（s3c4 的銷項發票）⚠️ | 未開始（設計已寫 2026-12-05） | [階段 5 設計](superpowers/specs/2026-12-05-stage5-views-wrapup-design.md) §14、§5 |
| v9 | 階段 5 之十：客服工單積木包（原稱客服與 IT 工單，名稱定為「客服工單」；客服、IT、維修、到府四種類型、SLA、到府排程、用料扣庫存、使用者 11-23 裁決）；實作前補細節；前置 v8a（工時整合，選用）、hr0、hr3a、v1、v2 | 未開始（設計已寫 2026-12-05） | [階段 5 設計](superpowers/specs/2026-12-05-stage5-views-wrapup-design.md) §15、§5 |
| v10 | 階段 5 之十一：收尾驗收（各積木包獨立開關與全開貫穿流程整合測試、手冊與官網收尾）；前置 v1～v9 | 未開始（設計已寫 2026-12-05） | [階段 5 設計](superpowers/specs/2026-12-05-stage5-views-wrapup-design.md) §16、§5 |
| i5a | 多語收尾之一：後端訊息搬成 `server.json`（使用者看不到差別；i5c、i5e 的前置）；前置 無（挑沒有分支在改文字表的時機） | 未開始（設計已寫 2026-12-05） | [多語收尾設計](superpowers/specs/2026-12-05-i18n-wrapup-design.md) §4 |
| i5b | 多語收尾之二：語系頁逐句修改、句子查詢、開啟與更新積木包的譯名提示、標題樣板說明（記錄標題多語列為已知限制）；前置 無（與 i5a 可平行） | 未開始（設計已寫 2026-12-05） | [多語收尾設計](superpowers/specs/2026-12-05-i18n-wrapup-design.md) §6 |
| i5c | 多語收尾之三：日常操作訊息多語（多語盤點第 19、20 項）、簽核歷程備援來源；前置 i5a | 未開始（設計已寫 2026-12-05） | [多語收尾設計](superpowers/specs/2026-12-05-i18n-wrapup-design.md) §7.2 |
| i5d | 多語收尾之四：列印範本指定列印語系、內建英文報價與採購單（銷售、採購升版）；前置 無 | 未開始（設計已寫 2026-12-05） | [多語收尾設計](superpowers/specs/2026-12-05-i18n-wrapup-design.md) §8 |
| i5e1、i5e2、i5e3 | 多語收尾之五：管理員訊息多語（設計器、積木包操作＋多語盤點第 66 項、政策備份維運三批，彼此無相依）；排最後；前置 i5a | 未開始（設計已寫 2026-12-05） | [多語收尾設計](superpowers/specs/2026-12-05-i18n-wrapup-design.md) §7.3 |
| kn1 | 記錄內文關鍵字搜尋（可搜尋欄位、搜尋文字表、片段；清單、挑選器、MCP；CRM 互動內容出廠勾選）；前置 無（格式化文字的轉純文字在 fd4a 上線後補測試） | 未開始（設計已寫 2026-12-05） | [知識庫設計](superpowers/specs/2026-12-05-knowledge-base-design.md) §5 |
| kn2 | 群組讀取條件（權限頁條件項、聯集語意、失效 fail closed；條件編譯器與對外存取 ext2b 共用，誰先做誰建）；前置 hr1b（範圍物件與讀取路徑清單測試） | 未開始（設計已寫 2026-12-05） | [知識庫設計](superpowers/specs/2026-12-05-knowledge-base-design.md) §6 |
| kn3 | 知識庫積木包（分類標籤、發布與修訂、複審提醒、可提供給客戶）、Demo、手冊、官網；前置 kn1、kn2、fd4a（格式化文字）；s2f 已上線 | 未開始（設計已寫 2026-12-05） | [知識庫設計](superpowers/specs/2026-12-05-knowledge-base-design.md) §7 |
| kn4 | 客服工單掛解法文章、從已解決工單建立文章、Demo 補工單情境；前置 kn3、v9 | 未開始（設計已寫 2026-12-05） | [知識庫設計](superpowers/specs/2026-12-05-knowledge-base-design.md) §10 |
| px1a | 對話框確認實機驗證（Claude Code、Codex 實測 mcp2b 的 form 對話框；不寫程式）；前置 mcp2b ✅；要使用者在場 | 未開始（設計已寫 2026-12-05） | [平台小項目設計](superpowers/specs/2026-12-05-platform-small-items-design.md) §7 |
| px1b | MCP 產品畫面確認做成政策選項（出廠行為不變；推翻 11-26「產品畫面確認不做」，**待使用者裁決**）；前置 mcp2b ✅，建議排在 px1a 之後、mcp4a 實機驗收之前 | 未開始（設計已寫 2026-12-05） | [平台小項目設計](superpowers/specs/2026-12-05-platform-small-items-design.md) §6、§14.1 U-01 |
| px1c | 開啟對話框的頂替清單與設計器連結（略過選項已先上線）；前置 無；和階段 5 v4 共用頂替清單元件，誰先做誰建 | 未開始（設計已寫 2026-12-05） | [平台小項目設計](superpowers/specs/2026-12-05-platform-small-items-design.md) §8 |
| lic1、lic2、lic3、lic4 | 訂閱授權（#146；使用者 2026-11-27 裁決延後，**實作不排進近期**，段號先登記）：lic1 產品端核心（驗簽、狀態機、唯讀寫入守衛）、lic2 畫面與橫幅、lic3 啟用服務與作者工具（要使用者開 Azure 帳號與 Key Vault）、lic4 接線與發行；前置 lic1 無、lic2 lic1、lic3 可與 lic1 平行、lic4 lic2＋lic3；10 題中 3、8、10 題尚未問使用者 | 未開始（設計已寫 2026-12-05；實作延後） | [訂閱授權設計](superpowers/specs/2026-12-05-subscription-license-design.md) |
| ext1a | 對外存取之一：公開路徑地基（`/api/v3/public/`、`/x/`、`PublicEndpoints`、對外埠、總開關出廠關閉、https 檢查、節流、被擋計數）、系統權限 `SYS00003`、「對外存取」頁骨架；前置 無（記錄觸發寄信的退訂可只靠這段） | 未開始（設計已寫 2026-12-05） | [對外存取設計](superpowers/specs/2026-12-05-external-access-design.md) §6 |
| ext1b | 對外存取之二：公開表單、個資告知與同意、保存期限（核心保存期限的 `clearFields` 用法）、CRM 詢問表單、活動報名表、Demo；前置 ext1a；保存期限核心 hr7a（沒上線就由本段先建 `clearFields` 子集） | 未開始（設計已寫 2026-12-05） | [對外存取設計](superpowers/specs/2026-12-05-external-access-design.md) §7 |
| ext2a | 對外存取之三：外部帳號、邀請、登入連結、`Portal` 驗證方案、外部範圍述詞；前置 ext1a、hr1b（範圍物件） | 未開始（設計已寫 2026-12-05） | [對外存取設計](superpowers/specs/2026-12-05-external-access-design.md) §8 |
| ext2b | 對外存取之四：入口項目（讀取條件、清單與單筆、新增、明細回覆、附件）、銷售入口項目、Demo；前置 ext2a；條件編譯器與 kn2 共用（沒上線就由本段照 KN-03 規格建） | 未開始（設計已寫 2026-12-05） | [對外存取設計](superpowers/specs/2026-12-05-external-access-design.md) §8.6 |
| ext3 | 對外存取之五：入口修改與狀態推進、客服工單入口項目（客戶提交工單）、Demo；前置 ext2b、v9 | 未開始（設計已寫 2026-12-05） | [對外存取設計](superpowers/specs/2026-12-05-external-access-design.md) §9 |
| ml1 | 記錄觸發寄信之一：業務信佇列與節流、退信名單、寄信設定頁新分頁、Demo 一律 sink；前置 au1、O2（已上線） | 未開始（設計已寫 2026-12-05） | [記錄觸發寄信設計](superpowers/specs/2026-12-05-record-mailing-design.md) §7.1–§7.3 |
| ml2 | 記錄觸發寄信之二：寄信規則（交易通知；欄位引用守衛、收件人來源、範本與語系、可見性、公開表單觸發的每地址每日上限）、記錄頁寄信、`sales`、`event-registration` 規則；前置 ml1、pkg1 ✅；套件格式升一版 | 未開始（設計已寫 2026-12-05） | [記錄觸發寄信設計](superpowers/specs/2026-12-05-record-mailing-design.md) §7.4 |
| ml3 | 記錄觸發寄信之三：行銷信、同意與退訂（公開頁 `/x/u`、`/api/v3/public/mail/*` 登記 `PublicEndpoints`）、名單維護；前置 ml2；ext1a 先上線則沿用其前綴，否則由本段先建 | 未開始（設計已寫 2026-12-05） | [記錄觸發寄信設計](superpowers/specs/2026-12-05-record-mailing-design.md) §7.6–§7.7 |
| ml4 | 記錄觸發寄信之四：大量寄送（電子報；`SYS00004`、精靈、估算、測試信、預約、統計）；前置 ml3 | 未開始（設計已寫 2026-12-05） | [記錄觸發寄信設計](superpowers/specs/2026-12-05-record-mailing-design.md) §7.8 |
| ml5 | 記錄觸發寄信之五：關聯記錄收件人（活動取消通知）；前置 ml2（行銷用途另需 ml3） | 未開始（設計已寫 2026-12-05） | [記錄觸發寄信設計](superpowers/specs/2026-12-05-record-mailing-design.md) §7.9 |
| ml6 | 記錄觸發寄信之六：簡單排版（Markdown 子集、HTML 版型）；前置 ml2；電子報用途在 ml4 後 | 未開始（設計已寫 2026-12-05） | [記錄觸發寄信設計](superpowers/specs/2026-12-05-record-mailing-design.md) §7.10 |
| hr7a | 招募考核之一：核心保存期限與到期清除（RA-01、RA-02，永久刪除管線；`purge`、`clearFields` 兩種動作，公開表單共用同一個每日工作）；前置 O1 排程器（已上線）；v3 若已合併就讓它改用 RA-02 | 未開始（設計已寫 2026-12-05） | [招募與考核設計](superpowers/specs/2026-12-05-recruitment-appraisal-design.md) §6 |
| hr7b | 招募考核之二：參與者讀取（RA-03）、招募四個模組、轉員工、保存期限出廠、報表、Demo；前置 hr7a、hr1b、hr2、hr3a（H-12～H-14）、s2g4（C-07） | 未開始（設計已寫 2026-12-05） | [招募與考核設計](superpowers/specs/2026-12-05-recruitment-appraisal-design.md) §8 |
| hr8a | 招募考核之三：逐筆產生（RA-04）、連明細新增（RA-05）、簽核改明細欄位（RA-06）；前置 s2g4（C-09）；可與 hr7a、hr7b 平行 | 未開始（設計已寫 2026-12-05） | [招募與考核設計](superpowers/specs/2026-12-05-recruitment-appraisal-design.md) §9 |
| hr8b | 招募考核之四：考核三個模組、產生事件、評核流程、等第、報表、Demo；前置 hr8a、hr2、hr3a、hr3b（H-17） | 未開始（設計已寫 2026-12-05） | [招募與考核設計](superpowers/specs/2026-12-05-recruitment-appraisal-design.md) §10 |
| fd1 | 欄位能力之一：明細模組的附件欄位（鎖與表頭一致）；前置 無；格式不升 | 未開始（設計已寫 2026-12-05） | [欄位能力設計](superpowers/specs/2026-12-05-field-capabilities-design.md) §6 |
| fd2 | 欄位能力之二：欄位值不可重複（`unique`、`Dynamic_UniqueKey`、打開時重建與重複清單）；前置 無；套件格式與範本格式各升一號 | 未開始（設計已寫 2026-12-05） | [欄位能力設計](superpowers/specs/2026-12-05-field-capabilities-design.md) §7 |
| fd3 | 欄位能力之三：上限改變時重新檢查（`onLimitChange`，預設擋下）；前置 無 | 未開始（設計已寫 2026-12-05） | [欄位能力設計](superpowers/specs/2026-12-05-field-capabilities-design.md) §8 |
| fd4a | 欄位能力之四：格式化文字欄位（不含圖片；不做表格與顏色）；前置 無；套件格式與範本格式各升一號 | 未開始（設計已寫 2026-12-05） | [欄位能力設計](superpowers/specs/2026-12-05-field-capabilities-design.md) §9 |
| fd4b | 欄位能力之五：格式化文字的內嵌圖片；前置 fd4a | 未開始（設計已寫 2026-12-05） | [欄位能力設計](superpowers/specs/2026-12-05-field-capabilities-design.md) §9.6 |
| im1 | 匯入之一：匯入走同一套請求（C-01 從 Demo 抽出）、新增後轉一步、參照填編號、有自動動作的模組也能匯；前置 無 | 未開始（設計已寫 2026-12-05） | [匯入與範例資料設計](superpowers/specs/2026-12-05-import-sample-data-design.md) §4 |
| im2 | 匯入之二：更新既有記錄（比對欄位、空白不改、預覽憑證）；前置 im1 | 未開始（設計已寫 2026-12-05） | [匯入與範例資料設計](superpowers/specs/2026-12-05-import-sample-data-design.md) §5.1–§5.3、§5.9 |
| im3 | 匯入之三：含明細列（同一個 CSV，表頭欄留白的列屬於上一筆）；前置 im1 | 未開始（設計已寫 2026-12-05） | [匯入與範例資料設計](superpowers/specs/2026-12-05-import-sample-data-design.md) §5.5 |
| im4 | 匯入之四：擴充模組匯入；前置 im1 | 未開始（設計已寫 2026-12-05） | [匯入與範例資料設計](superpowers/specs/2026-12-05-import-sample-data-design.md) §5.6 |
| sd1 | 範例資料之一：機制核心（`sampleData` 套件鍵、範例人員、背景執行、政策、積木包頁對話框）；前置 im1（共用 C-01）；套件格式升一號但不改內建積木包 | 未開始（設計已寫 2026-12-05） | [匯入與範例資料設計](superpowers/specs/2026-12-05-import-sample-data-design.md) §6 |
| sd2 | 範例資料之二：內建單一積木包段（七包）、CI 逐包產生；前置 sd1；七包升 minor | 未開始（設計已寫 2026-12-05） | [匯入與範例資料設計](superpowers/specs/2026-12-05-import-sample-data-design.md) §6.12 |
| sd3 | 範例資料之三：跨積木包段、Demo 失敗分支、官網；前置 sd2；Demo 的鎖定分支要 s3b2 | 未開始（設計已寫 2026-12-05） | [匯入與範例資料設計](superpowers/specs/2026-12-05-import-sample-data-design.md) §6.12 |
| tp3 | 固定資產登記範本（資產異動、取得成本，不算折舊；用既有的 `fill`、`refGuard`）；前置 pb4 ✅、hr2 | 未開始（設計已寫 2026-12-05） | [預約與固定資產範本設計](superpowers/specs/2026-12-05-booking-fixed-asset-templates-design.md) §5 |
| tp4a | 預約範本之一：公式 `ADDMINUTES`、公式欄的區間查詢驗證；前置 hr0、hr3a、v2 | 未開始（設計已寫 2026-12-05） | [預約與固定資產範本設計](superpowers/specs/2026-12-05-booking-fixed-asset-templates-design.md) §7 |
| tp4b | 預約範本之二：預約範本積木包、Demo（客人自助線上預約不做，使用者 11-17、2026-12-05 裁決）；前置 tp4a、hr1b、hr3a、v2 | 未開始（設計已寫 2026-12-05） | [預約與固定資產範本設計](superpowers/specs/2026-12-05-booking-fixed-asset-templates-design.md) §6 |
| rq1a | 詢價與委外之一：公式 `{$parent.欄位}`、參照欄位 `relatedTab`、效果 `set.from.field: "$source"`、品項頁銷售與採購紀錄分頁；前置 無（格式依合併順序） | 未開始（設計已寫 2026-12-05） | [詢價與委外設計](superpowers/specs/2026-12-05-rfq-subcontracting-design.md) §5 |
| rq1b | 詢價與委外之二：詢價單、報價單、比價、請購轉詢價、報價轉採購、品項頁報價紀錄、Demo；前置 rq1a、s4p1、s4p2（K-03、K-05）、txh | 未開始（設計已寫 2026-12-05） | [詢價與委外設計](superpowers/specs/2026-12-05-rfq-subcontracting-design.md) §4 |
| sc1a | 詢價與委外之三：倉庫代管往來對象、代管庫存報表、工令轉委外送料、釋放預留、MRP 代管倉供給；前置 s4p3、s2g4（MRP 項要 s4p5） | 未開始（設計已寫 2026-12-05） | [詢價與委外設計](superpowers/specs/2026-12-05-rfq-subcontracting-design.md) §7 |
| sc1b | 詢價與委外之四：委外工序欄位、加工數量、委外工令轉採購單、Demo 委外路徑；前置 rq1a、s4p1、s4p2 | 未開始（設計已寫 2026-12-05） | [詢價與委外設計](superpowers/specs/2026-12-05-rfq-subcontracting-design.md) §6 |

2026-12-05 補寫的設計一併切段（列在 v10 之後，順序仍只以前置為準）：多語收尾 i5、知識庫 kn1–kn4、平台小項目 px1a–px1c、訂閱授權 lic1–lic4（實作延後）、對外存取 ext1a–ext3、記錄觸發寄信 ml1–ml6、招募與考核 hr7a–hr8b、欄位能力 fd1–fd4b、匯入與範例資料 im1–im4／sd1–sd3、預約與固定資產範本 tp3／tp4a／tp4b、詢價與委外 rq1a／rq1b／sc1a／sc1b；O3 切成 o3a–o3c。

HRM（階段 4）與階段 5 已切成正式工作段（2026-12-05）：HRM 見 hr0～hr6b，階段 5 見 v1～v10；階段 5 的 v1～v6 不依賴 HRM、s3c，可在階段 4 期間另開 worktree 平行做。

## 階段概況

| 階段 | 狀態 |
|---|---|
| 階段 0：地基 | 已完成 |
| 儀表板 | 已完成 |
| 階段 1：單據流與 CRM | 已完成 |
| 階段 2：事件、帳本、進銷存與 MES | 核心與 s2c 整合層已完成；s2d 共用主檔進行到 s2d-1h（已完成）；rf1、pb0（品項共用主檔）已完成，下一段 pb1（積木包邊界重劃，排在 s2d-2 前） |
| 任務管理（插在 s2d-1f 之後） | 已完成 |
| 簽核流程（與任務管理一起做） | 進行中 |
| 階段 3：會計 | s3a 報表資料庫端聚合已完成；s3b、s3c 未開始 |
| 階段 4：HRM | 未開始（組織骨架、站內通知已隨任務與簽核提前） |
| 階段 5：檢視與收尾 | 介面語言切換已完成；其餘未開始 |
| 平台段（2026-11-11 插入）：政策設定、維運、PostgreSQL、MCP | 未開始；政策 p1 開發中 |

## 開發順序（使用者 2026-11-10 確認）

0. **積木包邊界重劃**（使用者 2026-11-29 裁決，排在最前面，rf1 合併後開工）：pb0 品項主檔 → pb1 轉換核心 → pb2 銷售 → pb3 採購與庫存、pb4 設備保養與品質管理；做完回到下面的順序。2026-11-29 整合（使用者要求「能一起做的一起做」）：s2d-2、mg1 的選項與改名、s2e-a 的轉換與數量、s2e-b 的出貨收斂、相關 GitHub 票併進 pb1–pb4；不碰積木包檔的雜事票成批放進 [待辦](todo.md)「近期可開工」，和 pb 平行。
1. **任務管理與簽核**（含 CRM 設計案情境）。簽核後端一條線；任務畫面與規則平行。
2. **多語系**（穿插進行）：模組選單分區多語系化；全面盤點後修補高、中兩級；之後做 i4：語系包與自訂語系（可新增語系、JSON 語系包匯入匯出、內建語系介面文字可覆寫、設計資料 Excel 翻譯）。
3. **共用主檔收尾**：s2d-1g（Demo 公司跨應用程式共用等）、s2d-1h、s2d-2（品項共用、移除模擬實體；併入品項實物／服務、所屬款式、多送貨地址，使用者 11-17 裁決）→ mg1 MES 改通用生產管理（11-17 插入，在 s2e 前）。
4. **訂單到出貨整合**：s2e-a 追溯與履約核心 → s2e-b1 自動轉移與服務履約 → s2e-b2 建工令、完工入庫與補連動（2026-12-02 拆段）→ s2f 訂單變更單（含超交容許量）→ s2g 進銷存補強 → tx1 稅別＋s2h 多幣別前半（2026-12-03 合寫，排在 s2g 之後）（s2g、s2h 為 11-17 插入的會計前置）。
5. **會計**：s3b 期間鎖定、分組小計、損益表列結構、Top N → s3c 會計應用程式（s3c1～s3c6，含銷貨與進貨折讓）→ s4p 生產與採購 → ct1 週期產生與合約（兩段皆 11-17 插入，在 HRM 前）。
6. **HRM**：依部門的資料範圍，以及員工、請假、出勤、費用報支。
7. **階段 5 其餘**（2026-12-05 切成 v1～v10）：v1 看板、v2 日曆、v3 已刪除記錄還原、v4 應用程式開啟頁面（積木包詳細頁，含匯出、手動群組對應；刪除應用程式已在 tp1c 完成）、v5 備份還原、v6 客戶 Logo 與主色、v7 參照任務與複製帶任務、v8a 專案與工時、v8b 請款單與依工時開票、v9 客服工單、v10 收尾驗收；v1～v6 可在 HRM 期間平行。

第一個客戶正式上線前，必須決定套件更新入口（見路線設計「這版不做」；段 pkg1，2026-11-12 排在 O3 之後，先寫設計）。

## 2026-11-11 插入的平台段

設計：[政策設定](superpowers/specs/2026-11-11-policy-settings-design.md)、[維運、觀測與告警派工 agent](superpowers/specs/2026-11-11-ops-observability-design.md)、[MCP server](superpowers/specs/2026-11-11-mcp-server-design.md)。這幾段插在上面第 1 項「任務管理與簽核」的簽核主線中間。

順序：**p1 → o1a → 簽核 a2d1 → a4b → a6 → a2d2–a2d7 → a4a → ci1 → tz1 → a5 → a3 → fg1–fg6 → kb1–kb3、kr1–kr3 → st1、st2 → gt1、gt2 → o1b、o1c → un1 → pg0 → pg1 → O2 → 權限軸 → p2、p3 → i3、i4 → mcp1（mcp1a → mcp1b）→ bk1 → pkg1 → au1 → O3 → bk2 → O4–O6**，MCP 後續段 mcp2a → mcp2b → mcp3 → mcp4 依進度與 O4–O6 穿插。

- 使用者裁決（2026-11-11）：p1 → O1 → pg0 → a2d–a6 → O2 → mcp1 → O3…；O1 在 p1 之後、a2d 之前；O2 以後視情況穿插；pg0 在 O1 之後，之後的功能兩種資料庫都驗，其餘 PostgreSQL 改寫排在簽核之後；MCP 地基 mcp1 在簽核與 O2 之後，業務寫入、設計器工具、OAuth 後續分段，維運 O4、O6 直接用 MCP 工具；列表的使用者欄位顯示姓名用小段穿插。
- 使用者確認（2026-11-12）：p2、p3 排在 O2 之後、mcp1a 之前；O3 → O4 → O5 → O6 的先後；mcp1 之後是 mcp1a → mcp1b → mcp2a → mcp2b → mcp3 → mcp4，mcpO1 隨 O4、mcpO2 隨 O6，mcp4 可視雲端版第一個客戶的需求提前。
- 使用者裁決（2026-11-19）：權限軸排在 O2 之後、p2 之前；產品內備份（bk1）插在 O3 之後、O4 之前，還原留在階段 5，因為 O4–O6 的 agent 處置以隔離備份為護欄。
- 使用者裁決（2026-11-17）：可自行新增語系與匯入語系包，併入 i4（內建四語介面文字可覆寫；設計見[語系包與自訂語系](superpowers/specs/2026-11-17-language-packs-design.md)）；順序不變。
- 使用者排定（2026-11-12）：翻譯匯出、匯入（i4）排在 p3 之後，與 i3 一起；套件更新入口（pkg1）排在 O3 之後，先寫設計；應用程式匯出畫面併入階段 5。
- 使用者裁決（2026-11-12）：為了 Demo CRM 設計案，簽核主線提前到 o1a 之後、pg0 之前；簽核先只驗 SQLite，pg0 後補驗
- 使用者裁決（2026-11-12）：a2d 拆開，a2d1（鎖定寫入）先做，a2d2–a2d7 排在 a4b、a6 之後、a4a 之前；理由：a4b、a6 不依賴附件與整批重算，先讓簽核畫面與 Demo 上線。
- 使用者裁決（2026-11-13）：a4a 之後、a5 之前插入 ci1（gate 加速），先把總檢查搬到 GitHub Actions，再分析慢測試與不穩定測試。
- 使用者裁決（2026-11-13）：簽核改成拖拉式流程圖（fg1–fg6），順序 a5 → a3 → fg；任務看板、報表、子任務、甘特圖排在流程圖之後，先子任務再甘特圖。
- 主控判斷（2026-11-13，待使用者確認）：tz1 緊接 ci1、排在 a5 前；理由：正式 Demo 跑在 UTC，報表日期區間可能差 8 小時，屬正確性問題。
- 使用者裁決（2026-11-20）：未來各段的設計題（2026-11-19 分流，平台、ERP、應用程式三份）要問使用者的全部照推薦、顧問裁決全部確認；帳務與稅務的專家題不找會計師，照台灣中小企業常見做法先定、做成可設定，設計標「未經會計師確認」。各段寫設計時直接採用，不再重問。三份分流原文見 [2026-11-20 設計題裁決](superpowers/specs/2026-11-20-design-rulings/README.md)。
- 使用者裁決（2026-11-21）：O3 等使用者開帳號（Cloudflare 另開專用帳號、Telegram bot、郵件 API），期間先做 bk1 → pkg1 → au1（三段都不依賴 O3；比照 i3 交主控寫設計），O3 移到 au1 之後、O4 之前；pkg1 開啟應用程式時保存一份套件原文當升級基準（推翻套件設計決策 15）。
- 使用者裁決（2026-11-21）：雲端隔離備份儲存從 bk1 拆成 bk2，排在 bk1 之後、O4 之前，照 11-19「O4–O6 以隔離備份為護欄」的字面當三段共同前置；bk1 不等帳號，地端客戶先有每日備份。
- 主控判斷（位置）：un1 排在 O1 之後、pg0 之前；pkg1 緊接 O3，不等 O4。
- 使用者裁決（2026-11-23）：以四套開源 ERP 對照規劃第一版＋長期藍圖（見 [ERP 模組藍圖](superpowers/specs/2026-11-23-erp-module-blueprint-design.md)）；新增 rf1、tx1、tp1 三段：tp1 提前到 s2d-1h 之前，讓純設定的範本先上線，s2d 到會計的前置鏈跟著往後（使用者裁決）；rf1 在 s2d-2 前（使用者 2026-11-29 確認：多送貨地址直接用 rf1，免做暫時做法）、tx1 緊接 s2d-2（主控判斷，待確認；2026-12-03 改判：tx1 與 s2h 前半合寫一份設計，排在 s2g 之後——使用者裁決合寫，順序為顧問裁決，理由是 roadmap 列序 s2g 在 s2h 前、s2g1 先做兩邊共用的核心）。
- 使用者裁決（2026-11-26）：一鍵安裝版拆成 lt1（SQLite 壓測）→ in1（安裝版本體），另開 worktree 和 ERP 主線平行做，不佔主線順序；設計見[一鍵安裝版](superpowers/specs/2026-11-26-installer-design.md)。
- 使用者裁決（2026-11-27）：UI／UX 審查的 7 張票合成 ux1，排在 s2d-1h 之前、ERP 主線之前；票內順序是主控判斷（#139 改名排在 #140 前，避免文案合併衝突）。
- 段號命名：MCP 各段一律用 mcp 開頭（mcp1a、mcp1b、mcp2a、mcp2b、mcp3、mcp4、mcpO1、mcpO2），與已上線的多語系 m1（模組選單分區）區隔。

維運與 MCP 兩份設計的 C1–C7 已由使用者 2026-11-12 全部裁決（都選建議方案），紀錄在維運設計 §16、MCP 設計 §20。
