import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { TaskRule } from 'src/domain/dynamic/task-rule-draft';
import type { SchemaField } from 'src/domain/dynamic/types';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { TEST_LIMITS } from 'src/stores/test-limits';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { HttpFail, mockHttp } from 'src/test-utils/mock-http';
import TaskRuleEditorDialog from './TaskRuleEditorDialog.vue';

const owner: SchemaField = {
  id: 1, key: 'f_1', type: 'user', label: { 'zh-TW': '負責人' }, options: [],
  config: { required: false, readOnly: false, showInList: true, isFilterable: false, isSortable: false },
};
const rule: TaskRule = {
  key: 'follow-up', moduleKey: 'm', name: { 'zh-TW': '跟進事項的規則名稱' }, active: true, repeat: 'once', trigger: { on: 'manual' }, warnings: [],
  tasks: [{ code: 'callback', title: { 'zh-TW': '回電給客戶確認' }, description: { 'zh-TW': '說明文字比上限長' }, assigneeFieldId: 1, dueOffsetDays: 100 }],
};

describe('TaskRuleEditorDialog 上限訊息（#239）', () => {
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });
  afterEach(() => { document.body.innerHTML = ''; vi.unstubAllGlobals(); });

  it('#239 送出前檢查的訊息帶 limits 的數字', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    useIdentityStore().setNameLimits({ ...TEST_LIMITS, taskOffsetDays: 10, taskRuleName: 5, taskTitle: 4, taskDescription: 3, taskCode: 7 });
    mount(TaskRuleEditorDialog, {
      props: { modelValue: true, moduleKey: 'm', fields: [owner], rule, maxTasks: 20 },
      attachTo: document.body,
      global: { plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], pinia, createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }),
        [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    (document.body.querySelector('[data-testid="task-rule-save"]') as HTMLElement).click();
    await flushPromises();
    const errors = document.body.querySelector('[data-testid="task-rule-errors"]')!.textContent!;
    expect(errors).toContain('-10 到 10');
    expect(errors).toContain('規則名稱每個語系不能超過 5 字');
    expect(errors).toContain('任務標題每個語系不能超過 4 字');
    expect(errors).toContain('任務說明每個語系不能超過 3 字');
    expect(errors).toContain('至多 7 字');
  });

  it.each([['成功', rule], ['失敗', new HttpFail(500, { message: '存不了' })]])('#634：甲的儲存%s晚到，已經改開乙，不關掉乙、不把錯誤寫到乙', async (_how, reply) => {
    const pinia = createPinia();
    setActivePinia(pinia);
    useIdentityStore().setNameLimits({ ...TEST_LIMITS, taskOffsetDays: 999 });
    let release: () => void = () => undefined;
    const calls = mockHttp((c) => (c.method === 'put' ? new Promise((resolve) => { release = () => resolve(reply); }) : []));
    const w = mount(TaskRuleEditorDialog, {
      props: { modelValue: true, moduleKey: 'm', fields: [owner], rule, maxTasks: 20 }, attachTo: document.body,
      global: { plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], pinia, createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }),
        [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    (document.body.querySelector('[data-testid="task-rule-save"]') as HTMLElement).click();
    await vi.waitFor(() => expect(calls.some((c) => c.method === 'put')).toBe(true));
    await w.setProps({ modelValue: false });
    await w.setProps({ modelValue: true, rule: { ...rule, key: 'other' } });
    release();
    await flushPromises();
    await flushPromises();
    expect(w.emitted('update:modelValue')).toBeUndefined();
    expect(document.body.querySelector('[data-testid="task-rule-errors"]')).toBeNull();
    w.unmount();
  });
});
