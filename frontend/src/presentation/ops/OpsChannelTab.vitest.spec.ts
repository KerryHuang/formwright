import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { BUILTIN_LOCALES } from 'src/i18n/locale';
import { setLocaleInfos, setLocaleSettings } from 'src/i18n/locale-settings';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import OpsChannelTab from './OpsChannelTab.vue';

const channel = (value: string, isFactory: boolean) => ({
  enabled: true, toAddresses: ['a@test.invalid'], mailLocale: { value, factory: 'en-US', isFactory },
  consecutiveFailures: 0, editable: true, mailConfigured: true, version: 'v1',
});

async function mountTab(c: ReturnType<typeof channel>) {
  vi.spyOn(dynamicApi, 'getSmtpChannel').mockResolvedValue(c as never);
  const w = mount(OpsChannelTab, {
    global: { plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }), [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]] },
  });
  await flushPromises();
  return w;
}
type Opt = { value: string | null; label: string; disable?: boolean };
const optionsOf = (w: Awaited<ReturnType<typeof mountTab>>) => w.findAllComponents({ name: 'QSelect' }).find((c) => c.props('label') === '信件語系')!.props('options') as Opt[];

afterEach(() => { vi.restoreAllMocks(); setLocaleInfos(BUILTIN_LOCALES); setLocaleSettings({ enabled: ['zh-TW', 'en-US', 'th', 'vi'] }); });

describe('OpsChannelTab 儲存失敗', () => {
  it('#601 欄位錯誤（400）：不重抓，填到一半的內容留著', async () => {
    const w = await mountTab(channel('en-US', true));
    vi.spyOn(dynamicApi, 'saveSmtpChannel').mockRejectedValue({ status: 400, errors: { toAddresses: ['格式不正確'] } });
    const get = vi.mocked(dynamicApi.getSmtpChannel).mockResolvedValue({ ...channel('en-US', true), consecutiveFailures: 3 } as never);
    get.mockClear();
    const enabled = w.findAllComponents({ name: 'QToggle' })[0]!;
    enabled.vm.$emit('update:modelValue', false);
    await w.get('[data-testid="channel-save"]').trigger('click');
    await flushPromises();
    // 只有存檔前的比對抓過一次；失敗後不再重抓
    expect(get).toHaveBeenCalledTimes(1);
    expect(w.findAllComponents({ name: 'QToggle' })[0]!.props('modelValue')).toBe(false);
    expect(w.text()).toContain('格式不正確');
  });
});

describe('OpsChannelTab 信件語言', () => {
  it('只列啟用語系，出廠項顯示預設語系', async () => {
    setLocaleSettings({ enabled: ['zh-TW', 'en-US'] });
    const w = await mountTab(channel('en-US', true));
    const o = optionsOf(w);
    expect(o.map((x) => x.value)).toEqual([null, 'zh-TW', 'en-US']);
    expect(o[0]!.label).toContain('English');
  });

  it('啟用新裝的 ja：下拉有「日本語」', async () => {
    setLocaleInfos([...BUILTIN_LOCALES, { code: 'ja', nativeName: '日本語', quasarLang: 'ja', fallbackCode: 'en-US', uiHash: '' }]);
    setLocaleSettings({ enabled: ['zh-TW', 'ja'] });
    const w = await mountTab(channel('ja', false));
    const o = optionsOf(w);
    expect(o.map((x) => x.value)).toEqual([null, 'zh-TW', 'ja']);
    expect(o.find((x) => x.value === 'ja')!.label).toBe('日本語');
  });

  it('已存的語言之後被停用：仍列出並標已停用、不可新選', async () => {
    setLocaleSettings({ enabled: ['zh-TW', 'en-US'] });
    const w = await mountTab(channel('th', false));
    const o = optionsOf(w).find((x) => x.value === 'th')!;
    expect(o.label).toBe('ไทย（已停用）');
    expect(o.disable).toBe(true);
  });

  it('存檔不改信件語言時不送 mailLocale，已存語言停用也不會被後端擋', async () => {
    setLocaleSettings({ enabled: ['zh-TW', 'en-US'] });
    const save = vi.spyOn(dynamicApi, 'saveSmtpChannel').mockResolvedValue(undefined as never);
    const w = await mountTab(channel('th', false));
    await w.get('[data-testid="channel-save"]').trigger('click');
    await flushPromises();
    expect(save).toHaveBeenCalledOnce();
    expect(save.mock.calls[0]![0]).not.toHaveProperty('mailLocale');
  });
});

describe('OpsChannelTab 資料重抓與草稿 (#606)', () => {
  const base = () => channel('en-US', true);
  const toggle = (w: Awaited<ReturnType<typeof mountTab>>) => w.findAllComponents({ name: 'QToggle' })[0]!;
  const turnOff = async (w: Awaited<ReturnType<typeof mountTab>>) => { toggle(w).vm.$emit('update:modelValue', false); await flushPromises(); };
  const press = async (w: Awaited<ReturnType<typeof mountTab>>, id: string) => { await w.get(`[data-testid="${id}"]`).trigger('click'); await flushPromises(); };
  const serve = (c: object) => vi.mocked(dynamicApi.getSmtpChannel).mockResolvedValue(c as never);
  const conflict = (w: Awaited<ReturnType<typeof mountTab>>) => w.find('[data-testid="channel-conflict"]');

  it.each([['成功', true], ['失敗', false]])('寄測試信%s後重抓：沒存的草稿留著，最近狀態更新', async (_, ok) => {
    const w = await mountTab(base());
    const test = vi.spyOn(dynamicApi, 'testSmtpChannel');
    if (ok) test.mockResolvedValue({ sentTo: ['a@test.invalid'] }); else test.mockRejectedValue({ status: 422, code: 'smtpTestFailed' });
    await turnOff(w);
    serve({ ...base(), consecutiveFailures: 7 });
    await press(w, 'channel-test');
    expect(w.get('[data-testid="channel-status"]').text()).toContain('7');
    expect(toggle(w).props('modelValue')).toBe(false);
    expect(conflict(w).exists()).toBe(false);
  });

  it('存檔成功後換成伺服器的新資料（含整理過的地址），之後別處的修改照常帶進來', async () => {
    const w = await mountTab(base());
    const save = vi.spyOn(dynamicApi, 'saveSmtpChannel').mockImplementation(async () => { serve({ ...base(), enabled: false, toAddresses: ['b@test.invalid'] }); return undefined as never; });
    await turnOff(w);
    await press(w, 'channel-save');
    expect(save).toHaveBeenCalledOnce();
    expect(w.findAllComponents({ name: 'QSelect' })[0]!.props('modelValue')).toEqual(['b@test.invalid']);
    expect(conflict(w).exists()).toBe(false);
  });

  it('別人先改過：按儲存不送出，草稿留著並提示；再按一次才覆寫', async () => {
    const w = await mountTab(base());
    const save = vi.spyOn(dynamicApi, 'saveSmtpChannel').mockResolvedValue(undefined as never);
    await turnOff(w);
    serve({ ...base(), toAddresses: ['other@test.invalid'] });
    await press(w, 'channel-save');
    expect(save).not.toHaveBeenCalled();
    expect(conflict(w).exists()).toBe(true);
    expect(toggle(w).props('modelValue')).toBe(false);
    await press(w, 'channel-save');
    expect(save).toHaveBeenCalledOnce();
    expect(save.mock.calls[0]![0]).toMatchObject({ enabled: false, toAddresses: ['a@test.invalid'] });
  });

  it('別人先改過：可以改用最新內容', async () => {
    const w = await mountTab(base());
    await turnOff(w);
    serve({ ...base(), toAddresses: ['other@test.invalid'] });
    await press(w, 'channel-save');
    await press(w, 'channel-use-latest');
    expect(toggle(w).props('modelValue')).toBe(true);
    expect(w.findAllComponents({ name: 'QSelect' })[0]!.props('modelValue')).toEqual(['other@test.invalid']);
    expect(conflict(w).exists()).toBe(false);
  });

  it('存檔前確認不了最新內容：不送出，草稿留著', async () => {
    const w = await mountTab(base());
    const save = vi.spyOn(dynamicApi, 'saveSmtpChannel').mockResolvedValue(undefined as never);
    await turnOff(w);
    vi.mocked(dynamicApi.getSmtpChannel).mockRejectedValue({ status: 500, message: '系統忙線' });
    await press(w, 'channel-save');
    expect(save).not.toHaveBeenCalled();
    expect(toggle(w).props('modelValue')).toBe(false);
    // 真的結束了、也說了原因，不是還在轉圈
    expect(w.findAllComponents({ name: 'QBtn' }).find((b) => b.attributes('data-testid') === 'channel-save')!.props('loading')).toBe(false);
    expect(document.body.textContent).toContain('系統忙線');
  });

  it('建議 1：只有收件人順序不同不算別人改過；畫面與送出的保留原順序', async () => {
    const two = { ...base(), toAddresses: ['b@test.invalid', 'a@test.invalid'] };
    const w = await mountTab(two);
    const save = vi.spyOn(dynamicApi, 'saveSmtpChannel').mockResolvedValue(undefined as never);
    await turnOff(w);
    serve({ ...two, toAddresses: ['a@test.invalid', 'b@test.invalid'] });
    await press(w, 'channel-save');
    expect(conflict(w).exists()).toBe(false);
    expect(save).toHaveBeenCalledOnce();
    expect(save.mock.calls[0]![0].toAddresses).toEqual(['b@test.invalid', 'a@test.invalid']);
  });
});
