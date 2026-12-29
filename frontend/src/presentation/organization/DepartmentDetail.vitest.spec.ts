import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it } from 'vitest';
import { createI18n } from 'vue-i18n';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { TEST_LIMITS } from 'src/stores/test-limits';
import zhTW from 'shared/i18n/zh-TW/ui.json';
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
