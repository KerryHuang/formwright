import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { FACTORY_ME_THEME } from 'src/domain/theme/theme-fixtures';
import type { MeTheme } from 'src/domain/theme/theme-model';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import AppearancePage from './AppearancePage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { getMe: vi.fn(), saveSiteTheme: vi.fn(), getThemeDefaults: vi.fn(), uploadBrandLogo: vi.fn(), removeBrandLogo: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const SITE: MeTheme = { ...FACTORY_ME_THEME, defaultMode: 'light', defaultStyle: 'enterprise' };
let mounted: ReturnType<typeof mount> | undefined;

async function mountPage(over: { isSystemAdmin?: boolean; theme?: Partial<MeTheme> } = {}) {
  api.getMe.mockResolvedValue({
    userId: 'admin', displayName: 'A', mustChangePassword: false, isSystemAdmin: over.isSystemAdmin ?? true, groups: [],
    designer: { read: true, add: true, edit: true, delete: true }, permissionAdmin: true, theme: { ...SITE, ...over.theme },
  });
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(AppearancePage))) };
  mounted = mount(Host, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], i18n, createPinia(),
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
  return mounted;
}
const q = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const checked = (id: string) => q(id)?.getAttribute('aria-checked');
const modeButton = (label: string) => [...document.body.querySelectorAll('[data-testid="mode-toggle"] .q-btn')].find((b) => b.textContent?.includes(label)) as HTMLElement;

describe('AppearancePage', () => {
  beforeEach(() => {
    vi.clearAllMocks();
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
    expect(api.saveSiteTheme).toHaveBeenCalledWith({ mode: 'dark', style: 'industrial', siteName: '', primaryColor: '' });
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
