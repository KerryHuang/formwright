import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { h, type Component } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';

/** Mounts the upgrade page at /system/apps/<key>/upgrade; the spec mocks dynamicApi before calling this. */
export async function mountUpgradePage(Page: Component, key: string, locale = 'zh-TW', messages: unknown = zhTW) {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/system/apps', component: { render: () => null } }, { path: '/system/apps/:key/upgrade', component: Page }],
  });
  await router.push(`/system/apps/${key}/upgrade`);
  const i18n = createI18n({ legacy: false, locale, messages: { [locale]: messages as typeof zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(Page))) };
  const wrapper = mount(Host, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], i18n, router,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
  return wrapper;
}
