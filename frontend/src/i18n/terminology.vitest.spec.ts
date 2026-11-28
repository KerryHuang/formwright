import { describe, expect, it } from 'vitest';
import enUS from 'shared/i18n/en-US/ui.json';
import th from 'shared/i18n/th/ui.json';
import vi_ from 'shared/i18n/vi/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { MODULE_ICONS } from 'src/presentation/dynamic/designer/IconSelect.vue';

/** 設計器白話化（ux1 #140）換掉的舊詞：畫面文字不得再出現。 */
const OLD_TERMS = ['狀態機', '出廠值', '跨記錄', '分錄', '連動事件'];
/** 可以保留舊詞的鍵（鍵名 → 理由）。目前沒有例外。 */
const ALLOWED: Record<string, string> = {};
/** 模組編輯頁的分頁名（ModuleEditorPage 的 q-tab name）。 */
export const TAB_NAMES = [
  'fields', 'rules', 'taskRules', 'policies', 'workflow', 'approvalFlows', 'events', 'checks', 'ledger', 'print', 'permissions', 'preview',
] as const;

function flatten(node: unknown, prefix = '', out: Record<string, string> = {}): Record<string, string> {
  for (const [k, v] of Object.entries(node as Record<string, unknown>)) {
    if (typeof v === 'string') out[prefix + k] = v;
    else flatten(v, `${prefix}${k}.`, out);
  }
  return out;
}
const zh = flatten(zhTW);
const locales = { 'zh-TW': zh, 'en-US': flatten(enUS), th: flatten(th), vi: flatten(vi_) };

describe('術語白話化（ux1 #140）', () => {
  it('繁中介面文字不含舊術語', () => {
    const hits = Object.entries(zh)
      .filter(([k, v]) => !(k in ALLOWED) && OLD_TERMS.some((term) => v.includes(term)))
      .map(([k, v]) => `${k}: ${v}`);
    expect(hits).toEqual([]);
  });

  it('政策相關字串不說「覆寫」「出廠」', () => {
    const hits = Object.entries(zh).filter(([k, v]) => k.startsWith('policies.') && /覆寫|出廠/.test(v)).map(([k]) => k);
    expect(hits).toEqual([]);
  });

  it('分頁名與政策頁用詞照對照表（繁中、英文）', () => {
    const pick = (l: 'zh-TW' | 'en-US') => ['docflow.workflow.tab', 'events.tab', 'checks.tab', 'ledger.tab', 'policies.factory'].map((k) => locales[l][k]);
    expect(pick('zh-TW')).toEqual(['狀態流程', '自動動作', '存檔檢查', '流水帳', '預設值']);
    expect(pick('en-US')).toEqual(['State flow', 'Automations', 'Save checks', 'Log', 'Default']);
    expect(zh['policies.moduleOverridable']).toBe('各模組可另設');
    expect(zh['policies.reset']).toBe('恢復預設值');
    expect(zh['reports.rowMeaning']).toBe('每一列是：{text}');
  });

  it.each(Object.keys(locales))('%s：每個分頁都有用途說明、每個圖示都有白話名稱', (code) => {
    const messages = locales[code as keyof typeof locales];
    const missing = [
      ...TAB_NAMES.map((n) => `designer.tabPurpose.${n}`),
      ...MODULE_ICONS.map((n) => `designer.icons.${n}`),
    ].filter((k) => !messages[k]?.trim());
    expect(missing).toEqual([]);
  });
});
