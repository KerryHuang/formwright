import { QueryClient, QueryObserver, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h, watch } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import type { DesignerField, ModuleDetail } from 'src/domain/dynamic/types';
import enUS from 'shared/i18n/en-US/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import IconSelect from 'src/presentation/dynamic/designer/IconSelect.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import ApprovalFlowsTab from 'src/presentation/dynamic/approval-designer/ApprovalFlowsTab.vue';
import WorkflowTab from 'src/presentation/dynamic/workflow/WorkflowTab.vue';
import FieldEditorDialog from 'src/presentation/dynamic/designer/FieldEditorDialog.vue';
import TaskRulesTab from 'src/presentation/dynamic/tasks/TaskRulesTab.vue';
import { TEST_LIMITS } from 'src/stores/test-limits';
import { useIdentityStore } from 'src/stores/use-identity-store';
import ModuleEditorPage from './ModuleEditorPage.vue';

const notified = vi.hoisted(() => vi.fn());
vi.mock('quasar', async (orig) => {
  const actual = await orig<typeof import('quasar')>();
  return {
    ...actual,
    useQuasar: () => {
      const q = actual.useQuasar();
      return Object.create(q, { notify: { value: (o: unknown) => { notified(o); return (q.notify as (o: unknown) => unknown)(o); } } });
    },
  };
});

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getModule: vi.fn(), patchModule: vi.fn(), entities: vi.fn(), getPreviewSchema: vi.fn(), exportTemplate: vi.fn(), getTemplateExportWarnings: vi.fn(), deleteCheck: vi.fn(), deleteTarget: vi.fn(), getMe: vi.fn(),
  getEvents: vi.fn(), getChecks: vi.fn(), getLedger: vi.fn(), getWorkflow: vi.fn(), getApprovalFlows: vi.fn(), getModules: vi.fn(), getModulePolicies: vi.fn(), saveModulePolicy: vi.fn(), getTaskRules: vi.fn(), getEffectivePolicies: vi.fn(), addBlock: vi.fn(), updateBlock: vi.fn(), reorderFields: vi.fn(), setFieldStatus: vi.fn() } }));
const api = vi.mocked(dynamicApi);

const detail: ModuleDetail = {
  id: 1, key: 'm', programCode: 'DYN00001', name: { 'zh-TW': '模組' }, section: { 'zh-TW': 's' }, titleFieldId: 5,
  status: 'Active', version: 3, blocks: [],
};

let lastPinia: ReturnType<typeof createPinia>;

async function mountPage(d: ModuleDetail = detail, canDelete = true, canRead = true, canEdit = true, url = '/m/m',
  opts: { locale?: 'zh-TW' | 'en-US'; client?: QueryClient; canAdd?: boolean } = {}) {
  api.getModule.mockResolvedValue(d);
  api.getMe.mockResolvedValue({ designer: { read: canRead, add: opts.canAdd ?? true, edit: canEdit, delete: canDelete } } as never);
  api.entities.mockResolvedValue([{ key: 'test.entity', name: { 'zh-TW': '測試實體' } }]);
  api.patchModule.mockResolvedValue({} as never);
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/m/:moduleKey', component: ModuleEditorPage }, { path: '/d/:moduleKey/_new', name: 'flow-designer-new', component: { template: '<i/>' } }] });
  await router.push(url);
  const i18n = createI18n({ legacy: false, locale: opts.locale ?? 'zh-TW', messages: { 'zh-TW': zhTW, 'en-US': enUS } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(ModuleEditorPage))) };
  const pinia = createPinia();
  lastPinia = pinia;
  useIdentityStore(pinia).setSession('amy');
  // 分區上限由 GET /me 提供；刻意用不是 100 的值，證明畫面沒有寫死
  useIdentityStore(pinia).setNameLimits({ ...TEST_LIMITS, moduleSection: 12 });
  const w = mount(Host, {
    global: {
      plugins: [pinia, [quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], router, i18n,
        [VueQueryPlugin, { queryClient: opts.client ?? new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
  return w;
}

describe('ModuleEditorPage', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    localStorage.clear();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('明細模組也有政策分頁（明細列上限、表單欄數要在明細模組上覆寫）', async () => {
    const w = await mountPage();
    expect(w.find('[data-testid="tab-policies"]').exists()).toBe(true);
    w.unmount();
    const w2 = await mountPage({ ...detail, detailOf: 'parent' });
    expect(w2.find('[data-testid="tab-policies"]').exists()).toBe(true);
    w2.unmount();
  });

  it('?tab=approvalFlows&target= opens the flows tab and focuses the target', async () => {
    const w = await mountPage(detail, true, true, true, '/m/m?tab=approvalFlows&target=12');
    expect(w.findComponent(ApprovalFlowsTab).exists()).toBe(true);
    expect(w.findComponent(ApprovalFlowsTab).props('focusTarget')).toBe(12);
    w.unmount();
    const plain = await mountPage(detail, true, true, true, '/m/m?tab=approvalFlows');
    expect(plain.findComponent(ApprovalFlowsTab).exists()).toBe(true);
    expect(plain.findComponent(ApprovalFlowsTab).props('focusTarget')).toBeFalsy();
    plain.unmount();
  });

  it('?tab=taskRules&rule= 開任務規則分頁並把規則代碼交給分頁捲過去（規則自動暫停通知的連結）', async () => {
    api.getTaskRules.mockResolvedValue([]);
    const w = await mountPage(detail, true, true, true, '/m/m?tab=taskRules&rule=follow');
    expect(w.findComponent(TaskRulesTab).exists()).toBe(true);
    expect(w.findComponent(TaskRulesTab).props('focusRule')).toBe('follow');
    w.unmount();
  });

  it('approval flows tab hidden for detail and extension modules', async () => {
    const w = await mountPage();
    expect(w.find('[data-testid="tab-approval-flows"]').exists()).toBe(true);
    w.unmount();
    const d = await mountPage({ ...detail, detailOf: 'parent' });
    expect(d.find('[data-testid="tab-approval-flows"]').exists()).toBe(false);
    d.unmount();
    const e = await mountPage({ ...detail, kind: 'extension' });
    expect(e.find('[data-testid="tab-approval-flows"]').exists()).toBe(false);
    e.unmount();
  });

  it('workflow open-flows switches to the approval flows tab and passes the target', async () => {
    api.getApprovalFlows.mockResolvedValue([]);
    const w = await mountPage();
    await w.find('[data-testid="tab-workflow"]').trigger('click');
    await flushPromises();
    w.findComponent(WorkflowTab).vm.$emit('open-flows', 12);
    await flushPromises();
    expect(w.findComponent(ApprovalFlowsTab).exists()).toBe(true);
    expect(w.findComponent(ApprovalFlowsTab).props('focusTarget')).toBe(12);
    // Only this entry asks the tab to open the new-flow page; the address records the tab so browser back returns to it.
    expect(w.findComponent(ApprovalFlowsTab).props('createOnEmpty')).toBe(true);
    // The empty target sends the tab to the new-flow page; browser back lands on the tab, not on the default fields tab.
    expect(w.vm.$router.currentRoute.value.name).toBe('flow-designer-new');
    w.vm.$router.back();
    await flushPromises();
    expect(w.vm.$router.currentRoute.value.fullPath).toBe('/m/m?tab=approvalFlows');
    w.unmount();
  });

  it('?target= in the address only highlights: a target with no flow (back from deleting its only flow) does not ask for the new-flow page', async () => {
    api.getApprovalFlows.mockResolvedValue([]);
    const w = await mountPage(detail, true, true, true, '/m/m?tab=approvalFlows&target=12');
    expect(w.findComponent(ApprovalFlowsTab).props('focusTarget')).toBe(12);
    expect(w.findComponent(ApprovalFlowsTab).props('createOnEmpty')).toBe(false);
    expect(w.vm.$router.currentRoute.value.fullPath).toBe('/m/m?tab=approvalFlows&target=12');
    w.unmount();
  });

  it('?flow= goes to the tab so it can return the keyboard focus to that card', async () => {
    api.getApprovalFlows.mockResolvedValue([]);
    const w = await mountPage(detail, true, true, true, '/m/m?tab=approvalFlows&target=12&flow=f1');
    expect(w.findComponent(ApprovalFlowsTab).props('focusFlow')).toBe('f1');
    w.unmount();
  });

  it('a second open-flows for the same state resets the target first so the highlight fires again', async () => {
    api.getApprovalFlows.mockResolvedValue([]);
    const w = await mountPage();
    await w.find('[data-testid="tab-workflow"]').trigger('click');
    await flushPromises();
    const workflowTab = w.findComponent(WorkflowTab);
    workflowTab.vm.$emit('open-flows', 12);
    await flushPromises();
    const tab = w.findComponent(ApprovalFlowsTab);
    const seen: (number | null | undefined)[] = [];
    const stop = watch(() => tab.vm.$props.focusTarget, (v) => seen.push(v), { flush: 'sync' });
    workflowTab.vm.$emit('open-flows', 12);
    await flushPromises();
    stop();
    expect(seen).toEqual([null, 12]);
    w.unmount();
  });

  it('shows the package copy setting read-only, naming the fields it clears (s4p2)', async () => {
    const field: DesignerField = { id: 9, key: 'f_9', type: 'date', label: { 'zh-TW': '生效日' }, blockId: 1, sequence: 1, status: 'Active', options: [],
      config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false } };
    const w = await mountPage({ ...detail, blocks: [{ id: 1, label: { 'zh-TW': 'b' }, sequence: 1, collapsed: false, columns: 2, fields: [field] }],
      copy: { enabled: true, resetFieldIds: [9] } });
    expect(w.get('[data-testid="module-copy-setting"]').text()).toContain('記錄頁可以「複製」，複製時清空：生效日（積木包設定）');
    const plain = await mountPage();
    expect(plain.find('[data-testid="module-copy-setting"]').exists()).toBe(false);
  });

  it('picking an icon saves only the icon', async () => {
    const w = await mountPage();
    w.getComponent(IconSelect).vm.$emit('update:modelValue', 'factory');
    await flushPromises();
    expect(api.patchModule).toHaveBeenCalledWith('m', { icon: 'factory' });
  });

  it('saves only the menu section; emptying it clears the section with null', async () => {
    const w = await mountPage();
    const field = w.get('[data-testid="module-section"]');
    const zh = field.get('[data-testid="i18n-zh-TW"] input');
    expect((zh.element as HTMLInputElement).value).toBe('s');
    expect(zh.attributes('maxlength')).toBe('12');
    expect(field.text()).toContain(zhTW.designer.sectionHint);
    await zh.setValue('  銷售 ');
    await zh.trigger('change');
    await flushPromises();
    expect(api.patchModule).toHaveBeenLastCalledWith('m', { section: { 'zh-TW': '銷售' } });
    await zh.setValue('  ');
    await zh.trigger('change');
    await flushPromises();
    expect(api.patchModule).toHaveBeenLastCalledWith('m', { section: null });
  });

  it('the menu section is multilingual like the name: other locales sit under the expansion and save with zh-TW', async () => {
    const w = await mountPage({ ...detail, section: { 'zh-TW': '主檔', 'en-US': 'Master data' } });
    const field = w.get('[data-testid="module-section"]');
    expect(field.text()).toContain(zhTW.designer.otherLocales);
    expect(field.text()).not.toContain('*');
    await field.get('.q-expansion-item .q-item').trigger('click');
    await flushPromises();
    const inputs = field.findAll('input');
    expect(inputs.map((i) => (i.element as HTMLInputElement).value)).toEqual(['主檔', 'Master data', '', '']);
    await inputs[2]!.setValue('ข้อมูลหลัก');
    await inputs[2]!.trigger('change');
    await flushPromises();
    expect(api.patchModule).toHaveBeenLastCalledWith('m', { section: { 'zh-TW': '主檔', 'en-US': 'Master data', th: 'ข้อมูลหลัก' } });
  });

  it('後端擋下分區：訊息顯示在分區欄位下，下一次存檔清掉（#195）', async () => {
    const w = await mountPage();
    const field = w.get('[data-testid="module-section"]');
    const zh = field.get('[data-testid="i18n-zh-TW"] input');
    api.patchModule.mockRejectedValueOnce({ status: 400, errors: { section: ['選單分區需要繁中'] } });
    await zh.setValue('銷售');
    await vi.waitFor(() => expect(field.text()).toContain('選單分區需要繁中'));
    await zh.setValue('主檔');
    await flushPromises();
    await vi.waitFor(() => expect(field.text()).not.toContain('選單分區需要繁中'));
    w.unmount();
  });

  it('分區被擋後改回已存的值（不用送出）：錯誤清掉（#195）', async () => {
    const w = await mountPage();
    const field = w.get('[data-testid="module-section"]');
    const zh = field.get('[data-testid="i18n-zh-TW"] input');
    api.patchModule.mockRejectedValueOnce({ status: 400, errors: { section: ['選單分區需要繁中'] } });
    await zh.setValue('銷售');
    await vi.waitFor(() => expect(field.text()).toContain('選單分區需要繁中'));
    api.patchModule.mockClear();
    await zh.setValue('s');
    await flushPromises();
    expect(api.patchModule).not.toHaveBeenCalled();
    await vi.waitFor(() => expect(field.text()).not.toContain('選單分區需要繁中'));
    w.unmount();
  });

  it('分區前一次存檔晚回的失敗，不寫到後一次提交的欄位上（#195）', async () => {
    const w = await mountPage();
    const field = w.get('[data-testid="module-section"]');
    const zh = field.get('[data-testid="i18n-zh-TW"] input');
    let reject!: () => void;
    let finish!: () => void;
    api.patchModule
      .mockImplementationOnce(() => new Promise((_r, j) => { reject = () => j({ status: 400, errors: { section: ['選單分區需要繁中'] } }); }))
      .mockImplementationOnce(() => new Promise((r) => { finish = () => r({} as never); }));
    await zh.setValue('銷售');
    await zh.setValue('主檔');
    await flushPromises();
    reject();
    await flushPromises();
    expect(api.patchModule).toHaveBeenCalledTimes(2);
    expect(field.text()).not.toContain('選單分區需要繁中');
    finish();
    await flushPromises();
    expect(field.text()).not.toContain('選單分區需要繁中');
    w.unmount();
  });

  it('has tabs for linked events, cross-record checks and the ledger, each showing its own panel', async () => {
    api.getEvents.mockResolvedValue([]);
    api.getChecks.mockResolvedValue([]);
    api.getLedger.mockRejectedValue({ status: 404 });
    api.getWorkflow.mockRejectedValue({ status: 404 });
    api.getModules.mockResolvedValue([]);
    const w = await mountPage();
    for (const [name, panel] of [['events', 'events-tab'], ['checks', 'checks-tab'], ['ledger', 'ledger-tab']] as const) {
      const tab = w.find(`[data-testid="tab-${name}"]`);
      expect(tab.exists()).toBe(true);
      await tab.trigger('click');
      await flushPromises();
      expect(w.find(`[data-testid="${panel}"]`).exists()).toBe(true);
    }
    expect(w.find('[data-testid="tab-events"]').text()).toContain(zhTW.events.tab);
    expect(api.getEvents).toHaveBeenCalledWith('m');
    expect(api.getChecks).toHaveBeenCalledWith('m');
  });

  it('hides those tabs from someone without designer access', async () => {
    const w = await mountPage(detail, true, false);
    expect(w.find('[data-testid="tab-events"]').exists()).toBe(false);
    expect(w.find('[data-testid="tab-checks"]').exists()).toBe(false);
    expect(w.find('[data-testid="tab-ledger"]').exists()).toBe(false);
  });

  it('has a preview tab', async () => {
    api.getPreviewSchema.mockResolvedValue({ key: 'm', blocks: [], rules: [], permissions: {} } as never);
    const w = await mountPage();
    const tab = w.find('[data-testid="tab-preview"]');
    expect(tab.exists()).toBe(true);
    expect(tab.text()).toContain('預覽');
    await tab.trigger('click');
    await flushPromises();
    expect(api.getPreviewSchema).toHaveBeenCalledWith('m');
    expect(w.text()).toContain('預覽使用目前的草稿設定，不會存檔');
  });

  describe('tasks toggle', () => {
    const toggle = (w: Awaited<ReturnType<typeof mountPage>>) => w.findComponent<typeof quasar.QToggle>('[data-testid="tasks-enabled"]');

    it('is on when absent; switching it off saves only tasksEnabled:false', async () => {
      const w = await mountPage();
      expect(toggle(w).props('modelValue')).toBe(true);
      toggle(w).vm.$emit('update:modelValue', false);
      await flushPromises();
      expect(api.patchModule).toHaveBeenLastCalledWith('m', { tasksEnabled: false });
    });

    it('other saves do not send tasksEnabled', async () => {
      const w = await mountPage({ ...detail, tasksEnabled: false });
      expect(toggle(w).props('modelValue')).toBe(false);
      w.getComponent(IconSelect).vm.$emit('update:modelValue', 'factory');
      await flushPromises();
      expect(api.patchModule).toHaveBeenLastCalledWith('m', { icon: 'factory' });
    });

    it('detail modules have no toggle', async () => {
      const w = await mountPage({ ...detail, detailOf: 'h' });
      expect(w.find('[data-testid="tasks-enabled"]').exists()).toBe(false);
    });

    it('has a task rules tab, except on detail modules', async () => {
      const w = await mountPage();
      expect(w.find('[data-testid="tab-task-rules"]').text()).toContain(zhTW.taskRules.tab);
      const d = await mountPage({ ...detail, detailOf: 'h' });
      expect(d.find('[data-testid="tab-task-rules"]').exists()).toBe(false);
    });
  });

  it('extension module hides the title field and shows the host entity read-only', async () => {
    const w = await mountPage({ ...detail, titleFieldId: undefined, kind: 'extension', hostEntityKey: 'test.entity' });
    expect(w.find('[data-testid="title-field"]').exists()).toBe(false);
    const host = w.find('input[data-testid="host-entity"]').element as HTMLInputElement;
    expect(host.value).toBe('測試實體');
    expect(host.readOnly).toBe(true);
  });

  it('export template downloads the file and revokes the url after 1000 ms', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout'] });
    const w = await mountPage();
    const blob = new Blob(['{}']);
    api.exportTemplate.mockResolvedValue({ blob, fileName: 'm.template.json', warningCount: 0 });
    URL.createObjectURL = vi.fn(() => 'blob:x');
    URL.revokeObjectURL = vi.fn();
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {});
    (w.get('[data-testid="export-template"]').element as HTMLElement).click();
    await vi.waitFor(() => expect(click).toHaveBeenCalled());
    expect(api.exportTemplate).toHaveBeenCalledWith('m');
    expect(URL.revokeObjectURL).not.toHaveBeenCalled();
    vi.advanceTimersByTime(1000);
    expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:x');
    vi.useRealTimers();
    click.mockRestore();
  });
  describe('匯出範本補了繁中的名稱（#190）', () => {
    const find = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`);
    async function exportWith(warningCount: number) {
      const w = await mountPage();
      api.exportTemplate.mockResolvedValue({ blob: new Blob(['{}']), fileName: 'm.template.json', warningCount });
      URL.createObjectURL = vi.fn(() => 'blob:x');
      URL.revokeObjectURL = vi.fn();
      const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {});
      (w.get('[data-testid="export-template"]').element as HTMLElement).click();
      await flushPromises();
      expect(click).toHaveBeenCalled();
      click.mockRestore();
      return w;
    }
    afterEach(() => { document.body.innerHTML = ''; });

    it('下載後對話框依類別列出補值名稱，可關閉', async () => {
      api.getTemplateExportWarnings.mockResolvedValue({ warnings: ['a'], nameFills: [{ kind: 'Field', names: ['模組 / Ghi chú'] }], otherWarnings: [] });
      const w = await exportWith(1);
      expect(api.getTemplateExportWarnings).toHaveBeenCalledWith('m');
      expect(find('export-fill-kind')!.textContent!.trim()).toBe('欄位（1）');
      expect(find('export-fill-name')!.textContent!.trim()).toBe('模組 / Ghi chú');
      find('export-fill-close')!.click();
      await vi.waitFor(() => expect(find('export-fill-dialog')).toBeNull());
      w.unmount();
    });

    it('沒有警告：不取清單、不跳對話框', async () => {
      const w = await exportWith(0);
      expect(api.getTemplateExportWarnings).not.toHaveBeenCalled();
      expect(find('export-fill-dialog')).toBeNull();
      w.unmount();
    });

    it('只有其他警告（略過的設定寫在檔案裡）：不跳對話框', async () => {
      api.getTemplateExportWarnings.mockResolvedValue({ warnings: ['略過'], nameFills: [], otherWarnings: ['略過'] });
      const w = await exportWith(1);
      expect(find('export-fill-dialog')).toBeNull();
      w.unmount();
    });

    it('清單取不到：提示檔案已下載', async () => {
      api.getTemplateExportWarnings.mockRejectedValue(new Error('伺服器忙線'));
      const w = await mountPage();
      const notify = vi.spyOn(w.vm.$q, 'notify');
      api.exportTemplate.mockResolvedValue({ blob: new Blob(['{}']), fileName: 'm.template.json', warningCount: 1 });
      URL.createObjectURL = vi.fn(() => 'blob:x');
      const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {});
      (w.get('[data-testid="export-template"]').element as HTMLElement).click();
      await flushPromises();
      expect(notify.mock.calls).toEqual([[expect.objectContaining({ type: 'warning', message: '檔案已下載，但取不到匯出警告：伺服器忙線' })]]);
      click.mockRestore();
      w.unmount();
    });
  });

  describe('title template', () => {
    const f = (id: number, type: 'text' | 'integer' | 'enum', label: string) => ({
      id, key: `f_${id}`, type, label: { 'zh-TW': label }, blockId: 9, sequence: id, status: 'Active' as const, options: [],
      config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false },
    });
    const withFields = (titleTemplate?: string): ModuleDetail => ({
      ...detail, titleTemplate,
      blocks: [{ id: 9, label: { 'zh-TW': '區塊' }, sequence: 1, collapsed: false, columns: 2,
        fields: [f(5, 'text', '名稱'), f(6, 'text', '編號'), f(7, 'integer', '數量'), f(8, 'enum', '種類')] }],
    });
    const input = (w: Awaited<ReturnType<typeof mountPage>>) => w.find('input[data-testid="title-template"]');

    it('shows the template and a preview with field labels; other saves do not send it', async () => {
      const w = await mountPage(withFields('{6} {5}'));
      expect((input(w).element as HTMLInputElement).value).toBe('{6} {5}');
      expect(w.find('[data-testid="title-template-field"]').text()).toContain('標題會像：編號 名稱');
      w.getComponent(IconSelect).vm.$emit('update:modelValue', 'factory');
      await flushPromises();
      expect(api.patchModule).toHaveBeenLastCalledWith('m', { icon: 'factory' });
    });

    it('saves on change; blank clears it', async () => {
      const w = await mountPage(withFields());
      expect(w.find('[data-testid="title-template-field"]').text()).toContain(zhTW.designer.titleTemplateHint);
      await input(w).setValue(' {6}-{5} ');
      await input(w).trigger('change');
      await flushPromises();
      expect(api.patchModule).toHaveBeenLastCalledWith('m', { titleTemplate: '{6}-{5}' });
      const w2 = await mountPage(withFields('{6}'));
      await input(w2).setValue('  ');
      await input(w2).trigger('change');
      await flushPromises();
      expect(api.patchModule).toHaveBeenLastCalledWith('m', { titleTemplate: null });
    });

    it('insert field offers only text-like fields and adds {id} to the template', async () => {
      const w = await mountPage(withFields('{6}'));
      const el = w.get('[data-testid="title-template-insert"]').element;
      const select = w.findAllComponents(quasar.QSelect).find((c) => c.element.contains(el))!;
      const options = (select.props('options') as { value: number }[]).map((o) => o.value);
      expect(options).toEqual([5, 6, 8]);
      select.vm.$emit('update:modelValue', 5);
      await flushPromises();
      expect(api.patchModule).toHaveBeenLastCalledWith('m', { titleTemplate: '{6} {5}' });
    });

    // 上限由伺服器量（文字加上每個欄位算 1 字）：輸入框存的是欄位 Id，長度跟代號不同，不能在前端以字元數截斷
    it('does not cut the template at a raw character count', async () => {
      const long = 'x'.repeat(199) + '{6}';
      const w = await mountPage(withFields());
      expect(input(w).attributes('maxlength')).toBeUndefined();
      await input(w).setValue(long);
      await input(w).trigger('change');
      await flushPromises();
      expect(api.patchModule).toHaveBeenLastCalledWith('m', { titleTemplate: long });
    });

    it('shows the server error under the template', async () => {
      const w = await mountPage(withFields());
      api.patchModule.mockRejectedValue({ status: 400, errors: { titleTemplate: ['標題樣板的大括號沒有成對'] } });
      await input(w).setValue('{6');
      await input(w).trigger('change');
      await vi.waitFor(() => expect(w.find('[data-testid="title-template-field"]').text()).toContain('標題樣板的大括號沒有成對'));
    });

    it('an extension module has no title template', async () => {
      const w = await mountPage({ ...withFields(), titleFieldId: undefined, kind: 'extension', hostEntityKey: 'test.entity' });
      expect(input(w).exists()).toBe(false);
    });
  });

  describe('delete entry points', () => {
    const field = (id: number, status: 'Active' | 'Inactive') => ({
      id, key: `f_${id}`, type: 'text' as const, label: { 'zh-TW': `欄${id}` }, blockId: 9, sequence: id, status, options: [],
      config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false },
    });
    const withBlock = (status: ModuleDetail['status']): ModuleDetail => ({
      ...detail, status, blocks: [{ id: 9, label: { 'zh-TW': '區塊' }, sequence: 1, collapsed: false, columns: 2, fields: [field(1, 'Active'), field(2, 'Inactive')] }],
    });
    const q = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;

    it('an active module has no delete-module button; a draft or inactive one does', async () => {
      expect((await mountPage(withBlock('Active'))).find('[data-testid="delete-module"]').exists()).toBe(false);
      expect((await mountPage(withBlock('Inactive'))).find('[data-testid="delete-module"]').exists()).toBe(true);
      expect((await mountPage(withBlock('Draft'))).find('[data-testid="delete-module"]').exists()).toBe(true);
    });

    it('without the designer Delete permission no delete entry is shown at all', async () => {
      const w = await mountPage(withBlock('Draft'), false);
      expect(w.find('[data-testid="delete-module"]').exists()).toBe(false);
      expect(w.find('[data-testid="delete-block-9"]').exists()).toBe(false);
      expect(w.find('[data-testid="delete-field-2"]').exists()).toBe(false);
    });

    it('click a field row opens the field editor; the delete button on the row does not', async () => {
      api.deleteCheck.mockResolvedValue({ canDelete: true, blockers: [], purge: { records: 0, indexRows: 0, historyRows: 0 } });
      const w = await mountPage(withBlock('Draft'));
      const dialog = () => w.getComponent(FieldEditorDialog).props('modelValue');
      expect(w.get('[data-testid="field-1"]').classes()).toContain('q-item--clickable');
      expect(w.find('[data-testid="field-edit-1"]').exists()).toBe(false);
      await w.get('[data-testid="delete-field-2"]').trigger('click');
      await flushPromises();
      expect(dialog()).toBe(false);
      await w.get('[data-testid="field-1"]').trigger('click');
      await flushPromises();
      expect(dialog()).toBe(true);
      w.unmount();
    });

    it('without designer.edit the field row is not clickable and does not open the editor', async () => {
      const w = await mountPage(withBlock('Draft'), true, true, false);
      const row = w.get('[data-testid="field-1"]');
      expect(row.classes()).not.toContain('q-item--clickable');
      await row.trigger('click');
      await flushPromises();
      expect(w.getComponent(FieldEditorDialog).props('modelValue')).toBe(false);
      w.unmount();
    });

    it('only inactive fields get a delete button; clicking it runs the field delete check', async () => {
      api.deleteCheck.mockResolvedValue({ canDelete: true, blockers: [], purge: { records: 0, indexRows: 0, historyRows: 0 } });
      const w = await mountPage(withBlock('Draft'));
      expect(w.find('[data-testid="delete-field-1"]').exists()).toBe(false);
      await w.get('[data-testid="delete-field-2"]').trigger('click');
      await flushPromises();
      expect(api.deleteCheck).toHaveBeenCalledWith({ kind: 'field', id: 2 });
      expect(q('delete-dialog')).not.toBeNull();
      w.unmount();
    });

    it('the block row delete button runs the block delete check; the module button the module one', async () => {
      api.deleteCheck.mockResolvedValue({ canDelete: false, blockers: [], purge: { records: 0, indexRows: 0, historyRows: 0 } });
      const w = await mountPage(withBlock('Draft'));
      await w.get('[data-testid="delete-block-9"]').trigger('click');
      await flushPromises();
      expect(api.deleteCheck).toHaveBeenCalledWith({ kind: 'block', id: 9 });
      w.unmount();
      const w2 = await mountPage(withBlock('Draft'));
      await w2.get('[data-testid="delete-module"]').trigger('click');
      await flushPromises();
      expect(api.deleteCheck).toHaveBeenCalledWith({ kind: 'module', key: 'm' });
      w2.unmount();
    });
  });

  describe('欄位分頁依設計器權限藏操作（U62，#38）', () => {
    const field = (id: number, status: 'Active' | 'Inactive') => ({
      id, key: `f_${id}`, type: 'text' as const, label: { 'zh-TW': `欄${id}` }, blockId: 9, sequence: id, status, options: [],
      config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false },
    });
    const d: ModuleDetail = {
      ...detail, status: 'Draft', blocks: [{ id: 9, label: { 'zh-TW': '區塊' }, sequence: 1, collapsed: false, columns: 2, fields: [field(1, 'Active'), field(2, 'Inactive')] }],
    };
    const ui = zhTW.designer;
    // 依權限分組的入口：新增看 designer.add，其餘看 designer.edit
    const addEntries = ['[data-testid="add-block"]', '[data-testid="add-field"]'];
    const editEntries = [ui.editBlock, ui.moveUp, ui.moveDown].map((x) => `[title="${x}"]`);
    const buttonTexts = (w: Awaited<ReturnType<typeof mountPage>>) => w.findAll('[data-testid^="field-"] .q-btn').map((b) => b.text());

    it.each([
      { name: '只有讀取權', add: false, edit: false },
      { name: '只有新增權', add: true, edit: false },
      { name: '只有修改權', add: false, edit: true },
      { name: '新增與修改權', add: true, edit: true },
    ])('$name', async ({ add, edit }) => {
      const w = await mountPage(d, false, true, edit, '/m/m', { canAdd: add });
      for (const s of addEntries) expect(w.find(s).exists(), s).toBe(add);
      for (const s of editEntries) expect(w.find(s).exists(), s).toBe(edit);
      for (const label of [ui.deactivate, ui.reactivate]) expect(buttonTexts(w).includes(label), label).toBe(edit);
      w.unmount();
    });

    describe('手機寬度（列動作收在「⋮」）', () => {
      const resize = async (width: number) => {
        window.innerWidth = width;
        window.dispatchEvent(new Event('resize'));
        await new Promise((r) => setTimeout(r, 80));
        await flushPromises();
      };
      afterEach(async () => { await resize(1024); document.body.innerHTML = ''; });
      const menuTexts = async (w: Awaited<ReturnType<typeof mountPage>>, id: number) => {
        await w.get(`[data-testid="field-more-${id}"]`).trigger('click');
        await flushPromises();
        return Array.from(document.body.querySelectorAll('.q-menu .q-item')).map((x) => x.textContent?.trim());
      };

      it('沒有任何可做的動作時不顯示「⋮」', async () => {
        await resize(390);
        const w = await mountPage(d, false, true, false, '/m/m', { canAdd: false });
        expect(w.find('[data-testid="field-1"]').exists()).toBe(true);
        expect(w.find('[data-testid^="field-more-"]').exists()).toBe(false);
        w.unmount();
      });

      it('只有刪除權：停用欄位的選單只有刪除，啟用欄位沒有「⋮」', async () => {
        await resize(390);
        const w = await mountPage(d, true, true, false, '/m/m', { canAdd: false });
        expect(w.find('[data-testid="field-more-1"]').exists()).toBe(false);
        expect(await menuTexts(w, 2)).toEqual([ui.delete.action]);
        w.unmount();
      });

      it('有修改權：選單有上移、下移、啟用', async () => {
        await resize(390);
        const w = await mountPage(d, false);
        expect(await menuTexts(w, 2)).toEqual([ui.moveUp, ui.moveDown, ui.reactivate]);
        w.unmount();
      });
    });
  });

  describe('區塊欄數依政策（A25）', () => {
    const withColumns = (columns: number): ModuleDetail => ({
      ...detail, status: 'Draft', blocks: [{ id: 9, label: { 'zh-TW': '區塊' }, sequence: 1, collapsed: false, columns, fields: [] }],
    });
    const policies = (maxColumns: number) => api.getEffectivePolicies.mockResolvedValue({ locales: [], moduleKey: 'm', values: { 'form.maxColumns': maxColumns } });
    const columnButtons = () => Array.from(document.body.querySelectorAll('[data-testid="block-columns"] .q-btn')) as HTMLElement[];
    async function openEdit(w: Awaited<ReturnType<typeof mountPage>>) {
      await w.get(`[title="${zhTW.designer.editBlock}"]`).trigger('click');
      await flushPromises();
    }

    it('欄數選項依上限', async () => {
      policies(3);
      const w = await mountPage(withColumns(2));
      await openEdit(w);
      expect(columnButtons().map((b) => b.textContent?.trim())).toEqual(['1', '2', '3']);
      w.unmount();
    });

    it('既有欄數超過上限時仍顯示現值', async () => {
      policies(2);
      const w = await mountPage(withColumns(4));
      await openEdit(w);
      const buttons = columnButtons();
      expect(buttons.map((b) => b.textContent?.trim())).toEqual(['1', '2', '3', '4']);
      expect(buttons[3]!.getAttribute('aria-pressed')).toBe('true');
      w.unmount();
    });

    it('上限調低後選了較小的欄數，選項仍保留開啟時的現值，儲存前能改回', async () => {
      policies(2);
      const w = await mountPage(withColumns(4));
      await openEdit(w);
      columnButtons()[1]!.click();
      await flushPromises();
      const buttons = columnButtons();
      expect(buttons.map((b) => b.textContent?.trim())).toEqual(['1', '2', '3', '4']);
      expect(buttons[1]!.getAttribute('aria-pressed')).toBe('true');
      buttons[3]!.click();
      await flushPromises();
      expect(columnButtons()[3]!.getAttribute('aria-pressed')).toBe('true');
      w.unmount();
    });

    it('新增區塊不送欄數；生效值還沒回來時新增區塊鈕仍可按', async () => {
      api.getEffectivePolicies.mockReturnValue(new Promise(() => {}));
      api.addBlock.mockResolvedValue({} as never);
      const w = await mountPage(withColumns(2));
      const add = w.get('[data-testid="add-block"]');
      expect(add.attributes('disabled')).toBeUndefined();
      await add.trigger('click');
      await flushPromises();
      expect(document.body.querySelector('[data-testid="block-columns"]')).toBeNull();
      const input = document.body.querySelector('.q-dialog input') as HTMLInputElement;
      input.value = '新區塊';
      input.dispatchEvent(new Event('input'));
      await flushPromises();
      const save = Array.from(document.body.querySelectorAll('.q-dialog .q-btn')).find((b) => b.textContent?.includes(zhTW.designer.save)) as HTMLElement;
      save.click();
      await flushPromises();
      expect(api.addBlock).toHaveBeenCalledWith('m', expect.objectContaining({ 'zh-TW': '新區塊' }));
      expect(api.addBlock.mock.calls[0]).toHaveLength(2);
      w.unmount();
    });
  });

  describe('分頁用途說明（ux1 #140）', () => {
    it('分頁列下方一行寫目前分頁做什麼，切分頁跟著換', async () => {
      api.getEvents.mockResolvedValue([]);
      api.getChecks.mockResolvedValue([]);
      api.getLedger.mockRejectedValue({ status: 404 });
      api.getWorkflow.mockRejectedValue({ status: 404 });
      api.getApprovalFlows.mockResolvedValue([]);
      api.getModules.mockResolvedValue([]);
      api.getTaskRules.mockResolvedValue([]);
      const w = await mountPage();
      const purpose = () => w.get('[data-testid="tab-purpose"]');
      expect(purpose().text()).toBe(zhTW.designer.tabPurpose.fields);
      expect(purpose().classes()).toEqual(expect.arrayContaining(['text-caption', 'text-muted']));
      const tabs = w.findAllComponents(quasar.QTab);
      expect(tabs).toHaveLength(12);
      for (const tab of tabs) {
        const name = tab.props('name') as keyof typeof zhTW.designer.tabPurpose;
        await tab.trigger('click');
        await flushPromises();
        expect(zhTW.designer.tabPurpose[name], name).toBeTruthy();
        expect(purpose().text()).toBe(zhTW.designer.tabPurpose[name]);
      }
      w.unmount();
    });

    it('分頁列箭頭放在外側、手機也顯示', async () => {
      const w = await mountPage();
      const tabs = w.getComponent(quasar.QTabs);
      expect(tabs.props('outsideArrows')).toBe(true);
      expect(tabs.props('mobileArrows')).toBe(true);
      w.unmount();
    });
  });

  describe('模組設定收起（ux1 #140）', () => {
    const settings = (w: Awaited<ReturnType<typeof mountPage>>) => w.get('[data-testid="module-settings"]');

    it('預設收起，七項設定都在裡面，摘要寫目前圖示與選單分區', async () => {
      const w = await mountPage({ ...detail, icon: 'local_shipping', section: { 'zh-TW': '銷售' } });
      const box = settings(w);
      expect((box.get('.q-expansion-item__content').element as HTMLElement).style.display).toBe('none');
      for (const id of ['module-name', 'icon-select', 'title-field', 'tasks-enabled', 'module-section', 'title-template', 'title-template-insert']) {
        expect(box.find(`.q-expansion-item__content [data-testid="${id}"]`).exists(), id).toBe(true);
      }
      const summary = box.get('[data-testid="module-settings-summary"]');
      expect(summary.text()).toContain(zhTW.designer.icons.local_shipping);
      expect(summary.text()).toContain('銷售');
      expect(summary.findComponent(quasar.QIcon).props('name')).toBe('local_shipping');
      w.unmount();
    });

    it('展開不記憶：重新進頁還是收起', async () => {
      const w = await mountPage();
      await settings(w).get('.q-item').trigger('click');
      await flushPromises();
      expect((settings(w).get('.q-expansion-item__content').element as HTMLElement).style.display).toBe('');
      w.unmount();
      const again = await mountPage();
      expect((settings(again).get('.q-expansion-item__content').element as HTMLElement).style.display).toBe('none');
      again.unmount();
    });
  });

  describe('模組改名（#155）', () => {
    const other = (p: Record<string, unknown> = {}) => ({ id: 2, key: 'inv-ship', programCode: 'P', name: { 'zh-TW': '出貨單' }, status: 'Active', version: 1, ...p });
    const self = (d: ModuleDetail) => ({ id: d.id, key: d.key, programCode: d.programCode, name: d.name, status: d.status, version: d.version, detailOf: d.detailOf });
    const warning = {
      type: 'warning', message: zhTW.designer.duplicateName.replace('{name}', '出貨單'), attrs: { 'data-testid': 'module-name-duplicate-hint' },
    };
    async function mountRename(others: unknown[] = [other()], d: ModuleDetail = detail, canEdit = true) {
      api.getModules.mockResolvedValue([self(d), ...others] as never);
      const w = await mountPage(d, true, true, canEdit);
      const notify = vi.spyOn(w.vm.$q, 'notify');
      const field = w.get('[data-testid="module-name"]');
      const zh = field.get('[data-testid="i18n-zh-TW"] input');
      return { w, notify, field, zh };
    }
    async function type(input: Awaited<ReturnType<typeof mountRename>>['zh'], value: string) {
      await input.setValue(value); // setValue 本身就送 input 與 change，不另外 trigger
      await flushPromises();
    }

    it('模組設定有多語名稱欄位，離開欄位即存；頁首標題跟著更新', async () => {
      const { w, field, zh } = await mountRename();
      expect(w.find('.q-expansion-item__content [data-testid="module-name"]').exists()).toBe(true);
      expect((zh.element as HTMLInputElement).value).toBe('模組');
      expect(zh.attributes('maxlength')).toBeUndefined();
      expect(field.text()).toContain(`${zhTW.designer.name} (zh-TW) *`);
      api.patchModule.mockImplementation(async (_k, body) => {
        api.getModule.mockResolvedValue({ ...detail, name: body.name! });
        return {} as never;
      });
      await type(zh, '  進貨單 ');
      expect(api.patchModule).toHaveBeenCalledTimes(1);
      expect(api.patchModule).toHaveBeenCalledWith('m', { name: { 'zh-TW': '進貨單' } });
      expect(w.get('.text-h6').text()).toContain('進貨單');
      w.unmount();
    });

    it.each([['Active'], ['Inactive'], ['Closed']])('改成和 %s 的模組同名：照樣存檔並提示', async (status) => {
      const { w, notify, zh } = await mountRename([other({ status })]);
      await type(zh, '出貨單');
      expect(api.patchModule).toHaveBeenCalledWith('m', expect.objectContaining({ name: { 'zh-TW': '出貨單' } }));
      expect(notify).toHaveBeenCalledWith(expect.objectContaining(warning));
      w.unmount();
    });

    it.each([
      ['不同名', { name: { 'zh-TW': '進貨單' } }],
      ['對方是明細模組', { detailOf: 'po' }],
      ['對方是草稿', { status: 'Draft' }],
    ])('%s：存檔、不提示', async (_label, patch) => {
      const { w, notify, zh } = await mountRename([other(patch)]);
      await type(zh, '出貨單');
      expect(api.patchModule).toHaveBeenCalledTimes(1);
      expect(notify).not.toHaveBeenCalled();
      w.unmount();
    });

    it('比對不算自己：繁中沒改、只加其他語系不提示', async () => {
      const { w, notify, field } = await mountRename();
      await field.get('.q-expansion-item .q-item').trigger('click');
      await flushPromises();
      await type(field.get('input[data-testid="i18n-en-US"]') as never, 'Module');
      expect(api.patchModule).toHaveBeenCalledWith('m', expect.objectContaining({ name: { 'zh-TW': '模組', 'en-US': 'Module' } }));
      expect(notify).not.toHaveBeenCalled();
      w.unmount();
    });

    it('只改其他語系、繁中本來就撞名：沿用新增時的判斷，照樣提示', async () => {
      const { w, notify, field } = await mountRename([other()], { ...detail, name: { 'zh-TW': '出貨單' } });
      await field.get('.q-expansion-item .q-item').trigger('click');
      await flushPromises();
      await type(field.get('input[data-testid="i18n-en-US"]') as never, 'Shipment');
      expect(api.patchModule).toHaveBeenCalledTimes(1);
      expect(notify).toHaveBeenCalledWith(expect.objectContaining(warning));
      w.unmount();
    });

    it.each([['明細模組', { detailOf: 'po' }], ['擴充模組', { kind: 'extension' as const }]])('%s改成同名一樣提示', async (_label, patch) => {
      const { w, notify, zh } = await mountRename([other()], { ...detail, ...patch });
      await type(zh, '出貨單');
      expect(notify).toHaveBeenCalledWith(expect.objectContaining(warning));
      w.unmount();
    });

    it('名稱沒變（含只多了前後空白）：不送出、不提示', async () => {
      const { w, notify, zh } = await mountRename([other()], { ...detail, name: { 'zh-TW': '出貨單' } });
      await type(zh, ' 出貨單 ');
      expect((zh.element as HTMLInputElement).value).toBe('出貨單');
      expect(api.patchModule).not.toHaveBeenCalled();
      expect(notify).not.toHaveBeenCalled();
      w.unmount();
    });

    it('清空必填語系：欄位下提示、不送出；沒動過、缺必填語系的舊名稱不先擋', async () => {
      const { w, field, zh } = await mountRename();
      await type(zh, '');
      expect(field.text()).toContain(zhTW.designer.localeRequired.replace('{locale}', 'zh-TW'));
      expect(api.patchModule).not.toHaveBeenCalled();
      w.unmount();
      const old = await mountRename([], { ...detail, name: { 'en-US': 'Legacy' } });
      await type(old.zh, '');
      expect(old.field.text()).not.toContain(zhTW.designer.localeRequired.replace('{locale}', 'zh-TW'));
      expect(api.patchModule).not.toHaveBeenCalled();
      old.w.unmount();
    });

    it('後端擋下：訊息顯示在名稱欄位下，不提示撞名', async () => {
      const { w, notify, field, zh } = await mountRename();
      api.patchModule.mockRejectedValue({ status: 400, errors: { name: ['名稱必須有英文'] } });
      await type(zh, '出貨單');
      await vi.waitFor(() => expect(field.text()).toContain('名稱必須有英文'));
      expect(notify).not.toHaveBeenCalled();
      w.unmount();
    });

    it('沒有設計器修改權限：名稱停用', async () => {
      const { w, field, zh } = await mountRename([], detail, false);
      expect((zh.element as HTMLInputElement).disabled).toBe(true);
      await field.get('.q-expansion-item .q-item').trigger('click');
      await flushPromises();
      expect((field.get('input[data-testid="i18n-en-US"]').element as HTMLInputElement).disabled).toBe(true);
      w.unmount();
    });
  });

  describe('連續存模組設定：每次只送改到的那一欄（#155、#162）', () => {
    type Page = Awaited<ReturnType<typeof mountPage>>;
    const input = (w: Page, testid: string) => w.get(`[data-testid="${testid}"] [data-testid="i18n-zh-TW"] input`);
    async function type(el: ReturnType<typeof input>, value: string) {
      await el.setValue(value);
      await flushPromises();
    }
    async function toggleTasks(w: Page, on = false) {
      w.findComponent<typeof quasar.QToggle>('[data-testid="tasks-enabled"]').vm.$emit('update:modelValue', on);
      await flushPromises();
    }
    // 第一次讀到模組之後，重抓一直不回來：快取停在舊值
    async function mountStale(d: ModuleDetail = detail) {
      api.getModules.mockResolvedValue([{ id: 2, key: 'inv-ship', programCode: 'P', name: { 'zh-TW': '出貨單' }, status: 'Active', version: 1 }] as never);
      const w = await mountPage(d);
      api.getModule.mockReturnValue(new Promise(() => {}));
      return { w, notify: vi.spyOn(w.vm.$q, 'notify') };
    }
    const bodies = () => api.patchModule.mock.calls.map((c) => c[1]);
    const duplicateHint = expect.objectContaining({ attrs: { 'data-testid': 'module-name-duplicate-hint' } });

    it('改名後清單還沒重抓就切任務開關：第二次不帶名稱，撞名提示照跳', async () => {
      const { w, notify } = await mountStale();
      await type(input(w, 'module-name'), '出貨單');
      await toggleTasks(w);
      expect(bodies()[1]).toEqual({ tasksEnabled: false });
      expect(notify).toHaveBeenCalledWith(duplicateHint);
      w.unmount();
    });

    it('改名還在送出中就切開關：排在後面送，撞名提示照跳', async () => {
      const { w, notify } = await mountStale();
      let finish!: () => void;
      api.patchModule.mockImplementationOnce(() => new Promise((r) => { finish = () => r({} as never); }));
      await type(input(w, 'module-name'), '出貨單');
      await toggleTasks(w);
      expect(api.patchModule).toHaveBeenCalledTimes(1);
      expect(notify).not.toHaveBeenCalled();
      finish();
      await flushPromises();
      expect(bodies()[1]).toEqual({ tasksEnabled: false });
      expect(notify).toHaveBeenCalledWith(duplicateHint);
      w.unmount();
    });

    it('改名被後端擋：排在後面的照送，名稱欄位照樣顯示錯誤、不提示撞名', async () => {
      const { w, notify } = await mountStale();
      let reject!: () => void;
      api.patchModule.mockImplementationOnce(() => new Promise((_r, j) => { reject = () => j({ status: 400, errors: { name: ['名稱必須有英文'] } }); }));
      await type(input(w, 'module-name'), '出貨單');
      await toggleTasks(w);
      reject();
      await flushPromises();
      expect(bodies()[1]).toEqual({ tasksEnabled: false });
      expect(w.get('[data-testid="module-name"]').text()).toContain('名稱必須有英文');
      expect(notify).not.toHaveBeenCalledWith(duplicateHint);
      w.unmount();
    });

    it('改名後重抓前又改回原名：照樣送出原名', async () => {
      const { w } = await mountStale();
      await type(input(w, 'module-name'), '新名');
      await type(input(w, 'module-name'), '模組');
      expect(bodies().map((b) => b.name)).toEqual([{ 'zh-TW': '新名' }, { 'zh-TW': '模組' }]);
      w.unmount();
    });

    it('分區：清掉送 null，清掉後再清不重送；改回原值照樣送', async () => {
      const { w } = await mountStale();
      await type(input(w, 'module-section'), '銷售');
      w.getComponent(IconSelect).vm.$emit('update:modelValue', 'factory');
      await flushPromises();
      await type(input(w, 'module-section'), '');
      await type(input(w, 'module-section'), ' ');
      await type(input(w, 'module-section'), 's');
      expect(bodies()).toEqual([{ section: { 'zh-TW': '銷售' } }, { icon: 'factory' }, { section: null }, { section: { 'zh-TW': 's' } }]);
      w.unmount();
    });

    it('標題樣板與標題欄位各送各的；清掉的樣板再清不重送、改回原值照樣送', async () => {
      const { w } = await mountStale({ ...detail, titleTemplate: '{5}' });
      const template = () => w.get('input[data-testid="title-template"]');
      async function setTemplate(v: string) {
        await template().setValue(v);
        await template().trigger('change');
        await flushPromises();
      }
      await setTemplate('{5}-{6}');
      const el = w.get('[data-testid="title-field"]').element;
      w.findAllComponents(quasar.QSelect).find((c) => c.element.contains(el))!.vm.$emit('update:modelValue', 6);
      await flushPromises();
      await setTemplate('');
      await setTemplate(' ');
      await setTemplate('{5}');
      expect(bodies()).toEqual([{ titleTemplate: '{5}-{6}' }, { titleFieldId: 6 }, { titleTemplate: null }, { titleTemplate: '{5}' }]);
      w.unmount();
    });

    it('重抓回來後以伺服器的值判斷有沒有變，別的存檔不帶舊值', async () => {
      const { w } = await mountStale();
      api.getModule.mockResolvedValue({ ...detail, name: { 'zh-TW': '別人改的' } });
      await type(input(w, 'module-name'), '我改的');
      await toggleTasks(w);
      expect(bodies()[1]).toEqual({ tasksEnabled: false });
      expect((input(w, 'module-name').element as HTMLInputElement).value).toBe('別人改的');
      w.unmount();
    });
  });

  describe('改名的晚到結果（#155 審查）', () => {
    type Page = Awaited<ReturnType<typeof mountPage>>;
    const others = [{ id: 2, key: 'inv-ship', programCode: 'P', name: { 'zh-TW': '出貨單', 'en-US': 'Shipment' }, status: 'Active', version: 1 }];
    const zh = (w: Page) => w.get('[data-testid="module-name"] [data-testid="i18n-zh-TW"] input');
    const en = (w: Page) => w.get('[data-testid="module-name"] input[data-testid="i18n-en-US"]');
    const value = (el: ReturnType<typeof zh>) => (el.element as HTMLInputElement).value;
    const openOthers = async (w: Page) => {
      await w.get('[data-testid="module-name"] .q-expansion-item .q-item').trigger('click');
      await flushPromises();
    };
    async function type(el: ReturnType<typeof zh>, v: string) {
      await el.setValue(v);
      await flushPromises();
    }
    // 打字但還沒離開欄位：只送 input，不送 change
    async function typeOnly(el: ReturnType<typeof zh>, v: string) {
      (el.element as HTMLInputElement).value = v;
      await el.trigger('input');
      await flushPromises();
    }
    function deferred<T>() {
      let resolve!: (v: T) => void;
      let reject!: (e: unknown) => void;
      const promise = new Promise<T>((r, j) => { resolve = r; reject = j; });
      return { promise, resolve, reject };
    }
    const nameRejected = { status: 400, errors: { name: ['名稱必須有英文'] } };
    const duplicateHint = (message: unknown = expect.any(String)) =>
      expect.objectContaining({ message, attrs: { 'data-testid': 'module-name-duplicate-hint' } });
    const bodies = () => api.patchModule.mock.calls.map((c) => c[1]);

    it('重抓回來時還沒離開欄位的輸入保留，離開後一起送出', async () => {
      api.getModules.mockResolvedValue([]);
      const w = await mountPage();
      const refetch = deferred<ModuleDetail>();
      api.getModule.mockReturnValue(refetch.promise);
      await openOthers(w);
      await type(zh(w), '新名');
      await typeOnly(en(w), 'Draft');
      refetch.resolve({ ...detail, name: { 'zh-TW': '新名' } });
      await flushPromises();
      expect(w.get('.text-h6').text()).toContain('新名');
      expect(value(en(w))).toBe('Draft');
      await en(w).trigger('change');
      await flushPromises();
      expect(bodies().at(-1)!.name).toEqual({ 'zh-TW': '新名', 'en-US': 'Draft' });
      w.unmount();
    });

    it('沒有未提交編輯的語系照樣跟著伺服器更新', async () => {
      api.getModules.mockResolvedValue([]);
      const w = await mountPage({ ...detail, name: { 'zh-TW': '模組', 'en-US': 'Module' } });
      await openOthers(w);
      api.getModule.mockResolvedValue({ ...detail, name: { 'zh-TW': '模組', 'en-US': 'Changed elsewhere' } });
      await typeOnly(zh(w), '打到一半');
      w.getComponent(IconSelect).vm.$emit('update:modelValue', 'factory');
      await flushPromises();
      expect(value(zh(w))).toBe('打到一半');
      expect(value(en(w))).toBe('Changed elsewhere');
      w.unmount();
    });

    it('模組清單還沒回來就存好：不擋存檔，清單回來後照樣提示', async () => {
      const list = deferred<never>();
      api.getModules.mockReturnValue(list.promise);
      const w = await mountPage();
      const notify = vi.spyOn(w.vm.$q, 'notify');
      await type(zh(w), '出貨單');
      expect(api.patchModule).toHaveBeenCalledTimes(1);
      expect(notify).not.toHaveBeenCalled();
      list.resolve(others as never);
      await flushPromises();
      expect(notify).toHaveBeenCalledWith(duplicateHint(zhTW.designer.duplicateName.replace('{name}', '出貨單')));
      w.unmount();
    });

    it('先改成同名、清單還沒回來就再改成不同名：不跳舊名稱的撞名提示', async () => {
      const slowList = deferred<never>();
      api.getModules.mockReturnValueOnce(slowList.promise).mockResolvedValue(others as never);
      const w = await mountPage();
      const notify = vi.spyOn(w.vm.$q, 'notify');
      await type(zh(w), '出貨單');
      await type(zh(w), '不撞名的名稱');
      expect(bodies().at(-1)!.name).toEqual({ 'zh-TW': '不撞名的名稱' });
      slowList.resolve(others as never);
      await flushPromises();
      expect(notify).not.toHaveBeenCalledWith(duplicateHint());
      w.unmount();
    });

    it('先送的改名晚回欄位錯誤、後送的成功：欄位不顯示錯誤', async () => {
      api.getModules.mockResolvedValue([]);
      const w = await mountPage();
      const first = deferred<never>();
      api.patchModule.mockReturnValueOnce(first.promise);
      await type(zh(w), '甲');
      await type(zh(w), '乙');
      first.reject(nameRejected);
      await flushPromises();
      expect(bodies().map((b) => b.name)).toEqual([{ 'zh-TW': '甲' }, { 'zh-TW': '乙' }]);
      expect(w.get('[data-testid="module-name"]').text()).not.toContain('名稱必須有英文');
      w.unmount();
    });

    it('介面語系是英文時，英文名稱同名也提示', async () => {
      api.getModules.mockResolvedValue(others as never);
      const w = await mountPage(detail, true, true, true, '/m/m', { locale: 'en-US' });
      const notify = vi.spyOn(w.vm.$q, 'notify');
      await openOthers(w);
      await type(en(w), 'Shipment');
      expect(notify).toHaveBeenCalledWith(duplicateHint(enUS.designer.duplicateName.replace('{name}', 'Shipment')));
      w.unmount();
    });

    it('提交後又改回原名、還沒離開欄位：較早那次的重抓回來不蓋掉', async () => {
      api.getModules.mockResolvedValue([]);
      const w = await mountPage();
      const refetch = deferred<ModuleDetail>();
      api.getModule.mockReturnValue(refetch.promise);
      await type(zh(w), '新名');
      await typeOnly(zh(w), '模組');
      refetch.resolve({ ...detail, name: { 'zh-TW': '新名' } });
      await flushPromises();
      expect(w.get('.text-h6').text()).toContain('新名');
      expect(value(zh(w))).toBe('模組');
      await zh(w).trigger('change');
      await flushPromises();
      expect(bodies().at(-1)!.name).toEqual({ 'zh-TW': '模組' });
      w.unmount();
    });

    it('改名被擋後，別的存檔引發重抓不吃掉打過的名稱', async () => {
      api.getModules.mockResolvedValue([]);
      const w = await mountPage();
      api.patchModule.mockRejectedValueOnce(nameRejected);
      await type(zh(w), '被擋的名字');
      api.getModule.mockResolvedValue({ ...detail, icon: 'factory' });
      w.getComponent(IconSelect).vm.$emit('update:modelValue', 'factory');
      await flushPromises();
      expect(value(zh(w))).toBe('被擋的名字');
      w.unmount();
    });

    it('快取裡是舊清單、伺服器已經有同名：照樣提示', async () => {
      const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
      client.setQueryData(['modules'], []);
      const list = deferred<never>(); // 向伺服器要清單還沒回來，這時快取裡只有舊的
      api.getModules.mockReturnValue(list.promise);
      const w = await mountPage(detail, true, true, true, '/m/m', { client });
      const notify = vi.spyOn(w.vm.$q, 'notify');
      await type(zh(w), '出貨單');
      expect(api.patchModule).toHaveBeenCalledTimes(1);
      list.resolve(others as never);
      await flushPromises();
      expect(notify).toHaveBeenCalledWith(duplicateHint(zhTW.designer.duplicateName.replace('{name}', '出貨單')));
      w.unmount();
    });

    async function queueTwoThenLeave() {
      api.getModules.mockResolvedValue([]);
      const w = await mountPage();
      const slow = deferred<never>();
      api.patchModule.mockReturnValueOnce(slow.promise);
      w.getComponent(IconSelect).vm.$emit('update:modelValue', 'factory');
      await flushPromises();
      await type(zh(w), '排隊中');
      w.unmount();
      return slow;
    }

    it('離頁不丟掉已提交、還在排隊的存檔', async () => {
      const slow = await queueTwoThenLeave();
      slow.resolve({} as never);
      await flushPromises();
      expect(bodies()).toHaveLength(2);
      expect(bodies()[1]!.name).toEqual({ 'zh-TW': '排隊中' });
    });

    it.each([['登出', ''], ['換人登入', 'bob']])('%s後，前一個使用者排隊中的存檔不送出', async (_label, next) => {
      const slow = await queueTwoThenLeave();
      useIdentityStore(lastPinia).setSession(next);
      slow.resolve({} as never);
      await flushPromises();
      expect(bodies()).toHaveLength(1);
    });

    it.each([['前一筆成功', true], ['前一筆 401', false]])('#623：登出後同一個帳號重新登入（%s），上一次登入排隊中的存檔不送出；這次登入的照送', async (_label, ok) => {
      const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
      api.getModules.mockResolvedValue([]);
      const old = await mountPage(detail, true, true, true, '/m/m', { client });
      const slow = deferred<never>();
      api.patchModule.mockReturnValueOnce(slow.promise);
      old.getComponent(IconSelect).vm.$emit('update:modelValue', 'factory');
      await flushPromises();
      await type(zh(old), '上一次登入排隊中');
      old.unmount();
      const before = useIdentityStore(lastPinia);
      before.clear();
      before.setSession('amy');
      const again = await mountPage(detail, true, true, true, '/m/m', { client });
      await type(zh(again), '這次登入');
      if (ok) slow.resolve({} as never); else slow.reject({ status: 401 });
      await flushPromises();
      expect(bodies().map((b) => b.name)).toEqual([undefined, { 'zh-TW': '這次登入' }]);
      again.unmount();
    });

    // 前一筆 401 會清掉「目前的登入」是 http 層的事（另開票），這裡只看排隊中的存檔
    it('第二輪建議 2：登出再登入後被略過的存檔，不重抓這次登入的查詢', async () => {
      const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
      api.getModules.mockResolvedValue([]);
      const old = await mountPage(detail, true, true, true, '/m/m', { client });
      const slow = deferred<never>();
      api.patchModule.mockReturnValueOnce(slow.promise);
      old.getComponent(IconSelect).vm.$emit('update:modelValue', 'factory');
      await flushPromises();
      await type(zh(old), '上一次登入排隊中');
      old.unmount();
      const before = useIdentityStore(lastPinia);
      before.clear();
      before.setSession('amy');
      const again = await mountPage(detail, true, true, true, '/m/m', { client });
      for (const key of ['schema', 'views', 'menu', 'modules']) client.setQueryData([key, ...(key === 'views' ? ['m'] : [])], []);
      api.getModule.mockClear();
      slow.reject({ status: 500 }); // 送出去的那筆沒成功，沒有東西要重抓
      await flushPromises();
      expect(bodies()).toHaveLength(1);
      expect(api.getModule).not.toHaveBeenCalled();
      for (const key of [['module', 'm'], ['schema'], ['views', 'm'], ['menu'], ['modules']]) expect(client.getQueryState(key)?.isInvalidated, key[0]).toBe(false);
      again.unmount();
    });

    it('離頁後改名才失敗：欄位已經不在，改用通知講出原因', async () => {
      api.getModules.mockResolvedValue([]);
      const w = await mountPage();
      const slow = deferred<never>();
      api.patchModule.mockReturnValueOnce(slow.promise);
      const notify = vi.spyOn(w.vm.$q, 'notify');
      await type(zh(w), '甲');
      w.unmount();
      slow.reject(nameRejected);
      await flushPromises();
      expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'negative', message: '「模組」的變更沒有儲存', caption: expect.stringContaining('名稱必須有英文') }));
    });
  });

  describe('離頁重入與逾時（#162）', () => {
    const zh = (w: Awaited<ReturnType<typeof mountPage>>) => w.get('[data-testid="module-name"] [data-testid="i18n-zh-TW"] input');
    async function type(w: Awaited<ReturnType<typeof mountPage>>, v: string) {
      await zh(w).setValue(v);
      await flushPromises();
    }
    function deferred() {
      let resolve!: () => void;
      let reject!: (e: unknown) => void;
      const promise = new Promise<never>((r, j) => { resolve = () => r(undefined as never); reject = j; });
      return { promise, resolve, reject };
    }
    const bodies = () => api.patchModule.mock.calls.map((c) => c[1]);
    const newClient = () => new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const timedOut = { status: 0, code: 'timeout', message: zhTW.common.networkError };
    const uncertain = {
      type: 'warning', message: zhTW.designer.saveUncertain, multiLine: true, attrs: { 'data-testid': 'module-save-uncertain' },
    };

    // MSC-08
    it('離頁再進來：新頁面的存檔排在舊頁面還沒送完的後面', async () => {
      api.getModules.mockResolvedValue([]);
      const client = newClient();
      const old = await mountPage(detail, true, true, true, '/m/m', { client });
      const slow = deferred();
      api.patchModule.mockReturnValueOnce(slow.promise);
      await type(old, '甲');
      old.unmount();
      const again = await mountPage(detail, true, true, true, '/m/m', { client });
      api.patchModule.mockClear();
      await type(again, '乙');
      expect(api.patchModule).not.toHaveBeenCalled();
      slow.resolve();
      await flushPromises();
      expect(bodies()).toEqual([{ name: { 'zh-TW': '乙' } }]);
      again.unmount();
    });

    it('不同模組不互相排隊', async () => {
      api.getModules.mockResolvedValue([]);
      const client = newClient();
      const first = await mountPage(detail, true, true, true, '/m/m', { client });
      api.patchModule.mockReturnValueOnce(deferred().promise);
      await type(first, '甲');
      first.unmount();
      const other = await mountPage({ ...detail, key: 'n' }, true, true, true, '/m/n', { client });
      api.patchModule.mockClear();
      await type(other, '乙');
      expect(api.patchModule).toHaveBeenCalledWith('n', { name: { 'zh-TW': '乙' } });
      other.unmount();
    });

    // MSC-09
    it('存檔逾時：通知不確定是否存好、重抓一次、放行下一筆，名稱草稿保留且離開欄位會重送', async () => {
      api.getModules.mockResolvedValue([]);
      const w = await mountPage();
      const notify = vi.spyOn(w.vm.$q, 'notify');
      const slow = deferred();
      api.patchModule.mockReturnValueOnce(slow.promise);
      await type(w, '甲');
      w.getComponent(IconSelect).vm.$emit('update:modelValue', 'settings');
      await flushPromises();
      expect(bodies()).toEqual([{ name: { 'zh-TW': '甲' } }]);
      expect(notify).not.toHaveBeenCalled();
      api.patchModule.mockReturnValueOnce(deferred().promise); // 圖示的請求停在送出中，才數得出逾時造成的那次重抓
      api.getModule.mockClear();
      slow.reject(timedOut);
      await flushPromises();
      expect(notify).toHaveBeenCalledTimes(1); // 只有這一則，不另跳網路失敗
      expect(notify).toHaveBeenCalledWith(expect.objectContaining(uncertain));
      expect(api.getModule).toHaveBeenCalledTimes(1);
      expect(bodies()).toEqual([{ name: { 'zh-TW': '甲' } }, { icon: 'settings' }]);
      expect((zh(w).element as HTMLInputElement).value).toBe('甲');
      w.unmount();
    });

    it('名稱逾時後再離開欄位：伺服器沒有這個值就重送', async () => {
      api.getModules.mockResolvedValue([]);
      const w = await mountPage();
      api.patchModule.mockRejectedValueOnce(timedOut);
      await type(w, '甲');
      await zh(w).trigger('change');
      await flushPromises();
      expect(bodies()).toEqual([{ name: { 'zh-TW': '甲' } }, { name: { 'zh-TW': '甲' } }]);
      w.unmount();
    });

    it('分區與標題樣板逾時：重抓後草稿回到伺服器的值', async () => {
      const w = await mountPage();
      const section = () => w.get('[data-testid="module-section"] [data-testid="i18n-zh-TW"] input');
      const template = () => w.get('input[data-testid="title-template"]');
      api.patchModule.mockRejectedValue(timedOut);
      await section().setValue('銷售');
      await section().trigger('change');
      await flushPromises();
      expect((section().element as HTMLInputElement).value).toBe('s');
      await template().setValue('{5}');
      await template().trigger('change');
      await flushPromises();
      expect((template().element as HTMLInputElement).value).toBe('');
      w.unmount();
    });

    // 審查必修：重抓還沒回來時又打字、還沒離開欄位（不觸發 change）
    const drafts = [
      ['分區', '[data-testid="module-section"] [data-testid="i18n-zh-TW"] input', { section: { 'zh-TW': '別人改的' } }],
      ['標題樣板', 'input[data-testid="title-template"]', { titleTemplate: '別人改的' }],
    ] as const;
    async function typeOnly(w: Awaited<ReturnType<typeof mountPage>>, selector: string, v: string) {
      const input = w.get(selector);
      (input.element as HTMLInputElement).value = v;
      await input.trigger('input');
      await flushPromises();
    }
    const valueOf = (w: Awaited<ReturnType<typeof mountPage>>, selector: string) => (w.get(selector).element as HTMLInputElement).value;

    it.each(drafts.flatMap(([label, selector, changed]) => [
      [label, '伺服器值沒變', selector, {}],
      [label, '伺服器值被改過', selector, changed],
    ] as const))('%s逾時、重抓期間又打字（%s）：打到一半的字保留', async (_label, _case, selector, serverPatch) => {
      const w = await mountPage();
      let finish!: (d: ModuleDetail) => void;
      api.getModule.mockReturnValue(new Promise((r) => { finish = r; }));
      api.patchModule.mockRejectedValueOnce(timedOut);
      await w.get(selector).setValue('第一次');
      await flushPromises();
      await typeOnly(w, selector, '打到一半');
      finish({ ...detail, ...serverPatch });
      await flushPromises();
      expect(valueOf(w, selector)).toBe('打到一半');
      w.unmount();
    });

    it.each(drafts)('%s正在輸入時別的存檔引發重抓：不蓋掉；離開欄位送出後恢復跟著伺服器', async (_label, selector, changed) => {
      api.getModules.mockResolvedValue([]);
      const w = await mountPage();
      api.getModule.mockResolvedValue({ ...detail, ...changed });
      await typeOnly(w, selector, '打到一半');
      w.getComponent(IconSelect).vm.$emit('update:modelValue', 'settings');
      await flushPromises();
      expect(valueOf(w, selector)).toBe('打到一半');
      api.getModule.mockResolvedValue({ ...detail, section: { 'zh-TW': '又改了' }, titleTemplate: '又改了' });
      await w.get(selector).trigger('change');
      await flushPromises();
      expect(bodies()).toHaveLength(2);
      expect(valueOf(w, selector)).toBe('又改了');
      w.unmount();
    });

    // 複審必修：打字後又改回原值，離開欄位不觸發 change；之後的重抓仍要跟著伺服器
    it.each(drafts)('%s打字後改回原值：不算草稿，別的存檔引發重抓時跟著伺服器', async (_label, selector, changed) => {
      api.getModules.mockResolvedValue([]);
      const w = await mountPage();
      const original = valueOf(w, selector);
      await typeOnly(w, selector, '打到一半');
      await typeOnly(w, selector, original);
      api.getModule.mockResolvedValue({ ...detail, ...changed });
      w.getComponent(IconSelect).vm.$emit('update:modelValue', 'settings');
      await flushPromises();
      expect(valueOf(w, selector)).toBe('別人改的');
      w.unmount();
    });

    it('離頁後才逾時：照樣通知，不另跳網路失敗', async () => {
      api.getModules.mockResolvedValue([]);
      const w = await mountPage();
      const notify = vi.spyOn(w.vm.$q, 'notify');
      const slow = deferred();
      api.patchModule.mockReturnValueOnce(slow.promise);
      await type(w, '甲');
      w.unmount();
      slow.reject(timedOut);
      await flushPromises();
      expect(notify).toHaveBeenCalledTimes(1);
      expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'warning', message: zhTW.designer.saveUncertain, caption: '模組', timeout: 0 }));
    });
  });

  describe('顯示代碼（ux1 #140）', () => {
    const withField: ModuleDetail = { ...detail, key: 'purchase-order', blocks: [{
      id: 1, label: { 'zh-TW': 'b' }, sequence: 1, collapsed: false, columns: 2,
      fields: [{ id: 5, key: 'f_5', type: 'text', label: { 'zh-TW': '單號' }, blockId: 1, sequence: 1, status: 'Active',
        config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false }, options: [] }],
    }] };

    it('預設關：標題沒有模組代碼、欄位列只寫型別；打開後都顯示並記在這個使用者名下', async () => {
      const w = await mountPage(withField);
      expect(w.text()).not.toContain('purchase-order');
      expect(w.get('[data-testid="field-5"]').text()).not.toContain('f_5');
      expect(w.get('[data-testid="field-5"]').text()).toContain(zhTW.designer.types.text);
      await w.get('[data-testid="show-codes"]').trigger('click');
      await flushPromises();
      expect(w.text()).toContain('(purchase-order)');
      expect(w.get('[data-testid="field-5"]').text()).toContain(`${zhTW.designer.types.text} · f_5`);
      expect(localStorage.getItem('formwright:designer-show-codes:amy')).toBe('true');
      expect(w.findAll('.code').map((e) => e.text())).toEqual(expect.arrayContaining(['(purchase-order)', 'f_5']));
      w.unmount();
      const again = await mountPage(withField);
      expect(again.get('[data-testid="field-5"]').text()).toContain('f_5');
      again.unmount();
    });

    it('localStorage 壞資料當關', async () => {
      localStorage.setItem('formwright:designer-show-codes:amy', '{oops');
      const w = await mountPage(withField);
      expect(w.get('[data-testid="field-5"]').text()).not.toContain('f_5');
      w.unmount();
    });
  });
});

describe('ModuleEditorPage 送出後立刻離開 (#612)', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    localStorage.clear();
    document.body.innerHTML = '';
    api.getModules.mockResolvedValue([]);
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => { document.body.innerHTML = ''; });

  const field = (id: number) => ({
    id, key: `f_${id}`, type: 'text' as const, label: { 'zh-TW': `欄${id}` }, blockId: 9, sequence: id, status: 'Active' as const, options: [],
    config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false },
  });
  const withBlock: ModuleDetail = { ...detail, status: 'Draft', blocks: [{ id: 9, label: { 'zh-TW': '區塊' }, sequence: 1, collapsed: false, columns: 2, fields: [field(1), field(2)] }] };
  type Pending = { resolve: (r: unknown) => void; reject: (e: unknown) => void };
  const defer = (mock: { mockImplementation: (f: () => never) => unknown }) => {
    const done = {} as Pending;
    mock.mockImplementation(() => new Promise((resolve, reject) => { done.resolve = resolve; done.reject = reject; }) as never);
    return done;
  };
  const q = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`)!;
  type Page = Awaited<ReturnType<typeof mountPage>>;
  const button = (title: string) => [...document.body.querySelectorAll<HTMLElement>(`button[title="${title}"]`)].find((b) => !(b as HTMLButtonElement).disabled)!;
  const byText = (text: string) => [...document.body.querySelectorAll<HTMLElement>('button')].find((b) => b.textContent!.trim().endsWith(text))!;

  /** 掛在 document 上才點得到對話框。 */
  async function page(client?: QueryClient) {
    const w = await mountPage(withBlock, true, true, true, '/m/m', { client });
    document.body.appendChild(w.element);
    return w;
  }
  const routerOf = (w: Page) => (w.findComponent(ModuleEditorPage).vm as unknown as { $router: import('vue-router').Router }).$router;
  async function leave(w: Page) {
    const router = routerOf(w);
    await router.push('/m/other');
    await flushPromises();
    notified.mockClear();
    return router;
  }

  // 每一種送出：[名稱, 送出, 暫緩哪個 API]
  const ACTIONS: [string, (w: Page) => Promise<void>, () => Pending][] = [
    ['模組設定', async (w) => { (w.findComponent(IconSelect).vm.$emit as (e: string, v: string) => void)('update:modelValue', 'star'); await flushPromises(); }, () => defer(api.patchModule)],
    ['新增區塊', async (w) => {
      q('add-block').click();
      await flushPromises();
      const input = document.body.querySelector<HTMLInputElement>('.q-dialog [data-testid="i18n-zh-TW"] input, .q-dialog input')!;
      input.value = '新區塊';
      input.dispatchEvent(new Event('input'));
      await flushPromises();
      byText(zhTW.designer.save).click();
      await flushPromises();
    }, () => defer(api.addBlock)],
    ['欄位排序', async () => { button(zhTW.designer.moveDown).click(); await flushPromises(); }, () => defer(api.reorderFields)],
    ['停用欄位', async () => { byText(zhTW.designer.deactivate).click(); await flushPromises(); }, () => defer(api.setFieldStatus)],
  ];

  it('模組設定離開欄位就自動存：換頁後才成功，不跳通知（主控裁決）', async () => {
    const [, send, pending] = ACTIONS[0]!;
    const w = await page();
    const done = pending();
    await send(w);
    const router = await leave(w);
    done.resolve({});
    await flushPromises();
    expect(router.currentRoute.value.path).toBe('/m/other');
    expect(notified).not.toHaveBeenCalled();
    w.unmount();
  });

  it.each([['還在原頁', false, 10000], ['已離開', true, 0]] as const)('必修 11：存檔逾時，%s：通知停留 %s 毫秒（0＝按掉才消失）', async (_, left, timeout) => {
    const [, send, pending] = ACTIONS[0]!;
    const w = await page();
    const done = pending();
    await send(w);
    if (left) await leave(w);
    done.reject({ status: 0, code: 'timeout', message: 'x' });
    await flushPromises();
    expect(notified.mock.calls.map((c) => c[0])).toEqual([expect.objectContaining({ message: zhTW.designer.saveUncertain, timeout })]);
    w.unmount();
  });

  it.each([['沒有登出（對照組）', null, 1], ['清單回來前登出', true, 0], ['改名存好前登出', false, 0]] as const)('必修 10：改名撞名，%s', async (_, afterSave, hints) => {
    const w = await page();
    const saved = defer(api.patchModule);
    const lists: ((r: never) => void)[] = [];   // 頁面自己的清單查詢也會重抓，全部一起放行
    api.getModules.mockImplementation(() => new Promise((r) => { lists.push(r); }) as never);
    const input = w.get('[data-testid="module-name"] [data-testid="i18n-zh-TW"] input');
    await input.setValue('出貨單');
    await input.trigger('change');
    await flushPromises();
    if (afterSave === false) useIdentityStore(lastPinia).clear();
    saved.resolve({});
    await flushPromises();
    if (afterSave) useIdentityStore(lastPinia).clear();
    lists.forEach((r) => r([{ key: 'inv', name: { 'zh-TW': '出貨單' }, status: 'Active' }] as never));
    await flushPromises();
    expect(notified).toHaveBeenCalledTimes(hints);
    w.unmount();
  });

  // ---- 必修 12：區塊對話框每開一次是一個新的序號 ----
  const ADD = ACTIONS[1]!;
  const closeDialog = async () => { byText(zhTW.designer.close).click(); await flushPromises(); await vi.waitFor(() => expect(q('block-save')).toBeNull()); };
  const blockInput = () => document.body.querySelector<HTMLInputElement>('.q-dialog [data-testid="i18n-zh-TW"] input, .q-dialog input')!;

  it.each([['成功', true], ['失敗', false]])('必修 12：關掉再開新的區塊框，舊的%s不關掉、不污染新的', async (_, ok) => {
    const w = await page();
    const done = ADD[2]();
    await ADD[1](w);
    await closeDialog();
    q('add-block').click();
    await flushPromises();
    notified.mockClear();
    if (ok) done.resolve({}); else done.reject({ status: 400, errors: { Label: ['名稱必須有英文'] } });
    await flushPromises();
    expect(q('block-save')).not.toBeNull();
    expect(blockInput().value).toBe('');
    expect(document.body.querySelector('.q-dialog')!.textContent).not.toContain('名稱必須有英文');
    expect(notified.mock.calls.map((c) => c[0])).toEqual([expect.objectContaining(ok
      ? { type: 'positive', message: '「模組」的變更已儲存', timeout: 0 }
      : { type: 'negative', message: '「模組」的變更沒有儲存', caption: '名稱必須有英文', timeout: 0 })]);
    w.unmount();
  });

  it('必修 12：只關掉框沒換頁，名稱錯誤用通知說，不遺失', async () => {
    const w = await page();
    const done = ADD[2]();
    await ADD[1](w);
    await closeDialog();
    done.reject({ status: 400, errors: { Label: ['名稱必須有英文'] } });
    await flushPromises();
    expect(notified.mock.calls.map((c) => c[0])).toEqual([expect.objectContaining({ type: 'negative', caption: '名稱必須有英文', timeout: 0 })]);
    w.unmount();
  });

  it('必修 12：連按兩下儲存只送一次；失敗後可以再送', async () => {
    const w = await page();
    const done = ADD[2]();
    q('add-block').click();
    await flushPromises();
    blockInput().value = '新區塊';
    blockInput().dispatchEvent(new Event('input'));
    await flushPromises();
    q('block-save').click();
    q('block-save').click();
    await flushPromises();
    q('block-save').click();
    await flushPromises();
    expect(api.addBlock).toHaveBeenCalledTimes(1);
    done.reject({ status: 500, message: 'x' });
    await flushPromises();
    q('block-save').click();
    await flushPromises();
    expect(api.addBlock).toHaveBeenCalledTimes(2);
    w.unmount();
  });

  it.each(ACTIONS.slice(1))('既有 1：%s，換到另一個模組後才成功：作廢送出的那個模組，不是畫面上的', async (_, send, pending) => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const w = await page(client);
    const done = pending();
    await send(w);
    await leave(w);
    const invalidate = vi.spyOn(client, 'invalidateQueries');
    done.resolve({});
    await flushPromises();
    const keys = invalidate.mock.calls.map((c) => JSON.stringify((c[0] as { queryKey?: unknown[] }).queryKey));
    expect(keys).toEqual(expect.arrayContaining(['["module","m"]', '["views","m"]', '["records","m"]']));
    expect(keys.filter((k) => k.includes('other'))).toEqual([]);
    w.unmount();
  });

  it('必修 14：離開後才刪完，只重抓刪除相關的查詢，別頁的查詢不動', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const unrelated = vi.fn(async () => 'x');
    const menu = vi.fn(async () => 'y');
    const stops = [new QueryObserver(client, { queryKey: ['ops-channel'], queryFn: unrelated }), new QueryObserver(client, { queryKey: ['menu', 'amy'], queryFn: menu })].map((o) => o.subscribe(() => {}));
    const { w, done } = await deleteModule(client);
    await leave(w);
    w.unmount();
    expect([unrelated.mock.calls.length, menu.mock.calls.length]).toEqual([1, 1]);
    done.resolve({});
    await flushPromises();
    expect([unrelated.mock.calls.length, menu.mock.calls.length]).toEqual([1, 2]);
    expect(client.getQueryState(['module', 'm'])).toBeUndefined();
    stops.forEach((stop) => stop());
  });

  it.each(ACTIONS.slice(1))('%s，成功：通知說是哪個模組，不動目前頁面', async (_, send, pending) => {
    const w = await page();
    const done = pending();
    await send(w);
    const router = await leave(w);
    done.resolve({});
    await flushPromises();
    expect(router.currentRoute.value.path).toBe('/m/other');
    expect(notified).toHaveBeenCalledTimes(1);
    expect(notified.mock.calls[0]![0]).toMatchObject({ type: 'positive', message: '「模組」的變更已儲存', timeout: 0 });
    w.unmount();
  });

  it.each(ACTIONS)('%s，失敗：通知說是哪個模組沒存成與原因', async (_, send, pending) => {
    const w = await page();
    const done = pending();
    await send(w);
    await leave(w);
    done.reject(Object.assign(new Error('名稱已被使用'), { status: 409 }));
    await flushPromises();
    expect(notified).toHaveBeenCalledTimes(1);
    expect(notified.mock.calls[0]![0]).toMatchObject({ type: 'negative', message: '「模組」的變更沒有儲存', caption: '名稱已被使用', timeout: 0 });
    w.unmount();
  });

  it.each(ACTIONS)('%s，登出或換帳號後：不顯示', async (_, send, pending) => {
    for (const ok of [true, false]) {
      const w = await page();
      const done = pending();
      await send(w);
      await leave(w);
      useIdentityStore(lastPinia).clear();
      useIdentityStore(lastPinia).setSession('bob');
      if (ok) done.resolve({});
      else done.reject(Object.assign(new Error('x'), { status: 401 }));
      await flushPromises();
      w.unmount();
    }
    expect(notified).not.toHaveBeenCalled();
  });

  async function deleteModule(client?: QueryClient) {
    api.deleteCheck.mockResolvedValue({ canDelete: true, blockers: [], purge: { records: 0, indexRows: 0, historyRows: 0 } });
    const w = await page(client);
    const done = defer(api.deleteTarget);
    q('delete-module').click();
    await flushPromises();
    const input = document.body.querySelector<HTMLInputElement>('input[data-testid="delete-confirm-input"], [data-testid="delete-confirm-input"] input')!;
    input.value = 'm';
    input.dispatchEvent(new Event('input'));
    await flushPromises();
    q('delete-submit').click();
    await flushPromises();
    return { w, done };
  }

  it.each([true, false])('刪除模組後離開（頁面卸載 %s），成功：通知刪了哪個，不把人帶到模組清單', async (unmount) => {
    const { w, done } = await deleteModule();
    const router = await leave(w);
    const push = vi.spyOn(router, 'push');
    if (unmount) w.unmount();
    done.resolve({});
    await flushPromises();
    expect(push).not.toHaveBeenCalled();
    expect(notified).toHaveBeenCalledTimes(1);
    expect(notified.mock.calls[0]![0]).toMatchObject({ type: 'positive', message: '「模組」已刪除', timeout: 0 });
    if (!unmount) w.unmount();
  });

  async function exportThenLeave() {
    const w = await page();
    const done = defer(api.exportTemplate);
    URL.createObjectURL = vi.fn(() => 'blob:x');
    URL.revokeObjectURL = vi.fn();
    q('export-template').click();
    await flushPromises();
    await leave(w);
    return { w, done };
  }
  const FILE = { blob: new Blob(['{}']), fileName: 'm.template.json', warningCount: 1 };

  it.each([
    ['有補繁中的名稱', () => api.getTemplateExportWarnings.mockResolvedValue({ warnings: ['a'], nameFills: [{ kind: 'Field', names: ['模組 / Ghi chú'] }], otherWarnings: [] }), '模組 / Ghi chú'],
    ['清單取不到', () => api.getTemplateExportWarnings.mockRejectedValue(new Error('伺服器忙線')), '伺服器忙線'],
  ] as const)('匯出範本後離開，%s：用通知說，不在目前頁面跳對話框', async (_, arrange, expected) => {
    arrange();
    const { w, done } = await exportThenLeave();
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {});
    done.resolve(FILE);
    await flushPromises();
    click.mockRestore();
    expect(document.body.querySelector('[data-testid="export-fill-dialog"]')).toBeNull();
    expect(notified).toHaveBeenCalledTimes(1);
    const note = notified.mock.calls[0]![0] as { type: string; message: string; caption: string; timeout: number };
    expect(note).toMatchObject({ type: 'warning', timeout: 0 });
    expect(note.message + note.caption).toContain(expected);
    expect(note.caption).toContain('模組');
    w.unmount();
  });

  // #623：同一次登入內離開頁面仍可完成下載；登出後（同一個帳號重新登入也算）不下載、不再查警告
  it.each([
    ['同一次登入內離開（對照組）', () => {}, 1],
    ['登出', () => useIdentityStore(lastPinia).clear(), 0],
    ['登出後同一個帳號重新登入', () => { const i = useIdentityStore(lastPinia); const user = i.userId; i.clear(); i.setSession(user); }, 0],
    ['換帳號', () => { const i = useIdentityStore(lastPinia); i.clear(); i.setSession('bob'); }, 0],
  ] as const)('#623：匯出範本送出後%s才回來', async (_, act, times) => {
    for (const unmount of [false, true]) {
      vi.clearAllMocks();
      document.body.innerHTML = '';
      api.getTemplateExportWarnings.mockResolvedValue({ warnings: [], nameFills: [], otherWarnings: [] });
      const { w, done } = await exportThenLeave();
      const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {});
      if (unmount) w.unmount();
      act();
      done.resolve(FILE);
      await flushPromises();
      expect(click).toHaveBeenCalledTimes(times);
      expect(api.getTemplateExportWarnings).toHaveBeenCalledTimes(times);
      click.mockRestore();
      if (!unmount) w.unmount();
    }
  });

  it.each([
    ['登出', ''], ['登出後同一個帳號重新登入', 'same'], ['換帳號', 'bob'],
  ] as const)('#623：檔案已經下載、補繁中清單還在查的時候%s：清單有沒有取到都不顯示', async (_, next) => {
    for (const ok of [true, false]) {
      vi.clearAllMocks();
      document.body.innerHTML = '';
      const list = defer(api.getTemplateExportWarnings);
      const { w, done } = await exportThenLeave();
      const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {});
      done.resolve(FILE);
      await flushPromises();
      expect(click).toHaveBeenCalledTimes(1);
      expect(api.getTemplateExportWarnings).toHaveBeenCalledTimes(1);
      const identity = useIdentityStore(lastPinia);
      const user = identity.userId;
      identity.clear();
      if (next) identity.setSession(next === 'same' ? user : next);
      if (ok) list.resolve({ warnings: ['a'], nameFills: [{ kind: 'Field', names: ['模組 / Ghi chú'] }], otherWarnings: [] });
      else list.reject(new Error('伺服器忙線'));
      await flushPromises();
      expect(notified).not.toHaveBeenCalled();
      expect(document.body.querySelector('[data-testid="export-fill-dialog"]')).toBeNull();
      click.mockRestore();
      w.unmount();
    }
  });

  it('匯出範本後離開，失敗：通知哪個模組匯出沒成功', async () => {
    const { w, done } = await exportThenLeave();
    done.reject(Object.assign(new Error('伺服器忙線'), { status: 500 }));
    await flushPromises();
    expect(notified.mock.calls.map((c) => c[0])).toEqual([expect.objectContaining({ type: 'negative', message: '「模組」的範本匯出沒有成功', caption: '伺服器忙線', timeout: 0 })]);
    w.unmount();
  });

  it('對話框開著就換到另一個模組：收掉', async () => {
    const { w } = await deleteModule();
    await leave(w);
    await vi.waitFor(() => expect(document.body.querySelector('[data-testid="delete-confirm-input"]')).toBeNull());
    w.unmount();
  });

  it('刪除模組後離開，失敗：通知沒刪成與原因；登出後不顯示', async () => {
    const { w, done } = await deleteModule();
    await leave(w);
    w.unmount();
    done.reject(Object.assign(new Error('模組還有記錄'), { status: 500 }));
    await flushPromises();
    expect(notified.mock.calls.map((c) => c[0])).toEqual([expect.objectContaining({ type: 'negative', message: '「模組」刪除沒有成功', caption: '模組還有記錄' })]);

    const again = await deleteModule();
    await leave(again.w);
    useIdentityStore(lastPinia).clear();
    again.done.resolve({});
    await flushPromises();
    expect(notified).not.toHaveBeenCalled();
    again.w.unmount();
  });
});
