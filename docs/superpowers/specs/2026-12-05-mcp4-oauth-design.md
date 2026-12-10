# mcp4 設計：MCP OAuth 2.1（讓 Claude.ai、ChatGPT 的連接器用使用者自己的帳號連上）

> 起草 2026-12-05（主控派工，使用者不在場）｜路線段 mcp4｜前置：[MCP server](2026-11-11-mcp-server-design.md)（下稱「MCP 設計」）§4.1、§5、§8、§9.3、§9.6、§10、§12、§16 T6／T13／U14、§18 第 7–8 條、[mcp3 設計器工具](2026-12-05-mcp3-designer-tools-design.md)（下稱「mcp3」）§6.2、[帳號安全](2026-11-21-account-security-design.md)（下稱「au1」）§8.3、§8.9、§8.12、[權限軸](2026-11-19-permission-axes-design.md) §14（M8）、[一鍵安裝版](2026-11-26-installer-design.md) D-05、[2026-11-20 設計題裁決](2026-11-20-design-rulings/README.md)（下稱「11-20 裁決」）
> 現況以 main `b80efdd2` 的程式為準。本文件只寫設計，不改程式。與 mcp3 沒有相依，兩段誰先上線都可以；共用的地方（`McpScopes.Issuable` 依使用者計算）以 mcp3 T-07 為準。
> 標記：「使用者裁決」有出處；「依 11-20 裁決」直接採用；§14.1 使用者行為類每題一欄標明裁決狀態：「使用者裁決」是使用者親自裁決、「依既有裁決定案」是既有使用者裁決已涵蓋（附依據）、「主控裁決」是 domain-advisor 分流判為不必問使用者、由主控定案（2026-12-05）；「主控技術決定」可推翻（§14.2）。外部規格標「已查證（2026-12-05）」的是本輪讀過官方原文；標 ⚠️ 的是沒讀到原文或只看過摘要，不當設計依據，列進實機驗收。驗收編號 AC-xx（§12）。

## 1. 目的與範圍

MCP 設計的使用者裁決（§3 第 2 條）：「身分先做個人存取權杖，第二段加 OAuth，給 Claude.ai、ChatGPT 的連接器用。」mcp1 以來，只有能在終端機設環境變數的 client（Claude Code、Codex）連得上。網頁版與桌面版的 AI 服務走「連接器」：使用者在 AI 服務填伺服器網址，AI 服務把瀏覽器導到 Formwright 登入並同意，之後由 AI 服務保管權杖。mcp4 補上這一段：

- Formwright 內建一個窄版 OAuth 2.1 授權伺服器：只做授權碼＋PKCE（S256）、refresh token 輪替、公開 client（public client）。
- `/mcp` 同時收兩種憑證：既有的個人存取權杖（`fwp_`）與 OAuth access token（`fwa_`）。兩者的權限、範圍、稽核、速率、撤銷走同一套。
- 使用者在 Formwright 自己的同意頁看到「哪個 AI 服務、會導回哪個網域、拿到哪些範圍、到哪天」，按「允許」才發。
- 連接器授權列在既有的「AI 存取權杖」頁與管理員「AI 連線」頁，可隨時撤銷。

**本輪查證的外部事實**（已查證，2026-12-05，來源見 §16）：

| 項目 | 內容 | 對設計的影響 |
|---|---|---|
| MCP 規格最新版 2026-07-28 的 authorization | 資源端 MUST 提供 Protected Resource Metadata（RFC 9728）；授權伺服器 MUST 提供 RFC 8414 或 OIDC Discovery 其一；client 註冊 SHOULD 支援 CIMD，DCR 是 MAY 且標為 deprecated；client MUST 用 PKCE S256，授權伺服器 metadata 沒有 `code_challenge_methods_supported` 時 client MUST 拒絕繼續；`resource`（RFC 8707）client MUST 帶，資源端 MUST 驗 audience；授權伺服器 SHOULD 在授權回應帶 `iss`（RFC 9207），帶了 MUST 在 metadata 宣告；public client 的 refresh token MUST 輪替；資源端 SHOULD NOT 把 `offline_access` 放進 PRM 的 `scopes_supported`；redirect URI 精確比對；同意頁 MUST 清楚顯示 redirect URI 的主機名稱，只有 loopback redirect 時 SHOULD 加警告 | §5、§6 全部照做 |
| Claude 連接器（claude.ai、Desktop、行動版共用） | 預設支援 DCR 與 CIMD；授權伺服器 metadata 同時有 `client_id_metadata_document_supported: true` 與 `token_endpoint_auth_methods_supported` 含 `none` 時用 CIMD，否則退回 DCR；callback `https://claude.ai/api/mcp/auth_callback`；Claude Code 用 loopback（埠號不固定）；未帶憑證的請求要回 401 才會開始登入；只用 PRM `authorization_servers` 的第一個；PRM 的 `resource` 必須等於使用者輸入的網址；`/token` 收 form-urlencoded、10 秒內回應（refresh 30 秒）；失效的 refresh token 要回 `invalid_grant`；連線來自 `160.79.104.0/21` | 只做 CIMD 就能接 Claude；伺服器必須公網可達 |
| Claude 自訂連接器的「固定標頭」 | 自訂連接器可設固定的 `Authorization` 標頭（Free、Pro、Max、Ultra、Team、Enterprise 方案）；Team、Enterprise 由 Owner 輸入一次、全組織共用同一把 | 個人方案現在就能用個人權杖接 Claude.ai（⚠️ 未實機驗證）；組織方案會讓全組織共用一個 Formwright 身分，不可接受，仍需要 OAuth |
| ChatGPT 連接器（官方 developer mode 頁只寫「授權伺服器宣告支援時可用 CIMD、也可在設定下用 DCR」，CIMD 支援 `none` 與 `private_key_jwt`，寫入動作預設要手動確認，https://developers.openai.com/api/docs/guides/developer-mode ；以下「優先用 CIMD」、client id 形式、固定 redirect 在該頁查無，⚠️ 未驗，列進 AC-31 實機） | 優先用 CIMD（client id 形如 `https://chatgpt.com/oauth/{callback_id}/client.json`），也支援 DCR 與預先註冊；授權伺服器符合 RFC 9207 時用固定 redirect `https://chatgpt.com/connector_platform_oauth_redirect`，否則用 `https://chatgpt.com/connector/oauth/{callback_id}`；PKCE S256 必要；不支援自訂 API key、不支援 machine-to-machine | ChatGPT 只能走 OAuth，這是 mcp4 必要性的主因 |
| OpenIddict | Apache-2.0；最新 7.10.1（2026-12-03），支援 .NET 8、9；發行說明與文件首頁沒有提到 CIMD、DCR、RFC 9728 | 評估見 §6.1 |
| Duende IdentityServer | 商用授權；社群版有營收門檻，且不適用於「再散布或替第三方建置軟體」⚠️ 只看過搜尋摘要 | 地端安裝版要散布，不考慮 |

**這版不做：**

| 項目 | 理由 |
|---|---|
| DCR（動態用戶端註冊，RFC 7591） | 規格已標 deprecated；Claude 官方文件明寫宣告兩個 metadata 條件時改用 CIMD（2026-12-05 查證）、ChatGPT 文件寫宣告支援時可用 CIMD；DCR 要開一個匿名可寫的註冊端點，多一張表與一條濫用防線。列為條件段 mcp4c：實機發現目標 client 只會 DCR 才做（§11） |
| 管理員預先註冊 client（輸入 client id／secret） | 目標 client 都支援 CIMD；預先註冊要多一個管理畫面與 secret 保管 |
| 機密 client（`client_secret_*`、`private_key_jwt`） | CIMD 的 Claude 與 ChatGPT 都以公開 client 身分交換；`private_key_jwt` 要驗對方 JWKS，成本高 |
| OpenID Connect（`id_token`、UserInfo、`openid` 範圍） | MCP 只要 OAuth；不當別人的登入來源 |
| 執行中加範圍（step-up，`insufficient_scope` 403） | `tools/list` 本來就依範圍過濾，AI 看不到範圍外的工具；要加寫入就在 AI 服務重新連線（§14.1 U-09） |
| `client_credentials`、裝置授權、token exchange | 規格與兩家 client 都不需要；維運服務帳號仍用部署注入的權杖（MCP 設計 §5.6） |
| 外接 IdP（Entra ID、Google）當授權伺服器 | 雲端版每客戶一套、帳號就在產品裡（MCP 設計 T13） |
| 瀏覽器端 client 的 CORS | 兩家都是伺服器端換權杖；Claude Code 是原生程式 |
| 地端安裝版沒有公開 https 網址時的連接器 | 連線來自 AI 服務商的雲端，必須公網可達（MCP 設計 U14、安裝版 D-05）；§10.2 |

## 2. ERP 對照

這是平台能力，不新增主檔或單據，不動 [ERP 資料模型](2026-11-10-erp-data-model-design.md) 的任何單據鏈。它只改「AI 用誰的身分、拿什麼憑證進來」，進來之後能做的事和 mcp1–mcp3 完全相同，所以銷售、採購、庫存、人事、設備保養與客戶自建模組一體適用，空系統也能用（只是沒有模組可查）。

外部 ERP 怎麼開放 OAuth 本輪沒有查證，不作為設計依據；取捨只依 MCP 規格與兩家 AI 服務的文件。

## 3. 現況盤點（main `b80efdd2`）

| 位置 | 現況 | mcp4 怎麼改 |
|---|---|---|
| `backend/src/DynamicModules.WebAPI/Mcp/McpGateMiddleware.cs` | `/mcp` 閘門：query string 不准帶權杖（看 `access_token`、`token`、`api_key` 與 `fwp_` 開頭的值）→ Origin → HTTPS → IP 降速 → Bearer 認證 → 換成權杖身分 → `AuditOrigin` → 政策擋下寫 `mcp.access`；401 一律 `WWW-Authenticate: Bearer` | Bearer 依前綴分流（`fwp_` 照舊、`fwa_` 走 OAuth）；query 檢查加 `fwa_`、`fwr_`；可用 OAuth 時 401 加 `resource_metadata`（§6.6） |
| `backend/src/DynamicModules.Application/Dynamic/McpService/Auth/AuthenticateMcpToken.cs` | 判斷順序固定：形狀 → 雜湊查列 → 撤銷、過期 → 範圍 → 帳號 → Demo 站 → 政策；通過後節流寫最後使用時間 | 新增 `AuthenticateMcpAccessTokenRequest`，查到 access token 後回到同一條「授權列 → 帳號 → Demo → 政策」路徑，多驗 audience 與 `mcp.oauthEnabled`（§6.6） |
| `backend/src/DynamicModules.Domain/Entities/Dynamic/McpToken.cs`（`Dynamic_McpToken`） | 個人權杖一列：雜湊、末四碼、範圍、建立、到期、最後使用、撤銷 | 一個 OAuth 授權也是一列，加種類與 client 欄位（§5.1）；速率、每日名額、最近呼叫、帳號連動撤銷、管理員撤銷全部沿用 |
| `backend/src/DynamicModules.Domain/Mcp/McpScopes.cs` | 六個範圍；`Issuable` 寫死 `business.*`（mcp3 改成依使用者算）；`Requires` 有 `business.write → business.read` | 同意頁可勾的範圍就是 `Issuable`（依使用者），`ops.*` 永遠不經 OAuth 發（§5.3） |
| `backend/src/DynamicModules.Domain/Mcp/McpSecrets.cs` | `fwp_` 權杖、`fwc_` 確認碼；SHA-256 小寫十六進位；`FixedTimeEquals` | 加 `fwa_`（access）、`fwr_`（refresh）、`fwo_`（授權碼）三種前綴，產生與雜湊共用 |
| `backend/src/DynamicModules.Application/Dynamic/McpService/McpTokenRevoker.cs` | 停用帳號、管理員重設密碼時撤銷全部有效權杖 | 授權是同一張表，自動涵蓋；不改 |
| `backend/src/DynamicModules.Application/Common/Security/ReauthVerifier.cs`（`IReauthVerifier`） | 密碼與第二因素的重新驗證，共用登入降速與帳號層猜碼上限；不能在交易內呼叫（au1 §8.9） | 同意頁需要重新驗證時照用（§7.2） |
| `backend/src/DynamicModules.WebAPI/Security/AuthCookies.cs` | session cookie 只放使用者 id 與 `stamp` | 加 `authTime` claim，判斷「剛登入」（§7.2） |
| `backend/src/DynamicModules.WebAPI/Security/SitePublicUrl.cs` | 站台網址讀 `App:PublicUrl`（舊鍵 `Ops:PublicUrl`），MCP 的伺服器網址與 Origin 檢查都用它 | issuer 與 resource 都由它推出；不是 https 或帶路徑時 OAuth 不提供（§6.2） |
| `backend/src/DynamicModules.WebAPI/Program.cs` | cookie 認證、`UseFormwrightMcpGate()`、`MapFormwrightMcp()` 在 SPA fallback 之前 | `.well-known` 與 `/oauth/*` 端點同樣掛在 SPA fallback 之前 |
| `backend/src/DynamicModules.Domain/Policies/PolicyDefinition.cs` | 政策型別 `Integer`、`Boolean`、`Choice`、`RoleSet`、`CodeList`（項目只收 `[a-z0-9]+`）、`Recipients`、`UtcOffset`、`CodeSet` | 網域清單放不進 `CodeList`，新增通用型別 `HostList`（§8.1） |
| `backend/src/DynamicModules.Application/Common/Audit/AuditActions.cs` | `mcp.access`、`mcp.token.create`、`mcp.token.revoke`、`mcp.token.revokeAll`、各工具 | 加三個 `mcp.oauth.*` 動作（§9） |
| `frontend/src/pages/account/AiTokensPage.vue`、`pages/system/AiAccessPage.vue`、`presentation/mcp/` | 個人與管理員的權杖列表（卡片）、建立對話框 | 卡片標示「連接器」與來源網域；新增同意頁（§10） |
| `frontend/src/router/auth-guard.ts` | 未登入時導到 `/login?redirect=<原路徑>` | 同意頁沿用，登入（含雙因素）後回來 |
| Demo 站 | `Demo:LoginEnabled` 開著時整個 MCP 停用；Demo 種子沒有任何權杖 | 照舊停用；§11.2 |

## 4. 已定決定（本設計照用，不再問）

| 出處 | 內容 |
|---|---|
| MCP 設計 §3 第 2 條（使用者裁決） | 第二段加 OAuth，給 Claude.ai、ChatGPT 的連接器；權限沿用使用者本身 |
| MCP 設計 §2 反目標、§5.7 | 不接受非本系統簽發的權杖、不轉送權杖；權杖權限不大於使用者 |
| MCP 設計 §9.6 | 遵守 PRM、AS metadata、PKCE S256、RFC 8707 並驗 audience、驗 `iss`；授權伺服器內建、同意頁由 Formwright 顯示並要求登入；每個 client 要使用者同意、redirect URI 精確比對、state 單次；OAuth 授權與個人權杖在同一個個人頁、同樣可撤銷，稽核的權杖欄記授權 id |
| MCP 設計 §10、U14（使用者 2026-11-12 確認） | 連接器只在雲端版支援；地端版對外開放是客戶 IT 的決定 |
| MCP 設計 T6、T13 | 個人權杖是不透明隨機值＋SHA-256；OAuth 用內建授權伺服器（候選函式庫在 mcp4 開工前查證，本文件 §6.1 結論是自建） |
| MCP 設計 §5.2 | 有效權限＝使用者權限 ∩ 範圍；寫入範圍要連同讀取範圍 |
| 使用者 2026-11-21 裁決 | 寫入範圍預設不勾 |
| au1-10（使用者確認） | 建 AI 權杖要重新輸入密碼，已綁雙因素另要驗證碼；權杖照常使用，不因雙因素狀態暫停；重設雙因素不撤銷權杖 |
| au1 Q4 | 寄信重設密碼撤銷全部 AI 權杖 |
| 權限軸 M8 | MCP 通道一律不能行使權限設定 |
| 安裝版 D-05（使用者 2026-11-26） | 第一版安裝版只管內網、http；要從外面連，手冊教 VPN 或 Cloudflare Tunnel，或改用雲端版 |
| mcp3 T-07 | `McpScopes.Issuable` 依使用者計算，後端單一來源 |

## 5. 資料模型

一個 migration（SQLite 與 PostgreSQL 各一，名稱 `McpOAuth`），在 mcp4a。時間一律 UTC、屬性名以 `Utc` 結尾；雜湊一律小寫十六進位、等值查詢；不用部分索引、不寫 raw SQL（MCP 設計 §13.3、§13.7）。

### 5.1 `Dynamic_McpToken` 加欄：一個授權就是一列（主控技術決定 T-03）

| 新欄 | 內容 |
|---|---|
| `Kind` | `personal`／`oauth`（20 字，既有列預設 `personal`） |
| `ClientId` | OAuth 才有：client 的 CIMD 網址（500 字，可空）；索引（`UserId`、`ClientId`） |
| `ClientName` | OAuth 才有：同意當下 CIMD 的 `client_name` 快照（100 字，可空；不可信文字，畫面一律當純文字顯示） |
| `RedirectHost` | OAuth 才有：redirect URI 的主機名稱（255 字，可空），畫面標示「來自 claude.ai」 |
| `Resource` | OAuth 才有：發權杖時的 canonical resource（500 字，可空），每次呼叫比對 audience |

- OAuth 列的 `Name` 存 `ClientName`（截到 100 字），`Last4` 存空字串，`TokenHash` 存一個從不外流的 32 bytes 隨機值的雜湊（維持非空唯一，主控技術決定 T-03）。`Scopes`、`CreatedUtc`、`ExpiresUtc`、`LastUsed*`、`Revoked*` 語意不變。
- 這樣做的好處：稽核的 `TokenId`、每分鐘與每日上限（MCP 設計 §8.2）、最近 50 筆呼叫、帳號連動撤銷（`McpTokenRevoker`）、管理員撤銷、保留期清理全部不必改。
- 撤銷原因（`McpRevokeReason`）加四個：`replaced`（被同一個 AI 服務的新連線取代）、`refreshReuse`（refresh token 被重複使用）、`codeReuse`（授權碼被重複使用）、`client`（AI 服務呼叫撤銷端點）。

### 5.2 `Dynamic_McpOAuthCode`（授權碼，新表）

| 欄位 | 內容 |
|---|---|
| Id | 自動編號主鍵 |
| CodeHash | `fwo_` 授權碼的 SHA-256；唯一索引 |
| RequestNonce | 同意請求憑證（§6.4）的隨機編號（32 字）；唯一索引，同一張憑證只能換一個碼 |
| UserId | 同意的人 |
| ClientId、ClientName、RedirectUri、RedirectHost | 同意當下的 client 與 redirect（RedirectUri 2000 字） |
| CodeChallenge | PKCE S256 challenge（43 字） |
| Scopes | 使用者勾選的範圍（逗號串接） |
| Resource | canonical resource |
| GrantExpiresUtc | 使用者選的授權到期時間（到期日當天營運時區結束） |
| RevokeExisting | 換發時是否撤銷同一 client 的舊授權（§7.3） |
| CreatedUtc、ExpiresUtc、UsedUtc | 建立、5 分鐘後到期、換發時間（可空） |
| IssuedTokenId | 換發出來的授權列 Id（可空；碼被重用時據此撤銷） |

### 5.3 `Dynamic_McpOAuthToken`（access 與 refresh，新表）

| 欄位 | 內容 |
|---|---|
| Id | 自動編號主鍵 |
| TokenId | 所屬授權（`Dynamic_McpToken.Id`）；索引 |
| Kind | `access`／`refresh` |
| TokenHash | SHA-256；唯一索引 |
| CreatedUtc、ExpiresUtc | access 是 1 小時（不超過授權到期），refresh 等於授權到期 |
| RotatedUtc | refresh 換新時填（可空）；條件式更新 `WHERE RotatedUtc IS NULL`，並行只有一個成功 |
| Scopes | 只有 access 用：refresh 帶 `scope` 縮小範圍時，這把 access token 的範圍（逗號串接，可空；空＝授權列的全部範圍）。實作時補（§14.3 I-01） |

- 不設外鍵（同 `McpToken` 的理由）；授權列被清理時一併刪除它的 token 列。
- 清理（接 `ops.upkeep`，主控技術決定 T-14）：授權碼結束（到期或使用）1 天後刪；access token 到期 1 天後刪；已輪替的 refresh token 保留到授權結束（到期或撤銷）再刪，重複使用偵測才查得到；授權列照既有規則隨 `ops.auditRetentionDays` 清。

### 5.4 範圍與權限對應

- OAuth 的 scope 字串就是既有範圍代碼：`business.read`、`business.write`、`design.read`、`design.write`（後兩者 mcp3 上線後才可勾）。`ops.read`、`ops.act` 永遠不經 OAuth 發（寫死：維運範圍只屬於維運服務帳號，MCP 設計 §5.6）。
- 同意頁可勾的範圍＝ client 要求的範圍 ∩ 這個人的 `Issuable`（mcp3 T-07，含 `mcp.designToolsEnabled` 判斷）；client 要求了不認得的 scope（例如 `offline_access`、`openid`）略過不報錯（主控技術決定 T-08）。
- 預設勾選＝可勾範圍 ∩ `McpScopes.DefaultChecked`（只有唯讀，使用者 2026-11-21 裁決延伸）；`Requires`（寫入要連同讀取）照舊檢查，缺了回 400，同建權杖的訊息。
- 有效權限仍是「使用者權限 ∩ 範圍」；「不提供給 AI」欄位、權限軸 M8、高風險確認、寫入迴圈全部照 mcp1–mcp3，OAuth 不放寬任何一項。

## 6. 授權伺服器與資源端

### 6.1 自建窄版，不用 OpenIddict（主控技術決定 T-01）

| 方案 | 授權 | 要我們自己補的 | 結論 |
|---|---|---|---|
| 自建窄版 | — | 全部，但範圍窄：授權碼＋PKCE、refresh 輪替、公開 client、CIMD、metadata 三份 | **採用** |
| OpenIddict 7.10 | Apache-2.0，可商用（已查證） | CIMD（client id 是網址、要在授權當下抓文件；OpenIddict 的 application store 預期 client 事先存在，要改寫解析流程）、RFC 9728（資源端，本來就要自己做）、和既有權杖列的橋接（稽核 `TokenId`、速率、撤銷都綁 `Dynamic_McpToken`）；另帶四張自己的表與兩份 migration | 不採用：最難的三件事它都不做，卻多一套 token 格式與表 |
| Duende IdentityServer | 商用；社群版不適用散布軟體 ⚠️ | — | 不考慮（地端安裝版要散布） |

自建的理由：

- 規格要求的子集很小，而且 repo 已經有全部基本元件：`McpSecrets`（隨機值、雜湊、固定時間比對）、Data Protection（au1 第二步憑證同一套）、`IReauthVerifier`、`McpAuthThrottle`、稽核 fail closed。
- 撤銷要即時：每次 `/mcp` 呼叫本來就查資料庫（MCP 設計 T6），不透明權杖比 JWT 簡單，audience 用列上的 `Resource` 比對即可。
- 帳號安全前例：TOTP 也是自己寫、不引入套件（au1 T7）。

自建的風險與對策：OAuth 實作錯一個細節就是漏洞。對策是功能刻意少（只有一種 grant 與一種 client）、PKCE 用 RFC 7636 附錄 B 的測試向量、逐條對照 OAuth 2.1 第 7 節安全考量寫測試（§12 AC-20–AC-28）、合併前另派不同模型家族做安全審查。

### 6.2 可用條件（部署層，主控技術決定 T-06）

OAuth 端點與 metadata 只在下列條件**全部**成立時提供，否則 `.well-known` 與 `/oauth/*` 回 404、`/mcp` 的 401 不帶 `resource_metadata`：

1. 站台網址（`App:PublicUrl`，舊鍵 `Ops:PublicUrl`）有設、是 `https`、沒有路徑（只有 scheme、host、port）。
2. 沒開 `Demo:LoginEnabled`。

- 不讀政策：metadata 端點每秒可能被探測，不碰資料庫；政策（`mcp.enabled`、`mcp.oauthEnabled` 等）在使用者走到同意頁時判斷，並用白話告訴他原因（§7.1），比讓 AI 服務顯示「連不上伺服器」清楚。
- 帶路徑的站台網址不支援：RFC 8414 的 metadata 要放在主機根目錄的 `/.well-known/` 下，產品若在反向代理的子路徑後面收不到。寫進可寫死清單與手冊。
- issuer＝站台網址去掉結尾斜線；canonical resource＝ issuer ＋ `/mcp`。比對 `resource` 參數時 scheme 與 host 不分大小寫、忽略結尾斜線（規格 SHOULD）。

### 6.3 metadata

**Protected Resource Metadata**：`GET /.well-known/oauth-protected-resource/mcp`，同內容也在 `GET /.well-known/oauth-protected-resource`（規格要求 client 依序試這兩個）。

```json
{
  "resource": "https://example.test/mcp",
  "authorization_servers": ["https://example.test"],
  "scopes_supported": ["business.read", "business.write", "design.read", "design.write"],
  "bearer_methods_supported": ["header"]
}
```

- `scopes_supported` 是固定清單（所有能經 OAuth 發的範圍），不依政策或使用者變化；實際可勾的由同意頁決定（主控技術決定 T-08）。不含 `offline_access`（規格 SHOULD NOT）。不放 `resource_name`（不把設計者輸入的站台名稱放進協定中繼資料，同 MCP 設計 §9.2 的精神）。
- 回應 `Cache-Control: max-age=300`。

**Authorization Server Metadata**：`GET /.well-known/oauth-authorization-server`。不提供 `openid-configuration`（不是 OIDC；client 依規格先試 RFC 8414）。

```json
{
  "issuer": "https://example.test",
  "authorization_endpoint": "https://example.test/oauth/authorize",
  "token_endpoint": "https://example.test/oauth/token",
  "revocation_endpoint": "https://example.test/oauth/revoke",
  "response_types_supported": ["code"],
  "grant_types_supported": ["authorization_code", "refresh_token"],
  "code_challenge_methods_supported": ["S256"],
  "token_endpoint_auth_methods_supported": ["none"],
  "revocation_endpoint_auth_methods_supported": ["none"],
  "client_id_metadata_document_supported": true,
  "authorization_response_iss_parameter_supported": true,
  "scopes_supported": ["business.read", "business.write", "design.read", "design.write", "offline_access"]
}
```

- 不宣告 `registration_endpoint`（DCR 不做）。Claude 依它的文件會因 `client_id_metadata_document_supported` 加 `none` 改用 CIMD；ChatGPT 優先用 CIMD。實機驗收確認（AC-30、AC-31）。
- `offline_access` 列在授權伺服器的 `scopes_supported`：Claude 看到它才會要求 refresh token。refresh token 一律發（授權伺服器可自行決定，規格允許），`offline_access` 只是被接受、不存進範圍。
- 宣告 `authorization_response_iss_parameter_supported: true`，所以每一個授權回應（成功與錯誤）都帶 `iss`，值與 `issuer` 逐字相同（ChatGPT 因此用固定 redirect）。

### 6.4 授權端點：`GET /oauth/authorize`

依序檢查，**redirect URI 確認可信之前的錯誤一律不導回 client**，改導到 Formwright 的錯誤畫面 `/account/ai-connect#error=<代碼>`（規格：不得把使用者導到不可信的網址）：

1. 可用條件（§6.2）不成立 → 404。
2. 來源 IP 降速（沿用 `McpAuthThrottle` 的數字，另開一個分區）。
3. `client_id` 必須是 `https` 網址、有路徑、預設埠、主機在政策 `mcp.oauthAllowedHosts` 內（完全相符，不做萬用字元）→ 否則 `clientNotAllowed`。
4. 抓 CIMD（§6.5）→ 失敗或格式不符 → `clientMetadataInvalid`。
5. `redirect_uri` 必須逐字等於 CIMD `redirect_uris` 的某一個（loopback 例外見下），而且：
   - `https` redirect 的主機也要在 `mcp.oauthAllowedHosts` 內；
   - loopback redirect（`http://127.0.0.1`、`http://localhost`、`http://[::1]`）只有 `mcp.oauthAllowLoopback` 為是才收，比對時忽略埠號（Claude Code 的做法，RFC 8252 §7.3）；
   - 不符 → `redirectUriInvalid`。
   - 這一步之後的錯誤才導回 client（帶 `error`、`state`、`iss`）。
6. `response_type` 不是 `code`、沒有 `code_challenge` 或 `code_challenge_method` 不是 `S256`、`resource` 有帶但不等於 canonical resource → 導回 `invalid_request`（resource 不符用 `invalid_target`，RFC 8707）。沒帶 `resource` 時綁 canonical resource。
7. 通過：把整份請求（client id、client 名稱、redirect URI、主機、是否 loopback、PKCE challenge、state、要求的範圍、resource、隨機編號、到期時間 10 分鐘）以 Data Protection 加密成「同意請求憑證」（purpose `mcp-oauth-request`），302 到 SPA 的同意頁 `/account/ai-connect#t=<憑證>`。憑證放在 `#` 後面，不進 access log、不隨 Referer 送出（比照 au1 §6.4 的連結權杖）。

- 這一步**不讀政策、不看登入狀態**：使用者是誰、能不能用，在同意頁判斷（§7.1）。這樣政策擋下時也能用白話說明，再帶 `access_denied` 回 AI 服務。
- `state` 原樣帶回；沒帶 `state` 也接受（PKCE 已擋 CSRF，OAuth 2.1 允許），回應不帶 `state`。

### 6.5 抓 CIMD（client id metadata document）

- 只抓 `https`、443 埠；DNS 解析後連線前檢查位址，拒絕 loopback、私有網段、link-local、CGNAT、multicast、未指定位址（擋 SSRF；主機已經過允許清單，這是第二層）；不跟隨轉址；連線與讀取合計 5 秒；回應上限 5 KB；`Content-Type` 要是 JSON。
- 驗證：`client_id` 逐字等於網址；有 `client_name`（截到 100 字）與非空的 `redirect_uris`；`token_endpoint_auth_method` 沒寫或是 `none`（其他值 → 不支援，`clientMetadataInvalid`）；`grant_types` 沒寫或含 `authorization_code`。
- 快取在記憶體：照回應的 `Cache-Control: max-age`，最短 5 分鐘、最長 24 小時，沒寫就 1 小時；抓失敗不快取。多實例各自快取（同 MCP 設計 §8.2 的單一實例前提）。
- 不顯示 client 的 logo（不讓使用者瀏覽器去抓外部圖片）。

### 6.6 `/mcp` 的認證分流與 401

`McpGateMiddleware` 的順序不變，只在「Bearer 認證」那一步依前綴分流：

| 前綴 | 路徑 |
|---|---|
| `fwp_` | 既有 `AuthenticateMcpTokenRequest`，完全不變 |
| `fwa_` | 新的 `AuthenticateMcpAccessTokenRequest`：形狀 → 雜湊查 `Dynamic_McpOAuthToken`（種類 `access`、未到期）→ 取授權列 → 授權列未撤銷、未到期、`Kind = oauth`、`Resource` 等於目前 canonical resource（audience，規格 MUST）→ 範圍可解析 → 帳號可用 → Demo 站 → 政策（既有的 `mcp.enabled`、允許對象，再加 `mcp.oauthEnabled`）→ 節流寫授權列的最後使用時間 |
| 其他 | 401 |

- 通過後填的 claim 與個人權杖相同，`McpClaims.Token` 是**授權列的 Id**；所以 `AuditOrigin`、速率、每日名額、工具範圍檢查全部不必改。
- query string 檢查多認 `fwa_`、`fwr_` 開頭的值。
- 401 回應：可用條件成立時改成 `WWW-Authenticate: Bearer resource_metadata="<issuer>/.well-known/oauth-protected-resource/mcp"`；不帶 `scope`（client 改用 PRM 的 `scopes_supported`）。不成立時照舊只有 `Bearer`。
- `mcp.oauthEnabled` 為否時，OAuth token 回 403，代碼 `oauthDisabled`；個人權杖不受影響。
- access token 失效（到期、授權被撤銷）一律 401：Claude 收到 401 會先用 refresh token 換，換不到（`invalid_grant`）就請使用者重新連線。

### 6.7 權杖端點：`POST /oauth/token`

- 只收 `application/x-www-form-urlencoded`（Claude 文件要求；ASP.NET 的表單繫結要關掉 antiforgery 檢查，否則會拒收）；回應 `Cache-Control: no-store`；錯誤照 RFC 6749 回 JSON `{ "error": "...", "error_description": "..." }`，HTTP 400。
- 來源 IP 降速：失敗（`invalid_grant`、`invalid_client`）計入同一個 `McpAuthThrottle` 分區。

**`grant_type=authorization_code`**（參數 `code`、`redirect_uri`、`client_id`、`code_verifier`、可選 `resource`）：

1. 依雜湊找碼；找不到、過期 → `invalid_grant`。
2. 碼已用過 → `invalid_grant`，並撤銷 `IssuedTokenId` 那個授權（原因 `codeReuse`，OAuth 2.1 §4.1.3 SHOULD）。
3. `client_id`、`redirect_uri` 逐字相符；`BASE64URL(SHA256(code_verifier))` 等於 challenge（固定時間比較）；`resource` 有帶就要等於碼上的 resource（不符 `invalid_target`）→ 否則 `invalid_grant`。
4. 重新確認帳號可用、政策允許（同 §6.6 的檢查）、每人上限（§7.3）→ 不過就 `invalid_grant`，並寫稽核原因。
5. 同一交易：條件式標記碼已用（`WHERE UsedUtc IS NULL`，影響 0 列照第 2 點處理）、`RevokeExisting` 為是時撤銷同一使用者同一 `ClientId` 的其他有效授權（原因 `replaced`）、新增授權列、新增一組 access 與 refresh、寫稽核 `mcp.oauth.exchange`。
6. 回 `access_token`、`token_type: Bearer`、`expires_in: 3600`、`refresh_token`、`scope`（實際範圍，空白分隔）。

**`grant_type=refresh_token`**（參數 `refresh_token`、`client_id`、可選 `scope`、`resource`）：

1. 依雜湊找 refresh；找不到、過期、授權列已撤銷或過期、`client_id` 不等於授權列的 `ClientId` → `invalid_grant`。
2. 已輪替過：輪替後 30 秒內再出現 → `invalid_grant`，不撤銷（client 並行換發的正常競態）；超過 30 秒 → `invalid_grant` 並撤銷整個授權（原因 `refreshReuse`），稽核 `mcp.oauth.exchange` 被拒、原因 `refreshReuse`。
3. `scope` 有帶時只能是授權範圍的子集（縮小只影響這次發的 access token，不改授權列），超出 → `invalid_scope`。
4. 重新確認帳號可用、政策允許、`ClientId` 的主機仍在允許清單；不過 → `invalid_grant`（政策關閉期間 refresh 會失敗，授權列不撤銷，政策打開後使用者要在 AI 服務重新連線）。
5. 同一交易：條件式標記舊 refresh 已輪替；發新的 access 與 refresh（refresh 到期仍是授權到期）。成功的 refresh 不寫稽核（每小時一次，量大、無資訊），只更新授權列的最後使用時間。

### 6.8 撤銷端點：`POST /oauth/revoke`（RFC 7009）

- 參數 `token`、`client_id`；`token` 是這個 client 的 access 或 refresh → 撤銷**整個授權**（原因 `client`），寫既有的 `mcp.token.revoke` 稽核。
- 依 RFC 7009，找不到或不屬於這個 client 也回 200（不透露權杖是否存在）。
- AI 服務會不會在使用者移除連接器時呼叫它 ⚠️ 未查證；不呼叫也沒關係，使用者可在 Formwright 撤銷。

## 7. 同意頁的流程與規則

### 7.1 進入同意頁

SPA 路由 `/account/ai-connect`（需登入；未登入時沿用 `auth-guard` 導到登入頁，登入與雙因素第二步完成後回來）。頁面讀 `#t=`，送 `POST /api/v3/dynamic/me/mcp/oauth/inspect { ticket }`。後端依序判斷，結果決定畫面：

| 判斷 | 不過時畫面 | 按鈕 |
|---|---|---|
| 憑證解得開、沒過期、隨機編號沒用過 | 「這個連線要求已過期或無效，請回到 AI 服務重新連線」 | 無（不知道要導回哪裡就不導） |
| `SessionMiddleware` 的既有閘門（強制雙因素綁定、必須改密碼） | 照既有流程先導去綁定或改密碼；憑證若在這期間過期，回上一列 | — |
| 帳號可用（非 Demo 帳號、啟用、不必改密碼） | 「你的帳號不能使用 AI 連線」 | 「返回 AI 服務」（帶 `access_denied`） |
| `mcp.enabled`、允許對象、政策可讀 | 沿用 `me/mcp` 的 `reason` 文案（已關閉、不在允許對象、設定有誤） | 同上 |
| `mcp.oauthEnabled` | 「系統管理員沒有開放 AI 服務連接器（例如 Claude、ChatGPT 網頁版）。仍可以用 AI 存取權杖連 Claude Code、Codex」 | 同上 |
| client 主機仍在允許清單 | 「系統管理員沒有允許 {host}」 | 同上 |
| 可勾範圍不是空的 | 「這個 AI 服務要求的權限，你目前都沒有」 | 同上 |

通過時回：client 名稱、client 主機、redirect 主機、是否 loopback、可勾範圍與預設勾選、到期日的預設與最晚（沿用個人權杖的兩項政策，§7.3）、是否需要重新驗證（§7.2）與是否需要驗證碼、這個人目前有效的「同一 client」授權數與最近使用時間、目前有效權杖與授權合計數與上限。

### 7.2 重新驗證（U-01）

- session 在 5 分鐘內完成登入（`authTime` claim，含雙因素第二步）→ 不再要求輸入；典型情境是「從 AI 服務跳過來、剛登入」。
- 否則同意頁要求目前密碼，帳號已啟用雙因素再加驗證碼或復原碼，和建個人權杖同一套（au1-10、§8.12）：走 `IReauthVerifier`，共用登入降速、帳號層猜碼上限、`account.reauthFailed` 稽核；外層驗證、內層交易，照 au1 §8.9 拆兩段。
- `authTime` 由 `AuthCookies.SignInAsync` 寫入（登入、第二步完成、Demo 一鍵登入都經過它）；上線前發的舊 cookie 沒有這個 claim，一律視為需要重新驗證。

### 7.3 允許與拒絕

`POST me/mcp/oauth/approve { ticket, scopes, expiresOn, revokeExisting, password?, code? }`：

1. 重跑 §7.1 全部判斷（憑證到期、帳號、政策、主機）。
2. 範圍：非空、都在可勾範圍內、`Requires` 滿足 → 否則 400，訊息沿用建權杖。
3. 到期日：明天到 `mcp.tokenMaxLifetimeDays`，預設 `mcp.tokenDefaultLifetimeDays`，當天營運時區結束失效（同個人權杖，U-02）。
4. 每人上限：有效的個人權杖＋授權合計不超過 `mcp.tokenMaxPerUser`；`revokeExisting` 為是時，會被取代的同 client 授權不計（U-07）。超過 → 409「已達每人上限 {N}，請先到 AI 存取權杖頁撤銷不用的」。
5. 需要重新驗證時照 §7.2。
6. 新增授權碼列（`RequestNonce` 唯一，同一張憑證按兩次只有第一次成功），寫稽核 `mcp.oauth.approve`（範圍、client 主機、redirect 主機，不存碼）。
7. 回 `{ redirectUrl }`＝ redirect URI ＋ `code`、`state`（有才帶）、`iss`；前端 `location.assign`。

`POST me/mcp/oauth/deny { ticket }`：憑證有效就回帶 `error=access_denied`、`state`、`iss` 的 `redirectUrl`，寫稽核 `mcp.oauth.deny`。§7.1 不過時的「返回 AI 服務」按鈕也走這個端點。

- 同一個 AI 服務重新連線（U-07）：同意頁在有舊授權時顯示「你已經連過 {client 名稱}（{N} 個連線，最近使用 {日期}）」與勾選框「同時撤銷舊的連線」，預設勾選；勾選的撤銷在 AI 服務完成換發時才執行（§6.7 第 5 點），中途放棄不會讓舊連線斷掉。
- 授權產生後，AI 服務在使用者的帳號底下呼叫工具；授權本身沒有「暫停」，只有撤銷與到期。

### 7.4 帳號事件與授權

| 事件 | 個人權杖 | OAuth 授權 | 依據 |
|---|---|---|---|
| 管理員停用帳號、管理員重設密碼、寄信重設密碼 | 全部撤銷 | 全部撤銷（同一張表） | MCP 設計 U4、au1 Q4 |
| 本人改密碼 | 不撤銷 | 不撤銷 | MCP 設計 U4 |
| 啟用、關閉、重設雙因素 | 不撤銷 | 不撤銷 | au1-10 |
| 被移出允許對象、政策關閉 | 保留，呼叫被拒 | 保留，呼叫與 refresh 被拒 | MCP 設計 §10 |
| 管理員從允許清單拿掉某個網域 | 不受影響 | access token 最多 1 小時內仍可用；refresh 被拒 | §6.7；要立刻停用就撤銷 |

## 8. 政策

### 8.1 新政策（政策頁「AI 連線（MCP）」分類）

| 代碼 | 說明 | 出廠 | 型別與範圍 | 段 |
|---|---|---|---|---|
| `mcp.oauthEnabled` | 允許 AI 服務連接器（Claude、ChatGPT 這類網頁或桌面版 AI 用 OAuth 連線） | 否 | Boolean，系統 | mcp4a（U-04） |
| `mcp.oauthAllowedHosts` | 允許的 AI 服務網域：client 文件網址與導回網址的主機都要在清單內 | `claude.ai,claude.com,chatgpt.com` | HostList，0–20 項，系統 | mcp4a（U-05） |
| `mcp.oauthAllowLoopback` | 允許本機程式（例如 Claude Code）用連接器授權 | 否 | Boolean，系統 | mcp4a（U-06） |

- 出廠的三個網域是 Claude 現行與預告的 callback 網域、ChatGPT 的 callback 與 CIMD 網域（已查證，§1）；之後 AI 服務換網域時，管理員自己加，不必等新版。
- **新政策型別 `HostList`**（通用能力，主控技術決定 T-12）：主機名稱清單；正規化成小寫、去前後空白、去重保留首次順序、逗號分隔；每項符合 `^[a-z0-9-]+(\.[a-z0-9-]+)+$`、不超過 253 字；不收 IP、不收萬用字元、不收 scheme 與埠。前端政策頁用多值文字輸入（同 `CodeList` 的編輯方式，多一行格式說明）。日後 Webhook 允許清單、寄信網域限制可直接用。
- 三項任一讀不到或壞值：OAuth 一律拒絕（fail closed），個人權杖不受影響；同意頁顯示「AI 連線設定有誤，請洽系統管理員」。

### 8.2 沿用的政策（不另設）

| 代碼 | OAuth 的用法 |
|---|---|
| `mcp.enabled`、`mcp.allowedGroups` | 同個人權杖 |
| `mcp.tokenDefaultLifetimeDays`、`mcp.tokenMaxLifetimeDays` | 同意頁到期日的預設與最晚（U-02） |
| `mcp.tokenMaxPerUser` | 個人權杖與授權合計（U-08）；政策頁說明改成「每人同時有效的權杖與連接器數」 |
| `mcp.callsPerMinute`、`mcp.callsPerDay`、`mcp.maxRows`、`mcp.highRiskTools`、`mcp.highRiskWithoutElicitation`、`mcp.designToolsEnabled` | 依授權列計，同個人權杖 |
| `ops.auditRetentionDays` | 授權列與稽核的保留 |

### 8.3 各開關組合下誰負責

| 組合 | 誰能用連接器 | 誰處理 |
|---|---|---|
| 站台沒有 https 公開網址（地端內網安裝版常見）或站台網址帶路徑 | 沒有人；AI 服務顯示連不上 | 客戶 IT 決定要不要對外開放（VPN、Tunnel）或改雲端版；個人權杖照常 |
| Demo 站 | 沒有人（整個 MCP 停用） | — |
| `mcp.enabled` 否 | 沒有人；同意頁說明已關閉 | 系統管理員 |
| `mcp.enabled` 是、`mcp.oauthEnabled` 否（出廠） | 沒有人；個人權杖照常 | 系統管理員決定要不要開放 |
| 兩者都是、`mcp.allowedGroups` 限定 | 群組成員；被移出群組的人授權保留、呼叫與 refresh 被拒 | 系統管理員管群組；使用者管自己的連接器 |
| 兩者都是、AI 服務網域不在清單 | 那個服務連不上；已發的 access token 最多 1 小時 | 系統管理員增刪網域 |
| 兩者都是、`mcp.oauthAllowLoopback` 否（出廠） | 網頁與桌面版 AI 可以；本機程式走連接器被擋，改用個人權杖 | 使用者自己建權杖 |
| 授權被撤銷（本人、管理員、帳號事件、重用偵測） | 該連線下一次呼叫起被拒；AI 服務請使用者重新連線 | 使用者在 AI 服務重新連線 |

## 9. 稽核

| 動作代碼 | 級別 | 何時寫 | 結果與原因 |
|---|---|---|---|
| `mcp.oauth.approve` | 一般寫入 | 同意頁按「允許」 | 成功；目標是本人；摘要記範圍、client 主機、redirect 主機、是否 loopback、到期日 |
| `mcp.oauth.deny` | 一般寫入 | 按「拒絕」或「返回 AI 服務」 | 被拒；原因 `userDenied` 或 §7.1 的擋下原因 |
| `mcp.oauth.exchange` | 一般寫入 | 授權碼換發、refresh 被判定重複使用 | 成功（目標是本人，稽核的權杖欄與摘要 `tokenId` 是新授權列，§14.3 I-04）；被拒原因 `codeReuse`、`refreshReuse`、`pkceMismatch`、`accountBlocked`、`policyDenied`、`limitReached` |
| 既有 `mcp.token.revoke`、`mcp.token.revokeAll` | 一般寫入 | 本人、管理員撤銷，或撤銷端點 | 原因多 `client`、`replaced` |
| 既有 `mcp.<工具>` | 照舊 | 每次工具呼叫 | `TokenId` 是授權列 Id |

- 授權碼、access token、refresh token、同意請求憑證的明文一律不進稽核與 log（同 MCP 設計 §9.3 的禁寫清單，加這四種）。
- 單純的認證失敗（壞 token）照既有：不寫稽核、只記 Information log 與 IP 降速。

## 10. 畫面

### 10.1 同意頁 `/account/ai-connect`（mcp4a）

由上而下：

1. 標題：「{client 名稱} 想連上你的 Formwright 帳號」。client 名稱是對方自報的文字，下一行固定顯示可信的來源：「由 **claude.ai** 提供・授權完成後會回到 **claude.ai**」（主機用粗體等寬字，可換行）。
2. 只有 loopback redirect 時，黃色警示：「這個連線會把授權交給你電腦上的程式。只有在你剛剛自己從終端機或桌面程式發起連線時才允許。」（規格 SHOULD）
3. 「以 {姓名}（{帳號}）的身分」。
4. 權限勾選：每個範圍一列，標籤與說明和建立權杖對話框相同；預設只勾讀取；勾寫入未勾讀取時，下方提示同建權杖。
5. 到期日：日期欄位，預設與最晚日期從 `inspect` 取，欄位下方「最晚 YYYY-MM-DD」。
6. 有舊授權時：「你已經連過 {client 名稱}…」與「同時撤銷舊的連線」勾選框（預設勾）。
7. 需要重新驗證時：密碼欄；已啟用雙因素時多一個 6 位數驗證碼欄與「改用復原碼」。
8. 說明一段：「AI 服務會用你的身分查詢與修改資料，看到的內容會送到該服務商，依它的條款處理。你可以隨時到『AI 存取權杖』頁撤銷。」連到手冊。
9. 按鈕：「允許」（主要）、「拒絕」。送出中兩個都停用；後端回 400 時欄位下方顯示訊息、不清掉已勾的範圍。

- 與 px1b 的確認頁（`/account/ai-confirm/:handle`，[平台小項目設計](2026-12-05-platform-small-items-design.md) §6.8）共用卡片樣式（置中卡片、寬度、按鈕排列、四種寬度規則），兩頁長得一致；哪一段先做就由它建樣式，另一段沿用。
- 版面：置中卡片，最大寬度 560px。390 寬時卡片滿版、按鈕上下排、範圍一列一個；820 以上按鈕並排靠右。1366、1920 同 820。四種寬度都不得橫向捲動；長 client 名稱與主機名稱自動換行（`overflow-wrap: anywhere`）。
- 淺色、深色主題都要驗；警示色沿用既有的警告樣式。
- 錯誤畫面（`#error=<代碼>` 或 §7.1 擋下）：同一張卡片只顯示原因與按鈕，不顯示任何 client 提供的文字以外的資訊。
- 四語 i18n：同意頁、錯誤代碼、範圍說明沿用既有鍵，新鍵放 `shared/i18n/<code>/ui.json`。

### 10.2 既有頁面

**mcp4a（最小呈現）**：個人「AI 存取權杖」頁與管理員「AI 連線」頁的卡片，`kind = oauth` 時名稱前加「連接器」標籤、末四碼改顯示「來自 {RedirectHost}」；撤銷與最近呼叫沿用。撤銷原因多四個文案（§5.1）。

**mcp4b（管理與說明）**：

- 個人頁分兩區：「AI 服務連接器」（OAuth 授權）與「存取權杖」；連接器區頂端說明怎麼連：「在 Claude 或 ChatGPT 新增自訂連接器，伺服器網址填 {serverUrl}」，附複製鈕；OAuth 不可用時說明原因（站台沒有 https 公開網址、管理員沒開放）。
- `GET me/mcp` 多回 `oauth: { available, reason }`，`reason` 是 `noPublicHttpsUrl`、`publicUrlHasPath`、`disabled`、`policyInvalid`；個人頁與管理員「說明」頁籤用它。
- 管理員「AI 連線」頁的權杖頁籤加「種類」篩選（全部、存取權杖、連接器）；「說明」頁籤加一段「AI 服務連接器」：開啟前要知道的事（服務商會保管 refresh token 到到期日、允許的網域清單、本機程式預設不允許）、目前可用狀態與原因。
- 四種寬度：兩區在 390 寬時上下排；篩選列換行；不得橫向捲動。

## 11. 切段、Demo、手冊與官網

### 11.1 切段

子段各自可上線，順序 mcp4a → mcp4b；mcp4c 有條件。相依：mcp1a、mcp1b、au1（都已上線）；與 mcp3 無相依（`Issuable` 依使用者計算若 mcp3 還沒上線，mcp4a 照當時的常數做，mcp3 上線時一起換）。

| 子段 | 範圍 | 驗收 |
|---|---|---|
| mcp4a 連接器授權 | migration `McpOAuth`（兩種資料庫）；`McpSecrets` 三種前綴；可用條件；PRM 與 AS metadata；授權、權杖、撤銷三個端點；CIMD 抓取與 SSRF 防護；閘門分流與 401 標頭；`authTime` claim；同意頁與 `inspect`／`approve`／`deny`；三項政策與 `HostList` 型別（含政策頁編輯）；三個稽核動作；清理；既有卡片的最小呈現；手冊 §24 新增一節；Claude.ai 與 ChatGPT 實機連線 | AC-01–AC-31 |
| mcp4b 管理與說明 | 個人頁兩區與連線說明；`me/mcp` 的 `oauth` 狀態；管理員種類篩選與說明頁籤；Demo 展示列；官網 | AC-32–AC-36 |
| mcp4c DCR（有條件） | 只有實機證明某個目標 client 不支援 CIMD 時才開工（MCP 設計 §9.6 已於 2026-12-05 更正為「宣告條件下走 CIMD」；mcp4a 實機若發現 Claude.ai 不走 CIMD，mcp4c 就變必要，見 §20 R-01）：`registration_endpoint`、`Dynamic_McpOAuthClient` 表、每 IP 註冊上限、未使用的註冊 30 天清除 | 另寫補充設計 |

- **前置（⏳ 外部）**：mcp4a 的實機驗收需要一個**非 Demo**、有 https 公開網址、Anthropic 與 OpenAI 連得到的測試站（Demo 站開著一鍵登入，MCP 整個停用）。目前 Render 時數用完、Demo 暫用 Azure；要另開一個測試實例或把 Azure 實例另起一份非 Demo 設定，由主控與使用者安排。沒有測試站時 mcp4a 只能宣稱整合測試通過，實機標「未驗證」。
- **ChatGPT developer mode 的方案限制、是否支援 Streamable HTTP 與 2026-07-28 協定** ⚠️ 未查證（MCP 設計 §18 第 8 條仍未解），在 AC-31 實測。

### 11.2 Demo 種子

- Demo 站開著 `Demo:LoginEnabled`，整個 MCP 停用（MCP 設計 §5.1），OAuth 的可用條件也不成立（§6.2），所以**同意流程在 Demo 站無可示範**；成功路徑與失敗分支（拒絕、政策關閉、主機不允許、碼重用、refresh 重用、撤銷後被拒）由整合測試涵蓋，本機實機驗收步驟寫進手冊新節。
- 看得到的部分（mcp4b）：Demo 種子替一個示範帳號（例：`sales01`）加兩列展示用授權——「Claude」（來自 claude.ai，有效，只有讀取）與「ChatGPT」（來自 chatgpt.com，已撤銷，原因「被新的連線取代」）——讓 AI 存取權杖頁的「連接器」區有東西可看。Demo 站的 MCP 本來就停用，這兩列不能真的拿來呼叫。政策頁看得到三項新政策（出廠值）。改種子前照 `.claude/rules/backend.md` 先 grep 既有斷言。

### 11.3 手冊（`docs/manual.md`）

- §24 開頭一句：除了權杖，也能從 Claude、ChatGPT 的網頁或桌面版用「連接器」連線（雲端版或有 https 公開網址的站台）。
- §24.1 政策清單加三項；「每人權杖數」改成「權杖與連接器數」。
- 新增一節「用 Claude、ChatGPT 的連接器連線」（編號依上線順序：mcp3 先上線就是 §24.10，否則 §24.9）：前提（管理員開啟兩個開關、站台要有 https 公開網址）；在 Claude、ChatGPT 新增自訂連接器的步驟（網址＝伺服器網址加 `/mcp`）；同意頁每一塊在講什麼；怎麼撤銷；為什麼本機程式預設不能用；地端安裝版要從外面連時的選項（照安裝版 D-05：VPN、Cloudflare Tunnel 或改雲端版，自行對外開放的風險）。
- §24.4「權杖外洩怎麼辦」加連接器：到個人頁撤銷那個連接器即可，AI 服務那邊下次呼叫就會要求重新連線。
- Claude 的「固定標頭」：Claude 個人方案的自訂連接器可以直接填 `Authorization: Bearer <個人權杖>` ⚠️ 未實機驗證，mcp4a 實機時一起驗；Team、Enterprise 方案的固定標頭是全組織共用一把，會讓所有人用同一個 Formwright 身分，手冊明寫不要這樣做，改用連接器。

### 11.4 官網

`site/index.html` 第 434 行附近的 AI 段落目前只寫 Claude、Codex。mcp4a 上線、實機驗過後，同一段改成「Claude、ChatGPT、Codex」並補一句「雲端版可直接從 Claude、ChatGPT 加連接器，用自己的帳號登入授權」；只寫已上線的事。改官網要驗四種寬度與淺色、深色主題。

## 12. 可驗收案例

標 `[api]` 的用整合測試（SQLite 與 PostgreSQL 各跑一次涉及新表的 repository 測試）；`[ui]` 用 vitest 與四種寬度走查；`[實機]` 在 §11.1 的測試站。

**metadata 與可用條件**

- **AC-01** `[api]` 站台網址 `https://example.test`：PRM 兩個路徑內容相同、`resource` 是 `https://example.test/mcp`；AS metadata 的 `issuer`、三個端點、`code_challenge_methods_supported` 只有 `S256`、`token_endpoint_auth_methods_supported` 只有 `none`、`client_id_metadata_document_supported` 與 `authorization_response_iss_parameter_supported` 為真、沒有 `registration_endpoint`。
- **AC-02** `[api]` 站台網址沒設、是 `http://…`、或是 `https://example.test/fw`、或開著 `Demo:LoginEnabled`：三個 `.well-known` 與 `/oauth/*` 都 404；`/mcp` 沒帶權杖回 401 且 `WWW-Authenticate` 只有 `Bearer`。
- **AC-03** `[api]` 可用時 `/mcp` 沒帶權杖回 401，`WWW-Authenticate` 含 `resource_metadata="https://example.test/.well-known/oauth-protected-resource/mcp"`。

**授權端點**

- **AC-04** `[api]` `client_id` 主機不在允許清單 → 302 到 `/account/ai-connect#error=clientNotAllowed`，沒有導回 client，也沒有對外抓任何文件。
- **AC-05** `[api]` CIMD 的 `client_id` 與網址不同、缺 `redirect_uris`、`token_endpoint_auth_method` 是 `client_secret_basic`、回應超過 5 KB、超過 5 秒、轉址 → 都是 `#error=clientMetadataInvalid`。
- **AC-06** `[api]` 允許清單內的主機解析到私有網段（測試以可替換的解析器模擬）→ 不連線，`clientMetadataInvalid`。
- **AC-07** `[api]` `redirect_uri` 不在 CIMD 清單、或主機不在允許清單 → `#error=redirectUriInvalid`，沒有導回。
- **AC-08** `[api]` loopback redirect：`mcp.oauthAllowLoopback` 否 → `redirectUriInvalid`；是 → 埠號不同的 `http://127.0.0.1:53111/callback` 與 `http://localhost:3118/callback` 都對得上 CIMD 的無埠寫法。
- **AC-09** `[api]` redirect 可信後：沒有 `code_challenge` → 導回 `error=invalid_request`、帶原 `state` 與 `iss`；`code_challenge_method=plain` 同；`resource=https://other.test/mcp` → `error=invalid_target`。
- **AC-10** `[api]` 正常請求 → 302 到 `/account/ai-connect#t=…`；同一份 CIMD 在快取期間第二次授權不再對外抓。

**同意頁**

- **AC-11** `[api]` `inspect`：`mcp.oauthEnabled` 否 → 回擋下原因 `oauthDisabled`；不在 `mcp.allowedGroups` → `notAllowed`；Demo 帳號 → `accountBlocked`；憑證過期 → 400 `oauthRequestExpired`。
- **AC-12** `[api]` client 要求 `business.read business.write design.read offline_access`，使用者沒有設計器權限：可勾範圍只有 `business.read`、`business.write`；預設勾選只有 `business.read`。
- **AC-13** `[api]` `approve` 只送 `business.write` → 400 `TokenScopeMissingRequired`；送不在可勾範圍的 `design.read` → 400 `TokenScopeInvalid`；到期日超過最長效期 → 400 並寫出允許範圍。
- **AC-14** `[api]` session 的 `authTime` 是 3 分鐘前 → 不要密碼即可 `approve`；是 10 分鐘前或沒有這個 claim → 沒帶密碼回 400 `reauthFailed`；已綁雙因素的帳號只帶密碼不帶碼 → 400；密碼錯計入登入降速並寫 `account.reauthFailed`。
- **AC-15** `[api]` 同一張憑證 `approve` 兩次：第二次回 409，只產生一個授權碼。
- **AC-16** `[api]` 有效權杖＋授權已達 `mcp.tokenMaxPerUser`：`revokeExisting` 否 → 409；同 client 有一個舊授權、`revokeExisting` 是 → 允許。
- **AC-17** `[api]` `deny` → `redirectUrl` 帶 `error=access_denied`、`state`、`iss`；稽核 `mcp.oauth.deny` 原因 `userDenied`。
- **AC-18** `[ui]` 同意頁：loopback 時顯示警示；client 名稱與主機以純文字顯示（名稱含 `<b>` 不被解讀）；需要重新驗證時才出現密碼欄；四種寬度、淺色與深色無橫向捲動。
- **AC-19** `[ui]` 未登入打開同意頁 → 導到登入頁；登入（含雙因素第二步）後回到同意頁且憑證仍在。

**權杖端點與安全**

- **AC-20** `[api]` PKCE：用 RFC 7636 附錄 B 的 verifier 與 challenge 換發成功；verifier 錯一個字 → `invalid_grant`，稽核原因 `pkceMismatch`。
- **AC-21** `[api]` 授權碼第二次使用 → `invalid_grant`，第一次換發出的授權被撤銷（原因 `codeReuse`），那組 access token 下一次呼叫 `/mcp` 回 401。
- **AC-22** `[api]` 授權碼 5 分鐘後換發 → `invalid_grant`；`redirect_uri` 與授權時不同 → `invalid_grant`；`client_id` 不同 → `invalid_grant`。
- **AC-23** `[api]` refresh 輪替：用 R1 換得 R2；10 秒內再用 R1 → `invalid_grant`、授權仍有效、R2 可用；40 秒後再用 R1 → `invalid_grant`、授權被撤銷（原因 `refreshReuse`）、R2 也失效。
- **AC-24** `[api]` refresh 帶 `scope=business.read`（授權有讀寫）→ 新 access token 只有讀；帶 `scope=design.read`（授權沒有）→ `invalid_scope`。
- **AC-25** `[api]` `/oauth/token` 送 JSON → 400 `invalid_request`；送 form-urlencoded 不被 antiforgery 擋；回應帶 `Cache-Control: no-store`。
- **AC-26** `[api]` audience：把授權列的 `Resource` 改成 `https://other.test/mcp`（模擬別的實例）→ 該 access token 呼叫 `/mcp` 回 401。
- **AC-27** `[api]` access token 放 query string（`?access_token=fwa_…`）→ 401 `tokenInQuery`；稽核、log 都找不到任何 `fwa_`、`fwr_`、`fwo_` 明文。
- **AC-28** `[api]` 帳號連動：管理員停用帳號 → 該人的個人權杖與授權都撤銷，refresh → `invalid_grant`；本人改密碼 → 授權仍有效；管理員重設雙因素 → 授權仍有效。

**對照與實機**

- **AC-29** `[api]` 對照：同一使用者以範圍相同的個人權杖與 OAuth access token 呼叫 `query_records` 與 `describe_module`，回傳完全相同；兩者的稽核 `Channel` 都是 MCP，`TokenId` 分別是權杖 Id 與授權列 Id；授權列的每日次數由稽核表正確計數；`mcp.oauthEnabled` 改否後 OAuth 回 403 `oauthDisabled`、個人權杖照常。
- **AC-30** `[實機]` Claude.ai 自訂連接器填 `<測試站>/mcp` → 跳到 Formwright 登入與同意頁（顯示「由 claude.ai 提供」）→ 允許後在 Claude 查到記錄；Formwright 個人頁出現「連接器」卡片；撤銷後 Claude 下一次呼叫要求重新連線。記下 Claude 實際用的是 CIMD 還是 DCR。
- **AC-31** `[實機]` ChatGPT developer mode 同上流程；記下 redirect URI 是固定的還是 callback 專屬的、transport 與協定版本；失敗時記錄原因並決定是否開 mcp4c。px1b 已上線時加測 `mcp.highRiskWithoutElicitation`＝`screen`（連結路線）：ChatGPT 提出高風險動作後，回覆裡有 Formwright 確認頁連結、站內通知鈴也有一份，使用者在確認頁按「確認執行」後 AI 重送才執行（px1，[平台小項目設計](2026-12-05-platform-small-items-design.md) §6.4、§6.10；Claude 網頁版 AC-30 同樣加測）。

**mcp4b**

- **AC-32** `[api]` `me/mcp` 的 `oauth.available` 與 `reason` 對應 AC-02 的四種部署狀態與 `mcp.oauthEnabled`。
- **AC-33** `[ui]` 個人頁分「AI 服務連接器」「存取權杖」兩區；連接器區顯示伺服器網址與複製鈕；不可用時顯示原因。
- **AC-34** `[ui]` 管理員權杖頁「種類」篩選三個選項正確；說明頁籤顯示連接器狀態。
- **AC-35** `[ui]` Demo 站 `sales01` 的 AI 存取權杖頁看到兩張展示用連接器卡片（有效一張、已撤銷一張，原因「被新的連線取代」）。
- **AC-36** `[ui]` 新畫面四種寬度、淺色與深色無橫向捲動；四語鍵集合一致。

## 13. 錯誤行為與訊息

後端訊息走 `IMessageCatalog`，四語；代碼是前後端與測試的契約。

| 位置 | 代碼 | 情境 | 繁中文案 |
|---|---|---|---|
| 同意頁錯誤畫面 | `clientNotAllowed` | client 主機不在允許清單 | 系統管理員沒有允許這個 AI 服務（{host}）連線。 |
| 同意頁錯誤畫面 | `clientMetadataInvalid` | 抓不到或看不懂 client 文件 | 無法確認這個 AI 服務的身分，請稍後再試或洽系統管理員。 |
| 同意頁錯誤畫面 | `redirectUriInvalid` | 導回網址不可信 | 這個連線要求的導回網址不被允許，已中止。 |
| 同意頁 | `oauthRequestExpired` | 憑證過期、無效或已用過 | 這個連線要求已過期或無效，請回到 AI 服務重新連線。 |
| 同意頁錯誤畫面 | `oauthRequestInvalid` | `state` 超過 1000 字（§14.3 B-04） | 這個連線要求的格式不正確，已中止。請回到 AI 服務重新連線，或洽系統管理員。 |
| 同意頁 | `oauthDisabled` | `mcp.oauthEnabled` 否 | 系統管理員沒有開放 AI 服務連接器。仍可以用 AI 存取權杖連 Claude Code、Codex。 |
| 同意頁 | `oauthPolicyInvalid` | 三項政策讀不到或壞值 | AI 連線設定有誤，請洽系統管理員。 |
| 同意頁 | `noIssuableScope` | 可勾範圍是空的 | 這個 AI 服務要求的權限，你目前都沒有。 |
| 同意頁 | `tokenLimitReached`（409） | 達每人上限 | 已達每人可同時使用的權杖與連接器上限（{N}），請先到「AI 存取權杖」頁撤銷不用的。 |
| 同意頁 | 沿用 `TokenScopeMissingRequired`、`TokenScopeInvalid`、`reauthFailed`、`reauthThrottled` | 範圍與重新驗證 | 沿用既有文案 |
| `/mcp` | `oauthDisabled`（403） | OAuth token、政策關閉 | 系統管理員已關閉 AI 服務連接器。 |
| `/oauth/token` | RFC 6749 代碼 | 見 §6.7 | `error_description` 用英文固定短句（給程式看，不夾帶使用者資料） |

- 授權端點與權杖端點的 `error_description` 一律固定英文，不含 client 提供的文字、不含使用者資訊。
- 同意頁與錯誤畫面只把 client 名稱當純文字顯示；不顯示 CIMD 的其他欄位（`client_uri`、`logo_uri`、`policy_uri`）。

## 14. 代為決定的事

### 14.1 使用者行為類

| 編號 | 裁決 | 題目 | 推薦（照做） | 具體例子 | 推薦理由 | 選錯的代價 |
|---|---|---|---|---|---|---|
| U-01 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 同意時要不要重新輸入密碼 | 5 分鐘內剛登入（含雙因素）就不必；否則要密碼，已綁雙因素再加驗證碼 | 小美在 Claude 按「連線」，瀏覽器跳到 Formwright 登入、輸入驗證碼，接著同意頁直接按「允許」；若她早上就登入了，同意頁會要她再輸一次密碼與驗證碼 | 和建個人權杖同等強度（au1-10），又不讓剛登入的人輸兩次 | 反過來「一律要輸」：每次連線都要輸兩次密碼；「一律不輸」：別人借用沒鎖的電腦就能替你發一張長效授權 |
| U-02 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 連接器的效期 | 同意頁選到期日，沿用個人權杖的預設（30 天）與最長（90 天）政策；到期後要在 AI 服務重新連線 | 小美允許時到期日預設 1 月 4 日，她改成 3 月 5 日；3 月 6 日起 Claude 會請她重新連線 | 一套效期規則，管理員只管一組數字；沒有永不過期（MCP 設計 §5.1） | 選「不設到期」：AI 服務商手上的 refresh token 永遠有效；另設一組政策：兩組數字容易調得不一致 |
| U-03 | 依既有裁決定案（使用者 2026-11-21 裁決：寫入範圍預設不勾） | 同意頁範圍預設 | 只預設勾讀取；寫入要自己勾（延伸使用者 2026-11-21 裁決） | Claude 要求讀寫，同意頁「新增與修改業務資料」沒有勾，小美要寫入就自己勾 | 與建權杖一致，最小權限 | 預設全勾：使用者一路按「允許」就把寫入權交給 AI |
| U-04 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 另設「允許 AI 服務連接器」開關 | 要，出廠關閉；開了個人權杖之後，連接器還要另外打開 | 管理員開了 AI 連線讓業務用 Claude Code；要讓大家用 ChatGPT 網頁版，還得再開這一項 | 連接器讓 AI 服務商長期保管 refresh token、連線來自公網，風險面和本機 CLI 不同，讓管理員明確選擇（同 mcp3-8 的做法） | 不設開關：一開 AI 連線就同時對所有雲端 AI 服務開放 |
| U-05 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 允許哪些 AI 服務網域 | 政策清單，出廠 `claude.ai`、`claude.com`、`chatgpt.com`，管理員可增刪 | 某天出現新的 AI 服務，管理員把它的網域加進清單後，同仁就能從那個服務連線 | 擋掉「有人做一個假 AI 服務騙同仁按允許」的釣魚；新服務不必等新版 | 不限網域：任何網站都能叫同仁的瀏覽器跳到同意頁，只靠使用者自己看主機名稱 |
| U-06 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 本機程式（Claude Code 的瀏覽器登入）能不能走連接器 | 預設不能，管理員可打開；本機程式照舊用個人權杖 | 工程師想讓 Claude Code 用瀏覽器登入取代貼權杖，要管理員打開「允許本機程式用連接器授權」 | 規格指出任何本機程式都能冒充 loopback client；Claude Code、Codex 已有權杖可用 | 預設允許：同仁電腦上的惡意程式可以借 Claude Code 的名義騙到授權 |
| U-07 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 同一個 AI 服務重新連線時舊連線怎麼辦 | 同意頁顯示舊連線，「同時撤銷舊的連線」預設勾；AI 服務真的拿到新權杖時才撤舊的 | 小美在 Claude 把連接器刪掉再加回來，同意頁提示「你已經連過 Claude（1 個連線）」，允許後舊的自動撤銷 | Claude、ChatGPT 斷線重連很常見，不處理會累積一堆不用的授權、很快撞到每人上限 | 不撤銷：清單越來越長、要手動清；強制撤銷：同一人用兩個 Claude 帳號連同一個 Formwright 帳號時會互相踢掉 |
| U-08 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 每人上限算不算連接器 | 算，個人權杖與連接器合計 `mcp.tokenMaxPerUser`（出廠 10） | 小美有 8 把權杖，再連 Claude、ChatGPT 就滿了，第 11 個會被擋並提示去撤銷 | 一條上限管住一個人手上的 AI 憑證總數，不多一條政策 | 分開算：每人可持有的憑證翻倍；另設政策：多一個數字要管 |
| U-09 | 主控裁決（2026-12-05 domain-advisor 分流，不另問） | 連上之後要加權限 | 不做執行中加權限；在 AI 服務移除連接器再加回來，同意頁重新勾 | 小美當初只給讀取，現在要 Claude 幫她建記錄，就在 Claude 重新連線並勾寫入 | AI 本來就看不到範圍外的工具；step-up 各家支援度不明 | 做 step-up：要處理各家 client 的不同行為，現在沒有需求 |
| U-10 | 依既有裁決定案（一鍵安裝版 D-05） | 地端安裝版沒有 https 公開網址時 | 不提供連接器，畫面說明原因與選項（VPN、Cloudflare Tunnel、改雲端版） | 內網安裝的客戶到個人頁看到「連接器需要站台有 https 公開網址」 | 連線來自 AI 服務商的雲端，沒有公網就不可能成功（沿用 MCP 設計 U14、安裝版 D-05） | 硬要支援：要替客戶處理憑證與對外開放，超出安裝版第一版範圍 |
| U-11 | 依既有裁決定案（MCP 設計 §9.6：同一個個人頁、同樣可撤銷） | 個人頁怎麼呈現 | 同一頁分「AI 服務連接器」「存取權杖」兩區；管理員頁同一張表加種類篩選 | 小美在同一頁看到兩個連接器與三把權杖，撤銷方式相同 | MCP 設計 §9.6 已定「同一個個人頁、同樣可撤銷」，分區只是讓人分得清 | 另開一頁：使用者要去兩個地方找自己的 AI 憑證 |

### 14.2 技術類（主控技術決定，可推翻）

| 編號 | 決定 | 理由 |
|---|---|---|
| T-01 | 自建窄版授權伺服器，不用 OpenIddict | §6.1：CIMD、RFC 9728、與既有權杖列的橋接都要自己做，套件只多一套表與格式 |
| T-02 | access、refresh、授權碼都是不透明隨機值（32 bytes，前綴 `fwa_`、`fwr_`、`fwo_`）存 SHA-256；不用 JWT | 每次呼叫都查庫才能即時撤銷（MCP 設計 T6）；audience 存在授權列 |
| T-03 | 一個授權＝`Dynamic_McpToken` 一列（`Kind = oauth`），佔位 `TokenHash` 維持非空唯一 | 稽核、速率、每日名額、撤銷、清理全部沿用；不動既有欄位的可空性 |
| T-04 | 只做 CIMD；DCR 列條件段 mcp4c | 規格標 DCR deprecated（官方連接器頁沒有稱 deprecated，那是 MCP 規格的說法）；Claude 官方文件寫宣告 CIMD 條件時用 CIMD（2026-12-05 查證，MCP 設計 §9.6 已同步更正）；省掉匿名註冊端點與一張表。AC-30 實機仍要確認，見 §20 |
| T-05 | 只支援公開 client（`none`） | 兩家的 CIMD 都以公開 client 交換；PKCE 已綁定授權碼 |
| T-06 | 可用條件只看部署（https、無路徑的站台網址、非 Demo），不讀政策 | metadata 端點不碰資料庫；政策擋下時在同意頁用白話說 |
| T-07 | 授權回應一律帶 `iss` 並宣告 | 規格 SHOULD、下一版預告 MUST；ChatGPT 因此用固定 redirect |
| T-08 | PRM `scopes_supported` 固定列四個可經 OAuth 發的範圍；不認得的 scope 略過；refresh token 一律發 | client 依規格會要全部，實際可勾由同意頁依使用者決定；`offline_access` 只是讓 Claude 願意收 refresh |
| T-09 | access token 1 小時、授權碼 5 分鐘、同意請求憑證 10 分鐘、「剛登入」5 分鐘 | 規格建議短效 access token；撤銷本來就即時，1 小時只影響外洩窗口與 refresh 頻率 |
| T-10 | refresh 輪替，輪替後 30 秒內重用只拒絕、超過就撤銷整個授權 | public client 規格 MUST 輪替；30 秒容許 client 並行換發，不讓正常競態把連線整個撤掉 |
| T-11 | 同意請求憑證用 Data Protection（purpose `mcp-oauth-request`）放在 `#` 後；單次使用靠授權碼表的 `RequestNonce` 唯一索引 | 不多一張暫存表；同 au1 第二步憑證的做法；多實例也安全 |
| T-12 | 新政策型別 `HostList` | 網域放不進 `CodeList`（只收 `[a-z0-9]+`）；通用型別，Webhook、寄信網域限制可沿用 |
| T-13 | CIMD 抓取：https／443、DNS 後擋內部位址、不轉址、5 秒、5 KB、記憶體快取 5 分鐘到 24 小時 | 規格要求考慮 SSRF；允許清單是第一層，位址檢查是第二層 |
| T-14 | 已輪替的 refresh 保留到授權結束；access 與授權碼結束 1 天後清 | 使用者幾天沒用 AI 時，仍偵測得到被偷的舊 refresh |
| T-15 | 成功的 refresh 不寫稽核，只更新最後使用時間 | 每個連線每小時一次，沒有資訊量 |
| T-16 | 不提供 `openid-configuration`、不做 CORS | 不是 OIDC；兩家都是伺服器端換權杖 |
| T-17 | 撤銷端點撤銷整個授權 | 使用者在 AI 服務移除連接器時，最可能的意思就是整個斷開 |
| T-18 | 同意頁路由 `/account/ai-connect`，不放在 `/oauth/` 底下 | `/oauth/*` 是伺服器端點，避免與 SPA fallback 混淆；放在 account 底下沿用登入守衛 |
| T-19 | `authTime` claim 在 `AuthCookies.SignInAsync` 寫 | 登入、第二步、Demo 一鍵登入都經過它，一處改完 |
| T-20 | 帶路徑的站台網址不提供 OAuth | RFC 8414 metadata 在主機根目錄，子路徑部署收不到；產品部署都在根目錄 |

### 14.3 實作時代為決定的事（mcp4a，2026-12-10）

實作者依「設計沒寫到的使用者行為取最保守（拒絕、fail closed）」代為決定，交主控確認；技術類可推翻。

**使用者行為類（主控裁決待確認）**

| 編號 | 決定 | 理由 |
|---|---|---|
| B-01 | 改密碼、啟用與關閉雙因素後重簽的 cookie 沿用原本的 `authTime`，不算「剛登入」；只有完成登入（含雙因素第二步、Demo 一鍵登入）才更新 | 這些都不是重新登入；改密碼只驗舊密碼，若算剛登入，已綁雙因素的人可藉改密碼略過同意頁的驗證碼（r2 審查必修） |
| B-02 | 所有會保存同意頁目的地的導頁（未登入、登入過期、服務暫時不可用、強制改密碼、強制綁雙因素），同意請求憑證都暫存在這個分頁的 sessionStorage，`redirect` 只帶 `/account/ai-connect`；同意頁讀完就刪。強制改密碼、綁雙因素完成後回同意頁續行（§7.1）。sessionStorage 不可用時顯示「已過期或無效」 | 憑證放進 query 會在重新整理時送到伺服器、留在網址列；AC-19 要登入後憑證仍在 |
| B-03 | 授權端點的 query、權杖與撤銷端點的 form 有重複參數一律 400（授權端點不導回） | RFC 6749 §3.1、§3.2 要求重複參數視為錯誤；不猜要用哪一個 |
| B-04 | `state` 超過 1000 字不導回，顯示 Formwright 錯誤畫面 `oauthRequestInvalid`（沒有返回鈕） | 防止把超長字串塞進同意請求憑證與導回網址；RFC 6749 §4.1.2.1 的錯誤回應要原樣帶回 state，做不到就不送 |
| B-05 | 授權碼重用的判斷在到期檢查之前：過期的碼被第二次使用仍撤銷第一次換發的授權 | 碼被重用就代表外洩，不管有沒有過期 |
| B-06 | 換發時再檢查一次每人上限（`revokeExisting` 時扣掉同 client 的舊授權）；超過回 `invalid_grant`、稽核原因 `limitReached` | 同意與換發之間可能另建了權杖；上限不能只在同意頁擋 |
| B-07 | 同意頁的錯誤畫面分兩種：授權端點帶回的錯誤與無效憑證只顯示原因、沒有返回鈕（不知道該導回哪裡）；inspect 判定被擋時有「返回 AI 服務」鈕，按下等同拒絕，稽核原因是擋下原因 | redirect 可信之前不導回（§15）；被擋時讓 AI 服務收到 `access_denied` 而不是一直等 |
| B-08 | 同一張憑證已換過碼再按允許回 409（代碼與文案同「已過期或無效」`oauthRequestExpired`）；被擋時按允許回 403 | 與 AC-15 一致；畫面只顯示後端訊息 |
| B-09 | 同意頁開著超過「剛登入」時限再按允許，收到需要重新驗證時重新 inspect，已勾的範圍與到期日不動，畫面補出密碼（與驗證碼）欄 | U-01 的本意：剛登入免輸、否則要輸；不讓人卡在一個按了也過不去的畫面 |

**技術類（可推翻）**

| 編號 | 決定 | 理由 |
|---|---|---|
| I-01 | `Dynamic_McpOAuthToken` 加 `Scopes`（§5.3） | AC-24 要求 refresh 縮小範圍後新 access token 只有讀；範圍要跟著 access token 存，不能改授權列（會連 refresh 一起縮） |
| I-02 | refresh 時政策不允許（帳號、群組、關閉、網域拿掉）只回 `invalid_grant`，不撤銷、不寫稽核 | 政策恢復後連線可繼續用（§7.4 表「保留，refresh 被拒」）；同 T-15 不記沒有資訊量的稽核 |
| I-03 | 撤銷端點撤銷時 `RevokedBy` 記授權擁有者、原因 `client`，稽核 `mcp.token.revoke` 的行為者也是擁有者 | 呼叫的是 AI 服務、代表的是擁有者；撤銷端點沒有其他身分可記 |
| I-04 | `mcp.oauth.exchange` 的稽核目標是本人，授權列 Id 記在稽核的權杖欄與摘要 `tokenId` | 和 `mcp.token.create`、`mcp.token.revoke` 一樣以人為目標，稽核頁依人篩選時查得到 |
| I-05 | CIMD 抓取：主機解析出的任一位址不是公網就整個拒絕（不挑一個公網位址連） | 防 DNS 混合回應；連線時只連已檢查過的位址（防 DNS rebinding） |
| I-06 | 同意請求憑證上限 8192 字，加密後超過就在 redirect 已可信的階段導回 `invalid_request`（帶回 state），不發出同意頁一定拒絕的憑證；CIMD 快取最多 200 筆（滿了先清過期、仍滿就全清） | 技術限制，防記憶體被灌；欄位各自在上限內，JSON 跳脫與加密後仍可能超過 |
| I-07 | 同意頁 `approve` 的範圍錯誤沿用個人權杖的訊息，另帶機器代碼 `tokenScopeInvalid`、`tokenScopeMissingRequired`（camelCase，同其他代碼） | AC-13 要可判讀的代碼；個人權杖原本只回訊息 |
| I-08 | 授權碼、權杖端點共用 MCP 認證的 IP 降速（分區 `oauth\|<IP>`），`invalid_scope` 不計失敗，其餘被拒的換發計失敗 | 不多一套降速；分區避免和 `/mcp` 的失敗互相影響 |
| I-09 | 前端頁面（`index.html`）一律帶 CSP `frame-ancestors 'none'` 與 `X-Frame-Options: DENY`，整個 SPA 都加 | 同意頁防 clickjacking（同站不同 origin 的 iframe 仍帶得到 `SameSite=Lax` cookie）；前端沒有頁面需要被嵌入（列印預覽用 srcdoc），整站加最簡單、不會漏 |

### 14.4 實作時代為決定的事（mcp4b，2026-12-10）

依同一原則：設計沒寫到的使用者行為取最保守（不開放、不揭露），交主控確認；技術類可推翻。

**使用者行為類（主控裁決待確認）**

| 編號 | 決定 | 理由 |
|---|---|---|
| B-10 | 連接器區只在本人能用 AI 連線（`canUse`）而且 `oauth.available` 時顯示伺服器網址與複製鈕；本人不能用時改寫「目前不能新增連接器，原因見本頁上方」，不另列站台層級的原因 | 給不能用的人網址只會讓他在 AI 服務連到一半被擋；頁面頂端已有他的原因，Demo 站不會同時出現兩種互相矛盾的說法 |
| B-11 | Demo 站的 `oauth.reason` 回 `disabled` | §10.2 只定四個代碼，Demo 站是「這個站台不開放」，不是網址問題 |
| B-12 | 兩筆展示用連接器只在 Demo 站（`Demo:LoginEnabled`）產生；客戶安裝按「產生 Demo 資料」不寫 | 管理員在正式站台看到不存在的 Claude、ChatGPT 對外連線，容易當成帳號被盜用；同維運中心示範種子的做法 |
| B-13 | 個人頁撤銷連接器（`kind = oauth`）時，確認框標題與說明用連接器字樣（「撤銷連接器「{name}」？」「撤銷後，這個 AI 服務會立刻連不上，下次使用要重新連線，而且無法復原。」）；個人權杖維持原文 | 連接器沒有使用者拿得到的權杖，說「權杖」看不懂撤掉的是什麼、之後要怎麼接回來 |

**技術類（可推翻）**

| 編號 | 決定 | 理由 |
|---|---|---|
| I-10 | `oauth` 的判斷順序：部署條件（`McpOAuthAvailability.Check`，`/oauth/*` 的 404 用同一份）→ `mcp.enabled` → 連接器三項政策；不看允許對象與帳號狀態（那是 `canUse`） | 與同意頁的順序一致；`oauth` 是站台層級，管理員「說明」頁籤直接用自己的 `me/mcp` |
| I-11 | 連接器可用時 `serverUrl` 取 canonical resource（站台網址正規化後加 `/mcp`） | Claude 要求使用者填的網址等於 metadata 的 `resource`；站台網址寫了大寫主機或 `:443` 時才有差別 |
| I-12 | 管理員清單的種類篩選在後端（`system/mcp/tokens?kind=personal\|oauth`），未知值回 400 | 同既有的使用者、狀態篩選 |
| I-13 | 展示列用佔位雜湊、不建 access／refresh、`Resource` 留空，效期取政策的最長效期 | 沒有任何憑證能呼叫。展示狀態靠 Demo 每日重建維持：跨過到期日有效列會變過期，撤銷列依既有保留政策會被清理，不另改清理規則 |

## 15. 可寫死清單

| 項目 | 性質 |
|---|---|
| 只有授權碼＋PKCE S256；不收 `plain`、implicit、password、`client_credentials` | 安全 |
| 只支援公開 client；client 一律用 CIMD 識別（mcp4c 前） | 安全、平台功能清單 |
| `ops.*` 範圍永遠不經 OAuth 發 | 安全與權限檢查 |
| 同意頁可勾範圍＝要求 ∩ `Issuable`；`Requires` 照舊 | 安全與權限檢查 |
| redirect URI 逐字比對；只有 loopback 忽略埠號；`https` redirect 與 client 文件的主機都要在允許清單（不做萬用字元） | 安全 |
| redirect 可信之前的錯誤不導回 client | 安全 |
| 授權回應一律帶 `iss`；`error_description` 固定英文、不含使用者資料 | 安全 |
| access token 1 小時；授權碼 5 分鐘、單次；同意請求憑證 10 分鐘、單次；「剛登入」5 分鐘 | 安全 |
| refresh 每次輪替；30 秒寬限；超過撤銷整個授權；授權碼重用撤銷授權 | 安全 |
| 權杖與碼都是 32 bytes 隨機值、前綴 `fwa_`／`fwr_`／`fwo_`、只存 SHA-256、固定時間比對 | 安全 |
| 每次 `/mcp` 呼叫比對授權列的 `Resource`（audience） | 安全（規格 MUST） |
| CIMD 抓取：https／443、擋內部位址、不轉址、5 秒、5 KB、快取 5 分鐘–24 小時；不顯示 logo；client 名稱 100 字 | 安全、技術限制 |
| 可用條件：站台網址是 https、沒有路徑、非 Demo 站 | 技術限制 |
| `/oauth/token` 只收 form-urlencoded、回 `no-store` | 技術限制（RFC 6749） |
| 授權碼、token、同意請求憑證明文不進稽核與 log | 安全 |
| `HostList` 每項格式與 253 字、最多 20 項 | 技術限制 |
| 資料保留：授權碼與 access 結束 1 天後清、已輪替 refresh 保留到授權結束 | 技術限制 |
| `state` 最長 1000 字；同意請求憑證最長 8192 字；CIMD 快取最多 200 筆；重複參數拒絕（§14.3） | 技術限制、安全 |
| 前端頁面禁止被嵌入（`frame-ancestors 'none'`、`X-Frame-Options: DENY`） | 安全 |
| CIMD 主機解析出任一非公網位址就拒絕；只連已檢查過的位址 | 安全 |
| Demo 站的兩筆展示用連接器（帳號 `sales01`、名稱、主機、幾天前建立與撤銷，§11.2） | Demo 種子資料 |

數量上限、效期、開關、網域清單都是政策（§8），不寫死。

## 16. 來源（2026-12-05 查證）

- MCP 規格 2026-07-28 authorization：https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization （2025-11-25 版亦讀過對照）
- Claude 連接器認證：https://claude.com/docs/connectors/building/authentication.md
- ChatGPT Apps SDK 認證：https://developers.openai.com/apps-sdk/build/auth
- OpenIddict：https://github.com/openiddict/openiddict-core （授權）、https://github.com/openiddict/openiddict-core/releases （7.10.1）
- Duende 社群版條款 ⚠️ 只看過搜尋摘要：https://duendesoftware.com/products/communityedition

## 17. 宗旨檢查（`formwright-purpose-check`）

1. **機制還是政策**：通過。授權流程、token 格式、驗證規則是平台機制與安全檢查（§15）；開關、網域清單、loopback、效期、每人上限、呼叫上限都是政策（§8），效期與上限沿用既有政策。
2. **寫死掃描**：設計階段不適用；實作審查時跑。§15 已列出預期會命中的常數。
3. **單一來源**：通過。可勾範圍只在後端 `Issuable` 算、前端照 `inspect` 顯示；效期與上限沿用同一組政策；網域清單一份同時管 client 文件與 redirect。
4. **兩個應用程式**：通過。OAuth 只換「進門的憑證」，CRM、進銷存、人事、MES 與自建模組的工具一體適用；`HostList` 型別也是通用的。
5. **空系統**：通過。不開任何應用程式時照樣能授權、`whoami` 與 `list_modules` 正常（清單為空）。
6. **套件只用定義組成**：不適用（不動積木包與套件格式）。
7. **ERP 對照**：通過，有 §2；平台能力，不新增主檔或單據。
8. **權限 fail closed、驗證不只在前端、沒有執行期 DDL**：通過。三項新政策讀不到就拒絕 OAuth；所有檢查在後端（同意頁只顯示）；只有一個 EF migration，沒有執行期 DDL。
9. **不限產業**：通過。取捨只跟 AI 服務與部署方式有關，與產業無關。

## 18. 需同步修改的既有文件（本設計不改，交主控）

**同步狀態（2026-12-05）：** 下列 1～5 項已同步（roadmap 拆 mcp4a～mcp4c、feature.md 三項、MCP 設計、帳號安全、政策設定、安裝版）。`docs/manual.md` §24 與 `site/` 只寫已上線的事，隨 mcp4a 上線時同步（§11.3、§11.4），本次不改。

1. [MCP 設計](2026-11-11-mcp-server-design.md)：
   - §9.6「client 註冊支援 CIMD 與 DCR：DCR 已 deprecated，但 Claude.ai 預設仍走 DCR」改成「只做 CIMD（依 Claude 官方文件，宣告 CIMD 時改用 CIMD，2026-12-05 查證；⚠️ 實機未驗，若 Claude.ai 實際仍走 DCR 則 mcp4c 變必要，見 mcp4 設計 §20 R-01）；DCR 列條件段 mcp4c」，並連到本文件。
   - §12 分段表 mcp4 列：範圍改成「見 mcp4 設計」，拿掉「CIMD 與 DCR」的 DCR；驗收補「需要非 Demo 的 https 測試站」。
   - §16 T13「候選函式庫 OpenIddict，授權與版本在 mcp4 開工前查證」補結論：自建，理由見本文件 §6.1。
   - §18 第 7 條（Claude.ai 靜態標頭）：改成「已查證（2026-12-05）：自訂連接器支援固定標頭；個人方案可用個人權杖，組織方案全組織共用一把、不建議」，實機結果待 mcp4a。
   - §14 政策目錄加三項；§15 可寫死清單加本文件 §15；§5.3 第 6 點之後補「OAuth access token 的分流見 mcp4 設計 §6.6」；§8.1 表「權杖」列的「mcp4 之後是 OAuth 授權 id」改成「OAuth 時是授權列的 Id（同一張表）」。
2. [帳號安全設計](2026-11-21-account-security-design.md) §8.12：補一句「OAuth 同意頁的重新驗證同一套，5 分鐘內剛登入免輸（mcp4 U-01）」；session cookie 多 `authTime` claim。
3. [政策設定設計](2026-11-11-policy-settings-design.md)：政策型別清單加 `HostList`。
4. `docs/feature.md` mcp4 行：改成連到本文件、列 mcp4a、mcp4b、mcp4c（條件）；`docs/roadmap.md` mcp4 列同步子段。
5. [一鍵安裝版設計](2026-11-26-installer-design.md)：非目標「外網連線與 HTTPS」補一句「AI 服務連接器（mcp4）因此不提供，見 mcp4 設計 U-10」。

## 19. 與其他段的相依

- **前置（已上線）**：mcp1a、mcp1b、mcp2a、mcp2b、au1、權限軸。
- **mcp3**：不相依。`Issuable` 依使用者計算是 mcp3 T-07 的改動；mcp4 先上線就先用常數版本，誰後上線誰負責接上。手冊新節編號依上線順序。
- **mcpO1／mcpO2**：不相依；維運服務帳號仍用部署注入的權杖，`ops.*` 不經 OAuth。
- **外部前置**：非 Demo 的 https 測試站（§11.1）。

## 20. 風險與實機待驗

| 編號 | 內容 | 處置 |
|---|---|---|
| R-01 | 已由官方文件支持（2026-12-05 查證）：本設計 T-04 只做 CIMD，Claude 官方連接器文件寫 `client_id_metadata_document_supported: true` 與 `token_endpoint_auth_methods_supported` 含 `none` 時用 CIMD；[MCP 設計](2026-11-11-mcp-server-design.md) §9.6 原寫「Claude.ai 預設仍走 DCR」已更正；仍沒有實機證據 | mcp4a 實機（AC-30）記下 Claude 實際用 CIMD 還是 DCR；若 Claude.ai 不走 CIMD，mcp4c（DCR）從條件段變必要，mcp4a 的驗收也要改成「CIMD 之外另走 DCR 才連得上」 |
| R-02 | ⚠️ 未驗證：ChatGPT developer mode 的方案限制、是否支援 Streamable HTTP 與 2026-07-28 協定（MCP 設計 §18 第 8 條仍未解） | AC-31 實測 |
| R-03 | ⚠️ 未驗證：Claude 個人方案的固定標頭可直接填個人權杖 | 手冊 §24 新節上線前實機驗（§11.3） |
| R-04 | 沒有非 Demo、有 https 公開網址的測試站就無法實機驗收 | §11.1 前置；沒有時 mcp4a 只宣稱整合測試通過，實機標「未驗證」 |
