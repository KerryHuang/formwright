# 輕量 gate＋每日整測 實作計畫

設計：[2026-12-29-light-gate-daily-suite-design](../specs/2026-12-29-light-gate-daily-suite-design.md)

- [x] 範圍判斷抽成 `scripts/ci/gate-scope.sh`；驗收：`bash scripts/ci/gate-scope.test.sh`
- [x] `backend-matrix.sh` 分 light／sqlite／full 三種；驗收：`bash scripts/ci/backend-matrix.test.sh`
- [x] `gate.yml` 改用兩支腳本，加只編譯 WebAPITests 的 job
- [x] 整測失敗票列出上次通過之後的 commit；驗收：`nightly-commits.test.sh`、`nightly-ticket.test.sh`
- [x] 同步 `AGENTS.md`、CI、測試、票務、無人值守文件與兩個 skill，重產 `.agents/` 副本
- [x] 跨家族審查（codex）三項必修已修：檔名引號、grep 出錯當沒命中、走查與首次推送的順序
- [x] 本分支全套 gate 綠燈（改到 workflow，自動跑全套）
- [x] 暫時分支只改一般後端檔，確認只跑輕量範圍並記錄時間：整輪 6.6 分，ApplicationTests 三份 5.8～6.1 分（run 52420852314）
- [x] 暫時分支演練整測失敗，確認票面列出 commit；驗完清掉分支與票（#568，已關）
- [x] 建立 `ui-check` 標籤，合併進 main
