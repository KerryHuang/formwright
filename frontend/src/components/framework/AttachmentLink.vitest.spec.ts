import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import AttachmentLink from './AttachmentLink.vue';

const saveBlob = vi.hoisted(() => vi.fn());
vi.mock('src/services/file/save-blob', () => ({ saveBlob }));

function mountLink(load: () => Promise<Blob>) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(AttachmentLink, {
    props: { name: '報價.pdf', load },
    global: { plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], i18n] },
  });
}

describe('AttachmentLink（#553）', () => {
  beforeEach(() => saveBlob.mockReset());

  it('是按鈕不是連結：中鍵或 Ctrl 點擊不會另開目前頁面', () => {
    const w = mountLink(vi.fn());
    expect(w.element.tagName).toBe('BUTTON');
    expect(w.find('[href]').exists()).toBe(false);
    expect(w.text()).toContain('報價.pdf');
  });

  it('下載中再點不會送第二個請求，完成後可以再下載', async () => {
    let done!: (b: Blob) => void;
    const load = vi.fn(() => new Promise<Blob>((r) => { done = r; }));
    const w = mountLink(load);
    await w.trigger('click');
    await w.trigger('click');
    expect(load).toHaveBeenCalledTimes(1);
    done(new Blob(['x']));
    await flushPromises();
    expect(saveBlob).toHaveBeenCalledWith(expect.any(Blob), '報價.pdf');
    await w.trigger('click');
    expect(load).toHaveBeenCalledTimes(2);
  });

  it('失敗時提示、不存檔，之後可以重試', async () => {
    const load = vi.fn().mockRejectedValue({ message: '找不到附件' });
    const w = mountLink(load);
    const notify = vi.spyOn(w.vm.$q, 'notify');
    await w.trigger('click');
    await flushPromises();
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'negative', message: '找不到附件' }));
    expect(saveBlob).not.toHaveBeenCalled();
    await w.trigger('click');
    expect(load).toHaveBeenCalledTimes(2);
  });
});
