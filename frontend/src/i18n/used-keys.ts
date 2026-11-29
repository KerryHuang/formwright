/** 原始碼裡的翻譯鍵掃描（只給守衛測試用，見 used-keys.vitest.spec.ts）。 */
export interface UsedKey {
  /** 字面鍵；dynamic 時是 `${…}` 或 `+` 之前的固定前綴。 */
  key: string;
  dynamic: boolean;
}

// t／te／tm／$t 的第一個參數是字串或樣板字串；前面不可以是識別字的一部分（format('…')、emit('…') 不算）
const CALL = /(?<![\w$])\$?t[em]?\(\s*(['"`])([A-Za-z][\w-]*\.(?:(?!\1)[^\n$]|\$(?!\{))*)(\1\s*\+|\1|\$\{)/g;

export function usedKeys(source: string): UsedKey[] {
  return [...source.matchAll(CALL)].map((m) => ({ key: m[2]!, dynamic: m[3] !== m[1] }));
}

/** 表裡找不到的鍵：字面鍵要指到一句文字；樣板鍵的前綴要至少對得到一個項目。 */
export function badKeys(table: object, used: UsedKey[]): string[] {
  const node = (path: string[]): unknown => path.reduce<unknown>((o, p) => (o as Record<string, unknown> | undefined)?.[p], table);
  return used.filter(({ key, dynamic }) => {
    const parts = key.split('.');
    if (!dynamic) return typeof node(parts) !== 'string';
    const last = parts.pop()!;
    const parent = node(parts);
    return typeof parent !== 'object' || parent === null || !Object.keys(parent).some((k) => k.startsWith(last));
  }).map((u) => u.key);
}
