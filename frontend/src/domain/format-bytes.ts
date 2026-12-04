/**
 * 檔案／容量大小的唯一格式化（票 #214）。
 * 規則：1024 進位；單位 B、KB、MB、GB、TB，取數值小於 1024 的最小單位（依該單位的顯示精度四捨五入後滿 1024 就再升一級）；
 * B 為整數，其餘最多一位小數、尾端的 0 不顯示；小數點與千分位照傳入的語系。
 * 非法輸入：負數照絕對值換單位再加負號；NaN、Infinity 回「—」（同缺值顯示）；語系格式錯誤時用瀏覽器預設格式。
 */
export function formatBytes(n: number, locale: string): string {
  if (!Number.isFinite(n)) return '—';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let v = Math.abs(n);
  let i = 0;
  const scale = () => (i === 0 ? 1 : 10);
  while (Math.round(v * scale()) / scale() >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return `${signed(n, v, i === 0 ? 0 : 1, locale)} ${units[i]}`;
}

/**
 * 句子裡單位固定寫「MB」時用（語系包的 `{size} MB`），只回數字；最多兩位小數
 * （上限很小時一位小數會四捨五入成 0）。非法輸入的處理同 formatBytes。
 */
export function formatMegabytes(n: number, locale: string): string {
  if (!Number.isFinite(n)) return '—';
  return signed(n, Math.abs(n) / 1024 ** 2, 2, locale);
}

/** 絕對值依小數位與語系轉字串，原值為負且捨入後不是 0 才加負號。 */
function signed(n: number, abs: number, digits: number, locale: string): string {
  const value = n < 0 && Math.round(abs * 10 ** digits) > 0 ? -abs : abs;
  const options = { maximumFractionDigits: digits };
  try {
    return value.toLocaleString(locale, options);
  } catch {
    return value.toLocaleString(undefined, options);
  }
}
