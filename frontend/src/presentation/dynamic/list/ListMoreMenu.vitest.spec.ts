import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { ModuleSchema } from 'src/domain/dynamic/types';
import ListMoreMenu from './ListMoreMenu.vue';

async function mountMenu(canDelete: boolean) {
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:all(.*)*', component: { render: () => null } }] });
  await router.push('/dynamic/m');
  const schema = { key: 'm', permissions: { read: true, add: true, edit: true, delete: canDelete, printExport: true, pricing: true } } as unknown as ModuleSchema;
  const w = mount(ListMoreMenu, {
    props: { schema }, attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], router,
        createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })],
    },
  });
  return { w, router };
}

/** T-V29l：列表的「更多」選單。 */
describe('ListMoreMenu（T-V29l）', () => {
  it('有刪除權限：選單打得開，點「已刪除的記錄」進回收區', async () => {
    const { w, router } = await mountMenu(true);
    const button = w.get('[data-testid="list-more"]');
    expect(button.attributes('aria-label')).toBe('更多動作');
    await button.trigger('click');
    await flushPromises();
    const item = document.querySelector<HTMLElement>('[data-testid="list-more-deleted"]')!;
    expect(item.textContent).toContain('已刪除的記錄');
    item.click();
    await flushPromises();
    expect(router.currentRoute.value.path).toBe('/dynamic/m/deleted');
    w.unmount();
  });

  it('沒有刪除權限：沒有其他項目，整個選單不顯示', async () => {
    const { w } = await mountMenu(false);
    expect(w.find('[data-testid="list-more"]').exists()).toBe(false);
  });
});
