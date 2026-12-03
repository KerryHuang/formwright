import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { beforeEach, describe, expect, it } from 'vitest';

/**
 * 走查腳本 scripts/unattended/rwd-check.js 的判定（票 #119）。CI 沒有瀏覽器，量不到真的版面；
 * 這裡用 jsdom 假造寬度，只守「量哪些元素、什麼情況判失敗」。真的版面仍靠本機走查。
 */
const source = readFileSync(resolve(dirname(fileURLToPath(import.meta.url)), '../../../scripts/unattended/rwd-check.js'), 'utf8');

interface Report {
  failed: boolean;
  failures: string[];
  results: { path: string | null; overflow: boolean; innerOverflow: string[]; dialogOverflow: string[]; allowed: string[] }[];
}

const run = (width: number, paths: string[] = [], allow: string[] = [], expected?: string | null): Promise<Report> => {
  const check = new Function('innerWidth', 'setTimeout', `return (${source})`)(width, (r: () => void) => r()) as
    (p: string[], a: string[], e?: string | null) => Promise<Report>;
  return check(paths, allow, expected);
};

/** jsdom 不排版：直接指定元素的 scrollWidth／clientWidth；它也不展開 overflow 縮寫，樣式要寫 overflow-x。 */
function size(selector: string, scrollWidth: number, clientWidth: number) {
  const e = selector === 'html' ? document.documentElement : document.querySelector(selector)!;
  Object.defineProperty(e, 'scrollWidth', { configurable: true, value: scrollWidth });
  Object.defineProperty(e, 'clientWidth', { configurable: true, value: clientWidth });
}

describe('rwd-check.js', () => {
  beforeEach(() => {
    document.body.innerHTML = `
      <main><h1>使用者</h1><div class="table-wrap" style="overflow-x: auto"></div><div class="ellipsis" style="overflow-x: hidden"></div></main>
      <div class="q-dialog"><div class="q-dialog__inner"><div class="q-card" style="overflow-x: auto"></div></div></div>`;
    size('html', 820, 820);
    for (const s of ['.table-wrap', '.ellipsis', '.q-card']) size(s, 500, 500);
  });

  it('都沒溢出就通過；省略號裁掉的內容與 1px 誤差不算', async () => {
    size('.ellipsis', 900, 500);
    size('.q-card', 501, 500);
    const r = await run(820);
    expect(r).toMatchObject({ failed: false, failures: [] });
    expect(r.results).toHaveLength(1);
    expect(r.results[0]).toMatchObject({ path: null, overflow: false, innerOverflow: [], dialogOverflow: [] });
  });

  it('整頁橫捲：任何寬度都失敗', async () => {
    size('html', 1400, 1366);
    const r = await run(1366);
    expect(r.failed).toBe(true);
    expect(r.failures).toEqual(['(目前畫面) 整頁 1400/1366']);
  });

  it('對話框內部橫捲：任何寬度都失敗（main * 量不到對話框）', async () => {
    size('.q-card', 900, 500);
    const r = await run(1920);
    expect(r.failed).toBe(true);
    expect(r.results[0]!.dialogOverflow).toEqual(['div.q-card 900/500']);
    expect(r.failures).toEqual(['(目前畫面) 對話框 div.q-card 900/500']);
  });

  it('820 寬的容器橫捲失敗；寬螢幕只列出由人判斷', async () => {
    size('.table-wrap', 1123, 786);
    const tablet = await run(820);
    expect(tablet.failed).toBe(true);
    expect(tablet.failures).toEqual(['(目前畫面) 容器 div.table-wrap 1123/786']);
    const laptop = await run(1366);
    expect(laptop.failed).toBe(false);
    expect(laptop.results[0]!.innerOverflow).toEqual(['div.table-wrap 1123/786']);
  });

  it('刻意橫捲的容器由呼叫端列出，改列在 allowed、不算失敗', async () => {
    size('.table-wrap', 1123, 786);
    const r = await run(820, [], ['.table-wrap']);
    expect(r.failed).toBe(false);
    expect(r.results[0]).toMatchObject({ innerOverflow: [], allowed: ['div.table-wrap 1123/786'] });
  });

  it('有箭頭的分頁列是刻意橫捲：預設列在 allowed，呼叫端另給清單也一樣', async () => {
    document.querySelector('main')!.insertAdjacentHTML('beforeend',
      '<div class="q-tabs q-tabs--mobile-with-arrows"><div class="q-tabs__content" style="overflow-x: auto"></div></div>');
    size('.q-tabs__content', 842, 370);
    for (const allow of [undefined, ['.table-wrap']]) {
      const r = await run(390, [], allow);
      expect(r.failed).toBe(false);
      expect(r.results[0]).toMatchObject({ innerOverflow: [], allowed: ['div.q-tabs__content 842/370'] });
    }
  });

  it('沒開手機箭頭的分頁列仍判失敗（看不出可以滑動）', async () => {
    document.querySelector('main')!.insertAdjacentHTML('beforeend',
      '<div class="q-tabs q-tabs--mobile-without-arrows"><div class="q-tabs__content" style="overflow-x: auto"></div></div>');
    size('.q-tabs__content', 842, 370);
    expect((await run(390)).failures).toEqual(['(目前畫面) 容器 div.q-tabs__content 842/370']);
  });

  it('超過五個溢出元素仍然全部判定，清單只列前五個', async () => {
    document.querySelector('main')!.innerHTML = '<div class="w" style="overflow-x: scroll"></div>'.repeat(7);
    for (const e of document.querySelectorAll('.w')) {
      Object.defineProperty(e, 'scrollWidth', { value: 600 });
      Object.defineProperty(e, 'clientWidth', { value: 500 });
    }
    const r = await run(820, [], []);
    expect(r.results[0]!.innerOverflow).toHaveLength(5);
    expect(r.failures).toHaveLength(7);
  });

  /** 模擬路由：popstate 時把標題換成新頁的（render 給 null 表示換頁後標題不動）。 */
  const routeTo = (render: (path: string) => string | null) => {
    const onPop = () => {
      const html = render(location.pathname);
      if (html !== null) document.querySelector('main h1')!.outerHTML = html;
    };
    addEventListener('popstate', onPop);
    return () => removeEventListener('popstate', onPop);
  };

  it('給路徑時逐一換頁並在失敗訊息帶路徑', async () => {
    size('html', 900, 820);
    const off = routeTo((p) => `<h1>頁 ${p}</h1>`);
    const r = await run(820, ['/a', '/b']);
    off();
    expect(r.results.map((x) => x.path)).toEqual(['/a', '/b']);
    expect(r.failures).toEqual(['/a 整頁 900/820', '/b 整頁 900/820']);
  });

  it('換頁後標題沒換（量到的是舊頁）判失敗，不拿舊頁的數字充數', async () => {
    history.replaceState({}, '', '/');
    const off = routeTo(() => null);
    const r = await run(820, ['/next']);
    off();
    expect(r.failures).toEqual(['/next 換頁後標題沒換（量到的可能是舊頁，請整頁導航後再量）']);
  });

  it('新頁標題文字相同但元素換過了，也算換好', async () => {
    history.replaceState({}, '', '/');
    const off = routeTo(() => '<h1>使用者</h1>');
    const r = await run(820, ['/same-title']);
    off();
    expect(r.failures).toEqual([]);
  });

  it('同一個元素只換文字，也算換好', async () => {
    history.replaceState({}, '', '/');
    const onPop = () => { document.querySelector('main h1')!.textContent = '設備'; };
    addEventListener('popstate', onPop);
    const r = await run(820, ['/equipment']);
    removeEventListener('popstate', onPop);
    expect(r.failures).toEqual([]);
    expect(r.results[0]).toMatchObject({ title: '設備' });
  });

  it('要量的就是目前這頁時不必等標題變', async () => {
    history.replaceState({}, '', '/here');
    const r = await run(820, ['/here']);
    expect(r.failures).toEqual([]);
  });

  /** jsdom 的元素沒有尺寸：指定量測目標畫出來的大小。 */
  const box = (selector: string, width: number, height: number) => {
    document.querySelector(selector)!.getBoundingClientRect = () => ({ width, height }) as DOMRect;
  };

  it('指定量測目標且畫出來了就照常判定', async () => {
    box('.q-dialog', 820, 1180);
    expect(await run(820, [], [], '.q-dialog')).toMatchObject({ failed: false, failures: [] });
  });

  it('指定的量測目標不存在（對話框沒打開）判失敗', async () => {
    document.querySelector('.q-dialog')!.remove();
    const r = await run(820, [], [], '.q-dialog');
    expect(r.failed).toBe(true);
    expect(r.failures).toEqual(['(目前畫面) 找不到量測目標 .q-dialog']);
  });

  it.each([[0, 1180], [820, 0]])('量測目標沒有尺寸（%i×%i）判失敗', async (width, height) => {
    box('.q-dialog', width, height);
    expect((await run(820, [], [], '.q-dialog')).failures).toEqual(['(目前畫面) 找不到量測目標 .q-dialog']);
  });

  it('多個符合的目標只要有一個畫出來就算找到', async () => {
    document.body.insertAdjacentHTML('beforeend', '<div class="q-dialog second"></div>');
    box('.second', 300, 200);
    expect((await run(820, [], [], '.q-dialog')).failures).toEqual([]);
  });

  it('沒指定量測目標（預設 null）不檢查', async () => {
    document.querySelector('.q-dialog')!.remove();
    expect((await run(820)).failed).toBe(false);
    expect((await run(820, [], [], null)).failed).toBe(false);
  });

  it('頁面沒畫出標題＝沒量到東西，判失敗', async () => {
    document.body.innerHTML = '<main></main>';
    const r = await run(820, ['/blank']);
    expect(r.failures).toEqual(['/blank 找不到頁面標題（頁面沒畫出來，量測無效）']);
  });
});
