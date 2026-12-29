import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ref } from 'vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { buildDetailPayload, type DetailRowState } from './detail-rows';
import { applyPreview, previewBody, useRowPreview } from './use-row-preview';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { previewRow: vi.fn() } }));
const api = vi.mocked(dynamicApi);

// f_1 單位、f_2 單價；已存的列：箱（10）、480
const saved = (): DetailRowState => ({ uid: 'u1', id: 5, rowVersion: 'v', values: { f_1: 10, f_2: 480 }, original: { f_1: 10, f_2: 480 }, deleted: false });
const pick = (r: DetailRowState, key: string, value: unknown): DetailRowState => {
  const { [key]: _manual, ...chained } = r.chained ?? {};
  return { ...r, values: { ...r.values, [key]: value }, chained, touched: [...(r.touched ?? []), key] };
};
const answer = (patch: Record<string, unknown>) => ({ patch, scales: {}, references: {} });

describe('use-row-preview', () => {
  beforeEach(() => { vi.useFakeTimers(); vi.clearAllMocks(); });
  afterEach(() => vi.useRealTimers());

  it('debounce_LastResponseWins', async () => {
    let release!: (v: ReturnType<typeof answer>) => void;
    api.previewRow.mockImplementationOnce(() => new Promise((r) => { release = r; })).mockResolvedValueOnce(answer({ f_2: 40 }));
    const applied: unknown[] = [];
    const p = useRowPreview(ref('line'), ref({}), (_uid, res) => applied.push(res.patch.f_2));
    p.preview(pick(saved(), 'f_1', 11));
    p.preview(pick(saved(), 'f_1', 12));
    await vi.advanceTimersByTimeAsync(300);
    expect(api.previewRow).toHaveBeenCalledTimes(1);
    p.preview(pick(saved(), 'f_1', 13));
    await vi.advanceTimersByTimeAsync(300);
    release(answer({ f_2: 240 }));
    await vi.advanceTimersByTimeAsync(0);
    expect(applied).toEqual([40]);
  });

  it('denied_ShowsServerMessageOnRow_ClearedByNextAnswer', async () => {
    api.previewRow.mockRejectedValueOnce({ status: 403, message: '挑選條件看不到' }).mockResolvedValueOnce(answer({}));
    const p = useRowPreview(ref('line'), ref({}), () => {});
    p.preview(pick(saved(), 'f_1', 11));
    await vi.advanceTimersByTimeAsync(300);
    expect([...p.denied.value]).toEqual([['u1', '挑選條件看不到']]);
    p.preview(pick(saved(), 'f_1', 12));
    await vi.advanceTimersByTimeAsync(300);
    expect(p.denied.value.size).toBe(0);
  });

  it('denied_StaleOrOtherFailure_NotShown', async () => {
    let reject!: (e: unknown) => void;
    api.previewRow.mockImplementationOnce(() => new Promise((_, r) => { reject = r; })).mockResolvedValueOnce(answer({}))
      .mockRejectedValueOnce({ status: 400, message: '格式不對' });
    const p = useRowPreview(ref('line'), ref({}), () => {});
    p.preview(pick(saved(), 'f_1', 11));
    await vi.advanceTimersByTimeAsync(300);
    p.preview(pick(saved(), 'f_1', 12));
    await vi.advanceTimersByTimeAsync(300);
    reject({ status: 403, message: '挑選條件看不到' });   // 已被後一次取代
    await vi.advanceTimersByTimeAsync(0);
    expect(p.denied.value.size).toBe(0);
    p.preview(pick(saved(), 'f_1', 13));
    await vi.advanceTimersByTimeAsync(300);
    expect(p.denied.value.size).toBe(0);
  });

  it('patch_SkipsTouchedCells', () => {
    const row = applyPreview(pick(saved(), 'f_2', 250), answer({ f_2: 20, f_3: 12 }));
    expect(row.values).toMatchObject({ f_2: 250, f_3: 12 });
  });

  it('patch_RegisteredAsChained_OmittedFromPayload', () => {
    const row = applyPreview(pick(saved(), 'f_1', 11), answer({ f_2: 240 }));
    expect(row.chained).toMatchObject({ f_2: 240 });
    expect(buildDetailPayload([row]).items[0]).toMatchObject({ values: { f_1: 11 } });
    expect((buildDetailPayload([row]).items[0] as { values: object }).values).not.toHaveProperty('f_2');
  });

  it('boxDozenBottleSave_SendsUnitOnly', () => {
    const dozen = applyPreview(pick(saved(), 'f_1', 11), answer({ f_2: 240 }));
    const bottle = pick(dozen, 'f_1', 12);
    const body = previewBody(bottle, {});
    expect(body.values).toEqual({ f_1: 12 });
    expect(body.previous!.f_2).toBe(480);
    expect(buildDetailPayload([applyPreview(bottle, answer({ f_2: 20 }))]).items[0]).toMatchObject({ values: { f_1: 12 } });
  });

  it('manualPriceBackToStored_SentWithManualKeys', () => {
    // 箱 480 → 打（預覽 240）→ 手改回 480 → 瓶：存檔要送 480 並標成手改
    const back = pick(applyPreview(pick(saved(), 'f_1', 11), answer({ f_2: 240 })), 'f_2', 480);
    const bottle = pick(back, 'f_1', 12);
    expect(previewBody(bottle, {})).toMatchObject({ values: { f_1: 12, f_2: 480 }, manualKeys: ['f_2'] });
    expect(buildDetailPayload([bottle]).items[0]).toMatchObject({ values: { f_1: 12, f_2: 480 }, manualKeys: ['f_2'] });
  });

  it('onlyRevertedCells_RowNotSent', () => {
    expect(buildDetailPayload([pick(pick(saved(), 'f_2', 1), 'f_2', 480)]).items).toEqual([]);
  });

  it('patch_OverwritesTouchedCellThatBecameAutomatic', () => {
    // 手改過單價之後換品項，帶值又把它填成自動值：試算結果要蓋得上去
    const filled = { ...pick(saved(), 'f_2', 250), chained: { f_2: 250 } };
    expect(applyPreview(filled, answer({ f_2: 20 })).values.f_2).toBe(20);
  });

  it('manualPriceMidway_KeptAndSent', () => {
    const manual = pick(applyPreview(pick(saved(), 'f_1', 11), answer({ f_2: 240 })), 'f_2', 250);
    const bottle = pick(manual, 'f_1', 12);
    expect(previewBody(bottle, {}).values).toEqual({ f_1: 12, f_2: 250 });
    const done = applyPreview(bottle, answer({ f_2: 20 }));
    expect(done.values.f_2).toBe(250);
    expect(buildDetailPayload([done]).items[0]).toMatchObject({ values: { f_1: 12, f_2: 250 } });
  });
});
