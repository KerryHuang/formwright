import { VueQueryPlugin, QueryClient } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it } from 'vitest';
import { i18n } from 'src/boot/i18n';
import { setBusinessOffset } from 'src/domain/dynamic/business-time';
import type { CatalogField } from 'src/domain/dynamic/report-types';
import { HttpFail, mockHttp } from 'src/test-utils/mock-http';
import FilterValueInput from './FilterValueInput.vue';

afterEach(() => setBusinessOffset('+08:00'));

describe('FilterValueInput', () => {
  it('converts other offsets', () => {
    setBusinessOffset('+07:00');
    const field = { id: 1, type: 'datetime', options: [] } as unknown as CatalogField;
    const w = mount(FilterValueInput, {
      props: { field, op: 'gt', modelValue: '2026-11-11T10:00:00+08:00' },
      global: { plugins: [[quasar.Quasar, { components: quasar }], i18n, createPinia(), [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    expect((w.find('input').element as HTMLInputElement).value).toBe('2026-11-11T09:00');
  });
  it('userActive on a user field takes a yes/no choice; isMe takes no input', () => {
    const field = { id: 1, type: 'user', options: [] } as unknown as CatalogField;
    const opts = { global: { plugins: [[quasar.Quasar, { components: quasar }], i18n, createPinia(), [VueQueryPlugin, { queryClient: new QueryClient() }]] } } as never;
    const active = mount(FilterValueInput, { props: { field, op: 'userActive', modelValue: true }, ...(opts as object) });
    const choices = active.findComponent(quasar.QSelect).props('options') as { value: unknown }[];
    expect(choices.map((c) => c.value)).toEqual([true, false]);
    const me = mount(FilterValueInput, { props: { field, op: 'isMe', modelValue: undefined }, ...(opts as object) });
    expect(me.find('[data-testid="filter-value"]').exists()).toBe(false);
  });

  it.each([[403, '無權限檢視'], [404, '已失效']])('#634：條件裡存的參照值 %s 之後又失敗，仍顯示「%s」，不放回先前的名稱', async (status, shown) => {
    let reply: unknown = { id: 9, title: '機密' };
    mockHttp(() => reply);
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const field = { id: 1, type: 'reference', refKey: 't', refKind: 'module', options: [] } as unknown as CatalogField;
    const w = mount(FilterValueInput, {
      props: { field, op: 'eq', modelValue: 9 },
      global: { plugins: [[quasar.Quasar, { components: quasar }], i18n, createPinia(), [VueQueryPlugin, { queryClient }]] },
    });
    const text = () => w.text() + w.findAll('input').map((x) => x.element.value).join();
    await flushPromises();
    expect(text()).toContain('機密');
    for (reply of [new HttpFail(status, {}), new HttpFail(500, {})]) {
      await queryClient.refetchQueries();
      await flushPromises();
      expect(text()).not.toContain('機密');
      expect(text()).toContain(shown);
    }
    reply = { id: 9, title: '機密' };
    await queryClient.refetchQueries();
    await flushPromises();
    expect(text()).toContain('機密');
  });
});
