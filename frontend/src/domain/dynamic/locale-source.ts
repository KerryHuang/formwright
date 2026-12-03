import type { Locale } from './types';

/**
 * domain 需要的語系清單，由外層傳入（domain 不依賴 src/i18n）。src/i18n/locale-settings 載入時提供；
 * 這裡只存函式，每次呼叫都讀當下的值，政策更新後畫面照常重算。
 */
export interface LocaleSource {
  installedLocales(): Locale[];
  requiredTextLocales(): Locale[];
  /** 要求的語系之後的退回鏈。 */
  localeChain(locale: string): Locale[];
  nativeName(code: string): string;
}

// 沒提供時＝語系政策尚未載入：沒有已安裝語系、退回鏈只有平台基準語系、必填語系丟錯。
let source: LocaleSource = {
  installedLocales: () => [],
  requiredTextLocales: () => {
    throw new Error('locale setting not loaded: requiredText');
  },
  localeChain: () => ['zh-TW'],
  nativeName: (code) => code,
};

export function provideLocaleSource(s: LocaleSource): void {
  source = s;
}

export function localeSource(): LocaleSource {
  return source;
}
