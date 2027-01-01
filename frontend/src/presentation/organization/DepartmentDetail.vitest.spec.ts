import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { TEST_LIMITS } from 'src/stores/test-limits';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { Department } from 'src/domain/dynamic/organization';
import { HttpFail, mockHttp } from 'src/test-utils/mock-http';
import DepartmentDetail from './DepartmentDetail.vue';

describe('DepartmentDetail 代號提示（#583）', () => {
  afterEach(() => { document.body.innerHTML = ''; });

  it('字數上限來自 limits.departmentCode；還沒讀回時不顯示提示', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    mount(DepartmentDetail, {
      props: { department: null, newParentId: null, departments: [], users: [] },
      attachTo: document.body,
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }), [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    expect(document.body.textContent).not.toContain('英文開頭');
    useIdentityStore().setNameLimits({ ...TEST_LIMITS, departmentCode: 17 });
    await flushPromises();
    expect(document.body.textContent).toContain('最多 17 字');
  });
});

describe('#634：同一個元件換到另一個部門', () => {
  afterEach(() => { document.body.innerHTML = ''; });
  const dept = (id: number, code: string): Department => ({ id, code, name: { 'zh-TW': `部門${code}` }, parentId: null, managerUserId: null, sortOrder: 0, active: true, memberUserIds: [] });
  const find = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`);
  async function open() {
    let release!: (v: unknown) => void;
    mockHttp((c) => (c.method === 'get' ? [] : new Promise((resolve) => { release = resolve; })));
    const departments = [dept(1, 'A'), dept(2, 'B')];
    const w = mount(DepartmentDetail, {
      props: { department: departments[0]!, newParentId: null, departments, users: [] },
      attachTo: document.body,
      global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], createPinia(), createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }),
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]] },
    });
    await flushPromises();
    return { w, departments, answer: async (v: unknown) => { release(v); await flushPromises(); } };
  }

  it.each([['移動', 'dept-move', 'move-option-root'], ['刪除', 'dept-delete', 'dept-delete-confirm']])('%s的對話框開著時換部門就收掉，換回來也不再打開', async (_name, button, inside) => {
    const { w, departments } = await open();
    if (button === 'dept-move') await w.setProps({ department: { ...departments[0]!, parentId: 2 } });
    find(button)!.click();
    await vi.waitFor(() => expect(find(inside)).not.toBeNull());
    for (const d of [departments[1]!, departments[0]!]) {
      await w.setProps({ department: d });
      await vi.waitFor(() => expect(find(inside)).toBeNull());
    }
    w.unmount();
  });

  it.each([['成功', dept(1, 'A')], ['失敗', new HttpFail(400, { message: '代號重複', errors: { code: ['代號重複'] } })]])('存檔%s的結果在換部門之後才回來：不切回去，也不標到新的部門上', async (_name, reply) => {
    const { w, departments, answer } = await open();
    find('dept-save')!.click();
    await flushPromises();
    await w.setProps({ department: departments[1]! });
    await answer(reply);
    expect(w.emitted('saved')).toBeUndefined();
    expect(w.text()).not.toContain('代號重複');
    w.unmount();
  });
});
