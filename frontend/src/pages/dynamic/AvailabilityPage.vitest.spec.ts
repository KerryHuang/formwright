import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter, RouterView } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { AvailabilityReport, AvailabilityTotals } from 'src/domain/dynamic/availability';
import { dynamicApi } from 'src/services/api/dynamic-api';
import AvailabilityPage from './AvailabilityPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getAvailability: vi.fn() } }));
const api = vi.mocked(dynamicApi);

const report = (key: string, totals: AvailabilityTotals): AvailabilityReport => ({
  allocationModuleKey: key, name: { 'zh-TW': key }, dimLabels: [{ 'zh-TW': '品項' }],
  rows: [{ dims: [{ id: 1, title: '氣泡水' }], onHand: 10, excluded: 0, allocated: 2, available: 8, unit: '瓶' }],
  filters: [{ key: '7', label: { 'zh-TW': '分類' }, options: [{ value: 'opt_1', title: '飲料' }] }], totals,
});
const single: AvailabilityTotals = { onHand: 10, excluded: 0, allocated: 2, available: 8, unit: '瓶', mixedUnits: false };

async function mountAt(path: string) {
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dynamic/:moduleKey/availability', component: AvailabilityPage }] });
  await router.push(path);
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  // q-page 要在 q-layout 裡；經 router-view 掛，換路由時重用同一個頁面元件（和實際導航一樣）
  const host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(RouterView))) };
  const w = mount(host, {
    global: { plugins: [[quasar.Quasar, { components: quasar }], router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
  await flushPromises();
  return { w, router };
}

describe('AvailabilityPage', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.getAvailability.mockImplementation(async (key) => report(key, single));
  });

  it('換報表模組時清掉上一個模組的篩選條件（複審 N3）', async () => {
    const { w, router } = await mountAt('/dynamic/a-hold/availability');
    w.findComponent({ name: 'QSelect' }).vm.$emit('update:modelValue', 'opt_1');
    await flushPromises();
    expect(api.getAvailability).toHaveBeenLastCalledWith('a-hold', { first: null, where: { '7': 'opt_1' } });

    await router.push('/dynamic/b-hold/availability');
    await flushPromises();
    expect(api.getAvailability).toHaveBeenLastCalledWith('b-hold', { first: null, where: {} });
  });

  it('單位相同時合計帶單位；單位不同只顯示提示、不顯示數量（複審 N4）', async () => {
    const { w } = await mountAt('/dynamic/a-hold/availability');
    expect(w.get('[data-testid="availability-totals"]').text()).toContain('8 瓶');

    api.getAvailability.mockImplementation(async (key) => report(key, { onHand: null, excluded: null, allocated: null, available: null, unit: null, mixedUnits: true }));
    const mixed = await mountAt('/dynamic/c-hold/availability');
    const totals = mixed.w.get('[data-testid="availability-totals"]').text();
    expect(totals).toContain('單位不同或無法確認，不合計');
    expect(totals).not.toMatch(/\d/);
  });
});
