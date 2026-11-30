import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import type { ApprovalInstanceView, RecordApproval } from 'src/domain/dynamic/approval-types';
import type { DynamicRecord, ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import DetailPage from './DetailPage.vue';
import { textWithoutHistory } from 'src/test-utils/page-text';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: {
    getModuleSchema: vi.fn(), getRecord: vi.fn(), deleteRecord: vi.fn(), related: vi.fn(), recordHistory: vi.fn(), getRecordTasks: vi.fn(),
    getRecordApproval: vi.fn(), getEffectivePolicies: vi.fn(), getRecordConversions: vi.fn(), getRecordEffects: vi.fn(), getRecordLedger: vi.fn(),
    printRecord: vi.fn(), approveTask: vi.fn(), getPrintTemplates: vi.fn(),
  },
}));
const api = vi.mocked(dynamicApi);

const base = { required: false, readOnly: false, showInList: true, isFilterable: true, isSortable: true };
const title: SchemaField = { id: 1, key: 'f_1', type: 'text', label: { 'zh-TW': '標題' }, options: [], config: base };
const amount: SchemaField = { id: 2, key: 'f_2', type: 'text', label: { 'zh-TW': '核定金額' }, options: [], config: base };
const grantSchema = (): ModuleSchema => ({
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '採購單' }, titleFieldKey: 'f_1', version: 1, rules: [],
  permissions: { read: false, add: false, edit: false, delete: false, printExport: false, pricing: false },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [title, amount] }],
});
const record = (grant: boolean): DynamicRecord => ({
  id: 5, moduleKey: 'm', title: '記錄五', values: { f_1: '記錄五', f_2: 'old' }, ownerUserId: 'a', createdUserId: 'a', createdTime: '', modifiedUserId: 'a',
  modifiedTime: '', rowVersion: 'v', references: {}, hostKey: null, approvalGrant: grant,
  approval: { status: 'pending', stageName: null, stageSeq: 1, canSubmit: false },
});
const instance = (p: Partial<ApprovalInstanceView> = {}): ApprovalInstanceView => ({
  id: 7, status: 'pending', routeKind: 'flow', flowName: { 'zh-TW': '採購簽核' }, fromOptionId: 11, toOptionId: 12, initiatorUserId: 'a',
  submittedTime: '2026-11-12T08:00:00', completedTime: null, rowVersion: 'iv', canWithdraw: false, canCancel: false, titleSnapshot: '記錄五', actions: [],
  stages: [{
    id: 1, seq: 1, stageCode: 's1', name: { 'zh-TW': '財務' }, mode: 'all', status: 'active', skipReason: null, dueTime: null, editableFieldKeys: ['f_2'],
    tasks: [{ id: 11, assigneeUserId: 'fin', assigneeName: '財務', originalUserId: 'fin', reason: 'resolved', status: 'open', actedTime: null, canAct: true, canReturnPrevious: false }],
  }],
  ...p,
});
const approvalOf = (current: ApprovalInstanceView | null, previous: ApprovalInstanceView[] = []): RecordApproval => ({ current, previous, submitTargets: [] });
const gone = (status: number) => Promise.reject({ status });

let qc: QueryClient;
async function mountPage(setup: () => void, path = '/dynamic/m/5') {
  vi.clearAllMocks();
  setActivePinia(createPinia());
  useIdentityStore().setSession('fin');
  api.related.mockResolvedValue([] as never);
  api.recordHistory.mockResolvedValue({ items: [], totalCount: 0, currentPage: 1, pagesSize: 20 });
  api.getRecordTasks.mockResolvedValue({ items: [], canAdd: false, manualRules: [] });
  api.getEffectivePolicies.mockResolvedValue({ locales: [], values: {} });
  api.getRecordConversions.mockResolvedValue([]);
  api.getRecordEffects.mockResolvedValue({ items: [], hiddenCount: 0 } as never);
  api.getPrintTemplates.mockResolvedValue([]);
  setup();
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dynamic/:moduleKey/:id', component: DetailPage }] });
  await router.push(path);
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(DetailPage))) };
  const w = mount(Host, {
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], router, i18n,
        [VueQueryPlugin, { queryClient: qc }]],
    },
  });
  await flushPromises();
  await new Promise((r) => setTimeout(r, 20));
  await flushPromises();
  return w;
}
const settle = async () => { await flushPromises(); await new Promise((r) => setTimeout(r, 20)); await flushPromises(); };
const dlg = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`);
const has = (w: { find: (s: string) => { exists: () => boolean } }, id: string) => w.find(`[data-testid="${id}"]`).exists();

describe('DetailPage temporary read', () => {
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });

  it('grant user sees record and actions, related panels hidden', async () => {
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation((_k, recordId) => (recordId === undefined ? gone(403) : Promise.resolve(grantSchema())));
      api.getRecord.mockResolvedValue(record(true));
      api.getRecordApproval.mockResolvedValue(approvalOf(instance()));
    });
    expect(api.getModuleSchema).toHaveBeenCalledWith('m', 5);
    expect(w.text()).toContain('old');
    expect(has(w, 'record-unavailable')).toBe(false);
    expect(has(w, 'approval-grant-banner')).toBe(true);
    expect(has(w, 'action-approve')).toBe(true);
    (w.find('[data-testid="action-approve"]').element as HTMLElement).click();
    await settle();
    expect(dlg('approve-editable')!.textContent).toContain('核定金額');
    expect(api.related).not.toHaveBeenCalled();
    expect(api.recordHistory).not.toHaveBeenCalled();
    expect(api.getRecordTasks).not.toHaveBeenCalled();
    expect(api.getRecordConversions).not.toHaveBeenCalled();
    expect(api.getRecordEffects).not.toHaveBeenCalled();
    expect(w.text()).not.toContain(zhTW.dynamic.edit);
    expect(textWithoutHistory(w)).not.toContain(zhTW.dynamic.delete);
    w.unmount(); // the dialog is teleported to body: do not leak it into the next test
  });

  it('DetailPage shows print under grant', async () => {
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation((_k, recordId) => (recordId === undefined ? gone(403) : Promise.resolve(grantSchema())));
      api.getRecord.mockResolvedValue(record(true));
      api.getRecordApproval.mockResolvedValue(approvalOf(instance()));
      api.getPrintTemplates.mockResolvedValue([{ key: 'sheet', name: { 'zh-TW': '採購單' } }]);
    });
    expect(api.getPrintTemplates).toHaveBeenCalledWith('m', 5);
    expect(has(w, 'print-menu')).toBe(true);
    w.unmount();
  });

  it('Read without PrintExport, open task, approvalGrant=false: print button shows and prints', async () => {
    const readOnly = { ...grantSchema(), permissions: { read: true, add: false, edit: false, delete: false, printExport: false, pricing: false } };
    const w = await mountPage(() => {
      api.getModuleSchema.mockResolvedValue(readOnly);
      api.getRecord.mockResolvedValue(record(false));
      api.getRecordApproval.mockResolvedValue(approvalOf(instance()));
      // The backend lists templates for this user only when the request names the record (the open task is the right to print).
      api.getPrintTemplates.mockImplementation((_k, recordId) => Promise.resolve(recordId === 5 ? [{ key: 'sheet', name: { 'zh-TW': '採購單' } }] : []));
      api.printRecord.mockResolvedValue('<p>預覽</p>');
    });
    expect(api.getPrintTemplates).toHaveBeenCalledWith('m', 5);
    expect(has(w, 'print-menu')).toBe(true);
    (w.find('[data-testid="print-menu"]').element as HTMLElement).click();
    await settle();
    dlg('print-sheet')!.click();
    await settle();
    expect(api.printRecord).toHaveBeenCalledWith(5, 'sheet', 'zh-TW');
    w.unmount();
  });

  it('print button disappears once the task has ended (page turns history only)', async () => {
    const ended = instance({ status: 'approved', completedTime: '2026-11-12T09:00:00' });
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation((_k, recordId) => (recordId === undefined ? gone(403) : Promise.resolve(grantSchema())));
      api.getRecord.mockResolvedValue(record(true));
      api.getRecordApproval.mockResolvedValue(approvalOf(instance()));
      api.getPrintTemplates.mockResolvedValue([{ key: 'sheet', name: { 'zh-TW': '採購單' } }]);
    });
    expect(has(w, 'print-menu')).toBe(true);
    api.getRecord.mockImplementation(() => gone(403));
    api.getRecordApproval.mockResolvedValue(approvalOf(null, [ended]));
    api.getPrintTemplates.mockImplementation(() => gone(403));
    await qc.invalidateQueries();
    await settle();
    expect(has(w, 'approval-history-only')).toBe(true);
    expect(has(w, 'print-menu')).toBe(false);
    w.unmount();
  });

  it('record 404 on first load shows history only', async () => {
    const ended = instance({ status: 'approved', completedTime: '2026-11-12T09:00:00' });
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation(() => gone(403));
      api.getRecord.mockImplementation(() => gone(404));
      api.getRecordApproval.mockResolvedValue(approvalOf(null, [ended]));
    });
    expect(has(w, 'approval-history-only')).toBe(true);
    expect(w.find('[data-testid="approval-history-back"]').attributes('href')).toBe('/approvals');
    expect(has(w, 'record-unavailable')).toBe(false);
    expect(has(w, 'approval-panel')).toBe(true);
    expect(has(w, 'action-approve')).toBe(false);
  });

  it('approving with the temporary right turns the same page into history only', async () => {
    const ended = instance({ status: 'approved', completedTime: '2026-11-12T09:00:00' });
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation((_k, recordId) => (recordId === undefined ? gone(403) : Promise.resolve(grantSchema())));
      api.getRecord.mockResolvedValue(record(true));
      api.getRecordApproval.mockResolvedValue(approvalOf(instance()));
      api.approveTask.mockImplementation(async () => {
        // The task ended with the approval: the record is out of reach, the history is not.
        api.getRecord.mockImplementation(() => gone(403));
        api.getRecordApproval.mockResolvedValue(approvalOf(null, [ended]));
        return { outcome: 'approved', instanceId: 7, instanceRowVersion: 'iv2' } as never;
      });
    });
    expect(has(w, 'approval-grant-banner')).toBe(true);
    (w.find('[data-testid="action-approve"]').element as HTMLElement).click();
    await settle();
    dlg('approve-send')!.click();
    await settle();
    expect(api.approveTask).toHaveBeenCalledTimes(1);
    expect(has(w, 'approval-history-only')).toBe(true);
    expect(has(w, 'approval-grant-banner')).toBe(false);
    expect(has(w, 'record-unavailable')).toBe(false);
  });

  it('task closed by someone else: stale approval data is not shown as history', async () => {
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation((_k, recordId) => (recordId === undefined ? gone(403) : Promise.resolve(grantSchema())));
      api.getRecord.mockResolvedValue(record(true));
      api.getRecordApproval.mockResolvedValue(approvalOf(instance()));
    });
    expect(has(w, 'approval-grant-banner')).toBe(true);
    api.getRecord.mockImplementation(() => gone(403));
    api.getRecordApproval.mockImplementation(() => gone(404));
    await qc.invalidateQueries();
    await settle();
    expect(has(w, 'record-unavailable')).toBe(true);
    expect(has(w, 'approval-history-only')).toBe(false);
  });

  it('record 403 and approval 404 shows the forbidden notice', async () => {
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation(() => gone(403));
      api.getRecord.mockImplementation(() => gone(403));
      api.getRecordApproval.mockImplementation(() => gone(404));
    });
    expect(has(w, 'record-unavailable')).toBe(true);
    expect(has(w, 'approval-history-only')).toBe(false);
  });

  it('history only shows the title snapshot and no actions', async () => {
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation(() => gone(403));
      api.getRecord.mockImplementation(() => gone(403));
      api.getRecordApproval.mockResolvedValue(approvalOf(null, [instance({ status: 'approved', titleSnapshot: '快照標題' })]));
    });
    expect(w.find('[data-testid="approval-history-only"]').text()).toContain('快照標題');
    expect(has(w, 'action-approve')).toBe(false);
    expect(has(w, 'action-reject')).toBe(false);
    expect(has(w, 'action-withdraw')).toBe(false);
  });

  it('history only: the initiator can still withdraw a running approval, another user cannot', async () => {
    const running = () => approvalOf(instance({ canWithdraw: true, initiatorUserId: 'fin' }));
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation(() => gone(403));
      api.getRecord.mockImplementation(() => gone(403));
      api.getRecordApproval.mockResolvedValue(running());
    });
    expect(has(w, 'approval-history-only')).toBe(true);
    expect((w.find('[data-testid="action-withdraw"]').element as HTMLButtonElement).disabled).toBe(false);
    const other = await mountPage(() => {
      api.getModuleSchema.mockImplementation(() => gone(403));
      api.getRecord.mockImplementation(() => gone(403));
      api.getRecordApproval.mockResolvedValue(approvalOf(instance({ canWithdraw: true, initiatorUserId: 'someone', stages: [] })));
    });
    expect(has(other, 'action-withdraw')).toBe(false);
  });

  it('history only with an empty snapshot shows the record number instead of a blank title', async () => {
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation(() => gone(403));
      api.getRecord.mockImplementation(() => gone(403));
      api.getRecordApproval.mockResolvedValue(approvalOf(null, [instance({ status: 'approved', titleSnapshot: '' })]));
    });
    expect(w.find('[data-testid="approval-history-only"]').text()).toContain('#5');
  });

  it('user with read does not request the record-scoped schema', async () => {
    const full = { ...grantSchema(), permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true } };
    await mountPage(() => {
      api.getModuleSchema.mockResolvedValue(full);
      api.getRecord.mockResolvedValue(record(false));
      api.getRecordApproval.mockResolvedValue(approvalOf(instance()));
    });
    expect(api.getModuleSchema).toHaveBeenCalledTimes(1);
    expect(api.getModuleSchema).toHaveBeenCalledWith('m');
  });

  it('approvalRollups: a reader with an open task gets the rollup columns from the record-scoped schema, and loses them when the task ends', async () => {
    const full = { read: true, add: false, edit: false, delete: false, printExport: false, pricing: true };
    const rollup: SchemaField = { id: 3, key: 'f_3', type: 'text', label: { 'zh-TW': '追加費用合計' }, options: [], config: base };
    const plain: ModuleSchema = { ...grantSchema(), permissions: full };
    const scoped: ModuleSchema = { ...plain, blocks: [{ ...plain.blocks[0]!, fields: [title, amount, rollup] }] };
    const withRollups = { ...record(false), values: { f_1: '記錄五', f_2: 'old', f_3: '合計五百' }, approvalRollups: true };
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation((_k, recordId) => Promise.resolve(recordId === undefined ? plain : scoped));
      api.getRecord.mockResolvedValue(withRollups);
      api.getRecordApproval.mockResolvedValue(approvalOf(instance()));
    });
    expect(api.getModuleSchema).toHaveBeenCalledWith('m', 5);
    expect(w.text()).toContain('追加費用合計');
    expect(w.text()).toContain('合計五百');
    expect(has(w, 'approval-grant-banner')).toBe(false);

    api.getRecord.mockResolvedValue(record(false));
    await qc.invalidateQueries();
    await settle();
    expect(w.text()).not.toContain('追加費用合計');
    w.unmount();
  });

  it('opened from the approval center (via=approval): the plain schema is never requested', async () => {
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation((_k, recordId) => (recordId === undefined ? gone(403) : Promise.resolve(grantSchema())));
      api.getRecord.mockResolvedValue(record(true));
      api.getRecordApproval.mockResolvedValue(approvalOf(instance()));
    }, '/dynamic/m/5?via=approval');
    expect(api.getModuleSchema).toHaveBeenCalledTimes(1);
    expect(api.getModuleSchema).toHaveBeenCalledWith('m', 5);
    expect(has(w, 'approval-grant-banner')).toBe(true);
    w.unmount();
  });

  it('without the hint the plain schema goes out in parallel with the record (does not wait for it)', async () => {
    vi.clearAllMocks();
    setActivePinia(createPinia());
    api.getModuleSchema.mockResolvedValue(grantSchema());
    api.getRecord.mockReturnValue(new Promise(() => {}) as never); // never answers
    api.getRecordApproval.mockResolvedValue(approvalOf(null));
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dynamic/:moduleKey/:id', component: DetailPage }] });
    await router.push('/dynamic/m/5');
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(DetailPage))) };
    const w = mount(Host, {
      global: {
        plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], router, i18n,
          [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
      },
    });
    await flushPromises();
    expect(api.getRecord).toHaveBeenCalled();
    expect(api.getModuleSchema).toHaveBeenCalledTimes(1);
    expect(api.getModuleSchema).toHaveBeenCalledWith('m');
    w.unmount();
  });

  it('a record without read that has no approval stays forbidden when the record request is 403 and nothing was asked of approval', async () => {
    const w = await mountPage(() => {
      api.getModuleSchema.mockImplementation(() => gone(403));
      api.getRecord.mockImplementation(() => gone(403));
      api.getRecordApproval.mockImplementation(() => gone(403));
    });
    expect(has(w, 'record-unavailable')).toBe(true);
  });
});
