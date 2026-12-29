import { onScopeDispose, ref, type Ref } from 'vue';
import { isAutoValue } from 'src/domain/dynamic/default-chain';
import type { RowPreview, RowPreviewBody } from 'src/domain/dynamic/types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import { buildDetailPayload, type DetailRowState } from './detail-rows';

const DEBOUNCE_MS = 300;

/** 試算請求：values 和存檔送的一樣（新列全部手動值、已存的列只有改過的），自動帶入的值交伺服器重算。 */
export function previewBody(row: DetailRowState, headerValues: Record<string, unknown>): RowPreviewBody {
  const item = buildDetailPayload([{ ...row, deleted: false }]).items[0];
  return { values: item && 'values' in item ? item.values! : {}, ...(item?.manualKeys && { manualKeys: item.manualKeys }), previous: row.original ?? null, headerValues, recordId: row.id ?? null };
}

/** 套用試算結果：使用者沒手改的格子才寫入，並登記成自動值（存檔不送、交後端重算）。 */
export function applyPreview(row: DetailRowState, result: RowPreview): DetailRowState {
  const patch = Object.fromEntries(Object.entries(result.patch).filter(([key]) => !row.touched?.includes(key) || isAutoValue(key, row.values, row.chained)));
  if (!Object.keys(patch).length) return row;
  return {
    ...row, values: { ...row.values, ...patch }, chained: { ...row.chained, ...patch },
    references: { ...row.references, ...result.references },
  };
}

/**
 * 明細逐列試算：同一列 300ms 防抖、只套最後一次請求的回應；scales 是各列欄位的實際小數位，denied 是各列最後一次試算被拒（403）的說明，
 * 重新掛上時從 initialDenied 接著（子表抽屜關掉就卸載）。
 */
export function useRowPreview(
  moduleKey: Ref<string>, headerValues: Ref<Record<string, unknown>>, apply: (uid: string, result: RowPreview) => void,
  initialDenied?: Map<string, string>,
) {
  const scales = ref(new Map<string, Record<string, number>>());
  const denied = ref(new Map<string, string>(initialDenied));
  const timers = new Map<string, ReturnType<typeof setTimeout>>();
  const latest = new Map<string, number>();
  let seq = 0;
  function deny(uid: string, message?: string) {
    if (denied.value.get(uid) === message) return;
    const next = new Map(denied.value);
    if (message) next.set(uid, message);
    else next.delete(uid);
    denied.value = next;
  }
  function preview(row: DetailRowState) {
    const { uid } = row;
    clearTimeout(timers.get(uid));
    const mine = ++seq;
    latest.set(uid, mine);
    timers.set(uid, setTimeout(async () => {
      let result: RowPreview;
      try {
        result = await dynamicApi.previewRow(moduleKey.value, previewBody(row, headerValues.value));
      } catch (e) {
        // 試算只是預覽，存檔時伺服器會重算並回錯誤；沒有權限要當下說明，否則只看到沒帶值、不知道原因
        const err = e as Partial<ApiError> | null | undefined;
        if (latest.get(uid) === mine) deny(uid, err?.status === 403 ? err.message : undefined);
        return;
      }
      if (latest.get(uid) !== mine) return;
      deny(uid);
      scales.value = new Map(scales.value).set(uid, result.scales);
      apply(uid, result);
    }, DEBOUNCE_MS));
  }
  onScopeDispose(() => timers.forEach(clearTimeout));
  return { preview, scales, denied };
}
