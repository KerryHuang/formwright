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
];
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
  });
});
