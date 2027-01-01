import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import type { RecordConversion } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import PopupSelect from 'src/components/framework/PopupSelect.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import ConvertDialog from './ConvertDialog.vue';

// 通知容器只在第一次通知時建立，跨測試不穩：改記錄 $q.notify 的呼叫來驗證
const notified = vi.hoisted(() => vi.fn());
vi.mock('quasar', async (orig) => {
  const actual = await orig<typeof import('quasar')>();
  return {
    ...actual,
    useQuasar: () => {
      const q = actual.useQuasar();
      return Object.create(q, { notify: { value: (o: unknown) => { notified(o); return (q.notify as (o: unknown) => unknown)(o); } } });
    },
  };
});
vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { convertRecord: vi.fn(), getConversionInputs: vi.fn(), getModuleSchema: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const line = (lineId: number, quantity: number, converted: number, maxQuantity = Math.max(0, quantity - converted)) =>
  ({ lineId, title: `品項${lineId}`, quantity, converted, remaining: quantity - converted, maxQuantity });
const conversion = (extra: Partial<RecordConversion> = {}): RecordConversion => ({
  key: 'q2o', name: { 'zh-TW': '報價轉訂單' }, targetModuleKey: 'order', targetName: { 'zh-TW': '訂單' }, allowed: true, targets: [],
  tolerancePercent: 0, lines: [line(1, 10, 4), line(2, 5, 5)], ...extra,
});

async function mountDialog(c: RecordConversion) {
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] });
  const push = vi.spyOn(router, 'push');
  const pinia = createPinia();
  setActivePinia(pinia);
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(ConvertDialog, {
    props: { modelValue: true, recordId: 5, rowVersion: 'rv1', conversion: c },
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
  await flushPromises();
  return { w, push, router };
}
const input = (lineId: number) => document.body.querySelector(`[data-testid="convert-quantity-${lineId}"]`) as HTMLInputElement;
const submitBtn = () => document.body.querySelector('[data-testid="convert-submit"]') as HTMLButtonElement;
const type = async (lineId: number, v: string) => { input(lineId).value = v; input(lineId).dispatchEvent(new Event('input')); await flushPromises(); };

describe('ConvertDialog', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    api.getConversionInputs.mockResolvedValue([]);
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => { document.body.innerHTML = ''; });

  it('starts every line at its remaining quantity and shows the figures', async () => {
    const { w } = await mountDialog(conversion());
    expect(input(1).value).toBe('6');
    expect(input(2).value).toBe('0');
    expect(input(2).disabled).toBe(true); // nothing left on that line
    expect(document.body.querySelector('[data-testid="convert-line-1"]')!.textContent).toContain('品項1');
    w.unmount();
  });

  it('refuses more than the remaining quantity, and nothing at all', async () => {
    const { w } = await mountDialog(conversion());
    await type(1, '7');
    expect(document.body.textContent).toContain(zhTW.docflow.convert.error.exceeds);
    expect(submitBtn().disabled).toBe(true);
    await type(1, '0');
    expect(submitBtn().disabled).toBe(true); // at least one line must be converted
    await type(1, '2.5');
    expect(submitBtn().disabled).toBe(false);
    w.unmount();
  });

  const hint = () => document.body.querySelector('[data-testid="convert-tolerance-hint"]');
  const tolerant = (...lines: ReturnType<typeof line>[]) => conversion({ tolerancePercent: 5, lines });

  it('TOL-03: with a tolerance the line starts at what is left, accepts up to the maximum and says so', async () => {
    api.convertRecord.mockResolvedValue({ id: 99, moduleKey: 'order' } as never);
    const { w } = await mountDialog(tolerant(line(1, 100, 0, 105)));
    expect(input(1).value).toBe('100');
    expect(input(1).max).toBe('105');
    expect(hint()!.textContent).toContain('這個轉換允許超轉 5%：每列最多可轉到來源數量加 5%。');
    await type(1, '105');
    expect(submitBtn().disabled).toBe(false);
    submitBtn().click();
    await flushPromises();
    expect(api.convertRecord).toHaveBeenCalledWith(5, 'q2o', { rowVersion: 'rv1', lines: [{ sourceLineId: 1, quantity: 105 }] }, expect.any(String));
    w.unmount();
  });

  it('TOL-04: more than the maximum names the limit and blocks convert', async () => {
    const { w } = await mountDialog(tolerant(line(1, 100, 0, 105)));
    await type(1, '106');
    expect(document.body.textContent).toContain('超過上限 105（含允許超轉 5%）');
    expect(submitBtn().disabled).toBe(true);
    w.unmount();
  });

  it('TOL-06: a fully received line can still take the tolerance; an exhausted one cannot', async () => {
    const { w } = await mountDialog(tolerant(line(1, 100, 100, 5), line(2, 100, 105, 0)));
    expect(input(1).value).toBe('0');
    expect(input(1).disabled).toBe(false);
    expect(input(2).value).toBe('0');
    expect(input(2).disabled).toBe(true);
    expect(document.body.querySelector('[data-testid="convert-line-2"] .text-negative')!.textContent).toContain('-5');
    await type(1, '5');
    expect(submitBtn().disabled).toBe(false);
    w.unmount();
  });

  it('perLineTolerance_Shown：伺服器給逐列比例時每列顯示自己的比例，不顯示全域提示（s2f §8.3）', async () => {
    const { w } = await mountDialog(conversion({
      tolerancePercent: 0, lines: [{ ...line(1, 100, 0, 105), tolerancePercent: 5 }, { ...line(2, 100, 0, 100), tolerancePercent: 0 }],
    }));
    expect(document.body.querySelector('[data-testid="convert-line-tolerance-1"]')!.textContent).toContain('容許 5%');
    expect(document.body.querySelector('[data-testid="convert-line-tolerance-2"]')).toBeNull();
    expect(hint()).toBeNull();
    w.unmount();
  });

  it('exceeds_UsesLineTolerance：超量訊息帶該列的比例，不看轉換設定', async () => {
    const { w } = await mountDialog(conversion({ tolerancePercent: 2, lines: [{ ...line(1, 100, 0, 103), tolerancePercent: 3 }] }));
    await type(1, '104');
    expect(document.body.textContent).toContain('超過上限 103（含允許超轉 3%）');
    w.unmount();
  });

  it('without a tolerance there is no extra line and the old wording stays', async () => {
    const { w } = await mountDialog(conversion());
    expect(hint()).toBeNull();
    await type(1, '7');
    expect(document.body.textContent).toContain(zhTW.docflow.convert.error.exceeds);
    w.unmount();
  });

  describe('VG-18 容許比例看不到（vg1 V2）', () => {
    const hidden = (lineId: number, quantity: number, converted: number) => ({ lineId, title: `品項${lineId}`, quantity, converted, remaining: quantity - converted });
    const masked = (...rows: ReturnType<typeof hidden>[]): RecordConversion => {
      const c = conversion({ toleranceHidden: true, lines: rows });
      delete c.tolerancePercent;
      return c;
    };

    it('prefills what is left, keeps a finished line open, says nothing about the tolerance and lets the server judge the limit', async () => {
      api.convertRecord.mockRejectedValue({ status: 400, errors: { 'lines[0].quantity': ['轉換數量超過剩餘量加允許超轉的上限'] } });
      const { w } = await mountDialog(masked(hidden(1, 100, 100), hidden(2, 10, 4)));
      expect([input(1).value, input(2).value]).toEqual(['0', '6']);
      expect(input(1).disabled).toBe(false);
      expect(input(1).hasAttribute('max')).toBe(false);
      expect(document.body.querySelector('[data-testid="convert-tolerance-hint"]')).toBeNull();
      expect(document.body.querySelector('[data-testid="convert-line-tolerance-1"]')).toBeNull();
      await type(1, '6');
      expect(document.body.textContent).not.toContain(zhTW.docflow.convert.error.exceeds);
      expect(submitBtn().disabled).toBe(false);
      submitBtn().click();
      await flushPromises();
      expect(document.body.querySelector('[data-testid="convert-line-1"]')!.textContent).toContain('轉換數量超過剩餘量加允許超轉的上限');
      await type(1, '-1');
      expect(submitBtn().disabled).toBe(true);
      w.unmount();
    });
  });

  it('VG-30: only a stale 409 says the record changed; any other 409 shows what the server said', async () => {
    api.convertRecord.mockRejectedValueOnce({ status: 409, message: '目前不能轉換這筆記錄' });
    const { w } = await mountDialog(conversion());
    submitBtn().click();
    await flushPromises();
    expect(JSON.stringify(notified.mock.calls)).toContain('目前不能轉換這筆記錄');
    expect(JSON.stringify(notified.mock.calls)).not.toContain(zhTW.docflow.convert.stale);
    api.convertRecord.mockRejectedValueOnce({ status: 409, code: 'stale', message: 'x' });
    submitBtn().click();
    await flushPromises();
    expect(JSON.stringify(notified.mock.calls)).toContain(zhTW.docflow.convert.stale);
    w.unmount();
  });

  it('VG-89: an answer about a quantity the user has since changed is not shown on that line', async () => {
    let refuse!: (e: unknown) => void;
    api.convertRecord.mockImplementationOnce(() => new Promise((_, reject) => { refuse = reject; }));
    const { w } = await mountDialog(conversion({ lines: [line(1, 10, 4), line(2, 10, 4)] }));
    submitBtn().click();
    await flushPromises();
    await type(1, '2');
    refuse({ status: 400, errors: { 'lines[0].quantity': ['第一列太多'], 'lines[1].quantity': ['第二列太多'] } });
    await flushPromises();
    expect(input(1).value).toBe('2');
    expect(document.body.querySelector('[data-testid="convert-line-1"]')!.textContent).not.toContain('第一列太多');
    expect(document.body.querySelector('[data-testid="convert-line-2"]')!.textContent).toContain('第二列太多');
    expect(notified).toHaveBeenCalledTimes(1);
    expect((notified.mock.calls[0]![0] as { message: string }).message).toContain('第一列太多');
    w.unmount();
  });

  it('VG-86: a detail error lands on the line that was sent at that position; lines left at 0 are not sent', async () => {
    api.convertRecord.mockRejectedValue({ status: 400, errors: { 'details.order-line[1].f_9': ['不收壞料'] } });
    api.getModuleSchema.mockResolvedValue({ blocks: [], details: [] } as never);
    const { w } = await mountDialog(conversion({ lines: [line(1, 10, 4), line(2, 5, 5), line(3, 10, 4)] }));
    submitBtn().click();
    await flushPromises();
    expect(document.body.querySelector('[data-testid="convert-line-3"]')!.textContent).toContain('不收壞料');
    for (const id of [1, 2]) expect(document.body.querySelector(`[data-testid="convert-line-${id}"]`)!.textContent).not.toContain('不收壞料');
    w.unmount();
  });

  it('sends the chosen lines with the source row version and goes to the new document', async () => {
    api.convertRecord.mockResolvedValue({ id: 99, moduleKey: 'order' } as never);
    const { w, push } = await mountDialog(conversion());
    await type(1, '3');
    submitBtn().click();
    await flushPromises();
    expect(api.convertRecord).toHaveBeenCalledWith(5, 'q2o', { rowVersion: 'rv1', lines: [{ sourceLineId: 1, quantity: 3 }] }, expect.any(String));
    expect(push).toHaveBeenCalledWith('/dynamic/order/99');
    w.unmount();
  });

  describe('phone width (ux1 cards)', () => {
    // Quasar 第一次安裝時會依視窗寬度重設 Screen；先掛一次，之後的 lt.sm 才不會被蓋掉
    beforeEach(async () => {
      (await mountDialog(conversion())).w.unmount();
      document.body.innerHTML = '';
      quasar.Screen.lt.sm = true;
    });
    afterEach(() => { quasar.Screen.lt.sm = false; });

    it('shows each line as a card with figures, group value and its own quantity input, and no table', async () => {
      const grouped = { ...line(1, 10, 4), group: { key: '7', label: '甲木材行' } };
      const { w } = await mountDialog(conversion({ groupFields: '供應商', lines: [grouped, line(2, 5, 5)] }));
      expect(document.body.querySelector('[data-testid="convert-dialog"] table')).toBeNull();
      expect(document.body.querySelector('[data-testid="convert-line-cards"]')).not.toBeNull();
      const card = document.body.querySelector('[data-testid="convert-line-1"]')!.textContent!;
      for (const part of ['品項1', '供應商：甲木材行', '10', '4', '6']) expect(card).toContain(part);
      expect(input(1).value).toBe('6');
      await type(1, '7');
      expect(document.body.textContent).toContain(zhTW.docflow.convert.error.exceeds);
      w.unmount();
    });

    it('keeps the table on wider screens', async () => {
      quasar.Screen.lt.sm = false;
      const { w } = await mountDialog(conversion());
      expect(document.body.querySelector('[data-testid="convert-dialog"] table')).not.toBeNull();
      expect(document.body.querySelector('[data-testid="convert-line-cards"]')).toBeNull();
      w.unmount();
    });
  });

  describe('T-P07 分組拆單（s4p K-08）', () => {
    const grouped = (lineId: number, key: string | undefined, label: string) =>
      ({ ...line(lineId, 10, 0), title: `品項${lineId}`, group: key === undefined ? { label } : { key, label } });
    const pr = (lines: ReturnType<typeof grouped>[]) => conversion({
      key: 'pur-pr-to-po', targetName: { 'zh-TW': '採購單' }, groupFields: '供應商', lines,
    });

    it('does not ask for the group target field: the server leaves it out of inputs, so convert is ready without picking a supplier', async () => {
      const { w } = await mountDialog(pr([grouped(1, '7', '甲木材行'), grouped(2, '8', '乙五金行')]));
      expect(api.getConversionInputs).toHaveBeenCalled();
      expect(document.body.querySelector('[data-testid="convert-inputs"]')).toBeNull();
      expect(api.getModuleSchema).not.toHaveBeenCalled();
      expect(submitBtn().disabled).toBe(false);
      w.unmount();
    });

    it('previews how many targets and the lines per group, from the server-side group values', async () => {
      const { w } = await mountDialog(pr([grouped(1, '7', '甲木材行'), grouped(2, '8', '乙五金行'), grouped(3, '7', '甲木材行')]));
      expect(document.body.querySelector('[data-testid="convert-group-preview"]')!.textContent!.trim())
        .toBe('將產生 2 張採購單：甲木材行 2 列、乙五金行 1 列');
      expect(document.body.querySelector('[data-testid="convert-line-group-2"]')!.textContent).toContain('供應商：乙五金行');
      // 本次數量改成 0 的列不算
      await type(2, '0');
      expect(document.body.querySelector('[data-testid="convert-group-preview"]')!.textContent).toContain('將產生 1 張採購單');
      w.unmount();
    });

    it('marks a line without a group value in red and blocks convert until it is left out', async () => {
      const { w } = await mountDialog(pr([grouped(1, '7', '甲木材行'), grouped(2, undefined, '')]));
      const row = document.body.querySelector('[data-testid="convert-line-2"]')!;
      expect(row.classList.contains('text-negative')).toBe(true);
      expect(row.textContent).toContain('「供應商」沒有值');
      expect(document.body.querySelector('[data-testid="convert-group-blank"]')).not.toBeNull();
      expect(submitBtn().disabled).toBe(true);
      await type(2, '0');
      expect(document.body.querySelector('[data-testid="convert-group-blank"]')).toBeNull();
      expect(submitBtn().disabled).toBe(false);
      w.unmount();
    });

    it('a line whose group value the reader cannot see says so (not "no value") and also blocks convert', async () => {
      const hidden = { ...line(2, 10, 0), title: '品項2', group: { label: '', hidden: true } };
      const { w } = await mountDialog(pr([grouped(1, '7', '甲木材行'), hidden]));
      expect(document.body.querySelector('[data-testid="convert-line-group-2"]')!.textContent).toContain('看不到這一列的「供應商」');
      expect(submitBtn().disabled).toBe(true);
      w.unmount();
    });

    it('after creating several targets, stays open and lists each one as a link instead of going to the first', async () => {
      api.convertRecord.mockResolvedValue({
        id: 31, moduleKey: 'pur-po',
        created: [
          { id: 31, moduleKey: 'pur-po', title: 'PO-0031', groups: ['甲木材行'], lineCount: 2 },
          { id: 32, moduleKey: 'pur-po', title: 'PO-0032', groups: ['乙五金行'], lineCount: 1 },
        ],
      } as never);
      const { w, push } = await mountDialog(pr([grouped(1, '7', '甲木材行'), grouped(2, '8', '乙五金行'), grouped(3, '7', '甲木材行')]));
      submitBtn().click();
      await flushPromises();
      expect(push).not.toHaveBeenCalled();
      expect(w.emitted('update:modelValue')).toBeUndefined();
      const list = document.body.querySelector('[data-testid="convert-created"]')!;
      expect(list.textContent).toContain('已建立 2 張採購單');
      expect(list.textContent).toContain('PO-0031');
      expect(list.textContent).toContain('乙五金行 1 列');
      expect(document.body.querySelector('[data-testid="convert-created-32"]')!.getAttribute('href')).toContain('/dynamic/pur-po/32');
      (document.body.querySelector('[data-testid="convert-created-close"]') as HTMLButtonElement).click();
      expect(w.emitted('update:modelValue')).toEqual([[false]]);
      w.unmount();
    });
  });

  it('lists every notice under the success message and keeps it until closed; the dialog still goes to the new document', async () => {
    const notices = ['聯絡人王雅婷已不屬於晨曦機械，沒有帶到訂單', '有一個欄位的值已不屬於本單的上層，沒有帶到訂單'];
    api.convertRecord.mockResolvedValue({ id: 99, moduleKey: 'order', notices } as never);
    const { w, push } = await mountDialog(conversion());
    await type(1, '3');
    submitBtn().click();
    await flushPromises();
    expect(notified.mock.calls.map((c) => c[0])).toEqual([
      { type: 'positive', message: zhTW.docflow.convert.done },
      ...notices.map((message) => ({ type: 'warning', message, timeout: 0, closeBtn: true })),
    ]);
    expect(push).toHaveBeenCalledWith('/dynamic/order/99');
    w.unmount();
  });

  it('a retry after a failed send reuses the Idempotency-Key, and a reopened dialog gets a new one', async () => {
    api.convertRecord.mockRejectedValueOnce({ status: 0 }).mockResolvedValue({ id: 99, moduleKey: 'order' } as never);
    const { w } = await mountDialog(conversion());
    await type(1, '3');
    submitBtn().click();
    await flushPromises();
    submitBtn().click();
    await flushPromises();
    const keys = api.convertRecord.mock.calls.map((c) => c[3]);
    expect(keys[0]).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
    expect(keys[1]).toBe(keys[0]);
    w.unmount();
    document.body.innerHTML = '';
    const again = await mountDialog(conversion());
    await type(1, '3');
    submitBtn().click();
    await flushPromises();
    expect(api.convertRecord.mock.calls[2]![3]).not.toBe(keys[0]);
    again.w.unmount();
  });

  it('數量改過就換新的鍵，改回來沿用原來那把', async () => {
    api.convertRecord.mockRejectedValue({ status: 0 });
    const { w } = await mountDialog(conversion());
    for (const n of ['3', '2', '3']) {
      await type(1, n);
      submitBtn().click();
      await flushPromises();
    }
    const keys = api.convertRecord.mock.calls.map((c) => c[3]);
    for (const k of keys) expect(k).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
    expect(keys[1]).not.toBe(keys[0]);
    expect(keys[2]).toBe(keys[0]);
    w.unmount();
  });

  it('puts a server quantity error on the line it belongs to', async () => {
    api.convertRecord.mockRejectedValue({ status: 400, errors: { 'lines[0].quantity': ['超過剩餘量'] } });
    const { w, push } = await mountDialog(conversion());
    submitBtn().click();
    await flushPromises();
    expect(document.body.querySelector('[data-testid="convert-line-1"]')!.textContent).toContain('超過剩餘量');
    expect(push).not.toHaveBeenCalled();
    w.unmount();
  });

  it('puts a server error of a target detail row on its line, naming the column', async () => {
    api.getModuleSchema.mockResolvedValue({
      blocks: [], details: [{ moduleKey: 'order-line', fields: [{ key: 'f_22', label: { 'zh-TW': '收件人' } }] }],
    } as never);
    api.convertRecord.mockRejectedValue({
      status: 400, errors: { 'details.order-line[0].f_22': ['收件人甲二已不屬於甲公司，沒有帶到訂單', '此欄位必填'] },
    });
    const { w, push } = await mountDialog(conversion());
    submitBtn().click();
    await flushPromises();
    expect(document.body.querySelector('[data-testid="convert-line-1"]')!.textContent)
      .toContain('收件人：收件人甲二已不屬於甲公司，沒有帶到訂單、此欄位必填');
    expect(notified).not.toHaveBeenCalled();
    expect(push).not.toHaveBeenCalled();
    w.unmount();
  });

  it('a header conversion has no table and can be submitted straight away', async () => {
    api.convertRecord.mockResolvedValue({ id: 8, moduleKey: 'opp' } as never);
    const { w } = await mountDialog(conversion({ lines: undefined }));
    expect(document.body.querySelector('table')).toBeNull();
    submitBtn().click();
    await flushPromises();
    expect(api.convertRecord).toHaveBeenCalledWith(5, 'q2o', { rowVersion: 'rv1' }, expect.any(String));
    w.unmount();
  });
  describe('required target fields the copy cannot fill', () => {
    const schema = {
      key: 'quote', blocks: [{ columns: 1, fields: [
        { id: 7, key: 'f_7', type: 'text', label: { 'zh-TW': '客戶備註' }, config: {}, options: [] },
        { id: 8, key: 'f_8', type: 'text', label: { 'zh-TW': '其他欄位' }, config: {}, options: [] },
      ] }],
    };
    const fieldInput = () => document.body.querySelector('[data-testid="convert-input-f_7"] input') as HTMLInputElement;
    const typeField = async (v: string) => { fieldInput().value = v; fieldInput().dispatchEvent(new Event('input')); await flushPromises(); };

    it('shows only the fields the server asked for, and asks nothing when there are none', async () => {
      api.getConversionInputs.mockResolvedValue(['f_7']);
      api.getModuleSchema.mockResolvedValue(schema as never);
      const { w } = await mountDialog(conversion({ lines: undefined }));
      expect(fieldInput()).not.toBeNull();
      expect(document.body.querySelector('[data-testid="convert-input-f_8"]')).toBeNull();
      expect(api.getConversionInputs).toHaveBeenCalledWith(5, 'q2o');
      w.unmount();
      document.body.innerHTML = '';
      api.getConversionInputs.mockResolvedValue([]);
      const empty = await mountDialog(conversion({ lines: undefined }));
      expect(document.body.querySelector('[data-testid="convert-inputs"]')).toBeNull();
      expect(submitBtn().disabled).toBe(false);
      empty.w.unmount();
    });

    it('keeps convert disabled until filled, then sends the value with the request', async () => {
      api.getConversionInputs.mockResolvedValue(['f_7']);
      api.getModuleSchema.mockResolvedValue(schema as never);
      api.convertRecord.mockResolvedValue({ id: 99, moduleKey: 'quote' } as never);
      const { w } = await mountDialog(conversion({ lines: undefined }));
      expect(submitBtn().disabled).toBe(true);
      await typeField('急件');
      expect(submitBtn().disabled).toBe(false);
      submitBtn().click();
      await flushPromises();
      expect(api.convertRecord).toHaveBeenCalledWith(5, 'q2o', { rowVersion: 'rv1', values: { f_7: '急件' } }, expect.any(String));
      w.unmount();
    });

    it('adds a field the rules made required only after the first attempt, shows its error and sends it on the retry', async () => {
      api.getConversionInputs.mockResolvedValue([]); // 一開始沒有要補的欄位
      api.getModuleSchema.mockResolvedValue(schema as never);
      api.convertRecord.mockRejectedValueOnce({ status: 400, errors: { f_8: ['此欄位必填'], 'lines[0].quantity': ['x'] } });
      api.convertRecord.mockResolvedValue({ id: 99, moduleKey: 'quote' } as never);
      const { w } = await mountDialog(conversion({ lines: undefined }));
      expect(document.body.querySelector('[data-testid="convert-input-f_8"]')).toBeNull();

      submitBtn().click();
      await flushPromises();

      const field = document.body.querySelector('[data-testid="convert-input-f_8"]');
      expect(field).not.toBeNull();
      expect(field!.textContent).toContain('此欄位必填');
      const box = field!.querySelector('input') as HTMLInputElement;
      box.value = '補上';
      box.dispatchEvent(new Event('input'));
      await flushPromises();
      expect(submitBtn().disabled).toBe(false);
      submitBtn().click();
      await flushPromises();
      expect(api.convertRecord).toHaveBeenLastCalledWith(5, 'q2o', { rowVersion: 'rv1', values: { f_8: '補上' } }, expect.any(String));
      w.unmount();
    });

    it('a field added by a 400 is shown and sent when filled, but an empty one does not block convert (it may be optional)', async () => {
      api.getConversionInputs.mockResolvedValue([]);
      api.getModuleSchema.mockResolvedValue(schema as never);
      api.convertRecord.mockRejectedValueOnce({ status: 400, errors: { f_8: ['請確認這個欄位'] } });
      api.convertRecord.mockResolvedValue({ id: 99, moduleKey: 'quote' } as never);
      const { w } = await mountDialog(conversion({ lines: undefined }));
      submitBtn().click();
      await flushPromises();

      const field = document.body.querySelector('[data-testid="convert-input-f_8"]')!;
      expect(field.textContent).toContain('請確認這個欄位');
      expect(submitBtn().disabled).toBe(false); // 選填欄位留空不擋按鈕
      const box = field.querySelector('input') as HTMLInputElement;
      box.value = '改好了';
      box.dispatchEvent(new Event('input'));
      await flushPromises();
      submitBtn().click();
      await flushPromises();
      expect(api.convertRecord).toHaveBeenLastCalledWith(5, 'q2o', { rowVersion: 'rv1', values: { f_8: '改好了' } }, expect.any(String));
      w.unmount();
    });

    it('a quantity-only 400 does not fetch the schema, so a user who cannot read the target is never locked out', async () => {
      api.getConversionInputs.mockResolvedValue([]);
      api.getModuleSchema.mockRejectedValue({ status: 403 });
      api.convertRecord.mockRejectedValue({ status: 400, errors: { 'lines[0].quantity': ['超過剩餘量'] } });
      const { w } = await mountDialog(conversion());
      submitBtn().click();
      await flushPromises();

      expect(api.getModuleSchema).not.toHaveBeenCalled();
      expect(document.body.querySelector('[data-testid="convert-inputs-failed"]')).toBeNull();
      await type(1, '3');
      expect(submitBtn().disabled).toBe(false);
      w.unmount();
    });

    it('a field error whose schema cannot be read goes to the notification and leaves convert enabled', async () => {
      api.getConversionInputs.mockResolvedValue([]);
      api.getModuleSchema.mockRejectedValue({ status: 403 });
      api.convertRecord.mockRejectedValue({ status: 400, errors: { f_9: ['這個欄位有問題'] } });
      const { w } = await mountDialog(conversion({ lines: undefined }));
      submitBtn().click();
      await flushPromises();

      expect(notified).toHaveBeenCalledWith(expect.objectContaining({ type: 'negative', message: '這個欄位有問題' }));
      expect(document.body.querySelector('[data-testid="convert-inputs-failed"]')).toBeNull();
      expect(submitBtn().disabled).toBe(false);
      w.unmount();
    });

    it('shows every message of a field, so the reason it was left blank is not lost behind "required"', async () => {
      api.getConversionInputs.mockResolvedValue(['f_7']);
      api.getModuleSchema.mockResolvedValue(schema as never);
      api.convertRecord.mockRejectedValue({ status: 400, errors: { f_7: ['聯絡人王雅婷已不屬於晨曦機械，沒有帶到訂單', '此欄位必填'] } });
      const { w } = await mountDialog(conversion({ lines: undefined }));
      await typeField('x');
      submitBtn().click();
      await flushPromises();
      expect(document.body.textContent).toContain('聯絡人王雅婷已不屬於晨曦機械，沒有帶到訂單、此欄位必填');
      w.unmount();
    });

    it('says so, stops loading and keeps convert disabled when the target schema cannot be read', async () => {
      api.getConversionInputs.mockResolvedValue(['f_7']);
      api.getModuleSchema.mockRejectedValue({ status: 403 }); // 有新增權限、沒有讀取權限
      const { w } = await mountDialog(conversion({ lines: undefined }));
      expect(document.body.querySelector('[data-testid="convert-inputs-loading"]')).toBeNull();
      expect(document.body.querySelector('[data-testid="convert-inputs-failed"]')!.textContent).toContain(zhTW.docflow.convert.inputsFailed);
      expect(submitBtn().disabled).toBe(true);
      w.unmount();
    });

    it('puts a server error for the field on the field itself', async () => {
      api.getConversionInputs.mockResolvedValue(['f_7']);
      api.getModuleSchema.mockResolvedValue(schema as never);
      api.convertRecord.mockRejectedValue({ status: 400, errors: { f_7: ['不合法的值'] } });
      const { w } = await mountDialog(conversion({ lines: undefined }));
      await typeField('x');
      submitBtn().click();
      await flushPromises();
      expect(document.body.textContent).toContain('不合法的值');
      w.unmount();
    });
  });
});

// rf1（上層過濾）：轉換對話框只畫要補的欄位，上層值可能是複製來的、前端不知道。
describe('ConvertDialog parent filter', () => {
  const PICK = '/modules/person/records/light?sourceModule=quote&sourceField=';
  const refField = (id: number, label: string, parentId?: number) => ({
    id, key: `f_${id}`, type: 'reference', label: { 'zh-TW': label }, options: [], config: {},
    reference: {
      kind: 'module', key: 'person', name: {}, lightUrl: '/modules/person/records/light',
      ...(parentId && { pickUrl: `${PICK}f_${id}`, parent: { field: `f_${parentId}`, label: { 'zh-TW': '客戶' } } }),
    },
  });
  const schema = { key: 'quote', blocks: [{ columns: 1, fields: [refField(7, '客戶'), refField(8, '聯絡人', 7)] }] };
  beforeEach(() => {
    vi.clearAllMocks();
    api.getModuleSchema.mockResolvedValue(schema as never);
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => { document.body.innerHTML = ''; });

  it('lists every record when the parent is not one of the inputs, instead of asking for it', async () => {
    api.getConversionInputs.mockResolvedValue(['f_8']);
    const { w } = await mountDialog(conversion({ lines: undefined }));
    const contact = w.findAllComponents(PopupSelect)[0]!;
    expect(contact.props('blocked')).toBeFalsy();
    expect(contact.props('lightUrl')).toBe('/modules/person/records/light');
    w.unmount();
  });

  it('follows the parent input: blocked while blank, filtered once chosen, cleared with a notice when it changes', async () => {
    api.getConversionInputs.mockResolvedValue(['f_7', 'f_8']);
    const { w } = await mountDialog(conversion({ lines: undefined }));
    const [customer, contact] = w.findAllComponents(PopupSelect);
    const pick = async (c: typeof customer, v: number) => { c!.vm.$emit('update:modelValue', v); await flushPromises(); };
    expect(contact!.props('blocked')).toBe('請先選客戶');
    await pick(customer, 5);
    expect(contact!.props('lightUrl')).toBe(`${PICK}f_8&parentValue=5`);
    await pick(contact, 51);
    expect(notified).not.toHaveBeenCalled();
    await pick(customer, 6);
    expect(contact!.props('modelValue')).toBeNull();
    expect(notified).toHaveBeenCalledWith(expect.objectContaining({ message: expect.stringContaining('聯絡人') }));
    w.unmount();
  });

  it('sends null for an optional child cleared by hand or by a parent change, and nothing for an untouched one', async () => {
    api.getConversionInputs.mockResolvedValue([]);
    api.convertRecord.mockRejectedValueOnce({ status: 400, errors: { f_7: ['x'], f_8: ['聯絡人必須屬於本單的客戶'] } });
    api.convertRecord.mockRejectedValueOnce({ status: 400, errors: { f_8: ['x'] } });
    api.convertRecord.mockRejectedValueOnce({ status: 400, errors: { f_8: ['x'] } });
    api.convertRecord.mockResolvedValue({ id: 99, moduleKey: 'quote' } as never);
    const { w } = await mountDialog(conversion({ lines: undefined }));
    const submit = async () => { submitBtn().click(); await flushPromises(); };
    const sentValues = () => (api.convertRecord.mock.calls.at(-1)![2] as { values?: Record<string, unknown> }).values;
    await submit();
    const [customer, contact] = w.findAllComponents(PopupSelect);
    const pick = async (c: typeof customer, v: number | null) => { c!.vm.$emit('update:modelValue', v); await flushPromises(); };
    await submit();
    expect(sentValues()).toBeUndefined(); // 還沒動過：不送
    await pick(customer, 5);
    await pick(contact, 51);
    await pick(customer, 6);
    await submit();
    expect(sentValues()).toEqual({ f_7: 6, f_8: null });
    await pick(contact, 61);
    await pick(contact, null);
    await submit();
    expect(sentValues()).toEqual({ f_7: 6, f_8: null });
    w.unmount();
  });
});

describe('ConvertDialog 送出後立刻離開 (#612)', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    api.getConversionInputs.mockResolvedValue([]);
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => { document.body.innerHTML = ''; });

  type Pending = { resolve: (r: unknown) => void; reject: (e: unknown) => void };
  const OK = { id: 99, moduleKey: 'order', title: 'SO-1', notices: ['交期沒有帶入'] };
  async function leaveWhileConverting(unmount = true) {
    let done!: Pending;
    api.convertRecord.mockImplementation(() => new Promise((resolve, reject) => { done = { resolve, reject }; }) as never);
    const mounted = await mountDialog(conversion());
    submitBtn().click();
    await flushPromises();
    await mounted.router.push('/elsewhere');
    if (unmount) mounted.w.unmount();
    else await mounted.w.setProps({ recordId: 6 });
    mounted.push.mockClear();
    return { ...mounted, done };
  }
  const only = () => {
    expect(notified).toHaveBeenCalledTimes(1);
    return notified.mock.calls[0]![0] as { type: string; message: string; caption?: string; timeout: number };
  };

  // 單據換到另一張時明細頁沿用同一個元件，不一定卸載
  it.each([true, false])('成功（元件卸載 %s）：停在目前頁面，通知說是哪一張單據、建出什麼、哪些沒帶入', async (unmount) => {
    const { done, push, router, w } = await leaveWhileConverting(unmount);
    done.resolve(OK);
    await flushPromises();
    expect(push).not.toHaveBeenCalled();
    // 卸載整個 app 時 vue-router 會把目前路由歸零，只有沿用元件那條看得到路由
    if (!unmount) expect(router.currentRoute.value.path).toBe('/elsewhere');
    const note = only();
    expect(note).toMatchObject({ type: 'warning', timeout: 0 });
    expect(note.message).toBe('「#5」轉成訂單已完成');
    expect(note.caption).toBe('SO-1\n交期沒有帶入');
    // 沿用的元件已經指到另一張單據：框要收掉
    if (!unmount) expect(w.emitted('update:modelValue')).toEqual([[false]]);
    if (!unmount) w.unmount();
  });

  it.each([
    ['逐列 400', { status: 400, errors: { 'lines[0].quantity': ['超過剩餘數量'] } }, '品項1：超過剩餘數量'],
    ['資料過期 409', { status: 409, code: 'stale' }, zhTW.docflow.convert.stale],
    ['系統錯誤 500', Object.assign(new Error('系統忙線'), { status: 500 }), '系統忙線'],
  ])('失敗 %s：通知說是哪一張單據沒轉成與原因', async (_, error, reason) => {
    const { done, push } = await leaveWhileConverting();
    done.reject(error);
    await flushPromises();
    expect(push).not.toHaveBeenCalled();
    const note = only();
    expect(note).toMatchObject({ type: 'negative', timeout: 0 });
    expect(note.message).toBe('「#5」轉成訂單沒有成功');
    expect(note.caption).toContain(reason);
  });

  // 錯誤要等目標模組的 schema 才知道是哪一欄；等的時候才離開也不能無聲消失
  describe('必修 8：400 等 schema 的時候', () => {
    const ERR = { status: 400, errors: { 'details.order-line[0].f_22': ['不可為空'], f_7: ['必填'] } };
    async function waitingForSchema() {
      let done!: Pending;
      let schema!: (s: unknown) => void;
      api.convertRecord.mockImplementation(() => new Promise((resolve, reject) => { done = { resolve, reject }; }) as never);
      api.getModuleSchema.mockImplementation(() => new Promise((r) => { schema = r; }) as never);
      const mounted = await mountDialog(conversion());
      submitBtn().click();
      await flushPromises();
      return { ...mounted, fail: async () => { done.reject(ERR); await flushPromises(); }, answer: async () => {
        schema({ blocks: [], details: [{ moduleKey: 'order-line', fields: [{ key: 'f_22', label: { 'zh-TW': '單價' } }] }] });
        await flushPromises();
      } };
    }

    it('離開：用通知說哪一列、哪一欄與原因', async () => {
      const { fail, answer, router, w } = await waitingForSchema();
      await fail();
      expect(notified).not.toHaveBeenCalled();
      await router.push('/elsewhere');
      await w.setProps({ recordId: 6, conversion: conversion({ targetModuleKey: 'other', targetName: { 'zh-TW': '別的' }, lines: [] }) });
      await answer();
      const note = only();
      expect(note).toMatchObject({ type: 'negative', timeout: 0, message: '「#5」轉成訂單沒有成功' });
      expect(note.caption).toContain('品項1');
      expect(note.caption).toContain('單價');
      expect(note.caption).toContain('不可為空');
      expect(note.caption).toContain('必填');
      expect(api.getModuleSchema.mock.calls.map((c) => c[0])).toEqual(['order']);
      w.unmount();
    });

    it('登入結束：不顯示；400 回來前就結束的連 schema 也不問', async () => {
      const first = await waitingForSchema();
      await first.fail();
      useIdentityStore().clear();
      await first.answer();
      first.w.unmount();
      api.getModuleSchema.mockClear();
      const second = await waitingForSchema();
      useIdentityStore().clear();
      await second.fail();
      expect(api.getModuleSchema).not.toHaveBeenCalled();
      expect(notified).not.toHaveBeenCalled();
      second.w.unmount();
    });
  });

  it.each([
    ['登出或 401 後成功', (d: Pending) => d.resolve(OK), false],
    ['登出或 401 後失敗', (d: Pending) => d.reject(Object.assign(new Error('x'), { status: 401 })), false],
    ['換帳號後成功', (d: Pending) => d.resolve(OK), true],
    ['換帳號後失敗', (d: Pending) => d.reject(Object.assign(new Error('x'), { status: 500 })), true],
  ] as const)('%s：不顯示', async (_, settle, again) => {
    const { done } = await leaveWhileConverting();
    useIdentityStore().clear();
    if (again) useIdentityStore().setSession('bob');
    settle(done);
    await flushPromises();
    expect(notified).not.toHaveBeenCalled();
  });
});
