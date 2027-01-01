import { mount } from '@vue/test-utils';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent } from 'vue';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { endSessionNotices } from 'src/stores/session-notices';
import { useNotifyError } from './useNotifyError';

const notify = vi.fn();
vi.mock('quasar', () => ({ useQuasar: () => ({ notify }) }));

function setup() {
  let notifyError!: ReturnType<typeof useNotifyError>;
  const Host = defineComponent({ setup() { notifyError = useNotifyError(); return () => null; } });
  mount(Host, { global: { plugins: [createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })] } });
  return notifyError;
}
const shown = (message: string) => expect(notify.mock.calls).toEqual([[{ type: 'negative', message }]]);

describe('useNotifyError', () => {
  beforeEach(() => notify.mockClear());

  it('有逐欄錯誤時列出全部欄位訊息，不顯示外層 message', () => {
    setup()({ status: 400, message: '驗證失敗', errors: { a: ['甲錯'], b: ['乙錯'] } }, '備用');
    expect(notify).toHaveBeenCalledOnce();
    const { type, message } = notify.mock.calls[0]![0] as { type: string; message: string };
    expect(type).toBe('negative');
    expect(message).toContain('甲錯');
    expect(message).toContain('乙錯');
    expect(message).not.toContain('驗證失敗');
  });

  it('只有 message（含空的 errors）時顯示 message', () => {
    setup()({ status: 409, message: '已被引用', errors: {} }, '備用');
    shown('已被引用');
  });

  it.each([undefined, null, 'boom', 42])('非 Error 值 %s：顯示 fallback', (e) => {
    setup()(e, '備用');
    shown('備用');
  });

  it('登入結束後才回來的錯誤不顯示給下一個帳號（第三輪必修 6）', () => {
    const notifyError = setup();
    endSessionNotices();
    notifyError({ status: 409, message: '上一個帳號看得到的' });
    expect(notify).not.toHaveBeenCalled();
  });

  it('沒有訊息可顯示時用 fallback；沒給 fallback 就用通用系統錯誤', () => {
    const notifyError = setup();
    notifyError({ status: 500, message: '' }, '儲存失敗');
    shown('儲存失敗');
    notify.mockClear();
    notifyError({ status: 500 });
    shown(zhTW.common.serverError);
  });
});
