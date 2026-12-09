// D1 寫入量估計（心跳與控制台總覽共用）。

import type { Db } from "./db";
import { iso } from "./util";

/** D1 免費方案每日寫入額度（Cloudflare 的外部事實，§3.3），顯示比例用。 */
export const D1_FREE_DAILY_WRITES = 100_000;

/**
 * D1 寫入列數估計：依各表當天新增的列數乘上每列大約的寫入數（含索引與後續更新，§9.2 的估法）。
 * 只是估計，實際以 Cloudflare 後台為準。
 */
export async function estimateWrites(db: Db, from: number, to: number): Promise<number> {
  const r = await db.first<{ samples: number; outbox: number; audit: number; logins: number; history: number; instances: number }>(
    `SELECT
       (SELECT COUNT(*) FROM incident_history WHERE created_utc >= ?1 AND created_utc < ?2) AS history,
       (SELECT COUNT(*) FROM instance WHERE push_state = 'ok') AS instances,
       (SELECT COUNT(*) FROM probe_sample WHERE sampled_utc >= ?1 AND sampled_utc < ?2) AS samples,
       (SELECT COUNT(*) FROM notify_outbox WHERE created_utc >= ?1 AND created_utc < ?2) AS outbox,
       (SELECT COUNT(*) FROM console_audit WHERE created_utc >= ?1 AND created_utc < ?2) AS audit,
       (SELECT COUNT(*) FROM console_login WHERE created_utc >= ?1 AND created_utc < ?2) AS logins`,
    iso(from), iso(to),
  );
  if (!r) return 0;
  // 樣本：新增＋日後清掉；推播：新增、認領、結果、通道狀態、索引；稽核：新增＋索引；登入碼：新增、索引、狀態更新；
  // 雲端事件歷程：歷程與索引、事件列、日後清掉；推送心跳：每個推送正常的實例出廠每 10 分鐘一次（實例與金鑰各一列，§9.2）
  const hours = Math.max(0, (to - from) / 3_600_000);
  return r.samples * 2 + r.outbox * 5 + r.audit * 2 + r.logins * 4 + r.history * 4 + Math.round(r.instances * Math.min(hours, 24) * 6 * 2);
}

/**
 * 匿名回報的寫入估計（§9.2：一份約 3 件時約 15 列；這裡依實際寫法估：安裝 1、日計 1、每件 occurrence 與指紋各 1，
 * 取平均 3 件再加索引與清理）。份數取 ops_anon.anon_daily。
 */
export function anonWrites(reports: number): number {
  return reports * 12;
}
