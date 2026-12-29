import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { LineOptionItem } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import LineMultiPickDialog from './LineMultiPickDialog.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { lineOptions: vi.fn() } }));
const api = vi.mocked(dynamicApi);

const item = (id: string): LineOptionItem => ({ id, label: `S #${id}`, headerId: '1', fields: {}, defaults: { f_2: Number(id) } });

/** s3c3 K-07 修正輪建議 4：改搜尋字不清掉已選列，帶入涵蓋所有已選列，按鈕上的筆數與實際帶入一致。 */
describe('LineMultiPickDialog', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    api.lineOptions.mockImplementation(async (_url, q) => {
      const items = q?.keyword === 'x' ? [item('12'), item('13')] : [item('11'), item('12')];
      return { items, total: items.length, columns: [] };
    });
  });
  afterEach(() => { document.body.innerHTML = ''; });

  it('keeps earlier choices after the search changes and brings all of them', async () => {
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(LineMultiPickDialog, {
      props: { modelValue: true, url: '/fields/1/line-options', source: '出貨明細', excluded: [] },
      global: { plugins: [[quasar.Quasar, { components: quasar }], i18n] },
      attachTo: document.body,
    });
    await flushPromises();
    const click = async (id: string) => {
      (document.querySelector(`[data-testid="line-pick-row-${id}"]`) as HTMLElement).click();
      await flushPromises();
    };
    await click('11');

    w.findComponent(quasar.QInput).vm.$emit('update:modelValue', 'x');
    await new Promise((r) => setTimeout(r, 350));
    await flushPromises();
    expect(document.querySelector('[data-testid="line-pick-row-11"]')).toBeNull();
    await click('13');

    const bring = document.querySelector('[data-testid="line-pick-bring"]') as HTMLElement;
    expect(bring.textContent).toContain('2');
    bring.click();
    await flushPromises();
    expect((w.emitted('pick')?.[0]?.[0] as LineOptionItem[]).map((i) => i.id)).toEqual(['11', '13']);
    w.unmount();
  });

  /** VG-40：任一頁回了原因，就只顯示原因，先前讀到與已選的列都清掉、不能帶入。 */
  it.each([1, 2])('shows only the reason when page %i says the condition is hidden', async (hiddenPage) => {
    const reason = '沒有挑選條件欄位的檢視權限，無法選取來源明細';
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(LineMultiPickDialog, {
      props: { modelValue: true, url: '/fields/1/line-options', source: '來源明細', excluded: [] },
      global: { plugins: [[quasar.Quasar, { components: quasar }], i18n] },
      attachTo: document.body,
    });
    await flushPromises();
    (document.querySelector('[data-testid="line-pick-row-11"]') as HTMLElement).click();
    await flushPromises();
    const bring = document.querySelector('[data-testid="line-pick-bring"]') as HTMLButtonElement;
    expect(bring.disabled).toBe(false);

    api.lineOptions.mockImplementation(async (_url, q) =>
      q.page === hiddenPage ? { items: [], total: 0, reason } : { items: [item('11')], total: 2, columns: [] });
    w.findComponent(quasar.QInput).vm.$emit('update:modelValue', 'y');
    await new Promise((r) => setTimeout(r, 350));
    await flushPromises();
    expect(document.querySelector('[data-testid="line-pick-reason"]')?.textContent).toBe(reason);
    expect(document.querySelector('[data-testid="line-pick-empty"]')).toBeNull();
    expect(document.querySelector('[data-testid^="line-pick-row-"]')).toBeNull();
    expect(bring.disabled).toBe(true);
    w.unmount();
  });

  /** s3c6 走查 r2：單價欄不顯示 85.000000，照記錄清單的金額格式（千分位、有位數來源時不補零）。 */
  it('shows amount columns with the same formatting as the record list', async () => {
    api.lineOptions.mockResolvedValue({
      items: [{ id: '21', label: 'RC #21', headerId: '1', fields: { f_5: '25920.000000', f_6: 'B-200' } }],
      total: 1,
      columns: [
        { key: 'f_5', label: { 'zh-TW': '單價' }, format: { type: 'currency', scale: 6, scaleFrom: true } },
        { key: 'f_6', label: { 'zh-TW': '料號' } },
      ],
    });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(LineMultiPickDialog, {
      props: { modelValue: true, url: '/fields/1/line-options', source: '進貨明細', excluded: [] },
      global: { plugins: [[quasar.Quasar, { components: quasar }], i18n] },
      attachTo: document.body,
    });
    await flushPromises();
    const cells = [...document.querySelectorAll('[data-testid="line-pick-row-21"] td')].map((td) => td.textContent?.trim());
    expect(cells.slice(2)).toEqual(['25,920', 'B-200']);
    w.unmount();
  });
});
