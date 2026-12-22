#!/usr/bin/env node
// 把 Claude 端的設定鏡射成 Codex 端的副本，以 .claude/ 為唯一事實來源：
//   .claude/skills/       → .agents/skills/       （Codex 只讀 .agents/skills，實測 skill roots）
//   .claude/agents/*.md   → .codex/agents/*.toml  （Codex 的 subagent 格式）
//   .claude/rules/*.md    → .agents/rules/*.md    （依 paths 轉為 agy 的 glob）
// 只在維護專案指示時手動執行。副本目錄可能有其他工具的內容，不能按來源缺檔清除。
// 要改 skill／agent 一律改 .claude/ 那份，Codex 端的副本是產出物。
// 專案根目錄：--root <dir> ＞ 環境變數 CLAUDE_PROJECT_DIR ＞ 目前工作目錄。
import { readFileSync, writeFileSync, readdirSync, mkdirSync, existsSync } from 'node:fs'
import { join, relative, dirname, resolve } from 'node:path'
import { pathToFileURL } from 'node:url'

// 拆出 frontmatter，回傳 { meta, body }
const split = (raw) => {
  const text = raw.replace(/\r\n/g, '\n') // Windows autocrlf checkout 也要認得 frontmatter
  if (!text.startsWith('---\n')) return { meta: '', body: text }
  const end = text.indexOf('\n---\n', 4)
  if (end === -1) return { meta: '', body: text }
  return { meta: text.slice(4, end), body: text.slice(end + 5) }
}

// 產出物以 LF 比對：Windows autocrlf 把副本 checkout 成 CRLF，逐字比對會每次重寫、讓 git status 一直顯示改動
const sameText = (to, text) => existsSync(to) && readFileSync(to, 'utf8').replace(/\r\n/g, '\n') === text

const walk = (root) => {
  const out = []
  const rec = (dir) => {
    for (const e of readdirSync(dir, { withFileTypes: true })) {
      const p = join(dir, e.name)
      // plugharbor install-project 複製模式的 skill（有 .plugharbor-root）不歸 mirror 管
      if (e.isDirectory() && existsSync(join(p, '.plugharbor-root'))) continue
      if (e.isDirectory()) rec(p)
      else if (e.isFile()) out.push(relative(root, p))
    }
  }
  if (existsSync(root)) rec(root)
  return out
}

export function mirror(src, dest) {
  const srcFiles = walk(src)
  const changed = []

  for (const rel of srcFiles) {
    const body = readFileSync(join(src, rel))
    const to = join(dest, rel)
    if (existsSync(to) && readFileSync(to).equals(body)) continue
    mkdirSync(dirname(to), { recursive: true })
    writeFileSync(to, body)
    changed.push(rel)
  }

  return changed
}

// Claude 的 agent（frontmatter + markdown）轉成 Codex 的 agent（TOML）。
// tools／model 是 Claude 專有欄位，Codex 沒有對應概念，刻意不帶過去。
export function toCodexAgent(md) {
  const { meta, body } = split(md)
  const name = meta.match(/^name:\s*(.+)$/m)?.[1].trim()
  const description = meta.match(/^description:\s*(.+)$/m)?.[1].trim()
  if (!name || !description) return null
  const fence = '"'.repeat(3)
  const instructions = body.trim().replace(/\\/g, '\\\\').replace(new RegExp(fence, 'g'), '\\"\\"\\"')
  return [
    `name = ${JSON.stringify(name)}`,
    `description = ${JSON.stringify(description)}`,
    `developer_instructions = ${fence}\n${instructions}${fence}`,
    '',
  ].join('\n')
}


export function mirrorRules(src, dest) {
  const srcFiles = walk(src)
  const changed = []

  for (const rel of srcFiles) {
    const { meta, body } = split(readFileSync(join(src, rel), 'utf8'))
    // 只接受本專案現有的 paths 清單，遇到其他格式不能降成全域規則。
    const [key, ...rows] = meta.split('\n')
    const globs = rows.map(line => /^  - "([^"\\,]+)"$/.exec(line)?.[1])
    if (key !== 'paths:' || !globs.length || globs.some(g => !g)) throw new Error('無法轉換規則 ' + rel)
    const newBody = '---\ntrigger: glob\nglobs: ' + JSON.stringify(globs.join(', ')) + '\n---\n' + body
    const to = join(dest, rel)
    if (sameText(to, newBody)) continue
    mkdirSync(dirname(to), { recursive: true })
    writeFileSync(to, newBody)
    changed.push(rel)
  }

  return changed
}

export function projectRoot(argv) {
  const i = argv.indexOf('--root')
  return resolve(i >= 0 && argv[i + 1] ? argv[i + 1] : process.env.CLAUDE_PROJECT_DIR || process.cwd())
}

export function mirrorAgents(src, dest) {
  const changed = []
  if (!existsSync(src)) return changed
  const wanted = new Map()
  for (const name of readdirSync(src).filter((n) => n.endsWith('.md'))) {
    const toml = toCodexAgent(readFileSync(join(src, name), 'utf8'))
    if (toml) wanted.set(name.replace(/\.md$/, '.toml'), toml)
  }

  mkdirSync(dest, { recursive: true })
  for (const [name, toml] of wanted) {
    const to = join(dest, name)
    if (sameText(to, toml)) continue
    writeFileSync(to, toml)
    changed.push(name)
  }
  return changed
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    const root = projectRoot(process.argv.slice(2))
    const changed = [
      ...mirror(join(root, '.claude', 'skills'), join(root, '.agents', 'skills')),
      ...mirrorRules(join(root, '.claude', 'rules'), join(root, '.agents', 'rules')),
      ...mirrorAgents(join(root, '.claude', 'agents'), join(root, '.codex', 'agents')),
    ]
    if (changed.length) console.log('已更新 ' + changed.join('、'))
  } catch (err) {
    console.error(err.message)
    process.exitCode = 1
  }
}
