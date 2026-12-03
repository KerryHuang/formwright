/**
 * 帶值鏈（config.defaultChain，s2f §8.1）的前端預覽：語意同後端 DefaultChain.Resolve 與 DefaultChainFill，
 * 存檔時以後端重算為準（表頭參照改變後的整批重算只在後端，前端存檔後重讀）。
 */

const isEmpty = (v: unknown) => v === null || v === undefined || v === '';

/** 依序取第一個有值的來源；null、沒有值、空字串算空，0 算有值。 */
export function resolveDefaultChain(candidates: readonly unknown[]): unknown {
  return candidates.find((c) => !isEmpty(c)) ?? null;
}

const same = (a: unknown, b: unknown) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);

/**
 * 本欄未手改才帶入：新列（沒有 baseline）只在空白時帶，已存的列在值和保存值相同時重算（求值為空也寫入空值，同後端的快照語意）。
 * `auto` 是這一列上次自動帶入的值（只在畫面記憶體裡）：值還等於它就不算手改，照鏈重算。
 */
export function defaultChainPatch(
  key: string, candidates: readonly unknown[], current: Record<string, unknown>, baseline?: Record<string, unknown>,
  auto?: Record<string, unknown>,
): Record<string, unknown> {
  const untouched = isAutoValue(key, current, auto)
    || (baseline === undefined ? isEmpty(current[key]) : same(current[key], baseline[key]));
  return untouched ? { [key]: resolveDefaultChain(candidates) } : {};
}

/** 值仍是上次自動帶入的（使用者沒改過）；存檔時這種欄位不送，交後端重新求值。 */
export function isAutoValue(key: string, current: Record<string, unknown>, auto?: Record<string, unknown>): boolean {
  return auto !== undefined && key in auto && same(current[key], auto[key]);
}
