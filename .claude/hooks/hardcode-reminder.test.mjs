import test from 'node:test'
import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'

function run(tool_name, tool_input) {
  const script = fileURLToPath(new URL('./hardcode-reminder.mjs', import.meta.url))
  const result = spawnSync(process.execPath, [script], {
    input: JSON.stringify({ tool_name, tool_input }), encoding: 'utf8'
  })
  assert.equal(result.status, 0, result.stderr)
  return result.stdout && JSON.parse(result.stdout).hookSpecificOutput.additionalContext
}

test('Codex 只檢查各產品檔新增的行', () => {
  const command = `*** Begin Patch
*** Update File: frontend/src/a.ts
-const MAX_OLD = 1
+const value = 1
*** Add File: frontend/src/a.test.ts
+const MAX_TEST = 1
*** End Patch`
  assert.equal(run('apply_patch', { command }), '')
  const patch = command.replace('a.test.ts', 'b.ts')
  assert.match(run('apply_patch', { command: patch }), /frontend\/src\/b\.ts/)
})

test('Claude 編輯、寫入與批次編輯都會提醒', () => {
  const content = 'const int MaxDays = 3'
  for (const [name, data] of Object.entries({
    Edit: { new_string: content }, Write: { content }, MultiEdit: { edits: [{ new_string: content }] }
  })) {
    assert.match(run(name, { file_path: 'backend\\src\\A.cs', ...data }), /backend\/src\/A\.cs/)
  }
})
