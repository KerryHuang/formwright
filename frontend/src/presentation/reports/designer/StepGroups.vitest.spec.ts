import { mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { describe, expect, it } from 'vitest';
import { reactive } from 'vue';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { emptyState, toDefinition } from './designer-state';
import StepGroups from './StepGroups.vue';

const field = { source: 'main', fieldId: 1 };
const mountStep = (kinds: string[], maxDecimals = 3) => {
  const state = reactive(emptyState());
  state.measures.push(...kinds.map((kind, i) => ({ id: `m${i + 1}`, kind, field })));
  const w = mount(StepGroups, {
    props: { state, catalog: { fields: [], via: [], children: [], maxDecimals }, unavailable: { columns: [], groups: [], measures: [], filters: [], sort: [], primaryDate: false, child: false, any: false } },
    global: { plugins: [[quasar.Quasar, { components: quasar }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })] },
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
