/**
 * 原始碼裡的翻譯鍵掃描（只給守衛測試用，見 used-keys.vitest.spec.ts）。用正則切詞，不是 TypeScript／Vue parser。
 *
 * 抓得到：`t`／`te`／`tm`（含 `$t`、`x.global.t`）的第一個參數是字串、樣板字串或「字串 + …」，且開頭固定文字含 `.`。
 *
 * 不涵蓋：
 * - 鍵放在變數、陣列、物件裡再傳進去（`t(key)`、`t(cond ? 'a.b' : 'c.d')`），開頭就是插值的樣板（`${ns}.x`），改名的呼叫（`vt('…')`）。
 * - 「字串 + …」只驗固定前綴。
 * - 樣板插值 `${…}` 可代任意文字、可跨層（政策代碼這類值本身帶 `.`），只驗固定文字：不保證每個插值值都有對應的鍵，也不驗層數。
 * - 插值裡的大括號只認字串與一層巢狀樣板；更深的巢狀、含引號或大括號的正則可能切錯。
 * - 註解只認 `//`（前面不是 `:`）、`/* *\/`、`<!-- -->`；模板內文裡不在引號中的 `//`、`/*` 也當成註解。
 * - 寫在一般字串裡的 `t('a.b')` 照樣算（Vue 屬性值就是這種寫法）。
 */
export interface UsedKey {
  method: 't' | 'te' | 'tm';
  /** 鍵或鍵的樣式：`*` 是插值或字串相接後面不明的部分。 */
  key: string;
}

// 依序比對：字串（保留）、跳脫字元（保留，讓正則裡的 \/* 不算註解）、註解（拿掉）。' 與 " 不跨行；緊接在英文字母後的 ' 是內文撇號（it's），不當字串開頭
const TOKEN = /((?<![A-Za-z])'(?:\\.|[^'\\\n])*'|"(?:\\.|[^"\\\n])*"|`(?:\\[\s\S]|[^`\\])*`|\\.)|<!--[\s\S]*?-->|\/\*[\s\S]*?\*\/|(?<!:)\/\/.*/g;
const stripComments = (source: string) => source.replace(TOKEN, (_, keep: string | undefined) => keep ?? ' ');

// 插值：大括號可巢狀一層，裡面的字串與樣板整段跳過
const QUOTED = String.raw`'(?:\\.|[^'\\\n])*'|"(?:\\.|[^"\\\n])*"|\x60(?:\\.|\$\{[^{}]*\}|[^\x60\\])*?\x60`;
const BRACED = String.raw`\{(?:${QUOTED}|[^{}'"\x60])*\}`;
const HOLE = String.raw`\$\{(?:${QUOTED}|${BRACED}|[^{}'"\x60])*\}`;
// 呼叫名前面不可以是識別字的一部分（format('…')、emit('…') 不算）
const CALL = new RegExp(
  String.raw`(?<![\w$])\$?(t[em]?)\s*\(\s*(?:('[^'\n]*'|"[^"\n]*")|\x60((?:${HOLE}|[^\x60$]|\$(?!\{))*)\x60)(\s*\+)?`, 'g');
const HOLES = new RegExp(HOLE, 'g');

export function usedKeys(source: string): UsedKey[] {
  return [...stripComments(source).matchAll(CALL)].flatMap((m) => {
    const text = m[2] !== undefined ? m[2].slice(1, -1) : m[3]!.replace(HOLES, '*');
    if (!/^[A-Za-z][\w-]*\./.test(text)) return [];
    return [{ method: m[1] as UsedKey['method'], key: m[4] ? `${text}*` : text }];
  });
}

/** 表裡每個節點的完整路徑；text＝是一句文字，否則是物件或陣列。 */
function paths(node: object, prefix = ''): { path: string; text: boolean }[] {
  return Object.entries(node).flatMap(([k, v]) => {
    const path = prefix + k;
    return typeof v === 'object' && v !== null ? [{ path, text: false }, ...paths(v, `${path}.`)] : [{ path, text: typeof v === 'string' }];
  });
}

const pattern = (key: string) => new RegExp(`^${key.split('*').map((p) => p.replace(/[.+?^${}()|[\]\\]/g, '\\$&')).join('.*')}$`);

/** 表裡找不到的鍵：整條路徑要對得到至少一個節點；t／te 要是一句文字，tm 要是物件或陣列。 */
export function badKeys(table: object, used: UsedKey[]): string[] {
  const all = paths(table);
  return used.filter(({ method, key }) => {
    const re = pattern(key);
    return !all.some((n) => n.text !== (method === 'tm') && re.test(n.path));
  }).map((u) => u.key);
}
