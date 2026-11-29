import { readdirSync, readFileSync } from 'node:fs';
import { dirname, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { badKeys, usedKeys } from './used-keys';

/**
 * 四語缺鍵掃描的另一半（票 #119）：locales.vitest.spec.ts 只比四語鍵集合一致，四語一起缺的鍵抓不到，
 * 畫面會直接印出 `a.b.c`。這裡掃原始碼裡 t()／te()／tm() 用到的鍵，每個都要在繁中表裡（其他三語由鍵集合測試保證）。
 */
const src = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const files = (readdirSync(src, { recursive: true }) as string[])
  .filter((f) => /\.(ts|vue)$/.test(f) && !/\.(vitest\.)?spec\.ts$|\.d\.ts$/.test(f) && !f.startsWith('test-utils'))
  .map((f) => resolve(src, f));

describe('原始碼用到的翻譯鍵', () => {
  it('掃描抓得到字面鍵與樣板鍵（防正則失效）', () => {
    const source = [
      "t('menu.home'); $t(\"common.cancel\"); i18n.global.t('a.b', { n: 1 }); te(`approval.mode.${m}`); t(`x.y.pre${n}`)",
      "format('not.a.key'); emit('also.not'); t(variable); t(`${whole}.x`); t('c.d.' + kind)",
    ].join('\n');
    expect(usedKeys(source)).toEqual([
      { key: 'menu.home', dynamic: false }, { key: 'common.cancel', dynamic: false }, { key: 'a.b', dynamic: false },
      { key: 'approval.mode.', dynamic: true }, { key: 'x.y.pre', dynamic: true }, { key: 'c.d.', dynamic: true },
    ]);
  });

  it('缺的鍵、指到整組的鍵、前綴對不到的樣板鍵都算錯', () => {
    const table = { a: { b: 'x', group: { c: 'y' } } };
    const used = (key: string, dynamic = false) => ({ key, dynamic });
    expect(badKeys(table, [used('a.b'), used('a.group.', true), used('a.gr', true), used('a.', true)])).toEqual([]);
    expect(badKeys(table, [used('a.missing'), used('a.group'), used('a.nope.', true), used('a.group.z', true)]))
      .toEqual(['a.missing', 'a.group', 'a.nope.', 'a.group.z']);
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
