import assert from 'node:assert/strict'
import { execFileSync, spawnSync } from 'node:child_process'
import { mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { merge } from './merge-ui-json.mjs'

const script = fileURLToPath(new URL('./merge-ui-json.mjs', import.meta.url))
const base = { a: { x: '1', y: '2', z: '3' }, b: 'b' }

test('兩邊各加不同鍵：都留下，新鍵接在對方的前一個鍵後面', () => {
  const r = merge(base, { a: { x: '1', y: '2', z: '3', o: 'O' }, b: 'b' }, { a: { x: '1', t: 'T', y: '2', z: '3' }, b: 'b' })
  assert.deepEqual(r.conflicts, [])
  assert.equal(JSON.stringify(r.value), '{"a":{"x":"1","t":"T","y":"2","z":"3","o":"O"},"b":"b"}')
})
test('一邊刪、一邊改別的鍵：刪除與修改都生效', () => {
  const r = merge(base, { a: { x: '9', y: '2', z: '3' }, b: 'b' }, { a: { x: '1', z: '3' }, b: 'b' })
  assert.deepEqual(r, { value: { a: { x: '9', z: '3' }, b: 'b' }, conflicts: [] })
})
test('同一鍵改成不同內容、或一邊刪一邊改：算衝突', () => {
  assert.deepEqual(merge(base, { ...base, b: 'o' }, { ...base, b: 't' }).conflicts, ['b'])
  assert.deepEqual(merge(base, { a: base.a }, { ...base, b: 't' }).conflicts, ['b'])
  assert.deepEqual(merge(base, { ...base, b: 'o' }, { a: base.a }).conflicts, ['b'])
  assert.deepEqual(merge(base, { ...base, a: { ...base.a, n: '1' } }, { ...base, a: { ...base.a, n: '2' } }).conflicts, ['a.n'])
})
test('兩邊加同一鍵同內容、或兩邊都刪：不算衝突', () => {
  const both = { ...base, c: 'c' }
  assert.deepEqual(merge(base, both, both), { value: both, conflicts: [] })
  assert.deepEqual(merge(base, { a: base.a }, { a: base.a }), { value: { a: base.a }, conflicts: [] })
})
test('當 git merge driver：不衝突自動合併，衝突時停下且我方內容不變', () => {
  const dir = mkdtempSync(join(tmpdir(), 'ui-json-'))
  const git = (...args) => execFileSync('git', ['-C', dir, '-c', 'user.name=t', '-c', 'user.email=t@example.com', ...args], { encoding: 'utf8', stdio: 'pipe' })
  const file = join(dir, 'ui.json')
  const save = (value, message) => { writeFileSync(file, JSON.stringify(value)); git('add', 'ui.json', '.gitattributes'); git('commit', '-qm', message) }
  git('init', '-q', '-b', 'main')
  git('config', 'core.autocrlf', 'false')
  git('config', 'merge.ui-json.driver', `node "${script.replaceAll('\\', '/')}" %O %A %B`)
  writeFileSync(join(dir, '.gitattributes'), 'ui.json merge=ui-json\n')
  save(base, 'base')
  git('checkout', '-qb', 'one'); save({ ...base, one: '1' }, 'one')
  git('checkout', '-q', 'main'); git('checkout', '-qb', 'clash'); save({ ...base, two: 'X' }, 'clash')
  git('checkout', '-q', 'main'); save({ ...base, two: '2' }, 'two')
  git('cherry-pick', 'one')
  assert.deepEqual(JSON.parse(readFileSync(file, 'utf8')), { ...base, one: '1', two: '2' })
  const r = spawnSync('git', ['-C', dir, '-c', 'user.name=t', '-c', 'user.email=t@example.com', 'cherry-pick', 'clash'], { encoding: 'utf8' })
  assert.notEqual(r.status, 0)
  assert.match(r.stderr, /two/)
  assert.equal(JSON.parse(readFileSync(file, 'utf8')).two, '2')
})
