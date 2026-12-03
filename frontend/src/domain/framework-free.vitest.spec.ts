import { readdirSync, readFileSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { toPosixPath } from '../test-utils/posix-path';

/**
 * domain 層不依賴 UI 框架（使用者 2026-12-02 裁決）：正式程式碼只准 import domain 內的檔與 shared/，
 * 型別 import 不限。這樣將來換框架時，規則引擎與動態表單邏輯可以原封搬走，只重寫畫面。
 * 其他 src/ 模組（如 src/i18n）可能間接帶進 vue、quasar、vue-i18n，所以一律擋，不只擋框架套件名。
 */
const domainDir = resolve(process.cwd(), 'src/domain');
const sharedDir = resolve(process.cwd(), '../shared');

/** 既有例外（檔 → 模組）；清掉一處就從這裡刪掉，沒刪測試會失敗。 */
const BASELINE = new Set<string>([]);

function sourceFiles(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((e) => {
    const p = join(dir, e.name);
    if (e.isDirectory()) return sourceFiles(p);
    return /\.ts$/.test(e.name) && !/\.spec\.ts$/.test(e.name) ? [p] : [];
  });
}

/** 回傳非型別的 import 來源（含 re-export、副作用 import、動態 import）。 */
export function valueImports(source: string): string[] {
  const found: string[] = [];
  for (const m of source.matchAll(/^(?:import|export)\s+(?!['"])(type\s)?[^;]*?\sfrom\s+['"]([^'"]+)['"]/gm)) {
    if (!m[1]) found.push(m[2]);
  }
  for (const m of source.matchAll(/^import\s+['"]([^'"]+)['"]/gm)) found.push(m[1]);
  for (const m of source.matchAll(/\bimport\s*\(\s*['"]([^'"]+)['"]\s*\)/g)) found.push(m[1]);
  return found;
}

function allowed(file: string, spec: string): boolean {
  // alias（src/、shared/）與相對路徑都先正規化成實際位置再判斷
  let target: string;
  if (spec.startsWith('src/')) target = resolve(process.cwd(), spec);
  else if (spec.startsWith('shared/')) target = resolve(sharedDir, '..', spec);
  else if (spec.startsWith('.')) target = resolve(dirname(file), spec);
  else return false;
  return [domainDir, sharedDir].some((dir) => !relative(dir, target).startsWith('..'));
}

describe('domain 層不依賴 UI 框架', () => {
  const files = sourceFiles(domainDir);
  const violations = files.flatMap((f) =>
    valueImports(readFileSync(f, 'utf8'))
      .filter((spec) => !allowed(f, spec))
      .map((spec) => `${toPosixPath(relative(domainDir, f))} -> ${spec}`),
  );

  it('有掃到檔案', () => {
    expect(files.length).toBeGreaterThan(0);
  });

  it('正式程式碼只 import domain 內的檔與 shared/（既有例外除外）', () => {
    expect(violations.filter((v) => !BASELINE.has(v))).toEqual([]);
  });

  it('例外名單沒有已清掉的項目', () => {
    expect([...BASELINE].filter((b) => !violations.includes(b))).toEqual([]);
  });

  it('解析器認得各種 import 寫法', () => {
    const src = [
      "import { a } from 'vue';",
      "import type { B } from 'quasar';",
      "import {\n  c,\n  d,\n} from 'pinia';",
      "export { e } from 'vue-i18n';",
      "export type { F } from 'x-type';",
      "import 'side-effect';",
      "const g = () => import('lazy');",
      "const h = () => import ('spaced');",
    ].join('\n');
    expect(valueImports(src).sort()).toEqual(['lazy', 'pinia', 'side-effect', 'spaced', 'vue', 'vue-i18n']);
  });

  it('路徑正規化後才判斷，不能用 .. 繞出 domain 或 shared', () => {
    const file = join(domainDir, 'dynamic/x.ts');
    expect(allowed(file, 'src/domain/dynamic/types')).toBe(true);
    expect(allowed(file, 'shared/rule-cases.json')).toBe(true);
    expect(allowed(file, 'src/domain/../i18n/locale-settings')).toBe(false);
    expect(allowed(file, 'shared/../frontend/src/i18n/locale-settings')).toBe(false);
  });
});
