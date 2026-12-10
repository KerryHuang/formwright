/** 兩個欄位值是否相同：undefined 與 null 都是「沒有值」，陣列與物件比序列化後的內容。 */
export const sameValue = (a: unknown, b: unknown): boolean => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);
