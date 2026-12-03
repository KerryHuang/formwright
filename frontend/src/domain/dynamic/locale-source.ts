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

let source: LocaleSource | null = null;

export function provideLocaleSource(s: LocaleSource): void {
  source = s;
}

/** 沒提供就丟錯，不用空清單靜默顯示空白。 */
export function localeSource(): LocaleSource {
  if (!source) throw new Error('locale source not provided');
  return source;
}
