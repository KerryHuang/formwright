import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ref } from 'vue';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { HttpFail } from 'src/test-utils/mock-http';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { endSessionNotices } from 'src/stores/session-notices';
import { useAppExport } from './use-app-export';

vi.mock('src/services/file/save-blob', () => ({ saveBlob: vi.fn() }));
vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { exportApp: vi.fn(), getAppExportWarnings: vi.fn() } }));
const api = vi.mocked(dynamicApi);

// #634：檔案下載後才查警告清單；清單回來時畫面已經換掉，用一句通知說，不再無聲丟掉。
describe('useAppExport：警告清單晚到', () => {
  const WARNINGS = { nameFills: [{ kind: 'Field', names: ['甲'] }], otherWarnings: ['乙'] };
  let release: () => void;
  let breakIt: () => void;
  const key = ref('crm');
  const denied = ref<string[]>([]);
  let out!: ReturnType<typeof useAppExport>;
  let w: ReturnType<typeof mount>;
  const notices = () => document.body.querySelector('.q-notifications')?.textContent ?? '';

  beforeEach(async () => {
    key.value = 'crm';
    denied.value = [];
    api.exportApp.mockResolvedValue({ blob: new Blob(['x']), fileName: 'a.json', warningCount: 2 } as never);
    api.getAppExportWarnings.mockReturnValue(new Promise((resolve, reject) => { release = () => resolve(WARNINGS as never); breakIt = () => reject(new HttpFail(500)); }));
    w = mount({ setup() { out = useAppExport(() => key.value, { denied: (k) => denied.value.includes(k), name: () => `名稱 ${key.value}` }); return () => null; } }, {
      global: { plugins: [[quasar.Quasar, { plugins: { Notify: quasar.Notify }, config: { notify: { timeout: 50 } } }], createPinia(), createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })] },
    });
    void out.download();
    await flushPromises();
    expect(api.getAppExportWarnings).toHaveBeenCalledWith('crm');
  });
  afterEach(async () => {
    w.unmount();
    endSessionNotices();
    await vi.waitFor(() => expect(document.querySelectorAll('.q-notification')).toHaveLength(0), { timeout: 3000 });
  });

  it('還在原頁：照常列出清單，不另外通知', async () => {
    release();
    await flushPromises();
    expect(out.otherWarnings.value).toEqual(['乙']);
    expect(notices()).not.toContain('名稱 crm');
  });

  it.each([['離開頁面', () => w.unmount()], ['換到另一個積木包', () => { key.value = 'erp'; }], ['換走又換回來', () => { key.value = 'erp'; key.value = 'crm'; }]])('%s：通知一句，寫的是匯出的那一包', async (_how, go) => {
    go();
    release();
    await flushPromises();
    await vi.waitFor(() => expect(notices()).toContain('「名稱 crm」已下載，但有 2 則匯出警告'));
    expect(out.otherWarnings.value).toEqual([]);
  });

  it('這一包的權限被收回：不顯示清單，也不通知', async () => {
    denied.value = ['crm'];
    release();
    await flushPromises();
    expect(notices()).not.toContain('名稱 crm');
    expect(out.otherWarnings.value).toEqual([]);
  });

  it.each([
    ['匯出的那一包先被拒、再換到看得到的另一包', () => { denied.value = ['crm']; key.value = 'erp'; }, false],
    ['換走之後匯出的那一包才被拒', () => { key.value = 'erp'; denied.value = ['crm']; }, false],
    ['匯出的那一包看得到、換去的那一包被拒', () => { key.value = 'erp'; denied.value = ['erp']; }, true],
  ])('%s：要不要通知看匯出的那一包', async (_how, go, told) => {
    go();
    release();
    await flushPromises();
    if (told) await vi.waitFor(() => expect(notices()).toContain('「名稱 crm」已下載'));
    else expect(notices()).not.toContain('名稱 crm');
    expect(out.otherWarnings.value).toEqual([]);
  });

  it('離開後登入已結束：不通知', async () => {
    w.unmount();
    endSessionNotices();
    release();
    await flushPromises();
    expect(notices()).not.toContain('名稱 crm');
  });

  it('離開後清單查詢失敗：仍說檔案已下載、取不到警告', async () => {
    w.unmount();
    breakIt();
    await flushPromises();
    await vi.waitFor(() => expect(notices()).toContain('檔案已下載，但取不到匯出警告'));
  });
});
