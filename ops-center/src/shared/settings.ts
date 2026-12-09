// 廠商設定的單一來源（設計 §16.3）：出廠值與範圍只寫在這裡，D1 `setting` 表只存覆寫值，控制台從 API 讀。
// 各子段只登記自己用得到的項目：o3a 探測、推播、控制台；o3b anon.* 與匿名的保留天數、規則鍵 anon；
// o3c push.*、notify.renotifyHours、notify.regressionRaise、雲端事件與推送中斷的規則鍵、retention.incidentDays。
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

/**
 * 雲端事件的推播規則鍵（§6.5、O3-U9）：類別 × 最低嚴重度。`cloudDefectWarning` 開著＝產品缺陷警告以上都推，
 * `cloudDefectCritical` 開著＝嚴重才推（兩個都關就不推）；安全類不看嚴重度、每次都推；客戶設定類出廠不推。
 * 會推的轉換：新開、回歸、升級（§5.4）；結案只對推過的事件回覆原推播。
 */
const CLOUD_RULE_LABELS = {
  cloudDefectWarning: "雲端事件：產品缺陷（警告以上）",
  cloudDefectCritical: "雲端事件：產品缺陷（嚴重）",
  cloudInfraWarning: "雲端事件：基礎設施（警告以上）",
  cloudInfraCritical: "雲端事件：基礎設施（嚴重）",
  cloudSecurity: "雲端事件：安全（每次都推）",
  cloudConfig: "雲端事件：客戶設定",
} as const;

export const SETTINGS: readonly SettingDef[] = [
  int("probe.defaultIntervalMinutes", "目標沒填間隔時的探測間隔", 1, 1, 60, "分鐘"),
  int("probe.timeoutMs", "單次探測逾時", 10000, 2000, 30000, "毫秒"),
  int("probe.retrySeconds", "失敗後同一輪重試的等待", 20, 5, 40, "秒"),
  int("notify.telegramMaxPerHour", "Telegram 每小時上限", 30, 5, 120, "則"),
  int("notify.emailMaxPerHour", "Email 每小時上限", 10, 1, 50, "封"),
  {
    key: "notify.telegramRules", label: "Telegram 推哪些", type: "rules",
    default: {
      probe: true, heartbeat: true, anon: true, pushStale: true,
      cloudDefectWarning: true, cloudDefectCritical: true, cloudInfraWarning: true, cloudInfraCritical: true, cloudSecurity: true, cloudConfig: false,
    },
    ruleLabels: {
      probe: "探測掛掉、恢復", heartbeat: "每日心跳（靜音）", anon: "匿名回報：新指紋、擴散（靜音）",
      pushStale: "雲端推送中斷、恢復", ...CLOUD_RULE_LABELS,
    },
  },
  {
    key: "notify.emailRules", label: "Email 寄哪些", type: "rules",
    default: {
      probe: true, pushStale: false,
      cloudDefectWarning: false, cloudDefectCritical: true, cloudInfraWarning: false, cloudInfraCritical: true, cloudSecurity: true, cloudConfig: false,
    },
    ruleLabels: { probe: "探測掛掉、恢復", pushStale: "雲端推送中斷、恢復", ...CLOUD_RULE_LABELS },
  },
  int("notify.renotifyHours", "嚴重事件沒確認時重推間隔", 24, 1, 168, "小時"),
  { key: "notify.regressionRaise", label: "雲端事件回歸時提高一級嚴重度", type: "bool", default: true },
  int("push.staleMinutes", "多久沒收到推送算中斷（實際門檻不小於心跳合併間隔＋1 分鐘）", 10, 3, 120, "分鐘"),
  int("push.heartbeatWriteMinutes", "推送心跳合併寫入間隔", 10, 5, 60, "分鐘"),
  int("push.keyRetireDays", "輪替時舊金鑰保留天數", 7, 1, 30, "天"),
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
  int("anon.maxReportsPerInstallPerDay", "匿名回報：每個安裝每日最多接受幾份", 24, 4, 200, "份"),
  int("anon.maxReportsPerDay", "匿名回報：全帳號每日最多接受幾份", 2000, 100, 20000, "份"),
  int("anon.spreadThreshold", "匿名回報：受影響安裝數達幾套推「擴散」", 3, 2, 100, "套"),
  int("retention.anonDays", "匿名指紋與安裝保留（最後出現起算）", 90, 30, 365, "天"),
  int("retention.incidentDays", "雲端事件（已結案）與歷程保留", 90, 30, 365, "天"),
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

  bool(key: string): boolean {
    const def = findSetting(key);
    if (def?.type !== "bool") throw new SettingError(`不是是非設定：${key}`);
    return (this.overrides.get(key) as boolean | undefined) ?? def.default;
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
 * 推播規則是例外的一點：後來的子段加了規則鍵（例如 o3b 的 anon），之前存的覆寫值沒有這個鍵，
 * 缺的鍵以出廠值補上再驗（多出的不認得的鍵仍拒收）；控制台 PUT 仍要求整組鍵都給。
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
    if (def.type === "rules" && typeof parsed === "object" && parsed !== null && !Array.isArray(parsed)) {
      parsed = { ...def.default, ...(parsed as RuleSet) };
    }
    map.set(r.key, validateSetting(def, parsed));
  }
  return new Settings(map);
}
