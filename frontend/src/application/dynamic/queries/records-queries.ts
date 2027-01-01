import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/vue-query';
import { computed, nextTick, type Ref } from 'vue';
import type { ApprovalListFilter } from 'src/domain/dynamic/approval-types';
import { serializeFilter } from 'src/domain/dynamic/condition';
import type { ConditionNode, DynamicRecord, ViewSort } from 'src/domain/dynamic/types';
import { dynamicApi, type DetailsPayload, type RecordValues } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import { withForbidden } from './denied-queries';

export interface RecordsState {
  page: number;
  size: number;
  filter?: ConditionNode;
  sort: ViewSort[];
  q?: string;
  approval?: ApprovalListFilter;
  /** 檢視選項「只看我負責的」。 */
  mineOnly?: boolean;
}

/** The whole state object is part of the queryKey; `enabled` lets the page wait for the default view. */
export function usePagedRecords(key: Ref<string>, state: Ref<RecordsState>, enabled?: Ref<boolean>) {
  return withForbidden(['records', key, state], (o, keepPrevious) => useQuery({
    ...o,
    queryFn: () => {
      const s = state.value;
      return dynamicApi.getPagedRecords(key.value, {
        currentPage: s.page, pagesSize: s.size, filter: serializeFilter(s.filter), sort: s.sort, q: s.q, approval: s.approval, mineOnly: s.mineOnly,
      });
    },
    // keep the previous rows while loading or after a 400, but never across modules
    placeholderData: keepPrevious,
    enabled,
  }), 2);
}

/** `draft`：拿來當表單的底，重抓會換掉還沒存的內容（見 recheckRecord）。 */
export function useRecord(id: Ref<number>, draft = false) {
  return withForbidden(['record', id], (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getRecord(id.value),
    enabled: computed(() => Number.isFinite(id.value)),
    meta: { ...o.meta, draft },
  }));
}

/**
 * 動作沒成功、那一筆可能變了：重抓。有畫面正在編輯這一筆時重抓會蓋掉還沒存的內容，只標過期，存檔時由版本檢查擋下；
 * 已經讀不到才重抓，讓畫面收掉。
 */
export async function recheckRecord(qc: QueryClient, id: number): Promise<void> {
  const queryKey = ['record', id];
  const editing = qc.getQueryCache().find({ queryKey })?.observers.some((o) => o.options.meta?.draft);
  if (!editing) return qc.invalidateQueries({ queryKey });
  await qc.invalidateQueries({ queryKey, refetchType: 'none' });
  try {
    await dynamicApi.getRecord(id);
  } catch (e) {
    if ([403, 404].includes((e as ApiError).status)) await qc.invalidateQueries({ queryKey });
  }
}

/** 已經刪掉的那一筆：沒有畫面在用的從快取拿掉，還有人在用的重抓成「找不到」。換頁後呼叫，要等舊畫面收掉。 */
export async function dropDeletedRecord(qc: QueryClient, id: number): Promise<void> {
  await nextTick();
  for (const key of ['record', 'record-history']) qc.removeQueries({ queryKey: [key, id], type: 'inactive' });
  await qc.invalidateQueries({ queryKey: ['record', id] });
}

export function useRecordHistory(id: Ref<number>, page: Ref<number>, size: Ref<number>, locale: Ref<string>) {
  return withForbidden(['record-history', id, page, locale], (o, keepPrevious) => useQuery({
    ...o,
    queryFn: () => dynamicApi.recordHistory(id.value, page.value, size.value, locale.value),
    enabled: computed(() => Number.isFinite(id.value)),
    placeholderData: keepPrevious,
  }), 2);
}

/** 變更紀錄（s2f §4.7）；只在記錄有變更時要（enabled 由呼叫端依 amendment／amendmentCount 決定）。 */
export function useRecordAmendments(id: Ref<number>, locale: Ref<string>, enabled: Ref<boolean>) {
  return useQuery({
    queryKey: ['record-amendments', id, locale],
    queryFn: () => dynamicApi.recordAmendments(id.value, locale.value),
    enabled: computed(() => Number.isFinite(id.value) && enabled.value),
  });
}

export type SaveRecordInput =
  | { moduleKey: string; id?: undefined; values: RecordValues; hostKey?: string; details?: DetailsPayload; idempotencyKey?: string }
  | { moduleKey: string; id: number; values: RecordValues; rowVersion: string; details?: DetailsPayload; idempotencyKey?: string; amendReason?: string };

export function useSaveRecord() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (i: SaveRecordInput): Promise<DynamicRecord> =>
      i.id === undefined ? dynamicApi.createRecord(i.moduleKey, i.values, i.hostKey, i.details, i.idempotencyKey)
      : i.amendReason === undefined ? dynamicApi.updateRecord(i.id, i.values, i.rowVersion, i.details, i.idempotencyKey)
        : dynamicApi.updateRecord(i.id, i.values, i.rowVersion, i.details, i.idempotencyKey, i.amendReason),
    onSuccess: (rec) => Promise.all([
      qc.invalidateQueries({ queryKey: ['records', rec.moduleKey] }),
      qc.invalidateQueries({ queryKey: ['record', rec.id] }),
      qc.invalidateQueries({ queryKey: ['record-history', rec.id] }),
      qc.invalidateQueries({ queryKey: ['record-amendments', rec.id] }),
      // saving can change a task's title snapshot or its record link, and can fire task rules
      qc.invalidateQueries({ queryKey: ['record-tasks', rec.id] }),
    ]),
  });
}

export function useCommitImport() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (i: { moduleKey: string; file: File; idempotencyKey?: string; signal: AbortSignal }) =>
      dynamicApi.commitImport(i.moduleKey, i.file, i.idempotencyKey, { fileName: i.file.name, signal: i.signal }),
    onSuccess: (_r, i) => qc.invalidateQueries({ queryKey: ['records', i.moduleKey] }),
  });
}

/** 正在畫面上的那一筆不從快取拿掉：呼叫端換完頁再呼叫 dropDeletedRecord（#622）。 */
export function useDeleteRecord() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (i: { moduleKey: string; id: number; rowVersion: string; idempotencyKey?: string }) =>
      dynamicApi.deleteRecord(i.id, i.rowVersion, i.idempotencyKey),
    onSuccess: (_d, i) => Promise.all([
      qc.invalidateQueries({ queryKey: ['records', i.moduleKey] }),
      qc.removeQueries({ queryKey: ['record', i.id], type: 'inactive' }),
      qc.removeQueries({ queryKey: ['record-history', i.id], type: 'inactive' }),
    ]),
  });
}

/** 複製記錄（s4p2 K-04）：成功後新記錄所在模組的清單重抓。 */
export function useCopyRecord() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (i: { id: number; idempotencyKey?: string }) => dynamicApi.copyRecord(i.id, i.idempotencyKey),
    onSuccess: (rec) => qc.invalidateQueries({ queryKey: ['records', rec.moduleKey] }),
  });
}

/** 結構多層展開（s4p2 K-02）。 */
export function useStructureExplode(code: Ref<string>, record: Ref<number>, qty: Ref<number | null>, date: Ref<string | null>, enabled: Ref<boolean>) {
  return useQuery({
    queryKey: ['structure-explode', code, record, qty, date],
    queryFn: () => dynamicApi.explodeStructure(code.value, record.value, qty.value, date.value),
    enabled: computed(() => enabled.value && Number.isFinite(record.value)),
  });
}
