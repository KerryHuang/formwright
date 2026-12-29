import { createPinia, setActivePinia } from 'pinia';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { dynamicApi } from './dynamic-api';
import { http, setAuthHandlers } from './http';

describe('dynamicApi.getPagedRecords', () => {
  beforeEach(() => setActivePinia(createPinia()));

  it('serializes repeated sortBy/sortOrder with f_ keys', async () => {
    let url = '';
    http.defaults.adapter = async (config) => {
      url = http.getUri(config);
      return { data: {}, status: 200, statusText: 'OK', headers: {}, config };
    };
    await dynamicApi.getPagedRecords('crm', {
      currentPage: 2,
      pagesSize: 20,
      filter: '{"field":3,"op":"eq","value":"a"}',
      sort: [{ field: 3, order: 'asc' }, { field: 5, order: 'desc' }],
      q: 'abc',
    });
    const params = new URL(url, 'http://x').searchParams;
    expect(url).toContain('/modules/crm/records/paged?');
    expect(params.get('currentPage')).toBe('2');
    expect(params.get('pagesSize')).toBe('20');
    expect(params.get('filter')).toBe('{"field":3,"op":"eq","value":"a"}');
    expect(params.getAll('sortBy')).toEqual(['f_3', 'f_5']);
    expect(params.getAll('sortOrder')).toEqual(['asc', 'desc']);
    expect(params.get('q')).toBe('abc');
    expect(url).not.toContain('[');
    expect(url).not.toContain('%5B');
  });

  it('sends the approval system filter and exports with it', async () => {
    const urls: string[] = [];
    http.defaults.adapter = async (config) => {
      urls.push(http.getUri(config));
      return { data: new Blob(['x']), status: 200, statusText: 'OK', headers: {}, config };
    };
    await dynamicApi.getPagedRecords('crm', { currentPage: 1, pagesSize: 10, approval: 'pending' });
    expect(new URL(urls[0]!, 'http://x').searchParams.get('approval')).toBe('pending');
    await dynamicApi.exportRecords('crm', 'csv', { approval: 'none' }, 'zh-TW');
    expect(urls[1]).toContain('/modules/crm/export?');
    expect(new URL(urls[1]!, 'http://x').searchParams.get('approval')).toBe('none');
  });

  it('omits optional params when absent', async () => {
    let url = '';
    http.defaults.adapter = async (config) => {
      url = http.getUri(config);
      return { data: {}, status: 200, statusText: 'OK', headers: {}, config };
    };
    await dynamicApi.getPagedRecords('crm', { currentPage: 1, pagesSize: 10 });
    expect(url).toBe('/api/v3/dynamic/modules/crm/records/paged?currentPage=1&pagesSize=10');
  });
});

describe('dynamicApi details and rollup', () => {
  const capture = () => {
    const seen: { method?: string; url?: string; body?: unknown } = {};
    http.defaults.adapter = async (config) => {
      seen.method = config.method;
      seen.url = http.getUri(config);
      seen.body = config.data ? JSON.parse(config.data as string) : undefined;
      return { data: {}, status: 200, statusText: 'OK', headers: {}, config };
    };
    return seen;
  };
  const details = { items: [{ values: { qty: 2 } }, { id: 9, rowVersion: 'rv', _delete: true as const }] };

  it('createRecord sends details', async () => {
    const seen = capture();
    await dynamicApi.createRecord('order', { name: 'A' }, undefined, details);
    expect(seen.method).toBe('post');
    expect(seen.body).toEqual({ values: { name: 'A' }, details });
  });

  it('updateRecord sends details', async () => {
    const seen = capture();
    await dynamicApi.updateRecord(5, { name: 'A' }, 'rv1', details);
    expect(seen.method).toBe('put');
    expect(seen.body).toEqual({ values: { name: 'A' }, rowVersion: 'rv1', details });
  });

  it('record bodies omit details when absent', async () => {
    const seen = capture();
    await dynamicApi.updateRecord(5, {}, 'rv1');
    expect(seen.body).toEqual({ values: {}, rowVersion: 'rv1' });
  });

  it('rollupSources calls the module endpoint', async () => {
    const seen = capture();
    await dynamicApi.rollupSources('order');
    expect(seen.method).toBe('get');
    expect(seen.url).toBe('/api/v3/dynamic/modules/order/rollup-sources');
  });
});

describe('dynamicApi export and import', () => {
  beforeEach(() => setActivePinia(createPinia()));
  const reply = (status: number, data: unknown, headers: Record<string, string> = {}) => {
    const seen: { url: string; method?: string; data?: unknown } = { url: '' };
    http.defaults.adapter = async (config) => {
      Object.assign(seen, { url: http.getUri(config), method: config.method, data: config.data });
      return { data, status, statusText: '', headers, config };
    };
    return seen;
  };

  it('exportRecords sends the query and takes the file name from filename*', async () => {
    const seen = reply(200, new Blob(['x']), { 'content-disposition': "attachment; filename=crm.csv; filename*=UTF-8''%E5%AE%A2%E6%88%B6.csv" });
    const r = await dynamicApi.exportRecords('crm', 'csv', { filter: '{"a":1}', sort: [{ field: 3, order: 'desc' }], q: 'k' }, 'th');
    const p = new URL(seen.url, 'http://x').searchParams;
    expect(seen.url).toContain('/modules/crm/export?');
    expect([p.get('format'), p.get('filter'), p.get('sortBy'), p.get('sortOrder'), p.get('q'), p.get('locale')]).toEqual(['csv', '{"a":1}', 'f_3', 'desc', 'k', 'th']);
    expect(r.fileName).toBe('客戶.csv');
    expect(r.blob).toBeInstanceOf(Blob);
  });

  it('exportRecords falls back to the plain filename, then to key.format', async () => {
    reply(200, new Blob(['x']), { 'content-disposition': 'attachment; filename="crm-1.xlsx"' });
    expect((await dynamicApi.exportRecords('crm', 'xlsx', {}, 'zh-TW')).fileName).toBe('crm-1.xlsx');
    reply(200, new Blob(['x']));
    expect((await dynamicApi.exportRecords('crm', 'xlsx', {}, 'zh-TW')).fileName).toBe('crm.xlsx');
  });

  it('exportRecords and exportTemplate route 401 and passwordChangeRequired through the auth handlers', async () => {
    const onUnauthorized = vi.fn();
    const onPasswordChangeRequired = vi.fn();
    setAuthHandlers({ onUnauthorized, onPasswordChangeRequired, onTwoFactorEnrollmentRequired: vi.fn() });
    const calls = [
      () => dynamicApi.exportRecords('crm', 'csv', {}, 'zh-TW'),
      () => dynamicApi.exportTemplate('crm'),
    ];
    for (const call of calls) {
      onUnauthorized.mockClear();
      onPasswordChangeRequired.mockClear();
      reply(401, new Blob([JSON.stringify({ message: '請先登入' })]));
      await expect(call()).rejects.toMatchObject({ status: 401 });
      expect(onUnauthorized).toHaveBeenCalledTimes(1);
      reply(403, new Blob([JSON.stringify({ message: '請先變更密碼', code: 'passwordChangeRequired' })]));
      await expect(call()).rejects.toMatchObject({ status: 403, code: 'passwordChangeRequired' });
      expect(onPasswordChangeRequired).toHaveBeenCalledTimes(1);
      expect(onUnauthorized).toHaveBeenCalledTimes(1);
    }
  });

  it('exportRecords parses a Blob error body so the 400 message is kept', async () => {
    reply(400, new Blob([JSON.stringify({ errors: { filter: ['匯出最多 10000 筆，請加篩選條件'] } })]));
    await expect(dynamicApi.exportRecords('crm', 'csv', {}, 'zh-TW')).rejects.toMatchObject({
      status: 400, errors: { filter: ['匯出最多 10000 筆，請加篩選條件'] },
    });
    reply(403, new Blob(['']));
    await expect(dynamicApi.exportRecords('crm', 'csv', {}, 'zh-TW')).rejects.toMatchObject({ status: 403 });
  });

  it('previewImport and commitImport post the file as multipart with commit flag', async () => {
    const file = new File(['a'], 'a.csv');
    let seen = reply(200, { columns: [], total: 0, valid: 0, errors: [] });
    await dynamicApi.previewImport('crm', file);
    expect(seen.url).toContain('/modules/crm/import?commit=false');
    expect(seen.data).toBeInstanceOf(FormData);
    expect((seen.data as FormData).get('file')).toBeInstanceOf(File);
    seen = reply(200, { created: 2 });
    expect(await dynamicApi.commitImport('crm', file)).toEqual({ created: 2 });
    expect(seen.url).toContain('commit=true');
  });
});

describe('dynamicApi demo data', () => {
  it('getDemoDataStatus GETs /demo-data; generateDemoData POSTs /demo-data/generate', async () => {
    const seen: { method?: string; url?: string } = {};
    http.defaults.adapter = async (config) => {
      seen.method = config.method;
      seen.url = http.getUri(config);
      return { data: { state: 'notGenerated', conflicts: [], done: 0, total: 0 }, status: 200, statusText: 'OK', headers: {}, config };
    };
    expect(await dynamicApi.getDemoDataStatus()).toMatchObject({ state: 'notGenerated' });
    expect([seen.method, seen.url]).toEqual(['get', '/api/v3/dynamic/demo-data']);
    await dynamicApi.generateDemoData();
    expect([seen.method, seen.url]).toEqual(['post', '/api/v3/dynamic/demo-data/generate']);
  });
});

describe('dynamicApi templates', () => {
  const capture = () => {
    const seen: { method?: string; url?: string; data?: unknown; ct?: unknown } = {};
    http.defaults.adapter = async (config) => {
      seen.method = config.method;
      seen.url = http.getUri(config);
      seen.data = config.data;
      seen.ct = config.headers.get('Content-Type');
      return { data: [], status: 200, statusText: 'OK', headers: {}, config };
    };
    return seen;
  };

  it('getTemplates / instantiateTemplate', async () => {
    const seen = capture();
    await dynamicApi.getTemplates();
    expect([seen.method, seen.url]).toEqual(['get', '/api/v3/dynamic/templates']);
    await dynamicApi.instantiateTemplate('crm', { modules: [{ code: 'a', key: 'b' }], excludeFields: ['a.x'] });
    expect([seen.method, seen.url]).toEqual(['post', '/api/v3/dynamic/templates/crm/instantiate']);
    expect(JSON.parse(seen.data as string)).toEqual({ modules: [{ code: 'a', key: 'b' }], excludeFields: ['a.x'] });
  });

  it('importTemplate sends the text unchanged as application/json', async () => {
    const seen = capture();
    await dynamicApi.importTemplate('{"key":"k"}');
    expect([seen.method, seen.url, seen.data, seen.ct]).toEqual(['post', '/api/v3/dynamic/templates/import', '{"key":"k"}', 'application/json']);
  });

  it('exportTemplate returns the blob and the Content-Disposition name', async () => {
    http.defaults.adapter = async (config) => ({
      data: new Blob(['{}']), status: 200, statusText: 'OK', config,
      headers: { 'content-disposition': 'attachment; filename="order.template.json"' },
    });
    const r = await dynamicApi.exportTemplate('order');
    expect(r.fileName).toBe('order.template.json');
    expect(r.blob).toBeInstanceOf(Blob);
  });
});

describe('dynamicApi events, checks and ledger', () => {
  const capture = (data: unknown = {}) => {
    const seen: { method?: string; url?: string; body?: unknown; key?: unknown } = {};
    http.defaults.adapter = async (config) => {
      seen.method = config.method;
      seen.url = http.getUri(config);
      seen.body = typeof config.data === 'string' ? JSON.parse(config.data) : undefined;
      seen.key = config.headers.get('Idempotency-Key');
      return { data, status: 200, statusText: 'OK', headers: {}, config };
    };
    return seen;
  };
  const route = (s: { method?: string; url?: string }) => [s.method, s.url];

  it('event designer endpoints', async () => {
    const seen = capture([]);
    await dynamicApi.getEvents('ship');
    expect(route(seen)).toEqual(['get', '/api/v3/dynamic/events?sourceModuleKey=ship']);
    const ev = { key: 'ship-post', name: { 'zh-TW': 'x' }, sourceModuleKey: 'ship', active: true, definition: { trigger: { on: 'create' as const }, effects: [] } };
    await dynamicApi.createEvent(ev);
    expect([...route(seen), seen.body]).toEqual(['post', '/api/v3/dynamic/events', ev]);
    await dynamicApi.updateEvent('ship-post', ev);
    expect(route(seen)).toEqual(['put', '/api/v3/dynamic/events/ship-post']);
    await dynamicApi.deleteEvent('ship-post');
    expect(route(seen)).toEqual(['delete', '/api/v3/dynamic/events/ship-post']);
  });

  it('check designer endpoints', async () => {
    const seen = capture([]);
    await dynamicApi.getChecks('move');
    expect(route(seen)).toEqual(['get', '/api/v3/dynamic/checks?moduleKey=move']);
    const chk = { key: 'stock', name: { 'zh-TW': 'x' }, moduleKey: 'move', active: true, definition: { groupBy: [1], function: 'count' as const, assert: { op: 'gte' as const, limit: { const: 0 } }, message: { 'zh-TW': 'm' } } };
    await dynamicApi.createCheck(chk);
    expect(route(seen)).toEqual(['post', '/api/v3/dynamic/checks']);
    await dynamicApi.updateCheck('stock', chk);
    expect(route(seen)).toEqual(['put', '/api/v3/dynamic/checks/stock']);
    await dynamicApi.deleteModuleCheck('stock');
    expect(route(seen)).toEqual(['delete', '/api/v3/dynamic/checks/stock']);
  });

  it('ledger endpoints', async () => {
    const seen = capture({});
    await dynamicApi.getLedger('journal');
    expect(route(seen)).toEqual(['get', '/api/v3/dynamic/modules/journal/ledger']);
    await dynamicApi.putLedger('journal', { reversalFieldId: 12, negate: [5], swap: [[6, 7]], confirmFreeze: true });
    expect([...route(seen), seen.body]).toEqual(['put', '/api/v3/dynamic/modules/journal/ledger', { reversalFieldId: 12, negate: [5], swap: [[6, 7]], confirmFreeze: true }]);
    await dynamicApi.deleteLedger('journal');
    expect(route(seen)).toEqual(['delete', '/api/v3/dynamic/modules/journal/ledger']);
  });

  it('record ledger, reverse and effects endpoints', async () => {
    const seen = capture({});
    await dynamicApi.getRecordLedger(5);
    expect(route(seen)).toEqual(['get', '/api/v3/dynamic/records/5/ledger']);
    await dynamicApi.getRecordEffects(5);
    expect(route(seen)).toEqual(['get', '/api/v3/dynamic/records/5/effects']);
    await dynamicApi.reverseRecord(5, {}, 'key-reverse-1');
    expect([...route(seen), seen.body, seen.key]).toEqual(['post', '/api/v3/dynamic/records/5/reverse', { values: {} }, 'key-reverse-1']);
  });

  it('write requests carry the Idempotency-Key header only when given', async () => {
    const seen = capture({});
    await dynamicApi.createRecord('m', {}, undefined, undefined, 'key-create-1');
    expect(seen.key).toBe('key-create-1');
    await dynamicApi.createRecord('m', {});
    expect(seen.key).toBeUndefined();
    await dynamicApi.updateRecord(5, {}, 'rv', undefined, 'key-update-1');
    expect(seen.key).toBe('key-update-1');
    await dynamicApi.deleteRecord(5, 'rv', 'key-delete-1');
    expect(seen.key).toBe('key-delete-1');
    await dynamicApi.convertRecord(5, 'q2o', { rowVersion: 'rv' }, 'key-convert-1');
    expect(seen.key).toBe('key-convert-1');
    await dynamicApi.commitImport('m', new File(['a'], 'a.csv'), 'key-import-1');
    expect(seen.key).toBe('key-import-1');
  });
});

describe('dynamicApi.getDepartments', () => {
  beforeEach(() => setActivePinia(createPinia()));

  it('turns the omitted null parentId and managerUserId into null (the server drops null properties)', async () => {
    http.defaults.adapter = async (config) => ({
      data: [{ id: 1, code: 'exec', name: { 'zh-TW': '總經理室' }, sortOrder: 0, active: true, memberUserIds: [] }],
      status: 200, statusText: 'OK', headers: {}, config,
    });
    const [d] = await dynamicApi.getDepartments();
    expect(d.parentId).toBeNull();
    expect(d.managerUserId).toBeNull();
  });
});

describe('dynamicApi.createDepartment / updateDepartment', () => {
  beforeEach(() => setActivePinia(createPinia()));

  const input = { code: 'exec', name: { 'zh-TW': '總經理室' }, parentId: null, managerUserId: null, sortOrder: 0, active: true };
  const stub = () => {
    http.defaults.adapter = async (config) => ({
      data: { id: 1, code: 'exec', name: { 'zh-TW': '總經理室' }, sortOrder: 0, active: true, memberUserIds: [] },
      status: 200, statusText: 'OK', headers: {}, config,
    });
  };

  it('turns the omitted null parentId and managerUserId into null in the create response', async () => {
    stub();
    const d = await dynamicApi.createDepartment(input);
    expect(d.parentId).toBeNull();
    expect(d.managerUserId).toBeNull();
  });

  it('turns the omitted null parentId and managerUserId into null in the update response', async () => {
    stub();
    const d = await dynamicApi.updateDepartment(1, input);
    expect(d.parentId).toBeNull();
    expect(d.managerUserId).toBeNull();
  });
});

describe('dynamicApi.exportApp (#128)', () => {
  beforeEach(() => setActivePinia(createPinia()));

  const download = (headers: Record<string, string>) => {
    http.defaults.adapter = async (config) => ({ data: new Blob(['{}']), status: 200, statusText: 'OK', headers, config });
    return dynamicApi.exportApp('crm');
  };

  it('reads the warning count from the header', async () => {
    expect((await download({ 'x-export-warning-count': '3' })).warningCount).toBe(3);
    expect((await download({})).warningCount).toBe(0);
  });

  it('fetches the full list from export/warnings', async () => {
    let url = '';
    http.defaults.adapter = async (config) => {
      url = http.getUri(config);
      return { data: { warnings: ['w'], nameFills: [] }, status: 200, statusText: 'OK', headers: {}, config };
    };
    expect(await dynamicApi.getAppExportWarnings('crm')).toEqual({ warnings: ['w'], nameFills: [] });
    expect(url).toBe('/api/v3/dynamic/apps/crm/export/warnings');
  });
});

describe('dynamicApi.light (line-options)', () => {
  beforeEach(() => setActivePinia(createPinia()));

  it('turns line-options rows into picker items: label then pickerFields values', async () => {
    http.defaults.adapter = async (config) => ({
      data: { items: [{ id: '42', label: 'SO-001 #1 · 軸承座', headerId: '7', fields: { f_3: '20', f_4: '2026-12-10' } }], total: 1 },
      status: 200, statusText: 'OK', headers: {}, config,
    });
    const page = await dynamicApi.light('/fields/9/line-options', { page: 1, size: 10 });
    expect(page).toEqual({ items: [{ key: '42', title: 'SO-001 #1 · 軸承座 · 20 · 2026-12-10' }], total: 1 });
  });

  it('skips empty pickerFields values so the title has no trailing separator (W2)', async () => {
    http.defaults.adapter = async (config) => ({
      data: { items: [{ id: '42', label: 'SO-001 #1 · 軸承座', headerId: '7', fields: { f_3: '20', f_4: '' } }], total: 1 },
      status: 200, statusText: 'OK', headers: {}, config,
    });
    const page = await dynamicApi.light('/fields/9/line-options', { page: 1, size: 10 });
    expect(page.items[0].title).toBe('SO-001 #1 · 軸承座 · 20');
  });

  it('VG-40：看不到挑選條件的原因跟著帶出來', async () => {
    http.defaults.adapter = async (config) => ({
      data: { items: [], total: 0, reason: '沒有挑選條件欄位的檢視權限，無法選取來源明細' }, status: 200, statusText: 'OK', headers: {}, config,
    });
    expect(await dynamicApi.light('/fields/9/line-options', { page: 1, size: 10 }))
      .toEqual({ items: [], total: 0, reason: '沒有挑選條件欄位的檢視權限，無法選取來源明細' });
  });

  it('keeps records/light pages as they are', async () => {
    http.defaults.adapter = async (config) => ({
      data: { items: [{ key: '1', title: '嵐岳精密' }], total: 1 }, status: 200, statusText: 'OK', headers: {}, config,
    });
    expect(await dynamicApi.light('/modules/c/records/light', { page: 1, size: 10 }))
      .toEqual({ items: [{ key: '1', title: '嵐岳精密' }], total: 1 });
  });
});

describe('dynamicApi 設計匯出（exportApp／exportTemplate）', () => {
  beforeEach(() => setActivePinia(createPinia()));

  const respond = (status: number, body: string) => {
    http.defaults.adapter = async (config) => ({ data: new Blob([body]), status, statusText: '', headers: {}, config });
  };

  it.each([
    ['exportApp', 'crm.app.json'],
    ['exportTemplate', 'crm.template.json'],
  ] as const)('%s：沒有 Content-Disposition 用預設檔名；錯誤本文解析成 ApiError', async (method, fallback) => {
    respond(200, '{}');
    expect(await dynamicApi[method]('crm')).toMatchObject({ fileName: fallback, warningCount: 0 });
    respond(404, JSON.stringify({ message: '找不到' }));
    await expect(dynamicApi[method]('crm')).rejects.toMatchObject({ status: 404, message: '找不到' });
  });
});
