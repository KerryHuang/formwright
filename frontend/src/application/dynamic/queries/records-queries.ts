import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query';
import { computed, type Ref } from 'vue';
import type { ApprovalListFilter } from 'src/domain/dynamic/approval-types';
import { serializeFilter } from 'src/domain/dynamic/condition';
import type { ConditionNode, DynamicRecord, ViewSort } from 'src/domain/dynamic/types';
import { dynamicApi, type DetailsPayload, type RecordValues } from 'src/services/api/dynamic-api';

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
  return useQuery({
    queryKey: ['records', key, state],
    queryFn: () => {
      const s = state.value;
      return dynamicApi.getPagedRecords(key.value, {
        currentPage: s.page, pagesSize: s.size, filter: serializeFilter(s.filter), sort: s.sort, q: s.q, approval: s.approval, mineOnly: s.mineOnly,
      });
    },
    // keep the previous rows while loading or after a 400, but never across modules
    placeholderData: (prev, prevQuery) => (prevQuery?.queryKey[1] === key.value ? prev : undefined),
    enabled,
  });
}

export function useRecord(id: Ref<number>) {
  return useQuery({
    queryKey: ['record', id],
    queryFn: () => dynamicApi.getRecord(id.value),
    enabled: computed(() => Number.isFinite(id.value)),
  });
}

export function useRecordHistory(id: Ref<number>, page: Ref<number>, size: Ref<number>, locale: Ref<string>) {
  return useQuery({
    queryKey: ['record-history', id, page, locale],
    queryFn: () => dynamicApi.recordHistory(id.value, page.value, size.value, locale.value),
    enabled: computed(() => Number.isFinite(id.value)),
    placeholderData: (prev) => prev,
  });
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
    mutationFn: (i: { moduleKey: string; file: File; idempotencyKey?: string }) => dynamicApi.commitImport(i.moduleKey, i.file, i.idempotencyKey),
    onSuccess: (_r, i) => qc.invalidateQueries({ queryKey: ['records', i.moduleKey] }),
  });
}

/** 正在畫面上的那一筆不從快取拿掉，由呼叫端決定：要換頁的換完再拿掉，留著的重抓成「找不到」（#622）。 */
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
