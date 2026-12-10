---
paths:
  - "docs/**"
  - "README*.md"
trigger: always_on
---

# 文件

- **進度與規劃的唯一來源是 GitHub Project「Formwright 路線」**（`KerryHuang` 的 Project 5，使用者 2026-12-10 裁決），票務操作一律經 `tickets:ticket-ops`，不直接改 md：
  - 工作段＝label `segment` 的票，標題 `段 <代號>：<摘要>`，內文有一行 `設計：<repo 相對路徑>`；段的開發順序＝Project「路線」檢視的手動順序（`rank_move` 或在不設排序的檢視拖拉）。排序裁決以留言記在被移動的段票上，寫明是使用者裁決還是主控判斷。
  - 功能項＝掛在段底下的 sub-issue（label `enhancement`）；構想加 `idea`；依賴用原生 blocked-by，不寫在內文。
  - 階段只改 `stage:*`（ticket-ops 的 `set_stage` 會同步看板 Status），不手改 Status。「近期可開工」＝`stage:todo`。
  - 取下一段用 ticket-ops 的 `next`；退出碼 3 是讀取不完整，不當成「沒有下一段」。改完段或票的關係後跑 `reconcile.py --board-only`（0 一致、1 有差異、3 讀取不完整），差異當輪修掉。
  - 段開工：段票與要做的子票改 `in-progress`；每張子票合併後關票、留言 commit SHA；子票全關才關段票。
  - `docs/feature.md`、`docs/roadmap.md`、`docs/todo.md` 只剩指路說明；2026-12-10 以前的完整內容凍結在 `docs/archive/`，不再維護。
- **裁決**寫回對應的設計文件（`docs/superpowers/specs/`），標明是使用者裁決還是主控暫定。
- **設計文件**：應用程式或功能設計要有「ERP 對照」一節；寫明各開關組合下誰負責；新的寫死項目要列在已知限制或「可寫死清單」。
- **手冊** `docs/manual.md`：使用者看得到的行為改變要同步；文案以畫面實際文字為準。
- 站內連結用相對路徑；搬檔時同步修所有引用。
