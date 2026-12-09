// 控制台一次請求的相依與設定狀態。

import type { Db } from "../shared/db";
import type { ChannelEnv, Runtime } from "../shared/runtime";

export interface ConsoleEnv extends ChannelEnv {
  DB: D1Database;
  /** ops_anon（o3b）：匿名回報與版本分頁。 */
  ANON: D1Database;
  ASSETS?: Fetcher;
  CONSOLE_SESSION_KEY?: string;
  /** Email 備援開關（wrangler 部署設定，`on`＝開，其他值＝關；O3-T28）。 */
  CONSOLE_LOGIN_EMAIL_FALLBACK?: string;
  /** 推送金鑰的密封金鑰（o3c，§5.3；ingest 與 console 設同一個值）。沒設時不能新增金鑰。 */
  KEY_SEALING_KEY?: string;
}

export interface ConsoleDeps {
  db: Db;
  anon: Db;
  rt: Runtime;
  /** 回應之後還要做的事（送推播）；正式環境是 ctx.waitUntil，測試可以直接收起來等。 */
  waitUntil(p: Promise<unknown>): void;
}

export interface ConsoleCtx extends ConsoleDeps {
  env: ConsoleEnv;
  /** null＝TELEGRAM_* 或 CONSOLE_SESSION_KEY 設定不全（fail closed）。 */
  key: CryptoKey | null;
}

export interface SessionInfo {
  idHash: string;
  ref: string;
}
