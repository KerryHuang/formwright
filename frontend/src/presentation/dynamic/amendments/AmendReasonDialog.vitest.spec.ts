import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it } from 'vitest';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import AmendReasonDialog from './AmendReasonDialog.vue';

function mountDialog(reasonRequired: boolean) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(AmendReasonDialog, {
    props: { modelValue: true, stateLabel: '變更中', reasonRequired },
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], i18n] },
  });
}
const $ = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const input = () => document.body.querySelector('textarea[data-testid="amend-reason"]') as HTMLTextAreaElement;

describe('AmendReasonDialog（s2f §4.2）', () => {
  beforeEach(() => { document.querySelectorAll('.q-dialog').forEach((el) => el.remove()); });

  it('標題是「進入{狀態}」，輸入框有可讀名稱', async () => {
    mountDialog(false);
    await flushPromises();
    expect($('amend-dialog')?.textContent).toContain('進入變更中');
    expect($('amend-dialog')?.textContent).toContain('變更原因');
  });

  it('必填時空白不能送出並提示，填了才送出原因', async () => {
    const w = mountDialog(true);
    await flushPromises();
    $('amend-confirm')!.click();
    await flushPromises();
    expect(w.emitted('confirm')).toBeUndefined();
    expect($('amend-dialog')?.textContent).toContain('請填寫變更原因');
    input().value = '  客戶追加一項  ';
    input().dispatchEvent(new Event('input'));
    await flushPromises();
    $('amend-confirm')!.click();
    await flushPromises();
    expect(w.emitted('confirm')?.[0]).toEqual(['客戶追加一項']);
  });

  it('非必填時空白可以送出（原因為空字串）', async () => {
    const w = mountDialog(false);
    await flushPromises();
    $('amend-confirm')!.click();
    await flushPromises();
    expect(w.emitted('confirm')?.[0]).toEqual(['']);
  });
});
