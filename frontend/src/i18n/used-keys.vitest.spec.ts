import { readdirSync, readFileSync } from 'node:fs';
import { dirname, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { badKeys, usedKeys, type UsedKey } from './used-keys';

/**
 * 四語缺鍵掃描的另一半（票 #119）：locales.vitest.spec.ts 只比四語鍵集合一致，四語一起缺的鍵抓不到，
 * 畫面會直接印出 `a.b.c`。這裡掃原始碼裡 t()／te()／tm() 用到的鍵，每個都要在繁中表裡（其他三語由鍵集合測試保證）。
 */
const src = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const files = (readdirSync(src, { recursive: true }) as string[])
  .filter((f) => /\.(ts|vue)$/.test(f) && !/\.(vitest\.)?spec\.ts$|\.d\.ts$/.test(f) && !f.startsWith('test-utils'))
  .map((f) => resolve(src, f));

describe('原始碼用到的翻譯鍵', () => {
  const call = (method: UsedKey['method']) => (key: string): UsedKey => ({ method, key });
  const [t, te, tm] = [call('t'), call('te'), call('tm')];

  it('掃描抓得到字面鍵與樣板鍵（防正則失效）', () => {
    const source = [
      "t('menu.home'); $t(\"common.cancel\"); i18n.global.t('a.b', { n: 1 }); te(`approval.mode.${m}`); t(`x.y.pre${n}`)",
      "format('not.a.key'); emit('also.not'); t(variable); t(`${whole}.x`); t('c.d.' + kind)",
    ].join('\n');
    expect(usedKeys(source)).toEqual([
      t('menu.home'), t('common.cancel'), t('a.b'), te('approval.mode.*'), t('x.y.pre*'), t('c.d.*'),
    ]);
  });

  it('樣板鍵保留插值前後每一段固定文字，插值裡可以有大括號、字串與巢狀樣板', () => {
    const source = [
      't(`theme.styles.${s}.desc`); t(`help.${s}Title`); t(`a.${x}.b.${y}`)',
      "t(`a.${f({ k: '}' })}.c`); t(`a.${on ? `${p}x` : q}.d`); t(`a.${x}.` + y)",
    ].join('\n');
    expect(usedKeys(source).map((u) => u.key)).toEqual(['theme.styles.*.desc', 'help.*Title', 'a.*.b.*', 'a.*.c', 'a.*.d', 'a.*.*']);
  });

  it('記下呼叫種類；呼叫名和左括號之間可以有空白或換行', () => {
    expect(usedKeys("t ('a.b'); tm\n(\n 'c.d'); $te  (`e.${x}`)")).toEqual([t('a.b'), tm('c.d'), te('e.*')]);
  });

  it('註解裡的呼叫不算：//、/* */、<!-- -->', () => {
    const source = [
      "// t('no.line')", "const a = 1; // 舊寫法 t('no.tail')", "/* t('no.block')", " * t('no.block2') */", "/** don't t('no.doc') */",
      "<!-- <b>{{ t('no.html') }}</b>", "     :label=\"t('no.html2')\" -->", "t('yes.after')",
    ].join('\n');
    expect(usedKeys(source).map((u) => u.key)).toEqual(['yes.after']);
  });

  it('字串與網址裡的 //、/* 不是註解，後面的呼叫照算', () => {
    const source = [
      "<q-file accept=\"image/*\" :label=\"t('yes.accept')\" /> <!-- x -->",
      "const u = 'http://x'; t('yes.url'); const g = `a/*${t('yes.inTemplate')}`; /* c */",
      "<a>https://example.test {{ t('yes.text') }}</a>", "<p>it's</p> <!-- t('no.html') --> {{ t('yes.apostrophe') }}",
      "s.replace(/\\/*$/, ''); t('yes.regex')", "/* end */",
    ].join('\n');
    expect(usedKeys(source).map((u) => u.key))
      .toEqual(['yes.accept', 'yes.url', 'yes.inTemplate', 'yes.text', 'yes.apostrophe', 'yes.regex']);
  });

  const table = { a: { b: 'x', group: { c: 'y' }, list: ['z'] }, s: { one: { desc: 'd', title: 't' } }, h: { aTitle: 'x' } };

  it('t／te 要指到一句文字，tm 要指到物件或陣列', () => {
    expect(badKeys(table, [t('a.b'), te('a.b'), tm('a.group'), tm('a.list')])).toEqual([]);
    expect(badKeys(table, [t('a.missing'), t('a.group'), te('a.list'), tm('a.b'), tm('a.missing')]))
      .toEqual(['a.missing', 'a.group', 'a.list', 'a.b', 'a.missing']);
  });

  it('樣板鍵驗完整路徑：後綴拼錯、指到的種類不對、前綴對不到都算錯', () => {
    expect(badKeys(table, [t('s.*.desc'), t('h.*Title'), t('a.gr*.c'), tm('s.*'), t('s.*'), tm('*.group')])).toEqual([]);
    expect(badKeys(table, [t('s.*.decs'), t('h.*Body'), t('a.nope.*'), tm('h.*'), t('a.group.z*'), tm('s.*.desc')]))
      .toEqual(['s.*.decs', 'h.*Body', 'a.nope.*', 'h.*', 'a.group.z*', 's.*.desc']);
  });

  // 政策代碼、權限範圍這類插值值本身帶點（policies.items.${code}.help、aiTokens.scopeHints.${scope}）
  it('插值值可以跨好幾層，後面的固定文字照樣要對', () => {
    const nested = { p: { items: { task: { notify: { done: { help: 'x' } } } } } };
    expect(badKeys(nested, [t('p.items.*.help'), t('p.items.*')])).toEqual([]);
    expect(badKeys(nested, [t('p.items.*.hepl')])).toEqual(['p.items.*.hepl']);
  });

  it('字串相接只驗固定前綴', () => {
    expect(badKeys(table, [t('a.*'), t('s.*'), t('a.gr*')])).toEqual([]);
    expect(badKeys(table, [t('a.nope.*'), tm('a.b.*')])).toEqual(['a.nope.*', 'a.b.*']);
  });

  it('每個用到的鍵都在 zh-TW ui.json', () => {
    let total = 0;
    const missing = files.flatMap((file) => {
      const used = usedKeys(readFileSync(file, 'utf8'));
      total += used.length;
      return badKeys(zhTW, used).map((k) => `${relative(src, file)}: ${k}`);
    });
    expect(total).toBeGreaterThan(1000);
    expect(missing).toEqual([]);
  });
});
