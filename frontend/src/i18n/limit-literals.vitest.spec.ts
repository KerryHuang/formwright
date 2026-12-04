import { describe, expect, it } from 'vitest';

/** 票 #234：上限只有後端一份（GET /me 的 limits）。正式程式碼不得宣告 MAX 常數字面值，例外列在下面。 */
const sources = import.meta.glob(['../**/*.{ts,vue}', '!../**/*.spec.ts', '!../stores/test-limits.ts'], {
  query: '?raw', import: 'default', eager: true,
}) as Record<string, string>;

const ALLOWED = [
  // 登入前就要用的語系解析，等不到 GET /me
  'MAX_CODE_LENGTH', 'MAX_PARENT_DEPTH',
  // 畫面呈現與數值型別，不是和後端共有的上限
  'MANUAL_LABEL_MAX_PX', 'MAX_ZOOM', 'GRAPH_MAX_HEIGHT_RATIO', 'MAX_LONG',
  // 欄位長度，票 #218
  'TEXT_MAX', 'DESCRIPTION_MAX', 'SITE_NAME_MAX',
];

const declared = Object.entries(sources).flatMap(([file, source]) =>
  [...source.matchAll(/\b((?:\w+_)?MAX(?:_\w+)?)\s*=\s*\d/g)].map((m) => ({ file, name: m[1]! })));

describe('limits are not duplicated in the frontend', () => {
  it('scans the sources', () => expect(declared.map((d) => d.name)).toContain('MAX_PARENT_DEPTH'));

  it('declares no MAX constant outside the allow list', () => {
    expect(declared.filter((d) => !ALLOWED.includes(d.name))).toEqual([]);
  });
});
