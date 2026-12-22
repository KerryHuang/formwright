// 唯讀。以 Formwright 的票判定階段與依賴，以 Project 5 的原生位置判定順序。
import { execFileSync } from 'node:child_process'

const repo = 'KerryHuang/formwright'
const stages = new Map([['backlog', 'Backlog'], ['todo', 'Todo'], ['in-progress', 'In Progress'], ['in-review', 'In Review']])
const issuesQuery = 'query($endCursor:String){repository(owner:"KerryHuang", name:"formwright"){' +
  'issues(first:100, after:$endCursor){totalCount pageInfo{hasNextPage endCursor} nodes{' +
  'number title state stateReason labels(first:50){totalCount nodes{name}} ' +
  'blockedBy(first:100){totalCount nodes{state}} parent{number repository{nameWithOwner}}}}}}'
const projectQuery = 'query($endCursor:String){user(login:"KerryHuang"){projectV2(number:5){' +
  'items(first:100, after:$endCursor, orderBy:{field:POSITION,direction:ASC}){' +
  'totalCount pageInfo{hasNextPage endCursor} nodes{content{__typename ... on Issue{number repository{nameWithOwner}}}' +
  'status:fieldValueByName(name:"Status"){... on ProjectV2ItemFieldSingleSelectValue{name}}}}}}}'

function requireData(ok, where) {
  if (!ok) throw new Error(where + ' 資料缺漏、重複或遭截斷')
}

function read(query, select) {
  const raw = execFileSync('gh', ['api', 'graphql', '--paginate', '--slurp', '-f', 'query=' + query],
    { encoding: 'utf8', timeout: 90000, maxBuffer: 32 * 1024 * 1024, stdio: ['ignore', 'pipe', 'ignore'] })
  const pages = JSON.parse(raw)
  requireData(Array.isArray(pages) && pages.length, 'GitHub')
  const rows = pages.flatMap((page, i) => {
    requireData(!page.errors, 'GraphQL')
    const batch = select(page.data)
    requireData(Array.isArray(batch.nodes) && batch.nodes.length &&
      batch.pageInfo.hasNextPage === (i < pages.length - 1) &&
      batch.totalCount === select(pages[0].data).totalCount, '分頁')
    return batch.nodes
  })
  requireData(rows.length === select(pages[0].data).totalCount, '總數')
  return rows
}

function nested(field, number) {
  requireData(Array.isArray(field.nodes) && field.nodes.length === field.totalCount, '#' + number)
  return field.nodes
}

function inspect(action) {
  const issues = read(issuesQuery, data => data.repository.issues)
  const items = read(projectQuery, data => data.user.projectV2.items)
  const tickets = new Map()
  const board = new Map()
  const diffs = []
  for (const { content, status } of items) {
    requireData(['Issue', 'PullRequest', 'DraftIssue'].includes(content?.__typename), '看板項目')
    if (content.__typename !== 'Issue') continue
    requireData(typeof content.repository.nameWithOwner === 'string' && content.repository.nameWithOwner, '看板 repo')
    if (content.repository.nameWithOwner !== repo) continue
    requireData(Number.isInteger(content.number) && !board.has(content.number), '看板票號')
    requireData(status === null || typeof status.name === 'string', '看板 Status')
    board.set(content.number, status?.name)
  }
  requireData(board.size > 0, '看板')
  for (const { number, title, state, stateReason, labels, parent, blockedBy } of issues) {
    requireData(Number.isInteger(number) && !tickets.has(number) && typeof title === 'string' &&
      ['OPEN', 'CLOSED'].includes(state), '票')
    const tags = nested(labels, number).map(label => label.name)
    requireData(tags.every(tag => typeof tag === 'string'), '#' + number)
    const blockers = nested(blockedBy, number)
    requireData(blockers.every(b => ['OPEN', 'CLOSED'].includes(b.state)), '#' + number)
    requireData(parent === null || (Number.isInteger(parent.number) && parent.repository.nameWithOwner), '#' + number)
    const open = state === 'OPEN'
    const segment = tags.includes('segment')
    const test = tags.includes('test') || title.startsWith('[測試]')
    const stage = tags.filter(tag => tag.startsWith('stage:')).map(s => s.slice(6))
    if (!test && !tags.includes('triage') && (!open || segment || stage.length)) {
      if (!open) requireData(['COMPLETED', 'NOT_PLANNED', 'DUPLICATE'].includes(stateReason), '#' + number)
      const expected = open ? stages.get(stage[0]) : stateReason === 'COMPLETED' ? 'Done' : 'Canceled'
      if (open && (!expected || stage.length !== 1)) diffs.push('#' + number + ' 階段有誤')
      if (open && (segment || tags.includes('enhancement')) && !board.has(number)) diffs.push('#' + number + ' 不在看板')
      if (board.has(number) && board.get(number) !== expected) diffs.push('#' + number + ' Status 應為 ' + expected)
      if (segment && tags.includes('chore')) diffs.push('#' + number + ' 同時是段與雜務')
      if (tags.filter(tag => tag.startsWith('area:')).length > 1) diffs.push('#' + number + ' 多個領域')
    }
    tickets.set(number, { number, title, open, segment: segment && !test,
      blocked: blockers.some(b => b.state === 'OPEN'), parent: parent?.repository.nameWithOwner === repo ? parent.number : null })
  }
  for (const number of board.keys()) requireData(tickets.has(number), '#' + number)
  requireData([...tickets.values()].some(i => i.segment), '段票')
  for (const child of tickets.values()) {
    if (child.parent === null) continue
    const parent = tickets.get(child.parent)
    requireData(parent, '#' + child.parent)
    if (child.open && parent.segment && !parent.open) diffs.push('#' + parent.number + ' 已關但子票 #' + child.number + ' 未關')
  }
  if (action === 'reconcile') {
    console.log(JSON.stringify(diffs))
    return diffs.length ? 1 : 0
  }
  for (const i of tickets.values()) {
    if (i.open && i.segment) requireData(board.has(i.number), '段票順序 #' + i.number)
  }
  const ready = [...board.keys()].map(n => tickets.get(n)).filter(i => i.segment && i.open && !i.blocked)
  console.log(JSON.stringify(ready.slice(0, 3).map(({ number, title }) => ({ number, title }))))
  return 0
}

if (!['next', 'reconcile'].includes(process.argv[2])) {
  console.error('用法：node scripts/ci/board.mjs next|reconcile')
  process.exitCode = 2
} else {
  try {
    process.exitCode = inspect(process.argv[2])
  } catch (error) {
    console.error('讀取不完整，請檢查 gh、專案權限與分頁。', error.message)
    process.exitCode = 3
  }
}
