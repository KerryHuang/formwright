import { afterEach, describe, expect, it, vi } from 'vitest';
import { dynamicApi, MODULE_SAVE_TIMEOUT_MS } from './dynamic-api';
import { http } from './http';

describe('patchModule（#162）', () => {
  afterEach(() => { vi.restoreAllMocks(); });

  it('PATCH 只送給的內容，逾時 30 秒只設在這支', async () => {
    const patch = vi.spyOn(http, 'patch').mockResolvedValue({ data: {} });

    await dynamicApi.patchModule('m', { section: null });

    expect(MODULE_SAVE_TIMEOUT_MS).toBe(30_000);
    expect(patch).toHaveBeenCalledWith('/modules/m', { section: null }, { timeout: 30_000 });
    expect(http.defaults.timeout).toBe(0);
  });
});
