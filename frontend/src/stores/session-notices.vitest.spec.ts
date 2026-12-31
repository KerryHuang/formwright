import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import { Notify, Quasar, useQuasar } from 'quasar';
import { defineComponent } from 'vue';
import { expect, it, vi } from 'vitest';
import { useDemoLogin } from 'src/application/dynamic/queries/auth-queries';
import { useSessionNotify } from './session-notices';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { demoLogin: vi.fn((userId: string) => Promise.resolve({ userId, mustChangePassword: false })), getMe: vi.fn(() => Promise.resolve({})) },
}));

it('沒有先登出就換帳號登入：已顯示的收掉，舊畫面之後的通知不再顯示 (#598)', async () => {
  const dismiss = vi.fn();
  let notify!: ReturnType<typeof useSessionNotify>;
  let login!: ReturnType<typeof useDemoLogin>;
  const Page = defineComponent({
    setup() {
      const spy = vi.spyOn(useQuasar(), 'notify').mockReturnValue(dismiss);
      notify = useSessionNotify();
      login = useDemoLogin();
      return { spy };
    },
    template: '<div />',
  });
  const w = mount(Page, { global: { plugins: [[Quasar, { plugins: { Notify } }], createPinia(), [VueQueryPlugin, { queryClient: new QueryClient() }]] } });
  notify({ type: 'warning', message: '上一位看得到的' });
  expect(w.vm.spy).toHaveBeenCalledWith(expect.objectContaining({ timeout: 0, closeBtn: true, message: '上一位看得到的' }));

  await login.mutateAsync('other');
  await flushPromises();
  expect(dismiss).toHaveBeenCalledTimes(1);
  notify({ type: 'warning', message: '舊請求才回來' });
  expect(w.vm.spy).toHaveBeenCalledTimes(1);
});
