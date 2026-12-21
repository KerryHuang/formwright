import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DesignerField, FieldType, ModuleDetail } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import FieldEditorDialog from './FieldEditorDialog.vue';

const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const mk = (id: number, type: FieldType, label: string, config: Partial<DesignerField['config']> = {}): DesignerField =>
  ({ id, key: `f_${id}`, type, label: { 'zh-TW': label }, blockId: 1, sequence: id, status: 'Active', options: [], config: { ...base, ...config } });
const fields = [
  mk(1, 'reference', '單位', { refTarget: { kind: 'module', key: 'unit' }, lookup: { moduleId: 77, match: [] }, lockWhenReferenced: true }),
  mk(2, 'decimal', '換算率'),
  mk(3, 'decimal', '數量', { scaleFrom: { fieldId: 99, via: [1] } }),
  mk(4, 'currency', '單價', { perUnitOfFieldId: 2 }),
  mk(5, 'reference', '來源列', { refTarget: { kind: 'module', key: 'x' }, derive: [{ from: 50, to: 1 }] }),
];
const moduleOf: ModuleDetail = {
  id: 1, key: 'order', programCode: 'P', name: { 'zh-TW': '訂單' }, status: 'Active', version: 1,
  blocks: [{ id: 1, label: { 'zh-TW': 'b' }, sequence: 1, collapsed: false, columns: 2, fields }],
};

async function open(field: DesignerField) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(FieldEditorDialog, {
    props: { modelValue: true, moduleKey: 'order', blockId: 1, field }, attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
  await flushPromises();
  return w;
}
const block = () => document.body.querySelector('[data-testid="package-settings"]')?.textContent ?? '';

describe('FieldEditorDialog 積木包設定（唯讀）', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    vi.spyOn(dynamicApi, 'getModule').mockResolvedValue(moduleOf);
    vi.spyOn(dynamicApi, 'getModules').mockResolvedValue([
      { id: 77, key: 'uom', programCode: 'P1', name: { 'zh-TW': '換算單位' }, status: 'Active', version: 1, kind: 'standalone' },
    ] as never);
    vi.spyOn(dynamicApi, 'entities').mockResolvedValue([]);
  });
  afterEach(() => { vi.restoreAllMocks(); document.body.innerHTML = ''; });

  it('shows the lookup read-only and does not send it back', async () => {
    const spy = vi.spyOn(dynamicApi, 'updateField').mockResolvedValue(undefined as never);
    const w = await open(fields[0]!);
    expect(block()).toContain('查表帶值或候選：換算單位');
    expect(block()).toContain('被引用後不能修改');
    [...document.body.querySelectorAll('button')].find((b) => b.textContent?.includes('儲存'))!.click();
    await flushPromises();
    for (const key of ['lookup', 'scaleFrom', 'perUnitOfFieldId', 'lockWhenReferenced', 'derive'])
      expect(spy.mock.calls[0]![1].config).not.toHaveProperty(key);
    w.unmount();
  });

  it.each([
    [2, '小數位依：單位'], [3, '單價依比例換算：換算率'], [4, '由追溯列帶入並鎖定：單位'],
  ])('describes field %i', async (index, text) => {
    const w = await open(fields[index]!);
    expect(block()).toContain(text);
    w.unmount();
  });

  it.each([
    ['follow', '跟著使用者的部門：換算率'], ['snapshot', '新增時帶入使用者的部門：換算率'],
  ] as const)('describes a fromUser %s field and does not send it back', async (mode, text) => {
    const spy = vi.spyOn(dynamicApi, 'updateField').mockResolvedValue(undefined as never);
    const w = await open(mk(7, 'reference', '部門', { refTarget: { kind: 'entity', key: 'department' }, fromUser: { fieldId: 2, mode } }));
    expect(block()).toContain(text);
    [...document.body.querySelectorAll('button')].find((b) => b.textContent?.includes('儲存'))!.click();
    await flushPromises();
    expect(spy.mock.calls[0]![1].config).not.toHaveProperty('fromUser');
    w.unmount();
  });

  it('describes an active-only lookup (no source module)', async () => {
    const w = await open(mk(6, 'reference', '換算單位', { refTarget: { kind: 'module', key: 'unit' }, lookup: { moduleId: 0, match: [], activeFieldId: 12 } }));
    expect(block()).toContain('只列啟用的記錄');
    expect(block()).not.toContain('查表帶值或候選');
    w.unmount();
  });

  it('lists the status changes blocked once referenced (s4p2 object form)', async () => {
    const status = {
      ...mk(8, 'enum', '狀態', { lockWhenReferenced: { by: true, transitions: [{ from: 21, to: 20 }] } }),
      options: [20, 21].map((id, i) => ({ id, value: `opt_${id}`, label: { 'zh-TW': id === 20 ? '草稿' : '生效' }, sequence: i, active: true })),
    };
    const w = await open(status);
    expect(block()).toContain('被引用後不能做的狀態轉移：生效 → 草稿');
    expect(block()).not.toContain('被引用後不能修改');
    w.unmount();
  });

  it('shows no block for a plain field', async () => {
    const w = await open(fields[1]!);
    expect(document.body.querySelector('[data-testid="package-settings"]')).toBeNull();
    w.unmount();
  });
});
