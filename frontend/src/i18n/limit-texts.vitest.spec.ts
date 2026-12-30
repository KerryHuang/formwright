import { describe, expect, it } from 'vitest';
import enUS from 'shared/i18n/en-US/ui.json';
import th from 'shared/i18n/th/ui.json';
import vi from 'shared/i18n/vi/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';

/** 票 #239：提示與錯誤文字裡的上限數字一律是參數，由呼叫端帶 GET /me limits 的值，不另寫一份。 */
const KEYS: [key: string, params: string[]][] = [
  ['dynamic.filter.listHint', ['max']],
  ['dynamic.filter.listHintNoMax', []],
  ['dynamic.filter.truncated', ['max']],
  ['dashboards.options.compareHint', ['max']],
  ['dashboards.options.compareHintNoMax', []],
  ['taskBoard.settings.rangeNInvalid', ['max']],
  ['taskRules.errors.nameTooLong', ['nameMax']],
  ['taskRules.errors.titleTooLong', ['titleMax']],
  ['taskRules.errors.descriptionTooLong', ['descriptionMax']],
  ['taskRules.errors.dueOffsetRange', ['offsetMax']],
  // #583
  ['taskRules.errors.taskCodeBad', ['codeMax']],
  ['organization.codeHint', ['max']],
  ['policies.items.approval.maxCommentLength.help', ['max']],
  ['policies.items.approval.maxManagerLevel.help', ['max']],
  ['policies.items.approval.maxAddSignUsers.help', ['max']],
  ['policies.items.approval.maxAddSignStages.help', ['max']],
  ['policies.items.locale.packMaxBytes.help', ['maxMb']],
  // #591
  ['policies.items.approval.overdueReminderHours.help', ['min', 'max']],
  ['policies.items.report.maxRangeDays.help', ['max']],
  ['policies.items.ops.backupHour.help', ['min', 'max']],
  ['policies.items.attachment.maxFileBytes.help', ['max', 'maxMb']],
  ['policies.items.import.maxFileBytes.help', ['max', 'maxMb']],
];
/** #591：代號提示的上限是參數；句子裡另有下限 2。 */
const WITH_MIN_TWO = ['periodLocks.codeHint'];
/** 說明裡另有不是上限的數字：HTTP 狀態碼 409。 */
const WITH_STATUS_CODE = ['policies.items.approval.maxApprovers.help'];
const textOf = (messages: unknown, key: string) => key.split('.').reduce<unknown>((o, k) => (o as Record<string, unknown> | undefined)?.[k], messages);

describe('#239 limit numbers in messages are parameters', () => {
  it.each(Object.entries({ 'zh-TW': zhTW, 'en-US': enUS, th, vi }))('%s', (_, messages) => {
    for (const [key, params] of KEYS) {
      const text = textOf(messages, key);
      expect(typeof text, key).toBe('string');
      expect([...new Set([...(text as string).matchAll(/\{(\w+)\}/g)].map((m) => m[1]!))], key).toEqual(params);
      // 剩下的字面數字只能是固定的下限 1
      expect((text as string).replace(/\{\w+\}/g, '').match(/\d+/g)?.filter((n) => n !== '1') ?? [], key).toEqual([]);
    }
    for (const key of WITH_MIN_TWO) {
      const text = textOf(messages, key) as string;
      expect(text, key).toContain('{max}');
      expect(text.match(/\d+/g), key).toEqual(['2']);
    }
    for (const key of WITH_STATUS_CODE) {
      const text = textOf(messages, key) as string;
      expect(text, key).toContain('{max}');
      expect(text.match(/\d+/g), key).toEqual(['409']);
    }
  });
});
