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

// T-AN16（fl1 D-11）：勾選「入帳後仍可補」；不符資格時停用並顯示後端給的原因
const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const mk = (id: number, type: FieldType, label: string, config: Partial<DesignerField['config']> = {}): DesignerField =>
  ({ id, key: `f_${id}`, type, label: { 'zh-TW': label }, blockId: 1, sequence: id, status: 'Active', options: [], config: { ...base, ...config } });
const filed = mk(3, 'boolean', '已歸檔');
const amount = mk(2, 'decimal', '金額');
const x2 = mk(4, 'formula', '金額兩倍', { formula: '{2} * 2', resultType: 'number' });
const detail: ModuleDetail = {
  id: 1, key: 'doc', programCode: 'P', name: { 'zh-TW': '單據' }, status: 'Active', version: 1,
  blocks: [{ id: 1, label: { 'zh-TW': 'b' }, sequence: 1, collapsed: false, columns: 2, fields: [amount, filed, x2] }],
};

function mountDialog(field: DesignerField) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(FieldEditorDialog, {
    props: { modelValue: true, moduleKey: 'doc', blockId: 1, field },
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
}
const save = () => [...document.body.querySelectorAll('button')].find((b) => b.textContent?.includes('儲存'))!.click();
const toggle = (w: ReturnType<typeof mountDialog>) =>
  w.findAllComponents(quasar.QToggle).find((c) => c.attributes('data-testid') === 'editable-after-booking-toggle')!;

describe('FieldEditorDialog editableAfterBooking', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    vi.spyOn(dynamicApi, 'getModule').mockResolvedValue(detail);
    vi.spyOn(dynamicApi, 'getModules').mockResolvedValue([] as never);
    vi.spyOn(dynamicApi, 'entities').mockResolvedValue([]);
    vi.spyOn(dynamicApi, 'annotationEligibility').mockImplementation(async (_k, type, id) => (
      type === 'formula' ? { eligible: false, reason: '公式、彙總、自動編號、附件、狀態等計算或系統欄位不能設為入帳後仍可補' }
        : id === 2 ? { eligible: false, reason: '欄位被事件、檢查或分錄設定「過帳」引用，不能設為入帳後仍可補' }
          : { eligible: true, reason: null }));
  });
  afterEach(() => { vi.restoreAllMocks(); document.body.innerHTML = ''; });

  it('an eligible field can be ticked and the flag is sent with the config', async () => {
    const spy = vi.spyOn(dynamicApi, 'updateField').mockResolvedValue(undefined as never);
    const w = mountDialog(filed);
    await flushPromises();
    expect(document.body.textContent).toContain(zhTW.designer.editableAfterBookingHint);
    expect(toggle(w).props('disable')).toBe(false);
    toggle(w).vm.$emit('update:modelValue', true);
    await flushPromises();
    save();
    await flushPromises();
    expect(spy.mock.calls[0]![1].config.editableAfterBooking).toBe(true);
    w.unmount();
  });

  it('keeps an existing flag when another setting is saved', async () => {
    const spy = vi.spyOn(dynamicApi, 'updateField').mockResolvedValue(undefined as never);
    const w = mountDialog({ ...filed, config: { ...filed.config, editableAfterBooking: true } });
    await flushPromises();
    save();
    await flushPromises();
    expect(spy.mock.calls[0]![1].config.editableAfterBooking).toBe(true);
    w.unmount();
  });

  it('a formula field and a field an event reads are disabled with the server reason', async () => {
    const formula = mountDialog(x2);
    await flushPromises();
    expect(toggle(formula).props('disable')).toBe(true);
    expect(document.body.querySelector('[data-testid="editable-after-booking-reason"]')!.textContent).toContain('計算或系統欄位');
    formula.unmount();
    document.body.innerHTML = '';

    const used = mountDialog(amount);
    await flushPromises();
    expect(toggle(used).props('disable')).toBe(true);
    expect(document.body.querySelector('[data-testid="editable-after-booking-reason"]')!.textContent).toContain('「過帳」');
    expect(dynamicApi.annotationEligibility).toHaveBeenCalledWith('doc', 'decimal', 2);
    used.unmount();
  });

  it('an unflagged field is not sent with the flag', async () => {
    const spy = vi.spyOn(dynamicApi, 'updateField').mockResolvedValue(undefined as never);
    const w = mountDialog(filed);
    await flushPromises();
    save();
    await flushPromises();
    expect(spy.mock.calls[0]![1].config).not.toHaveProperty('editableAfterBooking');
    w.unmount();
  });

  it('a field of a detail module does not offer the toggle (header modules only)', async () => {
    vi.spyOn(dynamicApi, 'getModule').mockResolvedValue({ ...detail, detailOf: 'head' });
    const w = mountDialog(filed);
    await flushPromises();
    expect(document.body.querySelector('[data-testid="editable-after-booking"]')).toBeNull();
    w.unmount();
  });
});
