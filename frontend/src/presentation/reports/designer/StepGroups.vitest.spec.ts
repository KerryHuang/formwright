import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { mount } from '@vue/test-utils';
import { vi } from 'vitest';
import { dynamicApi } from 'src/services/api/dynamic-api';
import * as quasar from 'quasar';
import { describe, expect, it } from 'vitest';
import { reactive } from 'vue';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { emptyState, toDefinition } from './designer-state';
import StepGroups from './StepGroups.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getEffectivePolicies: vi.fn() } }));
vi.mocked(dynamicApi.getEffectivePolicies).mockResolvedValue({ values: { 'report.maxTopN': 100 }, locales: [] });
const field = { source: 'main', fieldId: 1 };
const mountStep = (kinds: string[], maxDecimals = 3) => {
  const state = reactive(emptyState());
  state.measures.push(...kinds.map((kind, i) => ({ id: `m${i + 1}`, kind, field })));
  const w = mount(StepGroups, {
    props: { state, catalog: { fields: [], via: [], children: [], maxDecimals }, unavailable: { columns: [], groups: [], measures: [], filters: [], sort: [], primaryDate: false, child: false, any: false } },
    global: { plugins: [[quasar.Quasar, { components: quasar }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }), [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
  return { w, state };
};
const select = (w: ReturnType<typeof mountStep>['w'], tid: string) =>
  w.findAllComponents(quasar.QSelect).find((c) => c.attributes('data-testid') === tid || c.find(`[data-testid="${tid}"]`).exists());

describe('StepGroups measure decimals (#153)', () => {
  it('only avg and median measures offer it, with choices up to the limit from the catalog', () => {
    const { w } = mountStep(['avg', 'median', 'sum']);
    expect(select(w, 'measure-decimals-0')!.props('options')!.map((o: unknown) => (o as { value: number | null }).value)).toEqual([null, 0, 1, 2, 3]);
    expect(select(w, 'measure-decimals-1')).toBeDefined();
    expect(select(w, 'measure-decimals-2')).toBeUndefined();
  });

  it('picking a value goes into the saved definition; back to default drops it', async () => {
    const { w, state } = mountStep(['avg']);
    select(w, 'measure-decimals-0')!.vm.$emit('update:modelValue', 1);
    await w.vm.$nextTick();
    expect(toDefinition(state).measures[0]!.decimals).toBe(1);
    select(w, 'measure-decimals-0')!.vm.$emit('update:modelValue', null);
    expect(JSON.stringify(toDefinition(state))).not.toContain('decimals');
  });
});

describe('StepGroups 分組的 blankLabel、dueSoonDays（s2g5 D-126）', () => {
  const ref = { source: 'main', fieldId: 3, viaFieldId: null };
  const due = { source: 'main', fieldId: 9, viaFieldId: null };
  const mountGroup = (group: Record<string, unknown>) => {
    const state = reactive(emptyState());
    state.groups.push({ field: ref, bucket: null, ...group });
    state.measures.push({ id: 'm1', kind: 'sum', field });
    const catalogField = { id: 3, label: '日期', type: 'date', canGroup: true, canSum: false, canMinMax: false, isDate: true, options: null };
    const w = mount(StepGroups, {
      props: { state, catalog: { fields: [catalogField], via: [], children: [], maxDecimals: 3 }, unavailable: { columns: [], groups: [], measures: [], filters: [], sort: [], primaryDate: false, child: false, any: false } },
      global: { plugins: [[quasar.Quasar, { components: quasar }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }), [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    return { w, state };
  };

  // 真實編輯器：改分桶時只動 bucket，積木包宣告的空值顯示字要原樣留著
  it('changing the bucket keeps the blank label', async () => {
    const { w, state } = mountGroup({ blankLabel: { 'zh-TW': '期初未分批' } });
    select(w, 'group-bucket-0')!.vm.$emit('update:modelValue', 'week');
    await w.vm.$nextTick();
    expect(toDefinition(state).groups).toEqual([{ field: ref, bucket: 'week', blankLabel: { 'zh-TW': '期初未分批' } }]);
  });

  // 最終審查 B-C3：到期標示不能和分桶同用（後端擋），下拉停用並說明，到期門檻原樣保留
  it('a group with a due-soon field cannot pick a bucket: disabled with the reason, the field kept', () => {
    const { w, state } = mountGroup({ dueSoonDays: due });
    expect(select(w, 'group-bucket-0')!.props('disable')).toBe(true);
    expect(w.find('[data-testid="group-bucket-due-0"]').text()).toContain('到期');
    expect(toDefinition(state).groups).toEqual([{ field: ref, bucket: null, dueSoonDays: due }]);
  });
});

describe('StepGroups 欄分組時的量值期間下拉（s3b4 審查建議）', () => {
  const colField = { source: 'main', fieldId: 9, viaFieldId: null };
  const mountColumnGroup = async (window?: { from: string; to: string }) => {
    const { w, state } = mountStep(['sum']);
    state.layout = { kind: 'statement', columnGroup: { field: colField, bucket: 'month' }, lines: [] };
    if (window) state.measures[0]!.window = window;
    return { w, state };
  };

  it('本期：欄分組時停用，沒有錯誤提示', async () => {
    const { w } = await mountColumnGroup();
    expect(select(w, 'measure-window-0')!.props('disable')).toBe(true);
    expect(w.find('[data-testid="measure-window-conflict-0"]').exists()).toBe(false);
  });

  it('不是本期：保持可選，顯示只能本期的提示，選回本期後存檔內容不帶 window', async () => {
    const { w, state } = await mountColumnGroup({ from: 'beginning', to: 'rangeEnd' });
    const q = select(w, 'measure-window-0')!;
    expect(q.props('disable')).toBe(false);
    expect(w.find('[data-testid="measure-window-conflict-0"]').exists()).toBe(true);

    q.vm.$emit('update:modelValue', 'thisPeriod');
    await w.vm.$nextTick();
    expect(state.measures[0]!.window).toBeUndefined();
    expect(select(w, 'measure-window-0')!.props('disable')).toBe(true);
    expect(w.find('[data-testid="measure-window-conflict-0"]').exists()).toBe(false);
  });

  it('沒有欄分組：不論哪個期間都可選', () => {
    const { w } = mountStep(['sum']);
    expect(select(w, 'measure-window-0')!.props('disable')).toBe(false);
  });
});
