import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent, h, type Component } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import AttachmentLink from 'src/components/framework/AttachmentLink.vue';
import ReportViewPage from 'src/pages/reports/ReportViewPage.vue';
import ExportMenu from 'src/presentation/dynamic/list/ExportMenu.vue';
import { useAppExport } from 'src/presentation/dynamic/upgrade/use-app-export';
import LocaleTemplateExportDialog from 'src/presentation/locale/LocaleTemplateExportDialog.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { mockHttp } from 'src/test-utils/mock-http';

// #628：下載途中登入結束（登出、同帳號重新登入、換帳號），上一次登入取得的檔案不下載；同一次登入內離開頁面照樣下載。
const saveBlob = vi.hoisted(() => vi.fn());
vi.mock('src/services/file/save-blob', () => ({ saveBlob }));
vi.mock('src/presentation/reports/ReportChart.vue', () => ({ default: { template: '<i />' } }));

function deferred<T>() {
  let resolve!: (v: T) => void;
  let reject!: (e: unknown) => void;
  const promise = new Promise<T>((ok, no) => { resolve = ok; reject = no; });
  return { promise, resolve, reject };
}
const byId = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`)!;
const FILE = { blob: new Blob(['x']), fileName: 'f.xlsx' };
const REPORT = {
  id: 7, name: { 'zh-TW': '月報' }, ownerName: '王小明', isOwner: true, sharedGroupIds: [], mainModuleKey: 'orders', canExport: true,
  definition: { version: 1, mainModuleKey: 'orders', columns: [], measures: [], groups: [], filters: [], viz: 'table' },
};
const RESULT = { state: 'ok', rowMeaning: '', basisDate: '2026-11-05', dedupedNote: false, columns: [], groups: [], total: {} };

/** 應用程式匯出由更新頁與詳細頁共用同一個函式，這裡直接驗它。 */
let app: ReturnType<typeof useAppExport>;
const AppExportHost = defineComponent({
  setup() { app = useAppExport(() => 'crm', { denied: () => false, name: () => 'CRM' }); return () => h('button', { 'data-testid': 'app-export', onClick: () => void app.download() }); },
});

interface Point {
  file: string;
  view: Component;
  props?: Record<string, unknown>;
  /** 攔下下載請求，回傳由測試決定何時回來。 */
  hold: () => { done: () => void; fail: () => void; sent: () => number };
  start: () => Promise<void> | void;
}
const holdApi = (method: 'exportRecords' | 'exportReport' | 'exportApp' | 'exportLocaleTemplate', file: unknown = FILE) => () => {
  const d = deferred<never>();
  const api = vi.spyOn(dynamicApi, method).mockReturnValue(d.promise);
  return { sent: () => api.mock.calls.length, done: () => d.resolve(file as never), fail: () => d.reject({ status: 500, message: '上一次登入的錯誤' }) };
};
let attachment = deferred<Blob>();
let attachmentLoads = 0;

const POINTS: Point[] = [
  {
    file: 'components/framework/AttachmentLink.vue', view: AttachmentLink, props: { name: '報價.pdf', load: () => { attachmentLoads++; return attachment.promise; }, 'data-testid': 'attachment' },
    hold: () => { attachment = deferred<Blob>(); attachmentLoads = 0; return { sent: () => attachmentLoads, done: () => attachment.resolve(FILE.blob), fail: () => attachment.reject({ status: 500, message: '上一次登入的錯誤' }) }; },
    start: () => byId('attachment').click(),
  },
  {
    file: 'presentation/dynamic/list/ExportMenu.vue', view: ExportMenu, props: { schema: { key: 'm', permissions: { printExport: true } }, query: {} },
    hold: holdApi('exportRecords'),
    start: async () => {
      byId('export-btn').click();
      await vi.waitFor(() => expect(byId('export-csv')).not.toBeNull());
      byId('export-csv').click();
    },
  },
  { file: 'pages/reports/ReportViewPage.vue', view: ReportViewPage, hold: holdApi('exportReport'), start: () => byId('report-export').click() },
  {
    file: 'presentation/dynamic/upgrade/use-app-export.ts', view: AppExportHost, hold: holdApi('exportApp', { ...FILE, warningCount: 0 }),
    start: () => byId('app-export').click(),
  },
  {
    file: 'presentation/locale/LocaleTemplateExportDialog.vue', view: LocaleTemplateExportDialog,
    props: { modelValue: true, target: { code: 'th', nativeName: 'ไทย' }, locales: [], packMaxBytes: 1_000_000, defaultSource: 'zh-TW', defaultReference: 'en-US' },
    hold: holdApi('exportLocaleTemplate'), start: () => byId('export-download').click(),
  },
];

let wrapper: ReturnType<typeof mount> | undefined;
let notified: ReturnType<typeof vi.fn>;

async function open(p: Pick<Point, 'view' | 'props'>) {
  mockHttp((c) => (c.url === '/reports/7' ? REPORT : c.url.startsWith('/reports/7/') ? RESULT : c.url.startsWith('/me') ? { userId: 'amy' } : []));
  const pinia = createPinia();
  setActivePinia(pinia);
  useIdentityStore().setSession('amy');
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/reports/:id(\\d+)', component: { render: () => null } }] });
  await router.push('/reports/7');
  wrapper = mount({ render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(p.view, p.props))) }, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], pinia, router,
        createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }),
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  notified = vi.fn();
  vi.spyOn(quasar.Notify, 'create').mockImplementation(notified as never);
  vi.spyOn(wrapper.vm.$q, 'notify').mockImplementation(notified as never);
  await flushPromises();
}

const ENDINGS = [['登出', ''], ['登出後同一個帳號重新登入', 'amy'], ['換帳號', 'bob']] as const;
function endSession(next: string) {
  const identity = useIdentityStore();
  identity.clear();
  if (next) identity.setSession(next);
}

beforeEach(() => {
  saveBlob.mockReset();
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
});
afterEach(() => {
  try { wrapper?.unmount(); } catch { /* 案例自己卸載過 */ }
  wrapper = undefined;
  document.body.innerHTML = '';
  vi.restoreAllMocks();
});

describe('#628：下載途中登入結束', () => {
  const cases = POINTS.flatMap((p) => ENDINGS.map(([how, next]) => ({ ...p, how, next })));

  it.each(cases)('$file：$how 之後檔案才回來，不下載也不提示', async (p) => {
    const request = p.hold();
    await open(p);
    await p.start();
    await flushPromises();
    expect(request.sent(), '下載請求已經送出').toBe(1);
    endSession(p.next);
    request.done();
    await flushPromises();
    expect(saveBlob).not.toHaveBeenCalled();
    expect(notified).not.toHaveBeenCalled();
  });

  it.each(cases)('$file：$how 之後才失敗，不提示上一次登入的錯誤', async (p) => {
    const request = p.hold();
    await open(p);
    await p.start();
    await flushPromises();
    expect(request.sent(), '下載請求已經送出').toBe(1);
    endSession(p.next);
    request.fail();
    await flushPromises();
    expect(saveBlob).not.toHaveBeenCalled();
    expect(notified).not.toHaveBeenCalled();
  });

  it.each(POINTS)('$file：同一次登入內離開頁面，照樣下載', async (p) => {
    const request = p.hold();
    await open(p);
    await p.start();
    await flushPromises();
    expect(request.sent(), '下載請求已經送出').toBe(1);
    wrapper!.unmount();
    request.done();
    await flushPromises();
    expect(saveBlob).toHaveBeenCalledTimes(1);
  });

  describe('應用程式匯出的第二段請求（匯出警告）', () => {
    const WARNINGS = { warnings: ['a'], nameFills: [{ kind: 'Field', names: ['備註'] }], otherWarnings: ['略過一個設定'] };

    it.each(ENDINGS)('檔案回來前%s：不再去查警告', async (_how, next) => {
      const request = holdApi('exportApp', { ...FILE, warningCount: 1 })();
      const list = vi.spyOn(dynamicApi, 'getAppExportWarnings').mockResolvedValue(WARNINGS as never);
      await open({ view: AppExportHost });
      byId('app-export').click();
      await flushPromises();
      expect(request.sent(), '下載請求已經送出').toBe(1);
      endSession(next);
      request.done();
      await flushPromises();
      expect(list).not.toHaveBeenCalled();
    });

    it.each(ENDINGS.flatMap(([how, next]) => [[how, '取到', next, true], [how, '取不到', next, false]] as const))(
      '檔案已下載、查警告途中%s：清單%s都不顯示', async (_how, _got, next, ok) => {
        const request = holdApi('exportApp', { ...FILE, warningCount: 1 })();
        const list = deferred<never>();
        const warnings = vi.spyOn(dynamicApi, 'getAppExportWarnings').mockReturnValue(list.promise);
        await open({ view: AppExportHost });
        byId('app-export').click();
        request.done();
        await flushPromises();
        expect(saveBlob).toHaveBeenCalledTimes(1);
        expect(warnings, '查警告的請求已經送出').toHaveBeenCalledTimes(1);
        endSession(next);
        if (ok) list.resolve(WARNINGS as never);
        else list.reject(new Error('伺服器忙線'));
        await flushPromises();
        expect(app.nameFills.value).toEqual([]);
        expect(app.otherWarnings.value).toEqual([]);
        expect(notified).not.toHaveBeenCalled();
      });
  });

  it('每個會存檔的地方都在上面的清單裡（範本匯出在 ModuleEditorPage 的測試，#623）', () => {
    const sources = import.meta.glob<string>(['/src/**/*.{vue,ts}', '!/src/**/*.spec.ts'], { query: '?raw', import: 'default', eager: true });
    const files = Object.entries(sources).filter(([, text]) => /\bsaveBlob\(|createObjectURL\(/.test(text)).map(([path]) => path.replace('/src/', '')).sort();
    expect(files).toEqual([...POINTS.map((p) => p.file), 'pages/system/dynamic-modules/ModuleEditorPage.vue', 'services/file/save-blob.ts'].sort());
  });
});
