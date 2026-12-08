# px1 設計：兩個平台小項——高風險動作改在 Formwright 畫面確認、開啟積木包時看清略過群組的影響並連到設計器

> 起草 2026-12-05（主控派工，使用者不在場）｜新段 px1（段號本文件定）｜前置：[MCP server](2026-11-11-mcp-server-design.md)（下稱「MCP 設計」）§6.3、§6.3.1、§6.4、§7.4、§14、§15、§18 第 3 條；[mcp3 設計器工具](2026-12-05-mcp3-designer-tools-design.md)（下稱「mcp3」）§7.7、§12；[mcp4 OAuth](2026-12-05-mcp4-oauth-design.md)（下稱「mcp4」）§7、§10；[簽核流程](2026-11-10-approval-workflow-design.md)（下稱「簽核設計」）§14.4、§20.4 第 46 條；[階段 5](2026-12-05-stage5-views-wrapup-design.md) §9（v4 積木包詳細頁）；[2026-11-20 設計題裁決](2026-11-20-design-rulings/README.md)（下稱「11-20 裁決」）。
> 現況以 main `b80efdd2` 的程式為準。本文件只寫設計，不改程式。
> 標記：「使用者裁決」有出處；「主控裁決」是 domain-advisor 分流判為不必問使用者、由主控定案（2026-12-05）；「待使用者裁決」是尚未問使用者、設計照推薦先寫但不當定案；「⚠️ 外部事實待查證」是理由用到外部法規或他牌做法、尚未對官方來源查證，不當定論（§14.1 每題一行「裁決」）；「主控技術決定」可推翻（§14.2）。外部規格標「已查證（2026-12-05）」的是本輪讀過官方原文；標 ⚠️ 的是官方文件沒寫或只看過第三方說法，不當設計依據，列進實機驗收。驗收編號 AC-xx（§12）。

## 1. 目的與範圍

功能清單有兩個 💡 項目，都是已上線段留下的尾巴，各自很小，合成一段：

1. **高風險「人親手按」確認**（功能清單「核心平台：AI 接入」最後一項）。mcp2b 已經做了一半：client 支援 form elicitation 時跳對話框讓人按，不支援時退回確認碼（MCP 設計 §6.3.1）。剩下的缺口有三個：
   - 沒有對話框的 client（ChatGPT 官方文件沒提到 elicitation；沒提不等於不支援，§5）只能拿確認碼，AI 可以自己帶回去（MCP 設計 §6.3 ⚠️ 段）。管理員只能二選一：放行確認碼，或乾脆拒絕高風險工具。
   - form 對話框能被 client 自動回答：Claude Code 官方文件明寫可以用 `Elicitation` hook 自動回應、不跳對話框（§5）。對話框證明的是「client 回答了」，不一定是人。
   - 對話框最多 3,000 字，放不下的預演只能回錯誤叫人「改在畫面上操作」（MCP 設計 §7.4 R6）。
   
   本段補上第三條路：**在 Formwright 自己的畫面上按確認**。client 支援 URL elicitation 時用標準協定把人帶到確認頁；不支援時，AI 拿到一個「等人確認」的結果，人從通知鈴或 AI 給的連結進確認頁。按確認要用瀏覽器登入的同一個帳號，AI 拿不到也偽造不了。
2. **開啟積木包時略過群組並連到設計器**（功能清單「積木包邊界重劃」a5 之後一項，簽核設計 §20.4 第 46 條 U6）。「略過」選項其實已經有了：#168（2026-12-01，`8d2e22dd`）讓開啟對話框每個群組都能選對應、建立或略過，改了就重新預覽。剩下的缺口是：
   - 略過一個被簽核流程用到的群組時，對話框只在一堆警告文字裡多幾行，看不出是哪個群組造成的。
   - 開啟成功後對話框直接關掉，被頂替的關卡沒有連結可以點過去調整；API 已經回結構化的 `approvalSubstitutions`，前端沒用（`frontend/src/services/api/dynamic-api.ts:219、259` 有型別，`.vue` 沒有任何地方讀）。
   
   本段把頂替清單在對話框裡依群組列出，開啟成功後顯示每一筆的「到設計器調整」連結，設計器直接選到那個節點。

**這版不做：**

| 項目 | 理由 |
|---|---|
| 確認頁直接執行動作 | 執行仍由 AI 重送觸發，走既有的寫入路徑與稽核（§6.1）；頁面只記「人同意了」。避免多一條繞過冪等、迴圈偵測的執行路徑 |
| 一般寫入工具也要人確認 | 一般寫入不在高風險清單；要人確認的工具由管理員加進 `mcp.highRiskTools`（MCP 設計 §6.4），本段的確認方式自動套用 |
| 維運服務帳號走畫面確認 | 服務帳號不能登入（MCP 設計 §5.6），維運中心是確定性的執行者，照維運設計 C4 走確認碼 |
| 確認頁要求重新輸入密碼 | 主控裁決 U-03 |
| 「待確認的 AI 操作」清單頁 | 通知鈴與 AI 給的連結就夠；確認碼最長 30 分鐘就過期，清單很快就空 |
| 開啟對話框改成多步驟精靈 | 主控裁決 U-07：原對話框加一區就夠 |
| 更新積木包頁（`AppUpgradePage`）的頂替清單 | 更新只套新模組的權限，流程走「列出、不自動套用」（pkg1）；有需要再開票 |
| 開啟後重新對應群組時自動修補流程 | 屬階段 5 v4「調整群組對應」，見 §16 第 6 條 |

## 2. ERP 對照

- **高風險確認**：ERP 的核決一律在 ERP 自己的畫面上做（簽核收件匣、待辦清單），外部整合（API、RPA、AI agent）送進來的動作會停在「待核准」，由有權限的人在系統裡按。本段把 AI 的高風險動作做成同一個模式：AI 提出、人在 Formwright 畫面核准、AI 才能執行。這和 Formwright 自己的簽核中心是同一個思路，但不共用簽核引擎：簽核是單據的業務流程（多關、多人），這裡是一個人對自己發起的 AI 動作做一次確認，綁權杖與參數，五到三十分鐘就過期。
- **積木包開啟**：ERP 安裝模組時，權限群組與核決流程通常是安裝後由管理員另外設定；Formwright 開啟時就讓管理員把套件群組對應到公司現有群組。略過某個群組等於「這部分先不設定」，本段讓管理員看到這個選擇對核決流程的影響，開啟後一鍵到流程設計器補上，對應 ERP「安裝完成 → 待設定項目清單」的做法。
- 本段不新增主檔或單據，不涉及 ERP 資料模型。

## 3. 現況盤點（main `b80efdd2`）

| 位置 | 現況 | 本段要動的地方 |
|---|---|---|
| `backend/src/DynamicModules.WebAPI/Mcp/McpSdkAdapter.cs:53` | 選路：`IsMrtrSupported` 且 `ClientCapabilities.Elicitation.Form` 不是 null 才走 form；丟 `InputRequiredException`，`requestState` 是 `fwe1.<碼>` | 多看 `Elicitation.Url`；URL 路線丟 `ElicitRequestParams { Mode = "url", Url, ElicitationId }` |
| `backend/src/DynamicModules.Application/Dynamic/McpService/Tools/McpToolInvoker.cs:160-330` | 高風險三種呼叫（預演、確認碼送回、elicitation 重送）；`RejectWithoutElicitation` 回 `elicitation_required`；`PreviewAsync` 依 `ElicitationAvailable` 決定碼的方式；`ElicitationPreview` 3,000 字與 200 字限制 | 選路改成四種方式（§6.1）；畫面路線的預演與重送；pending 回應 |
| `backend/src/DynamicModules.Domain/Entities/Dynamic/McpConfirmation.cs` | 確認列：碼雜湊、權杖、使用者、工具、參數雜湊、目標版本、`PreviewSummary`（截到 2,000 字）、`Method`（`Code`／`Elicitation`）、`DeclinedUtc` | 加 `Screen` 方式與三欄（§6.2） |
| `backend/src/DynamicModules.Application/Dynamic/McpService/Confirmations/IMcpConfirmedRequest.cs:77` | `McpElicitationState`：`fwe1.` 前綴 | 加 `fws1.`（畫面路線） |
| `McpWriteAuditBehavior`、`McpConfirmationValidator` | 交易內驗碼：存在、未用、未過期、權杖、參數雜湊、目標版本；方式要和送回方式相同 | 畫面方式另驗「已核准、核准人是本人」 |
| `backend/src/DynamicModules.Domain/Policies/PolicyCatalog.cs:485` | `mcp.highRiskWithoutElicitation`：`code`（出廠）、`reject` | 加 `screen`、`screenAlways` 兩個選項（§6.6） |
| `backend/src/DynamicModules.WebAPI/Security/SitePublicUrl.cs` | 站台網址 `App:PublicUrl`（舊鍵 `Ops:PublicUrl`），只認絕對 http(s) | 確認頁的完整網址從它組 |
| `backend/src/DynamicModules.Domain/Entities/Dynamic/Notification.cs` | 通知種類常數（任務、簽核、維運、整合） | 加 `mcpConfirmRequested` |
| `frontend/src/pages/account/AiTokensPage.vue`、路由 `account/ai-tokens` | 個人 AI 存取權杖頁 | 確認頁是新路由 `account/ai-confirm/:handle` |
| `backend/src/DynamicModules.Application/Dynamic/AppService/AppApprovalFlowCodec.cs:185` | `Substitutions()`：每個（流程、節點、群組、種類）一筆，`Stage` 是節點代號，備援群組被略過時 `Stage` 為 null | `Substitution` 加 `ModuleKey` |
| `backend/src/DynamicModules.Application/Dynamic/AppService/AppOpenPlanner.cs:155-156` | 頂替同時寫進結構化清單與 `warnings` 字串 | 不再寫進 `warnings`（§8.3） |
| `backend/src/DynamicModules.Application/Dynamic/AppService/Commands/OpenApp.cs:202` | 開啟成功回 `AppResponse`，帶 `ApprovalSubstitutions` | 照舊 |
| `frontend/src/pages/system/AppsPage.vue:64-150、213-255` | 開啟對話框：每個群組一個下拉（對應／建立／略過，#168），改了重新預覽；警告逐行列出；開啟成功關對話框、只跳「已開啟」 | 頂替區塊、開啟後結果與連結（§8） |
| `frontend/src/pages/system/dynamic-modules/FlowDesignerPage.vue:44、73` | 讀 `query.target`；網址的模組和流程實際所屬模組不同時自動換網址 | 讀 `query.node`，選到該節點 |
| `frontend/src/presentation/dynamic/approval-designer/ApproverSourceEditor.vue:129` | a5d：節點的簽核人來源有「開啟時略過的群組」時顯示提示與「移除」 | 不動，連過去就看得到 |
| `ModelContextProtocol.Core` 2.4.0（本機 NuGet 的 XML 文件） | 有 `ElicitationCapability.Url`、`ElicitRequestParams.Mode／Url／ElicitationId`、`ElicitationCompleteNotificationParams` | URL 模式 SDK 已支援，不必升版（已查證，2026-12-05） |

## 4. 已定決定（本設計照用，不再問）

| 出處 | 決定 | 本設計怎麼用 |
|---|---|---|
| 使用者 2026-11-11（MCP 設計 §3 第 3 條） | 高風險先預演、要確認才執行；清單可調 | 確認方式只多一種，預演與綁定不變 |
| 使用者 2026-11-12 C7（MCP 設計 §6.4） | 地板工具移不出高風險清單 | 地板工具同樣適用新確認方式（mcp3d 的刪欄位、刪模組） |
| 使用者 2026-11-26（MCP 設計 §6.3.1、§18 第 3 條） | client 支援就走 elicitation，不支援退回確認碼；**產品畫面確認不做** | 本段把「產品畫面確認」做成**政策選項**，出廠行為不變。使用者 2026-12-06 裁決 U-01：推翻 11-26 的「產品畫面確認不做」，做成政策選項、出廠仍退回確認碼 |
| 使用者 2026-11-27（MCP 設計 §6.3.1） | 不支援時的處理出廠維持「退回確認碼」 | 出廠值不變 |
| 維運設計 C4（使用者 2026-11-12） | L2 由維運中心 runbook 執行 | 服務帳號一律走確認碼 |
| 11-20 裁決 platform.md 權限軸-3（A） | 開啟套件時的群組對應歸「授權」（權限設定權） | 開啟對話框的權限不變 |
| 簽核設計 §14.4、§20.4 第 46 條 U5 | 略過的群組在流程裡記成「對不上的單位」，執行時由備援頂替；備援群組被略過時整份改用政策預設 | 頂替清單照這套規則算，本段只改呈現 |
| 使用者 2026-11-29（記憶「還沒有客戶」） | 內建積木包可直接改寫重構、不做搬遷 | 政策選項加值不做舊值搬遷 |

## 5. 外部查證：elicitation 規格與各 client 支援度

> 2026-12-05 外部查證結果：Claude Code `Elicitation` hook 可無對話框自動回應（https://code.claude.com/docs/en/mcp 、https://code.claude.com/docs/en/hooks ）成立；ChatGPT 官方 developer mode 頁沒提 elicitation（https://developers.openai.com/api/docs/guides/developer-mode ），但「沒提」不能推成「不支援」，題目文字不得寫成 ChatGPT 不支援。使用者裁決 U-01（2026-12-06）的依據就是這幾條。

**規格**（已查證，2026-12-05，modelcontextprotocol.io 2026-07-28 版 elicitation 頁）：

- 兩種模式：form（client 內的表單，資料經過 client）與 url（把使用者帶到外部網址，資料不經過 client）。client 在每個請求的 `_meta.io.modelcontextprotocol/clientCapabilities` 宣告 `elicitation: { form: {}, url: {} }`；空物件等於只支援 form。伺服器 MUST NOT 送 client 沒宣告的模式。
- URL 模式的回應 `accept` 只代表「使用者同意打開網址」，不代表互動完成；client 重送原請求時，伺服器依 `requestState` 判斷外部互動完成沒有，完成就回結果，沒完成可以再回一次 `InputRequiredResult`，也可以等。
- 伺服器 MUST 把 elicitation 綁到 client 與使用者身分；URL MUST NOT 帶使用者的敏感資訊、MUST NOT 是預先認證的網址；伺服器 MUST 確認打開網址的人就是發起 elicitation 的那個使用者（防釣魚：攻擊者把網址轉給別人按）。非開發環境 SHOULD 用 https。
- 規格說 URL 模式不是拿來授權 client 連 MCP 伺服器的（那是 MCP authorization），而是伺服器需要使用者在外部完成敏感互動時用。本段的用途是「使用者在伺服器自己的網頁核准一個動作」：身分已由權杖確定，確認頁另外以瀏覽器登入驗同一人，不拿它來認證身分，符合規格的用途。
- URL 模式從 2025-11-25 版才加入，規格註明「設計與實作在未來版本可能變動」。

**各 client**：

| client | form | url | 出處與備註 |
|---|---|---|---|
| Claude Code（互動式終端） | 支援 | 支援：問要不要用瀏覽器打開；URL 經命令列傳給系統開啟，跳脫後約 8,000 字為上限 | 已查證（2026-12-05，code.claude.com/docs/en/mcp「Respond to MCP elicitation requests」）。用 2026-07-28 協定的連線、或使用者設定檔裡的 http 伺服器（v2.1.287 起）宣告 `{form, url}`；經 claude.ai connectors 的連線只宣告 `{}`（只有 form）。v2 runtime 在 v2.1.232 起（有抓 feature flag 時）預設啟用 |
| Claude Code `Elicitation` hook | 可以自動回應、不跳對話框 | 同左 | 已查證（同頁）。form 對話框因此不等於人按 |
| Claude Code `-p`、Agent SDK、VS Code | 不能回答，會請伺服器取消 | — | 已查證（同頁，MCP tasks 的說明）⚠️ 一般 `tools/call` 的 `input_required` 行為未寫明 |
| Claude 網頁版、桌面版（claude.ai 連接器） | ⚠️ 官方文件只寫 MCP tasks 在雲端 session 與新 chat 可以回答表單；一般 `tools/call` 未寫明 | ⚠️ 未寫明；Claude Code 雲端 session 的卡片有「Open link」「I'm done, continue」 | 已查證「文件沒寫」（claude.com/docs/connectors/building、code.claude.com/docs/en/mcp）。mcp4 上線後實測 |
| ChatGPT（developer mode） | ⚠️ 官方文件沒提 elicitation | ⚠️ 同左 | 已查證「文件沒寫」（developers.openai.com 的 developer mode 與 MCP 頁）；文件寫「寫入動作預設要手動確認」。以「不支援」設計，mcp4 實機時再測 |
| Codex CLI | ⚠️ 第三方文章說支援 form | ⚠️ | 沒找到 OpenAI 官方文件；px1a 實測 |

結論：

- 畫面確認對「不支援對話框」的 client 是唯一不靠 AI 自律的關卡。對「支援 form 對話框」的 client，它是更強的選項：hook 自動回答不了，也沒有 3,000 字限制。
- URL 路線目前只確定 Claude Code 互動式終端可用。其他 client 走「連結路線」（§6.4），不依賴任何 client 能力。

## 6. 設計 A：高風險動作在 Formwright 畫面確認（px1b）

### 6.1 選路

每次高風險預演時，依政策（§6.6）與 client 能力選一種確認方式：

| 政策 `mcp.highRiskWithoutElicitation` | client 支援 form | client 只支援 url | 都不支援 |
|---|---|---|---|
| `code`「退回確認碼」（出廠，現行） | form 對話框 | 確認碼 | 確認碼 |
| `reject`「拒絕高風險工具」（現行） | form 對話框 | 拒絕（`elicitation_required`） | 拒絕 |
| `screen`「改到 Formwright 畫面確認」（新） | form 對話框 | 畫面確認（URL 路線） | 畫面確認（連結路線） |
| `screenAlways`「一律到 Formwright 畫面確認」（新） | 畫面確認（client 宣告 url 時走 URL 路線，否則連結路線） | 畫面確認（URL 路線） | 畫面確認（連結路線） |

- 「支援」的判斷沿用 mcp2b：`IsMrtrSupported` 為真，且宣告了對應模式（`Elicitation.Form`／`Elicitation.Url`）。
- URL 路線另需要站台網址（`App:PublicUrl`）有設；沒設時改走連結路線（主控技術決定 T-05）。
- form 對話框放不下預演（3,000 字、非說明文字超過 200 字，MCP 設計 §7.4 R6、N3）：原本回 `invalid` 叫人改在畫面操作；改成**只在政策是 `screen`、`screenAlways` 時改走畫面確認**（主控裁決 U-04）。`code`（出廠）與 `reject` 時照舊回 `invalid`，出廠「退回確認碼」行為完全不變。
- 維運服務帳號的權杖（mcpO1 之後）一律走確認碼，不看這個政策（主控技術決定 T-07）。
- 選路結果記在確認列的 `Method`，和現在一樣，發出方式與送回方式必須相同（MCP 設計 §6.3.1 第 4 點延伸到第三種方式）。

**畫面確認只核准、不執行**（主控裁決 U-05）：人在確認頁按「確認執行」，伺服器只在確認列記下核准時間與核准人；真正執行要等 AI 重送原請求，照現行路徑在 `McpWriteAuditBehavior` 的交易內驗碼、重跑預演比對目標版本、標記已用、執行。這樣冪等、寫入迴圈偵測、稽核、交易邊界全部沿用，畫面不會多出一條執行路徑。

### 6.2 資料模型（migration `McpScreenConfirmation`，SQLite 與 PostgreSQL 各一支）

`Dynamic_McpConfirmation` 加欄：

| 欄 | 型別 | 說明 |
|---|---|---|
| `Method` | 既有 enum 加 `Screen` | 畫面確認 |
| `ScreenHandle` | string(32)，可空，唯一索引 | 確認頁網址用的隨機編號，16 bytes base62；只在 `Screen` 方式有值。它不是憑證：拿到它也要以同一個帳號登入才看得到、按得了（§6.7） |
| `DisplayJson` | text，可空 | 確認頁要顯示的完整內容（目標、全部參數、預演摘要、注意事項），上限 64 KB（技術限制）；只在 `Screen` 方式有值。現有 `PreviewSummary` 截在 2,000 字，不夠給人看完整內容 |
| `ApprovedUtc` | datetime，可空 | 人在確認頁按「確認執行」的時間 |

- 拒絕沿用既有的 `DeclinedUtc` 與 `VoidedUtc`（同時設，清理時不寫「逾時未確認」）。
- 核准人就是確認列的 `UserId`：確認頁只允許同一個使用者核准（§6.7），不另存欄位。
- 清理沿用：過期、已用、作廢的列結束 1 天後由 `ops.upkeep` 刪除（MCP 設計 §13.3）。
- 舊列 `Method` 為 `Code` 或 `Elicitation`，新欄全為 null，不必搬資料。

### 6.3 URL 路線（client 宣告 url）

1. **第一次呼叫**：照現行預演，建確認列（`Method = Screen`、產生 `ScreenHandle`、寫 `DisplayJson`），發一則站內通知（§6.5），然後丟 `InputRequiredException`：
   - `mode: "url"`，`url` 是 `{站台網址}/account/ai-confirm/{ScreenHandle}`，`elicitationId` 用 `ScreenHandle`。
   - `message`：「Formwright 要你在瀏覽器確認這個動作：{工具顯示名稱}（{目標}）。確認後回到這裡繼續。」依呼叫語系，不含預演內容（內容在頁面上看）。
   - `requestState`：`fws1.<確認碼>`；確認碼不回給 AI。
2. **client 重送**（帶 `requestState` 與回答）：
   - 回答是 `decline` 或 `cancel`（人不願打開網址）：確認碼作廢，回 `confirmation_declined`，稽核記「使用者拒絕」。
   - 回答是 `accept`：看確認列。
     - 已核准 → 照 §6.1 的執行路徑驗碼並執行。
     - 在確認頁按了拒絕 → `confirmation_declined`。
     - 還沒按 → 伺服器最多等 60 秒、每秒查一次（主控技術決定 T-03）；等到核准或拒絕就照上面處理；60 秒內沒結果，再丟一次同樣的 URL elicitation（同一個 `requestState` 與網址，`message` 改成「還沒在 Formwright 按確認。按好後選繼續；不做了就拒絕」）。
     - 確認列已過期或作廢 → `confirmation_invalid`，要重新預演。
3. 重送時再丟 elicitation 不另建確認列、不再發通知。

⚠️ Claude Code 終端在使用者同意打開網址後，是立刻重送還是等使用者回來再送，官方文件沒寫；兩種都能用（立刻重送就由伺服器等 60 秒），px1a 實測後寫回本節。

### 6.4 連結路線（client 不支援 url，或站台網址沒設）

1. **第一次呼叫**：建確認列（同 §6.3 第 1 點）、發站內通知，回**非錯誤**結果：

   ```json
   {
     "meta": { "confirmation": { "code": "fwc_…", "via": "screen", "expiresAt": "…", "confirmUrl": "https://…/account/ai-confirm/…" } },
     "data": { "preview": { … }, "notice": "…" },
     "instruction": "這個動作要使用者在 Formwright 畫面上按確認。請把預演內容和確認網址告訴使用者（Formwright 右上角的通知鈴也有一則「AI 要求確認」）。使用者說確認好之後，以相同參數加上 confirmationCode 再呼叫一次；在那之前呼叫會回 confirmation_pending。"
   }
   ```

   站台網址沒設時不帶 `confirmUrl`，說明改成只提通知鈴。
2. **AI 帶 `confirmationCode` 送回**：
   - 已核准 → 照 §6.1 執行。
   - 還沒按 → 回 `isError`，代碼 `confirmation_pending`，訊息「使用者還沒在 Formwright 按確認；請等使用者告訴你確認好了再試」。碼不作廢、不算一次失敗。
   - 在確認頁按了拒絕 → `confirmation_declined`。
   - 其他不符 → `confirmation_invalid`（不說原因，同現行）。
3. 這條路線確認碼會經過 AI，但碼本身不夠用：沒有人在畫面上按，碼永遠只會回 `confirmation_pending`。

### 6.5 站內通知

- 畫面確認的預演建立時，通知確認列的使用者本人（不是管理員），種類 `mcpConfirmRequested`，標題「AI 要求確認：{工具顯示名稱}（{目標}）」，連結到確認頁。
- 通知不受 A6 等任務通知政策影響（這是安全提示，不是業務通知），不寄信（主控裁決 U-06）。
- 核准、拒絕、過期後，點通知打開的確認頁顯示目前狀態（§6.8），不另外撤通知。
- MCP 的 `list_notifications` 工具不列這一種：AI 看得到「有人要確認」沒意義，也避免它拿通知內容去催人（主控技術決定 T-11）。

### 6.6 政策

沿用 `mcp.highRiskWithoutElicitation`，加兩個選項（主控技術決定 T-01，鍵名不改）：

| 選項 | 畫面標籤 | 說明 |
|---|---|---|
| `code`（出廠） | 退回確認碼 | 現行；使用者 2026-11-27 裁決維持出廠 |
| `reject` | 拒絕高風險工具 | 現行 |
| `screen` | 改到 Formwright 畫面確認 | 不支援對話框的 AI 工具，改由使用者在 Formwright 畫面按確認 |
| `screenAlways` | 一律到 Formwright 畫面確認 | 連支援對話框的 AI 工具也改到畫面確認（對話框可能被 AI 工具的自動回答設定代答） |

- 政策頁標籤從「用戶端不支援對話框確認時」改成「高風險動作的確認方式」；四語。
- 範圍只限全系統（同現行）。政策壞值或讀不到：照 mcp2b R2，寫入類工具一律 `forbidden`。
- 有效時間沿用 `mcp.confirmTtlSeconds`（出廠 300 秒，範圍 60–1800）：畫面確認要切換視窗，管理員選畫面確認時手冊建議改長一點（例 600 秒），不另設一項（單一來源）。

### 6.7 權限與身分

確認頁的三支 API（cookie 登入，`api/v3/dynamic/me/mcp/confirmations/{handle}`）：

| 端點 | 作用 |
|---|---|
| `GET` | 讀確認內容與狀態 |
| `POST …/approve` | 核准 |
| `POST …/decline` | 拒絕 |

每次都依序檢查（任一不過就不透露細節）：

1. 有登入（沿用 `SessionMiddleware`；未登入導到登入頁，登入後回來）。
2. `ScreenHandle` 找得到、`Method = Screen`，而且確認列的 `UserId` 等於目前登入者。找不到或不是本人一律回 404「找不到這個確認要求，或它不屬於你的帳號」（防釣魚：別人轉來的網址打不開，也看不出存在與否）。
3. 確認列的權杖仍有效（沒撤銷、沒過期、帳號啟用）、`mcp.enabled` 為開、本人仍在允許對象內。不過時 `GET` 照樣顯示內容與原因，按鈕停用；`approve` 回 409。
4. `approve`、`decline` 只對「未核准、未拒絕、未使用、未作廢、未過期」的列有效，否則 409 並回目前狀態。條件式更新，重複按只有第一次成功。

- Demo 帳號：MCP 在 Demo 站整個停用（MCP 設計 §5.1），不會產生確認列；端點照常檢查，自然回 404。
- 不要求重新輸入密碼（主控裁決 U-03）。
- 稽核：`mcp.confirm.approve`、`mcp.confirm.decline`（行為者是本人、目標是確認列 id、摘要含工具與權杖末四碼或連接器主機），走 `IAuditedRequest`；執行時的稽核摘要 `confirm` 多一個值 `screen`。

### 6.8 確認頁 `/account/ai-confirm/:handle`

由上而下：

1. 標題：「AI 要求確認」。
2. 來源：「由 {權杖名稱}（末四碼 {xxxx}）發出」；mcp4 之後 OAuth 授權顯示「由 {client 名稱} 連接器發出・來自 {RedirectHost}」。下面一行「發出時間 {時間}・{N} 分 {S} 秒後失效」（倒數，過期即時變灰）。
3. 動作：工具顯示名稱與一句說明（同建立權杖對話框的工具說明），例：「刪除記錄：客戶 #1023『王小明』」。
4. 內容：`DisplayJson` 依序顯示「目標」「這次要改的內容」「預演結果」「注意事項」四塊。物件用兩欄的標籤／值清單；陣列一項一列；超過 200 字的文字預設摺疊、可展開看全文（對話框的截短在這裡不需要，人看得到全部）。
5. 說明一段：「按『確認執行』後，回到 AI 工具讓它繼續，動作才會真的執行。AI 在失效前沒有繼續，這次確認就作廢。這個動作的內容來自 AI，請確認是你要它做的事。」
6. 按鈕：「確認執行」（主要，危險色）、「拒絕」。送出中兩個都停用。
7. 按完後的狀態列（取代按鈕）：「已確認，請回到 AI 工具繼續」／「已拒絕」／「已執行（{時間}）」／「已失效」／「這個 AI 連線已撤銷或停用，無法確認」。

- 版面：置中卡片，最大寬度 720px（內容比 mcp4 同意頁多）。390 寬時卡片滿版、標籤／值改上下兩行、按鈕上下排滿寬；820 以上按鈕並排靠右；1366、1920 同 820。四種寬度都不得橫向捲動；長字串 `overflow-wrap: anywhere`，JSON 裡的長代碼同樣換行。
- 淺色、深色主題都要驗；「確認執行」用既有的危險樣式。
- 四語 i18n，新鍵放 `shared/i18n/<code>/ui.json`。

### 6.9 錯誤行為與訊息（四語，後端走 `IMessageCatalog`）

| 情境 | 回給誰 | 代碼 | 訊息 |
|---|---|---|---|
| 連結路線還沒按 | AI | `confirmation_pending` | 使用者還沒在 Formwright 按確認；請等使用者告訴你確認好了再試 |
| 確認頁按了拒絕、或 URL 對話框拒絕／取消 | AI | `confirmation_declined`（既有） | 沿用 |
| 碼不符、過期、作廢、方式混用 | AI | `confirmation_invalid`（既有） | 沿用 |
| `DisplayJson` 超過 64 KB | AI | `invalid` | 要確認的內容太多（超過 64 KB），請把這次操作拆小再試 |
| 確認頁找不到或不是本人 | 畫面 | 404 | 找不到這個確認要求，或它不屬於你的帳號 |
| 已核准／已拒絕／已執行／已失效 | 畫面 | 409 | 這個確認要求已{狀態}，不能再變更 |
| 權杖已撤銷、AI 連線關閉、不在允許對象 | 畫面 | 409 | 這個 AI 連線已撤銷或停用，無法確認 |

### 6.10 與 mcp3、mcp4 的關係

- mcp3d 的 `delete_field`、`delete_module` 是地板工具，自動適用；刪模組的預演常超過對話框 3,000 字，U-04 讓它改走畫面而不是回錯誤。
- mcp4 的 Claude 網頁版、ChatGPT 連接器使用者都在瀏覽器登入過 Formwright（同意頁），連結路線對他們最自然。mcp4a 的實機驗收（AC-31）加測一次 `screen` 政策。
- 兩段都沒上線也不影響本段：本段只依賴 mcp2b（已上線）。

### 6.11 各開關組合下誰負責

| AI 連線總開關 `mcp.enabled` | 工具在高風險清單 | 確認方式政策 | client 能力 | 誰把關 |
|---|---|---|---|---|
| 關 | — | — | — | 沒有 AI 呼叫；確認頁對舊確認列 `approve` 回 409 |
| 開 | 否（管理員移出） | 不看 | — | 一般寫入：只靠 client 的逐次詢問（手冊 §24.6） |
| 開 | 是 | `code` | 不支援對話框 | client 的逐次詢問＋確認碼（AI 可自帶，現行） |
| 開 | 是 | `code`、`reject`、`screen` | 支援 form | client 對話框（可被 hook 代答，§5） |
| 開 | 是 | `reject` | 不支援對話框 | 沒有人：工具被拒，使用者改在畫面操作 |
| 開 | 是 | `screen` | 不支援 form | 使用者本人在 Formwright 確認頁 |
| 開 | 是 | `screenAlways` | 任何 | 使用者本人在 Formwright 確認頁 |
| 開 | 是 | 任何 | 服務帳號 | 維運中心 runbook＋確認碼（T-07） |

政策由系統管理員在政策頁設定；確認頁只有發起 AI 動作的本人能按，管理員也不能代按。

## 7. 設計 B：既有對話框確認的實機驗證（px1a）

mcp2b 的 form 對話框從沒在真的 client 上按過（MCP 設計 §6.3.1 ⚠️、§7.4「實機驗證」）。px1a 不寫程式，只驗證、記錄、補手冊；發現 bug 另開票。

- **要人在場**：對話框要真人按，背景 worker 做不到。由使用者在互動式 Claude Code 終端操作，或主控在使用者在場的 session 帶著做。
- 驗證項目（AC-01–AC-05）：Claude Code（互動式、v2 runtime）的 form 對話框能否跳出、同意與拒絕的結果、`requestState` 是否出現在 AI 看得到的內容裡（MCP 設計 §6.3.1 ⚠️ 第 3 點）、`Elicitation` hook 設成自動接受時伺服器看到什麼；Codex CLI 有沒有對話框。
- 手冊 §24.6、§24.8 補一句：Claude Code 的 `Elicitation` hook 能自動回答對話框，不要替 Formwright 設自動回答；要確定是人按的，改用「一律到 Formwright 畫面確認」。
- 驗證結果寫回 MCP 設計 §6.3.1 與 §7.4（交主控）。

## 8. 設計 C：開啟對話框看清略過群組的影響並連到設計器（px1c）

### 8.1 開啟前：頂替清單依群組列出

開啟對話框（`AppsPage.vue`）在群組下拉的下面，預覽的 `approvalSubstitutions` 有內容時多一區「略過的群組對簽核流程的影響」：

- 依群組分組，每組一個小標「{群組名稱}（略過）」，下面每筆一行：
  - 關卡簽核人：「{流程名稱}・{關卡名稱}：改由{流程的備援簽核人／系統預設的備援簽核人}頂替這一席」
  - 候選群組：「{流程名稱}・{關卡名稱}：發起人可選的候選群組少了這一組，改由備援頂替」
  - 流程備援：「{流程名稱}：備援簽核人改用系統預設（政策「預設備援簽核人」）」
  - 通知收件人：「{流程名稱}・{節點名稱}：不通知這個群組」
- 群組下拉選了「略過」而且這個群組有頂替時，下拉下方就地加一行提示「簽核流程有 N 處用到，略過後由備援頂替」，點了捲到上面那一區（主控裁決 U-07）。
- 字串由前端依目前語系組（四語新鍵），不再讀 `warnings` 裡的頂替句子（§8.3）。

### 8.2 開啟後：結果與設計器連結

- 開啟成功、回應的 `approvalSubstitutions` 有內容時，對話框不關，換成「開啟完成」畫面（主控裁決 U-08）：
  - 一行「已開啟『{名稱}』。以下簽核流程受略過的群組影響（改由備援頂替或不再通知），可以到設計器調整：」（2026-12-08 px1c 審查改：原句「簽核關卡…改由備援頂替」不涵蓋流程備援與通知節點，主控裁決）
  - 同 §8.1 的清單，每筆右側一個「到設計器調整」連結：`flow-designer` 路由，`moduleKey` 取 `Substitution.ModuleKey`，`flowKey` 取 `Flow`，關卡類的加 `?node={Stage}`；流程備援類不帶 `node`，設計頁打開流程基本設定。
  - 按鈕「完成」關閉對話框。
- 沒有頂替時照舊：關對話框、跳「已開啟」。
- 連結開新分頁還是同頁：同頁（設計頁有「回到模組」，積木包清單不需要保留狀態）。

### 8.3 後端小改

- `AppApprovalFlowCodec.Substitution` 加 `ModuleKey`：預覽用規劃好的最終模組鍵（`plan.FinalKeys[flow.Module]`），開啟用實際建立的鍵；外部模組（共用主檔）照 `ExternalModuleKeys`（主控技術決定 T-08）。
- `AppOpenPlanner` 不再把頂替句子加進 `warnings`（`AppOpenPlanner.cs:156`）；`OpenApp` 的回應同樣只放結構化清單。`warnings` 只留其他警告。API 文件與既有測試的斷言照改。理由：同一件事兩個來源，前端無法分辨哪幾行警告已經在結構化清單裡（主控技術決定 T-08）。
- `AppMessages.ApprovalSubstituted` 的後端句子只剩 Demo 產生器與記錄用時，照 grep 結果決定刪或留（實作者判斷）。

### 8.4 流程設計頁選到節點

- `FlowDesignerPage.vue` 讀 `query.node`：流程載入後，節點存在就選取它、捲到可視範圍、打開屬性面板（820 以上右側面板；390 是 fg3 的「只看圖與改屬性」模式，直接開屬性抽屜）。節點不存在（設計者已改過）就忽略，不報錯（主控技術決定 T-09）。
- 頁面原本的「網址模組與流程所屬模組不一致時換網址」會保留 `query`，`node` 一起帶過去。
- 屬性面板的簽核人來源已有 a5d 的「開啟套件時略過的群組」提示與「移除」，不改。

### 8.5 權限

- 開啟對話框的權限不變（系統管理員＋設計器新增＋權限設定權，`OpenAppRequest`）。
- 「到設計器調整」連結一律顯示；設計頁照現行權限，沒有設計器權限的人進去看到既有的無權限畫面。開得了積木包的人一定有設計器新增權，實際上不會遇到。

### 8.6 四種寬度

- 390：頂替清單每筆兩行（第一行流程・關卡，第二行頂替說明）；「到設計器調整」在第二行下方滿寬按鈕。對話框滿版。
- 820、1366、1920：每筆一行，連結靠右；對話框沿用 `max-width: 560px`，長名稱換行。
- 不得橫向捲動；淺色、深色主題都驗。

## 9. Demo 種子

- **px1b**：Demo 站開著一鍵登入，MCP 整個停用（MCP 設計 §5.1），畫面確認無可示範。成功路徑（URL 路線、連結路線、核准後執行）與失敗分支（拒絕、過期、別人打開網址、權杖撤銷後按確認、還沒按就重送）由整合測試涵蓋；本機實機步驟寫進手冊（§10）。政策頁看得到新的兩個選項（出廠值不變）。
- **px1c**：Demo 已把所有帶簽核流程的積木包（採購、設計案範本）開好了，Demo 站上沒有「待開啟且帶流程」的積木包，開啟對話框的頂替區無可示範。本機在**空系統**（不產生 Demo 資料）走查：開啟「採購」，把群組「採購主管（manager）」改成略過 → 對話框列出兩個流程的備援改用系統預設 → 開啟 → 結果畫面的連結開到「採購單（大額）」流程設計頁。失敗分支：略過一個會讓通知節點沒有收件人的群組時，預覽擋下（既有 `SkippedGroupErrors`），頂替區照樣列出、開啟鈕停用。
- 不改種子，不必 grep 既有斷言。

## 10. 手冊與官網

**手冊 `docs/manual.md`：**

- 政策清單（`### 帳號安全與 Email` 之後的 AI 連線那一段，約第 1267 行）：「用戶端不支援對話框確認時」改成「高風險動作的確認方式」，列四個選項。
- §24.6：補 `Elicitation` hook 的提醒（px1a）；要確定是人按的就選「一律到 Formwright 畫面確認」。
- §24.8 加「在 Formwright 畫面確認」一段：何時會用到（依政策與 AI 工具的能力，附 §6.1 的表的白話版）；AI 工具會請你打開網址，或在聊天裡給網址，通知鈴也有一則「AI 要求確認」；確認頁每一塊在講什麼；按完要回 AI 工具讓它繼續；網址只有你本人登入才打得開；有效時間照「確認碼有效時間」，建議選畫面確認時設 600 秒以上；稽核的 `confirm` 會是 `screen`。
- §18「開啟」第 3 步後加：略過的群組被簽核流程用到時，對話框列出影響；開啟後可直接點到設計器調整。「積木包帶的簽核流程」一節的略過說明連到這裡。

**官網**：`site/index.html` 的 AI 段（第 429–441 行附近）寫「最後拍板的永遠是人」。px1b 上線後可以補半句「刪除、簽核這類動作可以設定成一定要你在表匠畫面上按確認」；只寫已上線的事，改官網要驗四種寬度與兩種主題。px1a、px1c 不影響官網。

## 11. 切段

子段各自可上線，彼此沒有程式相依。

| 子段 | 範圍 | 前置 | 驗收 |
|---|---|---|---|
| px1a 對話框確認實機驗證 | 不寫程式：Claude Code、Codex 實測 mcp2b 的 form 對話框；手冊補 hook 提醒；結果寫回 MCP 設計 | mcp2b（已上線）；**要使用者在場**（⏳ 由使用者或在場的主控操作） | AC-01–AC-05 |
| px1b 畫面確認 | migration `McpScreenConfirmation`；選路四種方式；URL 路線與連結路線；`confirmation_pending`；確認頁與三支 API；通知種類；政策兩個新選項；稽核；手冊 §24.8；官網半句 | mcp2b（已上線）。建議排在 px1a 之後（URL 路線的重送時機要看實測），排在 mcp4a 實機驗收之前（讓連接器實測一起驗） | AC-06–AC-24 |
| px1c 開啟對話框的頂替清單與設計器連結 | `Substitution.ModuleKey`；`warnings` 去重；對話框頂替區、就地提示、開啟後結果畫面；設計頁 `node` 參數；手冊 §18 | 無（a5、fg3、#168 都已上線）。和階段 5 v4 共用頂替清單元件，誰先做誰建元件 | AC-25–AC-32 |

建議順序：px1c 隨時可做（小，純畫面加一個回應欄位）；px1a 等使用者在場；px1b 在 px1a 之後。

## 12. 可驗收案例

標 `[api]` 用整合測試（涉及新欄的 repository 測試 SQLite 與 PostgreSQL 各跑一次）；`[ui]` 用 vitest 與四種寬度走查；`[實機]` 要真的 client 與真人。

**px1a**

- **AC-01** `[實機]` Claude Code 互動式終端（v2 runtime）對 `delete_record` 跳出 form 對話框，內容與手冊 §24.8 描述一致；按同意後記錄被刪、稽核 `confirm: elicitation`。
- **AC-02** `[實機]` 同上按拒絕：AI 收到「使用者拒絕」，記錄還在，稽核「使用者拒絕」。
- **AC-03** `[實機]` 記錄 Claude Code 是否把 `requestState` 放進模型看得到的內容（看 transcript）；結果寫回 MCP 設計 §6.3.1。
- **AC-04** `[實機]` Claude Code 設 `Elicitation` hook 自動接受：伺服器照常執行（證明 form 對話框可被代答），手冊提醒已寫。
- **AC-05** `[實機]` Codex CLI：記錄有沒有對話框；沒有時拿到確認碼（出廠政策）。

**px1b**

- **AC-06** `[api]` 政策 `screen`、client 宣告 form：照舊 form 對話框，不建 `Screen` 列。
- **AC-07** `[api]` 政策 `screen`、client 只宣告 url、站台網址有設：第一次呼叫回 `input_required`，elicitation `mode = url`、網址是 `{站台網址}/account/ai-confirm/{handle}`，網址不含使用者 id、帳號、確認碼；`requestState` 以 `fws1.` 開頭；確認列 `Method = Screen`、`DisplayJson` 有值；本人多一則 `mcpConfirmRequested` 通知。
- **AC-08** `[api]` 承上，本人 `approve` 後 client 以 `accept` 重送：記錄被刪，稽核執行列 `confirm: screen`，確認列已用。
- **AC-09** `[api]` 承 AC-07，沒按就以 `accept` 重送：伺服器等滿等待上限（測試用假時鐘）後再回一次同網址、同 `requestState` 的 `input_required`；之後 `approve` 再重送就執行。
- **AC-10** `[api]` 承 AC-07，等待中途 `approve`：同一次重送在等待內回執行結果，不再丟 elicitation。
- **AC-11** `[api]` URL 對話框回 `decline`：確認列作廢、`confirmation_declined`、稽核「使用者拒絕」；之後本人打開確認頁看到「已失效」，`approve` 回 409。
- **AC-12** `[api]` 政策 `screen`、client 都不支援：回非錯誤結果，`meta.confirmation.via = screen`、有 `code` 與 `confirmUrl`；帶碼重送回 `confirmation_pending`、碼沒作廢；本人 `approve` 後帶碼重送就執行。
- **AC-13** `[api]` 站台網址沒設、client 宣告 url、政策 `screen`：走連結路線，結果沒有 `confirmUrl`，說明提到通知鈴。
- **AC-14** `[api]` 政策 `screenAlways`、client 宣告 form 與 url：走 URL 路線，不跳 form 對話框。
- **AC-15** `[api]` 政策 `code`（出廠，使用者裁決 U-01 2026-12-06：出廠仍退回確認碼）：行為與 mcp2b 完全相同（既有 `McpHighRiskToolsApiTests` 全過）。
- **AC-16** `[api]` 別人打開確認頁：另一個使用者登入後 `GET`、`approve` 都回 404，訊息同「找不到」；確認列不變。
- **AC-17** `[api]` 未登入打開確認頁：導到登入，登入後回到確認頁。
- **AC-18** `[api]` 確認頁按拒絕：連結路線帶碼重送回 `confirmation_declined`；URL 路線重送同樣。
- **AC-19** `[api]` 按兩次 `approve`：第二次 409「已確認」；`approve` 與 `decline` 同時送只有一個成功。
- **AC-20** `[api]` 核准後目標被別人改過：重送回 `confirmation_invalid`（目標版本不符），要重新預演。
- **AC-21** `[api]` 權杖撤銷後打開確認頁：`GET` 顯示內容與「已撤銷」原因，`approve` 回 409。
- **AC-22** `[api]` 方式混用：`Screen` 列的碼包成 `fwe1.` 送、form 列的碼用 `fws1.` 送，都回 `confirmation_invalid`、碼不作廢。
- **AC-23** `[api]` 政策 `code`、client 宣告 form、預演超過對話框 3,000 字：改走畫面確認（client 宣告 url 時 URL 路線，否則連結路線）；政策 `reject` 時照舊回 `invalid`。`DisplayJson` 超過 64 KB 回 `invalid`、不建碼。
- **AC-24** `[ui]` 確認頁四種寬度：390 標籤／值上下排、按鈕滿寬上下排；820 以上並排；長代碼換行，不橫向捲動；淺色、深色主題；倒數到 0 按鈕停用並顯示「已失效」；四語切換無缺字。

**px1c**

- **AC-25** `[api]` 預覽採購、`manager` 略過：`approvalSubstitutions` 兩筆（兩個流程的備援，`kind = fallback`、`replacedBy = policyDefault`、`stage = null`），每筆 `moduleKey` 是採購單模組的最終鍵；`warnings` 不含頂替句子。
- **AC-26** `[api]` 開啟同上：回應的 `approvalSubstitutions` 同預覽，`moduleKey` 對得到實際建立的模組。
- **AC-27** `[ui]` 開啟對話框選「略過」manager：下拉下方出現「簽核流程有 2 處用到…」提示，頂替區列出兩筆；改回「建立新群組」後提示與頂替區消失。
- **AC-28** `[ui]` 開啟成功且有頂替：對話框換成結果畫面，每筆有「到設計器調整」；點了到 `flow-designer`，網址模組與流程正確。沒有頂替時照舊關閉並跳「已開啟」。
- **AC-29** `[ui]` 流程設計頁帶 `?node=gm`：載入後選到「總經理」節點、屬性面板打開；`node` 不存在時正常載入、不報錯；網址模組不一致被換網址時 `node` 保留。
- **AC-30** `[ui]` 關卡簽核人來源是被略過群組的流程（測試用套件），連過去的屬性面板顯示 a5d 的「開啟套件時略過的群組」提示。
- **AC-31** `[ui]` 頂替區與結果畫面四種寬度；淺色、深色主題；四語。
- **AC-32** `[ui]` 預覽被擋下（略過造成通知節點沒有收件人）：阻擋原因與頂替區都列出，開啟鈕停用。

## 13. 可寫死清單

照政策設定 §10 的分類（安全、資料完整性、技術限制），列給使用者看過：

| 項目 | 位置（預計） | 分類 |
|---|---|---|
| 確認頁只允許確認列的使用者本人；找不到與不是本人回同一個 404 | 確認頁 API handler | 安全（規格 MUST：打開網址的人要是發起者） |
| URL 只帶隨機編號，不帶使用者資訊、確認碼；網址從 `App:PublicUrl` 組、不用 Host 標頭 | `McpSdkAdapter`、`SitePublicUrl` | 安全（規格 MUST NOT） |
| 畫面確認的碼要有核准時間才能執行；方式與送回方式要相同 | `McpConfirmationValidator` | 安全 |
| 確認頁只核准、不執行 | 確認頁 API | 資料完整性（單一執行路徑） |
| 確認頁編號 16 bytes base62 | `McpSecrets` | 安全 |
| `DisplayJson` 上限 64 KB | `McpLimits` | 技術限制 |
| URL 路線重送時最多等 60 秒、每秒查一次 | `McpLimits` | 技術限制（client 工具呼叫逾時：claude.ai 240 秒） |
| `requestState` 格式 `fws1.<確認碼>` | `McpElicitationState` | 技術限制 |
| 服務帳號一律走確認碼 | `McpToolInvoker` | 安全（服務帳號不能登入） |
| `mcpConfirmRequested` 通知只給本人、不受任務通知政策影響、MCP 通知工具不列 | 通知寫入點、`list_notifications` | 安全 |
| 頂替清單的種類與頂替來源（approvers、candidates、fallback、notify；flowFallback、policyDefault、skipped） | `AppApprovalFlowCodec` | 資料完整性（沿用 a5，不新增） |

業務政策：確認方式（`mcp.highRiskWithoutElicitation` 四選項）、有效時間（`mcp.confirmTtlSeconds`）、高風險清單（`mcp.highRiskTools`）都在政策頁，系統管理員可改。

## 14. 代為決定的事

### 14.1 使用者行為類（每題裁決狀態見「裁決」欄）

**U-01 重新開放「產品畫面確認」，做成政策選項，出廠行為不變**

- 裁決狀態：使用者裁決（2026-12-06，推翻 2026-11-26 的「產品畫面確認不做」）；外部已查證（2026-12-05：Claude Code 的 Elicitation hook 能自動回答對話框，成立；ChatGPT 官方文件沒提 elicitation，但不能寫成「不支援」，設計以不支援處理、mcp4 實機再測）。外部論據成立，使用者依此裁決。
- 決定：MCP 設計 §18 第 3 條記使用者 2026-11-26 裁決「產品畫面確認不做」；本段仍做，但只是 `mcp.highRiskWithoutElicitation` 的兩個新選項，出廠仍「退回確認碼」，不選就和今天一模一樣。
- 例子：公司讓業務用 ChatGPT 連 Formwright（mcp4 之後）。ChatGPT 沒有對話框，今天管理員只能選「退回確認碼」（AI 自己帶碼就能刪單）或「拒絕高風險工具」（業務完全不能叫 AI 刪單或簽核）。選了「改到 Formwright 畫面確認」後，AI 提出刪除，業務在通知鈴點開確認頁看過內容按確認，AI 才刪得掉。
- 推薦理由：11-26 的裁決是在「選一個方向在 mcp2b 做」時定的；之後查到 form 對話框能被 hook 代答（§5），ChatGPT 官方文件也沒提 elicitation（不能據此推成不支援），對話框蓋不到的情境比當時想的多。做成選項不改變任何既有行為，出廠仍退回確認碼。
- 選錯的代價：使用者其實不要這個功能 → 多一張確認頁、一個通知種類、三欄、約一段的工作量，政策頁多兩個沒人選的選項；整段 px1b 可以不做，px1a、px1c 不受影響（使用者已裁決要做）。

**U-02 四個選項用同一個政策，不另開「優先畫面確認」開關**

- 裁決狀態：主控裁決（2026-12-05 domain-advisor 分流，不另問）
- 決定：「退回確認碼／拒絕／不支援時改畫面／一律畫面」放在同一個下拉，標籤改「高風險動作的確認方式」。
- 例子：管理員只要看一個下拉就知道 AI 的高風險動作怎麼確認，不必組合兩個開關（例如「不支援時拒絕」配「一律畫面」這種互相矛盾的組合不存在）。
- 推薦理由：四種是由寬到嚴的一條線，一個下拉表達得完；兩個開關會出現無意義的組合。
- 選錯的代價：之後要「form 對話框照用、但 Codex 一律畫面」這種依 client 分的設定時，要改成依 client 名稱的清單；那時再加，不影響已存的值。

**U-03 確認頁不要求重新輸入密碼**

- 裁決狀態：主控裁決（2026-12-05 domain-advisor 分流，不另問）
- 決定：只要瀏覽器以同一個帳號登入著就能按確認。
- 例子：業務在 Claude Code 叫 AI 退回一張簽核，瀏覽器跳出確認頁，業務看完直接按「確認執行」，不必再打密碼或驗證碼。
- 推薦理由：確認頁的價值是「人看過內容、親手按」；密碼防的是別人用你的電腦，那種情境別人也能直接在 Formwright 畫面上刪單。建權杖要重新驗證（au1-10）是因為權杖會離開瀏覽器，這裡沒有東西離開。
- 選錯的代價：使用者要更嚴 → 加一個政策「畫面確認要重新驗證」，沿用 `IReauthVerifier`，半天的工作；反過來若預設要密碼，每次刪單都要打密碼，使用者會傾向把工具移出高風險清單，反而更鬆。

**U-04 對話框放不下的預演改走畫面確認，不再回錯誤**

- 裁決狀態：主控裁決（2026-12-05 domain-advisor 分流，不另問）
- 決定：form 對話框因 3,000 字或 200 字限制發不出來時，只有政策是「改到 Formwright 畫面確認」（`screen`）或「一律到 Formwright 畫面確認」（`screenAlways`）才改走畫面確認（URL 或連結路線）；政策是「退回確認碼」（出廠）或「拒絕」時照舊回錯誤。出廠行為完全不變。
- 例子：AI 要刪一個有 30 個欄位、說明很長的設計模組（mcp3d），對話框放不下。今天 AI 收到「要確認的內容太多…請把這次操作拆小再試」，但刪模組拆不小；改了以後，使用者會被帶到確認頁看完整內容再按。
- 推薦理由：選了畫面確認的管理員要的就是「人在畫面按」，對話框放不下時不該又退回錯誤；沒選的人（出廠）一點都沒變。畫面確認比對話框更嚴，不是放寬。
- 選錯的代價：使用者其實想讓出廠值也改走畫面（讓預演放不下的刪模組也能在畫面確認）→ 把條件放寬成「政策不是 `reject`」，一行條件，但這會是唯一一處出廠行為改變。

**U-05 確認頁只核准，執行等 AI 重送**

- 裁決狀態：主控裁決（2026-12-05 domain-advisor 分流，不另問）
- 決定：按「確認執行」只記核准；AI 重送才執行。URL 路線的 client 會自動重送；連結路線要使用者回到 AI 說「好了」。
- 例子：業務在 ChatGPT 叫 AI 刪單，點通知進確認頁按確認，畫面寫「已確認，請回到 AI 工具繼續」；回 ChatGPT 打「確認好了」，AI 重送才真的刪。
- 推薦理由：執行的參數、冪等鍵、迴圈偵測都在 AI 的那次呼叫上；頁面直接執行要另做一條重播路徑，稽核也會分成兩種來源。
- 選錯的代價：使用者覺得連結路線多一步 → 改成頁面直接執行，要把參數存進確認列並重播工具呼叫，大約多一段的工作量。

**U-06 畫面確認發站內通知給本人，不寄信**

- 裁決狀態：主控裁決（2026-12-05 domain-advisor 分流，不另問）
- 決定：每次建畫面確認就在通知鈴放一則「AI 要求確認：…」，點了到確認頁；不受任務通知政策影響、不寄信。
- 例子：業務用手機 ChatGPT 叫 AI 退回簽核，AI 給的網址在手機上不好點；業務回到電腦打開 Formwright，通知鈴就有這一則。
- 推薦理由：連結路線的網址要靠 AI 轉述，可能漏掉或被改；通知鈴是 Formwright 自己發的，可信。確認碼最長 30 分鐘就過期，寄信多半來不及。
- 選錯的代價：使用者嫌通知太多 → 加政策關掉；URL 路線本來就有網址，可以只在連結路線發。

**U-07 不改成多步驟精靈；在原開啟對話框加頂替區與就地提示**

- 裁決狀態：主控裁決（2026-12-05 domain-advisor 分流，不另問）
- 決定：功能清單寫「開啟精靈」，但現行是一個對話框，#168 已經把群組對應做進去；本段只在對話框加「略過的群組對簽核流程的影響」一區，與略過下拉下方的一行提示。
- 例子：管理員開「採購」時把「採購主管」改成略過，下拉下面立刻出現「簽核流程有 2 處用到，略過後由備援頂替」，上面那區列出是哪兩個流程。
- 推薦理由：大多數積木包沒有流程或沒有略過，精靈會讓每次開啟都多走幾步。
- 選錯的代價：使用者想要逐步精靈（群組 → 流程 → 確認）→ 把對話框拆成步驟，元件可沿用，約半段工作。

**U-08 開啟成功且有頂替時，對話框不關、顯示結果與「到設計器調整」連結**

- 裁決狀態：主控裁決（2026-12-05 domain-advisor 分流，不另問）
- 決定：只有頂替時多一個結果畫面；沒有頂替照舊關閉。
- 例子：開完「採購」，對話框變成「已開啟。以下簽核流程受略過的群組影響…」，每筆一個連結；按「完成」才關。
- 推薦理由：簽核設計 §14.4 原本就要求開啟結果逐一列出並連到設計器；開啟前的流程還不存在，連結只能在開啟後給。
- 選錯的代價：使用者覺得多按一下「完成」很煩 → 改成跳一則可點的通知（`$q.notify` 帶動作），清單只剩第一筆，其他要到積木包詳細頁（階段 5 v4）看。

### 14.2 技術類（主控技術決定，可推翻）

| 編號 | 決定 | 理由 |
|---|---|---|
| T-01 | 沿用政策鍵 `mcp.highRiskWithoutElicitation`，只加選項與改標籤 | 鍵名是內部識別，改名要搬已存的值；還沒有客戶但 Demo 與測試都存過值 |
| T-02 | 確認列加 `ScreenHandle`、`DisplayJson`、`ApprovedUtc`，`Method` 加 `Screen` | 沿用一張表就沿用清理、上限 20 個、驗碼流程 |
| T-03 | URL 路線重送時最多等 60 秒、每秒查一次資料庫；逾時再丟一次同樣的 URL elicitation | 規格允許伺服器等，也允許再要一次；60 秒遠低於 claude.ai 240 秒的逾時；目前單實例，輪詢簡單可靠 |
| T-04 | `requestState` 用 `fws1.` 前綴 | 與 `fwe1.` 分開，驗碼時一眼分辨方式 |
| T-05 | 確認頁網址從 `App:PublicUrl` 組；沒設就走連結路線 | 規格要求有效網址；用 Host 標頭會被偽造（`SitePublicUrl` 的既有原則） |
| T-06 | 確認頁顯示 `DisplayJson`（不截短，上限 64 KB），排列與 form 對話框相同（先目標、再全部參數，鍵依 Ordinal 排序） | 人要看到完整內容；與對話框同一套排列，避免兩種畫面說法不同 |
| T-07 | 服務帳號權杖一律走確認碼（O6 §6.1 第 7 步已採用） | 服務帳號不能登入，沒有人能在畫面按 |
| T-08 | `Substitution` 加 `ModuleKey`；頂替不再寫進 `warnings` | 連結要模組鍵；同一件事只留結構化一個來源，前端依語系組字 |
| T-09 | 設計頁加 `query.node`，節點不存在就忽略 | 連結過期（設計者改過流程）不該變成錯誤頁 |
| T-10 | 確認頁 API 掛在 `api/v3/dynamic/me/mcp/confirmations/{handle}` | 與 mcp4 的 `me/mcp/oauth/*` 同一組「本人的 AI 連線」端點 |
| T-11 | `list_notifications` 不列 `mcpConfirmRequested` | AI 不需要知道；避免 AI 讀到確認網址後自己轉述成別的網址 |
| T-12 | 連結路線「還沒按」回 `isError`、代碼 `confirmation_pending`，不作廢碼 | 讓模型明確知道要等人，不是重新預演；速率限制已擋住狂按 |

## 15. 宗旨檢查（`formwright-purpose-check`）

1. **機制還是政策？** 通過。確認方式是業務政策（要多嚴），放政策頁、系統管理員可改、出廠「退回確認碼」；有效時間沿用既有政策。確認頁身分檢查、網址格式、等待上限是安全與技術限制，列在 §13。頂替清單只是呈現既有機制。
2. **寫死掃描**：設計階段不適用；實作審查時跑。預計新增的常數（64 KB、60 秒、編號長度）都已列進 §13。
3. **單一來源**：通過。有效時間只用 `mcp.confirmTtlSeconds`；頂替只留結構化清單一個來源（T-08）；確認頁顯示與對話框共用同一套排列（T-06）。
4. **兩個應用程式**：通過。畫面確認對所有高風險工具生效（刪除記錄、簽核同意與退回、mcp3d 刪欄位與刪模組、日後維運以外的處置），跟應用程式無關。頂替清單對所有帶流程的積木包生效（採購、設計案範本，以及客戶匯入的套件）。
5. **空系統**：通過。不開任何應用程式時 MCP 照常有刪除記錄等高風險工具，畫面確認照常可用；開啟對話框在沒有流程的套件不顯示頂替區。px1c 的本機走查就是在空系統做。
6. **套件只用定義組成**：通過。不碰套件格式（仍是 20），不替任何套件開特例。
7. **ERP 對照**：通過，見 §2；不新增主檔或單據。
8. **權限 fail closed、驗證不只做在前端、沒有執行期 DDL**：通過。確認頁身分與狀態全在後端檢查，找不到與不是本人同一回應；政策壞值時寫入類工具一律拒絕（沿用 R2）；migration 是部署時的 EF migration。
9. **不限產業**：通過。服務業（客服主管叫 AI 刪重複工單）、貿易商（業務叫 AI 退回採購單簽核）、批量工廠（生管叫 AI 刪錯開的工單）都同一套確認；積木包頂替清單不看產業。

## 16. 需同步修改的既有文件（本設計不改，交主控）

**同步狀態（2026-12-05）：** `docs/roadmap.md`（切段、前置）與 `docs/feature.md`（項目、段號、阻擋）已同步；`docs/manual.md`、`site/` 只寫已上線的事，隨各段上線時同步，本次不改。另已把 px1 各題的裁決狀態寫進 §14.1（U-01 使用者裁決 2026-12-06、其餘主控裁決）；U-04 縮窄為只在 `screen`、`screenAlways` 時改走畫面確認。下列各列已逐項同步：第 1 列 MCP 設計 §6.3 ⚠️ 段、§6.3.1 第三種方式、§14 政策列、§15 可寫死、§18 第 3 條（「px1a 實測後回填」屬 px1a 做完才能回填，隨該段）；第 2 列 mcp3 §12、§7.7；第 3 列 mcp4 AC-31、§10.1；第 4 列簽核設計 §14.4、§20.4 U6；第 5、7 列 feature.md 與 roadmap 核對已有；第 6 列階段 5 §9.3。`docs/manual.md`、`site/` 隨各段上線時同步。

1. [MCP 設計](2026-11-11-mcp-server-design.md)：§6.3 ⚠️ 段後補一句指向 px1；§6.3.1 加「第三種方式：Formwright 畫面確認（px1b）」與 §5 的 client 查證表；§14 `mcp.highRiskWithoutElicitation` 改四選項與新標籤；§15 可寫死清單加 §13 的新項；§18 第 3 條加註「2026-12-05 px1 設計重新提出畫面確認，做成政策選項；使用者 2026-12-06 裁決（px1 U-01）推翻『不做』」；px1a 實測後回填 §6.3.1 的三個 ⚠️ 與 §7.4「實機驗證」。
2. [mcp3 設計](2026-12-05-mcp3-designer-tools-design.md) §12 已知限制第 1 條：補「管理員可選『一律到 Formwright 畫面確認』（px1b）」；§7.7 刪模組的預演超過對話框上限時改走畫面確認（px1 U-04）。
3. [mcp4 設計](2026-12-05-mcp4-oauth-design.md) §12 AC-31 實機驗收加測 `screen` 政策（連結路線）；§10.1 的同意頁與確認頁共用卡片樣式。
4. [簽核設計](2026-11-10-approval-workflow-design.md) §14.4 第 1078 行的「開啟結果頁逐一列出…並連到設計器」與 §20.4 第 46 條 U6：註明由 px1c 補做；「API 另帶 `approvalSubstitutions`」補「頂替不再寫進 `warnings`（px1 T-08）」。
5. `docs/feature.md`：「高風險『人親手按』確認」改為 📋 並寫「段 px1a、px1b」與「form 對話框 mcp2b 已做；本段補畫面確認（政策選項）與實機驗證」；「開啟精靈可選擇略過群組並連到設計器」改為 📋「段 px1c」，說明「略過選項已由 #168 完成，本段補頂替清單與設計器連結」。改完重算統計行。
6. [階段 5](2026-12-05-stage5-views-wrapup-design.md) §9.3：調整群組對應只動模組權限，簽核流程裡開啟時略過的單位不會因為之後對應到群組而自動接上；詳細頁的群組對應區對「開啟時略過」的群組顯示同一份頂替清單與設計器連結（沿用 px1c 元件），並寫明要到設計器手動改來源。
7. `docs/roadmap.md`：新增一列 px1（px1a、px1b、px1c），設計連到本文件。

## 17. 與其他段的相依

- **前置（都已上線）**：mcp2b（elicitation 與確認碼）、a5（頂替機制）、a5d（設計器略過提示）、fg3（流程設計頁）、#168（開啟對話框群組下拉）。
- **mcp3d**：無程式相依；mcp3d 先上線時刪模組的大預演會先回錯誤，px1b 上線後改走畫面確認。
- **mcp4a**：無程式相依；建議 px1b 先上線，mcp4a 實機驗收時一起驗 ChatGPT、Claude 網頁版的連結路線。
- **mcpO1、mcpO2**：服務帳號一律確認碼，px1b 要在選路留這個分支（T-07），mcpO1 落地時接上。
- **階段 5 v4**：共用頂替清單元件；先做的段建元件，另一段沿用。
- **px1a** 要使用者在場（⏳）。

## 18. 來源（2026-12-05 查證）

- MCP 規格 2026-07-28 elicitation（form／url、能力宣告、URL 安全要求、身分綁定、防釣魚）：https://modelcontextprotocol.io/specification/2026-07-28/client/elicitation
- Claude Code 的 MCP 文件（elicitation 兩種模式、`Elicitation` hook、宣告的模式、client runtime 與 2026-07-28、MCP tasks 在雲端與 claude.ai 的回答方式）：https://code.claude.com/docs/en/mcp
- Claude 連接器的建置說明（支援的 MCP 功能、不支援 sampling 與草案能力、逾時與大小上限）：https://claude.com/docs/connectors/building
- Claude 自訂連接器（加連接器、固定標頭）：https://claude.com/docs/connectors/custom/remote-mcp
- ChatGPT developer mode（寫入預設要確認、`readOnlyHint`、傳輸）：https://developers.openai.com/api/docs/guides/developer-mode
- OpenAI 的 MCP 文件（寫入要手動確認；沒有 elicitation）：https://developers.openai.com/api/docs/mcp
- Codex CLI 的 elicitation：只找到第三方文章，沒有官方文件，不當依據（⚠️）。
- `ModelContextProtocol.Core` 2.4.0 的 XML 文件（本機 NuGet 快取）：`ElicitationCapability.Url`、`ElicitRequestParams.Mode／Url／ElicitationId`。
