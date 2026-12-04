import { Quasar } from 'quasar';
import { localeInfo, type LocaleInfo } from './locale-settings';

/** 語系代碼（字串；合不合法由「在不在 API 給的清單」判斷，語系包 i4a 計畫判斷 14）。 */
export type LocaleCode = string;

/**
 * 內建四語（隨程式出貨、一定已安裝），只給伺服器連不上時的退路與測試用；平時的語系清單一律從 API 取（locale-settings）。
 * 單一來源是 shared/i18n/<code>/locale.json（各語系一個檔，依 order 排序），後端 BuiltinLocales 以 fixture 測試對齊。
 */
type BuiltinLocaleFile = { code: string; nativeName: string; quasarLang: string; order: number };
const builtinLocaleFiles = import.meta.glob<BuiltinLocaleFile>('shared/i18n/*/locale.json', { eager: true, import: 'default' });
export const BUILTIN_LOCALES: LocaleInfo[] = Object.values(builtinLocaleFiles)
  .sort((a, b) => a.order - b.order)
  .map(({ code, nativeName, quasarLang }) => ({ code, nativeName, quasarLang, fallbackCode: null, uiHash: '' }));

/** 伺服器連不上（取不到 auth/options）時語言選單列的語系（i4b 待決 Q1：維持內建四語）；改成只列繁中時只改這一行。 */
export const OFFLINE_LOCALES: LocaleInfo[] = BUILTIN_LOCALES;

/** 伺服器連不上、還沒取得預設語系時的翻譯包退回（不是語系政策的預設）。 */
export const FALLBACK_LOCALE: LocaleCode = 'zh-TW';
export const LOCALE_KEY = 'formwright.locale';

/** 啟動與多語產生點等介面文字的上限（毫秒）；技術限制，列在語系包設計 §14。 */
export const STARTUP_BUDGET_MS = 3000;

// 例外（票 #234）：登入前讀瀏覽器記過的語系時就要用，等不到 GET /me limits；值同後端 LocaleCode.MaxLength
const MAX_CODE_LENGTH = 35;

/** 這個瀏覽器記過的語系；讀不到、只有空白、過長、localStorage 不可用（無痕、被封鎖）回 null。是否啟用由 auth guard 判斷。 */
export function readLocale(): LocaleCode | null {
  try {
    const v = localStorage.getItem(LOCALE_KEY)?.trim();
    return v && v.length <= MAX_CODE_LENGTH ? v : null;
  } catch {
    return null;
  }
}

type QuasarPack = { default: Parameters<typeof Quasar.lang.set>[0] };
/** Quasar 全部語言包，各自 lazy chunk（語系包設計 §8.5）。匯出只為了測試能替換載入函式。 */
export const quasarPacks = import.meta.glob('../../node_modules/quasar/lang/*.js') as Record<string, () => Promise<QuasarPack>>;
const packPath = (lang: string) => `../../node_modules/quasar/lang/${lang}.js`;
/** 語系沒有 Quasar 語言包、或載入失敗時改用的包（Quasar 的語言包代碼，不是平台語系清單）。 */
const QUASAR_FALLBACK = 'en-US';
let loadSeq = 0;

/**
 * 設定 <html lang>（一律是使用者目前的語系代碼）與 Quasar 內建文字（日期選擇器、表格分頁等）的語言包：取語系資訊的 quasarLang，沒有資訊時用代碼本身；
 * 找不到檔或載入失敗改載 en-US。快速連切時只有最後一次呼叫的結果會套用。
 */
export function applyDocumentLocale(code: LocaleCode) {
  document.documentElement.lang = code;
  const seq = ++loadSeq;
  const info = localeInfo(code);
  const lang = info ? info.quasarLang : code;
  const fallback = quasarPacks[packPath(QUASAR_FALLBACK)];
  const load = (lang && quasarPacks[packPath(lang)]) || fallback;
  // Quasar 的 lang.set 會把 <html lang> 寫成語言包的 isoName（退回 en-US 時就變 en-US），所以載完要寫回使用者的語系（#73）
  const apply = (m: QuasarPack) => {
    if (seq !== loadSeq) return;
    Quasar.lang.set(m.default);
    document.documentElement.lang = code;
  };
  void load?.().then(apply)
    .catch(() => fallback?.().then(apply))
    .catch(() => { /* 退路也載不到：維持原本的內建文字 */ });
}

/** 切換語系：更新 vue-i18n 的 locale ref、文件語言、Quasar 語言包，並記在這個瀏覽器。 */
export function applyLocale(code: LocaleCode, locale: { value: string }, persist = true) {
  locale.value = code;
  applyDocumentLocale(code);
  if (!persist) return;
  try {
    localStorage.setItem(LOCALE_KEY, code);
  } catch {
    /* 不可用時照常切換，只是不記住 */
  }
}
