import factory from 'shared/theme/factory-theme.json';

export const THEME_MODES = ['light', 'dark', 'system'] as const;
export const THEME_STYLES = ['workbench', 'airy', 'enterprise', 'industrial', 'glass', 'bento', 'command', 'signature'] as const;
export type ThemeMode = (typeof THEME_MODES)[number];
export type ThemeStyle = (typeof THEME_STYLES)[number];
export type ResolvedMode = 'light' | 'dark';

/** 個人設定；null 代表跟隨全站預設。 */
export interface ThemeChoice { mode: ThemeMode | null; style: ThemeStyle | null }
/** 客戶的 Logo 與主色（階段 5 設計 §11）；都沒設時後端整個省略。version 隨 Logo 改變。 */
export interface ThemeBrand { hasLogoLight: boolean; hasLogoDark: boolean; primaryColor?: string | null; version: string }
/** siteName：公司名稱（登入頁、頁首、寄信、列印）；GET /theme 沒設時省略。 */
export interface ThemeDefaults { mode: ThemeMode; style: ThemeStyle; siteName?: string | null; brand?: ThemeBrand | null }
/** PUT /system/theme：省略＝不變；siteName、primaryColor 的 ""＝清除。 */
export interface SiteThemeInput { mode?: ThemeMode; style?: ThemeStyle; siteName?: string; primaryColor?: string }
export interface MeTheme extends ThemeChoice {
  effectiveMode: ThemeMode; effectiveStyle: ThemeStyle;
  defaultMode: ThemeMode; defaultStyle: ThemeStyle; canSave: boolean;
  siteName?: string | null; brand?: ThemeBrand | null;
}

/** 出廠預設的唯一來源是 shared/theme/factory-theme.json（後端內嵌同一份）；值不在允許清單就拋錯。 */
export const FACTORY_THEME: ThemeDefaults = readFactoryTheme(factory);

function readFactoryTheme(raw: { mode: string; style: string }): ThemeDefaults {
  const mode = parseMode(raw.mode);
  const style = parseStyle(raw.style);
  if (!mode || !style) throw new Error(`factory-theme.json 的值不在允許清單：${JSON.stringify(raw)}`);
  return { mode, style };
}

/** q-drawer 的 width 只收數字，所以放這裡。 */
export const SIDEBAR_WIDTH: Record<ThemeStyle, number> = { workbench: 172, airy: 188, enterprise: 208, industrial: 186, glass: 196, bento: 200, command: 156, signature: 196 };

export function parseMode(v: unknown): ThemeMode | null {
  return THEME_MODES.find((m) => m === v) ?? null;
}

export function parseStyle(v: unknown): ThemeStyle | null {
  return THEME_STYLES.find((s) => s === v) ?? null;
}

/** 逐欄解析：個人 > 預設。 */
export function resolveTheme(choice: ThemeChoice, defaults: ThemeDefaults): ThemeDefaults {
  return { mode: choice.mode ?? defaults.mode, style: choice.style ?? defaults.style };
}
