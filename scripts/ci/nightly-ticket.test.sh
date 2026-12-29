#!/usr/bin/env bash
# nightly-ticket.sh 的離線測試：bash scripts/ci/nightly-ticket.test.sh（不連 GitHub）
set -u
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/bin"; export tmp
# 假 gh：記錄呼叫與 --body-file 內容；issue list 回 FAKE_OPEN，FAKE_FAIL 指定哪個子指令失敗
cat > "$tmp/bin/gh" <<'GH'
#!/usr/bin/env bash
echo "$*" >> "$tmp/gh.log"
prev=""; for a in "$@"; do [ "$prev" = --body-file ] && cat "$a" > "$tmp/body"; prev="$a"; done
[ "$2" = "${FAKE_FAIL:-}" ] && { echo "HTTP 502" >&2; exit 1; }
case "$2" in list) printf '%s' "${FAKE_OPEN:-}" ;; create) echo "https://github.com/o/r/issues/88" ;; comment) echo "https://github.com/o/r/issues/77#issuecomment-1" ;; esac
GH
chmod +x "$tmp/bin/gh"
sha=abcdef1234567890; url=https://example.invalid/runs/1
printf 'suite / backend (DomainTests)\n  - Foo.BarTests.Baz\nsuite / frontend (test)\n' > "$tmp/jobs.txt"
fail=0
t() { [ "$2" = 0 ] && echo "ok   $1" || { echo "FAIL $1：$out"; fail=1; }; }
run() { : > "$tmp/gh.log"; : > "$tmp/body"; out=$(PATH="$tmp/bin:$PATH" bash "$here/nightly-ticket.sh" "$sha" "$url" "${1:-$tmp/jobs.txt}" ${2:+"$2"} 2>&1); code=$?; }
has() { grep -qF -- "$1" "$tmp/$2"; }

run
t "沒有開著的票：exit 0" $code
[ "$out" = "created #88" ]; t "印 created #88" $?
has "issue create" gh.log; t "開新票" $?
has "--label bug,nightly-fail,stage:todo" gh.log; t "標籤" $?
has "夜間全套失敗：abcdef123" gh.log && ! has "夜間全套失敗：abcdef1234" gh.log; t "標題帶 sha 前 9 碼" $?
has "$url" body && has "$sha" body; t "內文有 run 連結與 sha" $?
while IFS= read -r l; do has "$l" body; t "內文有清單行「$l」" $?; done < "$tmp/jobs.txt"

FAKE_OPEN=77 run
t "已有開著的票：exit 0" $code
[ "$out" = "commented #77" ]; t "印 commented #77" $?
has "issue comment 77" gh.log && ! has "issue create" gh.log; t "只留言、不開第二張" $?
has "$url" body; t "留言有 run 連結" $?

FAKE_FAIL=list run
[ $code = 1 ] && ! has "issue create" gh.log && ! has "issue comment" gh.log; t "查詢失敗：exit 1、不建票不留言" $?
FAKE_FAIL=create run
[ $code = 1 ]; t "建票失敗：exit 1" $?
FAKE_OPEN=77 FAKE_FAIL=comment run
[ $code = 1 ]; t "留言失敗：exit 1" $?
: > "$tmp/empty"; run "$tmp/empty"
[ $code = 0 ] && has "看 run" body; t "清單是空的也開票，請看 run" $?
for i in $(seq 3000); do echo "  - 很長的測試名稱 $i"; done > "$tmp/long"; run "$tmp/long"
[ $code = 0 ] && has "已截斷" body && has "$url" body && [ "$(wc -m < "$tmp/body")" -lt 65536 ]; t "清單太長：截斷、內文不超過上限" $?
printf 'aaa1111 fix: 甲\nbbb2222 feat: 乙\n' > "$tmp/commits"; run "$tmp/jobs.txt" "$tmp/commits"
[ $code = 0 ] && has "上次通過之後" body && has "aaa1111 fix: 甲" body && has "bbb2222 feat: 乙" body; t "列出上次通過之後的 commit" $?
run "$tmp/jobs.txt" "$tmp/empty"
[ $code = 0 ] && has "沒有取到 commit 清單" body; t "commit 清單是空的也開票並註明" $?
run "$tmp/long" "$tmp/long"
[ $code = 0 ] && [ "$(wc -m < "$tmp/body")" -lt 65536 ]; t "兩份清單都太長：內文仍不超過上限" $?
exit $fail
