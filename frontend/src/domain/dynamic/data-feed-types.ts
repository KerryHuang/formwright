/** 外部資料來源（tx1a §7.3、§11.2）：GET /ops/data-feeds 的一筆。訊息（略過原因、錯誤）已依讀者語系組好。 */
export interface DataFeed {
  key: string;
  appKey: string;
  code: string;
  provider: string;
  moduleKey: string;
  moduleName: string;
  enabled: boolean;
  runHour: number;
  pick: string;
  lastStartedUtc: string | null;
  lastFinishedUtc: string | null;
  /** succeeded、failed、skipped；沒跑過是 null。 */
  result: 'succeeded' | 'failed' | 'skipped' | null;
  written: number;
  skipped: number;
  skipReasons: string[];
  error: string | null;
  consecutiveFailures: number;
  /** 對目標模組有編輯權：顯示「立即執行」。 */
  canRun: boolean;
}
