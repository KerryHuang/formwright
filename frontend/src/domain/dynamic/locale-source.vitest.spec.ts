import { beforeEach, describe, expect, it, vi } from 'vitest';

// vitest.setup 會載入 locale-settings 完成註冊；清掉模組快取，拿到沒註冊過的全新 domain 實例。
beforeEach(() => vi.resetModules());

describe('沒提供語系來源時（只 import domain）＝語系政策尚未載入', () => {
  it('resolveI18n 回繁中；沒有值回空字串', async () => {
    const { resolveI18n } = await import('./i18n-text');
    expect(resolveI18n({ 'zh-TW': '名稱' }, 'zh-TW')).toBe('名稱');
    expect(resolveI18n({ 'zh-TW': '名稱' }, 'th')).toBe('名稱');
    expect(resolveI18n({ 'en-US': 'Name' }, 'th')).toBe('');
    expect(resolveI18n(undefined, 'zh-TW')).toBe('');
  });

  it('missingRequired 照舊丟「必填語系未載入」', async () => {
    const { missingRequired } = await import('./i18n-text');
    expect(() => missingRequired({ 'zh-TW': '名稱' })).toThrow('locale setting not loaded: requiredText');
  });

  it('groupMenu、appNameHints 可用', async () => {
    const { appNameHints, groupMenu } = await import('./menu-nav');
    const item = { key: 'a', name: { 'zh-TW': '客戶' }, section: { 'en-US': 'Sales' } } as never;
    expect(groupMenu([item], 'zh-TW')).toHaveLength(1);
    expect(appNameHints([item], 'zh-TW').size).toBe(0);
  });

  it('policy-types 把語系代碼當一般選項', async () => {
    const { choiceLabel, isLocalePolicy } = await import('./policy-types');
    const meta = { code: 'locale.default', category: 'locale', kind: 'choice' as const, options: ['en-US'] };
    expect(isLocalePolicy(meta)).toBe(false);
    expect(choiceLabel(meta, 'en-US', (k) => k)).toBe('policies.choices.en-US');
  });
});
