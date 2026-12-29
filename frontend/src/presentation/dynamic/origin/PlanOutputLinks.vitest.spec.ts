import { mount, RouterLinkStub } from '@vue/test-utils';
import * as quasar from 'quasar';
import { describe, expect, it } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { PlanOutputLink } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import PlanOutputLinks from './PlanOutputLinks.vue';

const open = (outputs: PlanOutputLink[] | null | undefined) => mount(PlanOutputLinks, {
  props: { outputs },
  global: {
    plugins: [[quasar.Quasar, { components: quasar }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })],
    stubs: { RouterLink: RouterLinkStub },
  },
});

describe('PlanOutputLinks（s4p4 §8.3）', () => {
  it('列出每張產生的單據並連到它', () => {
    const w = open([{ moduleKey: 'ask', moduleName: '申請單', recordId: 8, title: 'A-1' }, { moduleKey: 'ask', moduleName: '申請單', recordId: 9, title: 'A-2' }]);
    expect(w.text()).toContain(zhTW.plans.outputs);
    expect(w.findAllComponents(RouterLinkStub).map((l) => [l.props('to'), l.text()])).toEqual([['/dynamic/ask/8', '申請單 A-1'], ['/dynamic/ask/9', '申請單 A-2']]);
  });

  it('沒有看得到的單據就不顯示', () => {
    expect(open([]).find('[data-testid="plan-outputs"]').exists()).toBe(false);
    expect(open(undefined).find('[data-testid="plan-outputs"]').exists()).toBe(false);
  });
});
