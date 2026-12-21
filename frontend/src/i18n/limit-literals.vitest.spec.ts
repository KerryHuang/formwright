import { describe, expect, it } from 'vitest';

/** 票 #234：上限只有後端一份（GET /me 的 limits）。正式程式碼不得宣告 MAX 常數字面值，例外列在下面。 */
const sources = import.meta.glob(['../**/*.{ts,vue}', '!../**/*.spec.ts', '!../stores/test-limits.ts'], {
  query: '?raw', import: 'default', eager: true,
}) as Record<string, string>;

/** 例外綁「檔案＋名稱」：別的檔案宣告同名常數一樣要擋。 */
const ALLOWED = [
  // 登入前就要用的語系解析，等不到 GET /me
  './locale.ts MAX_CODE_LENGTH',
  './locale-settings.ts MAX_PARENT_DEPTH',
  // 畫面呈現與數值型別，不是和後端共有的上限
  '../domain/dynamic/approval-graph-layout.ts MANUAL_LABEL_MAX_PX',
  '../presentation/dynamic/approval/progress-graph.ts MAX_ZOOM',
  '../presentation/dynamic/approval/progress-graph.ts GRAPH_MAX_HEIGHT_RATIO',
  '../domain/dynamic/approval-notify.ts MAX_LONG',
  '../components/framework/InlineEditableDataTable.vue TABLET_MAX_COLUMNS',
  // 多層展開的縮排最多三階（s4p2 設計 §14 的版面規則，L 標記照樣寫出真正層次；不是和後端共有的上限）
  '../domain/dynamic/structure.ts MAX_INDENT',
  // 瀏覽器回溯式規則運算式的即時比對工作量（防卡頓的技術限制，後端用 NonBacktracking、沒有對應上限；s3c1 K-10）
  '../domain/dynamic/text-pattern.ts MAX_WORK',
];

/** 票 #218：maxlength、max 不寫數字（單雙引號、綁定或靜態都算）。 */
const ALLOWED_ATTRS = [
  // #234、#218 範圍外的既有字面值：儀表板前 N 筆與比較期數、超轉容許百分比、小數位數
  '../presentation/dashboards/CardOptionsDialog.vue max=100',
  '../presentation/dashboards/CardOptionsDialog.vue max=12',
  '../presentation/dynamic/conversions/ConversionEditorDialog.vue max=100',
  '../presentation/dynamic/designer/FieldEditorDialog.vue max=6',
];

const literalAttrs = Object.entries(sources).flatMap(([file, source]) =>
  [...source.matchAll(/<[\w-]+\b[^<]*?>/gs)].flatMap(([tag]) =>
    [...tag.matchAll(/(?<![\w-])(maxlength|max)=(["'])\s*(\d+)\s*\2/g)]
      // 驗證碼 6 位是 TOTP 格式，不是可調的上限
      .filter((m) => !(m[1] === 'maxlength' && m[3] === '6' && tag.includes('one-time-code')))
      .map((m) => `${file} ${m[1]}=${m[3]}`)));

const declared = Object.entries(sources).flatMap(([file, source]) =>
  [...source.matchAll(/\b((?:\w+_)?MAX(?:_\w+)?)\s*(?::\s*[^=;\n]+)?=\s*\d/g)].map((m) => `${file} ${m[1]!}`));

describe('limits are not duplicated in the frontend', () => {
  it('scans the sources', () => expect(declared).toContain('./locale-settings.ts MAX_PARENT_DEPTH'));

  it('writes no literal maxlength or max outside the allow list', () => {
    expect(literalAttrs.filter((a) => !ALLOWED_ATTRS.includes(a))).toEqual([]);
  });

  it('declares no MAX constant outside the allow list', () => {
    expect(declared.filter((d) => !ALLOWED.includes(d))).toEqual([]);
  });
});
