import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DesignerBlock, DesignerField } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { queryClientOf } from 'src/test-utils/query-client-of';
import { dynamicApi } from 'src/services/api/dynamic-api';
import SubjectSettings from './SubjectSettings.vue';
import { departmentCandidates, personCandidates } from './subject-fields';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { setModuleSubject: vi.fn(), getModule: vi.fn() } }));
const api = vi.mocked(dynamicApi);

const field = (id: number, type: DesignerField['type'], label: string, over: Partial<DesignerField> = {}): DesignerField => ({
  id, key: `f_${id}`, type, label: { 'zh-TW': label }, blockId: 1, sequence: id, status: 'Active', options: [],
  config: { required: false, readOnly: false, showInList: true, isFilterable: false, isSortable: false }, ...over,
});
const blocks: DesignerBlock[] = [{
  id: 1, label: { 'zh-TW': '區' }, sequence: 1, collapsed: false, columns: 2, fields: [
    field(1, 'text', '名稱'),
    field(2, 'user', '承辦人'),
    field(3, 'reference', '客戶', { config: { required: false, readOnly: false, showInList: true, isFilterable: false, isSortable: false, refTarget: { kind: 'module', key: 'customer' } } }),
    field(4, 'reference', '部門', { config: { required: false, readOnly: false, showInList: true, isFilterable: false, isSortable: false, refTarget: { kind: 'entity', key: 'department' } } }),
    field(5, 'user', '舊承辦', { status: 'Inactive' }),
  ],
}];

const refTo = (id: number, label: string, key: string): DesignerField => field(id, 'reference', label, {
  config: { required: false, readOnly: false, showInList: true, isFilterable: false, isSortable: false, refTarget: { kind: 'module', key } },
});
const moduleBlocks: DesignerBlock[] = [{
  ...blocks[0]!, fields: [
    field(1, 'text', '名稱'),
    field(2, 'user', '承辦人'),
    refTo(3, '客戶', 'customer'),
    field(4, 'reference', '部門', { config: { required: false, readOnly: false, showInList: true, isFilterable: false, isSortable: false, refTarget: { kind: 'entity', key: 'department' } } }),
    field(5, 'user', '舊承辦', { status: 'Inactive' }),
    refTo(6, '稅別', 'tax'),
    refTo(7, '業務', 'salesperson'),
    refTo(8, '客戶群', 'group'),
    refTo(9, '自己', 'm'),
  ],
}];
const detail = (subjectPersonFieldId: number | null, type: DesignerField['type']) => ({
  subjectPersonFieldId, blocks: [{ ...blocks[0]!, fields: [field(21, type, '人員')] }],
});
const targets = {
  customer: detail(21, 'user'), tax: detail(null, 'user'), salesperson: detail(21, 'user'), group: detail(21, 'reference'),
};

describe('subject-fields candidates', () => {
  it('person: active user fields, and references whose target module has a user subject (one level only, never itself)', () => {
    const ids = personCandidates(moduleBlocks, 'm', targets).map((f) => f.id);
    // 稅別（目標沒設主體）、客戶群（目標主體是參照）、自己、停用欄位都不列
    expect(ids).toEqual([2, 3, 7]);
  });

  it('person: references whose target is not loaded are left out (fail closed)', () => {
    expect(personCandidates(moduleBlocks, 'm', {}).map((f) => f.id)).toEqual([2]);
  });

  it('department: references to the department entity', () => {
    expect(departmentCandidates(moduleBlocks).map((f) => f.id)).toEqual([4]);
  });
});

function mountIt(props: Record<string, unknown> = {}) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(SubjectSettings, {
    props: { moduleKey: 'm', blocks: moduleBlocks, personFieldId: 2, departmentFieldId: null, canEdit: true, ...props },
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], i18n, createPinia(),
      [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]] },
  });
}
const sel = (w: ReturnType<typeof mountIt>, id: string) => {
  const el = w.find(`[data-testid="${id}"]`).element;
  return w.findAllComponents(quasar.QSelect).find((x) => x.element.contains(el))!;
};
const body = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;

describe('SubjectSettings', () => {
  beforeEach(() => {
    vi.clearAllMocks(); document.body.innerHTML = '';
    api.getModule.mockImplementation(async (key: string) => {
      const d = (targets as Record<string, unknown>)[key];
      if (!d) throw new Error('not found');
      return d as never;
    });
  });

  it('lists only valid person candidates once the target modules are loaded (tax and currency style references stay out)', async () => {
    const w = mountIt();
    expect((sel(w, 'subject-person').props('options') as { value: number }[]).map((o) => o.value)).toEqual([2]);
    await flushPromises();
    expect((sel(w, 'subject-person').props('options') as { value: number }[]).map((o) => o.value)).toEqual([2, 3, 7]);
    expect((sel(w, 'subject-department').props('options') as { value: number }[]).map((o) => o.value)).toEqual([4]);
    expect(w.get('[data-testid="subject-save"]').attributes('disabled')).toBeDefined();
    expect(w.find('[data-testid="subject-readonly"]').exists()).toBe(false);
  });

  it('is read-only without permissionAdmin: selects disabled, no save button, explanation shown', () => {
    const w = mountIt({ canEdit: false });
    expect(sel(w, 'subject-person').props('disable')).toBe(true);
    expect(sel(w, 'subject-department').props('disable')).toBe(true);
    expect(w.find('[data-testid="subject-save"]').exists()).toBe(false);
    expect(w.get('[data-testid="subject-readonly"]').text()).toContain('權限設定');
  });

  it('asks for confirmation before saving, then PUTs both fields', async () => {
    api.setModuleSubject.mockResolvedValue({} as never);
    const w = mountIt();
    sel(w, 'subject-department').vm.$emit('update:modelValue', 4);
    await flushPromises();
    await w.get('[data-testid="subject-save"]').trigger('click');
    await flushPromises();
    expect(api.setModuleSubject).not.toHaveBeenCalled();
    expect(body('subject-confirm')!.textContent).toContain('立即生效');
    body('subject-confirm-ok')!.click();
    await flushPromises();
    expect(api.setModuleSubject).toHaveBeenCalledWith('m', { personFieldId: 2, departmentFieldId: 4 });
  });

  it('cancelling the confirmation sends nothing', async () => {
    const w = mountIt();
    sel(w, 'subject-person').vm.$emit('update:modelValue', null);
    await flushPromises();
    await w.get('[data-testid="subject-save"]').trigger('click');
    await flushPromises();
    body('subject-confirm-cancel')!.click();
    await flushPromises();
    expect(api.setModuleSubject).not.toHaveBeenCalled();
  });

  it('clearing a dropdown sends null for that side', async () => {
    api.setModuleSubject.mockResolvedValue({} as never);
    const w = mountIt();
    sel(w, 'subject-person').vm.$emit('update:modelValue', null);
    await flushPromises();
    await w.get('[data-testid="subject-save"]').trigger('click');
    await flushPromises();
    body('subject-confirm-ok')!.click();
    await flushPromises();
    expect(api.setModuleSubject).toHaveBeenCalledWith('m', { personFieldId: null, departmentFieldId: null });
  });

  it('shows the backend message when the save is rejected and keeps the draft', async () => {
    api.setModuleSubject.mockRejectedValue({ status: 400, code: 'dynamic.subject.invalidField', message: '欄位型別不對', errors: {} });
    const w = mountIt();
    const notify = vi.fn();
    w.vm.$q.notify = notify;
    sel(w, 'subject-department').vm.$emit('update:modelValue', 4);
    await flushPromises();
    await w.get('[data-testid="subject-save"]').trigger('click');
    await flushPromises();
    body('subject-confirm-ok')!.click();
    await flushPromises();
    expect(notify).toHaveBeenCalledWith({ type: 'negative', message: '欄位型別不對' });
    expect(sel(w, 'subject-department').props('modelValue')).toBe(4);
  });

  it('keeps a saved but now inactive field visible, marked and not selectable', () => {
    const w = mountIt({ personFieldId: 5 });
    const opts = sel(w, 'subject-person').props('options') as { value: number; label: string; disable: boolean }[];
    const gone = opts.find((o) => o.value === 5)!;
    expect(gone.label).toContain('已停用');
    expect(gone.disable).toBe(true);
  });

  it('#634：目標模組被拒後，透過它的人員候選拿掉，又 500 也不回來；其他候選照常', async () => {
    const w = mountIt();
    await flushPromises();
    const ids = () => (sel(w, 'subject-person').props('options') as { value: number }[]).map((o) => o.value);
    expect(ids()).toEqual([2, 3, 7]);
    const client = queryClientOf(w);
    const load = api.getModule.getMockImplementation()!;
    for (const status of [403, 500]) {
      api.getModule.mockImplementation((key) => (key === 'customer' ? Promise.reject(Object.assign(new Error('x'), { status })) : load(key)));
      await client.refetchQueries();
      await flushPromises();
      expect(ids()).toEqual([2, 7]);
    }
    api.getModule.mockImplementation(load);
    await client.refetchQueries();
    await flushPromises();
    expect(ids()).toEqual([2, 3, 7]);
  });
});
