import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import enUS from 'shared/i18n/en-US/ui.json';
import { bodyOf, HttpFail, mockHttp, type Call } from 'src/test-utils/mock-http';
import { installedLocales, setLocaleInfos } from 'src/i18n/locale-settings';
import LocalePackImportDialog from './LocalePackImportDialog.vue';

vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
// 只 mock switchLocale；語系狀態（locale-settings）走真的，驗「切之前 installedLocales() 已含新代碼」
const switchLocale = vi.hoisted(() => vi.fn());
vi.mock('src/i18n/ui-messages', async (orig) => ({ ...(await orig<typeof import('src/i18n/ui-messages')>()), switchLocale }));

const section = (o: Record<string, unknown> = {}) => ({
  added: 0, changed: 0, unchanged: 0, skipped: 0, sameAsBuiltin: 0, extra: 0, extraKeys: [], rejected: 0, rejectedItems: [], confirmed: 0, ...o,
});
const design = (o: Record<string, unknown> = {}) => ({
  count: 0, changed: 0, unchanged: 0, skipped: 0, notFound: 0, sourceChanged: 0, rejected: 0,
  notFoundPaths: [], sourceChangedItems: [], rejectedItems: [], ...o,
});
const report = (o: Record<string, unknown> = {}) => ({
  previewId: 'pv-1', expiresUtc: '2026-11-21T04:00:00Z', importEnabled: true, fileName: 'ja.langpack.json', fileHash: 'abc',
  locale: { code: 'ja', isNew: true, builtin: false, nativeName: '日本語', quasarLang: 'ja', fallbackCode: 'en-US', changes: ['nativeName', 'fallback'], ignored: [] },
  pack: { version: '1.2.0', builtFor: null, baseLocale: 'zh-TW', note: null },
  ui: section({ added: 30, rejected: 2, rejectedItems: [
    { key: 'approval.stagesMore', reason: 'placeholder', args: ['{first}', '{rest}'] },
    { key: 'report.No', reason: 'booleanCollision', args: ['はい', 'ko'] },
  ] }),
  server: section({ added: 4, sameAsBuiltin: 3 }),
  completeness: { ui: { have: 1790, total: 2701 }, server: { have: 160, total: 300 }, topMissing: [] },
  designData: design({ count: 12, changed: 9, unchanged: 1, notFound: 2, notFoundPaths: ['app:gone/name'] }),
  orphanedDropped: { ui: 0, server: 0 },
  warnings: [{ code: 'booleanCollisionExisting', args: ['はい', 'ja', 'ko'] }],
  ...o,
});

const FILE_BYTES = new Uint8Array([123, 34, 97, 34, 58, 49, 125]);
let calls: Call[];
let qc: QueryClient;
type Handler = (c: Call) => unknown;

async function mountDialog(handler: Handler = () => undefined, props: Record<string, unknown> = {}) {
  calls = mockHttp((c) => {
    const r = handler(c);
    if (r !== undefined) return r;
    if (c.url === '/i18n/packs/preview') return report();
    if (c.url === '/i18n/packs/apply') return { code: 'ja', isNew: true, noChanges: false, packId: 5, enabled: false, designDataApplied: 0 };
    if (c.url === '/system/policies') return [{ code: 'locale.enabled', effective: ['zh-TW', 'en-US'] }];
    return {};
  });
  qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(LocalePackImportDialog, {
    attachTo: document.body,
    props: { modelValue: true, importEnabled: true, packMaxBytes: 5242880, ...props },
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], createPinia(), i18n, [VueQueryPlugin, { queryClient: qc }]] },
  });
  await flushPromises();
  return w;
}
const q = (id: string) => document.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const tick = async () => { await new Promise((r) => setTimeout(r, 50)); await flushPromises(); };
async function pick(bytes: Uint8Array = FILE_BYTES, name = 'ja.langpack.json') {
  const input = q('pack-file') as HTMLInputElement;
  const file = new File([bytes as BlobPart], name, { type: 'application/json' });
  Object.defineProperty(file, 'size', { value: bytes.length });
  Object.defineProperty(input, 'files', { value: [file], configurable: true });
  input.dispatchEvent(new Event('change'));
  await tick();
}
const previews = () => calls.filter((c) => c.url === '/i18n/packs/preview');
const keys = (spy: ReturnType<typeof vi.spyOn>) => spy.mock.calls.map((c: unknown[]) => JSON.stringify((c[0] as { queryKey: unknown }).queryKey));

describe('LocalePackImportDialog 預覽', () => {
  it('選檔後送出的本文就是檔案位元組，並帶 fileName', async () => {
    const w = await mountDialog();
    await pick();
    expect(previews()).toHaveLength(1);
    expect(previews()[0].params).toMatchObject({ fileName: 'ja.langpack.json' });
    expect([...new Uint8Array(previews()[0].data as ArrayBuffer)]).toEqual([...FILE_BYTES]);
    w.unmount();
  });

  it('報告：語系、各段計數、完整度百分比、拒收原因文字、警告與設計資料說明', async () => {
    const w = await mountDialog();
    await pick();
    const text = q('pack-report')!.textContent!;
    expect(text).toContain('日本語');
    expect(text).toContain('新安裝');
    expect(q('report-ui-added')!.textContent).toContain('30');
    expect(q('report-ui-rejected')!.textContent).toContain('2');
    expect(q('report-server-sameAsBuiltin')!.textContent).toContain('3');
    expect(q('report-completeness-ui')!.textContent).toContain('1790');
    expect(q('report-completeness-ui')!.textContent).toContain('66%');
    expect(q('report-rejected')!.textContent).toContain('approval.stagesMore');
    expect(q('report-rejected')!.textContent).toContain('{first}');
    expect(q('report-rejected')!.textContent).toContain('ko');
    expect(q('report-warnings')!.textContent).toContain('はい');
    expect(q('report-design-changed')!.textContent).toContain('9');
    expect(q('report-design-notFound')!.textContent).toContain('2');
    expect(q('report-design-not-found')!.textContent).toContain('app:gone/name');
    w.unmount();
  });

  it('報告顯示 builtFor（只顯示、不比對），值照字面呈現', async () => {
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview'
      ? report({ pack: { version: '1.2.0', builtFor: '<b>2026.11</b>', baseLocale: 'zh-TW', note: null } }) : undefined));
    await pick();
    expect(q('report-built-for')!.textContent).toContain('<b>2026.11</b>');
    expect(q('report-built-for')!.querySelector('b')).toBeNull();
    w.unmount();
  });

  it('沒有 builtFor 時不顯示', async () => {
    const w = await mountDialog();
    await pick();
    expect(q('report-built-for')).toBeNull();
    w.unmount();
  });

  it('拒收清單超過回傳筆數時註明總數', async () => {
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview'
      ? report({ ui: section({ rejected: 120, rejectedItems: [{ key: 'a.b', reason: 'syntax', args: [] }] }) }) : undefined));
    await pick();
    expect(q('report-rejected')!.textContent).toContain('120');
    w.unmount();
  });

  it('多餘的鍵列出回傳的鍵名，超過回傳筆數時註明總數', async () => {
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview'
      ? report({ ui: section({ extra: 120, extraKeys: ['old.key', 'typo.kye'] }), server: section({ extra: 1, extraKeys: ['srv.gone'] }) }) : undefined));
    await pick();
    const text = q('report-extra')!.textContent!;
    expect(text).toContain('old.key');
    expect(text).toContain('typo.kye');
    expect(text).toContain('srv.gone');
    expect(text).toContain('120');
    w.unmount();
  });

  it('沒有多餘的鍵時不顯示清單', async () => {
    const w = await mountDialog();
    await pick();
    expect(q('report-extra')).toBeNull();
    w.unmount();
  });

  it('previewId 為 null（這個環境不暫存）：套用停用並顯示說明', async () => {
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview' ? report({ previewId: null, expiresUtc: null, importEnabled: false }) : undefined),
      { importEnabled: false });
    await pick();
    expect(q('pack-apply')!.getAttribute('disabled') ?? q('pack-apply')!.getAttribute('aria-disabled')).not.toBeNull();
    expect(q('pack-import-disabled')).not.toBeNull();
    w.unmount();
  });

  it('超過 packMaxBytes 不呼叫預覽，顯示大小上限', async () => {
    const w = await mountDialog(() => undefined, { packMaxBytes: 4 });
    await pick();
    expect(previews()).toHaveLength(0);
    expect(q('pack-error')!.textContent).toContain('不能超過');
    w.unmount();
  });

  it('整包錯誤 400 顯示 errors.file 的文字；413 顯示大小上限', async () => {
    const w = await mountDialog(() => new HttpFail(400, { code: 'localePackInvalid', errors: { file: ['不收由右至左的語系'] } }));
    await pick();
    expect(q('pack-error')!.textContent).toContain('不收由右至左的語系');
    w.unmount();
    const w2 = await mountDialog(() => new HttpFail(413));
    await pick();
    expect(q('pack-error')!.textContent).toContain('不能超過');
    w2.unmount();
  });
});

describe('LocalePackImportDialog 套用', () => {
  it('套用送 previewId 與 fileHash；成功後失效三個 query key，新語系未啟用時出現「現在啟用」', async () => {
    const w = await mountDialog();
    await pick();
    const spy = vi.spyOn(qc, 'invalidateQueries');
    q('pack-apply')!.click();
    await tick();
    const apply = calls.find((c) => c.url === '/i18n/packs/apply')!;
    expect(bodyOf(apply)).toEqual({ previewId: 'pv-1', fileHash: 'abc', applySourceChanged: false });
    for (const k of ['["locale-admin"]', '["effective-policies"]', '["auth-options"]']) expect(keys(spy)).toContain(k);
    expect(q('pack-done')).not.toBeNull();
    expect(q('pack-enable')).not.toBeNull();
    w.unmount();
  });

  it('「現在啟用」把新語系加進 locale.enabled 的現有清單', async () => {
    const w = await mountDialog();
    await pick();
    q('pack-apply')!.click();
    await tick();
    q('pack-enable')!.click();
    await tick();
    const put = calls.find((c) => c.method === 'put' && c.url === '/system/policies/locale.enabled')!;
    expect(bodyOf(put)).toEqual({ value: ['zh-TW', 'en-US', 'ja'] });
    expect(q('pack-enable')).toBeNull();
    w.unmount();
  });

  it('已經啟用的語系沒有「現在啟用」', async () => {
    const w = await mountDialog((c) => (c.url === '/i18n/packs/apply' ? { code: 'th', isNew: false, noChanges: false, packId: 7, enabled: true } : undefined));
    await pick();
    q('pack-apply')!.click();
    await tick();
    expect(q('pack-enable')).toBeNull();
    w.unmount();
  });

  it('套用 409 過期：顯示後端訊息與「重新預覽」，按下後用同一個檔再預覽一次', async () => {
    const w = await mountDialog((c) => (c.url === '/i18n/packs/apply'
      ? new HttpFail(409, { code: 'localePackStale', message: '語系在預覽之後被變更了，請重新上傳預覽' }) : undefined));
    await pick();
    q('pack-apply')!.click();
    await tick();
    expect(q('pack-error')!.textContent).toContain('語系在預覽之後被變更了');
    expect(previews()).toHaveLength(1);
    q('pack-repreview')!.click();
    await tick();
    expect(previews()).toHaveLength(2);
    expect([...new Uint8Array(previews()[1].data as ArrayBuffer)]).toEqual([...FILE_BYTES]);
    w.unmount();
  });
});

describe('LocalePackImportDialog 換檔與關閉時作廢舊流程（第二輪審查必修 1）', () => {
  const deferred = <T>() => {
    let resolve!: (v: T) => void; let reject!: (e: unknown) => void;
    const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
    return { promise, resolve, reject };
  };
  const reportFor = (id: string) => report({ previewId: `pv-${id}`, fileHash: `hash-${id}`, fileName: `${id}.json`,
    locale: { code: 'ja', isNew: true, builtin: false, nativeName: `語系${id}`, quasarLang: 'ja', fallbackCode: 'en-US', changes: [], ignored: [] } });
  const BYTES_A = new Uint8Array([1]);
  const BYTES_B = new Uint8Array([2]);
  const firstByte = (c: Call) => new Uint8Array(c.data as ArrayBuffer)[0];

  it('先選 A 再選 B，B 先回、A 後回：報告與套用都是 B', async () => {
    const waits = { 1: deferred<unknown>(), 2: deferred<unknown>() } as Record<number, ReturnType<typeof deferred<unknown>>>;
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview' ? waits[firstByte(c)]!.promise : undefined));
    await pick(BYTES_A, 'A.json');
    await pick(BYTES_B, 'B.json');
    waits[2]!.resolve(reportFor('B'));
    await tick();
    waits[1]!.resolve(reportFor('A'));
    await tick();
    expect(q('pack-report')!.textContent).toContain('語系B');
    expect(q('pack-report')!.textContent).not.toContain('語系A');
    q('pack-apply')!.click();
    await tick();
    expect(bodyOf(calls.find((c) => c.url === '/i18n/packs/apply'))).toEqual({ previewId: 'pv-B', fileHash: 'hash-B', applySourceChanged: false });
    w.unmount();
  });

  it('A 的預覽在選 B 之後才失敗：不顯示 A 的錯誤', async () => {
    const waits = { 1: deferred<unknown>(), 2: deferred<unknown>() } as Record<number, ReturnType<typeof deferred<unknown>>>;
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview' ? waits[firstByte(c)]!.promise : undefined));
    await pick(BYTES_A, 'A.json');
    await pick(BYTES_B, 'B.json');
    waits[2]!.resolve(reportFor('B'));
    await tick();
    waits[1]!.reject(new Error('A 壞了'));
    await tick();
    expect(q('pack-error')).toBeNull();
    expect(q('pack-report')!.textContent).toContain('語系B');
    w.unmount();
  });

  it('A 還在讀檔時換成 B：只預覽 B', async () => {
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview' ? reportFor(firstByte(c) === 1 ? 'A' : 'B') : undefined));
    const input = q('pack-file') as HTMLInputElement;
    const reading = deferred<ArrayBuffer>();
    const fileA = new File([BYTES_A as BlobPart], 'A.json', { type: 'application/json' });
    Object.defineProperty(fileA, 'arrayBuffer', { value: () => reading.promise });
    Object.defineProperty(input, 'files', { value: [fileA], configurable: true });
    input.dispatchEvent(new Event('change'));
    await tick();
    await pick(BYTES_B, 'B.json');
    reading.resolve(BYTES_A.buffer as ArrayBuffer);
    await tick();
    expect(previews()).toHaveLength(1);
    expect(firstByte(previews()[0]!)).toBe(2);
    expect(q('pack-report')!.textContent).toContain('語系B');
    expect(document.body.textContent).toContain('B.json');
    expect(document.body.textContent).not.toContain('A.json');
    w.unmount();
  });

  it('預覽中關閉再打開：舊流程的結果不寫回', async () => {
    const wait = deferred<unknown>();
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview' ? wait.promise : undefined));
    await pick(BYTES_A, 'A.json');
    await w.setProps({ modelValue: false });
    await tick();
    await w.setProps({ modelValue: true });
    await tick();
    wait.resolve(reportFor('A'));
    await tick();
    expect(q('pack-report')).toBeNull();
    expect(q('pack-loading')).toBeNull();
    w.unmount();
  });

  it('套用中關閉再打開：舊套用的結果不寫回', async () => {
    const wait = deferred<unknown>();
    const w = await mountDialog((c) => (c.url === '/i18n/packs/apply' ? wait.promise : undefined));
    await pick();
    q('pack-apply')!.click();
    await tick();
    await w.setProps({ modelValue: false });
    await tick();
    await w.setProps({ modelValue: true });
    await tick();
    wait.resolve({ code: 'ja', isNew: true, noChanges: false, packId: 5, enabled: false });
    await tick();
    expect(q('pack-done')).toBeNull();
    w.unmount();
  });

  it('預覽與套用進行中停用換檔', async () => {
    const previewWait = deferred<unknown>();
    const applyWait = deferred<unknown>();
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview' ? previewWait.promise : c.url === '/i18n/packs/apply' ? applyWait.promise : undefined));
    const disabled = () => q('pack-pick')!.getAttribute('disabled') ?? q('pack-pick')!.getAttribute('aria-disabled');
    await pick();
    expect(disabled()).not.toBeNull();
    previewWait.resolve(reportFor('A'));
    await tick();
    expect(disabled()).toBeNull();
    q('pack-apply')!.click();
    await tick();
    expect(disabled()).not.toBeNull();
    applyWait.resolve({ code: 'ja', isNew: true, noChanges: false, packId: 5, enabled: true });
    await tick();
    w.unmount();
  });
});

describe('LocalePackImportDialog 報告補強（i4d2）', () => {
  it('builtForDiffers 警告顯示三個參數，不是 unknown 文案', async () => {
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview' ? report({ warnings: [{ code: 'builtForDiffers', args: ['2026.10', '2026.11', '42'] }] }) : undefined));
    await pick();
    const text = q('report-warnings')!.textContent!;
    expect(text).toContain('2026.10');
    expect(text).toContain('2026.11');
    expect(text).toContain('42');
    expect(text).not.toContain('注意事項');
    w.unmount();
  });

  it('確認句數與已失效清除數有值才顯示，0 不顯示', async () => {
    const w = await mountDialog();
    await pick();
    expect(q('report-confirmed')).toBeNull();
    expect(q('report-orphaned-dropped')).toBeNull();
    w.unmount();
    const w2 = await mountDialog((c) => (c.url === '/i18n/packs/preview'
      ? report({ ui: section({ confirmed: 2 }), server: section({ confirmed: 1 }), orphanedDropped: { ui: 3, server: 1 } }) : undefined));
    await pick();
    expect(q('report-confirmed')!.textContent).toContain('確認原文已更新 3 句');
    expect(q('report-orphaned-dropped')!.textContent).toContain('這次套用會清掉 4 句已失效的覆寫（上一版仍保留）');
    w2.unmount();
  });

  it('completeness.topMissing 有值時列出分類與缺數，空陣列不顯示', async () => {
    const w = await mountDialog();
    await pick();
    expect(q('report-top-missing')).toBeNull();
    w.unmount();
    const w2 = await mountDialog((c) => (c.url === '/i18n/packs/preview'
      ? report({ completeness: { ui: { have: 1, total: 2 }, server: { have: 1, total: 2 },
        topMissing: [{ segment: 'ui', category: 'approval', missing: 120 }, { segment: 'server', category: 'report', missing: 7 }] } }) : undefined));
    await pick();
    const text = q('report-top-missing')!.textContent!;
    expect(text).toContain('approval 缺 120 句');
    expect(text).toContain('report 缺 7 句');
    w2.unmount();
  });
});

describe('LocalePackImportDialog 以此語系預覽（i4d2）', () => {
  const effective = (locales: string[]) => ({
    values: { 'locale.default': 'zh-TW', 'locale.enabled': ['zh-TW'] },
    locales: locales.map((code) => ({ code, nativeName: code, quasarLang: null, fallbackCode: null, uiHash: '' })),
  });
  afterEach(() => { switchLocale.mockReset(); setLocaleInfos([]); });

  it('套用成功且未啟用：有「以此語系預覽」；按下先更新語系清單（含新代碼）才切到試看', async () => {
    let seen: string[] = [];
    switchLocale.mockImplementation(async () => { seen = installedLocales(); return true; });
    const w = await mountDialog((c) => (c.url === '/policies/effective' ? effective(['zh-TW', 'ja']) : undefined));
    await pick();
    q('pack-apply')!.click();
    await tick();
    expect(installedLocales()).not.toContain('ja');
    q('pack-preview')!.click();
    await tick();
    expect(switchLocale).toHaveBeenCalledTimes(1);
    expect(switchLocale.mock.calls[0]![1]).toBe('ja');
    expect(switchLocale.mock.calls[0]![2]).toEqual({ preview: true });
    expect(seen).toContain('ja');
    w.unmount();
  });

  it('生效清單沒有這個代碼：不切、顯示載入失敗', async () => {
    const w = await mountDialog((c) => (c.url === '/policies/effective' ? effective(['zh-TW']) : undefined));
    await pick();
    q('pack-apply')!.click();
    await tick();
    q('pack-preview')!.click();
    await tick();
    expect(switchLocale).not.toHaveBeenCalled();
    expect(document.body.textContent).toContain('無法載入');
    w.unmount();
  });

  it('已啟用的語系沒有「以此語系預覽」', async () => {
    const w = await mountDialog((c) => (c.url === '/i18n/packs/apply' ? { code: 'th', isNew: false, noChanges: false, packId: 7, enabled: true } : undefined));
    await pick();
    q('pack-apply')!.click();
    await tick();
    expect(q('pack-preview')).toBeNull();
    w.unmount();
  });
});

describe('LocalePackImportDialog 關閉重開後舊流程不寫回（#71）', () => {
  const deferred = <T>() => {
    let resolve!: (v: T) => void; let reject!: (e: unknown) => void;
    const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
    return { promise, resolve, reject };
  };

  it('#71-1 套用送出後關閉重開並選了另一個檔，舊套用才回 409：新對話框不顯示舊錯誤、沒有「重新預覽」', async () => {
    const wait = deferred<unknown>();
    const w = await mountDialog((c) => (c.url === '/i18n/packs/apply' ? wait.promise : undefined));
    await pick();
    q('pack-apply')!.click();
    await tick();
    await w.setProps({ modelValue: false });
    await w.setProps({ modelValue: true });
    await pick(new Uint8Array([9]), 'other.langpack.json');
    // 直接丟 ApiError 的形狀（deferred 繞過 axios interceptor）
    wait.reject({ status: 409, code: 'localePackStale', message: '語系在預覽之後被變更了' });
    await tick();
    expect(q('pack-error')).toBeNull();
    expect(q('pack-repreview')).toBeNull();
    expect(document.body.textContent).not.toContain('語系在預覽之後被變更了');
    w.unmount();
  });

  it('#71-1 「現在啟用」才回 400：關閉重開並選了另一個檔後，不顯示在新對話框', async () => {
    const wait = deferred<unknown>();
    const w = await mountDialog((c) => (c.url === '/system/policies' ? wait.promise : undefined));
    await pick();
    q('pack-apply')!.click();
    await tick();
    q('pack-enable')!.click();
    await tick();
    await w.setProps({ modelValue: false });
    await w.setProps({ modelValue: true });
    await pick(new Uint8Array([9]), 'other.langpack.json');
    wait.reject({ status: 400, code: 'localeEnableInvalid', message: '政策不允許啟用這個語系' });
    await tick();
    expect(q('pack-error')).toBeNull();
    expect(document.body.textContent).not.toContain('政策不允許啟用這個語系');
    w.unmount();
  });

  it('#71-2 多餘的鍵含 HTML 與腳本字串：以文字節點呈現，不產生元素', async () => {
    const evil = '<img src=x onerror=alert(1)>';
    const script = '<script>window.__pwned = 1</script>';
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview'
      ? report({ ui: section({ extra: 2, extraKeys: [evil, script] }) }) : undefined));
    await pick();
    const box = q('report-extra')!;
    expect(box.querySelector('img')).toBeNull();
    expect(box.querySelector('script')).toBeNull();
    expect(box.textContent).toContain(evil);
    expect(box.textContent).toContain(script);
    expect((window as unknown as { __pwned?: number }).__pwned).toBeUndefined();
    w.unmount();
  });
});

describe('LocalePackImportDialog 設計資料（i4e）', () => {
  it('接受 .json 與 .xlsx', async () => {
    const w = await mountDialog();
    expect((q('pack-file') as HTMLInputElement).accept).toContain('.xlsx');
    expect((q('pack-file') as HTMLInputElement).accept).toContain('.json');
    w.unmount();
  });

  it('原文已改：列出檔案與目前的原文；預設不套用，勾「仍套用這些列」才送 applySourceChanged', async () => {
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview' ? report({ designData: design({
      count: 3, changed: 1, sourceChanged: 2,
      sourceChangedItems: [{ path: 'local:field:9/label', fileSource: '舊名稱', currentSource: '新名稱' }],
    }) }) : undefined));
    await pick();
    const list = q('report-design-source-changed')!.textContent!;
    expect(list).toContain('local:field:9/label');
    expect(list).toContain('舊名稱');
    expect(list).toContain('新名稱');
    expect(list).toContain('共 2 筆');
    const box = q('pack-apply-source-changed')!;
    expect(box.textContent).toContain('2');
    box.click();
    await tick();
    q('pack-apply')!.click();
    await tick();
    expect(bodyOf(calls.find((c) => c.url === '/i18n/packs/apply'))).toEqual({ previewId: 'pv-1', fileHash: 'abc', applySourceChanged: true });
    w.unmount();
  });

  it('沒有原文已改的列時不顯示勾選框', async () => {
    const w = await mountDialog();
    await pick();
    expect(q('pack-apply-source-changed')).toBeNull();
    w.unmount();
  });

  it('新安裝語系：同一份報告呈現會安裝與會改的設計資料（#127）', async () => {
    const w = await mountDialog();
    await pick();
    expect(q('pack-report')!.textContent).toContain(zhTW.localePacks.report.installNew.replace('{name}', '日本語').replace('{code}', 'ja'));
    expect(q('report-design-changed')!.textContent).toContain('9');
    expect(q('report-design-data')!.textContent).not.toContain('安裝後再匯入');
    w.unmount();
  });

  it('拒收原因顯示文字（公式、標題選項、別套系統、語系數上限、過長；上限帶出數字）', async () => {
    const w = await mountDialog((c) => (c.url === '/i18n/packs/preview' ? report({ designData: design({ count: 5, rejected: 5, rejectedItems: [
      { key: 'local:field:9/label', reason: 'formula', args: [] }, { key: 'app:crm/module:order/option:open/label', reason: 'titleOption', args: [] },
      { key: 'local:field:10/label', reason: 'otherSystem', args: [] }, { key: 'local:field:11/label', reason: 'tooManyLocales', args: ['30'] },
      { key: 'local:field:12/label', reason: 'tooLong', args: ['4000'] },
    ] }) }) : undefined));
    await pick();
    const text = q('report-design-rejected-list')!.textContent!;
    expect(text).toContain(zhTW.localePacks.reasons.formula);
    expect(text).toContain(zhTW.localePacks.reasons.titleOption);
    expect(text).toContain(zhTW.localePacks.reasons.otherSystem);
    // 審查 r3 N1：超過上限的拒收要看得到上限數字（backend.md 使用者裁決）
    expect(text).toContain(zhTW.localePacks.reasons.tooManyLocales.replace('{max}', '30'));
    expect(text).toContain(zhTW.localePacks.reasons.tooLong.replace('{max}', '4000'));
    expect(text).not.toContain('{max}');
    w.unmount();
  });

  it('套用後顯示寫入的設計資料段數', async () => {
    const w = await mountDialog((c) => (c.url === '/i18n/packs/apply'
      ? { code: 'ja', isNew: false, noChanges: false, packId: 5, enabled: true, designDataApplied: 7 } : undefined));
    await pick();
    q('pack-apply')!.click();
    await tick();
    expect(q('pack-design-applied')!.textContent).toContain('7');
    w.unmount();
  });
});

describe('匯入對話框走查文案（審查 r3）', () => {
  it('繁中提示以動詞開頭；英文「仍套用」不分單複數', () => {
    expect(zhTW.localePacks.dialog.hint.startsWith('可匯入 .langpack.json')).toBe(true);
    const i18n = createI18n({ legacy: false, locale: 'en-US', messages: { 'en-US': enUS } });
    const one = i18n.global.t('localePacks.design.applySourceChanged', { n: 1 });
    expect(one).toContain('1');
    expect(one).not.toMatch(/\b1 rows\b/);
  });
});
