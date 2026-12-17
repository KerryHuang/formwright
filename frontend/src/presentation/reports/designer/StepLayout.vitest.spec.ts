import { mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { describe, expect, it } from 'vitest';
import { reactive } from 'vue';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { emptyState, toDefinition } from './designer-state';
import StepLayout from './StepLayout.vue';

/** 欄分組的帳齡分段（s3c5 K-06）：選 age 時出現界線輸入，換回其他分桶時界線拿掉（後端不收）。 */
describe('StepLayout 帳齡分段', () => {
  const due = { source: 'main', fieldId: 9, viaFieldId: null };
  const mountStep = () => {
    const state = reactive(emptyState());
    state.measures.push({ id: 'm1', kind: 'sum', field: { source: 'main', fieldId: 1 } });
    state.layout = { kind: 'statement', columnGroup: { field: due, bucket: 'month' }, lines: [] };
    const catalogField = { id: 9, label: '到期日', type: 'date', canGroup: true, canSum: false, canMinMax: true, isDate: true, options: null };
    const w = mount(StepLayout, {
      props: { state, catalog: { fields: [catalogField], via: [], children: [], maxDecimals: 3 }, maxLines: null },
      global: { plugins: [[quasar.Quasar, { components: quasar }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })] },
    });
    return { w, state };
  };
  const bucket = (w: ReturnType<typeof mountStep>['w']) =>
    w.findAllComponents(quasar.QSelect).find((c) => c.attributes('data-testid') === 'layout-bucket' || c.find('[data-testid="layout-bucket"]').exists())!;
  const breaks = (w: ReturnType<typeof mountStep>['w']) =>
    w.findAllComponents(quasar.QInput).find((c) => c.attributes('data-testid') === 'layout-age-breaks' || c.find('[data-testid="layout-age-breaks"]').exists());

  it('offers age, takes comma-separated breaks into the saved definition', async () => {
    const { w, state } = mountStep();
    expect(bucket(w).props('options')!.map((o: unknown) => (o as { value: string }).value)).toContain('age');
    expect(breaks(w)).toBeUndefined();
    bucket(w).vm.$emit('update:modelValue', 'age');
    await w.vm.$nextTick();
    breaks(w)!.vm.$emit('update:modelValue', '15, 30，45');
    await w.vm.$nextTick();
    expect(toDefinition(state).layout!.columnGroup).toEqual({ field: due, bucket: 'age', ageBreaks: [15, 30, 45] });
  });

  it('switching back to another bucket drops the breaks', async () => {
    const { w, state } = mountStep();
    bucket(w).vm.$emit('update:modelValue', 'age');
    await w.vm.$nextTick();
    bucket(w).vm.$emit('update:modelValue', 'month');
    await w.vm.$nextTick();
    expect(JSON.stringify(toDefinition(state).layout)).not.toContain('ageBreaks');
  });
});
