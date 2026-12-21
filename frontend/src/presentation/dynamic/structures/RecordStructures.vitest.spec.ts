import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import type { ExplodeResult } from 'src/domain/dynamic/structure';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import RecordStructures from './RecordStructures.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { explodeStructure: vi.fn() } }));
const api = vi.mocked(dynamicApi);

const result: ExplodeResult = {
  structure: 'bom', recordId: 5, title: 'V2', label: 'V2', outputId: 1, outputTitle: '餐桌', qty: 10, date: '2026-12-05',
  rows: [
    { level: 1, componentId: 2, componentTitle: '桌面板', qty: 10, headerId: 7, label: 'P1', status: 'ok' },
    { level: 2, componentId: 3, componentTitle: '實木板材', qty: 5.5, status: 'none' },
    { level: 5, componentId: 4, componentTitle: '深層元件', qty: 1, status: 'noActive' },
  ],
};

async function mountTab() {
  api.explodeStructure.mockResolvedValue(result);
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] });
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(RecordStructures, {
    props: { recordId: 5, moduleKey: 'prod-bom', structures: ['bom'] },
    global: { plugins: [[quasar.Quasar, { components: quasar }], createPinia(), router, i18n, [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]] },
  });
  await flushPromises();
  return w;
}

describe('RecordStructures (multi-level breakdown)', () => {
  beforeEach(() => vi.clearAllMocks());

  it('does not ask the server until the section is opened', async () => {
    const w = await mountTab();
    expect(api.explodeStructure).not.toHaveBeenCalled();
    expect(w.text()).toContain(zhTW.structures.title);
  });

  it('lists every level as a card with an L marker, indents at most three steps, links the version used, and flags missing versions', async () => {
    const w = await mountTab();
    await w.find('[data-testid="record-structures"] .q-item').trigger('click');
    await flushPromises();
    expect(api.explodeStructure).toHaveBeenCalledWith('bom', 5, null, null);
    const rows = w.findAll('[data-testid^="structures-row-"]');
    expect(rows).toHaveLength(3);
    expect(rows[0]!.text()).toContain('L1');
    expect(rows[1]!.text()).toContain('L2');
    expect(rows[2]!.text()).toContain('L5');
    const pad = (i: number) => (rows[i]!.find('.q-item__section').element as HTMLElement).style.paddingLeft;
    expect([pad(0), pad(1), pad(2)]).toEqual(['0px', '16px', '48px']);
    expect(rows[0]!.find('a').attributes('href')).toBe('/dynamic/prod-bom/7');
    expect(w.find('[data-testid="structures-status-0"]').exists()).toBe(false);
    expect(w.find('[data-testid="structures-status-1"]').text()).toBe(zhTW.structures.status.none);
    expect(w.find('[data-testid="structures-status-2"]').text()).toBe(zhTW.structures.status.noActive);
  });

  it('sends the typed quantity, and does not query for a non-positive one', async () => {
    const w = await mountTab();
    await w.find('[data-testid="record-structures"] .q-item').trigger('click');
    await flushPromises();
    await w.find('input[data-testid="structures-qty"]').setValue('7');
    await flushPromises();
    expect(api.explodeStructure).toHaveBeenLastCalledWith('bom', 5, 7, null);
    const calls = api.explodeStructure.mock.calls.length;
    await w.find('input[data-testid="structures-qty"]').setValue('-1');
    await flushPromises();
    expect(api.explodeStructure.mock.calls.length).toBe(calls);
    expect(w.text()).toContain(zhTW.structures.qtyInvalid);
  });
});
