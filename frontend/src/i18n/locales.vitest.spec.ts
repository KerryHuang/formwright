import { baseCompile } from '@intlify/message-compiler';
import { describe, expect, it } from 'vitest';
import enUS from 'shared/i18n/en-US/ui.json';
import th from 'shared/i18n/th/ui.json';
import vi from 'shared/i18n/vi/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import cases from '../../../shared/i18n-message-cases.json';
import { checkUiMessage } from './message-check';

function leaves(o: unknown, path = '', out: Record<string, string> = {}): Record<string, string> {
  if (typeof o === 'string') out[path] = o;
  else for (const [k, v] of Object.entries(o as object)) leaves(v, path ? `${path}.${k}` : k, out);
  return out;
}
const base = leaves(zhTW);
const en = leaves(enUS);
const translated = [['th', leaves(th)], ['vi', leaves(vi)]] as const;
const others = [['en-US', en], ...translated] as const;
const all = [['zh-TW', base], ...others] as const;
// {{欄位}}、{'{欄位編號}'} 是給使用者看的範本語法範例，各語言會連名稱一起翻，不算佔位符
const placeholders = (s: string) => (s.replace(/\{\{.*?\}\}|\{'.*?'\}/g, '').match(/\{\w+\}/g) ?? []).sort();

describe('四語系訊息檔', () => {
  it.each(others)('%s 的鍵與 zh-TW 完全相同（沒有缺、沒有多）', (_name, msgs) => {
    expect(Object.keys(msgs).sort()).toEqual(Object.keys(base).sort());
  });

  it.each(others)('%s 沒有空字串，佔位符與 en-US 一致', (_name, msgs) => {
    for (const [k, v] of Object.entries(msgs)) {
      expect(v.trim(), k).not.toBe('');
      expect(placeholders(v), k).toEqual(placeholders(en[k]));
    }
  });

  // th／vi 補完前有近 400 句直接放英文。縮寫、格式名、識別字、純佔位符本來就不翻，列在這裡；其他不得與 en-US 相同
  const UNTRANSLATED_OK = new Set([
    'dynamic.export.csv', 'dynamic.export.excel', 'designer.types.email', 'designer.types.url', 'designer.programCode',
    'groups.blockingItem', 'reports.designer.rangeN', 'common.listSeparator', 'policies.recipients.userLabel',
    'tasks.colon', 'tasks.none', 'approval.panel.targets', 'approval.graph.detailTitle', 'notifications.notify.empty', 'apps.delete.blocker.integrationHistory', // punctuation, placeholders only, same as English by design
    'ops.stage.tls', 'ops.titles.routeSuffix', 'ops.unit.count', 'audit.channel.mcp', 'audit.groups.mcp', // 協定名、純佔位符
    'apps.upgrade.masterVersion', 'apps.upgrade.masterName', // 引號加佔位符
    'apps.aiExcludedItem', // 純佔位符加分隔符號
    'localePacks.export.formatJson', 'localePacks.export.formatXlsx', // 格式名與副檔名
    'setup.database.postgres', // 產品名
    'periodLocks.member', 'periodLocks.historyRange', // 純佔位符加括號、箭頭
    'apps.detail.groupMap.fieldPath', 'apps.detail.groupMap.fieldSet', 'apps.detail.groupMap.fieldRelaxed', // 純佔位符加冒號、箭頭、括號
    'apps.detail.groupMap.refusedItem', 'apps.detail.groupMap.skippedItem',
    'dynamic.deletedRecords.skippedReason', // 純佔位符加引號、冒號
  ]);
  it.each(translated)('%s 的文案不得直接放英文（縮寫與格式名除外）', (_name, msgs) => {
    const same = Object.entries(msgs).filter(([k, v]) => v === en[k] && !UNTRANSLATED_OK.has(k)).map(([k]) => k);
    expect(same).toEqual([]);
  });

  // 正式版 vue-i18n 會編譯訊息：裸 @、| 等是語法字元，編譯失敗會讓整個元件渲染中斷（測試環境不會報錯）
  it.each(all)('%s 每句訊息都能被 vue-i18n 編譯', (_name, msgs) => {
    const bad: string[] = [];
    for (const [k, v] of Object.entries(msgs)) {
      baseCompile(v, { onError: (e) => bad.push(`${k}: ${e.message}`) });
    }
    expect(bad).toEqual([]);
  });
  // 語系包匯入用同一套規則擋句子：內建四語自己必須全部通過（佔位符名稱以該鍵四語聯集為準）
  const names = new Map(Object.keys(base).map((k) => [
    k, new Set(all.flatMap(([, msgs]) => placeholders(msgs[k] ?? '').map((p) => p.slice(1, -1)))),
  ]));
  it.each(all)('%s 每句都通過匯入用的語法檢查', (_name, msgs) => {
    const bad: string[] = [];
    for (const [k, v] of Object.entries(msgs)) {
      const r = checkUiMessage(v, names.get(k)!, cases.maxTextLength);
      if (r) bad.push(`${k}:${r}`);
    }
    expect(bad).toEqual([]);
  });
});

/** 票 #223：沒有引用而刪掉的鍵。舊語系包帶到它們時，匯入只列為「多鍵」略過（後端 LocalePackAnalyzerTests）。 */
const REMOVED = [
  'dynamic.recordNotFound', 'dynamic.filter.value', 'dynamic.columns.title', 'dynamic.view.title', 'dynamic.reference.pick',
  'designer.title', 'designer.add', 'designer.saved', 'designer.locales.zh-TW', 'designer.locales.en-US', 'designer.locales.th', 'designer.locales.vi',
  'reports.designer.mainModule', 'reports.builtIn.badge', 'checks.on', 'checks.summary', 'checks.incomplete',
  'events.on', 'events.effectsColumn', 'events.maxEffects', 'events.eachNone', 'tasks.createdTime', 'tasks.overdue',
];

describe('#223 沒有引用的鍵已刪除', () => {
  it.each(all)('%s', (_, msgs) => {
    expect(REMOVED.filter((k) => k in msgs)).toEqual([]);
  });
});
