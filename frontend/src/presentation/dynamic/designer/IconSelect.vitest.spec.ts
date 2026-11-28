import { readdirSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import IconSelect, { MODULE_ICONS } from './IconSelect.vue';

const mountSelect = (modelValue: string) =>
  mount(IconSelect, {
    attachTo: document.body,
    props: { modelValue, label: '圖示' },
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })] },
  });
const option = (code: string) => document.body.querySelector<HTMLElement>(`[data-testid="icon-option-${code}"]`);
const options = () => [...document.body.querySelectorAll<HTMLElement>('[data-testid^="icon-option-"]')];
/** 看得到的文字：q-icon 的 ligature 文字是字型畫出來的圖，不算。 */
const visibleText = (el: Element) => {
  const clone = el.cloneNode(true) as Element;
  clone.querySelectorAll('.q-icon').forEach((i) => i.remove());
  return clone.textContent!.trim();
};

async function open(modelValue: string) {
  const w = mountSelect(modelValue);
  await w.get('[data-testid="icon-select"]').trigger('click');
  await vi.waitFor(() => expect(options().length).toBeGreaterThan(0));
  return w;
}

describe('IconSelect（圖示盤）', () => {
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });
  afterEach(() => {
    document.body.innerHTML = '';
    window.innerWidth = 1024;
    window.dispatchEvent(new Event('resize'));
  });

  it('觸發鈕顯示目前圖示與標籤，不顯示代碼', () => {
    const w = mountSelect('local_shipping');
    const trigger = w.get('[data-testid="icon-select"]');
    expect(trigger.findComponent(quasar.QIcon).props('name')).toBe('local_shipping');
    expect(visibleText(trigger.element)).toBe('圖示');
    expect(trigger.attributes('aria-label')).toBe('圖示：貨車');
    w.unmount();
  });

  it('點開是整套圖示的格線，每格用白話名稱、不顯示代碼，目前選中的有標記', async () => {
    const w = await open('build');
    expect(MODULE_ICONS[0]).toBe('apps');
    expect(options().map((o) => o.dataset.testid)).toEqual(MODULE_ICONS.map((c) => `icon-option-${c}`));
    expect(option('local_shipping')!.getAttribute('aria-label')).toBe('貨車');
    expect(option('receipt_long')!.getAttribute('aria-label')).toBe('單據');
    for (const o of options()) expect(visibleText(o)).toBe('');
    expect(options().filter((o) => o.getAttribute('aria-pressed') === 'true').map((o) => o.dataset.testid)).toEqual(['icon-option-build']);
    w.unmount();
  });

  it('點一格就送出代碼並關閉', async () => {
    const w = await open('build');
    option('factory')!.click();
    await flushPromises();
    expect(w.emitted('update:modelValue')).toEqual([['factory']]);
    await vi.waitFor(() => expect(options()).toHaveLength(0));
    w.unmount();
  });

  it('不在清單內的圖示照樣顯示在按鈕上，圖示盤最前面多一格「目前圖示」並標為選中', async () => {
    const w = await open('pets');
    expect(w.get('[data-testid="icon-select"]').findComponent(quasar.QIcon).props('name')).toBe('pets');
    expect(w.get('[data-testid="icon-select"]').attributes('aria-label')).toBe('圖示');
    expect(options().map((o) => o.dataset.testid)).toEqual(['pets', ...MODULE_ICONS].map((c) => `icon-option-${c}`));
    expect(options().filter((o) => o.getAttribute('aria-pressed') === 'true').map((o) => o.dataset.testid)).toEqual(['icon-option-pets']);
    expect(option('pets')!.getAttribute('aria-label')).toBe('目前圖示');
    expect(visibleText(option('pets')!)).toBe('');
    w.unmount();
  });

  it('內建積木包用到的圖示都在圖示盤裡', () => {
    const dir = resolve(process.cwd(), '../backend/apps');
    const used = readdirSync(dir).filter((f) => f.endsWith('.app.json'))
      .flatMap((f) => [...readFileSync(resolve(dir, f), 'utf8').matchAll(/"icon"\s*:\s*"([^"]+)"/g)].map((m) => m[1]!));
    // 讀不到任何圖示代表路徑或格式變了，不能當作通過
    expect(used.length).toBeGreaterThan(10);
    expect([...new Set(used)].filter((c) => !MODULE_ICONS.includes(c))).toEqual([]);
  });

  it('手機寬度改用對話框', async () => {
    window.innerWidth = 390;
    window.dispatchEvent(new Event('resize'));
    quasar.Screen.setDebounce(0);
    const w = await open('build');
    expect(document.body.querySelector('.q-dialog [data-testid="icon-grid"]')).not.toBeNull();
    option('factory')!.click();
    await flushPromises();
    expect(w.emitted('update:modelValue')).toEqual([['factory']]);
    w.unmount();
  });
});
