// 語系檔逐鍵三方合併（git merge driver）。ui.json 是單行 JSON，兩條分支各加一個鍵就會整檔衝突。
// 每個 clone 設定一次（worktree 共用）：
//   git config merge.ui-json.driver "node scripts/i18n/merge-ui-json.mjs %O %A %B"
// 同一個鍵兩邊改成不同內容才算衝突：列出鍵名、exit 1，檔案保留我方版本等人處理。
import { readFileSync, writeFileSync } from 'node:fs'
import { pathToFileURL } from 'node:url'

const isObject = (v) => v !== null && typeof v === 'object' && !Array.isArray(v)
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b)

export function merge(base, ours, theirs, path = '', conflicts = []) {
  const out = new Map()
  for (const key of Object.keys(ours)) out.set(key, ours[key])
  let previous = null
  for (const key of new Set([...Object.keys(theirs), ...Object.keys(base)])) {
    const [b, o, t] = [base, ours, theirs].map((x) => (Object.hasOwn(x, key) ? x[key] : undefined))
    const name = path ? `${path}.${key}` : key
    if (isObject(o) && isObject(t)) {
      out.set(key, merge(isObject(b) ? b : {}, o, t, name, conflicts).value)
    } else if (!same(o, t) && !same(b, t)) {
      if (!same(b, o)) conflicts.push(name)
      else if (t === undefined) out.delete(key)
      else if (out.has(key)) out.set(key, t)
      else insertAfter(out, previous, key, t)
    }
    if (out.has(key)) previous = key
  }
  return { value: Object.fromEntries(out), conflicts }
}

// 新鍵放在對方檔案裡的前一個鍵後面，差異才讀得懂
function insertAfter(map, previous, key, value) {
  const entries = [...map]
  const at = previous === null ? 0 : entries.findIndex(([k]) => k === previous) + 1
  entries.splice(at, 0, [key, value])
  map.clear()
  for (const [k, v] of entries) map.set(k, v)
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const files = process.argv.slice(2, 5)
  if (files.length !== 3) throw new Error('用法：merge-ui-json.mjs <base> <ours> <theirs>')
  const { value, conflicts } = merge(...files.map((f) => JSON.parse(readFileSync(f, 'utf8'))))
  if (conflicts.length) {
    console.error(`語系鍵衝突：${conflicts.join('、')}`)
    process.exit(1)
  }
  writeFileSync(files[1], JSON.stringify(value))
}
