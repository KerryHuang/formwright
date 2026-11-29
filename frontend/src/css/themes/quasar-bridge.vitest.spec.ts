import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { describe, expect, it } from 'vitest';

const read = (f: string) => readFileSync(resolve(process.cwd(), 'src/css/themes', f), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');
const bridge = read('quasar-bridge.css');
const print = read('print.css');

/** 回傳選擇器清單含 sel 的所有規則內容（不處理巢狀 @media 以外的結構）。 */
function bodiesOf(css: string, sel: string): string[] {
  const out: string[] = [];
  for (const m of css.matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
    if (m[1].split(',').map((s) => s.trim()).includes(sel)) out.push(m[2]);
  }
  return out;
}

describe('quasar-bridge.css', () => {
  it('表匠招牌：列表（bordered q-table）外框也是粗框加硬投影，卡片裡的表格不重複', () => {
    const [body] = bodiesOf(bridge, "[data-style='signature'] .q-table--bordered:not(.q-card .q-table--bordered)");
    expect(body).toMatch(/border:\s*var\(--t-card-border\) solid var\(--t-border\)/);
    expect(body).toMatch(/box-shadow:\s*var\(--t-card-shadow\)/);
  });

  it('表匠招牌：手機寬度的 md 間距不超過頁面內距 8px，q-gutter-md 不會撐出橫向捲動', () => {
    const phone = [...bridge.matchAll(/@media \(max-width: 599\.98px\) \{([\s\S]*?)\n {0,2}\}/g)].map((m) => m[1]).join('\n');
    const bodies = bodiesOf(phone, "[data-style='signature']");
    expect(bodies.some((b) => /--t-space-md:\s*8px/.test(b))).toBe(true);
  });

  it('表匠招牌：掛 no-shadow 的卡片也吃風格的硬投影，巢狀卡片不重複', () => {
    const [body] = bodiesOf(bridge, "[data-style='signature'] .q-card.no-shadow:not(.q-card .q-card)");
    expect(body).toMatch(/box-shadow:\s*var\(--t-card-shadow\)\s*!important/);
    for (const s of ['workbench', 'airy', 'enterprise', 'industrial', 'glass', 'bento', 'command']) {
      expect(bridge, s).not.toContain(`[data-style='${s}'] .q-card.no-shadow`);
    }
  });

  it.each([
    ['.text-primary', 'color', '--t-primary-text'],
    ['.bg-primary.text-white', 'color', '--t-on-primary'],
    ['.bg-negative.text-white', 'color', '--t-on-negative'],
    ['.bg-positive.text-white', 'color', '--t-on-positive'],
    ['.bg-warning.text-white', 'color', '--t-on-warning'],
    ['.bg-warning.text-dark', 'color', '--t-on-warning'],
    ['.bg-info.text-white', 'color', '--t-on-info'],
    ['.text-muted', 'color', '--t-muted'],
  ])('%s 用 %s 且帶 !important', (sel, prop, token) => {
    const bodies = bodiesOf(bridge, sel).join(';');
    expect(bodies).toMatch(new RegExp(`${prop}:\\s*var\\(${token}\\)\\s*!important`));
  });

  it('--q-primary 與 --q-dark 接到 token', () => {
    expect(bridge).toMatch(/--q-primary:\s*var\(--t-primary\)/);
    expect(bridge).toMatch(/--q-negative:\s*var\(--t-negative\)/);
    expect(bridge).toMatch(/--q-dark:\s*var\(--t-panel\)/);
    expect(bridge).toMatch(/--q-dark-page:\s*var\(--t-bg\)/);
  });

  it('提供 Task 7 與小樣本使用的 class', () => {
    for (const sel of ['.bg-muted', '.bg-negative-soft', '.bg-info-soft', '.bg-warning-soft', '.text-stat', '.theme-sample']) {
      expect(bodiesOf(bridge, sel).length, sel).toBeGreaterThan(0);
    }
    expect(bodiesOf(bridge, '.text-stat').join(';')).toContain('tabular-nums');
  });

  it('q-table 密度連 dense 一起覆蓋', () => {
    expect(bridge).toContain('.q-table--dense');
    expect(bodiesOf(bridge, '[data-style] .q-table th').join(';')).toContain('--t-th-weight');
  });

  it('有 :focus-visible 樣式，頂列與邊欄各用自己的前景色', () => {
    expect(bodiesOf(bridge, ':focus-visible').join(';')).toMatch(/outline:\s*2px solid var\(--t-text\)/);
    expect(bodiesOf(bridge, '.q-header :focus-visible').join(';')).toContain('--t-topbar-fg');
    expect(bodiesOf(bridge, '.q-drawer :focus-visible').join(';')).toContain('--t-sidebar-fg');
  });

  it('邊欄選取項的前景排在一般作用中文字之後，否則 industrial 的選取底（主色）會配上主色文字', () => {
    const generic = bridge.indexOf('[data-style] .q-item--active');
    const drawer = bridge.indexOf('[data-style] .q-drawer .q-router-link--active');
    expect(generic).toBeGreaterThan(-1);
    expect(drawer).toBeGreaterThan(generic);
  });

  it('Quasar 的 .no-outline（q-btn 等都帶）不能吃掉鍵盤焦點框，頂欄與側欄用各自的前景色', () => {
    const all = (sel: string) => bodiesOf(bridge, sel).join(';');
    expect(all('.no-outline:focus-visible')).toMatch(/outline:\s*2px solid var\(--t-text\)\s*!important/);
    expect(all('.q-header .no-outline:focus-visible')).toMatch(/outline-color:\s*var\(--t-topbar-fg\)\s*!important/);
    expect(all('.q-drawer .no-outline:focus-visible')).toMatch(/outline-color:\s*var\(--t-sidebar-fg\)\s*!important/);
  });

  it('欄位內的清除圖示（q-field__focusable-action）自己有焦點框，不吃 Quasar 的 outline: 0', () => {
    expect(bodiesOf(bridge, '.q-field__focusable-action:focus-visible').join(';')).toMatch(/outline:\s*2px solid var\(--t-text\)\s*!important/);
  });

  it('單獨的 text-dark 用主文字色，不跟著 --q-dark 變成面板色', () => {
    expect(bodiesOf(bridge, '.text-dark').join(';')).toMatch(/color:\s*var\(--t-text\)\s*!important/);
  });

  it('outline 的 q-badge 文字與框線用 primary-text，不能沿用實心底的 on-primary', () => {
    expect(bodiesOf(bridge, '.q-badge--outline').join(';')).toContain('var(--t-primary-text)');
  });

  it('欄位內可聚焦的按鈕（如 clearable）保留焦點框，只有輸入元素關掉', () => {
    expect(bodiesOf(bridge, '.q-field :focus-visible')).toEqual([]);
    expect(bodiesOf(bridge, '.q-field__native:focus-visible').join(';')).toContain('outline: none');
  });

  it('q-badge 的文字色隨底色換成對應的 on-* token', () => {
    expect(bodiesOf(bridge, '.q-badge').join(';')).toContain('var(--t-on-primary)');
    expect(bodiesOf(bridge, '.q-badge.bg-primary').join(';')).toContain('var(--t-on-primary)');
    expect(bodiesOf(bridge, '.q-badge.bg-negative').join(';')).toContain('var(--t-on-negative)');
  });

  it('Quasar 內部的灰字 class 改用 muted', () => {
    expect(bodiesOf(bridge, '.text-grey-8:not(.status-chip)').join(';')).toMatch(/color:\s*var\(--t-muted\)\s*!important/);
  });

  it('頂列上的麵包屑不用主色，改繼承頂列前景色', () => {
    expect(bodiesOf(bridge, '.theme-breadcrumb .text-primary').join(';')).toMatch(/color:\s*inherit\s*!important/);
  });

  it('html 上有 color-scheme', () => {
    expect(bodiesOf(bridge, "[data-mode='dark']").join(';')).toContain('color-scheme: dark');
    expect(bodiesOf(bridge, "[data-mode='light']").join(';')).toContain('color-scheme: light');
  });

  it('bridge 沒有顏色字面值', () => {
    expect(bridge).not.toMatch(/#[0-9a-f]{3,8}\b/i);
    expect(bridge).not.toMatch(/\b(rgb|rgba|hsl|hsla)\(/i);
    expect(bridge).not.toMatch(/:\s*(white|black|red|grey|gray)\b/i);
  });
});

describe('新四種風格的橋接', () => {
  const config = readFileSync(resolve(process.cwd(), 'quasar.config.ts'), 'utf8');
  const raw = readFileSync(resolve(process.cwd(), 'src/css/themes/quasar-bridge.css'), 'utf8');

  it('quasar.config 載入每個風格檔，且排在 bridge 之前', () => {
    for (const s of ['workbench', 'airy', 'enterprise', 'industrial', 'glass', 'bento', 'command', 'signature']) {
      expect(config, s).toContain(`themes/${s}.css`);
      expect(config.indexOf(`themes/${s}.css`), s).toBeLessThan(config.indexOf('themes/quasar-bridge.css'));
    }
  });

  it('玻璃效果由 token 驅動，並有 prefers-reduced-transparency 與不支援 backdrop-filter 的實心退路', () => {
    expect(bridge).toMatch(/backdrop-filter:\s*blur\(var\(--t-chrome-blur\)\)/);
    expect(bridge).toMatch(/color-mix\(in srgb, var\(--t-sidebar-bg\) var\(--t-chrome-opacity\)/);
    expect(raw).toMatch(/@media \(prefers-reduced-transparency: reduce\)[^@]*--t-chrome-opacity:\s*100%/);
    expect(raw).toMatch(/@supports not \(\(backdrop-filter: blur\(1px\)\) or \(-webkit-backdrop-filter: blur\(1px\)\)\)[^@]*--t-chrome-opacity:\s*100%/);
  });

  it('背景圖與標題字型走 token', () => {
    expect(bodiesOf(bridge, '[data-style] body').join(';')).toContain('var(--t-bg-image)');
    expect(bridge).toMatch(/\.text-h6[^{]*\{[^}]*font-family:\s*var\(--t-heading-font\)/);
  });

  it('指令台：狀態徽章改成小圓點，不再是色塊', () => {
    expect(bodiesOf(bridge, "[data-style='command'] .q-badge::before").join(';')).toMatch(/border-radius:\s*50%/);
    expect(bodiesOf(bridge, "[data-style='command'] .q-badge").join(';')).toMatch(/background:\s*transparent\s*!important/);
  });

  it('便當格：統計卡片與首頁方塊有大小不一的格線，第一塊最大', () => {
    expect(bodiesOf(bridge, "[data-style='bento'] .tile-grid").join(';')).toContain('display: grid');
    expect(bodiesOf(bridge, "[data-style='bento'] .tile-grid > :first-child:nth-last-child(n + 4)").join(';')).toMatch(/grid-column:\s*span 2/);
    expect(bodiesOf(bridge, "[data-style='bento'] .stat-tiles > :first-child .text-stat").join(';')).toMatch(/font-size:\s*calc\(var\(--t-stat-size\)/);
  });
});

/** 移除所有最外層的 `@media screen { … }`（含巢狀大括號），回傳其餘 CSS 與被移除的內容。 */
function splitScreen(css: string): { rest: string; screen: string } {
  let rest = '';
  let screen = '';
  let i = 0;
  while (i < css.length) {
    const at = css.indexOf('@media screen', i);
    if (at === -1) {
      rest += css.slice(i);
      break;
    }
    rest += css.slice(i, at);
    let depth = 0;
    let j = css.indexOf('{', at);
    const start = j + 1;
    for (; j < css.length; j++) {
      if (css[j] === '{') depth++;
      else if (css[j] === '}' && --depth === 0) break;
    }
    screen += css.slice(start, j);
    i = j + 1;
  }
  return { rest, screen };
}

describe('列印不受新風格影響', () => {
  const { rest, screen } = splitScreen(bridge);
  const NEW_STYLES = ['glass', 'bento', 'command', 'signature'];

  it('新風格專屬的色塊、徽章與玻璃效果都包在 @media screen 內，列印時不會出現', () => {
    for (const s of NEW_STYLES) expect(rest, `[data-style='${s}'] 不得在 @media screen 之外`).not.toContain(`[data-style='${s}']`);
    // 只抓「宣告」；@supports not ((backdrop-filter: …)) 是特性偵測，不是效果
    expect(rest).not.toMatch(/[\s;{](-webkit-)?backdrop-filter\s*:/);
  });

  it('@media screen 內確實有那些規則（避免上一條因為整段被刪而空過）', () => {
    expect(screen).toContain("[data-style='bento'] .stat-tiles > :first-child");
    expect(screen).toContain("[data-style='command'] .q-badge");
    expect(screen).toContain("[data-style='glass'] .q-header");
    expect(screen).toContain('backdrop-filter');
  });

  it('標題字型在列印時回到系統字型（風格的標題字型只用在螢幕）', () => {
    expect(bodiesOf(print, '[data-style][data-mode]').join(';')).toMatch(/--t-heading-font:\s*system-ui/);
  });

  it('便當格主色大方塊的內容用主色上的文字色（Quasar 深色項目預設白字）', () => {
    const big = "[data-style='bento'] .tile-grid > :first-child:nth-last-child(n + 4)";
    for (const part of ['.q-item', '.q-icon']) {
      expect(bodiesOf(bridge, `${big} ${part}`).join(';')).toContain('color: var(--t-on-primary)');
    }
  });

  it('數字字型與卡片陰影在列印時也不跟隨風格', () => {
    const block = bodiesOf(print, '[data-style][data-mode]').join(';');
    expect(block).toMatch(/--t-num-font:\s*system-ui/);
    expect(block).toMatch(/--t-card-shadow:\s*none/);
  });
});

describe('print.css', () => {
  it('列印不受風格影響：背景圖、半透明與模糊都關掉', () => {
    const block = bodiesOf(print, '[data-style][data-mode]').join(';');
    expect(block).toMatch(/--t-bg-image:\s*none/);
    expect(block).toMatch(/--t-chrome-opacity:\s*100%/);
    expect(block).toMatch(/--t-panel-opacity:\s*100%/);
    expect(block).toMatch(/--t-chrome-blur:\s*0px/);
  });

  it('在 @media print 內強制白底黑字', () => {
    expect(print).toContain('@media print');
    const body = bodiesOf(print, 'body').join(';');
    expect(body).toMatch(/background:\s*#fff/);
    expect(body).toMatch(/color:\s*#000/);
    for (const t of ['--t-bg', '--t-panel', '--t-text', '--t-topbar-bg', '--t-sidebar-bg']) expect(print).toContain(t);
  });

  it('Quasar 的間距工具類改接 --t-space-* token，不是固定像素', () => {
    for (const size of ['xs', 'sm', 'md', 'lg', 'xl']) {
      const v = `var\\(--t-space-${size}\\)`;
      expect(bodiesOf(bridge, `.q-pa-${size}`).join(';')).toMatch(new RegExp(`padding:\\s*${v}`));
      expect(bodiesOf(bridge, `.q-mb-${size}`).join(';')).toMatch(new RegExp(`margin-bottom:\\s*${v}`));
      expect(bodiesOf(bridge, `.q-gutter-${size} > *`).join(';')).toMatch(new RegExp(`margin-top:\\s*${v}`));
      expect(bodiesOf(bridge, `.q-col-gutter-${size} > *`).join(';')).toMatch(new RegExp(`padding-left:\\s*${v}`));
    }
  });

  it('窄螢幕的對話框不得比視窗寬：min-width 被蓋掉，手機的按鈕列固定在底部', () => {
    expect(bridge).toMatch(/@media \(max-width: 700px\)\s*\{[^@]*\.q-dialog__inner--minimized > \.q-card\s*\{[^}]*min-width:\s*0\s*!important/);
    expect(bridge).toMatch(/@media \(max-width: 599\.98px\)[\s\S]*\.q-card__actions\s*\{[^}]*position:\s*sticky/);
  });

  it('按鈕（含 dense）與欄位同高，工具列才對齊；只有表格與清單項目裡的 dense 按鈕維持緊湊', () => {
    const btn = bodiesOf(bridge, '[data-style] .q-btn--rectangle').join(';');
    expect(btn).toMatch(/min-height:\s*var\(--t-field-height\)/);
    expect(btn).toMatch(/padding-top:\s*max\(0px, calc\(\(var\(--t-field-height\) - 1\.715em\) \/ 2\)\)/);
    expect(bridge).not.toMatch(/\.q-btn--rectangle:not\(\.q-btn--dense\)/);
    expect(bodiesOf(bridge, '[data-style] .q-table td .q-btn--rectangle.q-btn--dense').join(';')).toMatch(/min-height:\s*2em/);
  });

  it('可點整列：手指游標、hover 底色與第一欄連結色都走 token；手機有箭頭；列印還原', () => {
    const row = '[data-style] table tbody tr.row-clickable';
    expect(bodiesOf(bridge, row).join(';')).toMatch(/cursor:\s*pointer/);
    expect(bodiesOf(bridge.slice(0, bridge.indexOf('@media (pointer: coarse)')), `${row} td`).join(';')).not.toMatch(/height/);
    const coarseCss = bridge.slice(bridge.indexOf('@media (pointer: coarse)'));
    expect(coarseCss).toMatch(/tr\.row-clickable td\s*\{[^}]*height:\s*max\(var\(--t-row-height\), 44px\)/);
    expect(bodiesOf(bridge, `${row}:focus-visible`).join(';')).toMatch(/outline:\s*2px solid var\(--t-primary\)/);
    expect(bodiesOf(print, `${row} td`).join(';')).toMatch(/height:\s*auto/);
    expect(bodiesOf(bridge, `${row} td:first-child`).join(';')).toMatch(/color:\s*var\(--t-primary-text\)/);
    expect(bodiesOf(bridge, `${row}:hover > td`).join(';')).toMatch(/color-mix\(in srgb, var\(--t-primary\)/);
    const chevron = '[data-style] table tbody tr.row-chevron td:last-child::after';
    expect(bridge).toMatch(/@media \(max-width: 599\.98px\)\s*\{[^@]*tr\.row-chevron td:last-child::after\s*\{[^}]*display:\s*inline-block/);
    expect(bodiesOf(print, chevron).join(';')).toMatch(/display:\s*none/);
    expect(bodiesOf(print, row).join(';')).toMatch(/cursor:\s*auto/);
  });

  it('觸控裝置的可點擊目標至少 44px', () => {
    const coarse = bridge.slice(bridge.indexOf('@media (pointer: coarse)'));
    expect(coarse).toMatch(/\.q-btn--rectangle[^{]*\{[^}]*min-height:\s*44px/);
    expect(coarse).toMatch(/\.q-field--dense \.q-field__control[^{]*\{[^}]*max\(var\(--t-field-height\), 44px\)/);
  });

  it('多行輸入框（dense textarea）高度跟著內容長，不被固定高度截斷；一般、觸控兩處都要', () => {
    const autoRules = (css: string) => css.split('}')
      .filter((r) => /\.q-textarea\.q-field--dense \.q-field__control\s*\{/.test(r) || /\.q-textarea\.q-field--dense \.q-field__control\s*,/.test(r));
    const coarse = bridge.slice(bridge.indexOf('@media (pointer: coarse)'));
    const fine = bridge.slice(0, bridge.indexOf('@media (pointer: coarse)'));
    expect(autoRules(fine).join('}')).toMatch(/height:\s*auto/);
    expect(autoRules(coarse).join('}')).toMatch(/height:\s*auto/);
  });

  it('多選 chips 欄位高度跟著內容長，chips 換行不會壓到下面的按鈕；單行下拉維持固定高度', () => {
    // dense 欄位的固定 height 也會套到 chips 欄位，只靠 min-height 撐不開；兩處（一般、觸控）都要 height: auto
    const autoRules = (css: string) => css.split('}')
      .filter((r) => /\.q-select--with-chips\.q-field--dense \.q-field__control\s*[{,]/.test(r));
    expect(bodiesOf(bridge, '[data-style] .q-field--auto-height.q-field--dense .q-field__control').join(';')).not.toMatch(/height:\s*auto/);
    const coarse = bridge.slice(bridge.indexOf('@media (pointer: coarse)'));
    const fine = bridge.slice(0, bridge.indexOf('@media (pointer: coarse)'));
    expect(autoRules(fine).join('}')).toMatch(/height:\s*auto/);
    expect(autoRules(coarse).join('}')).toMatch(/height:\s*auto/);
  });
});

describe('單據頁呈現（唯讀欄位、數字）', () => {
  it('表單裡的唯讀欄位：灰底是文字色淡色疊加（直接放在頁面上也看得出）、外框實線；可編輯的查找欄不上灰底', () => {
    const fill = bodiesOf(bridge, '.dynamic-form .q-field--readonly:not(.popup-select--editable) .q-field__control').join(';');
    expect(fill).toMatch(/background:\s*color-mix\(in srgb, var\(--t-text\) \d+%, var\(--t-bg\)\)/);
    const line = bodiesOf(bridge, '.dynamic-form .q-field--outlined.q-field--readonly .q-field__control:before').join(';');
    expect(line).toMatch(/border-style:\s*solid/);
  });

  it('可編輯的查找欄外框是實線', () => {
    const line = bodiesOf(bridge, '.popup-select--editable.q-field--outlined.q-field--readonly .q-field__control:before').join(';');
    expect(line).toMatch(/border-style:\s*solid/);
  });

  it('不全域改 Quasar 的唯讀樣式', () => {
    for (const m of bridge.matchAll(/([^{}]+)\{[^{}]*\}/g)) {
      for (const sel of m[1]!.split(',').map((s) => s.trim()).filter((s) => s.includes('q-field--readonly'))) {
        expect(sel).toMatch(/\.dynamic-form|\.popup-select--editable/);
      }
    }
  });

  it('數字：.num 與表格靠右儲存格裡的輸入框', () => {
    expect(bodiesOf(bridge, '.num').join(';')).toMatch(/font-variant-numeric:\s*tabular-nums/);
    const input = bodiesOf(bridge, '[data-style] .q-table td.text-right .q-field__native').join(';');
    expect(input).toMatch(/text-align:\s*right/);
    expect(input).toMatch(/font-variant-numeric:\s*tabular-nums/);
  });
});

describe('外觀對齊官網（#138）', () => {
  /** 取出 `@media (…) {` 之後到對應大括號結束的內容。 */
  function mediaBody(css: string, query: string): string {
    const at = css.indexOf(`@media ${query}`);
    if (at === -1) return '';
    let depth = 0;
    const open = css.indexOf('{', at);
    for (let j = open; j < css.length; j++) {
      if (css[j] === '{') depth++;
      else if (css[j] === '}' && --depth === 0) return css.slice(open + 1, j);
    }
    return '';
  }

  // :where() 讓權重只有一個元素，元件自己的字色（品牌連結、麵包屑、分頁）照舊蓋得過
  it.each(['a:where(:not(.q-btn):not(.q-item))', 'a:where(:not(.q-btn):not(.q-item)):visited'])('%s 用 --t-link', (sel) => {
    expect(bodiesOf(bridge, sel).join(';')).toMatch(/color:\s*var\(--t-link\)/);
  });

  it('列印時連結跟著黑字', () => {
    expect(bodiesOf(print, '[data-style][data-mode]').join(';')).toMatch(/--t-link:\s*#000/);
  });

  describe('減少動態', () => {
    const body = mediaBody(bridge, '(prefers-reduced-motion: reduce)');
    const selectors = body.slice(0, body.indexOf('{')).trim().split(/,\s*\n/).map((x) => x.trim());
    /** 這個元素（或它的偽元素）是否被減少動態規則選到。 */
    const stopped = (el: Element, pseudo: '' | '::before' | '::after' = '') => selectors
      .filter((x) => (pseudo ? x.endsWith(pseudo) : !x.includes('::')))
      .some((x) => el.matches(pseudo ? x.slice(0, -pseudo.length) : x));

    it('動畫、轉場、平滑捲動全部收掉，元素與 ::before／::after 都在內', () => {
      expect(body).toMatch(/animation-duration:\s*0\.01ms\s*!important/);
      expect(body).toMatch(/animation-iteration-count:\s*1\s*!important/);
      expect(body).toMatch(/transition-duration:\s*0\.01ms\s*!important/);
      expect(body).toMatch(/scroll-behavior:\s*auto\s*!important/);
      const el = document.createElement('div');
      for (const pseudo of ['', '::before', '::after'] as const) expect(stopped(el, pseudo), pseudo).toBe(true);
    });

    // Quasar 的轉圈動畫多半掛在內層 svg 的後代（例如 circle.path），只排除 .q-spinner 本身不夠
    it.each([
      ['QSpinner', quasar.QSpinner], ['QSpinnerDots', quasar.QSpinnerDots], ['QSpinnerGears', quasar.QSpinnerGears],
      ['QSpinnerHearts', quasar.QSpinnerHearts], ['QSpinnerRadio', quasar.QSpinnerRadio],
    ])('%s 本身、所有後代與偽元素都照常轉', (_name, component) => {
      const w = mount(component, { attachTo: document.body, global: { plugins: [[quasar.Quasar, {}]] } });
      const all = [w.element as Element, ...(w.element as Element).querySelectorAll('*')];
      expect(all.length).toBeGreaterThan(1);
      for (const el of all) {
        for (const pseudo of ['', '::before', '::after'] as const) expect(stopped(el, pseudo), `${el.tagName} ${el.getAttribute('class')} ${pseudo}`).toBe(false);
      }
      w.unmount();
    });

    it.each(['q-linear-progress__model--indeterminate', 'q-linear-progress__model--query'])('不定長進度條 .%s 照常', (cls) => {
      const el = document.createElement('div');
      el.className = `q-linear-progress__model ${cls}`;
      for (const pseudo of ['', '::before', '::after'] as const) expect(stopped(el, pseudo), pseudo).toBe(false);
    });
  });

  it.each([
    ['[data-style] .q-chip .q-chip__icon--remove', '-0.5em'],
    ['[data-style] .q-chip--dense .q-chip__icon--remove', '-0.25em'],
  ])('%s：可點範圍至少 24px，用負 margin 抵銷、不撐高 chip，不分裝置', (sel, right) => {
    const outside = bridge.replace(mediaBody(bridge, '(pointer: coarse)'), '');
    const body = bodiesOf(outside, sel).join(';');
    expect(body).toContain('--chip-hit: max(0px, calc((24px - 1em) / 2))');
    expect(body).toMatch(/padding:\s*var\(--chip-hit\)/);
    expect(body).toContain(`margin-right: calc(${right} - var(--chip-hit))`);
    expect(body).not.toMatch(/font-size/);
  });

  it('chip 移除圖示上下左的負 margin 抵銷加上的 padding', () => {
    const body = bodiesOf(bridge, '[data-style] .q-chip .q-chip__icon--remove').join(';');
    expect(body).toContain('margin-top: calc(-0.2em - var(--chip-hit))');
    expect(body).toContain('margin-bottom: calc(-0.2em - var(--chip-hit))');
    expect(body).toContain('margin-left: calc(0.1em - var(--chip-hit))');
  });

  it('觸控時圓形按鈕至少 44×44，滑鼠密度不變', () => {
    const coarse = mediaBody(bridge, '(pointer: coarse)');
    const body = bodiesOf(coarse, '[data-style] .q-btn--round').join(';');
    expect(body).toMatch(/min-width:\s*44px/);
    expect(body).toMatch(/min-height:\s*44px/);
    expect(bodiesOf(bridge.replace(coarse, ''), '[data-style] .q-btn--round')).toEqual([]);
  });

  it.each(['[data-style] .code:not(.q-field)', '[data-style] .q-field.code .q-field__native'])('%s 用等寬字', (sel) => {
    expect(bodiesOf(bridge, sel).join(';')).toMatch(/font-family:\s*var\(--t-mono-font\)/);
  });
});
