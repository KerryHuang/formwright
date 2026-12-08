// 匿名回報的推播（設計 §7.5）：每分鐘的 cron 掃 ops_anon 的 notify_pending 旗標，排進 ops_core 的推播佇列，再清旗標。
// 兩個 D1 不能同一個交易：先排推播（dedupe_key 固定，重排也只有一列），再在 ops_anon 記下已推的時間；
// 中途失敗下一輪重做，不會重複推播。推播規則鍵 anon 關掉時一樣記成已推（之後打開不補推舊的）。

import type { Db, Stmt } from "../shared/db";
import { channelsFor, enqueueStmts } from "../shared/outbox";
import type { ChannelEnv, Runtime } from "../shared/runtime";
import type { Settings } from "../shared/settings";
import { iso } from "../shared/util";

/** 每輪最多處理幾個指紋（§6.2 單輪上限：推播每輪最多送 10 則）。 */
export const ANON_NOTIFY_PER_ROUND = 10;

export interface AnonContext {
  db: Db;
  anon: Db;
  rt: Runtime;
  env: ChannelEnv;
  settings: Settings;
}

interface Row {
  fingerprint: string;
  source: string;
  exception_type: string;
  route: string | null;
  total_count: number;
  installs: number;
  last_version: string;
  new_notified_utc: string | null;
  spread_notified_utc: string | null;
}

/** 推播標題：只用代碼與數字（例外型別與路由樣板已過契約的格式白名單，§14 輸入不可信）。 */
export function anonTitle(r: Pick<Row, "source" | "exception_type" | "route">): string {
  const kind = r.source === "client" ? "前端錯誤" : "伺服器錯誤";
  return `${kind}：${r.exception_type}${r.route ? `（${r.route}）` : ""}`;
}

export async function processAnonNotifications(c: AnonContext): Promise<number> {
  const rows = await c.anon.all<Row>(
    `SELECT fingerprint, source, exception_type, route, total_count, installs, last_version, new_notified_utc, spread_notified_utc
       FROM anon_fingerprint WHERE notify_pending = 1 ORDER BY fingerprint LIMIT ?`,
    ANON_NOTIFY_PER_ROUND,
  );
  if (rows.length === 0) return 0;
  const now = c.rt.now();
  const threshold = c.settings.int("anon.spreadThreshold");
  const channels = channelsFor(c.settings, "anon");
  const link = (fp: string) => (c.env.CONSOLE_URL ? `\n${c.env.CONSOLE_URL}/anon/${fp}` : "");
  const enqueue: Stmt[] = [];
  const marks: Stmt[] = [];
  for (const r of rows) {
    const sendNew = r.installs >= 1 && r.new_notified_utc === null;
    const sendSpread = r.installs >= threshold && r.spread_notified_utc === null;
    const facts = `受影響 ${r.installs} 套、次數 ${r.total_count}　版本 ${r.last_version}`;
    if (sendNew) {
      enqueue.push(...enqueueStmts(c.db, {
        dedupeKey: `anon:new:${r.fingerprint}`, kind: "anon", silent: true,
        subject: "匿名回報：新錯誤特徵",
        body: `🆕 匿名回報：新錯誤特徵\n${anonTitle(r)}\n${facts}${link(r.fingerprint)}`,
      }, channels, now));
    }
    if (sendSpread) {
      enqueue.push(...enqueueStmts(c.db, {
        dedupeKey: `anon:spread:${r.fingerprint}`, kind: "anon", silent: true,
        subject: `匿名回報：錯誤擴散到 ${r.installs} 套`,
        body: `📈 匿名回報：錯誤擴散到 ${r.installs} 套\n${anonTitle(r)}\n${facts}${link(r.fingerprint)}`,
      }, channels, now));
    }
    // 旗標以讀到的狀態為條件清掉：這期間又有回報把它設回 1（例如剛達擴散門檻）時，時間照記、旗標留給下一輪
    marks.push(c.anon.stmt(
      `UPDATE anon_fingerprint SET
         new_notified_utc = CASE WHEN ?2 = 1 THEN COALESCE(new_notified_utc, ?1) ELSE new_notified_utc END,
         spread_notified_utc = CASE WHEN ?3 = 1 THEN COALESCE(spread_notified_utc, ?1) ELSE spread_notified_utc END,
         notify_pending = CASE WHEN installs = ?5 THEN 0 ELSE notify_pending END
       WHERE fingerprint = ?4`,
      iso(now), sendNew ? 1 : 0, sendSpread ? 1 : 0, r.fingerprint, r.installs,
    ));
  }
  await c.db.batch(enqueue);
  await c.anon.batch(marks);
  return rows.length;
}
