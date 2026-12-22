#!/usr/bin/env bash
# nightly-failures.sh 的離線測試：bash scripts/ci/nightly-failures.test.sh（不連 GitHub）
set -u
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/bin"; export tmp
# 假 gh：run view 把 jobs.json 交給真的 jq 篩，API 依 job id 回 log 檔（沒有檔就失敗）
cat > "$tmp/bin/gh" <<'GH'
#!/usr/bin/env bash
if [ "$1" = run ]; then
  [ -n "${FAKE_FAIL:-}" ] && exit 1
  while [ "$1" != --jq ]; do shift; done; jq -r "$2" "$tmp/jobs.json" | tr -d '\r'
else
  # FAKE_GH=new：沒帶旗標就拒絕輸出；old：不認得旗標
  if [ "$2" = --allow-escape-sequences ]; then [ "${FAKE_GH:-new}" = old ] && exit 1; shift
  elif [ "${FAKE_GH:-new}" = new ]; then echo "the response contains terminal escape sequences" >&2; exit 1; fi
  id=${2%/logs}; cat "$tmp/${id##*/}.log"; fi
GH
chmod +x "$tmp/bin/gh"
cat > "$tmp/jobs.json" <<'J'
{"jobs":[
 {"databaseId":1,"name":"suite / backend (DomainTests)","conclusion":"failure"},
 {"databaseId":2,"name":"suite / frontend (test)","conclusion":"failure"},
 {"databaseId":3,"name":"suite / backend (WebAPITests 1/8)","conclusion":"timed_out"},
 {"databaseId":4,"name":"suite / e2e","conclusion":"success"},
 {"databaseId":5,"name":"suite / gate","conclusion":"failure"}]}
J
printf '2026-12-08T06:55:41.9Z [xUnit.net 00:00:01]     Foo.BarTests.Baz [FAIL]\n2026-12-08T06:55:41.9Z   Failed Foo.BarTests.Baz [19 ms]\n2026-12-08T06:55:42.0Z   Failed Foo.BarTests.Case(value: "a b") [2 s]\n2026-12-08T06:55:42.1Z   Failed to load something [x]\n2026-12-08T06:55:43.0Z   Failed Foo.BarTests.Baz [19 ms]\n' > "$tmp/1.log"
printf '2026-12-08T11:17:40.7Z \033[31m FAIL \033[39m src/a.vitest.spec.ts > 元件 > 會壞\r\n2026-12-08T11:17:40.7Z ⎯⎯ Failed Tests 1 ⎯⎯\n' > "$tmp/2.log"
want='suite / backend (DomainTests)（failure）
  - Foo.BarTests.Baz
  - Foo.BarTests.Case(value: "a b")
suite / frontend (test)（failure）
  - src/a.vitest.spec.ts > 元件 > 會壞
suite / backend (WebAPITests 1/8)（timed_out）
  - log 取不到，看 run'
fail=0
t() { [ "$2" = 0 ] && echo "ok   $1" || { echo "FAIL $1"; fail=1; }; }
got=$(PATH="$tmp/bin:$PATH" bash "$here/nightly-failures.sh" 9); code=$?
t "exit 0" $code
[ "$got" = "$want" ]; t "列出失敗 job 與測試名：去重、略過成功與彙總 job、log 取不到只註記" $? || true
[ "$got" = "$want" ] || diff <(printf '%s\n' "$want") <(printf '%s\n' "$got")
[ "$(FAKE_GH=old PATH="$tmp/bin:$PATH" bash "$here/nightly-failures.sh" 9)" = "$want" ]; t "舊版 gh 不認得旗標：結果相同" $?
for i in $(seq 40); do echo "2026-12-08T06:55:41.9Z   Failed A.B.T$i [1 ms]"; done > "$tmp/3.log"
[ "$(PATH="$tmp/bin:$PATH" bash "$here/nightly-failures.sh" 9 | grep -c 'A\.B\.T')" = 30 ]; t "每個 job 最多 30 筆" $?
echo '{"jobs":[]}' > "$tmp/jobs.json"
got=$(PATH="$tmp/bin:$PATH" bash "$here/nightly-failures.sh" 9); [ $? = 0 ] && [ -z "$got" ]; t "沒有失敗的 job：沒有輸出、exit 0" $?
FAKE_FAIL=1 PATH="$tmp/bin:$PATH" bash "$here/nightly-failures.sh" 9 >/dev/null 2>&1; [ $? = 1 ]; t "取 job 清單失敗：exit 1" $?
exit $fail
