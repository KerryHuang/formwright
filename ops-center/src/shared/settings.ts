// 廠商設定的單一來源（設計 §16.3）：出廠值與範圍只寫在這裡，D1 `setting` 表只存覆寫值，控制台從 API 讀。
// o3a 只登記本段用得到的項目；push.*、anon.*、其他 retention.* 由 o3b、o3c 加。
// console.* 的範圍是安全底線（§17），控制台只能在範圍內調。

import type { Db } from "./db";

export type RuleSet = Record<string, boolean>;

interface Base {
  key: string;
  label: string;
}
export interface IntSetting extends Base {
  type: "int";
  default: number;
  min: number;
  max: number;
  unit: string;
}
export interface BoolSetting extends Base {
  type: "bool";
  default: boolean;
}
/** 推播規則：鍵是事件種類，值是要不要推。鍵集合固定，不認得的鍵拒收。 */
export interface RulesSetting extends Base {
  type: "rules";
  default: RuleSet;
  ruleLabels: Record<string, string>;
}
export type SettingDef = IntSetting | BoolSetting | RulesSetting;

const int = (key: string, label: string, def: number, min: number, max: number, unit: string): IntSetting => ({
  key, label, type: "int", default: def, min, max, unit,
});

export const SETTINGS: readonly SettingDef[] = [
  int("probe.defaultIntervalMinutes", "目標沒填間隔時的探測間隔", 1, 1, 60, "分鐘"),
  int("probe.timeoutMs", "單次探測逾時", 10000, 2000, 30000, "毫秒"),
  int("probe.retrySeconds", "失敗後同一輪重試的等待", 20, 5, 40, "秒"),
  int("notify.telegramMaxPerHour", "Telegram 每小時上限", 30, 5, 120, "則"),
  int("notify.emailMaxPerHour", "Email 每小時上限", 10, 1, 50, "封"),
  {
    key: "notify.telegramRules", label: "Telegram 推哪些", type: "rules",
    default: { probe: true, heartbeat: true },
    ruleLabels: { probe: "探測掛掉、恢復", heartbeat: "每日心跳（靜音）" },
  },
  {
    key: "notify.emailRules", label: "Email 寄哪些", type: "rules",
    default: { probe: true },
    ruleLabels: { probe: "探測掛掉、恢復" },
  },
  int("console.loginCodeTtlMinutes", "登入碼有效時間", 5, 2, 15, "分鐘"),
  int("console.loginCodeMaxAttempts", "每組登入碼可比對次數", 5, 3, 10, "次"),
  int("console.loginCodeMinIntervalSeconds", "兩次發碼的最短間隔", 60, 30, 600, "秒"),
  int("console.loginCodesPerHour", "近 60 分鐘最多發幾組碼", 5, 3, 20, "組"),
  int("console.sessionMaxHours", "登入絕對效期", 24, 1, 168, "小時"),
  int("console.sessionIdleMinutes", "登入閒置逾時（大於絕對效期時以絕對效期為準）", 120, 15, 720, "分鐘"),
  int("console.maxSessions", "同時登入數（超過刪最舊）", 5, 1, 20, "個"),
  int("retention.probeSampleDays", "探測樣本保留", 7, 1, 30, "天"),
  int("retention.probeDailyDays", "探測每日彙總保留", 90, 30, 730, "天"),
  int("retention.notifyOutboxDays", "推播佇列（已送、失敗）保留", 30, 7, 90, "天"),
  int("retention.consoleAuditDays", "控制台稽核保留", 365, 90, 1095, "天"),
];

export type SettingValue = number | boolean | RuleSet;

export function findSetting(key: string): SettingDef | undefined {
  return SETTINGS.find((s) => s.key === key);
}

export class SettingError extends Error {}

/** 驗證一個值；不合格丟 SettingError（不回預設值、不正規化）。 */
export function validateSetting(def: SettingDef, value: unknown): SettingValue {
  switch (def.type) {
    case "int":
      if (typeof value !== "number" || !Number.isInteger(value)) throw new SettingError(`${def.key}: 必須是整數`);
      if (value < def.min || value > def.max) throw new SettingError(`${def.key}: 範圍 ${def.min}–${def.max}`);
      return value;
    case "bool":
      if (typeof value !== "boolean") throw new SettingError(`${def.key}: 必須是是／否`);
      return value;
    case "rules": {
      if (typeof value !== "object" || value === null || Array.isArray(value)) throw new SettingError(`${def.key}: 必須是物件`);
      const known = Object.keys(def.default);
      const got = Object.keys(value);
      for (const k of got) if (!known.includes(k)) throw new SettingError(`${def.key}: 不認得的規則 ${k}`);
      for (const k of known) {
        if (typeof (value as Record<string, unknown>)[k] !== "boolean") throw new SettingError(`${def.key}.${k}: 必須是是／否`);
      }
      return { ...(value as RuleSet) };
    }
  }
}

export class Settings {
  constructor(private readonly overrides: ReadonlyMap<string, SettingValue>) {}

  int(key: string): number {
    const def = findSetting(key);
    if (def?.type !== "int") throw new SettingError(`不是整數設定：${key}`);
    return (this.overrides.get(key) as number | undefined) ?? def.default;
  }

  rules(key: string): RuleSet {
    const def = findSetting(key);
    if (def?.type !== "rules") throw new SettingError(`不是規則設定：${key}`);
    return (this.overrides.get(key) as RuleSet | undefined) ?? def.default;
  }

  override(key: string): SettingValue | undefined {
    return this.overrides.get(key);
  }
}

/**
 * 讀全部覆寫值。D1 讀取失敗照樣丟出（呼叫端回 503，不用出廠值硬跑，§13.2.6）；
 * 存的值不合格（例如範圍改過）也丟出，不靜默退回出廠值。不認得的鍵（舊版留下的）略過不用。
 */
export async function loadSettings(db: Db): Promise<Settings> {
  const rows = await db.all<{ key: string; value: string }>("SELECT key, value FROM setting");
  const map = new Map<string, SettingValue>();
  for (const r of rows) {
    const def = findSetting(r.key);
    if (!def) continue;
    let parsed: unknown;
    try {
      parsed = JSON.parse(r.value);
    } catch {
      throw new SettingError(`${r.key}: 存的值不是 JSON`);
    }
    map.set(r.key, validateSetting(def, parsed));
  }
  return new Settings(map);
}
