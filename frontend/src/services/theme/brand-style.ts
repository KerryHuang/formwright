import { brandCss, deriveBrandTokens, isDarkSurface, isHexColor } from 'src/domain/theme/brand-color';
import type { BrandCombination, BrandSurfaces } from 'src/domain/theme/brand-color';
import { THEME_STYLES } from 'src/domain/theme/theme-model';
import type { ResolvedMode, ThemeStyle } from 'src/domain/theme/theme-model';

const STYLE_ID = 'brand-theme';
const MODES: readonly ResolvedMode[] = ['light', 'dark'];

/** 讀風格檔的 token：放一個自帶 data-style／data-mode 的元素量，不必切換整頁外觀。讀不到（樣式還沒載入）回 null。 */
function readTokens(style: ThemeStyle, mode: ResolvedMode): { panel: string; bg: string } | null {
  const probe = document.createElement('div');
  probe.hidden = true;
  probe.setAttribute('data-style', style);
  probe.setAttribute('data-mode', mode);
  document.documentElement.appendChild(probe);
  const css = getComputedStyle(probe);
  const panel = css.getPropertyValue('--t-panel').trim();
  const bg = css.getPropertyValue('--t-bg').trim();
  probe.remove();
  return isHexColor(panel) && isHexColor(bg) ? { panel, bg } : null;
}

/** 主色在 8 種風格×淺深兩模式的推導結果；外觀頁的預覽與整站套用共用。 */
export function brandCombinations(color: string): BrandCombination[] | null {
  if (!isHexColor(color)) return null;
  const out: BrandCombination[] = [];
  for (const style of THEME_STYLES) {
    const dark = readTokens(style, 'dark');
    for (const mode of MODES) {
      const own = mode === 'dark' ? dark : readTokens(style, mode);
      if (!own || !dark) return null;
      const surfaces: BrandSurfaces = { ...own, darkBg: dark.bg };
      out.push({ style, mode, ...deriveBrandTokens(color, surfaces) });
    }
  }
  return out;
}

/** 整站套用主色；null（沒設）就拿掉，回到各風格自己的主色。 */
export function applyBrandStyle(color: string | null | undefined): void {
  const existing = document.getElementById(STYLE_ID);
  if (color && existing?.dataset.color === color) return;
  const combinations = color ? brandCombinations(color) : null;
  existing?.remove();
  if (!color || !combinations) return;
  const el = document.createElement('style');
  el.id = STYLE_ID;
  el.dataset.color = color;
  el.textContent = brandCss(combinations);
  document.head.appendChild(el);
}

/** 頁首目前的底色是不是深色：企業與工業風格在淺色模式的頁首也是深的，所以看實際底色，不只看模式。 */
export function isTopbarDark(mode: ResolvedMode): boolean {
  const bg = getComputedStyle(document.documentElement).getPropertyValue('--t-topbar-bg').trim();
  return isHexColor(bg) ? isDarkSurface(bg) : mode === 'dark';
}
