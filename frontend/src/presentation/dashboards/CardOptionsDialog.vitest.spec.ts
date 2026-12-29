import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DashboardCard } from 'src/domain/dynamic/dashboard-types';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { TEST_LIMITS } from 'src/stores/test-limits';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import CardOptionsDialog from './CardOptionsDialog.vue';

const card = { id: 'c1', reportId: 1, x: 0, y: 0, w: 4, h: 3, viz: 'indicator', title: null, options: { sortDesc: true, cumulative: false } } as unknown as DashboardCard;

describe('CardOptionsDialog 期間比較上限（#239）', () => {
  afterEach(() => { document.body.innerHTML = ''; });

  it('#239 輸入框的 max 與提示的期數來自 limits.comparePeriods', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    useIdentityStore().setNameLimits({ ...TEST_LIMITS, comparePeriods: 6 });
    mount(CardOptionsDialog, {
      props: { card, columns: [], dashboards: [] },
      attachTo: document.body,
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }),
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]] },
    });
    await flushPromises();
    const input = document.body.querySelector('[data-testid="opt-compare"]') as HTMLElement;
    const field = input.closest('.q-field') ?? input;
    expect(field.querySelector('input')?.getAttribute('max') ?? input.getAttribute('max')).toBe('6');
    expect(document.body.textContent).toContain('1 到 6 期');
  });
});
