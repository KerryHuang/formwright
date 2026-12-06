# 記錄觸發寄信與大量寄送（電子報）設計（段 ml1–ml6）

> 起草 2026-12-05（主控派工，使用者不在場）｜第二版候選｜前置：[帳號安全](2026-11-21-account-security-design.md)（au1，下稱「au1」：核心寄信佇列、帳號 Email、站台名稱與站台網址）、[維運與觀測](2026-11-11-ops-observability-design.md) §17.2.6（共用寄信設定、告警佇列的節流與摘要）、[簽核流程圖](2026-11-13-approval-flowgraph-design.md) §12（fg5 通知節點的範本與逐人可見性）、[ERP 模組藍圖](2026-11-23-erp-module-blueprint-design.md) §3.3、§4 題 10、[任務規則](../../manual.md)（第 17 章）、[權限軸](2026-11-19-permission-axes-design.md)
> 現況以 main `b80efdd2` 的程式與 `backend/apps/*.app.json`（套件格式 20）為準。本文件只寫設計，不改程式。
> 標記：「使用者裁決」有出處；「依既有裁決定案」是既有使用者裁決已涵蓋（附依據）；「主控裁決」是 domain-advisor 分流判為不必問使用者、由主控定案（2026-12-05）；「⚠️ 外部事實待查證」是理由用到外部法規或他牌做法、尚未對官方來源查證，不當定論；每題的裁決狀態在使用者行為類表的「裁決」欄（§20.1）；「技術決定」主控直接定（§20.2）；「未經律師確認」是個資與行銷的法律題，照台灣中小企業常見做法先定、做成可設定。測試編號 ML-xx。

## 1. 目的與範圍

### 1.1 為什麼做

現在系統只寄兩種信：帳號信（au1，重設密碼、Email 驗證、安全通知）和告警信（O2），收件人都是帳號或系統管理員設定的信箱。業務上最常見的「寄給客戶」做不到：

- 報價核准後通知客戶、活動報名後寄確認信、活動取消時通知全部報名者，現在只能各自開 Outlook 複製貼上。
- 對聯絡人、潛在客戶發電子報，只能匯出 Excel 再丟到外部電子報服務；誰退訂了、誰的信箱已經寄不到，系統裡看不到。

使用者 2026-11-23 裁決：電子報列第二版，依 au1 寄信佇列（藍圖 §4 題 10）；功能清單「記錄觸發寄信與大量寄送」「電子報、問卷、活動對外報名」兩列。本設計補上核心的「業務信」能力，問卷與對外報名由對外存取段（`external-access-design`）另寫。

### 1.2 這版做

1. **業務信佇列**：與帳號信、告警信共用寄信設定的連線，佇列、節流、保留天數分開（§7.1）。
2. **寄送節流與每日上限做成政策**：每分鐘、最近 24 小時、交易通知保留額度、一鍵暫停（§7.2、§8）。
3. **寄信規則**：模組設計器新分頁，在記錄新增、修改符合條件、欄位變成某值、或使用者按按鈕時寄信；收件人取自記錄的 Email 欄位，或經參照欄位取一層（§7.4）。
4. **範本帶欄位值、多語**：沿用 fg5 的佔位符語法；寄給外部的信不做「（無權限）」遮蔽，改成觸發者看不到就整封不寄（§7.5）。
5. **行銷信、同意與退訂**：信件分「交易通知」「行銷」兩類；行銷信要符合同意政策、帶退訂連結與 One-Click 退訂標頭，退訂名單以地址為單位跨模組生效（§7.6、§7.7）。
6. **大量寄送（電子報）**：選模組與篩選條件、寫內容、寄測試信給自己、預約時間送出；依每日上限分天寄完（§7.8）。
7. **退信**：SMTP 當下回的「收件人不存在」自動列入退信名單，之後不再寄（§7.3）。
8. **寄送紀錄**：記錄頁看得到這筆寄過哪些信；系統管理員有全站紀錄；保留天數是政策（§7.11）。
9. **關聯記錄收件人**：活動取消時寄給所有參照這個活動的報名記錄（§7.9）。
10. **簡單排版**：內文可用 Markdown 子集，寄出 HTML 與純文字兩種版本（§7.10）。
11. **Demo 不真寄**：Demo 站一律寫進寄送紀錄，可在畫面上看信（§7.1、§14）。

### 1.3 這版不做

| 項目 | 理由 |
|---|---|
| 開信與點擊追蹤（追蹤像素、轉址連結） | 個資最小化；小企業用不到細到每人的統計；做了要處理追蹤資料的告知與保存（§20.1 U-12） |
| 非同步退信（寄出後對方伺服器才退回的 DSN 信、供應商 Webhook） | 要讀寄件信箱（IMAP）或接郵件 API 的 Webhook；HTTP 郵件 API 歸 O3（au1 T18）。這版只處理 SMTP 當下回的拒收，其餘由系統管理員手動標記 |
| 附件（例如附報價單 PDF） | 列印目前只產生 HTML、由瀏覽器列印（`PrintRecordHandler`），沒有伺服器端 PDF；等列印產 PDF 能力再做 |
| 內嵌圖片、拖拉式電子報編輯器 | 附件不對外公開，圖片要用 CID 內嵌或公開網址；格式化文字欄位（藍圖 §3.3）還是第二版候選 |
| 排程觸發的寄信（例如合約到期前 30 天通知客戶） | 等 s2g4 的排程觸發（C-10）上線後，寄信規則加一種觸發即可，不改資料結構 |
| 內部使用者的 Email 通知（簽核、任務寄信） | 另一個第二版候選（功能清單「簽核 Email 通知」「任務 Email 通知」）；內部對象要依收件人權限遮蔽（fg5 §12.3），與寄給外部的規則不同 |
| 多個訂閱主題（同一人訂 A 電子報、退 B 電子報） | 小企業通常只有一份電子報；退訂以地址為單位（U-06） |
| 副本、密件副本 | 每位收件人各寄一封，避免互相看到地址；內部想留底看記錄頁的寄信紀錄 |
| 收件人回信收進系統 | 回信到寄件地址或規則指定的回覆地址，由客戶自己的信箱處理 |
| SPF、DKIM、DMARC 設定 | DNS 與郵件供應商的事，不在產品內；手冊寫要設、去哪設 |
| 問卷、對外報名表單、客戶入口 | 對外存取段（`external-access-design`）；兩段的介面見 §7.7.4 |

## 2. 已定決定與出處

- 電子報第二版，依 au1 寄信佇列（使用者 2026-11-23，藍圖 §4 題 10）。
- SMTP 連線是核心「寄信設定」，全系統一份，各用途的佇列、收件人、節流分開（使用者 2026-11-19 裁決 au1-1；維運設計 §17.2.6）。本設計的業務信是第三個用途。
- 帳號信不節流、不摘要（au1-1）：所以業務信不能和帳號信排同一個 FIFO 佇列，見 §7.1。
- 公開 Demo 站人人是管理員：寄信設定唯讀、測試信停用（維運設計 §17.2.6、platform.md au1 第 24 條）；帳號信走 Demo 收件匣（au1 §13.2）。
- 欄位佔位符語法 `{f:<欄位 Id>}`、多語範本、值依欄位型別格式化（fg5 §12.2；程式 `Domain/Approvals/ApprovalNotifyTemplate.cs`、`ApprovalService/ApprovalNotifyComposer.cs`）。
- 被引用的欄位不能刪除或停用（簽核設計 §8.6，fg5 §12.2 擴及通知範本）：本設計再擴及寄信規則與電子報。
- 業務政策不寫死（鐵則 2）；權限不 fail-open（鐵則 5）。
- 還沒有客戶，內建積木包可直接改寫（使用者 2026-11-29）。

## 3. ERP 對照

以下依主控對主流產品的了解整理，未另行上網查證。

| 產品 | 做法 | Formwright 對應 |
|---|---|---|
| Odoo | 自動化動作（`base.automation`）的「寄 Email」＋郵件範本（`mail.template`，可帶記錄欄位）；電子報 `mass_mailing` 有名單、退訂、全站黑名單 `mail.blacklist`；郵件佇列由排程器寄出 | 寄信規則＝自動化動作寄信；大量寄送＝電子報；退訂與退信名單＝黑名單，以地址為單位跨模型生效 |
| ERPNext | `Notification` 文件型別：依事件（新增、儲存、欄位值改變、提交）或天數觸發，收件人可取文件欄位；`Newsletter`＋`Email Group`，退訂連結；`Email Queue` 有每日上限 | 觸發種類對應任務規則的四種；每日上限做成政策 |
| Dolibarr | `EMailing` 模組（選對象、寄送、退訂）、`Notification` 模組（事件寄信） | 同上 |

**簡化與理由：**

- **不另建「電子報名單」主檔。** Odoo、ERPNext 都有獨立的郵寄名單；Formwright 的收件人直接取聯絡人、潛在客戶、報名記錄等既有模組，依篩選條件選人（鐵則 6：主檔全系統一份）。要固定名單，就在聯絡人加一個「電子報分類」下拉欄位再篩選。
- **退訂名單是核心技術表，不是業務主檔。** 它只記「某個地址不收行銷信、或寄不到」，與 Odoo 的 `mail.blacklist` 同性質；沒有業務欄位，不參與整合，所以不做成模組（§6.4）。
- **同意與否存在業務記錄上**（聯絡人、潛在客戶、報名的「同意接收行銷信」欄位），由客戶自己決定欄位放哪；核心只在寄送時讀規則指定的欄位（§7.6）。
- **單據與數量契約**：本設計不新增單據、不碰數量鏈，ERP 資料模型 §7 檢核 1–7 不適用；寄信是平台能力（檢核 9）。
- **主檔盤點**：收件人來源的聯絡人（`master-contact`）、往來對象（`master-partner`）是共用主檔；潛在客戶（`crm-lead`）、報名（`ev-registration`）、報價（`sales-quote` 的 `customerEmail`）各自擁有 Email 欄位。本設計不搬動任何 Email 欄位，只在需要的記錄上加同意欄位（§9）。

## 4. 現況盤點

| 項目 | 現況 | 證據 |
|---|---|---|
| 寄件元件 | `IMailSender.SendAsync(SmtpSettings, password, AlertMail, ct)`；MailKit；強制 STARTTLS、驗證憑證、單封逾時 30 秒 | `Application/Dynamic/MailService/MailContracts.cs`、`WebAPI/Ops/AlertMail.cs` |
| 信件物件 | `AlertMail(Subject, Body)`，只有純文字（`new TextPart("plain")`），沒有 HTML、沒有自訂標頭 | `OpsService/Alerts/AlertContracts.cs:36`、`WebAPI/Ops/AlertMail.cs:25` |
| 寄送結果 | `MailSendResult(Ok, Stage, ServerCode)`，階段 `connect`、`tls`、`auth`、`send`；分不出「收件人被拒」 | `AlertContracts.cs:42` |
| 核心寄信佇列 | `Dynamic_MailOutbox`：種類、帳號、地址、語系、白名單參數；**不存內文**，寄送時才依種類組字；`NextClaimableAsync` 依序領取、不節流 | `Domain/Entities/Dynamic/AccountSecurity.cs:56`、`MailService/AccountMailDelivery.cs` |
| 寄送服務 | `MailDeliveryHostedService`：交易提交後 `MailDeliverySignal` 喚醒，另每 30 秒掃一次；領取、交易外寄送、條件式記結果 | `AccountMailDelivery.cs`（`ClaimMailHandler`、`CompleteMailHandler`、`AccountMailDispatcher`） |
| 重試 | 1／5／15／60 分鐘，最多 5 次；領取期限 2 分鐘 | `AlertLimits`（`AlertContracts.cs:77`） |
| Demo 收件匣 | `Demo:LoginEnabled` 時不連外，整封寫進 `PreviewBody`、記 `sent` | `AccountMailDelivery.cs`（`MailClaim.DemoSink`）、au1 §13.2 |
| 告警節流 | 通道列當列鎖，數最近 60 分鐘已寄＋寄送中；超過改摘要 | 維運設計 §17.2.6 |
| 寄信設定 | `Dynamic_MailSettings` 單列；Demo 站唯讀；寄信設定頁 `/system/mail` 有「帳號信寄送紀錄」 | `MailService/MailSettingsHandlers.cs`、`OpsController.cs:120–140` |
| 站台網址與名稱 | `SitePublicUrl.Read`（`App:PublicUrl` 優先）；站台名稱 `site.name` | au1 §24 技術 4、`AccountMailDelivery.cs`（`SiteName`） |
| 通知範本 | `{title}`、`{flow}`、`{initiator}`、`{node}`、`{f:<Id>}`；依收件人可見性產生 `DataJson`（隱藏欄位顯示「（無權限）」） | `ApprovalNotifyTemplate.cs`、`ApprovalNotifyComposer.cs`、`ApprovalNotifyAudience.cs` |
| 記錄寫入後的階段 | `IWriteStage`，任務規則是 Order 13，讀整個請求合併後的寫入日誌 | `TaskRuleService/TaskRuleStage.cs` |
| 任務規則觸發 | `onCreate`、`onUpdateMatch`、`onFieldBecomes`、`manual`；手動規則依條件決定按鈕是否出現 | `TaskRuleService/TaskRuleEvaluator.cs`、`ManualTaskRules.cs`、`TaskRuleModels.cs:44` |
| 規則自動暫停 | 連續失敗與迴圈偵測，暫停後站內通知 | `OpsService/RulePause/TaskRuleHealthGate.cs`、維運設計 §17.2.7 |
| 事件觸發 | `create`、`update`、`transition`；s2g4 加 `action`（C-09）、`schedule`（C-10） | `Domain/Entities/Dynamic/ModuleEvent.cs`、[s2g 設計](2026-12-03-inventory-enhancement-design.md) §11 |
| 系統權限代碼 | `DYN00000` 設計器、`SYS00001` 權限設定 | `Domain/Authorization/SystemProgramCodes.cs` |
| 匿名端點白名單 | `verify-email` 等以路徑列舉 | `WebAPI/Security/SessionMiddleware.cs:108` |
| 背景排程 | `IScheduledJob`＋`JobRunner`（資料表租約） | `OpsService/Scheduling/` |
| 套件格式 | `CurrentFormatVersion = 20` | `AppService/Data/AppPackageData.cs:46` |
| 積木包的 Email 欄位 | `master-contact.email`、`master-partner.email`、`crm-lead.email`、`ev-registration.email`、`sales-quote.customerEmail`（唯讀，由客戶帶入） | `backend/apps/*.app.json` |
| 同意欄位 | 任何積木包都沒有「同意接收行銷信」 | 同上 |
| 列印 | 後端算值、只放使用者看得到的欄位，輸出 HTML；沒有 PDF | `PrintService/PrintRecordHandler.cs` |

**結論**：寄件元件、寄信設定、Demo 收件匣、範本語法、寫入後階段、規則暫停都能沿用；缺的是能節流的業務佇列、HTML 與自訂標頭、收件人被拒的判別、規則定義、退訂與同意、大量寄送。

## 5. 設計總覽

業務信有三個來源，寫進同一個業務佇列：

| 來源 | 誰觸發 | 例子 | 類別 |
|---|---|---|---|
| 自動寄信規則 | 記錄寫入（新增、修改符合條件、欄位變成某值） | 報名後寄確認信；活動取消時通知報名者 | 規則設定 |
| 手動寄信規則 | 使用者在記錄頁按「寄信」，預覽後送出 | 業務在報價頁寄「報價通知」給客戶 | 規則設定 |
| 大量寄送 | 有「大量寄送」權限的人建立、送出 | 十二月新品電子報寄給同意的聯絡人 | 一律行銷 |

流程：觸發 →（同一交易）解析收件人、檢查欄位可見性、依範本組好主旨與內文快照、寫進佇列 → 交易提交後喚醒寄送服務 → 寄送服務依優先順序領取，寄送前重查退訂、退信、同意、暫停、節流 → 交易外寄出 → 記結果；收件人被拒就列入退信名單。

## 6. 資料模型

一個 migration（ml1 建前三張、ml2 建規則表、ml4 建大量寄送表；實際依段各一個 migration）。全部表名 `Dynamic_` 開頭，存 UTC 的欄位以 `Utc` 結尾，SQLite 與 PostgreSQL 只有 EF 依 provider 產生的型別差異，沒有部分索引與專屬 SQL（同 au1 §5.6）。地址比對一律在 C# 正規化後比，不寫成 SQL 的大小寫比對。

### 6.1 `Dynamic_MailMessage`（業務信佇列兼寄送紀錄，ml1）

| 欄位 | 型別 | 說明 |
|---|---|---|
| Id | long 主鍵 | |
| Source | string(20) | `rule`、`manual`、`campaign`、`test` |
| MailRuleId、CampaignId | long，可空 | 來源定義 |
| ModuleId、RecordId | long，可空 | 觸發的記錄；大量寄送是收件人所在的記錄 |
| Category | string(20) | `transactional`、`marketing` |
| Priority | int | 0 測試信、1 交易通知、2 行銷（領取順序） |
| ToAddress、ToAddressKey | string(255)、string(255) | 原地址與正規化地址（去前後空白、轉小寫） |
| ToName | string(200)，可空 | 收件人顯示名稱（去控制字元） |
| ReplyTo | string(255)，可空 | 回覆地址 |
| Locale | string(10) | |
| Subject | string(200) | 組好的主旨快照 |
| Body | string(20000) | 組好的內文快照（純文字或 Markdown 原文，§7.10） |
| BodyFormat | string(10) | `text`、`markdown` |
| ConsentFieldValue | bool，可空 | 寫入時讀到的同意欄位值（行銷信；只供預覽與統計，寄送當下會重讀記錄上的值再判斷，§7.6、U-16） |
| FieldIdsJson | string(2000)，可空 | 範本引用的欄位 Id（看內文的權限，§7.11） |
| CreatedBy | string(50)，可空 | 觸發者或送出者 |
| CreatedUtc、NextAttemptUtc | DateTime | |
| Attempts | int | |
| Status | string(20) | `pending`、`sending`、`sent`、`failed`、`skipped`、`cancelled` |
| ClaimedBy、ClaimedUntilUtc | string(100)、DateTime，可空 | 同 au1 |
| SentUtc | DateTime，可空 | |
| LastError | string(500)，可空 | 階段＋SMTP 回應碼，或略過原因代碼（§12.2） |
| DemoDelivered | bool | Demo 收件匣寄出（沒有連外） |

索引：`(Status, Priority, NextAttemptUtc)`；`(ModuleId, RecordId, CreatedUtc)`；`(CampaignId, Status)`；`(MailRuleId, RecordId, ToAddressKey, CreatedUtc)`（重複觸發判斷，§7.4.6）；`SentUtc`（節流計數）。

**為什麼存內文快照**（與 au1 不同）：帳號信只由種類與白名單參數決定，存快照反而要處理權杖明文；業務信的內容取決於觸發當下的記錄值與觸發者權限，事後重組會變成「依現在的值」而不是「依當時的值」（fg5 §12.2 同理）。快照也是事後查「寄給客戶的到底是什麼」的依據。退訂連結與頁尾不存快照，寄送時才加（§7.6.4）。

### 6.2 `Dynamic_MailLane`（節流列鎖，ml1）

單列（主鍵 `Kind` 固定 `business`）：`LastClaimUtc`。領取時第一句 `UPDATE Dynamic_MailLane SET LastClaimUtc = 現在 WHERE Kind = 'business'` 取得列鎖，額度計算與領取在同一把鎖後面，比照告警通道列（維運設計 §17.2.6），兩個寄送者不會一起超額。

### 6.3 `Dynamic_MailRule`（寄信規則，ml2）

| 欄位 | 型別 | 說明 |
|---|---|---|
| Id、Key | long、string(64) | Key 模組內唯一 |
| ModuleId、AppId | long、long 可空 | AppId 有值＝套件帶入；應用程式關閉時不觸發（同任務規則） |
| NameI18n | 多語 | |
| Active | bool | |
| Category | string(20) | `transactional`、`marketing` |
| TriggerJson | json | `{ on, fieldId?, value? }`，同任務規則的 `TaskRuleTriggerInput` |
| WhenJson | json，可空 | 規則條件（`ConditionParser` 規則模式） |
| CreatedVia | string(20)，可空 | 建立管道篩選：`internal`、`public`、`portal`；空＝不限（§7.4.2、§7.7.5） |
| RecipientsJson | json | 1–5 個收件人來源（§7.4.3） |
| ReplyToJson | json，可空 | `{ kind: user, fieldId }` 或 `{ kind: email, fieldId }` |
| LocaleFieldId | long，可空 | 語系欄位（§7.4.5） |
| SubjectI18n、BodyI18n | 多語 | 主旨上限 200 字、內文上限 10000 字（技術限制） |
| BodyFormat | string(10) | `text`（ml2）、`markdown`（ml6） |
| 稽核欄位 | | 沿用 `AuditableEntity` |

### 6.4 `Dynamic_MailAddress`（退訂與退信名單，ml1 建表、ml3 加退訂欄位）

以正規化地址為單位，**跨模組**：

| 欄位 | 型別 | 說明 |
|---|---|---|
| Id | long 主鍵 | |
| AddressKey | string(255)，可空，唯一 | 正規化地址；匿名化後為 null |
| AddressHash | string(64)，唯一 | `SHA-256(AddressKey)`，匿名化後仍可比對 |
| UnsubscribeToken | string(43)，唯一 | 退訂連結權杖（base62，§7.7.1） |
| OptedOutUtc、OptOutSource | DateTime、string(20)，可空 | 退訂時間與來源：`link`、`oneClick`、`manual` |
| BouncedUtc、BounceCode | DateTime、string(50)，可空 | 退信時間與代碼（例：`rcpt 550 5.1.1`） |
| Note | string(500)，可空 | 手動加入或移除的原因 |
| UpdatedUtc、UpdatedBy | | |

寄送時判斷用 `AddressHash`，名單畫面顯示 `AddressKey`。名單不依保留天數清除：拒絕行銷的意思要一直有效（個資法 §20 第 2 項）。

### 6.5 `Dynamic_MailCampaign`（大量寄送，ml4）

`Id`、`Name`、`ModuleId`、`ConditionJson`（清單篩選條件，`ConditionParser` 篩選模式）、`RecipientJson`（一個收件人來源，§7.4.3 的 `field` 或 `via`）、`LocaleFieldId`、`SubjectI18n`、`BodyI18n`、`BodyFormat`、`Status`（`draft`、`scheduled`、`expanding`、`sending`、`done`、`cancelled`、`failed`）、`ScheduledUtc`、`CreatedBy`、`CreatedUtc`、`SubmittedBy`、`SubmittedUtc`、`FinishedUtc`、`StatsJson`（完成時寫入：預計、寄出、失敗、各略過原因的筆數，佇列列被清掉後統計仍在）、`FailReason`。

## 7. 核心能力

### 7.1 業務信佇列與寄送服務（ml1）

- **與帳號信分開**：業務信寫 `Dynamic_MailMessage`，帳號信照舊寫 `Dynamic_MailOutbox`。理由：帳號信不節流（au1-1），共用一個依序領取的佇列，2000 封電子報排在前面時，重設密碼信要等到明天；保留天數也不同（帳號信 30 天、業務信出廠 365 天）。au1 §5.5 寫的「之後的業務信加種類，不改表」因此改寫（§22）。
- **寄送服務** `BusinessMailDispatcher`：與帳號信寄送服務同一個 hosted service 的第二個迴圈，同樣由交易提交後的訊號喚醒、另每 30 秒掃一次；三步（領取、交易外寄送、條件式記結果）、重試表、領取期限照 au1 §6.2 與 `AlertLimits`。
- **領取順序**：`Priority`、`NextAttemptUtc`、`Id`。
- **領取時重查**（同一個短交易，任一不符就記 `skipped` 與原因，不寄）：
  1. 政策 `mail.businessPaused` 為是 → 不領取（不是略過；恢復後照寄）。
  2. 寄信設定不完整或密碼解不開 → `notConfigured`、`passwordUnreadable`（Demo 不看）。
  3. 地址在退信名單 → `bounced`。
  4. 行銷信：地址已退訂 → `optedOut`；不符同意政策 → `noConsent`（§7.6）；沒有站台網址 → `noPublicUrl`（退訂連結組不出來，Demo 不看）。
  5. 節流額度（§7.2）不夠 → 不領取，等下一輪。
- **信件物件擴充**：`AlertMail` 加可空的 `HtmlBody` 與 `Headers`（只收白名單標頭：`List-Unsubscribe`、`List-Unsubscribe-Post`、`Reply-To`），`To` 可帶顯示名稱；MailKit 實作有 HTML 時寄 `multipart/alternative`。告警信與帳號信不傳這些欄位，行為不變。
- **Demo 不真寄**：
  - 開 `Demo:LoginEnabled` 時一律走 Demo 收件匣：不連外，記 `sent` 與 `DemoDelivered = true`；內文本來就存在列上，「看信」直接顯示（含寄送時才加的頁尾與退訂連結，連結寫站內相對路徑）。
  - 另加部署設定 `Mail:BusinessDelivery`（`smtp` 預設、`sink`）：測試或預備環境拿正式資料庫副本時設成 `sink`，業務信同樣只進寄送紀錄。Demo 不看這個設定，一律 `sink`。
  - 寄信設定頁的「業務信」分頁在 sink 模式頂端顯示「這個環境不會真的寄出業務信」。
- **失敗事件**：連線、TLS、認證失敗是通道問題，照重試；第 5 次仍失敗記 `failed` 並開或更新 `channel.businessMail`（來源 `channel`，只站內、永遠不寄信，同 `channel.accountMail`）；之後任一封寄成功就結案。

### 7.2 節流與每日上限（ml1）

政策（§8）全部只限全系統：

- `mail.businessMaxPerMinute`（出廠 20）：最近 60 秒已寄＋寄送中。郵件供應商多有每分鐘限制（例：Microsoft 365 每分鐘 30 封，⚠️ 依主控記憶，未另行查證）。
- `mail.businessMaxPerDay`（出廠 400）：**最近 24 小時**已寄＋寄送中。出廠值低於常見最小的供應商上限（個人 Gmail 每日 500 封，⚠️ 未另行查證），留空間給同一個帳號寄的帳號信與告警信。
- `mail.transactionalReservePerDay`（出廠 50）：行銷信只能用到「每日上限 − 保留」，剩下的保留給交易通知與測試信，電子報寄滿也不會擋到報價通知。
- `mail.businessPaused`（出廠否）：一鍵暫停全部業務信；寄信設定頁有開關。帳號信、告警信不受影響。
- 額度只算業務信；手冊寫明「每日上限要扣掉帳號信與告警信的量，設得比供應商上限低」。
- 超過額度的信停在 `pending`，額度空出來自動續寄，不另通知；寄信設定頁顯示「最近 24 小時已寄 N／上限 M」與待寄數。
- 用最近 24 小時而不是日曆日：供應商多以滾動 24 小時計，日曆日在午夜會一口氣寄出兩天份（技術決定 T-05）。

### 7.3 退信（ml1）

- `MailSendResult` 加階段 `rcpt`（MailKit 的 `RecipientNotAccepted`）。
- **收件人被拒且是 550、551、553**（信箱不存在、地址格式錯）：這封記 `failed`（原因 `rejected`）、不重試；地址寫進 `Dynamic_MailAddress` 的 `BouncedUtc`、`BounceCode`。之後所有業務信（交易與行銷）都略過這個地址（`bounced`）。
- **其他 5xx**（例：550 5.7.1 被當成垃圾信、政策拒絕）：記 `failed`、不重試，**不列入退信名單**——這類拒絕多半是寄件端的問題，列入會誤殺正常地址（T-06）。
- **4xx**：照重試表重試。
- 帳號信不看退信名單（帳號 Email 有自己的驗證流程）。
- 系統管理員可在名單手動加入（例：客戶來信說信箱已停用）或移除（客戶說信箱修好了），兩者都要填原因、寫稽核。
- 寄出後對方伺服器才退回的退信不處理（§1.3）。

### 7.4 寄信規則（ml2）

#### 7.4.1 誰設定、在哪設定

模組設計器新分頁「寄信」（任務規則旁，只在表頭模組出現），設計器讀取看得到、設計器修改才能存；Demo 站照設計器既有規則。規則清單每列：名稱、類別、觸發、收件人摘要、啟用、暫停狀態（沿用任務規則的暫停畫面）。

#### 7.4.2 觸發

| `on` | 意思 | 沿用 |
|---|---|---|
| `onCreate` | 新增後條件成立 | 任務規則 |
| `onUpdateMatch` | 修改後條件從不成立變成立 | 任務規則 |
| `onFieldBecomes` | 下拉或是非欄位變成指定值，且條件成立 | 任務規則 |
| `manual` | 記錄頁「寄信」選單；條件成立時才出現 | 任務規則的手動規則 |

- 規則可加選填的建立管道篩選 `CreatedVia`（`internal`、`public`、`portal`；空＝不限）：例如只對官網詢問表單進來的記錄寄確認信（`public`）。細節與公開表單的地址上限見 §7.7.5。
- 自動觸發由新的寫入階段 `MailRuleStage`（Order 14，排在任務規則之後）處理：讀合併後的寫入日誌，觸發判斷直接呼叫 `TaskRuleEvaluator.Triggers`，同一交易寫佇列；動作回滾時信也不會留下。
- 規則評估出錯（條件壞掉、欄位不見）照任務規則的自動暫停（`TaskRuleHealthGate` 的同一套機制，維運設計 §17.2.7），不讓記錄存檔失敗。
- 應用程式關閉、規則停用、模組被停用：不觸發。

#### 7.4.3 收件人來源

每條規則 1–5 個來源，每個來源解析成 0 或多個地址，每個地址各寄一封：

| `kind` | 參數 | 解析 | 段 |
|---|---|---|---|
| `field` | `emailFieldId`、`nameFieldId?`、`consentFieldId?` | 本記錄表頭的 Email 欄位 | ml2 |
| `via` | `refFieldId`、`emailFieldId`、`nameFieldId?`、`consentFieldId?` | 本記錄的參照欄位指到的記錄上的 Email 欄位（一層，例：報價 → 聯絡人.Email） | ml2 |
| `related` | `moduleKey`、`refFieldId`、`where?`、`emailFieldId`、`nameFieldId?`、`consentFieldId?` | 另一個模組裡參照到本記錄的記錄（例：活動 ← 報名），可加篩選條件 | ml5 |

- `nameFieldId`、`consentFieldId` 都在「地址所在的那筆記錄」上（`via` 是被參照的記錄、`related` 是關聯記錄）。
- 地址空白 → 這個來源記一列 `skipped`（`noAddress`），寄送紀錄看得到「客戶 Email 沒填」；地址格式不合（MailKit 解析不了）→ `invalidAddress`。
- 同一次觸發、同一個正規化地址只寄一封（多個來源指到同一人）。
- 套件裡的規則只能用欄位代號，不能寫死地址（同簽核設計 §14.2「套件不收具體使用者」）。
- ml2 的驗證收到 `related` 回 400「關聯記錄收件人尚未開放」，ml5 刪掉這個暫時錯誤（比照 fg5 前的「通知節點尚未開放」）。

#### 7.4.4 範本與佔位符

- 主旨、內文都是多語文字；系統預設語系必填，其他語系沒填時退回預設語系。
- 佔位符：`{title}`（記錄標題）、`{f:<欄位 Id>}`（本記錄表頭欄位）、`{to.name}`（收件人名稱，沒有時空字串）、`{by}`（觸發者或送出者的顯示名稱）、`{site}`（站台名稱）。設計器用「插入欄位」選單產生，不要求手打。
- 解析沿用 `ApprovalNotifyTemplate.Parse`，抽成共用的 `RecordTemplate.Parse(text, allowedNames)`，通知節點與寄信各傳自己的名稱清單（T-09）。
- 值依欄位型別格式化，與 fg5 同一個格式化器（選項顯示信件語系的標籤、使用者顯示姓名、日期依營運時區、金額依欄位小數位）；參照欄位顯示被參照記錄的標題。
- 引用的欄位只能是本模組表頭啟用中的欄位；存檔時驗證。被寄信規則引用的欄位（佔位符、收件人、同意、語系、回覆地址、觸發欄位、條件）不能刪除或停用，比照流程版本的守衛。
- 存檔時再驗：**儲存者本人**看得到範本引用的每個欄位（欄位權限、限定可見、金額遮罩）；看不到就 400 並列出欄位名稱。設計者不能把自己看不到的值寫進寄給客戶的信。

#### 7.4.5 語系

`LocaleFieldId` 指向下拉欄位，選項代號等於已啟用的語系代碼（`zh-TW`、`en-US`、`th`、`vi` 或語系包新增的代碼）時用那個語系；沒設、值空白或對不上時用系統預設語系。`related` 來源的語系欄位在關聯記錄上（ml5）。

#### 7.4.6 重複觸發

同一條規則、同一筆記錄、同一個地址，10 分鐘內已有非略過的信，就記 `skipped`（`duplicateRecent`），不再寄（技術限制，列 §19）。防的是設計錯誤造成的連續觸發（例：`onUpdateMatch` 條件寫成「狀態不是草稿」，每存一次就寄一次），客戶不會在十分鐘內收到一堆一樣的信。

#### 7.4.7 手動寄信

- 記錄頁標題列多一個「寄信」選單，列出這筆記錄條件成立的手動規則；要有這筆記錄的讀取權與模組的「列印匯出」權（資料離開系統，與列印、匯出同一類）。沒有任何可用規則時不顯示選單。
- 選一條規則後開預覽對話框：每位收件人一列（地址、名稱、狀態：可寄、地址空白、已退訂、退信、未同意），下方顯示依收件人語系組好的主旨與內文。全部不可寄時「寄出」按鈕停用並說明原因。
- 不能在預覽裡改內文（U-02）。
- 送出寫稽核 `record.mailSent`（規則、記錄、收件人數），回應「已排入寄送，N 封」。

### 7.5 欄位值可見性（安全規則，ml2）

寄給外部的信沒有「收件人權限」可以判斷，所以和 fg5 的逐人遮蔽不同，改用**觸發者**判斷，而且**看不到就整封不寄**，不寄出帶「（無權限）」的信給客戶（U-01）：

1. **觸發者**：自動規則是造成這次寫入的使用者（寫入日誌的操作者，含 MCP 權杖代表的使用者、排程觸發的執行身分）；手動規則與大量寄送是按下送出的人。找不到使用者身分（系統內部寫入）→ `skipped`（`noActor`）。
2. **記錄層**：觸發者要能讀這筆記錄（模組讀取權＋資料範圍）。手動與大量寄送另要「列印匯出」權。
3. **欄位層**：範本引用的每個欄位、收件人來源用到的參照欄位與 Email 欄位，觸發者都要看得到（欄位權限、限定可見、金額遮罩）；`via`、`related` 另要能讀被參照或關聯的那筆記錄。任一項不符 → 這封 `skipped`（`fieldHidden`，原因列出欄位代號），開設定問題事件（同任務規則失敗的收件人政策 `ops.configIssueRecipients`），站內通知設計者「寄信規則『報價通知』因觸發者看不到『總金額』而沒有寄出」。
4. 手動寄信在預覽時就判斷，不符時對話框直接說明哪個欄位看不到、寄出按鈕停用（403 的白話版）。

為什麼不用「範本儲存者的權限」：觸發者如果能改 Email 欄位，就能把地址改成自己的信箱，再觸發一封帶著他看不到的金額的信——等於繞過金額遮罩。以觸發者判斷就沒有這條路。代價：沒有金額權限的助理核准報價時，含金額的報價通知不會寄出（U-01 寫明例子）。

這條是安全規則，列進可寫死清單。

### 7.6 行銷信：類別、同意、頁尾（ml3）

#### 7.6.1 類別

- **交易通知**（`transactional`）：因交易或服務關係必須通知的信（報價、訂單、報名確認、活動異動）。不看退訂、不帶退訂連結；退信照樣略過。
- **行銷**（`marketing`）：推廣、電子報、活動邀請。要符合同意政策、帶退訂連結與頁尾、看退訂名單。
- 規則由設計者選類別；大量寄送一律是行銷（U-03）。
- 系統無法判斷內容是不是推廣，設計者把促銷信設成交易通知的風險，手冊在類別說明寫清楚判斷原則與法律責任在客戶（⚠️ 未經律師確認）。

#### 7.6.2 法律依據（未經律師確認）

- 個人資料保護法第 20 條第 2 項：非公務機關利用個資行銷，當事人表示拒絕時應立即停止；第 3 項：首次行銷時應提供當事人表示拒絕的方式，並支付所需費用。對應：每封行銷信都帶退訂連結；退訂後**寄送當下**就略過（已排進佇列的也不寄）；退訂不需登入、不收費。
- 個資法第 19、20 條：蒐集與利用要在特定目的內；用於行銷最穩當的依據是當事人同意。對應：出廠要求同意（opt-in）。
- 台灣目前沒有專門的反垃圾郵件法律（濫發商業電子郵件管理條例草案多年未通過，⚠️ 依主控記憶，未另行查證）；Gmail、Yahoo 自 2024 年起要求大量寄件者支援 RFC 8058 一鍵退訂（⚠️ 未另行查證）。本設計一律帶一鍵退訂標頭。

#### 7.6.3 同意政策

政策 `mail.marketingConsent`（出廠 `optIn`，U-05）：

| 值 | 行銷信寄不寄 | 存檔驗證 |
|---|---|---|
| `optIn`（需要同意） | 同意欄位為「是」才寄；空白或「否」記 `noConsent` | 行銷規則與大量寄送每個收件人來源都要指定同意欄位，否則 400 `consentFieldRequired` |
| `optOut`（未拒絕即可） | 同意欄位為「否」才略過；空白照寄；沒指定同意欄位全部照寄 | 不強制 |

- 同意欄位必須是地址所在記錄上的是非欄位。
- 同意欄位的值寫入佇列時讀進 `ConsentFieldValue`（預覽與統計用）；**寄送當下再重讀一次記錄上的同意欄位與退訂名單**（使用者裁決 2026-12-06，U-16）。排入後記錄上同意被改成「否」（`optIn` 下改成空白或「否」也算）、而信還沒寄出的，這封**取消**：狀態 `cancelled`，寄送紀錄記原因 `consentWithdrawn`（同意被撤回），不寄。理由：個資法 §20 II 當事人表示拒絕應即停止，無寬限時限。代價：每封行銷信寄送前多一次記錄與權限查詢；記錄已被刪、讀不到時，`optIn` 取消、`optOut` 照寄。
- 政策從 `optOut` 改成 `optIn` 後，沒有同意欄位的既有行銷規則在觸發時記 `noConsentField` 並開設定問題事件；大量寄送送出時直接擋（409）。
- 同意的時間與方式（紙本、口頭、表單）由客戶自己在記錄上加欄位記；積木包出廠帶「同意接收行銷信」「同意日期」兩欄（§9）。

#### 7.6.4 頁尾與退訂連結（寄送時才加）

- 每封行銷信的內文最後加頁尾：寄件單位（站台名稱）、寄信設定頁的「行銷信頁尾」（多語文字，例：公司地址與客服電話，選填，上限 500 字）、退訂說明與連結 `{站台網址}/x/u#t={權杖}`（路徑前綴與對外存取設計 §6.1 一致）。
- 標頭加 `List-Unsubscribe: <{站台網址}/api/v3/public/mail/unsubscribe?t={權杖}>` 與 `List-Unsubscribe-Post: List-Unsubscribe=One-Click`（RFC 8058）。站台網址在外面打不開的地端版改用 `mailto:` 版，見 §7.7.5(3)。
- 頁尾在寄送時才加，不存在快照裡：站台網址、頁尾文字改了，還沒寄的信用新的。
- 沒設站台網址（`App:PublicUrl`）時行銷信全部 `skipped`（`noPublicUrl`），寄信設定頁警示；交易通知照寄。Demo 寫站內相對路徑。

### 7.7 退訂（ml3）

#### 7.7.1 權杖

- 每個地址一把固定的退訂權杖（43 字 base62，資料庫存明文，T-07），第一次對這個地址寫行銷信時產生（同時建 `Dynamic_MailAddress` 列）。
- 權杖只能做三件事：看遮蔽後的地址（`l***@example.com`）、退訂、取消退訂。拿到權杖的人本來就是收到信的人或他轉寄的人，可接受。
- 一鍵退訂的網址把權杖放在查詢字串（RFC 8058 要求郵件軟體直接 POST 那個網址），會進存取紀錄；只影響退訂，可接受。信內頁面連結放 `#` 後面，同 au1。

#### 7.7.2 公開頁 `/x/u`

- 匿名可開（路徑在對外存取設計 §6.1 的前端對外前綴 `/x/` 之下；路由 meta `anyone`，同 `/verify-email`），讀到權杖後 `history.replaceState` 清掉。
- 先顯示「`l***@example.com` 不再收到示範科技的行銷信？」與「確認退訂」按鈕；**不在開頁時就退訂**（防信箱的連結掃描器自動點開就退訂）。
- 退訂後顯示「已退訂。交易相關通知（例如報價、報名確認）仍會寄給你」與「我按錯了，重新訂閱」按鈕（同一把權杖，只能取消來源是 `link`、`oneClick` 的退訂，U-08）。
- 權杖無效：顯示「連結無效或已失效」，不說明原因。
- 頁面只用站台名稱，不顯示登入入口以外的任何系統內容；手機寬度單欄置中。

#### 7.7.3 匿名端點

| 方法與路徑（前綴 `api/v3/public/`） | 用途 |
|---|---|
| `POST public/mail/unsubscribe/check` `{ token }` | 回遮蔽地址與目前狀態 |
| `POST public/mail/unsubscribe` `{ token }` | 退訂（來源 `link`） |
| `POST public/mail/unsubscribe?t=` 表單 `List-Unsubscribe=One-Click` | 一鍵退訂（來源 `oneClick`），回 200 空內容 |
| `POST public/mail/resubscribe` `{ token }` | 取消退訂 |

- 登記進 `PublicEndpoints`（對外存取設計 §6.1），**不**加進 `SessionMiddleware.IsAnonymous`（兩段都不得在那裡加退訂或表單端點）；每個 IP 每分鐘 30 次（技術限制，沿用 au1b 匿名端點的 IP 節流元件）。
- 退訂、取消退訂寫稽核（操作者「匿名」，記地址雜湊前 8 碼，不記地址）。
- 已退訂再退訂、未退訂再取消：冪等回成功。

#### 7.7.4 與對外存取段的介面

- **退訂不依賴對外存取**：權杖本身就是授權，頁面與端點都是核心的窄端點（同 au1 的 Email 驗證），不需要外部使用者或匿名表單機制。
- **路徑前綴（已統一）**：API 用對外存取設計 §6.1 的 `/api/v3/public/`（本設計的端點是 `public/mail/...`）、頁面用 `/x/u`；退訂端點登記進 `PublicEndpoints`。ml3 早於 ext1a 上線時，由 ml3 先建前綴與 `PublicEndpoints`（照上述命名），ext1a 接手擴充。
- **表單重新同意**：對外存取的表單（電子報訂閱、活動報名）若有「同意接收行銷信」勾選，送出時除了寫記錄上的同意欄位，另呼叫核心 `MailConsent.AffirmAsync(address, source: "externalForm", formKey)`：清除這個地址來源為 `link`、`oneClick` 的退訂（當事人重新表示同意）；`manual` 退訂與退信不清。對外存取段先上線時，只寫同意欄位，ml3 上線後補這個呼叫。
- **公開頁外框**：對外存取若提供公開頁的共同外框（站台名稱、語系切換），退訂頁之後改用它，不影響端點。

#### 7.7.5 管理員維護

寄信設定頁「退訂與退信名單」分頁（系統管理員）：

- 搜尋地址、依狀態篩選（已退訂、退信）。
- 手動加入退訂（例：客戶打電話說不要再寄）：來源 `manual`，填原因。
- 移除退訂或退信：填原因、寫稽核；移除 `link`、`oneClick` 的退訂時另跳確認「這個人自己退訂過，重新寄行銷信前請確認已取得同意」。
- **匿名化**：當事人要求刪除個資時，把地址清掉、只留雜湊（之後同一地址仍會被擋），列顯示「（已匿名化）」。


#### 7.7.5 承接對外存取段的三項要求（[對外存取設計](2026-12-05-external-access-design.md) §10.2）

1. **公開表單觸發的信，每個收件地址每天有上限**：記錄的建立管道是公開表單（`CreatedVia = public`）所觸發的信，同一個正規化地址在最近 24 小時最多 N 封（政策 `mail.publicTriggerPerAddressPerDay`，出廠 3，範圍 1–100；主控裁決，使用者 2026-12-06 確認），超過記 `skipped`（`publicAddressLimit`）。防的是有人用公開表單把信灌到第三人信箱。不分規則、不分表單，以地址計；與 §7.4.6 的重複觸發保護並存。
2. **寄信規則可依建立管道篩選**：規則有選填的 `CreatedVia`（§7.4.2）。建立管道由對外存取 ext1b 提供：記錄建立者標記 `form:<id>` 是公開表單（`public`）、`ext:<id>` 是客戶入口（`portal`），其餘是內部使用者（`internal`）；ext1b 未上線時只有 `internal`。
3. **地端版沒有公網時的 `List-Unsubscribe`**：站台網址在外面打不開（地端、沒設對外埠）時，行銷信標頭改為 `List-Unsubscribe: <mailto:{退訂信箱}?subject=unsubscribe>`（不帶 `List-Unsubscribe-Post`），頁尾說明改成「要退訂請回信，主旨寫「退訂」」。「退訂信箱」是寄信設定頁的選填欄位（`mail.unsubscribeMailbox`，沒填用回覆地址；主控裁決，使用者 2026-12-06 確認）；「站台網址只在內網可用」是寄信設定頁的勾選（`mail.siteUrlInternalOnly`，出廠否，不靠程式猜測；主控裁決，使用者 2026-12-06 確認）。**系統不收信**：回信由人收到後，管理員在退訂名單手動加入（來源 `manual`，U-08）。

### 7.8 大量寄送（電子報，ml4）

#### 7.8.1 權限

- 新系統權限 `SYS00004`「大量寄送」（只用 `CanEdit` 位元，同 `SYS00001`），只有系統管理員能授予（U-04）；系統管理員自動擁有。**編號統一盤點**：`SYS00002` 已是 HRM hr1a 的「組織管理」（保留）、`SYS00003` 是對外存取（ext1a）、本段用 `SYS00004`；依 roadmap 上線順序可再調，改號時三份設計與權限軸設計一起改。
- 建立與送出還要：收件模組的讀取權與列印匯出權。
- 清單只列收件模組自己讀得到的寄送批次；收件人明細依自己的資料範圍過濾。

#### 7.8.2 流程（畫面是四步精靈）

1. **對象**：選模組（只列有 Email 欄位、自己讀得到的模組）→ 篩選條件（沿用清單的條件編輯器，可載入已存的清單檢視）→ 選 Email 欄位、名稱欄位、同意欄位（`optIn` 時必填）、語系欄位。畫面即時顯示「符合 120 筆，其中 95 個可寄（未同意 18、已退訂 4、退信 2、地址空白 1、重複地址 0）」。
2. **內容**：主旨、內文（多語分頁）、插入欄位；右側即時預覽（以第一筆可寄的記錄代入）。
3. **測試**：「寄測試信給自己」寄到送出者帳號已驗證的 Email（au1）；沒有已驗證 Email 時按鈕停用並說明（U-14）。同一人 30 秒一封（沿用 `AlertLimits.TestGap`）。測試信 `Source = test`、優先度 0、主旨前加「[測試]」，退訂連結可點但只示範（權杖用測試者自己的地址）。
4. **送出**：立即或預約時間（營運時區，最晚 30 天內，技術限制）；顯示「依目前每日上限 400 封、交易保留 50 封、最近 24 小時已寄 120 封，預計 1 天寄完」。

#### 7.8.3 展開與寄送

- 送出時檢查筆數：超過 `mail.campaignMaxRecipients`（出廠 2000）回 409 `campaignTooLarge`（附筆數與上限）；寫稽核 `mail.campaignSubmitted`。
- 預約時間到（或立即），背景工作 `mail.campaignExpand`（`IScheduledJob`，每分鐘）以**送出者當下的權限**重新查詢、每批 200 筆寫進佇列（每批一個交易），狀態 `expanding` → `sending`。送出者這時已沒有大量寄送權限或模組讀取權：整批 `failed`（原因 `submitterLostAccess`），站內通知送出者。展開時筆數超過上限：同樣 `failed`（`campaignTooLarge`），不寄前 N 筆。
- 同一批次內同一個正規化地址只寄一封（`duplicate`，U-15）。
- 欄位可見性照 §7.5（觸發者＝送出者）；看不到的欄位在送出時就擋（403 列出欄位），不到展開才發現。
- **取消**：`scheduled`、`expanding`、`sending` 都能取消，還沒寄的列記 `cancelled`；已寄出的收不回來，確認框寫明。
- 全部列到終態後寫 `StatsJson`、狀態 `done`，站內通知送出者「電子報『十二月新品』已寄完：寄出 93、失敗 2、略過 25」。

### 7.9 關聯記錄收件人（ml5）

- 收件人來源 `related`：例如活動模組的規則「狀態變成已取消時，寄給所有參照這個活動、而且狀態不是已取消的報名」。
- `where` 用篩選模式的條件（`ConditionParser`），只能引用關聯模組的可篩選欄位。
- 數量上限 `mail.ruleMaxRecipients`（出廠 200）：超過就**整次不寄**（`tooManyRecipients`）並開設定問題事件，不寄前 N 封（U-10）；理由是通知類信寄一半比全部不寄更難收拾（不知道誰收到了）。要寄更多請用大量寄送。
- 範本可用的佔位符不變（本記錄欄位＋`{to.name}`）；不提供關聯記錄的其他欄位，避免每封內容不同時的權限判斷擴散。
- 觸發者要能讀每一筆關聯記錄；讀不到的那幾筆略過（`fieldHidden`），其餘照寄，寄信紀錄看得到略過了幾筆。

### 7.10 簡單排版（ml6）

- 內文格式 `markdown`：只支援段落、換行、粗體、斜體、標題（`#`、`##`）、項目清單、編號清單、連結（只收 `https://`、`http://`、`mailto:`）。其他語法照字面顯示。
- 寄出 `multipart/alternative`：HTML（固定的簡單版型：寬 600、站台名稱抬頭、系統字型）與純文字（Markdown 去掉記號）。
- 佔位符的值一律 HTML 跳脫，值裡的 Markdown 記號照字面，不會被當成格式（欄位值不能注入連結）。
- 預覽與 Demo「看信」顯示 HTML 版本；HTML 經同一個淨化器（沿用 `PrintTemplateSanitizer` 的白名單思路，另立寄信用白名單）。
- 不支援圖片（§1.3）。

### 7.11 寄送紀錄與保留（ml1、ml2）

- **記錄頁「寄信紀錄」**（ml2）：記錄的歷程分頁多一區，有這筆記錄讀取權的人看得到：時間、規則或批次名稱、收件人、狀態與原因的白話。收件地址只給看得到該 Email 欄位的人，其他人看到「（無權限）」。**看內文**只給看得到 `FieldIdsJson` 全部欄位的人（U-13）。
- **全站紀錄**（ml1）：寄信設定頁「業務信」分頁，系統管理員，依時間新到舊、每頁 50 筆，可依狀態、來源、模組篩選；可看內文。
- **大量寄送的明細**（ml4）：批次頁列每位收件人的狀態，依檢視者的資料範圍過濾。
- **保留**：`mail.businessRetentionDays`（出廠 365 天），由既有 `ops.upkeep` 清理，只清終態列；大量寄送的統計在 `StatsJson`，不受清理影響。內文快照含個資，保留天數由客戶依自己的個資保存規定調整。

## 8. 政策項

全部登記在 `PolicyCatalog`，新分類 `mail`（畫面名稱「業務寄信」），只限全系統；前端從政策 API 取，`shared/policy-catalog.json` 補文案代碼。

| 代碼 | 型別 | 出廠 | 技術上下限 | 段 | 用在 |
|---|---|---|---|---|---|
| `mail.businessPaused` | Boolean | false | — | ml1 | §7.2 |
| `mail.businessMaxPerMinute` | Integer（封） | 20 | 1–600 | ml1 | §7.2 |
| `mail.businessMaxPerDay` | Integer（封） | 400 | 1–100000 | ml1 | §7.2 |
| `mail.transactionalReservePerDay` | Integer（封） | 50 | 0–100000，且小於每日上限 | ml1 | §7.2 |
| `mail.publicTriggerPerAddressPerDay` | Integer（封） | 3 | 1–100 | ml2 | §7.7.5 |
| `mail.businessRetentionDays` | Integer（天） | 365 | 30–3650 | ml1 | §7.11 |
| `mail.marketingConsent` | Choice | `optIn` | `optIn`、`optOut` | ml3 | §7.6.3 |
| `mail.campaignMaxRecipients` | Integer（筆） | 2000 | 1–20000 | ml4 | §7.8.3 |
| `mail.ruleMaxRecipients` | Integer（筆） | 200 | 1–1000 | ml5 | §7.9 |

- 「保留額度小於每日上限」是跨兩項的驗證，在政策存檔時檢查（400 `reserveExceedsDaily`）。
- 「行銷信頁尾」是多語文字，不是政策，存在寄信設定（`SystemSetting` 鍵 `mail.marketingFooter`），寄信設定頁編輯；Demo 站唯讀（同寄信設定）。
- 調嚴政策只影響之後的領取；已寄的不追溯。

## 9. 積木包改動與套件格式

### 9.1 套件格式

- **ml2 升一版**（實作時以當時的 `CurrentFormatVersion + 1` 為準；其他平行設計也可能升版，依合併順序重編號）：新增頂層 `mailRules`，每條是 §6.3 的欄位，欄位與模組一律用代號；`recipients[].kind` 收 `field`、`via`、`related`；`category` 收 `transactional`、`marketing`。
- ml2 驗證層暫時拒收 `related`、`marketing`，以及 `createdVia` 的 `public`、`portal`（「尚未開放」；後者隨對外存取 ext1b、ext2 上線才開放），ml3、ml5 各刪一條，**不再升版**。
- 驗證（新的 V 檔）：模組與欄位代號存在且型別正確（Email 欄位、是非同意欄位、下拉語系欄位、使用者或 Email 回覆欄位）；範本佔位符引用的欄位存在；主旨、內文長度；收件人來源 1–5 個；不收任何寫死的地址。
- 匯出一律輸出 `mailRules`；套件升級預覽（pkg1）加「寄信規則」一類項目，逐條新增、修改、刪除，與任務規則同一套比對。
- 大量寄送是執行期資料，不進套件。

### 9.2 內建積木包

| 套件 | 改動 | 段 | 版本 |
|---|---|---|---|
| `sales` | 報價加手動規則「寄報價通知給客戶」（交易通知；條件：狀態＝已核准；收件人 `field customerEmail`，名稱 `customerName`；內文帶報價單號、有效期限、總金額） | ml2 | 升一號 |
| `event-registration` | 報名加自動規則「報名確認信」（交易通知；`onCreate`；收件人 `field email`、名稱 `name`；內文帶活動名稱與日期——經參照取不到值，用 `{f:event}` 顯示活動標題） | ml2 | 升一號 |
| `event-registration` | 活動加自動規則「活動取消通知」（交易通知；`onFieldBecomes status = cancelled`；收件人 `related ev-registration.event`，`where status ≠ cancelled`） | ml5 | 升一號 |
| `contact`（主檔） | 聯絡人加「同意接收行銷信」（是非，出廠空白）、「同意日期」（日期） | ml3 | 升一號 |
| `crm` | 潛在客戶加同上兩欄 | ml3 | 升一號 |
| `event-registration` | 報名加同上兩欄 | ml3 | 併入同段 |

- 不加行銷類規則進積木包：電子報是大量寄送，每家內容不同。
- 規則出廠啟用；客戶沒設寄信設定時信記 `notConfigured`，不影響存檔（§15）。
- 報名確認信用 `{f:event}` 只能顯示活動標題，「活動日期」要等範本支援經參照取欄位；這版不做，手冊例子只寫活動名稱。

## 10. 權限

| 動作 | 需要 | 段 |
|---|---|---|
| 看寄信規則 | 設計器讀取 | ml2 |
| 建立、修改、刪除寄信規則 | 設計器修改；另要看得到範本引用的欄位（§7.4.4） | ml2 |
| 觸發自動寄信 | 記錄寫入權（照既有）；寄不寄依 §7.5 | ml2 |
| 手動寄信 | 記錄讀取＋模組列印匯出；欄位可見性 §7.5 | ml2 |
| 看記錄的寄信紀錄 | 記錄讀取；地址與內文另依 §7.11 | ml2 |
| 業務信全站紀錄、暫停開關、退訂與退信名單 | 系統管理員 | ml1、ml3 |
| 大量寄送 | `SYS00004`＋收件模組讀取與列印匯出 | ml4 |
| 授予 `SYS00004` | 只有系統管理員 | ml4 |
| 退訂頁與端點 | 匿名，持有權杖 | ml3 |

權限不 fail-open：讀不到權限設定、欄位定義壞掉時一律當成看不到，信不寄。後端全部重驗，前端隱藏按鈕只是呈現。

## 11. API

前綴 `api/v3/dynamic/`。

| 方法與路徑 | 用途 | 段 |
|---|---|---|
| `GET system/business-mail?page=&status=&source=&moduleKey=` | 全站紀錄 | ml1 |
| `GET system/business-mail/status` | 最近 24 小時已寄、上限、保留、待寄數、是否暫停、是否 sink | ml1 |
| `GET/POST/DELETE system/mail-addresses` | 退訂與退信名單查詢、手動加入、移除（含原因）；`POST system/mail-addresses/{id}/anonymize` | ml1、ml3 |
| `GET/POST/PUT/DELETE modules/{key}/mail-rules[/{ruleKey}]` | 寄信規則 CRUD；`POST .../{ruleKey}/resume` 恢復暫停 | ml2 |
| `GET records/{id}/mail-rules` | 這筆記錄可用的手動規則 | ml2 |
| `POST records/{id}/mail-rules/{ruleKey}/preview` | 預覽（收件人與狀態、組好的信） | ml2 |
| `POST records/{id}/mail-rules/{ruleKey}/send` | 手動寄出（`Idempotency-Key` 照既有寫入慣例） | ml2 |
| `GET records/{id}/mails` | 記錄的寄信紀錄；`GET records/{id}/mails/{mailId}` 看內文 | ml2 |
| `GET/PUT system/mail-settings` | 加 `marketingFooter`（多語） | ml3 |
| §7.7.3 的四個匿名端點 | 退訂 | ml3 |
| `GET/POST/PUT/DELETE mail/campaigns[/{id}]` | 大量寄送草稿 CRUD | ml4 |
| `POST mail/campaigns/{id}/estimate` | 符合筆數、可寄數與各略過原因、預計天數 | ml4 |
| `POST mail/campaigns/{id}/test` | 寄測試信給自己 | ml4 |
| `POST mail/campaigns/{id}/submit`、`.../cancel` | 送出（立即或預約）、取消 | ml4 |
| `GET mail/campaigns/{id}/messages?page=` | 收件人明細 | ml4 |

MCP 工具這版不加（大量寄送是對外動作，交給 mcp 後續段另評）。

## 12. 錯誤行為與訊息

### 12.1 API 錯誤（訊息走 `IMessageCatalog`，四語）

| 代碼 | HTTP | 情境 | 繁中訊息 |
|---|---|---|---|
| `mailRuleInvalid` | 400 | 規則定義驗證失敗（附欄位路徑） | 寄信規則設定有誤：… |
| `mailFieldsHidden` | 400／403 | 存檔者或送出者看不到範本欄位（附欄位名稱） | 你看不到這些欄位，不能放進寄出的信：總金額 |
| `consentFieldRequired` | 400 | `optIn` 下行銷規則或電子報沒指定同意欄位 | 行銷信需要指定「同意接收行銷信」欄位（系統設定為需要同意） |
| `mailFeatureNotYet` | 400 | ml2 階段收到 `related`、`marketing` | 這個設定尚未開放 |
| `smtpNotConfigured` | 409 | 測試信時寄信設定不完整（沿用） | 寄信設定還沒設定好… |
| `testMailNoEmail` | 409 | 送出者沒有已驗證 Email | 你的帳號還沒有已驗證的 Email，請到「帳號安全」設定 |
| `testMailTooSoon` | 429 | 30 秒內再寄測試信 | 測試信剛寄過，請稍後再試 |
| `campaignTooLarge` | 409 | 筆數超過上限 | 符合 2,350 筆，超過單次上限 2,000 筆；請縮小篩選條件或請系統管理員調整上限 |
| `campaignNotEditable` | 409 | 已送出的批次要改內容 | 已送出的電子報不能修改，可以取消後複製一份 |
| `noSendableRecipients` | 409 | 手動寄信或電子報沒有可寄的收件人 | 沒有可寄的收件人（未同意 3、地址空白 1） |
| `reserveExceedsDaily` | 400 | 政策存檔 | 交易通知保留量要小於每日上限 |

### 12.2 佇列略過與失敗原因（寄送紀錄顯示白話）

`noAddress` 地址空白、`invalidAddress` 地址格式不對、`bounced` 這個地址曾被退信、`optedOut` 收件人已退訂、`noConsent` 收件人沒有同意接收行銷信、`noConsentField` 行銷規則沒有指定同意欄位、`fieldHidden` 觸發者看不到範本用到的欄位、`noActor` 找不到觸發者、`duplicate` 同一批已寄過這個地址、`duplicateRecent` 10 分鐘內已寄過同一封、`publicAddressLimit` 公開表單觸發的信已超過每地址每日上限、`tooManyRecipients` 收件人超過上限、`notConfigured` 寄信設定沒設好、`passwordUnreadable` 寄信密碼需要重填、`noPublicUrl` 沒有站台網址（行銷信組不出退訂連結）、`rejected` 收件伺服器拒收、`cancelled` 已取消（原因另記，例如 `consentWithdrawn` 排入後同意被撤回）。

失敗不讓記錄存檔失敗：寄信是記錄寫入的副作用，任何寄信問題都只記在寄送紀錄與事件，不回滾業務資料（同 fg5 §12.4「不擋流程」）。唯一例外是資料庫本身寫不進去，那時整筆寫入本來就失敗。

## 13. 畫面（四種寬度）

| 畫面 | 390 | 820 | 1366 | 1920 |
|---|---|---|---|---|
| 模組設計「寄信」分頁 | 規則卡片一欄；編輯對話框全螢幕，範本與預覽上下排 | 卡片兩欄；對話框從右側滑出 | 表格；對話框左編輯右預覽 | 同 1366，預覽區加寬 |
| 記錄頁「寄信」選單與預覽 | 選單收進標題列「⋯」；預覽全螢幕，收件人列為卡片 | 預覽對話框 90% 寬 | 預覽對話框，收件人表格在上、信件在下 | 收件人與信件左右並排 |
| 記錄頁「寄信紀錄」 | 卡片（時間、主旨、收件人、狀態徽章） | 卡片兩欄 | 表格 | 表格 |
| 大量寄送清單 `/mail/campaigns` | 卡片 | 卡片兩欄 | 表格（名稱、模組、狀態、預約時間、寄出／預計） | 同 1366 |
| 大量寄送精靈 | 直式步驟；預覽在內容步驟下方 | 橫式步驟；預覽在下方 | 橫式步驟；內容與預覽左右並排 | 同 1366 |
| 寄信設定頁新分頁（業務信、退訂與退信名單） | 卡片、篩選收合 | 卡片兩欄 | 表格、篩選列展開 | 表格 |
| 退訂公開頁 `/x/u` | 單欄置中卡片 | 同左，最大寬 480 | 同左 | 同左 |

- 狀態用文字＋顏色徽章（寄出綠、待寄灰、略過黃、失敗紅、已取消灰），不只靠顏色。
- 主選單：有 `SYS00004` 的人在「工具」區出現「大量寄送」；沒有的人看不到。
- 淺色、深色主題都要驗（站內 CSS 規則：不寫死顏色）。
- 合併前照 AGENTS.md 在本機 Demo 量四種寬度，不得橫向捲動。

## 14. Demo 種子與示範路徑

Demo 站一律 sink（§7.1），不會真的寄出任何信。地址全部 `@example.com`（RFC 2606 保留網域），人名、公司虛構。

### 14.1 種子

- ml1：退訂與退信名單兩筆——`old.mailbox@example.com` 退信（`rcpt 550 5.1.1`）、`no.thanks@example.com` 手動退訂（原因「客戶來電要求」）。
- ml2：內建規則隨積木包開啟；Demo 公司的報價 Q-0003 狀態已核准、`customerEmail` 有值；另一張已核准報價的客戶 Email 空白。報名資料照 tp2 既有種子，Email 補成 `@example.com`。
- ml3：聯絡人 8 位：5 位同意、2 位空白、1 位地址是 `no.thanks@example.com` 且同意；潛在客戶 3 位同意。行銷信頁尾填虛構地址「台北市示範路 1 號」。
- ml4：一份已完成的電子報「十一月產品快訊」（統計：寄出 5、略過 3），一份草稿「十二月新品說明會邀請」（對象：同意的聯絡人）。
- ml5：活動「年終客戶說明會」有 4 筆報名（1 筆已取消）。

### 14.2 示範路徑

| 段 | 路徑 | 怎麼走 | 看到什麼 |
|---|---|---|---|
| ml1 | 成功：看寄送狀況 | `admin` 開寄信設定 → 業務信 | 「這個環境不會真的寄出業務信」、24 小時已寄 0／400 |
| ml1 | 被擋：退信名單 | 同頁 → 退訂與退信名單 | 兩筆，各有原因 |
| ml2 | 成功：手動寄報價通知 | `sales01` 開報價 Q-0003 → 寄信 → 寄報價通知給客戶 → 預覽 → 寄出 | 預覽帶報價單號與金額；寄信紀錄一筆「已寄出（示範，未連外）」；`admin` 在全站紀錄看信 |
| ml2 | 失敗：地址空白 | 開客戶 Email 空白的報價 → 寄信 | 預覽收件人一列「地址空白」，寄出停用 |
| ml2 | 被擋：看不到金額 | 沒有金額權限的示範帳號開 Q-0003 → 寄信 | 預覽說明「你看不到這些欄位，不能放進寄出的信：總金額」 |
| ml2 | 成功：自動確認信 | 新增一筆報名 | 報名的寄信紀錄出現「報名確認信」 |
| ml2 | 停用 | `admin` 在活動報名模組設計停用「報名確認信」→ 再新增報名 | 沒有新的寄信紀錄 |
| ml3 | 成功：退訂 | 全站紀錄看一封行銷測試信 → 點退訂連結 → 確認退訂 | 「已退訂」；名單多一筆來源「連結」 |
| ml3 | 個人化：按錯重訂 | 同頁按「我按錯了，重新訂閱」 | 名單那筆消失 |
| ml4 | 成功：電子報 | `admin` 開大量寄送 → 十二月新品說明會邀請 → 估算 → 寄測試信給自己 → 送出 | 估算「8 筆，5 個可寄（未同意 2、已退訂 1）」；寄完通知與統計 |
| ml4 | 被擋：沒有權限 | `sales01` 看主選單 | 沒有「大量寄送」 |
| ml4 | 失敗：未同意 | 批次明細 | 兩列「收件人沒有同意接收行銷信」 |
| ml5 | 成功：活動取消 | `admin` 把「年終客戶說明會」改成已取消 | 3 筆報名的寄信紀錄各一封「活動取消通知」，已取消的那筆沒有 |

暫停開關、每日上限、退信自動入名單、`noPublicUrl` 在 Demo 不示範（sink 不連外、不看站台網址），以自動測試驗。

## 15. 開關組合下誰負責

| 情況 | 業務信 | 誰處理 |
|---|---|---|
| 不開任何應用程式 | 空系統照常：寄信分頁、寄信設定頁、退訂名單都可用；客戶自建模組加 Email 欄位就能設規則與電子報 | — |
| 寄信設定沒設好 | 照寫佇列，領取時 `notConfigured`；寄送紀錄看得到 | 系統管理員 |
| 沒設站台網址 | 交易通知照寄；行銷信 `noPublicUrl`；寄信設定頁警示 | 部署者 |
| SMTP 連不上、認證失敗 | 重試 5 次後失敗，開 `channel.businessMail` | 系統管理員 |
| 超過每日上限 | 停在待寄，額度空出來續寄 | 系統管理員調上限或等 |
| 暫停開關打開 | 全部停在待寄 | 系統管理員 |
| 應用程式關閉 | 套件帶入的規則不觸發；客戶自建規則照常 | — |
| 收件模組被停用 | 規則不觸發；已排的信照寄（內容已快照） | 設計者 |
| 對外存取段沒上線 | 退訂照常（核心端點）；表單重新同意不存在 | — |
| Demo 站 | sink、寄信設定唯讀、測試信進收件匣 | — |
| 測試或預備環境用正式資料 | 部署設定 `Mail:BusinessDelivery=sink` | 部署者 |

## 16. 手冊與官網影響

**手冊（`docs/manual.md`）：**

- 新章「寄信規則」（放在第 17 章任務規則之後）：觸發、收件人、範本與佔位符、語系、類別、手動寄信、寄信紀錄、為什麼「看不到的欄位不能寄」、10 分鐘重複保護。
- 新章「大量寄送（電子報）」：權限、四步驟、測試信、預約、取消、每日上限與預計天數。
- 第 23 章寄信設定：業務信分頁、暫停、每日上限怎麼設（扣掉帳號信與告警信、常見供應商上限只是參考）、退訂與退信名單、匿名化、行銷信頁尾、`Mail:BusinessDelivery`、SPF／DKIM 要在郵件供應商與 DNS 設定。
- 個資說明（標「本節不是法律意見」）：交易通知與行銷的分別、同意政策兩種模式、退訂立即生效、保留天數。
- 部署文件（`docs/deploy.md`）：`Mail:BusinessDelivery`。

**官網（`site/`）：** 段上線時，能力清單加「寄信給客戶：記錄觸發、手動寄出、電子報與退訂」；上線前不寫或標「規劃中」（使用者 2026-11-21 裁決）。

## 17. 切段

| 段 | 內容 | migration | 套件 | 前置 | 可示範 |
|---|---|---|---|---|---|
| **ml1** 業務信佇列與節流 | `Dynamic_MailMessage`、`Dynamic_MailLane`、`Dynamic_MailAddress`（退信欄位）；寄送迴圈、優先順序、四項節流政策與暫停、保留清理；`AlertMail` 加 HTML 與標頭；`rcpt` 階段與退信；`channel.businessMail`；sink 與 `Mail:BusinessDelivery`；寄信設定頁兩個新分頁 | 是 | 無 | au1、O2（已上線） | 系統管理畫面（§14.2） |
| **ml2** 寄信規則（交易通知） | `Dynamic_MailRule`；`MailRuleStage`；四種觸發；`field`、`via` 收件人；範本、語系、可見性；欄位引用守衛；設計器分頁；記錄頁寄信與寄信紀錄；套件格式升一版；`sales`、`event-registration` 規則 | 是 | 格式＋1；兩包升號 | ml1、pkg1 | 是 |
| **ml3** 行銷信、同意與退訂 | 類別、同意政策、頁尾、退訂權杖與公開頁、One-Click、名單維護與匿名化、`MailConsent.AffirmAsync`；三包加同意欄位 | 是（`Dynamic_MailAddress` 加欄） | 三包升號 | ml2 | 是 |
| **ml4** 大量寄送 | `Dynamic_MailCampaign`、`SYS00004`、精靈、估算、測試信、預約、展開工作、取消、統計通知、主選單 | 是 | 無 | ml3 | 是 |
| **ml5** 關聯記錄收件人 | `related` 來源、`mail.ruleMaxRecipients`、活動取消通知 | 否 | `event-registration` 升號 | ml2（行銷用途另需 ml3） | 是 |
| **ml6** 簡單排版 | Markdown 子集、HTML 版型、淨化、預覽 | 否 | 無 | ml2；電子報用途在 ml4 後 | 是（電子報草稿改成 Markdown） |

- 順序：ml1 → ml2 → ml3 → ml4；ml5、ml6 在 ml2 之後任意時間，建議 ml6 排在 ml4 後面。
- ml2 是最大的一段，實作計畫可再拆 ml2a（後端規則、觸發、可見性、套件格式）與 ml2b（設計器分頁、記錄頁），兩者同日上線或 ml2a 先上線時規則只能從套件與 API 建立。
- 第二版候選，路線位置由主控排；技術前置只有已上線的 au1、O2、pkg1。

## 18. 可驗收案例

**ml1**

- ML-01 寫一封業務信後交易回滾：佇列沒有列，寄送服務沒被喚醒。
- ML-02 同時有 1 封帳號信與 100 封業務信待寄：帳號信在業務信額度用完時照樣立刻寄出（兩個佇列互不影響）。
- ML-03 `mail.businessMaxPerMinute = 5`、待寄 12 封：第一分鐘只寄 5 封，其餘留 `pending`。
- ML-04 `mail.businessMaxPerDay = 10`、保留 3：行銷信寄到第 7 封就停，交易通知還能再寄 3 封。
- ML-05 兩個寄送者並行領取（PostgreSQL）：最近 24 小時寄出數不超過上限。
- ML-06 `mail.businessPaused` 打開：業務信不領取、狀態仍 `pending`；關掉後照寄；帳號信不受影響。
- ML-07 SMTP 回 `rcpt 550 5.1.1`：這封 `failed`（`rejected`）、不重試，地址進退信名單；下一封寄同地址記 `skipped`（`bounced`）。
- ML-08 SMTP 回 `rcpt 550 5.7.1`：這封 `failed`，地址不進名單。
- ML-09 SMTP 回 421：照 1／5／15／60 分鐘重試，第 5 次失敗開 `channel.businessMail`；之後一封成功就結案。
- ML-10 `Demo:LoginEnabled`：不呼叫 `IMailSender`，記 `sent`、`DemoDelivered = true`；`Mail:BusinessDelivery=sink` 在非 Demo 站同樣不連外。
- ML-11 保留 30 天：清掉 31 天前的終態列，不清 `pending`。
- ML-12 政策存檔保留量 ≥ 每日上限：400 `reserveExceedsDaily`。
- ML-13 四種寬度：寄信設定頁兩個新分頁無橫向捲動。

**ml2**

- ML-20 `onCreate` 規則、收件人 `field`：新增記錄後佇列一封，主旨與內文代入欄位值、依信件語系顯示選項標籤。
- ML-21 `onUpdateMatch`：條件從不成立變成立才寄，成立後再改其他欄位不寄。
- ML-22 `onFieldBecomes status = approved`：狀態變成已核准寄一封；10 分鐘內改回再改成已核准，第二次記 `duplicateRecent`。
- ML-23 `via`：報價 → 聯絡人.Email，地址取聯絡人的；聯絡人 Email 空白記 `noAddress`。
- ML-24 兩個來源指到同一個地址：只寄一封。
- ML-25 觸發者沒有金額權限、範本含金額欄位：記 `skipped`（`fieldHidden`）並開設定問題事件；記錄存檔成功。
- ML-26 觸發者把 Email 改成自己的信箱並觸發：若範本有他看不到的欄位，不寄（同 ML-25）。
- ML-27 設計者存檔時範本引用自己看不到的欄位：400 `mailFieldsHidden`。
- ML-28 被規則引用的欄位要停用或刪除：被擋，訊息指出規則名稱。
- ML-29 語系欄位值 `en-US`：用英文範本；值 `fr`（未啟用）：用系統預設語系。
- ML-30 手動規則：條件不成立時記錄頁不列這條；沒有列印匯出權看不到「寄信」選單；API 直接呼叫回 403。
- ML-31 手動預覽：收件人列出狀態；全部不可寄時寄出 409 `noSendableRecipients`。
- ML-32 規則條件壞掉連續失敗：規則自動暫停，記錄照常存檔；恢復後再觸發。
- ML-33 應用程式關閉：套件規則不觸發。
- ML-34 記錄的寄信紀錄：沒有 Email 欄位權限的人看到地址「（無權限）」；看不到金額的人沒有「看內文」。
- ML-35 套件：含 `mailRules` 的新格式匯入、匯出往返一致；寫死地址、`related`、`marketing` 被拒；舊格式照常匯入；升級預覽列出規則差異。
- ML-36 內建 `sales` 的報價通知、`event-registration` 的報名確認信照 §14.2 走得通。
- ML-37 四種寬度：寄信分頁、預覽對話框、寄信紀錄無橫向捲動，淺色深色都看過。

**ml3**

- ML-40 `optIn`、同意欄位空白：記 `noConsent`；為「是」：寄出並帶頁尾、退訂連結、`List-Unsubscribe` 與 `List-Unsubscribe-Post` 標頭。
- ML-41 `optIn` 下存行銷規則沒有同意欄位：400 `consentFieldRequired`。
- ML-42 `optOut`：空白照寄、「否」略過。
- ML-43 退訂後、佇列裡還有給同地址的行銷信：寄送時記 `optedOut`；交易通知照寄。
- ML-43a 行銷信已排入佇列、尚未寄出時，把記錄上的同意欄位改成「否」：寄送當下重讀，不寄、狀態 `cancelled`、寄送紀錄顯示已取消與原因 `consentWithdrawn`；同一封若同意欄位沒改則照常寄出；交易通知不受影響。（U-16）
- ML-44 開退訂頁不會退訂，按確認才退訂；權杖錯回「連結無效或已失效」，不透露地址存在與否。
- ML-45 一鍵退訂 POST：200、名單來源 `oneClick`；重複 POST 冪等。
- ML-46 重新訂閱只能取消 `link`、`oneClick` 的退訂；`manual` 與退信不能用權杖清掉。
- ML-47 匿名端點每 IP 每分鐘超過 30 次：429。
- ML-48 沒設站台網址：行銷信 `noPublicUrl`、交易通知照寄。
- ML-49 匿名化：地址清空、同地址的行銷信仍被擋。
- ML-50 `MailConsent.AffirmAsync` 清掉 `link` 退訂、不清 `manual`。
- ML-51 同一地址出現在聯絡人與潛在客戶：任一處退訂，兩邊的行銷信都不寄。
- ML-52 退訂頁 390 寬單欄，無橫向捲動。
- ML-53 `CreatedVia = public` 的記錄觸發確認信：同一地址 24 小時內第 4 封記 `publicAddressLimit`；政策調 1 → 第 2 封被略過；內部建立的記錄不受這個上限。（ml2，ext1b 上線後）
- ML-54 規則 `CreatedVia = public` 只對公開表單建立的記錄寄、內部建立的不寄；ext1b 未上線時 `public`、`portal` 存檔被擋「尚未開放」。
- ML-55 站台網址只在內網：行銷信標頭是 `mailto:` 版、沒有 `List-Unsubscribe-Post`、頁尾寫回信退訂；退訂信箱沒填用回覆地址；管理員手動加入退訂名單後該地址不再寄。

**ml4**

- ML-60 沒有 `SYS00004`：主選單沒有入口、API 403；權限設定者不能把它授予別人。
- ML-61 估算：符合筆數與各略過原因的數字與實際展開一致。
- ML-62 測試信寄到自己已驗證的 Email；沒有時 409 `testMailNoEmail`；30 秒內再寄 429。
- ML-63 超過 `mail.campaignMaxRecipients`：送出 409；預約後資料增加到超過上限：展開時整批 `failed`，一封都沒寄。
- ML-64 預約時間到才展開；展開時送出者已失去權限：整批 `failed` 並通知。
- ML-65 同一批次重複地址只寄一封（`duplicate`）。
- ML-66 送出者的資料範圍是「本人」：只展開他擁有的記錄。
- ML-67 取消：未寄的列 `cancelled`，已寄的不變。
- ML-68 每日上限 400、批次 1000 封：分三天寄完，期間交易通知不受影響（保留額度）。
- ML-69 完成後統計寫進 `StatsJson`，佇列列被清掉後批次頁統計仍在。
- ML-70 四種寬度：清單與精靈無橫向捲動。

**ml5**

- ML-80 活動改成已取消：寄給每筆狀態不是已取消的報名，各一封。
- ML-81 關聯筆數超過 `mail.ruleMaxRecipients`：一封都不寄、記 `tooManyRecipients`、開設定問題事件。
- ML-82 觸發者讀不到其中 2 筆關聯記錄：那 2 筆略過，其餘照寄。

**ml6**

- ML-90 Markdown 內文寄出 `multipart/alternative`，HTML 與純文字內容一致。
- ML-91 欄位值含 `<script>`、`[x](javascript:…)`：HTML 版照字面跳脫，不產生連結或標籤。
- ML-92 `javascript:` 連結被當成純文字。

## 19. 可寫死清單

**安全與權限檢查：**

- 欄位可見性以觸發者判斷、看不到就整封不寄（§7.5）。
- 存檔者要看得到範本引用的欄位（§7.4.4）。
- 手動寄信與大量寄送要列印匯出權；`SYS00004` 只有系統管理員能授予。
- 退訂頁開頁不退訂、要按確認；權杖無效不透露原因。
- 匿名端點每 IP 每分鐘 30 次。
- 套件不收寫死的地址。
- 寄信設定 Demo 唯讀、Demo 一律 sink。
- 只收白名單標頭；名稱去控制字元；Markdown 連結只收 `http(s)`、`mailto`；值一律跳脫。

**資料完整性守衛：**

- 被寄信規則或未完成的大量寄送引用的欄位不能刪除或停用。
- 退訂名單不依保留天數清除。

**技術限制：**

- 主旨 200 字、範本內文 10000 字、組好的內文 20000 字（超過截斷並加「…」）。
- 收件人來源每條規則 1–5 個。
- 重複觸發保護 10 分鐘。
- 大量寄送展開每批 200 筆、展開工作每分鐘一輪、預約最晚 30 天。
- 寄送迴圈每 30 秒掃一次；重試 1／5／15／60 分、5 次；領取期限 2 分；單封逾時 30 秒（沿用 `AlertLimits`）。
- 測試信同一人 30 秒一封（沿用 `AlertLimits.TestGap`）。
- 退信判定：`rcpt` 階段 550、551、553。
- 退訂權杖 43 字 base62。
- 行銷信頁尾 500 字。
- 寄送紀錄每頁 50 筆。

## 20. 代為決定的事

### 20.1 使用者行為類（每題裁決狀態見「裁決」欄）

| # | 裁決 | 決定（照推薦） | 例子 | 推薦理由 | 選錯的代價 |
|---|---|---|---|---|---|
| U-01 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 寄給外部的信以觸發者權限判斷欄位，看不到就整封不寄，不遮蔽後照寄 | 沒有金額權限的助理把報價改成已核准，「報價通知」含總金額 → 客戶收不到，寄送紀錄寫「觸發者看不到總金額」，設計者收到站內通知 | 遮蔽照寄會讓客戶收到「總金額：（無權限）」；用範本作者的權限，觸發者把 Email 改成自己就能看到不該看的金額 | 若使用者要「照寄」：改成以範本儲存者權限判斷，並禁止沒有欄位權限的人修改收件人 Email 欄位；反之現在的做法讓部分自動信沒寄出，要靠設計者調整權限或規則 |
| U-02 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 手動寄信只能預覽，不能改主旨與內文 | 業務想在報價通知加一句「上次提到的折扣已含在內」→ 不行，要自己另寄 | 內容由範本統一，欄位可見性檢查與寄送紀錄才對得上；開放自由改內文，寄出什麼就無從事前把關 | 使用者常需要附言時，加「附言」欄位（範本放 `{note}`），不影響資料結構以外的部分 |
| U-03 | 主控裁決（2026-12-05 domain-advisor 分流，不另問）；⚠️ 外部事實待查證（行銷信認定與同意的法規做法） | 大量寄送一律算行銷信（帶退訂連結、檢查同意） | 「春節出貨時間調整」寄給全部客戶也會帶退訂連結、跳過未同意的人 | 防止把促銷包裝成通知繞過同意；大量寄送多半是推廣 | 要寄全員的服務公告時，未同意者收不到；可改成大量寄送也能選類別，但濫用風險升高 |
| U-04 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 大量寄送是獨立系統權限 `SYS00004`，只有系統管理員能授予 | 行銷專員要發電子報，請老闆在使用者管理勾「大量寄送」 | 一次寄上千封影響公司寄件信譽與每日額度，和一般模組權限不同等級 | 若改成模組權限，每個有讀取權的人都可能誤發；若授予範圍太窄，管理員要多一步 |
| U-05 | 主控裁決（2026-12-05 domain-advisor 分流，不另問），使用者 2026-12-06 確認：出廠 opt-in 維持，理由為政策選擇（個資法 §20 允許 opt-out，不是法規要求）；外部已查證（2026-12-05，個資法 §20 I、II、III：https://law.moj.gov.tw/LawClass/LawAll.aspx?pcode=I0050021 ）：opt-out 加拒絕機制在蒐集目的內本身可合法，法條沒有要求一律 opt-in；出廠 opt-in 是更嚴的政策選擇、不是法規要求 | 行銷信出廠「需要同意」（opt-in），可改成「未拒絕即可」 | 匯入 300 位展覽名片，沒勾同意的不會收到電子報 | 出廠從嚴是政策選擇、不是法規要求（行銷若是蒐集時告知的目的之一，採 opt-out 加 §20 II、III 的拒絕機制即可合法）；客戶自己放寬 | 出廠 opt-in 讓剛匯入的名單寄不出去，客戶要補同意欄位或改政策；反向（出廠 opt-out）本身不違法（已查證），但出廠偏寬、客戶要自己確認告知與拒絕機制到位；出廠從嚴較穩 |
| U-06 | 主控裁決（2026-12-05 domain-advisor 分流，不另問）；外部已查證（2026-12-05，個資法 §20 II：當事人表示拒絕行銷，應即停止；§20 III：首次行銷須提供拒絕方式並支付費用，退訂連結免費即符合） | 退訂以 Email 地址為單位、跨所有模組，不做多個訂閱主題 | 林小姐從電子報退訂後，即使她同時是潛在客戶、報名者，所有行銷信都不再寄給她 | 個資法要求當事人拒絕行銷後停止利用；小企業通常只有一份電子報 | 有多份電子報的客戶不能讓人只退其中一份；之後加主題要加欄位與退訂頁選項 |
| U-07 | 主控裁決（2026-12-05 domain-advisor 分流，不另問）；⚠️ 外部事實待查證（交易通知與行銷信的區分標準）：查無可靠來源（2026-12-06 查證，台灣無成文區分標準，維持為政策設定） | 交易通知不受退訂影響，只受退信影響 | 林小姐退訂電子報後下單，訂單確認信照寄 | 交易通知是履約需要，不是行銷 | 設計者把促銷設成交易通知時，退訂者仍會收到；靠手冊與稽核 |
| U-08 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 退訂頁可當場「重新訂閱」；管理員移除自己退訂的人要填原因並再確認 | 客戶誤按退訂，當場按「我按錯了」 | 誤按很常見；管理員移除退訂有違反當事人意願的風險，要留紀錄 | 若不提供重新訂閱，誤按的人只能找客服；若管理員可隨意移除，有違反當事人意願的風險 |
| U-09 | 主控裁決（2026-12-05 domain-advisor 分流，不另問）；歸類為「防失控守衛」（§19 技術限制，不是業務政策，不開成政策項） | 同一規則、同一筆、同一地址 10 分鐘內只寄一次 | 業務 5 分鐘內把報價改回草稿再核准，客戶只收到一封 | 防設計錯誤造成連發（失控防護，不是客戶要調的業務政策） | 真的要在 10 分鐘內寄兩次的情境（例：更正後重寄）要手動寄或等 10 分鐘 |
| U-10 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 關聯記錄收件人超過上限時整次不寄 | 活動有 250 位報名、上限 200 → 一封都不寄，設計者收到通知 | 寄一半不知道誰收到，比全部不寄更難補救 | 客戶以為有寄卻沒寄；靠設定問題通知與寄送紀錄提醒 |
| U-11 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 每日上限裡保留一部分給交易通知（出廠 50），電子報用不到 | 電子報寄滿 350 封後當天停，報價通知還能寄 | 電子報不能擋到交易通知 | 電子報多花一天寄完；保留量可設 0 |
| U-12 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 不做開信與點擊追蹤 | 電子報只看寄出、失敗、略過，看不到誰開過 | 個資最小化、少一套告知與保存 | 行銷人員想看開信率時要用外部服務 |
| U-13 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 記錄的寄信紀錄，內文只給看得到範本全部欄位的人 | 倉管看得到報價的寄信紀錄有一封，但不能看內文（含金額） | 內文快照含欄位值，等於另一條讀取路徑 | 主管想看寄了什麼卻沒權限時要找有權限的人 |
| U-14 | 依既有裁決定案（維運與觀測 §17.10.1 O2-U1：不能臨時填地址，避免被當成寄信工具） | 測試信只能寄給自己帳號已驗證的 Email | 不能臨時輸入同事或外部地址 | 避免被當成任意寄信工具（同 O2-U1） | 想給同事審稿要請同事自己寄，或在記錄裡建一筆測試聯絡人 |
| U-15 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 同一批大量寄送中重複地址只寄一次 | 同一人是兩家公司的聯絡人，只收一封 | 收件人體驗；避免被當成垃圾信 | 兩筆記錄的名稱不同時，只用第一筆的名稱代入 |
| U-16 | **使用者裁決（2026-12-06）**；外部已查證（個資法 §20 II「表示拒絕應即停止」，無寬限時限；未經律師確認） | 行銷信在寄送當下重讀同意欄位與退訂名單；已拒絕就取消、並在寄送紀錄記原因（`cancelled`／`consentWithdrawn`）；退訂照舊在寄送當下判斷 | 電子報展開後、寄出前，記錄上同意被改成否：這封不寄，寄送紀錄顯示已取消與原因；按退訂連結：同樣立即不寄 | 記錄上把同意改成否很可能本身就是一種拒絕表示，只把退訂連結當唯一立即停止的路，法律風險較高；寄送當下重讀讓「改欄位」與「退訂」一樣即時 | 代價：每封行銷信寄送前多一次記錄與權限查詢；若改回寫入時讀，客戶改欄位後仍會再寄出已排入的信，法律風險較高 |

### 20.2 技術類（主控直接決定）

| # | 決定 | 理由 |
|---|---|---|
| T-01 | 業務信另開 `Dynamic_MailMessage`，不和帳號信共用 `Dynamic_MailOutbox` | 帳號信不節流（au1-1），共用一個依序領取的佇列會被電子報卡住；保留天數與內文快照需求不同 |
| T-02 | 寫入佇列時組好主旨與內文存快照；頁尾與退訂連結寄送時才加 | 內容要依觸發當下的值與權限；站台網址、頁尾改了不必重排 |
| T-03 | 自動規則用新的寫入階段 `MailRuleStage`（Order 14），觸發判斷沿用 `TaskRuleEvaluator`、暫停沿用規則健康閘門 | 與任務規則同一套語意，設計者不用學第二套；不另做事件效果，避免進整合事件的寫入圖分析 |
| T-04 | 節流用 `Dynamic_MailLane` 單列當列鎖，額度與領取同一交易 | 比照告警通道，PostgreSQL 多連線下不超額 |
| T-05 | 每日上限用最近 24 小時滾動計算 | 供應商多以滾動 24 小時計；日曆日會在午夜集中寄出 |
| T-06 | 只有 `rcpt` 階段 550、551、553 列入退信名單 | 其他 5xx 多是寄件端被擋，列入會誤殺正常地址 |
| T-07 | 退訂權杖每地址一把、明文存資料庫 | 權杖要放進之後每封信，雜湊存不回來；Data Protection 金鑰遺失（不帶金鑰還原備份）會讓簽章式連結全部失效；外洩只影響退訂 |
| T-08 | `AlertMail` 加可空的 `HtmlBody`、白名單 `Headers`、收件人顯示名稱；MailKit 有 HTML 時寄 multipart | 告警與帳號信不傳就不變；只多一個欄位，不另開寄件介面 |
| T-09 | 範本解析抽成共用 `RecordTemplate.Parse(text, allowedNames)`，通知節點與寄信各傳名稱清單 | 單一來源，佔位符語法一致 |
| T-10 | 大量寄送由 `IScheduledJob` 每批 200 筆展開，每批一個交易 | 避免一次寫上千列長時間持全庫寫入鎖（SQLite） |
| T-11 | 匿名退訂端點走核心窄端點＋現有匿名 IP 節流元件，不依賴對外存取段；登記進 `PublicEndpoints`、前綴 `/api/v3/public/`、頁面 `/x/u`，不進 `SessionMiddleware.IsAnonymous` | 權杖即授權；兩段可獨立上線，路徑與對外存取設計 §6.1 一致 |
| T-12 | 部署設定 `Mail:BusinessDelivery`（`smtp`／`sink`），Demo 一律 sink | 預備環境拿正式資料時不會寄給真客戶 |
| T-13 | 套件格式只在 ml2 升一版，`related`、`marketing` 先以「尚未開放」拒收，ml3、ml5 刪除暫時錯誤 | 避免三次升版；有 fg5 前「通知節點尚未開放」的前例 |
| T-14 | 地址正規化＝去前後空白＋整串轉小寫，在 C# 比對；名單另存 SHA-256 | 同 au1 不在 SQL 比大小寫；雜湊讓匿名化後仍能擋 |
| T-15 | Markdown 只支援固定子集，自寫轉換器輸出固定版型，不引入完整 Markdown 套件 | 範圍小、好淨化；完整套件的 HTML 直通功能反而要關掉 |
| T-16 | 寄信失敗永遠不回滾業務寫入 | 寄信是副作用，同 fg5 §12.4 |

## 21. purpose-check 結果

| 項目 | 結果 | 理由 |
|---|---|---|
| 1 機制還是政策 | 通過 | 寄送上限、每分鐘速率、交易保留量、暫停、保留天數、同意模式、批次上限、關聯上限都是政策（§8）；觸發、收件人、範本、類別是設計者的定義；寫死的只有安全、完整性、技術限制（§19） |
| 2 寫死掃描 | 不適用 | 設計階段；實作審查時跑 |
| 3 單一來源 | 通過 | 上限只登記在 `PolicyCatalog`，前端估算與提示從 API 取；範本語法抽成共用解析器（T-09） |
| 4 兩個應用程式 | 通過 | 寄信規則：銷售（報價通知）、活動報名（確認信、取消通知）；大量寄送：聯絡人（主檔）、潛在客戶（CRM）；之後客服工單、合約到期通知同樣可用 |
| 5 空系統 | 通過 | 寄信分頁、寄信設定、退訂名單、大量寄送都不依賴任何應用程式；客戶自建有 Email 欄位的模組就能用（§15） |
| 6 套件只用定義組成 | 通過 | 內建規則以 `mailRules` 定義放在積木包；程式沒有任何模組代號或應用程式特例 |
| 7 ERP 對照 | 通過 | §3；沒有新主檔，收件人取既有主檔與單據，同意欄位加在擁有 Email 的記錄上 |
| 8 fail closed、後端驗證、無執行期 DDL | 通過 | 看不到欄位就不寄、權限讀不到當成沒有（§7.5、§10）；全部後端重驗；只有 migration 建表 |
| 9 不限產業 | 通過 | 服務業（預約確認、活動通知）、貿易商（報價通知、電子報）、批量工廠（出貨通知、客戶公告）都用同一套；取捨理由沒有假設產業 |

## 22. 需同步修改的既有文件

**同步狀態（2026-12-05）：** `docs/roadmap.md`（切段、前置）與 `docs/feature.md`（項目、段號、阻擋）已同步；`docs/manual.md`、`site/` 只寫已上線的事，隨各段上線時同步，本次不改。另已同步：權限軸設計補編號註記、對外存取設計 §10.2 的三項要求已由 §7.7.5 承接、退訂路徑統一為 `/api/v3/public/` 與 `/x/u`（登記 `PublicEndpoints`）。另已把 U-16 定為使用者裁決（2026-12-06：寄送當下重讀同意欄位，已拒絕就取消並記原因；§7.6、ML-43a）。下列各列已逐項同步：feature.md、roadmap ml1–ml6 已核對有；帳號安全 §1 第 1 點與 §5.5 已改為業務信另開佇列；維運設計 §17.2.6 已加業務信用途與 `channel.businessMail` 事件；簽核流程圖 §12.2 已註記共用 `RecordTemplate.Parse`；藍圖 §3.3、§5 已連到本設計；權限軸 §6.1 已有 `SYS00004`（核對）。`docs/manual.md` §16 隨 ml 各段上線時同步；`docs/deploy.md` 的 `Mail:BusinessDelivery` 描述尚未實作的行為，隨 ml1 上線時同步，本次不改。

| 文件 | 要改的地方 |
|---|---|
| `docs/feature.md` | 「記錄觸發寄信與大量寄送」「電子報、問卷、活動對外報名」兩列改成 📋 並連到本設計，寫段號 ml1–ml6；電子報部分由本設計涵蓋、問卷與對外報名由對外存取段 |
| `docs/roadmap.md` | 新增 ml1–ml6 段列（第二版候選），連本設計 |
| [帳號安全](2026-11-21-account-security-design.md) §1 第 1 點、§5.5 | 「之後簽核、任務的 Email 通知也寄這個佇列」「之後的業務信加種類，不改表」改為：業務信另開佇列（本設計 T-01）；內部 Email 通知寄哪個佇列待該段設計 |
| [維運與觀測](2026-11-11-ops-observability-design.md) §17.2.6 | 共用寄信設定的用途加「業務信（ml1）」；`channel.businessMail` 列進事件代碼 |
| [簽核流程圖](2026-11-13-approval-flowgraph-design.md) §12.2 | 範本解析改用共用 `RecordTemplate.Parse`（行為不變） |
| [ERP 模組藍圖](2026-11-23-erp-module-blueprint-design.md) §3.3、§5「核心目前沒有的」 | 「記錄觸發寄信與大量寄送」連到本設計 |
| [權限軸](2026-11-19-permission-axes-design.md) §6.1 | 系統權限代碼加 `SYS00004` 大量寄送（只有系統管理員授予） |
| `docs/manual.md` | §16（上線時寫） |
| `docs/deploy.md` | `Mail:BusinessDelivery` |

## 23. 與其他段的相依

- **前置（已上線）**：au1（寄件元件、Demo 收件匣、帳號已驗證 Email 給測試信用、站台網址與名稱）、O2（寄信設定、事件、規則暫停、`ops.upkeep`）、pkg1（升級預覽要加寄信規則一類）。
- **對外存取段（`external-access-design`）**：無硬相依。退訂是核心窄端點；路徑前綴已統一（§7.7.4）；承接對外存取的三項要求（§7.7.5）；對外表單的「同意接收行銷信」送出時呼叫 `MailConsent.AffirmAsync`（ml3 提供，§7.7.4）；公開頁外框若對外存取先做，退訂頁可改用。
- **s2g4 C-10 排程觸發**：上線後寄信規則可加 `schedule` 觸發（合約到期、生日祝福），不改資料結構。
- **ct1 週期開票**：自動寄出發票（erp.md D 區第 19 項「自動寄出發票等 au1」）可用寄信規則的 `onCreate`，附 PDF 要等列印產 PDF。
- **其他平行設計的套件格式升版**：ml2 的格式號以合併當時 `CurrentFormatVersion + 1` 為準。
- **內部 Email 通知（簽核、任務）第二版候選**：要依收件人權限遮蔽，規則與本設計不同；可共用業務佇列與節流，佇列歸屬待該段定。
