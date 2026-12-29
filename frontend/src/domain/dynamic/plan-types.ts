/** 「計畫」設定頁的一個計畫（s4p 設計 §8.5）：GET /plans/settings 的一筆，名稱已依讀者語系組好。 */
export interface PlanSetting {
  key: string;
  appName: string;
  name: string;
  /** 執行鈕的文字（例：立即檢查）；套件沒寫時沒有值。 */
  action?: string | null;
  appOpen: boolean;
  moduleKey?: string | null;
  moduleName?: string | null;
  /** false：套件沒有宣告排程，只能手動執行。 */
  schedulable: boolean;
  active: boolean;
  /** 客戶設定的時間（HH:mm）；沒有值用 defaultTime。 */
  time?: string | null;
  defaultTime?: string | null;
  runAsUserId?: string | null;
  runAsName?: string | null;
  runAsInactive: boolean;
  /** 計畫的範圍改過，排程已自動關閉，等人看過再開。 */
  closedByChange: boolean;
  lastRunDate?: string | null;
  lastResult?: 'succeeded' | 'failed' | null;
  /** 今天的排程已經跑過（手動執行不算）。 */
  ranToday: boolean;
  /** 從沒設定過時沒有值。 */
  rowVersion?: string | null;
}

export interface PlanSettings {
  plans: PlanSetting[];
  /** 可以指定成執行身分的使用者（啟用中的）。 */
  users: { userId: string; name: string }[];
}

export interface PlanScheduleInput {
  active: boolean;
  time: string | null;
  runAsUserId: string | null;
  rowVersion: string | null;
}
