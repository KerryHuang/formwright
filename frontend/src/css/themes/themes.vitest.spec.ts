import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import factory from 'shared/theme/factory-theme.json';
import { brandCss, contrastRatio, deriveBrandTokens } from 'src/domain/theme/brand-color';

const DIR = resolve(process.cwd(), 'src/css/themes');
const STYLES = ['workbench', 'airy', 'enterprise', 'industrial', 'glass', 'bento', 'command', 'signature'] as const;
const OLD_STYLES = ['workbench', 'airy', 'enterprise', 'industrial'] as const;
const MODES = ['light', 'dark', 'system'] as const;
const read = (f: string) => readFileSync(resolve(DIR, f), 'utf8');

type Tokens = Record<string, string>;

/** 把 `selector { --a: x; }` 解析成 selector → token；不處理巢狀。 */
function parseBlocks(css: string): Map<string, Tokens> {
  const out = new Map<string, Tokens>();
  const clean = css.replace(/\/\*[\s\S]*?\*\//g, '');
  for (const m of clean.matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
    const tokens: Tokens = {};
    for (const d of m[2].matchAll(/(--[\w-]+)\s*:\s*([^;]+);/g)) tokens[d[1]] = d[2].trim();
    for (const sel of m[1].split(',').map((s) => s.trim().replace(/"/g, "'"))) {
      out.set(sel, { ...(out.get(sel) ?? {}), ...tokens });
    }
  }
  return out;
}

const shared = parseBlocks(read('tokens.css'));
const files = Object.fromEntries(STYLES.map((s) => [s, parseBlocks(read(`${s}.css`))]));

function palette(style: (typeof STYLES)[number], mode: 'light' | 'dark'): Tokens {
  return {
    ...shared.get(`[data-mode='${mode}']`),
    ...files[style].get(`[data-style='${style}']`),
    ...files[style].get(`[data-style='${style}'][data-mode='${mode}']`),
  };
}

function luminance(hex: string): number {
  const n = parseInt(hex.slice(1), 16);
  const [r, g, b] = [(n >> 16) & 255, (n >> 8) & 255, n & 255].map((v) => {
    const c = v / 255;
    return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}
/** 把 front 以 alpha 疊在 back 上（sRGB 直接混合，和 CSS color-mix 的預設一致）。 */
function mix(front: string, back: string, alpha: number): string {
  const f = parseInt(front.slice(1), 16);
  const b = parseInt(back.slice(1), 16);
  const ch = (shift: number) => Math.round(((f >> shift) & 255) * alpha + ((b >> shift) & 255) * (1 - alpha));
  return `#${[16, 8, 0].map((sh) => ch(sh).toString(16).padStart(2, '0')).join('')}`;
}
/** 便當格色塊：狀態色占的比例，要和 quasar-bridge.css 的 --tile-tint 一致。 */
const TILE_TINT = 0.16;
function contrast(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

const AA: [string, string][] = [
  ['--t-text', '--t-bg'], ['--t-text', '--t-panel'], ['--t-muted', '--t-bg'], ['--t-muted', '--t-panel'],
  ['--t-primary-text', '--t-bg'], ['--t-primary-text', '--t-panel'], ['--t-on-primary', '--t-primary'],
  ['--t-negative', '--t-bg'], ['--t-negative', '--t-panel'], ['--t-on-negative', '--t-negative'],
  ['--t-topbar-fg', '--t-topbar-bg'], ['--t-sidebar-fg', '--t-sidebar-bg'], ['--t-sidebar-muted', '--t-sidebar-bg'],
  ['--t-selected-fg', '--t-selected-bg'], ['--t-positive', '--t-panel'], ['--t-warning', '--t-bg'], ['--t-warning', '--t-panel'],
  ['--t-info', '--t-panel'], ['--t-on-positive', '--t-positive'], ['--t-on-warning', '--t-warning'], ['--t-on-info', '--t-info'],
  ['--t-text', '--t-negative-soft'], ['--t-text', '--t-info-soft'], ['--t-link', '--t-bg'], ['--t-link', '--t-panel'],
];
const LARGE = ['--t-chart-1', '--t-chart-2', '--t-chart-3', '--t-chart-4', '--t-chart-5', '--t-chart-6'];

const LAYOUT = new Set([
  '--t-font-family', '--t-font-size', '--t-radius', '--t-panel-padding', '--t-cell-padding', '--t-topbar-height', '--t-th-weight',
  '--t-th-border-bottom', '--t-selected-marker', '--t-title-size', '--t-stat-size', '--t-stat-weight', '--t-card-border', '--t-card-shadow',
  '--t-space-xs', '--t-space-sm', '--t-space-md', '--t-space-lg', '--t-space-xl', '--t-field-height', '--t-row-height',
  '--t-heading-font', '--t-heading-weight', '--t-num-font', '--t-bg-image', '--t-chrome-opacity', '--t-chrome-blur', '--t-panel-opacity',
  '--t-chrome-inset', '--t-mono-font',
]);
const combinations = STYLES.flatMap((s) => MODES.map((m) => [s, m] as const));
/** system 在瀏覽器偏好淺色與深色時各解析成一種 palette，兩種都要過。 */
const palettesOf = (s: (typeof STYLES)[number], m: (typeof MODES)[number]) =>
  (m === 'system' ? (['light', 'dark'] as const) : [m]).map((x) => palette(s, x));

describe('主題 token', () => {
  it('有 8 種風格 × 3 種模式共 24 種組合', () => {
    expect(combinations).toHaveLength(24);
  });

  it.each(combinations)('%s %s 內文對比至少 4.5', (style, mode) => {
    for (const p of palettesOf(style, mode)) {
      for (const [fg, bg] of AA) {
        expect(p[fg], `${style} 缺 ${fg}`).toMatch(/^#[0-9a-f]{6}$/i);
        expect(p[bg], `${style} 缺 ${bg}`).toMatch(/^#[0-9a-f]{6}$/i);
        expect(contrast(p[fg], p[bg]), `${style} ${fg} on ${bg}`).toBeGreaterThanOrEqual(4.5);
      }
    }
  });

  it.each(combinations)('%s %s 圖表色對比至少 3', (style, mode) => {
    for (const p of palettesOf(style, mode)) {
      for (const t of LARGE) {
        for (const bg of ['--t-bg', '--t-panel']) {
          expect(contrast(p[t], p[bg]), `${style} ${t} on ${bg}`).toBeGreaterThanOrEqual(3);
        }
      }
    }
  });

  it('所有風格檔都定義了相同的 token 集合', () => {
    // airy 的框線與陰影隨模式改變，寫在模式區塊，所以比較合併後的結果
    const keys = (s: (typeof STYLES)[number], m: 'light' | 'dark') => Object.keys(palette(s, m)).sort();
    const first = keys('workbench', 'light');
    expect(first).toHaveLength(63);
    expect(keys('workbench', 'dark')).toEqual(first);
    for (const s of STYLES) for (const m of ['light', 'dark'] as const) expect(keys(s, m)).toEqual(first);
  });

  it(':root 提供出廠預設風格淺色的同一組值，內嵌 script 沒跑時也有樣式', () => {
    const root = shared.get(':root') ?? {};
    const style = STYLES.find((s) => s === factory.style);
    expect(style, `出廠預設風格 ${factory.style} 沒有對應的樣式檔`).toBeDefined();
    expect(root).toEqual(palette(style!, 'light'));
  });

  it('密度：每種風格的間距都比 Quasar 預設（md 16px）緊，現場工業的欄位高度維持觸控尺寸', () => {
    const px = (v: string) => Number.parseFloat(v);
    for (const s of STYLES) {
      const t = files[s].get(`[data-style='${s}']`) ?? {};
      const steps = ['xs', 'sm', 'md', 'lg', 'xl'].map((k) => px(t[`--t-space-${k}`]));
      expect(steps.every((n) => Number.isFinite(n)), `${s} 缺間距 token`).toBe(true);
      expect(steps, `${s} 間距要由小到大`).toEqual([...steps].sort((a, b) => a - b));
      expect(px(t['--t-space-md']), `${s} md 間距`).toBeLessThanOrEqual(12);
      expect(px(t['--t-space-sm']), `${s} sm 間距`).toBeLessThanOrEqual(6);
    }
    expect(px(files.industrial.get("[data-style='industrial']")!['--t-field-height'])).toBeGreaterThanOrEqual(44);
    const workbench = px(files.workbench.get("[data-style='workbench']")!['--t-space-md']);
    for (const s of STYLES) {
      expect(px(files[s].get(`[data-style='${s}']`)!['--t-space-md']), `${s} 不得比工作台更緊`).toBeGreaterThanOrEqual(workbench);
    }
  });

  it('CSS 不引用外部字型或資源', () => {
    for (const f of ['tokens.css', ...STYLES.map((s) => `${s}.css`)]) {
      expect(read(f)).not.toMatch(/@import|url\(\s*['"]?https?:|fonts\.googleapis|@font-face/);
    }
  });

  it('只用系統字型堆疊', () => {
    for (const s of STYLES) {
      const ff = files[s].get(`[data-style='${s}']`)?.['--t-font-family'] ?? '';
      expect(ff).toContain('system-ui');
      expect(ff).toContain("'Microsoft JhengHei'");
      expect(ff.endsWith('sans-serif')).toBe(true);
    }
  });

  it('標題與數字字型也只用系統字，並且有通用字族當退路', () => {
    for (const s of STYLES) {
      const t = files[s].get(`[data-style='${s}']`)!;
      for (const k of ['--t-heading-font', '--t-num-font']) {
        expect(t[k], `${s} ${k}`).toMatch(/(sans-serif|serif|monospace)$/);
      }
    }
    const command = files.command.get("[data-style='command']")!;
    expect(command['--t-num-font']).toMatch(/monospace$/);
    expect(command['--t-num-font']).toContain('ui-monospace');
  });

  it('表匠招牌：深藍側欄、鵝黃選取、粗框與不模糊的硬投影', () => {
    const base = files.signature.get("[data-style='signature']")!;
    expect(base['--t-card-border']).toBe('2px');
    for (const mode of ['light', 'dark'] as const) {
      const t = palette('signature', mode);
      expect(t['--t-selected-bg'], mode).toBe('#ffd23f');
      expect(t['--t-selected-fg'], mode).toBe('#1e2a44');
      expect(t['--t-card-shadow'], mode).toMatch(/^\d+px \d+px 0 #[0-9a-f]{6}$/);
    }
    expect(palette('signature', 'light')['--t-sidebar-bg']).toBe('#1e2a44');
  });

  it('表匠招牌：淺色頁面底色是官網的紙色，深色不變（#138）', () => {
    expect(palette('signature', 'light')['--t-bg']).toBe('#f6f7f9');
    expect(palette('signature', 'dark')['--t-bg']).toBe('#0b1222');
  });

  it('表匠招牌：內文、標題與數字字型都以 Noto Sans TC 排第一，退回系統字（#138）', () => {
    const t = files.signature.get("[data-style='signature']")!;
    for (const k of ['--t-font-family', '--t-heading-font', '--t-num-font']) {
      expect(t[k], k).toBe("'Noto Sans TC', 'PingFang TC', 'Microsoft JhengHei', system-ui, sans-serif");
    }
  });

  it.each(STYLES)('%s：連結色深淺色都跟 --t-primary-text，等寬字走 --t-mono-font（#138）', (style) => {
    for (const mode of ['light', 'dark'] as const) {
      const p = palette(style, mode);
      expect(p['--t-link'], mode).toBeDefined();
      expect(p['--t-link'], mode).toBe(p['--t-primary-text']);
      expect(p['--t-mono-font'], mode).toBe("ui-monospace, 'SF Mono', Menlo, Consolas, monospace");
    }
  });

  it('舊四種風格的新 token 都是中性值，外觀維持原樣', () => {
    for (const s of OLD_STYLES) {
      const t = files[s].get(`[data-style='${s}']`)!;
      expect(t['--t-heading-font'], s).toBe(t['--t-font-family']);
      expect(t['--t-num-font'], s).toBe(t['--t-font-family']);
      expect(t['--t-heading-weight'], s).toBe('500');
      expect(t['--t-bg-image'], s).toBe('none');
      expect(t['--t-chrome-opacity'], s).toBe('100%');
      expect(t['--t-panel-opacity'], s).toBe('100%');
      expect(t['--t-chrome-blur'], s).toBe('0px');
      expect(t['--t-chrome-inset'], s).toBe('0px');
    }
  });

  it('指令台是八種裡最密的：列高、欄位高、字級都最小，間距不比其他風格鬆', () => {
    const px = (v: string) => Number.parseFloat(v);
    const cmd = files.command.get("[data-style='command']")!;
    for (const s of STYLES.filter((x) => x !== 'command')) {
      const t = files[s].get(`[data-style='${s}']`)!;
      for (const k of ['--t-row-height', '--t-field-height', '--t-font-size', '--t-topbar-height', '--t-panel-padding']) {
        expect(px(cmd[k]), `${k} 比 ${s} 小`).toBeLessThan(px(t[k]));
      }
      for (const k of ['--t-space-xs', '--t-space-sm', '--t-space-md', '--t-space-lg', '--t-space-xl']) {
        expect(px(cmd[k]), `${k} 不比 ${s} 鬆`).toBeLessThanOrEqual(px(t[k]));
      }
    }
  });

  it('玻璃：只有外框半透明，內建退路讓實心底也讀得清楚', () => {
    const glass = { ...palette('glass', 'light'), ...files.glass.get("[data-style='glass']") };
    expect(palette('glass', 'dark')['--t-bg-image']).toMatch(/radial-gradient/);
    expect(glass['--t-chrome-blur']).not.toBe('0px');
    expect(Number.parseFloat(glass['--t-chrome-opacity'])).toBeGreaterThanOrEqual(60);
    expect(Number.parseFloat(glass['--t-chrome-opacity'])).toBeLessThan(100);
    expect(Number.parseFloat(glass['--t-panel-opacity'])).toBeGreaterThanOrEqual(90);
    expect(glass['--t-bg-image']).toMatch(/radial-gradient/);
  });

  it.each(['light', 'dark'] as const)('玻璃 %s：半透明的邊欄與頂列疊在背景色塊上，文字對比仍至少 4.5', (mode) => {
    const p = palette('glass', mode);
    const alpha = Number.parseFloat(p['--t-chrome-opacity']) / 100;
    const blobs = [...p['--t-bg-image'].matchAll(/#[0-9a-f]{6}\b/gi)].map((m) => m[0]);
    expect(blobs.length).toBeGreaterThan(1);
    for (const behind of [...blobs, p['--t-bg']]) {
      for (const [fg, bg] of [['--t-sidebar-fg', '--t-sidebar-bg'], ['--t-sidebar-muted', '--t-sidebar-bg'], ['--t-topbar-fg', '--t-topbar-bg']]) {
        expect(contrast(p[fg], mix(p[bg], behind, alpha)), `${fg} 在 ${behind} 上`).toBeGreaterThanOrEqual(4.5);
      }
    }
  });

  it.each(['light', 'dark'] as const)('便當格 %s：色塊底（狀態色混入面板）上的文字對比至少 4.5', (mode) => {
    const p = palette('bento', mode);
    for (const tint of ['--t-positive', '--t-warning', '--t-info', '--t-negative']) {
      expect(contrast(p['--t-text'], mix(p[tint], p['--t-panel'], TILE_TINT)), `text on ${tint} tile`).toBeGreaterThanOrEqual(4.5);
      expect(contrast(p['--t-muted'], mix(p[tint], p['--t-panel'], TILE_TINT)), `muted on ${tint} tile`).toBeGreaterThanOrEqual(4.5);
    }
  });

  it.each(combinations)('%s %s 唯讀欄位灰底（文字色疊在頁面底色上）：看得出差異，欄位文字與標籤對比仍至少 4.5', (style, mode) => {
    const alpha = Number(read('quasar-bridge.css').match(/q-field--readonly[^{]*\{\s*background:\s*color-mix\(in srgb, var\(--t-text\) (\d+)%, var\(--t-bg\)\)/)![1]) / 100;
    for (const p of palettesOf(style, mode)) {
      const fill = mix(p['--t-text'], p['--t-bg'], alpha);
      expect(contrast(fill, p['--t-bg']), `${style} 灰底和頁面底色`).toBeGreaterThan(1.05);
      for (const fg of ['--t-text', '--t-muted']) {
        expect(contrast(p[fg], fill), `${style} ${fg} 在灰底上`).toBeGreaterThanOrEqual(4.5);
      }
    }
  });

  it('顏色一律寫十六進位字面值', () => {
    for (const s of STYLES) {
      for (const mode of ['light', 'dark'] as const) {
        const p = palette(s, mode);
        for (const [k, v] of Object.entries(p)) {
          if (LAYOUT.has(k)) continue;
          expect(v, `${s} ${mode} ${k}`).toMatch(/^#[0-9a-f]{6}$/i);
        }
      }
    }
  });
});

/** HSL → 色碼（s、l 為 0～1）。 */
function hsl(h: number, s: number, l: number): string {
  const f = (n: number) => {
    const k = (n + h / 30) % 12;
    return Math.round(255 * (l - s * Math.min(l, 1 - l) * Math.max(-1, Math.min(k - 3, 9 - k, 1)))).toString(16).padStart(2, '0');
  };
  return `#${f(0)}${f(8)}${f(4)}`;
}
function hueOf(hex: string): number | null {
  const n = parseInt(hex.slice(1), 16);
  const [r, g, b] = [(n >> 16) & 255, (n >> 8) & 255, n & 255];
  const [max, min] = [Math.max(r, g, b), Math.min(r, g, b)];
  if (max - min < 40) return null; // 接近灰色時色相沒有意義
  const d = max - min;
  const h = max === r ? ((g - b) / d) % 6 : max === g ? (b - r) / d + 2 : (r - g) / d + 4;
  return (h * 60 + 360) % 360;
}

describe('T-V40c 公司主色推導（階段 5 設計 §11.3）', () => {
  const surfaces = (s: (typeof STYLES)[number], m: 'light' | 'dark') => {
    const p = palette(s, m);
    return { panel: p['--t-panel'], bg: p['--t-bg'], darkBg: palette(s, 'dark')['--t-bg'] };
  };
  const resolved = STYLES.flatMap((s) => (['light', 'dark'] as const).map((m) => [s, m] as const));
  const hues = Array.from({ length: 36 }, (_, i) => i * 10);
  const saturations = [0.25, 0.6, 1];
  // 中間明度之外也掃很深與很淺的主色，以及黑、白、灰
  const colors = [
    ...hues.flatMap((h) => saturations.flatMap((sat) => [0.5, 0.15, 0.85].map((l) => hsl(h, sat, l)))),
    '#000000', '#ffffff', '#808080', '#0e7c66',
  ];

  it('掃描範圍是 8 風格×2 模式、36 色相×3 彩度全部', () => {
    expect(resolved).toHaveLength(16);
    expect(hues.length * saturations.length).toBe(108);
    expect(colors).toHaveLength(108 * 3 + 4);
  });

  it.each(resolved)('%s %s：每個顏色推導後都過 WCAG AA', (style, mode) => {
    const sf = surfaces(style, mode);
    const failed: string[] = [];
    for (const color of colors) {
      const t = deriveBrandTokens(color, sf);
      const ok = [t.primary, t.onPrimary, t.primaryText].every((c) => /^#[0-9a-f]{6}$/.test(c))
        && contrast(t.primaryText, sf.panel) >= 4.5 && contrast(t.primaryText, sf.bg) >= 4.5
        && contrast(t.primary, sf.panel) >= 3 && contrast(t.onPrimary, t.primary) >= 4.5;
      if (!ok) failed.push(`${color} → ${JSON.stringify(t)}`);
    }
    expect(failed).toEqual([]);
  });

  it('原色過得了就原樣，不標調整；過不了時色相大致不變並標方向', () => {
    const light = surfaces('airy', 'light');
    expect(deriveBrandTokens('#0E7C66', light)).toEqual({ primary: '#0e7c66', onPrimary: '#ffffff', primaryText: '#0e7c66', adjusted: null });
    const yellow = deriveBrandTokens('#ffe600', light);
    expect(yellow.adjusted).toBe('darker');
    expect(deriveBrandTokens('#102040', surfaces('airy', 'dark')).adjusted).toBe('lighter');
    for (const h of hues) {
      for (const [s, m] of resolved) {
        const out = hueOf(deriveBrandTokens(hsl(h, 1, 0.5), surfaces(s, m)).primary);
        if (out === null) continue;
        const diff = Math.abs(out - h) % 360;
        expect(Math.min(diff, 360 - diff), `${h}° 在 ${s} ${m} 變成 ${out}`).toBeLessThan(30);
      }
    }
  });

  it('按鈕色與文字色調整的方向不同時標「兩邊都有」，不只講一個方向（S6）', () => {
    const luminance = (c: string) => contrastRatio(c, '#000000');
    const seen = new Set<string | null>();
    for (const [s, m] of resolved) {
      for (const color of colors) {
        const t = deriveBrandTokens(color, surfaces(s, m));
        const source = luminance(color.toLowerCase());
        const [up, down] = [[t.primary, t.primaryText].some((c) => luminance(c) > source), [t.primary, t.primaryText].some((c) => luminance(c) < source)];
        expect(t.adjusted, `${color} ${s} ${m} → ${JSON.stringify(t)}`).toBe(up && down ? 'both' : up ? 'lighter' : down ? 'darker' : null);
        seen.add(t.adjusted);
      }
    }
    expect([...seen].sort()).toEqual(['both', 'darker', 'lighter', null].sort());
  });

  it('與佈景測試用同一套對比算法', () => {
    for (const [a, b] of [['#ffffff', '#000000'], ['#0e7c66', '#fafafc'], ['#777777', '#ffffff']]) {
      expect(contrastRatio(a, b)).toBeCloseTo(contrast(a, b), 2);
    }
  });

  it('產生的樣式只改主色三個 token 與螢幕上的連結色', () => {
    const css = brandCss([{ style: 'airy', mode: 'dark', primary: '#111111', onPrimary: '#ffffff', primaryText: '#222222', adjusted: null }]);
    expect(css).toContain("[data-style='airy'][data-mode='dark'][data-mode]{--t-primary:#111111;--t-on-primary:#ffffff;--t-primary-text:#222222}");
    expect(css).toContain("@media screen{[data-style='airy'][data-mode='dark'][data-mode]{--t-link:#222222}}");
    expect([...new Set([...css.matchAll(/--t-[\w-]+(?=:)/g)].map((m) => m[0]))].sort())
      .toEqual(['--t-link', '--t-on-primary', '--t-primary', '--t-primary-text']);
  });
});
