import { createPinia, setActivePinia } from 'pinia';
import { afterEach, describe, expect, it, vi as vitest } from 'vitest';
import { setBusinessOffset } from 'src/domain/dynamic/business-time';
import { i18n } from 'src/boot/i18n';
import { useIdentityStore } from 'src/stores/use-identity-store';
import sharedOperators from '../../../../shared/filter-operators.json';
import enUS from 'shared/i18n/en-US/ui.json';
import th from 'shared/i18n/th/ui.json';
import vi from 'shared/i18n/vi/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { FieldType, SchemaField, SchemaReference } from 'src/domain/dynamic/types';
import { atRecordScale, defaultValueOf, fieldTypeRegistry, normalizeForRules, operatorsFor, parentPickerProps } from './field-type-registry';

const ALL: FieldType[] = ['text', 'textarea', 'integer', 'decimal', 'currency', 'percent', 'date', 'datetime', 'time', 'boolean', 'email', 'phone', 'url', 'enum', 'multienum', 'user', 'formula', 'autonumber', 'reference', 'rollup', 'attachment'];

function f(type: FieldType, scale?: number, options: SchemaField['options'] = []): SchemaField {
  return { id: 1, key: 'k', type, label: { 'zh-TW': '欄' }, options, config: { required: false, readOnly: false, showInList: true, isFilterable: true, isSortable: true, scale } };
}
const opts = [
  { value: 'opt_1', label: { 'zh-TW': '甲', 'en-US': 'A' }, active: true },
  { value: 'opt_2', label: { 'zh-TW': '乙' }, active: false },
];

describe('fieldTypeRegistry filter operators', () => {
  it('operatorsFor matches every key of the shared fixture', () => {
    const shared = sharedOperators as Record<string, string[]>;
    for (const t of ALL) {
      const field = t === 'formula' || t === 'rollup' ? { ...f(t), config: { ...f(t).config, resultType: 'number' as const } } : f(t);
      expect(operatorsFor(field), t).toEqual(shared[t]);
    }
    const dateFormula = { ...f('formula'), config: { ...f('formula').config, resultType: 'date' as const } };
    expect(operatorsFor(dateFormula)).toEqual(shared['formula:date']);
    expect(Object.keys(shared).sort()).toEqual([...ALL, 'formula:date', 'rollup:date'].sort());
  });

  it('rollup operators follow resultType', () => {
    const shared = sharedOperators as Record<string, string[]>;
    const rollup = (resultType: 'number' | 'currency' | 'date'): SchemaField =>
      ({ ...f('rollup'), config: { ...f('rollup').config, resultType } });
    expect(operatorsFor(rollup('date'))).toEqual(shared['rollup:date']);
    expect(operatorsFor(rollup('currency'))).toEqual(shared.rollup);
    expect(fieldTypeRegistry.rollup.filterInput(rollup('date'), 'gt')?.component).toBe(fieldTypeRegistry.date.component);
  });

  it('filterInput picks components per operator', () => {
    expect(fieldTypeRegistry.date.filterInput(f('date'), 'withinNextDays')?.props).toMatchObject({ scale: 0 });
    expect(fieldTypeRegistry.date.filterInput(f('date'), 'gt')?.props).not.toHaveProperty('withTime');
    expect(fieldTypeRegistry.datetime.filterInput(f('datetime'), 'gt')?.props).toMatchObject({ withTime: true });
    expect(fieldTypeRegistry.text.filterInput(f('text'), 'isEmpty')).toBeUndefined();
    const multi = fieldTypeRegistry.enum.filterInput(f('enum', undefined, opts), 'in');
    expect(multi?.props).toMatchObject({ multiple: true });
    expect((multi?.props.options as { disable: boolean }[]).every((o) => !o.disable)).toBe(true);
    expect(fieldTypeRegistry.enum.filterInput(f('enum', undefined, opts), 'eq')?.props).toMatchObject({ multiple: false });
    expect(fieldTypeRegistry.integer.filterInput(f('integer'), 'between')?.component).toBe(fieldTypeRegistry.integer.component);
    expect(fieldTypeRegistry.boolean.filterInput(f('boolean'), 'eq')?.component).toBe(fieldTypeRegistry.boolean.component);
  });

  it('i18n has every operator label in all four locales', () => {
    const ops = ['eq', 'ne', 'in', 'notIn', 'gt', 'gte', 'lt', 'lte', 'between', 'contains', 'startsWith', 'withinNextDays', 'withinLastDays', 'isEmpty', 'isNotEmpty'];
    for (const loc of [zhTW, enUS, th, vi]) {
      const op = (loc as unknown as { dynamic: { op: Record<string, unknown> } }).dynamic.op;
      for (const k of ops) expect(typeof op[k], k).toBe('string');
      const me = op.multienum as Record<string, string>;
      expect(typeof me.in).toBe('string');
      expect(typeof me.notIn).toBe('string');
    }
    expect(zhTW.dynamic.op.eq).toBe('等於');
    expect(zhTW.dynamic.op.multienum.in).toBe('含任一');
  });
});

describe('fieldTypeRegistry reference', () => {
  const ref = (kind: 'module' | 'entity'): SchemaField => ({
    ...f('reference'), reference: { kind, key: 'x', name: { 'zh-TW': 'X' }, lightUrl: '/modules/x/records/light' },
  });
  const ok = (field: SchemaField, v: unknown) => fieldTypeRegistry.reference.zod(field).safeParse(v).success;

  it('reference zod accepts number for module target and string for entity target', () => {
    expect(ok(ref('module'), 42)).toBe(true);
    expect(ok(ref('entity'), 'M-0001')).toBe(true);
    expect(ok(ref('entity'), true)).toBe(false);
    expect(ok(ref('module'), { a: 1 })).toBe(false);
    expect(ok(ref('module'), null)).toBe(true);
    expect(fieldTypeRegistry.reference.zod({ ...ref('module'), config: { ...f('reference').config, required: true } }).safeParse('').success).toBe(false);
  });

  it('reference filter operators match shared json', () => {
    expect(operatorsFor(ref('module'))).toEqual((sharedOperators as Record<string, string[]>).reference);
  });

  it('a guarded reference picks through pickUrl, while filters keep listing every target', () => {
    const pickUrl = '/modules/x/records/light?sourceModule=order&sourceField=f_7';
    const guarded: SchemaField = { ...ref('module'), reference: { ...ref('module').reference!, pickUrl } };
    expect(fieldTypeRegistry.reference.props(guarded, 'zh-TW')).toMatchObject({ lightUrl: pickUrl });
    expect(fieldTypeRegistry.reference.filterInput(guarded, 'eq')?.props).toMatchObject({ lightUrl: '/modules/x/records/light' });
  });

  it('reference props and filter inputs use PopupSelect', () => {
    expect(fieldTypeRegistry.reference.props(ref('module'), 'zh-TW')).toMatchObject({ lightUrl: '/modules/x/records/light', valueKind: 'number' });
    expect(fieldTypeRegistry.reference.props(ref('entity'), 'zh-TW')).toMatchObject({ valueKind: 'string' });
    expect(fieldTypeRegistry.reference.filterInput(ref('module'), 'eq')?.props).toMatchObject({ multiple: false });
    expect(fieldTypeRegistry.reference.filterInput(ref('module'), 'notIn')?.props).toMatchObject({ multiple: true });
    expect(fieldTypeRegistry.reference.filterInput(ref('module'), 'isEmpty')).toBeUndefined();
    expect(fieldTypeRegistry.reference.format(42, ref('module'), 'zh-TW')).toBe('42');
  });
});

describe('fieldTypeRegistry', () => {
  it('registry covers all field types', () => {
    expect(Object.keys(fieldTypeRegistry).sort()).toEqual([...ALL].sort());
    for (const t of ALL) {
      const e = fieldTypeRegistry[t];
      expect(e.component).toBeTruthy();
      expect(typeof e.props).toBe('function');
      expect(typeof e.zod).toBe('function');
      expect(typeof e.format).toBe('function');
    }
  });

  it('format renders multienum labels joined by 、 in schema order, unknown raw', () => {
    const field = f('multienum', undefined, opts);
    expect(fieldTypeRegistry.multienum.format(['opt_2', 'opt_1', 'opt_9'], field, 'zh-TW')).toBe('甲、乙、opt_9');
    expect(fieldTypeRegistry.multienum.format(['opt_1'], field, 'en-US')).toBe('A');
  });

  it('formula format follows resultType', () => {
    const fx = (resultType: 'number' | 'currency' | 'date', scale?: number): SchemaField =>
      ({ ...f('formula', scale), config: { ...f('formula', scale).config, resultType } });
    expect(fieldTypeRegistry.formula.format(1234.5, fx('number'), 'zh-TW')).toBe('1,234.5');
    expect(fieldTypeRegistry.formula.format(1234.5, fx('currency', 2), 'zh-TW')).toBe('1,234.50');
    expect(fieldTypeRegistry.formula.format('2026-11-03', fx('date'), 'zh-TW')).toBe('2026-11-03');
  });

  it('#531 number formulas and rollups group thousands like amount fields, without padding zeros', () => {
    const num = (type: 'formula' | 'rollup', scale: number): SchemaField => ({ ...f(type, scale), config: { ...f(type, scale).config, resultType: 'number' } });
    for (const t of ['formula', 'rollup'] as const) {
      expect(fieldTypeRegistry[t].format(1234567.5, num(t, 6), 'zh-TW')).toBe('1,234,567.5');
      expect(fieldTypeRegistry[t].format(-11957, num(t, 6), 'zh-TW')).toBe('-11,957');
      expect(fieldTypeRegistry[t].format(1234.5, num(t, 6), 'vi')).toBe('1.234,5');
      expect(fieldTypeRegistry[t].format(0, num(t, 2), 'zh-TW')).toBe('0');
      expect(fieldTypeRegistry[t].format(null, num(t, 2), 'zh-TW')).toBe('');
    }
    // 整數、小數欄位照舊照原值（只有公式型數字欄位改）
    expect(fieldTypeRegistry.decimal.format(1234.5, f('decimal', 2), 'zh-TW')).toBe('1234.5');
  });

  it('rollup is read-only and formats by resultType', () => {
    const rx = (resultType: 'number' | 'currency' | 'date', scale?: number): SchemaField =>
      ({ ...f('rollup', scale), config: { ...f('rollup', scale).config, resultType } });
    expect(fieldTypeRegistry.rollup.props(rx('number'), 'zh-TW')).toMatchObject({ readonly: true });
    expect(fieldTypeRegistry.rollup.format(1234567.5, rx('currency', 2), 'zh-TW')).toBe('1,234,567.50');
    expect(fieldTypeRegistry.rollup.format(12, rx('number', 0), 'zh-TW')).toBe('12');
    expect(fieldTypeRegistry.rollup.format('2026-11-03', rx('date'), 'zh-TW')).toBe('2026-11-03');
    expect(fieldTypeRegistry.rollup.zod(rx('number')).safeParse(5).success).toBe(true);
  });

  it('rollup currency null formats empty', () => {
    const cur = (type: 'rollup' | 'formula'): SchemaField => ({ ...f(type, 2), config: { ...f(type, 2).config, resultType: 'currency' } });
    for (const t of ['rollup', 'formula'] as const) {
      expect(fieldTypeRegistry[t].format(null, cur(t), 'zh-TW'), t).toBe('');
      expect(fieldTypeRegistry[t].format(undefined, cur(t), 'zh-TW'), t).toBe('');
    }
  });

  it('formula and autonumber are read-only in forms and accept any stored value', () => {
    for (const t of ['formula', 'autonumber'] as FieldType[]) {
      expect(fieldTypeRegistry[t].props(f(t), 'zh-TW')).toMatchObject({ readonly: true });
      expect(fieldTypeRegistry[t].format('REP-202611-0001', f(t), 'zh-TW')).toBe('REP-202611-0001');
    }
  });

  it('formula filter input follows resultType', () => {
    const date = { ...f('formula'), config: { ...f('formula').config, resultType: 'date' as const } };
    expect(fieldTypeRegistry.formula.filterInput(date, 'gt')?.component).toBe(fieldTypeRegistry.date.component);
    expect(fieldTypeRegistry.formula.filterInput(f('formula', 3), 'gt')?.props).toMatchObject({ scale: 3 });
    expect(fieldTypeRegistry.formula.filterInput(f('formula'), 'isEmpty')).toBeUndefined();
  });

  it('format renders enum label', () => {
    expect(fieldTypeRegistry.enum.format('opt_2', f('enum', undefined, opts), 'zh-TW')).toBe('乙');
  });

  it('currency with a per-record scale source does not pad to the schema scale (s3c6 walkthrough)', () => {
    // 位數來源（例：幣別的金額位數）決定每筆的實際位數，伺服器已取位；schema 的 scale 是上限 6，不能補成 31,500.000000
    const withSource = (type: 'currency' | 'formula' | 'rollup'): SchemaField =>
      ({ ...f(type, 6), config: { ...f(type, 6).config, resultType: 'currency', scaleFrom: { fieldId: 9 } } });
    for (const t of ['currency', 'formula', 'rollup'] as const) {
      expect(fieldTypeRegistry[t].format(31500, withSource(t), 'zh-TW'), t).toBe('31,500');
      expect(fieldTypeRegistry[t].format(1234.5, withSource(t), 'zh-TW'), t).toBe('1,234.5');
      expect(fieldTypeRegistry[t].format(0.123456, withSource(t), 'zh-TW'), t).toBe('0.123456');
    }
  });

  it('format renders currency with thousands separator', () => {
    expect(fieldTypeRegistry.currency.format(1234567.5, f('currency', 2), 'zh-TW')).toBe('1,234,567.50');
    expect(fieldTypeRegistry.currency.format(1234, f('currency'), 'zh-TW')).toBe('1,234.00');
  });

  it('user format shows the display name, falling back to the id for unknown users', () => {
    setActivePinia(createPinia());
    useIdentityStore().setUsers([{ userId: 'sales01', displayName: '王小明' }]);
    expect(fieldTypeRegistry.user.format('sales01', f('user'), 'zh-TW')).toBe('王小明');
    expect(fieldTypeRegistry.user.format('gone', f('user'), 'zh-TW')).toBe('gone');
    setActivePinia(undefined);
  });

  it('format handles the remaining types', () => {
    expect(fieldTypeRegistry.boolean.format(true, f('boolean'), 'zh-TW')).toBe('是');
    expect(fieldTypeRegistry.boolean.format(false, f('boolean'), 'zh-TW')).toBe('否');
    expect(fieldTypeRegistry.percent.format(12.5, f('percent'), 'zh-TW')).toBe('12.5%');
    expect(fieldTypeRegistry.integer.format(1234567, f('integer'), 'zh-TW')).toBe('1234567');
    expect(fieldTypeRegistry.user.format('sales01', f('user'), 'zh-TW')).toBe('sales01');
    expect(fieldTypeRegistry.datetime.format('2026-11-03T08:05:09+08:00', f('datetime'), 'zh-TW')).toBe('2026-11-03 08:05');
    expect(fieldTypeRegistry.date.format('2026-11-03', f('date'), 'zh-TW')).toBe('2026-11-03');
    for (const t of ALL) expect(fieldTypeRegistry[t].format(null, f(t), 'zh-TW')).toBe('');
  });

  it('props pass label, required and select options', () => {
    const field = { ...f('enum', undefined, opts), config: { required: true, readOnly: true, showInList: true, isFilterable: false, isSortable: false } };
    const p = fieldTypeRegistry.enum.props(field, 'en-US');
    expect(p).toMatchObject({ label: '欄', required: true, readonly: true, multiple: false });
    expect(p.options).toEqual([{ value: 'opt_1', label: 'A', color: undefined, disable: false }, { value: 'opt_2', label: '乙', color: undefined, disable: true }]);
  });
});

describe('defaultValueOf today', () => {
  const dateField = (config: Partial<SchemaField['config']>): SchemaField => ({
    id: 1, key: 'f_1', type: 'date', label: {}, options: [],
    config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false, ...config },
  });
  it('defaultToday gives the injected today', () => {
    expect(defaultValueOf(dateField({ defaultToday: true }), '2026-11-05')).toBe('2026-11-05');
  });
  it('without defaultToday it is the configured default', () => {
    expect(defaultValueOf(dateField({ defaultValue: '2026-01-01' }), '2026-11-05')).toBe('2026-01-01');
  });
  it('defaults to the local date', () => {
    expect(defaultValueOf(dateField({ defaultToday: true }))).toMatch(/^\d{4}-\d{2}-\d{2}$/);
  });
  it('default today uses business zone', () => {
    vitest.useFakeTimers();
    vitest.setSystemTime(new Date('2026-11-10T17:30:00Z'));
    try {
      setBusinessOffset('+07:00');
      expect(defaultValueOf(dateField({ defaultToday: true }))).toBe('2026-11-11');
      setBusinessOffset('+05:30');
      expect(defaultValueOf(dateField({ defaultToday: true }))).toBe('2026-11-10');
    } finally {
      vitest.useRealTimers();
      setBusinessOffset('+08:00');
    }
  });
  it('displays stored offset in business zone', () => {
    setBusinessOffset('+07:00');
    try {
      expect(fieldTypeRegistry.datetime.format('2026-11-11T10:00:00+08:00', f('datetime'), 'zh-TW')).toBe('2026-11-11 09:00');
      expect(normalizeForRules('2026-11-11T10:00:00+08:00', 'datetime')).toBe('2026-11-11T09:00:00+07:00');
    } finally {
      setBusinessOffset('+08:00');
    }
  });
});

describe('fieldTypeRegistry 顯示隨語系', () => {
  it('布林顯示是／否隨語系', () => {
    const fmt = (v: boolean, l: string) => fieldTypeRegistry.boolean.format(v, f('boolean'), l);
    expect([fmt(true, 'zh-TW'), fmt(false, 'zh-TW')]).toEqual(['是', '否']);
    expect([fmt(true, 'en-US'), fmt(false, 'en-US')]).toEqual(['Yes', 'No']);
    expect([fmt(true, 'th'), fmt(false, 'th')]).toEqual(['ใช่', 'ไม่ใช่']);
    expect([fmt(true, 'vi'), fmt(false, 'vi')]).toEqual(['Có', 'Không']);
  });

  it('複選值在 en-US 用逗號分隔、zh-TW 用頓號', () => {
    const field = f('multienum', undefined, [...opts, { value: 'opt_3', label: { 'zh-TW': '丙', 'en-US': 'C' }, active: true }]);
    expect(fieldTypeRegistry.multienum.format(['opt_3', 'opt_1'], field, 'en-US')).toBe('A, C');
    expect(fieldTypeRegistry.multienum.format(['opt_3', 'opt_1'], field, 'zh-TW')).toBe('甲、丙');
  });

  it('附件清單的檔名分隔符隨語系', () => {
    const files = [{ name: 'a.pdf' }, { name: 'b.png' }];
    expect(fieldTypeRegistry.attachment.format(files, f('attachment'), 'en-US')).toBe('a.pdf, b.png');
    expect(fieldTypeRegistry.attachment.format(files, f('attachment'), 'zh-TW')).toBe('a.pdf、b.png');
  });

  describe('entry().zod', () => {
    afterEach(() => { i18n.global.locale.value = 'zh-TW'; });

    it('驗證訊息用目前介面語系，不固定繁中', () => {
      const req = { ...f('text'), config: { ...f('text').config, required: true } };
      const message = () => fieldTypeRegistry.text.zod(req).safeParse('').error?.issues[0]?.message;
      expect(message()).toBe(zhTW.dynamic.validation.required);
      i18n.global.locale.value = 'en-US';
      expect(message()).toBe(enUS.dynamic.validation.required);
    });
  });

  it('幣別千分位用目前語系', () => {
    const cur = f('currency', 2);
    expect(fieldTypeRegistry.currency.format(1234567.5, cur, 'en-US')).toBe('1,234,567.50');
    expect(fieldTypeRegistry.currency.format(1234567.5, cur, 'zh-TW')).toBe('1,234,567.50');
    expect(fieldTypeRegistry.currency.format(1234567.5, cur, 'vi')).toBe('1.234.567,50');
  });
});

describe('單位挑選器（s2g1）', () => {
  const t = (key: string) => key;
  const field = (reference: Partial<SchemaReference>) => ({
    id: 9, key: 'f_9', type: 'reference', label: { 'zh-TW': '單位' }, options: [], config: {},
    reference: { kind: 'module', key: 'unit', name: { 'zh-TW': '單位' }, lightUrl: '/modules/unit/light', pickUrl: '/modules/unit/light?sourceField=f_9', ...reference },
  }) as unknown as SchemaField;
  const optional = field({ parent: { field: 'f_1', label: { 'zh-TW': '品項' } }, parentOptional: true });

  it('unitPicker_NoItem_NotBlocked', () => {
    expect(parentPickerProps(optional, null, 'zh-TW', t)).toEqual({ lightUrl: '/modules/unit/light?sourceField=f_9' });
  });
  it('unitPicker_WithItem_AppendsParentValue', () => {
    expect(parentPickerProps(optional, 7, 'zh-TW', t)).toEqual({ lightUrl: '/modules/unit/light?sourceField=f_9&parentValue=7' });
  });
  const self = { details: { uom: [{ f_20: 3 }, { f_20: null }, { f_20: 4 }] }, own: { f_5: 1 } };
  it('lookupSelf_AppendsIdsFromRows', () => {
    const f = field({ lookupSelf: { detailKey: 'uom', candidateField: 'f_20', baselineField: 'f_5', except: false } });
    expect(parentPickerProps(f, undefined, 'zh-TW', t, self)).toEqual({ lightUrl: '/modules/unit/light?sourceField=f_9&ids=1,3,4' });
  });
  it('lookupSelfExcept_AppendsExcludeIds', () => {
    const f = field({ lookupSelf: { detailKey: 'uom', candidateField: 'f_20', except: true } });
    expect(parentPickerProps(f, undefined, 'zh-TW', t, self)).toEqual({ lightUrl: '/modules/unit/light?sourceField=f_9&excludeIds=3,4' });
  });
});

describe('#532 直接取位數的小數欄位與數字公式也是金額', () => {
  const of = (type: 'decimal' | 'formula', extra: Record<string, unknown>) => ({ type, config: { scale: 6, resultType: type === 'formula' ? 'number' : undefined, ...extra }, options: [] }) as unknown as SchemaField;

  it('#532 帶了這筆的位數就照金額顯示（千分位＋補零）；沒帶維持原樣', () => {
    const padded = atRecordScale({ ...of('decimal', {}), key: 'a' }, { amountScales: { a: 2 } });
    expect(fieldTypeRegistry.decimal.format(2000, padded, 'zh-TW')).toBe('2,000.00');
    expect(fieldTypeRegistry.decimal.format(2000, of('decimal', {}), 'zh-TW')).toBe('2000');
    const sum = atRecordScale({ ...of('formula', {}), key: 'b' }, { amountScales: { b: 2 } });
    expect(fieldTypeRegistry.formula.format(12345, sum, 'zh-TW')).toBe('12,345.00');
    expect(fieldTypeRegistry.formula.format(12345, of('formula', {}), 'zh-TW')).toBe('12,345');
  });
});
