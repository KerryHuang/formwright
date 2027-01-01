import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query';
import { computed, type Ref } from 'vue';
import type { Conversion, ConvertBody } from 'src/domain/dynamic/types';
import { retryUnlessClientError } from 'src/application/dynamic/queries/schema-queries';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { hideDenied } from './denied-queries';

export function useConversions() {
  return hideDenied(['conversions'], (o) => useQuery({ ...o, queryFn: dynamicApi.getConversions }));
}

/** A new conversion is POSTed, an existing one (editing) PUT by its key. */
export function useSaveConversionMutation() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (v: { conversion: Conversion; isNew: boolean }) =>
      v.isNew ? dynamicApi.createConversion(v.conversion) : dynamicApi.updateConversion(v.conversion.key, v.conversion),
    onSuccess: () => Promise.all([
      qc.invalidateQueries({ queryKey: ['conversions'] }),
      qc.invalidateQueries({ queryKey: ['record-conversions'] }),
    ]),
  });
}

export function useDeleteConversionMutation() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (key: string) => dynamicApi.deleteConversion(key),
    onSuccess: () => Promise.all([
      qc.invalidateQueries({ queryKey: ['conversions'] }),
      qc.invalidateQueries({ queryKey: ['record-conversions'] }),
    ]),
  });
}

/** Line-condition choices for the designer; labels come in the request language, module edits show up on reopening. */
export function useConversionWhereOptions(sourceLineModuleKey: Ref<string>, locale: Ref<string>) {
  return hideDenied(['conversion-where-options', sourceLineModuleKey, locale], (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getConversionWhereOptions(sourceLineModuleKey.value),
    enabled: computed(() => !!sourceLineModuleKey.value),
    staleTime: 0,
    retry: retryUnlessClientError,
  }));
}

/** 「依欄位分組」的候選；來源明細或目標換了就重問。 */
export function useConversionGroupOptions(sourceLineModuleKey: Ref<string>, targetModuleKey: Ref<string>, locale: Ref<string>) {
  return hideDenied(['conversion-group-options', sourceLineModuleKey, targetModuleKey, locale], (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getConversionGroupOptions(sourceLineModuleKey.value, targetModuleKey.value),
    enabled: computed(() => !!sourceLineModuleKey.value && !!targetModuleKey.value),
    staleTime: 0,
    retry: retryUnlessClientError,
  }));
}

/** What can be converted from one record, with remaining quantities; always fresh because converting elsewhere changes it. */
export function useRecordConversions(id: Ref<number>, enabled: Ref<boolean> = computed(() => true)) {
  return hideDenied(['record-conversions', id], (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getRecordConversions(id.value),
    enabled: computed(() => Number.isFinite(id.value) && enabled.value),
  }));
}

/** Required target fields the user must fill before converting; asked each time the dialog opens, since the source may have changed. */
export function useConversionInputs(id: Ref<number>, key: Ref<string>, enabled: Ref<boolean>) {
  return hideDenied(['conversion-inputs', id, key], (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getConversionInputs(id.value, key.value),
    enabled,
    staleTime: 0,
    gcTime: 0,
    retry: retryUnlessClientError,
  }));
}

/** Converting changes the source (RowVersion, remaining) and creates a record in the target module. */
export function useConvertRecord() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (v: { id: number; key: string; body: ConvertBody; idempotencyKey?: string }) =>
      dynamicApi.convertRecord(v.id, v.key, v.body, v.idempotencyKey),
    onSuccess: (rec, v) => Promise.all([
      qc.invalidateQueries({ queryKey: ['record-conversions', v.id] }),
      qc.invalidateQueries({ queryKey: ['record', v.id] }),
      qc.invalidateQueries({ queryKey: ['records'] }),
      qc.invalidateQueries({ queryKey: ['related'] }),
      qc.invalidateQueries({ queryKey: ['related-paged'] }),
      qc.invalidateQueries({ queryKey: ['record-history', v.id] }),
      qc.removeQueries({ queryKey: ['record', rec.id] }),
    ]),
  });
}
