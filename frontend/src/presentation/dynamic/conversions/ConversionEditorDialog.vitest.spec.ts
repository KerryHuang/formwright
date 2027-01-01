import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { Conversion, ConversionWhereSource, DesignerField, FieldType, ModuleDetail } from 'src/domain/dynamic/types';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { TEST_LIMITS } from 'src/stores/test-limits';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import ConversionEditorDialog from './ConversionEditorDialog.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: {
    updateConversion: vi.fn(), createConversion: vi.fn(), getModules: vi.fn(), getModule: vi.fn(), getWorkflow: vi.fn(),
    getConversionWhereOptions: vi.fn(), getConversionGroupOptions: vi.fn(),
  },
}));
const api = vi.mocked(dynamicApi);

const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const mk = (id: number, type: FieldType, label: string, config: Partial<DesignerField['config']> = {}, extra: Partial<DesignerField> = {}): DesignerField =>
  ({ id, key: `f_${id}`, type, label: { 'zh-TW': label }, blockId: 1, sequence: id, status: 'Active', options: [], config: { ...base, ...config }, ...extra });
const moduleOf = (key: string, fields: DesignerField[], detailOf?: string): ModuleDetail => ({
  id: 1, key, programCode: 'P', name: { 'zh-TW': key }, status: 'Active', version: 1, ...(detailOf && { detailOf }),
  blocks: [{ id: 1, label: { 'zh-TW': 'b' }, sequence: 1, collapsed: false, columns: 2, fields }],
});
const option = (id: number, label: string, active = true) => ({ id, value: `opt_${id}`, label: { 'zh-TW': label }, sequence: id, active });
const modules: Record<string, ModuleDetail> = {
  po: moduleOf('po', [mk(21, 'text', '廠商')]),
  receipt: moduleOf('receipt', [mk(71, 'reference', '來源採購', { readOnly: true, refTarget: { kind: 'module', key: 'po' } })]),
  'po-line': moduleOf('po-line', [
    mk(31, 'reference', '品項', { refTarget: { kind: 'module', key: 'item' } }), mk(32, 'integer', '數量'),
  ], 'po'),
  'receipt-line': moduleOf('receipt-line', [
    mk(81, 'reference', '來源明細', { readOnly: true, relation: 'lineTrace', refTarget: { kind: 'module', key: 'po-line' } }),
    mk(82, 'integer', '數量'),
    mk(83, 'reference', '別的追溯', { readOnly: true, relation: 'lineTrace', refTarget: { kind: 'module', key: 'quote-line' } }),
  ], 'receipt'),
  item: moduleOf('item', [mk(41, 'enum', '品項類型', {}, { options: [option(1, '實物'), option(2, '服務'), option(3, '舊類型', false)] })]),
};
const whereOptions: ConversionWhereSource[] = [
  { label: '採購明細', fields: [{ fieldId: 35, label: '收貨方式', options: [{ optionId: 5, label: '入庫' }] }] },
  { viaFieldId: 31, label: '品項', fields: [{ fieldId: 41, label: '品項類型', options: [{ optionId: 1, label: '實物' }, { optionId: 2, label: '服務' }] }] },
];
const conversion = (where?: NonNullable<Conversion['definition']['lines']>['where']): Conversion => ({
  key: 'p2r', name: { 'zh-TW': '採購轉進貨' }, sourceModuleKey: 'po', targetModuleKey: 'receipt', active: true,
  definition: {
    sourceStates: [], header: { sourceFieldId: 71, copy: [] },
    lines: {
      sourceModuleKey: 'po-line', targetModuleKey: 'receipt-line', sourceLineFieldId: 81, quantity: { from: 32, to: 82 }, copy: [], tolerancePercent: null,
      ...(where !== undefined && { where }),
    },
  },
});

async function mountDialog(c: Conversion, open = true) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(ConversionEditorDialog, {
    props: open ? { modelValue: true, conversion: c } : { modelValue: false },
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
  await flushPromises();
  return w;
}
type Wrapper = Awaited<ReturnType<typeof mountDialog>>;
const q = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const click = async (el: Element | null) => { (el as HTMLElement).click(); await flushPromises(); };
// QSelect passes data-testid on to an inner element, so the component is found by its attrs.
const select = (w: Wrapper, id: string) => w.findAllComponents(quasar.QSelect).find((s) => s.vm.$attrs['data-testid'] === id)!;
const pick = async (w: Wrapper, id: string, value: unknown) => { select(w, id).vm.$emit('update:modelValue', value); await flushPromises(); };
const optionsOf = (w: Wrapper, id: string) => select(w, id).props('options') as { value: number; label: string; disable?: boolean }[];
const checkbox = (label: string) => [...q('conversion-where-options')!.querySelectorAll('[role="checkbox"]')]
  .find((e) => e.textContent?.trim() === label) as HTMLElement | undefined;
const save = () => click(q('conversion-save'));
const sent = () => api.updateConversion.mock.calls.at(-1)![1] as Conversion;

describe('ConversionEditorDialog 明細條件（pb1 D-12）', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.getModules.mockResolvedValue(Object.values(modules).map((m) => ({
      id: m.id, key: m.key, programCode: 'P', name: m.name, status: 'Active', version: 1, kind: 'standalone', detailOf: m.detailOf,
    })) as never);
    api.getModule.mockImplementation(async (k) => modules[k]!);
    api.getWorkflow.mockRejectedValue({ status: 404 });
    api.getConversionWhereOptions.mockResolvedValue(whereOptions);
    api.updateConversion.mockImplementation(async (_k, c) => c);
  });
  afterEach(() => { document.body.innerHTML = ''; });

  it.each([['成功', null], ['失敗', { status: 400, errors: { key: ['代號重複'] } }]])('#634：儲存%s晚到，框已經關掉再開，不關掉新的、不把錯誤寫進去', async (_how, error) => {
    let finish: () => void = () => undefined;
    api.updateConversion.mockImplementationOnce((_k, c) => new Promise((resolve, reject) => { finish = () => (error ? reject(error) : resolve(c)); }));
    const c = conversion();
    const w = await mountDialog(c);
    await save();
    expect(api.updateConversion).toHaveBeenCalled();
    await w.setProps({ modelValue: false });
    await w.setProps({ modelValue: true, conversion: c });
    finish();
    await flushPromises();
    await flushPromises();
    expect(w.emitted('update:modelValue')).toBeUndefined();
    expect(w.text() + document.body.querySelector('.q-dialog')!.textContent).not.toContain('代號重複');
    w.unmount();
  });

  it('ConversionEditorDialog: 未改條件時存檔保留既有 where', async () => {
    const c = conversion({ viaFieldId: 31, fieldId: 41, optionIds: [1] });
    const w = await mountDialog(c);
    await save();
    expect(sent()).toEqual(c);
    w.unmount();
  });

  it('可選項目讀不到時，既有 where 仍原樣存回', async () => {
    api.getConversionWhereOptions.mockRejectedValue({ status: 500 });
    const c = conversion({ fieldId: 35, optionIds: [5] });
    const w = await mountDialog(c);
    await save();
    expect(sent()).toEqual(c);
    w.unmount();
  });

  it('模組清單還沒載入就開啟編輯：來源有多個明細模組時，已存的明細模組不會被清掉', async () => {
    const list = await api.getModules();
    let loaded!: (v: typeof list) => void;
    api.getModules.mockReturnValue(new Promise((r) => { loaded = r; }));
    const c = conversion();
    const w = await mountDialog(c, false);
    await w.setProps({ modelValue: true, conversion: c });
    await flushPromises();
    loaded([...list, { ...list.find((m) => m.key === 'po-line')!, id: 99, key: 'po-op' }]);
    await flushPromises();
    await save();
    expect(sent()).toEqual(c);
    w.unmount();
  });

  it('沒有條件的轉換存檔不帶 where', async () => {
    const w = await mountDialog(conversion());
    expect(q('conversion-where-clear')).toBeNull();
    await save();
    expect('where' in sent().definition.lines!).toBe(false);
    w.unmount();
  });

  it('依 whereOptions 列出明細本身與參照欄位', async () => {
    const w = await mountDialog(conversion());
    expect(api.getConversionWhereOptions).toHaveBeenCalledWith('po-line');
    expect(q('conversion-where')!.textContent).toContain('只轉符合條件的明細（選填）');
    expect(optionsOf(w, 'conversion-where-via').map((o) => o.label)).toEqual(['明細本身', '品項']);
    await pick(w, 'conversion-where-via', 0);
    expect(optionsOf(w, 'conversion-where-field').map((o) => o.label)).toEqual(['收貨方式']);
    w.unmount();
  });

  it('選參照欄位與選項後送出 where', async () => {
    const w = await mountDialog(conversion());
    await pick(w, 'conversion-where-via', 31);
    await pick(w, 'conversion-where-field', 41);
    await click(checkbox('實物')!);
    await click(checkbox('服務')!);
    await save();
    expect(sent().definition.lines!.where).toEqual({ viaFieldId: 31, fieldId: 41, optionIds: [1, 2] });
    w.unmount();
  });

  it('選明細本身時不帶 viaFieldId', async () => {
    const w = await mountDialog(conversion({ viaFieldId: 31, fieldId: 41, optionIds: [1] }));
    await pick(w, 'conversion-where-via', 0);
    await pick(w, 'conversion-where-field', 35);
    await click(checkbox('入庫')!);
    await save();
    expect(sent().definition.lines!.where).toStrictEqual({ fieldId: 35, optionIds: [5] });
    w.unmount();
  });

  it('清除條件送出 null', async () => {
    const w = await mountDialog(conversion({ viaFieldId: 31, fieldId: 41, optionIds: [1] }));
    await click(q('conversion-where-clear'));
    expect(q('conversion-where-field')).toBeNull();
    await save();
    expect(sent().definition.lines!.where).toBeNull();
    w.unmount();
  });

  it('既有 where 讀回', async () => {
    const w = await mountDialog(conversion({ viaFieldId: 31, fieldId: 41, optionIds: [1] }));
    expect(select(w, 'conversion-where-via').props('modelValue')).toBe(31);
    expect(select(w, 'conversion-where-field').props('modelValue')).toBe(41);
    expect(checkbox('實物')!.getAttribute('aria-checked')).toBe('true');
    expect(checkbox('服務')!.getAttribute('aria-checked')).toBe('false');
    w.unmount();
  });

  it('已停用的現值仍列出並標示，取消勾選後不能再選', async () => {
    const w = await mountDialog(conversion({ viaFieldId: 31, fieldId: 41, optionIds: [1, 3] }));
    expect(checkbox('舊類型（已停用）')!.getAttribute('aria-checked')).toBe('true');
    await click(checkbox('舊類型（已停用）')!);
    expect(checkbox('舊類型（已停用）')).toBeUndefined();
    await save();
    expect(sent().definition.lines!.where).toEqual({ viaFieldId: 31, fieldId: 41, optionIds: [1] });
    w.unmount();
  });

  it('存檔被擋時顯示後端訊息', async () => {
    api.updateConversion.mockRejectedValue({ status: 400, errors: { 'definition.lines.where': ['明細條件必須是下拉欄位'] } });
    const w = await mountDialog(conversion());
    await pick(w, 'conversion-where-via', 31);
    await save();
    expect(q('conversion-errors')!.textContent).toContain('明細條件必須是下拉欄位');
    w.unmount();
  });

  it('換來源明細模組時清掉條件與明細追溯欄位', async () => {
    const w = await mountDialog(conversion({ viaFieldId: 31, fieldId: 41, optionIds: [1] }));
    await pick(w, 'conversion-lines-source', 'other-line');
    expect(q('conversion-where-clear')).toBeNull();
    expect(select(w, 'conversion-source-line-field').props('modelValue')).toBeNull();
    w.unmount();
  });

  it('追溯欄位列出整數欄位與指向來源明細的明細追溯欄位', async () => {
    const w = await mountDialog(conversion());
    expect(optionsOf(w, 'conversion-source-line-field').map((o) => o.value)).toEqual([81, 82]);
    w.unmount();
  });

  it('390 寬：對話框不設固定最小寬度，條件段欄位直排', async () => {
    const w = await mountDialog(conversion({ viaFieldId: 31, fieldId: 41, optionIds: [1] }));
    expect(q('conversion-where')!.closest<HTMLElement>('.q-card')!.style.minWidth).toBe('');
    for (const id of ['conversion-where-via', 'conversion-where-field']) {
      expect(select(w, id).element.closest('.col-12')).not.toBeNull();
    }
    w.unmount();
  });
});

describe('ConversionEditorDialog 允許超轉比例（#184）', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.getModules.mockResolvedValue(Object.values(modules).map((m) => ({
      id: m.id, key: m.key, programCode: 'P', name: m.name, status: 'Active', version: 1, kind: 'standalone', detailOf: m.detailOf,
    })) as never);
    api.getModule.mockImplementation(async (k) => modules[k]!);
    api.getWorkflow.mockRejectedValue({ status: 404 });
    api.getConversionWhereOptions.mockResolvedValue(whereOptions);
    api.updateConversion.mockImplementation(async (_k, c) => c);
  });
  afterEach(() => { document.body.innerHTML = ''; });

  const field = () => document.body.querySelector('input[data-testid="conversion-tolerance"]') as HTMLInputElement | null;
  const fill = async (v: string) => { field()!.value = v; field()!.dispatchEvent(new Event('input')); await flushPromises(); };
  const withTolerance = (percent: number) => {
    const c = conversion();
    c.definition.lines!.tolerancePercent = percent;
    return c;
  };

  it('TOL-01: 填 5 存檔送出，重新開啟讀回 5', async () => {
    const w = await mountDialog(conversion());
    expect(field()!.closest('.q-field')!.textContent).toContain('允許超轉比例（%）');
    expect(document.body.textContent).toContain('0 代表不能超過來源數量；來源明細的數量也不能改到讓已轉出的量超過這個上限。');
    await fill('5');
    await save();
    expect(sent().definition.lines!.tolerancePercent).toBe(5);
    w.unmount();
    document.body.innerHTML = '';
    const again = await mountDialog(withTolerance(5));
    expect(field()!.value).toBe('5');
    again.unmount();
  });

  it('清空送 null；超出範圍照送，顯示後端訊息', async () => {
    api.updateConversion.mockRejectedValueOnce({ status: 400, errors: { 'definition.lines.tolerancePercent': ['允許超轉比例必須介於 0 到 100，小數最多兩位'] } });
    const w = await mountDialog(withTolerance(5));
    await fill('101');
    await save();
    expect(sent().definition.lines!.tolerancePercent).toBe(101);
    expect(q('conversion-errors')!.textContent).toContain('允許超轉比例必須介於 0 到 100，小數最多兩位');
    await fill('');
    await save();
    expect(sent().definition.lines!.tolerancePercent).toBeNull();
    w.unmount();
  });

  it('s4p3 K-09 [ui]：「轉出後改數量也要檢查上限」預設打開、不送 limit；關掉送 onConvert，重開讀回關閉', async () => {
    const toggle = () => document.body.querySelector('[data-testid="conversion-limit-on-save"]') as HTMLElement;
    const w = await mountDialog(conversion());
    expect(toggle().textContent).toContain('轉出後改數量也要檢查上限');
    expect(toggle().getAttribute('aria-checked')).toBe('true');
    await save();
    expect(sent().definition.lines).not.toHaveProperty('limit');
    toggle().click();
    await flushPromises();
    await save();
    expect(sent().definition.lines!.limit).toBe('onConvert');
    w.unmount();
    document.body.innerHTML = '';
    const c = conversion();
    c.definition.lines!.limit = 'onConvert';
    const again = await mountDialog(c);
    expect(toggle().getAttribute('aria-checked')).toBe('false');
    again.unmount();
  });

  it('TOL-01: 沒有轉換明細的轉換看不到比例欄位', async () => {
    const c = conversion();
    delete c.definition.lines;
    const w = await mountDialog(c);
    expect(field()).toBeNull();
    w.unmount();
  });
});

describe('ConversionEditorDialog 扣量履約欄位（s2e §5.6、D-F3）', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.getModules.mockResolvedValue(Object.values(modules).map((m) => ({
      id: m.id, key: m.key, programCode: 'P', name: m.name, status: 'Active', version: 1, kind: 'standalone', detailOf: m.detailOf,
    })) as never);
    api.getModule.mockImplementation(async (k) => modules[k]!);
    api.getWorkflow.mockRejectedValue({ status: 404 });
    api.getConversionWhereOptions.mockResolvedValue(whereOptions);
  });
  afterEach(() => { document.body.innerHTML = ''; });

  it('唯讀顯示積木包宣告的扣量履約欄位名稱', async () => {
    const c = conversion();
    c.definition.lines!.fulfillsFieldId = 32;
    await mountDialog(c);
    expect(q('conversion-fulfills')?.textContent).toContain('數量');
    expect(q('conversion-fulfills')?.querySelector('input, select')).toBeNull();
  });

  it('唯讀提示積木包宣告的任一成立明細條件（s3c K-11）', async () => {
    const c = conversion();
    c.definition.lines!.anyOf = [{ fieldId: 32, optionIds: [1] }, { fieldId: 32, optionIds: [2], onEmpty: 'match' }];
    await mountDialog(c);
    expect(q('conversion-any-of')?.textContent).toContain('2');
    expect(q('conversion-any-of')?.querySelector('input, select')).toBeNull();
  });

  it('沒有宣告時不顯示', async () => {
    await mountDialog(conversion());
    expect(q('conversion-any-of')).toBeNull();
    expect(q('conversion-fulfills')).toBeNull();
    expect(q('conversion-same')).toBeNull();
  });

  it('唯讀顯示積木包宣告的表頭一致欄位（s2g2 C-18）', async () => {
    const c = conversion();
    c.definition.header.same = [71];
    await mountDialog(c);
    expect(q('conversion-same')?.textContent).toContain('來源採購');
    expect(q('conversion-same')?.querySelector('input, select')).toBeNull();
  });
});

describe('ConversionEditorDialog 依欄位分組（s4p K-01、K-08）', () => {
  const groupOptions = {
    sources: [
      { label: '採購明細', fields: [{ fieldId: 31, label: '品項', kind: 'reference:item' }, { fieldId: 32, label: '數量', kind: 'integer' }] },
      { viaFieldId: 31, label: '品項', fields: [{ fieldId: 42, label: '主要供應商', kind: 'reference:partner' }] },
    ],
    targets: [{ fieldId: 72, label: '供應商', kind: 'reference:partner' }, { fieldId: 73, label: '批次', kind: 'integer' }],
    maxKeys: 3,
  };
  const grouped = (groupBy: NonNullable<Conversion['definition']['lines']>['groupBy'], headerFromLines?: { fn: 'min' | 'max'; from: number; to: number }[]): Conversion => {
    const c = conversion();
    return { ...c, definition: { ...c.definition, lines: { ...c.definition.lines!, groupBy, ...(headerFromLines && { headerFromLines }) } } };
  };
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.getModules.mockResolvedValue(Object.values(modules).map((m) => ({
      id: m.id, key: m.key, programCode: 'P', name: m.name, status: 'Active', version: 1, kind: 'standalone', detailOf: m.detailOf,
    })) as never);
    api.getModule.mockImplementation(async (k) => modules[k]!);
    api.getWorkflow.mockRejectedValue({ status: 404 });
    api.getConversionWhereOptions.mockResolvedValue(whereOptions);
    api.getConversionGroupOptions.mockResolvedValue(groupOptions);
    api.updateConversion.mockImplementation(async (_k, c) => c);
  });
  afterEach(() => { document.body.innerHTML = ''; });

  it('keeps a loaded groupBy and never sends headerFromLines; shows how many header values come from the lines', async () => {
    const c = grouped([{ viaFieldId: 31, fieldId: 42, to: 72 }], [{ fn: 'min', from: 32, to: 73 }]);
    const w = await mountDialog(c);
    expect(api.getConversionGroupOptions).toHaveBeenCalledWith('po-line', 'receipt');
    expect(q('conversion-group-header-from-lines')!.textContent).toContain('1');
    await save();
    expect(sent().definition.lines!.groupBy).toEqual([{ viaFieldId: 31, fieldId: 42, to: 72 }]);
    expect(sent().definition.lines).not.toHaveProperty('headerFromLines');
    w.unmount();
  });

  it('offers only target fields of the same kind, then sends the pair', async () => {
    const w = await mountDialog(conversion());
    await click(q('conversion-group-add'));
    expect(optionsOf(w, 'conversion-group-field-0').map((o) => o.label)).toEqual(['品項', '數量', '品項／主要供應商']);
    await pick(w, 'conversion-group-field-0', '31:42');
    expect(optionsOf(w, 'conversion-group-to-0').map((o) => o.label)).toEqual(['供應商']);
    await pick(w, 'conversion-group-to-0', 72);
    await save();
    expect(sent().definition.lines!.groupBy).toEqual([{ viaFieldId: 31, fieldId: 42, to: 72 }]);
    w.unmount();
  });

  it('one per line replaces the field pairs; clearing sends null', async () => {
    const w = await mountDialog(grouped([{ fieldId: 32, to: 73 }]));
    await click(q('conversion-group-row'));
    await save();
    expect(sent().definition.lines!.groupBy).toEqual([{ row: true }]);
    await click(q('conversion-group-clear'));
    await save();
    expect(sent().definition.lines!.groupBy).toBeNull();
    w.unmount();
  });
});

describe('ConversionEditorDialog 超轉上限（#239）', () => {
  beforeEach(() => { vi.clearAllMocks(); });
  afterEach(() => { document.body.innerHTML = ''; });

  it('#239 超轉比例輸入框的 max 來自 limits.tolerancePercent', async () => {
    await mountDialog(conversion());
    useIdentityStore().setNameLimits({ ...TEST_LIMITS, tolerancePercent: 30 });
    await flushPromises();
    expect(document.body.querySelector('input[data-testid="conversion-tolerance"]')!.getAttribute('max')).toBe('30');
  });
});
