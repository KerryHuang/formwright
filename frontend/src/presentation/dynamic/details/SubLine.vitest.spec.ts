import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DynamicRecord, SchemaDetail, SchemaField, SchemaRule } from 'src/domain/dynamic/types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { buildDetailPayload, rowRuleState, subRowErrors, toRowStates, type DetailRowState } from './detail-rows';
import DetailGrid from './DetailGrid.vue';
import SubLineDrawer from './SubLineDrawer.vue';

// s2g5 C-05 子表（批號分配抽屜）：巢狀列狀態與送出、明細列的入口與已分配彙總、抽屜的依序建議。全部虛構。
const field = (id: number, type: SchemaField['type'], label: string, extra: Partial<SchemaField> = {}): SchemaField => ({
  id, key: `f_${id}`, type, label: { 'zh-TW': label }, options: [],
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false }, ...extra,
});
const sub = (allocation: SchemaDetail['allocation'] = {
  sumFieldKey: 'f_14', qtyFieldKey: 'f_23', needFieldKey: 'f_13',
  suggest: { balanceModuleKey: 'stock', dims: [{ side: 'line', fieldKey: 'f_12' }, { side: 'header', fieldKey: 'f_2' }], targetFieldKey: 'f_22' },
}): SchemaDetail => ({
  moduleKey: 'alloc', name: { 'zh-TW': '批號分配' }, parentFieldId: 21, parentFieldKey: 'f_21', titleFieldKey: null, rules: [],
  fields: [field(21, 'reference', '明細'), field(22, 'reference', '批', { reference: { kind: 'module', key: 'batch', name: {}, lightUrl: '/x' } as SchemaField['reference'] }), field(23, 'decimal', '數量')],
  ...(allocation && { allocation }),
});
const line = (s: SchemaDetail = sub()): SchemaDetail => ({
  moduleKey: 'line', name: { 'zh-TW': '明細' }, parentFieldId: 11, parentFieldKey: 'f_11', titleFieldKey: null, rules: [],
  fields: [field(11, 'reference', '單據'), field(12, 'reference', '品項'), field(13, 'decimal', '數量'), field(14, 'rollup', '已分配')],
  details: [s],
});
const record = (id: number, values: Record<string, unknown>, extra: Partial<DynamicRecord> = {}): DynamicRecord => ({
  id, moduleKey: 'm', title: '', values, references: {}, hostKey: null, ownerUserId: 'u', createdUserId: 'u', createdTime: '',
  modifiedUserId: 'u', modifiedTime: '', rowVersion: `v${id}`, ...extra,
});
const plugins = () => {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] as never[];
};

describe('子表列狀態與送出', () => {
  it('讀回的明細列帶子表列與快到期狀態', () => {
    const [row] = toRowStates([record(1, { f_13: 10 }, { details: { alloc: [record(5, { f_23: 4 }, { expiryState: 'soon' })] } })]);
    expect(row!.sub!.alloc).toHaveLength(1);
    expect(row!.sub!.alloc![0]!.expiryState).toBe('soon');
  });

  it('只改子表時，明細列以空 values 帶 details；新列與刪除照舊；對回錯誤用的 subUidAt', () => {
    const [kept, untouched] = toRowStates([
      record(1, { f_13: 10 }, { details: { alloc: [record(5, { f_23: 4 })] } }),
      record(2, { f_13: 3 }, { details: { alloc: [] } }),
    ]);
    const changed: DetailRowState = { ...kept!, sub: { alloc: [{ ...kept!.sub!.alloc![0]!, values: { f_23: 6 } }, { uid: 'n1', deleted: false, values: { f_23: 4 } }] } };
    const { items, uidAt, subUidAt } = buildDetailPayload([changed, untouched!]);
    expect(items).toEqual([{ id: 1, rowVersion: 'v1', values: {}, details: { alloc: [{ id: 5, rowVersion: 'v5', values: { f_23: 6 } }, { values: { f_23: 4 } }] } }]);
    expect(uidAt).toEqual([changed.uid]);
    expect(subUidAt[changed.uid]!.alloc).toEqual([changed.sub!.alloc![0]!.uid, 'n1']);
  });

  it('刪掉的明細列不送子表', () => {
    const [row] = toRowStates([record(1, {}, { details: { alloc: [record(5, { f_23: 4 })] } })]);
    const deleted = { ...row!, deleted: true, sub: { alloc: [{ ...row!.sub!.alloc![0]!, values: { f_23: 1 } }] } };
    expect(buildDetailPayload([deleted]).items).toEqual([{ id: 1, rowVersion: 'v1', _delete: true }]);
  });

  it('伺服器錯誤鍵 details.{子表}[j].{欄位} 對回子表列，details.{子表} 是整體錯誤', () => {
    const e = subRowErrors({ 'details.alloc[1].f_23': '數量必須大於 0', 'details.alloc': '最多 50 列', f_13: '別的' }, 'alloc', ['a', 'b']);
    expect(e.rows.get('b')).toEqual({ f_23: '數量必須大於 0' });
    expect(e.whole).toEqual(['最多 50 列']);
  });
});

describe('明細列的子表入口', () => {
  beforeEach(() => vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }));

  const mountGrid = (rows: DetailRowState[], extra: Record<string, unknown> = {}) => mount(DetailGrid, {
    props: { detail: line(), modelValue: rows, readonly: false, errors: new Map(), ...extra },
    global: { plugins: plugins() },
  });

  it('按鈕開抽屜，已分配不等於應分配時標示；相等時不標示', async () => {
    const [row] = toRowStates([record(1, { f_13: 10 }, { details: { alloc: [record(5, { f_23: 8 })] } })]);
    const w = mountGrid([row!]);
    const summary = w.get('[data-testid="sub-allocated-alloc"]');
    expect(summary.text()).toContain('已分配 8／10');
    expect(summary.attributes('data-short')).toBe('true');
    await w.get('[data-testid="open-sub-alloc"]').trigger('click');
    expect(w.emitted('open-sub')![0]).toEqual([row!.uid, 'alloc']);

    const [full] = toRowStates([record(2, { f_13: 8 }, { details: { alloc: [record(6, { f_23: 8 })] } })]);
    await w.setProps({ modelValue: [full!] });
    expect(w.get('[data-testid="sub-allocated-alloc"]').attributes('data-short')).toBeUndefined();
  });

  it('沒有分配描述（例如欄位看不到）只給按鈕、不給數字；子表有錯誤時列上提示', () => {
    const w = mount(DetailGrid, {
      props: { detail: line(sub(null as never)), modelValue: toRowStates([record(1, { f_13: 10 })]), readonly: true, errors: new Map(), subHasError: () => true },
      global: { plugins: plugins() },
    });
    expect(w.find('[data-testid="open-sub-alloc"]').exists()).toBe(true);
    expect(w.find('[data-testid="sub-allocated-alloc"]').exists()).toBe(false);
    expect(w.find('[data-testid="sub-error"]').exists()).toBe(true);
  });

  it('伺服器回的快到期、已過期才標示', () => {
    const rows = toRowStates([record(1, {}, { expiryState: 'expired' }), record(2, {})]);
    const w = mount(DetailGrid, { props: { detail: sub(), modelValue: rows, readonly: false, errors: new Map() }, global: { plugins: plugins() } });
    expect(w.findAll('[data-testid="expiry-expired"]')).toHaveLength(1);
    expect(w.get('[data-testid="expiry-expired"]').text()).toBe('已過期');
  });
});

describe('子表分配抽屜', () => {
  beforeEach(() => vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }));
  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = '';
  });

  function mountDrawer(row: DetailRowState, extra: Record<string, unknown> = {}) {
    return mount(SubLineDrawer, {
      props: {
        modelValue: true, detail: line(), row, rowIndex: 0, sub: sub(), readonly: false, errors: new Map(), wholeErrors: [],
        headerValues: { f_2: 7 }, headerFields: [field(2, 'reference', '倉庫')], ...extra,
      },
      attachTo: document.body,
      global: { plugins: plugins() },
    });
  }

  it('依序建議：以明細與表頭的維度和應分配量呼叫，已存的列標刪除、換上建議列', async () => {
    const spy = vi.spyOn(dynamicApi, 'getSuggestion').mockResolvedValue({
      balanceModuleKey: 'stock', need: 10, suggested: 10,
      rows: [{ dim: { id: 31, title: 'L1', expiryState: 'soon' }, qty: 6, onHand: 6 }, { dim: null, qty: 4, onHand: 4 }],
    });
    const [row] = toRowStates([record(1, { f_12: 3, f_13: 10 }, { details: { alloc: [record(5, { f_22: 40, f_23: 10 })] } })]);
    const w = mountDrawer(row!);
    await flushPromises();
    (document.querySelector('[data-testid="sub-line-suggest"]') as HTMLElement).click();
    await flushPromises();
    expect(spy).toHaveBeenCalledWith('stock', [3, 7], 10);
    const rows = w.emitted('update:rows')!.at(-1)![0] as DetailRowState[];
    expect(rows.map((r) => [r.id ?? null, r.deleted, r.values.f_22, r.values.f_23])).toEqual([[5, true, 40, 10], [null, false, 31, 6], [null, false, null, 4]]);
    expect(rows[1]!.references?.f_22).toEqual({ key: '31', title: 'L1', state: 'ok' });
    expect(rows[1]!.expiryState).toBe('soon');
  });

  it('既有子表列被列規則鎖住時不能重新建議：按鈕停用、提示原因，不呼叫也不刪鎖住的列（U3）', async () => {
    const spy = vi.spyOn(dynamicApi, 'getSuggestion');
    const lock: SchemaRule = { kind: 'readOnly', targets: ['*'], condition: { field: 23, op: 'eq', value: 10 }, options: [] };
    const locked = { ...sub(), rules: [lock] };
    const [row] = toRowStates([record(1, { f_12: 3, f_13: 10 }, { details: { alloc: [record(5, { f_22: 40, f_23: 10 })] } })]);
    const w = mountDrawer(row!, { sub: locked, detail: line(locked) });
    await flushPromises();
    const btn = document.querySelector('[data-testid="sub-line-suggest"]') as HTMLButtonElement;
    expect(btn.disabled).toBe(true);
    expect(document.querySelector('[data-testid="sub-line-suggest-locked"]')?.textContent).toContain('被規則鎖定');
    btn.click();
    await flushPromises();
    expect(spy).not.toHaveBeenCalled();
    expect(w.emitted('update:rows')).toBeUndefined();
  });

  it('列規則引用計算欄位時，依既有列存的值判定鎖定：不能重新建議，列狀態整列唯讀（最終審查 F前1）', async () => {
    const spy = vi.spyOn(dynamicApi, 'getSuggestion');
    const lock: SchemaRule = { kind: 'readOnly', targets: ['*'], condition: { field: 24, op: 'gt', value: 0 }, options: [] };
    const base = sub();
    const locked = { ...base, fields: [...base.fields, field(24, 'formula', '已出貨量')], rules: [lock] };
    const [row] = toRowStates([record(1, { f_12: 3, f_13: 10 }, { details: { alloc: [record(5, { f_22: 40, f_23: 10, f_24: 2 })] } })]);
    expect(rowRuleState(locked, row!.sub!.alloc![0]!).readOnlyAll).toBe(true);
    const w = mountDrawer(row!, { sub: locked, detail: line(locked) });
    await flushPromises();
    const btn = document.querySelector('[data-testid="sub-line-suggest"]') as HTMLButtonElement;
    expect(btn.disabled).toBe(true);
    btn.click();
    await flushPromises();
    expect(spy).not.toHaveBeenCalled();
    expect(w.emitted('update:rows')).toBeUndefined();
  });

  it('前面的維度沒填就不呼叫，提示先填哪個欄位', async () => {
    const spy = vi.spyOn(dynamicApi, 'getSuggestion');
    const [row] = toRowStates([record(1, { f_13: 10 })]);
    const w = mountDrawer(row!);
    const notify = vi.spyOn(w.vm.$q, 'notify');
    await flushPromises();
    (document.querySelector('[data-testid="sub-line-suggest"]') as HTMLElement).click();
    await flushPromises();
    expect(spy).not.toHaveBeenCalled();
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'warning', message: '請先填「品項」再建議' }));
  });

  it('API 失敗（403、定義損壞）照既有錯誤通知顯示伺服器訊息，分配不動', async () => {
    vi.spyOn(dynamicApi, 'getSuggestion').mockRejectedValue({ status: 403, message: '可用量受限，無法查詢' });
    const [row] = toRowStates([record(1, { f_12: 3, f_13: 10 })]);
    const w = mountDrawer(row!);
    const notify = vi.spyOn(w.vm.$q, 'notify');
    await flushPromises();
    (document.querySelector('[data-testid="sub-line-suggest"]') as HTMLElement).click();
    await flushPromises();
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'negative', message: '可用量受限，無法查詢' }));
    expect(w.emitted('update:rows')).toBeUndefined();
  });

  it('唯讀時沒有建議按鈕，表格唯讀；顯示已分配與不足標示', async () => {
    const [row] = toRowStates([record(1, { f_12: 3, f_13: 10 }, { details: { alloc: [record(5, { f_23: 4 })] } })]);
    mountDrawer(row!, { readonly: true });
    await flushPromises();
    expect(document.querySelector('[data-testid="sub-line-suggest"]')).toBeNull();
    expect(document.querySelector('[data-testid="add-row"]')).toBeNull();
    const summary = document.querySelector('[data-testid="sub-line-allocated"]')!;
    expect(summary.textContent).toContain('已分配 4／10');
    expect(summary.getAttribute('data-short')).toBe('true');
  });

  it('子表列預覽回的逐列小數位轉給表單', async () => {
    const [row] = toRowStates([record(1, { f_12: 3, f_13: 10 })]);
    const w = mountDrawer(row!);
    await flushPromises();
    const sc = new Map([['u1', { f_23: 2 }]]);
    w.findComponent(DetailGrid).vm.$emit('scales', sc);
    expect(w.emitted('scales')?.[0]).toEqual([sc]);
  });

  it('子表表格依抽屜實際寬度決定是否改卡片', async () => {
    const [row] = toRowStates([record(1, { f_12: 3, f_13: 10 })]);
    const w = mountDrawer(row!);
    await flushPromises();
    w.findComponent({ name: 'QResizeObserver' }).vm.$emit('resize', { width: 779, height: 400 });
    await flushPromises();
    expect(w.findComponent(DetailGrid).props('containerWidth')).toBe(779);
  });

  it('沒有建議描述就沒有建議按鈕', async () => {
    const [row] = toRowStates([record(1, { f_12: 3, f_13: 10 })]);
    mountDrawer(row!, { sub: sub({ sumFieldKey: 'f_14', qtyFieldKey: 'f_23' }) });
    await flushPromises();
    expect(document.querySelector('[data-testid="sub-line-suggest"]')).toBeNull();
  });
});
