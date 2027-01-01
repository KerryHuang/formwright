import { mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import WarningRowsDialog from './WarningRowsDialog.vue';

vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });

const open = async () => {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(WarningRowsDialog, {
    props: { message: '超過建議量，確定要照做嗎？', rows: [{ line: 3, message: '超過建議量' }, { line: 5, message: '<b>超過</b>' }] },
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], i18n] },
    attachTo: document.body,
  });
  (w.vm as unknown as { show(): void }).show();
  await new Promise((r) => setTimeout(r, 0));
  return w;
};
const $ = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement;

describe('WarningRowsDialog（T-IM02c）', () => {
  it('lists every warned line as plain text inside its own scroll box and resolves with ok', async () => {
    const w = await open();
    expect([...$('warning-rows').querySelectorAll('li')].map((x) => x.textContent!.trim())).toEqual(['第 3 行：超過建議量', '第 5 行：<b>超過</b>']);
    expect($('warning-rows').getAttribute('style')).toContain('overflow-y: auto');
    $('warning-rows-ok').click();
    await new Promise((r) => setTimeout(r, 0));
    expect(w.emitted('ok')).toHaveLength(1);
    w.unmount();
  });
});
