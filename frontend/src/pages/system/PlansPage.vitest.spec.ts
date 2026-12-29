import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import type { PlanSetting } from 'src/domain/dynamic/plan-types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import GenericSelect from 'src/components/framework/GenericSelect.vue';
import TimeInput from 'src/components/framework/TimeInput.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import PlansPage from './PlansPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getPlanSettings: vi.fn(), savePlanSchedule: vi.fn() } }));
const api = vi.mocked(dynamicApi);

const K = 'test-pack.refill';
const plan = (o: Partial<PlanSetting> = {}): PlanSetting => ({
  key: K, appName: '測試包', name: '低量補充', action: '馬上看', appOpen: true, moduleKey: 'm-run', moduleName: '執行紀錄',
  schedulable: true, active: false, defaultTime: '06:00', runAsInactive: false, closedByChange: false, ranToday: false, ...o,
});
const users = [{ userId: 'u1', name: '王小明' }, { userId: 'u2', name: '陳小美' }];

async function mountPage(plans: PlanSetting[]) {
  setActivePinia(createPinia());
  api.getPlanSettings.mockResolvedValue({ plans, users });
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] });
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(PlansPage))) };
  const w = mount(Host, {
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], router, i18n,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
  return w;
}
const id = (name: string) => `[data-testid="${name}-${K}"]`;
const zh = zhTW.plans;

describe('PlansPage（s4p4 §8.5）', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('T-P28 設定時間、執行身分並開啟：送出讀到的版本，畫面換成回傳的狀態', async () => {
    const w = await mountPage([plan()]);
    expect(w.find(id('plan-active')).text()).toBe(zh.off);
    expect(w.text()).toContain(zh.timeHint.replace('{time}', '06:00'));
    expect(w.text()).toContain(zh.lateHint);
    expect(w.find(id('plan-last')).text()).toBe(zh.never);

    await w.find(id('plan-toggle')).trigger('click');
    w.findComponent(TimeInput).vm.$emit('update:modelValue', '07:30');
    w.findComponent(GenericSelect).vm.$emit('update:modelValue', 'u1');
    api.savePlanSchedule.mockResolvedValue(plan({ active: true, time: '07:30', runAsUserId: 'u1', runAsName: '王小明', rowVersion: 'v1' }));
    await w.find(id('plan-save')).trigger('click');
    await flushPromises();
    expect(api.savePlanSchedule).toHaveBeenCalledWith(K, { active: true, time: '07:30', runAsUserId: 'u1', rowVersion: null });
    expect(w.find(id('plan-active')).text()).toBe(zh.on);
  });

  it('T-P28 沒選執行身分：錯誤顯示在欄位上', async () => {
    const w = await mountPage([plan()]);
    await w.find(id('plan-toggle')).trigger('click');
    api.savePlanSchedule.mockRejectedValue({ status: 400, errors: { runAsUserId: ['請先指定執行身分'] } });
    await w.find(id('plan-save')).trigger('click');
    await flushPromises();
    expect(w.find(id('plan-user')).text()).toContain('請先指定執行身分');
  });

  it('T-P28 今天跑過、執行身分停用、上次結果都說清楚', async () => {
    const w = await mountPage([plan({
      active: true, time: '07:30', runAsUserId: 'gone', runAsName: '林離職', runAsInactive: true, ranToday: true, lastRunDate: '2027-01-04', lastResult: 'failed', rowVersion: 'v',
    })]);
    expect(w.find(id('plan-ran')).text()).toBe(zh.ranToday.replace('{time}', '07:30').replace('{action}', '馬上看'));
    expect(w.find(id('plan-user-inactive')).text()).toContain('林離職');
    expect(w.find(id('plan-last')).text()).toBe('上次排程：2027-01-04（失敗）');
  });

  it.each([
    ['排程關著', { active: false }],
    ['內容變更而關閉', { active: false, closedByChange: true }],
    ['應用程式關著', { active: true, appOpen: false }],
  ] as [string, Partial<PlanSetting>][])('%s：只說今天執行過，不說下次是明天', async (_name, o) => {
    const w = await mountPage([plan({ time: '07:30', runAsUserId: 'u1', ranToday: true, lastRunDate: '2027-01-04', lastResult: 'succeeded', rowVersion: 'v', ...o })]);
    expect(w.find(id('plan-ran')).text()).toBe(zh.ranTodayOff);
  });

  it('820 的設定是單欄：時間與執行身分到 1024 以上才並排', async () => {
    const w = await mountPage([plan()]);
    for (const part of ['plan-time', 'plan-user']) {
      const classes = w.find(id(part)).classes();
      expect(classes).toContain('col-12');
      expect(classes.filter((c) => c.startsWith('col-sm'))).toEqual([]);
      expect(classes.some((c) => c.startsWith('col-md'))).toBe(true);
    }
  });

  it('T-P51 內容變更而關閉：說明原因，沒改任何值也能重新儲存', async () => {
    const w = await mountPage([plan({ closedByChange: true, time: '07:30', runAsUserId: 'u1', runAsName: '王小明', rowVersion: 'v' })]);
    expect(w.find(id('plan-changed')).text()).toBe(zh.closedByChange);
    expect(w.find(id('plan-save')).attributes('disabled')).toBeUndefined();
  });

  it('版本過期：提示並重新載入', async () => {
    const w = await mountPage([plan({ rowVersion: 'v' })]);
    await w.find(id('plan-toggle')).trigger('click');
    api.savePlanSchedule.mockRejectedValue({ status: 409, code: 'stale' });
    await w.find(id('plan-save')).trigger('click');
    await flushPromises();
    expect(api.getPlanSettings).toHaveBeenCalledTimes(2);
  });

  it('沒宣告排程的計畫只能手動執行；沒有計畫時顯示空白說明', async () => {
    const w = await mountPage([plan({ schedulable: false })]);
    expect(w.find(id('plan-manual')).text()).toContain('馬上看');
    expect(w.find(id('plan-toggle')).exists()).toBe(false);
    expect((await mountPage([])).find('[data-testid="plans-empty"]').text()).toBe(zh.empty);
  });
});
