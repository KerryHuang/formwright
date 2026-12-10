import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DynamicRecord, ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import { isInLockedPeriod } from 'src/domain/dynamic/period-lock-types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import DynamicForm from './DynamicForm.vue';

// 期間鎖定的表單提示（s3b §12.1）：依據欄位落在鎖定日（含）以前就在欄位下方提示；空值與開放期間不提示。
const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const field = (id: number, label: string, type: SchemaField['type'] = 'text'): SchemaField =>
  ({ id, key: `f_${id}`, type, label: { 'zh-TW': label }, options: [], config: { ...base } });
const schema: ModuleSchema = {
  key: 'doc', programCode: 'DYN_DOC', name: { 'zh-TW': '單據' }, titleFieldKey: 'f_1', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [field(1, '名稱'), field(2, '單據日期', 'date')] }],
  periodLocks: [{ code: 'close', name: { 'zh-TW': '庫存月結' }, dateField: 'f_2', lockedThrough: '2026-10-31' }],
};
const record = (date: string | null, periodLock?: DynamicRecord['periodLock']): DynamicRecord => ({
  id: 7, moduleKey: 'doc', title: 'abc', values: { f_1: 'abc', f_2: date }, ownerUserId: 'a', createdUserId: 'a', createdTime: '',
  modifiedUserId: 'a', modifiedTime: '', rowVersion: 'rv1', references: {}, hostKey: null, periodLock,
});

function mountForm(rec: DynamicRecord) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(DynamicForm, {
    props: { schema, mode: 'edit', record: rec },
    global: { plugins: [[quasar.Quasar, { components: quasar }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
}

describe('DynamicForm period lock', () => {
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });

  it('a date on or before the lock date shows the hint under the field', async () => {
    const w = mountForm(record('2026-10-31'));
    await flushPromises();
    expect(w.find('[data-testid="period-lock-hint-f_2"]').text()).toBe('這個日期在已鎖定的期間（庫存月結，鎖定至 2026-10-31）');
  });

  it('an open-period or blank date shows nothing', async () => {
    for (const d of ['2026-11-01', null]) {
      const w = mountForm(record(d));
      await flushPromises();
      expect(w.find('[data-testid="period-lock-hint-f_2"]').exists()).toBe(false);
    }
  });

  it('a locked record opened in the form says it is view only', async () => {
    const w = mountForm(record('2026-10-15', { code: 'close', name: { 'zh-TW': '庫存月結' }, lockedThrough: '2026-10-31', header: false }));
    await flushPromises();
    expect(w.find('[data-testid="period-lock-readonly"]').text()).toContain('只能檢視');
  });

  it('isInLockedPeriod compares the date part, inclusive', () => {
    expect(isInLockedPeriod('2026-10-31T23:00:00+08:00', '2026-10-31')).toBe(true);
    expect(isInLockedPeriod('2026-11-01', '2026-10-31')).toBe(false);
    expect(isInLockedPeriod('', '2026-10-31')).toBe(false);
    expect(isInLockedPeriod('2026-10-01', null)).toBe(false);
  });
});
