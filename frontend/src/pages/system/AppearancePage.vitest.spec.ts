import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { FACTORY_ME_THEME } from 'src/domain/theme/theme-fixtures';
import type { MeTheme, ThemeDefaults } from 'src/domain/theme/theme-model';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { TEST_LIMITS } from 'src/stores/test-limits';
import AppearancePage from './AppearancePage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { getMe: vi.fn(), saveSiteTheme: vi.fn(), getThemeDefaults: vi.fn(), uploadBrandLogo: vi.fn(), removeBrandLogo: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const SITE: MeTheme = { ...FACTORY_ME_THEME, defaultMode: 'light', defaultStyle: 'enterprise' };
let mounted: ReturnType<typeof mount> | undefined;
let qc: QueryClient;

async function mountPage(over: { isSystemAdmin?: boolean; theme?: Partial<MeTheme>; pinia?: ReturnType<typeof createPinia> } = {}) {
  api.getMe.mockResolvedValue({
    userId: 'admin', displayName: 'A', mustChangePassword: false, isSystemAdmin: over.isSystemAdmin ?? true, groups: [],
    designer: { read: true, add: true, edit: true, delete: true }, permissionAdmin: true, theme: { ...SITE, ...over.theme },
  });
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(AppearancePage))) };
  mounted = mount(Host, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], i18n, over.pinia ?? createPinia(),
        [VueQueryPlugin, { queryClient: qc }]],
    },
  });
  await flushPromises();
  return mounted;
}
const q = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const checked = (id: string) => q(id)?.getAttribute('aria-checked');
const modeButton = (label: string) => [...document.body.querySelectorAll('[data-testid="mode-toggle"] .q-btn')].find((b) => b.textContent?.includes(label)) as HTMLElement;

function deferred<T>() {
  let resolve!: (v: T) => void;
  const promise = new Promise<T>((r) => { resolve = r; });
  return { promise, resolve };
}

describe('AppearancePage', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    api.getThemeDefaults.mockResolvedValue({ mode: 'light', style: 'enterprise' });
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; });

  it('/me 載入失敗時顯示錯誤訊息，不是整頁空白', async () => {
    api.getMe.mockRejectedValue({ status: 500 });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(AppearancePage))) };
    mounted = mount(Host, {
      attachTo: document.body,
      global: {
        plugins: [[quasar.Quasar, { components: quasar }], i18n, createPinia(),
          [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
      },
    });
    await flushPromises();
    expect(q('appearance-load-error')?.textContent).toContain(zhTW.theme.adminLoadFailed);
  });

  it('非管理員看到 ForbiddenNotice', async () => {
    await mountPage({ isSystemAdmin: false });
    expect(q('forbidden')).not.toBeNull();
    expect(q('appearance-save')).toBeNull();
  });

  it('顯示目前的全站預設，且沒有跟隨選項', async () => {
    await mountPage();
    expect(checked('style-enterprise')).toBe('true');
    expect(checked('style-airy')).toBe('false');
    expect(q('style-follow')).toBeNull();
    expect(document.body.textContent).toContain(zhTW.theme.adminHint);
  });

  it('改了要按儲存才送出，送出的值正確', async () => {
    api.saveSiteTheme.mockResolvedValue({ mode: 'dark', style: 'industrial' });
    await mountPage();
    modeButton('深色').click();
    q('style-industrial')!.click();
    await flushPromises();
    expect(api.saveSiteTheme).not.toHaveBeenCalled();
    q('appearance-save')!.click();
    await flushPromises();
    expect(api.saveSiteTheme).toHaveBeenCalledWith({ mode: 'dark', style: 'industrial' });
  });

  it('站台名稱：載入目前值、去頭尾空白後跟著儲存送出（帳號安全設計 §12）', async () => {
    api.getThemeDefaults.mockResolvedValue({ mode: 'light', style: 'enterprise', siteName: '示範科技' });
    api.saveSiteTheme.mockResolvedValue({ mode: 'light', style: 'enterprise', siteName: '新名稱' });
    await mountPage();
    const input = q('appearance-site-name') as HTMLInputElement;
    expect(input.value).toBe('示範科技');
    input.value = ' 新名稱 ';
    input.dispatchEvent(new Event('input'));
    await flushPromises();
    q('appearance-save')!.click();
    await flushPromises();
    expect(api.saveSiteTheme).toHaveBeenCalledWith(expect.objectContaining({ siteName: '新名稱' }));
  });

  it('儲存失敗顯示錯誤，草稿回到原值', async () => {
    api.saveSiteTheme.mockRejectedValue(new Error('500'));
    await mountPage();
    q('style-industrial')!.click();
    await flushPromises();
    expect(checked('style-industrial')).toBe('true');
    q('appearance-save')!.click();
    await flushPromises();
    expect(q('appearance-error')?.textContent).toContain(zhTW.theme.saveFailed);
    expect(checked('style-industrial')).toBe('false');
    expect(checked('style-enterprise')).toBe('true');
  });

  it('儲存期間不能再改草稿，否則成功訊息會對不上伺服器存的值', async () => {
    let finish: (v: { mode: 'light'; style: 'industrial' }) => void = () => {};
    api.saveSiteTheme.mockReturnValue(new Promise((r) => { finish = r; }));
    await mountPage();
    q('style-industrial')!.click();
    await flushPromises();
    q('appearance-save')!.click();
    await flushPromises();
    q('style-airy')!.click();
    await flushPromises();
    expect(checked('style-industrial')).toBe('true');
    expect(checked('style-airy')).toBe('false');
    api.getMe.mockResolvedValue({ ...(await api.getMe()), theme: { ...SITE, defaultStyle: 'industrial' } }); // 存好之後 /me 給的就是新值
    finish({ mode: 'light', style: 'industrial' });
    await flushPromises();
    expect(checked('style-industrial')).toBe('true');
  });

  it('儲存成功後即使重新取得 /me 失敗，下一次儲存失敗仍回到伺服器已確認的值', async () => {
    api.saveSiteTheme.mockResolvedValueOnce({ mode: 'light', style: 'industrial' });
    await mountPage();
    api.getMe.mockRejectedValue({ status: 500 });
    q('style-industrial')!.click();
    await flushPromises();
    q('appearance-save')!.click();
    await flushPromises();
    expect(q('appearance-load-error')).toBeNull(); // 已有資料時，背景重取失敗不能蓋掉整頁
    api.saveSiteTheme.mockRejectedValueOnce(new Error('500'));
    q('style-airy')!.click();
    await flushPromises();
    q('appearance-save')!.click();
    await flushPromises();
    expect(checked('style-industrial')).toBe('true'); // 不是舊的 enterprise
    expect(checked('style-enterprise')).toBe('false');
  });

  describe('公司識別（階段 5 設計 §11.1）', () => {
    const BRAND = { hasLogoLight: true, hasLogoDark: false, primaryColor: '#0E7C66', version: 'v1' };
    /** 8 種風格的底色；jsdom 沒有載入風格檔，直接給一組。 */
    function stubTokens() {
      const el = document.createElement('style');
      el.textContent = "[data-mode='light']{--t-panel:#ffffff;--t-bg:#f7f7fa}[data-mode='dark']{--t-panel:#1b1c26;--t-bg:#14151c}";
      document.head.appendChild(el);
      return () => el.remove();
    }
    async function type(id: string, value: string) {
      const el = q(id) as HTMLInputElement;
      el.value = value;
      el.dispatchEvent(new Event('input'));
      await flushPromises();
    }
    async function choose(variant: 'light' | 'dark', file: File) {
      q(`brand-logo-pick-${variant}`)!.click();
      const input = q('brand-logo-file') as HTMLInputElement;
      Object.defineProperty(input, 'files', { value: [file], configurable: true });
      input.dispatchEvent(new Event('change'));
      await flushPromises();
    }

    it('主色：載入目前值、改了跟著儲存送出，清空送空字串', async () => {
      api.getThemeDefaults.mockResolvedValue({ mode: 'light', style: 'enterprise', brand: BRAND });
      api.saveSiteTheme.mockResolvedValue({ mode: 'light', style: 'enterprise', brand: { ...BRAND, primaryColor: '#112233' } });
      await mountPage();
      expect((q('brand-color') as HTMLInputElement).value).toBe('#0E7C66');
      await type('brand-color', ' #112233 ');
      q('appearance-save')!.click();
      await flushPromises();
      expect(api.saveSiteTheme).toHaveBeenLastCalledWith(expect.objectContaining({ primaryColor: '#112233' }));
      await type('brand-color', '');
      q('appearance-save')!.click();
      await flushPromises();
      expect(api.saveSiteTheme).toHaveBeenLastCalledWith(expect.objectContaining({ primaryColor: '' }));
    });

    it('主色格式不對：欄位顯示原因，不送出', async () => {
      await mountPage();
      await type('brand-color', 'red');
      expect(document.body.textContent).toContain(zhTW.theme.brandColorInvalid);
      q('appearance-save')!.click();
      await flushPromises();
      expect(api.saveSiteTheme).not.toHaveBeenCalled();
    });

    it('預覽 8 種風格×淺深，被調整過的標出來；沒選主色不顯示', async () => {
      const restore = stubTokens();
      try {
        await mountPage();
        expect(q('brand-preview')).toBeNull();
        await type('brand-color', '#FFE600');
        expect(q('brand-preview')!.children).toHaveLength(16);
        expect(q('brand-preview-airy-light')!.textContent).toContain(zhTW.theme.adjustedDarker);
        expect(q('brand-preview-airy-dark')!.textContent).not.toContain(zhTW.theme.adjustedDarker);
        await type('brand-color', '#102040');
        expect(q('brand-preview-airy-dark')!.textContent).toContain(zhTW.theme.adjustedLighter);
      } finally { restore(); }
    });

    it('Logo：選了檔就上傳，成功後顯示圖與「更換／移除」；移除送出該張', async () => {
      api.uploadBrandLogo.mockResolvedValue({ mode: 'light', style: 'enterprise', brand: { ...BRAND, version: 'v2' } });
      api.removeBrandLogo.mockResolvedValue({ mode: 'light', style: 'enterprise' });
      await mountPage();
      expect(q('brand-logo-light')!.textContent).toContain(zhTW.theme.logoNone);
      const file = new File(['x'], 'a.png', { type: 'image/png' });
      await choose('light', file);
      expect(api.uploadBrandLogo).toHaveBeenCalledWith('light', file);
      expect(q('brand-logo-light')!.querySelector('img')!.getAttribute('src')).toBe('/api/v3/dynamic/brand/logo?variant=light&v=v2');
      expect(q('brand-logo-pick-light')!.textContent).toContain(zhTW.theme.logoReplace);
      q('brand-logo-remove-light')!.click();
      await flushPromises();
      expect(api.removeBrandLogo).toHaveBeenCalledWith('light');
      expect(q('brand-logo-light')!.querySelector('img')).toBeNull();
    });

    // #592 驗收 4
    it('Logo 超過上限時不上傳，在那一張下面說明上限', async () => {
      const pinia = createPinia();
      useIdentityStore(pinia).nameLimits = { ...TEST_LIMITS, brandLogoBytes: 1024 };
      await mountPage({ pinia });
      await choose('light', new File(['x'.repeat(1025)], 'big.png', { type: 'image/png' }));
      expect(api.uploadBrandLogo).not.toHaveBeenCalled();
      expect(q('brand-logo-light')!.querySelector('[data-testid="brand-logo-error"]')!.textContent).toBe('「big.png」超過大小上限（1 KB）');
    });

    it('上傳被擋：顯示後端訊息在那一張下面，原本的設定不變', async () => {
      api.uploadBrandLogo.mockRejectedValue({ status: 400, errors: { file: ['Logo 只接受 PNG、JPEG、WebP'] } });
      await mountPage();
      await choose('dark', new File(['<svg/>'], 'a.svg'));
      expect(q('brand-logo-dark')!.querySelector('[data-testid="brand-logo-error"]')!.textContent).toBe('Logo 只接受 PNG、JPEG、WebP');
      expect(q('brand-logo-light')!.querySelector('[data-testid="brand-logo-error"]')).toBeNull();
    });

    it('只有深色版時提醒還不會顯示', async () => {
      api.getThemeDefaults.mockResolvedValue({ mode: 'light', style: 'enterprise', brand: { hasLogoLight: false, hasLogoDark: true, version: 'v' } });
      await mountPage();
      expect(q('brand-logo-need-light')!.textContent).toBe(zhTW.theme.logoNeedLight);
    });

    describe('只送改過的欄位（C3）', () => {
      const site = (over: Partial<ThemeDefaults> = {}): ThemeDefaults => ({ mode: 'light', style: 'enterprise', siteName: '示範科技', brand: BRAND, ...over });
      const value = (id: string) => (q(id) as HTMLInputElement).value;
      const submit = async () => { q('appearance-save')!.click(); await flushPromises(); };

      it('只改風格：不帶公司名稱與主色', async () => {
        api.getThemeDefaults.mockResolvedValue(site());
        api.saveSiteTheme.mockResolvedValue(site({ style: 'industrial' }));
        await mountPage();
        q('style-industrial')!.click();
        await flushPromises();
        await submit();
        expect(api.saveSiteTheme).toHaveBeenCalledWith({ style: 'industrial' });
      });

      it('只改公司名稱：不帶模式與風格，別人剛改的全站預設不會被蓋回去（#581）', async () => {
        api.getThemeDefaults.mockResolvedValue(site());
        api.saveSiteTheme.mockResolvedValue(site({ siteName: '新名稱', mode: 'dark' }));
        await mountPage();
        await type('appearance-site-name', '新名稱');
        await submit();
        expect(api.saveSiteTheme).toHaveBeenCalledWith({ siteName: '新名稱' });
      });

      it('改了模式又改回來算沒改', async () => {
        api.getThemeDefaults.mockResolvedValue(site());
        api.saveSiteTheme.mockResolvedValue(site());
        await mountPage();
        modeButton('深色').click();
        await flushPromises();
        modeButton('淺色').click();
        await flushPromises();
        await submit();
        expect(api.saveSiteTheme).toHaveBeenCalledWith({});
      });

      it('改回原值（或只差空白與大小寫）算沒改；只改名稱就只帶名稱', async () => {
        api.getThemeDefaults.mockResolvedValue(site());
        api.saveSiteTheme.mockResolvedValue(site({ siteName: '新名稱' }));
        await mountPage();
        await type('appearance-site-name', '新名稱');
        await type('brand-color', ' #0e7c66 ');
        await submit();
        expect(api.saveSiteTheme).toHaveBeenLastCalledWith({ siteName: '新名稱' });
        await submit(); // 已經存好，再按一次沒有改過的欄位
        expect(api.saveSiteTheme).toHaveBeenLastCalledWith({});
      });

      it('離開再回來先吃舊快取：重抓後沒編輯的欄位換成新值，編輯中的保留，只送編輯過的', async () => {
        api.getThemeDefaults.mockResolvedValue(site());
        await mountPage();
        mounted!.unmount();
        document.body.innerHTML = '';
        // 離開期間另一位管理員改了名稱、主色與風格
        const fresh = deferred<ThemeDefaults>();
        api.getThemeDefaults.mockReturnValue(fresh.promise);
        await mountPage({ theme: { defaultStyle: 'airy' } });
        expect(value('appearance-site-name')).toBe('示範科技'); // 舊快取
        await type('appearance-site-name', '我改的名稱');
        fresh.resolve(site({ siteName: '別人改的名稱', style: 'airy', brand: { ...BRAND, primaryColor: '#112233' } }));
        await flushPromises();
        expect(value('appearance-site-name')).toBe('我改的名稱');
        expect(value('brand-color')).toBe('#112233');
        expect(checked('style-airy')).toBe('true');
        api.saveSiteTheme.mockResolvedValue(site({ siteName: '我改的名稱', style: 'airy' }));
        await submit();
        expect(api.saveSiteTheme).toHaveBeenCalledWith({ siteName: '我改的名稱' });
      });
    });

    describe('儲存或上傳進行中（S2）', () => {
      it('等儲存回來時打的字不被回應蓋掉，下一次儲存送得出去', async () => {
        const first = deferred<ThemeDefaults>();
        api.saveSiteTheme.mockReturnValueOnce(first.promise);
        await mountPage();
        await type('appearance-site-name', '第一版');
        q('appearance-save')!.click();
        await flushPromises();
        await type('appearance-site-name', '第一版再加字');
        first.resolve({ mode: 'light', style: 'enterprise', siteName: '第一版' });
        await flushPromises();
        expect((q('appearance-site-name') as HTMLInputElement).value).toBe('第一版再加字');
        api.saveSiteTheme.mockResolvedValue({ mode: 'light', style: 'enterprise', siteName: '第一版再加字' });
        q('appearance-save')!.click();
        await flushPromises();
        expect(api.saveSiteTheme).toHaveBeenLastCalledWith({ siteName: '第一版再加字' });
      });

      it('上傳 Logo 的回應不蓋掉還沒存的名稱與主色', async () => {
        const upload = deferred<ThemeDefaults>();
        api.uploadBrandLogo.mockReturnValue(upload.promise);
        await mountPage();
        await choose('light', new File(['x'], 'a.png', { type: 'image/png' }));
        await type('appearance-site-name', '還沒存');
        await type('brand-color', '#112233');
        upload.resolve({ mode: 'light', style: 'enterprise', brand: { hasLogoLight: true, hasLogoDark: false, version: 'v2' } });
        await flushPromises();
        expect(q('brand-logo-light')!.querySelector('img')).not.toBeNull();
        expect((q('appearance-site-name') as HTMLInputElement).value).toBe('還沒存');
        expect((q('brand-color') as HTMLInputElement).value).toBe('#112233');
      });

      it('上傳與儲存依序送，後送的等前一個回來，畫面停在最後一個回應', async () => {
        const upload = deferred<ThemeDefaults>();
        api.uploadBrandLogo.mockReturnValue(upload.promise);
        api.saveSiteTheme.mockResolvedValue({ mode: 'light', style: 'enterprise', siteName: '新名稱', brand: { hasLogoLight: true, hasLogoDark: false, version: 'v2' } });
        await mountPage();
        await choose('light', new File(['x'], 'a.png', { type: 'image/png' }));
        await type('appearance-site-name', '新名稱');
        q('appearance-save')!.click();
        await flushPromises();
        expect(api.saveSiteTheme).not.toHaveBeenCalled();
        upload.resolve({ mode: 'light', style: 'enterprise', brand: { hasLogoLight: true, hasLogoDark: false, version: 'v2' } });
        await vi.waitFor(() => expect(api.saveSiteTheme).toHaveBeenCalledTimes(1));
        await flushPromises();
        expect((q('appearance-site-name') as HTMLInputElement).value).toBe('新名稱');
      });
    });

    it('公司識別載入失敗：顯示錯誤與重試，風格照常能存且不帶識別欄位；重試成功就顯示（S1）', async () => {
      api.getThemeDefaults.mockRejectedValue({ status: 500 });
      api.saveSiteTheme.mockRejectedValue({ status: 500 });
      await mountPage();
      expect(q('brand-section')).toBeNull();
      expect(q('brand-load-error')!.textContent).toContain(zhTW.theme.brandLoadFailed);
      q('style-industrial')!.click();
      await flushPromises();
      q('appearance-save')!.click();
      await flushPromises();
      expect(api.saveSiteTheme).toHaveBeenCalledWith({ style: 'industrial' });
      api.getThemeDefaults.mockResolvedValue({ mode: 'light', style: 'enterprise', siteName: '示範科技' });
      q('brand-load-retry')!.click();
      await flushPromises();
      expect(q('brand-load-error')).toBeNull();
      expect((q('appearance-site-name') as HTMLInputElement).value).toBe('示範科技');
    });

    it('名稱上限照 API 給的顯示，不是寫死的數字（C6）', async () => {
      const pinia = createPinia();
      useIdentityStore(pinia).nameLimits = { ...TEST_LIMITS, siteName: 37 };
      await mountPage({ pinia });
      const text = q('brand-section')!.textContent!;
      expect(text).toContain('37');
      expect(text).not.toContain('100');
      expect((q('appearance-site-name') as HTMLInputElement).maxLength).toBe(37);
    });

    it('Demo 站唯讀：看得到目前的 Logo 與主色，沒有上傳、移除，主色不能改', async () => {
      api.getThemeDefaults.mockResolvedValue({ mode: 'light', style: 'enterprise', siteName: '示範科技', brand: BRAND });
      await mountPage({ theme: { canSave: false } });
      expect(q('brand-logo-light')!.querySelector('img')).not.toBeNull();
      expect(q('brand-logo-pick-light')).toBeNull();
      expect(q('brand-logo-remove-light')).toBeNull();
      expect((q('brand-color') as HTMLInputElement).readOnly).toBe(true);
      expect((q('brand-color-picker') as HTMLInputElement).disabled).toBe(true);
    });
  });

  it('Demo 站唯讀、說明原因，沒有儲存鈕', async () => {
    await mountPage({ theme: { canSave: false } });
    expect(q('appearance-demo-readonly')?.textContent).toContain(zhTW.theme.adminDemoReadOnly);
    expect(q('appearance-save')).toBeNull();
    q('style-industrial')!.click();
    await flushPromises();
    expect(checked('style-industrial')).toBe('false');
  });
});
