import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi, type MockInstance } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DesignerField, FieldType, ModuleDetail } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import FieldEditorDialog from './FieldEditorDialog.vue';

// rf1：欄位設定的「上層過濾」。
const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const mk = (id: number, type: FieldType, label: string, config: Partial<DesignerField['config']> = {}, status: 'Active' | 'Inactive' = 'Active'): DesignerField =>
  ({ id, key: `f_${id}`, type, label: { 'zh-TW': label }, blockId: 1, sequence: id, status, options: [], config: { ...base, ...config } });
const to = (key: string) => ({ refTarget: { kind: 'module' as const, key } });
const moduleOf = (key: string, fields: DesignerField[], detailOf?: string): ModuleDetail => ({
  id: 1, key, programCode: 'P', name: { 'zh-TW': key }, status: 'Active', version: 1, ...(detailOf && { detailOf }),
  blocks: [{ id: 1, label: { 'zh-TW': 'b' }, sequence: 1, collapsed: false, columns: 2, fields }],
});

const person = [mk(41, 'reference', '所屬公司', to('firm')), mk(42, 'reference', '常用貨品', to('goods')), mk(43, 'text', '姓名')];
const contact = mk(2, 'reference', '聯絡人', to('person'));
const own = [mk(1, 'reference', '客戶', to('firm')), contact, mk(3, 'text', '備註'), mk(4, 'reference', '舊客戶', to('firm'), 'Inactive')];
const header = [mk(11, 'reference', '表頭客戶', to('firm'))];
const rowFields = [mk(21, 'reference', '訂單', { ...to('order'), relation: 'detail' }), mk(22, 'reference', '收件人', to('person'))];

function mountDialog(field: DesignerField, moduleKey = 'order') {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(FieldEditorDialog, {
    props: { modelValue: true, moduleKey, blockId: 1, field },
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
}
type Dialog = ReturnType<typeof mountDialog>;
const select = (w: Dialog, testid: string) => w.findAllComponents(quasar.QSelect).find((s) => s.attributes('data-testid') === testid
  || s.element.closest(`[data-testid="${testid}"]`))!;
const options = (w: Dialog, testid: string) => (select(w, testid).props('options') as { label: string }[]).map((o) => o.label);
async function choose(w: Dialog, testid: string, value: unknown) {
  select(w, testid).vm.$emit('update:modelValue', value);
  await flushPromises();
}
const save = async () => {
  [...document.body.querySelectorAll('button')].find((b) => b.textContent?.includes('儲存'))!.click();
  await flushPromises();
};

describe('FieldEditorDialog parent filter', () => {
  let update: MockInstance<typeof dynamicApi.updateField>;
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    vi.spyOn(dynamicApi, 'getModule').mockImplementation(async (k) => (k === 'person' ? moduleOf(k, person)
      : k === 'row' ? moduleOf(k, rowFields, 'order') : k === 'order' ? moduleOf(k, own.concat(header)) : moduleOf(k, [])));
    vi.spyOn(dynamicApi, 'getModules').mockResolvedValue([]);
    vi.spyOn(dynamicApi, 'entities').mockResolvedValue([]);
    update = vi.spyOn(dynamicApi, 'updateField').mockResolvedValue(undefined as never);
  });
  afterEach(() => { vi.restoreAllMocks(); document.body.innerHTML = ''; });
  const sent = () => update.mock.calls.at(-1)![1].config;

  it('offers other active reference fields as parent, then candidate fields pointing at the same module', async () => {
    const w = mountDialog(contact);
    await flushPromises();
    expect(options(w, 'parent-source')).toEqual(['客戶', '表頭客戶']);
    await save();
    expect(sent()).not.toHaveProperty('parentFilter');

    await choose(w, 'parent-source', 'own:1');
    expect(options(w, 'parent-target')).toEqual(['所屬公司']);
    await choose(w, 'parent-target', 41);
    await save();
    expect(sent().parentFilter).toEqual({ sourceFieldId: 1, targetFieldId: 41 });
  });

  it('keeps an existing filter on save, and removes it when cleared', async () => {
    const filter = { sourceFieldId: 1, targetFieldId: 41 };
    const w = mountDialog({ ...contact, config: { ...contact.config, parentFilter: filter } });
    await flushPromises();
    await save();
    expect(sent().parentFilter).toEqual(filter);
    await choose(w, 'parent-source', null);
    await save();
    expect(sent()).not.toHaveProperty('parentFilter');
  });

  it('does not drop a half-filled or broken setting silently', async () => {
    const w = mountDialog({ ...contact, config: { ...contact.config, parentFilter: { sourceFieldId: 4, targetFieldId: 41 } } });
    await flushPromises();
    expect(options(w, 'parent-source')).toContain('舊客戶（已停用）');
    await choose(w, 'parent-source', 'own:1');
    await save();
    expect(sent().parentFilter).toEqual({ sourceFieldId: 1, targetFieldId: 0 }); // 後端回「比對欄位」錯誤，顯示在欄位上
  });

  it('a detail field can follow a header field', async () => {
    const w = mountDialog(rowFields[1]!, 'row');
    await flushPromises();
    expect(options(w, 'parent-source')).toContain('表頭：表頭客戶');
    await choose(w, 'parent-source', 'header:11');
    await choose(w, 'parent-target', 41);
    await save();
    expect(sent().parentFilter).toEqual({ sourceFieldId: 11, targetFieldId: 41, scope: 'header' });
  });

  it('shows no parent filter for a non-reference field or the detail link', async () => {
    for (const field of [own[2]!, rowFields[0]!]) {
      const w = mountDialog(field, field === rowFields[0] ? 'row' : 'order');
      await flushPromises();
      expect(document.body.querySelector('[data-testid="parent-filter-settings"]')).toBeNull();
      w.unmount();
    }
  });
});
