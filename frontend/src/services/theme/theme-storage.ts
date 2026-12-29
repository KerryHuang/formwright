import { isHexColor } from 'src/domain/theme/brand-color';
import { FACTORY_THEME, parseMode, parseStyle } from 'src/domain/theme/theme-model';
import type { ThemeBrand, ThemeChoice, ThemeDefaults } from 'src/domain/theme/theme-model';

/** 只放視覺偏好；所有函式內部 try/catch（無痕模式、被封鎖時 localStorage 會丟例外）。 */
export const THEME_CACHE_KEY = 'formwright.theme.cache';
export const THEME_DEMO_KEY = 'formwright.theme.demo';

function readJson(key: string): Record<string, unknown> | null {
  try {
    const raw = localStorage.getItem(key);
    if (raw === null) return null;
    const v: unknown = JSON.parse(raw);
    return v !== null && typeof v === 'object' ? (v as Record<string, unknown>) : null;
  } catch {
    return null;
  }
}

function write(key: string, value: unknown) {
  try {
    localStorage.setItem(key, JSON.stringify(value));
  } catch {
    /* 不可用時照常運作，只是不記住 */
  }
}

/** 逐欄 parse，未知值用出廠值；無快取或 JSON 損毀回 null。 */
export function readThemeCache(): ThemeDefaults | null {
  const v = readJson(THEME_CACHE_KEY);
  if (!v) return null;
  const brand = parseBrand(v.brand);
  return {
    mode: parseMode(v.mode) ?? FACTORY_THEME.mode, style: parseStyle(v.style) ?? FACTORY_THEME.style,
    ...(brand ? { brand, ...(typeof v.siteName === 'string' ? { siteName: v.siteName } : {}) } : {}),
  };
}

function parseBrand(v: unknown): ThemeBrand | null {
  if (v === null || typeof v !== 'object') return null;
  const b = v as Record<string, unknown>;
  return {
    hasLogoLight: b.hasLogoLight === true, hasLogoDark: b.hasLogoDark === true, version: typeof b.version === 'string' ? b.version : '',
    ...(isHexColor(b.primaryColor) ? { primaryColor: b.primaryColor } : {}),
  };
}

/** mode 存未解析的值（可能是 system）。Logo 與主色一起記，重新整理時不會先閃一下表匠標誌；公司名稱只在有 Logo 時才記（登入頁本來就會顯示）。 */
export function writeThemeCache(t: ThemeDefaults): void {
  write(THEME_CACHE_KEY, {
    mode: t.mode, style: t.style,
    ...(t.brand ? { brand: t.brand, ...(t.brand.hasLogoLight && t.siteName ? { siteName: t.siteName } : {}) } : {}),
  });
}

export function readDemoChoice(): ThemeChoice {
  const v = readJson(THEME_DEMO_KEY);
  return { mode: parseMode(v?.mode), style: parseStyle(v?.style) };
}

export function writeDemoChoice(c: ThemeChoice): void {
  write(THEME_DEMO_KEY, { mode: c.mode, style: c.style });
}
