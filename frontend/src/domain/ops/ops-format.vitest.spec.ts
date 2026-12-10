import { afterEach, describe, expect, it } from 'vitest';
import { createI18n } from 'vue-i18n';
import enUS from 'shared/i18n/en-US/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { setBusinessOffset } from 'src/domain/dynamic/business-time';
import { auditActionLabel, auditDiff, businessDayEndUtc, businessDayStartUtc, formatHealthValue, formatTime, incidentTitle, mailTestError, prettyJson } from './ops-format';

const i18n = (locale: 'zh-TW' | 'en-US') => {
  const g = createI18n({ legacy: false, locale, messages: { 'zh-TW': zhTW, 'en-US': enUS } }).global;
  return { t: (k: string, p?: Record<string, unknown>) => g.t(k, p ?? {}), te: (k: string) => g.te(k) };
};

describe('auditActionLabel（#281）', () => {
  it('代碼是別的代碼的前綴時讀 <代碼>.self，其餘照代碼；沒翻譯回代碼', () => {
    const { t, te } = i18n('zh-TW');
    expect(auditActionLabel(t, te, 'app.upgrade')).toBe('更新積木包');
    expect(auditActionLabel(t, te, 'app.upgrade.items')).toBe('套用積木包更新項目');
    expect(auditActionLabel(t, te, 'ledger.policies')).toBe('修改流水帳政策');
    expect(auditActionLabel(t, te, 'no.such.action')).toBe('no.such.action');
  });
});

describe('incidentTitle', () => {
  const { t, te } = i18n('zh-TW');
  it('依標題代碼＋白名單參數組字，與後端 IncidentTitles 的繁中一致', () => {
    expect(incidentTitle(t, te, 'ops.title.serverError', { exceptionType: 'InvalidOperationException', route: 'records/{id}' }))
      .toBe('伺服器錯誤：InvalidOperationException（records/{id}）');
    expect(incidentTitle(t, te, 'ops.title.rulePaused', { ruleKey: 'follow', failures: 5 })).toBe('任務規則「follow」連續失敗 5 次，已自動暫停');
    expect(incidentTitle(t, te, 'ops.title.health.storage.diskFree', { status: 'critical' })).toBe('健康檢查「磁碟剩餘空間」嚴重');
    expect(incidentTitle(t, te, 'ops.title.config.event.tooDeep', { ruleKey: 'e1' })).toBe('規則「e1」設定有問題：自動動作串聯過深');
    expect(incidentTitle(t, te, 'ops.title.channelFailed', { stage: 'auth', serverCode: 535 })).toBe('告警信寄不出去（認證），伺服器回應 535');
    expect(incidentTitle(t, te, 'ops.title.adminChanged', { change: 'granted' })).toBe('系統管理員權限異動：授予');
    expect(incidentTitle(t, te, 'ops.title.privilegeChanged', { change: 'granted' })).toBe('有人取得動態模組設計或權限設定權限');
    expect(incidentTitle(t, te, 'ops.title.privilegeChanged', { change: 'revoked' })).toBe('有人的動態模組設計或權限設定權限被收回');
    expect(incidentTitle(t, te, 'ops.title.mcpWriteLoop', { tokenId: 3, recordId: 42, count: 30, minutes: 10 }))
      .toBe('AI 權杖 #3 在 10 分鐘內修改記錄 #42 達 30 次，已暫停它對這筆的寫入');
    expect(incidentTitle(t, te, 'ops.title.mcpDesignWriteLoop', { tokenId: 3, kind: 'field', targetId: '42', count: 5, minutes: 10 }))
      .toBe('AI 權杖 #3 在 10 分鐘內修改設計物件（field 42）達 5 次，已暫停它對這個物件的寫入');
    expect(incidentTitle(t, te, 'ops.title.accountMailFailed', { stage: 'auth', serverCode: 535 })).toBe('帳號信寄不出去（認證），伺服器回應 535');
    expect(incidentTitle(t, te, 'ops.title.accountMailFailed', { stage: 'compose' })).toBe('帳號信寄不出去（組信）');
    expect(incidentTitle(t, te, 'ops.title.adminEmailChanged')).toBe('系統管理員的帳號 Email 被另一位系統管理員變更');
    expect(incidentTitle(t, te, 'ops.title.adminPasswordReset')).toBe('系統管理員帳號用寄信連結重設了密碼');
    expect(incidentTitle(t, te, 'ops.title.twoFactorFailures')).toBe('有帳號的驗證碼連續錯誤，已暫停輸入');
    expect(incidentTitle(t, te, 'ops.title.keysMayBeLost')).toBe('金鑰可能遺失：已綁定的雙因素與寄信密碼可能解不開');
    expect(incidentTitle(t, te, 'ops.title.graceStartWriteFailed')).toBe('雙因素寬限起點連續寫入失敗：寬限期可能一直重新起算');
  });
  it('維運中心的三種標題（O3）：有無 status、有無安全修正都對', () => {
    expect(incidentTitle(t, te, 'ops.title.telemetryRejected', { status: 400, path: 'items[0].route' })).toBe('匿名回報被廠商維運中心拒收（HTTP 400，欄位 items[0].route）');
    expect(incidentTitle(t, te, 'ops.title.telemetryRejected', { path: 'items[0].route' })).toBe('匿名回報不合格式，沒有送出（欄位 items[0].route）');
    expect(incidentTitle(t, te, 'ops.title.centerPushRejected', { status: 400, path: '/open/0/route' })).toBe('事件推送被廠商維運中心拒收（HTTP 400，欄位 /open/0/route）');
    expect(incidentTitle(t, te, 'ops.title.centerPushRejected', { path: '/open/0/route' })).toBe('事件推送不合格式，沒有送出（欄位 /open/0/route）');
    expect(incidentTitle(t, te, 'ops.title.updateAvailable', { version: '1.4.0', security: 'false' })).toBe('有新版本 1.4.0');
    expect(incidentTitle(t, te, 'ops.title.updateAvailable', { version: '1.4.0', security: 'true' })).toBe('有新版本 1.4.0（含安全修正）');
    expect(incidentTitle(t, te, 'ops.title.telemetryNotice', { hours: 24 })).toBe('本系統會送出匿名錯誤回報（只含錯誤代碼與版本），24 小時後開始；可在 維運監控 → 維運中心 關閉');
    const en = i18n('en-US');
    expect(incidentTitle(en.t, en.te, 'ops.title.updateAvailable', { version: '1.4.0', security: 'true' })).toBe('New version 1.4.0 is available (includes security fixes)');
    expect(incidentTitle(en.t, en.te, 'ops.title.telemetryRejected', { path: 'x' })).toBe('The anonymous report did not match the format and was not sent (field x)');
  });
  it('換語系就換文字；沒登記的代碼回代碼本身', () => {
    const en = i18n('en-US');
    expect(incidentTitle(en.t, en.te, 'ops.title.rulePaused', { ruleKey: 'follow', failures: 5 }))
      .toBe('Task rule "follow" failed 5 times in a row and was paused automatically');
    expect(incidentTitle(t, te, 'ops.title.somethingNew', {})).toBe('ops.title.somethingNew');
    expect(incidentTitle(t, te, 'ops.title.health.future.check', { status: 'odd' })).toBe('健康檢查「future.check」odd');
  });
});

describe('formatHealthValue', () => {
  const { t } = i18n('zh-TW');
  it('萬分比顯示成百分比、位元組換單位、缺值顯示「—」', () => {
    expect(formatHealthValue(1542, 'basisPoints', t, 'zh-TW')).toBe('15.42%');
    expect(formatHealthValue(268435456, 'bytes', t, 'zh-TW')).toBe('256 MB');
    expect(formatHealthValue(26, 'hours', t, 'zh-TW')).toBe('26 小時');
    expect(formatHealthValue(undefined, 'count', t, 'zh-TW')).toBe('—');
  });
});

describe('auditDiff', () => {
  it('物件差異攤成欄位：舊 → 新，其餘鍵留在 rest', () => {
    const r = auditDiff({ before: { enabled: false, host: 'a' }, after: { enabled: true, host: 'a' }, passwordChanged: true });
    expect(r.diff).toEqual([{ field: 'enabled', from: 'false', to: 'true' }]);
    expect(r.rest).toEqual({ passwordChanged: true });
  });
  it('單一值（政策）一行、沒有欄位名；沒有差異時 diff 為空', () => {
    expect(auditDiff({ before: 5, after: 7 }).diff).toEqual([{ field: '', from: '5', to: '7' }]);
    expect(auditDiff({ deleted: { auditLog: 3 } })).toEqual({ diff: [], rest: { deleted: { auditLog: 3 } } });
    expect(auditDiff(undefined)).toEqual({ diff: [], rest: {} });
  });
});

describe('mailTestError', () => {
  const { t, te } = i18n('zh-TW');
  it('422 顯示失敗階段與伺服器回應碼，其他用伺服器訊息', () => {
    expect(mailTestError({ code: 'smtpTestFailed', params: { stage: 'connect' } }, t, te)).toBe('測試信寄不出去：連線');
    expect(mailTestError({ code: 'smtpTestFailed', params: { stage: 'auth', serverCode: 535 } }, t, te)).toBe('測試信寄不出去：認證，伺服器回應 535');
    expect(mailTestError({ code: 'smtpTestTooSoon', message: '請 30 秒後再試' }, t, te)).toBe('請 30 秒後再試');
  });
});

// 稽核與維運的時間照營運時區（使用者 2026-11-20 裁決），不受瀏覽器時區影響
describe('formatTime／businessDayStartUtc／businessDayEndUtc（營運時區）', () => {
  const tz = process.env.TZ;
  afterEach(() => {
    if (tz === undefined) delete process.env.TZ;
    else process.env.TZ = tz;
    setBusinessOffset('+08:00');
  });

  const check = () => {
    setBusinessOffset('+07:00');
    expect(formatTime('2026-11-20T03:00:00Z')).toBe('2026-11-20 10:00 +07:00');
    expect(businessDayStartUtc('2026-11-20')).toBe('2026-11-19T17:00:00.000Z');
    expect(businessDayEndUtc('2026-11-20')).toBe('2026-11-20T16:59:59.999Z');
  };

  it('+07:00', () => check());

  it('瀏覽器時區是 America/New_York 時結果相同', () => {
    process.env.TZ = 'America/New_York';
    check();
  });

  it('缺值與解析不了', () => {
    expect(formatTime(null)).toBe('—');
    expect(formatTime('nope')).toBe('nope');
    expect(formatTime('2026-11-20T03:00:00Z')).toBe('2026-11-20 11:00 +08:00');
  });
});

describe('prettyJson', () => {
  it('合法 JSON 縮排；解析失敗原樣回傳', () => {
    expect(prettyJson('{"a":1}')).toBe('{\n  "a": 1\n}');
    expect(prettyJson('not json')).toBe('not json');
  });
});
