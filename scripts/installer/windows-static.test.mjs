// Windows 安裝程式的靜態守衛（#132）：本機與 Linux CI 沒有 Inno Setup 與 Windows，這裡只驗原始碼裡不能退回去的寫法；
// 行為由 installer-e2e 的 windows 工作與 scripts/installer/e2e/ps-unit.ps1 驗。
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const read = (name) => readFileSync(new URL(`../../installer/windows/${name}`, import.meta.url), 'utf8');
// 去掉整行註解，避免說明文字讓檢查誤判
const code = (name) => read(name).split('\n').filter((l) => !/^\s*(#|;|\/\/)/.test(l)).join('\n');
const body = (source, name) => {
  const m = source.match(new RegExp(`^(?:function|procedure) ${name}\\b[\\s\\S]*?^end;`, 'm'));
  assert.ok(m, `找不到 ${name}`);
  return m[0];
};

test('wait-ready.ps1 安裝進程式目錄，解除安裝時用得到', () => {
  assert.match(read('formwright.iss'), /^Source: "wait-ready\.ps1"; DestDir: "\{app\}"; Flags: ignoreversion$/m);
});

test('解除安裝流程不呼叫 ExtractTemporaryFile', () => {
  assert.match(body(read('formwright.iss'), 'RunHelper'),
    /if InUninstall then\s+ScriptPath := ExpandConstant\('\{app\}\\' \+ Script\)\s+else\s+begin\s+ExtractTemporaryFile\(Script\);/);
});

test('解除安裝在動服務之前讀好設定的連接埠', () => {
  const init = body(read('formwright.iss'), 'InitializeUninstall');
  assert.match(init, /InUninstall := True;[\s\S]*PortValue := ConfigPort;[\s\S]*QuiesceService/);
});

test('復原時輔助腳本拋例外要變成可回報的復原失敗', () => {
  assert.match(body(read('formwright.iss'), 'RestoreOldService'),
    /try\s+Ready := WaitReady\('', False\);\s+except[\s\S]*GetExceptionMessage[\s\S]*end;/);
});

test('wait-ready.ps1 的系統查詢都受剩餘時間約束', () => {
  const s = code('wait-ready.ps1');
  assert.doesNotMatch(s, /Get-NetTCPConnection/);
  const queries = s.split('\n').filter((l) => l.includes('Get-CimInstance'));
  assert.equal(queries.length, 2);
  for (const q of queries) assert.match(q, /-OperationTimeoutSec \(Left-Sec\)/);
});

test('wait-ready.ps1 比較函式回傳值要加括號', () => {
  const s = code('wait-ready.ps1');
  assert.doesNotMatch(s, /\(Left-Ms -/);
  assert.match(s, /if \(\(Left-Ms\) -gt 500\)/);
});

test('firewall.ps1 只把「指定名稱沒有規則」當成空集合', () => {
  const s = code('firewall.ps1');
  assert.doesNotMatch(s, /-like '\*NotFound\*'|-eq 'ObjectNotFound'/);
  assert.match(s, /-ceq 'CmdletizationQuery_NotFound_DisplayName,Get-NetFirewallRule'/);
});

test('set-acl.ps1 不用 Test-Path 探測（分不出不存在與無法檢查）', () => {
  assert.doesNotMatch(code('set-acl.ps1'), /Test-Path/);
});

test('set-acl.ps1 以原生建立呼叫的結果判定是否全新，不再用時間與空目錄推定', () => {
  const s = code('set-acl.ps1');
  assert.match(s, /\$createdByUs = \[FwLinks\]::CreateNew\(\$Parent, /);
  assert.doesNotMatch(s, /\$age\b|CreationTimeUtc|\[IO\.Directory\]::CreateDirectory/);
});
