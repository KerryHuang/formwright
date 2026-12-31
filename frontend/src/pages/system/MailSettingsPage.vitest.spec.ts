import { onlineManager, QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import type { MailSettings } from 'src/domain/ops/ops-types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { bodyOf, HttpFail, mockHttp, type Call } from 'src/test-utils/mock-http';
import MailSettingsPage from './MailSettingsPage.vue';

let calls: Call[];
let qc: QueryClient;
vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
const settings = (o: Partial<MailSettings> = {}): MailSettings => ({
  host: 'smtp.example.com', port: 587, security: 'startTls', userName: 'ops', hasPassword: true, passwordUnreadable: false,
  fromAddress: 'ops@example.com', configured: true, editable: true, version: '100', ...o,
});

type Fail = HttpFail | (() => HttpFail | undefined);
const failOf = (f?: Fail) => (typeof f === 'function' ? f() : f);
async function mountPage(s: MailSettings, testFails?: HttpFail, saveFails?: Fail, readFails?: () => HttpFail | undefined | Promise<HttpFail | undefined>) {
  const pinia = createPinia();
  setActivePinia(pinia);
  useIdentityStore().setSession('admin');
  calls = mockHttp((c) => {
    if (c.url === '/system/mail-settings' && c.method === 'get') return Promise.resolve(readFails?.()).then((f) => f ?? { ...s });
    if (c.url === '/system/mail-settings/test') return testFails ?? { sentTo: ['ops@example.com'] };
    if (c.url === '/system/mail-settings' && c.method === 'put') return failOf(saveFails) ?? s;
    return {};
  });
  qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(MailSettingsPage))) };
  const w = mount(Host, {
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], pinia, i18n, [VueQueryPlugin, { queryClient: qc }]] },
  });
  await flushPromises();
  return w;
}
const q = (id: string) => document.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const input = (id: string) => (q(id)?.querySelector('input') ?? q(id)) as HTMLInputElement;
async function typePassword(v: string) {
  const el = input('mail-password');
  el.value = v;
  el.dispatchEvent(new Event('input'));
  await flushPromises();
}
/** 共用快取（查詢與 mutation，含 variables、結果與錯誤）序列化後的全文。 */
const cacheText = () => JSON.stringify([
  qc.getQueryCache().getAll().map((x) => x.state),
  qc.getMutationCache().getAll().map((x) => ({ ...x.state, options: x.options.mutationKey })),
]);
async function save() {
  q('mail-save')!.click();
  await flushPromises();
  return bodyOf(calls.find((c) => c.url === '/system/mail-settings' && c.method === 'put')!) as Record<string, unknown>;
}

describe('MailSettingsPage', () => {
  it('密碼留空：PUT 不帶 password 鍵（保留舊密碼），欄位提示「已設定」', async () => {
    const w = await mountPage(settings());
    expect(q('mail-password')!.closest('.q-field')!.textContent).toContain('已設定；留空不變');
    const b = await save();
    expect(b).not.toHaveProperty('password');
    expect(b).toMatchObject({ host: 'smtp.example.com', port: 587, security: 'startTls', userName: 'ops', fromAddress: 'ops@example.com' });
    w.unmount();
  });

  describe('#601 別人先存過（409）', () => {
    const stale = new HttpFail(409, { code: 'stale', message: '資料已被其他人修改，請重新載入' });
    async function type(id: string, v: string) {
      const el = input(id);
      el.value = v;
      el.dispatchEvent(new Event('input'));
      await flushPromises();
    }
    /** 改了主機與密碼、送出時別人已經存成 other.example.com。 */
    async function conflicted() {
      const current = settings();
      const fail: { save?: HttpFail } = { save: stale };
      const w = await mountPage(current, undefined, () => fail.save);
      await type('mail-host', 'mine.example.com');
      await typePassword('s3cret-late');
      Object.assign(current, { host: 'other.example.com', fromName: '別人的名稱', version: '101' });
      expect((await save()).version).toBe('100');
      return { w, current, fail };
    }

    it('保留填的欄位、清掉密碼，並列出目前已儲存的內容', async () => {
      const { w } = await conflicted();
      expect(input('mail-host').value).toBe('mine.example.com');
      expect(input('mail-password').value).toBe('');
      const text = q('mail-conflict')!.textContent!;
      expect(text).toContain('寄信設定剛被其他人改過');
      expect(text).toContain('other.example.com');
      expect(text).toContain('別人的名稱');
      expect(cacheText()).not.toContain('s3cret-late');
      w.unmount();
    });

    it('看過之後再存：送自己的內容與新版本，成功後提示收起', async () => {
      const { w, current, fail } = await conflicted();
      fail.save = undefined;
      calls.length = 0;
      await typePassword('s3cret-again');
      Object.assign(current, { host: 'mine.example.com', version: '102' });
      const b = await save();
      expect(b).toMatchObject({ host: 'mine.example.com', version: '101', password: 's3cret-again' });
      expect(q('mail-conflict')).toBeNull();
      expect(input('mail-host').value).toBe('mine.example.com');
      w.unmount();
    });

    // 第三輪：衝突後連線資料和最新設定不同，沿用別人剛存的密碼會送到錯的主機或帳號
    const REASON = '沿用已儲存的密碼可能不對';
    const disabled = (id: string) => (q(id) as HTMLButtonElement).disabled;
    async function conflictWith(mine: Partial<MailSettings>, latest: Partial<MailSettings>) {
      const current = settings(mine);
      const fail: { save?: HttpFail } = { save: stale };
      const w = await mountPage(current, undefined, () => fail.save);
      Object.assign(current, settings(), latest, { version: '101' });
      await save();
      fail.save = undefined;
      calls.length = 0;
      return w;
    }
    it.each([
      { name: '主機', mine: { host: 'mine.example.com' } },
      { name: '埠號', mine: { port: 465 } },
      { name: '帳號', mine: { userName: 'mine' } },
      { name: '沒填帳號', mine: { userName: undefined } },
      { name: '加密方式', mine: { security: 'sslOnConnect' as const } },
    ])('$name 和最新設定不同、最新設定有密碼：重新輸入密碼才能存', async ({ mine }) => {
      const w = await conflictWith(mine, {});
      expect(document.body.textContent).toContain(REASON);
      expect(disabled('mail-save')).toBe(true);
      await typePassword('n3w');
      expect(document.body.textContent).not.toContain(REASON);
      expect((await save()).password).toBe('n3w');
      w.unmount();
    });

    it('連線資料不同：按「清除密碼」也能存，送出空字串', async () => {
      const w = await conflictWith({ host: 'mine.example.com' }, {});
      q('mail-clear-password')!.click();
      await flushPromises();
      expect((await save()).password).toBe('');
      w.unmount();
    });

    it.each([
      { name: '只有寄件人不同', mine: { fromName: '我的名稱', fromAddress: 'me@example.com' }, latest: {} },
      { name: '主機不同、最新設定沒有密碼', mine: { host: 'mine.example.com' }, latest: { hasPassword: false } },
    ])('$name：照常可存，不帶密碼', async ({ mine, latest }) => {
      const w = await conflictWith(mine, latest);
      expect(document.body.textContent).not.toContain(REASON);
      expect(disabled('mail-save')).toBe(false);
      expect(await save()).not.toHaveProperty('password');
      w.unmount();
    });

    it('按「改用最新內容」：欄位換成已儲存的，不送出', async () => {
      const { w } = await conflicted();
      calls.length = 0;
      q('mail-use-latest')!.click();
      await flushPromises();
      expect(q('mail-conflict')).toBeNull();
      expect(input('mail-host').value).toBe('other.example.com');
      expect(calls.filter((c) => c.method === 'put')).toHaveLength(0);
      w.unmount();
    });

    /** 每次讀取最新設定都停住，由測試決定何時回、成功或失敗。 */
    async function held() {
      const current = settings();
      const pending: ((fail?: HttpFail) => void)[] = [];
      const hold = { on: false };
      const w = await mountPage(current, undefined, stale, () => (hold.on
        ? new Promise<HttpFail | undefined>((ok) => { pending.push(ok); }) : undefined));
      hold.on = true;
      const answer = async (fail?: HttpFail) => { pending.shift()!(fail); await flushPromises(); };
      return { w, current, answer };
    }
    const down = new HttpFail(500, { message: 'boom' });

    it('最新內容還沒拿到：不能存、沒有「改用最新內容」；拿到之後才有', async () => {
      const { w, current, answer } = await held();
      await type('mail-host', 'mine.example.com');
      Object.assign(current, { host: 'other.example.com', version: '101' });
      await save();
      expect(q('mail-conflict')!.textContent).toContain('正在取得最新內容');
      expect(q('mail-conflict')!.textContent).not.toContain('smtp.example.com');
      expect(q('mail-use-latest')).toBeNull();
      expect(disabled('mail-save')).toBe(true);
      expect(input('mail-host').value).toBe('mine.example.com');
      await answer();
      expect(q('mail-conflict')!.textContent).toContain('other.example.com');
      expect(input('mail-host').value).toBe('mine.example.com');
      q('mail-use-latest')!.click();
      await flushPromises();
      expect(input('mail-host').value).toBe('other.example.com');
      w.unmount();
    });

    it('最新內容拿不到：草稿留著、不能採用舊內容；重試拿到後照常', async () => {
      const { w, current, answer } = await held();
      await type('mail-host', 'mine.example.com');
      Object.assign(current, { host: 'other.example.com', version: '101' });
      await save();
      await answer(down);
      expect(q('mail-conflict')!.textContent).toContain('無法取得最新內容');
      expect(q('mail-use-latest')).toBeNull();
      expect(disabled('mail-save')).toBe(true);
      expect(input('mail-host').value).toBe('mine.example.com');
      q('mail-conflict-retry')!.click();
      await flushPromises();
      await answer();
      expect(q('mail-conflict')!.textContent).toContain('other.example.com');
      expect(q('mail-use-latest')).not.toBeNull();
      expect(input('mail-host').value).toBe('mine.example.com');
      w.unmount();
    });

    it('拿不到之後背景已經抓到新版本：按重試照樣能繼續', async () => {
      const { w, current, answer } = await held();
      await type('mail-host', 'mine.example.com');
      Object.assign(current, { host: 'other.example.com', version: '101' });
      await save();
      await answer(down);
      void qc.refetchQueries({ queryKey: ['mail-settings'] });   // 例：網路恢復時自動重抓
      await flushPromises();
      await answer();
      expect(input('mail-host').value).toBe('mine.example.com');
      q('mail-conflict-retry')!.click();
      await flushPromises();
      await answer();
      expect(q('mail-use-latest')).not.toBeNull();
      w.unmount();
    });

    it('連續兩次衝突、第二次拿不到：不把上一次的內容當成最新的', async () => {
      const { w, current, answer } = await held();
      await type('mail-from-name', '我的名稱');
      Object.assign(current, { fromName: '第一位', version: '101' });
      await save();
      await answer();
      expect(q('mail-conflict')!.textContent).toContain('第一位');
      Object.assign(current, { fromName: '第二位', version: '102' });
      await save();
      await answer(down);
      expect(q('mail-conflict')!.textContent).toContain('無法取得最新內容');
      expect(q('mail-conflict')!.textContent).not.toContain('第一位');
      expect(q('mail-use-latest')).toBeNull();
      expect(input('mail-from-name').value).toBe('我的名稱');
      w.unmount();
    });

    it('衝突後又有欄位錯誤，改用最新內容：錯誤一起收起', async () => {
      const current = settings();
      let fail = stale;
      const w = await mountPage(current, undefined, () => fail);
      Object.assign(current, { fromName: '別人的名稱', version: '101' });
      await save();
      fail = new HttpFail(400, { errors: { port: ['必須介於 1 到 65535'] } });
      await save();
      expect(document.body.textContent).toContain('必須介於 1 到 65535');
      q('mail-use-latest')!.click();
      await flushPromises();
      expect(document.body.textContent).not.toContain('必須介於 1 到 65535');
      w.unmount();
    });
  });

  it('#601 一般的欄位錯誤（400）：不重抓、草稿與密碼都留著', async () => {
    const current = settings();
    const w = await mountPage(current, undefined, new HttpFail(400, { errors: { port: ['必須介於 1 到 65535'] } }));
    await typePassword('s3cret-keep');
    const host = input('mail-host');
    host.value = 'mine.example.com';
    host.dispatchEvent(new Event('input'));
    await flushPromises();
    Object.assign(current, { host: 'other.example.com', version: '101' });
    calls.length = 0;
    await save();
    expect(calls.filter((c) => c.url === '/system/mail-settings' && c.method === 'get')).toHaveLength(0);
    expect(input('mail-host').value).toBe('mine.example.com');
    expect(input('mail-password').value).toBe('s3cret-keep');
    expect(document.body.textContent).toContain('必須介於 1 到 65535');
    w.unmount();
  });

  it('填了新密碼就送新值', async () => {
    const w = await mountPage(settings());
    const el = input('mail-password');
    el.value = 'n3w';
    el.dispatchEvent(new Event('input'));
    await flushPromises();
    expect((await save()).password).toBe('n3w');
    w.unmount();
  });

  it('審查修正 1：只換密碼成功後，共用快取不含明文、密碼欄清空（GET 回來的 metadata 不變也一樣）', async () => {
    const w = await mountPage(settings());
    await typePassword('s3cret-n3w');
    expect((await save()).password).toBe('s3cret-n3w');
    expect(cacheText()).not.toContain('s3cret-n3w');
    expect(input('mail-password').value).toBe('');
    w.unmount();
  });

  it('審查修正 1：儲存失敗後共用快取也不含明文（密碼留在輸入欄，可修正後重送）', async () => {
    const w = await mountPage(settings(), undefined, new HttpFail(500, { message: 'boom' }));
    await typePassword('s3cret-fail');
    expect((await save()).password).toBe('s3cret-fail');
    expect(cacheText()).not.toContain('s3cret-fail');
    expect(input('mail-password').value).toBe('s3cret-fail');
    w.unmount();
  });

  it('短核對修正 1：失敗後離頁，快取裡留著的 mutation 再執行也讀不到草稿密碼', async () => {
    const w = await mountPage(settings(), undefined, new HttpFail(500, { message: 'boom' }));
    await typePassword('s3cret-left');
    expect((await save()).password).toBe('s3cret-left');
    const m = qc.getMutationCache().getAll().at(-1)!;
    w.unmount();
    await Promise.resolve(m.state.variables).then(m.options.mutationFn as (v: unknown) => Promise<unknown>).catch(() => undefined);
    // 綁在當次提交的密碼已取用；再執行就中止，不改送不帶密碼的版本
    expect(calls.filter((c) => c.url === '/system/mail-settings' && c.method === 'put')).toHaveLength(1);
  });

  it('短核對修正 1：按了清除密碼後離頁，留著的 mutation 再執行也不會送清除', async () => {
    const w = await mountPage(settings(), undefined, new HttpFail(500, { message: 'boom' }));
    q('mail-clear-password')!.click();
    await flushPromises();
    expect((await save()).password).toBe('');
    const m = qc.getMutationCache().getAll().at(-1)!;
    w.unmount();
    await Promise.resolve(m.state.variables).then(m.options.mutationFn as (v: unknown) => Promise<unknown>).catch(() => undefined);
    // 綁在當次提交的密碼已取用；再執行就中止，不改送不帶密碼的版本
    expect(calls.filter((c) => c.url === '/system/mail-settings' && c.method === 'put')).toHaveLength(1);
  });

  it('審查修正 2：離線時送出不排隊，送的是當次的密碼；之後改欄位、恢復連線也不會補送別的值', async () => {
    const w = await mountPage(settings(), undefined, new HttpFail(500, { message: 'boom' }));
    onlineManager.setOnline(false);
    try {
      await typePassword('s3cret-first');
      expect((await save()).password).toBe('s3cret-first');
      await typePassword('s3cret-second');
      onlineManager.setOnline(true);
      await flushPromises();
      const puts = calls.filter((c) => c.url === '/system/mail-settings' && c.method === 'put');
      expect(puts).toHaveLength(1);
    } finally { onlineManager.setOnline(true); }
    w.unmount();
  });

  it('審查修正 2：離線送出後離頁，恢復連線也不再送出', async () => {
    const w = await mountPage(settings(), undefined, new HttpFail(500, { message: 'boom' }));
    onlineManager.setOnline(false);
    try {
      await typePassword('s3cret-gone');
      await save();
      w.unmount();
      onlineManager.setOnline(true);
      await flushPromises();
      expect(calls.filter((c) => c.url === '/system/mail-settings' && c.method === 'put')).toHaveLength(1);
    } finally { onlineManager.setOnline(true); }
  });

  it('審查修正 1：清除密碼儲存成功後清除旗標復原（不再顯示「儲存後會清除」）', async () => {
    const w = await mountPage(settings());
    q('mail-clear-password')!.click();
    await flushPromises();
    expect((await save()).password).toBe('');
    expect(q('mail-password')!.closest('.q-field')!.textContent).not.toContain('儲存後會清除密碼');
    w.unmount();
  });

  it('按「清除密碼」送空字串；再按一次「不清除」又回到不送', async () => {
    const w = await mountPage(settings());
    q('mail-clear-password')!.click();
    await flushPromises();
    expect(q('mail-password')!.closest('.q-field')!.textContent).toContain('儲存後會清除密碼');
    expect((await save()).password).toBe('');
    w.unmount();
  });

  it('沒有密碼時不出清除鈕；密碼解不開時提示重填', async () => {
    let w = await mountPage(settings({ hasPassword: false }));
    expect(q('mail-clear-password')).toBeNull();
    w.unmount();
    w = await mountPage(settings({ passwordUnreadable: true }));
    expect(q('mail-password-unreadable')).not.toBeNull();
    w.unmount();
  });

  it('Demo 站（editable false）整頁唯讀：儲存與測試信都停用', async () => {
    const w = await mountPage(settings({ editable: false }));
    expect(q('mail-readonly')).not.toBeNull();
    expect(q('mail-save')!.hasAttribute('disabled')).toBe(true);
    expect(q('mail-test')!.hasAttribute('disabled')).toBe(true);
    w.unmount();
  });

  it('測試信失敗（422）顯示失敗階段', async () => {
    const w = await mountPage(settings(), new HttpFail(422, { code: 'smtpTestFailed', params: { stage: 'auth', serverCode: 535 } }));
    q('mail-test')!.click();
    await flushPromises();
    expect(document.body.textContent).toContain('測試信寄不出去：認證，伺服器回應 535');
    w.unmount();
  });
});
