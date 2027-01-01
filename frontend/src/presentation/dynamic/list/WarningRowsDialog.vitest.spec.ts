import { mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import WarningRowsDialog from './WarningRowsDialog.vue';

vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });

const open = async (rows = [{ line: 3, message: '超過建議量' }, { line: 5, message: '<b>超過</b>' }]) => {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(WarningRowsDialog, {
    props: { rows, fileName: 'a.csv' },
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], i18n] },
    attachTo: document.body,
  });
  (w.vm as unknown as { show(): void }).show();
  await new Promise((r) => setTimeout(r, 0));
  return w;
};
const $ = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement;

describe('WarningRowsDialog（T-IM02c）', () => {
  it('lists every warned line as plain text, names the file and resolves with ok', async () => {
    const w = await open();
    expect([...$('warning-rows').querySelectorAll('li')].map((x) => x.textContent!.trim())).toEqual(['第 3 行：超過建議量', '第 5 行：<b>超過</b>']);
    expect($('warning-file').textContent).toBe('a.csv');
    $('warning-rows-ok').click();
    await new Promise((r) => setTimeout(r, 0));
    expect(w.emitted('ok')).toHaveLength(1);
    w.unmount();
  });

  // jsdom 不排版：這裡驗結構（唯一會捲的是中間那段、標題與按鈕在它外面），實際高度與四寬在瀏覽器量
  it('M8 keeps the title and the buttons outside the only scrolling section, however many distinct warnings there are', async () => {
    const rows = Array.from({ length: 300 }, (_, i) => ({ line: i + 2, message: `品項 ${i} 可用量不足 ${i + 1}，`.repeat(8) }));
    const w = await open(rows);
    const card = $('warning-rows').closest('.q-card') as HTMLElement;
    const scrolling = [card, ...card.querySelectorAll<HTMLElement>('*')].filter((e) => e.style.overflowY === 'auto');
    expect(scrolling).toHaveLength(1);
    expect(scrolling[0]!.contains($('warning-rows'))).toBe(true);
    expect(scrolling[0]!.contains($('warning-rows-ok'))).toBe(false);
    expect(scrolling[0]!.contains(card.querySelector('.text-h6'))).toBe(false);
    expect(card.style.flexDirection).toBe('column');
    for (const r of [rows[0]!, rows[299]!]) expect(card.textContent!.split(r.message).length - 1, '每則警告只出現一次').toBe(1);
    w.unmount();
  });
});
