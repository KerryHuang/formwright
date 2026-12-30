import type { LocaleInfo } from 'src/i18n/locale-settings';
import { formatBytes } from '../format-bytes';
import { localeSource } from './locale-source';

export type PolicyKind = 'integer' | 'boolean' | 'choice' | 'roleSet' | 'codeList' | 'recipients' | 'utcOffset' | 'codeSet' | 'hostList';
export type PolicyValue = number | boolean | string | string[];

export interface PolicyMeta {
  code: string;
  category: string;
  kind: PolicyKind;
  unit?: string;
  min?: number;
  max?: number;
  options?: string[];
  /** 收件人政策另外允許的動態項目（例：`ruleEditor`＝該規則的最後修改者；維運設計 §17.2.5）。 */
  dynamicRecipients?: string[];
  /** 收件人政策只收群組（`group:<id>`，例：auth.twoFactorGroups）。 */
  groupsOnly?: boolean;
  /** 多選代碼（codeSet）寫死的地板項目：一定勾選、不能取消（例：mcp.highRiskTools，MCP 設計 §6.4）。 */
  required?: string[];
}

/** 動態收件人項目的四語標籤鍵（`policies.recipients.dynamic.<項目>`）。 */
export const dynamicRecipientKey = (item: string) => `policies.recipients.dynamic.${item}`;

/** 全系統政策；伺服器省略 null 屬性，所以 `value` 缺席＝沒設（用出廠值）。 */
export interface SystemPolicy extends PolicyMeta {
  scope: 'system' | 'module';
  factory: PolicyValue;
  value?: PolicyValue;
  effective: PolicyValue;
}

/** 模組視角；`override` 缺席＝沿用全系統。 */
export interface ModulePolicy extends PolicyMeta {
  systemValue: PolicyValue;
  override?: PolicyValue;
  effective: PolicyValue;
}

export interface EffectivePolicies {
  moduleKey?: string;
  values: Record<string, PolicyValue>;
  /** 全部已安裝語系（含沒啟用的）的自稱、Quasar 語言包與上層語系 */
  locales: LocaleInfo[];
}

type Translate = (key: string, params?: Record<string, unknown>) => string;

export function samePolicyValue(a?: PolicyValue, b?: PolicyValue): boolean {
  if (Array.isArray(a) && Array.isArray(b)) return a.length === b.length && a.every((x, i) => x === b[i]);
  return a === b;
}

/** 收件人項目（admins、group:<id>、user:<userId>）→ 顯示名稱；對不到的項目由呼叫端以 missing 顯示。 */
export type RecipientNames = ReadonlyMap<string, string>;

/**
 * 語系類政策（locale.default、enabled、requiredText）：選項全是已安裝語系的代碼，顯示各語言自稱、不進翻譯（p3 判斷 24、i4a 判斷 19）。
 * calendar.weekStart 同分類但不是語系。
 */
export const isLocalePolicy = (meta: PolicyMeta): boolean =>
  meta.category === 'locale' && (meta.kind === 'choice' || meta.kind === 'roleSet')
  && !!meta.options?.length && meta.options.every((o) => localeSource().installedLocales().includes(o));

/** 選項顯示文字：語系類用 API 給的自稱（找不到回代碼），其餘取 policies.choices。 */
export const choiceLabel = (meta: PolicyMeta, o: string, t: Translate): string =>
  isLocalePolicy(meta) ? localeSource().nativeName(o) : t(`policies.choices.${o}`);

export function policyValueText(meta: PolicyMeta, v: PolicyValue, t: Translate, locale: string, names?: RecipientNames | undefined): string {
  // 清單分隔符取自呼叫端語系的 common.listSeparator
  const joinList = (items: string[]) => items.join(t('common.listSeparator'));
  switch (meta.kind) {
    case 'boolean': return t(v ? 'policies.on' : 'policies.off');
    case 'choice': return choiceLabel(meta, String(v), t);
    // 固定 UTC 偏移不翻譯（計畫判斷 2）
    case 'utcOffset': return `UTC${String(v)}`;
    case 'roleSet': {
      const list = v as string[];
      return list.length ? joinList(list.map((o) => choiceLabel(meta, o, t))) : t('policies.none');
    }
    case 'codeList': return joinList(v as string[]);
    // 主機名稱清單（mcp4 設計 §8.1）照原文顯示；空清單顯示「（無）」
    case 'hostList': return (v as string[]).length ? joinList(v as string[]) : t('policies.none');
    // 多選代碼的選項是協定代碼（MCP 工具名稱），照原文顯示、不翻譯
    case 'codeSet': return (v as string[]).length ? joinList(v as string[]) : t('policies.none');
    // 名稱還沒載入（names 為 undefined）時顯示原始項目，不誤報找不到；空清單（例：強制雙因素的群組）顯示「（無）」
    case 'recipients': return (v as string[]).length === 0 ? t('policies.none')
      : joinList((v as string[]).map((i) => (meta.dynamicRecipients?.includes(i) ? t(dynamicRecipientKey(i))
        : names ? names.get(i) ?? t('policies.recipients.missing') : i)));
    default:
      if (meta.unit === 'bytes') return `${v} (${t('policies.bytesHint', { size: formatBytes(Number(v), locale) })})`;
      // 一天中的整點（備份時段）：2 → 「2（02:00 開始）」
      if (meta.unit === 'hourOfDay') return `${v} (${t('policies.hourOfDayHint', { time: `${String(Number(v)).padStart(2, '0')}:00` })})`;
      return String(v);
  }
}

export function policyRangeText(meta: PolicyMeta, t: Translate): string | null {
  if (meta.kind === 'integer') return t('policies.rangeInt', { min: meta.min, max: meta.max });
  if (meta.kind === 'codeList' || meta.kind === 'hostList') return t('policies.rangeList', { min: meta.min, max: meta.max });
  if (meta.kind === 'recipients') return t('policies.rangeItems', { min: meta.min, max: meta.max });
  return null;
}

/** 說明文字：裡面的技術下限、上限用 `{min}`、`{max}`（位元組換算成 MB 的用 `{maxMb}`），數字取自政策定義，不寫在文案裡（#583、#591）。 */
export const policyHelpText = (meta: PolicyMeta, t: Translate): string =>
  t(`policies.items.${meta.code}.help`, { min: meta.min, max: meta.max, maxMb: meta.max === undefined ? undefined : meta.max / 1048576 });

export function groupByCategory<T extends PolicyMeta>(items: T[]): { category: string; items: T[] }[] {
  const groups: { category: string; items: T[] }[] = [];
  for (const it of items) {
    const g = groups.find((x) => x.category === it.category);
    if (g) g.items.push(it); else groups.push({ category: it.category, items: [it] });
  }
  return groups;
}
