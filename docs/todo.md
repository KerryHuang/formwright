# 待辦

跨 session、又不屬於任何功能的雜事。一行一項、動詞開頭，冒號後寫脈絡；做完就刪（紀錄留在 git 歷史）。新發現的待辦開成 GitHub 票（backlog），不寫進這裡；這裡只留「近期可開工」。發現其實是功能，就移到 [功能清單](feature.md)。

## 近期可開工

自動駕駛等 CI、部署、審查時的空檔候選：依賴已滿足、範圍小、可隨時暫停。每項寫目標與驗收｜依賴｜基準 SHA｜預計路徑｜資源｜可暫停點｜狀態｜owner；做完刪掉，從 GitHub 的 backlog 票（`stage:backlog`）挑新的補上，升上來的項目行尾寫票號（例 `#12`）。

- 持續追蹤 vitest 在 jsdom 拆除後 Quasar 計時器觸發「window is not defined」：本機無法重現，根因未證實；已做局部修正（ApproverSourceEditor spec 每個測試後卸載元件，QSelect 卸載時清 filter／input 計時器），曾試全域包裝 setTimeout 但可能吞掉真實錯誤已撤。CI 再出現時看是哪個 spec、哪個計時器；其他用 QSelect use-input 的 spec 尚未處理
- 改既有模組名稱成同名時也提示撞名：目標與驗收＝模組編輯頁改名存檔後與其他模組同名時跳出撞名提示（designer.duplicateName，不擋存檔），沿用 `frontend/src/domain/dynamic/module-name.ts` 的判斷，元件測試涵蓋同名與不同名｜依賴：無（使用者 11-29 裁決）｜基準 4958b2e2｜預計路徑：模組編輯頁、`module-name.ts`、前端測試｜資源：前端測試、本機 Demo 埠（走查才要）｜可暫停點：測試與實作一個 commit｜狀態：未開工｜owner：自動駕駛 #155

以下是 2026-11-29 整合 GitHub 票後的成批項目（使用者要求「能一起做的一起做」）：不碰 `backend/apps/*.app.json`，可以和 pb0–pb4 平行；每批一條分支、一次合併，批內每張票各自 commit、合併後各自關票。

- 補撞名提示第二批：目標與驗收＝從範本建立模組填同名時跳撞名提示（沿用 `module-name.ts`）、兩個套件都「建立新群組」撞名時錯誤訊息引導改選對應，各有前端或 API 測試｜依賴：#155 合併後（同一支判斷）｜基準 bf267a6a｜預計路徑：`TemplateDialog.vue`、群組對應訊息、前端與後端測試｜資源：前端測試、窄範圍 WebAPI 測試｜可暫停點：每張票一個 commit｜狀態：未開工｜owner：未指派 #159 #112
- 收斂後端訊息四語：目標與驗收＝MessageText 補鍵、名稱驗證訊息四語、範本 warnings 走 IMessageCatalog、串流匯入超限回在地化訊息並帶上限數字、切換來源類型的錯誤文案看得懂、Email 對話框標題半形冒號；各票有斷言四語存在的測試｜依賴：無｜基準 bf267a6a｜預計路徑：`Common/Localization/`、`shared/i18n/`、相關 handler 與測試｜資源：後端測試｜可暫停點：每張票一個 commit｜狀態：未開工｜owner：未指派 #13 #121 #129 #64 #10 #104
- 穩定 CI 偶發失敗：目標與驗收＝ObjectDisposedException、WriteGate 排隊順序、DemoDataApiTests 等關卡二逾時、SetupMode 設定碼 Warning 四項各找出根因並修，同一測試本機重跑 20 次不失敗；找不到根因的在票上寫排除過的假設｜依賴：無｜基準 bf267a6a｜預計路徑：對應測試與 fixture｜資源：吃 CPU 的重跑測試，不和 gate 或全套並行｜可暫停點：每張票一個 commit｜狀態：未開工｜owner：未指派 #3 #14 #126 #133
- 收帳號與寄信的審查尾項：目標與驗收＝寄信閘門註解更正、組信失敗開告警事件、管理員設定 Email 不受 60 秒限制的說明、改 Email 停用案例補測、寬限起點連續寫不進去時開基礎設施事件；#105 的「自己那列重設提示」是使用者看得到的取捨，開工前先問使用者｜依賴：無｜基準 bf267a6a｜預計路徑：帳號與 Session 相關 handler、測試｜資源：後端測試｜可暫停點：每張票一個 commit｜狀態：未開工｜owner：未指派 #103 #105 #108
