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

  it.each([[403, '無權限檢視'], [404, '已失效']])('#634：挑選器開過、候選清單裡有它，單筆 %s 之後連候選列也不列出來，清單 500 也一樣', async (status, shown) => {
    let one: unknown = { id: 9, title: '機密' };
    let list: unknown = { items: [{ key: '9', title: '機密' }, { key: '8', title: '公開' }], total: 2 };
    mockHttp((c) => (c.url.endsWith('/light') ? list : one));
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const field = { id: 1, type: 'reference', refKey: 't', refKind: 'module', options: [] } as unknown as CatalogField;
    const w = mount(FilterValueInput, {
      props: { field, op: 'eq', modelValue: 9 }, attachTo: document.body,
      global: { plugins: [[quasar.Quasar, { components: quasar }], i18n, createPinia(), [VueQueryPlugin, { queryClient }]] },
    });
    const text = () => document.body.textContent! + [...document.querySelectorAll('input')].map((x) => x.value).join();
    await w.get('[data-testid="popup-input"]').trigger('click');
    await flushPromises();
    expect(text()).toContain('公開');
    expect(document.querySelectorAll('[data-testid="popup-item"]')).toHaveLength(2);
    one = new HttpFail(status, {});
    await queryClient.refetchQueries({ queryKey: ['record-title'] });
    await flushPromises();
    expect(text()).not.toContain('機密');
    expect(text()).toContain(shown);
    expect(text()).toContain('公開');
    one = list = new HttpFail(500, {});
    await queryClient.refetchQueries();
    await flushPromises();
    expect(text()).not.toContain('機密');
    one = { id: 9, title: '機密' };
    list = { items: [{ key: '9', title: '機密' }], total: 1 };
    await queryClient.refetchQueries();
    await flushPromises();
    expect(document.querySelectorAll('[data-testid="popup-item"]')).toHaveLength(1);
    expect(text()).toContain('機密');
    w.unmount();
  });
});
