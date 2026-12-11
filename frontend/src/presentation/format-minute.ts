import { date } from 'quasar';

/**
 * 時間字串 → 瀏覽器時區的 YYYY-MM-DD HH:mm，不標時區；沒帶時區的牆上時間原樣顯示。缺值的替代字由呼叫端決定。
 * 要照營運時區並標時區尾綴的，用 domain/ops/ops-format 的 formatTime。
 */
export const formatLocalMinute = (iso: string): string =>
  // 牆上時間不經 Date：瀏覽器時區有日光節約時，跳時缺口的時間會被位移（#511）
  /(Z|[+-]\d{2}:?\d{2})$/i.test(iso)
    ? date.formatDate(new Date(iso), 'YYYY-MM-DD HH:mm')
    : iso.slice(0, 16).replace('T', ' ');
