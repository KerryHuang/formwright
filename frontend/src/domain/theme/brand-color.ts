import type { ResolvedMode, ThemeStyle } from './theme-model';

/** 一種風格×模式的底色；darkBg 是該風格深色模式的底色，當主色按鈕上的深色字。 */
export interface BrandSurfaces { panel: string; bg: string; darkBg: string }
/** adjusted：原色過不了對比時往哪邊調；按鈕色與文字色方向不同是 both；null＝兩者都照原色。 */
export interface BrandTokens { primary: string; onPrimary: string; primaryText: string; adjusted: 'lighter' | 'darker' | 'both' | null }

const WHITE = '#ffffff';
/** WCAG AA：文字 4.5、元件 3。 */
const TEXT_CONTRAST = 4.5;
const UI_CONTRAST = 3;
/** 每次調整的明度（OKLCH 的 L，0～1）。 */
const STEP = 0.005;

export const isHexColor = (v: unknown): v is string => typeof v === 'string' && /^#[0-9a-f]{6}$/i.test(v);

type Rgb = [number, number, number];

const channels = (hex: string): Rgb => {
  const n = parseInt(hex.slice(1), 16);
  return [(n >> 16) & 255, (n >> 8) & 255, n & 255];
};
const toLinear = (v: number) => {
  const c = v / 255;
  return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
};
const toGamma = (c: number) => (c <= 0.0031308 ? c * 12.92 : 1.055 * c ** (1 / 2.4) - 0.055);

export function contrastRatio(a: string, b: string): number {
  const lum = (hex: string) => {
    const [r, g, bl] = channels(hex).map(toLinear);
    return 0.2126 * r + 0.7152 * g + 0.0722 * bl;
  };
  const [hi, lo] = [lum(a), lum(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

/** 這個底色上放白字比黑字清楚。 */
export const isDarkSurface = (bg: string): boolean => contrastRatio(WHITE, bg) >= contrastRatio('#000000', bg);

/** 瀏覽器的選色器一定要有值；還沒選主色時用的起點，不代表已設定。 */
export const COLOR_PICKER_START = '#808080';

interface Oklab { l: number; a: number; b: number }

function toOklab(hex: string): Oklab {
  const [r, g, b] = channels(hex).map(toLinear);
  const l = Math.cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
  const m = Math.cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
  const s = Math.cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
  return {
    l: 0.2104542553 * l + 0.793617785 * m - 0.0040720468 * s,
    a: 1.9779984951 * l - 2.428592205 * m + 0.4505937099 * s,
    b: 0.0259040371 * l + 0.7827717662 * m - 0.808675766 * s,
  };
}

function toLinearRgb({ l, a, b }: Oklab): Rgb {
  const x = (l + 0.3963377774 * a + 0.2158037573 * b) ** 3;
  const y = (l - 0.1055613458 * a - 0.0638541728 * b) ** 3;
  const z = (l - 0.0894841775 * a - 1.291485548 * b) ** 3;
  return [
    4.0767416621 * x - 3.3077115913 * y + 0.2309699292 * z,
    -1.2684380046 * x + 2.6097574011 * y - 0.3413193965 * z,
    -0.0041960863 * x - 0.7034186147 * y + 1.707614701 * z,
  ];
}

const inGamut = (rgb: Rgb) => rgb.every((c) => c >= -1e-4 && c <= 1 + 1e-4);

/** 同色相換明度；超出 sRGB 時只降彩度，色相不變。 */
function atLightness(base: Oklab, l: number): string {
  const at = (scale: number) => toLinearRgb({ l, a: base.a * scale, b: base.b * scale });
  let scale = 1;
  if (!inGamut(at(1))) {
    let [lo, hi] = [0, 1];
    for (let i = 0; i < 20; i++) {
      const mid = (lo + hi) / 2;
      if (inGamut(at(mid))) lo = mid;
      else hi = mid;
    }
    scale = lo;
  }
  const byte = (c: number) => Math.round(toGamma(Math.min(1, Math.max(0, c))) * 255).toString(16).padStart(2, '0');
  return `#${at(scale).map(byte).join('')}`;
}

/** 原色過門檻就原樣；否則往兩邊找離原色明度最近、過門檻的那一個。判斷用四捨五入後的色碼，所以輸出的值一定過。 */
function nearest(hex: string, ok: (candidate: string) => boolean): { hex: string; adjusted: 'lighter' | 'darker' | null } {
  if (ok(hex)) return { hex, adjusted: null };
  const base = toOklab(hex);
  for (let d = STEP; d <= 1 + STEP; d += STEP) {
    for (const [l, adjusted] of [[base.l - d, 'darker'], [base.l + d, 'lighter']] as const) {
      const candidate = atLightness(base, Math.min(1, Math.max(0, l)));
      if (ok(candidate)) return { hex: candidate, adjusted };
    }
  }
  throw new Error(`沒有過得了對比的明度：${hex}`);
}

/** 公司主色在一種風格×模式下的三個 token（階段 5 設計 §11.3）：保留色相，只調明度直到過 WCAG AA。 */
export function deriveBrandTokens(color: string, { panel, bg, darkBg }: BrandSurfaces): BrandTokens {
  const source = color.toLowerCase();
  const onColor = (c: string) => (contrastRatio(WHITE, c) >= contrastRatio(darkBg, c) ? WHITE : darkBg);
  const primary = nearest(source, (c) => contrastRatio(c, panel) >= UI_CONTRAST && contrastRatio(onColor(c), c) >= TEXT_CONTRAST);
  const text = nearest(source, (c) => contrastRatio(c, panel) >= TEXT_CONTRAST && contrastRatio(c, bg) >= TEXT_CONTRAST);
  const adjusted = primary.adjusted && text.adjusted && primary.adjusted !== text.adjusted ? 'both' : primary.adjusted ?? text.adjusted;
  return { primary: primary.hex, onPrimary: onColor(primary.hex), primaryText: text.hex, adjusted };
}

export interface BrandCombination extends BrandTokens { style: ThemeStyle; mode: ResolvedMode }

/**
 * 每種風格×模式各一條規則，外觀樣本（自帶 data-style／data-mode 的元素）也吃得到。
 * 多疊一個 [data-mode] 讓權重高過風格檔；連結色只在螢幕上換，列印仍由 print.css 改成黑字。
 */
export function brandCss(combinations: readonly BrandCombination[]): string {
  const rules = combinations.map((c) => {
    const selector = `[data-style='${c.style}'][data-mode='${c.mode}'][data-mode]`;
    return `${selector}{--t-primary:${c.primary};--t-on-primary:${c.onPrimary};--t-primary-text:${c.primaryText}}`
      + `@media screen{${selector}{--t-link:${c.primaryText}}}`;
  });
  return rules.join('\n');
}
