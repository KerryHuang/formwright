/**
 * 檔案／容量大小的唯一格式化（票 #214）。
 * 規則：1024 進位；單位 B、KB、MB、GB、TB，取數值小於 1024 的最小單位（四捨五入後滿 1024 就再升一級）；
 * B 為整數，其餘最多一位小數、尾端的 0 不顯示；小數點與千分位照傳入的語系。
 */
export function formatBytes(n: number, locale: string): string {
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let v = n;
  let i = 0;
  while (Math.round(v * 10) / 10 >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return `${v.toLocaleString(locale, { maximumFractionDigits: i === 0 ? 0 : 1 })} ${units[i]}`;
}

/**
 * 句子裡單位固定寫「MB」時用（語系包的 `{size} MB`），只回數字；最多兩位小數
 * （上限很小時一位小數會四捨五入成 0）。
 */
export function formatMegabytes(n: number, locale: string): string {
  return (n / 1024 ** 2).toLocaleString(locale, { maximumFractionDigits: 2 });
}
