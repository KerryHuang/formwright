import test from 'node:test'
import assert from 'node:assert/strict'
import { existsSync, mkdtempSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { spawnSync } from 'node:child_process'

const root = fileURLToPath(new URL('../../', import.meta.url))
const read = path => readFileSync(join(root, path), 'utf8')
function sandbox(t) {
  const tmp = mkdtempSync(join(tmpdir(), 'formwright-check-'))
  t.after(() => rmSync(tmp, { recursive: true, force: true }))
  const env = { PATH: process.env.PATH, HOME: tmp, GIT_CONFIG_NOSYSTEM: '1', LC_ALL: 'C' }
  const run = (exe, args, status = 0) => {
    const result = spawnSync(exe, args, { cwd: tmp, env, encoding: 'utf8' })
    assert.equal(result.status, status, result.stderr || result.error?.message || args.join(' '))
    return result.stdout.trim()
  }
  return { tmp, run, env }
}

test('三端入口不安裝外掛、不在啟動時寫專案或載入其他宿主的 user 規則', () => {
  assert.equal(read('CLAUDE.md').trim(), '@AGENTS.md')
  assert.doesNotMatch(read('.claude/settings.json'), /plugharbor|sync-codex-mirror/)
  assert.ok(JSON.parse(read('.claude/settings.json')).hooks.PostToolUse.length)
  if (existsSync(join(root, '.codex/hooks.json'))) assert.doesNotMatch(read('.codex/hooks.json'), /sync-codex-mirror|codex-rules/)
  assert.doesNotMatch(read('.claude/scripts/pi-hooks.ts'), /sync-codex-mirror/)
  assert.doesNotMatch(read('.plugharbor/unattended.md'), /projects\/plugharbor|一律用 .tickets:/)
  for (const rule of readdirSync(join(root, '.claude/rules'))) {
    const source = read('.claude/rules/' + rule).replaceAll('\r\n', '\n')
    const copy = read('.agents/rules/' + rule).replaceAll('\r\n', '\n')
    const globs = [...source.matchAll(/^  - "(.+)"$/gm)].map(m => m[1])
    assert.ok(globs.length)
    assert.equal(copy, '---\ntrigger: glob\nglobs: ' + JSON.stringify(globs.join(', ')) + '\n---\n' + source.split('\n---\n')[1])
  }
  assert.equal(read('.claude/skills/formwright-ship/SKILL.md'), read('.agents/skills/formwright-ship/SKILL.md'))
})

test('手動同步保留其他工具的檔案，無法轉換的規則不擴成全域', t => {
  const { tmp, run } = sandbox(t)
  const command = [join(root, '.claude/scripts/sync-codex-mirror.mjs'), '--root', tmp]
  const path = join(tmp, '.claude/rules')
  mkdirSync(path, { recursive: true })
  const userFile = join(tmp, '.agents/rules/other.md')
  mkdirSync(join(tmp, '.agents/rules'), { recursive: true })
  writeFileSync(userFile, 'user')
  writeFileSync(join(path, 'sample.md'), '---\npaths:\n  - "docs/**"\n---\nSample')
  run(process.execPath, command)
  assert.equal(run(process.execPath, command), '')
  writeFileSync(join(path, 'sample.md'), '---\npaths: [docs/**]\n---\nSample')
  run(process.execPath, command, 1)
  assert.match(readFileSync(join(tmp, '.agents/rules/sample.md'), 'utf8'), /trigger: glob/)
  assert.equal(readFileSync(userFile, 'utf8'), 'user')
})

test('讀 GitHub 看板順序與依賴、交付後對帳，缺頁或取票失敗要中止', t => {
  const { tmp, run } = sandbox(t)
  const repo = { nameWithOwner: 'KerryHuang/formwright' }
  const rows = [1, 2, 3, 4].map(number => ({
    number, title: '段 ' + number, state: 'OPEN', stateReason: null,
    labels: { totalCount: 2, nodes: [{ name: 'segment' }, { name: 'stage:todo' }] },
    blockedBy: { totalCount: 0, nodes: [] }, parent: null
  }))
  rows[0].blockedBy = { totalCount: 1, nodes: [{ state: 'OPEN' }] }
  rows[1].state = 'CLOSED'
  rows[1].stateReason = 'COMPLETED'
  rows[2].labels.nodes[0].name = 'enhancement'
  rows[2].parent = { number: 4, repository: repo }
  const items = [1, 2, 4, 3].map(number => ({
    content: { __typename: 'Issue', number, repository: repo },
    status: { name: number === 2 ? 'Done' : 'Todo' }
  }))
  const connection = nodes => ({ nodes, totalCount: nodes.length, pageInfo: { hasNextPage: false, endCursor: null } })
  const issues = connection(rows)
  const board = connection(items)
  const issuePage = { data: { repository: { issues } } }
  const projectPage = { data: { user: { projectV2: { items: board } } } }
  // 預載時換掉子行程呼叫：Windows 不會執行沒有副檔名的假 gh，換掉函式也保證不會叫到真的 gh
  const fakeGh = join(tmp, 'fake-gh.cjs')
  writeFileSync(fakeGh, `const fs = require('node:fs')
require('node:child_process').execFileSync = (exe, args) => {
  const query = args.join(' ')
  if (exe !== 'gh' || query.includes('mutation') || !/projectV2|issues/.test(query)) throw new Error('不該執行：' + exe)
  return fs.readFileSync(query.includes('projectV2') ? 'project.json' : 'issues.json', 'utf8')
}
require('node:module').syncBuiltinESMExports()
`)
  function check(action, status = 0) {
    writeFileSync(join(tmp, 'issues.json'), JSON.stringify([issuePage]))
    writeFileSync(join(tmp, 'project.json'), JSON.stringify([projectPage]))
    return run(process.execPath, ['--require', fakeGh, join(root, 'scripts/ci/board.mjs'), action], status)
  }
  assert.deepEqual(JSON.parse(check('next')).map(i => i.number), [4])
  check('reconcile')
  rows[3].state = 'CLOSED'
  rows[3].stateReason = 'COMPLETED'
  items[2].status.name = 'Done'
  assert.match(check('reconcile', 1), /#4/)
  rows[2].state = 'CLOSED'
  rows[2].stateReason = 'COMPLETED'
  assert.match(check('reconcile', 1), /#3/)
  items[3].status.name = 'Done'
  check('reconcile')
  assert.deepEqual(JSON.parse(check('next')), [])
  rows[0].blockedBy.totalCount++
  check('next', 3)
  rows[0].blockedBy.totalCount--
  board.pageInfo.hasNextPage = true
  check('next', 3)
  board.pageInfo.hasNextPage = false
  issues.totalCount++
  check('reconcile', 3)
  issues.totalCount--
  projectPage.errors = [{ message: 'denied' }]
  check('next', 3)
})

test('離線交付只用拋棄式 Git，外洩清單、範圍或比對失效時不得放行', t => {
  const { tmp, env, run } = sandbox(t)
  const git = (...args) => run('git', args)
  const repo = join(tmp, 'repo')
  mkdirSync(repo)
  git('init', '-q', '-b', 'main', repo)
  const local = (...args) => git('-C', repo, ...args)
  local('config', 'user.name', 'Fixture')
  local('config', 'user.email', 'fixture@example.com')
  local('commit', '-qm', 'base', '--allow-empty')
  local('switch', '-qc', 'work')
  writeFileSync(join(repo, 'sample'), 'new feature\n')
  local('add', 'sample')
  local('commit', '-qm', 'change')
  const scan = (status, ref = 'main') => run('bash', ['-c', 'cd repo && bash "$1" "$2"', '_', join(root, 'scripts/unattended/leak-scan.sh'), ref], status)
  scan(2)
  env.LEAK_DENYLIST = join(tmp, 'denylist')
  writeFileSync(env.LEAK_DENYLIST, 'new feature\n')
  assert.equal(scan(1), 'diff=1 log=0 names=0')
  writeFileSync(env.LEAK_DENYLIST, 'regex:[\n')
  scan(2)
  writeFileSync(env.LEAK_DENYLIST, '# no rules\n')
  scan(2)
  writeFileSync(env.LEAK_DENYLIST, 'fixture-forbidden\n')
  scan(2, 'unknown-ref')
  assert.equal(scan(0), 'diff=0 log=0 names=0')
  const sha = local('rev-parse', 'HEAD')
  local('switch', '-q', 'main')
  local('merge', '-q', '--ff-only', sha)
  assert.equal(local('rev-parse', 'main'), sha)
})
