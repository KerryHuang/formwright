// 發版相關 workflow 的守衛（#132 的 in1e 項目）：checkout 不留 git 認證；promote-latest 的指令稿實際跑一遍（gh、docker 用替身）。
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { chmodSync, existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { delimiter, join } from 'node:path';
import { spawnSync } from 'node:child_process';

const read = (name) => readFileSync(new URL(`../../.github/workflows/${name}`, import.meta.url), 'utf8').replaceAll('\r\n', '\n');

for (const name of ['installer-e2e.yml', 'release.yml']) {
  test(`${name} 的每個 checkout 都不留認證`, () => {
    const steps = read(name).split(/^ {6}- /m).filter((s) => s.startsWith('uses: actions/checkout@'));
    assert.ok(steps.length > 0);
    for (const s of steps) assert.match(s, /^ {8}with:\n(?: {10}.*\n)*? {10}persist-credentials: false$/m);
  });
}

// 取出「提升 latest」步驟的指令稿
const promoteScript = () => {
  const lines = read('release.yml').split('\n');
  const start = lines.findIndex((l) => l.trim() === '- name: 提升 latest');
  assert.ok(start >= 0, '找不到「提升 latest」步驟');
  const run = lines.findIndex((l, i) => i > start && l.trim() === 'run: |');
  const body = [];
  for (const l of lines.slice(run + 1)) {
    if (l !== '' && !l.startsWith('          ')) break;
    body.push(l.slice(10));
  }
  // macOS 內建的 bash 3.2 沒有小寫展開；測試給的 owner 本來就是小寫
  return body.join('\n').replace('${GITHUB_REPOSITORY_OWNER,,}', '${GITHUB_REPOSITORY_OWNER}');
};

// releases：gh release list 回的正式版 tag（null＝查詢失敗）；latest：目前 latest 的版號（null＝還沒有）
const promote = ({ tag, releases, latest }) => {
  const dir = mkdtempSync(join(tmpdir(), 'fw-promote-'));
  try {
    const stub = (name, body) => { writeFileSync(join(dir, name), `#!/usr/bin/env bash\n${body}\n`); chmodSync(join(dir, name), 0o755); };
    stub('gh', releases === null
      ? 'echo "HTTP 502" >&2; exit 1'
      : `case "$*" in *"release list"*"--exclude-drafts"*"--exclude-pre-releases"*) printf '%s\\n' ${releases.map((r) => `'${r}'`).join(' ')} ;; *) echo "unexpected: $*" >&2; exit 9 ;; esac`);
    const inspect = latest === null
      ? 'echo "ghcr.io/o/formwright:latest: not found" >&2; exit 1'
      : `echo '{"config":{"Labels":{"org.opencontainers.image.version":"${latest}"}}}'`;
    stub('docker', `case "$3" in inspect) ${inspect} ;; create) echo "$*" >> "${dir.replaceAll('\\', '/')}/created" ;; *) exit 9 ;; esac`);
    const r = spawnSync(process.platform === 'win32' ? join(process.env.ProgramFiles, 'Git', 'bin', 'bash.exe') : 'bash', ['-eo', 'pipefail', '-c', promoteScript()], {
      encoding: 'utf8',
      env: { PATH: `${dir}${delimiter}${process.env.PATH}`, RUNNER_TEMP: dir, GITHUB_REF_NAME: tag, GITHUB_REPOSITORY: 'o/formwright', GITHUB_REPOSITORY_OWNER: 'o', GH_TOKEN: 'stub' },
    });
    const log = join(dir, 'created');
    return { code: r.status, output: r.stdout + r.stderr, created: existsSync(log) ? readFileSync(log, 'utf8').trim() : '' };
  } finally { rmSync(dir, { recursive: true, force: true }); }
};
const createdFrom = (v) => `buildx imagetools create -t ghcr.io/o/formwright:latest ghcr.io/o/formwright:${v}`;

test('排隊中的提升被取消也沒關係：留下來的那次提升到所有 Release 的最高版', () => {
  const r = promote({ tag: 'v1.9.1', releases: ['v1.9.1', 'v2.0.0', 'v1.10.0', 'v1.0.0'], latest: '1.0.0' });
  assert.equal(r.code, 0, r.output);
  assert.equal(r.created, createdFrom('2.0.0'));
});

test('預發版的執行也會補提升最高的正式版', () => {
  const r = promote({ tag: 'v2.1.0-rc.1', releases: ['v2.0.0', 'v1.0.0'], latest: '1.0.0' });
  assert.equal(r.code, 0, r.output);
  assert.equal(r.created, createdFrom('2.0.0'));
});

test('第一次建立 latest', () => {
  const r = promote({ tag: 'v1.0.0', releases: ['v1.0.0'], latest: null });
  assert.equal(r.code, 0, r.output);
  assert.equal(r.created, createdFrom('1.0.0'));
});

test('latest 比所有 Release 都新就不覆蓋', () => {
  const r = promote({ tag: 'v1.0.0', releases: ['v1.0.0'], latest: '3.0.0' });
  assert.equal(r.code, 0, r.output);
  assert.equal(r.created, '');
});

test('還沒有任何正式版：預發版不提升', () => {
  const r = promote({ tag: 'v0.1.0-rc.1', releases: [''], latest: null });
  assert.equal(r.code, 0, r.output);
  assert.equal(r.created, '');
});

test('查不到 Release 清單就失敗、不提升', () => {
  const r = promote({ tag: 'v1.0.0', releases: null, latest: null });
  assert.notEqual(r.code, 0);
  assert.equal(r.created, '');
});

test('清單裡沒有本次的正式版（查詢不完整）就失敗、不提升', () => {
  const r = promote({ tag: 'v2.0.0', releases: ['v1.0.0'], latest: '1.0.0' });
  assert.notEqual(r.code, 0);
  assert.equal(r.created, '');
});

const many = (n) => Array.from({ length: n }, (_, i) => `v1.0.${i}`);

test('清單筆數到查詢上限（可能被截斷）就中止、明講原因、不提升', () => {
  const r = promote({ tag: 'v1.0.0', releases: many(1000), latest: null });
  assert.notEqual(r.code, 0);
  assert.match(r.output, /上限 1000/);
  assert.equal(r.created, '');
});

test('清單筆數差一筆到上限照常提升', () => {
  const r = promote({ tag: 'v1.0.0', releases: many(999), latest: null });
  assert.equal(r.code, 0, r.output);
  assert.equal(r.created, createdFrom('1.0.998'));
});
