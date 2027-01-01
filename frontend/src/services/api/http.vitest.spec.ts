import { createPinia, setActivePinia } from 'pinia';
import { AxiosHeaders } from 'axios';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from 'src/boot/i18n';
import { recentFailedRequestId } from 'src/services/ops/last-failure';
import { http, setAuthHandlers, setWarningConfirm, isNetworkFailure, throwIfBlobError, toApiError } from './http';

describe('http', () => {
  beforeEach(() => setActivePinia(createPinia()));

  it('does not send X-User and normalizes errors', async () => {
    let seen: unknown = 'unset';
    http.defaults.adapter = async (config) => {
      seen = config.headers.get('X-User');
      return Promise.reject({
        config,
        response: { status: 400, data: { traceId: 't', errors: { name: ['bad'] } } },
      });
    };
    await expect(http.get('/x')).rejects.toEqual({ status: 400, errors: { name: ['bad'] } });
    expect(seen).toBeFalsy();
  });

  describe('auth handlers', () => {
    const onUnauthorized = vi.fn();
    const onPasswordChangeRequired = vi.fn();
    const onTwoFactorEnrollmentRequired = vi.fn();
    const fail = (status: number, data: unknown) => {
      http.defaults.adapter = async (config) => Promise.reject({ config, response: { status, data } });
    };
    beforeEach(() => {
      vi.clearAllMocks();
      setAuthHandlers({ onUnauthorized, onPasswordChangeRequired, onTwoFactorEnrollmentRequired });
    });

    it('403 twoFactorEnrollmentRequired（帳號安全設計 §8.7）只叫強制綁定的 handler', async () => {
      fail(403, { message: '請先啟用雙因素驗證', code: 'twoFactorEnrollmentRequired' });
      await expect(http.get('/menu')).rejects.toEqual({ status: 403, message: '請先啟用雙因素驗證', code: 'twoFactorEnrollmentRequired' });
      expect(onTwoFactorEnrollmentRequired).toHaveBeenCalledTimes(1);
      expect(onPasswordChangeRequired).not.toHaveBeenCalled();
    });

    it('calls onUnauthorized on a 401 from a normal request', async () => {
      fail(401, { message: '請先登入' });
      await expect(http.get('/modules')).rejects.toEqual({ status: 401, message: '請先登入' });
      expect(onUnauthorized).toHaveBeenCalledTimes(1);
    });

    it('does not call onUnauthorized for a 401 from /auth/ endpoints (wrong password)', async () => {
      fail(401, { message: '帳號或密碼錯誤，或帳號暫時無法登入' });
      await expect(http.post('/auth/login', {})).rejects.toMatchObject({ status: 401 });
      expect(onUnauthorized).not.toHaveBeenCalled();
    });

    it('calls onUnauthorized for a 401 from other /auth/ endpoints (logout, change-password, options)', async () => {
      fail(401, { message: '請先登入' });
      for (const url of ['/auth/logout', '/auth/change-password', '/auth/options']) {
        onUnauthorized.mockClear();
        await expect(http.post(url, {})).rejects.toMatchObject({ status: 401 });
        expect(onUnauthorized, url).toHaveBeenCalledTimes(1);
      }
    });

    it('does not call onUnauthorized for a failed demo login either', async () => {
      fail(401, { message: '帳號或密碼錯誤，或帳號暫時無法登入' });
      await expect(http.post('/auth/demo-login', {})).rejects.toMatchObject({ status: 401 });
      expect(onUnauthorized).not.toHaveBeenCalled();
    });

    it('calls onPasswordChangeRequired on 403 passwordChangeRequired and exposes code', async () => {
      fail(403, { message: '請先變更密碼', code: 'passwordChangeRequired' });
      await expect(http.get('/menu')).rejects.toEqual({ status: 403, message: '請先變更密碼', code: 'passwordChangeRequired' });
      expect(onPasswordChangeRequired).toHaveBeenCalledTimes(1);
    });

    it('ignores other 403s', async () => {
      fail(403, { message: '沒有權限' });
      await expect(http.get('/menu')).rejects.toMatchObject({ status: 403 });
      expect(onPasswordChangeRequired).not.toHaveBeenCalled();
      expect(onUnauthorized).not.toHaveBeenCalled();
    });
  });

  it('maps 409/404 message and network errors', () => {
    expect(toApiError({ response: { status: 409, data: { message: 'conflict' } } }))
      .toEqual({ status: 409, message: 'conflict' });
    expect(toApiError({ response: { status: 404, data: {} } })).toEqual({ status: 404, message: undefined });
    expect(toApiError({ code: 'ERR_NETWORK', message: 'Network Error' })).toEqual({ status: 0, code: 'network', message: '網路連線失敗，請檢查網路後再試' });
  });

  it('keeps the attached preview on a blocked upgrade apply (409 upgradeBlocked) and only the code on a stale one', () => {
    const preview = { message: 'blocked', code: 'upgradeBlocked', canApply: false, blockers: [{ code: 'requiresUpdate' }], items: [] };
    expect(toApiError({ response: { status: 409, data: preview } }))
      .toEqual({ status: 409, message: 'blocked', code: 'upgradeBlocked', upgradePreview: preview });
    expect(toApiError({ response: { status: 409, data: { message: 'stale', code: 'upgradeStale' } } }))
      .toEqual({ status: 409, message: 'stale', code: 'upgradeStale' });
  });

  it('uses ProblemDetails title as the message for 500 and error-less 400', () => {
    expect(toApiError({ response: { status: 500, data: { title: 'An error occurred', status: 500 } } }))
      .toEqual({ status: 500, message: 'An error occurred' });
    expect(toApiError({ response: { status: 400, data: { title: 'Bad body' } } }))
      .toEqual({ status: 400, errors: undefined, message: 'Bad body' });
  });

  it('keeps the code of a 400 (reset page tells an invalid link apart by resetLinkInvalid, au1b walkthrough G1)', () => {
    expect(toApiError({ response: { status: 400, data: { code: 'resetLinkInvalid', errors: { token: ['連結已失效或已使用過，請重新申請'] } } } }))
      .toEqual({ status: 400, code: 'resetLinkInvalid', errors: { token: ['連結已失效或已使用過，請重新申請'] }, message: undefined });
  });
});

describe('X-Locale 標頭', () => {
  afterEach(() => { i18n.global.locale.value = 'zh-TW'; });

  it('每個請求都帶目前介面語系（登入前也一樣）', async () => {
    const seen: unknown[] = [];
    http.defaults.adapter = async (config) => {
      seen.push(config.headers.get('X-Locale'));
      return { config, data: {}, status: 200, statusText: 'OK', headers: {} };
    };
    await http.post('/auth/login', {});
    i18n.global.locale.value = 'th';
    await http.get('/modules');
    expect(seen).toEqual(['zh-TW', 'th']);
  });
});

describe('toApiError code 與 params', () => {
  it('帶出 409 的 code 與 params', () => {
    expect(toApiError({ response: { status: 409, data: { message: 'm', code: 'ledgerFreezeConfirm', params: { count: 3 } } } }))
      .toEqual({ status: 409, message: 'm', code: 'ledgerFreezeConfirm', params: { count: 3 } });
  });
});

describe('toApiError 網路失敗', () => {
  afterEach(() => { i18n.global.locale.value = 'zh-TW'; });

  it('status 0 不顯示 axios 英文訊息，改用語系檔', () => {
    const e = { code: 'ERR_NETWORK', message: 'Network Error' };
    expect(toApiError(e)).toEqual({ status: 0, code: 'network', message: '網路連線失敗，請檢查網路後再試' });
    i18n.global.locale.value = 'en-US';
    expect(toApiError(e)).toEqual({ status: 0, code: 'network', message: 'Network error. Check your connection and try again.' });
  });

  it('逾時另有 code timeout，訊息同網路失敗、也算網路失敗', () => {
    for (const code of ['ECONNABORTED', 'ETIMEDOUT']) {
      const e = toApiError({ code, message: 'timeout of 1ms exceeded' });
      expect(e).toEqual({ status: 0, code: 'timeout', message: '網路連線失敗，請檢查網路後再試' });
      expect(isNetworkFailure(e)).toBe(true);
    }
    // 沒說是逾時的 ECONNABORTED 仍是一般網路失敗
    expect(toApiError({ code: 'ECONNABORTED', message: 'socket hang up' })).toMatchObject({ status: 0, code: 'network' });
    expect(isNetworkFailure(toApiError({ code: 'ERR_NETWORK', message: 'Network Error' }))).toBe(true);
    expect(isNetworkFailure({ status: 500 })).toBe(false);
  });

  it('瀏覽器自己中止的請求（換頁、卸載，ECONNABORTED 加 "Request aborted"）不顯示網路錯誤', () => {
    expect(toApiError({ code: 'ECONNABORTED', message: 'Request aborted' })).toEqual({ status: 0, message: 'Request aborted' });
  });

  it('取消請求與非 axios 例外不顯示網路錯誤，保留原訊息', () => {
    expect(toApiError({ code: 'ERR_CANCELED', message: 'canceled' })).toEqual({ status: 0, message: 'canceled' });
    expect(toApiError(new TypeError('x is not a function'))).toEqual({ status: 0, message: 'x is not a function' });
  });
});

describe('錯誤代碼（request id 前 8 碼）', () => {
  const RID = '0123456789abcdef0123456789abcdef';
  afterEach(() => { i18n.global.locale.value = 'zh-TW'; });

  it('toApiError_500_appendsErrorCodeWithFirst8Chars', () => {
    const e = toApiError({ response: { status: 500, headers: { 'x-request-id': RID }, data: { message: '系統發生錯誤，請稍後再試' } } });
    expect(e).toEqual({ status: 500, message: '系統發生錯誤，請稍後再試（錯誤代碼：01234567）', requestId: RID });
  });

  it('toApiError_503_appendsErrorCode（標頭用 AxiosHeaders 的 get，四語）', () => {
    i18n.global.locale.value = 'en-US';
    const headers = { get: (n: string) => (n === 'x-request-id' ? RID : undefined) };
    expect(toApiError({ response: { status: 503, headers, data: { message: 'Busy' } } }).message).toBe('Busy (Error code: 01234567)');
  });

  it('沒有標頭時取主體的 traceId', () => {
    expect(toApiError({ response: { status: 500, data: { message: 'm', traceId: RID } } })).toMatchObject({ message: 'm（錯誤代碼：01234567）', requestId: RID });
  });

  it('toApiError_409_noErrorCode（4xx 不加，只帶 requestId）', () => {
    expect(toApiError({ response: { status: 409, headers: { 'x-request-id': RID }, data: { message: 'conflict' } } }))
      .toEqual({ status: 409, message: 'conflict', requestId: RID });
  });

  it('toApiError_network_noErrorCode（沒有回應就沒有代碼）', () => {
    expect(toApiError({ code: 'ERR_NETWORK', message: 'Network Error' }).message).toBe('網路連線失敗，請檢查網路後再試');
  });

  it('toApiError_502WithoutMessage_fallsBackToServerError', () => {
    const e = toApiError({ response: { status: 502, headers: { 'x-request-id': RID }, data: '<html>Bad Gateway</html>' } });
    expect(e.message).toBe('系統發生錯誤，請稍後再試（錯誤代碼：01234567）');
  });

  it('interceptor_recordsFailedRequestId', async () => {
    http.defaults.adapter = async (config) => Promise.reject({ config, response: { status: 404, headers: { 'x-request-id': RID }, data: {} } });
    await expect(http.get('/x')).rejects.toMatchObject({ status: 404 });
    const now = Date.now();
    expect(recentFailedRequestId(now)).toBe(RID);
    expect(recentFailedRequestId(now + 30_001)).toBeUndefined();
  });
});

describe('警告確認（s2g4 C-07）', () => {
  afterEach(() => setWarningConfirm(undefined));

  /** 依序回應：沒帶齊確認鍵就回 409 列出缺的鍵。 */
  const server = (needed: string[][]) => {
    const seen: (string | null)[] = [];
    let round = 0;
    http.defaults.adapter = async (config) => {
      const ack = config.headers.get('X-Acknowledge') as string | undefined;
      seen.push(ack ?? null);
      const have = (ack ?? '').split(',').filter(Boolean);
      const missing = needed[round]?.filter((k) => !have.includes(k)) ?? [];
      if (missing.length > 0) {
        round++;
        return Promise.reject({ config, response: { status: 409, data: { message: '會用掉其他單據已佔用的量', code: 'AllocationGuardWarning', params: { warnings: missing.join(',') } } } });
      }
      return { config, data: { ok: true }, status: 200, statusText: 'OK', headers: {} };
    };
    return seen;
  };

  it('確認後帶 X-Acknowledge 重送；下一層警告的鍵累加', async () => {
    const confirm = vi.fn(async () => true);
    setWarningConfirm(confirm);
    const seen = server([['chk'], ['chk', 'allocation:inv-reserve']]);

    const res = await http.put('/records/1', {});

    expect(res.data).toEqual({ ok: true });
    expect(seen).toEqual([null, 'chk', 'chk,allocation:inv-reserve']);
    expect(confirm).toHaveBeenCalledTimes(2);
    expect(confirm).toHaveBeenCalledWith('會用掉其他單據已佔用的量', undefined, undefined);
  });

  it('不確認就照一般 409 交回呼叫端，不重送', async () => {
    setWarningConfirm(async () => false);
    const seen = server([['chk']]);

    await expect(http.put('/records/1', {})).rejects.toMatchObject({ status: 409, code: 'AllocationGuardWarning' });
    expect(seen).toEqual([null]);
  });

  it('T-IM02c 匯入的警告把命中的列一起交給確認框', async () => {
    const confirm = vi.fn(async () => false);
    setWarningConfirm(confirm);
    const warningRows = [{ line: 3, message: '超過建議量' }, { line: 5, message: '超過建議量' }];
    http.defaults.adapter = async (config) => Promise.reject({ config, response: { status: 409, data: { message: '超過建議量，確定要照做嗎？', code: 'CheckWarning', params: { warnings: 'chk', warningRows } } } });

    const warningContext = { fileName: 'a.csv', signal: new AbortController().signal };
    await expect(http.post('/modules/m/import', {}, { warningContext })).rejects.toMatchObject({ status: 409 });
    expect(confirm).toHaveBeenCalledWith('超過建議量，確定要照做嗎？', warningRows, warningContext);
    expect((confirm.mock.calls as unknown[][])[0]![2]).toMatchObject({ signal: warningContext.signal });
  });

  it('M6 發起的畫面已經放棄：回 409 時不再問；問到一半放棄的，按了確認也不重送', async () => {
    const before = new AbortController();
    before.abort();
    const confirm = vi.fn(async () => true);
    setWarningConfirm(confirm);
    const seen = server([['chk'], ['chk']]);
    await expect(http.post('/modules/m/import', {}, { warningContext: { fileName: 'a.csv', signal: before.signal } })).rejects.toMatchObject({ status: 409 });
    expect(confirm).not.toHaveBeenCalled();

    const during = new AbortController();
    setWarningConfirm(async () => { during.abort(); return true; });
    await expect(http.post('/modules/m/import', {}, { warningContext: { fileName: 'a.csv', signal: during.signal } })).rejects.toMatchObject({ status: 409 });
    expect(seen).toEqual([null, null]);
  });

  it('沒有警告鍵的 409 不問', async () => {
    const confirm = vi.fn(async () => true);
    setWarningConfirm(confirm);
    http.defaults.adapter = async (config) => Promise.reject({ config, response: { status: 409, data: { message: '被擋', code: 'AllocationGuardBlocked' } } });

    await expect(http.put('/records/1', {})).rejects.toMatchObject({ status: 409, code: 'AllocationGuardBlocked' });
    expect(confirm).not.toHaveBeenCalled();
  });
});

describe('throwIfBlobError（#227：blob 下載的錯誤本文）', () => {
  const onUnauthorized = vi.fn();
  const onPasswordChangeRequired = vi.fn();
  const onTwoFactorEnrollmentRequired = vi.fn();
  beforeEach(() => {
    setActivePinia(createPinia());
    vi.clearAllMocks();
    setAuthHandlers({ onUnauthorized, onPasswordChangeRequired, onTwoFactorEnrollmentRequired });
  });
  const reply = (status: number, body: string) => ({ status, data: new Blob([body]) });

  it('成功回應不丟錯', async () => {
    await expect(throwIfBlobError(reply(200, 'x'))).resolves.toBeUndefined();
  });

  it('JSON 本文解析成 ApiError', async () => {
    await expect(throwIfBlobError(reply(404, JSON.stringify({ message: '找不到' })))).rejects.toEqual({ status: 404, message: '找不到' });
    expect(onUnauthorized).not.toHaveBeenCalled();
  });

  it.each(['<html>Bad Gateway</html>', ''])('非 JSON 或空本文（%j）只留狀態碼', async (body) => {
    await expect(throwIfBlobError(reply(404, body))).rejects.toEqual({ status: 404, message: undefined });
  });

  it('401 與 403 passwordChangeRequired 交給 auth handlers', async () => {
    await expect(throwIfBlobError(reply(401, ''))).rejects.toMatchObject({ status: 401 });
    expect(onUnauthorized).toHaveBeenCalledTimes(1);
    await expect(throwIfBlobError(reply(403, JSON.stringify({ code: 'passwordChangeRequired' })))).rejects.toMatchObject({ status: 403 });
    expect(onPasswordChangeRequired).toHaveBeenCalledTimes(1);
  });

  it('403 twoFactorEnrollmentRequired 只叫強制綁定的 handler', async () => {
    await expect(throwIfBlobError(reply(403, JSON.stringify({ code: 'twoFactorEnrollmentRequired' })))).rejects.toMatchObject({ status: 403, code: 'twoFactorEnrollmentRequired' });
    expect(onTwoFactorEnrollmentRequired).toHaveBeenCalledTimes(1);
    expect(onUnauthorized).not.toHaveBeenCalled();
    expect(onPasswordChangeRequired).not.toHaveBeenCalled();
  });

  it('5xx 帶回應標頭的 request id：訊息接錯誤代碼，並記為失敗請求（#270）', async () => {
    const rid = 'fedcba9876543210fedcba9876543210';
    const r = { ...reply(500, JSON.stringify({ message: '系統發生錯誤，請稍後再試' })), headers: { 'x-request-id': rid } };
    await expect(throwIfBlobError(r)).rejects.toEqual({ status: 500, message: '系統發生錯誤，請稍後再試（錯誤代碼：fedcba98）', requestId: rid });
    expect(recentFailedRequestId(Date.now())).toBe(rid);
  });

  it('4xx 帶 request id 也記失敗請求，且在 auth handler 之前記（比照 interceptor）', async () => {
    const rid = '00112233445566778899aabbccddeeff';
    let recordedBeforeHandler: string | undefined;
    onUnauthorized.mockImplementationOnce(() => { recordedBeforeHandler = recentFailedRequestId(Date.now()); });
    const r = { ...reply(401, ''), headers: new AxiosHeaders({ 'x-request-id': rid }) };
    await expect(throwIfBlobError(r)).rejects.toMatchObject({ status: 401, requestId: rid });
    expect(recordedBeforeHandler).toBe(rid);
  });

  it('一般 403 照樣丟 ApiError，不叫任何 auth handler', async () => {
    await expect(throwIfBlobError(reply(403, JSON.stringify({ message: '沒有權限' })))).rejects.toEqual({ status: 403, message: '沒有權限' });
    expect(onUnauthorized).not.toHaveBeenCalled();
    expect(onPasswordChangeRequired).not.toHaveBeenCalled();
    expect(onTwoFactorEnrollmentRequired).not.toHaveBeenCalled();
  });
});
