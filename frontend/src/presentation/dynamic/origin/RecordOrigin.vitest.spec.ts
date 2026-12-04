import { mount, RouterLinkStub } from '@vue/test-utils';
import * as quasar from 'quasar';
import { describe, expect, it } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { RecordOriginInfo } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import RecordOrigin from './RecordOrigin.vue';

const open = (origin: RecordOriginInfo | null | undefined) => mount(RecordOrigin, {
  props: { origin },
  global: {
    plugins: [[quasar.Quasar, { components: quasar }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })],
    stubs: { RouterLink: RouterLinkStub },
  },
});

describe('RecordOrigin', () => {
  it('readable_ShowsLinkWithLineSeq', () => {
    const w = open({ readable: true, moduleKey: 'ship', moduleName: '出貨單', recordId: 8, title: 'SH-001', lineSeq: 2 });
    expect(w.text()).toContain('來源：');
    expect(w.findComponent(RouterLinkStub).props('to')).toBe('/dynamic/ship/8');
    expect(w.findComponent(RouterLinkStub).text()).toBe('出貨單 SH-001 第 2 列');
  });

  it('unreadable_ShowsHiddenText', () => {
    const w = open({ readable: false });
    expect(w.text()).toContain('來源單據（無權限檢視）');
    expect(w.findComponent(RouterLinkStub).exists()).toBe(false);
  });

  it('noOrigin_RendersNothing', () => {
    expect(open(null).find('[data-testid="record-origin"]').exists()).toBe(false);
  });
});
