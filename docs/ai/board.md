# 直接操作 Formwright 路線

GitHub Project [Formwright 路線](https://github.com/users/KerryHuang/projects/5) 是進度正本。三個 CLI 都可從專案根目錄執行下列命令。只有存取 GitHub 時需要已登入、有對應專案權限的 `gh`。未安裝 tickets 不影響操作。

## 取下一段與對帳

```bash
node scripts/ci/board.mjs next
node scripts/ci/board.mjs reconcile
```

`next` 按看板順序列出前三張開啟且無未結依賴的 `segment` 票。開工前讀取段票的設計、子票和負責人，確認沒有別人正在做。資料完整且沒有可做段時才會印出 `[]`。讀取使用 [GitHub GraphQL](https://docs.github.com/en/graphql/reference/issues) 與 [gh api 分頁](https://cli.github.com/manual/gh_api)，查不到段票、權限不足、讀取不全，或開啟中的段沒有看板位置，均以 3 停止取票。

`reconcile` 比對階段和看板 Status，並檢查段票已關、子票卻未關等差異。退出碼 0 表示一致，1 表示有差異，3 表示無法完成比對。先查明原因再修，未完成對帳不得宣稱交付完成。

## 變更狀態

下列為已獲准寫入時的範例。先確認目標 repo、段與子票編號、現況及操作授權。把 `issue` 設成目標票號，每個會寫入的步驟分開執行。若中斷，先重讀票與看板，已完成的步驟不重做。

```bash
repo=KerryHuang/formwright
gh issue view "$issue" -R "$repo" --json number,title,state,labels,blockedBy,subIssues,body,comments
```

- 新待辦用 GitHub 建立，掛 `stage:backlog` 並加入看板，功能票用原生 sub-issue，依賴用 blocked-by。工作段用 `segment`，手動拖曳未排序的路線檢視排順序，並留言記錄裁決依據。
- 每張開啟中的工作票只掛一個階段。標籤與 Status 配對為 `stage:backlog` → Backlog、`stage:todo` → Todo、`stage:in-progress` → In Progress、`stage:in-review` → In Review。開工時段票和本次子票都要更新。以下假設目前是 Todo，若原本不是 Todo 就不能照抄。

```bash
gh issue edit "$issue" -R "$repo" --remove-label stage:todo --add-label stage:in-progress
gh project item-edit 5 --owner KerryHuang --url "https://github.com/$repo/issues/$issue" --field Status --value "In Progress"
node scripts/ci/board.mjs reconcile
```

按[交付流程](../ci.md)合併後，先以 `git merge-base --is-ancestor "$sha" origin/main` 核對本次 commit，確認遠端進度已更新，重讀票與留言。只關本次交付的子票，子票全結案後才關段。遇到中斷，若已留言但未關票，省略 `--comment`，若已關票，僅補漏掉的步驟。完成的 Status 為 Done，另有裁決取消的才用 Canceled。

```bash
gh issue close "$issue" -R "$repo" --reason completed --comment "已合併 $sha"
gh project item-edit 5 --owner KerryHuang --url "https://github.com/$repo/issues/$issue" --field Status --value Done
node scripts/ci/board.mjs reconcile
```

有畫面的小改動（文字、欄位、小修正）合併時，在關掉的票上加 `ui-check`，代表四種寬度還沒驗。每天開第一個新段前先查，對 main 一次走查完；通過就拿掉標籤，沒過就開 bug 票先修。查詢失敗不當成沒有票。

```bash
gh issue list -R "$repo" --label ui-check --state all --limit 1000
gh issue edit "$issue" -R "$repo" --remove-label ui-check
```

若目前的 [gh project item-edit](https://cli.github.com/manual/gh_project_item-edit) 不支援 `--url` 或 `--field`，在專案網頁同步指定票的 Status 後照常對帳。發現差異先以票上的狀態為準，不以看板反寫整批票。

## 離線演練

`node --test scripts/ci/independent-workflow.test.mjs` 使用拋棄式 Git repo、合成清單與假 `gh`，不會推送或寫入 GitHub。它不能替代實際測試、走查、正式清單掃描或 GitHub Actions gate。
